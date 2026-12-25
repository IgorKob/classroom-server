param([switch]$RemoveData)

$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Запустите PowerShell от имени администратора.'
}
Get-Process ClassroomAgent -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
$service = Get-Service -Name ClassroomAgent -ErrorAction SilentlyContinue
if ($service) {
    Stop-Service -Name ClassroomAgent -Force -ErrorAction SilentlyContinue
    & sc.exe delete ClassroomAgent | Out-Null
}
$startup = [Environment]::GetFolderPath('CommonStartup')
$link = Join-Path $startup 'ClassroomAgent Tray.lnk'
if (Test-Path -LiteralPath $link) { Remove-Item -LiteralPath $link -Force }
if ($RemoveData) {
    $root = Join-Path $env:ProgramData 'ClassroomAgent'
    if (Test-Path -LiteralPath $root) {
        # Remove the explicit ACL so an elevated cleanup can delete files created by SYSTEM.
        & takeown.exe /F $root /R /D Y | Out-Null
        & icacls.exe $root /grant '*S-1-5-32-544:(OI)(CI)F' /T /C | Out-Null
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
Write-Host 'Служба ClassroomAgent удалена. Credential и входящие сохранены, если не указан -RemoveData.'
