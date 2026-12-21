#!/bin/bash
# Inventory a local O11 bundle without launching Studio or loading its assemblies.
# Compatible with the macOS system Bash (3.2).
set -eu
if [ "$#" -ne 1 ] || [ ! -f "$1/Contents/Info.plist" ]; then
    echo 'Usage: bash scripts/inspect-studio-macos.sh "/path/to/Service Studio.app"' >&2
    exit 2
fi
cd -- "$1/Contents"
printf 'Host architecture: %s\n' "$(uname -m)"
if [ "$(uname -s)" = Darwin ]; then
    for key in CFBundleIdentifier CFBundleShortVersionString CFBundleVersion CFBundleExecutable; do
        value=$(/usr/libexec/PlistBuddy -c "Print :$key" Info.plist 2>/dev/null || printf unknown)
        printf '%s: %s\n' "$key" "$value"
    done
fi
# Only report paths relative to Contents and metadata. Never inspect projects or account data.
find . -type f \( -path './MacOS/*' -o -iname '*Skia*.dylib' -o -name 'libcoreclr.dylib' \) \
    -exec file {} \; | grep 'Mach-O' || true
missing=0
for name in OutSystems.Model.V1 OutSystems.Model.Plugins ServiceStudio.PluginAPI \
    ServiceStudio.Framework ServiceStudio.Common ServiceStudio.Plugin.NRWidgets \
    ServiceStudio.Plugin.RESTService SkiaSharp Svg.Skia Svg.Model ShimSkiaSharp; do
    paths=$(find . -type f -name "$name.dll" -print)
    if [ -z "$paths" ]; then
        printf 'Missing loose assembly: %s.dll\n' "$name"
        missing=1
    else
        printf '%s\n' "$paths"
    fi
done
find . -type f -name '*.runtimeconfig.json' -print
if [ "$missing" -ne 0 ]; then
    echo 'Core references incomplete. Check for a different layout or bundled runtime.'
    exit 1
fi
echo 'All Core reference names found. Runtime compatibility still requires a Mac smoke test.'
