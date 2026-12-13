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

        /// <summary>
        /// 序号专用文字样式名（第十四轮）。图纸里只加这一个样式，不动任何图形实体。
        /// </summary>
        public const string NumberStyleName = "K_BatchPlot_Number";

        private static ObjectId _numStyleId = ObjectId.Null;
        private static Database _numStyleDb;
        private static bool _numStyleArial;
        private static bool _numStyleWarned;
        private static bool _numDiagLogged;
        private static bool _numColorLogged;
        private static double _ratioSimHei = -1.0;
        private static double _ratioArial = -1.0;

        private sealed class Mark
        {
            public Entity Ent;
            public Database Db;
        }

        private static readonly List<Mark> _marks = new List<Mark>();
        private static readonly List<Extents2d> _rects = new List<Extents2d>();
        private static bool _visible;

        public static bool Visible { get { return _visible && _marks.Count > 0; } }

        /// <summary>
        /// 视口集合：AddTransient / EraseTransient 的第 4 个参数。
        /// ★ 2026-12-12 真机事故：这里原来传 null，AutoCAD 2014 内部解引用直接
        ///   NullReferenceException（日志：「图面编号绘制失败：未将对象引用设置到对象的实例」），
        ///   表现就是「CAD 里既没有红框也没有序号」。必须传空集合 = 所有视口。
        /// </summary>
        private static IntegerCollection AllViewports() { return new IntegerCollection(); }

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
            if (!Visible) return;
            List<Extents2d> rects = new List<Extents2d>();
            if (sheets != null)
                foreach (SheetItem s in sheets)
                    if (s != null) rects.Add(s.WindowWcs);
            // ★ 第十三轮（检查报告 P2-5）：顺序和张数都没变就不重画。
            //   旧实现 RefreshGrid 末尾无条件重画——改一个图号、点一下筛选，也是 1000 个
            //   Transient 全部擦掉再建一遍（100 张 × 10 个实体），肉眼可见地卡。
            if (SameAsDrawn(rects)) return;
            ShowRects(rects, true);
        }

        public static void RefreshManualIfVisible(IList<ManualPickItem> items)
        {
            if (!Visible) return;
            List<Extents2d> rects = new List<Extents2d>();
            if (items != null)
                foreach (ManualPickItem it in items)
                    if (it != null) rects.Add(it.WindowWcs);
            if (SameAsDrawn(rects)) return;
            ShowRects(rects, true);
        }

        /// <summary>当前画在图上的一组矩形，与传入的是否完全一致（含顺序，容差 1e-6）。</summary>
        private static bool SameAsDrawn(IList<Extents2d> rects)
        {
            if (rects == null) return false;
            if (rects.Count != _rects.Count) return false;
            for (int i = 0; i < rects.Count; i++)
            {
                Extents2d a = rects[i], b = _rects[i];
                if (a == null || b == null) return false;
                if (Math.Abs(a.MinPoint.X - b.MinPoint.X) > 1e-6) return false;
                if (Math.Abs(a.MinPoint.Y - b.MinPoint.Y) > 1e-6) return false;
                if (Math.Abs(a.MaxPoint.X - b.MaxPoint.X) > 1e-6) return false;
                if (Math.Abs(a.MaxPoint.Y - b.MaxPoint.Y) > 1e-6) return false;
            }
            return true;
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
                        if (tm != null) { try { tm.EraseTransient(m.Ent, AllViewports()); } catch { } }
                        try { m.Ent.Dispose(); } catch { }
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("清除图面编号跳过：" + ex.Message); }
            finally
            {
                _marks.Clear();
                _rects.Clear();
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

            TransientManager tm = TransientManager.CurrentTransientManager;
            if (tm == null)
            {
                // 某些上下文（无活动视口 / 后台文档）拿不到 TransientManager。
                // 这时不装作画成功——写日志，由上层用「命令行列出序号 + 高亮实体」兜底。
                Logger.Warn("图面编号：TransientManager 不可用，本次只列序号、不画红框");
                return;
            }

            int drawn = 0;
            for (int i = 0; i < rects.Count; i++)
                if (DrawOne(tm, rects[i], i, db)) drawn++;

            _rects.Clear();
            _rects.AddRange(rects);
            _visible = _marks.Count > 0;
            try { AcCore.UpdateScreen(); } catch { }
            if (quiet) return;
            if (drawn > 0)
                AcadUtil.Say("已在图上标出 " + drawn + " 个打印顺序编号（临时显示，不写入图纸）；没有编号的图框就是本次没选中。");
            else
                AcadUtil.Say("图面编号：一个可画的范围都没有（范围尺寸为 0）。");
        }

        /// <summary>
        /// 框选过程中的增量显示：只把「新加的那一个」画上去，不清空、不重画已有的。
        /// ★ 真机反馈「框选之后有点卡」：旧实现每框一个角点就 Clear + 全量重画 + 全屏 UpdateScreen，
        ///   框 N 个就是 N² 次图元创建，必然越来越卡。现在正常追加只画 1 个。
        ///   撤销 / 数量变少时（序号要重排）才退回全量重画。
        /// ★ 2026-12-13 检查报告 P3「死代码」：目前没有调用方（选择阶段改为一律不画编号，
        ///   扫描完才画一次）。保留是因为它实现了正确的增量语义，将来若恢复逐框预览可直接用；
        ///   不在正式路径上，不影响出图。
        /// </summary>
        public static void SyncRects(IList<Extents2d> rects, bool quiet = true)
        {
            if (rects == null || rects.Count == 0) { if (_marks.Count > 0) Clear(); return; }
            // 只在「纯追加」时走增量；其它情况（撤销、整体替换）全量重画，保证序号正确。
            if (_visible && _marks.Count > 0 && rects.Count == _rects.Count + 1)
            {
                Autodesk.AutoCAD.ApplicationServices.Document doc = AcCore.DocumentManager.MdiActiveDocument;
                TransientManager tm = TransientManager.CurrentTransientManager;
                if (doc != null && doc.Database != null && tm != null)
                {
                    if (DrawOne(tm, rects[rects.Count - 1], rects.Count - 1, doc.Database))
                    {
                        _rects.Add(rects[rects.Count - 1]);
                        _visible = true;
                        try { AcCore.UpdateScreen(); } catch { }
                        if (!quiet) AcadUtil.Say("已选 " + _rects.Count + " 个范围（继续框，回车结束）。");
                        return;
                    }
                }
            }
            ShowRects(rects, quiet);
        }

        /// <summary>
        /// 序号文字的宽度比：单字前进宽 ÷ 大写字高（= AutoCAD 的 Height 口径）。
        /// ★ 第十四轮：以前拍 0.556「Arial 数字约占 0.556 字高」，那是把 Height 当 em 用了。
        ///   AutoCAD 的 Height 是字面高（cap 高），实际单字宽约 0.78 倍 Height，
        ///   所以旧算法把宽度算小了近三成，居中必然往右下偏。现在实测。
        /// </summary>
        private static double NumberWidthRatio(bool arial)
        {
            if (arial) { if (_ratioArial > 0) return _ratioArial; }
            else { if (_ratioSimHei > 0) return _ratioSimHei; }

            double r = arial ? 0.777 : 0.620;   // 实测失败时的理论兜底（advance / cap）
            try
            {
                string face = arial ? "Arial" : "SimHei";
                using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(4, 4))
                using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
                using (System.Drawing.Font f = new System.Drawing.Font(face, 200f,
                           System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel))
                {
                    double adv = 0.0, cap = 0.0;

                    // ① 前进宽：测 "00" 再除以 2，抵掉首尾 bearing 的影响。
                    //   GenericTypographic 是共享静态实例，必须先复制再用，否则改了全局测量格式。
                    using (System.Drawing.StringFormat sf =
                               new System.Drawing.StringFormat(System.Drawing.StringFormat.GenericTypographic))
                    {
                        sf.FormatFlags |= System.Drawing.StringFormatFlags.MeasureTrailingSpaces;
                        adv = g.MeasureString("00", f, System.Drawing.PointF.Empty, sf).Width / 2.0;
                    }

                    // ② 字面高：取 "0" 的轮廓墨迹高度（纯测量，不画任何东西）
                    using (System.Drawing.Drawing2D.GraphicsPath gp = new System.Drawing.Drawing2D.GraphicsPath())
                    {
                        gp.AddString("0", f.FontFamily, (int)f.Style, 200f,
                            System.Drawing.PointF.Empty, System.Drawing.StringFormat.GenericTypographic);
                        cap = gp.GetBounds().Height;
                    }

                    if (adv > 1.0 && cap > 1.0) r = adv / cap;
                }
            }
            catch (Exception ex)
            {
                Logger.Verbose("字体宽度实测失败，按理论值 " + r.ToString("0.###") + " 居中：" + ex.Message);
            }

            if (arial) _ratioArial = r; else _ratioSimHei = r;
            return r;
        }

        /// <summary>
        /// 取（首次则建）序号专用文字样式：真 TrueType 黑体，可变字高，宽度因子 1。
        /// 找不到 simhei.ttf 就退 arial.ttf 并加宽一点。返回 ObjectId.Null = 没建成，调用方退回当前样式。
        /// ★ 代价说清楚：会在图纸的文字样式表里**新增一个** K_BatchPlot_Number（仅样式定义，
        ///   不 AppendEntity 任何图元），同名样式已存在则直接复用，不重复建。
        /// </summary>
        /// <param name="arial">out：实际用的是不是 Arial 兜底（决定字宽比）。</param>
        private static ObjectId EnsureNumberStyle(Database db, out bool arial)
        {
            arial = _numStyleArial;
            if (db == null) return ObjectId.Null;
            if (object.ReferenceEquals(_numStyleDb, db) && !_numStyleId.IsNull) return _numStyleId;

            Autodesk.AutoCAD.ApplicationServices.Document doc = AcCore.DocumentManager.MdiActiveDocument;
            arial = false;
            try
            {
                string fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
                if (string.IsNullOrEmpty(fonts) || !System.IO.Directory.Exists(fonts))
                    fonts = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
                if (!System.IO.File.Exists(System.IO.Path.Combine(fonts, "simhei.ttf"))) arial = true;
            }
            catch { arial = true; }

            try
            {
                // 建样式要改数据库：非模态回调里没有命令上下文，必须自己加文档锁。
                Autodesk.AutoCAD.ApplicationServices.DocumentLock dl =
                    doc == null ? null : doc.LockDocument();
                using (dl)
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    TextStyleTable st = tr.GetObject(db.TextStyleTableId, OpenMode.ForWrite) as TextStyleTable;
                    if (st == null) return ObjectId.Null;

                    if (st.Has(NumberStyleName))
                    {
                        // 已有同名样式：直接复用（用户自己建过就尊重他的）
                        _numStyleId = st[NumberStyleName];
                        _numStyleDb = db;
                        _numStyleArial = arial;
                        tr.Commit();
                        return _numStyleId;
                    }

                    TextStyleTableRecord rec = new TextStyleTableRecord();
                    rec.Name = NumberStyleName;
                    rec.FileName = arial ? "arial.ttf" : "simhei.ttf";   // TrueType，不是 SHX
                    rec.BigFontFileName = "";
                    rec.TextSize = 0.0;                                   // 0 = 可变字高，必须
                    rec.XScale = arial ? 1.15 : 1.0;                      // 退 Arial 时加宽，接近黑体实心感

                    ObjectId id = st.Add(rec);
                    tr.AddNewlyCreatedDBObject(rec, true);
                    tr.Commit();

                    _numStyleId = id;
                    _numStyleDb = db;
                    _numStyleArial = arial;
                    Logger.Info("已新建序号文字样式 " + NumberStyleName + "（" + rec.FileName + "），仅样式定义，不改图形实体。");
                    return id;
                }
            }
            catch (Exception ex)
            {
                if (!_numStyleWarned)
                {
                    _numStyleWarned = true;
                    Logger.Warn("序号专用文字样式建不出来（退回图纸当前字体，笔画可能偏细）：" + ex.ToString());
                }
                return ObjectId.Null;
            }
        }

        /// <summary>画一个范围（红框 + 居中序号）。单点失败只影响这一个，不中断整批。</summary>
        private static bool DrawOne(TransientManager tm, Extents2d r, int index, Database db)
        {
            try
            {
                double x0 = Math.Min(r.MinPoint.X, r.MaxPoint.X);
                double x1 = Math.Max(r.MinPoint.X, r.MaxPoint.X);
                double y0 = Math.Min(r.MinPoint.Y, r.MaxPoint.Y);
                double y1 = Math.Max(r.MinPoint.Y, r.MaxPoint.Y);
                double w = x1 - x0, h = y1 - y0;
                if (w <= 1e-9 || h <= 1e-9) return false;

                double minSide = Math.Min(w, h);
                // ★ GraphicsInterface 命名空间里也有 Polyline，必须写全限定名，否则 CS0104 歧义
                Autodesk.AutoCAD.DatabaseServices.Polyline box = new Autodesk.AutoCAD.DatabaseServices.Polyline();
                box.Closed = true;
                box.AddVertexAt(0, new Point2d(x0, y0), 0, 0, 0);
                box.AddVertexAt(1, new Point2d(x1, y0), 0, 0, 0);
                box.AddVertexAt(2, new Point2d(x1, y1), 0, 0, 0);
                box.AddVertexAt(3, new Point2d(x0, y1), 0, 0, 0);
                box.ColorIndex = 1;                                  // ACI 1 = 红，跟参考图一致
                // ★ 第七轮：用户要「红色框加大」。只加粗线宽，不外扩范围（外框绝不外扩的硬约束不变）。
                //   1% → 2.5%：缩略图里也能看清是红框，同时不会盖住图签文字。
                box.ConstantWidth = Math.Max(minSide * 0.025, 0.02);

                // ★★ 红框先画、先登记：第七轮真机事故的硬教训。
                //   上一版把 DBText 构造放在 AddTransient(box) 之前，DBText 抛异常时
                //   整个 DrawOne 提前退出，连红框都没了（用户看到「红框序号全消失」）。
                //   红框是主标记，必须先落地；数字只做局部降级，绝不拖累红框。
                // Main 模式：随视图重生成保留；DirectShortTerm 会在下一次 Regen 时消失。
                // 空 IntegerCollection = 所有视口都画（传 null 会 NRE，见 AllViewports 注释）。
                tm.AddTransient(box, TransientDrawingMode.Main, 0, AllViewports());
                _marks.Add(new Mark { Ent = box, Db = db });

                Point3d center = new Point3d((x0 + x1) * 0.5, (y0 + y1) * 0.5, 0);
                string label = (index + 1).ToString();
                double numH = minSide * 0.90;                          // 真机确认大小合适，不动

                // ★★ 第十六轮（真机：黑体生效了、大小居中都对，但数字仍是随层白色）：
                //   文字类实体（DBText / MText）在 Transient 渲染阶段会把实体颜色重置成「随层」。
                //   日志已坐实：ColorIndex=1、Color.FromRgb(255,0,0) 回读都是红的，屏幕上照样白字。
                //   而红框 Polyline 从第一版起一直是红的 —— 几何图元走的是另一条绘制路径，颜色不做二次解析。
                //   结论：序号也走几何路径。把黑体字形取成矢量轮廓、扫描线切成实心梯形，用 Solid 画：
                //     · 颜色与红框同一条 ACI 红路径，一定会红；
                //     · 笔画是真实心黑体，不是第 12 轮那种九份错开叠出来的（不会有重影 / 发毛）；
                //     · 不用新建文字样式，图纸里连样式定义都不会多出来。
                //   矢量取不到（缺字体等）才退回旧的 DBText 路径，绝不允许「没有序号」。
                bool drawn = false;
                try
                {
                    drawn = DrawVectorNumber(tm, label, center, numH, w, db, index);
                }
                catch (Exception exVec)
                {
                    Logger.Warn("第" + (index + 1) + "个编号矢量绘制失败（退回文字绘制）：" + exVec.ToString());
                }
                if (!drawn)
                {
                    try
                    {
                        DrawTextNumber(tm, label, center, numH, w, db, index);
                    }
                    catch (Exception exNum)
                    {
                        // 数字画不出来也要让用户看到红框，并在命令行/日志说明，不再静默全丢。
                        Logger.Warn("第" + (index + 1) + "个编号文字绘制失败（红框已保留）：" + exNum.ToString());
                        try { AcadUtil.Say("第" + (index + 1) + "张的数字没画出来，红框仍在；详情见日志。"); }
                        catch { }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                // 带堆栈写日志：真机上「红框不出来」只有这一行线索，不能只记 Message。
                Logger.Warn("图面编号单个绘制失败（第" + (index + 1) + "个）：" + ex.ToString());
                return false;
            }
        }

        /// <summary>
        /// 序号首选路径（第十六轮）：矢量实心数字。
        /// 与红框同一条几何绘制路径 —— ACI 1 直接生效，不会像文字那样被重置成随层。
        /// 返回 false 表示这条路没画出任何东西，调用方应退回文字绘制。
        /// </summary>
        private static bool DrawVectorNumber(TransientManager tm, string label, Point3d center,
                                             double numH, double frameW, Database db, int index)
        {
            DigitArt art;
            if (!VectorDigit.TryBuild(label, out art) || art == null) return false;

            // 字高 ≡ 墨迹高（不是 em 高），居中 ≡ 墨迹包围盒对中：两者都是精确的，不再靠字宽估算。
            double s = numH / art.Height;
            double inkW = art.Width * s;
            double inkH = art.Height * s;

            // ★ 第十二轮留下的位数自适应：3 位数（≥100 张图）按框宽收字高，永远留在框里。
            double maxW = frameW * 0.92;
            if (inkW > maxW)
            {
                double k = maxW / inkW;
                s *= k;
                inkW = maxW;
                inkH = art.Height * s;
            }

            double x = center.X - inkW * 0.5;
            double y = center.Y - inkH * 0.5;

            int ok = 0, fail = 0;
            foreach (DigitQuad q in art.Quads)
            {
                // 单块失败不影响其它块，更不影响红框（红框早在前面画完并登记了）。
                try
                {
                    // 实心梯形：四点顺序 (左下, 右下, 左上, 右上)，两种三角化约定都能铺满同一矩形。
                    Autodesk.AutoCAD.DatabaseServices.Solid sd = new Autodesk.AutoCAD.DatabaseServices.Solid(
                        new Point3d(x + q.XL0 * s, y + q.Y0 * s, 0),
                        new Point3d(x + q.XR0 * s, y + q.Y0 * s, 0),
                        new Point3d(x + q.XL1 * s, y + q.Y1 * s, 0),
                        new Point3d(x + q.XR1 * s, y + q.Y1 * s, 0));
                    sd.ColorIndex = 1;          // ACI 1 = 红，与红框同一套颜色
                    tm.AddTransient(sd, TransientDrawingMode.Main, 0, AllViewports());
                    _marks.Add(new Mark { Ent = sd, Db = db });
                    ok++;
                }
                catch (Exception exOne)
                {
                    fail++;
                    Logger.Verbose("编号实心块跳过（第" + (index + 1) + "个）：" + exOne.Message);
                }
            }

            if (ok == 0)
            {
                Logger.Warn("第" + (index + 1) + "个编号的矢量块全部失败（" + fail + " 块），退回文字绘制。");
                return false;
            }

            if (!_numDiagLogged)
            {
                _numDiagLogged = true;
                Logger.Info("序号字体：矢量实心数字（" + art.Face + " 字形轮廓，离散步长 "
                    + art.Flatness.ToString("0.#") + "，本框 " + ok + " 块实心梯形，失败 " + fail
                    + "），颜色走与红框同一条 ACI 红路径，不新建文字样式。");
            }
            return true;
        }

        /// <summary>
        /// 兜底路径：DBText 绘制序号（第十四、十五轮的做法）。
        /// 真机已确认这条路上 Transient 会把文字颜色重置成随层（白字），所以只在矢量路径失败时才用。
        /// 保留它的价值：万一机器上取不到任何 TrueType 轮廓，图上也必须有个能看见的序号。
        /// </summary>
        private static void DrawTextNumber(TransientManager tm, string label, Point3d center,
                                           double numH, double frameW, Database db, int index)
        {
            bool useArial;
            ObjectId styleId = EnsureNumberStyle(db, out useArial);
            double numW = label.Length * numH * NumberWidthRatio(useArial);

            if (!_numDiagLogged)
            {
                _numDiagLogged = true;
                Logger.Info("序号字体：文字兜底路径 " + (styleId.IsNull ? "（未挂专用样式，退回图纸当前字体）" : NumberStyleName + " / " + (useArial ? "arial.ttf" : "simhei.ttf"))
                    + "，单字宽比 " + NumberWidthRatio(useArial).ToString("0.###") + " 字高，每框 1 份 DBText。");
            }

            double maxW = frameW * 0.92;
            if (numW > maxW) { double k = maxW / numW; numH *= k; numW = maxW; }
            Point3d anchor = new Point3d(center.X - numW * 0.5, center.Y - numH * 0.5, 0);

            DBText num = new DBText();
            // 第十五轮：未入库实体先绑数据库默认值，否则 ColorIndex 会被当随层解析。顺序必须在设字高/位置之前。
            try { num.SetDatabaseDefaults(db); }
            catch (Exception exDef)
            {
                Logger.Warn("第" + (index + 1) + "个编号 SetDatabaseDefaults 失败（颜色可能变随层）：" + exDef.ToString());
            }
            num.TextString = label;
            // 先挂样式，再设字高：换 TextStyleId 会把字高刷成样式默认值。
            if (!styleId.IsNull)
            {
                try { num.TextStyleId = styleId; }
                catch (Exception exStyle)
                {
                    Logger.Warn("第" + (index + 1) + "个编号挂专用黑体失败（退回图纸当前字体）：" + exStyle.Message);
                }
            }
            num.Height = numH;
            num.Position = anchor;      // 只给左基线点，不设 Justify / 不设 AlignmentPoint

            num.ColorIndex = 1;
            string colAci = "";
            if (!_numColorLogged)
            {
                try { colAci = "ACI=" + num.ColorIndex; }
                catch (Exception eaCi) { colAci = "ACI回读异常(" + eaCi.Message + ")"; }
            }
            try
            {
                num.Color = Autodesk.AutoCAD.Colors.Color.FromRgb(255, 0, 0);
            }
            catch (Exception exCol)
            {
                Logger.Warn("第" + (index + 1) + "个编号真彩色设置失败（仍用 ACI 1）：" + exCol.Message);
            }
            if (!_numColorLogged)
            {
                // 回读一次：能区分「赋值被改回随层」和「值是对的、渲染不认」这两种情况。
                _numColorLogged = true;
                string rgb;
                try
                {
                    rgb = "method=" + num.Color.ColorMethod + "，RGB=("
                        + num.Color.Red + "," + num.Color.Green + "," + num.Color.Blue + ")";
                }
                catch (Exception ebRgb) { rgb = "RGB回读异常(" + ebRgb.Message + ")"; }
                Logger.Info("序号颜色：" + colAci + " → " + rgb + "（期望 ACI 1 / 255,0,0；若显示仍白则是渲染层问题）");
            }

            tm.AddTransient(num, TransientDrawingMode.Main, 0, AllViewports());
            _marks.Add(new Mark { Ent = num, Db = db });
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
