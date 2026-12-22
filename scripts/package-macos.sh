#!/bin/sh
# Packs a published macOS build into ThixRescue.app, a zip (for the update of installed versions) and a disk image
# (for the first installation: drag ThixRescue into "Programme").
#
#   scripts/package-macos.sh <publish folder> <rid: osx-arm64|osx-x64> <version> <build number> <output folder>
#
# Runs on macOS (iconutil, codesign, ditto, hdiutil). The app has a window and a Dock icon; with "Anwendung ins Tray minimieren"
# (a setting, not Info.plist) it keeps a menu bar icon and is in the Dock only while its window is open.
# Without an Apple Developer ID the app is signed ad hoc (needed on Apple Silicon); Gatekeeper then asks once
# (right click > Öffnen, or System Settings > Privacy & Security). The usage descriptions
# say what the app reads: image files the person chooses and, through the elevated reader (the password dialog of macOS), the raw disks.
set -eu

publish="$1"
rid="$2"
version="$3"
build="$4"
out="$5"

root="$(cd "$(dirname "$0")/.." && pwd)"
arch="${rid#osx-}"
major=$(sed -n 's:.*<ThixRescueMajor>\(.*\)</ThixRescueMajor>.*:\1:p' "$root/Directory.Build.props")
minor=$(sed -n 's:.*<ThixRescueMinor>\(.*\)</ThixRescueMinor>.*:\1:p' "$root/Directory.Build.props")
work="$(mktemp -d)"
app="$work/ThixRescue.app"

mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$out"
cp -R "$publish/." "$app/Contents/MacOS/"
chmod +x "$app/Contents/MacOS/ThixRescue"

# App icon from the rendered branding (tools/render-icon.mjs): the macOS variant keeps Apple's margin around the tile.
iconset="$work/ThixRescue.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  cp "$root/branding/png/thixrescue-mac-${size}.png" "$iconset/icon_${size}x${size}.png"
  double=$((size * 2))
  cp "$root/branding/png/thixrescue-mac-${double}.png" "$iconset/icon_${size}x${size}@2x.png"
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/ThixRescue.icns"

cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key>
  <string>info.schmoldt.thixrescue</string>
  <key>CFBundleName</key>
  <string>ThixRescue</string>
  <key>CFBundleDisplayName</key>
  <string>ThixRescue</string>
  <key>CFBundleExecutable</key>
  <string>ThixRescue</string>
  <key>CFBundleIconFile</key>
  <string>ThixRescue</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${major}.${minor}.${build}</string>
  <key>CFBundleVersion</key>
  <string>${build}</string>
  <key>CFBundleGetInfoString</key>
  <string>ThixRescue ${version}</string>
  <key>NSHumanReadableCopyright</key>
  <string>© Matthias Schmoldt</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>LSApplicationCategoryType</key>
  <string>public.app-category.utilities</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>CFBundleDevelopmentRegion</key>
  <string>de</string>
  <key>NSDocumentsFolderUsageDescription</key>
  <string>ThixRescue liest Images, die du dort wählst, und speichert dort deine Plattenkarten.</string>
  <key>NSDesktopFolderUsageDescription</key>
  <string>ThixRescue liest Images, die du auf dem Schreibtisch wählst.</string>
  <key>NSDownloadsFolderUsageDescription</key>
  <string>ThixRescue liest Images, die du im Download-Ordner wählst.</string>
  <key>NSRemovableVolumesUsageDescription</key>
  <string>ThixRescue liest die Platten, die du untersuchen lässt. Geschrieben wird nie.</string>
</dict>
</plist>
PLIST

# A UUID of its own, before signing: with the one of every .NET program macOS takes the app for another one and never asks for "Lokales Netzwerk" (Apple TN3179).
perl "$root/scripts/macho-uuid.pl" "$app/Contents/MacOS/ThixRescue" "info.schmoldt.thixrescue/$rid"

# Ad-hoc signature: Apple Silicon runs only signed code. A Developer ID signature + notarization can replace it later.
codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"

# Update package (MacAppBundle unpacks it with ditto) and disk image for the first installation.
ditto -c -k --keepParent "$app" "$out/ThixRescue-macOS-${arch}.zip"

dmg_root="$work/dmg"
mkdir -p "$dmg_root"
cp -R "$app" "$dmg_root/"
ln -s /Applications "$dmg_root/Programme"
# hdiutil fails now and then with "Resource busy" on the CI runners (Spotlight, a disk image of the run before): try again a few times
for attempt in 1 2 3 4 5; do
  if hdiutil create -volname "ThixRescue" -srcfolder "$dmg_root" -ov -format UDZO "$out/ThixRescue-macOS-${arch}.dmg" >/dev/null; then
    break
  fi
  if [ "$attempt" = 5 ]; then
    echo "hdiutil create failed five times" >&2
    exit 1
  fi
  echo "hdiutil create failed (attempt $attempt), trying again" >&2
  sleep $((attempt * 5))
done

rm -rf "$work"
ls -l "$out"
