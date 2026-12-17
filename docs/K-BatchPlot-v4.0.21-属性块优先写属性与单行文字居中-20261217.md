# v4.0.21 属性块优先写属性 + 单行文字居中（2026-12-17）

## 用户反馈
1. 有增强属性块文字的图名图号之前可写入，现在块属性文字写不进去，反而写单行文字覆盖；自动编排功能里又可写入。
2. 图名不居中（两张截图：图名格内偏左下；另一张写到子项名称行）。

## 根因与修复
- **属性 TAG 解析**：`FrameBatchForm` 写入入口只拿 `Config.TagDrawNo/TagTitle`；库配置为空或填成示例值时，`FrameWritePolicy.UseTextFallback` 返回 true → 走 `AddFallbackText` 叠写单行文字。自动编排因从块属性列表猜出真实 TAG 且 `AllowTextFallback=false`，所以能写属性。
  - 新增 `AttrReader.ResolveWriteTag`：配置多候选 → 与旧值相同的属性 → 常见通用名（DR_NO/DRAWNO/TITLE 等）→ `GuessTags` 启发式；只有块没有匹配属性时才返回空。
  - `FrameAttrWriter.BuildPlan` 判定前统一解析每行 TAG，属性块写回属性（位置/对齐/样式沿用属性定义，天然居中）。
  - `VerifyCurrent`/`Commit`：属性当前为空而扫描旧值非空时允许补写（旧值可能来自标题栏散字或锚点）；属性已有不同非空值仍阻断。
- **单行文字居中**：图框库锚点是「原文字中心点」（FrameLibraryForm.PickRegion 注释），旧实现 DBText 默认左下基线。锚点落点改为 `TextCenter + TextVerticalMid + AlignmentPoint` 居中。
- 真正无属性（纯文字/非块）图框仍走单行文字兜底，字高按 4mm×比例分母推算。

## 验证
- 静态检查 PASS（新增第七十四轮）；纯逻辑自测 PASS；真编译 PASS v4.0.21.0；部署本机插件目录并备份 `MPlot.dll.bak-v4020`；Bundle DLL 同步。
