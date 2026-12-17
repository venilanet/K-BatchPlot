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
    /// <summary>
    /// 导出 PDF 后自动打开策略。v4.0.15：按真机反馈彻底取消「每张打开」入口，
    /// 默认不打开；仅保留可选的「整批结束打开一次」。老配置一律迁移到「不打开」。
    /// </summary>
    public enum OpenPdfMode { None, EverySheet, AfterBatch }   // EverySheet 仅兼容旧配置反序列化；界面与执行链路已移除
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
        InvalidWindow, InvalidSize, InvalidPaper, InvalidScale, OutputDirNotWritable, FileExists,
        DiskSpaceLow,  // 第二轮审核 P1-5：输出盘剩余空间不足以容纳本批 PDF
        ScaleUnverified // ★ v4.0.11：默认 1:100 兜底但短边校验未过，比例待手动校准（Warning）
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
            "A0+1/8", "A0+1/4", "A0+3/8", "A0+1/2", "A0+5/8", "A0+3/4", "A0+7/8", "A0+1",
            "A1+1/4", "A1+1/2", "A1+3/4", "A1+1",
            "A2+1/4", "A2+1/2", "A2+3/4", "A2+1",
            "A3+1/4", "A3+1/2", "A3+3/4", "A3+1",
            "自定义"
        };

        /// <summary>幅面名匹配容差：相对误差和 &lt; 2% 或单边偏差 ≤ 3mm（v4.0.12 回调）。
        /// v4.0.12 按 MSteel 口径改用「长边分数加长」后，相邻档长边差 12.5%~25%，
        /// 但任意非标加长（如 925×420）离邻近档可能只有 3%~4%，4% 容差会把它误吸附成标准档
        /// （925 被认成 A2+1/2 891），导致尺寸与比例都错。2%/3mm 既容得下外框绘制误差，
        /// 也不会把非标尺寸误认成预设档。</summary>
        public const double MatchRelTol = 0.02;
        public const double MatchAbsTolMm = 3.0;

        /// <summary>
        /// ★ v4.0.12：加长口径改为 MSteel/M_PDF.pmp 拆解实测的「长边分数加长」：
        ///   长边 = 基档长边 × (1 + 分数) 四舍五入到整 mm，短边保持基档短边。
        ///   例：A2+1/4 = 594×1.25 = 743×420（旧口径按短边加 105 得 699×420，与图纸/对方介质表差 44mm，
        ///   这正是 A1/A2 加长图框认不出、被当标准档把比例放大成 1:125/1:150 的根因）。
        ///   分档：A0 八档（1/8 步进）、A1/A2/A3 四档（1/4 步进）；A3 加长是对照同口径补的。
        ///   介质尺寸（PMP）在标称基础上宽高各 +2mm，见 PdfMediaTable。
        /// </summary>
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
                case "自定义": w = 841; h = 594; break;
                default:
                    if (TryParseExtendedName(name, out w, out h)) break;
                    w = 841; h = 594; name = "A1"; break;
            }
            return new PaperSpec { Preset = name, WidthMm = w, HeightMm = h, IsCustom = name == "自定义" };
        }

        /// <summary>解析「A0+1/8」「A2+1/4」这类长边分数加长名 → 标称宽×高（横向）。</summary>
        public static bool TryParseExtendedName(string name, out double w, out double h)
        {
            w = 0; h = 0;
            if (string.IsNullOrEmpty(name)) return false;
            int plus = name.IndexOf('+');
            if (plus <= 0 || plus + 1 >= name.Length) return false;
            string baseName = name.Substring(0, plus).Trim().ToUpperInvariant();
            PaperSpec bs;
            if (baseName == "A0") bs = new PaperSpec { Preset = "A0", WidthMm = 1189, HeightMm = 841 };
            else if (baseName == "A1") bs = new PaperSpec { Preset = "A1", WidthMm = 841, HeightMm = 594 };
            else if (baseName == "A2") bs = new PaperSpec { Preset = "A2", WidthMm = 594, HeightMm = 420 };
            else if (baseName == "A3") bs = new PaperSpec { Preset = "A3", WidthMm = 420, HeightMm = 297 };
            else if (baseName == "A4") bs = new PaperSpec { Preset = "A4", WidthMm = 297, HeightMm = 210 };
            else return false;
            string frac = name.Substring(plus + 1).Trim();
            string[] parts = frac.Split('/');
            double k;
            if (parts.Length == 1)
            {
                // 整数档（如 A0+1 / A2+1）
                if (!double.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out k) || k <= 0) return false;
            }
            else
            {
                double num, den;
                if (parts.Length != 2
                    || !double.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out num)
                    || !double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out den)
                    || num <= 0 || den <= 0) return false;
                k = num / den;
            }
            double baseLong = Math.Max(bs.WidthMm, bs.HeightMm);
            double baseShort = Math.Min(bs.WidthMm, bs.HeightMm);
            double nl = Math.Round(baseLong * (1.0 + k), 0, MidpointRounding.AwayFromZero);
            if (nl <= baseLong || baseShort <= 0) return false;
            w = nl; h = baseShort;
            return true;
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
            // v4.0.10：「A2加长 925×420」这类任意加长幅面的显示文字
            if (name.Length > 2 && name.EndsWith("加长", StringComparison.Ordinal))
            {
                string bn = name.Substring(0, name.Length - 2);
                foreach (string n in Names)
                {
                    if (!string.Equals(n, bn, StringComparison.OrdinalIgnoreCase)) continue;
                    PaperSpec bs = Get(n);
                    double gw = bs.WidthMm, gh = bs.HeightMm;
                    string rest = t.Substring(name.Length).Trim().Replace("mm", "").Replace("MM", "").Trim();
                    if (rest.Length > 0)
                    {
                        string[] wh = rest.Split(new char[] { '×', 'x', 'X' }, StringSplitOptions.RemoveEmptyEntries);
                        double pw, ph;
                        if (wh.Length == 2
                            && double.TryParse(wh[0].Trim(), System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out pw)
                            && double.TryParse(wh[1].Trim(), System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out ph)
                            && pw > 0 && ph > 0)
                        { gw = pw; gh = ph; }
                    }
                    spec = new PaperSpec { Preset = name, WidthMm = gw, HeightMm = gh, IsCustom = true };
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// v4.0.10：任意「加大/加长」幅面判据：短边接近某个标准档短边（±4%），
        /// 长边不小于该档长边、且不超过短边的 2.2 倍（GB/T 14689 加长最大 +1 也只有约 1.6 倍）。
        /// 用于图框库未录入的块：尺寸是任意加长的图框（不是 GB 1/4 整档）也不被静默丢出清单。
        /// </summary>
        public static bool IsExtendedLike(double widthMm, double heightMm, out string baseName)
        {
            baseName = "";
            double lo = Math.Min(widthMm, heightMm), hi = Math.Max(widthMm, heightMm);
            if (lo <= 0 || hi <= 0) return false;
            if (hi < lo * 1.15) return false;   // 近似正方形不是加长幅面
            // ★ v4.0.12：长边分数口径下 A2+1 / A1+1 / A0+1 长边约为短边的 2.83 倍
            //   （1189/420、1682/594、2378/841），旧上限 2.5 会把最大档判成「不像加长」。
            if (hi / lo > 3.0) return false;
            foreach (string n in new[] { "A4", "A3", "A2", "A1", "A0" })
            {
                PaperSpec p = Get(n);
                double bl = Math.Max(p.WidthMm, p.HeightMm), bs = Math.Min(p.WidthMm, p.HeightMm);
                if (Math.Abs(lo - bs) / bs > 0.04) continue;
                // 长边至少明显大于标准档长边（A0+1/8 为 1.125 倍，旧阈值 1.15 会漏掉最小加长档）
                if (hi < bl * 1.09 || hi > bs * 3.0) continue;
                baseName = n;
                return true;
            }
            return false;
        }

        /// <summary>按尺寸反查最接近的预设名，给「框选图框」自动识别纸张用。
        /// v4.0.8：容差收紧到 2%（或单边≤3mm），对不上就返回「自定义 宽×高」，绝不强行吸附邻档。
        /// 幅面名只是标签，真正出纸尺寸由 PrintSizing 按实测外框 ÷ 有效比例计算。</summary>
        public static PaperSpec Guess(double widthMm, double heightMm)
        {
            string best = "自定义";
            double bestRel = double.MaxValue;
            foreach (string n in Names)
            {
                if (n == "自定义") continue;
                PaperSpec p = Get(n);
                double rel = RelErr(widthMm, heightMm, p);
                if (rel < bestRel) { bestRel = rel; best = n; }
            }
            return best != "自定义" && IsClose(Get(best), widthMm, heightMm)
                ? Get(best)
                : new PaperSpec { Preset = "自定义", WidthMm = widthMm, HeightMm = heightMm, IsCustom = true };
        }

        /// <summary>常见出图比例（1:2 … 1:1000）。同一图框在 CAD 里常以 1:100、1:150 插入，
        /// 实测尺寸是纸张 × 比例；只按实测尺寸查会掉进自定义。按从小到大试，还原后命中标准幅面即认。</summary>
        private static readonly double[] ScaleDivisors = {
            1, 1.25, 2, 2.5, 4, 5, 10, 12.5, 20, 25, 30, 50, 60, 75, 100, 125, 150, 200, 250, 300, 500, 1000
        };

        /// <summary>按插入比例还原后的尺寸反查纸张。</summary>
        /// <para>v4.0.8（借鉴 MSteel「实测范围多大就生成多大的纸」）：</para>
        /// <para>① 先用块参照真实插入比例 sx/sy 把模型实测尺寸还原成块定义纸面尺寸
        ///    （widthMm / sx, heightMm / sy）；</para>
        /// <para>② 还原尺寸在合理纸面范围（30~5000mm）内时，只做严格匹配（相对误差和&lt;2% 或
        ///    单边≤3mm），对不上就直接返回「自定义 实测宽×高」——不再遍历比例去硬凑邻档；</para>
        /// <para>③ 只有块定义本身就把比例画进去了（还原后仍 &gt;5000mm，如 1:100 画成 84100），
        ///    才遍历常见比例还原后严格匹配；仍对不上就按还原尺寸给自定义。</para>
        /// <para>prefer（库登记幅面）不再覆盖几何结果：幅面名仅作显示标签，不参与尺寸计算。</para>
        public static PaperSpec GuessScaled(double widthMm, double heightMm, double sx, double sy, string prefer)
        {
            if (sx <= 0 || double.IsNaN(sx) || double.IsInfinity(sx)) sx = 1;
            if (sy <= 0 || double.IsNaN(sy) || double.IsInfinity(sy)) sy = 1;
            double rw = widthMm / sx, rh = heightMm / sy;
            if (rw <= 0 || rh <= 0) return new PaperSpec { Preset = "自定义", WidthMm = widthMm, HeightMm = heightMm, IsCustom = true };

            bool sane = rw >= 30 && rw <= 5000 && rh >= 30 && rh <= 5000;
            if (sane)
            {
                string first = MatchPreset(rw, rh);
                if (first != "") return Get(first);
                return Guess(rw, rh);   // 对不上就是自定义 宽×高，不吸附邻档
            }

            // 块定义内含比例：按常见比例还原（两种配对都试，sx/sy 不等时交换）
            string bestName = ""; double bestRel = double.MaxValue; double bestDen = 0;
            foreach (double d in ScaleDivisors)
            {
                foreach (string n in Names)
                {
                    if (n == "自定义") continue;
                    PaperSpec p = Get(n);
                    double r1 = RelErr(widthMm / sx / d, heightMm / sy / d, p);
                    double r2 = RelErr(widthMm / sy / d, heightMm / sx / d, p);
                    double r = Math.Min(r1, r2);
                    if (r < bestRel) { bestRel = r; bestName = n; bestDen = d; }
                }
            }
            if (bestName != "" && bestDen > 0)
            {
                PaperSpec bp = Get(bestName);
                if (IsClose(bp, widthMm / sx / bestDen, heightMm / sy / bestDen)
                    || IsClose(bp, widthMm / sy / bestDen, heightMm / sx / bestDen))
                    return bp;
            }
            return Guess(widthMm / sx, heightMm / sy);
        }

        /// <summary>按尺寸反查标准幅面名：相对误差和 &lt; 2% 或单边偏差 ≤ 3mm（含 90° 旋转）；对不上返回 ""。</summary>
        private static string MatchPreset(double w, double h)
        {
            if (w <= 0 || h <= 0) return "";
            string bestName = ""; double bestRel = double.MaxValue;
            foreach (string n in Names)
            {
                if (n == "自定义") continue;
                PaperSpec p = Get(n);
                double r = RelErr(w, h, p);
                if (r < bestRel && IsClose(p, w, h)) { bestRel = r; bestName = n; }
            }
            return bestName;
        }

        /// <summary>尺寸与预设严格吻合：相对误差和 &lt; 2%，或单边偏差均 ≤ 3mm（两个方向都试）。</summary>
        public static bool IsClose(PaperSpec p, double w, double h)
        {
            if (p == null || p.IsCustom || w <= 0 || h <= 0) return false;
            if (RelErr(w, h, p) < MatchRelTol) return true;
            bool normal = Math.Abs(p.WidthMm - w) <= MatchAbsTolMm && Math.Abs(p.HeightMm - h) <= MatchAbsTolMm;
            bool swapped = Math.Abs(p.HeightMm - w) <= MatchAbsTolMm && Math.Abs(p.WidthMm - h) <= MatchAbsTolMm;
            return normal || swapped;
        }

        /// <summary>尺寸与预设的相对误差之和（双向都算，取小值；用于比例吸附的全局比较）。</summary>
        private static double RelErr(double w, double h, PaperSpec p)
        {
            if (w <= 0 || h <= 0) return double.MaxValue;
            double e1 = Math.Abs(p.WidthMm - w) / p.WidthMm + Math.Abs(p.HeightMm - h) / p.HeightMm;
            double e2 = Math.Abs(p.HeightMm - w) / p.HeightMm + Math.Abs(p.WidthMm - h) / p.WidthMm;
            return Math.Min(e1, e2);
        }

        /// <summary>尺寸是否与指定预设吻合（相对误差和 &lt; 2% 或单边 ≤3mm，含 90° 旋转）。</summary>
        private static bool MatchesPreset(double w, double h, string name)
        {
            if (w <= 0 || h <= 0) return false;
            PaperSpec p = Get(name);
            return !p.IsCustom && IsClose(p, w, h);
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
        /// <summary>★ v4.0.10：导出 PDF 完成后自动打开输出文件夹（默认开）。</summary>
        public bool OpenOutputFolder { get; set; }
        /// <summary>v4.0.12 旧字段：保留只为兼容老配置；v4.0.15 起恒为 false，不再触发任何自动打开。</summary>
        public bool OpenPdfAfterEach { get; set; }
        /// <summary>★ v4.0.15：导出后打开 PDF 的策略（不打开 / 整批结束打开一次；「每张打开」已取消）。</summary>
        public OpenPdfMode OpenPdfMode { get; set; }

        public bool CatalogCsv { get; set; }
        public string CatalogCsvName { get; set; }
        public bool CatalogTable { get; set; }
        public double TableTextHeightMm { get; set; }
        public double TableColumnWidthsMm { get; set; }
        public bool TableAskForInsertPoint { get; set; }
        /// <summary>★ v4.0.9：拾取式目录配置（字体/列定义/行高/边框开关）。旧配置没有此节时按默认值补齐。</summary>
        public CatalogSettings Catalog { get; set; }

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
            // ★ v4.0.9：目录配置校验/补齐。旧配置文件没有 Catalog 节 → 静默补默认（向后兼容）；
            //   有 Catalog 节但列缺失/字段损坏 → Normalize 修复（不静默丢列）并留下提示，
            //   由启动提示与目录设置窗展示，绝不无声无息回退。
            LastCatalogWarning = "";
            if (c.Catalog == null)
            {
                c.Catalog = CatalogSettings.CreateDefault();
            }
            else
            {
                string cw;
                if (c.Catalog.Normalize(out cw) && !string.IsNullOrEmpty(cw))
                {
                    LastCatalogWarning = cw;
                    Logger.Warn(cw);
                    if (string.IsNullOrEmpty(LastLoadError)) LastLoadError = cw;
                    else LastLoadError = LastLoadError + "\r\n" + cw;
                }
            }
            return c;
        }

        /// <summary>★ P0-3：最近一次 Load 失败的原因（供 UI 弹窗告知用户）；成功时为空串。</summary>
        public static string LastLoadError { get; private set; }

        /// <summary>★ v4.0.9：目录配置损坏被修复/回退时的提示（供目录设置窗展示）；正常时为空串。</summary>
        public static string LastCatalogWarning { get; private set; }

        /// <summary>目录设置窗成功保存修复结果后清掉旧提示，避免下次打开还挂着「请检查」。</summary>
        public static void ClearCatalogWarning() { LastCatalogWarning = ""; }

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
                if (c == null || c.ConfigVersion >= 5) return;
                // ★ v4.0.15：用户明确要求取消「每张打开 PDF」。不论旧配置是布尔开关还是 v4.0.14 的三档，
                //   升级后一律落到「不打开」；需要核对时可手动改成「整批结束打开一次」。
                c.OpenPdfMode = OpenPdfMode.None;
                c.OpenPdfAfterEach = false;
                c.ConfigVersion = 5;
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
            // ★ v4.0.12：默认用自带的 K_PDF.pc3（KB_ 标准+加长介质表）；设备不可用时 ResolvePdfDevice 自动回退 DWG To PDF.pc3
            PlotDevice = "K_PDF.pc3";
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
            ConfigVersion = 0;            // 0 = 尚未迁移；Load() 里 MigrateConfig 会升到 5
            EnableAutoArrange = true;     // 新模块默认开：只多一个菜单项，不影响既有打印流程

            OutputDir = "";
            GhostscriptPath = "";
            MergePdf = true;
            MergedFileName = "图纸合集.pdf";
            MergeMode = MergeMode.BuiltInFirst;
            OverwriteExisting = false;
            KeepSinglePdfsAfterMerge = true;
            OpenOutputFolder = true;
            OpenPdfAfterEach = false;          // 旧字段保留兼容；v4.0.15 起恒 false
            OpenPdfMode = OpenPdfMode.None;      // v4.0.15：默认不自动打开 PDF（用户要求，最快）

            CatalogCsv = true;
            CatalogCsvName = "图纸目录.csv";
            CatalogTable = false;
            TableTextHeightMm = 3.5;
            TableColumnWidthsMm = 40;
            TableAskForInsertPoint = true;
            Catalog = CatalogSettings.CreateDefault();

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
