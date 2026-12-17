# v4.0.23 批打卡顿第一批低风险优化（2026-12-17）

## 依据
对两份审查文档逐项复核后，只实施低风险、收益明确的一批。

## 已做
| 项 | 改动 | 文件 |
|---|---|---|
| 日志缓冲 | 支持嵌套计数；框选→扫描→画编号→开清单全程缓冲；结束/异常刷盘 | `Logger.cs`、`Commands.cs` |
| 定义缓存 | 选择阶段单事务 `defCache` 传 `FrameExtentsEx`；`BuildGeom` 复用扫描 `ctx.DefCache`；属性定义模板按扫描作用域缓存 | `Commands.cs`、`FrameScanner.cs`、`AttrReader.cs` |
| 未知块前置 | `LooksLikeFrame` 提前到猜纸张/读属性之前 | `FrameScanner.cs` |
| 清单同步 | `SyncAllRows` + `SyncRowCore`（13 处整表动作）；`RefreshGrid` 挂起布局、每行一次 `Resolve`、`LabelMismatch` 预计算重载 | `UI/FrameBatchForm.cs`、`PrintSizing.cs` |
| 预检按需 | `ComputeErrorRows` 仅在筛选「异常图纸」时算 | `UI/FrameBatchForm.cs` |
| 预览保护 | 多张确认、进度窗可取消、`SetBusy` 禁用控件、关窗拦截包含预览 | `UI/FrameBatchForm.cs` |
| 取消收尾 | 取消后不写目录、不自动打开 PDF | `BatchEngine.cs` |
| 查重前置 | 仅在有写入时扫描跨图框重复 | `UI/FrameBatchForm.cs` |
| 单张计时 | `[计时] 单张打印` 分四段毫秒数 | `Plotter.cs` |

## 明确未做
- 内置 PDF 合并器流式重写/后台线程/GS 异步：风险最高，需单独一版并真机量峰值内存。
- 扫描事务内 `DoEvents`：可能命令重入/改图/锁冲突，明确不做。
- 跨命令静态缓存：会导致图框库/块定义修改后读到旧锚点，只做单次作用域缓存。
- 介质缓存、TempClean 节流、Overlay 增量重画、数字预算降档、文字缓存多窗口剪枝：收益有限，等真机数据。

## 验证
- `tools/static_check.py` PASS（第 76 轮新增 9 条锁定断言）
- `tools/selftest/run.ps1` PASS
- 真编译 v4.0.23.0（693 KB）PASS；`verify_acad_api` PASS 142 / FAIL 2（未使用成员）
- 部署：`C://Program Files\Autodesk\ApplicationPlugins\MPlot.bundle\Contents\MPlot.dll`，备份 `MPlot.dll.bak-v4022`；Bundle 同步，MD5 一致
