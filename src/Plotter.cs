using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.PlottingServices;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    public sealed class PlotRequest
    {
        public string Device { get; set; }
        public string MediaName { get; set; }
        /// <summary>输出文件「不含扩展名」的主干路径；DWG To PDF.pc3 会自动补 .pdf。</summary>
        public string OutputStem { get; set; }
        public ObjectId LayoutId { get; set; }
        /// <summary>DCS 坐标的打印窗口。null = 按布局打印（通用型）。</summary>
        public Extents2d? WindowDcs { get; set; }
        public ScaleMode ScaleMode { get; set; }
        public double ScaleNumerator { get; set; }
        public double ScaleDenominator { get; set; }
        public bool Centered { get; set; }
        public string StyleSheet { get; set; }
        public bool PlotWithPlotStyles { get; set; }
        public bool PlotWithLineweights { get; set; }
        /// <summary>线宽随打印比例缩放（PlotSettings.ScaleLineweights，AutoCAD 2014 实测可写）。</summary>
        public bool ScaleLineweights { get; set; }
        public bool Rotated90 { get; set; }
        /// <summary>
        /// ★ v3.3.6：选中的介质是「纵向介质旋转 90° 后才贴合标称需求」的（例：驱动只登记
        /// ISO_A0_(841.00_x_1189.00_MM)，横向 A0 需求装不下 → 旧版跳级到 B0，白边 225mm）。
        /// 与 Rotated90（图框纵横比决定的旋转）按 XOR 合成最终 PlotRotation：
        /// 图框旋转与介质旋转都发生 = 0°；只发生一个 = 90°；都不发生 = 0°。
        /// </summary>
        public bool MediaRotated { get; set; }
        /// <summary>
        /// ★ P0-10：PC3 里找不到任何可用介质（media == null）。旧实现此时把介质名留空，
        /// Plotter 会退回设备默认纸——A4 打 A1 比例整图被裁还报成功。现在由 BatchEngine 判该张失败。
        /// </summary>
        public bool MediaMissing { get; set; }
        /// <summary>选中介质与标称纸张的最大单边偏差（mm）；>2mm 由 BatchEngine 进 Warnings。</summary>
        public double MediaDeviationMm { get; set; }
        /// <summary>选纸是否跳级（PC3 里没有能装下标称尺寸的介质，退到了更大的纸）。</summary>
        public bool MediaOversized { get; set; }
        /// <summary>选纸说明（跳级原因等），供结果窗提示。</summary>
        public string MediaNote { get; set; }
        /// <summary>
        /// ★ v4.0.6：图框标称纸张尺寸（mm）。PC3 没有加长幅面时会跳级到更大的纸
        /// （A2+1/4 699×420 → B2 707×500），PDF 页面因此多出白边。
        /// PDF 落盘后按这两个值把页面框居中裁回标称幅面；0 = 不裁剪。
        /// </summary>
        public double NominalPaperWMm { get; set; }
        public double NominalPaperHMm { get; set; }
        public double OriginX { get; set; }
        public double OriginY { get; set; }
        public bool PlotToFile { get; set; }
        public bool ShowProgress { get; set; }
        /// <summary>通用型 / 批打纸张(旧版)：完全沿用布局自己的页面设置，只换输出设备。</summary>
        public bool PreserveLayoutSetup { get; set; }

        public PlotRequest()
        {
            PlotToFile = true;
            Centered = true;
            ScaleMode = ScaleMode.AutoFromFrame;
            ScaleNumerator = 1;
            ScaleDenominator = 1;
        }
    }

    /// <summary>
    /// PlotEngine 封装。所有「版本差异较大的可选设置」通过反射调用 validator，
    /// 这样换 AutoCAD / 天正版本不会因为某个方法签名变了直接编译失败。
    /// 核心链路（SetPlotWindowArea → SetPlotType → configuration → engine）按官方示例强类型调用。
    /// </summary>
    public static class Plotter
    {
        /// <summary>v4.0.14：一张 PDF 只整文件扫描一次；页数、MediaBox、头尾标记共用结果。
        /// 真机「打 PDF 很卡」的主要代码侧原因：校验幅面、页数、裁剪判断各读一遍整份 PDF，
        /// A0 矢量图动辄几十 MB，逐张重复解析会明显拖慢整批。</summary>
        private sealed class PdfScanInfo
        {
            public bool HasHeader;
            public bool HasEof;
            public int PageCount;
            public double[] MediaBox;
        }
        private static readonly Dictionary<string, PdfScanInfo> _pdfScanCache =
            new Dictionary<string, PdfScanInfo>(StringComparer.OrdinalIgnoreCase);

        private static PdfScanInfo ScanPdfFile(string path)
        {
            string key = "";
            try
            {
                FileInfo fi = new FileInfo(path);
                key = fi.FullName + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
                PdfScanInfo cached;
                if (_pdfScanCache.TryGetValue(key, out cached)) return cached;
            }
            catch { key = path; }
            PdfScanInfo info = new PdfScanInfo();
            try
            {
                Encoding latin1 = Encoding.GetEncoding(28591);
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long len = fs.Length;
                    // ① 文件头：只读前 16 字节，不再把整份 PDF 读成字符串（A0 矢量图可达几十 MB）。
                    int headLen = (int)Math.Min(16, len);
                    byte[] head = new byte[headLen];
                    if (headLen > 0) fs.Read(head, 0, headLen);
                    string headText = latin1.GetString(head, 0, headLen);
                    info.HasHeader = headLen >= 5 && string.CompareOrdinal(headText, 0, "%PDF-", 0, 5) == 0;

                    // ② 文件尾：只读末尾 2KB 查 %%EOF。
                    long tailLen = Math.Min(2048, len);
                    if (tailLen > 0)
                    {
                        byte[] tail = new byte[tailLen];
                        fs.Seek(len - tailLen, SeekOrigin.Begin);
                        fs.Read(tail, 0, (int)tailLen);
                        info.HasEof = latin1.GetString(tail).IndexOf("%%EOF", StringComparison.Ordinal) >= 0;
                    }

                    // ③ 分块扫 Page / MediaBox：64KB 一块 + 512 字节重叠，跨块 token 不丢。
                    fs.Seek(0, SeekOrigin.Begin);
                    const int Chunk = 65536;
                    const int Overlap = 512;
                    byte[] buf = new byte[Chunk + Overlap];
                    string carry = "";
                    HashSet<int> ids = new HashSet<int>();
                    int currentObj = -1;
                    int n;
                    while ((n = fs.Read(buf, 0, Chunk)) > 0)
                    {
                        string work = carry + latin1.GetString(buf, 0, n);
                        int take = work.Length - Overlap;
                        if (take <= 0) { carry = work; continue; }
                        ScanPdfChunk(work.Substring(0, take), ids, ref currentObj, info);
                        carry = work.Substring(take);
                    }
                    if (carry.Length > 0) ScanPdfChunk(carry, ids, ref currentObj, info);
                    info.PageCount = ids.Count;   // 同一对象被增量更新重写仍只算 1 页
                }
            }
            catch (Exception ex) { Logger.Verbose("PDF 分块扫描跳过：" + ex.Message); }
            if (!string.IsNullOrEmpty(key))
            {
                if (_pdfScanCache.Count > 12) _pdfScanCache.Clear();
                _pdfScanCache[key] = info;
            }
            return info;
        }

        /// <summary>在一段 PDF 文本里按出现顺序识别对象 / Page / MediaBox；跨块状态由 currentObj 传入。</summary>
        private static void ScanPdfChunk(string s, HashSet<int> ids, ref int currentObj, PdfScanInfo info)
        {
            int i = 0;
            while (i < s.Length)
            {
                int pObj = s.IndexOf(" obj", i, StringComparison.Ordinal);
                int pEnd = s.IndexOf("endobj", i, StringComparison.Ordinal);
                int pType = s.IndexOf("/Type", i, StringComparison.Ordinal);
                int pBox = s.IndexOf("/MediaBox", i, StringComparison.Ordinal);
                int p = -1;
                int which = -1;
                if (pObj >= 0) { p = pObj; which = 0; }
                if (pEnd >= 0 && (p < 0 || pEnd < p)) { p = pEnd; which = 1; }
                if (pType >= 0 && (p < 0 || pType < p)) { p = pType; which = 2; }
                if (pBox >= 0 && (p < 0 || pBox < p)) { p = pBox; which = 3; }
                if (p < 0 || which < 0) break;

                if (which == 0)
                {
                    // 从 "N G obj" 往前解析对象号
                    int k = p - 1;
                    while (k >= 0 && (s[k] == ' ' || s[k] == '\t' || s[k] == '\r' || s[k] == '\n')) k--;
                    int gEnd = k;
                    while (k >= 0 && char.IsDigit(s[k])) k--;
                    if (k != gEnd)
                    {
                        while (k >= 0 && (s[k] == ' ' || s[k] == '\t')) k--;
                        int nEnd = k;
                        while (k >= 0 && char.IsDigit(s[k])) k--;
                        int num;
                        if (k != nEnd && int.TryParse(s.Substring(k + 1, nEnd - k), NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out num)) currentObj = num;
                    }
                    i = p + 4;
                }
                else if (which == 1)
                {
                    currentObj = -1;
                    i = p + 6;
                }
                else if (which == 2)
                {
                    int q = p + 5;
                    while (q < s.Length && char.IsWhiteSpace(s[q])) q++;
                    if (q < s.Length && s[q] == '/' && q + 6 <= s.Length
                        && string.CompareOrdinal(s, q, "/Page", 0, 5) == 0)
                    {
                        char after = q + 5 < s.Length ? s[q + 5] : ' ';
                        if (!(after == 's' || char.IsLetter(after)) && currentObj > 0) ids.Add(currentObj);
                    }
                    i = p + 5;
                }
                else
                {
                    int lb = s.IndexOf('[', p + 9);
                    int rb = lb >= 0 ? s.IndexOf(']', lb + 1) : -1;
                    if (lb >= 0 && rb > lb && rb - lb < 256)
                    {
                        string[] parts = s.Substring(lb + 1, rb - lb - 1).Split(
                            new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 4)
                        {
                            double[] v = new double[4];
                            int j;
                            for (j = 0; j < 4; j++)
                                if (!double.TryParse(parts[j], NumberStyles.Float, CultureInfo.InvariantCulture, out v[j])) break;
                            if (j == 4) info.MediaBox = v;   // 增量更新后的最后一个生效
                        }
                    }
                    i = p + 9;
                }
            }
        }

        private static void InvalidatePdfScan(string path)
        {
            try
            {
                string full = new FileInfo(path).FullName;
                List<string> kill = new List<string>();
                foreach (string k in _pdfScanCache.Keys)
                    if (k.StartsWith(full + "|", StringComparison.OrdinalIgnoreCase)) kill.Add(k);
                for (int i = 0; i < kill.Count; i++) _pdfScanCache.Remove(kill[i]);
            }
            catch { }
        }

        /// <summary>
        /// 等 AutoCAD 全局打印引擎回到空闲，最多等 maxMs 毫秒。
        /// ★ v4.0.3 关键：必须是「泵消息 + 短睡」交替，不能纯 Thread.Sleep。
        ///   ProcessPlotState 从 Plotting 复位到 NotPlotting 是主线程消息泵驱动的异步过程，
        ///   单纯 Sleep 占着主线程不动，释放回调根本没机会执行 → 永远超时。
        ///   泵一次消息相当于给 CAD 一次收尾上一段打印/预览的机会（用户"点一下又能用"同理）。
        /// 返回 true=已空闲可安全开打；false=超时仍占用。
        /// </summary>
        private static bool WaitPlotEngineIdle(int maxMs)
        {
            if (PlotFactory.ProcessPlotState == ProcessPlotState.NotPlotting) return true;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxMs)
            {
                PumpMessages();
                if (PlotFactory.ProcessPlotState == ProcessPlotState.NotPlotting) return true;
                Thread.Sleep(15);
            }
            // 收尾再泵一次：状态翻转常发生在最后一次判断之后，避免误判超时
            PumpMessages();
            return PlotFactory.ProcessPlotState == ProcessPlotState.NotPlotting;
        }

        /// <summary>泵一次主线程消息循环，让 CAD 有机会收尾上一段打印/预览。
        /// ★ AutoCAD 2014 R19.1 的 Application 没有 DoEvents（真编译 CS0117），
        ///   故反射优先找 CAD 自带版本，缺失时用 WinForms 消息泵兜底（Commands.cs 同款）。</summary>
        private static void PumpMessages()
        {
            try
            {
                MethodInfo m = typeof(AcApp).GetMethod("DoEvents", BindingFlags.Public | BindingFlags.Static);
                if (m != null) { m.Invoke(null, null); return; }
            }
            catch { }
            try { System.Windows.Forms.Application.DoEvents(); } catch { }
        }

        public static bool Plot(PlotRequest req, out string producedPath, out string error)
        {
            producedPath = "";
            error = "";
            if (req == null) { error = "打印请求为空"; return false; }

            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { error = "没有打开的图纸"; return false; }
            Database db = doc.Database;
            DateTime started = DateTime.Now;

            bool plotBegun = false, docBegun = false, pageBegun = false;
            PlotEngine pe = null;
            PlotProgressDialog ppd = null;
            // ★ v4.0.23：单张打印分段计时（只观测不改流程）：等引擎 / 页面设置 / 绘图 / 落盘校验。
            //   真机日志给出每段毫秒数，用来判断「每张固定开销」到底花在哪，再决定后续优化。
            System.Diagnostics.Stopwatch swSheet = System.Diagnostics.Stopwatch.StartNew();
            System.Diagnostics.Stopwatch swPhase = System.Diagnostics.Stopwatch.StartNew();
            long tWaitMs = 0, tSetupMs = 0, tPlotMs = 0, tFileMs = 0;

            try
            {
                // ★ 2026-12-15 v4.0.3 根因修复：
                //   真机日志连打 5 次「正在执行另一个打印任务」跨 6 分钟不恢复，且「点一下图框又能用」。
                //   根因：ProcessPlotState 的释放回调必须由 AutoCAD 主线程消息泵驱动，
                //   旧代码用 Thread.Sleep(30) 把主线程冻住——引擎永远等不到机会复位，纯睡 600ms 全是空等。
                //   修法：忙等时每次先 DoEvents 泵一次消息再短睡，给引擎真正的释放窗口；
                //   泵消息会让上一段卡住的打印/预览交互收尾，正好解释"点一下又能用"。
                if (!WaitPlotEngineIdle(2500))
                {
                    ProcessPlotState st = PlotFactory.ProcessPlotState;
                    error = "AutoCAD 打印引擎仍被占用（状态 " + st + "）。请稍候重试，"
                          + "或按一次 Esc / 关掉预览窗口再试。";
                    Logger.Warn("打印引擎等待超时：" + st + "（已泵消息 2.5 秒仍未释放）");
                    return false;
                }
                tWaitMs = swPhase.ElapsedMilliseconds;
                swPhase.Restart();

                ObjectId layoutId = req.LayoutId;
                if (layoutId.IsNull)
                {
                    using (Transaction t0 = db.TransactionManager.StartTransaction())
                    {
                        BlockTableRecord cur = t0.GetObject(db.CurrentSpaceId, OpenMode.ForRead) as BlockTableRecord;
                        if (cur != null) layoutId = cur.LayoutId;
                        t0.Commit();
                    }
                }
                if (layoutId.IsNull) { error = "无法确定要打印的布局"; return false; }

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    Layout lo = tr.GetObject(layoutId, OpenMode.ForRead) as Layout;
                    if (lo == null) { error = "布局对象无效"; return false; }

                    using (PlotSettings ps = new PlotSettings(lo.ModelType))
                    {
                        ps.CopyFrom(lo);
                        PlotSettingsValidator psv = PlotSettingsValidator.Current;
                        psv.RefreshLists(ps);

                        string device = req.Device;
                        if (string.IsNullOrWhiteSpace(device)) device = "DWG To PDF.pc3";

                        if (req.PreserveLayoutSetup)
                        {
                            // 通用型 / 旧版纸张批打：保留布局原有纸张、打印范围、比例，只换输出设备。
                            string keepMedia = TryGetProperty(ps, "CanonicalMediaName") as string;
                            psv.SetPlotConfigurationName(ps, device,
                                string.IsNullOrWhiteSpace(keepMedia) ? null : keepMedia);
                            if (!string.IsNullOrWhiteSpace(req.StyleSheet))
                                TryValidator(psv, "SetCurrentStyleSheet", ps, req.StyleSheet);
                            // 通用型同样保证居中：这里不碰打印原点，只显式设居中并回读校验。
                            ApplyCentered(ps, psv, req.Centered);
                            Logger.Verbose("沿用布局页面设置：" + (keepMedia ?? "(默认纸张)") + " / 居中=" + req.Centered);
                        }
                        else
                        {
                            string media = string.IsNullOrWhiteSpace(req.MediaName) ? null : req.MediaName;
                            psv.SetPlotConfigurationName(ps, device, media);

                            // ★ 官方示例明确：先设窗口范围，再设打印类型；顺序反了 AutoCAD 会报错。
                            if (req.WindowDcs.HasValue)
                            {
                                psv.SetPlotWindowArea(ps, req.WindowDcs.Value);
                                psv.SetPlotType(ps, Autodesk.AutoCAD.DatabaseServices.PlotType.Window);
                            }
                            else
                            {
                                psv.SetPlotType(ps, Autodesk.AutoCAD.DatabaseServices.PlotType.Layout);
                            }

                            // ---- 比例 ----
                            if (req.ScaleMode == ScaleMode.ScaleToFit)
                            {
                                psv.SetUseStandardScale(ps, true);
                                psv.SetStdScaleType(ps, StdScaleType.ScaleToFit);
                            }
                            else
                            {
                                psv.SetUseStandardScale(ps, false);
                                double den = req.ScaleDenominator <= 0 ? 1 : req.ScaleDenominator;
                                double num = req.ScaleNumerator <= 0 ? 1 : req.ScaleNumerator;
                                psv.SetCustomPrintScale(ps, new CustomScale(num, den));
                            }

                            // ---- 可选设置（不同版本签名有差异，反射容错） ----
                            if (!string.IsNullOrWhiteSpace(req.StyleSheet))
                                TryValidator(psv, "SetCurrentStyleSheet", ps, req.StyleSheet);
                            // ★ 按本机 AutoCAD 2014 R19.1 程序集实测：
                            //   PlotSettingsValidator 里根本没有 SetPlotWithPlotStyles /
                            //   SetPlotWithLineweights；这些开关是 PlotSettings 上的可写属性
                            //   (PlotPlotStyles / PrintLineweights / ScaleLineweights)。
                            //   纸张单位枚举在本机叫 PlotPaperUnit（单数），不是 PlotPaperUnits。
                            TrySetProperty(ps, "PlotPlotStyles", req.PlotWithPlotStyles);
                            TrySetProperty(ps, "PrintLineweights", req.PlotWithLineweights);
                            TrySetProperty(ps, "ScaleLineweights", req.ScaleLineweights);
                            TryValidator(psv, "SetPlotPaperUnits", ps,
                                EnumVal("PlotPaperUnit", "Millimeters"));

                            // ★★ 居中失效的根因就在这里 ★★
                            // AutoCAD 里「设置打印原点」和「居中打印」互斥：任何一次 SetPlotOrigin
                            // 都会把居中标志清掉。旧代码无条件调用 SetPlotOrigin(0,0)，
                            // 于是前面刚设的居中又被抹掉，导致图纸贴边、不在纸张正中。
                            // 规则：居中开启时只用居中，绝不设原点；关闭居中时才用手动 X/Y 偏移。
                            if (req.Centered)
                                ApplyCentered(ps, psv, true);
                            else
                            {
                                TryValidator(psv, "SetPlotOrigin", ps, new Point2d(req.OriginX, req.OriginY));
                                TryValidator(psv, "SetPlotCentered", ps, false);
                            }
                            TryValidator(psv, "SetPlotRotation", ps,
                                EnumVal("PlotRotation", req.Rotated90 ? "Degrees090" : "Degrees000"));
                        }

                        PlotInfo pi = new PlotInfo();
                        pi.Layout = layoutId;
                        pi.OverrideSettings = ps;
                        PlotInfoValidator piv = new PlotInfoValidator();
                        piv.MediaMatchingPolicy = MatchingPolicy.MatchEnabled;
                        piv.Validate(pi);

                        // ★ 第二轮审核 P0-6/R2-P1-2：Validate 可能按 MediaMatchingPolicy 静默改纸改向，
                        //   旧代码丢弃返回值也不回读，错纸/反向照样报成功。这里回读纸张名与旋转，
                        //   与请求明显不符时记 Warn（真机据此核对）。判「失败」风险更高——驱动的
                        //   规范化命名（大小写/空格差异）千差万别，误判会让正常图纸打不成，故先只告警。
                        try
                        {
                            object afterMedia = TryGetProperty(ps, "CanonicalMediaName");
                            object afterRot = TryGetProperty(ps, "PlotRotation");
                            string mediaStr = afterMedia == null ? "" : afterMedia.ToString();
                            string rotStr = afterRot == null ? "" : afterRot.ToString();
                            if (!string.IsNullOrEmpty(req.MediaName)
                                && !string.Equals(mediaStr.Trim(), req.MediaName.Trim(), StringComparison.OrdinalIgnoreCase))
                                Logger.Warn("打印校验回读：纸张被 Validate 改动，请求 " + req.MediaName
                                            + " → 实际 " + mediaStr + "（" + req.OutputStem + "）");
                            string wantRot = req.Rotated90 ? "90" : "0";
                            if (!string.IsNullOrEmpty(rotStr) && rotStr.IndexOf(wantRot, StringComparison.Ordinal) < 0
                                && rotStr.IndexOf(req.Rotated90 ? "Degrees000" : "Degrees090", StringComparison.Ordinal) >= 0)
                                Logger.Warn("打印校验回读：方向被 Validate 反转，请求 " + wantRot
                                            + "° → 实际 " + rotStr + "（" + req.OutputStem + "）");
                        }
                        catch { /* 回读只作诊断，绝不因诊断失败影响打印 */ }

                        tSetupMs = swPhase.ElapsedMilliseconds;
                        swPhase.Restart();
                        pe = PlotFactory.CreatePublishEngine();
                        ppd = new PlotProgressDialog(false, 1, req.ShowProgress);
                        ppd.IsVisible = req.ShowProgress;
                        ppd.LowerPlotProgressRange = 0;
                        ppd.UpperPlotProgressRange = 100;
                        ppd.PlotProgressPos = 0;
                        ppd.OnBeginPlot();

                        pe.BeginPlot(ppd, null);
                        plotBegun = true;

                        // 第 6 参：打印到文件时给「不带扩展名的输出路径」，PC3 补 .pdf；
                        // 打印到纸张时给 null。
                        string target = req.PlotToFile ? req.OutputStem : null;
                        pe.BeginDocument(pi, doc.Name, null, 1, req.PlotToFile, target);
                        docBegun = true;

                        ppd.OnBeginSheet();
                        PlotPageInfo ppi = new PlotPageInfo();
                        pe.BeginPage(ppi, pi, true, null);
                        pageBegun = true;
                        pe.BeginGenerateGraphics(null);
                        pe.EndGenerateGraphics(null);
                        pe.EndPage(null);
                        pageBegun = false;
                        ppd.OnEndSheet();
                        pe.EndDocument(null);
                        docBegun = false;
                        ppd.OnEndPlot();
                        pe.EndPlot(null);
                        plotBegun = false;
                        tPlotMs = swPhase.ElapsedMilliseconds;
                        swPhase.Restart();
                    }
                    tr.Commit();
                }

                if (req.PlotToFile)
                {
                    string expected = req.OutputStem + ".pdf";
                    producedPath = ResolveProducedFile(req.OutputStem, expected, started);
                    if (string.IsNullOrEmpty(producedPath)) { error = "打印完成但没找到生成的 PDF"; return false; }

                    // ★ v4.0.6 白边修复：纸张跳级（如 A2+1/4 被打到 B2 707×500）时，
                    //   把 PDF 页面框居中裁回图框标称尺寸。只改页面框、不动图形和比例；
                    //   裁剪失败只记日志，绝不把一张已经打成功的图判成失败。
                    // ★ v4.0.14：KB_ 介质本身就是「标称+2mm」，偏差 <=2mm 属于正常成品，
                    //   没必要每次都把整份 PDF 读进来解析 xref。只有跳级/偏差过大才真正裁剪。
                    if (req.NominalPaperWMm > 0 && req.NominalPaperHMm > 0
                        && req.Centered && !req.PreserveLayoutSetup
                        && (req.MediaOversized || req.MediaDeviationMm > 2.0))
                    {
                        string fitMsg;
                        if (PdfPageFitter.FitToNominal(producedPath,
                            req.NominalPaperWMm, req.NominalPaperHMm, out fitMsg))
                            InvalidatePdfScan(producedPath);
                    }
                }
                else
                {
                    producedPath = "(纸张)";
                }
                tFileMs = swPhase.ElapsedMilliseconds;
                Logger.Verbose("[计时] 单张打印 " + req.OutputStem + "：等引擎 " + tWaitMs + "ms，页面设置 "
                    + tSetupMs + "ms，绘图 " + tPlotMs + "ms，落盘校验 " + tFileMs + "ms，合计 "
                    + swSheet.ElapsedMilliseconds + "ms");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Verbose("[计时] 单张打印失败 " + (req.OutputStem ?? "") + "：" + ex.Message
                    + "（等引擎 " + tWaitMs + "ms，已耗时 " + swSheet.ElapsedMilliseconds + "ms）");
                Logger.Error("打印失败：" + req.OutputStem, ex);
                return false;
            }
            finally
            {
                // 任何异常都必须把 engine 状态收干净，否则 AutoCAD 会永远停在「正在打印」
                if (pe != null)
                {
                    try { if (pageBegun) pe.EndPage(null); } catch { }
                    try { if (docBegun) pe.EndDocument(null); } catch { }
                    try { if (plotBegun) { if (ppd != null) ppd.OnEndPlot(); pe.EndPlot(null); } } catch { }
                    try { pe.Dispose(); } catch { }
                }
                if (ppd != null) { try { ppd.Dispose(); } catch { } }
            }
        }

        /// <summary>
        /// ★ v4.0.8：核对产物 PDF 的 MediaBox 与目标纸张尺寸（mm）一致，容差 ±2mm。
        /// 按「长边/短边」比较，页面横竖摆放都认可；读不出 MediaBox（对象流等）时不误判失败。
        /// </summary>
        public static bool ValidatePdfSize(string path, double expectWMm, double expectHMm, out string error)
        {
            error = "";
            if (expectWMm <= 0 || expectHMm <= 0) return true;
            double[] box = ReadLastMediaBox(path);
            if (box == null)
            {
                Logger.Warn("PDF 幅面校验：读不出 MediaBox，跳过幅面比对（" + Path.GetFileName(path) + "）");
                return true;
            }
            const double ptPerMm = 72.0 / 25.4;
            double gotW = (box[2] - box[0]) / ptPerMm, gotH = (box[3] - box[1]) / ptPerMm;
            double gotMax = Math.Max(gotW, gotH), gotMin = Math.Min(gotW, gotH);
            double wantMax = Math.Max(expectWMm, expectHMm), wantMin = Math.Min(expectWMm, expectHMm);
            // ★ v4.0.12：介质按 MSteel 口径是「标称+2mm」（A2+1/4 743×420 → 介质 745×422），
            //   页面=介质尺寸时与标称差 2mm，旧 2.05 紧贴边界，四舍五入后容易误判失败。放宽到 3mm；
            //   真正跳级（如 707×500 vs 743×420 差几十 mm）仍会被拦住。
            const double Tol = 3.0;
            if (Math.Abs(gotMax - wantMax) > Tol || Math.Abs(gotMin - wantMin) > Tol)
            {
                error = string.Format(CultureInfo.InvariantCulture,
                    "PDF 页面 {0:0.##}×{1:0.##}mm 与目标 {2:0.##}×{3:0.##}mm 偏差超过 3mm，拒绝按目标幅面记为成功",
                    gotW, gotH, expectWMm, expectHMm);
                return false;
            }
            return true;
        }

        /// <summary>
        /// 校验一份 PDF 是否完整可用（导出成功判定用，不只看「文件存在」）：
        /// 存在、大小 &gt; 0、文件头是 %PDF-、尾部能找到 %%EOF、且能独占打开（没被驱动继续写）。
        /// 校验失败返回 false + 具体原因；调用方不得把未通过校验的文件当成功结果。
        /// </summary>
        public static bool ValidatePdf(string path, out string error)
        {
            error = "";
            if (string.IsNullOrEmpty(path)) { error = "PDF 路径为空"; return false; }
            FileInfo fi;
            try { fi = new FileInfo(path); }
            catch (Exception ex) { error = "PDF 路径无效：" + ex.Message; return false; }
            if (!fi.Exists) { error = "PDF 文件不存在"; return false; }
            if (fi.Length <= 0) { error = "PDF 是空文件（0 字节）"; return false; }
            // ★ v4.0.15：不再要求 FileShare.None 独占。杀毒/索引/预览程序短暂持有共享句柄
            //   曾被误判成「未写完」，真机表现为到点就失败、图纸打不出来。
            //   改为按内容判定：头尾完整即通过；不完整才短等重试（最多 10×50ms）。
            try
            {
                PdfScanInfo info = null;
                for (int i = 0; i < 10; i++)
                {
                    info = ScanPdfFile(path);
                    if (info != null && info.HasHeader && info.HasEof) break;
                    if (i < 9) { InvalidatePdfScan(path); Thread.Sleep(50); }
                }
                if (info == null)
                { error = "PDF 结构读取失败"; return false; }
                if (fi.Length < 5 || !info.HasHeader)
                { error = "PDF 文件头不是 %PDF-，不是有效 PDF"; return false; }
                if (!info.HasEof)
                { error = "PDF 尾部缺少 %%EOF，文件未完全写入"; return false; }

                // 数得出 Page 对象时必须 ==1（>1 页说明串了别的文件）；数不出时按旧规则降级放行。
                if (info.PageCount > 1)
                { error = "PDF 有 " + info.PageCount + " 页，单张打印产物应只有 1 页（疑似串图）"; return false; }
                double[] box = info.MediaBox;
                if (box != null && !(box[2] > box[0] && box[3] > box[1]))
                { error = "PDF MediaBox 宽高非法（页面结构损坏）"; return false; }
            }
            catch (Exception ex) { error = "PDF 校验失败：" + ex.Message; return false; }
            return true;
        }

        /// <summary>
        /// 数 PDF 里 /Type /Page（排除 /Pages）的**不同对象**个数；0=数不出（对象流），不拦。
        /// ★ v4.0.12 根因修复：PdfPageFitter 裁页面框用「增量更新」在文件末尾重写同一个 Page 对象，
        ///   旧实现按文本数 /Type /Page，原对象 + 末尾新版本被数成 2 页 → 所有裁剪过的 PDF 都判失败
        ///   （真机反馈：加长图框 4 张全部失败，成功 0）。现在按 "N G obj ... endobj" 的
        ///   对象号去重，同一个 Page 被增量更新只算 1 页。
        /// </summary>
        private static int CountPageObjects(string path)
        {
            try
            {
                PdfScanInfo info = ScanPdfFile(path);
                return info == null ? 0 : info.PageCount;
            }
            catch { return 0; }
        }

        /// <summary>取最后一个（也是最新生效的）/MediaBox 的四个数；取不到返回 null。
        /// ★ v4.0.12：PdfPageFitter 裁完页面框是在文件末尾增量更新写入新的 MediaBox，
        ///   旧实现取第一个（还是裁剪前的大纸页面 4A0/B2）→ 幅面校验永远对不上、判失败。</summary>
        private static double[] ReadLastMediaBox(string path)
        {
            try
            {
                PdfScanInfo info = ScanPdfFile(path);
                return info == null ? null : info.MediaBox;
            }
            catch { return null; }
        }

        /// <summary>
        /// 输出文件名兜底：PC3 可能补 .pdf / .PDF，也可能在同名时改名字。
        /// 等文件真正落盘（&gt;0 字节）再返回；实在找不到就在目录里找刚生成的 PDF 挪过去。
        /// 安全红线：只认与期望主干同名的文件（驱动改名如 name(1).pdf 也认），
        /// 绝不把输出目录里任意一个最近修改的 PDF 当成当前任务的结果——
        /// 现在输出先落任务临时目录，目录里只可能是本次任务自己的文件。
        /// </summary>
        private static string ResolveProducedFile(string stem, string expected, DateTime started)
        {
            // 轮询等文件落盘：先快速探测（20ms 粒度），前 1 秒内文件通常已写出，命中即返回；
            // 1 秒后仍没找到才转慢速兜底，避免每张图固定空等 100ms×25 次拖慢整批。
            for (int i = 0; i < 50; i++)
            {
                if (File.Exists(expected)) { try { if (new FileInfo(expected).Length > 0) return expected; } catch { } }
                string upper = stem + ".PDF";
                if (File.Exists(upper)) return upper;
                if (File.Exists(stem)) return stem;   // 极少数驱动直接用主干名
                Thread.Sleep(i < 30 ? 20 : 100);      // 前 600ms 快速轮询，之后放慢
            }
            try
            {
                string dir = Path.GetDirectoryName(stem);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "";
                string wantName = Path.GetFileNameWithoutExtension(expected);
                FileInfo candidate = new DirectoryInfo(dir).GetFiles("*.pdf")
                    .Where(f => f.LastWriteTime >= started.AddSeconds(-2) && f.Length > 0
                        && f.Name.StartsWith(wantName, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
                if (candidate == null) return "";
                if (candidate.FullName.Equals(expected, StringComparison.OrdinalIgnoreCase)) return candidate.FullName;
                if (File.Exists(expected)) File.Delete(expected);
                File.Move(candidate.FullName, expected);
                Logger.Warn("PDF 输出名与预期不符，已归位：" + candidate.Name + " → " + Path.GetFileName(expected));
                return expected;
            }
            catch (Exception ex) { Logger.Warn("输出文件归位失败：" + ex.Message); return ""; }
        }

        private static object TryGetProperty(object target, string name)
        {
            try
            {
                PropertyInfo p = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                return p == null ? null : p.GetValue(target, null);
            }
            catch { return null; }
        }

        /// <summary>按属性名设置可选开关；版本间属性名不同时安静跳过，不影响打印主链路。</summary>
        private static bool TrySetProperty(object target, string name, object value)
        {
            try
            {
                PropertyInfo p = target.GetType().GetProperty(name,
                    BindingFlags.Public | BindingFlags.Instance);
                if (p == null || !p.CanWrite) return false;
                p.SetValue(target, value, null);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Verbose(name + " 属性设置跳过：" + ex.Message);
                return false;
            }
        }

        private static object EnumVal(string typeName, string valueName)
        {
            try
            {
                Type t = typeof(PlotSettings).Assembly.GetType("Autodesk.AutoCAD.DatabaseServices." + typeName, false);
                if (t == null || !t.IsEnum) return null;
                return Enum.Parse(t, valueName, true);
            }
            catch { return null; }
        }

        /// <summary>
        /// ★ 居中专用：设置后回读 PlotSettings.PlotCentered 校验，若为 false 再强制一次。
        /// 原因：AutoCAD 中任何一次 SetPlotOrigin（含 0,0）都会把居中关掉，且部分驱动/布局
        /// 在 CopyFrom 之后对居中标志的处理不一致。这里「设置 → 回读 → 补设」保证最终态一定是居中。
        /// 全程反射：新版属性名/类型不同就安静跳过，不影响打印主链路。
        /// </summary>
        private static void ApplyCentered(PlotSettings ps, PlotSettingsValidator psv, bool want)
        {
            bool validatorOk = TryValidator(psv, "SetPlotCentered", ps, want);
            TrySetProperty(ps, "PlotCentered", want);   // 有些版本属性可写，双保险

            object read = TryGetProperty(ps, "PlotCentered");
            if (read is bool)
            {
                if ((bool)read != want)
                {
                    // 回读不一致：再强制一轮（先属性后 validator，顺序与首次相反）
                    TrySetProperty(ps, "PlotCentered", want);
                    TryValidator(psv, "SetPlotCentered", ps, want);
                    object again = TryGetProperty(ps, "PlotCentered");
                    Logger.Verbose("居中回读不一致（" + read + "），已补设；补设后=" + again);
                }
                else
                {
                    Logger.Verbose("居中已确认=" + read + "（validator=" + validatorOk + "）");
                }
            }
            else
            {
                Logger.Verbose("PlotCentered 属性不可回读，按 validator=" + validatorOk + " 处理");
            }
        }

        /// <summary>
        /// 探测本机可用的「图片虚拟打印机」配置名（供手动框选窗的缩略图用）。
        /// 精简安装的 AutoCAD / 天正常没有 PublishToWeb PNG.pc3，但 JPG / BMP / TIFF / PNG 里通常至少还有一个。
        ///
        /// ★ 2026-12-12 审计 P0-9 修正：
        ///   ① 旧实现把设备名转小写后与含大写的 "publishToweb png" 做大小写敏感 Contains，
        ///      优先键永不命中，退化成「第一个含 png 子串的设备」——自建 PC3 或物理打印机名里
        ///      带 PNG/JPG 就会被误选。现在优先键全小写比较。
        ///   ② 排除 PDF / XPS 设备：它们不是图片设备，误选会渲染失败或出 PDF。
        ///   ③ 优先精确匹配已知图片设备全名，再退到子串匹配。
        ///   ④ 结果仍静态缓存（避免每次枚举），但提供 ResetPreviewDevice 供刷新设备列表时重置。
        /// </summary>
        private static string _previewDevice = null;   // null=未探测，""=确实没有
        // ★ 预览专用的「DWG To PDF」探测结果：只探测一次，避免每点一次预览就枚举一遍打印设备。
        private static bool _previewDevChecked = false;
        private static string _previewDev = "";
        public static string FindPreviewDevice()
        {
            if (_previewDevice != null) return _previewDevice;
            string found = "";
            try
            {
                List<string> devices = AcadUtil.GetPlotDevices();
                if (devices != null)
                {
                    // 优先键全部小写；每个组先精确匹配（整名相等），再退到子串匹配
                    string[][] groups = {
                        new[]{ "publishtoweb png.pc3", "png" },
                        new[]{ "publish to web jpg.pc3", "jpg" },
                        new[]{ "publish to web jpeg.pc3", "jpeg" },
                        new[]{ "publish to web bmp.pc3", "bmp" },
                        new[]{ "publish to web tiff.pc3", "tiff", "tif" }
                    };
                    foreach (string[] keys in groups)
                    {
                        // 第一轮：整名精确等于优先键
                        foreach (string dev in devices)
                        {
                            if (string.IsNullOrEmpty(dev)) continue;
                            string low = dev.Trim().ToLowerInvariant();
                            if (IsNonImageDevice(low)) continue;
                            if (low == keys[0]) { found = dev; break; }
                        }
                        if (!string.IsNullOrEmpty(found)) break;
                        // 第二轮：子串匹配（键全小写，避免大小写敏感永不命中）
                        foreach (string dev in devices)
                        {
                            if (string.IsNullOrEmpty(dev)) continue;
                            string low = dev.Trim().ToLowerInvariant();
                            if (IsNonImageDevice(low)) continue;
                            bool hit = false;
                            foreach (string k in keys) if (low.Contains(k)) { hit = true; break; }
                            if (hit) { found = dev; break; }
                        }
                        if (!string.IsNullOrEmpty(found)) break;
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("预览图片设备探测跳过：" + ex.Message); }
            _previewDevice = found;
            Logger.Verbose("预览图片设备=" + (string.IsNullOrEmpty(found) ? "(本机无图片打印机)" : found));
            return found;
        }

        /// <summary>排除非图片设备：PDF / XPS / 绘图仪不能当图片打印机用（P0-9）。</summary>
        private static bool IsNonImageDevice(string lowerName)
        {
            if (string.IsNullOrEmpty(lowerName)) return true;
            return lowerName.Contains("pdf") || lowerName.Contains("xps") || lowerName.Contains("dwg to");
        }

        /// <summary>强制重新探测图片打印机（装删 PC3 后调用，避免必须重启 CAD）。</summary>
        public static void ResetPreviewDevice() { _previewDevice = null; _previewDevChecked = false; _previewDev = ""; }

        /// <summary>
        /// 预览（主路径）：直接用「真实导出同一条链路」把这一张打成一份临时 PDF，返回 PDF 路径。
        /// 预览的就是最终要交付的 PDF——所见即所得，且不依赖本机有没有图片打印机
        /// （精简安装的 AutoCAD / 天正常常一个 PNG/JPG 设备都没有，2026-12-12 真机即如此）。
        /// 输出到系统临时目录 MPlotPrintPreview，绝不碰用户的输出目录、绝不覆盖真实 PDF。
        /// </summary>
        public static string RenderPreviewPdf(PlotRequest realReq, out string error)
        {
            error = "";
            if (realReq == null) { error = "预览请求为空"; return ""; }
            try
            {
                var doc = AcCore.DocumentManager.MdiActiveDocument;
                if (doc == null) { error = "没有打开的图纸"; return ""; }

                string dir = Path.Combine(Path.GetTempPath(), "MPlotPrintPreview");
                try { Directory.CreateDirectory(dir); }
                catch { error = "预览临时目录创建失败"; return ""; }

                // 每次预览单独一个文件名，绝不与真实导出重名、绝不互相覆盖
                string stem = Path.Combine(dir, "preview_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")
                                                + "_" + Guid.NewGuid().ToString("N").Substring(0, 6));

                // ★ 2026-12-12 真机：预览报「打印完成但没找到生成的 PDF」的真因不是渲染失败，
                //   而是继承了导出用的「Microsoft Print to PDF」——它收到 PlotToFile 后由系统弹出
                //   保存对话框 / 或直接交给假脱机，命令行路径上永远不会有文件落地。
                //   预览必须固定走 AutoCAD 自带的 DWG To PDF（支持全部图纸尺寸，且真的写文件）。
                if (!_previewDevChecked)
                {
                    string ensureErr = "";
                    if (!AcadUtil.EnsureDwgToPdfDevice(out ensureErr))
                    {
                        error = "预览需要 DWG To PDF 打印机：" + ensureErr;
                        return "";
                    }
                    // ★ v4.0.12：顺带部署 KB 介质表；设备列表里有 K_PDF.pc3 时预览也走它（与导出一致）
                    string kbErr;
                    AcadUtil.EnsureKbPdfDevice(null, out kbErr);
                    _previewDev = AcadUtil.ResolvePdfDevice("DWG To PDF.pc3");
                    _previewDevChecked = true;
                }
                string previewDev = _previewDev;
                if (AcadUtil.IsSystemPrinterDevice(previewDev))
                {
                    error = "本机没有 DWG To PDF.pc3，无法生成预览 PDF。请在 CAD 里执行 PLOTTERMANAGER 添加。";
                    return "";
                }

                // ★ 第十三轮（检查报告 P1-4）：预览换了设备，却直接沿用导出设备的介质名。
                //   导出设备是自定义 PC3 时，它的介质名在 DWG To PDF 上并不存在，
                //   Validate 会静默退回默认纸 —— 预览看着正常，导出才是真纸，两边又脱节。
                //   这里把介质名映射到预览设备上真实存在的同名/同尺寸介质；映射不到就明确报错，
                //   和导出失败的判定一致（预览绝不假装成功）。
                string previewMedia = realReq.MediaName;
                if (!string.IsNullOrEmpty(previewMedia) && !PaperMatcher.HasMedia(previewDev, previewMedia))
                {
                    MediaInfo want = PaperMatcher.ParseMedia(previewMedia);
                    MediaChoice alt = want == null ? null
                        : PaperMatcher.MatchDetailed(previewDev, want.WidthMm, want.HeightMm, false, -0.5);
                    if (alt == null)
                    {
                        error = "预览设备「" + previewDev + "」里没有这张图需要的纸张（" + previewMedia
                              + "），导出也会失败。请先在 PLOTTERMANAGER 里补上该尺寸。";
                        return "";
                    }
                    previewMedia = alt.Media.CanonicalName;
                    Logger.Info("预览介质映射：" + realReq.MediaName + " → " + previewMedia + "（预览设备与导出设备不同）");
                }

                PlotRequest req = new PlotRequest
                {
                    Device = previewDev,
                    MediaName = previewMedia,
                    OutputStem = stem,
                    LayoutId = realReq.LayoutId,
                    WindowDcs = realReq.WindowDcs,
                    ScaleMode = realReq.ScaleMode,
                    ScaleNumerator = realReq.ScaleNumerator,
                    ScaleDenominator = realReq.ScaleDenominator,
                    Centered = realReq.Centered,
                    StyleSheet = realReq.StyleSheet,
                    PlotWithPlotStyles = realReq.PlotWithPlotStyles,
                    PlotWithLineweights = realReq.PlotWithLineweights,
                    ScaleLineweights = realReq.ScaleLineweights,
                    Rotated90 = realReq.Rotated90,
                    // 预览必须与导出同幅面：否则导出裁到 699×420、预览还是 707×500，
                    // 「所见即所得」又被破坏（第十三轮预览介质映射的同类坑）。
                    NominalPaperWMm = realReq.NominalPaperWMm,
                    NominalPaperHMm = realReq.NominalPaperHMm,
                    MediaDeviationMm = realReq.MediaDeviationMm,
                    MediaOversized = realReq.MediaOversized,
                    OriginX = realReq.OriginX,
                    OriginY = realReq.OriginY,
                    PlotToFile = true,
                    ShowProgress = false,
                    PreserveLayoutSetup = realReq.PreserveLayoutSetup
                };

                string produced = "", plotErr = "";
                if (!Plot(req, out produced, out plotErr))
                { error = string.IsNullOrEmpty(plotErr) ? "预览 PDF 生成失败" : plotErr; return ""; }
                if (string.IsNullOrEmpty(produced) || !File.Exists(produced))
                { error = "预览 PDF 未落盘"; return ""; }
                return produced;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Verbose("预览 PDF 渲染失败：" + ex.Message);
                return "";
            }
        }

        /// <summary>用系统默认程序打开一份文件（预览 PDF 用）。失败返回 false + 原因。</summary>
        public static bool OpenWithDefaultApp(string path, out string error)
        {
            error = "";
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) { error = "文件不存在"; return false; }
            try
            {
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(path);
                psi.UseShellExecute = true;   // .NET 4 必须显式开，才会走系统关联程序
                System.Diagnostics.Process.Start(psi);
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // ★ 2026-12-12 审计 P0-9 / P0-14：旧的图片预览链路（RenderPreview + PickPreviewMedia）已删除。
        //   旧预览只按宽高比挑图片介质、又沿用导出分母，目标 A1 分母约 100.7 时选中同宽高比 A4 介质
        //   预览只见中间约 35%——预览与导出必然可能脱节。清单行「预览」现在直接出 PDF
        //   （RenderPreviewPdf，复用真实导出链路），预览所见 = 导出所得，不再有第二套介质/比例逻辑。

        /// <summary>反射调用 PlotSettingsValidator 的可选方法；方法不存在/签名不符就安静跳过。</summary>
        private static bool TryValidator(PlotSettingsValidator psv, string method, params object[] args)
        {
            if (psv == null || args.Any(a => a == null)) return false;
            try
            {
                MethodInfo[] methods = psv.GetType()
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Where(m => m.Name == method && m.GetParameters().Length == args.Length)
                    .ToArray();
                foreach (MethodInfo m in methods)
                {
                    try { m.Invoke(psv, args); return true; }
                    catch (Exception ex) { Logger.Verbose(method + " 调用跳过：" + (ex.InnerException ?? ex).Message); }
                }
            }
            catch (Exception ex) { Logger.Verbose(method + " 反射失败：" + ex.Message); }
            return false;
        }
    }

    /// <summary>
    /// 图框缩略图生成：用本机可用的图片打印机把每个框选范围渲染成图片。
    /// 只做展示，失败安静跳过，绝不阻断批打主流程。输出在系统临时目录 MPlotThumbs。
    /// </summary>
    public static class ThumbnailMaker
    {
        private static readonly string Dir = Path.Combine(Path.GetTempPath(), "MPlotThumbs");

        /// <summary>批量生成缩略图，返回与输入一一对应的 PNG 路径（生成失败的那项为 ""）。</summary>
        public static List<string> Generate(List<Extents2d> rectsWcs)
        {
            List<string> files = new List<string>();
            if (rectsWcs == null) return files;
            try { Directory.CreateDirectory(Dir); }
            catch (Exception ex) { Logger.Verbose("缩略图目录创建失败：" + ex.Message); return files; }
            // 清掉上一批的图（各类图片扩展名都清）
            try
            {
                foreach (string old in Directory.GetFiles(Dir, "mplot_thumb_*"))
                { try { File.Delete(old); } catch { } }
            }
            catch { }

            for (int i = 0; i < rectsWcs.Count; i++)
            {
                string stem = Path.Combine(Dir, "mplot_thumb_" + i.ToString("000"));
                string made = "";
                MakeOne(rectsWcs[i], stem, out made);
                files.Add(made);
            }
            return files;
        }

        private static bool MakeOne(Extents2d wcs, string stem, out string madePath)
        {
            madePath = "";
            PlotEngine pe = null;
            PlotProgressDialog ppd = null;
            bool begun = false, docBegun = false, pageBegun = false;
            DateTime started = DateTime.Now;
            try
            {
                var doc = AcCore.DocumentManager.MdiActiveDocument;
                if (doc == null) return false;
                Database db = doc.Database;

                ObjectId layoutId = ObjectId.Null;
                using (Transaction t0 = db.TransactionManager.StartTransaction())
                {
                    BlockTableRecord cur = t0.GetObject(db.CurrentSpaceId, OpenMode.ForRead) as BlockTableRecord;
                    if (cur != null) layoutId = cur.LayoutId;
                    t0.Commit();
                }
                if (layoutId.IsNull) return false;

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    Layout lo = tr.GetObject(layoutId, OpenMode.ForRead) as Layout;
                    if (lo == null) return false;
                    using (PlotSettings ps = new PlotSettings(lo.ModelType))
                    {
                        ps.CopyFrom(lo);
                        PlotSettingsValidator psv = PlotSettingsValidator.Current;
                        psv.RefreshLists(ps);

                        // 自动挑本机可用的图片打印机；一个都没有就安静失败。
                        string imgDevice = Plotter.FindPreviewDevice();
                        if (string.IsNullOrEmpty(imgDevice)) return false;
                        psv.SetPlotConfigurationName(ps, imgDevice, null);

                        Extents2d dcs = AcadUtil.WcsRectToDcs(wcs);
                        psv.SetPlotWindowArea(ps, dcs);
                        psv.SetPlotType(ps, Autodesk.AutoCAD.DatabaseServices.PlotType.Window);
                        psv.SetUseStandardScale(ps, true);
                        psv.SetStdScaleType(ps, StdScaleType.ScaleToFit);
                        psv.SetPlotCentered(ps, true);

                        PlotInfo pi = new PlotInfo();
                        pi.Layout = layoutId;
                        pi.OverrideSettings = ps;
                        PlotInfoValidator piv = new PlotInfoValidator();
                        piv.MediaMatchingPolicy = MatchingPolicy.MatchEnabled;
                        piv.Validate(pi);

                        pe = PlotFactory.CreatePublishEngine();
                        ppd = new PlotProgressDialog(false, 1, false);
                        ppd.IsVisible = false;
                        ppd.LowerPlotProgressRange = 0; ppd.UpperPlotProgressRange = 100; ppd.PlotProgressPos = 0;
                        ppd.OnBeginPlot();
                        pe.BeginPlot(ppd, null); begun = true;
                        pe.BeginDocument(pi, doc.Name, null, 1, true, stem); docBegun = true;
                        ppd.OnBeginSheet();
                        pe.BeginPage(new PlotPageInfo(), pi, true, null); pageBegun = true;
                        pe.BeginGenerateGraphics(null);
                        pe.EndGenerateGraphics(null);
                        pe.EndPage(null); pageBegun = false;
                        ppd.OnEndSheet();
                        pe.EndDocument(null); docBegun = false;
                        pe.EndPlot(null); begun = false;
                    }
                    tr.Commit();
                }

                // PNG 驱动可能补 .png / .PNG，等文件真正落盘
                string[] candidates = {
                    stem + ".png", stem + ".PNG", stem + ".jpg", stem + ".JPG",
                    stem + ".jpeg", stem + ".bmp", stem + ".BMP", stem + ".tif",
                    stem + ".tiff", stem
                };
                for (int i = 0; i < 25; i++)
                {
                    foreach (string f in candidates)
                    {
                        if (File.Exists(f))
                        {
                            try
                            {
                                if (new FileInfo(f).Length > 0) { madePath = f; return true; }
                            }
                            catch { }
                        }
                    }
                    Thread.Sleep(100);
                }
                return false;
            }
            catch (Exception ex)
            {
                Logger.Verbose("缩略图生成跳过：" + ex.Message);
                return false;
            }
            finally
            {
                if (pe != null)
                {
                    try { if (pageBegun) pe.EndPage(null); } catch { }
                    try { if (docBegun) pe.EndDocument(null); } catch { }
                    try { if (begun) { if (ppd != null) ppd.OnEndPlot(); pe.EndPlot(null); } } catch { }
                    try { pe.Dispose(); } catch { }
                }
                if (ppd != null) { try { ppd.Dispose(); } catch { } }
            }
        }
    }
}
