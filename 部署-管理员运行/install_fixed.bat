@echo off
setlocal
chcp 65001 >nul
title K-BatchPlot 预编译 DLL 安装（转调 tools\install.ps1）

:: ============================================================
::  ★ 2026-12-12 审计 P0-1 重写
::  旧版本是「第二条安装路径」：硬编码目标目录，不建 bundle、不写 PackageContents.xml、
::  不查冲突 bundle、不清 uninstalled.flag、不验 DLL 体积。新用户必失败；
::  卸载过再跑还报「成功」但菜单永不出现（标记没清）。
::  现在本脚本只做一件事：把现成的 MPlot_fixed.dll 交给 tools\install.ps1，
::  建 bundle / 冲突检查 / 清标记 / SeriesMin / 部署自检全部复用同一条路径。
:: ============================================================

set "HERE=%~dp0"
set "DLL=%HERE%MPlot_fixed.dll"
set "PS1=%HERE%..\tools\install.ps1"

echo.
echo ============================================================
echo  K-BatchPlot 预编译 DLL 安装
echo ============================================================
echo.

if not exist "%DLL%" (
  echo [X] 找不到 MPlot_fixed.dll
  echo     请把它放在本脚本旁边：%HERE%
  echo.
  pause
  exit /b 1
)

if not exist "%PS1%" (
  echo [X] 找不到 tools\install.ps1
  echo     本安装包必须放在完整仓库目录里（与 src / tools 同级），不能单独拷出去用。
  echo     缺少：%PS1%
  echo.
  echo     建议：直接运行仓库根目录的「一键安装.bat」，它会现场编译并部署。
  echo.
  pause
  exit /b 1
)

:: 64 位 cmd 里 System32 就是 64 位；32 位进程要用 Sysnative 别名绕开重定向
set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "PS=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"

"%PS%" -NoProfile -ExecutionPolicy Bypass -File "%PS1%" -PrebuiltDll "%DLL%"
set "RC=%ERRORLEVEL%"

echo.
if "%RC%"=="0" (
  echo  [OK] 安装完成。请完全关闭 AutoCAD / 天正后重新打开。
) else if "%RC%"=="2" (
  echo  [i] 已转到管理员窗口继续安装，请到那个窗口看结果。
) else (
  echo  [X] 安装未成功，退出码 %RC%。上方已列出原因。
)
echo.
pause
exit /b %RC%
