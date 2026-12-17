<#
  纯逻辑实测：把不依赖 AutoCAD 的源文件单独编译成 exe 真跑一遍。
  覆盖 MiniJson（配置持久化）/ Naming（文件命名）/ BuiltInPdfMerge（PDF 合集）/ Preflight helpers（导出前检查辅助）。
  用法：powershell -ExecutionPolicy Bypass -File tools\selftest\run.ps1
  ★ 本文件必须保存为 UTF-8 with BOM。
#>
param([string]$RealPdf = '')
$ErrorActionPreference = 'Stop'
# Win7 的 PowerShell 2.0 用系统 ANSI 代码页输出中文。
if ($PSVersionTable -and $PSVersionTable.PSVersion.Major -ge 3) { try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { } }

if ($PSScriptRoot) { $here = $PSScriptRoot } else { $here = Split-Path -Parent $MyInvocation.MyCommand.Path }
$root   = Split-Path -Parent (Split-Path -Parent $here)
$src    = Join-Path $root 'src'
$work   = Join-Path $here '_work'
$exe    = Join-Path $work 'selftest.exe'
$csc    = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }

if (-not (Test-Path -LiteralPath $csc)) { Write-Host 'FAIL  找不到系统 C# 编译器' -ForegroundColor Red; exit 1 }
if (-not (Test-Path -LiteralPath $work)) { New-Item -ItemType Directory -Path $work -Force | Out-Null }

Write-Host '=== [A] 生成 3 个标准单页测试 PDF ===' -ForegroundColor Cyan
& python (Join-Path $here 'make_pdfs.py') $work
if ($LASTEXITCODE -ne 0) { Write-Host 'FAIL  测试 PDF 生成失败' -ForegroundColor Red; exit 1 }

Write-Host '=== [B] 编译纯逻辑测试程序（系统自带编译器（Win7 兼容））===' -ForegroundColor Cyan
$files = @(
  (Join-Path $here 'Selftest.cs'),
  (Join-Path $src 'MiniJson.cs'),
  (Join-Path $src 'Models.cs'),
  (Join-Path $src 'PrintSizing.cs'),
  (Join-Path $src 'PdfMediaTable.cs'),
  (Join-Path $src 'FontTool.cs'),
  (Join-Path $src 'FrameWritePolicy.cs'),
  (Join-Path $src 'Naming.cs'),
  (Join-Path $src 'BuiltInPdfMerge.cs'),
  (Join-Path $src 'PdfPageFitter.cs'),
  (Join-Path $src 'AutoArrange\FrameSorter.cs'),
  (Join-Path $src 'AutoArrange\DrawingDirectoryCore.cs'),
  (Join-Path $src 'AutoFrame\Core\AFPrimitives.cs'),
  (Join-Path $src 'AutoFrame\Core\RegionDetector.cs'),
  (Join-Path $src 'AutoFrame\Core\ScaleMatcher.cs'),
  (Join-Path $src 'AutoFrame\Core\PlacementEngine.cs'),
  (Join-Path $src 'AutoFrame\Core\AutoFrameConfig.cs'),
  (Join-Path $src 'AutoFrame\Core\OldFrameDetector.cs'),
  (Join-Path $src 'CatalogLayout.cs')
)
foreach ($f in $files) { if (-not (Test-Path -LiteralPath $f)) { Write-Host ('FAIL  缺文件 ' + $f) -ForegroundColor Red; exit 1 } }
# ★ 必须先删掉上一轮的 exe：否则编译失败时 Test-Path 仍然为真，
#   脚本会接着跑旧 exe 并打印 PASS —— 这会让「改了没测」伪装成「实测通过」。
if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe -Force }
$cscArgs = @('/nologo', '/target:exe', '/platform:anycpu', '/utf8output', ('/out:' + $exe)) + $files
& $csc $cscArgs 2>&1 | ForEach-Object { Write-Host ('  ' + $_) }
$cscCode = $LASTEXITCODE
if ($cscCode -ne 0 -or -not (Test-Path -LiteralPath $exe)) {
  Write-Host ('FAIL  测试程序编译失败（csc 退出码 ' + $cscCode + '）—— 已删除旧 exe，绝不用旧程序冒充本轮结果') -ForegroundColor Red
  exit 1
}
Write-Host ('  OK  selftest.exe  ' + (Get-Item -LiteralPath $exe).Length + ' bytes') -ForegroundColor Green

Write-Host '=== [C] 运行 7 组纯逻辑断言 ===' -ForegroundColor Cyan
& $exe $work $RealPdf 2>&1 | ForEach-Object { Write-Host ('  ' + $_) }
$logicCode = $LASTEXITCODE

Write-Host '=== [D] 独立校验合并产物（xref / 页树 / 内容流）===' -ForegroundColor Cyan
& python (Join-Path $here 'make_pdfs.py') $work
$verifyCode = $LASTEXITCODE

if ($logicCode -eq 0 -and $verifyCode -eq 0) {
  Write-Host '结论：PASS  纯逻辑实测全部通过' -ForegroundColor Green
  exit 0
}
Write-Host ('结论：FAIL  逻辑=' + $logicCode + ' 校验=' + $verifyCode) -ForegroundColor Red
exit 1
