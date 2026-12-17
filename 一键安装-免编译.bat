@echo off
setlocal
cd /d "%~dp0"

echo.
echo  ============================================================
echo    MPlot  /  Installer (prebuilt DLL, no local build)
echo  ============================================================
echo.
echo  Use this when the normal installer's on-site compile fails
echo  on this PC. It installs the DLL that was already compiled
echo  against AutoCAD 2014 (R19.1), skipping source compilation.
echo.

set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "PS=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"

rem The prebuilt DLL ships inside the bundle; fall back to build\ if missing.
set "PREBUILT=%~dp0Bundle\MPlot.bundle\Contents\MPlot.dll"
if not exist "%PREBUILT%" set "PREBUILT=%~dp0build\MPlot.dll"
if not exist "%PREBUILT%" (
  echo  [X] Prebuilt DLL not found. Nothing installed.
  pause
  exit /b 1
)

"%PS%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\install.ps1" -PrebuiltDll "%PREBUILT%" %*
set "RC=%ERRORLEVEL%"

echo.
if "%RC%"=="0" (
  echo  [OK] Installed the prebuilt DLL. Restart AutoCAD, then run MP_VERSION
  echo       in the command line to confirm the loaded version and DLL path.
) else if "%RC%"=="2" (
  echo  [i] Switched to the admin window, check the result there.
) else (
  echo  [X] Installer stopped with code %RC^%. See install.log in this folder.
)
echo.
pause
exit /b %RC%
