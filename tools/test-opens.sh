#!/usr/bin/env bash
# Unpacks the download made by package.sh, starts it and waits for its window. Usage: bash tools/test-opens.sh <rid>
set -euo pipefail
cd "$(dirname "$0")/.."
dir=$(mktemp -d)
case "$1" in
linux-*)
  command -v xwininfo >/dev/null && command -v Xvfb >/dev/null || { sudo apt-get update -qq; sudo apt-get install -y -qq xvfb x11-utils >/dev/null; }
  tar -xzf "dist/BacnetBrowser-$1.tar.gz" -C "$dir"
  export DISPLAY=:77
  Xvfb :77 -screen 0 1280x900x24 >/dev/null 2>&1 &
  sleep 2
  "$dir/BacnetBrowser/BacnetBrowser" &
  shown() { xwininfo -root -tree | grep -q '"BACnet Browser"'; }
  ;;
osx-*)
  ditto -x -k "dist/BacnetBrowser-macos-${1#osx-}.zip" "$dir"
  "$dir/BACnet Browser.app/Contents/MacOS/BacnetBrowser" &
  cat > "$dir/windows.swift" <<'SWIFT'
import CoreGraphics
for w in CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) as? [[String: Any]] ?? [] where w["kCGWindowLayer"] as? Int == 0 {
    print(w["kCGWindowOwnerPID"] ?? "")
}
SWIFT
  swiftc -o "$dir/windows" "$dir/windows.swift"
  shown() { "$dir/windows" | grep -qx "$pid"; }
  ;;
esac
pid=$!
for _ in $(seq 60); do
  sleep 1
  kill -0 "$pid" 2>/dev/null || { echo "::error::The app closed by itself"; exit 1; }
  if shown; then
    sleep 5
    kill -0 "$pid" 2>/dev/null || { echo "::error::The app closed after opening"; exit 1; }
    echo "Window opened"
    kill "$pid"
    exit 0
  fi
done
echo "::error::No window appeared within 60 seconds"
exit 1
