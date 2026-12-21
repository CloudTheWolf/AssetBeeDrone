using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AssetBeeDrone.Services;
using AssetBeeDrone.Updating;

namespace AssetBeeDrone.Infrastructure;

public static class TrayIpcPaths
{
    public const string StatusFileName = "status.json";
    public const string SyncRequestFileName = "sync.request";
    public const string InstallRequestFileName = "install.request";
    public const string CheckUpdateRequestFileName = "checkupdate.request";
    public const string BitLockerRequestFileName = "bitlocker.request";
    public const string FileVaultRequestFileName = "filevault.request";

    public static string GetDirectoryPath()
    {
        // macOS: CommonApplicationData is /usr/share, but the menu-bar tray and
        // postinstall use /var/lib/AssetBee/Drone — keep them aligned.
        if (OperatingSystem.IsMacOS())
        {
            return "/var/lib/AssetBee/Drone";
        }

        string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = OperatingSystem.IsWindows() ? @"C:\ProgramData" : "/var/lib";
        }

        return Path.Combine(root, "AssetBee", "Drone");
    }

    public static string StatusPath => Path.Combine(GetDirectoryPath(), StatusFileName);

    public static string SyncRequestPath => Path.Combine(GetDirectoryPath(), SyncRequestFileName);

    public static string InstallRequestPath => Path.Combine(GetDirectoryPath(), InstallRequestFileName);

    public static string CheckUpdateRequestPath =>
        Path.Combine(GetDirectoryPath(), CheckUpdateRequestFileName);

    public static string BitLockerRequestPath =>
        Path.Combine(GetDirectoryPath(), BitLockerRequestFileName);

    public static string FileVaultRequestPath =>
        Path.Combine(GetDirectoryPath(), FileVaultRequestFileName);
}

/// <summary>
/// File-based IPC for the tray app. Named pipes between LocalSystem and interactive
/// sessions are unreliable; ProgramData status/sync files work consistently.
/// </summary>
public sealed class TrayFileIpcServer(
    IInventorySyncController syncController,
    IUpdateCoordinator? updateCoordinator,
    IUpdateCheckController? updateCheckController,
    IBitLockerStatusService bitLockerStatusService,
    TimeProvider timeProvider,
    ILogger<TrayFileIpcServer> logger,
    MacOsFileVaultService? fileVaultService = null) : BackgroundService
{
    private CancellationToken _appStopping;
    private int _fileVaultRunning;
    private DateTimeOffset? _fallbackLastCheckUtc;
    private string? _fallbackLastCheckMessage;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        _appStopping = stoppingToken;

        try
        {
            EnsureDirectory();
            await WriteStatusAsync(syncController.GetStatus(), "Service started.", stoppingToken);
            logger.LogInformation("Tray IPC ready at {Directory}", TrayIpcPaths.GetDirectoryPath());
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to initialize tray IPC directory");
            return;
        }

        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1), timeProvider);
        do
        {
            try
            {
                await ProcessSyncRequestAsync(stoppingToken);
                await ProcessCheckUpdateRequestAsync(stoppingToken);
                await ProcessInstallRequestAsync(stoppingToken);
                await ProcessBitLockerRequestAsync(stoppingToken);
                ProcessFileVaultRequest();
                if (fileVaultService is not null)
                {
                    await fileVaultService.RefreshStatusIfStaleAsync(stoppingToken);
                }

                await WriteStatusAsync(syncController.GetStatus(), message: null, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Tray IPC loop failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ProcessSyncRequestAsync(CancellationToken cancellationToken)
    {
        string requestPath = TrayIpcPaths.SyncRequestPath;
        if (!File.Exists(requestPath))
        {
            return;
        }

        try
        {
            File.Delete(requestPath);
        }
        catch (IOException)
        {
            // Tray may still be writing; try again next tick.
            return;
        }

        InventorySyncStatus current = syncController.GetStatus();
        if (current.Busy || current.Running)
        {
            await WriteStatusAsync(current, "Sync already in progress.", cancellationToken);
            return;
        }

        await WriteStatusAsync(current with { Busy = true, Running = true }, "Sync started.", cancellationToken);
        _ = RunSyncInBackgroundAsync();
    }

    private async Task ProcessBitLockerRequestAsync(CancellationToken cancellationToken)
    {
        string requestPath = TrayIpcPaths.BitLockerRequestPath;
        if (!File.Exists(requestPath))
        {
            return;
        }

        try
        {
            File.Delete(requestPath);
        }
        catch (IOException)
        {
            return;
        }

        if (bitLockerStatusService.GetSnapshot().Refreshing)
        {
            await WriteStatusAsync(syncController.GetStatus(), "BitLocker status refresh already in progress.", cancellationToken);
            return;
        }

        await WriteStatusAsync(syncController.GetStatus(), "Reading BitLocker status…", cancellationToken);
        _ = RunBitLockerRefreshInBackgroundAsync();
    }

    private void ProcessFileVaultRequest()
    {
        if (fileVaultService is null || !File.Exists(TrayIpcPaths.FileVaultRequestPath) ||
            Interlocked.CompareExchange(ref _fileVaultRunning, 1, 0) != 0)
        {
            return;
        }

        _ = RunFileVaultRotationInBackgroundAsync();
    }

    private async Task RunFileVaultRotationInBackgroundAsync()
    {
        try
        {
            bool? saved = await fileVaultService!.HandleRequestFileAsync(
                TrayIpcPaths.FileVaultRequestPath, _appStopping);
            if (saved == true)
            {
                // Report the new key right away instead of waiting for the next interval.
                await syncController.RequestSyncAsync(_appStopping);
            }
        }
        catch (OperationCanceledException) when (_appStopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Tray-triggered FileVault recovery key rotation failed");
        }
        finally
        {
            Interlocked.Exchange(ref _fileVaultRunning, 0);
        }
    }

    private async Task RunBitLockerRefreshInBackgroundAsync()
    {
        try
        {
            await bitLockerStatusService.RefreshAsync(_appStopping);
            await WriteStatusAsync(syncController.GetStatus(), "BitLocker status updated.", _appStopping);
            logger.LogInformation("Tray-triggered BitLocker status refresh completed");
        }
        catch (OperationCanceledException) when (_appStopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Tray-triggered BitLocker status refresh failed");
            try
            {
                await WriteStatusAsync(
                    syncController.GetStatus(),
                    $"BitLocker status refresh failed: {exception.Message}",
                    _appStopping);
            }
            catch
            {
                // Ignore secondary status write failures.
            }
        }
    }

    private async Task ProcessCheckUpdateRequestAsync(CancellationToken cancellationToken)
    {
        string requestPath = TrayIpcPaths.CheckUpdateRequestPath;
        if (!File.Exists(requestPath))
        {
            return;
        }

        try
        {
            File.Delete(requestPath);
        }
        catch (IOException)
        {
            return;
        }

        if (updateCheckController is null)
        {
            _fallbackLastCheckUtc = timeProvider.GetUtcNow();
            _fallbackLastCheckMessage = "Updates are not configured for this build.";
            await WriteStatusAsync(
                syncController.GetStatus(),
                _fallbackLastCheckMessage,
                cancellationToken);
            return;
        }

        UpdateCoordinatorSnapshot? snapshot = updateCoordinator?.GetSnapshot();
        if (snapshot?.State is UpdateInstallState.Downloading or UpdateInstallState.Installing)
        {
            await WriteStatusAsync(syncController.GetStatus(), "Update already in progress.", cancellationToken);
            return;
        }

        await WriteStatusAsync(syncController.GetStatus(), "Checking for updates…", cancellationToken);
        _ = RunCheckUpdateInBackgroundAsync();
    }

    private async Task ProcessInstallRequestAsync(CancellationToken cancellationToken)
    {
        if (updateCoordinator is null)
        {
            return;
        }

        string requestPath = TrayIpcPaths.InstallRequestPath;
        if (!File.Exists(requestPath))
        {
            return;
        }

        try
        {
            File.Delete(requestPath);
        }
        catch (IOException)
        {
            return;
        }

        UpdateCoordinatorSnapshot snapshot = updateCoordinator.GetSnapshot();
        if (snapshot.State is UpdateInstallState.Downloading or UpdateInstallState.Installing)
        {
            await WriteStatusAsync(syncController.GetStatus(), "Update already in progress.", cancellationToken);
            return;
        }

        if (snapshot.State is not (UpdateInstallState.Available or UpdateInstallState.Failed))
        {
            await WriteStatusAsync(syncController.GetStatus(), "No update available to install.", cancellationToken);
            return;
        }

        await WriteStatusAsync(syncController.GetStatus(), "Downloading update…", cancellationToken);
        _ = RunInstallInBackgroundAsync();
    }

    private async Task RunCheckUpdateInBackgroundAsync()
    {
        if (updateCheckController is null)
        {
            return;
        }

        try
        {
            UpdateCheckResult result = await updateCheckController.CheckNowAsync(_appStopping);
            await WriteStatusAsync(syncController.GetStatus(), result.Message, _appStopping);
            logger.LogInformation("Tray-triggered update check: {Message}", result.Message);
        }
        catch (OperationCanceledException) when (_appStopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Tray-triggered update check failed");
            try
            {
                await WriteStatusAsync(syncController.GetStatus(), exception.Message, CancellationToken.None);
            }
            catch
            {
                // Ignore secondary status write failures.
            }
        }
    }

    private async Task RunSyncInBackgroundAsync()
    {
        try
        {
            InventorySyncStatus status = await syncController.RequestSyncAsync(_appStopping);
            string? message = status.Busy
                ? "Sync already in progress."
                : status.LastError is null
                    ? "Sync completed."
                    : "Sync finished with errors.";
            await WriteStatusAsync(status, message, _appStopping);
            if (status.LastError is null && !status.Busy)
            {
                logger.LogInformation("Tray-triggered inventory sync completed");
            }
            else if (!string.IsNullOrWhiteSpace(status.LastError))
            {
                logger.LogWarning("Tray-triggered inventory sync finished with error: {Error}", status.LastError);
            }
        }
        catch (OperationCanceledException) when (_appStopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Tray-triggered inventory sync failed");
            try
            {
                await WriteStatusAsync(syncController.GetStatus(), exception.Message, CancellationToken.None);
            }
            catch
            {
                // Ignore secondary status write failures.
            }
        }
    }

    private async Task RunInstallInBackgroundAsync()
    {
        if (updateCoordinator is null)
        {
            return;
        }

        try
        {
            await updateCoordinator.RequestInstallAsync(_appStopping);
            UpdateCoordinatorSnapshot after = updateCoordinator.GetSnapshot();
            string message = after.State switch
            {
                UpdateInstallState.Failed => after.Error ?? "Update failed.",
                UpdateInstallState.Installing => "Installing update…",
                _ => "Update finished."
            };
            await WriteStatusAsync(syncController.GetStatus(), message, _appStopping);
        }
        catch (OperationCanceledException) when (_appStopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Tray-triggered update install failed");
            try
            {
                await WriteStatusAsync(syncController.GetStatus(), exception.Message, CancellationToken.None);
            }
            catch
            {
                // Ignore secondary status write failures.
            }
        }
    }

    private async Task WriteStatusAsync(
        InventorySyncStatus status,
        string? message,
        CancellationToken cancellationToken)
    {
        UpdateCoordinatorSnapshot? update = updateCoordinator?.GetSnapshot();
        bool updateAvailable = update is not null && (
            update.State is UpdateInstallState.Downloading or UpdateInstallState.Installing ||
            (update.State is UpdateInstallState.Available or UpdateInstallState.Failed &&
             !string.IsNullOrWhiteSpace(update.Version)));

        BitLockerStatusSnapshot bitLocker = bitLockerStatusService.GetSnapshot();
        FileVaultSnapshot? fileVault = fileVaultService?.GetSnapshot();
        TrayStatusResponse response = new(
            status.LastRunUtc,
            status.LastSuccessUtc,
            status.LastError,
            status.Running,
            status.Busy,
            message,
            timeProvider.GetUtcNow(),
            UpdateAvailable: updateAvailable,
            UpdateVersion: update?.Version,
            UpdateState: update?.State is null or UpdateInstallState.None
                ? null
                : update.State.ToString(),
            UpdateError: update?.Error,
            QuitTray: update?.QuitTray == true,
            ServiceVersion: AppVersion.Current.ToString(),
            LastUpdateCheckUtc: updateCheckController?.LastCheckUtc ?? _fallbackLastCheckUtc,
            LastUpdateCheckMessage: updateCheckController?.LastCheckMessage ?? _fallbackLastCheckMessage,
            BitLockerVolumes: bitLocker.Volumes,
            BitLockerStatusUtc: bitLocker.CollectedAtUtc,
            BitLockerStatusDetail: bitLocker.Detail,
            BitLockerRefreshing: bitLocker.Refreshing,
            FileVaultEnabled: fileVault?.Enabled,
            FileVaultKeyStored: fileVault?.KeyStored,
            FileVaultBusy: fileVaultService?.Busy == true,
            FileVaultResult: fileVault?.LastResult,
            FileVaultResultUtc: fileVault?.LastResultUtc,
            FileVaultResultSucceeded: fileVault?.LastResultSucceeded);

        string json = JsonSerializer.Serialize(response, TrayJsonContext.Default.TrayStatusResponse);
        string path = TrayIpcPaths.StatusPath;
        string temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, json + "\n", cancellationToken);
        File.Move(temp, path, overwrite: true);
    }

    private static void EnsureDirectory()
    {
        string path = TrayIpcPaths.GetDirectoryPath();
        DirectoryInfo directory = Directory.CreateDirectory(path);

        if (OperatingSystem.IsWindows())
        {
            EnsureWindowsDirectoryAcl(directory);
            return;
        }

        // Interactive menu-bar helper drops *.request files; root daemon writes status.json.
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
    }

    [SupportedOSPlatform("windows")]
    private static void EnsureWindowsDirectoryAcl(DirectoryInfo directory)
    {
        DirectorySecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            inherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            inherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Modify,
            inherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        directory.SetAccessControl(security);
    }
}
