# v4.0.20 字高按比例自动反推 + 图名写入复查（2026-12-17）

## 1. 用户要求
- 不同比例要自动反推字高（1:100 图框要 400，其它比例按比例换算），不能固定一个数。
- 复查图名写入是否与图号一样能写入、能看见、位置准确。

## 2. 字高实现
- 新增 `FrameAttrEdit.FrameScaleDen`：调用方传入每张图自己的比例分母。
- `FrameBatchForm.WriteFrameAttrs` 入口用 `EffectiveDen(s)`（自动=实测÷纸张；手动锁定=锁定分母；与界面「比例」列/打印同源）。
- `AddFallbackText`：`height = 4.0 * scaleDen`；无分母时回退 `图纸短边 / 纸面短边`。
  - 1:50 → 200；1:100 → 400；1:200 → 800。图号与图名同一条公式、同一个分母。

## 3. 图名复查项与结论
| 环节 | 图号 | 图名 | 结论 |
|---|---|---|---|
| 空格锚点落点 | `!DrawNoPos && HasDnAnchor` | `!TitlePos && HasTtAnchor` | 对称 |
| 同批学习锚点 | `HasDn/DnX/DnY` | `HasTt/TtX/TtY` | 对称 |
| 文字写入判定 | `NumberAsText` | `TitleAsText` | 对称 |
| 属性回写 | `numAttr.TextString` | `ttAttr.TextString` | 对称 |
| 非块单行文字兜底 | 调用 AddFallbackText | 调用 AddFallbackText | 对称 |
| 字高 | 4mm×比例分母 | 4mm×比例分母 | 共用 |
| 落点 | 锚点中心（无色值也记录） | 锚点中心（同款兜底） | 准确 |

## 4. 本机图框库核对
- `新块1`(A2+1/4 699×420)、`新块`(A1+1/4 989.5×594)、`A2`(594×420)：Dn/Tt 锚点均有且 AnchorSpace=1。
- `A1`(841×594)：只有 Tt 锚点，DnAnchor=-1（图号无锚点，将走中心兜底；建议后续在库中补录图号锚点）。

## 5. 验证
- `python tools/static_check.py`：PASS（新增第七十三轮）。
- 纯逻辑自测：PASS。
- 真编译：`build/MPlot.dll` v4.0.20.0；Bundle 预编译 DLL 同步更新。
- 本机部署：`C://Program Files\Autodesk\ApplicationPlugins\MPlot.bundle\Contents\MPlot.dll` 4.0.20.0，旧版备份 `MPlot.dll.bak-v4019`。
