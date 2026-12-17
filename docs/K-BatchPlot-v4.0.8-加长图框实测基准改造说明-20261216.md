# K-BatchPlot v4.0.8 加长图框实测尺寸基准改造说明

日期：2026-12-16
针对反馈：加长图框（A0/A1/A2/A3 的 +1/4、+1/2、+3/4、+1）批打仍不正确
参考思路：MSteel「实测范围多大就生成多大的纸」——幅面名只做标签，纸张尺寸以图框实测外框为准

---

## 一、改动前后判定链对比

| 环节 | 旧链路（≤v4.0.7） | 新链路（v4.0.8） |
| --- | --- | --- |
| 幅面识别 | `GuessScaled` 用 10% 吸附带，且预设有缺档（A0+3/4、A0+1、A1+1、A2+1、A3+1/4 等） | 先按块真实插入比例 `sx/sy` 还原块定义尺寸，再严格匹配；阈值收紧为相对误差和 <2% 或单边偏差 ≤3mm；对不上给「自定义 宽×高」，不吸附邻档 |
| 比例分母 | 认出预设名后，用预设标称宽高反推比例（识别错名 → 比例错） | 自动模式：目标纸 = 实测外框 ÷ 有效比例（有效比例由块定义尺寸+插入比例还原）；幅面名不参与尺寸计算 |
| 选纸 | 用预设标称尺寸选介质，PC3 没加长纸就跳级选大纸 | 用实测目标尺寸选介质；PC3 缺加长纸时走等效路径：允许更大的介质打印，PDF 落盘后把页面框裁回目标尺寸 |
| 留白 | 外扩纸张/比例 | 纸张不放大，2mm 留白靠打印比例再乘 `max(W/(W-2m), H/(H-2m))` 缩小实现（手填比例不叠加） |
| 产物闭环 | 只校验 PDF 头/尾/页数 | 额外校验 `/MediaBox` 与目标纸张尺寸，容差 ±2mm（实际实现 2.05mm）；不符该张判失败，不再“报成功但幅面错” |
| 用户改纸 | 改纸清比例，但自动识别可能再覆盖 | 用户在清单改纸/改尺寸后置 `PaperManualOverride=true`，以用户值为准；自动比例反过来适配用户目标纸 |

---

## 二、具体改动文件

- `src/Models.cs`
  - `PaperPresets.Names/Get` 补全加长档：A0/A1/A2/A3 的 +1/4、+1/2、+3/4、+1（共 16 档）。
  - 吸附常量 `MatchRelTol=0.02`、`MatchAbsTolMm=3.0`；`Guess` 改 `IsClose`，匹配不上返回自定义。
  - `GuessScaled` 重写：先 `rw=widthMm/sx, rh=heightMm/sy` 严格 `MatchPreset`；合理范围外（块定义内含比例）才全局比对，且必须 `IsClose`；删除 `PreferSameExtendedFamily` 同族偏置。
- `src/PrintSizing.cs`（新增，进 `MPlot.csproj` 与 selftest 编译清单）
  - `SheetPrintSize`：目标纸张宽高（横向归一）、`BaseDen`、`PrintDen`、`Rotated`、`FromMeasured`、`Valid`。
  - `Resolve/AutoDen/LabelMismatch`：实测基准解析、自动比例、标签与实际尺寸不一致（>2mm）判定。
- `src/FrameScanner.cs`
  - `SheetItem` 新增 `ModelWMm/ModelHMm/BlockWMm/BlockHMm/InsertScaleX/InsertScaleY/PaperManualOverride`。
  - 块扫描：`baseW=cw/sc.X, baseH=ch/sc.Y` 与库纸张比；`GuessScaled(cw,ch,sc.X,sc.Y,...)` 传真实比例；保存实测/块定义/插入比例；`PrintSizing.Resolve` 更新 `Rotated`。
  - `PaperMatches` 改 `PaperPresets.IsClose`（比较还原后尺寸）。
- `src/BlockPicker.cs`：与扫描同口径（真实比例还原 + 实测字段 + PrintSizing 定旋转）。
- `src/BatchEngine.cs`
  - `TryEffectiveScale` 自动比例用 `PrintSizing.Resolve(...).PrintDen`，解析无效才回退旧算法。
  - `BuildRequest`：`needW/needH` 取自 `PrintSizing` 目标尺寸；`MatchDetailed` 首选/旋转回退均用 `needW/needH`；自动 `den=psz.PrintDen`；`NominalPaperWMm/HMm=needW/needH`。
  - `ExecuteCore`：`willCrop = toFile && Nominal>0 && req.Centered && !req.PreserveLayoutSetup`；`MediaOversized && !willCrop` 判失败；`MediaOversized && willCrop` 记录“用更大介质后裁回目标”；落盘后 `ValidatePdf` 通过时再 `Plotter.ValidatePdfSize`，不符判失败。
- `src/Plotter.cs`：新增 `ValidatePdfSize`（读第一个 MediaBox，长/短边配对，容差 2.05mm；读不到则 Warn 跳过，不误杀）。
- `src/PdfPageFitter.cs`：目标方向按页面长宽比自动交换 `fitW/fitH`（纵向纸/旋转图框可裁），CropBox 同步用 `fitW/fitH`，仍是 `/Prev` 增量更新；自检失败原文件不动。
- `src/UI/FrameBatchForm.cs` / `src/UI/Forms.cs`
  - 清单纸张列显示“标签 (实测尺寸)”，自定义显示“自定义 宽×高mm”；tooltip 列三组数值（识别幅面 / 实测还原：块定义宽高+插入比例 / 将出纸张：尺寸+比例）；标签与实际不一致字体标橙。
  - 用户改纸/改尺寸置 `PaperManualOverride=true` 并清手动比例锁定。
  - 右键菜单新增“自定义纸张尺寸…（选中行）”，打开 `PaperEditForm` 可改宽高。
- `src/Catalog.cs`：Detail CSV 比例列优先 `PrintSizing.Resolve(...).BaseDen`。
- 版本号同步：`Version.cs` 4.0.8、`AssemblyInfo.cs` 4.0.8.0、`Bundle/MPlot.bundle/PackageContents.xml` 4.0.8。

---

## 三、关于「向 PC3 注入任意介质」的等效路径说明（如实标注）

- 未实现直接改写 PC3 介质表（PC3 为二进制绘图配置，注入/回滚风险高，且用户原 PC3 可能被误伤）。
- 采用文档允许的**等效路径**：
  1. 不修改用户 PC3，介质表完全不动（自然满足“不损坏原有介质”）；
  2. 选纸用实测目标尺寸；PC3 缺加长纸时允许落到更大介质（`MediaOversized && willCrop`），内容按目标比例居中；
  3. PDF 落盘后由 `PdfPageFitter` 把页面框居中裁回目标尺寸（增量更新，原内容字节不动）；
  4. `ValidatePdfSize` 复核 MediaBox 与目标尺寸 ±2mm，不符判该张失败并给出日志；
  5. 无法裁回（目标大于实际页面、裁剪自检失败、加密/异常 PDF、保留布局模式不裁）时明确失败/警告，不静默输出错幅。
- 与 MSteel「原生生成任意尺寸纸」的差异：本方案 PDF 物理页面仍先由 CAD 输出到较大介质再裁页面框；对于 PDF 矢量输出视觉无白边、尺寸正确，但若用户用物理打印机按介质出图则仍受设备实际纸张限制（需在真实纸张允许范围内）。这一点属于设计边界，如实写明。

---

## 四、验收分级（A/B/C/D/E）

| 级别 | 项目 | 结果 | 证据 |
| --- | --- | --- | --- |
| A 静态检查 | `tools/static_check.py` | **PASS**（0 issue） | 新增第六十二轮 v4.0.8 共 19 条防回退；更新 7 条因本轮有意改动而失效的旧判据 |
| B 纯逻辑自测 | `tools/selftest/run.ps1` | **PASS 146 / FAIL 0** | 新增第 21 组 11 条实测基准断言（加长档、自定义 880×640、1:50/1:100 一致、竖版旋转、手锁 1:20、用户选 A3、标准 A1 回归） |
| C 真编译 | `tools/install.ps1 -CompileOnly -AcadDir "D:\Program Files\Autodesk\AutoCAD 2014"` | **PASS** | csc .NET 4.x 编译成功，`build/MPlot.dll` 545.5KB（AutoCAD 2014 R19.1 程序集，C# 5 兼容） |
| D 真机验收 | AutoCAD 2014 + 天正电气 T20V3 | **待真机验证（未写 PASS）** | 无桌面控制通道；命令为 WinForms 弹窗，accoreconsole 无法执行；需用户 NETLOAD `build\MPlot.dll` 实测回传 PDF/截图 |
| E 打包/发布 | 打包/推库/部署 | **未执行**（未收到打包/推库指令） | 版本号已升至 4.0.8，本地可编译 |

---

## 五、D 级真机验收清单（全部待验证）

1. A2+1/4（699×420mm）@1:100 出一张：PDF 页面 699×420，无白边。
2. A0+1/2（1609.5×841mm）@1:50 出一张：页面 1609.5×841，无白边。
3. A1+3/4（1286.5×594mm）@1:100 出一张：页面 1286.5×594，无白边。
4. A0+1（2030×841mm）@1:100 出一张：页面 2030×841，无白边。
5. 自定义图框 880×640mm：识别为“自定义 880×640”，不吸附成 A1。
6. 同一加长图框分别以 1:50、1:100 插入：两侧识别一致（出纸尺寸一致），清单题注不相互串档。
7. PC3（DWG To PDF.pc3）缺对应加长纸时：允许更大介质打印后裁回目标尺寸，导出成功（页面尺寸正确），且原 PC3 介质表不被修改/损坏；如设备最大介质也装不下，则明确判该张失败，不出错幅 PDF。
8. 动态加长图框（含块动态缩放/标注变化）各档录一次后重启扫描：幅面与尺寸识别正确。

> 以上 8 项为真机操作验证项，当前仅静态/纯逻辑/真编译通过，**不替代真机结论**。

---

## 六、已知边界与未做项

- 未直接写 PC3 注入介质；只走“更大介质 + PDF 页面框裁回 + ±2mm 产物校验”的等效路径（见第三节）。
- `ValidatePdfSize` 目前读取 PDF 中第一个含 MediaBox 的页面对象；对象流/多页/异常 PDF 读不到时 Warn 跳过（不误杀，但也无校验收益），需真机关注日志。
- 留白靠 `PrintDen` 缩小实现，打印比例显示为含留白因子的值（例如 1:100 显示约 1:100.96）；这是预期行为，避免纸张被外扩。
- 2010 兼容性改造仍等待用户确认，本轮未触碰。
