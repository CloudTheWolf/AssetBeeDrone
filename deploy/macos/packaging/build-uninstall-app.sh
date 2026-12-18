#!/bin/sh
# Build a simple "Uninstall AssetBee Drone.app" that prompts and runs uninstall.sh.
set -eu

output_app="${1:?Usage: build-uninstall-app.sh OUTPUT.app}"

rm -rf "$output_app"
mkdir -p "$output_app/Contents/MacOS" "$output_app/Contents/Resources"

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
  <key>LSUIElement</key>
  <false/>
</dict>
</plist>
EOF

cat >"$output_app/Contents/MacOS/uninstall" <<'EOF'
#!/bin/bash
osascript <<'APPLESCRIPT'
set question to display dialog "Uninstall AssetBee Drone?" & return & return & ¬
  "This removes the LaunchDaemon, menu-bar helper, and /Library/AssetBee/Drone." ¬
  buttons {"Cancel", "Uninstall"} default button "Cancel" with icon caution with title "AssetBee Drone"
if button returned of question is "Uninstall" then
  do shell script "/Library/AssetBee/Drone/uninstall.sh" with administrator privileges
  display dialog "AssetBee Drone has been uninstalled." buttons {"OK"} default button "OK" with title "AssetBee Drone"
end if
APPLESCRIPT
EOF
chmod 0755 "$output_app/Contents/MacOS/uninstall"
echo "Built $output_app"
