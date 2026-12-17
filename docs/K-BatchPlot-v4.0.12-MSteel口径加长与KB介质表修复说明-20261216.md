# K-BatchPlot v4.0.12 修复与改造说明（加长识别根因 / 打印失败 / 竖框方向 / KB 介质表 / 自动打开 PDF）

日期：2026-12-16
版本：v4.0.12（AutoCAD 2014 R19.1 / .NET 4.0 / C# 5 / Win7 兼容）
输入：用户真机 4 张截图 + 共享文档《K-BatchPlot-MSteel介质表拆解与生成说明-20261216》

---

## 一、四个根因（先定位，再修）

| 现象 | 根因（实测定位） | 修复 |
|---|---|---|
| 加长图框认不出：A1+1/4 1051×594@1:100 被认成 A1、比例 1:125；A1+1/2 变 1:150 | ① 旧预设按 GB「短边 1/4 递增」（A1+1/4=989.5×594、A2+1/4=699×420），与 MSteel `M_PDF.pmp` 实测的**长边分数**口径（A2+1/4 标称 743×420）差 44mm，永远对不上；② `PrintSizing.AutoBaseDen` 先拿库标签 `FitDen(1051,594→841,594)` 得 125，比例被放大；③ 扫描/点选时「已录入条目自定义不覆盖库标准档」，库里的 A1 盖掉了实测 | `PaperPresets` 改长边分数公式（长边=基档长边×(1+分数) 四舍五入，短边不变），`Names` 补 A0+1/8…+7/8 与 A3 加长；容差收紧 2%/3mm；`AutoBaseDen` 顺序改为「插入比例 → 常见比例反推命中预设 → 库标签（仅常见比例）→ 默认 1:100+合法校验」；扫描/点选合法自定义可覆盖库旧标准档；实测尺寸命中预设吸附（`PaperSnapped`） |
| 打印失败（裁剪过的 PDF 全部判失败） | ① `PdfPageFitter` 用增量更新重写同一个 Page 对象；`ValidatePdf` 按文本数 `/Type /Page` 把同一对象数成 2 页 → 「PDF 有 2 页，疑似串图」；② `ValidatePdfSize` 取第一个 MediaBox（裁剪前大纸），与目标幅面对不上 | `CountPageObjects` 按 `N G obj` 对象号去重；`ReadLastMediaBox` 取最后（最新）MediaBox；容差 2.05→3.0mm；`PdfPageFitter` 无需裁剪阈值 1.5→2.2mm（标称+2 属正常成品）。真实裁剪产物验证：`J01_A0+1_2.pdf` 文本 Page 出现 2 次/去重 1 页，首 MediaBox 1682×2378、末 MediaBox 1609.5×841 |
| 竖框打出来是横向（只打出两条竖边） | ① 方向判定用块局部宽高，横向块旋转 90° 插入的竖框被判成横向；② 竖框按横向介质 + PlotRotation 90° 打印，PDF 页面是横向 | `FrameIsPortrait` 用 WCS 视觉宽高；竖框目标页改纵向（短边×长边）选 T 介质；`Rotated90 = mediaRotated`（竖框不转 90°，仅横框借纵向介质旋转时才转） |
| 选加长没有自动匹配、反而放大比例 | 加长名与库标签都按旧口径；`BuildExtendedPaper` 还带着库纸张优先标记取实测 | 右列只保留「X加长」；`BuildExtendedPaper` 清手动/库标记取实测，按长边匹配具体档位（如 A1+1/4），对不上给「基档加长」 |

## 二、KB 预置介质表（借鉴 MSteel `M_PDF.pmp`，公式生成不手抄）

新增 `src/PdfMediaTable.cs`（纯逻辑，可进 selftest）：

- 介质尺寸 = **标称 + 2mm**（宽高各 +2）；可打印区四边内缩 1mm（1.0 ~ 宽-1 / 高-1），面积=(宽-2)×(高-2)。
- 标准 A4/A3/A2/A1/A0 横竖各一；加长 A2/A1/A3 四档（+1/4、+1/2、+3/4、+1）、A0 八档（1/8 步进），横竖各一 → 共 **50 条**。长边 = `Round(基档长边×(1+分数), AwayFromZero)`，短边不变。
- 命名：`localized_name` 前缀 `KB_`（`KB_A2+1/4`、`KB_A2+1/4T`、自定义 `KB_C_880x640`）；canonical 名 `P_(745.00_x_422.00_MM)`，`PaperMatcher` 可直接解析出毫米尺寸。
- 生成 `K_PDF.pmp` 与配套 `K_PDF.pc3`（驱动锁 DWG To PDF `pdfplot*.hdi`，指向 `\K_PDF.pmp`）。
- 自定义宽高按「宽+2、高+2」追加一条（880×640 → 882×642），同尺寸复用不重复加；从已有 PMP 读回自定义条目（重启/重部署仍在）。
- 部署：`AcadUtil.EnsureKbPdfDevice` 写到注册表 `PrinterConfigDir` 的 Plotters 目录（根目录与 `PMP Files` 子目录各一份）；内容没变不重写，有变化先 `.bak-时间戳` 备份；不覆盖别人的 PC3/PMP。
- 选用：`ResolvePdfDevice` 默认优先 `K_PDF.pc3`（设备列表里没有时回退 `DWG To PDF.pc3`）；默认配置 `PlotDevice` 改 `K_PDF.pc3`。
- 清理：CAD 内一键卸载调 `AcadUtil.RemoveKbPdfDevice` 删除本程序部署的 `K_PDF.pc3 / K_PDF.pmp` 及备份。

### 验收尺寸对照（介质尺寸，公式口径）

| 档位 | 标称 | 介质（PMP） | 与 MSteel 实测 |
|---|---|---|---|
| A2+1/4 | 743×420 | **745×422** | 一致 |
| A0+1/2 | 1784×841 | 1786×843 | 差 1mm（对方 1785×843） |
| A0+1 | 2378×841 | 2380×843 | 一致 |
| A1+3/4 | 1472×594 | 1474×596 | 差 1mm（对方 1473×596） |
| A2+1/4T（竖） | 420×743 | 422×745 | 一致 |
| 自定义 880×640 | 880×640 | 882×642 | — |

> 说明：MSteel 的 42 条为固定表、个别档与纯公式有 1~2mm 差；本实现按文档要求的公式生成，识别容差 2%/3mm 覆盖该差异。

## 三、其他改动

- 设置窗新增「每打完一张 PDF 自动打开该 PDF（核对用）」默认开；每张导出成功即用系统默认打开该 PDF（失败仅记日志）。
- `PdfPageFitter` / `Plotter.ValidatePdfSize` / `ValidatePdf` 如上。
- 版本升 4.0.12（Version.cs / AssemblyInfo.cs / PackageContents.xml）；`MPlot.csproj` 与 selftest 编译清单加 `PdfMediaTable.cs`。

## 四、验证分级（如实标注）

| 级别 | 内容 | 结果 |
|---|---|---|
| A 静态 | `tools/static_check.py`（新增第六十五轮 v4.0.12①~⑯ + 更新旧判据） | PASS |
| B 自测 | `tools/selftest/run.ps1` 第 25 组 + 旧组口径更新 | PASS 193 / FAIL 0 |
| C 真编译 | `tools/install.ps1 -CompileOnly -AcadDir "D:\Program Files\Autodesk\AutoCAD 2014"` | PASS（`build/MPlot.dll` 628 KB） |
| D 真机 | 见下方清单 | **全部待验证（未写 PASS）** |
| E 回归风险 | 文本格式 PC3/PMP 是否被本机 AutoCAD 2014 接受；首次部署需重启 CAD 后设备才出现 | 已做回退设计（不可用时自动走 DWG To PDF） |

### D 类真机待验证清单
1. A2+1/4、A0+1/2、A0+1、A1+3/4 各打一张：PDF 页面尺寸 = 介质尺寸（如 745×422），图框外框完整、留白均匀。
2. 自定义 880×640：PMP 新增 `KB_C_880x640`（882×642）并复用，第二次同尺寸不重复加；重启 CAD 后介质还在。
3. 原有 `DWG To PDF.pc3` 及其它介质不受影响；卸载后 `K_PDF.pc3 / K_PDF.pmp` 清理干净。
4. 竖版加长图框选 T 介质：页面纵向、方向正确、不双重旋转。
5. 加长图框 A1+1/4@1:100 识别为 A1+1/4、比例 1:100（不再 1:125）。
6. 裁剪过的 PDF 不再报「打印失败」。
7. 每打完一张自动打开 PDF（可在设置关闭）。
8. 首次升级后重启 CAD，设备列表出现 `K_PDF.pc3` 并可选中。

未推 GitHub、未部署；打包见 `D:\GG\K-BatchPlot-备份`。
