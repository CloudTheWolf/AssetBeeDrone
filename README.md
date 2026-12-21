# AssetBee Drone

AssetBee Drone is a .NET 10 background service that inventories Windows, Linux,
and macOS devices and posts a versioned JSON document to an HTTPS endpoint.

## Collected data

- Device name, firmware serial number, manufacturer, and model (system SKU)
- Operating system name, version, display version, build, and kernel
- Installed and available OS/security updates
- CPU model/core counts, total memory, and block devices (Linux reports
  partition names such as `nvme0n1p1`, excluding loop devices and virtual
  filesystems like tmpfs/overlay/squashfs)
- BitLocker, LUKS/dm-crypt, or FileVault state
- Windows BitLocker protection status, numerical recovery passwords, and key
  protector IDs
- AD/Entra/workplace, realmd/SSSD, Apple AD, and MDM workspace state
- Built-in login systems plus GCPW, Jamf Connect, XCreds, NoMAD, SSSD, and LDAP
- Windows Security Center products, Gatekeeper/XProtect, and recognized
  Linux/macOS AV or EDR products
- CycloneDX-style SBOM of host packages (dpkg/rpm, Windows Uninstall registry
  and AppX, macOS pkgutil), plus running Docker container package inventories
  on Linux

Each section has a `status` (`available`, `unavailable`, `unsupported`,
`accessDenied`, or `error`), a `value`, and an optional safe `detail`. A failed
probe does not suppress the rest of the report.

## Configuration

Configure `appsettings.json` or use environment variables with double
underscores:

```text
Drone__Endpoint=https://inventory.example.com/api/v1/inventory
Drone__CollectionIntervalMinutes=3600
Drone__RequestTimeoutSeconds=30
Drone__MaxRetryAttempts=3
Drone__BearerToken=secret
Drone__Type=
Drone__Debug=false
Drone__DebugOutputPath=inventory-debug.json
Drone__IncludeSbom=true
Drone__IncludeContainerSboms=true
Drone__AutoUpdate=true
Drone__AutoUpdateIntervalHours=1
```

`Drone__ApiKey` may be used instead of `Drone__BearerToken`; it is sent as
`X-Api-Key`. Endpoints must use HTTPS. Plain HTTP is accepted only when debug
mode is enabled and the endpoint is loopback (`localhost`, `127.0.0.1`, or
`::1`). The service posts once at startup and then at the configured interval.
Transient HTTP failures and status codes 408, 429, and 5xx are retried with
exponential backoff.

### Auto-update

When the binary is published with `-p:UpdateFeedUrl=...`, Drone periodically
fetches that update manifest, and if a newer version is available it downloads
the matching native package (MSI / deb / rpm / pkg), verifies the SHA-256, and
installs it. The feed URL is baked in at build time (not `appsettings.json`).

On all platforms, a newer package is downloaded and installed automatically
(Windows MSI uses silent `/qn`). Use **Check for Updates** in the Windows tray
to poll the feed immediately; **About** shows service and tray versions. The
tray **Install Update** item remains available if an automatic install fails
and needs a retry.

The production feed for tagged GitHub Actions releases is
`https://mysite.com/drone/latest.json`. Other CI pipelines can bake a
different feed with `-p:UpdateFeedUrl=...`.

Disable at runtime with `Drone__AutoUpdate=false`, or change the
check interval with `Drone__AutoUpdateIntervalHours` (1–168, default 1).

Local publish example:

```sh
dotnet publish -p:PublishProfile=linux-x64 \
  -p:UpdateFeedUrl=https://mysite.com/drone/latest.json
```

`Drone__Type` optionally overrides asset classification with `hardware` or
`virtualware`. When omitted, Drone checks platform virtualization signals.
Hardware assets also include `hardwareType` when the chassis can be identified:
`laptop`, `desktop`, or `server`.

`Drone__IncludeSbom` (default `true`) generates a CycloneDX-style SBOM for host
OS packages. On Linux, `Drone__IncludeContainerSboms` (default `true`) also
inventories packages inside running Docker containers via `docker ps` and
`docker exec` (dpkg, rpm, or apk). Container SBOMs require the Docker CLI and
permission to inspect/exec into containers.

### Debug payload dump

Set `Drone:Debug` to `true` (or pass `--debug`) to write the exact outbound JSON
body to `Drone:DebugOutputPath` before each HTTPS post. Relative paths resolve
from the process working directory. This dump intentionally includes BitLocker
recovery keys and other secrets when present—use only on trusted machines and
delete the file when finished:

```sh
./AssetBee.Drone --debug
# or
Drone__Debug=true Drone__DebugOutputPath=./debug/last-push.json ./AssetBee.Drone
```

The endpoint receives `application/json` with schema version `1.0`. The root
fields are `schemaVersion`, `collectedAtUtc`, `platform`, `type`,
`hardwareType`, `deviceName`, `serialNumber`, `manufacturer`, `model`,
`operatingSystem`, `cpu`, `memory`, `disks`, `diskEncryption`,
`domainWorkspace`, `loginProviders`, `antivirus`, `updates`, and `sbom`.

`manufacturer` comes from the system manufacturer and `model` from the system
SKU (falling back to the product/model name when SKU is blank). Both values are
normalized to camelCase with underscores and similar separators removed
(for example `Dell Inc.` -> `dellInc`, `Latitude_5520` -> `latitude5520`).

Validate payloads against [`schema.json`](schema.json) (JSON Schema draft
2020-12).

## BitLocker recovery-key security

On Windows the service intentionally runs as LocalSystem and sends full
numerical recovery passwords. Recovery passwords exist only in the in-memory
inventory object and outbound HTTPS body unless `Drone:Debug` is enabled, which
writes the full payload (including recovery keys) to disk for troubleshooting.
Endpoint credentials and `appsettings.json` must be restricted to
administrators/SYSTEM. The receiver should apply equivalent secret-storage,
audit, rotation, and access-control policies. If key access is denied or no
recovery protector exists, the report contains no key rather than failing.

When the organization enables **Enable Windows drive encryption** in AssetBee,
Drone fetches `GET /api/v1/drone/settings` (derived from the inventory endpoint).
If `enableDriveEncryption` is true and the device is a Windows desktop or laptop,
Drone turns on BitLocker for fixed drives that are unencrypted or missing a
numerical recovery password. If the settings request fails or the flag is
missing/invalid, remediation stays off.

## Remote commands

Drone also polls `GET /api/v1/drone/commands` (every
`Drone:CommandPollIntervalMinutes`, default 2) for org-initiated probes and
curated package installs. Before any probe or install runs, Drone calls
`POST /api/v1/drone/commands/{id}/verify` with this device’s serial/name and
only proceeds when AssetBee confirms the target is still open, assigned to this
hardware, and returns a fresh command payload. BitLocker / Windows Update
probes run silently. Installs notify the tray user, who may install now,
postpone, or schedule a time within 24 hours of first notice. If the user
does not respond within 15 minutes of first notice, the service installs
automatically; postponed/scheduled installs also run when their time (or the
24-hour hard deadline) is reached. Status is reported via
`POST /api/v1/drone/commands/{id}/status`.

## Build and test

Install the .NET 10 SDK, then run:

```sh
dotnet restore
dotnet build -c Release
dotnet test -c Release
```

Native AOT publishing must be performed on the target operating-system family:

```sh
dotnet publish -p:PublishProfile=linux-x64
dotnet publish -p:PublishProfile=linux-arm64
dotnet publish -p:PublishProfile=win-x64
dotnet publish -p:PublishProfile=osx-x64
dotnet publish -p:PublishProfile=osx-arm64
```

## Packaging

Package versions are computed automatically (override with `VERSION`):

1. `VERSION` environment variable, else
2. Git tag `v*` (CI tag builds / exact tag on HEAD), else
3. `1.0.{GITHUB_RUN_NUMBER}` on GitHub Actions, else
4. `1.0.{git rev-list --count HEAD}` locally, else
5. `1.0.0`

Pushing to `main` runs `.github/workflows/release-packages.yml`, which publishes
Native AOT builds and uploads packages as workflow artifacts. Pushing a `v*` tag
also creates a GitHub Release from those artifacts. GitHub builds are
**unsigned** (no Authenticode or Apple Developer ID certificate; the macOS build
sets `MACOS_CODESIGN=false`), so Windows SmartScreen and macOS Gatekeeper will
warn on install. Releases include a `SHA256SUMS` file for integrity checks.
Tagged releases also include `latest.json` with download URLs under
`https://mysite.com/drone`, and binaries bake `UpdateFeedUrl` to that host’s
`latest.json`. Alternative CI pipelines can publish to a private feed and
perform Authenticode / Developer ID signing (and optional notarization).

Verify a downloaded GitHub Release asset against the published checksums:

```sh
sha256sum --check --ignore-missing SHA256SUMS
```

Native AOT publish and native package builds must run on the matching OS family
(or via that workflow). After publishing a RID:

```sh
# Linux / macOS host
./deploy/packaging/build.sh --rid linux-x64 --publish-dir bin/Release/net10.0/linux-x64/publish

# Windows host (PowerShell) — uses WiX Toolset 7.0 (`build-msi.ps1` accepts the OSMF EULA for CI/local builds)
.\deploy\packaging\build-archive.ps1 -PublishDirectory .\bin\Release\net10.0\win-x64\publish -Rid win-x64
.\deploy\windows\build-msi.ps1 -PublishDirectory .\bin\Release\net10.0\win-x64\publish
```

Artifacts land in `dist/`: portable archives (`.zip` / `.tar.gz`) plus native
packages (`.msi`, `.deb`, `.rpm`, `.pkg`).

Windows MSI custom actions run an installed helper under Program Files (never a
`%TEMP%\*.tmp` Binary extract, which AV often blocks as Exploit.gen). For
production SmartScreen reputation, still Authenticode-sign:

```powershell
.\deploy\windows\build-msi.ps1 `
  -PublishDirectory .\bin\Release\net10.0\win-x64\publish `
  -SignThumbprint <cert-sha1-thumbprint>
```

Unsigned Windows/macOS packages still trigger SmartScreen / Gatekeeper until
Authenticode-signed (and notarized on macOS).

## Install

Interactive installers collect the HTTPS endpoint and authentication secret in
their UI. Command-line endpoint and authentication properties are optional when
using the UI and are required only for unattended installs.

### Windows

**MSI**

Interactive first install: double-click the MSI or run `msiexec /i AssetBee.Drone-<version>-win-x64.msi`. The wizard prompts for endpoint and bearer token or API key.

- **Newer MSI over an older install:** upgrades in place and keeps existing connection settings (no config prompts).
- **Same version already installed:** asks whether to **Reinstall** (keep settings) or **Uninstall**.
- **Older MSI when a newer build is present:** blocked with an error.

Silent first install:

```powershell
msiexec /i AssetBee.Drone-<version>-win-x64.msi /qn `
  ENDPOINT=https://inventory.example.com/api/v1/inventory `
  BEARERTOKEN=secret
# or APIKEY=secret
```

Silent upgrade: run the newer MSI without `ENDPOINT` / auth properties;
existing settings are kept. Pass those properties only when you want to change
the connection settings. The legacy 1.0.0 MSI had an uninstall launch-condition
bug, so upgrade that release through the full installer UI; the compatibility
flow removes it before installing the new version.

The MSI also installs **AssetBee.Drone.Tray**, a notification-area app that starts at logon. Right-click the tray icon to see the last successful sync time, choose **Sync Now**, or open **How to enable encryption…** for a BitLocker walkthrough (including opening Windows BitLocker settings). The guide’s current-status panel is filled by the LocalSystem service (via `%ProgramData%\AssetBee\Drone\bitlocker.request` / `status.json`), not by the tray process itself. Exit closes only the tray helper; the `AssetBeeDrone` service keeps running. The tray talks to the service through `%ProgramData%\AssetBee\Drone\` (status heartbeat + sync/update/BitLocker request files).

**Portable archive / publish folder**

```powershell
.\deploy\windows\install.ps1 `
  -PublishDirectory .\bin\Release\net10.0\win-x64\publish `
  -Endpoint https://inventory.example.com/api/v1/inventory `
  -BearerToken 'secret'
```

Registers `AssetBeeDrone` as an automatic LocalSystem service, installs the tray
helper (HKLM Run), and locks secrets in `appsettings.json` to SYSTEM/Administrators
while allowing Users to run the tray binary. Uninstall with
`deploy/windows/uninstall.ps1` or Add/Remove Programs for the MSI.

### Linux

**Package (.deb / .rpm)**

```sh
sudo deploy/linux/packaging/install-package.sh \
  dist/AssetBee.Drone-<version>-linux-x64.deb \
  --endpoint https://inventory.example.com/api/v1/inventory \
  --bearer-token secret
```

**Portable archive / publish folder**

```sh
sudo deploy/linux/install.sh bin/Release/net10.0/linux-x64/publish \
  --endpoint https://inventory.example.com/api/v1/inventory \
  --bearer-token secret
sudo journalctl -u assetbee-drone
```

Uninstall:

```sh
sudo deploy/linux/uninstall.sh
# or: sudo dpkg -r assetbee-drone / sudo rpm -e assetbee-drone
```

### macOS

**Package (.pkg)**

Double-click the `.pkg` for a GUI install. You get the same inventory connection
prompts as the Windows MSI (HTTPS endpoint + bearer token **or** API key). The
installer then starts the LaunchDaemon and a menu-bar companion (Sync Now / Check
for Updates / About). Lab Jenkins builds can bake endpoint + token into the `.pkg`
(same idea as baking MSI properties) so prompts are skipped.

Scripted install (no GUI prompts):

```sh
sudo deploy/macos/packaging/install-package.sh \
  dist/AssetBee.Drone-<version>-osx-arm64.pkg \
  --endpoint https://inventory.example.com/api/v1/inventory \
  --bearer-token secret
```

**Portable archive / publish folder**

```sh
sudo deploy/macos/install.sh bin/Release/net10.0/osx-arm64/publish \
  --endpoint https://inventory.example.com/api/v1/inventory \
  --bearer-token secret
```

You can still pass `--settings-file path.json` instead of endpoint/auth flags.

The `.pkg` installs the menu-bar app as **AssetBee Drone** in `/Applications`. It starts at
login; open it from Applications to bring it back after choosing Quit. When the service is
stopped, **Start Service…** (in the menu and the About window) restarts it after an
administrator password prompt.

When FileVault is on, the menu-bar app asks once after install to back up the recovery key
(and keeps **Back Up / Reset FileVault Recovery Key…** in the menu). macOS cannot reveal the
current key, so Drone creates a new one with `fdesetup changerecovery` and reports it. The copy
macOS shows in System Settings and the Passwords app is not updated and stops working; the key in
AssetBee is the valid one. **Help…** in the menu explains this and links to Apple Support.

Uninstall (GUI): open **Uninstall AssetBee Drone** in `/Applications` after a
`.pkg` install. Command line:

```sh
sudo /Library/AssetBee/Drone/uninstall.sh
# or from a source checkout:
sudo deploy/macos/uninstall.sh
```

## Platform notes

- Hardware and security probes use OS-standard files and command-line APIs with
  bounded timeouts and no shell interpolation.
- Windows Security Center inventory is normally available on client Windows,
  not Windows Server. BitLocker requires the BitLocker PowerShell module and an
  elevated service account.
- Linux has no universal antivirus registry. The detector recognizes common
  antivirus/EDR products via systemd units and install paths (ClamAV, Defender
  for Endpoint, CrowdStrike, SentinelOne, Sophos, Carbon Black, Cortex XDR,
  Trellix/McAfee, Trend Micro, ESET, Bitdefender, Qualys, Tanium, Kaspersky,
  WatchGuard / Panda Security).
  When local LUKS/dm-crypt is absent, Linux falls back to AWS/GCP/Azure metadata:
  AWS uses IMDSv2 at `169.254.169.254` plus `ec2:DescribeVolumes` with the
  instance role; Azure uses IMDS `storageProfile`; GCP treats persistent disks
  as encrypted at rest when instance metadata is reachable.
- FileVault reports startup-volume state. macOS third-party products are
  identified from standard application locations.
- Some VM/container firmware exposes blank or placeholder serial numbers.
