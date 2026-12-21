using System.Globalization;
using System.Text.Json;
using AssetBeeDrone.Configuration;
using AssetBeeDrone.Infrastructure;
using AssetBeeDrone.Models;
using Microsoft.Extensions.Options;

namespace AssetBeeDrone.Collectors.MacOS;

public sealed class MacOsInventoryCollector(
    IProcessRunner processRunner,
    TimeProvider timeProvider,
    IOptions<DroneOptions> options,
    string fileVaultRecoveryKeyPath = FileVaultRecoveryKeyStore.DefaultPath)
    : InventoryCollectorBase, IDeviceInventoryCollector
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);
    private readonly DroneOptions _options = options.Value;

    public async Task<DeviceInventory> CollectAsync(CancellationToken cancellationToken)
    {
        Task<ProcessResult> hardwareTask = processRunner.RunAsync(
            "system_profiler", ["SPHardwareDataType", "-json"], ProbeTimeout, cancellationToken);
        Task<ProbeValue<OperatingSystemInfo>> operatingSystemTask =
            CollectOperatingSystemAsync(cancellationToken);
        Task<ProbeValue<MemoryInfo>> memoryTask = CollectMemoryAsync(cancellationToken);
        Task<ProbeValue<IReadOnlyList<EncryptionVolume>>> encryptionTask =
            CollectEncryptionAsync(cancellationToken);
        Task<ProbeValue<DomainWorkspaceInfo>> domainTask = CollectDomainAsync(cancellationToken);
        Task<ProbeValue<IReadOnlyList<AntivirusInfo>>> antivirusTask =
            CollectAntivirusAsync(cancellationToken);
        Task<ProbeValue<UpdateInventory>> updatesTask = CollectUpdatesAsync(cancellationToken);
        Task<ProbeValue<SbomInventory>> sbomTask = SbomCollector.CollectMacOsAsync(
            processRunner, timeProvider, _options.IncludeSbom, cancellationToken);

        await Task.WhenAll(
            hardwareTask,
            operatingSystemTask,
            memoryTask,
            encryptionTask,
            domainTask,
            antivirusTask,
            updatesTask,
            sbomTask);
        (ProbeValue<string> serial, ProbeValue<CpuInfo> cpu, ProbeValue<string> model) =
            ParseHardware(await hardwareTask);

        return new DeviceInventory(
            "1.0",
            timeProvider.GetUtcNow(),
            "macos",
            ProbeValue<string>.Available(Environment.MachineName),
            serial,
            AvailableCamelCaseIdentifier("Apple Inc.", "System manufacturer was unavailable."),
            model,
            await operatingSystemTask,
            cpu,
            await memoryTask,
            CollectMountedDisks(),
            await encryptionTask,
            await domainTask,
            CollectLoginProviders(),
            await antivirusTask,
            await updatesTask,
            await sbomTask);
    }

    private async Task<ProbeValue<OperatingSystemInfo>> CollectOperatingSystemAsync(
        CancellationToken cancellationToken)
    {
        ProcessResult nameResult = await processRunner.RunAsync(
            "sw_vers", ["-productName"], ProbeTimeout, cancellationToken);
        ProcessResult versionResult = await processRunner.RunAsync(
            "sw_vers", ["-productVersion"], ProbeTimeout, cancellationToken);
        ProcessResult buildResult = await processRunner.RunAsync(
            "sw_vers", ["-buildVersion"], ProbeTimeout, cancellationToken);
        ProcessResult kernelResult = await processRunner.RunAsync(
            "uname", ["-r"], ProbeTimeout, cancellationToken);

        if (!nameResult.Succeeded && !versionResult.Succeeded)
        {
            return ProbeValue<OperatingSystemInfo>.Unavailable("sw_vers is unavailable.");
        }

        string name = nameResult.Succeeded ? nameResult.StandardOutput.Trim() : "macOS";
        string version = versionResult.Succeeded ? versionResult.StandardOutput.Trim() : "Unknown";
        string? build = buildResult.Succeeded ? buildResult.StandardOutput.Trim() : null;
        string? kernel = kernelResult.Succeeded ? kernelResult.StandardOutput.Trim() : null;

        return ProbeValue<OperatingSystemInfo>.Available(new OperatingSystemInfo(
            name,
            version,
            DisplayVersion: version,
            Build: build,
            Kernel: kernel));
    }

    private async Task<ProbeValue<UpdateInventory>> CollectUpdatesAsync(
        CancellationToken cancellationToken)
    {
        List<SoftwareUpdate> available = await CollectAvailableSoftwareUpdatesAsync(cancellationToken);
        List<SoftwareUpdate> installed = await CollectInstalledSoftwareUpdatesAsync(cancellationToken);

        if (available.Count == 0 && installed.Count == 0)
        {
            return ProbeValue<UpdateInventory>.Unavailable(
                "softwareupdate history/list was unavailable.");
        }

        return ProbeValue<UpdateInventory>.Available(new UpdateInventory(installed, available));
    }

    private async Task<List<SoftwareUpdate>> CollectAvailableSoftwareUpdatesAsync(
        CancellationToken cancellationToken)
    {
        ProcessResult result = await processRunner.RunAsync(
            "softwareupdate", ["-l"], TimeSpan.FromSeconds(90), cancellationToken);
        if (!result.Succeeded && string.IsNullOrWhiteSpace(result.StandardOutput) &&
            string.IsNullOrWhiteSpace(result.StandardError))
        {
            return [];
        }

        string output = string.IsNullOrWhiteSpace(result.StandardOutput)
            ? result.StandardError
            : result.StandardOutput;
        List<SoftwareUpdate> updates = [];
        foreach (string line in output.Split('\n'))
        {
            string trimmed = line.Trim();
            const string labelPrefix = "* Label:";
            const string labelPrefixAlt = "Label:";
            string? label = null;
            if (trimmed.StartsWith(labelPrefix, StringComparison.OrdinalIgnoreCase))
            {
                label = trimmed[labelPrefix.Length..].Trim();
            }
            else if (trimmed.StartsWith(labelPrefixAlt, StringComparison.OrdinalIgnoreCase))
            {
                label = trimmed[labelPrefixAlt.Length..].Trim();
            }

            if (!string.IsNullOrWhiteSpace(label))
            {
                updates.Add(new SoftwareUpdate(label, label, "softwareupdate"));
            }
        }

        return updates;
    }

    private async Task<List<SoftwareUpdate>> CollectInstalledSoftwareUpdatesAsync(
        CancellationToken cancellationToken)
    {
        ProcessResult result = await processRunner.RunAsync(
            "softwareupdate", ["--history"], ProbeTimeout, cancellationToken);
        if (!result.Succeeded)
        {
            return [];
        }

        List<SoftwareUpdate> updates = [];
        foreach (string line in result.StandardOutput.Split('\n',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("Display Name", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            DateTimeOffset? installedAt = null;
            string title = line;
            if (parts.Length >= 3 &&
                DateTime.TryParse($"{parts[^2]} {parts[^1]}", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal,
                    out DateTime parsed))
            {
                installedAt = parsed;
                title = string.Join(' ', parts[..^2]);
            }

            updates.Add(new SoftwareUpdate(title, title, "softwareupdate", installedAt));
        }

        return updates.Take(50).ToList();
    }

    private static (ProbeValue<string> Serial, ProbeValue<CpuInfo> Cpu, ProbeValue<string> Model)
        ParseHardware(ProcessResult result)
    {
        if (!result.Succeeded)
        {
            return (
                ProbeValue<string>.Unavailable("system_profiler is unavailable."),
                ProbeValue<CpuInfo>.Unavailable("system_profiler is unavailable."),
                ProbeValue<string>.Unavailable("system_profiler is unavailable."));
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
            JsonElement item = document.RootElement.GetProperty("SPHardwareDataType")[0];
            string? serial = GetString(item, "serial_number");
            string cpuModel = GetString(item, "chip_type") ??
                              GetString(item, "cpu_type") ??
                              GetString(item, "machine_model") ??
                              "Unknown";
            string? sku = GetString(item, "machine_model") ?? GetString(item, "model_number");
            int logical = GetInt32(item, "number_processors") ?? Environment.ProcessorCount;
            int? cores = GetInt32(item, "total_number_cores");
            return (
                string.IsNullOrWhiteSpace(serial)
                    ? ProbeValue<string>.Unavailable("A hardware serial number was not returned.")
                    : ProbeValue<string>.Available(serial),
                ProbeValue<CpuInfo>.Available(new CpuInfo(cpuModel, logical, cores)),
                AvailableCamelCaseIdentifier(sku, "System SKU / machine model was not returned."));
        }
        catch (JsonException)
        {
            return (
                ProbeValue<string>.Error("system_profiler returned invalid JSON."),
                ProbeValue<CpuInfo>.Error("system_profiler returned invalid JSON."),
                ProbeValue<string>.Error("system_profiler returned invalid JSON."));
        }
    }

    private async Task<ProbeValue<MemoryInfo>> CollectMemoryAsync(CancellationToken cancellationToken)
    {
        ProcessResult result = await processRunner.RunAsync(
            "sysctl", ["-n", "hw.memsize"], ProbeTimeout, cancellationToken);
        return result.Succeeded &&
               ulong.TryParse(result.StandardOutput.Trim(), NumberStyles.None,
                   CultureInfo.InvariantCulture, out ulong bytes)
            ? ProbeValue<MemoryInfo>.Available(new MemoryInfo(bytes))
            : ProbeValue<MemoryInfo>.Unavailable("hw.memsize was not returned.");
    }

    private async Task<ProbeValue<IReadOnlyList<EncryptionVolume>>> CollectEncryptionAsync(
        CancellationToken cancellationToken)
    {
        ProcessResult result = await processRunner.RunAsync(
            "fdesetup", ["status"], ProbeTimeout, cancellationToken);
        if (!result.Succeeded)
        {
            return ProbeValue<IReadOnlyList<EncryptionVolume>>.Unavailable(
                "FileVault status could not be read.");
        }

        bool? enabled = MacOsFileVaultService.ParseEnabled(result.StandardOutput);
        string state = enabled switch
        {
            true => "encrypted",
            false => "not encrypted",
            null => "unknown"
        };
        if (enabled != true)
        {
            return ProbeValue<IReadOnlyList<EncryptionVolume>>.Available(
                [new EncryptionVolume("/", "FileVault", state, ProtectionStatus: enabled == false ? "Off" : null)]);
        }

        // macOS cannot reveal an existing recovery key; only a key Drone captured by rotation
        // can be reported. Drop it once the Mac no longer has a personal key (removed or replaced
        // by an institutional key).
        ProcessResult personal = await processRunner.RunAsync(
            "fdesetup", ["haspersonalrecoverykey"], ProbeTimeout, cancellationToken);
        bool hasPersonalKey = !personal.Succeeded ||
                              !personal.StandardOutput.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
        FileVaultRecoveryKeyRecord? stored = hasPersonalKey
            ? FileVaultRecoveryKeyStore.TryRead(fileVaultRecoveryKeyPath)
            : null;
        if (stored is null)
        {
            return ProbeValue<IReadOnlyList<EncryptionVolume>>.Available(
                [new EncryptionVolume("/", "FileVault", state, ProtectionStatus: "On")]);
        }

        return ProbeValue<IReadOnlyList<EncryptionVolume>>.Available(
        [
            new EncryptionVolume(
                "/",
                "FileVault",
                state,
                [stored.RecoveryKey],
                [new BitLockerKeyProtector("FileVaultPersonalRecoveryKey", stored.RecoveryKey)],
                "On")
        ]);
    }

    private async Task<ProbeValue<DomainWorkspaceInfo>> CollectDomainAsync(
        CancellationToken cancellationToken)
    {
        ProcessResult activeDirectory = await processRunner.RunAsync(
            "dsconfigad", ["-show"], ProbeTimeout, cancellationToken);
        string? domain = activeDirectory.Succeeded
            ? ExtractValue(activeDirectory.StandardOutput, "Active Directory Domain")
            : null;

        ProcessResult enrollment = await processRunner.RunAsync(
            "profiles", ["status", "-type", "enrollment"], ProbeTimeout, cancellationToken);
        bool enrolled = enrollment.Succeeded &&
                        (enrollment.StandardOutput.Contains("Enrolled via DEP: Yes",
                             StringComparison.OrdinalIgnoreCase) ||
                         enrollment.StandardOutput.Contains("MDM enrollment: Yes",
                             StringComparison.OrdinalIgnoreCase));
        string? workspace = enrolled ? "Apple MDM" : null;
        return ProbeValue<DomainWorkspaceInfo>.Available(
            new DomainWorkspaceInfo(domain, domain is not null, workspace, enrolled));
    }

    private static ProbeValue<IReadOnlyList<LoginProviderInfo>> CollectLoginProviders()
    {
        List<LoginProviderInfo> providers =
            [new("macOS LoginWindow", "available", "Built-in macOS sign-in")];
        AddIfExists(providers, "Jamf Connect", "/Applications/Jamf Connect.app");
        AddIfExists(providers, "XCreds", "/Applications/XCreds.app");
        AddIfExists(providers, "NoMAD Login", "/Library/Security/SecurityAgentPlugins/NoMADLoginAD.bundle");
        return ProbeValue<IReadOnlyList<LoginProviderInfo>>.Available(providers);
    }

    private async Task<ProbeValue<IReadOnlyList<AntivirusInfo>>> CollectAntivirusAsync(
        CancellationToken cancellationToken)
    {
        List<AntivirusInfo> products = [];
        ProcessResult gatekeeper = await processRunner.RunAsync(
            "spctl", ["--status"], ProbeTimeout, cancellationToken);
        if (gatekeeper.Succeeded)
        {
            bool enabled = gatekeeper.StandardOutput.Contains("enabled",
                StringComparison.OrdinalIgnoreCase);
            products.Add(new AntivirusInfo(
                "Gatekeeper", enabled ? "enabled" : "disabled", enabled));
        }

        ProcessResult xprotect = await processRunner.RunAsync(
            "pkgutil", ["--pkg-info", "com.apple.pkg.XProtectPlistConfigData"],
            ProbeTimeout, cancellationToken);
        if (xprotect.Succeeded)
        {
            products.Add(new AntivirusInfo(
                "XProtect",
                "installed",
                true,
                Detail: ExtractValue(xprotect.StandardOutput, "version")));
        }

        HashSet<string> appleTools = [];
        foreach ((string name, string path) in MacOsSecurityProducts.AppleMalwareRemovalTools)
        {
            if (Directory.Exists(path) && appleTools.Add(name))
            {
                string? version = await ReadAppVersionAsync(path, cancellationToken);
                products.Add(new AntivirusInfo(
                    name, "installed", true, Detail: version is null ? path : $"{path} {version}"));
            }
        }

        products.AddRange(await CollectThirdPartySecurityProductsAsync(cancellationToken));

        return new ProbeValue<IReadOnlyList<AntivirusInfo>>(
            ProbeStatus.Available,
            products,
            products.Count == 0 ? "No recognized security product was detected." : null);
    }

    private static void AddIfExists(List<LoginProviderInfo> providers, string name, string path)
    {
        if (Directory.Exists(path) || File.Exists(path))
        {
            providers.Add(new LoginProviderInfo(name, "installed", path));
        }
    }

    private sealed class SecurityFinding
    {
        public string State { get; set; } = "installed";
        public bool? Enabled { get; set; }

        // First example per evidence kind plus a count of the rest: suites register dozens
        // of launchd jobs and plists, and the API rejects details over 1000 characters.
        public List<(string Kind, string Example, int More)> Evidence { get; } = [];

        public void Add(string kind, string detail)
        {
            int index = Evidence.FindIndex(e => e.Kind == kind);
            if (index < 0)
            {
                Evidence.Add((kind, detail, 0));
            }
            else if (Evidence[index].Example != detail)
            {
                Evidence[index] = Evidence[index] with { More = Evidence[index].More + 1 };
            }
        }

        public string Detail()
        {
            string detail = string.Join("; ", Evidence.Select(e =>
                e.More == 0 ? e.Example : $"{e.Example} (+{e.More} more)"));
            return detail.Length <= MaxSecurityDetailLength
                ? detail
                : detail[..(MaxSecurityDetailLength - 3)] + "...";
        }
    }

    internal const int MaxSecurityDetailLength = 1000;

    // Strongest evidence wins: an Endpoint Security extension's own state, then a running
    // launchd job, then mere presence on disk.
    private static int StateRank(string state) => state switch
    {
        "enabled" => 3,
        "disabled" => 2,
        "running" => 1,
        _ => 0
    };

    private async Task<IEnumerable<AntivirusInfo>> CollectThirdPartySecurityProductsAsync(
        CancellationToken cancellationToken)
    {
        Dictionary<string, SecurityFinding> found = new(StringComparer.OrdinalIgnoreCase);

        void Note(string name, string kind, string detail, string state = "installed", bool? enabled = null)
        {
            if (!found.TryGetValue(name, out SecurityFinding? finding))
            {
                finding = new SecurityFinding();
                found[name] = finding;
            }

            finding.Add(kind, detail);

            if (StateRank(state) > StateRank(finding.State))
            {
                finding.State = state;
                finding.Enabled = enabled;
            }
        }

        ProcessResult extensions = await processRunner.RunAsync(
            "systemextensionsctl", ["list"], ProbeTimeout, cancellationToken);
        if (extensions.Succeeded)
        {
            foreach (MacOsSecurityProducts.EndpointSecurityExtension extension in
                     MacOsSecurityProducts.ParseEndpointSecurityExtensions(extensions.StandardOutput))
            {
                if (MacOsSecurityProducts.IsApple(extension.BundleId))
                {
                    continue;
                }

                string name = MacOsSecurityProducts.MatchBundleId(extension.BundleId, isExtension: true)?.Name
                              ?? (string.IsNullOrWhiteSpace(extension.DisplayName)
                                  ? extension.BundleId
                                  : extension.DisplayName);
                Note(
                    name,
                    "extension",
                    $"Endpoint Security extension {extension.BundleId}" +
                    (extension.Version is null ? string.Empty : $" {extension.Version}"),
                    extension.Enabled ? "enabled" : "disabled",
                    extension.Enabled);
            }
        }

        ProcessResult launchctl = await processRunner.RunAsync(
            "launchctl", ["list"], ProbeTimeout, cancellationToken);
        if (launchctl.Succeeded)
        {
            foreach ((string label, bool running) in
                     MacOsSecurityProducts.ParseLaunchctlList(launchctl.StandardOutput))
            {
                if (running && MacOsSecurityProducts.MatchBundleId(label) is { } product)
                {
                    Note(product.Name, "launchd", $"launchd job {label}", "running", true);
                }
            }
        }

        foreach (string directory in (string[])["/Library/LaunchDaemons", "/Library/LaunchAgents"])
        {
            foreach (string plist in EnumerateFilesSafe(directory, "*.plist"))
            {
                string label = Path.GetFileNameWithoutExtension(plist);
                if (MacOsSecurityProducts.MatchBundleId(label) is { } product)
                {
                    Note(product.Name, "plist", $"{directory}/{label}.plist");
                }
            }
        }

        ProcessResult packages = await processRunner.RunAsync(
            "pkgutil", ["--pkgs"], ProbeTimeout, cancellationToken);
        if (packages.Succeeded)
        {
            HashSet<string> reported = new(StringComparer.OrdinalIgnoreCase);
            foreach (string packageId in packages.StandardOutput.Split('\n'))
            {
                string id = packageId.Trim();
                // One receipt per product is enough evidence; suites install dozens.
                if (id.Length > 0 &&
                    MacOsSecurityProducts.MatchBundleId(id) is { } product &&
                    reported.Add(product.Name))
                {
                    Note(product.Name, "package", $"package {id}");
                }
            }
        }

        // First install location per product: name matches in the usual folders, then exact paths.
        Dictionary<string, string> installPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (string root in MacOsSecurityProducts.KeywordSearchRoots)
        {
            foreach (string entry in EnumerateEntriesSafe(root))
            {
                if (MacOsSecurityProducts.MatchName(Path.GetFileName(entry)) is { } product)
                {
                    installPaths.TryAdd(product.Name, $"{root}/{Path.GetFileName(entry)}");
                }
            }
        }

        foreach (MacOsSecurityProducts.Product product in MacOsSecurityProducts.Catalog)
        {
            if (installPaths.ContainsKey(product.Name))
            {
                continue;
            }

            string? path = product.Paths?.FirstOrDefault(
                candidate => Directory.Exists(candidate) || File.Exists(candidate));
            if (path is not null)
            {
                installPaths[product.Name] = path;
            }
        }

        foreach ((string name, string path) in installPaths)
        {
            string? version = path.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? await ReadAppVersionAsync(path, cancellationToken)
                : null;
            Note(name, "path", version is null ? path : $"{path} {version}");
        }

        return found.Select(entry => new AntivirusInfo(
            entry.Key,
            entry.Value.State,
            entry.Value.Enabled,
            Detail: entry.Value.Detail()));
    }

    private static IEnumerable<string> EnumerateEntriesSafe(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.GetFileSystemEntries(directory)
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> EnumerateFilesSafe(string directory, string pattern)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, pattern)
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task<string?> ReadAppVersionAsync(string appPath, CancellationToken cancellationToken)
    {
        ProcessResult result = await processRunner.RunAsync(
            "plutil",
            ["-extract", "CFBundleShortVersionString", "raw", "-o", "-", Path.Combine(appPath, "Contents", "Info.plist")],
            ProbeTimeout,
            cancellationToken);
        string version = result.StandardOutput.Trim();
        return result.Succeeded && version.Length > 0 ? version : null;
    }

    private static string? ExtractValue(string content, string key)
    {
        string? line = content.Split('\n')
            .FirstOrDefault(value => value.TrimStart()
                .StartsWith(key + ":", StringComparison.OrdinalIgnoreCase));
        return line?.Split(':', 2)[1].Trim();
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) ? value.ToString() : null;

    private static int? GetInt32(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) &&
        int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture,
            out int result)
            ? result
            : null;
}
