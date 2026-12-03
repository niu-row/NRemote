# One pinned dependency manifest for both preparation and local deployment.
$VddManifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'virtual-display-package.json') -Raw | ConvertFrom-Json
$VddRoot = Join-Path (Split-Path -Parent $PSScriptRoot) ('artifacts/dependencies/vdd-' + $VddManifest.release)
$VddArchive = Join-Path $VddRoot $VddManifest.asset
$VddPackage = Join-Path $VddRoot 'package/VirtualDisplayDriver'
$VddConfig = Join-Path $VddRoot 'configuration/vdd_settings.xml'

function Assert-VddPackage([string]$Path) {
    foreach ($member in $VddManifest.members.PSObject.Properties) {
        $file = Join-Path $Path $member.Name
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $member.Value) {
            throw "Virtual display driver member differs from pinned release: $($member.Name)"
        }
    }
    $sig = Get-AuthenticodeSignature -LiteralPath (Join-Path $Path 'mttvdd.cat')
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Thumbprint -ne $VddManifest.signerThumbprint) {
        throw "Pinned virtual display driver catalog is not trusted: $($sig.Status)"
    }
}
