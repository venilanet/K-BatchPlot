# v4.0.22 图框库录入/定位后批打不生效修复（2026-12-17）

## 用户反馈
在图框库录入了图框、定位了图名图号，但批打 PDF 没读取已录入的图框，图号图名都不对。

## 根因与修复
1. 录入后未立即保存：`FrameLibraryForm.AddFrame` 原先只改内存，点 X/取消关闭再批打时新条目不在 `frames.json`。
   → 录入后立即 `_lib.Save()`；窗口 X 关闭自动保存（仅「取消」不保存）。
2. 同名条目重复只认第一条：`AddFrame` 直接追加；`FindConfig` 返回第一条同名条目，后录入的新锚点被忽略。
   → 同名录入默认覆盖原条目；`FindConfig` 按精确块名、带锚点、带区域、带 TAG、较新 Seq 择优。
3. 清单校准锚点=范围中心且校准后不走锚点：范围画松锚点偏，复核判失效；重读只读属性。
   → 新增 `ReadRegionValueDetailed` 返回文字中心，锚点取文字中心；校准重读补 `ApplyRegionAnchor`。
4. 管理图框库导入/重置后 `_lib` 未更新：`_lib` 改为可赋值并在 ManageLibrary 同步。

## 验证
- static_check PASS（第七十五轮）；selftest PASS；编译 v4.0.22.0；本机部署完成（bak-v4021）；Bundle DLL 同步。
