using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    public sealed class BatchResult
    {
        public List<SheetItem> Sheets { get; set; }
        public List<string> Warnings { get; set; }
        public int Success { get; set; }
        public int Failed { get; set; }
        /// <summary>本次任务里被跳过的张数（目标文件已存在且用户选了跳过，或检查未通过被跳过）。</summary>
        public int Skipped { get; set; }
        public bool Canceled { get; set; }
        public string OutputDir { get; set; }
        public string MergedPath { get; set; }
        /// <summary>合并是否失败（失败时单页 PDF 全部保留，可只重跑合并）。</summary>
        public bool MergeFailed { get; set; }
        public string MergeError { get; set; }
        public string CsvPath { get; set; }
        public string TableNote { get; set; }
        public string SummaryFile { get; set; }
        /// <summary>本次批量任务的唯一 ID（时间 + 随机串），临时目录与日志据此归属。</summary>
        public string TaskId { get; set; }
        /// <summary>本次任务的独立临时工作目录（单页 PDF 先落这里，成功后才移到输出目录）。</summary>
        public string TempDir { get; set; }
        public BatchResult()
        {
            Sheets = new List<SheetItem>();
            Warnings = new List<string>();
            OutputDir = ""; MergedPath = ""; MergeError = ""; CsvPath = ""; TableNote = ""; SummaryFile = "";
            TaskId = ""; TempDir = "";
        }
    }

    /// <summary>把扫描、命名、打印、合并、目录串成一条流水线。所有菜单入口最终都落到这里。</summary>
    public static class BatchEngine
    {
        public static BatchResult RunFrameBatch(FrameLibrary lib, Action<int, int, string> progress,
                                                Func<bool> canceled, Point3d? tablePoint, bool confirmCleanup)
        {
            BatchResult res = new BatchResult();
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { res.Warnings.Add("没有打开的图纸"); return res; }
            GlobalConfig cfg = GlobalConfig.Current;

            ScanResult scan = FrameScanner.Scan(doc.Database, lib, cfg);
            res.Warnings.AddRange(scan.Warnings);
            if (scan.UnmatchedBlockNames.Count > 0)
                res.Warnings.Add("模型里有 " + scan.UnmatchedBlockNames.Count + " 种未录入的图框块："
                    + string.Join("、", scan.UnmatchedBlockNames.Take(12).ToArray())
                    + (scan.UnmatchedBlockNames.Count > 12 ? " …" : "") + "（可用「图框信息库 → 其它 → 检查未录入图框」查看全部）");
            if (string.IsNullOrWhiteSpace(cfg.StyleSheet) == false && !cfg.PlotWithPlotStyles)
                res.Warnings.Add("已关闭「按打印样式打印」，CTB 选择不会生效");

            return Execute(scan.Sheets, true, false, "", progress, canceled, tablePoint, confirmCleanup, res);
        }

        public static BatchResult RunGeneralBatch(Action<int, int, string> progress, Func<bool> canceled, Point3d? tablePoint)
        {
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            BatchResult res = new BatchResult();
            if (doc == null) { res.Warnings.Add("没有打开的图纸"); return res; }
            List<SheetItem> sheets = FrameScanner.ScanLayouts(doc.Database, GlobalConfig.Current);
            if (sheets.Count == 0) res.Warnings.Add("当前 DWG 没有可打印的布局（模型空间不计入通用型）");
            // 通用型保留每个布局自己的页面设置，这才是「批量打印布局」的语义
            return Execute(sheets, true, true, "", progress, canceled, tablePoint, false, res);
        }

        /// <summary>
        /// ★ 第三批：通用型确认清单勾选后的执行入口（sheets 由 UI 传入，已按布局标签顺序排好、
        /// 已按勾选结果重编序号）。旧实现点命令直接开打，用户看不到要打哪些布局。
        /// </summary>
        public static BatchResult RunGeneralBatch(List<SheetItem> sheets, Action<int, int, string> progress,
            Func<bool> canceled, Point3d? tablePoint)
        {
            BatchResult res = new BatchResult();
            if (sheets == null || sheets.Count == 0)
            {
                res.Warnings.Add("没有勾选任何布局，未导出");
                return res;
            }
            // 通用型保留每个布局自己的页面设置，这才是「批量打印布局」的语义
            return Execute(sheets, true, true, "", progress, canceled, tablePoint, false, res);
        }

        public static BatchResult RunPaperBatch(bool newVersion, Action<int, int, string> progress, Func<bool> canceled)
        {
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            BatchResult res = new BatchResult();
            if (doc == null) { res.Warnings.Add("没有打开的图纸"); return res; }
            GlobalConfig cfg = GlobalConfig.Current;

            string printer = cfg.DefaultPrinter;
            if (string.IsNullOrWhiteSpace(printer))
            {
                printer = AcadUtil.GetPlotDevices().FirstOrDefault(d =>
                    d.IndexOf("PDF", StringComparison.OrdinalIgnoreCase) < 0 &&
                    d.IndexOf("DWF", StringComparison.OrdinalIgnoreCase) < 0);
            }
            if (string.IsNullOrWhiteSpace(printer))
            {
                res.Warnings.Add("没有可用的物理打印机，请到「打印设置 → 默认纸张打印机」里选一台");
                return res;
            }

            List<SheetItem> sheets;
            bool preserve;
            if (newVersion)
            {
                // 新版：图框窗口 + 统一打印参数
                sheets = FrameScanner.Scan(doc.Database, FrameLibrary.Load(), cfg).Sheets;
                preserve = false;
            }
            else
            {
                // 旧版：布局队列 + 每张布局自己的页面设置（不改任何参数，兼容老出图流程）
                sheets = FrameScanner.ScanLayouts(doc.Database, cfg);
                preserve = true;
            }
            if (sheets.Count == 0) res.Warnings.Add("没有找到可打印的图纸");
            return Execute(sheets, false, preserve, printer, progress, canceled, null, false, res);
        }

        /// <summary>
        /// 手动框选批量打印：用户在模型空间连续框选多个 WCS 窗口，每个窗口一张 PDF。
        /// 图号/图名由调用方从框选区域读出来（读不到的留空，由界面补填）。
        /// </summary>
        public static BatchResult RunManualBatch(List<ManualPickItem> picks, PaperSpec paper,
                                                 Action<int, int, string> progress, Func<bool> canceled)
        {
            BatchResult res = new BatchResult();
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { res.Warnings.Add("没有打开的图纸"); return res; }
            if (picks == null || picks.Count == 0) { res.Warnings.Add("没有框选任何打印范围"); return res; }
            GlobalConfig cfg = GlobalConfig.Current;
            PaperSpec pm = paper ?? PaperPresets.Get("A3");
            double mmPer = AcadUtil.MmPerUnit(doc.Database);
            // 四边留白：纸张不放大、内容按比例缩小实现（见 BuildRequest）。
            // 打印窗口用框选原尺寸，不再对称外扩——外扩会把纸张撑大一号，白边反而更多。
            double marginUnits = 0;
            List<SheetItem> sheets = new List<SheetItem>();
            for (int i = 0; i < picks.Count; i++)
            {
                ManualPickItem pk = picks[i];
                Extents2d raw = pk.WindowWcs;
                Extents2d wcs = new Extents2d(raw.MinPoint.X - marginUnits, raw.MinPoint.Y - marginUnits,
                                              raw.MaxPoint.X + marginUnits, raw.MaxPoint.Y + marginUnits);
                double wMm = (wcs.MaxPoint.X - wcs.MinPoint.X) * mmPer;
                double hMm = (wcs.MaxPoint.Y - wcs.MinPoint.Y) * mmPer;
                string stem = string.IsNullOrWhiteSpace(pk.FileStem)
                    ? Naming.BuildFileName(new SheetItem
                      {
                          DrawNo = pk.DrawNo, Title = pk.Title, Rev = pk.Rev,
                          Config = new FrameEntry { Paper = pm }, LayoutName = BlockTableRecordName()
                      }, cfg, i + 1)
                    : pk.FileStem;
                sheets.Add(new SheetItem
                {
                    Seq = i + 1, Index = i + 1,
                    BlockName = "手动框选",
                    Config = new FrameEntry { Paper = pm, Priority = i + 1 },
                    LayoutName = BlockTableRecordName(),
                    WindowWcs = wcs,
                    WindowDcs = AcadUtil.WcsRectToDcs(wcs),
                    WidthMm = wMm, HeightMm = hMm,
                    Rotated = false,
                    DrawNo = pk.DrawNo ?? "", Title = pk.Title ?? "", Rev = pk.Rev ?? "",
                    MetaSource = pk.MetaSource ?? "手动框选",
                    Center = new Point3d((wcs.MinPoint.X + wcs.MaxPoint.X) / 2,
                                         (wcs.MinPoint.Y + wcs.MaxPoint.Y) / 2, 0),
                    FileStem = stem
                });
            }
            return Execute(sheets, true, false, "", progress, canceled, null, false, res);
        }

        /// <summary>
        /// 图框型完整流程用：打印一批已在列表窗里确认/编辑过的图纸。
        /// 与 RunFrameBatch 走同一条 Execute 流水线，只是数据来自 UI 而非直接扫描。
        /// </summary>
        public static BatchResult RunConfirmedSheets(List<SheetItem> sheets, Point3d? tablePoint,
                                                     Action<int, int, string> progress, Func<bool> canceled)
        {
            BatchResult res = new BatchResult();
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { res.Warnings.Add("没有打开的图纸"); return res; }
            if (sheets == null || sheets.Count == 0) { res.Warnings.Add("列表里没有可打印的图纸"); return res; }
            return Execute(sheets, true, false, "", progress, canceled, tablePoint, true, res);
        }

        /// <summary>单张打印到文件：手动窗口 + 指定纸张 + 指定文件名。</summary>
        public static BatchResult PlotSingle(Extents2d windowDcs, PaperSpec paper, string fileStem,
                                             ScaleMode scaleMode, double scaleDen)
        {
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            BatchResult res = new BatchResult();
            if (doc == null) { res.Warnings.Add("没有打开的图纸"); return res; }
            GlobalConfig cfg = GlobalConfig.Current;
            SheetItem s = new SheetItem
            {
                Index = 1, Seq = 1,
                FileStem = string.IsNullOrWhiteSpace(fileStem) ? "单张图纸" : fileStem,
                Config = new FrameEntry { Paper = paper ?? PaperPresets.Get("A1"), Priority = 1 },
                LayoutName = BlockTableRecordName(),
                DrawNo = "", Title = "", Rev = ""
            };
            s.Config.Paper = paper ?? PaperPresets.Get("A1");
            s.WindowDcs = windowDcs;
            // 导出前检查要用到图纸实宽/实高：单张打印的窗口尺寸也按 DWG 单位换算出来
            double mmPer = AcadUtil.MmPerUnit(doc.Database);
            s.WidthMm = (windowDcs.MaxPoint.X - windowDcs.MinPoint.X) * mmPer;
            s.HeightMm = (windowDcs.MaxPoint.Y - windowDcs.MinPoint.Y) * mmPer;
            return Execute(new List<SheetItem> { s }, true, false, "", null, null, null, false, res,
                           (ScaleMode?)scaleMode, scaleDen);
        }

        private static string BlockTableRecordName()
        {
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            return doc == null ? "" : Path.GetFileNameWithoutExtension(doc.Name ?? "");
        }

        // ---------------------------------------------------------------- 导出前检查
        /// <summary>
        /// 统一的导出前检查（PreflightCheck）：UI 确认导出前调一次，Execute 真正出图前再调一次，
        /// 只做界面提示不够——检查失败绝不进入批量导出流程。
        /// Error 阻断导出；Warning 只提醒（重复图号、目标文件已存在由 UI 层请用户定夺）。
        /// 通用型布局（IsGeneralLayout）沿用布局自己的页面设置，不查窗口/尺寸/纸张。
        /// </summary>
        public static PreflightResult PreflightCheck(List<SheetItem> sheets, string outDir, GlobalConfig cfg)
        {
            PreflightResult r = new PreflightResult();
            if (sheets == null) return r;
            if (cfg == null) cfg = GlobalConfig.Current;

            Dictionary<string, int> dnCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, int> fileCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (SheetItem s in sheets)
            {
                string d = (s.DrawNo ?? "").Trim();
                string f = (s.FileStem ?? "").Trim();
                if (d.Length > 0) { if (!dnCount.ContainsKey(d)) dnCount[d] = 0; dnCount[d]++; }
                if (f.Length > 0) { if (!fileCount.ContainsKey(f)) fileCount[f] = 0; fileCount[f]++; }
            }

            for (int i = 0; i < sheets.Count; i++)
            {
                SheetItem s = sheets[i];
                string dn = (s.DrawNo ?? "").Trim();
                string stem = (s.FileStem ?? "").Trim();

                if (s.Status == SheetStatus.Skipped) continue;   // 已跳过的图不参与检查

                if (stem.Length == 0)
                {
                    r.Issues.Add(new PreflightIssue
                    {
                        RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.EmptyFileName,
                        Severity = PreflightSeverity.Error, Message = "文件名为空"
                    });
                }
                else
                {
                    if (Naming.HasIllegalFileNameChars(stem))
                        r.Issues.Add(new PreflightIssue
                        {
                            RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.IllegalFileName,
                            Severity = PreflightSeverity.Error, Message = "文件名含 Windows 非法字符",
                            AutoFixable = true
                        });
                    if (Naming.IsReservedFileName(stem))
                        r.Issues.Add(new PreflightIssue
                        {
                            RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.ReservedFileName,
                            Severity = PreflightSeverity.Error, Message = "文件名是系统保留名称（CON / PRN / AUX / NUL / COMn / LPTn）"
                        });
                    if (fileCount.ContainsKey(stem) && fileCount[stem] > 1)
                        r.Issues.Add(new PreflightIssue
                        {
                            RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.DuplicateFileName,
                            Severity = PreflightSeverity.Error, Message = "文件名重复（忽略大小写）",
                            AutoFixable = true
                        });
                }

                if (dn.Length > 0 && dnCount.ContainsKey(dn) && dnCount[dn] > 1)
                    r.Issues.Add(new PreflightIssue
                    {
                        RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.DuplicateDrawNo,
                        Severity = PreflightSeverity.Warning, Message = "图号重复"
                    });

                if (!s.IsGeneralLayout)
                {
                    bool winOk = (s.WindowWcs.MaxPoint.X > s.WindowWcs.MinPoint.X
                                  && s.WindowWcs.MaxPoint.Y > s.WindowWcs.MinPoint.Y)
                              || (s.WindowDcs.MaxPoint.X > s.WindowDcs.MinPoint.X
                                  && s.WindowDcs.MaxPoint.Y > s.WindowDcs.MinPoint.Y);
                    if (!winOk)
                        r.Issues.Add(new PreflightIssue
                        {
                            RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.InvalidWindow,
                            Severity = PreflightSeverity.Error, Message = "图纸打印范围无效（窗口为空或反向）"
                        });
                    if (s.WidthMm <= 0 || s.HeightMm <= 0)
                        r.Issues.Add(new PreflightIssue
                        {
                            RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.InvalidSize,
                            Severity = PreflightSeverity.Error, Message = "图纸宽度/高度必须大于 0"
                        });
                    if (s.Config == null || s.Config.Paper == null
                        || s.Config.Paper.WidthMm <= 0 || s.Config.Paper.HeightMm <= 0)
                        r.Issues.Add(new PreflightIssue
                        {
                            RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.InvalidPaper,
                            Severity = PreflightSeverity.Error, Message = "纸张尺寸无效（未设置或宽高不大于 0）"
                        });
                    double den, num;
                    if (!TryEffectiveScale(s, cfg, out num, out den))
                        r.Issues.Add(new PreflightIssue
                        {
                            RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.InvalidScale,
                            Severity = PreflightSeverity.Error, Message = "比例参数不合理（分母必须为大于 0 的有限数）"
                        });
                    // ★ v4.0.11：默认 1:100 兜底但短边校验没通过 → Warning，由 UI 汇总确认/回清单校准。
                    try
                    {
                        if (cfg.ScaleMode == ScaleMode.AutoFromFrame)
                        {
                            SheetPrintSize pszChk = PrintSizing.Resolve(s, cfg);
                            if (pszChk.Valid && pszChk.ScaleNeedsCheck)
                                r.Issues.Add(new PreflightIssue
                                {
                                    RowIndex = i, DrawNo = dn, Kind = PreflightIssueKind.ScaleUnverified,
                                    Severity = PreflightSeverity.Warning,
                                    Message = "默认比例 1:100 校验未通过（换算短边对不上标准幅面），比例待校准"
                                });
                        }
                    }
                    catch { }
                }
            }

            // 输出目录必须可创建且可写
            if (!string.IsNullOrEmpty(outDir))
            {
                try
                {
                    if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir);
                    string probe = Path.Combine(outDir, ".mplot_write_test");
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                }
                catch (Exception ex)
                {
                    r.Issues.Add(new PreflightIssue
                    {
                        RowIndex = -1, DrawNo = "", Kind = PreflightIssueKind.OutputDirNotWritable,
                        Severity = PreflightSeverity.Error, Message = "输出目录不可创建或不可写：" + ex.Message
                    });
                }
                // ★ 第二轮审核 P1-5：磁盘空间预判。按每张 20MB 保守估算（A0 矢量 PDF 也很难超），
                //   剩余不足就 Warning 提示。判 Error 拦住会误伤小图，故只告警；真写满时
                //   Plotter 的异常捕获仍会把该张判失败，不会静默成功。
                try
                {
                    DirectoryInfo di = new DirectoryInfo(outDir);
                    DriveInfo drive = new DriveInfo(di.Root.FullName);
                    if (drive.IsReady)
                    {
                        long need = (long)sheets.Count * 20L * 1024L * 1024L;
                        if (drive.AvailableFreeSpace < need)
                        {
                            r.Issues.Add(new PreflightIssue
                            {
                                RowIndex = -1, DrawNo = "", Kind = PreflightIssueKind.DiskSpaceLow,
                                Severity = PreflightSeverity.Warning,
                                Message = "输出盘 " + drive.Name + " 剩余 "
                                          + (drive.AvailableFreeSpace / 1024 / 1024) + "MB，"
                                          + "本批 " + sheets.Count + " 张保守需 " + (need / 1024 / 1024)
                                          + "MB，可能写入中途磁盘不足"
                            });
                        }
                    }
                }
                catch { /* 取不到磁盘信息不影响批打 */ }
            }

            // 目标 PDF 已存在：必须明确提示（UI 层请用户选覆盖/跳过/另存为），默认不覆盖
            if (!string.IsNullOrEmpty(outDir))
            {
                for (int i = 0; i < sheets.Count; i++)
                {
                    SheetItem s = sheets[i];
                    if (s.Status == SheetStatus.Skipped) continue;
                    string stem = (s.FileStem ?? "").Trim();
                    if (stem.Length == 0) continue;
                    if (s.AllowOverwrite || cfg.OverwriteExisting) continue;
                    string target = Path.Combine(outDir, stem + ".pdf");
                    if (File.Exists(target) || File.Exists(Path.Combine(outDir, stem + ".PDF")))
                        r.Issues.Add(new PreflightIssue
                        {
                            RowIndex = i, DrawNo = (s.DrawNo ?? "").Trim(),
                            Kind = PreflightIssueKind.FileExists,
                            Severity = PreflightSeverity.Warning,
                            Message = "目标 PDF 已存在：" + stem + ".pdf"
                        });
                }
            }
            return r;
        }

        /// <summary>与 BuildRequest 同一套有效比例算法：算不出或不合理返回 false。</summary>
        private static bool TryEffectiveScale(SheetItem s, GlobalConfig cfg, out double num, out double den)
        {
            num = 1; den = 1;
            try
            {
                ScaleMode mode = cfg.ScaleMode;
                // ★ 第二轮 R2-P1-1：与 BuildRequest(513-522) 完全同款的行级手动锁定。
                //   旧版预检在自动模式下无视 ManualScale，永远按自动值算；导出却按手填比例打，
                //   于是「预检放行 1:30、实际打 1:20 放大裁边」预检拦不住。这里对齐同一口径。
                bool manualLocked = s.Config != null && s.Config.ScaleDenominator > 0
                    && (mode != ScaleMode.AutoFromFrame || s.ManualScale);
                if (manualLocked)
                {
                    num = s.Config.ScaleNumerator > 0 ? s.Config.ScaleNumerator : 1;
                    den = s.Config.ScaleDenominator;
                    mode = ScaleMode.Custom;
                }
                else if (mode == ScaleMode.AutoFromFrame)
                {
                    // ★ v4.0.8：与 BuildRequest 共用 PrintSizing（实测外框 ÷ 有效比例）。
                    SheetPrintSize psz = PrintSizing.Resolve(s, cfg);
                    if (psz.Valid) den = psz.PrintDen;
                    else
                    {
                        // 老数据/布局兜底：仍按预设标称纸算
                        bool rotated = (s.Config != null && s.Config.Paper != null)
                            ? FrameScanner.NeedsRotation(s.WidthMm, s.HeightMm, s.Config.Paper, cfg.RotateToBestFit)
                            : false;
                        den = PaperMatcher.ComputeScaleDenominatorWithMargin(s.WidthMm, s.HeightMm,
                                  s.Config, rotated, cfg.WindowMarginMm);
                    }
                }
                else if (s.Config != null && s.Config.ScaleDenominator > 0)
                {
                    num = s.Config.ScaleNumerator > 0 ? s.Config.ScaleNumerator : 1;
                    den = s.Config.ScaleDenominator;
                    mode = ScaleMode.Custom;
                }
                else if (mode == ScaleMode.Custom)
                {
                    num = cfg.CustomScaleNumerator > 0 ? cfg.CustomScaleNumerator : 1;
                    den = cfg.CustomScaleDenominator > 0 ? cfg.CustomScaleDenominator : 1;
                }
                else
                {
                    return true;   // ScaleToFit / OneToOne 不用数字比例
                }
                if (double.IsNaN(den) || double.IsInfinity(den) || double.IsNaN(num) || double.IsInfinity(num))
                    return false;
                return num > 0 && den > 0 && den <= 100000;
            }
            catch { return false; }
        }

        /// <summary>
        /// 给清单里的单张预览用：按当前这张的纸张/比例设置，用与导出完全相同的
        /// 方式算打印请求（设备、纸张、比例、窗口都走 BuildRequest），保证预览所见 = 导出所得。
        /// toFile=false：预览不落盘，不占输出目录、不触文件名去重。
        /// </summary>
        internal static PlotRequest BuildSinglePreviewRequest(SheetItem s, GlobalConfig cfg)
        {
            if (s == null) return null;
            if (cfg == null) cfg = GlobalConfig.Current;
            string device = AcadUtil.ResolvePdfDevice(cfg.PlotDevice);
            return BuildRequest(s, 0, cfg, device, false, false, "", null, 0);
        }

        /// <summary>
        /// 由一张图纸 + 全局配置，算出真正下发 Plotter 的打印请求。
        /// 预览与实打共用本方法，保证「预览所见 = 实际所得」。
        /// </summary>
        private static PlotRequest BuildRequest(SheetItem s, int index, GlobalConfig cfg, string device,
                                                bool toFile, bool preserveLayout, string outDir,
                                                ScaleMode? forceScale, double forceDen)
        {
            string stem = toFile ? UniqueStem(Path.Combine(outDir, s.FileStem ?? ("图纸_" + (index + 1).ToString("00"))),
                                               s.AllowOverwrite || cfg.OverwriteExisting) : "";

            // ★ v4.0.12 竖向图框输出方向修复（MSteel 口径：竖版图框选 T 纵向介质、不再旋转 90°）：
            //   旧版竖框一律用「横向介质 + PlotRotation 90°」，出来的 PDF 是横向页面、内容横躺；
            //   且 PrintSizing 曾按块局部宽高判方向，横向块旋转 90° 插入的竖框被当成横向，
            //   只打出两条竖边（真机截图）。现在：视觉竖向的图框直接按「短边×长边」选纵向介质
            //   （KB 介质表/系统 PC3 都有 A0~A4 竖版），不旋转内容，PDF 页面本身就是竖向。
            bool rotated = false;
            PaperSpec paper = (s.Config != null) ? s.Config.Paper : null;
            SheetPrintSize psz = (paper != null) ? PrintSizing.Resolve(s, cfg) : null;
            if (paper != null)
                rotated = (psz != null && psz.Valid)
                    ? psz.Rotated
                    : FrameScanner.NeedsRotation(s.WidthMm, s.HeightMm, paper, cfg.RotateToBestFit);
            // ★ v4.0.8 实测基准：选纸/裁页面都用「实测外框 ÷ 有效比例」的目标尺寸，
            //   不再用识别出的预设标称尺寸（识别错名最多显示不好看，不影响出纸尺寸）。
            double needW = (psz != null && psz.Valid) ? psz.PaperWMm : (paper != null ? paper.WidthMm : 0);
            double needH = (psz != null && psz.Valid) ? psz.PaperHMm : (paper != null ? paper.HeightMm : 0);
            // 页面目标方向：竖框 → 短边为宽、长边为高（纵向页面）；横框 → 宽×高（横向页面）。
            double targetW = rotated ? needH : needW;
            double targetH = rotated ? needW : needH;

            MediaChoice choice = null;
            bool mediaRotated = false;
            if (paper != null && !preserveLayout)
            {
                // 用目标尺寸（含方向）选纸，容差取负值：否则「841 + 1.5」装不下 A1 自己会跳到 A0。
                // 留白由比例缩小实现（见下方 PrintSizing / ComputeScaleDenominatorWithMargin），纸张不放大。
                choice = PaperMatcher.MatchDetailed(device, targetW, targetH, false, -0.5);

                // ★ v3.3.6：横向图框首选无贴合介质时，允许把另一方向的介质旋转 90° 使用
                //   （旋转标志与 MediaRotated 合成 PlotRotation）。竖框不走这条：
                //   竖框要的是纵向页面，旋转介质反而又变成横向页面。
                if (!rotated && (choice == null || choice.Oversized || choice.DeviationMm > 2.0))
                {
                    MediaChoice alt = PaperMatcher.MatchDetailed(device, targetW, targetH, true, -0.5);
                    if (alt != null && !alt.Oversized && alt.DeviationMm <= 2.0)
                    {
                        choice = alt;
                        mediaRotated = alt.Media.RotatedCandidate;
                        Logger.Info(string.Format(
                            "选纸回退：{0}×{1}mm 首选无贴合介质，改用 {2}（{3}）",
                            targetW, targetH, choice.Media.CanonicalName,
                            mediaRotated ? "纵向介质旋转90°" : "直接匹配"));
                    }
                }
                Logger.Info(string.Format("选纸：目标 {0:0.##}×{1:0.##}mm{2} → {3}（偏差 {4:0.#}mm{5}）{6}",
                    targetW, targetH, rotated ? "（竖向页面）" : "",
                    choice == null ? "(无介质)" : choice.Media.CanonicalName,
                    choice == null ? -1 : choice.DeviationMm,
                    choice != null && choice.Oversized ? "，跳级" : "",
                    psz != null && psz.Valid && psz.FromMeasured ? "（实测基准）" : ""));
            }
            MediaInfo media = choice == null ? null : choice.Media;

            double num = 1, den = 1;
            ScaleMode mode = forceScale ?? cfg.ScaleMode;
            if (mode == ScaleMode.Custom)
            {
                num = cfg.CustomScaleNumerator > 0 ? cfg.CustomScaleNumerator : 1;
                den = cfg.CustomScaleDenominator > 0 ? cfg.CustomScaleDenominator : 1;
                if (forceScale.HasValue && forceDen > 0) den = forceDen;
            }
            else if (mode == ScaleMode.AutoFromFrame)
            {
                // ★ v4.0.8：优先用实测基准解析出的最终比例（含 2mm 留白缩小因子）；
                //   老数据/布局无法解析时退回原标称算法。
                if (psz != null && psz.Valid) den = psz.PrintDen;
                else den = PaperMatcher.ComputeScaleDenominatorWithMargin(s.WidthMm, s.HeightMm,
                          s.Config, rotated, cfg.WindowMarginMm);
                if (forceDen > 0) den = forceDen;
            }
            // ★ v4.0.2：行级手动锁定比例在自动识别模式下也生效。
            // 用户在清单里把自动识别的 1:30.0715 手改成 1:20 后会置 s.ManualScale=true，
            // 显示与导出都必须按 1:20，否则列表写 1:20* 实际却按自动比例打，就是误导。
            // 判定用 s.ManualScale（只认用户显式锁定），不是 Config.ScaleDenominator>0——
            // 后者在老清单里可能是第九轮遗留的脏数据；那种行没有 ManualScale 标记，
            // 自动模式下仍按自动比例重算，A0 改 A3 打局部的旧坑不会复现。
            // 其它模式（自定义等）沿用原行为：Config.ScaleDenominator>0 即生效。
            bool manualLocked = s.Config != null && s.Config.ScaleDenominator > 0
                && (mode != ScaleMode.AutoFromFrame || s.ManualScale);
            if (manualLocked)
            {
                // 手填的是标称比例，填 1:20 就按 1:20 打，与原有「自定义比例」模式口径
                // 完全一致（不叠加留白因子），既不影响老行为，也做到所见即所得。
                num = s.Config.ScaleNumerator > 0 ? s.Config.ScaleNumerator : 1;
                den = s.Config.ScaleDenominator;
                mode = ScaleMode.Custom;
            }
            if (preserveLayout) mode = ScaleMode.OneToOne;

            // 打印窗口在导出瞬间按当前视图重算 DCS：DCS 依赖当前视图，扫描时存的 DCS 在用户
            // 用「定位选中图纸」缩放查看、或预览改动视图后就过期了，拿旧值打印会打到空地方（白纸）。
            // WindowWcs 是模型坐标、与视图无关，是唯一可信的源；单张打印（PlotSingle）
            // 只给了 DCS 窗口且是刚框选的，仍用原值。
            // 注意：SheetItem 的 WindowWcs/WindowDcs 都是非空 Extents2d，不能调 .HasValue
            // （PlotRequest 里的 WindowDcs 才是可空的；这里用退化判断代替）。
            Extents2d? windowDcs = null;
            if (!preserveLayout && !s.IsGeneralLayout)
            {
                if (s.WindowWcs.MaxPoint.X > s.WindowWcs.MinPoint.X
                    && s.WindowWcs.MaxPoint.Y > s.WindowWcs.MinPoint.Y)
                    windowDcs = AcadUtil.WcsRectToDcs(s.WindowWcs);
                else if (s.WindowDcs.MaxPoint.X > s.WindowDcs.MinPoint.X
                    && s.WindowDcs.MaxPoint.Y > s.WindowDcs.MinPoint.Y)
                    windowDcs = s.WindowDcs;
            }

            return new PlotRequest
            {
                Device = device,
                MediaName = media == null ? "" : media.CanonicalName,
                // ★ P0-10：介质缺失必须判失败（否则退回设备默认纸，A4 打 A1 整图被裁还报成功）；
                //   偏差 >2mm / 跳级由调用方进 Warnings 并在结果窗提示。
                MediaMissing = (paper != null && !preserveLayout && media == null),
                MediaDeviationMm = choice == null ? 0 : choice.DeviationMm,
                MediaOversized = choice != null && choice.Oversized,
                MediaNote = choice == null ? "" : (choice.Note ?? ""),
                // ★ v4.0.6 / v4.0.8：目标纸张尺寸交给 Plotter，PDF 落盘后把更大的介质页面框
                //   居中裁到目标尺寸。v4.0.8 起目标是「实测外框 ÷ 有效比例」而非预设标称。
                //   保留布局（通用型）时沿用布局自己的纸张，这里必须是 0，不能裁。
                NominalPaperWMm = (paper == null || preserveLayout) ? 0 : targetW,
                NominalPaperHMm = (paper == null || preserveLayout) ? 0 : targetH,
                OutputStem = stem,
                LayoutId = s.LayoutId,
                WindowDcs = windowDcs,
                ScaleMode = mode,
                ScaleNumerator = num,
                ScaleDenominator = den,
                Centered = cfg.PlotCentered,
                StyleSheet = EffectiveStyleSheet(cfg),
                PlotWithPlotStyles = cfg.PlotWithPlotStyles,
                PlotWithLineweights = cfg.PlotWithLineweights,
                // ★ v4.0.12：竖框已直接选纵向介质（T 介质，页面本身纵向），内容不再旋转 90°；
                //   只有「横框借纵向介质旋转 90° 使用」（mediaRotated）时才需要 PlotRotation=90°。
                //   旧实现用 rotated ^ mediaRotated，竖框仍转 90°，把纵向页面又转成横向（真机反馈）。
                Rotated90 = mediaRotated,
                MediaRotated = mediaRotated,
                OriginX = cfg.PlotOffsetX,
                OriginY = cfg.PlotOffsetY,
                PlotToFile = toFile,
                PreserveLayoutSetup = preserveLayout,
                ShowProgress = false
            };
        }

        // ---------------------------------------------------------------- 核心流水线
        /// <summary>
        /// 批量导出入口（所有菜单入口最终都落到这里）。
        /// 本方法只做任务级安全保障，真正的流水线在 ExecuteCore：
        /// ① 每次任务一个独立 TaskId + 临时工作目录；② 任务期间 BACKGROUNDPLOT 等系统变量
        ///    改动在 finally 里恢复；③ 任务结束（成功/失败/取消）都清掉本次的临时目录。
        /// </summary>
        private static BatchResult Execute(List<SheetItem> sheets, bool toFile, bool preserveLayout,
                                           string deviceOverride, Action<int, int, string> progress,
                                           Func<bool> canceled, Point3d? tablePoint, bool confirmCleanup,
                                           BatchResult res, ScaleMode? forceScale = null, double forceDen = 0,
                                           List<SheetItem> fullScope = null, bool skipCatalogTable = false)
        {
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) return res;
            GlobalConfig cfg = GlobalConfig.Current;
            res.Sheets = sheets ?? new List<SheetItem>();

            // 任务 ID + 独立临时目录（本次任务单页 PDF 的唯一落点）
            res.TaskId = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-"
                + Guid.NewGuid().ToString("N").Substring(0, 8);
            res.TempDir = Path.Combine(Path.GetTempPath(), "MPlotTask_" + res.TaskId);
            try { Directory.CreateDirectory(res.TempDir); }
            catch (Exception ex)
            {
                res.Warnings.Add("任务临时目录创建失败，改用输出目录直出：" + ex.Message);
                res.TempDir = "";
            }

            int bgOld = AcadUtil.SaveBackgroundPlot();
            AcadUtil.DisableBackgroundPlot();
            try
            {
                return ExecuteCore(sheets, toFile, preserveLayout, deviceOverride, progress, canceled,
                                   tablePoint, confirmCleanup, res, forceScale, forceDen, fullScope, skipCatalogTable);
            }
            finally
            {
                // 系统变量恢复 + 临时目录清理：成功/失败/取消/异常都走这里
                AcadUtil.RestoreBackgroundPlot(bgOld);
                DeleteTaskTempDir(res.TempDir);
                Logger.Flush();   // ★ v4.0.17：刷出批打期间缓冲的日志，异常路径也不丢
            }
        }

        /// <summary>删除本次任务的临时工作目录（只删该目录内的东西，目录本身就是本次任务独占的）。</summary>
        private static void DeleteTaskTempDir(string tempDir)
        {
            if (string.IsNullOrEmpty(tempDir)) return;
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
            catch (Exception ex) { Logger.Warn("任务临时目录清理失败（不影响已出图）：" + ex.Message); }
        }

        private static BatchResult ExecuteCore(List<SheetItem> sheets, bool toFile, bool preserveLayout,
                                           string deviceOverride, Action<int, int, string> progress,
                                           Func<bool> canceled, Point3d? tablePoint, bool confirmCleanup,
                                           BatchResult res, ScaleMode? forceScale = null, double forceDen = 0,
                                           List<SheetItem> fullScope = null, bool skipCatalogTable = false)
        {
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) return res;
            GlobalConfig cfg = GlobalConfig.Current;
            res.Sheets = sheets ?? new List<SheetItem>();
            Logger.BeginBuffered();   // ★ v4.0.17：批打期间日志进内存缓冲，减少同步磁盘 IO

            string outDir = cfg.EffectiveOutputDir(doc.Name);
            if (toFile)
            {
                try { if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir); }
                catch (Exception ex) { res.Warnings.Add("输出目录创建失败：" + ex.Message); outDir = FrameLibrary.EnsureDir(); }
            }
            res.OutputDir = outDir;

            // ---- 导出前二次校验：UI 层已经查过一次，这里是真正出图前的最后一道关 ----
            // 只对「导出到文件」的任务做；打到纸张的任务不走文件检查。
            if (toFile)
            {
                PreflightResult chk = PreflightCheck(sheets, outDir, cfg);
                if (chk.HasErrors)
                {
                    foreach (PreflightIssue iss in chk.Issues)
                    {
                        if (iss.Severity != PreflightSeverity.Error) continue;
                        if (iss.RowIndex >= 0 && iss.RowIndex < sheets.Count)
                        {
                            SheetItem bad = sheets[iss.RowIndex];
                            bad.Status = SheetStatus.Failed;
                            bad.Plotted = false;
                            bad.Error = iss.Message;
                        }
                        res.Warnings.Add("导出前检查未通过：" + iss.ToString());
                    }
                    Recount(res, fullScope ?? sheets);
                    Logger.Warn("导出前检查未通过，任务未开始导出");
                    return res;
                }
                foreach (PreflightIssue iss in chk.Issues)
                    if (iss.Severity == PreflightSeverity.Warning)
                        res.Warnings.Add("导出前检查提醒：" + iss.ToString());
            }


            // ★ v4.0.12：导出前先把自带 PDF 介质表（K_PDF.pmp + K_PDF.pc3）部署好：
            //   标准 A4~A0 横竖 + A2/A1/A3 加长四档 + A0 加长八档，外加本批需要的自定义尺寸
            //   （自定义宽高按「宽+2、高+2」入表，同尺寸复用）。设备列表里有 K_PDF.pc3 时自动优先用它。
            if (toFile)
            {
                string kbErr;
                List<double> extraPairs = new List<double>();
                if (!preserveLayout)
                {
                    foreach (SheetItem s0 in sheets)
                    {
                        if (s0 == null || s0.Config == null || s0.Config.Paper == null) continue;
                        try
                        {
                            SheetPrintSize p0 = PrintSizing.Resolve(s0, cfg);
                            if (p0 == null || !p0.Valid) continue;
                            // 页面目标方向与 BuildRequest 一致：竖框→短边×长边（纵向），横框→长×短
                            extraPairs.Add(p0.Rotated ? p0.PaperHMm : p0.PaperWMm);
                            extraPairs.Add(p0.Rotated ? p0.PaperWMm : p0.PaperHMm);
                        }
                        catch { }
                    }
                }
                if (!AcadUtil.EnsureKbPdfDevice(extraPairs, out kbErr))
                    Logger.Warn("KB 介质表未部署（回退系统 PDF 设备）：" + kbErr);
            }

            string device = string.IsNullOrWhiteSpace(deviceOverride)
                ? (toFile ? AcadUtil.ResolvePdfDevice(cfg.PlotDevice) : cfg.DefaultPrinter)
                : deviceOverride;

            // ★ 2026-12-12 真机事故 P0：本机 AutoCAD 没装 DWG To PDF.pc3，设备退到
            //   「Microsoft Print to PDF」（只支持 A4），结果 4 张 A3/A1/A0 全部「介质缺失」。
            //   导出 PDF 前先把 AutoCAD 自带的 DWG To PDF.pc3 补齐，并确保选中的不是系统打印机。
            if (toFile && AcadUtil.IsSystemPrinterDevice(device))
            {
                string fixErr;
                bool fixedOk = AcadUtil.EnsureDwgToPdfDevice(out fixErr);
                PaperMatcher.InvalidateCache();
                if (fixedOk)
                {
                    string better = AcadUtil.ResolvePdfDevice(cfg.PlotDevice);
                    if (!string.IsNullOrEmpty(better) && !AcadUtil.IsSystemPrinterDevice(better))
                    {
                        res.Warnings.Add("原设备「" + device + "」只支持有限纸张，已自动改用「" + better + "」导出 PDF。");
                        Logger.Info("设备自动修正：" + device + " → " + better);
                        device = better;
                    }
                }
                else
                {
                    res.Warnings.Add("导出 PDF 需要 AutoCAD 自带的 DWG To PDF 打印机，本机当前没有：" + fixErr);
                    Logger.Warn("DWG To PDF 不可用：" + fixErr);
                }
            }
            if (toFile) PaperMatcher.InvalidateCache();
            Logger.Info("开始批打：共 " + sheets.Count + " 张 / 设备 " + device + " / 输出 " + outDir);

            int total = sheets.Count;
            List<string> producedForOpen = new List<string>(); // v4.0.14：整批结束后才打开，避免逐张启动阅读器拖慢批打
            bool reportedMediaHint = false;   // 介质缺失的汇总提示只说一次
            bool reportedOversizeHint = false; // 介质跳级的汇总提示只说一次

            // ★ 第三批：整批「打印前预览闸门」已彻底删除（审计 P1 死开关）。
            //   旧实现留着一个用户改不了（设置窗没有勾选框）、UI 也永不注册的 PreviewHook，
            //   40 多行代码永远走不到——正是审计说的「死开关/无效组合」。
            //   现在预览只走清单行「预览」按钮（直接出 PDF，预览所见 = 导出所得）。

            for (int i = 0; i < total; i++)
            {
                if (canceled != null && canceled()) { res.Canceled = true; break; }
                SheetItem s = sheets[i];
                if (s.Status == SheetStatus.Skipped)
                {
                    res.Skipped++;
                    Logger.Verbose("跳过 " + (s.DrawNo ?? s.FileStem) + "：" + (s.Error ?? ""));
                    continue;
                }
                string label = string.IsNullOrEmpty(s.DrawNo) ? (s.FileStem ?? ("第" + (i + 1) + "张")) : s.DrawNo;
                if (progress != null) progress(i + 1, total,
                    (toFile ? "正在导出 PDF " : "正在打印 ") + (i + 1) + "/" + total + "：" + label);

                s.Status = SheetStatus.Exporting;
                try
                {
                    PlotRequest req = BuildRequest(s, i, cfg, device, toFile, preserveLayout,
                                                   outDir, forceScale, forceDen);
                    req.ShowProgress = total == 1;
                    // ★ v4.0.8：只要给了目标纸张尺寸且居中打印，PC3 缺加长介质（跳级到更大的纸）
                    //   也能靠落盘后的 PDF 页面框裁剪得到精确目标幅面——从"缺纸就失败"改为"裁回目标"。
                    bool willCrop = toFile && req.NominalPaperWMm > 0 && req.NominalPaperHMm > 0
                                    && req.Centered && !req.PreserveLayoutSetup;

                    // ★ P0-10：介质缺失判该张失败——绝不让 Plotter 退回设备默认纸
                    //   （A4 打 A1 比例整图被裁还报成功）。
                    if (req.MediaMissing)
                    {
                        s.Plotted = false;
                        s.PdfPath = "";
                        s.TempPdfPath = "";
                        s.Status = SheetStatus.Failed;
                        res.Failed++;
                        // ★ 真机反馈：4 张全失败时弹了 4 条一模一样的提示，用户根本看不出该改哪里。
                        //   现在错误写进每一行（方便逐行看），汇总提示只说一次，并给出可执行的下一步。
                        if (AcadUtil.IsSystemPrinterDevice(device))
                        {
                            s.Error = "设备「" + device + "」不支持这张图的纸张尺寸（系统打印机只有 A4/Letter）";
                            if (!reportedMediaHint)
                            {
                                reportedMediaHint = true;
                                res.Warnings.Add("当前打印设备「" + device + "」是 Windows 系统打印机，只支持 A4/Letter，"
                                               + "打不了 A3/A1/A0。请在「打印设置 → 打印设备」里改选「DWG To PDF.pc3」后重试。");
                            }
                        }
                        else
                        {
                            s.Error = "设备「" + device + "」里没有这张图需要的纸张尺寸（" + label + "）";
                            if (!reportedMediaHint)
                            {
                                reportedMediaHint = true;
                                res.Warnings.Add("打印设备「" + device + "」缺少所需图纸尺寸。请在 CAD 里 PLOTTERMANAGER 给该 PC3 添加对应尺寸，"
                                               + "或改用「DWG To PDF.pc3」（自带 A0~A4 与自定义尺寸）后重试。");
                            }
                        }
                        Logger.Warn("FAIL " + label + "：介质缺失（设备 " + device + "）");
                        continue;
                    }
                    // ★ 第十三轮（检查报告 P1-2）：跳级不再「只警告、照打」。
                    //   跳级 = 设备里根本没有能装下这张图的纸，Plotter 会拿更大的纸画一个更小的图框，
                    //   出来的 PDF 幅面是错的（真机：A0 打成 B0，白边 225mm）。这种错图不能算成功。
                    //   现在与「介质缺失」同等判该张失败，只发一条可执行的汇总提示，不再逐张弹。
                    if (req.MediaOversized && !willCrop)
                    {
                        s.Plotted = false;
                        s.PdfPath = "";
                        s.TempPdfPath = "";
                        s.Status = SheetStatus.Failed;
                        res.Failed++;
                        s.Error = "设备「" + device + "」里没有能装下这张图（"
                                + s.WidthMm.ToString("0") + "×" + s.HeightMm.ToString("0")
                                + "mm）的纸张；继续打会输出错误幅面，本次不出这张";
                        if (!reportedOversizeHint)
                        {
                            reportedOversizeHint = true;
                            res.Warnings.Add("有图纸的尺寸比设备「" + device + "」里最大的纸还大（或缺少对应尺寸）。"
                                           + "为防止打出缩小/错幅的 PDF，这些图已判失败。"
                                           + "请在 CAD 里 PLOTTERMANAGER 给该 PC3 补上对应图纸尺寸后重试。");
                        }
                        Logger.Warn("FAIL " + label + "：介质跳级（偏差 "
                            + req.MediaDeviationMm.ToString("0.#") + "mm），已拒绝输出错幅");
                        continue;
                    }
                    if (req.MediaOversized && willCrop)
                    {
                        // 跳级到更大介质：内容仍按目标比例居中，落盘后再把页面框裁到目标尺寸
                        Logger.Info(label + "：PC3 缺少贴合介质，用更大介质打印后裁回 "
                            + req.NominalPaperWMm.ToString("0.##") + "×" + req.NominalPaperHMm.ToString("0.##") + "mm");
                    }
                    // 偏差 >2mm 但不是跳级：有目标尺寸可裁时由裁剪 + 产后再校验兜底，不再误报
                    if (req.MediaDeviationMm > 2.0 && !willCrop)
                    {
                        string msg = "第 " + (i + 1) + " 张 · " + label + "：实际纸张与标称偏差 "
                                   + req.MediaDeviationMm.ToString("0.#") + "mm，请核对 PDF 幅面与留白";
                        res.Warnings.Add(msg);
                        Logger.Warn(msg);
                    }

                    // 单张先落任务临时目录，校验通过后再移到最终文件名：
                    // 失败/取消都不会在输出目录里留下半成品，单张失败也不污染其他已成功的 PDF。
                    string finalStem = req.OutputStem;
                    string tempStem = "";
                    bool useTemp = toFile && !string.IsNullOrEmpty(res.TempDir);
                    if (useTemp)
                    {
                        tempStem = Path.Combine(res.TempDir, Path.GetFileName(finalStem));
                        req.OutputStem = tempStem;
                        s.TempPdfPath = tempStem + ".pdf";
                    }

                    int copies = toFile ? 1 : Math.Max(1, cfg.PaperCopies);
                    string produced = "", err = "";
                    bool ok = false;
                    for (int c = 0; c < copies; c++)
                    {
                        ok = Plotter.Plot(req, out produced, out err);
                        if (!ok) break;
                    }

                    if (ok && toFile)
                    {
                        // PDF 尚未完全写入时不能提前判定成功：校验文件头/尾部/大小/独占打开
                        string verr;
                        string sizerr = "";
                        if (!Plotter.ValidatePdf(produced, out verr))
                        {
                            ok = false;
                            err = verr;
                            Logger.Warn("PDF 校验失败 " + label + "：" + verr);
                        }
                        else if (willCrop && !Plotter.ValidatePdfSize(produced,
                                     req.NominalPaperWMm, req.NominalPaperHMm, out sizerr))
                        {
                            // ★ v4.0.8：产物 MediaBox 必须与目标纸张一致（±2mm）；否则不能报成功
                            ok = false;
                            err = sizerr;
                            Logger.Warn("PDF 幅面校验失败 " + label + "：" + sizerr);
                        }
                        else
                        {
                            string finalPdf = finalStem + ".pdf";
                            try
                            {
                                // 临时目录出图时才需要归位；临时目录不可用时的直出模式 produced 已是最终路径
                                if (!string.Equals(produced, finalPdf, StringComparison.OrdinalIgnoreCase))
                                {
                                    // ★ P0-12：原子替换，成功前绝不删旧文件。
                                    //   旧实现先 File.Delete(finalPdf) 再 Move——跨盘/杀毒锁定/权限变化时
                                    //   新旧同时丢，用户上一次的成果也没了。
                                    if (File.Exists(finalPdf))
                                    {
                                        try
                                        {
                                            File.Replace(produced, finalPdf, finalPdf + ".bak", true);
                                        }
                                        catch (Exception rex)
                                        {
                                            // ★ 第二轮审核 P1-4：fallback 也必须「备份成功才删旧」。
                                            //   旧代码 try{Copy}.catch{} 吞掉备份失败，接着 Delete 旧文件——
                                            //   备份没做成 + 旧文件被删 = 用户成果永久丢失。
                                            Logger.Verbose("File.Replace 失败，改用备份 + Move：" + rex.Message);
                                            string bakPath = finalPdf + ".bak";
                                            try
                                            {
                                                File.Copy(finalPdf, bakPath, true);
                                                // 备份落盘后确认非空，空备份等于没备份，绝不往下走。
                                                FileInfo bfi = new FileInfo(bakPath);
                                                if (!bfi.Exists || bfi.Length <= 0)
                                                    throw new IOException("备份文件为空，放弃替换以保护旧文件");
                                            }
                                            catch (Exception bex)
                                            {
                                                throw new IOException("覆盖前备份失败，旧 PDF 保持原样：" + bex.Message);
                                            }
                                            File.Delete(finalPdf);
                                            File.Move(produced, finalPdf);
                                        }
                                    }
                                    else File.Move(produced, finalPdf);
                                    produced = finalPdf;
                                }
                                s.TempPdfPath = "";
                            }
                            catch (Exception ex)
                            {
                                ok = false;
                                err = "移到最终文件名失败：" + ex.Message;
                                Logger.Warn("PDF 归位失败 " + label + "：" + ex.Message);
                            }
                        }
                    }

                    s.PdfPath = ok ? produced : "";
                    s.Plotted = ok;
                    s.Error = ok ? "" : err;
                    s.Status = ok ? SheetStatus.Success : SheetStatus.Failed;
                    if (ok)
                    {
                        res.Success++;
                        Logger.Verbose("OK " + label + " → " + produced);
                        // ★ v4.0.15：「每张打开 PDF」入口已取消；这里只记录产物，供可选的「整批结束打开一次」使用。
                        if (toFile) producedForOpen.Add(produced);
                    }
                    else
                    {
                        res.Failed++;
                        Logger.Warn("FAIL " + label + "：" + err);
                        // 失败的临时文件就地删掉，不留半成品，也不进输出目录
                        try { if (useTemp && File.Exists(tempStem + ".pdf")) File.Delete(tempStem + ".pdf"); } catch { }
                        try { if (useTemp && File.Exists(tempStem + ".PDF")) File.Delete(tempStem + ".PDF"); } catch { }
                        s.TempPdfPath = "";
                    }
                }
                catch (Exception ex)
                {
                    s.Plotted = false; s.Error = ex.Message;
                    s.Status = SheetStatus.Failed;
                    s.PdfPath = "";
                    s.TempPdfPath = "";
                    res.Failed++;
                    Logger.Error("导出异常 " + label, ex);
                }
            }

            if (res.Canceled) Logger.Warn("用户取消了批打，已完成 " + res.Success + " 张");

            // 按最终状态重算一次计数（重试时全量范围也要对得上）
            Recount(res, fullScope ?? sheets);

            // ---- PDF 合并 ----
            if (toFile && cfg.MergePdf && res.Success > 0)
            {
                if (canceled != null && canceled()) { res.Canceled = true; }
                else TryMerge(res, fullScope ?? sheets, outDir, cfg, progress, confirmCleanup);
            }

            // ---- 图纸目录（重试时用全量范围出目录，只是不再往 DWG 里插第二张目录）----
            List<SheetItem> scope = fullScope ?? sheets;
            // ★ v4.0.23：用户取消后不再生成图纸目录、不再自动打开 PDF（旧版取消后照写目录、照弹阅读器）。
            if (res.Success > 0 && !res.Canceled)
            {
                bool doCsv = cfg.CatalogCsv;
                bool doDraw = cfg.CatalogTable && !skipCatalogTable;
                if (doCsv || doDraw)
                {
                    // 重复图号/空图号：批打结果不弹窗打断，但必须明示（结果窗/结果 txt 的提示里带出），仍照常生成
                    int dupGroups, emptyCount;
                    string issues = CatalogLayout.PrecheckIssues(scope.Where(s => s.Plotted).ToList(), out dupGroups, out emptyCount);
                    if (issues.Length > 0)
                        res.Warnings.Add("目录提示（仍已生成）：" + issues.Replace("\r\n", " "));
                }
                if (cfg.CatalogCsv)
                {
                    string csv = Path.Combine(outDir, string.IsNullOrWhiteSpace(cfg.CatalogCsvName) ? "图纸目录.csv" : cfg.CatalogCsvName);
                    if (Catalog.WriteCsv(scope.Where(s => s.Plotted).ToList(), csv, cfg)) res.CsvPath = csv;
                    else res.Warnings.Add("图纸目录 CSV 写入失败，详见日志");
                }
                if (cfg.CatalogTable && !skipCatalogTable)
                {
                    Point3d pt = tablePoint ?? Point3d.Origin;
                    string terr;
                    if (Catalog.DrawCatalog(scope.Where(s => s.Plotted).ToList(), pt, cfg, out terr))
                        res.TableNote = "已在 DWG 内生成图面目录（普通直线 + 文字，非 Table）";
                    else
                        res.Warnings.Add("图面目录（直线+文字）生成失败：" + terr);
                }
            }

            // ★ v4.0.14：整批结束后只启动一次阅读器。优先打开合并 PDF；没合并成功时打开第一张成功的单页。
            // ★ v4.0.23：用户取消整批时不自动打开 PDF。
            if (toFile && cfg.OpenPdfMode == OpenPdfMode.AfterBatch && !res.Canceled)
                OpenPdfAfterBatchQuiet(res, producedForOpen);

            // ---- 结果汇总文件（便于交付/复核）----
            if (toFile)
            {
                try
                {
                    string sum = Path.Combine(outDir, "批打结果.txt");
                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("K-批量打印  批打结果");
                    sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    sb.AppendLine("任务: " + res.TaskId);
                    sb.AppendLine("图纸: " + Path.GetFileName(doc.Name));
                    sb.AppendLine("输出: " + outDir);
                    sb.AppendLine("总数: " + scope.Count + "  成功: " + res.Success + "  失败: " + res.Failed
                        + "  跳过: " + res.Skipped + "  取消: " + (res.Canceled ? "是" : "否"));
                    sb.AppendLine("合并: " + (string.IsNullOrEmpty(res.MergedPath) ? "未生成" : Path.GetFileName(res.MergedPath))
                        + (res.MergeFailed ? "（合并失败：" + res.MergeError + "）" : ""));
                    sb.AppendLine("目录: " + (string.IsNullOrEmpty(res.CsvPath) ? "未生成" : Path.GetFileName(res.CsvPath)));
                    sb.AppendLine("日志文件: " + Logger.SessionFile);
                    sb.AppendLine();
                    foreach (string w in res.Warnings) sb.AppendLine("[提示] " + w);
                    foreach (SheetItem s in scope)
                        sb.AppendLine("[" + SheetStatusNames.Text(s.Status) + "]" + s.Index.ToString("00") + "  "
                            + (s.FileStem ?? "") + ".pdf  " + (s.DrawNo ?? "") + "  " + (s.Title ?? "")
                            + (s.Status == SheetStatus.Failed || s.Status == SheetStatus.Skipped ? "  → " + (s.Error ?? "") : ""));
                    File.WriteAllText(sum, sb.ToString(), new UTF8Encoding(true));
                    res.SummaryFile = sum;
                }
                catch (Exception ex) { Logger.Verbose("结果汇总写入失败：" + ex.Message); }
            }

            Logger.Info(string.Format("批打结束：成功 {0} / 失败 {1} / 跳过 {2} / 取消 {3}",
                res.Success, res.Failed, res.Skipped, res.Canceled));
            return res;
        }

        /// <summary>★ v4.0.15：整批完成后可选打开一次 PDF，优先打开合集；「每张打开」已取消。</summary>
        private static void OpenPdfAfterBatchQuiet(BatchResult res, List<string> produced)
        {
            try
            {
                string target = "";
                if (res != null && !string.IsNullOrEmpty(res.MergedPath) && File.Exists(res.MergedPath))
                    target = res.MergedPath;
                else if (produced != null)
                {
                    for (int i = 0; i < produced.Count; i++)
                    {
                        if (!string.IsNullOrEmpty(produced[i]) && File.Exists(produced[i]))
                        { target = produced[i]; break; }
                    }
                }
                if (target.Length == 0) return;
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo();
                psi.FileName = target;
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
                Logger.Info("批打完成后已打开 PDF：" + target);
            }
            catch (Exception ex) { Logger.Verbose("批打完成后打开 PDF 失败（忽略）：" + ex.Message); }
        }

        /// <summary>按图纸最终状态重算成功/失败/跳过计数（重试时全量范围也要对得上）。</summary>
        private static void Recount(BatchResult res, List<SheetItem> scope)
        {
            int ok = 0, fail = 0, skip = 0;
            if (scope != null)
            {
                foreach (SheetItem s in scope)
                {
                    if (s.Status == SheetStatus.Success) ok++;
                    else if (s.Status == SheetStatus.Failed) fail++;
                    else if (s.Status == SheetStatus.Skipped) skip++;
                }
            }
            res.Success = ok; res.Failed = fail; res.Skipped = skip;
        }

        /// <summary>
        /// PDF 合并（内置 → GS 兜底，见 PdfMerger）。合并失败时单页 PDF 全部保留，
        /// 只记 MergeFailed / MergeError，不丢文件、不静默。合并成功且用户明确选了清理时，
        /// 只删本次输出目录内的单页文件（归属校验在 CleanupSingles 里）。
        /// </summary>
        private static bool TryMerge(BatchResult res, List<SheetItem> scope, string outDir, GlobalConfig cfg,
                                     Action<int, int, string> progress, bool confirmCleanup)
        {
            if (progress != null) progress(scope == null ? 0 : scope.Count, scope == null ? 0 : scope.Count, "正在合并 PDF 合集…");

            // ★ P0-11：合集名保存 + 使用双重归一化。旧实现直接拿配置里的字符串拼路径，
            //   填 ..\..\x.pdf 或绝对路径就能把合集写到输出目录外，还能覆盖单页 PDF。
            string mergedName = Naming.NormalizeMergedFileName(cfg.MergedFileName);
            string merged = Path.Combine(outDir, mergedName);
            // 最终路径必须在输出目录内（防越界）
            if (!IsInsideDir(merged, outDir))
            {
                res.MergeFailed = true;
                res.MergeError = "合集文件名越出输出目录，已拒绝：" + mergedName;
                res.MergedPath = "";
                res.Warnings.Add("PDF 合并已取消：合集文件名「" + mergedName + "」会写到输出目录之外，请改成普通文件名。");
                Logger.Warn(res.MergeError);
                return false;
            }

            List<SheetItem> expect = (scope ?? new List<SheetItem>())
                .Where(s => s.Plotted && !string.IsNullOrEmpty(s.PdfPath)).ToList();

            // ★ P0-11：合并前校验「应合并张数 = 实际存在且非空的单页数」。
            //   旧实现不核对，PdfMerger 静默过滤缺失/空文件——只剩一张也复制成「合集」报成功，
            //   清理单页后重试再合并，合集可能只有几页而目录仍列全量。
            List<string> missing = new List<string>();
            List<string> files = new List<string>();
            foreach (SheetItem s in expect)
            {
                string p = s.PdfPath;
                bool ok = false;
                try { ok = File.Exists(p) && new FileInfo(p).Length > 0; } catch { }
                if (ok) files.Add(p);
                else missing.Add("第 " + s.Index.ToString("00") + " 张 · " + (s.DrawNo ?? s.FileStem ?? "") + "（" + Path.GetFileName(p ?? "") + "）");
            }
            if (missing.Count > 0)
            {
                res.MergeFailed = true;
                res.MergeError = "有 " + missing.Count + " 张单页 PDF 缺失或为空，合集已取消（绝不生成缺页合集）";
                res.MergedPath = "";
                res.Warnings.Add("PDF 合并已取消：应合并 " + expect.Count + " 张，实际可用 " + files.Count + " 张。缺失："
                    + string.Join("；", missing.Take(8).ToArray())
                    + (missing.Count > 8 ? " …等共 " + missing.Count + " 张" : ""));
                Logger.Warn(res.MergeError + "：" + string.Join("；", missing.ToArray()));
                return false;
            }
            if (files.Count == 0)
            {
                res.MergeFailed = true;
                res.MergeError = "没有可合并的单页 PDF";
                res.MergedPath = "";
                res.Warnings.Add("PDF 合并已取消：没有可合并的单页 PDF。");
                return false;
            }

            // ★ P0-11：合集名与单页/CSV/既有文件碰撞必须明示，且不允许静默覆盖单页。
            string collided = FindMergeCollision(merged, files, outDir, cfg);
            if (!string.IsNullOrEmpty(collided))
            {
                if (cfg.OverwriteExisting)
                {
                    res.Warnings.Add("合集文件「" + Path.GetFileName(merged) + "」与" + collided
                        + "同名；当前是「允许覆盖」模式，将覆盖它。");
                }
                else
                {
                    // 静默改名 (2) 必须明示实际文件名
                    string alt = AcadUtil.UniquePath(merged);
                    res.Warnings.Add("合集文件「" + Path.GetFileName(merged) + "」与" + collided
                        + "同名，已改名为「" + Path.GetFileName(alt) + "」。");
                    merged = alt;
                }
            }
            else if (!cfg.OverwriteExisting)
            {
                string alt = AcadUtil.UniquePath(merged);
                if (!string.Equals(alt, merged, StringComparison.OrdinalIgnoreCase))
                {
                    res.Warnings.Add("输出目录里已存在「" + Path.GetFileName(merged)
                        + "」，合集已改名为「" + Path.GetFileName(alt) + "」。");
                    merged = alt;
                }
            }

            string merr, channel;
            if (PdfMerger.Merge(files, merged, cfg, out merr, out channel))
            {
                res.MergedPath = merged;
                res.MergeFailed = false;
                res.MergeError = "";
                Logger.Info("合并完成（" + channel + "）：" + merged + "，共 " + files.Count + " 页");
                if (!cfg.KeepSinglePdfsAfterMerge && confirmCleanup)
                {
                    int n = PdfMerger.CleanupSingles(files, merged, outDir);
                    res.Warnings.Add("已清理 " + n + " 个单页 PDF（目录里的 PDF 文件名仅作索引）");
                }
                return true;
            }
            res.MergeFailed = true;
            res.MergeError = merr;
            res.MergedPath = "";
            res.Warnings.Add("PDF 合并失败，单页 PDF 已全部保留：" + merr);
            Logger.Warn("PDF 合并失败（单页文件已保留）：" + merr);
            return false;
        }

        /// <summary>路径是否落在指定目录内（防 ..\ 越界与绝对路径逃逸，P0-11）。</summary>
        private static bool IsInsideDir(string fullPath, string dir)
        {
            try
            {
                string a = Path.GetFullPath(fullPath).TrimEnd('\\');
                string b = Path.GetFullPath(dir).TrimEnd('\\');
                return a.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// 合集名是否与本次单页 / 图纸目录 CSV / 结果汇总同名（P0-11 碰撞矩阵）。
        /// 返回碰撞说明；无碰撞返回空串。
        /// </summary>
        private static string FindMergeCollision(string merged, List<string> singles, string outDir, GlobalConfig cfg)
        {
            string mName = Path.GetFileName(merged);
            foreach (string f in singles)
            {
                try
                {
                    if (string.Equals(Path.GetFileName(f), mName, StringComparison.OrdinalIgnoreCase))
                        return "本次单页 PDF";
                }
                catch { }
            }
            try
            {
                if (cfg.CatalogCsv)
                {
                    string csvName = string.IsNullOrWhiteSpace(cfg.CatalogCsvName) ? "图纸目录.csv" : cfg.CatalogCsvName;
                    if (string.Equals(Path.GetFileName(csvName), mName, StringComparison.OrdinalIgnoreCase))
                        return "图纸目录 CSV";
                }
            }
            catch { }
            if (string.Equals(mName, "批打结果.txt", StringComparison.OrdinalIgnoreCase)) return "批打结果汇总";
            try { if (File.Exists(merged)) return "输出目录里已存在的同名文件"; } catch { }
            return "";
        }

        /// <summary>
        /// 只重试失败项：只对上次结果里状态为「失败」的图纸重新导出，成功的 PDF 一律不动。
        /// 复用同一个 SheetItem 对象（打印范围、图号/图名、文件名、纸张、比例、方向、CTB 全保留），
        /// 不新建任务、不丢用户在清单里改过的参数。重试前先检查目标 PDF：
        /// 若目标文件就是本张图上次失败留下的输出，先删掉再重出（归属明确，不会误覆盖他人文件）；
        /// 其他情况沿用预检 + 唯一命名规则。合并失败时不重出单页，只重跑合并的走 RetryMergeOnly。
        /// </summary>
        public static BatchResult RetrySheets(BatchResult previous, Action<int, int, string> progress, Func<bool> canceled)
        {
            BatchResult res = new BatchResult();
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { res.Warnings.Add("没有打开的图纸"); return res; }
            if (previous == null || previous.Sheets == null)
            { res.Warnings.Add("没有可重试的任务结果"); return res; }
            List<SheetItem> failed = previous.Sheets.Where(s => s.Status == SheetStatus.Failed).ToList();
            if (failed.Count == 0) { res.Warnings.Add("没有失败的图纸可重试"); res.Sheets = previous.Sheets; return previous; }

            GlobalConfig cfg = GlobalConfig.Current;
            string outDir = previous.OutputDir;
            if (string.IsNullOrEmpty(outDir)) outDir = cfg.EffectiveOutputDir(doc.Name);

            foreach (SheetItem s in failed)
            {
                // 重试前再查目标 PDF：只删「本张图上次失败的输出」，其他文件一律不动
                string target = Path.Combine(outDir, (s.FileStem ?? "").Trim() + ".pdf");
                if (!string.IsNullOrEmpty(s.PdfPath)
                    && string.Equals(s.PdfPath, target, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(target))
                {
                    try { File.Delete(target); Logger.Verbose("重试前清理上次失败输出：" + target); } catch { }
                }
                s.Status = SheetStatus.Pending;
                s.Error = "";
                s.Plotted = false;
                s.PdfPath = "";
                s.TempPdfPath = "";
                s.AllowOverwrite = true;   // 同名重出是本次重试的本意，不是误覆盖
            }
            res.OutputDir = outDir;
            BatchResult r = Execute(failed, true, false, "", progress, canceled, null, true, res, null, 0,
                           previous.Sheets, true);
            r.Sheets = previous.Sheets;   // 结果窗看到的是整批任务，不只是重试的几张
            Recount(r, previous.Sheets);
            return r;
        }

        /// <summary>
        /// 只重跑合并：单页 PDF 全部成功、只有合集失败时用。不重新导出任何单页 PDF，
        /// 直接用上次结果里已成功的单页文件再合一次。
        /// </summary>
        public static BatchResult RetryMergeOnly(BatchResult previous, Action<int, int, string> progress, Func<bool> canceled)
        {
            if (previous == null) return previous;
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { previous.Warnings.Add("没有打开的图纸"); return previous; }
            GlobalConfig cfg = GlobalConfig.Current;
            string outDir = previous.OutputDir;
            if (string.IsNullOrEmpty(outDir)) outDir = cfg.EffectiveOutputDir(doc.Name);
            if (canceled != null && canceled()) { previous.Canceled = true; return previous; }
            if (progress != null) progress(0, 1, "正在重新合并 PDF 合集…");
            TryMerge(previous, previous.Sheets, outDir, cfg, progress, true);
            return previous;
        }

        /// <summary>颜色快捷预设优先于手工 CTB；Custom 时完全尊重下拉选择。</summary>
        private static string EffectiveStyleSheet(GlobalConfig cfg)
        {
            switch (cfg.ColorMode)
            {
                case ColorMode.Color: return "";
                case ColorMode.Monochrome: return "monochrome.ctb";
                case ColorMode.Grayscale: return "Grayscale.ctb";
                default: return cfg.StyleSheet;
            }
        }

        /// <summary>不覆盖同名文件；按 stem 加 (2)(3)… 不用 GetFileNameWithoutExtension，避免图号里的点被截掉。</summary>
        private static string UniqueStem(string stem)
        {
            return UniqueStem(stem, GlobalConfig.Current.OverwriteExisting);
        }

        /// <summary>同上，但允许某张图纸单独覆盖（用户在检查里明确选了「覆盖」时）。</summary>
        private static string UniqueStem(string stem, bool allowOverwrite)
        {
            if (allowOverwrite) return stem;
            string cand = stem;
            for (int i = 2; i < 10000; i++)
            {
                if (!File.Exists(cand + ".pdf") && !File.Exists(cand + ".PDF")) return cand;
                cand = stem + "(" + i + ")";
            }
            return stem + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
        }

        /// <summary>给「目标文件已存在 → 另存为」用的唯一文件名：返回不带扩展名、与输出目录现有文件不冲突的主干。</summary>
        public static string UniqueStemFor(string outDir, string stem)
        {
            string full = UniqueStem(Path.Combine(outDir, stem));
            return Path.GetFileNameWithoutExtension(full);
        }
    }
}
