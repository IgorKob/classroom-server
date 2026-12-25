param(
    [Parameter(Mandatory = $true)][string]$ExePath,
    [Parameter(Mandatory = $true)][string]$CoreUrl,
    [Parameter(Mandatory = $true)][string]$CertificatePinSha256,
    [string]$RegistrationKey = ''
)

$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Запустите PowerShell от имени администратора.'
}
$exe = (Resolve-Path -LiteralPath $ExePath).Path
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Не найден $exe" }
if ($CoreUrl -notmatch '^https://' -and $CoreUrl -notmatch '^http://(127\.0\.0\.1|localhost)') {
    throw 'CoreUrl должен быть HTTPS (HTTP допустим только для локальной проверки).'
}
if ($CertificatePinSha256 -replace '[: ]', '' -notmatch '^[0-9a-fA-F]{64}$') {
    throw 'CertificatePinSha256 должен быть SHA-256 отпечатком сертификата в hex.'
}

$root = Join-Path $env:ProgramData 'ClassroomAgent'
New-Item -ItemType Directory -Path $root -Force | Out-Null
# SYSTEM/Administrators manage the agent. Ordinary users may only read public
# status, logs and Inbox; credential.dat additionally gets an owner-only DACL
# from the agent (DPAPI Machine ciphertext).
& icacls.exe $root /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Не удалось настроить ACL каталога ClassroomAgent.' }

$config = [ordered]@{ coreUrl = $CoreUrl.TrimEnd('/'); certificatePinSha256 = $CertificatePinSha256.Trim() }
if ($RegistrationKey) { $config.registrationKey = $RegistrationKey }
$configPath = Join-Path $root 'agent.json'
$config | ConvertTo-Json | Set-Content -LiteralPath $configPath -Encoding utf8
& icacls.exe $configPath /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Не удалось настроить ACL agent.json.' }

$existing = Get-Service -Name ClassroomAgent -ErrorAction SilentlyContinue
if ($existing) {
    Stop-Service -Name ClassroomAgent -Force -ErrorAction SilentlyContinue
    & sc.exe delete ClassroomAgent | Out-Null
    Start-Sleep -Milliseconds 500
}
$binPath = '"' + $exe + '" --service'
New-Service -Name ClassroomAgent -BinaryPathName $binPath -DisplayName 'ClassroomAgent' `
    -Description 'Агент учебного ПК: регистрация, доставка, инвентаризация и телеметрия.' `
    -StartupType Automatic | Out-Null
& sc.exe config ClassroomAgent obj= LocalSystem start= auto | Out-Null
& sc.exe failure ClassroomAgent reset= 60 actions= restart/5000/restart/15000/restart/30000 | Out-Null

# Optional user helper: the tray starts in the interactive session and only reads public files.
$trayCommand = '"' + $exe + '" --tray'
$startup = [Environment]::GetFolderPath('CommonStartup')
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path $startup 'ClassroomAgent Tray.lnk'))
$shortcut.TargetPath = $exe
$shortcut.Arguments = '--tray'
$shortcut.Description = 'ClassroomAgent: входящие и уведомления'
$shortcut.Save()

Start-Service -Name ClassroomAgent
Start-Process -FilePath $exe -ArgumentList '--tray' -WindowStyle Hidden
Write-Host "ClassroomAgent установлен. Служба: $((Get-Service ClassroomAgent).Status). Трей: $trayCommand"
