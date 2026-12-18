#!/bin/sh
set -eu

usage() {
  cat >&2 <<'EOF'
Usage: build-pkg.sh --publish-dir DIR [--version VER] [--rid RID] [--output-dir DIR]
                    [--endpoint URL] [--bearer-token TOKEN]

Build an unsigned AssetBee Drone .pkg from a Native AOT publish directory.
Must run on macOS with pkgbuild / swiftc available.

Optional --endpoint / --bearer-token bake inventory settings into the package
(same idea as baking ENDPOINT/BEARERTOKEN into the Windows MSI). When baked,
GUI installs skip the connection prompts and the LaunchDaemon starts immediately.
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

# Menu-bar companion (Swift) — required for a working tray on macOS.
chmod +x "$macos_dir/tray/build-tray-app.sh"
sh "$macos_dir/tray/build-tray-app.sh" \
  "$stage/Library/AssetBee/Drone/AssetBee.Drone.Tray.app" \
  "$version"

# Discoverable uninstall (mirrors Windows Add/Remove Programs).
chmod +x "$script_dir/build-uninstall-app.sh"
sh "$script_dir/build-uninstall-app.sh" \
  "$stage/Library/AssetBee/Drone/Uninstall AssetBee Drone.app"

# Nested .app bundles must be Developer ID–signed (hardened runtime) before pkgbuild
# or Apple notarization returns status Invalid.
codesign_nested_apps() {
  identity="${CODESIGN_IDENTITY:-}"
  entitlements="${CODESIGN_ENTITLEMENTS:-}"
  if [ -z "$identity" ]; then
    echo "CODESIGN_IDENTITY not set — nested .app bundles will be unsigned (notarization will fail)." >&2
    return 0
  fi
  command -v codesign >/dev/null 2>&1 || {
    echo "codesign is required when CODESIGN_IDENTITY is set." >&2
    exit 1
  }

  sign_app() {
    app_path="$1"
    echo "codesign nested app: $app_path"
    if [ -n "$entitlements" ]; then
      codesign --force --options runtime --timestamp \
        --entitlements "$entitlements" \
        --sign "$identity" \
        "$app_path"
    else
      codesign --force --options runtime --timestamp \
        --sign "$identity" \
        "$app_path"
    fi
    codesign --verify --verbose=2 "$app_path"
  }

  sign_app "$stage/Library/AssetBee/Drone/AssetBee.Drone.Tray.app"
  sign_app "$stage/Library/AssetBee/Drone/Uninstall AssetBee Drone.app"
}

codesign_nested_apps

# Optional baked inventory settings (lab Jenkins / silent-friendly packages).
# Do not ship a secrets-bearing publish-output appsettings otherwise.
rm -f "$stage/Library/AssetBee/Drone/appsettings.json"
if [ -n "$endpoint" ] && [ -n "$bearer_token" ]; then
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
  echo "Baked inventory endpoint into package (GUI prompts will be skipped when settings already exist)."
fi

install -m 0755 "$script_dir/scripts/preinstall" "$scripts/preinstall"
install -m 0755 "$script_dir/scripts/postinstall" "$scripts/postinstall"

mkdir -p "$output_dir"
output="$output_dir/AssetBee.Drone-${version}-${rid}.pkg"

pkgbuild \
  --root "$stage" \
  --scripts "$scripts" \
  --identifier com.assetbee.drone \
  --version "$version" \
  --install-location / \
  "$output"

echo "Created $output"
