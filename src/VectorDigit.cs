using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace MPlot
{
    /// <summary>
    /// 一个实心梯形（em 坐标，y 向上；0 = 下边，1 = 上边）。
    /// 数字轮廓按扫描线切开后，每段都是一个梯形，直接当 Solid 填充实体用。
    /// </summary>
    internal struct DigitQuad
    {
        public double Y0;
        public double Y1;
        public double XL0;
        public double XR0;
        public double XL1;
        public double XR1;
    }

    /// <summary>一串数字的矢量几何：墨迹宽高 + 实心梯形集合。坐标原点 = 墨迹包围盒左下角。</summary>
    internal sealed class DigitArt
    {
        public double Width;
        public double Height;
        public string Face = "";
        public float Flatness;
        public readonly List<DigitQuad> Quads = new List<DigitQuad>();
    }

    /// <summary>
    /// 把 0-9 取成矢量轮廓（TrueType 黑体），扫描线切成实心梯形，交给 SheetOrderOverlay 用 Solid 画。
    ///
    /// ★ 为什么不用 DBText：第十五轮真机坐实——文字类实体在 Transient 渲染阶段会把实体颜色
    ///   重置成「随层」，日志里 ColorIndex=1 / Color.FromRgb(255,0,0) 回读都是红的，屏幕上却是白字。
    ///   红框 Polyline 一直是红的，因为几何图元走的是另一条绘制路径，不做颜色二次解析。
    ///   所以序号也改走几何路径：字形轮廓 → 实心块，颜色与红框完全同一条机制。
    ///
    /// 副产品：① 笔画是真实心黑体，不是第 12 轮那种九份错开叠出来的（不会有重影/发毛）；
    ///         ② 不再需要往图纸里加文字样式（K_BatchPlot_Number 只在文字兜底路径才建）；
    ///         ③ 字高直接按「墨迹高度」缩放、按「墨迹包围盒」居中，不靠 0.556 那种字宽估算。
    ///
    /// 兼容：GDI+（System.Drawing.Drawing2D）在 .NET 4.0 / Win7 上可用，不依赖 AutoCAD 高版本接口。
    /// </summary>
    internal static class VectorDigit
    {
        private const int EmSize = 1000;          // GDI 建字形用的设计字高

        // 轮廓离散步长阶梯（设计单位，1000 = 一个 em）：先细后粗，取第一个块数达标的。
        // ★ 不能用「精确分段再抽稀」：抽稀会把顶点留在段内部，那条边就不满足「整段覆盖」而被跳过，
        //   直接出现缺行（本机用真 SimHei 轮廓离线验证过，抽稀版本画出来是残缺的）。
        //   正确做法是「段内保证没有顶点」——要少块就先把轮廓本身离散粗一点。
        private static readonly float[] _flatness = new float[] { 3f, 6f, 12f, 24f };
        private const int QuadBudget = 130;       // 每框最多多少块实心梯形；超了就换更粗的离散

        private struct Pt
        {
            public double X;
            public double Y;
        }

        // 字符串 → 几何（失败也缓存 null，避免每张图重试一遍 GDI）
        private static readonly Dictionary<string, DigitArt> _cache = new Dictionary<string, DigitArt>();

        /// <summary>取（首次则生成）某串数字的矢量几何。返回 false 表示这条路线取不到，调用方应退回文字绘制。</summary>
        public static bool TryBuild(string text, out DigitArt art)
        {
            art = null;
            if (string.IsNullOrEmpty(text)) return false;
            if (_cache.TryGetValue(text, out art)) return art != null;

            try
            {
                art = BuildLadder(text, "SimHei");
            }
            catch (Exception exHei)
            {
                Logger.Verbose("黑体轮廓取不到（本机可能没装 SimHei），改试 Arial：" + exHei.Message);
                try
                {
                    art = BuildLadder(text, "Arial");
                }
                catch (Exception exAri)
                {
                    Logger.Warn("数字矢量轮廓生成失败（SimHei 与 Arial 都取不到），退回文字绘制：" + exAri.Message);
                    art = null;
                }
            }
            _cache[text] = art;
            return art != null;
        }

        /// <summary>按 flatness 阶梯生成，取第一个块数落在预算内的；都不达标就用最粗的那次（形状仍正确，只是块多一些）。</summary>
        private static DigitArt BuildLadder(string text, string faceName)
        {
            DigitArt last = null;
            for (int i = 0; i < _flatness.Length; i++)
            {
                string used;
                DigitArt art = BuildFrom(text, faceName, _flatness[i], out used);
                if (art == null) break;
                last = art;
                if (art.Quads.Count <= QuadBudget) return art;
            }
            if (last != null)
                Logger.Verbose("数字轮廓块数偏多（" + last.Quads.Count + " 块），已用最粗离散；只影响绘制次数，形状不变形。");
            return last;
        }

        private static DigitArt BuildFrom(string text, string faceName, float flatness, out string usedFace)
        {
            usedFace = faceName;
            PointF[] pts;
            byte[] types;

            using (FontFamily fam = new FontFamily(faceName))
            using (GraphicsPath gp = new GraphicsPath())
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                gp.AddString(text, fam, (int)FontStyle.Regular, EmSize, PointF.Empty, sf);
                gp.Flatten(new Matrix(), flatness);
                usedFace = fam.Name;
                pts = gp.PathPoints;
                types = gp.PathTypes;
            }

            if (pts == null || types == null || pts.Length < 6 || pts.Length != types.Length)
                throw new InvalidOperationException("字形轮廓点不足（" + (pts == null ? 0 : pts.Length) + " 点）");

            // 拆子路径：PathPointType 低 3 位是段类型，0 = Start（新轮廓起点）
            List<List<Pt>> loops = new List<List<Pt>>();
            List<Pt> cur = null;
            for (int i = 0; i < pts.Length; i++)
            {
                if ((types[i] & 0x07) == 0 || cur == null)
                {
                    cur = new List<Pt>();
                    loops.Add(cur);
                }
                Pt p;
                p.X = pts[i].X / EmSize;
                p.Y = -pts[i].Y / EmSize;      // GDI 的 y 朝下，翻成朝上（基线 = 0）
                cur.Add(p);
            }

            int usable = 0;
            double minX = double.MaxValue, maxX = -double.MaxValue;
            double minY = double.MaxValue, maxY = -double.MaxValue;
            foreach (List<Pt> lp in loops)
            {
                if (lp.Count < 3) continue;
                usable++;
                foreach (Pt p in lp)
                {
                    if (p.X < minX) minX = p.X;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.Y > maxY) maxY = p.Y;
                }
            }
            if (usable == 0 || maxX <= minX || maxY <= minY)
                throw new InvalidOperationException("字形轮廓包围盒异常");

            // 平移：墨迹包围盒左下角归到 (0,0)。之后「字高 = 墨迹高」「居中 = 墨迹框对中」都是精确的。
            for (int li = 0; li < loops.Count; li++)
            {
                List<Pt> lp = loops[li];
                for (int i = 0; i < lp.Count; i++)
                {
                    Pt q = lp[i];
                    q.X -= minX;
                    q.Y -= minY;
                    lp[i] = q;
                }
            }

            DigitArt art = new DigitArt();
            art.Width = maxX - minX;
            art.Height = maxY - minY;
            art.Face = usedFace;
            art.Flatness = flatness;

            FillLoops(loops, art);
            if (art.Quads.Count == 0) throw new InvalidOperationException("扫描线没切出实心块");
            return art;
        }

        /// <summary>扫描线填充（奇偶规则）：逐段求交 → 排序配对 → 每对交出一个实心梯形。</summary>
        private static void FillLoops(List<List<Pt>> loops, DigitArt art)
        {
            List<double> allY = new List<double>();
            foreach (List<Pt> lp in loops)
            {
                if (lp.Count < 3) continue;
                for (int i = 0; i < lp.Count; i++) allY.Add(lp[i].Y);
            }
            if (allY.Count == 0) return;
            allY.Sort();

            List<double> levels = new List<double>();
            for (int i = 0; i < allY.Count; i++)
            {
                if (levels.Count == 0 || allY[i] - levels[levels.Count - 1] > 1e-6) levels.Add(allY[i]);
            }
            if (levels.Count < 2) return;

            // 注意：这里绝不抽稀。levels 必须是全部顶点的 y 值，才能保证「每段内部没有顶点」，
            // 从而每条边要么整段覆盖、要么完全不相干，梯形上下边才能精确求解。抽稀会让边被整段跳过。

            for (int k = 0; k + 1 < levels.Count; k++)
            {
                double ya = levels[k];
                double yb = levels[k + 1];
                if (yb - ya < 1e-6) continue;

                // 每段内没有顶点，边都是直线段，梯形上下边各自精确
                List<double[]> cr = new List<double[]>();
                foreach (List<Pt> lp in loops)
                {
                    if (lp.Count < 3) continue;
                    for (int i = 0; i < lp.Count; i++)
                    {
                        Pt p = lp[i];
                        Pt q = lp[(i + 1) % lp.Count];
                        double lo = Math.Min(p.Y, q.Y);
                        double hi = Math.Max(p.Y, q.Y);
                        if (hi - lo < 1e-9) continue;                  // 水平边不参与求交
                        if (lo > ya + 1e-9 || hi < yb - 1e-9) continue; // 不覆盖本段
                        double t0 = (ya - p.Y) / (q.Y - p.Y);
                        double t1 = (yb - p.Y) / (q.Y - p.Y);
                        double xa = p.X + (q.X - p.X) * t0;
                        double xb = p.X + (q.X - p.X) * t1;
                        cr.Add(new double[] { xa, xb, (xa + xb) * 0.5 });
                    }
                }
                if (cr.Count < 2) continue;

                cr.Sort(delegate(double[] a, double[] b) { return a[2].CompareTo(b[2]); });
                for (int i = 0; i + 1 < cr.Count; i += 2)
                {
                    double[] c0 = cr[i];
                    double[] c1 = cr[i + 1];
                    DigitQuad q;
                    q.Y0 = ya;
                    q.Y1 = yb;
                    q.XL0 = Math.Min(c0[0], c1[0]);
                    q.XR0 = Math.Max(c0[0], c1[0]);
                    q.XL1 = Math.Min(c0[1], c1[1]);
                    q.XR1 = Math.Max(c0[1], c1[1]);
                    if (q.XR0 - q.XL0 < 1e-6 && q.XR1 - q.XL1 < 1e-6) continue;  // 退化块不要
                    art.Quads.Add(q);
                }
            }
        }
    }
}
