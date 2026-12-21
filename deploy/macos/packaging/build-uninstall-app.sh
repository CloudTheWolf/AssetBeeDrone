#!/bin/sh
# Build a simple "Uninstall AssetBee Drone.app" that prompts and runs uninstall.sh.
set -eu

script_dir="$(CDPATH= cd -- "$(dirname "$0")" && pwd)"
repo_root="$(CDPATH= cd -- "$script_dir/../../.." && pwd)"
output_app="${1:?Usage: build-uninstall-app.sh OUTPUT.app}"

rm -rf "$output_app"
mkdir -p "$output_app/Contents/MacOS" "$output_app/Contents/Resources"

# Bee with a red trash badge so it is not mistaken for the main app.
icon_src="$script_dir/uninstall-icon.png"
[ -f "$icon_src" ] || icon_src="$repo_root/logo.png"
if [ -f "$icon_src" ]; then
  sh "$script_dir/../make-icns.sh" "$icon_src" "$output_app/Contents/Resources/AppIcon.icns"
else
  echo "Warning: no uninstaller icon found; uninstaller will use the default icon." >&2
fi

cat >"$output_app/Contents/Info.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key>
  <string>uninstall</string>
  <key>CFBundleIdentifier</key>
  <string>com.assetbee.drone.uninstall</string>
  <key>CFBundleName</key>
  <string>Uninstall AssetBee Drone</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>1.0</string>
  <key>CFBundleIconFile</key>
  <string>AppIcon</string>
  <key>LSUIElement</key>
  <false/>
</dict>
</plist>
EOF

cat >"$output_app/Contents/MacOS/uninstall" <<'EOF'
#!/bin/bash
# uninstall.sh may delete this bundle, so keep a temp copy of the icon for the final dialog.
bundle_icon="$(cd "$(dirname "$0")/../Resources" && pwd)/AppIcon.icns"
icon=""
if [ -f "$bundle_icon" ]; then
  icon_dir="$(mktemp -d)"
  icon="$icon_dir/AppIcon.icns"
  cp "$bundle_icon" "$icon"
fi

osascript - "$icon" <<'APPLESCRIPT'
on run argv
  set iconPath to item 1 of argv
  set message to "Uninstall AssetBee Drone?" & return & return & ¬
    "This removes the LaunchDaemon, menu-bar helper, and /Library/AssetBee/Drone."
  if iconPath is "" then
    set question to display dialog message buttons {"Cancel", "Uninstall"} ¬
      default button "Cancel" with icon caution with title "AssetBee Drone"
  else
    set question to display dialog message buttons {"Cancel", "Uninstall"} ¬
      default button "Cancel" with icon (POSIX file iconPath) with title "AssetBee Drone"
  end if
  if button returned of question is "Uninstall" then
    do shell script "/Library/AssetBee/Drone/uninstall.sh" with administrator privileges
    if iconPath is "" then
      display dialog "AssetBee Drone has been uninstalled." buttons {"OK"} ¬
        default button "OK" with title "AssetBee Drone"
    else
      display dialog "AssetBee Drone has been uninstalled." buttons {"OK"} ¬
        default button "OK" with icon (POSIX file iconPath) with title "AssetBee Drone"
    end if
  end if
end run
APPLESCRIPT

[ -n "$icon" ] && rm -rf "$icon_dir"
exit 0
EOF
chmod 0755 "$output_app/Contents/MacOS/uninstall"
echo "Built $output_app"
