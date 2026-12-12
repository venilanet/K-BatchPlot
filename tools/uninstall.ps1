#requires -Version 2.0
<#
  MPlot「K-批量打印」停用/卸载：只改名，不删除任何文件。必须保存为 UTF-8 with BOM。

  ★ 2026-12-12 审计 P0-2 重写
    旧实现把两个 ApplicationPlugins 位置无区别一起改名：另一套 MPlot（同名同命令）
    会被一起停掉，用户以为只卸了本插件。现在：
      1) 枚举两处，每份都显示路径 / DLL 大小 / 修改时间；
      2) 只有一份时直接确认；两份都在时让用户明确选要停哪一份（或全部）；
      3) 绝不默认停用全部——另一套 MPlot 可能正是用户要保留的。
#>
$ErrorActionPreference = 'Continue'
# Win7 的 PowerShell 2.0 用系统 ANSI 代码页输出中文，不要强制 UTF-8。
if ($PSVersionTable -and $PSVersionTable.PSVersion.Major -ge 3) { try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { } }

$Roots = @(
    (Join-Path (Join-Path $env:ProgramFiles 'Autodesk\ApplicationPlugins') 'MPlot.bundle'),
    (Join-Path (Join-Path $env:APPDATA 'Autodesk\ApplicationPlugins') 'MPlot.bundle')
)
$Found = @()
foreach ($r in $Roots) {
    if (Test-Path -LiteralPath $r) {
        $dll = Join-Path $r 'Contents\MPlot.dll'
        $size = 0; $mtime = ''
        if (Test-Path -LiteralPath $dll) {
            $fi = Get-Item -LiteralPath $dll
            $size = [math]::Round($fi.Length / 1024, 1)
            $mtime = $fi.LastWriteTime
        }
        $Found += New-Object PSObject -Property @{ Path = $r; DllKb = $size; MTime = $mtime }
    }
}

Write-Host ''
if ($Found.Count -eq 0) {
    Write-Host '  没有找到已安装的 MPlot.bundle，无需停用。' -ForegroundColor Yellow
    foreach ($r in $Roots) { Write-Host ('  检查过：' + $r) -ForegroundColor DarkGray }
    exit 0
}

Write-Host '  找到以下安装位置（每份都是一份独立的 K-批量打印）：' -ForegroundColor White
$idx = 0
foreach ($f in $Found) {
    $idx++
    Write-Host ('    [' + $idx + '] ' + $f.Path) -ForegroundColor White
    if ($f.DllKb -gt 0) {
        Write-Host ('        DLL ' + $f.DllKb + ' KB，修改时间 ' + $f.MTime) -ForegroundColor DarkGray
    }
    else {
        Write-Host '        （这个目录里没有 Contents\MPlot.dll，可能是不完整的残留）' -ForegroundColor DarkGray
    }
}
Write-Host '  操作方式：仅把文件夹改名，文件一个都不会删除。' -ForegroundColor DarkGray
Write-Host '  恢复方法：把改名后的文件夹改回 MPlot.bundle 即可。' -ForegroundColor DarkGray
Write-Host ''

# ★ P0-2：只停用户明确选中的那一份，绝不默认全部停用
$Targets = @()
if ($Found.Count -eq 1) {
    $ans = Read-Host '  确认停用请输入 Y，直接回车取消'
    if ($ans -ne 'Y' -and $ans -ne 'y') {
        Write-Host '  已取消，未做任何改动。' -ForegroundColor Yellow
        exit 0
    }
    $Targets = @($Found[0].Path)
}
else {
    Write-Host '  检测到两份同时存在。两份命令相同（MP_FRAME / MP_GENERAL），同时启用会互相抢。' -ForegroundColor Yellow
    Write-Host '  请选择要停用哪一份：输入序号（如 1），输入 A 全部停用，直接回车取消。' -ForegroundColor Yellow
    $pick = Read-Host '  你的选择'
    # Win7 的 PS2 跑在 .NET 2.0 上，没有 .NET 4 才有的空白判定方法，这里用 Trim() 判空
    if ([string]::IsNullOrEmpty($pick) -or $pick.Trim().Length -eq 0) {
        Write-Host '  已取消，未做任何改动。' -ForegroundColor Yellow
        exit 0
    }
    if ($pick -eq 'A' -or $pick -eq 'a') {
        $Targets = @($Found | ForEach-Object { $_.Path })
    }
    elseif ($pick -match '^\d+$') {
        $n = [int]$pick
        if ($n -lt 1 -or $n -gt $Found.Count) {
            Write-Host '  序号超出范围，已取消，未做任何改动。' -ForegroundColor Yellow
            exit 0
        }
        $Targets = @($Found[$n - 1].Path)
    }
    else {
        Write-Host '  输入无法识别，已取消，未做任何改动。' -ForegroundColor Yellow
        exit 0
    }
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$okCount = 0
$failCount = 0
foreach ($t in $Targets) {
    $dest = Join-Path (Split-Path -Parent $t) ('MPlot.bundle.disabled-' + $stamp)
    try {
        Move-Item -LiteralPath $t -Destination $dest -ErrorAction Stop
        Write-Host ('  [OK] 已停用 → ' + $dest) -ForegroundColor Green
        $okCount++
    }
    catch {
        Write-Host ('  [X] 停用失败：' + $t) -ForegroundColor Red
        Write-Host ('      ' + $_.Exception.Message) -ForegroundColor DarkGray
        Write-Host '      若是权限不足：请先关闭 AutoCAD/天正，再右键「卸载.bat」→ 以管理员身份运行。' -ForegroundColor Yellow
        $failCount++
    }
}

Write-Host ''
if ($okCount -gt 0) {
    Write-Host '  下次启动 AutoCAD / 天正时不会再加载被停用的那一份。' -ForegroundColor Green
}
if ($Found.Count -gt 1 -and $okCount -lt $Found.Count) {
    Write-Host '  另一份仍在启用状态；若它也是 K-批量打印，两份会互相抢命令，建议只留一份。' -ForegroundColor Yellow
}
Write-Host '  想彻底删除：关闭 CAD 后，在资源管理器里手动删除改名后的目录即可。' -ForegroundColor DarkGray
# L3：本脚本只改名，不清 TRUSTEDPATHS 里的条目、不删按需加载键、不清 CUI 菜单。
# 如需彻底清理，请在 CAD 里运行 MP_UNINSTALL，或手工清理上述残留项。
Write-Host '  注意：受信任位置（TRUSTEDPATHS）里的条目与 CUI 里的菜单本脚本未清理；' -ForegroundColor DarkGray
Write-Host '        彻底清理请在 CAD 里运行 MP_UNINSTALL。' -ForegroundColor DarkGray
Write-Host ''
if ($failCount -gt 0) { exit 1 }
exit 0
