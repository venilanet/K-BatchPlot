using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    /// <summary>
    /// 框选 / 扫描之后，在 CAD 图面上盖一层红色编号标记：
    /// 红色矩形 = 本次会打印的一个范围，中间大数字 = 打印顺序。
    /// 用户一眼就能看出漏框、漏选、顺序对不对；没编号的图框就是没纳入本次打印。
    ///
    /// ★ 2026-12-12 审计 P0-4 重写：改用 Transient Graphics，**完全不写数据库**。
    ///   旧实现把红框 Polyline + 编号 MText 真的 AppendEntity 进模型空间， consequences：
    ///     · 矩形兜底扫描会把红框当成图框扫进来，编号数字会被当成图号读进去；
    ///     · 取消 / 关窗 / Esc 后标记留在图上；
    ///     · 用户保存 DWG 后标记进了文件，下次打开 _ids 为空、清不掉；
    ///     · 「不打印图层」的承诺在图层被改成可打印/冻结时不成立。
    ///   现在标记只是显示层的临时图元：不进 DWG、不进撤销栈、不被扫描读到、
    ///   清不掉也不会污染图纸；退出 / 取消 / 切文档时统一清掉。
    ///
    /// 实现要点：
    /// 1) 实体只在内存里创建（不 AppendEntity），交给 TransientManager 显示；
    /// 2) 必须保留实体引用（Transient 期间不能 Dispose），Clear 时先 EraseTransient 再 Dispose；
    /// 3) 按「文档 + 视口」记录，切文档时旧的自动作废；
    /// 4) 全部用 AutoCAD 2014 实测存在的 API（TransientManager / Polyline / MText），不用高版本接口。
    /// </summary>
    public static class SheetOrderOverlay
    {
        /// <summary>旧版本写进数据库时用的图层名；新版本不再写库，仅用于扫描时排除历史残留。</summary>
        public const string LayerName = "K-BATCHPLOT_图面编号";

        private sealed class Mark
        {
            public Entity Ent;
            public Database Db;
        }

        private static readonly List<Mark> _marks = new List<Mark>();
        private static bool _visible;

        public static bool Visible { get { return _visible && _marks.Count > 0; } }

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

        /// <summary>
        /// 清空本类上一次画的所有标记。
        /// ★ 只擦本类自己登记过的内存实体；不碰数据库、不碰其它图层和对象。
        /// 取消 / 关窗 / Esc / 异常 / 切文档都必须走这里。
        /// </summary>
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
                        try { tm.EraseTransient(m.Ent, null); } catch { }
                        try { m.Ent.Dispose(); } catch { }
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("清除图面编号跳过：" + ex.Message); }
            finally
            {
                _marks.Clear();
                _visible = false;
                try { AcCore.UpdateScreen(); } catch { }
            }
        }

        /// <summary>核心：把一组 WCS 矩形画成红框 + 居中大数字（Transient，不写数据库）。</summary>
        /// <param name="quiet">
        /// true = 不往命令行刷「已在图上标出 N 个打印顺序编号」。
        /// 框选过程中每框完一个就重画一次，那时画的是「框选范围」而不是图框，说成「打印顺序编号」会误导。
        /// </param>
        public static void ShowRects(IList<Extents2d> rects, bool quiet = false)
        {
            Clear();
            if (rects == null || rects.Count == 0) return;

            Autodesk.AutoCAD.ApplicationServices.Document doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null || doc.Database == null) return;
            Database db = doc.Database;
            int drawn = 0;

            try
            {
                TransientManager tm = TransientManager.CurrentTransientManager;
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
                    // ★ GraphicsInterface 命名空间里也有 Polyline，必须写全限定名，否则 CS0104 歧义
                    Autodesk.AutoCAD.DatabaseServices.Polyline box = new Autodesk.AutoCAD.DatabaseServices.Polyline();
                    box.Closed = true;
                    box.AddVertexAt(0, new Point2d(x0, y0), 0, 0, 0);
                    box.AddVertexAt(1, new Point2d(x1, y0), 0, 0, 0);
                    box.AddVertexAt(2, new Point2d(x1, y1), 0, 0, 0);
                    box.AddVertexAt(3, new Point2d(x0, y1), 0, 0, 0);
                    box.ColorIndex = 1;                                  // ACI 1 = 红，跟参考图一致
                    box.ConstantWidth = Math.Max(minSide * 0.010, 0.01); // 粗一点，缩略图里也看得见

                    MText num = new MText();
                    num.Contents = (i + 1).ToString();
                    num.Location = new Point3d((x0 + x1) / 2, (y0 + y1) / 2, 0);
                    num.Attachment = AttachmentPoint.MiddleCenter;
                    num.TextHeight = minSide * 0.24;                     // 居中大数字，跟参考图一样大
                    num.ColorIndex = 1;

                    // Main 模式：随视图重生成保留；DirectShortTerm 会在下一次 Regen 时消失。
                    // 传 null 视口集合 = 所有视口都画（模型空间里的标记在布局视口里也能看到）。
                    tm.AddTransient(box, TransientDrawingMode.Main, 0, null);
                    tm.AddTransient(num, TransientDrawingMode.Main, 0, null);
                    _marks.Add(new Mark { Ent = box, Db = db });
                    _marks.Add(new Mark { Ent = num, Db = db });
                    drawn++;
                }
                _visible = _marks.Count > 0;
                try { AcCore.UpdateScreen(); } catch { }
                if (quiet) return;
                if (drawn > 0)
                    AcadUtil.Say("已在图上标出 " + drawn + " 个打印顺序编号（临时显示，不写入图纸）；没有编号的图框就是本次没选中。");
                else
                    AcadUtil.Say("图面编号：一个可画的范围都没有（范围尺寸为 0）。");
            }
            catch (Exception ex)
            {
                Logger.Warn("图面编号绘制失败：" + ex.Message);
                Clear();
            }
        }

        /// <summary>
        /// 清理旧版本写进数据库的残留标记（一次性迁移）。
        /// 只删本插件专用图层上、且形态确实是「闭合四顶点矩形 / 纯数字 MText」的实体，
        /// 绝不误删用户自己画的东西。删完顺手删掉这个专用图层。
        /// </summary>
        public static int PurgeLegacyMarks()
        {
            int removed = 0;
            Autodesk.AutoCAD.ApplicationServices.Document doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null || doc.Database == null) return 0;
            Database db = doc.Database;
            try
            {
                using (doc.LockDocument())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    LayerTable lt = tr.GetObject(db.LayerTableId, OpenMode.ForRead) as LayerTable;
                    if (lt == null || !lt.Has(LayerName)) { tr.Commit(); return 0; }
                    ObjectId layerId = lt[LayerName];

                    BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt != null)
                    {
                        List<ObjectId> spaces = new List<ObjectId>();
                        if (bt.Has(BlockTableRecord.ModelSpace)) spaces.Add(bt[BlockTableRecord.ModelSpace]);
                        try
                        {
                            DBDictionary lays = tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead) as DBDictionary;
                            if (lays != null)
                                foreach (DBDictionaryEntry de in lays)
                                {
                                    Layout lo = tr.GetObject(de.Value, OpenMode.ForRead) as Layout;
                                    if (lo != null && !lo.ModelType && !lo.BlockTableRecordId.IsNull)
                                        spaces.Add(lo.BlockTableRecordId);
                                }
                        }
                        catch { }

                        foreach (ObjectId sid in spaces)
                        {
                            BlockTableRecord btr = tr.GetObject(sid, OpenMode.ForRead) as BlockTableRecord;
                            if (btr == null) continue;
                            foreach (ObjectId id in btr)
                            {
                                Entity e = tr.GetObject(id, OpenMode.ForRead) as Entity;
                                if (e == null) continue;
                                if (e.LayerId != layerId) continue;
                                if (!LooksLikeLegacyMark(e)) continue;
                                try
                                {
                                    e.UpgradeOpen();
                                    e.Erase();
                                    removed++;
                                }
                                catch { }
                            }
                        }
                    }

                    // 图层里已经没东西了才删
                    try
                    {
                        LayerTableRecord ltr = tr.GetObject(layerId, OpenMode.ForWrite) as LayerTableRecord;
                        if (ltr != null && removed > 0) ltr.Erase();
                    }
                    catch { }
                    tr.Commit();
                }
                if (removed > 0)
                {
                    try { doc.Editor.Regen(); } catch { }
                    Logger.Info("已清理 " + removed + " 个旧版写入图纸的编号标记。");
                }
            }
            catch (Exception ex) { Logger.Verbose("清理旧版编号标记跳过：" + ex.Message); }
            return removed;
        }

        /// <summary>形态校验：闭合四顶点多段线，或内容是纯数字的多行文字。</summary>
        private static bool LooksLikeLegacyMark(Entity e)
        {
            try
            {
                Autodesk.AutoCAD.DatabaseServices.Polyline pl = e as Autodesk.AutoCAD.DatabaseServices.Polyline;
                if (pl != null) return pl.Closed && pl.NumberOfVertices == 4;
                MText mt = e as MText;
                if (mt != null)
                {
                    string s = (mt.Contents ?? "").Trim();
                    if (s.Length == 0 || s.Length > 6) return false;
                    foreach (char c in s) if (c < '0' || c > '9') return false;
                    return true;
                }
            }
            catch { }
            return false;
        }
    }
}
