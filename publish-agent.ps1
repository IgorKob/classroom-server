param([string]$Runtime = 'win-x64')

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$output = Join-Path $root 'dist\agent'
dotnet publish (Join-Path $root 'src\Classroom.Agent\Classroom.Agent.csproj') -c Release `
    -r $Runtime --self-contained true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $output
if ($LASTEXITCODE -ne 0) { throw 'Публикация ClassroomAgent не удалась.' }
$exe = Join-Path $output 'ClassroomAgent.exe'
$hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
Write-Host "ClassroomAgent: $exe"
Write-Host "SHA-256: $hash"
