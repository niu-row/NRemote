#!/usr/bin/env bash
set -euo pipefail
# FFmpeg's MSVC tool detection expects English banners. Visual Studio can
# have only a localized resource DLL installed (VSLANG then has no effect).
# Translate the no-input version probe, not compilation or linking output.
tool="$1"; shift
case "$tool" in
    cl|link|lib) ;;
    *) exit 2 ;;
esac
if [[ "$#" == 0 || ( "$#" == 1 && "$1" == "-nologo-" ) ]]; then
    output=$("$tool.exe" 2>&1 || true)
    version=$(printf '%s\n' "$output" | grep -Eo '[0-9]+\.[0-9]+\.[0-9]+' | head -1)
    [[ -n "$version" ]] || { printf '%s\n' "$output" >&2; exit 1; }
    case "$tool" in
        cl) printf 'Microsoft (R) C/C++ Optimizing Compiler Version %s for x64\n' "$version" ;;
        link) printf 'Microsoft (R) Incremental Linker Version %s\n' "$version" ;;
        lib) printf 'Microsoft (R) Library Manager Version %s\n' "$version" ;;
    esac
    exit 0
fi
exec "$tool.exe" "$@"
