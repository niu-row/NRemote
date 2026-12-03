param([int]$Jobs = 8)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $root 'artifacts/dependencies/ffmpeg'
$build = Join-Path $root 'artifacts/ffmpeg-build'
$install = Join-Path $root 'artifacts/ffmpeg'
$commit = 'b591b1fc0f69af869a2462963b96ef8aeeb456b6'
if (-not (Test-Path -LiteralPath (Join-Path $source '.git'))) {
    if (Test-Path -LiteralPath $source) { throw 'Unexpected FFmpeg source directory.' }
    git clone --branch n8.1.4 --depth 1 -- https://github.com/FFmpeg/FFmpeg.git $source
    if ($LASTEXITCODE -ne 0) { throw 'FFmpeg source download failed.' }
}
if ((git -C $source rev-parse HEAD) -ne $commit) { throw 'Unexpected FFmpeg revision.' }
$patch = Join-Path $PSScriptRoot 'patches/ffmpeg-hevc-rext.patch'
$expectedTree = 'aadcb3569e82316660cce1375af2ebd8eec923b3'
# Track the exact reviewed patch in the dependency index, not arbitrary local changes.
git -C $source diff --quiet
if ($LASTEXITCODE -ne 0) { throw 'Unexpected unstaged FFmpeg changes.' }
$tree = git -C $source write-tree
if ($tree -eq (git -C $source rev-parse 'HEAD^{tree}')) {
    git -C $source apply --index --check $patch
    if ($LASTEXITCODE -ne 0) { throw 'HEVC RExt backport does not match the pinned source.' }
    git -C $source apply --index $patch
    if ($LASTEXITCODE -ne 0) { throw 'HEVC RExt backport failed.' }
    $tree = git -C $source write-tree
}
if ($tree -ne $expectedTree) { throw 'Unexpected patched FFmpeg source tree.' }
$git = (Get-Command git.exe -ErrorAction Stop).Source
$gitRoot = Split-Path -Parent (Split-Path -Parent $git)
$bash = Join-Path $gitRoot 'usr/bin/bash.exe'
if (!(Test-Path -LiteralPath $bash)) { throw 'Git for Windows Bash is required.' }
$makeRoot = Join-Path $root 'artifacts/tools/make'
$make = Join-Path $makeRoot 'usr/bin/make.exe'
if (!(Test-Path -LiteralPath $make)) {
    # Build-tool only. Do not install MSYS2 globally or package GNU Make.
    $python = (Get-Command python.exe -ErrorAction Stop).Source
    $extract = @'
import hashlib,io,pathlib,tarfile,urllib.request,sys
root=pathlib.Path(sys.argv[1])
url="https://repo.msys2.org/msys/x86_64/make-4.4.1-3-x86_64.pkg.tar.zst"
with urllib.request.urlopen(url,timeout=60) as response:
    data=response.read()
if hashlib.sha256(data).hexdigest()!="af0bdba17f06fe037f0194069adaa31a8fe45f1a11381501896aea1fae37bd5d":
    raise SystemExit("GNU Make package hash mismatch")
with tarfile.open(fileobj=io.BytesIO(data),mode="r:*") as archive:
    archive.extract(archive.getmember("usr/bin/make.exe"),root,filter="data")
'@
    $extract | & $python - $makeRoot
    if ($LASTEXITCODE -ne 0) { throw 'GNU Make extraction failed; Python 3.14+ is required.' }
}
$vswhere = Join-Path 'C:\Program Files (x86)' 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -version '[17.0,18.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs -or $LASTEXITCODE -ne 0) { throw 'VS 2022 x64 C++ build tools required.' }
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
$script = Join-Path $PSScriptRoot 'build-ffmpeg.sh'
$stamp = Join-Path $install 'nremote-build-key.txt'
$key = "$commit|$expectedTree|$((Get-FileHash -LiteralPath $patch -Algorithm SHA256).Hash)|$((Get-FileHash -LiteralPath $script -Algorithm SHA256).Hash)|$((Get-FileHash -LiteralPath (Join-Path $PSScriptRoot "ffmpeg-msvc-tool.sh") -Algorithm SHA256).Hash)|$vs"
if ((Test-Path -LiteralPath $stamp) -and (Get-Content -LiteralPath $stamp -Raw).Trim() -eq $key -and
    (Test-Path -LiteralPath (Join-Path $install 'bin/avcodec-62.dll')) -and
    (Test-Path -LiteralPath (Join-Path $install 'bin/avutil-60.dll')) -and
    (Test-Path -LiteralPath (Join-Path $install 'bin/avcodec.lib')) -and
    (Test-Path -LiteralPath (Join-Path $install 'bin/avutil.lib')) -and
    (Test-Path -LiteralPath (Join-Path $install 'include/libavcodec/avcodec.h'))) { return }
[IO.Directory]::CreateDirectory($build) | Out-Null
$runner = Join-Path $build 'run-build.cmd'
$oldPath = $env:Path
try {
    $env:Path = "$makeRoot\usr\bin;$gitRoot\usr\bin;$oldPath"
    $env:NR_FFMPEG_ROOT = $root
    $env:NR_FFMPEG_JOBS = [string]$Jobs
    $cmd = @"
@echo off
call "$vcvars"
if errorlevel 1 exit /b 1
"$bash" "$script"
exit /b %errorlevel%
"@
    [IO.File]::WriteAllText($runner,$cmd,[Text.Encoding]::ASCII)
    & cmd.exe /d /c $runner
    if ($LASTEXITCODE -ne 0) { throw 'Minimal FFmpeg build failed.' }
    foreach ($f in @('bin/avcodec-62.dll','bin/avutil-60.dll','bin/avcodec.lib','bin/avutil.lib','include/libavcodec/avcodec.h')) {
        if (!(Test-Path -LiteralPath (Join-Path $install $f))) { throw "Incomplete FFmpeg install: $f" }
    }
    [IO.File]::WriteAllText($stamp,$key)
} finally {
    $env:Path = $oldPath
    Remove-Item Env:NR_FFMPEG_ROOT,Env:NR_FFMPEG_JOBS -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $runner -Force -ErrorAction SilentlyContinue
}
