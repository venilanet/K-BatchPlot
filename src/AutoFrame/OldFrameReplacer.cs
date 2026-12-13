using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;

namespace MPlot.AutoFrame
{
    /// <summary>
    /// V2 批量替换图框（2026-12-13 用户定案）：
    ///   原图已套其他设计院图框 → 冻结旧框到 K-OLD-FRAME 图层（关闭+冻结+禁打印，不删除、可恢复），
    ///   再按本院模板+比例在旧框位置插新框。
    /// ★ 安全约束：
    ///   1) 只改旧框实体的图层，绝不删除任何实体（用户定案「冻结保留」）；
    ///   2) 只处理「落在替换区域 Box 内」且几何像标准幅面的块参照/闭合矩形，不误伤图形/设备块；
    ///   3) 冻结用独立事务 + LockDocument，一次 UNDO 可撤销冻结；插图复用 FrameBlockInserter（再一次 UNDO）。
    /// </summary>
    internal static class OldFrameReplacer
    {
        internal const string OldLayer = "K-OLD-FRAME";

        internal sealed class FreezeOutcome
        {
            public int Frozen;
            public int Scanned;
            public List<string> Warnings = new List<string>();
            public string Message = "";
        }

        /// <summary>
        /// 冻结所有落在 boxes 内、且几何像标准幅面图框的旧框实体（改图层到 K-OLD-FRAME）。
        /// 只改图层不删实体；目标图层设为关闭/冻结/禁打印，旧框从图面消失但可随时恢复。
        /// </summary>
        internal static FreezeOutcome Freeze(Document owner, IList<AFRect> boxes, double minShortSide)
        {
            FreezeOutcome outc = new FreezeOutcome();
            if (owner == null || owner.Database == null)
            {
                outc.Message = "采集图已关闭";
                return outc;
            }
            if (boxes == null || boxes.Count == 0)
            {
                outc.Message = "没有替换区域";
                return outc;
            }
            Database db = owner.Database;
            double mmPerUnit = AcadUtil.MmPerUnit(db);
            if (!(mmPerUnit > 0)) mmPerUnit = 1;

            try
            {
                using (DocumentLock docLock = owner.LockDocument())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    EnsureFrozenLayer(db, tr);
                    BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt == null) { outc.Message = "块表不可用"; return outc; }
                    BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
                    if (ms == null) { outc.Message = "模型空间不可用"; return outc; }

                    foreach (ObjectId id in ms)
                    {
                        Entity ent = null;
                        try { ent = tr.GetObject(id, OpenMode.ForWrite) as Entity; }
                        catch { continue; }
                        if (ent == null || ent.IsErased) continue;
                        outc.Scanned++;

                        // 只处理块参照或闭合多段线（旧图框的两种常见形态）
                        bool shapeOk = ent is BlockReference
                                    || (ent is Polyline && ((Polyline)ent).Closed);
                        if (!shapeOk) continue;
                        // 本院刚插的新框图层不动，避免重复替换把自己冻结
                        if (string.Equals(ent.Layer, "K-AUTO-FRAME", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(ent.Layer, OldLayer, StringComparison.OrdinalIgnoreCase)) continue;

                        Autodesk.AutoCAD.DatabaseServices.Extents3d? ex = null;
                        try { ex = ent.GeometricExtents; } catch { }
                        if (!ex.HasValue) continue;
                        double x0 = ex.Value.MinPoint.X * mmPerUnit, y0 = ex.Value.MinPoint.Y * mmPerUnit;
                        double x1 = ex.Value.MaxPoint.X * mmPerUnit, y1 = ex.Value.MaxPoint.Y * mmPerUnit;
                        AFRect box = new AFRect(x0, y0, x1, y1);

                        // 落在任一替换区域内 + 几何像标准幅面 → 冻结
                        bool inBox = false;
                        for (int i = 0; i < boxes.Count; i++)
                            if (boxes[i] != null && boxes[i].Intersects(box)) { inBox = true; break; }
                        if (!inBox) continue;
                        if (!OldFrameDetector.IsPaperLike(box, minShortSide, OldFrameDetector.DefaultAspectTol)) continue;

                        try
                        {
                            ent.Layer = OldLayer;
                            outc.Frozen++;
                        }
                        catch (Exception iex)
                        {
                            outc.Warnings.Add("冻结旧框失败（句柄 " + id.Handle + "）：" + iex.Message);
                        }
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("冻结旧图框失败", ex);
                outc.Message = "冻结失败：" + ex.Message;
                return outc;
            }
            outc.Message = "冻结旧框 " + outc.Frozen + " 个（扫描 " + outc.Scanned
                         + " 个实体，移到 " + OldLayer + " 图层：关闭+冻结+禁打印，未删除）。";
            return outc;
        }

        /// <summary>确保 K-OLD-FRAME 图层存在且已关闭、冻结、禁打印（旧框保留但从图面/打印消失）。</summary>
        private static void EnsureFrozenLayer(Database db, Transaction tr)
        {
            LayerTable lt = tr.GetObject(db.LayerTableId, OpenMode.ForRead) as LayerTable;
            if (lt == null) return;
            if (!lt.Has(OldLayer))
            {
                lt.UpgradeOpen();
                LayerTableRecord ltr = new LayerTableRecord();
                ltr.Name = OldLayer;
                ltr.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(
                    Autodesk.AutoCAD.Colors.ColorMethod.ByAci, 8);
                lt.Add(ltr);
                tr.AddNewlyCreatedDBObject(ltr, true);
            }
            LayerTableRecord layer = tr.GetObject(lt[OldLayer], OpenMode.ForWrite) as LayerTableRecord;
            if (layer != null)
            {
                layer.IsOff = true;
                layer.IsFrozen = true;
                layer.IsPlottable = false;
            }
        }
    }
}
