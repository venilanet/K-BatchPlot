# v4.0.6 加长图框 PDF 白边修复说明

## 1. 现象

真机把 A2+1/4 图框批量输出为 PDF，页面四周（尤其上下）白边明显偏多。

用户样本：`C:\Users\Lenovo\Desktop\PDF输出\Login Name_冯禄佳 Drawing Path_A2.dwg_A2+1_4.pdf`

实测数据：

| 项目 | 数值 |
|---|---|
| PDF 实际页面 | 707.0 × 500.0 mm（B2） |
| A2+1/4 标称幅面 | 699 × 420 mm |
| 差值 | 宽 +8mm，高 **+80mm** |
| 内容包围盒 `/BBox` | `[15 150 1987 1266]` pt ≈ 696 × 393 mm，居中于页面 |

日志铁证（`MPlot-20261215-220338.log` 第 22 行）：

```
选纸：需求 699×420mm → ISO_full_bleed_B2_(707.00_x_500.00_MM)（偏差 80mm）
```

结论：**比例和居中都是对的，白边来自纸张跳级**——打印机里没有 699×420 这张纸，程序退而求其次用了能装下的 B2。同类问题也出现在 A1+1/4（打 1000×707 的 B1）和 A2+1/2（打 863.6×558.8）。

## 2. 为什么不在 CAD 侧解决

`DWG To PDF.pc3` 的 canonical media 列表里只有 ISO/ANSI 标准幅面，没有 A2+1/4 这类加长规格。本机 PC3 虽有 1137 字节的存根，`CheckCoreMedia` 只保证 A4~A0 不残缺，不会自动补加长纸。AutoCAD .NET 2014 也没有可靠的“按毫米动态指定介质”接口（自定义纸必须先由 PLOTTERMANAGER 在 PC3 里定义，且 2014 的枚举 API 对自定义纸不稳定）。

因此最小风险的修法是在 PDF 生成后处理页面框，而不是改图纸、改比例或强迫用户手工配 PC3。

## 3. 修复做法

新增 `src/PdfPageFitter.cs`：

1. 解析 PDF 的 `startxref` 与 xref 表（含 `/Prev` 链），找到带 `MediaBox` 的 Page 对象。
2. 把 `/MediaBox`（及 `/CropBox`，若存在）改成**居中**的新矩形，尺寸 = 图框标称幅面（mm → pt：`mm × 72 / 25.4`）。
3. 在文件末尾**追加一段标准 PDF 增量更新**：重声明该 Page 对象 + 新 xref subsection + 带 `/Prev` 的 trailer。
4. 写回前自检：最后一个 `startxref` 必须指向新对象，且其中的 `MediaBox` 等于刚算出的值；不过自检则删除临时文件、原 PDF 保持不动。

关键性质：

- **原文件字节一个都不改**，只在尾部追加；图形内容流、字体、比例、图层全部原样。
- 只收紧页面“窗口”，把多出来的纸边切掉；内容包围盒完整落在新页面内（真机样本已验证）。
- 居中裁剪与 `PlotCentered` 一致；非居中模式不裁剪，避免误切。
- A2+1/4 的 B2 页面裁后：`/MediaBox [11.29 113.22 1992.71 1303.78]`，即 **699.00 × 420.00 mm**。

## 4. 接入点

- `Plotter.PlotRequest` 新增 `NominalPaperWMm` / `NominalPaperHMm`。
- `BatchEngine.BuildRequest` 用图框库登记的标称纸张填入；`preserveLayout`（通用型/旧版纸张）填 0，不裁剪。
- `Plotter.Plot` 在 PDF 落盘并校验后调用 `PdfPageFitter.FitToNominal`；失败只记日志，不影响“已成功打印”的判定。
- 预览请求 `PreviewPdf` 同步带上标称幅面，保证预览 PDF 与导出 PDF 幅面一致。

## 5. 安全护栏

以下情况一律跳过裁剪，只写日志：

- 文件不存在、不是 `%PDF-` 开头、含 `/Encrypt`（加密软件改写/加密 PDF）。
- 找不到 `startxref`，或指向的不是经典 `xref` 表（xref stream / 对象流 PDF）。
- 解析不出 Page 对象或 `MediaBox` 数值。
- 标称幅面大于实际页面（不能靠裁剪把纸变大）。
- 页面已是标称幅面（偏差 ≤1.5pt），不重复追加增量更新。
- 写回自检不通过。

## 6. 验证记录

- 真编译：`tools/install.ps1 -CompileOnly`，AutoCAD 2014 R19.1 真实程序集，MPlot.dll 532.5 KB，PASS。
- 静态防回退：`tools/static_check.py` 第五十八轮 6 条 PASS，整体 PASS。
- 纯逻辑实测：`tools/selftest/run.ps1 -RealPdf <真实A2+1/4.pdf>`，**PASS=133 / FAIL=0**。第 19 组覆盖：B2→A2+1/4 裁剪、裁剪后尺寸精确、居中不偏移、幂等跳过、超幅面跳过且原文件不变、增量更新 `/Prev` 合法、真实工程 PDF 端到端。
- 真实样本裁剪结果：MediaBox `699.00 × 420.00 mm`，startxref 链 `193076 → 193837`，`/Prev` 存在，`%%EOF` 正常，原 PDF 字节数未变。

## 7. 真机验收要点

1. 用 v4.0.6 重新加载插件，按原来的方式批打 A2+1/4 图框。
2. 用 Adobe Acrobat / PDF 阅读器查看“文档属性 → 页面大小”，应为 **699 × 420 mm**（约 27.52 × 16.54 英寸），不再是 707 × 500 mm。
3. 图框线应仍完整落在页面内、四周基本无多余白边；比例、图名、文件名不受影响。
4. 日志会出现 `PDF 页面裁剪：已从 707×499.9mm 裁到 699×420mm（居中，消除约 80mm 白边）`。
5. A1、A2 等标准幅面不会触发裁剪（页面本来就是标称尺寸），日志不会出现该行。
