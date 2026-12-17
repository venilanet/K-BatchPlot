# K-BatchPlot v4.0.9 目录生成拾取式配置 + 清单拖动排序说明

日期：2026-12-16
针对需求：用户反馈截图（批打 PDF 确认图纸清单 / 目录设置对话框）+ 共享文档《K-BatchPlot 目录生成拾取式配置说明-20261216》
原则：默认配置开箱即可生成目录（6 列 + 边框开），拾取/点取是可选优化，不是必填步骤；C# 5 / .NET 4.0 / Win7 / AutoCAD 2014 / 天正 T20 兼容，不引入 C# 6+ 语法。

---

## 一、需求 → 实现对照

| 需求点 | 实现 | 位置 |
| --- | --- | --- |
| 目录字体「选择字符获取参数」：点图上任意文字/多行文字/块属性，取字型、字高、图层、颜色并显示，拾取后仍可手改；未拾取用默认 | 按钮在「图纸目录设置（拾取式配置）」→「1、目录字体设置」。`PickFontParams` 用 `Editor.GetEntity` 点取 `DBText` / `MText` / `BlockReference`（取最近属性 `AttributeReference`），读文字样式名、字高、图层、ACI 颜色，回填四个输入框并在结果标签显示「已拾取：字型=…，字高=…，图层=…，颜色=…」；Esc 结束保留原值 | `src/UI/CatalogForm.cs` |
| 列可增删调序，每列绑定字段（序号/图号/图名/版次/日期/信息1/信息2/图幅/备注/自定义文字，另加 PDF 文件名） | 列网格：`字段`下拉、`列标题`、`列宽`、`自定义文字`；按钮「增加列（图上点取宽/高）」「删除列」「上移列」「下移列」；最少保留 1 列 | `src/CatalogLayout.cs` `CatalogField`/`CatalogFields`、`src/UI/CatalogForm.cs` |
| 「增加列」后图上点两点（或拖框）量列宽与行高，显示数值可手改；行高全表统一取最后一次点取 | `AddColumnByPick`：`GetPoint`（第一角）→ `GetCorner`（对角），UcsToWcs 后 `w=|dx|`、`h=|dy|`；列宽写入新列，`RowHeight` 写为全表统一行高并提示；Esc/0 尺寸 → 撤销新列、状态提示「已取消增加列」 | 同上 |
| 边框线开关默认勾选 | `CatalogSettings.BorderLines` 默认 `true`；复选框「绘制目录内容边框线（取消勾选=只写文字、不画线）」 | 同上 |
| 生成时图上点左上角插入点，逐格绘制；**必须是普通直线 + 普通文字，不许 Table 对象** | `Catalog.DrawCatalog`：遍历行/列写 `DBText`，边框 `if (st.BorderLines)` 用 `Line` 画 `rows+1` 条横线 + `cols+1` 条竖线；旧 `Table` 创建代码（`CreateTable/SetCell/TrySetProperty/TryCall`）已删除 | `src/Catalog.cs` |
| Esc 取消不生成、不留残留；模型空间/当前布局二选一 | 取点前 `PickPointEx` 返回 cancelled → 不绘制、不写 CSV、提示保留清单；取点成功后 `DrawCatalog` 在 `LockDocument` + 单事务里执行，异常不 Commit 整体回滚；绘制目标 = `db.CurrentSpaceId`（模型或当前布局），`IsCurrentSpacePaper` 判断布局并按纸面 1:1 | `src/UI/FrameBatchForm.cs`、`src/Commands.cs`、`src/Catalog.cs` |
| 目录内容取生成那一刻的清单顺序与字段值 | 生成前先 `EndEdit`+逐行 `SyncRow`+`RenumberIndex()`，再用当前 `_items` 顺序 | `FrameBatchForm.GenerateCatalog` |
| 重复图号 / 空图号生成前提示（可继续） | `CatalogLayout.PrecheckIssues` 返回「重复图号 N 组：A-01（第1、3行）…」「空图号 N 张：第2行…」；清单、批打、图框库三入口均弹 Yes/No 可继续并在结果/警告里明示 | `CatalogLayout.cs`、三入口 |
| 导出 Excel/CSV 与图纸统计保留、列与目录一致 | `Catalog.WriteCsv(sheets, path, cfg)`：表头用用户列标题（空则默认标题），行用同一 `CellValue`；清单导出、批打、图框库导出三处同口径 | `src/Catalog.cs` |
| 拾取值/列定义/边框开关持久化，下次打开直接用；配置损坏回退默认并提示，不静默丢列 | `GlobalConfig.Catalog` 随 `config.json` 存取；`CatalogSettings.Normalize` 修复坏值并返回中文提示；`LastCatalogWarning` 显示在目录设置窗顶部红字，启动时并入 `LastLoadError` 弹窗；保存成功后清除 | `src/Models.cs`、`src/UI/CatalogForm.cs` |
| 旧「按字高推导列宽」降为未拾取时的默认 | `CatalogLayout.EffectiveColumnWidth`：`col.Width > 0` 直接用，否则 `DefaultWidthMm × 放大`；字高/行高同理（`>0` 直接生效，否则默认推导）；表单只回写被编辑的那一格，避免默认显示值被固化 | `src/CatalogLayout.cs`、`CatalogForm.SyncColFromGrid` |
| 清单序号可自定义排顺序，选中拖动调整顺序 | 清单「序号」列：左键按住上下拖（≥6px 启动），蓝色 3px 插入线预览落点；多选整组移动；松手重排 `_items` → `RenumberIndex()` → `RefreshGrid()` 选中跟随；Esc 取消拖动；图面编号、导出、目录取新顺序 | `src/UI/FrameBatchForm.cs` |

---

## 二、配置结构与持久化

`GlobalConfig.Catalog`（`CatalogSettings`）字段：

| 字段 | 默认 | 说明 |
| --- | --- | --- |
| `TextStyle` | `""` | 空 = 当前/Standard 文字样式 |
| `TextHeight` | `0` | 0 = 默认推导（`TableTextHeightMm` × 放大倍数）；>0 用此值（图形单位） |
| `Layer` | `""` | 空 = 当前图层；非空不存在时自动建图层 |
| `ColorIndex` | `256` | 0=随块，1~255=ACI，其他=随层(256) |
| `RowHeight` | `0` | 0 = 有效字高 × 1.8；>0 用此值（全表统一） |
| `BorderLines` | `true` | 是否画边框线 |
| `Columns` | 6 列（序号/图号/图名/版次/图框大小/PDF 文件名，列宽 0=默认推导） | 每列 `Field`/`Title`/`Width`/`CustomText` |

`Normalize(out string warning)` 修复规则：

- 列配置为 null 或空 → 回退默认 6 列，提示「目录列配置缺失/为空，已回退默认列」。
- 单个列字段为空/未知 → 改为 `CustomText` 占位，**列数与列宽保留**，提示「第 N 列字段无效，已改为「自定义文字」占位（列宽保留）」。
- 列宽 ≤0 或非数 → 0（走默认推导）并提示；行高/字高 NaN/负 → 0 并提示；颜色越界 → 256 并提示。
- 正常配置不修改任何值、不产生提示。

默认值（放大倍数为首张有效图框实测宽 ÷ 纸张宽，最小 1；布局空间=1）：
`默认字高 = max(TableTextHeightMm,1.5) × 放大`；`默认行高 = 有效字高 × 1.8`；`默认列宽 = DefaultWidthMm × max(0.01, 放大)`（序号12/图号45/图名95/版次18/日期30/信息1 30/信息2 30/图幅26/备注40/自定义40/PDF文件名120 mm）。

---

## 三、图面目录绘制（DBText + Line，非 Table）

- 插入点 = 用户点取位置（左上角）；行从下往上排：第 i 行底边 `y = topLeft.Y - (i+1)*rowH`。
- 每个格一个 `DBText`：`TextStyleId` 取有效样式（缺失回退 Standard，不造样式）、`Height = 有效字高`、`Position = (x + max(行高相关内边距 padX), 行底 + max(0,(rowH-textH)*0.5))`、`Layer`、ACI 颜色（0=ByBlock / 1~255=ByAci / 其他=ByLayer）。选用 `DBText` 而非 `MText`，保证单行文字可直接双击编辑、属性面板显示为文字。
- 边框线：`st.BorderLines == true` 时用 `Line` 画 `行数+1` 条横线和 `列数+1` 条竖线；关掉时只写文字不画线。
- 事务：`LockDocument` → `StartTransaction` → 追加实体 → `Commit`；中途异常不 Commit 整体回滚，不留半截目录。
- 空间：`space = tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite)`；`IsCurrentSpacePaper` 通过 `BlockTable[ModelSpace]` 与 `CurrentSpaceId` 比较（AutoCAD 2014 无 `ModelSpaceId` 属性）。

字段取值（`CatalogLayout.CellValue`）：

| 字段 | 取值 |
| --- | --- |
| 序号 | 清单行号（1 起，按当前拖动后顺序） |
| 图号 / 图名 / 版次 | `SheetItem` 对应值 |
| 日期 | 生成当天，格式 `Config.DateFormat`（如 yyyyMMdd） |
| 信息1 | 图框块名 `BlockName` |
| 信息2 | 布局名 `LayoutName` |
| 图幅（图框大小） | `Config.Paper.Preset`（默认表头“图框大小”，沿用旧 CSV 口径） |
| 备注 | `Config.Note` |
| 自定义文字 | 该列 `CustomText` |
| PDF 文件名 | `PdfPath` 文件名，或 `FileStem + ".pdf"` |

---

## 四、清单拖动排序

- 仅「序号」列（左键）触发，不影响其它列编辑/下拉/按钮；`_dragging` 中不改光标以外的状态。
- 多选时整组移动；插入边界按可见行中点计算，可落到首行前/末行后；落点未变不重排。
- Esc 取消：`_items` 顺序、序号、显示全部不变；重排后 `RenumberIndex()` 保证序号连续，`RefreshGrid()` 并按可见行恢复选中。
- 拖动结果即「图面编号、导出文件名/CSV、目录生成顺序」的唯一来源。

---

## 五、入口与流程

- 清单「生成目录」按钮（原「导出 CSV」位置）：确认编辑 → 同步行 → 重编号 → 打开目录设置（拾取式）→ 预检提示（重复/空图号可继续）→ 图上点左上角（Esc 取消不生成）→ `DrawCatalog` 绘制 → 若勾「同时导出 CSV」写 CSV 到输出目录。
- 右键「导出 CSV」保持可用：直接用当前 `_items` + 当前 `Catalog` 配置写 CSV（可另选路径）。
- 打印设置：移除旧「字高mm」文本项，改为「目录设置（拾取式：字体/列宽/行高/边框）…」按钮；「批打后在图面生成目录（普通直线 + 文字，非 Table）」和「生成图面目录时询问左上角插入点」保留。
- 图框库「单独生成目录」（`Commands.GenerateCatalogOnly`）与批打引擎目录段（`BatchEngine.ExecuteCore`）同口径：预检提示、纯 DBText+Line、CSV 同列定义。

---

## 六、验收分级（A/B/C/D/E）

| 级别 | 项目 | 结果 | 证据 |
| --- | --- | --- | --- |
| A 静态检查 | `tools/static_check.py` | **PASS**（exit 0） | 新增第六十三轮 v4.0.9 共 14 条防回退（字段齐全、Normalize、拾取、列配置/点取、Esc 取消、无 Table 单事务、默认 vs 点取优先、三入口口径、拖动排序、自测第 22 组）；更新旧第 13 条判据 |
| B 纯逻辑自测 | `tools/selftest/run.ps1` | **PASS 160 / FAIL 0** | 新增第 22 组 14 条（默认列/开关、JSON 往返、默认推导与点取优先、布局 1:1、全部字段取值与日期、预检重复/空图号、坏配置修复不丢列、正常配置不误报） |
| C 真编译 | `tools/install.ps1 -CompileOnly -AcadDir "D:\Program Files\Autodesk\AutoCAD 2014"` | **PASS** | `build/MPlot.dll` 573.5 KB（587264 字节），AutoCAD 2014 R19.1 真实程序集，C# 5 兼容；版本号 4.0.9 四处同步 |
| D 真机验收 | AutoCAD 2014 + 天正电气 T20V3 | **待真机验证（未写 PASS）** | 本会话无桌面控制通道；需用户 NETLOAD `build\MPlot.dll` 实测并回传截图/文件 |
| E 打包/发布 | 打包/推库/部署 | **未执行**（未收到指令） | 本地已编译，版本号已升 4.0.9 |

---

## 七、D 级真机验收清单（全部待验证）

1. 点图上现有目录的一个字「选择字符获取参数」，确认字型/字高/图层/颜色被拾取并回填；生成后新目录的字型/字高/图层与拾取一致，字体可手改。
2. 增加三列（图号/图名/图幅），每列在图上点取宽度后生成：列宽与点取一致，文字不竖排、不溢出格线；点选目录任意一条边，属性显示为「直线（Line）」而非 Table；双击目录文字可直接编辑。
3. 清单里改一张图号 → 拖动排序换位 → 删除一行，再生成目录：三处变化（图号、顺序、删行）都反映在图面目录与导出 CSV 中。
4. 点取插入点时按 Esc：不生成目录、图上无残留实体、CSV 不写、清单保留；正常生成时图面只有普通直线和文字。
5. 关闭并重开 AutoCAD：目录配置（字体参数、列定义/列宽、行高、边框开关）仍在；在布局空间执行生成时目录落在当前布局（按纸面 1:1）。
6. 导出 Excel/CSV（清单导出、批打、图框库）内容与图上目录一致；重复图号/空图号在生成前给出提示且选择继续后仍可生成。
7. 清单拖动排序：选中单行/多行拖动出现蓝色插入线，松手后序号重编且图面编号/文件名同步；Esc 取消拖动顺序不变。

> 以上 7 项为真机操作验证项，当前仅静态/纯逻辑/真编译通过，**不替代真机结论**。

---

## 八、已知边界与未做项

- `src/AutoArrange/`（自动编排模块）内独立的 CAD 目录导出仍使用 Table 对象，本次未在需求范围内，未改动。
- `TableTextHeightMm` 配置项保留，作为「未拾取字高时」的默认字高 mm 来源；打印设置界面不再单独展示该输入框。
- 目录文字为逐格 `DBText`，不含 Table 的自动合并/排序特性（目录顺序由清单顺序决定，正是需求要求）。
- 字体测量依赖 AutoCAD 运行时字体度量，静态/自测无法验证真机渲染宽度，可能出现个别字体/窄列下文字略挤，需真机按验收项 2 核查列宽。
- 2010 兼容性改造仍等待用户确认，本轮未触碰。
