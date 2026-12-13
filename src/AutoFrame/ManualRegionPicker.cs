using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;

namespace MPlot.AutoFrame
{
    /// <summary>
    /// ManualRegionPicker：手动框选单个 / 连续框选多个平面图范围。
    /// ★ 用 AutoCAD 原生 Editor 交互（GetPoint/GetCorner），不模拟鼠标坐标。
    /// ★ UCS→WCS：GetPoint 返回 WCS 点，范围统一在 WCS 计算，不受 UCS 旋转/视图缩放影响。
    /// ★ Esc 只取消当前一次框选；已完成的区域由调用方保留。
    /// ★ 两种范围模式：strict=严格用框选矩形；actual=框内实体实际范围（可切换）。
    /// </summary>
    internal static class ManualRegionPicker
    {
        internal sealed class PickOutcome
        {
            public List<AFRegion> Regions = new List<AFRegion>();
            public string Message = "";
            public bool Canceled = false;
        }

        internal sealed class PickOptions
        {
            public bool Continuous = false;           // 连续框选
            public bool UseEntityBounds = true;       // true=B 实体实际范围 / false=A 严格框选范围
            public bool IncludeIntersecting = true;   // B 模式：纳入与框相交的实体（否则只纳入完全包含）
            public double MmPerUnit = 1;
            /// <summary>
            /// ★ 性能：实体列表懒加载。框选交互前不扫描全图，等矩形都选完再取缓存，
            ///   避免「点框选按钮 → 卡住几秒 → 才能拖鼠标」。返回 null 时用 Pick 的 entities 参数。
            /// </summary>
            public Func<IList<AFEntity>> EntityProvider = null;
        }

        /// <summary>进入 CAD 交互前的提示（调用方需先 Ui.StartInteraction）。</summary>
        internal static PickOutcome Pick(Document doc, IList<AFEntity> entities,
                                         PickOptions opt, AFRegionOptions regionOpt)
        {
            PickOutcome outc = new PickOutcome();
            if (doc == null || doc.Editor == null) { outc.Message = "没有活动图纸"; return outc; }
            Editor ed = doc.Editor;
            int seq = 1;
            do
            {
                AFRect rect = PickOneRect(ed, seq, opt.Continuous);
                if (rect == null) { outc.Canceled = true; break; }

                // ★ 用户定案：矩形就是图框本身——一个矩形 = 一个图框任务，不做聚类拆分（数量关系不变）。
                //   ★ 2026-12-13 补充「图形居中」：矩形[Box]决定"套哪个/放哪一带"，
                //     但图框要套在图形真正中心，不能只按手画矩形中心（手框常偏/框大一圈）。
                //     故额外算框内真实实体的外包框[ContentBox]作为居中基准；
                //     异常时（实体越框太远/空框）退回矩形中心，保证确定性不丢失。
                AFRegion r = new AFRegion();
                r.Id = seq;
                r.Box = rect.Clone();
                r.Name = "图框" + seq.ToString("00");
                r.Source = "manual";
                r.Status = "ok";
                r.EntityCount = 0;
                outc.Regions.Add(r);
                seq++;
                if (!opt.Continuous) break;
            } while (true);

            // ★ 居中基准延后到交互结束后一次性计算：
            //   1) 首次框选不再因为全图扫描卡在鼠标交互前；
            //   2) 连续框选 N 个矩形只取一次实体列表、只遍历一次（原来每个矩形遍历一遍）。
            if (outc.Regions.Count > 0)
            {
                IList<AFEntity> ents = (opt != null && opt.EntityProvider != null)
                    ? opt.EntityProvider() : entities;
                for (int i = 0; i < outc.Regions.Count; i++)
                {
                    AFRegion r = outc.Regions[i];
                    r.ContentBox = ComputeContentBox(r.Box, ents, opt);
                }
            }

            outc.Message = outc.Regions.Count > 0
                ? "已记录 " + outc.Regions.Count + " 个框选区域" + (outc.Canceled ? "（已结束）" : "")
                : (outc.Canceled ? "已取消框选" : "未框选到区域");
            return outc;
        }

        /// <summary>
        /// ★ 图形居中基准：算框选矩形内「真实图形内容」的外包框。
        ///   判据保守，宁可退回矩形中心也不乱套：
        ///   1) 只纳入中心落在框内的可用实体（非图框/非排除/范围有效），避免框边一条长线把外包拉飞；
        ///   2) 结果框必须与用户框"实质重合"（中心偏移不超半框、尺寸不超框的1.5倍），否则判为异常实体，退回矩形中心；
        ///   3) 没有实体（空框/未扫描）时返回 null，调用方用矩形中心。
        ///   IncludeIntersecting=true 时放宽为"与框相交即纳入"，供用户切换。
        /// </summary>
        private static AFRect ComputeContentBox(AFRect rect, IList<AFEntity> entities, PickOptions opt)
        {
            if (rect == null || !rect.IsValid || entities == null || entities.Count == 0) return null;
            bool loose = opt != null && opt.IncludeIntersecting;
            List<AFRect> inside = new List<AFRect>();
            for (int i = 0; i < entities.Count; i++)
            {
                AFEntity e = entities[i];
                if (e == null || !e.IsUsable || e.Box == null || !e.Box.IsValid) continue; // 排除已有图框/被排除/坏范围
                bool take = loose ? rect.Intersects(e.Box)
                                  : (e.Box.CenterX >= rect.MinX && e.Box.CenterX <= rect.MaxX
                                     && e.Box.CenterY >= rect.MinY && e.Box.CenterY <= rect.MaxY);
                if (take) inside.Add(e.Box.Clone());
            }
            if (inside.Count == 0) return null;
            AFRect content = AFRect.UnionAll(inside);
            if (content == null || !content.IsValid) return null;

            // 合理性校验：内容框中心不能离用户框中心太远，尺寸不能远大于用户框
            double halfW = rect.Width * 0.5, halfH = rect.Height * 0.5;
            double dx = Math.Abs(content.CenterX - rect.CenterX);
            double dy = Math.Abs(content.CenterY - rect.CenterY);
            if (dx > halfW || dy > halfH) return null;                       // 中心偏出用户框一半 → 异常
            if (content.Width > rect.Width * 1.5 || content.Height > rect.Height * 1.5) return null; // 内容远大于框 → 异常
            return content;
        }

        /// <summary>
        /// 一次矩形框选：GetPoint 取第一角 + GetPoint 取第二角；
        /// ★ 用 PointMonitor + TransientManager 实时画「矩形」（而非 GetCorner 的点到点橡皮筋线），
        ///   拖动时四边都在动，直观看到完整范围。全部临时图形交互结束即清除，零残留。
        /// </summary>
        private static AFRect PickOneRect(Editor ed, int seq, bool continuous)
        {
            string firstPrompt = continuous
                ? "\n框选第 " + seq + " 个平面图：指定第一角点（回车结束框选）: "
                : "\n指定平面图范围第一角点: ";
            PromptPointResult p1 = ed.GetPoint(firstPrompt);
            if (p1.Status != PromptStatus.OK) return null;

            Point3d basePt = p1.Value;
            RubberRect rubber = new RubberRect();
            PointMonitorEventHandler monitor = delegate(object sender, PointMonitorEventArgs e)
            {
                try
                {
                    if (e.Context == null) return;
                    rubber.Update(basePt, e.Context.ComputedPoint); // ComputedPoint 为 WCS，与 GetPoint 同源
                }
                catch { }
            };
            ed.PointMonitor += monitor;
            try
            {
                PromptPointOptions cornerOpt = new PromptPointOptions("\n指定另一角点（拖动画矩形，Esc 取消本次）: ");
                PromptPointResult p2 = ed.GetPoint(cornerOpt);
                if (p2.Status != PromptStatus.OK) return null;
                // GetPoint 返回 WCS；归一化对角点（支持左右/上下任意拖动方向）
                Point3d a = p1.Value, b = p2.Value;
                return new AFRect(a.X, a.Y, b.X, b.Y);
            }
            finally
            {
                ed.PointMonitor -= monitor;
                rubber.Clear();
            }
        }

        /// <summary>框选时的临时矩形：PointMonitor 每帧重建 4 条 transient 线，交互结束清除。</summary>
        private sealed class RubberRect
        {
            private readonly List<Entity> _ents = new List<Entity>();
            private readonly TransientManager _tm;
            private readonly IntegerCollection _vps = new IntegerCollection();
            private bool _hasLast;
            private Point3d _lastA, _lastB;
            private long _lastDrawTicks;
            /// <summary>最快 40 帧/秒：PointMonitor 在复杂图上每帧 Add/Erase transient 会触发整视图重绘。</summary>
            private const long MinFrameTicks = 250000; // 25ms = 10,000 ticks/ms

            public RubberRect() { _tm = TransientManager.CurrentTransientManager; }

            public void Update(Point3d a, Point3d b)
            {
                if (_hasLast && SameXy(_lastA, a) && SameXy(_lastB, b)) return; // 同点不重画
                long now = DateTime.UtcNow.Ticks;
                // ★ 节流：鼠标高频移动时不必每个 PointMonitor 事件都擦掉重画 4 条线。
                //   25ms 以内直接跳过（视觉仍是连续矩形），大幅降低 CAD 视图重绘次数。
                if (_hasLast && now - _lastDrawTicks < MinFrameTicks) return;
                _lastDrawTicks = now;
                _lastA = a; _lastB = b; _hasLast = true;
                Clear();
                if (_tm == null || Math.Abs(b.X - a.X) < 1e-9 || Math.Abs(b.Y - a.Y) < 1e-9) return;
                double z = a.Z;
                Point3d p0 = new Point3d(a.X, a.Y, z);
                Point3d p1 = new Point3d(b.X, a.Y, z);
                Point3d p2 = new Point3d(b.X, b.Y, z);
                Point3d p3 = new Point3d(a.X, b.Y, z);
                try
                {
                    AddLine(p0, p1); AddLine(p1, p2); AddLine(p2, p3); AddLine(p3, p0);
                }
                catch { }
            }

            private static bool SameXy(Point3d x, Point3d y)
            {
                return Math.Abs(x.X - y.X) < 1e-6 && Math.Abs(x.Y - y.Y) < 1e-6;
            }

            private void AddLine(Point3d s, Point3d e)
            {
                Line ln = new Line(s, e);
                ln.ColorIndex = 7; // 随背景反色：暗底白线/亮底黑线，任何主题都看得清
                ln.LineWeight = LineWeight.LineWeight030;
                _tm.AddTransient(ln, TransientDrawingMode.Main, 128, _vps);
                _ents.Add(ln);
            }

            public void Clear()
            {
                for (int i = 0; i < _ents.Count; i++)
                {
                    if (_tm != null) { try { _tm.EraseTransient(_ents[i], _vps); } catch { } }
                    try { _ents[i].Dispose(); } catch { }
                }
                _ents.Clear();
                _hasLast = false;
            }
        }

    }
}
