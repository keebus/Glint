#!/bin/bash
set -euo pipefail

if [[ $# != 2 || ! "$1" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ || ! "$2" =~ ^osx-(arm64|x64)$ ]]; then
    echo "Usage: bash Mac/package.sh v<major>.<minor>.<patch> osx-arm64|osx-x64" >&2
    exit 2
fi

tag="$1"
rid="$2"
arch=arm64
if [[ "$rid" == osx-x64 ]]; then arch=x86_64; fi
if [[ "$(uname -m)" != "$arch" ]]; then
    echo "Build $rid on a native $arch macOS host." >&2
    exit 2
fi
cd "$(dirname "$0")/.."
output="$PWD/artifacts"
mkdir -p "$output"
stage="$(mktemp -d)"
trap 'rm -rf -- "$stage"' EXIT

bundle="$stage/Glint.app"
contents="$bundle/Contents"
bin="$contents/MacOS"
mkdir -p "$bin" "$contents/Resources"
cp Mac/Info.plist "$contents/Info.plist"
cp Assets/Glint.icns "$contents/Resources/"
/usr/libexec/PlistBuddy -c "Set :CFBundleShortVersionString ${tag#v}" "$contents/Info.plist"
/usr/libexec/PlistBuddy -c "Set :CFBundleVersion ${tag#v}" "$contents/Info.plist"

# Single-file hosts bundle their managed assemblies and runtime configuration.
# Copy only Mach-O executables and dylibs into Contents/MacOS for signing.
publish="$stage/publish"
publish_args=(-c Release -r "$rid" --self-contained true -m:1 -p:PublishSingleFile=true -p:DebugType=none -o "$publish")
dotnet publish Glint.Cli/Glint.Cli.csproj "${publish_args[@]}"
dotnet publish Glint.csproj "${publish_args[@]}" --no-restore
voice_helpers=(Glint.Darian Glint.Darian.Nano Glint.Darian.Clear Glint.Kokoro)
cp "$publish/Glint" "$publish/Glint.Cli" "$publish/"*.dylib "$bin/"
for binary in "${voice_helpers[@]}"; do
    cp "$publish/$binary" "$bin/"
    codesign --force --sign - --timestamp=none "$bin/$binary"
done
cp -R "$publish/Darian" "$publish/Kokoro" "$contents/Resources/"
for binary in Glint Glint.Cli libGlintMac.dylib "${voice_helpers[@]}"; do
    xcrun lipo "$bin/$binary" -verify_arch "$arch"
done
find "$bin" -type f -name '*.dylib' -exec codesign --force --sign - --timestamp=none {} \;
codesign --force --sign - --timestamp=none "$bin/Glint.Cli"
codesign --force --sign - --timestamp=none "$bundle"

zip="$output/Glint-$tag-$rid.zip"
ditto -c -k --keepParent "$bundle" "$zip"
ditto -x -k "$zip" "$stage/check"
check_bundle="$stage/check/Glint.app"
check_bin="$check_bundle/Contents/MacOS"
codesign --verify --deep --strict "$check_bundle"
test "$("$check_bin/Glint.Cli" --version)" = "Glint ${tag#v}"
"$check_bin/Glint.Cli" --help | grep -F './Glint.Cli'

python3 - "$check_bin/libGlintMac.dylib" <<'PY'
import ctypes
import sys

desktop = ctypes.CDLL(sys.argv[1])
desktop.GlintListWindows.restype = ctypes.c_void_p
desktop.GlintFree.argtypes = [ctypes.c_void_p]
desktop.GlintFree.restype = None
result = desktop.GlintListWindows()
try:
    if not result or not ctypes.string_at(result).startswith(b"Visible windows"):
        raise SystemExit("Packaged macOS desktop library failed its window-list smoke test.")
finally:
    desktop.GlintFree(result)
PY

"$check_bin/Glint" > "$stage/startup.log" 2>&1 &
gui_pid=$!
sleep 3
if ! kill -0 "$gui_pid" 2>/dev/null; then
    cat "$stage/startup.log" >&2
    exit 1
fi
kill "$gui_pid"
wait "$gui_pid" || true
printf 'Packaged and checked %s\n' "$zip"
