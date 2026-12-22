@echo off
setlocal
cd /d "%~dp0"
if not defined CLASSROOM_PORT set "CLASSROOM_PORT=7443"
if not defined CLASSROOM_BIND set "CLASSROOM_BIND=127.0.0.1"
if not defined CLASSROOM_TLS_MODE set "CLASSROOM_TLS_MODE=http"
if not defined CLASSROOM_DB set "CLASSROOM_DB=%~dp0data\manager.db"
if not defined CLASSROOM_FILE_DIR set "CLASSROOM_FILE_DIR=%~dp0data\files"
if not defined CLASSROOM_BACKUP_DIR set "CLASSROOM_BACKUP_DIR=%~dp0data\backups"
if not defined CLASSROOM_BOOTSTRAP_USER set "CLASSROOM_BOOTSTRAP_USER=admin"
echo Classroom Server: http://127.0.0.1:%CLASSROOM_PORT%/ui/
curl.exe -s -o NUL --max-time 1 "http://127.0.0.1:%CLASSROOM_PORT%/healthz"
if errorlevel 1 (
  start "Classroom Server" "%~dp0Classroom.Host.exe"
  timeout /t 2 /nobreak >nul
)
if not defined CLASSROOM_NO_BROWSER start "" "http://127.0.0.1:%CLASSROOM_PORT%/ui/"
endlocal
