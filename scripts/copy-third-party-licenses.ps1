param([ValidateSet('Release','Debug')][string]$Configuration='Release')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$deps = Join-Path $root 'artifacts/dependencies'
$target = Join-Path $root "artifacts/native/$Configuration/licenses"
[IO.Directory]::CreateDirectory($target) | Out-Null
Copy-Item -LiteralPath (Join-Path $root "LICENSE") -Destination (Join-Path $target "NRemote-MIT.txt") -Force
$licenses = @{
    'libdatachannel.txt' = 'libdatachannel/LICENSE'
    'libjuice.txt' = 'libdatachannel/deps/libjuice/LICENSE'
    'libSRTP.txt' = 'libdatachannel/deps/libsrtp/LICENSE'
    'usrsctp.txt' = 'libdatachannel/deps/usrsctp/LICENSE.md'
    'plog.txt' = 'libdatachannel/deps/plog/LICENSE'
    'nlohmann-json.txt' = 'libdatachannel/deps/json/LICENSE.MIT'
    'MbedTLS.txt' = 'mbedtls/LICENSE'
    'Opus.txt' = 'opus/COPYING'
    'FFmpeg-LGPL-2.1.txt' = 'ffmpeg/COPYING.LGPLv2.1'
}
foreach ($entry in $licenses.GetEnumerator()) {
    Copy-Item -LiteralPath (Join-Path $deps $entry.Value) -Destination (Join-Path $target $entry.Key) -Force
}
