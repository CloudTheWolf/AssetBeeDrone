using System.Text.Json.Serialization;

namespace AssetBeeDrone.Infrastructure;

public sealed record TrayStatusResponse(
    DateTimeOffset? LastRunUtc,
    DateTimeOffset? LastSuccessUtc,
    string? LastError,
    bool Running,
    bool Busy,
    string? Message = null,
    DateTimeOffset? ServiceAliveUtc = null,
    bool UpdateAvailable = false,
    string? UpdateVersion = null,
    string? UpdateState = null,
    string? UpdateError = null,
    bool QuitTray = false,
    string? ServiceVersion = null,
    DateTimeOffset? LastUpdateCheckUtc = null,
    string? LastUpdateCheckMessage = null,
    IReadOnlyList<TrayBitLockerVolume>? BitLockerVolumes = null,
    DateTimeOffset? BitLockerStatusUtc = null,
    string? BitLockerStatusDetail = null,
    bool BitLockerRefreshing = false,
    bool? FileVaultEnabled = null,
    bool? FileVaultKeyStored = null,
    bool FileVaultBusy = false,
    string? FileVaultResult = null,
    DateTimeOffset? FileVaultResultUtc = null,
    bool? FileVaultResultSucceeded = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TrayStatusResponse))]
[JsonSerializable(typeof(TrayBitLockerVolume))]
[JsonSerializable(typeof(IReadOnlyList<TrayBitLockerVolume>))]
public sealed partial class TrayJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true)]
[JsonSerializable(typeof(PendingRemoteInstall))]
[JsonSerializable(typeof(RemoteInstallUserDecision))]
public sealed partial class RemoteInstallJsonContext : JsonSerializerContext;
