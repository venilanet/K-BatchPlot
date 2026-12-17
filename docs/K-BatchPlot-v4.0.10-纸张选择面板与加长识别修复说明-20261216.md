# K-BatchPlot v4.0.10 纸张选择面板 + 加长图框识别修复 + 序号手填排序 + 导出后自动打开 说明

日期：2026-12-16
依据：用户 v4.0.9 真机反馈两张截图 + 共享文档《K-BatchPlot 纸张选择与自定义可编辑说明-20261216》
约束：AutoCAD 2014 R19.1 / 天正 T20V3（`sys19x64`）/ .NET 4.0 / WinForms / C# 5（禁止 C# 6+ 语法）/ Win7 兼容；默认配置开箱可用；静态 PASS 不等于真机通过，本说明 D 类真机项全部标「待验证」。

---

## 一、用户反馈的问题 → 根因 → 修复

| # | 现象（截图/反馈） | 根因 | 修复 | 位置 |
| --- | --- | --- | --- | --- |
| 1 | 目录设置里在列网格输入列宽，弹 AutoCAD 未处理异常「SetCurrentCellAddressCore 函数的可重入调用」 | `CellEndEdit` 里同步调 `SyncColFromGrid(..., true)` → `FillColsGrid()` 执行 `Rows.Clear()` 并改 `CurrentCell`，DataGridView 禁止在编辑事件中重入改当前单元格 | 模型同步写；网格回写（补标题/回写列宽）一律 `BeginInvoke` 延后；`FillColsGrid`/`DeleteColumn`/`MoveColumn` 开头先 `EndEdit()`。清单窗体同款：序号手填排序、比例联动改格、点纸张格弹面板全部 `BeginInvoke` | `src/UI/CatalogForm.cs`、`src/UI/FrameBatchForm.cs` |
| 2 | 加长的 4 个图框，框选只命中 1 个（红框只 1 个） | v4.0.8 把 `MatchRelTol` 收紧到 2%/3mm 后，未录入块且块名不含图框关键词的图框只靠 `GuessScaled` 命中 GB 预设；任意加长（非 +1/4 等整档）对不上预设就 `LooksLikeFrame` 返回 false，被静默跳过 | 新增 `PaperPresets.IsExtendedLike(w,h,out baseName)` 判「像某基档加长」；`LooksLikeFrame` 在 `GuessScaled` 未命中后按比例除数表把实测尺寸还原再逐档试；容差回调 `MatchRelTol=0.04`、`MatchAbsTolMm=4.0`（+1/4 与 +1/2 长边差 >15%，不互认） | `src/Models.cs`、`src/FrameScanner.cs` |
| 3 | 批打 PDF 确认清单的「序号」列没法手动编辑排序（只能拖） | 序号列 `ReadOnly=true` | 序号列改为可编辑：填 1~N 的目标序号回车即把该行移到该位置；非法/越界弹提示并还原；拖动排序保留；编辑中不启动拖动；拖完抑制一次误弹纸张面板 | `src/UI/FrameBatchForm.cs` |
| 4 | 导出 PDF 后要自动打开输出文件夹 | 无此功能 | `GlobalConfig.OpenOutputFolder` 默认 `true`；打印设置新增勾选；每轮导出成功张数 >0 后 `explorer.exe` 打开输出目录一次（重试不重复；打开失败只记日志） | `src/Models.cs`、`src/UI/Forms.cs`、`src/Commands.cs` |

### 1.1 加长图框识别判据（`IsExtendedLike`）

- 长边/短边 ∈ [1.15, 2.5]（太方不像图框，太瘦不像加长）；
- 短边落在某基档短边（A4=210 / A3=297 / A2=420 / A1=594 / A0=841）±4% 内；
- 长边 ≥ 该基档长边 × 1.15 且 ≤ 短边 × 2.5；
- 比例还原除数表：`1, 2, 2.5, 4, 5, 10, 20, 25, 30, 40, 50, 100, 150, 200, 250, 500, 1000`（覆盖常见比例与单位换算）。
- 实测：`925×420` → A2 加长；`1600×841` → A0 加长；`600×600` 方块不误认；`1200×620`（短边偏 4.4%）不误认。

---

## 二、选纸张面板与自定义可编辑（操作说明）

- **入口**：批打清单「纸张」列，单击任一单元格即弹「选择纸张（应用到选中的 N 张）」面板；右键菜单也有「选纸张…」「自定义纸张尺寸…」「把选中行纸张存为图框库默认（同块名）」。
- **面板布局**（`PaperSelectForm`）：
  - 左列：`A4 / A3 / A2 / A1 / A0` —— 标准档，选后纸张=该档标称尺寸；
  - 右列：`A4 或 A4加长 / … / A0 或 A0加长` —— 档位锁定到基档，短边=基档短边、长边=实测长边（以实测为准不吸附）；若实测恰好是原生档（如 A2+1/4）则用档名，否则记作「A2加长 925×420」；
  - 底部整行：`自定义纸张…（宽 × 高，可编辑）` → 打开 `PaperSizeForm`；
  - 点一下即选、点外部 / Esc / 取消不改；多选行批量应用同一纸张（先有确认提示）。
- **自定义纸张尺寸对话框**：宽、高两个数字框（mm），预填本行当前尺寸，打开即全选宽可直接打字；校验 10~5000mm 正数（允许两位小数）；0/负数/字母/超界弹提示不崩溃、窗口不关；确定应用到选中行，取消不改。
- **清单显示**：纸张列为只读文本框（不再用下拉框），标准档显示标称名；加长/自定义直接显示完整尺寸，如 `自定义 700×420mm`、`A2加长 925×420`；悬停 tooltip 给「识别幅面 / 实测还原 / 将出纸张」。
- **联动与锁定**（统一入口 `ApplyPaperSpecs`）：写 `Config.Paper`、置 `PaperManualOverride=true`、清手动比例锁（自动重算比例与选纸）、未手改文件名时按新纸张重算文件名、作废旧决策；之后重扫 / 校准 / 比例识别不会覆盖用户手改的纸张（`PrintSizing.Resolve` 尊重标记）；手改过文件名的行保留文件名并提示。
- **存为图框库默认**（`SavePaperAsLibraryDefault`）：按块名（忽略大小写）更新已有图框条目纸张，无则新增（优先级 10、默认命名模板），提示更新/新增条数；下次扫描或框选同块名图框直接使用该纸张。

---

## 三、代码改动清单

| 文件 | 改动 |
| --- | --- |
| `src/UI/PaperSelectForm.cs`（新） | `PaperPickKind` / `PaperPick` / `PaperSelectForm`（两列按钮 + 底部自定义 + Esc/Deactivate 取消）/ `PaperSizeForm`（宽高可编辑、10~5000 校验） |
| `src/UI/CatalogForm.cs` | 修 DataGridView 重入：`SyncColFromGrid` 回写改 `BeginInvoke`；`FillColsGrid`/`DeleteColumn`/`MoveColumn` 先 `EndEdit` |
| `src/UI/FrameBatchForm.cs` | 纸张列改只读文本框 + 单击弹面板；`ApplyPaperSpecs`/`BuildExtendedPaper`/`OpenPaperPanel(ForCell)`/`EditPaperDialog`/`SavePaperAsLibraryDefault`；纸张列显示完整尺寸；序号列可编辑手填排序 `MoveRowToPosition`；`_suppressPaperClick` 防拖完误弹；右键菜单加 3 项；`BeginInvoke` 防重入 |
| `src/Models.cs` | `MatchRelTol=0.04`、`MatchAbsTolMm=4.0`；`PaperPresets.IsExtendedLike`；`TryParseDisplay` 支持「XX加长 W×H」；`GlobalConfig.OpenOutputFolder`（默认 true） |
| `src/FrameScanner.cs` | `LooksLikeFrame` 在 `GuessScaled` 未命中后用除数表试 `IsExtendedLike` |
| `src/UI/Forms.cs` | 打印设置新增「导出完成后自动打开输出文件夹」勾选 |
| `src/Commands.cs` | `RunWithProgress` 成功后打开输出文件夹（`OpenOutputFolderQuiet`，只开一次） |
| `src/MPlot.csproj` | 加入 `UI\PaperSelectForm.cs` |
| `src/Version.cs` / `AssemblyInfo.cs` / `PackageContents.xml` | 4.0.9 → 4.0.10 |
| `tools/static_check.py` | 更新第九/十/二十二轮及 v4.0.8②、v4.0.9⑬ 判据；新增 v4.0.10 判据 |
| `tools/selftest/Selftest.cs` | 第 23 组 7 条 |

---

## 四、验证结果（分级）

| 级别 | 内容 | 结果 |
| --- | --- | --- |
| A 静态检查 | `python tools/static_check.py`（含新增 v4.0.10 判据、旧判据同步） | **PASS**（exit 0） |
| B 真编译 | `tools/install.ps1 -CompileOnly -AcadDir "D:\Program Files\Autodesk\AutoCAD 2014"`（真实 2014 程序集） | **PASS**（`build/MPlot.dll` 587 KB，C# 5 / .NET 4.0） |
| C 纯逻辑自测 | `tools/selftest/run.ps1` 第 23 组 7 条 + 全部历史组 | **PASS 167 / FAIL 0** |
| D AutoCAD 真机 | 下列第 5 节全部项目 | **待验证（未写 PASS）** |
| E 打包交付 | `D:\GG\K-BatchPlot-备份\K-BatchPlot-v4.0.10-纸张选择面板与加长识别修复版-20261216.zip` | 见交付说明 |

第 23 组自测条目：`TryParseDisplay("A2加长 925×420")` 还原自定义尺寸；`TryParseDisplay("A2+1/4 (699×420)")` 命中预设；`IsExtendedLike(925,420)`→A2、`(1600,841)`→A0；`600×600` 与 `1200×620` 不误认；容差 4%/4mm 下 `710×427` 仍认 A2+1/4、`725×435` 不吸附；`GlobalConfig.Load().OpenOutputFolder` 默认 true。

---

## 五、真机验收步骤（全部待验证）

1. **目录列设置不崩**：打开目录设置 → 在「列宽」格输入数字回车、Tab、连续改多格、删除列/上移下移 —— 不再弹 `SetCurrentCellAddressCore` 异常，值保存正确。
2. **加长图框命中**：重新框选含 4 个不同加长尺寸图框的图 —— 4 个都出红框、清单 4 行；纸张列显示各自实测尺寸（非标准档的显示「A2加长 925×420」样式）。
3. **面板选标准档 / 加长档**：点一张 A2 图框的纸张格 → 面板点「A2」→ 导出后 PDF MediaBox = A2 标称；再点「A2 或 A2加长」→ 清单显示该实测尺寸，PDF MediaBox 与之 ±2mm 一致。
4. **自定义可编辑**：面板 →「自定义纸张…」→ 宽框预填且全选，输入 700、高保持 420 → 确定 → 清单显示「自定义 700×420mm」→ 导出 PDF 宽 700mm。
5. **非法输入拦截**：自定义框输入 0 / 负数 / 字母 / 99999 → 点确定弹提示、不崩溃、窗口仍在；Esc/取消不改原纸张。
6. **多选批量 + 重扫不覆盖**：选中 3 行批量改自定义 → 3 行都变；重新框选 / 校准 / 改比例后这 3 行纸张仍是手改值。
7. **存为图框库默认**：右键「把选中行纸张存为图框库默认（同块名）」→ 重新框选同块名图框 → 清单纸张直接是存的纸张。
8. **序号手填排序**：清单里点序号格输入目标数字回车 → 行移到该位置、序号重排、图面编号/导出文件名/目录顺序跟随；输入 0/字母/超界弹提示并还原；拖动排序仍可用。
9. **导出后自动打开**：勾选打印设置「导出完成后自动打开输出文件夹」→ 导出成功一轮后资源管理器打开输出目录；取消勾选后不打开；导出失败/取消不打开。

---

## 六、已知边界（如实）

- 识别成功后的目标纸张仍以实测为准；与预设差超出 4%/4mm 的显示「自定义 宽×高mm」，不吸附邻档。
- 加长识别依赖比例除数表还原实测尺寸；非表内的特殊自定义比例若未命中，可点纸张格手动选档或填自定义尺寸（并可用「存为图框库默认」固化）。
- 面板点外部取消依赖窗体 `Deactivate` 事件；Win7 与 Win10+ 行为一致，但模态对话框在个别多显示器环境下可能先失焦再激活，故同时保留 Esc 与「取消」按钮。
- 目录设置/清单网格回写走 `BeginInvoke` 异步，连续极快操作时以最后一格值为准（正常手速无感）。
- `src/AutoArrange/` 自动编排模块本轮未改动。
