#!/bin/sh
# Convert a square PNG (logo.png) into an .icns with sips + iconutil. Must run on macOS.
set -eu

src="${1:?Usage: make-icns.sh SOURCE.png OUTPUT.icns}"
output="${2:?Usage: make-icns.sh SOURCE.png OUTPUT.icns}"

command -v sips >/dev/null 2>&1 || { echo "sips is required (run on macOS)." >&2; exit 1; }
command -v iconutil >/dev/null 2>&1 || { echo "iconutil is required (run on macOS)." >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
iconset="$work/AppIcon.iconset"
mkdir -p "$iconset"

for size in 16 32 128 256 512; do
  double=$((size * 2))
  sips -z "$size" "$size" "$src" --out "$iconset/icon_${size}x${size}.png" >/dev/null
  sips -z "$double" "$double" "$src" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done

iconutil -c icns "$iconset" -o "$output"
