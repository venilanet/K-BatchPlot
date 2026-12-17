# K-BatchPlot v4.0.15 真机复核修复说明（2026-12-16）

## 0. 先说为什么你看到“上面都没解决”

我在真机日志和配置里找到了直接证据：

| 证据 | 内容 | 结论 |
| --- | --- | --- |
| `%APPDATA%\MPlot\logs\MPlot-20261216-185144.log` 第 2 行 | `K-批量打印 v4.0.13（2026-12-16） 已加载；菜单=True` | AutoCAD 实际加载的是 v4.0.13 |
| `C:\Program Files\Autodesk\ApplicationPlugins\MPlot.bundle\Contents\MPlot.dll` | 2026-12-16 18:35，685056 bytes | 活动目录里还是 v4.0.13 的 DLL |
| `C:\Users\Lenovo\AppData\Roaming\MPlot\config.json` | 20:15，`ConfigVersion=4`、`OpenPdfMode=None`、`PlotDevice=DWG To PDF.pc3` | 配置已是新格式，但 DLL 没跟上 |
| `build/MPlot.dll` | 本轮真编译产物，682 KB | 新版本只在工程编译目录，从未被 CAD 加载 |

所以前一轮 v4.0.14 的改动在源码和编译产物里，但**真机一直在跑 v4.0.13**。本版除了继续修三个问题，还明确给出安装步骤：必须先关闭 AutoCAD，再运行安装脚本。

---

## 1. 打印 PDF 很卡、都打不出来

### 代码侧继续优化

- `Plotter.ScanPdfFile` 不再 `File.ReadAllText` 把整份 PDF 变成一个巨大字符串。改为 **64KB 分块流式扫描**，块间保留 512 字节重叠，跨块的 `/Type /Page`、`/MediaBox`、`N G obj` 不会漏。文件头只读前 16 字节，`%%EOF` 只读末尾 2KB。
- 页数仍按对象号去重：`PdfPageFitter` 增量更新会在文件末尾重写同一个 Page，旧文本计数会误判成 2 页；现在仍只算 1 页。
- `ValidatePdf` 取消 `FileShare.None` 独占打开。原来的独占重试最多 40 次（前 20 次 20ms + 后 20 次 100ms，约 2.4 秒/张），杀毒、索引、预览程序短暂持有共享句柄就会报「PDF 仍被占用、尚未完全写入」。现在改为按内容判定：头尾完整即通过；不完整才短等 10×50ms。

### 自动打开 PDF：按你的要求取消

- 「每打完一张就打开」入口**删除**，执行函数 `OpenPdfAfterEachQuiet` 也删除。
- 打印设置里现在只有：
  1. 不自动打开 PDF（默认，最快）
  2. 整批完成后打开一次（可选）
- 配置迁移升到 `ConfigVersion=5`：不论旧配置是 `OpenPdfAfterEach=true`，还是 v4.0.14 的三档，升级后一律落到「不打开」。
- `OpenPdfAfterEach` 字段保留，仅为兼容老配置文件反序列化，恒为 false，不再触发任何打开。

> AutoCAD 打印引擎本身、驱动写盘耗时无法在源码里量化；上面是代码侧能确定的三处瓶颈/误判。真机提速效果仍列为 D 类待验证。

---

## 2. 字体还是不能单独点击替换

v4.0.14 做的是「点选字体文件列表」，但入口仍叫「一键替换所有缺失的标准/大字体」，所以你的操作习惯（先选中某个出问题的字体样式，再单独换）没有对应的按钮。

v4.0.15 改为：

- 字体检查表格新增底部按钮 **「替换选中字体…」**，双击表格行也可触发。
- 操作顺序：先在表格里单击选中一行 → 点按钮/双击 → 如果标准字体和大字体都缺，先问你替换哪一项 → 在字体文件列表里单击选中字体文件（双击确定，仍可「浏览文件…」）→ 二次确认 → 只改这一个样式。
- 新增 `FontAudit.ReplaceOne(...)`：单事务、只改一个 `TextStyleTableRecord`、外部参照样式只读拒绝、可用 U（UNDO）一次撤销。
- 原来的两个「一键替换所有缺失的…」按钮保留，给确实想整批统一的情况用。

---

## 3. 图号图名写入还是不进去

### 找到的根因

`FrameBatchForm.WriteEditsToFrames()` 在点「写入图框」时又调用了一次 `SnapshotOriginals(_items)`。这个函数的语义是「只补 null，不覆盖已有基准」。对于刚扫描进清单、或刚追加进来、原始值还是 null 的行，用户刚在表格里填好的新图名会被它写成「扫描原始值」：

```
用户填表 → s.Title = "新图名"
点写入 → SnapshotOriginals → s.OriginalTitle = "新图名"
BuildPlan → 新值 == 原始值 → 判定「没改」→ 0 张写入
```

表现就是“明显没图名，但写不进去”。

### 修复

- 写入时**不再**补 `SnapshotOriginals`；原始值只在扫描进清单时确定（构造窗口、追加扫描时都已补记）。
- 即使最终没有写入，也单独列明「清单「图号/图名」为空，无法写入」，不再只说一句“没有需要写入的修改”。
- 缺 TAG 兜底文字不再固定写左下角：`SheetItem` 新增 `DrawNoPos/TitlePos`，扫描读到标题栏文字位置时记录；写入时把位置传给 `FrameAttrWriter`，单行文字优先落回原标题栏位置，没有位置信息才落图框右下角。图号在下、图名在上，同层同空间，单事务可 U 撤销。
- 自动编排仍保持原来整批阻断，不放宽写入条件。

---

## 4. 验证结果

| 级别 | 结果 |
| --- | --- |
| A 静态防回退 | PASS，新增第六十八轮 v4.0.15①~⑥ |
| B 纯逻辑自测 | PASS 218 / FAIL 0，新增第 28 组 4 条 |
| C AutoCAD 2014 真编译 | PASS，`build/MPlot.dll` 682 KB，.NET 4 原生编译器，Win7 兼容 |
| D 真机效果 | 全部**待验证**，未写 PASS |
| 部署 | 未部署：AutoCAD 进程 PID 2612 正在运行，活动 DLL 被占用 |

---

## 5. 必须做的安装步骤（否则还会跑旧版）

1. **先保存图纸并关闭 AutoCAD**（当前检测到进程 PID 2612）。
2. 在 `C:\Users\Lenovo\WorkBuddy\skill\MPlot` 下执行：

```powershell
powershell -ExecutionPolicy Bypass -File tools\install.ps1
```

3. 安装脚本会先把当前 `MPlot.bundle` 备份成 `MPlot.bundle.backup-时间戳`，不删除旧版。
4. 重启 AutoCAD，看命令行/日志第一行必须是：

```
K-批量打印 v4.0.15（2026-12-16） 已加载
```

若仍显示 v4.0.13，说明加载了别的路径，把启动日志发我继续查。

---

## 6. 未改动 / 未推送

- 未推 GitHub。
- AutoCAD 2010 兼容改造仍未动，等你确认后再做。
- 本版只改上述三条链路及配套自测/文档，未改比例、纸张口径、KB 介质表口径。
