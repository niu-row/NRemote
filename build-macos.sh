#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
root="$PWD"
[[ "$(uname -s)" == Darwin ]] || { echo "macOS is required." >&2; exit 1; }
configuration=Release
test_native=false
sign_identity="${NREMOTE_SIGN_IDENTITY:--}"
while (($#)); do
    case "$1" in
        --debug) configuration=Debug ;;
        --test) test_native=true ;;
        *) echo "Usage: bash build-macos.sh [--debug] [--test]" >&2; exit 2 ;;
    esac
    shift
done
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
if [[ -x "$root/artifacts/tools/dotnet/dotnet" ]]; then dotnet="$root/artifacts/tools/dotnet/dotnet"; else dotnet="$(command -v dotnet)"; fi
if [[ -x "$root/artifacts/tools/cmake/cmake/data/bin/cmake" ]]; then cmake="$root/artifacts/tools/cmake/cmake/data/bin/cmake"; else cmake="$(command -v cmake)"; fi
arch="$(uname -m)"
case "$arch" in arm64) rid=osx-arm64;; x86_64) rid=osx-x64;; *) echo "Unsupported Mac architecture";exit 1;;esac
bash scripts/prepare-dependencies.sh
"$cmake" -S . -B artifacts/native-build-macos -DCMAKE_BUILD_TYPE="$configuration" -DCMAKE_OSX_ARCHITECTURES="$arch" -DCMAKE_OSX_DEPLOYMENT_TARGET=13.0
"$cmake" --build artifacts/native-build-macos --target NRemote.Mac.Media --parallel 8
if "$test_native"; then
    "$cmake" --build artifacts/native-build-macos --target NRemote.Mac.CodecProbe NRemote.Mac.FullscreenProbe NRemote.TransportTimingProbe --parallel 8
    artifacts/tests/NRemote.Mac.CodecProbe
    artifacts/tests/NRemote.Mac.FullscreenProbe
    artifacts/tests/NRemote.TransportTimingProbe
    "$dotnet" run --project tests/NRemote.Portable.Tests -c "$configuration"
    "$dotnet" run --project tests/NRemote.Mac.Tests -c "$configuration"
fi
app="$root/artifacts/macos/$configuration/NRemote.app"
stage="$(mktemp -d "$root/artifacts/macos-stage.XXXXXXXX")"
trap 'rm -rf "$stage"' EXIT
bundle="$stage/NRemote.app"
mkdir -p "$bundle/Contents/MacOS" "$bundle/Contents/Resources/licenses"
"$dotnet" publish src/NRemote.Mac.App/NRemote.Mac.App.csproj -c "$configuration" -r "$rid" --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false -p:DebugType=None -p:DebugSymbols=false -o "$bundle/Contents/MacOS" --nologo
cp src/NRemote.Mac.App/Info.plist "$bundle/Contents/Info.plist"
for name in NRemote.icns NRemoteBrand.png NRemoteMenuTemplate.png NRemoteMenuTemplate@2x.png; do
    cp "assets/branding/$name" "$bundle/Contents/Resources/$name"
done
cp LICENSE "$bundle/Contents/Resources/licenses/NRemote-MIT.txt"
deps="$root/artifacts/dependencies"
for entry in 'libdatachannel:libdatachannel/LICENSE' 'libjuice:libdatachannel/deps/libjuice/LICENSE' 'libSRTP:libdatachannel/deps/libsrtp/LICENSE' 'usrsctp:libdatachannel/deps/usrsctp/LICENSE.md' 'plog:libdatachannel/deps/plog/LICENSE' 'nlohmann-json:libdatachannel/deps/json/LICENSE.MIT' 'MbedTLS:mbedtls/LICENSE' 'Opus:opus/COPYING'; do
    name="${entry%%:*}"; path="${entry#*:}"
    cp "$deps/$path" "$bundle/Contents/Resources/licenses/$name.txt"
done
for binary in "$bundle/Contents/MacOS/"*.dylib; do codesign --force --sign "$sign_identity" "$binary" >/dev/null; done
codesign --force --sign "$sign_identity" "$bundle"
codesign --verify --deep --strict "$bundle"
mkdir -p "$(dirname "$app")"
# Only replace our generated output, never an installed or running app.
if [[ -d "$app" ]]; then
    if pgrep -f "$app/Contents/MacOS/NRemote.Mac.App" >/dev/null; then echo "Close the existing NRemote app before replacing it." >&2;exit 1;fi
    rm -rf "$app"
fi
mv "$bundle" "$app"
echo "macOS development application: $app"
"$app/Contents/MacOS/NRemote.Mac.App" --inspect
