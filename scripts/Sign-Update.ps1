param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$PrivateKey,
    [Parameter(Mandatory)][string]$TrustedVerifier,
    [Parameter(Mandatory)][string]$OpenSsl
)
$ErrorActionPreference = 'Stop'
function Resolve-PlainPath([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    $fullPath = $item.FullName
    while ($null -ne $item) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Release and signing tools must use paths without symbolic links or junctions.'
        }
        $item = if ($item -is [IO.FileInfo]) { $item.Directory } else { $item.Parent }
    }
    return $fullPath
}
$directory = Resolve-PlainPath $PackageDirectory
$private = (Resolve-Path -LiteralPath $PrivateKey).Path
$source = Join-Path $directory 'journal-update.unsigned.json'
$public = Join-Path $directory 'update-public-key.pem'
$checker = Resolve-PlainPath $TrustedVerifier
$opensslExe = Resolve-PlainPath $OpenSsl
$packagePrefix = $directory.TrimEnd('\') + '\'
foreach ($tool in @($checker, $opensslExe)) {
    if (-not (Test-Path -LiteralPath $tool -PathType Leaf) -or
        $tool.StartsWith($packagePrefix, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetExtension($tool) -ine '.exe') {
        throw 'Use separately trusted verifier and OpenSSL executables outside the package directory.'
    }
}
$manifest = Join-Path $directory 'journal-update.json'
$signature = Join-Path $directory 'journal-update.sig'
$stagedSignature = Join-Path $directory 'journal-update.sig.part'
foreach ($path in @($manifest, $signature, $stagedSignature)) {
    if (Test-Path -LiteralPath $path) { throw "File already exists: $path" }
}
if ((Get-Item -LiteralPath $source).Length -gt 8192) { throw 'Invalid release manifest size.' }
$release = Get-Content -LiteralPath $source -Raw | ConvertFrom-Json
if ($release.version -cnotmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$' -or
    $release.file -cne "Journal-Desktop-Setup-$($release.version).exe" -or
    $release.product -cne 'DocumentJournal' -or $release.channel -cne 'stable' -or $release.platform -cne 'win-x64' -or
    $release.schema -cnotmatch '^[A-F0-9]{64}$') { throw 'Invalid release manifest.' }
$installer = Get-Item -LiteralPath (Join-Path $directory $release.file)
if ($installer.Length -ne $release.size -or $installer.Length -gt 512MB -or
    (Get-FileHash -LiteralPath $installer.FullName -Algorithm SHA256).Hash -cne $release.sha256) {
    throw 'The installer no longer matches the manifest.'
}
$padding = @('-sigopt', 'rsa_padding_mode:pss', '-sigopt', 'rsa_pss_saltlen:digest')
Push-Location -LiteralPath (Split-Path -Parent $checker)
try {
    & $opensslExe dgst -sha256 -sign $private @padding -out $stagedSignature $source
    if ($LASTEXITCODE -ne 0) { throw 'Signing failed. No release manifest was published.' }
    & $opensslExe dgst -sha256 -verify $public @padding -signature $stagedSignature $source
    if ($LASTEXITCODE -ne 0) { throw 'Signature verification failed. Check the release key.' }
    & $checker --verify-release $directory
    if ($LASTEXITCODE -ne 0) { throw 'The trusted verifier rejected this release.' }
} finally {
    Pop-Location
}
[IO.File]::Move($stagedSignature, $signature)
[IO.File]::Copy($source, $manifest, $false)
Write-Host "Release v$($release.version): upload the installer, journal-update.json and journal-update.sig together."
