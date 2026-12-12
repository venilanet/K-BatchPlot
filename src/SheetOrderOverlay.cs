using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    /// <summary>
    /// 框选 / 扫描之后，在 CAD 图面上直接盖一层红色编号标记：
    /// 红色矩形 = 本次会打印的一个范围，中间大数字 = 打印顺序。
    /// 用户一眼就能看出漏框、漏选、顺序对不对；没编号的图框就是没纳入本次打印。
    ///
    /// 实现要点：
    /// 1) 用真实 Entity 画在当前空间，放专用「不打印」图层；确认导出前先清掉，绝不混进 PDF。
    /// 2) 标记对象只由本类创建和擦除，不碰用户图形；下次启动/下一次框选会先清旧标记。
    /// 3) 全部用 AutoCAD 2014 实测存在的 API（Polyline / MText / LayerTableRecord.IsPlottable），不用高版本接口。
    /// </summary>
    public static class SheetOrderOverlay
    {
        private const string LayerName = "K-BATCHPLOT_图面编号";
        private static readonly List<ObjectId> _ids = new List<ObjectId>();
        private static bool _visible;

        public static bool Visible { get { return _visible && _ids.Count > 0; } }

        /// <summary>按图框型扫描结果标注，数字直接用清单里的打印顺序。</summary>
        public static void Show(IList<SheetItem> sheets)
        {
            List<Extents2d> rects = new List<Extents2d>();
            if (sheets != null)
                foreach (SheetItem s in sheets)
                    if (s != null) rects.Add(s.WindowWcs);
            ShowRects(rects);
        }

        /// <summary>按手动框选的范围标注，数字 = 表格里的序号。</summary>
        public static void ShowManual(IList<ManualPickItem> items)
        {
            List<Extents2d> rects = new List<Extents2d>();
            if (items != null)
                foreach (ManualPickItem it in items)
                    if (it != null) rects.Add(it.WindowWcs);
            ShowRects(rects);
        }

        /// <summary>清单被删行 / 排序 / 上移下移后，若标记还开着就按新顺序重画。</summary>
        public static void RefreshIfVisible(IList<SheetItem> sheets)
        {
            if (Visible) Show(sheets);
        }

        public static void RefreshManualIfVisible(IList<ManualPickItem> items)
        {
            if (Visible) ShowManual(items);
        }

        /// <summary>清空本类上一次画的所有标记（不碰其它图层和对象）。</summary>
        public static void Clear()
        {
            try
            {
                if (_ids.Count > 0)
                {
                    Autodesk.AutoCAD.ApplicationServices.Document doc = AcCore.DocumentManager.MdiActiveDocument;
                    if (doc != null)
                    {
                        Database db = doc.Database;
                        using (doc.LockDocument())
                        using (Transaction tr = db.TransactionManager.StartTransaction())
                        {
                            foreach (ObjectId id in _ids)
                            {
                                try
                                {
                                    if (id.IsNull) continue;
                                    Entity e = tr.GetObject(id, OpenMode.ForWrite) as Entity;
                                    if (e != null && !e.IsErased) e.Erase();
                                }
                                catch { }
                            }
                            tr.Commit();
                        }
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("清除图面编号跳过：" + ex.Message); }
            finally
            {
                _ids.Clear();
                _visible = false;
            }
        }

        /// <summary>核心：把一组 WCS 矩形画成红框 + 居中大数字。</summary>
        public static void ShowRects(IList<Extents2d> rects)
        {
            Clear();
            if (rects == null || rects.Count == 0) return;

            Autodesk.AutoCAD.ApplicationServices.Document doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null || doc.Database == null) return;
            Database db = doc.Database;
            int drawn = 0;

            try
            {
                using (doc.LockDocument())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    ObjectId layerId = EnsureLayer(tr, db);
                    // ★ 必须画到「模型空间」而不是 CurrentSpaceId：
                    //   图框扫描结果 WindowWcs 是模型坐标，用户当前若停在布局标签，
                    //   画进图纸空间就永远看不到（2026-12-12 真机反馈「框选后没有红框」）。
                    BlockTableRecord space = GetModelSpace(tr, db);
                    if (space == null) space = tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite) as BlockTableRecord;
                    if (space == null) return;

                    for (int i = 0; i < rects.Count; i++)
                    {
                        Extents2d r = rects[i];
                        double x0 = Math.Min(r.MinPoint.X, r.MaxPoint.X);
                        double x1 = Math.Max(r.MinPoint.X, r.MaxPoint.X);
                        double y0 = Math.Min(r.MinPoint.Y, r.MaxPoint.Y);
                        double y1 = Math.Max(r.MinPoint.Y, r.MaxPoint.Y);
                        double w = x1 - x0, h = y1 - y0;
                        if (w <= 1e-9 || h <= 1e-9) continue;

                        double minSide = Math.Min(w, h);
                        Polyline box = new Polyline();
                        box.Closed = true;
                        box.AddVertexAt(0, new Point2d(x0, y0), 0, 0, 0);
                        box.AddVertexAt(1, new Point2d(x1, y0), 0, 0, 0);
                        box.AddVertexAt(2, new Point2d(x1, y1), 0, 0, 0);
                        box.AddVertexAt(3, new Point2d(x0, y1), 0, 0, 0);
                        box.LayerId = layerId;
                        box.ColorIndex = 1;                                  // ACI 1 = 红，跟参考图一致
                        box.ConstantWidth = Math.Max(minSide * 0.010, 0.01); // 粗一点，缩略图里也看得见
                        space.AppendEntity(box);
                        tr.AddNewlyCreatedDBObject(box, true);
                        _ids.Add(box.ObjectId);

                        MText num = new MText();
                        num.Contents = (i + 1).ToString();
                        num.Location = new Point3d((x0 + x1) / 2, (y0 + y1) / 2, 0);
                        num.Attachment = AttachmentPoint.MiddleCenter;
                        num.TextHeight = minSide * 0.24;                     // 居中大数字，跟参考图一样大
                        num.LayerId = layerId;
                        num.ColorIndex = 1;
                        space.AppendEntity(num);
                        tr.AddNewlyCreatedDBObject(num, true);
                        _ids.Add(num.ObjectId);
                        drawn++;
                    }
                    tr.Commit();
                    _visible = _ids.Count > 0;
                }
                // ★ 画完必须强制重生成 + 刷新屏幕：只提交事务不刷新，AutoCAD 常常要等下一次
                //   视图操作才把新实体画出来，用户当场看不到红框（2026-12-12 真机反馈）。
                try { doc.Editor.Regen(); } catch { }
                try { AcCore.UpdateScreen(); } catch { }
                if (drawn > 0)
                    AcadUtil.Say("已在图上标出 " + drawn + " 个打印顺序编号；没有编号的图框就是本次没选中。");
                else
                    AcadUtil.Say("图面编号：一个可画的范围都没有（范围尺寸为 0）。");
            }
            catch (Exception ex)
            {
                Logger.Warn("图面编号绘制失败：" + ex.Message);
                Clear();
            }
        }

        /// <summary>取模型空间记录（写模式）；取不到返回 null，由调用方回退到当前空间。</summary>
        private static BlockTableRecord GetModelSpace(Transaction tr, Database db)
        {
            try
            {
                BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt == null || !bt.Has(BlockTableRecord.ModelSpace)) return null;
                return tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite) as BlockTableRecord;
            }
            catch (Exception ex) { Logger.Verbose("取模型空间失败：" + ex.Message); return null; }
        }

        /// <summary>专用图层设为不打印；就算用户忘记清标记，导出也不会带上红框和数字。</summary>
        private static ObjectId EnsureLayer(Transaction tr, Database db)
        {
            LayerTable lt = tr.GetObject(db.LayerTableId, OpenMode.ForRead) as LayerTable;
            if (lt == null) return ObjectId.Null;
            if (lt.Has(LayerName))
            {
                // ★ 图层已存在时也要强制打开/解冻/解锁：
                //   之前版本建过这个图层，用户一旦手动关掉或冻结，后面所有编号都会「画了但看不见」。
                ObjectId oldId = lt[LayerName];
                try
                {
                    LayerTableRecord old = tr.GetObject(oldId, OpenMode.ForWrite) as LayerTableRecord;
                    if (old != null)
                    {
                        old.IsOff = false;
                        old.IsFrozen = false;
                        old.IsLocked = false;
                        old.IsPlottable = false;
                    }
                }
                catch (Exception ex) { Logger.Verbose("重开编号图层跳过：" + ex.Message); }
                return oldId;
            }

            lt.UpgradeOpen();
            LayerTableRecord ltr = new LayerTableRecord();
            ltr.Name = LayerName;
            ltr.IsPlottable = false;
            ObjectId id = lt.Add(ltr);
            tr.AddNewlyCreatedDBObject(ltr, true);
            return id;
        }
    }
}
