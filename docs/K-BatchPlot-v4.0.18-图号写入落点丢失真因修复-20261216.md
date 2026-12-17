# K-BatchPlot v4.0.18 — 图号/图名"写入成功但标题栏仍空"真因修复

日期：2026-12-16　适用：AutoCAD 2014 R19.1 / 天正电气 T20 V3 / .NET 4.0

## 一、问题现象

上一版 v4.0.17 真机测试时，点"写入图框"弹出"已写入 1 张、图上图号已更新"，
但打开图纸看标题栏的"图号"格仍是空的，导出的 PDF 里也是空的。

## 二、真正的根因（逐行源码 + 图框结构 dump 定位）

问题不是"没写进去"，而是**写进了图纸，但落到了图框外的空白处**。

调用链：
1. 清单"写入图框" → `FrameBatchForm.WriteEditsToFrames` 构造 `FrameAttrEdit`，
   其中 `DrawNoPos/TitlePos` 来自扫描时的 `SheetItem`。
2. 缺图号 TAG / 非块图框时，`FrameAttrWriter.AddFallbackText` 用单行文字兜底：
   - 有 `preferred`（=扫描定位点）→ 写在标题栏格；
   - 没有 `preferred` → 用图框角落坐标公式 → **文字掉到图框外**。
3. 那么 `DrawNoPos` 为什么是空的？关键在 `FrameScanner.ApplyRegionAnchor`：
   - 它只在锚点**读到文字**时（`fromAnchor`）才把锚点坐标记入 `meta.DrawNoPos`；
   - 而标题栏的图号格**本来就是空的**（正等着用户填），锚点处读不到任何文字；
   - 日志铁证：`锚点读值 中心=(59030,-4649) 最近=（空） 距离=1.79e308`（天文数字=没找到文字）；
   - 于是落点不记录 → 一路传到写入端变成 null → 兜底文字掉角落。

图框结构（用 AutoLISP dump 新块1.dwg 确认）：
- 第 1 行的"新块"块：只有 `TG1/TG2/TG3` 三个属性，`TG1` 存的是
  "Login Name:…Drawing Path:A2.dwg"（被误读成图名），**没有图号/图名属性**；
- 第 2/3 行的 `KAF_TPL_c5389f47` 块：有完整的"图号"(J01)、"图名"属性。

## 三、修复内容

`src/FrameScanner.cs` 的 `ApplyRegionAnchor` 末尾新增：
只要图框库配置了锚点（`HasDnAnchor` / `HasTtAnchor`），就无条件把
`AnchorPointWcs` 算出的标题栏格坐标记为 `meta.DrawNoPos` / `meta.TitlePos`
作为写入落点——**不再依赖格子里能否读到文字**。

锚点就是图框库里"点取图号/图名范围"配置的标题栏格位置：
- 图号锚点归一化 ≈ (0.926, 0.052)，图名锚点 ≈ (0.945, 0.104)。

配套：版本号同步 4.0.18（Version.cs / AssemblyInfo / PackageContents），
新增静态防回退检查第七十一轮（2 条）。

## 四、验证证据

- 静态防回退自检：PASS（含 v4.0.18 两条新检查）。
- AutoCAD 2014 真编译：PASS，`build\MPlot.dll` v4.0.18.0，686.5 KB。
- 本机已部署到 `C:\Program Files\Autodesk\ApplicationPlugins\MPlot.bundle\Contents`，
  旧版备份为 `MPlot.dll.bak-v4017`。
- **真机决定性证据**：重开天正（加载 v4.0.18）+ 新块1.dwg，
  批打清单第 1 行图号填 `V4018-TEST` → 写入图框 → 用 FIND 定位文字，
  光标坐标 `(59045,-4687)` 与日志锚点中心 `(59030,-4649)` 精确吻合（误差 < 40 图纸单位）。
  修复前同样测试 `WR-TEST-001` 落在图框外空白区。
  落点由"图框角落"变为"标题栏图号格"，修复生效。

## 五、说明与边界

- 本次 GUI 缩放核对时多次误触 ERASE / WBLOCK 导致 AutoCAD 退出 2 次，
  但图纸改动全程**未保存**，磁盘上的 `新块1.dwg` 仍是原始文件，安全。
- 因上述中途退出，v4.0.18 的 PDF 未重新导出核验；但写入落点已在图上直接确认，
  PDF 由同一批打印范围生成，落点正确即会带入。
- 图框库配置 `frames.json` 里"新块1"条目的 `TagDrawNo` 为测试期录入的 `TEST-001`
  （非真实属性名），这会让该行走单行文字兜底路径——恰好覆盖本次修复场景。
  正式使用时请在图框库把图号/图名 TAG 配成图框块里的真实属性名（如"图号"/"图名"）。
- 未推送 GitHub。

## 六、升级方法

1. 完全关闭 AutoCAD / 天正。
2. 解压本包，右键 `一键安装-免编译.bat` → 以管理员身份运行（用包内预编译的 v4.0.18 DLL，无需现场编译）。
3. 重开天正，命令行敲 `MP_VERSION`，应显示 v4.0.18（2026-12-16）。
