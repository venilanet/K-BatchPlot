# K-BatchPlot v4.0.13 说明（2026-12-16）

> 内容：菜单加入「字体检查」「导出字体文件」；新增字体检查/导出/一键替换；批打清单「写入图框」把改过的图号/图名回写图上属性。依据共享文档《K-BatchPlot-字体检查与导出说明》《K-BatchPlot-清单改图号图名回写图框说明》。

## 一、菜单顺序

`K-批量打印` 菜单固定顺序：

1. 批打 PDF（MP_BATCH）
2. 图框库（MP_LIBRARY）
3. 打印设置（MP_PRINTSET）
4. **字体检查（MP_FONTCHECK）** ← 新增
5. **导出字体文件（MP_FONTEXPORT）** ← 新增
6. 自动编排（KB_AutoArrange，受独立开关 EnableAutoArrange 控制）
7. 自动套图框（KB_AutoFrame，受独立开关 EnableAutoFrame 控制；关闭时不显示）
8. 一键卸载…（MP_UNINSTALL）

## 二、字体检查与导出字体文件

### 1. 检查逻辑
- 遍历当前图纸 `TextStyleTable` 全部文字样式（含外部参照带进来的）；取标准字体 `FileName` 与大字体 `BigFontFileName`。
- `---`、空串的大字体视为未设置，不算缺失。
- 查找顺序照 CAD：**图纸所在目录 → 支持文件搜索路径（系统变量 ACAD，含各自 `Fonts` 子目录）→ AutoCAD 程序目录 Fonts → Windows 字体目录 → 当前用户字体目录**；索引里没有的再尝试 `HostApplicationServices.FindFile` 兜底（反射调用，避免 AutoCAD 2014 签名差异）。
- TrueType 字体（.ttf/.ttc/.otf）除文件名外，按本机注册表已安装字体清单的家族名（黑体 / SimHei 等）匹配。
- 检查全程只读，不修改图纸与数据库。

### 2. 结果窗口
- 四列表格：**序号 / 字体样式名称 / 标准字体文件 / 大字体文件**；缺失的字体文件红色显示，悬停显示「缺失：未在…找到」或实际路径。
- 标题：有缺失显示「以下红色字体文件缺失（共 N 个样式，全部样式 M 个）」；无缺失显示绿色「无字体文件缺失（共 M 个样式）」。
- 右下「显示全部字体样式」：未勾选只看缺失行，勾选看全部。
- 打开规则：无缺失先弹「**无字体文件缺失！是否继续查看所有的字体样式？**」选「是」才打开全部样式，选「否」命令行给一句结论；有缺失直接打开（默认只看缺失行）。

### 3. 一键替换
- 底部两个按钮：「一键替换所有缺失的标准字体文件」「一键替换所有缺失的大字体文件」。
- 默认字体：标准字体 `simplex.shx`、大字体 `gbcbig.shx`；文件选择框可改（打开目录优先含这两个字体的支持路径）。
- 替换前二次确认：列明将改的样式数、替换字体、外部参照跳过数，并明示「只改样式定义、不改文字内容；替换只解决能显示，字形会与原图不同」。
- 执行：单事务修改 `TextStyleTableRecord.FileName / BigFontFileName`，一次 UNDO 可撤销；外部参照样式只读跳过并列出。
- 替换后自动重读样式刷新表格。

### 4. 导出字体文件
- 入口：菜单「导出字体文件」或字体检查窗口「导出字体文件…」。
- 默认文件夹：图纸所在目录下「**字体文件**」子文件夹（未保存的图退回「我的文档\字体文件」），可在文件夹对话框改选。
- 只导出检查中**找到的**标准+大字体（SHX/TTF），按文件名去重，记录使用样式。
- 目标文件夹已有同名文件：弹窗明确选择 **是(Y)=覆盖全部 / 否(N)=跳过已存在（不覆盖）/ 取消**，绝不静默覆盖。
- 单个文件复制失败记录错误后继续，不中断其余文件。
- 生成「**字体导出清单.txt**」（UTF-8 带 BOM）：
  - 标题、图纸、时间、导出文件夹、用途说明；
  - 一、已导出字体文件（文件名、来源路径、使用样式，跳过未覆盖的标注）；
  - 二、缺失字体（未导出，样式名 + 缺的标准/大字体，外部参照标明）；
  - 三、导出过程中的问题（如有）；
  - 四、样式明细：样式名 → 标准字体/来源路径 → 大字体/来源路径 → 是否缺失 → 备注。

### 5. 批打导出前检查
- 清单确认导出流程 `RunPreflightFlow` 尾部加入轻量字体检查：有缺失汇总提示（最多 8 条：样式名 + 缺的文件），明示可先点菜单「字体检查」处理；用户选「是」才继续导出，选「否」回清单；检查本身失败只记日志不阻断导出。

## 三、清单改图号图名回写图框

### 入口与流程
- 清单窗口底部「生成目录」旁新增「**写入图框**」按钮（只在点击且二次确认后写，不随单元格编辑自动写图）。
- 点击后先 `SyncRow` 提交所有编辑，做 `DocOk`（`FrameAttrWriter.CheckDocument`：采集图仍打开且为当前活动图），否则阻断提示。
- 生成写入计划（`FrameAttrWriter.BuildPlan(db, edits, false)`）：
  - 每行与 `SheetItem.OriginalDrawNo / OriginalTitle`（扫描、定位校准、重新扫描时记录）比较；
  - **图号、图名分别判断**：纯改图名不会被空图号 / 缺图号 TAG 拦住，反之亦然；
  - 改动的字段为空、对应 TAG 为空、块句柄无效 → 该行跳过并在弹窗列明（**不猜 TAG**，不使用单字母 A/C 猜测）；
  - 图号查重：清单内生效图号重复 + 模型空间同块名未列入清单的图框图号（明示「清单内 N 张 + 模型空间同块名其他图框 M 个」）；
  - 写入前回读图上属性当前值（只读事务），与扫描原始值不一致（图上被手工改过）→ 该行阻断并列明；事务内 `Commit` 再次回读，防止确认期间被改动。
- 二次确认弹窗：列明将写 N 张、每张旧值→新值、跳过的行及原因、重复图号提示（若有，确认按钮默认为「否」）。
- 执行（`FrameAttrWriter.Commit`）：单文档锁 + 单事务写入 `AttributeReference.TextString`（只写改动字段），一次 UNDO 可整批撤销；失败整批不提交。
- 写后同步：写入成功的行 `DrawNo/Title` 采用写入值、`Original*` 同步为新值；`FileStem = Naming.BuildFileName(...)` 按新图号图名重算并刷新清单（修「文件名不跟随图号」）；清单顺序不变所以红框序号不变；后续导出使用新图号图名。
- 共用：自动编排 `WriteSelected` 改为调用同一 `FrameAttrWriter.BuildPlan(…, true)` / `Commit`（`blockOnInvalid=true` 保持整批阻断）；原自动编排的只读拦截、快照、二次确认保留。自动编排写入成功后若同一张图的批打清单开着，调用 `Commands.NotifyExternalFrameWrite` 提示清单数据可能过期。

## 四、新增/修改文件

- 新增：`src/FontTool.cs`（字体索引/检查/导出清单纯逻辑）、`src/FontAudit.cs`（CAD 侧收集/替换/默认目录/FindFile 兜底）、`src/UI/FontCheckForm.cs`（检查窗口 + `FontUi` 入口）、`src/FrameAttrWriter.cs`（共享写入）。
- 修改：`src/MenuBuilder.cs`、`src/Commands.cs`、`src/UI/FrameBatchForm.cs`、`src/AutoArrange/AutoArrange.cs`、`src/FrameScanner.cs`（`OriginalDrawNo/OriginalTitle`）、`src/MPlot.csproj`、`tools/selftest/run.ps1`、`tools/selftest/Selftest.cs`、`tools/static_check.py`、`src/Version.cs`、`src/Properties/AssemblyInfo.cs`、`Bundle/MPlot.bundle/PackageContents.xml`、`CHANGELOG.md`。

## 五、验证分级

| 级别 | 项目 | 结果 |
|---|---|---|
| A 静态 | `python tools/static_check.py` | **PASS**（第六十六轮 v4.0.13①~⑮ 共 21 条；菜单基线/自动编排旧判据改为共享写入判据） |
| B 自测 | `tools/selftest/run.ps1` | **PASS 207 / FAIL 0**（新增第 26 组 12 条） |
| C 真编译 | `tools/install.ps1 -CompileOnly -AcadDir "D:\Program Files\Autodesk\AutoCAD 2014"` | **PASS**（`build/MPlot.dll` 668.5 KB，C#5/.NET4.0） |
| D 真机 | 见下（**全部待验证，未标 PASS**） | 待用户真机确认 |
| E 风险 | 见下 | — |

### D 类真机待验证清单
1. 打开故意缺字体的图（改名一个 SHX 或天正图）：检查窗口缺失标红、样式名与文件名对得上；取消「显示全部」只剩缺失行。
2. 字体齐全的图：先弹「无字体文件缺失！是否继续查看所有的字体样式？」，选「是」显示全部样式表。
3. 一键替换缺失标准字体为 simplex.shx / 大字体为 gbcbig.shx：文字恢复显示；UNDO 一次还原；外部参照样式跳过有提示。
4. 导出字体：目标文件夹文件齐全（缺失除外），清单 txt 准确列出来源与缺失项；放到另一台 / 另一 CAD 配置的 Fonts 目录后不再报缺失。
5. 改图号图名点「写入图框」：确认后图上对应图框属性变新值、其他图框不动、文件名同步更新；只改图名正常写入；重复图号有提示；开清单后图上手改同一张再写入被阻断不覆盖；写入后 UNDO 一次还原；关图/切图点写入被阻断。
6. 自动编排写入后，已打开的批打清单出现「清单可能过期」提示。
7. 批打导出前有缺失字体：确认环节汇总提示，选继续才出图。
8. 菜单顺序与文字在 AutoCAD 2014 + 天正 T20V3 下显示正确、可点击。

### E 类风险说明
- 外部参照样式依赖判断通过反射读取 `IsDependent / IsXrefDependent` 等属性，若本机 2014 托管 API 无此属性，则由「打开写权限失败」兜底跳过并提示。
- 字体查找依赖系统变量 `ACAD` 支持路径与注册表字体清单；读取失败只影响排序/家族名映射，仍按目录索引与文件名解析。
- 单事务替换/写入依赖 AutoCAD 的命令上下文生成 UNDO 记录；如在模型窗口交互期间替换后首次 U 无效，可用多步 U 或重做对照确认。
