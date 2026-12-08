param([switch]$FrameworkDependent, [switch]$Installer, [string]$IsccPath, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src\Journal.Client\Journal.Client.csproj'
$key = Join-Path $root 'installer\UpdatePublicKey.pem'
if (Test-Path -LiteralPath $key -PathType Leaf) {
    $pem = (Get-Content -LiteralPath $key -Raw).Trim()
    if ($pem -cnotmatch '\A-----BEGIN PUBLIC KEY-----\r?\n(?:[A-Za-z0-9+/=]+\r?\n)+-----END PUBLIC KEY-----\z') {
        throw 'UpdatePublicKey.pem must contain exactly one public key and no private material.'
    }
}
$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts\sqlite-desktop' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path $OutputDirectory) { throw "Output already exists: $OutputDirectory. Choose a fresh -OutputDirectory; existing packages are never overwritten." }
if ($Installer -and $FrameworkDependent) { throw 'Build the installer as self-contained; use -FrameworkDependent for the ZIP only.' }
$destination = Join-Path $OutputDirectory 'client'
$hostProperty = @()
if ($Installer) {
    $hostProject = Join-Path $root 'src\Journal.UpdateHost\Journal.UpdateHost.csproj'
    $hostOutput = Join-Path $OutputDirectory 'update-host'
    & dotnet publish $hostProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $hostOutput --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Update host publish failed.' }
    $hostProperty = @("-p:UpdateHostPath=$(Join-Path $hostOutput 'Journal.UpdateHost.exe')")
}
& dotnet publish $project -c Release -r win-x64 --self-contained $selfContained -p:DebugType=None -p:DebugSymbols=false @hostProperty -o $destination --nologo
if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
$unexpected = Get-ChildItem $destination -Recurse -File | Where-Object { $_.Name -match '(?i)^(Journal\.Server\.|appsettings\.Local\.json$)|\.(db|sqlite|sqlite3|pfx|key)$' -or $_.FullName -match '\\\.local\\' }
if ($unexpected) { throw 'Refusing to package server binaries, local data or secrets. Inspect the output; nothing was deleted.' }
Copy-Item "$root\docs\INSTALLATION.md", "$root\docs\SECURITY.md", "$root\docs\USER_GUIDE.md", "$root\docs\OCR.md", "$root\THIRD_PARTY.md", "$root\deploy\appsettings.Local.example.json" -Destination $destination
Compress-Archive -Path "$destination\*" -DestinationPath "$OutputDirectory\Journal-Desktop-win-x64.zip"
if ($Installer) {
    if (-not $IsccPath) {
        $compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($compiler) { $IsccPath = $compiler.Source }
        elseif (Test-Path "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") { $IsccPath = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" }
    }
    if (-not $IsccPath -or -not (Test-Path $IsccPath)) { throw 'Desktop ZIP is ready. Install Inno Setup 6 and pass -IsccPath to build the installer.' }
    [xml]$settings = Get-Content -LiteralPath $project -Raw
    $version = $settings.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Set the client version to X.Y.Z before building the installer.' }
    & $IsccPath "/DAppVersion=$version" "/DPublishDir=$destination" "/DPackageDir=$OutputDirectory" "$root\installer\Journal.iss"
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
    if (Test-Path -LiteralPath $key -PathType Leaf) {
        $schemaFile = Join-Path $OutputDirectory 'update-schema.txt'
        $schemaCommand = Start-Process -FilePath (Join-Path $destination 'Journal.Client.exe') `
            -ArgumentList '--write-update-schema', ('"' + $schemaFile + '"') -Wait -PassThru
        if ($schemaCommand.ExitCode -ne 0) { throw 'The packaged client could not calculate its SQLite schema fingerprint.' }
        $schema = [IO.File]::ReadAllText($schemaFile)
        if ($schema -cnotmatch '\A[0-9A-F]{64}\z') { throw 'Invalid SQLite schema fingerprint.' }
        $setup = Get-Item -LiteralPath (Join-Path $OutputDirectory "Journal-Desktop-Setup-$version.exe")
        $manifest = [ordered]@{
            product = 'DocumentJournal'; channel = 'stable'; platform = 'win-x64'; version = $version
            schema = $schema; file = $setup.Name; size = $setup.Length
            sha256 = (Get-FileHash -LiteralPath $setup.FullName -Algorithm SHA256).Hash
        } | ConvertTo-Json -Compress
        [IO.File]::WriteAllText((Join-Path $OutputDirectory 'journal-update.unsigned.json'), $manifest, [Text.UTF8Encoding]::new($false))
        Copy-Item -LiteralPath $key -Destination (Join-Path $OutputDirectory 'update-public-key.pem')
    }
}
