using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace MPlot
{
    // ================================================================ 枚举
    public enum SortMode { Priority, DrawNo, LayoutOrder, BlockPosition }
    /// <summary>AutoFromFrame 是默认项：图纸单位量到的图框实宽 / 纸张宽 → 自动反算出图比例（1:100 之类）。</summary>
    public enum ScaleMode { AutoFromFrame, OneToOne, ScaleToFit, Custom }
    /// <summary>合并通道优先级。内置合并零依赖，默认优先；GS 用于兜底特殊 PDF 结构。</summary>
    public enum MergeMode { GhostscriptFirst, BuiltInFirst, GhostscriptOnly }
    /// <summary>
    /// 图框属性读取模式。DisplayText（默认）：读动态块当前显示值——动态参数优先、
    /// 隐藏属性不读；RawAttribute：只读 ATTRIB 原始存储值，不过滤、不覆盖。
    /// 天正动态图框切换可见性后，图面显示的经常不是 ATTRIB 存储值，所以默认用显示文本。
    /// </summary>
    public enum AttrReadMode { DisplayText, RawAttribute }
    /// <summary>颜色输出快捷预设；选 Custom 时完全以 CTB 下拉为准。</summary>
    public enum ColorMode { Custom, Color, Monochrome, Grayscale }
    /// <summary>批量导出里一张图纸的独立状态（重试/结果窗口/清单状态列共用）。</summary>
    public enum SheetStatus { Pending, Exporting, Success, Failed, Skipped }
    /// <summary>一张图纸状态的中文显示（清单、结果窗口共用）。</summary>
    public static class SheetStatusNames
    {
        public static string Text(SheetStatus s)
        {
            switch (s)
            {
                case SheetStatus.Pending: return "待导出";
                case SheetStatus.Exporting: return "正在导出";
                case SheetStatus.Success: return "成功";
                case SheetStatus.Failed: return "失败";
                case SheetStatus.Skipped: return "已跳过";
                default: return "";
            }
        }
    }
    /// <summary>导出前检查里一项问题的严重程度：Error 阻断导出，Warning 只提醒、可确认继续。</summary>
    public enum PreflightSeverity { Error, Warning }
    /// <summary>导出前检查的问题种类。</summary>
    public enum PreflightIssueKind
    {
        EmptyFileName, IllegalFileName, ReservedFileName, DuplicateFileName, DuplicateDrawNo,
        InvalidWindow, InvalidSize, InvalidPaper, InvalidScale, OutputDirNotWritable, FileExists
    }
    /// <summary>导出前检查发现的一项问题：行号（从 0 计）+ 图号 + 原因；可修复的标 AutoFixable。</summary>
    public sealed class PreflightIssue
    {
        public int RowIndex { get; set; }
        public string DrawNo { get; set; }
        public PreflightIssueKind Kind { get; set; }
        public PreflightSeverity Severity { get; set; }
        public string Message { get; set; }
        public bool AutoFixable { get; set; }
        public PreflightIssue()
        {
            RowIndex = -1; DrawNo = ""; Message = "";
        }
        public override string ToString()
        {
            return "第 " + (RowIndex + 1) + " 行" + (string.IsNullOrEmpty(DrawNo) ? "" : " · 图号 " + DrawNo)
                + " · " + Message;
        }
    }
    /// <summary>一次导出前检查的完整结果。</summary>
    public sealed class PreflightResult
    {
        public List<PreflightIssue> Issues { get; set; }
        public PreflightResult() { Issues = new List<PreflightIssue>(); }
        public bool HasErrors
        {
            get
            {
                foreach (PreflightIssue i in Issues)
                    if (i.Severity == PreflightSeverity.Error) return true;
                return false;
            }
        }
        public bool HasWarnings
        {
            get
            {
                foreach (PreflightIssue i in Issues)
                    if (i.Severity == PreflightSeverity.Warning) return true;
                return false;
            }
        }
        public int CountOf(PreflightIssueKind kind)
        {
            int n = 0;
            foreach (PreflightIssue i in Issues) if (i.Kind == kind) n++;
            return n;
        }
    }

    // ================================================================ 纸张
    /// <summary>纸张定义。Preset 仅作显示/回显，真正参与匹配的是 WidthMm / HeightMm。</summary>
    public sealed class PaperSpec
    {
        public string Preset { get; set; }
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }
        public bool IsCustom { get; set; }

        public PaperSpec() { Preset = "A1"; WidthMm = 841; HeightMm = 594; }

        public override string ToString()
        {
            return string.Format("{0} ({1:0.#}×{2:0.#}mm)", Preset, WidthMm, HeightMm);
        }

        public PaperSpec Clone()
        {
            return new PaperSpec { Preset = Preset, WidthMm = WidthMm, HeightMm = HeightMm, IsCustom = IsCustom };
        }
    }

    /// <summary>
    /// 标准幅面 + 国标加长（GB/T 14689：沿长边按短边的 1/4 递增）。
    /// 注意：这里给的是「图框外框尺寸」，不是可打印区；匹配 PC3 时会留边距。
    /// </summary>
    public static class PaperPresets
    {
        public static readonly string[] Names = {
            "A0", "A1", "A2", "A3", "A4",
            "A0+1/4", "A0+1/2", "A1+1/4", "A1+1/2", "A1+3/4", "A2+1/4", "A2+1/2", "A2+3/4", "A3+1/2", "A3+3/4",
            "自定义"
        };

        /// <summary>按名称返回 宽×高（mm，横向）。A1+1/4 = 841+594/4 → 989.5×594。</summary>
        public static PaperSpec Get(string name)
        {
            double w, h;
            switch (name)
            {
                case "A0": w = 1189; h = 841; break;
                case "A1": w = 841; h = 594; break;
                case "A2": w = 594; h = 420; break;
                case "A3": w = 420; h = 297; break;
                case "A4": w = 297; h = 210; break;
                case "A0+1/4": w = 1189 + 841.0 / 4; h = 841; break;
                case "A0+1/2": w = 1189 + 841.0 / 2; h = 841; break;
                case "A1+1/4": w = 841 + 594.0 / 4; h = 594; break;
                case "A1+1/2": w = 841 + 594.0 / 2; h = 594; break;
                case "A1+3/4": w = 841 + 594.0 * 3 / 4; h = 594; break;
                case "A2+1/4": w = 594 + 420.0 / 4; h = 420; break;
                case "A2+1/2": w = 594 + 420.0 / 2; h = 420; break;
                case "A2+3/4": w = 594 + 420.0 * 3 / 4; h = 420; break;
                case "A3+1/2": w = 420 + 297.0 / 2; h = 297; break;
                case "A3+3/4": w = 420 + 297.0 * 3 / 4; h = 297; break;
                case "自定义": w = 841; h = 594; break;
                default: w = 841; h = 594; name = "A1"; break;
            }
            return new PaperSpec { Preset = name, WidthMm = w, HeightMm = h, IsCustom = name == "自定义" };
        }

        /// <summary>解析清单纸张列里的显示文字回纸张定义：接受 "A1"、"自定义"、"自定义 880×640mm"、"A1+1/2"。</summary>
        public static bool TryParseDisplay(string text, out PaperSpec spec)
        {
            spec = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim();
            // "自定义 880×640mm"：按实测尺寸还原自定义纸张
            if (t.StartsWith("自定义"))
            {
                string rest = t.Substring("自定义".Length).Trim();
                if (rest.Length == 0) { spec = Get("自定义"); return true; }
                rest = rest.Replace("mm", "").Replace("MM", "").Trim();
                string[] wh = rest.Split(new char[] { '×', 'x', 'X' }, StringSplitOptions.RemoveEmptyEntries);
                double w, h;
                if (wh.Length == 2
                    && double.TryParse(wh[0].Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out w)
                    && double.TryParse(wh[1].Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out h)
                    && w > 0 && h > 0)
                {
                    spec = new PaperSpec { Preset = "自定义", WidthMm = w, HeightMm = h, IsCustom = true };
                    return true;
                }
                return false;
            }
            // 标准预设名：取第一个空格前的部分（"A1 841×594mm" 这类也认）
            string name = t.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
            foreach (string n in Names)
            {
                if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                { spec = Get(n); return true; }
            }
            return false;
        }

        /// <summary>按尺寸反查最接近的预设名，给「框选图框」自动识别纸张用。</summary>
        public static PaperSpec Guess(double widthMm, double heightMm)
        {
            string best = "自定义";
            double bestErr = double.MaxValue;
            foreach (string n in Names)
            {
                if (n == "自定义") continue;
                PaperSpec p = Get(n);
                double err = Math.Abs(p.WidthMm - widthMm) + Math.Abs(p.HeightMm - heightMm);
                // 也允许旋转 90° 后匹配
                double errR = Math.Abs(p.HeightMm - widthMm) + Math.Abs(p.WidthMm - heightMm);
                if (Math.Min(err, errR) < bestErr) { bestErr = Math.Min(err, errR); best = n; }
            }
            // 吸附放宽到 10%：图框包围盒常比标称纸多几毫米（外框线、图签伸出），
            // 6% 时 A1 实测 870×620 这类只大 3% 左右的也会掉进自定义；10% 仍远小于相邻幅面差距。
            PaperSpec r = bestErr < Math.Max(widthMm, heightMm) * 0.10
                ? Get(best)
                : new PaperSpec { Preset = "自定义", WidthMm = widthMm, HeightMm = heightMm, IsCustom = true };
            return r;
        }

        /// <summary>常见出图比例（1:2 … 1:1000）。同一图框在 CAD 里常以 1:100、1:150 插入，
        /// 实测尺寸是纸张 × 比例；只按实测尺寸查会掉进自定义。按从小到大试，还原后命中标准幅面即认。</summary>
        private static readonly double[] ScaleDivisors = {
            1, 2, 2.5, 4, 5, 10, 20, 25, 30, 50, 60, 75, 100, 150, 200, 250, 500, 1000
        };

        /// <summary>按插入比例还原后的尺寸反查纸张。sx/sy 是块参照的插入比例（X/Y）；
        /// 旋转 90° 时 X/Y 对调，两种配对都试。先按真实插入比例还原（第零遍），
        /// 对不上再全量比对全局最小相对误差。prefer 参数已废弃（库纸张不再优先，
        // 否则库里记错的纸张会压过量出来的真实纸张），调用方传 "" 即可。
        /// 猜不到标准幅面时返回自定义（调用方应保留库纸张，不要拿它覆盖）。</summary>
        public static PaperSpec GuessScaled(double widthMm, double heightMm, double sx, double sy, string prefer)
        {
            if (sx <= 0 || double.IsNaN(sx) || double.IsInfinity(sx)) sx = 1;
            if (sy <= 0 || double.IsNaN(sy) || double.IsInfinity(sy)) sy = 1;
            // 第零遍：先按块参照真实的插入比例还原（图上这张图框的真实纸张），
            // 能对上标准幅面就直接认——库里记的纸张不能反过来覆盖图上的真实尺寸。
            // 反例：A1 以 1:100 插入，实测 84100×59400，库里若记成 A3，旧的
            // 库优先会试 divisor 2 拼出 A3（84000×59400 既是 A1×100 也是 A3×200），
            // 纸张与比例全错（2026-11-19 真机反馈：真实 A1 1:100 显示成 A3 1:200）。
            // 只有真实比例还原后对不上任何标准幅面（如比例 baked 进定义、sx=1），
            // 才往下走全量比对（全局最小相对误差，不再库优先——库里记错的纸张
            // 会压过量出来的真实纸张，模拟 13 个 case 已验：拿掉库优先后全对）。
            string scaleFirst = MatchPreset(widthMm / sx, heightMm / sy);
            if (scaleFirst == "") scaleFirst = MatchPreset(widthMm / sy, heightMm / sx);
            if (scaleFirst != "") return Get(scaleFirst);
            // 第二遍：全量找「相对误差最小」的（幅面，比例）组合。
            // 不能按比例从小到大取第一个就中的——小比例下大一号纸也可能落在 10% 吸附带内
            // （如 1:150 的 A1 在 1:100 下会误吸成 A0），必须比完全局误差。
            string bestName = ""; double bestRel = double.MaxValue;
            foreach (double d in ScaleDivisors)
            {
                foreach (string n in Names)
                {
                    if (n == "自定义") continue;
                    PaperSpec p = Get(n);
                    double r1 = RelErr(widthMm / sx / d, heightMm / sy / d, p);
                    double r2 = RelErr(widthMm / sy / d, heightMm / sx / d, p);
                    double r = Math.Min(r1, r2);
                    if (r < bestRel) { bestRel = r; bestName = n; }
                }
            }
            if (bestName != "" && bestRel < 0.10) return Get(bestName);
            return Guess(widthMm, heightMm);
        }

        /// <summary>按尺寸反查标准幅面名（相对误差之和 &lt; 10%，含 90° 旋转）；对不上返回 ""。</summary>
        private static string MatchPreset(double w, double h)
        {
            if (w <= 0 || h <= 0) return "";
            string bestName = ""; double bestRel = double.MaxValue;
            foreach (string n in Names)
            {
                if (n == "自定义") continue;
                PaperSpec p = Get(n);
                double r = RelErr(w, h, p);
                if (r < bestRel) { bestRel = r; bestName = n; }
            }
            return bestRel < 0.10 ? bestName : "";
        }

        /// <summary>尺寸与预设的相对误差之和（双向都算，取小值；用于比例吸附的全局比较）。</summary>
        private static double RelErr(double w, double h, PaperSpec p)
        {
            if (w <= 0 || h <= 0) return double.MaxValue;
            double e1 = Math.Abs(p.WidthMm - w) / p.WidthMm + Math.Abs(p.HeightMm - h) / p.HeightMm;
            double e2 = Math.Abs(p.HeightMm - w) / p.HeightMm + Math.Abs(p.WidthMm - h) / p.WidthMm;
            return Math.Min(e1, e2);
        }

        /// <summary>尺寸是否与指定预设吻合（相对误差之和 &lt; 10%，含 90° 旋转；与 Guess 吸附同阈）。</summary>
        private static bool MatchesPreset(double w, double h, string name)
        {
            if (w <= 0 || h <= 0) return false;
            PaperSpec p = Get(name);
            if (p.IsCustom) return false;
            double e1 = Math.Abs(p.WidthMm - w) / p.WidthMm + Math.Abs(p.HeightMm - h) / p.HeightMm;
            double e2 = Math.Abs(p.HeightMm - w) / p.HeightMm + Math.Abs(p.WidthMm - h) / p.WidthMm;
            return Math.Min(e1, e2) < 0.10;
        }
    }

    // ================================================================ 单条图框配置
    /// <summary>
    /// 图框库的一行。表格列对应关系：
    /// 序号=Seq｜图框对应的图块=BlockName｜对应纸张=Paper｜排序优先级别=Priority｜删除=Deleted
    /// 文件命名规则=NameTemplate｜图号(A)=TagDrawNo｜版次(B)=TagRev｜【补】图名(C)=TagTitle
    /// Tag* 里存的是「该图框块中对应的属性 Tag 名」，不是图号本身。
    /// </summary>
    public sealed class FrameEntry
    {
        public int Seq { get; set; }
        public string BlockName { get; set; }
        public PaperSpec Paper { get; set; }
        public int Priority { get; set; }
        public bool Deleted { get; set; }
        public string NameTemplate { get; set; }

        public string TagDrawNo { get; set; }
        public string TagTitle { get; set; }
        public string TagRev { get; set; }

        public bool ReadDrawNo { get; set; }
        public bool ReadTitle { get; set; }
        public bool ReadRev { get; set; }

        /// <summary>打印比例分子（图纸单位）；0 = 跟随全局设置。用于「以 1:100 出 A1」这类强制比例。</summary>
        public double ScaleNumerator { get; set; }
        /// <summary>打印比例分母（图纸单位）；0 = 跟随全局设置。</summary>
        public double ScaleDenominator { get; set; }
        /// <summary>标题栏所在方位，用于无属性块时按位置猜文字：bottom-right / bottom-left / top-right / top-left / auto</summary>
        public string TitleBarHint { get; set; }

        /// <summary>
        /// 锚点/区域归一化坐标的参照系（P0-6）。
        /// 0 = 存量旧语义：相对「WCS 轴对齐包围盒」。只在非旋转、非镜像图框上数学成立。
        /// 1 = 新语义：相对「块定义局部包围盒」，应用时走 BlockTransform，旋转/镜像/任意角度都正确。
        /// 缺省 0：老图框库读进来就是 0，行为不变；新录入一律写 1。
        /// </summary>
        public int AnchorSpace { get; set; }

        /// <summary>
        /// 「点取图号 / 图名范围」存的区域，用相对图框外框的归一化坐标 (0~1)：
        /// (DnX0,DnY0)-(DnX1,DnY1)=图号，(TtX0,TtY0)-(TtX1,TtY1)=图名。
        /// -1 表示未点取。批打时按每张图框的实际几何换算回 WCS 区域读当前图的文字，
        /// 所以每张图纸号/图名各不相同、不会撞名。同时兼容块属性和普通文字两种形式。
        /// 参照系见 AnchorSpace。
        /// </summary>
        public double DnX0 { get; set; }
        public double DnY0 { get; set; }
        public double DnX1 { get; set; }
        public double DnY1 { get; set; }
        public double TtX0 { get; set; }
        public double TtY0 { get; set; }
        public double TtX1 { get; set; }
        public double TtY1 { get; set; }

        /// <summary>
        /// 「人工点选确认」的锚点（相对图框外框归一化 0~1）：用户框出范围后，从候选文字里点选了
        /// 哪段是图号/图名，就记住那段文字的中心点。批打时按同一相对位置找最近的文字，
        /// 比「区域内打分猜」更准。-1 表示未点选确认。
        /// </summary>
        public double DnAnchorX { get; set; }
        public double DnAnchorY { get; set; }
        public double TtAnchorX { get; set; }
        public double TtAnchorY { get; set; }
        /// <summary>录入时人工点选确认的样例值，仅用于界面提示与核对，不参与批打取值。</summary>
        public string DnSample { get; set; }
        public string TtSample { get; set; }

        /// <summary>备注（不参与逻辑，方便项目复用时写说明）</summary>
        public string Note { get; set; }

        public bool HasDrawNoRegion { get { return DnX0 >= 0 && DnX1 > DnX0 && DnY1 > DnY0; } }
        public bool HasTitleRegion { get { return TtX0 >= 0 && TtX1 > TtX0 && TtY1 > TtY0; } }
        public bool HasDnAnchor { get { return DnAnchorX >= 0 && DnAnchorY >= 0; } }
        public bool HasTtAnchor { get { return TtAnchorX >= 0 && TtAnchorY >= 0; } }

        public FrameEntry()
        {
            BlockName = "";
            Paper = new PaperSpec();
            Priority = 10;
            NameTemplate = Naming.DefaultTemplate;
            TagDrawNo = "";
            TagTitle = "";
            TagRev = "";
            ReadDrawNo = true;
            ReadTitle = true;
            ReadRev = true;
            TitleBarHint = "auto";
            DnX0 = DnY0 = DnX1 = DnY1 = -1;
            TtX0 = TtY0 = TtX1 = TtY1 = -1;
            DnAnchorX = DnAnchorY = -1;
            TtAnchorX = TtAnchorY = -1;
            DnSample = "";
            TtSample = "";
            Note = "";
        }

        public FrameEntry Clone()
        {
            FrameEntry f = (FrameEntry)MemberwiseClone();
            f.Paper = Paper == null ? new PaperSpec() : Paper.Clone();
            return f;
        }
    }

    // ================================================================ 原子落盘（P0-3）
    /// <summary>
    /// 配置 / 图框库的落盘与坏文件隔离工具（P0-3）。
    /// 旧实现直接 File.WriteAllText 截断重写：写一半断电、记事本存成 ANSI、
    /// 两个 CAD 同时保存，都会让配置/图框库静默变成默认值，下次保存再把原文件覆盖掉。
    /// </summary>
    internal static class ConfigStore
    {
        /// <summary>
        /// 原子写文件：先写同目录临时文件，成功后替换目标，并保留一份 .bak。
        /// ① 写临时文件再替换（File.Replace 有旧文件时原子替换并自动生成备份）；
        /// ② 首次写入（无旧文件）用 Move 落地；
        /// ③ 无论哪条路径都额外留一份 .bak，坏文件还能人工救。
        /// </summary>
        internal static void AtomicWriteAllText(string path, string content)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentNullException("path");
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            try
            {
                File.WriteAllText(tmp, content, new UTF8Encoding(false));
                // 写完先确认落盘完整（0 字节视为失败，绝不拿去替换好文件）
                FileInfo fi = new FileInfo(tmp);
                if (!fi.Exists || fi.Length == 0) throw new IOException("临时文件写入后为空，已放弃替换");

                if (File.Exists(path))
                {
                    try
                    {
                        // File.Replace：原子替换 + 自动把旧文件留成 .bak
                        File.Replace(tmp, path, path + ".bak", true);
                        return;
                    }
                    catch (Exception ex)
                    {
                        // 跨卷/权限等场景 Replace 失败：退回「先备份再 Move」，仍不直接截断原文件
                        Logger.Verbose("File.Replace 失败，改用备份 + Move：" + ex.Message);
                        try { File.Copy(path, path + ".bak", true); } catch { }
                        File.Delete(path);
                        File.Move(tmp, path);
                        return;
                    }
                }
                File.Move(tmp, path);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        /// <summary>
        /// 读取失败时把坏文件改名保留（frames.json → frames.json.corrupt-时间戳），
        /// 绝不让后续 Save 用默认值把它覆盖掉（P0-3）。
        /// </summary>
        internal static string QuarantineCorrupt(string path)
        {
            try
            {
                if (!File.Exists(path)) return "";
                string dst = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Move(path, dst);
                Logger.Warn("已把损坏的文件改名保留：" + dst);
                return dst;
            }
            catch (Exception ex)
            {
                Logger.Warn("损坏文件改名保留失败：" + ex.Message);
                return "";
            }
        }
    }

    // ================================================================ 图框库
    public sealed class FrameLibrary
    {
        public int Version { get; set; }
        public string ProjectName { get; set; }
        public List<FrameEntry> Frames { get; set; }

        public FrameLibrary() { Version = 1; ProjectName = ""; Frames = new List<FrameEntry>(); }

        private static string StoreDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MPlot"); }
        }
        public static string DefaultPath { get { return Path.Combine(StoreDir, "frames.json"); } }

        public static string EnsureDir()
        {
            if (!Directory.Exists(StoreDir)) Directory.CreateDirectory(StoreDir);
            return StoreDir;
        }

    public static FrameLibrary Load()
    {
        LastLoadError = "";
        try
        {
            if (File.Exists(DefaultPath))
            {
                string json = File.ReadAllText(DefaultPath, Encoding.UTF8);
                FrameLibrary lib = MiniJson.ToObject<FrameLibrary>(json);
                if (lib != null && lib.Frames != null)
                {
                    for (int i = 0; i < lib.Frames.Count; i++)
                    {
                        if (lib.Frames[i].Paper == null) lib.Frames[i].Paper = PaperPresets.Get("A1");
                        // 存量升级：空模板或老默认 A_C_B → 新默认（图号_图名_图框大小）；用户自定义模板原样保留
                        string t = lib.Frames[i].NameTemplate;
                        if (string.IsNullOrWhiteSpace(t) || t == "A_C_B" || t == "A_C_T")
                            lib.Frames[i].NameTemplate = Naming.DefaultTemplate;
                    }
                    return lib;
                }
                // ★ P0-3：文件在但解析不出结构 = 坏文件。旧实现只写日志回落默认库，
                //   下一次 Save 就把用户的图框库彻底覆盖掉。现在改名保留并弹窗告知。
                string kept = ConfigStore.QuarantineCorrupt(DefaultPath);
                LastLoadError = "图框库文件已损坏，无法读取。已改名保留为："
                    + (string.IsNullOrEmpty(kept) ? DefaultPath : kept)
                    + "\r\n本次使用默认图框库；请检查该文件或从 .bak 恢复。";
                Logger.Warn(LastLoadError);
            }
        }
        catch (Exception ex)
        {
            string kept = ConfigStore.QuarantineCorrupt(DefaultPath);
            LastLoadError = "图框库读取失败：" + ex.Message
                + (string.IsNullOrEmpty(kept) ? "" : "\r\n原文件已改名保留为：" + kept)
                + "\r\n本次使用默认图框库。";
            Logger.Warn("图框库读取失败，已回落默认库：" + ex.Message);
        }
        return CreateDefault();
    }

    /// <summary>★ P0-3：最近一次 Load 失败的原因（供 UI 弹窗告知用户）；成功时为空串。</summary>
    public static string LastLoadError { get; private set; }

    public void Save()
    {
        EnsureDir();
        Renumber();
        ConfigStore.AtomicWriteAllText(DefaultPath, MiniJson.Stringify(this));
    }

    /// <summary>导出整套项目图框库配置（含版本、项目名、全部条目），供项目复用。</summary>
    public void ExportTo(string path)
    {
        File.WriteAllText(path, MiniJson.Stringify(this), new UTF8Encoding(false));
    }

    /// <summary>导入；mode=replace 覆盖 / merge 按块名合并（同块名以导入文件为准）。</summary>
    public static FrameLibrary ImportFrom(string path, FrameLibrary current, bool merge)
    {
        FrameLibrary incoming = MiniJson.ToObject<FrameLibrary>(File.ReadAllText(path, Encoding.UTF8));
        if (incoming == null || incoming.Frames == null) throw new InvalidDataException("不是有效的图框库文件");
        foreach (FrameEntry f in incoming.Frames) if (f.Paper == null) f.Paper = PaperPresets.Get("A1");
        if (!merge) { incoming.Save(); return incoming; }

        FrameLibrary result = current ?? new FrameLibrary();
        result.ProjectName = incoming.ProjectName;
        foreach (FrameEntry f in incoming.Frames)
        {
            FrameEntry old = result.Frames.FirstOrDefault(x => string.Equals(x.BlockName, f.BlockName, StringComparison.OrdinalIgnoreCase));
            if (old == null) result.Frames.Add(f);
            else
            {
                int seq = old.Seq;
                int idx = result.Frames.IndexOf(old);
                result.Frames[idx] = f;
                result.Frames[idx].Seq = seq;
            }
        }
        result.Save();
        return result;
    }

    public void Renumber()
    {
        for (int i = 0; i < Frames.Count; i++) Frames[i].Seq = i + 1;
    }

    public IEnumerable<FrameEntry> Active { get { return Frames.Where(f => !f.Deleted && !string.IsNullOrWhiteSpace(f.BlockName)); } }

    /// <summary>首次运行的示例库：天正 / 常见设计院图框块名，用户可直接改或删。</summary>
    public static FrameLibrary CreateDefault()
    {
        FrameLibrary lib = new FrameLibrary { ProjectName = "默认项目" };
        string[] demo = { "A1图框", "A2图框", "A3图框", "TK_A1", "TK_A2", "图框_A1", "TCH_TITLE_A1" };
        int i = 0;
        foreach (string n in demo)
        {
            string sz = n.Contains("A2") ? "A2" : (n.Contains("A3") ? "A3" : "A1");
            lib.Frames.Add(new FrameEntry
            {
                Seq = ++i,
                BlockName = n,
                Paper = PaperPresets.Get(sz),
                Priority = 10 + i,
                NameTemplate = Naming.DefaultTemplate,
                TagDrawNo = "图号",
                TagTitle = "图名",
                TagRev = "版次",
                Note = "示例条目，按你的图框实际块名修改"
            });
        }
        return lib;
    }
}

// ================================================================ 全局配置
/// <summary>打印设置 / 其余设置 两个面板共用的持久化配置。</summary>
    public sealed class GlobalConfig
    {
        // ---- 打印设置 ----
        public string PlotDevice { get; set; }
        public string StyleSheet { get; set; }
        public ColorMode ColorMode { get; set; }
        public bool PlotWithPlotStyles { get; set; }
        public bool PlotWithLineweights { get; set; }
        public bool PlotCentered { get; set; }
        public double PlotOffsetX { get; set; }           // mm，打印原点偏移
        public double PlotOffsetY { get; set; }
        public double WindowMarginMm { get; set; }        // 四边留白（mm）：可调，默认 2.0；只通过比例缩小留白，图框外框（窗口）本身绝不外扩，保持标准
        public ScaleMode ScaleMode { get; set; }
        public double CustomScaleNumerator { get; set; }
        public double CustomScaleDenominator { get; set; }
        /// <summary>1 个图形单位 = 多少 mm。null/0 = 从 DWG 的 INSUNITS 自动推断；建筑图一般 mm=1。</summary>
        public double MmPerDrawingUnit { get; set; }
        public bool RotateToBestFit { get; set; }         // 图框旋转 90° 时自动把纸张转过来
        public bool HideSystemPrinters { get; set; }
        /// <summary>配置版本号：用于一次性迁移。</summary>
        public int ConfigVersion { get; set; }
        /// <summary>自动编排模块菜单入口开关；命令 KB_AutoArrange 始终保留。</summary>
        public bool EnableAutoArrange { get; set; }

        // ---- 其余设置 ----
        public string OutputDir { get; set; }             // 空 = 当前 DWG 同目录 \PDF输出
        public string GhostscriptPath { get; set; }
        public bool MergePdf { get; set; }
        public string MergedFileName { get; set; }
        public MergeMode MergeMode { get; set; }
        public bool OverwriteExisting { get; set; }
        public bool KeepSinglePdfsAfterMerge { get; set; }

        public bool CatalogCsv { get; set; }
        public string CatalogCsvName { get; set; }
        public bool CatalogTable { get; set; }
        public double TableTextHeightMm { get; set; }
        public double TableColumnWidthsMm { get; set; }
        public bool TableAskForInsertPoint { get; set; }

        public SortMode SortMode { get; set; }
        public bool SortDescending { get; set; }
        public string ProjectPrefix { get; set; }
        public string DateFormat { get; set; }
        /// <summary>★ 第三轮：文件名里 {序号} 的位数（1~6，默认 2 → 01、02…）。</summary>
        public int IndexDigits { get; set; }
        /// <summary>★ 第三轮：{序号} 的起始值（默认 1；从 0 或 100 起编号都支持）。</summary>
        public int IndexStart { get; set; }
        /// <summary>★ 第三轮：{序号} 前面固定加的字符（如 "DWG-"）。空 = 不加。</summary>
        public string IndexPrefix { get; set; }
        /// <summary>★ 第三轮：{序号} 后面固定加的字符（如 "_"）。空 = 不加。</summary>
        public string IndexSuffix { get; set; }
        /// <summary>命名模板符号 → 字段。默认 A=图号 B=版次 C=图名 T=版次(兼容别名) N=序号 D=日期 P=项目前缀</summary>
        public Dictionary<string, string> TokenMap { get; set; }

        public bool ScanPaperSpace { get; set; }
        public bool ScanXrefFrames { get; set; }
        public bool RectFrameFallback { get; set; }       // 图框是普通矩形多段线时的兜底
        /// <summary>
        /// ★ 第三批「没录入也能先用」：未录入图框库的块，只要看起来像图框
        /// （块名带图框关键词，或还原插入比例后命中标准幅面）就自动收进清单，
        /// 纸张按实测自动识别，来源标「未录入·自动识别」并标红提醒。
        /// 默认开——第一次用的人不录图框库也能直接出图；误收的行在清单里删掉即可。
        /// </summary>
        public bool AutoRecognizeUnknownFrames { get; set; }
        public bool TitleBarTextFallback { get; set; }    // 块无属性时，按标题栏位置找文字
        /// <summary>图框属性读取模式：DisplayText 读动态块显示值（默认），RawAttribute 只读 ATTRIB 存储值。</summary>
        public AttrReadMode AttrReadMode { get; set; }
        public bool IgnoreEmptyNames { get; set; }
        public double DuplicateIouThreshold { get; set; } // 嵌套/重叠图框去重阈值
        /// <summary>
        /// 框选范围命中图框的判据：交叠面积 ÷ 图框面积 ≥ 该值才算选中。
        /// 默认 0.5（框住一半以上）。旧实现按「图框中心是否落在框内」判定，
        /// 框住 80% 但不含中心会漏选、中心在框内而大半在框外会误选（审计 P1）。
        /// </summary>
        public double RegionOverlapRatio { get; set; }
        public bool DisableBackgroundPlot { get; set; }
        public string DefaultPrinter { get; set; }        // 批打到纸张用
        public int PaperCopies { get; set; }

        private static GlobalConfig _current;
        public static GlobalConfig Current
        {
            get { return _current ?? (_current = Load()); }
        }

        public static string ConfigPath { get { return Path.Combine(FrameLibrary.EnsureDir(), "config.json"); } }

        public static GlobalConfig Load()
        {
            GlobalConfig c = new GlobalConfig();
            c.SetDefaults();
            LastLoadError = "";
            try
            {
                if (File.Exists(ConfigPath)) MiniJson.Populate(File.ReadAllText(ConfigPath, Encoding.UTF8), c);
            }
            catch (Exception ex)
            {
                // ★ P0-3：配置损坏时旧实现只写日志回落默认，下次 Save 直接覆盖原文件。
                // 现在把坏文件改名保留，并留下原因供 UI 弹窗告知。
                string kept = ConfigStore.QuarantineCorrupt(ConfigPath);
                LastLoadError = "打印设置文件已损坏，无法读取：" + ex.Message
                    + (string.IsNullOrEmpty(kept) ? "" : "\r\n原文件已改名保留为：" + kept)
                    + "\r\n本次使用默认设置。";
                Logger.Warn("配置读取失败，使用默认值：" + ex.Message);
            }
            MigrateConfig(c);
            return c;
        }

        /// <summary>★ P0-3：最近一次 Load 失败的原因（供 UI 弹窗告知用户）；成功时为空串。</summary>
        public static string LastLoadError { get; private set; }

        /// <summary>
        /// ★ 第三批：把保存前的 JSON 灌回实例。设置窗落盘失败时用它回滚内存，
        /// 保证「内存 = 磁盘」，绝不出现「内存已改、磁盘没改」后静默走人（审计 P1）。
        /// </summary>
        public static void RestoreFromJson(GlobalConfig c, string json)
        {
            if (c == null || string.IsNullOrEmpty(json)) return;
            MiniJson.Populate(json, c);
        }

        /// <summary>
        /// 一次性配置迁移。
        /// ★ 第三批：旧的「打印前整批预览」开关（PreviewBeforePrint）已彻底删除——
        ///   设置窗没有勾选框、UI 也从不注册预览回调，用户改不了也用不上，纯属死开关。
        ///   现在预览只走清单行「预览」按钮（直接出 PDF，预览所见 = 导出所得）。
        ///   老配置文件里的该字段会被 MiniJson.Populate 当未知字段忽略，不影响读取。
        /// </summary>
        private static void MigrateConfig(GlobalConfig c)
        {
            try
            {
                if (c.ConfigVersion >= 3) return;   // 已是新版本，无需迁移
                c.ConfigVersion = 3;
                try { c.Save(); } catch { }
            }
            catch { }
        }

        public void Save()
        {
            FrameLibrary.EnsureDir();
            ConfigStore.AtomicWriteAllText(ConfigPath, MiniJson.Stringify(this));
        }

        private void SetDefaults()
        {
            PlotDevice = "DWG To PDF.pc3";
            StyleSheet = "monochrome.ctb";
            ColorMode = ColorMode.Custom;
            PlotWithPlotStyles = true;
            PlotWithLineweights = true;
            PlotCentered = true;
            PlotOffsetX = 0; PlotOffsetY = 0;
            WindowMarginMm = 2.0;
            ScaleMode = ScaleMode.AutoFromFrame;
            CustomScaleNumerator = 1; CustomScaleDenominator = 100;
            MmPerDrawingUnit = 0;   // 0 = 读 INSUNITS 自动推断
            RotateToBestFit = true;
            HideSystemPrinters = true;
            ConfigVersion = 0;            // 0 = 尚未迁移；Load() 里 MigrateConfig 会升到 3
            EnableAutoArrange = true;     // 新模块默认开：只多一个菜单项，不影响既有打印流程

            OutputDir = "";
            GhostscriptPath = "";
            MergePdf = true;
            MergedFileName = "图纸合集.pdf";
            MergeMode = MergeMode.BuiltInFirst;
            OverwriteExisting = false;
            KeepSinglePdfsAfterMerge = true;

            CatalogCsv = true;
            CatalogCsvName = "图纸目录.csv";
            CatalogTable = false;
            TableTextHeightMm = 3.5;
            TableColumnWidthsMm = 40;
            TableAskForInsertPoint = true;

            SortMode = SortMode.Priority;
            SortDescending = false;
            ProjectPrefix = "";
            DateFormat = "yyyyMMdd";
            // ★ 第三轮（参照原版「序号、顺序设置」）：序号位数 / 起始 / 前后缀独立设置。
            //   默认 2 位、从 1 开始、无前后缀 → 输出 "01" "02"…，与旧版完全一致（不改变已有习惯）。
            IndexDigits = 2;
            IndexStart = 1;
            IndexPrefix = "";
            IndexSuffix = "";
            TokenMap = new Dictionary<string, string>
            {
                { "A", "图号" }, { "B", "版次" }, { "C", "图名" },
                { "T", "版次" }, { "N", "序号" }, { "D", "日期" }, { "P", "项目前缀" }
            };

            ScanPaperSpace = false;
            ScanXrefFrames = false;
            RectFrameFallback = true;
            AutoRecognizeUnknownFrames = true;   // ★ 第三批：默认开，没录入图框库也能先出图
            TitleBarTextFallback = true;
            AttrReadMode = AttrReadMode.DisplayText;
            IgnoreEmptyNames = false;
            DuplicateIouThreshold = 0.90;
            RegionOverlapRatio = 0.50;
            DisableBackgroundPlot = true;
            DefaultPrinter = "";
            PaperCopies = 1;
        }

        public string EffectiveOutputDir(string dwgPath)
        {
            if (!string.IsNullOrWhiteSpace(OutputDir)) return OutputDir;
            string dir = string.IsNullOrWhiteSpace(dwgPath) ? FrameLibrary.EnsureDir() : Path.GetDirectoryName(dwgPath);
            if (string.IsNullOrEmpty(dir)) dir = FrameLibrary.EnsureDir();
            return Path.Combine(dir, "PDF输出");
        }
    }
}
