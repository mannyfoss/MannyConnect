# Builds self-contained MannyConnect packages into .\publish\<runtime>\
# Usage:  .\build.ps1                 (Windows x64 only)
#         .\build.ps1 -All            (Windows, Linux and macOS)
param([switch]$All)
$ErrorActionPreference = "Stop"
$env:AVALONIA_TELEMETRY_OPTOUT = "1"; $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$runtimes = @("win-x64")
if ($All) { $runtimes += @("win-arm64", "linux-x64", "osx-x64", "osx-arm64") }
dotnet test tests/MannyConnect.Tests
foreach ($rid in $runtimes) {
    dotnet publish src/MannyConnect.App -c Release -f $(if ($rid -like "win-*") { "net10.0-windows" } else { "net10.0" }) -r $rid --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -o "publish/$rid"
}
Write-Host "Done. Output is in .\publish"
