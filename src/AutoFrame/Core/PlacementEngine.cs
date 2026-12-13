using System;
using System.Collections.Generic;

namespace MPlot.AutoFrame.Core
{
    /// <summary>一个图框的排版结果：插到哪、多大、什么方向。</summary>
    public sealed class AFPlacement
    {
        public int RegionId;
        public string FrameName = "";
        public double InsertX, InsertY;        // 图框外框左下角 WCS(mm)
        public bool Rotated = false;
        public double Denominator = 1;
        public AFRect FrameBox;                // 图框外框（放置后，WCS）
        public AFRect ContentBox;              // 有效绘图区（放置后，WCS）
        public string Note = "";

        // ★ 居中/容量风险（2026-12-13 全面排查）：只预警，不改用户框选、不偷偷平移。
        /// <summary>图形超出有效绘图区的量（图形单位）；>0 表示按该比例装不下，图框会套不住图。</summary>
        public double OverflowW, OverflowH;
        /// <summary>图形是否完整装得下有效绘图区。</summary>
        public bool Fits { get { return OverflowW <= 1e-6 && OverflowH <= 1e-6; } }
        /// <summary>与其他图框重叠（由引擎标记，居中优先故不平移）。</summary>
        public bool RiskOverlap = false;
        /// <summary>居中基准：graphics=图形实际内容框中心 / rect=框选矩形中心 / fallback=模板无尺寸。</summary>
        public string CenterBasis = "";
    }

    /// <summary>排版参数。</summary>
    public sealed class AFPlacementOptions
    {
        /// <summary>图形居中（false 时按区域左下对齐有效绘图区左下）。</summary>
        public bool Center { get; set; }
        /// <summary>图框之间的最小间距(mm)，按外框算。</summary>
        public double MinFrameGap { get; set; }
        /// <summary>图框碰撞时的处理：0=仅标红提示 / 1=自动错开（平移图框，不动原始图形）。</summary>
        public int CollisionMode { get; set; }

        public AFPlacementOptions()
        {
            Center = true; MinFrameGap = 50; CollisionMode = 1;
        }

        public AFPlacementOptions Clone()
        {
            return new AFPlacementOptions { Center = Center, MinFrameGap = MinFrameGap, CollisionMode = CollisionMode };
        }
    }

    /// <summary>
    /// 排版引擎核心：把“平面图区域 + 选中的图框方案”换算成图框插入位置。
    /// 关键规则：只移动图框，绝不移动/缩放/旋转原始平面图。
    /// 居中用有效绘图区中心（不是纸张中心），自动避开标题栏。
    /// </summary>
    public static class PlacementEngine
    {
        /// <summary>
        /// ★ 固定比例模式（用户定案 2026-12-13 晚）：图框按「模板物理尺寸 × 出图比例」插入，
        ///   尺寸与框选矩形大小无关。框选矩形只用来定位——图框有效绘图区中心对齐矩形中心。
        ///   例：A1 模板外框 841mm，1:100，图形单位=mm → 图框外框 84100×59400 图形单位。
        ///   ★ 这样"按了 1:100 就按 1:100 插"，不会再出现"框多大套多大、比例失真"。
        /// </summary>
        public static AFPlacement Direct(AFRegion region, AFScaleMatch match, double mmPerUnit)
        {
            AFPlacement p = new AFPlacement();
            p.RegionId = region == null ? 0 : region.Id;
            // ★ 无效框拒绝：用户误点/矩形退化（宽或高≈0）时不插图框，避免生成无意义图框。
            if (region == null || region.Box == null || !region.Box.IsValid || match == null)
            {
                p.Note = "区域无效：框选范围退化或缺失，已跳过（请重新框选一个完整矩形）";
                return p;
            }
            p.FrameName = string.IsNullOrEmpty(match.FrameName) ? "图框" : match.FrameName;
            p.Denominator = match.Denominator > 0 ? match.Denominator : 100;
            p.Rotated = false;
            if (!(mmPerUnit > 0)) mmPerUnit = 1;

            AFFrameSpec fr = match.Frame;
            if (fr == null || fr.OuterW <= 0 || fr.OuterH <= 0)
            {
                // 没有模板尺寸时退回旧行为（矩形即图框），保证极端情况仍能插图框
                AFRect box0 = region.Box;
                p.InsertX = box0.MinX; p.InsertY = box0.MinY;
                p.FrameBox = box0.Clone(); p.ContentBox = box0.Clone();
                p.CenterBasis = "fallback";
                p.Note = "模板无尺寸，按矩形放置";
                return p;
            }

            // ★ 核心：模板外框(mm) × 比例分母 ÷ 单位换算 = 模型空间图形单位尺寸。
            //   mmPerUnit = 1图形单位对应的mm数（mm=1/cm=10/m=1000）。
            double k = p.Denominator / mmPerUnit;
            double fw = fr.OuterW * k, fh = fr.OuterH * k;
            double cx0 = fr.ContentOffsetX * k, cy0 = fr.ContentOffsetY * k;
            double cw = fr.ContentW * k, ch = fr.ContentH * k;
            if (cw <= 0) cw = Math.Max(1, fw - 2 * cx0);
            if (ch <= 0) ch = Math.Max(1, fh - 2 * cy0);

            // ★ 居中基准（2026-12-13 定案）：
            //   优先用「框内实际图形内容框」中心——用户框选往往比图形大一圈或框偏，
            //   用图形真正中心居中才准确；拿不到内容框时退回框选矩形中心。
            //   无论哪种，居中的都是「有效绘图区中心」（已扣标题栏），不是纸张外框中心。
            AFRect g = region.ContentBox;
            bool byGraphics = g != null && g.IsValid;
            double rcx = byGraphics ? g.CenterX : region.Box.CenterX;
            double rcy = byGraphics ? g.CenterY : region.Box.CenterY;
            p.CenterBasis = byGraphics ? "graphics" : "rect";

            double insertX = rcx - (cx0 + cw * 0.5);
            double insertY = rcy - (cy0 + ch * 0.5);
            p.InsertX = insertX; p.InsertY = insertY;
            p.FrameBox = new AFRect(insertX, insertY, insertX + fw, insertY + fh);
            p.ContentBox = new AFRect(insertX + cx0, insertY + cy0,
                                      insertX + cx0 + cw, insertY + cy0 + ch);

            // ★ 容量预判：图形实际内容尺寸 vs 有效绘图区尺寸，装不下要预警（不静默套框）。
            //   用内容框量图形（更准）；无内容框时用框选矩形量，保守。
            double gw = byGraphics ? g.Width : region.Box.Width;
            double gh = byGraphics ? g.Height : region.Box.Height;
            p.OverflowW = Math.Max(0, gw - cw);
            p.OverflowH = Math.Max(0, gh - ch);

            p.Note = "固定 " + p.FrameName + " · 1:" + p.Denominator.ToString("0")
                   + " · " + fw.ToString("0") + "×" + fh.ToString("0") + "图形单位"
                   + " · 居中于" + (byGraphics ? "图形" : "框选区") + "绘图区中心";
            if (!p.Fits)
                p.Note += " · ⚠图形超出绘图区 " + p.OverflowW.ToString("0") + "×"
                        + p.OverflowH.ToString("0") + " 图形单位，本比例装不下，建议改大比例或换大图框";
            return p;
        }

        public static AFPlacement Place(AFRegion region, AFScaleMatch match, AFPlacementOptions opt)
        {
            AFPlacement p = new AFPlacement();
            p.RegionId = region == null ? 0 : region.Id;
            if (region == null || region.Box == null || match == null || match.Frame == null)
            {
                p.Note = "区域或匹配方案无效";
                return p;
            }
            AFFrameSpec fr = match.Frame;
            p.FrameName = fr.Name;
            p.Rotated = match.Rotated;
            p.Denominator = match.Denominator;
            if (opt == null) opt = new AFPlacementOptions();

            // 图框本地尺寸：旋转后宽高互换
            double fw = match.Rotated ? fr.OuterH : fr.OuterW;
            double fh = match.Rotated ? fr.OuterW : fr.OuterH;

            // 有效绘图区相对外框左下的偏移：旋转后做 90° 坐标变换
            double cx0 = fr.ContentOffsetX, cy0 = fr.ContentOffsetY;
            double cw = fr.ContentW, ch = fr.ContentH;
            if (match.Rotated)
            {
                // 绕原点逆时针 90°：(x,y)->(-y,x)，再平移使外框左下回到 (0,0)
                double rx0 = -cy0, ry0 = cx0;
                double rx1 = -(cy0 + ch), ry1 = cx0 + cw;
                cx0 = Math.Min(rx0, rx1) + fh; // 旋转后外框宽=fh(原高)
                cy0 = Math.Min(ry0, ry1);
                cw = fr.ContentH; ch = fr.ContentW;
            }

            double rcx = region.Box.CenterX, rcy = region.Box.CenterY;
            double insertX, insertY;
            if (opt.Center)
            {
                // 让有效绘图区中心与平面图中心重合
                insertX = rcx - (cx0 + cw * 0.5);
                insertY = rcy - (cy0 + ch * 0.5);
            }
            else
            {
                insertX = rcx - region.Box.Width * 0.5 - cx0;
                insertY = rcy - region.Box.Height * 0.5 - cy0;
            }
            p.InsertX = insertX;
            p.InsertY = insertY;
            p.FrameBox = new AFRect(insertX, insertY, insertX + fw, insertY + fh);
            p.ContentBox = new AFRect(insertX + cx0, insertY + cy0,
                                      insertX + cx0 + cw, insertY + cy0 + ch);
            p.Note = "已居中于有效绘图区" + (match.Rotated ? "（图框旋转90°）" : "");
            return p;
        }

        /// <summary>
        /// ★ 固定比例模式专用（2026-12-13）：只标记重叠风险，绝不平移。
        ///   原因：固定模式下图框中心=图形中心，平移图框会破坏「图形居中」这一硬要求；
        ///   与其偷偷挪动导致图形不在框内，不如明确标红让用户自己调整框选/比例。
        ///   返回标记数量（有重叠的任务数）。
        /// </summary>
        public static int MarkOverlaps(IList<AFPlacement> placements, double minGap)
        {
            int marked = 0;
            if (placements == null) return 0;
            if (!(minGap >= 0)) minGap = 0;
            for (int i = 0; i < placements.Count; i++)
                for (int j = i + 1; j < placements.Count; j++)
                {
                    AFPlacement a = placements[i], b = placements[j];
                    if (a == null || b == null || a.FrameBox == null || b.FrameBox == null) continue;
                    // EdgeDistance 对重叠/相切返回 0，用 <= 保证 minGap=0 时重叠也能标记（< 会漏判）
                    if (a.FrameBox.EdgeDistance(b.FrameBox) <= minGap + 1e-9)
                    {
                        if (!a.RiskOverlap) { a.RiskOverlap = true; marked++; }
                        if (!b.RiskOverlap) { b.RiskOverlap = true; marked++; }
                    }
                }
            return marked;
        }

        /// <summary>检测图框两两间距是否小于 minGap，返回冲突对（索引）。</summary>
        public static List<int[]> DetectCollisions(IList<AFPlacement> placements, double minGap)
        {
            List<int[]> hits = new List<int[]>();
            if (placements == null) return hits;
            for (int i = 0; i < placements.Count; i++)
                for (int j = i + 1; j < placements.Count; j++)
                {
                    AFRect a = placements[i].FrameBox, b = placements[j].FrameBox;
                    if (a == null || b == null) continue;
                    if (a.EdgeDistance(b) < minGap) hits.Add(new int[] { i, j });
                }
            return hits;
        }

        /// <summary>
        /// 自动错开冲突图框：只平移图框（连同其有效绘图区），不动原始平面图。
        /// 平移后图框不再与平面图中心严格对齐，Note 会写明，供用户预览确认。
        /// </summary>
        public static void ResolveCollisions(IList<AFPlacement> placements, AFPlacementOptions opt)
        {
            List<int[]> hits = DetectCollisions(placements, opt.MinFrameGap);
            for (int k = 0; k < hits.Count; k++)
            {
                int i = hits[k][0], j = hits[k][1];
                AFPlacement a = placements[i], b = placements[j];
                if (a.FrameBox == null || b.FrameBox == null) continue;
                // 选分离主轴：比较 X/Y 方向合适的推开轴，取重叠更浅的方向推，位移最小
                double ax = a.FrameBox.CenterX, ay = a.FrameBox.CenterY;
                double bx = b.FrameBox.CenterX, by = b.FrameBox.CenterY;
                double dx = bx - ax, dy = by - ay;
                if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) { dx = 1; dy = 0; }

                // 目标：两框外框边距 >= minGap。沿 X 或 Y 中“中心分离度相对框半宽”更充分者作为推离轴。
                double halfWa = a.FrameBox.Width * 0.5, halfWb = b.FrameBox.Width * 0.5;
                double halfHa = a.FrameBox.Height * 0.5, halfHb = b.FrameBox.Height * 0.5;
                double sepX = (halfWa + halfWb + opt.MinFrameGap) - Math.Abs(dx);
                double sepY = (halfHa + halfHb + opt.MinFrameGap) - Math.Abs(dy);
                double sx = 0, sy = 0;
                if (sepX > 0 && sepY > 0)
                {
                    // 两轴都重叠，推位移较小的轴
                    if (sepX <= sepY) sx = (dx >= 0 ? 1 : -1) * sepX;
                    else sy = (dy >= 0 ? 1 : -1) * sepY;
                }
                else if (sepX > 0) sx = (dx >= 0 ? 1 : -1) * sepX;
                else if (sepY > 0) sy = (dy >= 0 ? 1 : -1) * sepY;
                else continue; // 已满足间距
                Shift(b, sx, sy);
                b.Note += "；为避免图框重叠已平移（请核对与平面图的对应）";
            }
        }

        private static void Shift(AFPlacement p, double dx, double dy)
        {
            p.InsertX += dx; p.InsertY += dy;
            if (p.FrameBox != null) p.FrameBox = new AFRect(
                p.FrameBox.MinX + dx, p.FrameBox.MinY + dy,
                p.FrameBox.MaxX + dx, p.FrameBox.MaxY + dy);
            if (p.ContentBox != null) p.ContentBox = new AFRect(
                p.ContentBox.MinX + dx, p.ContentBox.MinY + dy,
                p.ContentBox.MaxX + dx, p.ContentBox.MaxY + dy);
        }

        /// <summary>单位换算：把模型空间单位换算到 mm。unit: mm/cm/m/none。</summary>
        public static double UnitToMm(string unit)
        {
            if (string.IsNullOrEmpty(unit)) return 1;
            switch (unit.ToLowerInvariant())
            {
                case "mm": return 1;
                case "cm": return 10;
                case "m": return 1000;
                default: return 1; // none/unknown 由上层阻止插入并提示确认
            }
        }
    }
}
