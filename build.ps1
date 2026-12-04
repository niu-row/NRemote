param([ValidateSet('Release','Debug')][string]$Configuration='Release', [switch]$Test)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
Push-Location -LiteralPath $root
try {
    $cmake = Get-Command cmake -ErrorAction SilentlyContinue
    $cmakePath = if ($cmake) { $cmake.Source } else { $null }
    if (-not $cmakePath) {
        $vswhere = Join-Path 'C:\Program Files (x86)' 'Microsoft Visual Studio\Installer\vswhere.exe'
        $vs = & $vswhere -latest -version '[17.0,18.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($LASTEXITCODE -ne 0 -or -not $vs) { throw 'Visual Studio 2022 C++ build tools required.' }
        $cmakePath = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
    }
    if (-not (Test-Path -LiteralPath $cmakePath)) { throw 'CMake not found.' }
    & (Join-Path $root 'scripts\prepare-dependencies.ps1')
    & (Join-Path $root 'scripts\prepare-windows-media.ps1')
    & $cmakePath --preset windows-x64
    if ($LASTEXITCODE -ne 0) { throw 'Native configure failed.' }
    & $cmakePath --build --preset $Configuration.ToLowerInvariant() --target NRemote.Native --parallel 8
    if ($LASTEXITCODE -ne 0) { throw 'Native build failed.' }
    & (Join-Path $root 'scripts\copy-third-party-licenses.ps1') -Configuration $Configuration
    dotnet build NRemote.slnx -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Managed build failed.' }
    if ($Test) {
        & $cmakePath --build --preset $Configuration.ToLowerInvariant() --target NRemote.TransportTimingProbe --parallel 8
        if ($LASTEXITCODE -ne 0) { throw 'Timing probe build failed.' }
        & (Join-Path $root "artifacts/tests/$Configuration/NRemote.TransportTimingProbe.exe")
        if ($LASTEXITCODE -ne 0) { throw 'Transport timing verification failed.' }
        dotnet run --project tests/NRemote.Portable.Tests/NRemote.Portable.Tests.csproj -c $Configuration --no-build
        if ($LASTEXITCODE -ne 0) { throw 'Portable verification failed.' }
        dotnet run --project tests/NRemote.Tests/NRemote.Tests.csproj -c $Configuration --no-build
        if ($LASTEXITCODE -ne 0) { throw 'Verification failed.' }
    }
} finally { Pop-Location }
