[CmdletBinding()]
param([string[]]$Mode = @())
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'virtual-display-package.ps1')
$dir=$VddRoot; $zip=$VddArchive; $package=$VddPackage; $config=$VddConfig
$uri="https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/$($VddManifest.release)/$($VddManifest.asset)"
$archiveHash=$VddManifest.archiveSha256
[IO.Directory]::CreateDirectory($dir) | Out-Null
if (-not (Test-Path -LiteralPath $zip)) {
    $download = "$zip.download"
    try {
        curl.exe -fL --connect-timeout 15 --max-time 90 -o $download $uri
        if ($LASTEXITCODE -ne 0) { throw 'Driver download failed.' }
        if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $archiveHash) {
            throw 'Official release archive checksum mismatch.'
        }
        Move-Item -LiteralPath $download -Destination $zip
    } finally { if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force } }
}
if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $archiveHash) {
    throw 'Cached driver archive checksum mismatch. Refusing to use it.'
}
if (-not (Test-Path -LiteralPath $package)) {
    Expand-Archive -LiteralPath $zip -DestinationPath (Join-Path $dir 'package')
}
Assert-VddPackage $package
$inf = Get-Content -LiteralPath (Join-Path $package 'MttVDD.inf') -Raw
if ($inf -notmatch '(?im)^\[Standard\.NTamd64\]' -or $inf -notmatch '(?i)Root\\MttVDD') {
    throw 'Unexpected driver hardware ID or architecture.'
}
# Read the upstream configuration from the checksum-verified archive rather
# than trusting or modifying a globally installed driver configuration.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entry = $archive.Entries | Where-Object { $_.FullName -match '(?i)(^|/)vdd_settings\.xml$' } | Select-Object -First 1
    if (!$entry) { throw 'Driver configuration not found in archive.' }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { [xml]$xml = $reader.ReadToEnd() } finally { $reader.Dispose() }
} finally { $archive.Dispose() }
$xml.vdd_settings.monitors.count = '1'
$globalRates=$xml.SelectSingleNode("/vdd_settings/global")
$globalRates.RemoveAll()
foreach ($hz in @(60,90,120,144)) {
    $element = $xml.CreateElement('g_refresh_rate'); $element.InnerText = [string]$hz
    [void]$globalRates.AppendChild($element)
}
$resolutionList=$xml.SelectSingleNode("/vdd_settings/resolutions")
$resolutionList.RemoveAll()
# The pinned IddCx driver has a finite timing/EDID budget. Limit the
# default expanded mode set rather than generating a Cartesian product
# of dozens of resolutions and refresh rates.
$standard = @(
    '1280x720','1280x800','1600x900','1920x1080','1920x1200','2048x1280',
    '2560x1440','2560x1600','2880x1800','3000x2000','3360x2100',
    '3440x1440','3840x2160','3840x2400'
)
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($entry in @($standard | ForEach-Object { "$_@30" }) + $Mode) {
    if ($entry -notmatch '^(\d{3,4})x(\d{3,4})@(\d{1,3})$') { throw "Invalid mode: $entry (use widthxheight@Hz)" }
    $w=[int]$Matches[1]; $h=[int]$Matches[2]; $hz=[int]$Matches[3]
    if ($w -lt 320 -or $h -lt 200 -or $w -gt 8192 -or $h -gt 8192 -or $w%2 -or $h%2 -or
        $w*$h -gt 33177600 -or $hz -lt 24 -or $hz -gt 240) { throw "Unsupported mode bounds: $entry" }
    if (!$seen.Add("${w}x${h}@${hz}")) { continue }
    $node=$xml.CreateElement('resolution')
    foreach ($pair in @(@('width',$w),@('height',$h),@('refresh_rate',$hz))) {
        $element=$xml.CreateElement($pair[0]);$element.InnerText=[string]$pair[1];[void]$node.AppendChild($element)
    }
    [void]$resolutionList.AppendChild($node)
}
$expanded = $seen.Count * (1 + @($globalRates.g_refresh_rate).Count)
if ($expanded -gt 80) {
    throw "The pinned provider is limited to 80 expanded timing entries; reduce custom modes ($expanded requested)."
}
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($config)) | Out-Null
$xml.Save($config)
Write-Host "Verified upstream signed x64 driver: $package"
Write-Host "Prepared $($seen.Count) resolution entries (at most $expanded expanded timings): $config"
Write-Host 'No device, driver store, registry, or system configuration was changed.'
