#!/bin/sh
# Build AssetBee.Drone.Tray.app (menu-bar companion) with swiftc. Must run on macOS.
set -eu

script_dir="$(CDPATH= cd -- "$(dirname "$0")" && pwd)"
repo_root="$(CDPATH= cd -- "$script_dir/../../.." && pwd)"
output_app="${1:?Usage: build-tray-app.sh OUTPUT.app [VERSION]}"
version="${2:-1.0.0}"

command -v swiftc >/dev/null 2>&1 || {
  echo "swiftc is required to build the macOS tray app." >&2
  exit 1
}

rm -rf "$output_app"
mkdir -p "$output_app/Contents/MacOS" "$output_app/Contents/Resources"

logo_src="$repo_root/logo.png"
if [ -f "$logo_src" ]; then
  cp "$logo_src" "$output_app/Contents/Resources/logo.png"
  sh "$script_dir/../make-icns.sh" "$logo_src" "$output_app/Contents/Resources/AppIcon.icns"
else
  echo "Warning: $logo_src not found; tray will fall back to text title." >&2
fi

cat >"$output_app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key>
  <string>AssetBee.Drone.Tray</string>
  <key>CFBundleIdentifier</key>
  <string>com.assetbee.drone.tray</string>
  <key>CFBundleName</key>
  <string>AssetBee Drone</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${version}</string>
  <key>CFBundleVersion</key>
  <string>${version}</string>
  <key>CFBundleIconFile</key>
  <string>AppIcon</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>LSUIElement</key>
  <true/>
  <key>NSHighResolutionCapable</key>
  <true/>
</dict>
</plist>
EOF

swiftc -O \
  -framework AppKit \
  -framework Foundation \
  -o "$output_app/Contents/MacOS/AssetBee.Drone.Tray" \
  "$script_dir/main.swift"

chmod 0755 "$output_app/Contents/MacOS/AssetBee.Drone.Tray"
echo "Built $output_app"
