using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;

namespace MPlot.AutoFrame
{
    /// <summary>
    /// FramePreview：Transient 临时预览。
    /// 蓝(ACI5)=已识别平面图区域 / 绿(ACI3)=推荐图框 / 黄(ACI2)=风险待确认 / 红(ACI1)=无法匹配。
    /// ★ 只画临时图形，不写数据库、不进撤销栈、预览阶段绝不插入正式图框。
    /// ★ Clear() 先 EraseTransient 再 Dispose，图纸零残留（与批打预览一致）。
    /// </summary>
    internal static class FramePreview
    {
        private sealed class Mark { public Entity Ent; }
        private static readonly List<Mark> _marks = new List<Mark>();
        private static bool _visible;

        public static bool Visible { get { return _visible && _marks.Count > 0; } }
        public static int Count { get { return _marks.Count; } }
        private static IntegerCollection AllVp() { return new IntegerCollection(); }

        /// <summary>预览项：矩形范围 + 颜色 ACI + 标高(便于叠加分辨)。</summary>
        internal sealed class Item
        {
            public AFRect Rect;
            public short ColorIndex;
            public double Z = 0;
        }

        public static void Render(IList<Item> items)
        {
            Clear();
            if (items == null || items.Count == 0) return;
            TransientManager tm = TransientManager.CurrentTransientManager;
            if (tm == null) { AutoFrameLog.Warn("预览：TransientManager 不可用"); return; }

            int drawn = 0;
            for (int i = 0; i < items.Count; i++)
            {
                Item it = items[i];
                if (it == null || it.Rect == null || !it.Rect.IsValid) continue;
                try
                {
                    AddRect(it.Rect, it.ColorIndex, it.Z, tm);
                    drawn++;
                }
                catch (Exception ex) { AutoFrameLog.Warn("预览画框失败：" + ex.Message); }
            }
            _visible = drawn > 0;
            AutoFrameLog.Info("CAD 预览：请求 " + items.Count + " 项，画出 " + drawn + " 项");
        }

        private static void AddRect(AFRect r, short color, double z, TransientManager tm)
        {
            Point3d p0 = new Point3d(r.MinX, r.MinY, z);
            Point3d p1 = new Point3d(r.MaxX, r.MinY, z);
            Point3d p2 = new Point3d(r.MaxX, r.MaxY, z);
            Point3d p3 = new Point3d(r.MinX, r.MaxY, z);
            AddLine(p0, p1, color, tm);
            AddLine(p1, p2, color, tm);
            AddLine(p2, p3, color, tm);
            AddLine(p3, p0, color, tm);
        }

        private static void AddLine(Point3d a, Point3d b, short color, TransientManager tm)
        {
            Line ln = new Line(a, b);
            ln.ColorIndex = color;
            ln.LineWeight = LineWeight.LineWeight030;
            tm.AddTransient(ln, TransientDrawingMode.Main, 128, AllVp());
            _marks.Add(new Mark { Ent = ln });
        }

        public static void Clear()
        {
            try
            {
                if (_marks.Count > 0)
                {
                    TransientManager tm = TransientManager.CurrentTransientManager;
                    foreach (Mark m in _marks)
                    {
                        if (m == null || m.Ent == null) continue;
                        if (tm != null) { try { tm.EraseTransient(m.Ent, AllVp()); } catch { } }
                        try { m.Ent.Dispose(); } catch { }
                    }
                    _marks.Clear();
                }
            }
            catch (Exception ex) { AutoFrameLog.Warn("预览清理失败：" + ex.Message); }
            _visible = false;
        }
    }
}
