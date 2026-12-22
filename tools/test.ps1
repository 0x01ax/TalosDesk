# Runs the unit tests. Exit code is non-zero when a test fails, so a commit hook
# or a build script can gate on it.
#
#   .\tools\test.ps1                 build and run every test
#   .\tools\test.ps1 -Filter Key     only tests whose full name contains "Key"
#   .\tools\test.ps1 -NoBuild        reuse the last build (faster when iterating)
#
# Notes: the test project references the Avalonia app, so this needs the same SDK as
# the app itself (net10.0-windows on Windows). Nothing here touches %APPDATA% - the store
# tests that do need a file work inside %TEMP% and delete it afterwards.
param(
    [string]$Filter = '',
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'

$desk = Split-Path $PSScriptRoot
$project = Join-Path $desk 'TalosDesk.Tests\TalosDesk.Tests.csproj'
if (-not (Test-Path $project)) {
    Write-Host "test project not found: $project" -ForegroundColor Red
    exit 1
}

$testArgs = @($project, '--nologo')
if ($Filter) { $testArgs += @('--filter', "FullyQualifiedName~$Filter") }
if ($NoBuild) { $testArgs += '--no-build' }

Write-Host "== dotnet test" -ForegroundColor Cyan
& dotnet test @testArgs
exit $LASTEXITCODE
