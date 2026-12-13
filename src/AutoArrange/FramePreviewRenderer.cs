using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot.AutoArrange
{
    /// <summary>
    /// 增量需求2：CAD 临时可视化预览（红框 + 图号文字标注），核对用，类似批打预览。
    ///
    /// 与 SheetOrderOverlay（批打的顺序编号）刻意分开：本类只服务于自动编排表格，
    /// 有自己的实体清单和开关，互不干扰。全部走 Transient Graphics，不写数据库、
    /// 不进撤销栈、不被扫描当成图框；只读 DWG 一样可用。
    ///
    /// 清理是核心：取消勾选 / 关窗 / 重扫 / 切文档 / 兜底按钮都调用 Clear()，
    /// 先 EraseTransient 再 Dispose，保证图纸零残留。
    /// </summary>
    internal static class FramePreviewRenderer
    {
        private sealed class Mark
        {
            public Entity Ent;
            public Database Db;
        }

        /// <summary>本类画过的全部临时实体（静态：异常退出后重开插件仍能通过兜底按钮清掉）。</summary>
        private static readonly List<Mark> _marks = new List<Mark>();
        private static bool _visible;

        public static bool Visible { get { return _visible && _marks.Count > 0; } }
        public static int Count { get { return _marks.Count; } }

        private static IntegerCollection AllViewports() { return new IntegerCollection(); }

        /// <summary>按数据库指纹判断是不是同一张图（不依赖不稳定的托管包装引用）。</summary>
        private static bool SameDatabase(Database a, Database b)
        {
            if (object.ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            try
            {
                System.Reflection.PropertyInfo p = typeof(Database).GetProperty("FingerprintGuid");
                if (p != null)
                {
                    object ga = p.GetValue(a, null), gb = p.GetValue(b, null);
                    if (ga != null && gb != null) return ga.Equals(gb);
                }
            }
            catch { }
            return false;
        }

        /// <summary>一行要预览的图框：图框 WCS 外框、当前图号、是否参与编号、是否表格选中。</summary>
        internal sealed class Row
        {
            public Extents2d Frame;
            public string DrawNo;
            public bool IncludeNumber = true;
            public bool Selected;
        }

        /// <summary>预览参数（线宽/字高/偏移）；从独立 JSON 读，不污染打印配置。</summary>
        internal sealed class Options
        {
            /// <summary>红框线宽（图形单位）。0 = 按图框短边 2.5% 自动。</summary>
            public double LineWidth { get; set; }
            /// <summary>图号文字高度（图形单位）。0 = 按图框短边 35% 自动（框内居中大字）。</summary>
            public double TextHeight { get; set; }
            /// <summary>保留兼容旧配置：v3.6.5 起图号改为框内居中，此偏移不再参与定位。</summary>
            public double Offset { get; set; }
        }

        private static readonly Options _options = PreviewOptionsStore.Load();
        public static Options CurrentOptions { get { return _options; } }
        public static void SaveOptions() { PreviewOptionsStore.Save(_options); }

        /// <summary>清空本类全部临时图形。任何清理入口都走这里，绝不碰数据库。</summary>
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
                        if (tm != null) { try { tm.EraseTransient(m.Ent, AllViewports()); } catch { } }
                        try { m.Ent.Dispose(); } catch { }
                    }
                }
            }
            catch { }
            finally
            {
                _marks.Clear();
                _visible = false;
                try { AcCore.UpdateScreen(); } catch { }
            }
        }

        /// <summary>
        /// 全量重画。row 少（自动编排表格通常几十张），每次 Clear+重画足够快，
        /// 换来「选中高亮 / 图号实时刷新 / 灰框去字」逻辑简单可靠。
        /// </summary>
        /// <summary>
        /// v3.6.7：db 必须是数据采集时那张图的 Database，绝不再从 MdiActiveDocument 现取。
        /// 临时图形只画在采集图里；活动文档不是采集图时直接拒绝，杜绝跨 DWG 画错图。
        /// </summary>
        public static void Render(IList<Row> rows, Database db)
        {
            Clear();
            if (rows == null || rows.Count == 0)
            {
                AutoArrangeLog.Info("CAD 预览：传入 0 行，未绘制（表格里没有可预览的图框）。");
                return;
            }
            if (db == null)
            {
                AutoArrangeLog.Warn("CAD 预览：采集图数据库不可用（图可能已关闭），未绘制；请重新扫描。");
                return;
            }
            // 活动视图必须属于采集图，否则 Transient 会画到别的 DWG 上。
            try
            {
                Autodesk.AutoCAD.ApplicationServices.Document active = AcCore.DocumentManager.MdiActiveDocument;
                if (active == null || active.Database == null || !SameDatabase(active.Database, db))
                {
                    AutoArrangeLog.Warn("CAD 预览：采集图不是当前活动文档，已阻止绘制；请先切回采集图再预览。");
                    return;
                }
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Warn("CAD 预览：活动文档核对失败，已阻止绘制（" + ex.Message + "）。");
                return;
            }

            TransientManager tm = TransientManager.CurrentTransientManager;
            if (tm == null)
            {
                // 不静默：写日志，UI 侧据此提示用户切回 CAD 视图再勾。
                AutoArrangeLog.Warn("CAD 预览：TransientManager 不可用（无视图上下文），未绘制；请先点回 CAD 绘图区再勾选预览。");
                return;
            }

            int drawn = 0, invalid = 0;
            foreach (Row r in rows)
            {
                if (r == null) continue;
                if (DrawOne(tm, r, _options, db)) drawn++;
                else invalid++;
            }
            _visible = _marks.Count > 0;
            try { AcCore.UpdateScreen(); } catch { }
            // 每次都记一行，真机可直接查日志判断画没画、画了几个。
            AutoArrangeLog.Info("CAD 预览：请求 " + rows.Count + " 行，画出 " + drawn
                + " 个红框，跳过 " + invalid + " 个（尺寸为 0）；实体清单 " + _marks.Count
                + " 项（临时图形，不写入 DWG）。");
        }

        private static bool DrawOne(TransientManager tm, Row row, Options opt, Database db)
        {
            Extents2d f = row.Frame;
            double x0 = Math.Min(f.MinPoint.X, f.MaxPoint.X);
            double x1 = Math.Max(f.MaxPoint.X, f.MaxPoint.X);
            double y0 = Math.Min(f.MinPoint.Y, f.MaxPoint.Y);
            double y1 = Math.Max(f.MaxPoint.Y, f.MaxPoint.Y);
            double w = x1 - x0, h = y1 - y0;
            if (w <= 1e-9 || h <= 1e-9) return false;

            double minSide = Math.Min(w, h);
            double lineW = opt.LineWidth > 0 ? opt.LineWidth : Math.Max(minSide * 0.025, 0.02);
            if (row.Selected) lineW *= 2.2;    // 选中行：红框加粗高亮
            // 不参与编号 → 灰框（ACI 8）；其余红色（ACI 1），与批打红框同一条稳定的 ACI 路径
            int color = row.IncludeNumber ? 1 : 8;

            Autodesk.AutoCAD.DatabaseServices.Polyline box = new Autodesk.AutoCAD.DatabaseServices.Polyline();
            box.Closed = true;
            box.AddVertexAt(0, new Point2d(x0, y0), 0, 0, 0);
            box.AddVertexAt(1, new Point2d(x1, y0), 0, 0, 0);
            box.AddVertexAt(2, new Point2d(x1, y1), 0, 0, 0);
            box.AddVertexAt(3, new Point2d(x0, y1), 0, 0, 0);
            box.ColorIndex = color;
            box.ConstantWidth = lineW;
            tm.AddTransient(box, TransientDrawingMode.Main, 0, AllViewports());
            _marks.Add(new Mark { Ent = box, Db = db });

            // 图号标注：★ v3.6.5 改为「框内居中大字」，与批打序号完全同一口径。
            //   真机反馈 v3.6.4 的右上角外挂牌「没居中、字太小」，逐个比照批打 ShowOrderMarks：
            //   · 位置 = 图框几何中心，墨迹包围盒对中（不是左上角基线，也不靠字宽估算偏移）
            //   · 字高 = 短边 90%（批打同款），再按框宽 92% 自适应收窄，绝不越框
            //   · 颜色走字形轮廓 → 实心梯形 → Solid，和红框同一条 ACI 1 几何路径，稳定红
            //   不参与编号的不显示文字；矢量取不到才退回文字兜底。
            if (!row.IncludeNumber || string.IsNullOrEmpty(row.DrawNo)) return true;
            try
            {
                double numH = opt.TextHeight > 0 ? opt.TextHeight : minSide * 0.90;
                Point3d center = new Point3d((x0 + x1) * 0.5, (y0 + y1) * 0.5, 0);
                if (!DrawVectorLabel(tm, row.DrawNo, center, numH, w, db))
                    DrawFallbackText(tm, row.DrawNo, center, numH, w, db);
            }
            catch (System.Exception ex)
            {
                // 标注只是附加信息，失败不影响红框（历史事故：文字异常拖累红框全消失）
                AutoArrangeLog.Error("图号预览失败（红框保留）", ex);
            }
            return true;
        }

        /// <summary>
        /// 图号矢量实心绘制（批打序号同款）：SimHei/Arial 字形轮廓 → 扫描线实心梯形 → Solid。
        /// 颜色走 ACI 1，与红框同一条几何路径，不受 Transient 文字颜色重置影响。
        /// </summary>
        private static bool DrawVectorLabel(TransientManager tm, string label, Point3d center,
                                            double numH, double frameW, Database db)
        {
            DigitArt art;
            if (!VectorDigit.TryBuild(label, out art) || art == null) return false;

            // 字高 ≡ 墨迹高，居中 ≡ 墨迹包围盒对中（与批打 DrawVectorNumber 逐行一致）
            double s = numH / art.Height;
            double inkW = art.Width * s;
            double inkH = art.Height * s;
            double maxW = frameW * 0.92;
            if (inkW > maxW)
            {
                double k = maxW / inkW;
                s *= k; inkW = maxW; inkH = art.Height * s;
            }
            double x = center.X - inkW * 0.5;
            double y = center.Y - inkH * 0.5;

            int ok = 0, fail = 0;
            foreach (DigitQuad q in art.Quads)
            {
                try
                {
                    Autodesk.AutoCAD.DatabaseServices.Solid sd = new Autodesk.AutoCAD.DatabaseServices.Solid(
                        new Point3d(x + q.XL0 * s, y + q.Y0 * s, 0),
                        new Point3d(x + q.XR0 * s, y + q.Y0 * s, 0),
                        new Point3d(x + q.XL1 * s, y + q.Y1 * s, 0),
                        new Point3d(x + q.XR1 * s, y + q.Y1 * s, 0));
                    sd.ColorIndex = 1;                  // 红，与红框同色
                    tm.AddTransient(sd, TransientDrawingMode.Main, 0, AllViewports());
                    _marks.Add(new Mark { Ent = sd, Db = db });
                    ok++;
                }
                catch { fail++; }
            }
            if (ok == 0) return false;
            AutoArrangeLog.Info("图号矢量预览：" + label + "（" + art.Face + " 轮廓，" + ok
                + " 块实心梯形，红色与红框同路）" + (fail > 0 ? "，失败 " + fail + " 块" : ""));
            return true;
        }

        /// <summary>矢量取不到时的兜底文字路径（可能随层变白，仅应急，正常不进这条）。</summary>
        private static void DrawFallbackText(TransientManager tm, string label, Point3d center,
                                             double numH, double frameW, Database db)
        {
            try
            {
                // 用实测墨迹近似宽度做居中；宽度因子按黑体常规 0.6 字高估，再按框宽收窄。
                double approxW = label.Length * numH * 0.6;
                double maxW = frameW * 0.92;
                if (approxW > maxW) { numH *= maxW / approxW; approxW = maxW; }
                DBText text = new DBText();
                text.TextString = label;
                text.Height = numH;
                text.Position = new Point3d(center.X - approxW * 0.5, center.Y - numH * 0.5, 0);
                text.ColorIndex = 1;
                // 只用 Position 左下基线点，不碰 Justify/AlignmentPoint（2014 默认对齐下 eNotApplicable）
                tm.AddTransient(text, TransientDrawingMode.Main, 0, AllViewports());
                _marks.Add(new Mark { Ent = text, Db = db });
                AutoArrangeLog.Info("图号矢量取不到，已用文字兜底：" + label + "（真机可能随层变白）");
            }
            catch (System.Exception ex) { AutoArrangeLog.Error("图号文字兜底也失败", ex); }
        }
    }

    /// <summary>预览参数独立持久化：%APPDATA%/MPlot/AutoArrange/preview-options.json，不碰打印配置。</summary>
    internal static class PreviewOptionsStore
    {
        private static string Path
        {
            get { return System.IO.Path.Combine(FrameLibrary.EnsureDir(), "AutoArrange", "preview-options.json"); }
        }

        public static FramePreviewRenderer.Options Load()
        {
            FramePreviewRenderer.Options o = new FramePreviewRenderer.Options();
            try
            {
                if (!System.IO.File.Exists(Path)) return o;
                string json = System.IO.File.ReadAllText(Path, new System.Text.UTF8Encoding(false));
                MiniJson.Populate(json, o);
            }
            catch (System.Exception ex) { AutoArrangeLog.Error("读预览配置失败，用默认值", ex); }
            return o;
        }

        public static void Save(FramePreviewRenderer.Options o)
        {
            try
            {
                string p = Path;
                string dir = System.IO.Path.GetDirectoryName(p);
                if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(p, MiniJson.Stringify(o), new System.Text.UTF8Encoding(false));
            }
            catch (System.Exception ex) { AutoArrangeLog.Error("存预览配置失败", ex); }
        }
    }
}
