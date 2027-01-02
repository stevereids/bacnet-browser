#!/usr/bin/env bash
# Makes the Linux or macOS download in dist/. Usage: bash tools/package.sh <rid> <version>
# The macOS ones have to be made on a Mac, for its codesign command.
set -euo pipefail
cd "$(dirname "$0")/.."
rid=$1 version=$2
rm -rf publish dist && mkdir -p dist

options=(-c Release -r "$rid" --self-contained -p:PublishSingleFile=true -p:DebugType=embedded)
case "$rid" in
linux-*)
  folder=publish/BacnetBrowser
  dotnet publish src/BacnetBrowser.App "${options[@]}" -p:IncludeNativeLibrariesForSelfExtract=true -o "$folder"
  cp LICENSE "$folder/LICENSE.txt"
  cp THIRD-PARTY-NOTICES.txt "$folder/"
  chmod +x "$folder/BacnetBrowser"
  tar -czf "dist/BacnetBrowser-$rid.tar.gz" -C publish BacnetBrowser
  ;;
osx-*)
  app="publish/BACnet Browser.app"
  mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
  dotnet publish src/BacnetBrowser.App "${options[@]}" -o "$app/Contents/MacOS"
  cp src/BacnetBrowser.App/Assets/BacnetBrowser.icns LICENSE THIRD-PARTY-NOTICES.txt "$app/Contents/Resources/"
  # Without the local network text, macOS 15 and later can block the program from the network.
  cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>BACnet Browser</string>
  <key>CFBundleDisplayName</key><string>BACnet Browser</string>
  <key>CFBundleIdentifier</key><string>io.github.stevereids.bacnet-browser</string>
  <key>CFBundleExecutable</key><string>BacnetBrowser</string>
  <key>CFBundleIconFile</key><string>BacnetBrowser</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSLocalNetworkUsageDescription</key><string>BACnet Browser needs the local network to find and read BACnet devices.</string>
</dict>
</plist>
PLIST
  # Not an Apple developer signature, but Apple silicon refuses to run anything with none at all.
  codesign --force --deep --sign - "$app"
  codesign --verify --deep --strict "$app"
  name=macos-${rid#osx-}
  ditto -c -k --keepParent "$app" "dist/BacnetBrowser-$name.zip"
  ;;
*) echo "Unknown system: $rid" >&2; exit 1 ;;
esac
ls -l dist
