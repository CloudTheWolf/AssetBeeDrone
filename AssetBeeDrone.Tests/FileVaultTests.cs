using AssetBeeDrone.Collectors.MacOS;
using AssetBeeDrone.Configuration;
using AssetBeeDrone.Infrastructure;
using AssetBeeDrone.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AssetBeeDrone.Tests;

public sealed class FileVaultTests : IDisposable
{
    private const string RecoveryKey = "ABCD-EFGH-IJKL-MNOP-QRST-UVWX";
    private readonly string _directory = Directory.CreateTempSubdirectory("assetbee-filevault-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void ParseRecoveryKey_reads_fdesetup_output_plist()
    {
        string plist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
              <key>EnabledUser</key>
              <string>alice</string>
              <key>RecoveryKey</key>
              <string>{RecoveryKey}</string>
            </dict>
            </plist>
            """;

        Assert.Equal(RecoveryKey, MacOsFileVaultService.ParseRecoveryKey(plist));
        Assert.Null(MacOsFileVaultService.ParseRecoveryKey("<plist><dict/></plist>"));
    }

    [Fact]
    public async Task HandleRequestFile_rotates_key_stores_it_and_deletes_credentials()
    {
        (string requestPath, string credentialsPath, string keyPath) = CreateRequest();
        List<string> commands = [];
        FakeProcessRunner runner = new((file, arguments) =>
        {
            commands.Add(file);
            return file switch
            {
                "/usr/bin/stat" => new ProcessResult(0, "501 600 Regular File\n", string.Empty),
                "/bin/sh" => new ProcessResult(0,
                    $"<dict><key>RecoveryKey</key><string>{RecoveryKey}</string></dict>", string.Empty),
                _ => new ProcessResult(1, string.Empty, "unexpected")
            };
        });
        MacOsFileVaultService service = CreateService(runner, keyPath);

        bool? saved = await service.HandleRequestFileAsync(requestPath, CancellationToken.None);

        Assert.True(saved);
        Assert.Equal(RecoveryKey, FileVaultRecoveryKeyStore.TryRead(keyPath)?.RecoveryKey);
        Assert.False(File.Exists(credentialsPath));
        Assert.False(File.Exists(requestPath));
        Assert.Contains("/bin/sh", commands);
        Assert.True(service.GetSnapshot().KeyStored);
        Assert.StartsWith("FileVault recovery key saved.", service.GetSnapshot().LastResult);
        Assert.True(service.GetSnapshot().LastResultSucceeded);
    }

    [Fact]
    public async Task HandleRequestFile_rejects_credentials_owned_by_another_user()
    {
        (string requestPath, string credentialsPath, string keyPath) = CreateRequest();
        FakeProcessRunner runner = new((file, arguments) => (file, arguments[^1]) switch
        {
            ("/usr/bin/stat", string path) when path == requestPath =>
                new ProcessResult(0, "502 644 Regular File\n", string.Empty),
            ("/usr/bin/stat", _) => new ProcessResult(0, "501 600 Regular File\n", string.Empty),
            _ => throw new InvalidOperationException("fdesetup must not run for a rejected request.")
        });
        MacOsFileVaultService service = CreateService(runner, keyPath);

        bool? saved = await service.HandleRequestFileAsync(requestPath, CancellationToken.None);

        Assert.False(saved);
        Assert.Null(FileVaultRecoveryKeyStore.TryRead(keyPath));
        Assert.False(File.Exists(credentialsPath));
        Assert.Equal("Credentials file owner does not match the request.", service.GetSnapshot().LastResult);
        Assert.False(service.GetSnapshot().LastResultSucceeded);
    }

    [Fact]
    public async Task Mac_collector_reports_stored_recovery_key_while_personal_key_exists()
    {
        string keyPath = Path.Combine(_directory, "filevault-recovery.json");
        FileVaultRecoveryKeyStore.Write(
            new FileVaultRecoveryKeyRecord(RecoveryKey, DateTimeOffset.Parse("2026-01-01T00:00:00Z")),
            keyPath);

        EncryptionVolume withKey = await CollectFileVaultAsync(keyPath, hasPersonalKey: "true");
        Assert.Equal("encrypted", withKey.State);
        Assert.Equal([RecoveryKey], withKey.RecoveryKeys);
        Assert.Equal(RecoveryKey, withKey.KeyProtectors!.Single().RecoveryKey);

        EncryptionVolume replaced = await CollectFileVaultAsync(keyPath, hasPersonalKey: "false");
        Assert.Null(replaced.RecoveryKeys);
    }

    private async Task<EncryptionVolume> CollectFileVaultAsync(string keyPath, string hasPersonalKey)
    {
        FakeProcessRunner runner = new((file, arguments) => (file, string.Join(' ', arguments)) switch
        {
            ("fdesetup", "status") => new ProcessResult(0, "FileVault is On.\n", string.Empty),
            ("fdesetup", "haspersonalrecoverykey") => new ProcessResult(0, hasPersonalKey + "\n", string.Empty),
            _ => new ProcessResult(1, string.Empty, $"{file} unavailable")
        });
        DeviceInventory inventory = await new MacOsInventoryCollector(
                runner,
                TimeProvider.System,
                Options.Create(new DroneOptions { IncludeSbom = false }),
                keyPath)
            .CollectAsync(CancellationToken.None);
        return inventory.DiskEncryption.Value!.Single();
    }

    private (string RequestPath, string CredentialsPath, string KeyPath) CreateRequest()
    {
        string credentialsPath = Path.Combine(_directory, "credentials.plist");
        File.WriteAllText(credentialsPath, "<plist/>");
        string requestPath = Path.Combine(_directory, "filevault.request");
        File.WriteAllText(requestPath, $$"""{"credentialsPath":"{{credentialsPath.Replace("\\", "\\\\")}}"}""");
        return (requestPath, credentialsPath, Path.Combine(_directory, "filevault-recovery.json"));
    }

    private static MacOsFileVaultService CreateService(IProcessRunner runner, string keyPath) =>
        new(runner, TimeProvider.System, NullLogger<MacOsFileVaultService>.Instance, keyPath);

    private sealed class FakeProcessRunner(
        Func<string, IReadOnlyList<string>, ProcessResult> handler) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string fileName,
            IEnumerable<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken) =>
            Task.FromResult(handler(fileName, arguments.ToArray()));
    }
}
