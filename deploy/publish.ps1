param([string]$Runtime = "linux-x64", [string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$output = Join-Path $root "artifacts/publish"
dotnet publish (Join-Path $root "src/Classroom.Host/Classroom.Host.csproj") -c $Configuration -r $Runtime --self-contained true -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $output
Write-Host "Published to $output"
