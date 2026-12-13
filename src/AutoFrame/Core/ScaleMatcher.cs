using System;
using System.Collections.Generic;

namespace MPlot.AutoFrame.Core
{
    /// <summary>图框模板规格（从模板 DWG 读取，或从配置加载）。字段写成属性，MiniJson 只反射属性。</summary>
    public sealed class AFFrameSpec
    {
        public string Name { get; set; }                 // A1/A2/A3/A4 或自定义
        public string BlockName { get; set; }            // 模板块名
        public string TemplatePath { get; set; }         // 模板文件路径
        /// <summary>模板实际单位：mm/cm/m/none。none/unknown 必须提示校准。</summary>
        public string Unit { get; set; }
        /// <summary>模板外框尺寸（已换算成 mm）。</summary>
        public double OuterW { get; set; }
        public double OuterH { get; set; }
        /// <summary>有效绘图区尺寸（已换算成 mm）——不能拿纸张尺寸代替，必须从模板读取/校准。</summary>
        public double ContentW { get; set; }
        public double ContentH { get; set; }
        /// <summary>有效绘图区相对外框左下的偏移（标题栏避让的关键）。</summary>
        public double ContentOffsetX { get; set; }
        public double ContentOffsetY { get; set; }
        public bool HasTitleBlock { get; set; }
        /// <summary>标题栏方向：bottom/right/none。</summary>
        public string TitleBlockSide { get; set; }
        /// <summary>模板是否允许旋转 90°（标题栏方向会随之变化，需用户确认）。</summary>
        public bool AllowRotate { get; set; }
        /// <summary>是否已校准（单位与有效绘图区已确认）。未校准不得插入。</summary>
        public bool Calibrated { get; set; }

        public AFFrameSpec()
        {
            Name = "A1"; BlockName = ""; TemplatePath = ""; Unit = "mm";
            OuterW = 841; OuterH = 594; ContentW = 760; ContentH = 480;
            ContentOffsetX = 40; ContentOffsetY = 30; HasTitleBlock = false;
            TitleBlockSide = "bottom"; AllowRotate = true; Calibrated = false;
        }

        public AFFrameSpec Clone()
        {
            return new AFFrameSpec
            {
                Name = Name, BlockName = BlockName, TemplatePath = TemplatePath, Unit = Unit,
                OuterW = OuterW, OuterH = OuterH, ContentW = ContentW, ContentH = ContentH,
                ContentOffsetX = ContentOffsetX, ContentOffsetY = ContentOffsetY,
                HasTitleBlock = HasTitleBlock, TitleBlockSide = TitleBlockSide,
                AllowRotate = AllowRotate, Calibrated = Calibrated
            };
        }
    }

    /// <summary>比例匹配策略。</summary>
    public sealed class AFScaleOptions
    {
        /// <summary>允许的出图比例分母集合（1:S）。任务书 11 档。</summary>
        public double[] Denominators { get; set; }
        /// <summary>是否允许图框旋转 90°。</summary>
        public bool AllowRotate { get; set; }
        /// <summary>图框内边距(mm)：图形到有效绘图区边缘至少留这么多。</summary>
        public double MarginMm { get; set; }
        /// <summary>优先级：0=大比例优先 / 1=小图框优先 / 2=固定图框 / 3=固定比例 / 4=综合最佳。</summary>
        public int Priority { get; set; }
        /// <summary>Priority=2 指定的图框名。</summary>
        public string FixedFrame { get; set; }
        /// <summary>Priority=3 指定的比例分母。</summary>
        public double FixedDenominator { get; set; }

        public AFScaleOptions()
        {
            Denominators = new double[] { 20, 30, 50, 75, 100, 125, 150, 200, 250, 300, 500 };
            // ★ 用户定案（2026-12-13）：默认固定 A1-H + 1:100，一个矩形一个图框。
            //   不再“按最小能装下的图框自动挑”，否则小尺寸区域会被塞进 A4（真机已复现 10 个区域全 A4）。
            AllowRotate = false; MarginMm = 10; Priority = 2; FixedFrame = "A1-H"; FixedDenominator = 100;
        }

        public AFScaleOptions Clone()
        {
            AFScaleOptions o = new AFScaleOptions();
            o.Denominators = (double[])Denominators.Clone();
            o.AllowRotate = AllowRotate; o.MarginMm = MarginMm; o.Priority = Priority;
            o.FixedFrame = FixedFrame; o.FixedDenominator = FixedDenominator;
            return o;
        }
    }

    /// <summary>一个匹配方案（可容纳 + 评分）。</summary>
    public sealed class AFScaleMatch
    {
        public string FrameName = "";
        public double Denominator = 1;      // 1:S 的 S
        public bool Rotated = false;
        public double PaperW = 0;           // 图形投影到纸上的宽(mm) = W/S
        public double PaperH = 0;
        public double Utilization = 0;      // 纸面面积/有效绘图区面积
        public double Score = 0;
        public bool Feasible = false;
        public string Note = "";
        /// <summary>超出有效绘图区的最大溢出(mm)，0 表示恰好容纳。</summary>
        public double Overflow = 0;

        // 命中模板对象引用（不序列化）
        public AFFrameSpec Frame;
    }

    /// <summary>
    /// 图框 + 比例自动匹配核心算法。
    /// 对每个平面图：遍历图框 × 比例 × 旋转，判断 W/S ≤ 有效宽、H/S ≤ 有效高，
    /// 计算利用率与综合评分，按优先级挑最佳。纯逻辑，selftest 直接喂尺寸验证。
    /// </summary>
    public static class ScaleMatcher
    {
        /// <summary>
        /// ★ 直接模式（用户定案 2026-12-13）：矩形就是图框本身，不做“挑最小能装下的图框”。
        ///   按 opt.FixedFrame 指定图框 + opt.FixedDenominator 指定比例，直接产出一个可行的匹配，
        ///   供 PlacementEngine.Direct() 用矩形外框排版。找不到指定模板时回退到第一张可用模板。
        ///   这样小尺寸矩形不会被塞进 A4（真机已复现 10 区域全 A4 的错误）。
        /// </summary>
        public static AFScaleMatch Fixed(IList<AFFrameSpec> frames, AFScaleOptions opt)
        {
            AFScaleMatch m = new AFScaleMatch();
            if (frames == null || frames.Count == 0 || opt == null)
            {
                m.Feasible = false;
                m.Note = "没有可用图框模板";
                return m;
            }
            string wanted = opt.FixedFrame == null ? "" : opt.FixedFrame.Trim();
            AFFrameSpec fr = null;
            // 1) 精确名匹配（最可信）：指定名 == 模板名
            if (wanted.Length > 0)
                for (int i = 0; i < frames.Count; i++)
                    if (frames[i] != null && string.Equals(frames[i].Name, wanted, StringComparison.OrdinalIgnoreCase))
                    { fr = frames[i]; break; }
            // 2) 幅面名匹配：指定 A0 → 命中 A0-H / A0-V / A0-A0 / A0（用户下拉常写幅面名）
            //    ★ 真机截图「指定 A0-A0 却显示 A1」：导入模板名是 A0-A0 之类变体，
            //      只做精确匹配会漏，这里按幅面前缀再找一次，避免静默回退 A1-H。
            if (fr == null && wanted.Length > 0)
            {
                string paper = PaperKey(wanted);
                if (paper.Length > 0)
                    for (int i = 0; i < frames.Count; i++)
                        if (frames[i] != null && string.Equals(PaperKey(frames[i].Name), paper, StringComparison.OrdinalIgnoreCase))
                        { fr = frames[i]; break; }
            }
            string fallbackNote = "";
            if (fr == null && wanted.Length > 0)
            {
                // 回退：优先 A1-H，再第一张——但必须明确告诉用户回退了，不再静默。
                for (int i = 0; i < frames.Count; i++)
                    if (frames[i] != null && string.Equals(frames[i].Name, "A1-H", StringComparison.OrdinalIgnoreCase))
                    { fr = frames[i]; break; }
                if (fr == null)
                    for (int i = 0; i < frames.Count; i++) if (frames[i] != null) { fr = frames[i]; break; }
                if (fr != null) fallbackNote = "⚠找不到指定图框「" + wanted + "」，已回退 " + fr.Name + "；";
            }
            if (fr == null) { m.Feasible = false; m.Note = "没有可用图框模板"; return m; }
            double den = opt.FixedDenominator > 0 ? opt.FixedDenominator : 100;
            m.Frame = fr; m.FrameName = fr.Name; m.Denominator = den;
            m.Rotated = false; m.Feasible = true;
            m.Note = fallbackNote + "1:" + den.ToString("0");
            return m;
        }

        /// <summary>
        /// 提取幅面键：A0-H→A0、A1-V→A1、A0-A0→A0、A2→A2。
        /// 用于「指定幅面名」匹配模板变体，忽略横竖与导入后缀。非 A0-A4 返回原串。
        /// </summary>
        private static string PaperKey(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string s = name.Trim().ToUpperInvariant();
            string[] keys = { "A0", "A1", "A2", "A3", "A4" };
            for (int i = 0; i < keys.Length; i++)
                if (s.StartsWith(keys[i])) return keys[i];
            return s;
        }

        /// <summary>在候选图框中为单个平面图选最佳方案。regionW/regionH 单位 mm（模型空间实际尺寸）。</summary>
        public static AFScaleMatch Best(double regionW, double regionH,
                                        IList<AFFrameSpec> frames, AFScaleOptions opt)
        {
            List<AFScaleMatch> all = All(regionW, regionH, frames, opt);
            ApplyPriority(all, opt.Priority);

            // 词典序更符合任务书口径：
            //   Priority=4(默认综合最佳)/0(大比例) → 先比比例分母(小=大比例优先)，再比纸框面积(小优先)；
            //   Priority=1(小图框) → 先比纸框面积，再比比例分母；
            //   Priority=2/3 已在 All() 里过滤成单一图框/单一比例，直接取最高分。
            AFScaleMatch best = null;
            for (int i = 0; i < all.Count; i++)
            {
                AFScaleMatch c = all[i];
                if (!c.Feasible) continue;
                if (best == null || Better(c, best, opt.Priority)) best = c;
            }
            if (best != null) return best;

            // 没有一个能容纳：返回“最接近可行”的一个并标记 error，供 UI 显示原因
            AFScaleMatch near = null;
            for (int i = 0; i < all.Count; i++)
                if (near == null || all[i].Overflow < near.Overflow) near = all[i];
            if (near == null)
            {
                near = new AFScaleMatch();
                near.Feasible = false;
            }
            near.Feasible = false;
            near.Note = "没有图框+比例能完整容纳该平面图（最小溢出 "
                        + near.Overflow.ToString("0.#") + "mm）";
            return near;
        }

        /// <summary>枚举全部方案（含不可行），便于 UI 展示与测试断言。</summary>
        public static List<AFScaleMatch> All(double regionW, double regionH,
                                             IList<AFFrameSpec> frames, AFScaleOptions opt)
        {
            List<AFScaleMatch> res = new List<AFScaleMatch>();
            if (frames == null || frames.Count == 0 || opt == null) return res;
            double m = Math.Max(0, opt.MarginMm);

            for (int f = 0; f < frames.Count; f++)
            {
                AFFrameSpec fr = frames[f];
                if (fr == null) continue;
                bool full = opt.Priority == 2;
                if (full && !string.Equals(fr.Name, opt.FixedFrame, StringComparison.OrdinalIgnoreCase)) continue;

                double contentW = Math.Max(1, fr.ContentW - 2 * m);
                double contentH = Math.Max(1, fr.ContentH - 2 * m);

                for (int d = 0; d < opt.Denominators.Length; d++)
                {
                    double den = opt.Denominators[d];
                    if (den <= 0) continue;
                    bool fixedScale = opt.Priority == 3;
                    if (fixedScale && Math.Abs(den - opt.FixedDenominator) > 1e-9) continue;

                    AddCandidate(res, fr, den, false, regionW, regionH, contentW, contentH);
                    if (opt.AllowRotate && fr.AllowRotate)
                        AddCandidate(res, fr, den, true, regionW, regionH, contentH, contentW); // 旋转后有效区宽高互换
                }
            }
            return res;
        }

        /// <summary>词典序比较：默认/大比例优先=比例分母小者胜，同比例再比纸框面积。</summary>
        private static bool Better(AFScaleMatch c, AFScaleMatch best, int priority)
        {
            bool scaleFirst = priority != 1; // Priority=1 小图框优先时反过来
            if (scaleFirst)
            {
                if (Math.Abs(c.Denominator - best.Denominator) > 1e-9)
                    return c.Denominator < best.Denominator;   // S 小 = 比例大
                double ac = c.Frame == null ? 0 : c.Frame.OuterW * c.Frame.OuterH;
                double ab = best.Frame == null ? 0 : best.Frame.OuterW * best.Frame.OuterH;
                return ac < ab;                                 // 同比例选小纸
            }
            else
            {
                double ac = c.Frame == null ? 0 : c.Frame.OuterW * c.Frame.OuterH;
                double ab = best.Frame == null ? 0 : best.Frame.OuterW * best.Frame.OuterH;
                if (Math.Abs(ac - ab) > 1e-9) return ac < ab;
                return c.Denominator < best.Denominator;
            }
        }

        private static void AddCandidate(List<AFScaleMatch> res, AFFrameSpec fr, double den, bool rotated,
                                         double rw, double rh, double availW, double availH)
        {
            double pw = rw / den, ph = rh / den;   // 图形投影到纸上的尺寸
            AFScaleMatch m = new AFScaleMatch();
            m.Frame = fr; m.FrameName = fr.Name; m.Denominator = den; m.Rotated = rotated;
            m.PaperW = pw; m.PaperH = ph;
            double overW = Math.Max(0, pw - availW), overH = Math.Max(0, ph - availH);
            m.Overflow = Math.Max(overW, overH);
            m.Feasible = overW <= 1e-9 && overH <= 1e-9;
            if (m.Feasible)
            {
                double area = availW * availH;
                m.Utilization = area > 0 ? (pw * ph) / area : 0;
                // 综合评分：任务书默认「能容纳的前提下，优先较大出图比例，再选较小纸张」。
                // ★ 大比例必须占主导：scaleScore 权重最高，纸框大小只作次级排序，
                //   否则小图(如 32000×18000 在 A3@1:100 也装得下)会抢走本该用 A1@1:50 的方案。
                double utilScore = 1.0 - Math.Min(1.0, Math.Abs(m.Utilization - 0.72) / 0.72);
                double scaleScore = 1.0 / (1.0 + Math.Log(den > 1 ? den : 1));  // S 越小（比例越大）分越高
                double paperScore = 1.0 / (1.0 + (fr.OuterW * fr.OuterH) / 500000.0);
                m.Score = 0.55 * scaleScore + 0.30 * utilScore + 0.15 * paperScore;
                m.Note = "1:" + den.ToString("0") + (rotated ? "（图框旋转90°）" : "");
            }
            else
            {
                m.Note = "超出有效绘图区 " + m.Overflow.ToString("0.#") + "mm";
            }
            res.Add(m);
        }

        /// <summary>按望远镜式选中策略二次调整评分权重（供 UI“优先大比例/小图框”切换）。</summary>
        public static void ApplyPriority(List<AFScaleMatch> all, int priority)
        {
            for (int i = 0; i < all.Count; i++)
            {
                AFScaleMatch m = all[i];
                if (!m.Feasible) continue;
                double utilScore = 1.0 - Math.Min(1.0, Math.Abs(m.Utilization - 0.72) / 0.72);
                double scaleScore = 1.0 / (1.0 + Math.Log(m.Denominator > 1 ? m.Denominator : 1));
                double paperScore = m.Frame == null ? 0 : 1.0 / (1.0 + (m.Frame.OuterW * m.Frame.OuterH) / 500000.0);
                switch (priority)
                {
                    case 0: m.Score = 0.75 * scaleScore + 0.25 * utilScore; break;          // 优先大比例
                    case 1: m.Score = 0.75 * paperScore + 0.25 * utilScore; break;          // 优先小图框
                    default: break;                                                          // 4/2/3 用默认综合
                }
            }
        }
    }
}
