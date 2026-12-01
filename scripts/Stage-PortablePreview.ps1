#Requires -Version 7.2

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PortableZipPath,
    [Parameter(Mandatory)][string]$DestinationDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$archive = Get-Item -LiteralPath $PortableZipPath
if ($archive -isnot [IO.FileInfo] -or $archive.Name -cnotmatch '^Snoop\.(?<version>\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)\.zip$') {
    throw 'Expected a versioned Snoop portable ZIP from the Windows build.'
}
$version = $Matches['version']
$expected = (Get-Content -LiteralPath ($archive.FullName + '.sha256') -Raw).Trim()
$hash = (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256).Hash
if ($expected -notmatch '^[0-9a-f]{64}$' -or $hash -ne $expected) {
    throw 'The portable ZIP does not match the Windows build SHA-256.'
}

$destination = (New-Item -Path $DestinationDirectory -ItemType Directory -Force).FullName
$assetName = "SnoopNext-$version-portable.zip"
$asset = Join-Path $destination $assetName
Copy-Item -LiteralPath $archive.FullName -Destination $asset
if ((Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash -ne $hash) {
    throw 'The staged ZIP does not match the verified Windows build ZIP.'
}
[IO.File]::WriteAllText("$asset.sha256", "$($hash.ToLowerInvariant())  $assetName$([char]10)", [Text.Encoding]::ASCII)
Write-Host "Staged $assetName and verified its SHA-256."
