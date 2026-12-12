@echo off
setlocal
chcp 65001 >nul
title K-BatchPlot overlay merge and preview installer

:: ---- auto elevate to administrator ----
net session >nul 2>&1
if %errorlevel% neq 0 (
  echo Requesting administrator privilege...
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)

set "SRC=%~dp0MPlot_fixed.dll"
set "DST=C:\Program Files\Autodesk\ApplicationPlugins\MPlot.bundle\Contents"
set "DLL=%DST%\MPlot.dll"

echo.
echo ============================================================
echo  K-BatchPlot - install overlay merge and preview fix (Program Files copy)
echo ============================================================
echo.
echo Source : %SRC%
echo Target : %DLL%
echo.

if not exist "%SRC%" (
  echo [ERROR] Fixed DLL not found: %SRC%
  echo Put MPlot_fixed.dll next to this bat file.
  goto :end
)
if not exist "%DST%" (
  echo [ERROR] Target folder not found: %DST%
  goto :end
)

:: ---- check AutoCAD running ----
tasklist /FI "IMAGENAME eq acad.exe" 2>nul | find /i "acad.exe" >nul
if %errorlevel% equ 0 (
  echo.
  echo [WARN] AutoCAD/Tianzheng is running. DLL is locked.
  echo Please CLOSE all AutoCAD / Tianzheng windows, then run this again.
  echo.
  choice /C YN /N /M "Continue anyway? (Y/N): "
  if errorlevel 2 goto :end
)

:: ---- backup original DLL (keep, do not delete) ----
if exist "%DLL%" (
  copy /Y "%DLL%" "%DLL%.bak" >nul
  echo Backup  : %DLL%.bak  ^(original preserved^)
)

:: ---- copy fixed DLL ----
copy /Y "%SRC%" "%DLL%" >nul
if %errorlevel% neq 0 (
  echo [ERROR] Copy FAILED. Make sure AutoCAD is closed and you are administrator.
  goto :end
)

echo.
echo [OK] Fixed DLL installed into Program Files folder.
echo      Original DLL was backed up as MPlot.dll.bak (not deleted).
echo.
echo Next: fully CLOSE and REOPEN Tianzheng / AutoCAD.
echo       Frame batch: after picking areas, red boxes and order numbers appear.
echo       Frame list: use "Order Marks" / "Clear Marks" to check on drawing.
echo       Export page: merge checkbox and merged PDF name are on the list.
echo       Row preview still works with any installed image printer.
echo.

:end
echo.
pause
