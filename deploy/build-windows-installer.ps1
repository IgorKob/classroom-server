param([switch]$SkipPublish)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root "artifacts/windows-publish"
$payload = Join-Path $root "artifacts/windows-payload"
$iscc = Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"
if (-not (Test-Path -LiteralPath $iscc)) {
    $iscc = Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"
}
if (-not (Test-Path -LiteralPath $iscc)) { throw "Не найден Inno Setup 6 (ISCC.exe)" }
if (-not $SkipPublish) {
    dotnet publish (Join-Path $root "src/Classroom.Host/Classroom.Host.csproj") `
        -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
        -p:DebugType=None -p:DebugSymbols=false -o $publish
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с ошибкой" }
}
if (Test-Path -LiteralPath $payload) { Remove-Item -LiteralPath $payload -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $payload "docs") | Out-Null
Copy-Item -LiteralPath (Join-Path $publish "Classroom.Host.exe") -Destination $payload
Copy-Item -LiteralPath (Join-Path $publish "e_sqlite3.dll") -Destination $payload
Copy-Item -LiteralPath (Join-Path $root "README.md") -Destination $payload
Copy-Item -LiteralPath (Join-Path $publish "wwwroot") -Destination $payload -Recurse
Copy-Item -LiteralPath (Join-Path $root "docs/ui-preview.html"), (Join-Path $root "docs/ui-preview.png") -Destination (Join-Path $payload "docs")
$run = Get-Content -LiteralPath (Join-Path $root "packaging/windows/run.cmd") -Raw
[IO.File]::WriteAllText((Join-Path $payload "run.cmd"), ($run -replace "(?<!`r)`n", "`r`n"), [Text.UTF8Encoding]::new($false))
& $iscc (Join-Path $root "packaging/windows/ClassroomServer.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC завершился с ошибкой" }
Write-Host "Installer: $(Join-Path $root 'dist/ClassroomServerSetup-1.2.1.exe')"
