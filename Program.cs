using AssetBeeDrone.Collectors;
using AssetBeeDrone.Collectors.Linux;
using AssetBeeDrone.Collectors.MacOS;
using AssetBeeDrone.Collectors.Windows;
using AssetBeeDrone.Configuration;
using AssetBeeDrone.Infrastructure;
using AssetBeeDrone.Reporting;
using AssetBeeDrone.Services;
using AssetBeeDrone.Updating;
using Microsoft.Extensions.Options;

string[] hostArgs = ApplyDebugFlag(args);
// appsettings.json lives next to the binary on every platform; the default content root
// is the working directory, which is not the install dir when run outside launchd/systemd.
HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = hostArgs,
    ContentRootPath = AppContext.BaseDirectory
});

builder.Services
    .AddOptions<DroneOptions>()
    .Bind(builder.Configuration.GetSection(DroneOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<DroneOptions>, DroneOptionsValidator>();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IProcessRunner, ProcessRunner>();
builder.Services.AddSingleton<ISystemEventLogger, SystemEventLogger>();
builder.Services.AddSingleton<IAssetClassificationService, AssetClassificationService>();
builder.Services.AddSingleton<IDeviceInventoryCollector>(_ =>
{
    if (OperatingSystem.IsWindows())
    {
        return ActivatorUtilities.CreateInstance<WindowsInventoryCollector>(_);
    }

    if (OperatingSystem.IsLinux())
    {
        return ActivatorUtilities.CreateInstance<LinuxInventoryCollector>(_);
    }

    if (OperatingSystem.IsMacOS())
    {
        return ActivatorUtilities.CreateInstance<MacOsInventoryCollector>(_);
    }

    throw new PlatformNotSupportedException("AssetBee Drone supports Windows, Linux, and macOS.");
});

builder.Services.AddHttpClient<IInventoryReporter, HttpInventoryReporter>((services, client) =>
{
    DroneOptions options = services.GetRequiredService<IOptions<DroneOptions>>().Value;
    client.BaseAddress = options.Endpoint;
    client.Timeout = options.RequestTimeout;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AssetBee-Drone/1.0");
});
builder.Services.AddHttpClient<IDroneSettingsClient, HttpDroneSettingsClient>((services, client) =>
{
    DroneOptions options = services.GetRequiredService<IOptions<DroneOptions>>().Value;
    client.BaseAddress = options.Endpoint;
    client.Timeout = options.RequestTimeout;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AssetBee-Drone/1.0");
});
builder.Services.AddHttpClient<IDroneCommandClient, HttpDroneCommandClient>((services, client) =>
{
    DroneOptions options = services.GetRequiredService<IOptions<DroneOptions>>().Value;
    client.BaseAddress = options.Endpoint;
    client.Timeout = options.RequestTimeout;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AssetBee-Drone/1.0");
});
builder.Services.AddHttpClient(CloudDiskEncryptionProbe.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(2);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AssetBee-Drone/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    UseProxy = false,
    ConnectTimeout = TimeSpan.FromSeconds(1)
});
builder.Services.AddHttpClient(WindowsPackageInstaller.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromMinutes(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AssetBee-Drone/1.0");
});
builder.Services.AddSingleton<CloudDiskEncryptionProbe>(services =>
{
    IHttpClientFactory factory = services.GetRequiredService<IHttpClientFactory>();
    return new CloudDiskEncryptionProbe(
        factory.CreateClient(CloudDiskEncryptionProbe.HttpClientName),
        services.GetRequiredService<TimeProvider>());
});
if (OperatingSystem.IsWindows())
{
    builder.Services.AddSingleton<IBitLockerStatusService, WindowsBitLockerStatusService>();
    builder.Services.AddSingleton<IBitLockerRemediationService, WindowsBitLockerRemediationService>();
    builder.Services.AddSingleton<IDeviceIdentityProbe, WindowsDeviceIdentityProbe>();
    builder.Services.AddSingleton<IPackageInstaller, WindowsPackageInstaller>();
    builder.Services.AddHostedService<CommandWorker>();
}
else
{
    builder.Services.AddSingleton<IBitLockerStatusService, UnsupportedBitLockerStatusService>();
    builder.Services.AddSingleton<IBitLockerRemediationService, UnsupportedBitLockerRemediationService>();
    builder.Services.AddSingleton<IDeviceIdentityProbe, UnsupportedDeviceIdentityProbe>();
    builder.Services.AddSingleton<IPackageInstaller, UnsupportedPackageInstaller>();
}

builder.Services.AddSingleton<InventoryWorker>();
builder.Services.AddSingleton<IInventorySyncController>(services =>
    services.GetRequiredService<InventoryWorker>());
builder.Services.AddHostedService(services => services.GetRequiredService<InventoryWorker>());

if (!string.IsNullOrWhiteSpace(BuildConstants.UpdateFeedUrl))
{
    builder.Services.AddHttpClient(UpdateFeedClient.HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromMinutes(2);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AssetBee-Drone/1.0");
    });
    builder.Services.AddHttpClient(UpdateApplier.HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromMinutes(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AssetBee-Drone/1.0");
    });
    builder.Services.AddSingleton<IUpdateFeedClient>(services =>
    {
        IHttpClientFactory factory = services.GetRequiredService<IHttpClientFactory>();
        return new UpdateFeedClient(
            factory.CreateClient(UpdateFeedClient.HttpClientName),
            services.GetRequiredService<ILogger<UpdateFeedClient>>());
    });
    builder.Services.AddSingleton<IUpdateApplier>(services =>
    {
        IHttpClientFactory factory = services.GetRequiredService<IHttpClientFactory>();
        return new UpdateApplier(
            factory.CreateClient(UpdateApplier.HttpClientName),
            services.GetRequiredService<IProcessRunner>(),
            services.GetRequiredService<IHostApplicationLifetime>(),
            services.GetRequiredService<ILogger<UpdateApplier>>());
    });
    builder.Services.AddSingleton<IUpdateCoordinator, UpdateCoordinator>();
    builder.Services.AddSingleton<UpdateWorker>();
    builder.Services.AddSingleton<IUpdateCheckController>(services =>
        services.GetRequiredService<UpdateWorker>());
    builder.Services.AddHostedService(services => services.GetRequiredService<UpdateWorker>());
}

if (OperatingSystem.IsWindows())
{
    builder.Services.AddWindowsService(options => options.ServiceName = "AssetBee Drone");
}

if (OperatingSystem.IsMacOS())
{
    builder.Services.AddSingleton(services => new MacOsFileVaultService(
        services.GetRequiredService<IProcessRunner>(),
        services.GetRequiredService<TimeProvider>(),
        services.GetRequiredService<ILogger<MacOsFileVaultService>>()));
}

if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
{
    // File IPC for the notification-area / menu-bar companion (Windows tray or macOS status item).
    builder.Services.AddHostedService(services =>
        new TrayFileIpcServer(
            services.GetRequiredService<IInventorySyncController>(),
            services.GetService<IUpdateCoordinator>(),
            services.GetService<IUpdateCheckController>(),
            services.GetRequiredService<IBitLockerStatusService>(),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<TrayFileIpcServer>>(),
            services.GetService<MacOsFileVaultService>()));
}
else if (OperatingSystem.IsLinux())
{
    builder.Services.AddSystemd();
}

IHost host = builder.Build();
LogSettingsSource(host, builder);
await host.RunAsync();

static void LogSettingsSource(IHost host, HostApplicationBuilder builder)
{
    ILogger logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AssetBeeDrone");
    string settingsPath = Path.Combine(builder.Environment.ContentRootPath, "appsettings.json");
    string? endpoint = builder.Configuration[$"{DroneOptions.SectionName}:Endpoint"];
    if (!File.Exists(settingsPath))
    {
        logger.LogWarning(
            "No settings file at {SettingsPath}; inventory endpoint falls back to the built-in default",
            settingsPath);
    }
    else if (string.IsNullOrWhiteSpace(endpoint))
    {
        logger.LogWarning(
            "{SettingsPath} has no {Section}:Endpoint; using the built-in default",
            settingsPath,
            DroneOptions.SectionName);
    }
    else
    {
        logger.LogInformation("Inventory endpoint {Endpoint} (from {SettingsPath})", endpoint, settingsPath);
    }
}

static string[] ApplyDebugFlag(string[] args)
{
    if (!args.Any(argument =>
            argument.Equals("--debug", StringComparison.OrdinalIgnoreCase) ||
            argument.Equals("-debug", StringComparison.OrdinalIgnoreCase)))
    {
        return args;
    }

    List<string> rewritten =
    [
        .. args.Where(argument =>
            !argument.Equals("--debug", StringComparison.OrdinalIgnoreCase) &&
            !argument.Equals("-debug", StringComparison.OrdinalIgnoreCase)),
        "--Drone:Debug=true"
    ];
    return [.. rewritten];
}
