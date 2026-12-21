using System.Diagnostics;
using System.Security.Cryptography;
using AssetBeeDrone.Infrastructure;

namespace AssetBeeDrone.Updating;

public interface IUpdateApplier
{
    Task ApplyAsync(UpdateManifest manifest, UpdatePackage package, CancellationToken cancellationToken);

    Task<string> DownloadAndVerifyAsync(
        UpdateManifest manifest,
        UpdatePackage package,
        CancellationToken cancellationToken);

    Task InstallDownloadedAsync(string packagePath, CancellationToken cancellationToken);
}

public sealed class UpdateApplier(
    HttpClient httpClient,
    IProcessRunner processRunner,
    IHostApplicationLifetime lifetime,
    ILogger<UpdateApplier> logger) : IUpdateApplier
{
    public const string HttpClientName = "AssetBeeDrone.AutoUpdate.Download";

    /// <summary>
    /// Linux StateDirectory path used for update payloads. Must not use the service's
    /// PrivateTmp, or the .deb disappears when systemd stops the unit mid-upgrade.
    /// </summary>
    internal const string LinuxUpdateRoot = "/var/lib/assetbee-drone/updates";

    public async Task ApplyAsync(
        UpdateManifest manifest,
        UpdatePackage package,
        CancellationToken cancellationToken)
    {
        string packagePath = await DownloadAndVerifyAsync(manifest, package, cancellationToken);
        await InstallDownloadedAsync(packagePath, cancellationToken);
    }

    public async Task<string> DownloadAndVerifyAsync(
        UpdateManifest manifest,
        UpdatePackage package,
        CancellationToken cancellationToken)
    {
        Uri downloadUri = ResolvePackageUri(manifest, package);
        string workDirectory = ResolveUpdateWorkDirectory(manifest.Version);
        Directory.CreateDirectory(workDirectory);
        string packagePath = Path.Combine(workDirectory, package.FileName);

        logger.LogInformation(
            "Downloading update {Version} package {FileName} from {Url}",
            manifest.Version,
            package.FileName,
            downloadUri);

        await DownloadAsync(downloadUri, packagePath, cancellationToken);
        VerifySha256(packagePath, package.Sha256);
        return packagePath;
    }

    public async Task InstallDownloadedAsync(string packagePath, CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Applying update via {FileName}; the service will restart after install",
            Path.GetFileName(packagePath));

        await InstallAsync(packagePath, cancellationToken);

        // Installer scripts stop/replace this process. Request a clean host shutdown
        // in case the package manager leaves us running briefly.
        lifetime.StopApplication();
    }

    internal static Uri ResolvePackageUri(UpdateManifest manifest, UpdatePackage package)
    {
        if (!string.IsNullOrWhiteSpace(package.Url))
        {
            if (!Uri.TryCreate(package.Url, UriKind.Absolute, out Uri? absolute))
            {
                throw new InvalidOperationException(
                    $"Package URL for {package.FileName} is not an absolute URI.");
            }

            return absolute;
        }

        string feedUrl = BuildConstants.UpdateFeedUrl;
        Uri manifestUri = UpdateFeedClient.ResolveManifestUri(feedUrl);
        return new Uri(manifestUri, package.FileName);
    }

    /// <summary>
    /// Directory for a verified update payload that must outlive this process.
    /// On Linux the service uses PrivateTmp, so Path.GetTempPath() is wiped on stop.
    /// </summary>
    internal static string ResolveUpdateWorkDirectory(string version)
    {
        string root;
        if (OperatingSystem.IsLinux())
        {
            root = LinuxUpdateRoot;
        }
        else if (OperatingSystem.IsMacOS())
        {
            root = Path.Combine("/var/tmp", "assetbee-drone", "updates");
        }
        else
        {
            root = Path.Combine(Path.GetTempPath(), "AssetBeeDrone", "updates");
        }

        return Path.Combine(root, version);
    }

    /// <summary>
    /// Builds argv for a transient systemd unit that runs outside this service's cgroup.
    /// Without that escape, prerm's <c>systemctl stop</c> kills dpkg/rpm mid-transaction and
    /// leaves the package in reinst-required (breaking subsequent apt installs).
    /// </summary>
    internal static string[] BuildSystemdRunInstallArguments(string fileName, params string[] installArguments)
    {
        // --no-block: return immediately so this service can stop.
        // --collect: drop the transient unit after it finishes.
        string[] prefix = ["--collect", "--no-block", fileName];
        return [.. prefix, .. installArguments];
    }

    private async Task DownloadAsync(
        Uri downloadUri,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await httpClient.GetAsync(
            downloadUri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using FileStream destination = new(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 82_000,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, cancellationToken);
    }

    private void VerifySha256(string packagePath, string expectedHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex))
        {
            throw new InvalidOperationException("Update package is missing a SHA-256 checksum.");
        }

        string normalizedExpected = expectedHex.Trim().Replace("-", string.Empty, StringComparison.Ordinal);
        using FileStream stream = File.OpenRead(packagePath);
        byte[] hash = SHA256.HashData(stream);
        string actual = Convert.ToHexString(hash);

        if (!actual.Equals(normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"SHA-256 mismatch for {Path.GetFileName(packagePath)}: " +
                $"expected {normalizedExpected}, actual {actual}.");
        }

        logger.LogDebug("SHA-256 verified for {PackagePath}", packagePath);
    }

    private async Task InstallAsync(string packagePath, CancellationToken cancellationToken)
    {
        string extension = Path.GetExtension(packagePath);

        if (extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
        {
            // Detach so msiexec can stop/replace this Windows Service.
            StartDetached("msiexec", [$"/i", packagePath, "/qn", "/norestart"]);
            return;
        }

        if (extension.Equals(".pkg", StringComparison.OrdinalIgnoreCase))
        {
            // Must run outside this LaunchDaemon: postinstall boots out com.assetbee.drone,
            // and launchd kills the job's process group, including a child installer.
            await StartMacPackageInstallAsync(packagePath, cancellationToken);
            return;
        }

        if (extension.Equals(".deb", StringComparison.OrdinalIgnoreCase))
        {
            // Must leave the service cgroup: prerm stops this unit and would kill an in-cgroup dpkg.
            StartLinuxPackageInstall("dpkg", ["-i", packagePath]);
            return;
        }

        if (extension.Equals(".rpm", StringComparison.OrdinalIgnoreCase))
        {
            StartLinuxPackageInstall("rpm", ["-Uvh", packagePath]);
            return;
        }

        throw new PlatformNotSupportedException(
            $"Unsupported update package type: {extension}");
    }

    private async Task StartMacPackageInstallAsync(string packagePath, CancellationToken cancellationToken)
    {
        string plistPath = Path.Combine(
            Path.GetDirectoryName(packagePath) ?? "/var/tmp",
            MacUpdateJobLabel + ".plist");
        await File.WriteAllTextAsync(plistPath, BuildMacUpdateJobPlist(packagePath), cancellationToken);

        // A job left loaded by an earlier update would make bootstrap fail.
        await processRunner.RunAsync(
            "launchctl",
            ["bootout", $"system/{MacUpdateJobLabel}"],
            TimeSpan.FromSeconds(30),
            cancellationToken);

        ProcessResult result = await processRunner.RunAsync(
            "launchctl",
            ["bootstrap", "system", plistPath],
            TimeSpan.FromSeconds(30),
            cancellationToken);
        EnsureSucceeded("launchctl bootstrap", result);
    }

    internal const string MacUpdateJobLabel = "com.assetbee.drone.update";

    /// <summary>
    /// One-shot launchd job that installs the .pkg independently of the service. If the
    /// install fails, the service (which exits cleanly after scheduling this) is restarted.
    /// </summary>
    internal static string BuildMacUpdateJobPlist(string packagePath)
    {
        const string script =
            "/usr/sbin/installer -pkg \"$1\" -target / || /bin/launchctl kickstart system/com.assetbee.drone; " +
            "/bin/launchctl bootout system/" + MacUpdateJobLabel;

        static string Xml(string value) => System.Security.SecurityElement.Escape(value);

        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Label</key>
              <string>{MacUpdateJobLabel}</string>
              <key>ProgramArguments</key>
              <array>
                <string>/bin/sh</string>
                <string>-c</string>
                <string>{Xml(script)}</string>
                <string>sh</string>
                <string>{Xml(packagePath)}</string>
              </array>
              <key>RunAtLoad</key>
              <true/>
              <key>LaunchOnlyOnce</key>
              <true/>
              <key>StandardOutPath</key>
              <string>/var/log/assetbee-drone-update.log</string>
              <key>StandardErrorPath</key>
              <string>/var/log/assetbee-drone-update.log</string>
            </dict>
            </plist>
            """;
    }

    private void StartLinuxPackageInstall(string packageManager, IReadOnlyList<string> arguments)
    {
        if (HasExecutable("systemd-run"))
        {
            StartDetached(
                "systemd-run",
                BuildSystemdRunInstallArguments(packageManager, [.. arguments]));
            return;
        }

        // Last resort: still detach from this process tree. Without systemd-run the
        // package manager may remain in the service cgroup and get killed on stop.
        logger.LogWarning(
            "systemd-run not found; starting {PackageManager} in-process cgroup. " +
            "Self-update may leave the package broken if the service is stopped mid-install.",
            packageManager);
        StartDetached(packageManager, arguments);
    }

    private static void EnsureSucceeded(string tool, ProcessResult result)
    {
        if (result.Succeeded)
        {
            return;
        }

        string detail = string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : result.StandardError;
        throw new InvalidOperationException(
            $"{tool} failed with exit code {result.ExitCode}: {detail.Trim()}");
    }

    private static bool HasExecutable(string name)
    {
        if (Path.IsPathRooted(name) && File.Exists(name))
        {
            return true;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        foreach (string directory in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static void StartDetached(string fileName, IReadOnlyList<string> arguments)
    {
        using Process process = new();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start {fileName}.");
        }
    }
}
