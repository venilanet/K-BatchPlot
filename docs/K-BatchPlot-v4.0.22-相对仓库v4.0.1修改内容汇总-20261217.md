# K-批量打印 v4.0.22 相对仓库 v4.0.1 的修改内容汇总（2026-12-17）

> 对比基线：GitHub 仓库 `venilanet/K-BatchPlot` 的 `origin/main` 最新提交 `37b43ff`（v4.0.1，2026-12-13）。
> 本次上传版本：**v4.0.22**（Version.cs / AssemblyInfo / PackageContents 三处同步，BuildDate 2026-12-17）。
> 累计跨 21 个版本（v4.0.2 → v4.0.22），27 个已跟踪源码/脚本文件修改，新增 12 个源码文件。逐版本细节见 `CHANGELOG.md` 与 `docs/`。

## 一、新增源码文件（12 个）

| 文件 | 作用 |
|---|---|
| `src/PrintSizing.cs` | 出图尺寸/比例计算中心：实测尺寸基准、插入比例还原、自动比例反推、默认 1:100 校验、库纸张优先 |
| `src/PdfPageFitter.cs` | PDF 落盘后增量更新裁剪 `/MediaBox`、`/CropBox`，解决加长幅面打成大一号纸的白边 |
| `src/PdfMediaTable.cs` | 内置 KB 预置介质表（A0–A4 及 +1/4、+1/2、+3/4、+1 加长幅面，公式生成） |
| `src/FrameAttrWriter.cs` | 清单/自动编排共享的图号图名写入核心：属性回写、非块单行文字兜底、防覆盖校验、单事务可 UNDO |
| `src/FrameWritePolicy.cs` | 写入策略：属性优先/单行文字兜底判定、非块纯文字图框允许写 |
| `src/FontTool.cs` | 字体检查/查找顺序/导出文件纯逻辑（不依赖 CAD） |
| `src/FontAudit.cs` | CAD 侧字体样式巡检、一键替换、单项替换（统一写入核心 `ReplaceCore`） |
| `src/CatalogLayout.cs` | 拾取式图纸目录布局、列定义、预检（重复/空图号） |
| `src/UI/CatalogForm.cs` | 图纸目录设置窗口（拾取字型/字高/列宽/行高/边框/颜色） |
| `src/UI/PaperSelectForm.cs` | 两列选纸张面板（标准/加长 + 自定义尺寸） |
| `src/UI/FontCheckForm.cs` | 字体检查窗口（缺失标红、一键替换、单项替换、导出） |
| `src/UI/FontPickerForm.cs` | 可筛选的字体文件选择窗口 |

## 二、功能与修复（按主题）

### 1. 打印 / 纸张 / 比例（v4.0.2 – v4.0.12）
- **打印引擎卡死修复**：新增 `WaitPlotEngineIdle`（泵消息 + 短睡交替），解决预览占用 PlotEngine 后批打连续报「正在执行另一个打印任务」；框选/点选无响应一并修复。
- **点选图框没反应**：点选改用 `FrameExtentsEx`（与扫描同一套稳健外框），`eInvalidExtents` 不再静默丢弃；已登记图框按插入点造兜底范围。
- **自动比例手改锁定**：`ManualScale` 标记、比例格可直接改并锁定显示 `*`、「恢复自动比例」、加长幅面消歧；预检与导出比例口径统一。
- **改纸张后文件名不同步**：`SyncRow` 检测纸张真实变化后同步重算并回写文件名格。
- **加长图框 PDF 白边**：`PdfPageFitter` 增量更新裁剪页面框；`PdfMediaTable` 内置 KB 介质表；实测尺寸基准 `PrintSizing` 取代预设标称；A0–A3 16 档加长补齐、容差收紧。
- **比例读取顺序**：插入比例 → 默认 1:100 + 短边校验 → 待校准；图框库纸张优先；待校准行标橙与预检 Warning。
- **竖向/打印失败**：修复 PDF 页数与 MediaBox 读错、竖向图框方向判定、介质旋转 90° 组合逻辑。
- **纸张选择面板**：两列选纸 + 自定义宽高可编辑；清单纸张列显示完整尺寸；右键「存为图框库默认（同块名）」。
- **目录生成拾取式配置**：`CatalogSettings` 持久化（字型/字高/图层/颜色/行高/边框/列定义）；图面目录纯几何绘制；生成前重复/空图号预检；CSV 同口径。
- **清单拖动排序 + 序号手填**：拖动蓝线插入、多选整组移动；序号列可直接填目标序号。

### 2. 字体检查与替换（v4.0.13 – v4.0.17）
- 新增「字体检查」「导出字体文件」菜单与 `MP_FONTCHECK` / `MP_FONTEXPORT` 命令；外部参照样式只读跳过；占位字体不算缺失。
- 一键替换所有缺失标准/大字体（默认 `simplex.shx` / `gbcbig.shx`）；导出按文件名去重复制，同名显式询问覆盖/跳过/取消。
- **单项替换**：单击/双击行只替换该项；`ReplaceCore` 统一单项与一键替换的写入实现，解决「能选字体但替换不生效」。
- 批打导出前轻量字体检查，缺失汇总提示后再出图。

### 3. 图号 / 图名写入图框（v4.0.13 – v4.0.22）
- 新增清单「写入图框」按钮：只写改过的字段、逐行跳过并说明原因、重复图号查重、图上手工改过阻断覆盖、整批单事务可一次 UNDO、写后同步清单与文件名。
- 自动编排 `WriteSelected` 改为共用 `FrameAttrWriter` 同一写入核心，消除两套逻辑差异。
- **非块图框单行文字**：`PureTextAllowed`，`BuildPlan` 不再硬跳过，`Commit` 用 `SpaceId` 落文字（v4.0.17）。
- **空标题栏格落点丢失**：配置了锚点即记录落点，不再要求锚点处读到文字（v4.0.18）。
- **字高按各图比例自动反推**：`FrameAttrEdit.FrameScaleDen` 取与比例列/打印同源的 `EffectiveDen`，`AddFallbackText` 用 `4.0 × 比例分母`：1:50→200、1:100→400、1:200→800，图号图名共用（v4.0.19/v4.0.20）。
- **属性块优先写属性**：`AttrReader.ResolveWriteTag` 依次按「图框库配置多候选 → 与扫描旧值相同的属性 → 常见属性名（DRAWNO/TITLE/DR_NO 等）→ GuessTags 启发式」解析真实 TAG，有属性就写属性不再叠写单行文字；空属性允许补写，已有不同非空值仍阻断（v4.0.21）。
- **单行文字居中**：锚点为原文字中心，写入设 `TextCenter + TextVerticalMid + AlignmentPoint`，图名/图号不再偏出格子（v4.0.21）。
- **图框库录入定位后批打不生效**（v4.0.22）：
  - 录入新图框立即 `_lib.Save()`；窗口 X 关闭自动保存（仅「取消」不保存）。
  - 同名图框录入提示覆盖原条目（保留序号），不再追加重复；`FindConfig` 同名多条按「精确块名 > 带锚点 > 带区域/TAG > 较新 Seq」择优。
  - 清单校准锚点改取被选中文字中心（新增 `ReadRegionValueDetailed`），校准后补 `ApplyRegionAnchor` 按新锚点重读。
  - 管理图框库导入/重置后同步 `_lib` 引用。

### 4. 交付 / 可用性 / 性能（v4.0.14 – v4.0.17）
- **开箱即用预编译 DLL**：`Bundle/MPlot.bundle/Contents/MPlot.dll` 随包提供；新增 `一键安装-免编译.bat`（`-PrebuiltDll` 通道）。
- **版本自检 `MP_VERSION`**：弹出实际加载版本、DLL 路径/时间、打印设备、打开策略、配置版本。
- **取消「每张自动打开 PDF」**：配置版本升至 5，统一迁移为不打开；仅保留可选「整批完成后打开一次」。
- **打 PDF 提速**：PDF 单次分块流式扫描（64KB）、`PdfScanInfo` 复用、校验去掉独占等待、只对超幅/偏差>2mm 才裁剪；批打日志内存缓冲批量落盘。
- **菜单精简**：「导出字体文件」从主菜单移除保留命令；主菜单保留批打/图框库/打印设置/字体检查/自动编排/自动套图框/一键卸载。

## 三、本次全量自检结果（2026-12-17 11:25）

| 检查 | 命令 | 结果 |
|---|---|---|
| 静态防回退自检 | `python tools\static_check.py` | **PASS**（覆盖第 1–75 轮规则，含版本号 4.0.22 同步） |
| 真编译（AutoCAD 2014 R19.1 真程序集） | `tools\install.ps1 -CompileOnly` | **PASS**，`build\MPlot.dll` 691 KB，v4.0.22.0 |
| 纯逻辑自测 | `tools\selftest\run.ps1` | **PASS**（全部用例通过，PDF 合并交叉引用/页树/内容流校验通过） |
| AutoCAD API 反射核对 | `tools\verify_acad_api.ps1` | PASS 142 / FAIL 2：不存在的成员为 `DynamicBlockReferenceProperty.Name`、`Editor.ZoomWindow`；源码中 `ZoomWindow` 走反射兜底、属性读取用 `PropertyName/Collection`，不影响编译运行 |

## 四、变更文件统计（相对 origin/main）

- 已跟踪修改：28 个文件（`src/` 24 个、`tools/` 3 个、`CHANGELOG.md`、`Bundle/.../PackageContents.xml`、`build/MPlot.dll`）。
- 新增入库：12 个源码文件、`docs/` 各版本说明、`一键安装-免编译.bat`、`Bundle/MPlot.bundle/Contents/` 预编译 DLL 与变更日志。
- 版本号：`src/Version.cs`、`src/Properties/AssemblyInfo.cs`、`Bundle/MPlot.bundle/PackageContents.xml` 均为 **4.0.22**。
