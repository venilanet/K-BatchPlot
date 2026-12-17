using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    /// <summary>
    /// 图纸目录：CSV（Excel 直接打开）+ 图面目录（普通直线 Line + 普通单行文字 DBText，逐格绘制）。
    /// 两种输出完全跟随清单顺序与目录列配置（CatalogSettings），同一份 CellValue 口径，内容一致。
    /// ★ 图面目录明确禁止使用 AutoCAD Table 对象（点选任一边是 Line，文字可直接双击编辑）。
    /// </summary>
    public static class Catalog
    {
        /// <summary>旧版默认 6 列表头（兼容旧数据/旧调用；实际导出列以 cfg.Catalog.Columns 为准）。</summary>
        public static readonly string[] Headers = { "序号", "图号", "图名", "版次", "图框大小", "PDF 文件名" };

        /// <summary>图框大小 = 纸张代号（A0/A1/A2/A3/A4…），命名模板里「图框大小」同源。</summary>
        private static string PaperCode(SheetItem s)
        {
            return (s != null && s.Config != null && s.Config.Paper != null)
                ? (s.Config.Paper.Preset ?? "") : "";
        }

        /// <summary>旧版默认 6 列行（兼容旧调用；新代码用 CatalogLayout.CellValue 跟随列配置）。</summary>
        public static string[] Row(SheetItem s)
        {
            return new[] {
                s.Index.ToString(),
                s.DrawNo ?? "",
                s.Title ?? "",
                s.Rev ?? "",
                PaperCode(s),
                string.IsNullOrEmpty(s.PdfPath) ? (s.FileStem ?? "") + ".pdf" : Path.GetFileName(s.PdfPath)
            };
        }

        /// <summary>取一份已 Normalize 的目录配置副本；配置缺失/损坏时回退默认并记日志，不静默丢列。</summary>
        private static CatalogSettings ResolveSettings(GlobalConfig cfg)
        {
            CatalogSettings st = (cfg != null && cfg.Catalog != null)
                ? cfg.Catalog.Clone()
                : CatalogSettings.CreateDefault();
            string warn;
            if (st.Normalize(out warn) && warn.Length > 0)
                Logger.Warn(warn);
            return st;
        }

        // ---------------------------------------------------------------- CSV
        /// <summary>按当前全局目录配置导出 CSV（UTF-8 with BOM：Excel 双击打开中文不乱码）。</summary>
        public static bool WriteCsv(List<SheetItem> sheets, string path)
        {
            return WriteCsv(sheets, path, GlobalConfig.Current);
        }

        /// <summary>按指定配置的目录列导出 CSV：表头与每行单元格 = 图上目录同一口径（列顺序/标题/内容一致）。</summary>
        public static bool WriteCsv(List<SheetItem> sheets, string path, GlobalConfig cfg)
        {
            try
            {
                if (sheets == null) sheets = new List<SheetItem>();
                CatalogSettings st = ResolveSettings(cfg);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                using (StreamWriter w = new StreamWriter(path, false, new UTF8Encoding(true)))
                {
                    w.WriteLine(string.Join(",", st.Columns.Select(c => CsvCell(CatalogSettings.ColumnHeader(c))).ToArray()));
                    foreach (SheetItem s in sheets)
                    {
                        string[] cells = st.Columns.Select(c => CatalogLayout.CellValue(s, c, cfg)).ToArray();
                        w.WriteLine(string.Join(",", cells.Select(CsvCell).ToArray()));
                    }
                }
                Logger.Info("图纸目录 CSV：" + path + "（" + sheets.Count + " 行，" + st.Columns.Count + " 列）");
                return true;
            }
            catch (Exception ex) { Logger.Error("目录 CSV 写入失败", ex); return false; }
        }

        private static string CsvCell(string s)
        {
            s = s ?? "";
            if (s.Contains(",") || s.Contains("\"") || s.Contains("\n") || s.Contains("\r"))
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        /// <summary>辅助功能里的「完整明细」：除标准 5 列外，带上块名/纸张/比例/识别来源/状态，方便排查。</summary>
        public static bool WriteDetailCsv(List<SheetItem> sheets, string path)
        {
            try
            {
                string[] h = { "序号", "图号", "图名", "版次", "PDF 文件名", "图框块名", "纸张",
                               "图框实宽mm", "图框实高mm", "比例分母", "信息来源", "布局", "状态" };
                using (StreamWriter w = new StreamWriter(path, false, new UTF8Encoding(true)))
                {
                    w.WriteLine(string.Join(",", h.Select(CsvCell).ToArray()));
                    foreach (SheetItem s in sheets)
                    {
                        double den = 0;
                        try
                        {
                            SheetPrintSize sz = PrintSizing.Resolve(s, GlobalConfig.Current);
                            if (sz.Valid) den = sz.BaseDen;
                        }
                        catch { }
                        if (den <= 0 && s.Config != null && s.Config.Paper != null && s.Config.Paper.WidthMm > 0)
                            den = PaperMatcher.ComputeScaleDenominator(s.WidthMm, s.HeightMm, s.Config, s.Rotated);
                        string[] r = {
                            s.Index.ToString(), s.DrawNo ?? "", s.Title ?? "", s.Rev ?? "",
                            string.IsNullOrEmpty(s.PdfPath) ? (s.FileStem ?? "") + ".pdf" : Path.GetFileName(s.PdfPath),
                            s.BlockName ?? "", s.Config == null || s.Config.Paper == null ? "" : s.Config.Paper.ToString(),
                            s.WidthMm.ToString("0.##"), s.HeightMm.ToString("0.##"),
                            den <= 0 ? "" : "1:" + den.ToString("0.####"),
                            s.MetaSource ?? "", s.LayoutName ?? "",
                            s.Plotted ? "成功" : ("失败" + (string.IsNullOrEmpty(s.Error) ? "" : "：" + s.Error))
                        };
                        w.WriteLine(string.Join(",", r.Select(CsvCell).ToArray()));
                    }
                }
                return true;
            }
            catch (Exception ex) { Logger.Error("明细 CSV 写入失败", ex); return false; }
        }

        // ---------------------------------------------------------------- 图面目录（直线 + 文字，非 Table）
        /// <summary>
        /// 在当前空间（模型空间或当前布局）按目录配置逐格绘制目录：
        /// 表头 + 每张图纸一行；每格一个普通 DBText（单行文字），边框线用普通 Line 逐条绘制
        /// （BorderLines=false 时只写文字不画线）。insertPoint = 整张表左上角。
        /// ★ 整个绘制在 DocumentLock + 单个事务里完成：任一步失败/异常都不 Commit（整体回滚，不留残留）。
        /// </summary>
        public static bool DrawCatalog(List<SheetItem> sheets, Point3d insertPoint, GlobalConfig cfg, out string error)
        {
            error = "";
            Document doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { error = "没有打开的图纸"; return false; }
            if (sheets == null) sheets = new List<SheetItem>();
            Database db = doc.Database;
            CatalogSettings st = ResolveSettings(cfg);

            bool inPaperSpace = IsCurrentSpacePaper(db);
            double mag = CatalogLayout.EffectiveScale(sheets, inPaperSpace);
            double textH = CatalogLayout.EffectiveTextHeight(st, cfg, mag);
            double rowH = CatalogLayout.EffectiveRowHeight(st, cfg, mag);
            if (textH <= 0) textH = 1;
            if (rowH <= 0) rowH = textH * 1.8;
            double padX = Math.Max(textH * 0.4, 0.5);
            string layer = string.IsNullOrWhiteSpace(st.Layer) ? "0" : st.Layer.Trim();
            string styleName = (st.TextStyle ?? "").Trim();
            int aci = st.ColorIndex;
            int cols = st.Columns.Count;
            int dataRows = sheets.Count;
            int rows = dataRows + 1;   // 含表头

            try
            {
                using (doc.LockDocument())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    BlockTableRecord space = tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite) as BlockTableRecord;
                    if (space == null) { error = "当前空间不可用"; return false; }

                    ObjectId styleId = EnsureTextStyle(db, tr, styleName);
                    if (layer != "0") EnsureLayer(db, tr, layer);

                    double[] widths = CatalogLayout.ColumnWidths(st, mag);
                    double totalW = 0;
                    for (int c = 0; c < cols; c++) totalW += widths[c];
                    double x0 = insertPoint.X;
                    double yTop = insertPoint.Y;

                    int textCount = 0, lineCount = 0;
                    for (int r = 0; r < rows; r++)
                    {
                        double yRowTop = yTop - r * rowH;
                        double yRowBottom = yRowTop - rowH;
                        double x = x0;
                        for (int c = 0; c < cols; c++)
                        {
                            string val = r == 0
                                ? CatalogSettings.ColumnHeader(st.Columns[c])
                                : CatalogLayout.CellValue(sheets[r - 1], st.Columns[c], cfg);
                            if (!string.IsNullOrEmpty(val))
                            {
                                DBText txt = new DBText();
                                try { txt.SetDatabaseDefaults(db); } catch { }
                                if (!styleId.IsNull)
                                {
                                    try { txt.TextStyleId = styleId; } catch { }
                                }
                                txt.TextString = val;
                                txt.Height = textH;
                                txt.Position = new Point3d(x + padX, yRowBottom + Math.Max(0, (rowH - textH) * 0.5), 0);
                                try { txt.Layer = layer; } catch { }
                                ApplyAci(txt, aci);
                                space.AppendEntity(txt);
                                tr.AddNewlyCreatedDBObject(txt, true);
                                textCount++;
                            }
                            x += widths[c];
                        }
                    }

                    if (st.BorderLines)
                    {
                        for (int r = 0; r <= rows; r++)
                        {
                            double y = yTop - r * rowH;
                            AddLine(tr, space, new Point3d(x0, y, 0), new Point3d(x0 + totalW, y, 0), layer, aci);
                            lineCount++;
                        }
                        double x = x0;
                        for (int c = 0; c <= cols; c++)
                        {
                            AddLine(tr, space, new Point3d(x, yTop, 0), new Point3d(x, yTop - rows * rowH, 0), layer, aci);
                            lineCount++;
                            if (c < cols) x += widths[c];
                        }
                    }

                    tr.Commit();
                    Logger.Info("图面目录已生成（直线 " + lineCount + " 条 + 单行文字 " + textCount + " 个，非 Table）："
                        + rows + " 行 × " + cols + " 列；左上角 (" + insertPoint.X.ToString("0.###", CultureInfo.InvariantCulture)
                        + "," + insertPoint.Y.ToString("0.###", CultureInfo.InvariantCulture) + ")；字高 " + textH.ToString("0.###", CultureInfo.InvariantCulture)
                        + "，行高 " + rowH.ToString("0.###", CultureInfo.InvariantCulture)
                        + "，字型 " + ((st.TextStyle ?? "").Trim().Length == 0 ? "(默认)" : st.TextStyle.Trim())
                        + "，图层 " + layer + "，颜色 " + aci + "，边框 " + (st.BorderLines ? "开" : "关")
                        + (inPaperSpace ? "，当前空间=布局" : "，当前空间=模型"));
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Error("生成图面目录失败（事务未提交，已整体回滚不留残留）", ex);
                return false;
            }
        }

        /// <summary>当前空间是否是布局（图纸空间）：用块表里的 Model_Space 对比 CurrentSpaceId（AutoCAD 2014 可用）。</summary>
        public static bool IsCurrentSpacePaper(Database db)
        {
            if (db == null) return false;
            try
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt == null || !bt.Has(BlockTableRecord.ModelSpace)) return false;
                    ObjectId msId = bt[BlockTableRecord.ModelSpace];
                    return !db.CurrentSpaceId.Equals(msId);
                }
            }
            catch { return false; }
        }

        private static void AddLine(Transaction tr, BlockTableRecord space, Point3d a, Point3d b, string layer, int aci)
        {
            Line ln = new Line(a, b);
            try { ln.Layer = layer; } catch { }
            ApplyAci(ln, aci);
            space.AppendEntity(ln);
            tr.AddNewlyCreatedDBObject(ln, true);
        }

        /// <summary>文字与边框线颜色：0=随块，1~255=索引色，256=随层（默认）。</summary>
        private static void ApplyAci(Entity ent, int aci)
        {
            try
            {
                if (aci == 0)
                    ent.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByBlock, 0);
                else if (aci > 0 && aci < 256)
                    ent.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, (short)aci);
                else
                    ent.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByLayer, 256);
            }
            catch (Exception ex) { Logger.Verbose("目录颜色设置跳过：" + ex.Message); }
        }

        /// <summary>拾取的字型在当前图里存在就用它；不存在则退回 Standard/第一个文字样式，不自动造缺字体的样式。</summary>
        private static ObjectId EnsureTextStyle(Database db, Transaction tr, string name)
        {
            try
            {
                TextStyleTable st = tr.GetObject(db.TextStyleTableId, OpenMode.ForRead) as TextStyleTable;
                if (st == null) return ObjectId.Null;
                if (!string.IsNullOrEmpty(name))
                {
                    if (st.Has(name)) return st[name];
                    Logger.Warn("目录字型「" + name + "」在当前图纸不存在，改用 Standard/默认文字样式");
                }
                if (st.Has("Standard")) return st["Standard"];
                foreach (ObjectId id in st) return id;
            }
            catch (Exception ex) { Logger.Verbose("读取文字样式失败：" + ex.Message); }
            return ObjectId.Null;
        }

        /// <summary>图层不存在就建一个（ACI 7），保证拾取图层后目录文字/线条能落在同一层。</summary>
        private static void EnsureLayer(Database db, Transaction tr, string name)
        {
            try
            {
                LayerTable lt = tr.GetObject(db.LayerTableId, OpenMode.ForRead) as LayerTable;
                if (lt == null || lt.Has(name)) return;
                lt.UpgradeOpen();
                LayerTableRecord ltr = new LayerTableRecord();
                ltr.Name = name;
                try
                {
                    ltr.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(
                        Autodesk.AutoCAD.Colors.ColorMethod.ByAci, 7);
                }
                catch { }
                lt.Add(ltr);
                tr.AddNewlyCreatedDBObject(ltr, true);
            }
            catch (Exception ex) { Logger.Verbose("创建目录图层跳过：" + ex.Message); }
        }
    }
}
