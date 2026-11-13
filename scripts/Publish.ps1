param([switch]$FrameworkDependent, [switch]$Installer, [string]$IsccPath, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts\sqlite-desktop' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path $OutputDirectory) { throw "Output already exists: $OutputDirectory. Choose a fresh -OutputDirectory; existing packages are never overwritten." }
$destination = Join-Path $OutputDirectory 'client'
& dotnet publish "$root\src\Journal.Client\Journal.Client.csproj" -c Release -r win-x64 --self-contained $selfContained -p:DebugType=None -p:DebugSymbols=false -o $destination --nologo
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
    & $IsccPath "/DPublishDir=$destination" "/DPackageDir=$OutputDirectory" "$root\installer\Journal.iss"
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
}
