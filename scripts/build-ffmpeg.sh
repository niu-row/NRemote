#!/usr/bin/env bash
set -euo pipefail
root="$(cygpath -u "$NR_FFMPEG_ROOT")"
source="$root/artifacts/dependencies/ffmpeg"
build="$root/artifacts/ffmpeg-build"
prefix="$root/artifacts/ffmpeg"
export PATH="$(cygpath -u "$VCToolsInstallDir")/bin/Hostx64/x64:$PATH"
export LC_ALL=C
cd "$build"
if [[ -f ffbuild/config.mak ]]; then make distclean; fi
"$source/configure" --prefix="$prefix" --toolchain=msvc --arch=x86_64 \
  --cc="bash $root/scripts/ffmpeg-msvc-tool.sh cl" --cxx="bash $root/scripts/ffmpeg-msvc-tool.sh cl" \
  --ld="bash $root/scripts/ffmpeg-msvc-tool.sh link" --ar="bash $root/scripts/ffmpeg-msvc-tool.sh lib" \
  --disable-all --enable-avcodec --enable-avutil --enable-decoder=hevc \
  --enable-hwaccel=hevc_d3d11va,hevc_d3d11va2 --enable-d3d11va --disable-autodetect \
  --enable-shared --disable-static --disable-x86asm --disable-inline-asm \
  --disable-programs --disable-doc --disable-network --disable-debug \
  --disable-gpl --disable-nonfree --disable-version3 --enable-w32threads
make -j"$NR_FFMPEG_JOBS"
make install
