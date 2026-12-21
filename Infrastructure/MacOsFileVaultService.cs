using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AssetBeeDrone.Infrastructure;

public sealed record FileVaultRecoveryKeyRecord(string RecoveryKey, DateTimeOffset CapturedAtUtc);

public sealed record FileVaultEscrowRequest(string CredentialsPath);

public sealed record FileVaultSnapshot(
    bool? Enabled,
    bool KeyStored,
    string? LastResult,
    DateTimeOffset? LastResultUtc,
    bool? LastResultSucceeded = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(FileVaultRecoveryKeyRecord))]
[JsonSerializable(typeof(FileVaultEscrowRequest))]
internal sealed partial class FileVaultJsonContext : JsonSerializerContext;

/// <summary>
/// Stores the FileVault personal recovery key captured by rotation. macOS never exposes an
/// existing key, so the only copy Drone can report is the one produced by
/// <c>fdesetup changerecovery</c> and saved here (root-only).
/// </summary>
public static class FileVaultRecoveryKeyStore
{
    public const string DefaultPath = "/Library/AssetBee/Drone/filevault-recovery.json";

    public static FileVaultRecoveryKeyRecord? TryRead(string path = DefaultPath)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            FileVaultRecoveryKeyRecord? record = JsonSerializer.Deserialize(
                File.ReadAllText(path),
                FileVaultJsonContext.Default.FileVaultRecoveryKeyRecord);
            return string.IsNullOrWhiteSpace(record?.RecoveryKey) ? null : record;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Write(FileVaultRecoveryKeyRecord record, string path = DefaultPath)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temp = path + ".tmp";
        File.WriteAllText(
            temp,
            JsonSerializer.Serialize(record, FileVaultJsonContext.Default.FileVaultRecoveryKeyRecord));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>
/// Rotates the FileVault personal recovery key on request from the menu-bar app and saves the
/// new key so inventory can report it.
/// </summary>
public sealed partial class MacOsFileVaultService(
    IProcessRunner processRunner,
    TimeProvider timeProvider,
    ILogger<MacOsFileVaultService> logger,
    string recoveryKeyPath = FileVaultRecoveryKeyStore.DefaultPath)
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _rotationGate = new(1, 1);
    private readonly object _lock = new();
    private bool? _enabled;
    private DateTimeOffset? _statusCheckedUtc;
    private string? _lastResult;
    private DateTimeOffset? _lastResultUtc;
    private bool? _lastResultSucceeded;

    public bool Busy => _rotationGate.CurrentCount == 0;

    public FileVaultSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new FileVaultSnapshot(
                _enabled,
                FileVaultRecoveryKeyStore.TryRead(recoveryKeyPath) is not null,
                _lastResult,
                _lastResultUtc,
                _lastResultSucceeded);
        }
    }

    public async Task RefreshStatusIfStaleAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        lock (_lock)
        {
            if (_statusCheckedUtc is { } checkedAt && now - checkedAt < StatusRefreshInterval)
            {
                return;
            }

            _statusCheckedUtc = now;
        }

        ProcessResult result = await processRunner.RunAsync(
            "fdesetup", ["status"], ProbeTimeout, cancellationToken);
        bool? enabled = result.Succeeded ? ParseEnabled(result.StandardOutput) : null;
        lock (_lock)
        {
            _enabled = enabled;
        }
    }

    /// <summary>
    /// Reads and deletes a menu-bar request file, then rotates the key using the credentials
    /// file it names. Returns null when there was no usable request.
    /// </summary>
    public async Task<bool?> HandleRequestFileAsync(string requestPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(requestPath))
        {
            return null;
        }

        FileStat? requestStat = await StatAsync(requestPath, cancellationToken);
        FileVaultEscrowRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize(
                await File.ReadAllTextAsync(requestPath, cancellationToken),
                FileVaultJsonContext.Default.FileVaultEscrowRequest);
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
        }
        finally
        {
            TryDelete(requestPath);
        }

        if (request is null || requestStat is null || requestStat.Type != "Regular File")
        {
            SetResult("Invalid FileVault recovery key request.");
            return false;
        }

        return await RotateAsync(request, requestStat.OwnerUid, cancellationToken);
    }

    /// <summary>
    /// Validates the credentials file named by the request, rotates the personal recovery key,
    /// and stores it. The credentials file is always deleted.
    /// </summary>
    public async Task<bool> RotateAsync(FileVaultEscrowRequest request, int requestOwnerUid, CancellationToken cancellationToken)
    {
        if (!await _rotationGate.WaitAsync(0, cancellationToken))
        {
            SetResult("A FileVault recovery key request is already in progress.");
            return false;
        }

        try
        {
            string? error = await ValidateCredentialsFileAsync(request.CredentialsPath, requestOwnerUid, cancellationToken);
            if (error is not null)
            {
                SetResult(error);
                logger.LogWarning("Rejected FileVault recovery key request: {Error}", error);
                return false;
            }

            ProcessResult result = await processRunner.RunAsync(
                "/bin/sh",
                ["-c", "exec /usr/bin/fdesetup changerecovery -personal -inputplist -outputplist < \"$1\"",
                    "sh", request.CredentialsPath],
                TimeSpan.FromMinutes(2),
                cancellationToken);

            string? recoveryKey = result.Succeeded ? ParseRecoveryKey(result.StandardOutput) : null;
            if (recoveryKey is null)
            {
                string detail = string.IsNullOrWhiteSpace(result.StandardError)
                    ? "Check the user name and password."
                    : result.StandardError.Trim();
                SetResult($"Could not create a FileVault recovery key. {detail}");
                logger.LogWarning("fdesetup changerecovery failed (exit {ExitCode}): {Error}",
                    result.ExitCode, result.StandardError.Trim());
                return false;
            }

            FileVaultRecoveryKeyStore.Write(
                new FileVaultRecoveryKeyRecord(recoveryKey, timeProvider.GetUtcNow()),
                recoveryKeyPath);
            SetResult(
                "FileVault recovery key saved. The recovery key shown in System Settings and the " +
                "Passwords app is now out of date and will no longer unlock this Mac.",
                succeeded: true);
            logger.LogInformation("FileVault personal recovery key rotated and stored");
            return true;
        }
        finally
        {
            TryDelete(request.CredentialsPath);
            _rotationGate.Release();
        }
    }

    internal static bool? ParseEnabled(string output) =>
        output.Contains("FileVault is On", StringComparison.OrdinalIgnoreCase) ? true :
        output.Contains("FileVault is Off", StringComparison.OrdinalIgnoreCase) ? false : null;

    internal static string? ParseRecoveryKey(string plist)
    {
        Match match = RecoveryKeyRegex().Match(plist);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private async Task<string?> ValidateCredentialsFileAsync(
        string path,
        int requestOwnerUid,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return "Invalid credentials path.";
        }

        FileStat? stat = await StatAsync(path, cancellationToken);
        if (stat is null)
        {
            return "Credentials file was not found.";
        }

        if (stat.Type != "Regular File")
        {
            return "Credentials path is not a regular file.";
        }

        if (stat.OwnerUid == 0 || stat.OwnerUid != requestOwnerUid)
        {
            return "Credentials file owner does not match the request.";
        }

        if (stat.Mode != "600" && stat.Mode != "400")
        {
            return "Credentials file must be readable only by its owner.";
        }

        return null;
    }

    private sealed record FileStat(int OwnerUid, string Mode, string Type);

    private async Task<FileStat?> StatAsync(string path, CancellationToken cancellationToken)
    {
        // BSD stat without -L reports on a symlink itself, so links show up as "Symbolic Link".
        ProcessResult stat = await processRunner.RunAsync(
            "/usr/bin/stat", ["-f", "%u %Lp %HT", path], ProbeTimeout, cancellationToken);
        if (!stat.Succeeded)
        {
            return null;
        }

        string[] parts = stat.StandardOutput.Trim().Split(' ', 3);
        return parts.Length == 3 && int.TryParse(parts[0], out int ownerUid)
            ? new FileStat(ownerUid, parts[1], parts[2])
            : null;
    }

    private void SetResult(string message, bool succeeded = false)
    {
        lock (_lock)
        {
            _lastResult = message;
            _lastResultUtc = timeProvider.GetUtcNow();
            _lastResultSucceeded = succeeded;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Path.IsPathFullyQualified(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"<key>RecoveryKey</key>\s*<string>([^<]+)</string>")]
    private static partial Regex RecoveryKeyRegex();
}
