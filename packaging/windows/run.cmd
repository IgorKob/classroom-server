@echo off
setlocal
set "CLASSROOM_VPS_URL=https://48.102.49.100:7443/ui/"
echo Classroom Server VPS: %CLASSROOM_VPS_URL%
if not defined CLASSROOM_NO_BROWSER start "" "%CLASSROOM_VPS_URL%"
endlocal
