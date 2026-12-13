using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot.AutoFrame
{
    /// <summary>
    /// DrawingScanner：遍历采集图模型空间实体 → 纯逻辑 AFEntity 列表。
    /// ★ 只读取，绝不写库；所有范围统一换算到 WCS mm。
    /// ★ 已存在的图框（块名命中图框库）标 IsFrame，交给上层跳过。
    /// ★ GeometricExtents 失败时有备用：用 BlockReference 几何 / 顶点遍历。
    /// </summary>
    internal static class DrawingScanner
    {
        internal sealed class ScanOutcome
        {
            public List<AFEntity> Entities = new List<AFEntity>();
            public int TotalScanned;
            public int FailedExtents;
            public int ExistingFrames;
            public long ElapsedMs;
            public string Warning = "";
        }

        /// <summary>扫描模型空间。unit 单位换算由 MmPerDrawingUnit 提供（mm/单位）。</summary>
        internal static ScanOutcome Scan(Document doc, FrameLibrary lib, bool includeXref, bool includeNested)
        {
            ScanOutcome outc = new ScanOutcome();
            if (doc == null || doc.Database == null)
            {
                outc.Warning = "没有打开的图纸";
                return outc;
            }
            Database db = doc.Database;
            double mmPerUnit = AcadUtil.MmPerUnit(db);
            if (mmPerUnit <= 0) mmPerUnit = 1;

            HashSet<string> frameNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (lib != null && lib.Frames != null)
                foreach (FrameEntry fe in lib.Frames)
                    if (fe != null && !string.IsNullOrEmpty(fe.BlockName)) frameNames.Add(fe.BlockName);

            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            // ★ 同一块定义 + 同一缩放/旋转/法向的块参照（设备块、重复图框）只算一次局部外包框，
            //   之后用各自的 BlockTransform 平移还原。真实工程图几百上千个同款设备块时
            //   这里能从“每块遍历几何”降到“一次遍历 + N 次矩阵变换”，是扫描卡顿的主因之一。
            Dictionary<string, Extents3d> blockExtCache = new Dictionary<string, Extents3d>();
            try
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt == null) { outc.Warning = "块表不可用"; return outc; }
                    BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
                    if (ms == null) { outc.Warning = "模型空间不可用"; return outc; }

                    foreach (ObjectId id in ms)
                    {
                        Entity ent = null;
                        try { ent = tr.GetObject(id, OpenMode.ForRead) as Entity; }
                        catch { continue; }
                        if (ent == null || ent.IsErased) continue;
                        outc.TotalScanned++;

                        AFEntity a = FromEntity(ent, id, tr, mmPerUnit, frameNames,
                                                includeXref, includeNested, outc, blockExtCache);
                        if (a != null) outc.Entities.Add(a);
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("扫描模型空间失败", ex);
                outc.Warning = "扫描失败：" + ex.Message;
            }
            finally
            {
                sw.Stop();
                outc.ElapsedMs = sw.ElapsedMilliseconds;
            }
            return outc;
        }

        private static AFEntity FromEntity(Entity ent, ObjectId id, Transaction tr, double mmPerUnit,
            HashSet<string> frameNames, bool includeXref, bool includeNested, ScanOutcome outc,
            Dictionary<string, Extents3d> blockExtCache)
        {
            AFEntity a = new AFEntity();
            try { a.Handle = id.Handle.ToString(); } catch { a.Handle = ""; }
            try { a.Layer = ent.Layer; } catch { }
            string type = ent.GetType().Name;
            a.TypeName = type;

            // 外部参照判定（IsFromExternalReference 在块表记录上，不在块参照上）
            if (ent is BlockReference)
            {
                BlockReference br = (BlockReference)ent;
                string bname = "";
                try
                {
                    ObjectId btrId = br.BlockTableRecord;
                    BlockTableRecord btr = tr.GetObject(btrId, OpenMode.ForRead) as BlockTableRecord;
                    if (btr != null)
                    {
                        bname = btr.Name;
                        a.IsXref = btr.IsFromExternalReference;
                    }
                }
                catch { }
                if (a.IsXref && !includeXref) return null;
                a.BlockName = bname;
                a.IsBlockRef = true;
                a.IsNested = includeNested; // 宿主层块参照，内部嵌套由下方展开控制
                if (frameNames.Contains(bname)) { a.IsFrame = true; outc.ExistingFrames++; }
                // 设备块启发式：块名含常见电气符号关键词
                a.IsDeviceBlock = LooksLikeDevice(bname);
            }

            // 文字/标注/引线判定
            if (ent is DBText || ent is MText) a.IsText = true;
            if (ent is Dimension) a.IsDimension = true;
            if (ent is Leader || ent is MLeader) { a.IsLeader = true; a.IsDimension = true; }

            // 闭合轮廓判定
            if (ent is Polyline) { try { a.IsClosedOutline = ((Polyline)ent).Closed; } catch { } }
            if (ent is Polyline2d) { try { a.IsClosedOutline = ((Polyline2d)ent).Closed; } catch { } }
            if (ent is Circle || ent is Ellipse || ent is Region || ent is Hatch) a.IsClosedOutline = true;

            // 几何范围：块参照先走局部外包框缓存；TryExtents 失败则备用 BlockReference 几何
            var ex = ent is BlockReference
                ? CachedBlockExtents((BlockReference)ent, tr, blockExtCache)
                : null;
            if (!ex.HasValue) ex = AcadUtil.TryExtents(ent);
            Point3d p0, p1;
            if (ex.HasValue)
            {
                p0 = ex.Value.MinPoint; p1 = ex.Value.MaxPoint;
            }
            else
            {
                outc.FailedExtents++;
                if (ent is BlockReference)
                {
                    try
                    {
                        BlockReference br = (BlockReference)ent;
                        var be = AcadUtil.FrameExtents(br, tr);
                        if (be.HasValue) { p0 = be.Value.MinPoint; p1 = be.Value.MaxPoint; }
                        else return null;
                    }
                    catch { return null; }
                }
                else return null; // 无任何范围信息，跳过（只影响计算，不改原始图元）
            }

            double x0 = p0.X * mmPerUnit, y0 = p0.Y * mmPerUnit;
            double x1 = p1.X * mmPerUnit, y1 = p1.Y * mmPerUnit;
            a.Box = new AFRect(x0, y0, x1, y1);
            if (!a.Box.IsValid) return null;
            return a;
        }

        /// <summary>
        /// 块参照外包框缓存：键 = 块定义 + 缩放 + 旋转 + 法向（即 BlockTransform 的线性部分）。
        /// 同一个块同尺寸插 N 次，几何遍历只做一次；不同插点用各自 BlockTransform 还原。
        /// 缓存只影响读取性能，不改变「参照自身 extents」的语义（不做定义法替换）。
        /// </summary>
        private static Extents3d? CachedBlockExtents(BlockReference br, Transaction tr,
            Dictionary<string, Extents3d> cache)
        {
            if (br == null || cache == null) return AcadUtil.TryExtents(br);
            // 带属性的块（图框标题栏等）文字长短各异，缓存局部框会串到别的参照上，宁可逐个算准。
            try { if (br.AttributeCollection != null && br.AttributeCollection.Count > 0)
                    return AcadUtil.TryExtents(br); }
            catch { }
            try
            {
                string key = BlockTransformKey(br, tr);
                Extents3d local;
                if (cache.TryGetValue(key, out local))
                {
                    Extents3d restored = local;
                    restored.TransformBy(br.BlockTransform); // 2014 的 TransformBy 返回 void
                    if (!double.IsNaN(restored.MinPoint.X) && !double.IsInfinity(restored.MinPoint.X))
                        return restored;
                }
                Extents3d? direct = AcadUtil.TryExtents(br);
                if (!direct.HasValue) return null;
                try
                {
                    Extents3d localBox = direct.Value;
                    localBox.TransformBy(br.BlockTransform.Inverse());
                    if (!double.IsNaN(localBox.MinPoint.X) && !double.IsInfinity(localBox.MinPoint.X))
                        cache[key] = localBox;
                }
                catch { }
                return direct;
            }
            catch { return AcadUtil.TryExtents(br); }
        }

        private static string BlockTransformKey(BlockReference br, Transaction tr)
        {
            string def = "";
            try
            {
                ObjectId defId = AcadUtil.EvaluatedDefinitionId(br);
                if (!defId.IsNull) def = defId.Handle.ToString();
            }
            catch { }
            Scale3d s = br.ScaleFactors;
            Vector3d n = br.Normal;
            return def + "|" + F(s.X) + "," + F(s.Y) + "," + F(s.Z)
                       + "|" + F(br.Rotation)
                       + "|" + F(n.X) + "," + F(n.Y) + "," + F(n.Z);
        }

        private static string F(double v)
        {
            return v.ToString("F6", CultureInfo.InvariantCulture);
        }

        private static bool LooksLikeDevice(string blockName)
        {
            if (string.IsNullOrEmpty(blockName)) return false;
            string b = blockName.ToLowerInvariant();
            string[] keys = { "灯", "开关", "插座", "配电", "配电箱", "灯具", "疏散", "烟感",
                              "light", "switch", "socket", "outlet", "panel", "breaker" };
            for (int i = 0; i < keys.Length; i++) if (b.Contains(keys[i])) return true;
            return false;
        }
    }
}
