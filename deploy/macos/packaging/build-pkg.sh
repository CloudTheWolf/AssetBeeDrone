#!/bin/sh
set -eu

usage() {
  cat >&2 <<'EOF'
Usage: build-pkg.sh --publish-dir DIR [--version VER] [--rid RID] [--output-dir DIR]
                    [--endpoint URL] [--bearer-token TOKEN]

Build an unsigned AssetBee Drone .pkg from a Native AOT publish directory.
Must run on macOS with pkgbuild / swiftc available.

Optional --endpoint / --bearer-token bake inventory settings into the package
(same as Windows MSI ENDPOINT/BEARERTOKEN). Complete baked settings let GUI
installs Next through without prompts; otherwise postinstall prompts.
EOF
  exit 1
}

script_dir="$(CDPATH= cd -- "$(dirname "$0")" && pwd)"
macos_dir="$(CDPATH= cd -- "$script_dir/.." && pwd)"
repo_root="$(CDPATH= cd -- "$macos_dir/../.." && pwd)"

publish_dir=""
version=""
rid="osx-arm64"
output_dir="$repo_root/dist"
endpoint="${DRONE_ENDPOINT:-}"
bearer_token="${DRONE_BEARERTOKEN:-}"

while [ "$#" -gt 0 ]; do
  case "$1" in
    --publish-dir)
      publish_dir="${2:?}"
      shift 2
      ;;
    --version)
      version="${2:?}"
      shift 2
      ;;
    --rid)
      rid="${2:?}"
      shift 2
      ;;
    --output-dir)
      output_dir="${2:?}"
      shift 2
      ;;
    --endpoint)
      endpoint="${2:?}"
      shift 2
      ;;
    --bearer-token)
      bearer_token="${2:?}"
      shift 2
      ;;
    -h|--help)
      usage
      ;;
    *)
      echo "Unknown argument: $1" >&2
      usage
      ;;
  esac
done

[ -n "$publish_dir" ] || usage
[ -d "$publish_dir" ] || {
  echo "Publish directory not found: $publish_dir" >&2
  exit 1
}
[ -f "$publish_dir/AssetBee.Drone" ] || {
  echo "Published binary not found in $publish_dir" >&2
  exit 1
}

command -v pkgbuild >/dev/null 2>&1 || {
  echo "pkgbuild is required (run on macOS)." >&2
  exit 1
}

if [ -z "$version" ]; then
  version="$(sh "$repo_root/deploy/packaging/get-version.sh")"
fi
[ -n "$version" ] || {
  echo "Unable to determine version." >&2
  exit 1
}

case "$rid" in
  osx-x64|osx-arm64) ;;
  *)
    echo "Unsupported macOS RID: $rid" >&2
    exit 1
    ;;
esac

stage="$(mktemp -d)"
scripts="$(mktemp -d)"
trap 'rm -rf "$stage" "$scripts"' EXIT

install -d "$stage/Library/AssetBee/Drone"
cp -R "$publish_dir"/. "$stage/Library/AssetBee/Drone/"
chmod 0700 "$stage/Library/AssetBee/Drone/AssetBee.Drone"
# Debug symbols are not needed at install time and can fail Apple notarization.
rm -rf "$stage/Library/AssetBee/Drone"/*.dSYM

# LaunchDaemon + LaunchAgent plists shipped next to the binary for postinstall.
install -m 0644 "$macos_dir/com.assetbee.drone.plist" "$stage/Library/AssetBee/Drone/com.assetbee.drone.plist"
install -m 0644 "$macos_dir/com.assetbee.drone.tray.plist" "$stage/Library/AssetBee/Drone/com.assetbee.drone.tray.plist"
install -m 0755 "$macos_dir/uninstall.sh" "$stage/Library/AssetBee/Drone/uninstall.sh"

# Menu-bar companion (Swift) — required for a working tray on macOS. Lives in
# /Applications so users can relaunch it after Quit, and because it runs as the
# logged-in user it must not sit under the root-only install directory.
tray_app_rel="Applications/AssetBee Drone.app"
install -d -m 0775 "$stage/Applications"
chmod +x "$macos_dir/tray/build-tray-app.sh"
sh "$macos_dir/tray/build-tray-app.sh" \
  "$stage/$tray_app_rel" \
  "$version"

# Discoverable uninstall (mirrors Windows Add/Remove Programs).
chmod +x "$script_dir/build-uninstall-app.sh"
sh "$script_dir/build-uninstall-app.sh" \
  "$stage/Library/AssetBee/Drone/Uninstall AssetBee Drone.app"

# Nested .app bundles must be Developer ID–signed (hardened runtime) before pkgbuild
# or Apple notarization returns status Invalid.
codesign_nested_apps() {
  if [ "${MACOS_CODESIGN:-true}" = "false" ]; then
    echo "MACOS_CODESIGN=false: leaving nested apps unsigned (package cannot be notarized)."
    return 0
  fi

  identity="${CODESIGN_IDENTITY:-}"
  entitlements="${CODESIGN_ENTITLEMENTS:-}"

  # Jenkins should export CODESIGN_IDENTITY; fall back to the unlocked keychain
  # so a stale pipeline script still produces a notarizable package.
  if [ -z "$identity" ]; then
    identity="$(security find-identity -v -p codesigning 2>/dev/null \
      | grep 'Developer ID Application:' \
      | head -n 1 \
      | sed -E 's/.*"([^"]+)".*/\1/' || true)"
  fi
  if [ -z "$identity" ]; then
    echo "No Developer ID Application identity available to sign nested .app bundles." >&2
    echo "Unlock ElectronBuildFinal.keychain-db and/or export CODESIGN_IDENTITY." >&2
    exit 1
  fi

  command -v codesign >/dev/null 2>&1 || {
    echo "codesign is required to sign nested .app bundles." >&2
    exit 1
  }

  echo "Signing nested apps with: ${identity}"

  sign_app() {
    app_path="$1"
    echo "codesign nested app: $app_path"
    if [ -n "$entitlements" ]; then
      codesign --force --deep --options runtime --timestamp \
        --entitlements "$entitlements" \
        --sign "$identity" \
        "$app_path"
    else
      codesign --force --deep --options runtime --timestamp \
        --sign "$identity" \
        "$app_path"
    fi
    codesign --verify --deep --verbose=2 "$app_path"
  }

  sign_app "$stage/$tray_app_rel"
  sign_app "$stage/Library/AssetBee/Drone/Uninstall AssetBee Drone.app"
}

codesign_nested_apps

# Optional baked inventory settings (lab Jenkins / silent-friendly packages).
# Do not ship a secrets-bearing publish-output appsettings otherwise.
rm -f "$stage/Library/AssetBee/Drone/appsettings.json"
baked_settings=false
if [ -n "$endpoint" ] && [ -n "$bearer_token" ]; then
  baked_settings=true
  case "$endpoint" in
    https://*) ;;
    *)
      echo "Baked endpoint must use HTTPS: $endpoint" >&2
      exit 1
      ;;
  esac
  # Minimal JSON escape for " \ and newlines in the token/URL.
  json_escape() {
    printf '%s' "$1" | awk 'BEGIN{ORS=""}{gsub(/\\/,"\\\\");gsub(/"/,"\\\"");gsub(/\r/,"\\r");gsub(/\n/,"\\n");gsub(/\t/,"\\t");print}'
  }
  ep_json="$(json_escape "$endpoint")"
  bt_json="$(json_escape "$bearer_token")"
  cat >"$stage/Library/AssetBee/Drone/appsettings.json" <<EOF
{
  "Drone": {
    "Endpoint": "${ep_json}",
    "CollectionIntervalMinutes": 3600,
    "RequestTimeoutSeconds": 30,
    "MaxRetryAttempts": 3,
    "BearerToken": "${bt_json}",
    "ApiKey": null,
    "Type": null,
    "Debug": false,
    "DebugOutputPath": "/var/tmp/assetbee-drone-inventory-debug.json"
  }
}
EOF
  chmod 0600 "$stage/Library/AssetBee/Drone/appsettings.json"
  echo "Baked inventory endpoint into package (complete settings skip GUI prompts, like Windows MSI)."
else
  echo "No DRONE_ENDPOINT/DRONE_BEARERTOKEN (or --endpoint/--bearer-token): package will prompt for the inventory connection."
fi

install -m 0755 "$script_dir/scripts/preinstall" "$scripts/preinstall"
install -m 0755 "$script_dir/scripts/postinstall" "$scripts/postinstall"

mkdir -p "$output_dir"
output="$output_dir/AssetBee.Drone-${version}-${rid}.pkg"

command -v productbuild >/dev/null 2>&1 || {
  echo "productbuild is required (run on macOS)." >&2
  exit 1
}

work="$(mktemp -d)"
trap 'rm -rf "$stage" "$scripts" "$work"' EXIT

# Installer would otherwise move the nested apps to wherever another copy with the same
# bundle ID lives instead of the paths below, and the LaunchAgent would find no tray. Missing keys default to relocatable, so list every
# bundle explicitly rather than editing `pkgbuild --analyze` output.
components="$work/components.plist"
component_entry() {
  cat <<EOF
  <dict>
    <key>RootRelativeBundlePath</key>
    <string>$1</string>
    <key>BundleIsRelocatable</key>
    <false/>
    <key>BundleIsVersionChecked</key>
    <false/>
    <key>BundleHasStrictIdentifier</key>
    <false/>
    <key>BundleOverwriteAction</key>
    <string>upgrade</string>
  </dict>
EOF
}
{
  cat <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<array>
EOF
  component_entry "$tray_app_rel"
  component_entry "Library/AssetBee/Drone/Uninstall AssetBee Drone.app"
  echo '</array>'
  echo '</plist>'
} >"$components"
/usr/bin/plutil -lint "$components"

component_pkg="$work/AssetBee.Drone-component.pkg"
pkgbuild \
  --root "$stage" \
  --component-plist "$components" \
  --scripts "$scripts" \
  --identifier com.assetbee.drone \
  --version "$version" \
  --install-location / \
  "$component_pkg"

case "$rid" in
  osx-arm64) host_arch="arm64" ;;
  osx-x64) host_arch="x86_64" ;;
esac

# A product archive (not a bare component package) is what Installer.app shows as a
# signed installer with the padlock, a proper title, and branding.
resources="$work/resources"
mkdir -p "$resources"
background_xml=""
if [ -f "$repo_root/logo.png" ]; then
  cp "$repo_root/logo.png" "$resources/logo.png"
  background_xml='<background file="logo.png" alignment="bottomleft" scaling="proportional"/>
  <background-darkAqua file="logo.png" alignment="bottomleft" scaling="proportional"/>'
fi

distribution="$work/distribution.xml"
cat >"$distribution" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<installer-gui-script minSpecVersion="2">
  <title>AssetBee Drone</title>
  <organization>com.assetbee</organization>
  ${background_xml}
  <options customize="never" require-scripts="true" hostArchitectures="${host_arch}"/>
  <domains enable_anywhere="false" enable_currentUserHome="false" enable_localSystem="true"/>
  <choices-outline>
    <line choice="com.assetbee.drone"/>
  </choices-outline>
  <choice id="com.assetbee.drone" title="AssetBee Drone" visible="false">
    <pkg-ref id="com.assetbee.drone"/>
  </choice>
  <pkg-ref id="com.assetbee.drone" version="${version}" onConclusion="none">AssetBee.Drone-component.pkg</pkg-ref>
</installer-gui-script>
EOF

productbuild \
  --distribution "$distribution" \
  --resources "$resources" \
  --package-path "$work" \
  "$output"

# Fail the build rather than ship a package that silently prompts or has no connection.
if [ "$baked_settings" = "true" ]; then
  verify="$work/verify"
  pkgutil --expand "$output" "$verify"
  if ! lsbom -s "$verify/AssetBee.Drone-component.pkg/Bom" | grep -qx './Library/AssetBee/Drone/appsettings.json'; then
    echo "Baked appsettings.json is missing from $output" >&2
    exit 1
  fi
  echo "Verified baked appsettings.json is in the package payload."
fi

echo "Created $output"
