$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cache = Join-Path $root 'artifacts/dependencies'
[IO.Directory]::CreateDirectory($cache) | Out-Null

function Get-PinnedSource([string]$Name, [string]$Url, [string]$Tag, [string]$Commit) {
    $path = Join-Path $cache $Name
    if (-not (Test-Path -LiteralPath (Join-Path $path '.git'))) {
        if (Test-Path -LiteralPath $path) { throw "Unexpected existing dependency directory: $path" }
        git clone --branch $Tag --depth 1 --recurse-submodules --shallow-submodules -- $Url $path
        if ($LASTEXITCODE -ne 0) { throw "Failed to fetch $Name." }
    }
    $head = git -C $path rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -ne $Commit) { throw "$Name source revision differs from the pinned commit." }
    $status = @(git -C $path submodule status --recursive)
    if ($LASTEXITCODE -ne 0) { throw "Cannot inspect $Name submodules." }
    if ($status | Where-Object { $_ -match '^[-+U]' }) {
        git -C $path submodule update --init --recursive --depth 1
        if ($LASTEXITCODE -ne 0) { throw "Cannot restore $Name submodules." }
    }
    $dirty = @(git -C $path status --porcelain --untracked-files=no --ignore-submodules=none)
    if ($LASTEXITCODE -ne 0 -or $dirty.Count -ne 0) { throw "$Name has modified source files." }
    Write-Output "$Name $Commit"
}
$dependencies = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'native-dependencies.json') -Raw | ConvertFrom-Json
foreach ($dep in $dependencies) {
    Get-PinnedSource $dep.name $dep.url $dep.tag $dep.commit
}