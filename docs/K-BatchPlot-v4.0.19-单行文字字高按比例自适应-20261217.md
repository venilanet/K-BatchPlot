# K-BatchPlot v4.0.19（2026-12-17）兜底单行文字字高按出图比例自适应

## 你反馈的问题
> 图号位置没问题了，但字体很小看不到。1:100 的图框字高要 400 才行，其它大小按比例来。

## 真因
- `FrameAttrWriter.AddFallbackText` 原字高公式：`Math.Max(2.5, Math.Min(5.0, shortSide * 0.006))`。
- 5.0 是硬上限（图纸单位）。1:100 的 A2 图框在模型空间约 42000 单位高，文字只有 5 单位高，出图到纸上仅约 0.05mm，等于看不见。
- 另外赋值入口 `e.FrameShortSideMm = s.WidthMm/HeightMm` 里的 `s.WidthMm` 是图纸单位（42000）不是纸面毫米（420），即使改公式也拿不到正确的出图比例。

## 修复
1. `FrameAttrEdit` 新增 `FrameShortSideUnits`（图纸单位短边）。
2. `FrameBatchForm.WriteEditsToFrames` 统一填充：
   - `FrameShortSideMm` = 图框库纸张 `Config.Paper` 短边（A2 = 420mm）；
   - `FrameShortSideUnits` = 打印窗口 `WindowWcs` 短边（1:100 A2 = 约 42000）。
3. `AddFallbackText` 新字高公式：
   ```
   字高 = 4mm（纸面基准） × (图纸单位短边 / 纸面短边)  = 4mm × 出图比例
   ```
   | 图框 | 比例 | 字高（图纸单位） |
   |---|---|---|
   | A2（420×594） | 1:100 | **400** |
   | A2 | 1:50 | 200 |
   | A2 | 1:200 | 800 |
   | A1（594×841） | 1:100 | 400 |
   | A3（297×420） | 1:100 | 400 |

   即纸面上统一 4mm 字高，随图纸比例/纸张自动等比换算；若取不到实测范围则按 1:1 退化为 4。
4. 位置逻辑未改（仍落回标题栏锚点）；非块图框图名兜底偏移改用图纸单位短边 × 0.02，行为保持原样。

## 验证
- 静态防回退检查 PASS（新增第七十二轮，锁定公式不再出现 `Math.Min(5.0` 与单位短边传递）。
- 纯逻辑自测 PASS=223 / FAIL=0。
- AutoCAD 2014 R19.1 真编译 PASS：`build\MPlot.dll` v4.0.19.0。
- 已由管理员 PowerShell 部署到 `C:\Program Files\Autodesk\ApplicationPlugins\MPlot.bundle\Contents\MPlot.dll`，版本 4.0.19.0，MD5=631B99CA1E，旧版备份 `MPlot.dll.bak-v4018`。
- 本版已同步 Bundle 预编译 DLL 与 PackageContents（AppVersion=4.0.19）。

## 使用
重新打开天正电气 / AutoCAD 后，命令行 `MP_VERSION` 应显示 `K-批量打印 v4.0.19（2026-12-17）`。
在批打清单里填图号/图名 → 写入图框，缺 TAG 兜底的文字即为 400 高（1:100 图框），肉眼可见。
