param([switch]$Integration, [string]$Filter)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Write-Host 'Local SQLite tests use fresh files in .local/test-runs. No server or accounts are used.'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$arguments = @('test', "$root\Journal.sln", '--configuration', 'Release', '--nologo', '--logger', "trx;LogFilePrefix=desktop-$stamp", '--results-directory', "$root\artifacts\test-results\desktop")
if ($Filter) { $arguments += @('--filter', $Filter) }
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw "Tests failed (exit $LASTEXITCODE)." }
