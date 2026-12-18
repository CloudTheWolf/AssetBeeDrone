#!/bin/sh
set -eu

if [ "$(id -u)" -ne 0 ]; then
  echo "Run as root (or use /Applications/Uninstall AssetBee Drone.app)." >&2
  exit 1
fi

# Stop tray for the console user first so files are not busy.
console_user="$(stat -f '%Su' /dev/console 2>/dev/null || true)"
if [ -n "$console_user" ] && [ "$console_user" != "root" ] && [ "$console_user" != "loginwindow" ]; then
  console_uid="$(id -u "$console_user" 2>/dev/null || true)"
  if [ -n "$console_uid" ]; then
    launchctl bootout "gui/${console_uid}/com.assetbee.drone.tray" 2>/dev/null || true
  fi
fi
# A copy opened from /Applications is not managed by the LaunchAgent.
pkill -x AssetBee.Drone.Tray 2>/dev/null || true

launchctl bootout system/com.assetbee.drone 2>/dev/null || true
rm -f /Library/LaunchDaemons/com.assetbee.drone.plist
rm -f /Library/LaunchAgents/com.assetbee.drone.tray.plist
rm -rf "/Applications/Uninstall AssetBee Drone.app"
rm -rf "/Applications/AssetBee Drone.app"
rm -rf /Library/AssetBee/Drone
rm -rf /var/lib/AssetBee/Drone
pkgutil --forget com.assetbee.drone 2>/dev/null || true

echo "AssetBee Drone uninstalled."
