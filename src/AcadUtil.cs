using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    /// <summary>
    /// AutoCAD 侧公共工具。所有「容易被天正自定义对象 / UCS / 动态块坑到」的地方都集中在这里兜底。
    /// </summary>
    public static class AcadUtil
    {
        private static bool _transAvailable = true;

        #region ---- 文档 ----
        public static Autodesk.AutoCAD.ApplicationServices.Document Doc
        {
            get { return AcCore.DocumentManager.MdiActiveDocument; }
        }
        public static Editor Ed { get { return Doc == null ? null : Doc.Editor; } }
        public static Database Db { get { return Doc == null ? null : Doc.Database; } }

        public static void Say(string msg)
        {
            Editor ed = Ed;
            if (ed != null) ed.WriteMessage("\n" + msg);
        }

        /// <summary>
        /// 在图上高亮一批对象（设为 AutoCAD 的选中态：虚线 + 高亮），让用户框选后能直观看到
        /// 「圈住了哪些图框」，而不是只能靠命令行文字去猜。对应 MSteel 的框选实时反馈。
        /// 不提交事务、不改数据库，纯粹是视觉标记；下次绘图/选择会自动冲掉。
        /// </summary>
        public static void HighlightObjects(IEnumerable<ObjectId> ids)
        {
            if (ids == null) return;
            Editor ed = Ed;
            if (ed == null) return;
            try
            {
                ObjectId[] arr = new List<ObjectId>(ids).ToArray();
                if (arr.Length == 0) { ClearHighlight(); return; }
                ed.SetImpliedSelection(arr);
            }
            catch (Exception ex) { Logger.Verbose("高亮选中对象跳过：" + ex.Message); }
        }

        /// <summary>清掉高亮（SetImpliedSelection 传空数组）。</summary>
        public static void ClearHighlight()
        {
            Editor ed = Ed;
            if (ed == null) return;
            try { ed.SetImpliedSelection(new ObjectId[0]); }
            catch (Exception ex) { Logger.Verbose("清除高亮跳过：" + ex.Message); }
        }

        /// <summary>把经典菜单栏显示出来。AutoCAD 2015+ 默认 MENUBAR=0，不设这一下菜单根本看不见。</summary>
        public static void EnsureMenuBarVisible()
        {
            try { AcCore.SetSystemVariable("MENUBAR", 1); }
            catch (Exception ex) { Logger.Verbose("MENUBAR 设置跳过：" + ex.Message); }
        }

        /// <summary>关闭后台打印，否则文件还没落盘就去合并，会拿到 0 字节 PDF。</summary>
        public static void DisableBackgroundPlot()
        {
            if (!GlobalConfig.Current.DisableBackgroundPlot) return;
            try { AcCore.SetSystemVariable("BACKGROUNDPLOT", 0); }
            catch (Exception ex) { Logger.Verbose("BACKGROUNDPLOT 设置跳过：" + ex.Message); }
        }

        /// <summary>
        /// 任务开始前记下 BACKGROUNDPLOT 的当前值，任务结束时由 RestoreBackgroundPlot 恢复。
        /// 以前只关不恢复，跑完一批任务会在用户会话里永久留下改动；现在成对使用。
        /// 返回 -1 表示读不到（不恢复）。
        /// </summary>
        public static int SaveBackgroundPlot()
        {
            try
            {
                object v = AcCore.GetSystemVariable("BACKGROUNDPLOT");
                if (v == null) return -1;
                return Convert.ToInt32(v);
            }
            catch (Exception ex) { Logger.Verbose("BACKGROUNDPLOT 读取跳过：" + ex.Message); return -1; }
        }

        public static void RestoreBackgroundPlot(int oldValue)
        {
            if (oldValue < 0) return;
            try { AcCore.SetSystemVariable("BACKGROUNDPLOT", oldValue); }
            catch (Exception ex) { Logger.Verbose("BACKGROUNDPLOT 恢复跳过：" + ex.Message); }
        }
        #endregion

        #region ---- UCS / WCS / DCS ----
        // Kean Walmsley 的 window plot 示例：SetPlotWindowArea 要求 DCS 坐标。
        // acedTrans 没有托管等价物，只能 P/Invoke；失败时退回 WCS（标准俯视下二者一致）。
        // ★ 2026-12-12 真机日志：「无法在 DLL acad.exe 中找到名为 acedTrans 的入口点」。
        //   AutoCAD 2013 起打印核心搬到了 accore.dll，acedTrans 只在 accore.dll 里导出；
        //   2010-2012 才在 acad.exe 里。两个都试，先 accore。
        [DllImport("accore.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "acedTrans")]
        private static extern int AcedTransCore(double[] point, IntPtr fromRb, IntPtr toRb, int disp, double[] result);

        [DllImport("acad.exe", CallingConvention = CallingConvention.Cdecl, EntryPoint = "acedTrans")]
        private static extern int AcedTransAcad(double[] point, IntPtr fromRb, IntPtr toRb, int disp, double[] result);

        private static int AcedTrans(double[] point, IntPtr fromRb, IntPtr toRb, int disp, double[] result)
        {
            try { return AcedTransCore(point, fromRb, toRb, disp, result); }
            catch (DllNotFoundException) { return AcedTransAcad(point, fromRb, toRb, disp, result); }
            catch (EntryPointNotFoundException) { return AcedTransAcad(point, fromRb, toRb, disp, result); }
            catch (BadImageFormatException) { return AcedTransAcad(point, fromRb, toRb, disp, result); }
        }

        /// <summary>WCS(0) → DCS(2)。disp=0 表示点不是位移向量。</summary>
        public static Point2d WcsToDcs(Point2d wcs)
        {
            if (!_transAvailable) return wcs;
            try
            {
                ResultBuffer from = new ResultBuffer(new TypedValue(5003, 0));
                ResultBuffer to = new ResultBuffer(new TypedValue(5003, 2));
                double[] p = { wcs.X, wcs.Y, 0.0 };
                double[] r = { 0.0, 0.0, 0.0 };
                int ok = AcedTrans(p, from.UnmanagedObject, to.UnmanagedObject, 0, r);
                from.Dispose(); to.Dispose();
                if (ok != 0) return new Point2d(r[0], r[1]);
            }
            catch (Exception ex)
            {
                _transAvailable = false;
                Logger.Warn("acedTrans 不可用，打印窗口按 WCS 处理（俯视 WCS 下结果一致）：" + ex.Message);
            }
            return wcs;
        }

        /// <summary>UCS(1) → DCS(2)：用于用户手动框选的两点。</summary>
        public static Point2d UcsToDcs(Point3d ucs)
        {
            if (!_transAvailable) return new Point2d(ucs.X, ucs.Y);
            try
            {
                ResultBuffer from = new ResultBuffer(new TypedValue(5003, 1));
                ResultBuffer to = new ResultBuffer(new TypedValue(5003, 2));
                double[] p = { ucs.X, ucs.Y, ucs.Z };
                double[] r = { 0.0, 0.0, 0.0 };
                int ok = AcedTrans(p, from.UnmanagedObject, to.UnmanagedObject, 0, r);
                from.Dispose(); to.Dispose();
                if (ok != 0) return new Point2d(r[0], r[1]);
            }
            catch (Exception ex)
            {
                _transAvailable = false;
                Logger.Warn("acedTrans 不可用，框选窗口按 UCS 处理：" + ex.Message);
            }
            return new Point2d(ucs.X, ucs.Y);
        }

        /// <summary>把 WCS 矩形变换到 DCS 后重算轴对齐包围盒（视图被旋转/twist 时必需）。</summary>
        public static Extents2d WcsRectToDcs(Extents2d r)
        {
            Point2d[] corners = {
                new Point2d(r.MinPoint.X, r.MinPoint.Y),
                new Point2d(r.MaxPoint.X, r.MinPoint.Y),
                new Point2d(r.MinPoint.X, r.MaxPoint.Y),
                new Point2d(r.MaxPoint.X, r.MaxPoint.Y)
            };
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (Point2d c in corners)
            {
                Point2d p = WcsToDcs(c);
                minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y);
            }
            return new Extents2d(minX, minY, maxX, maxY);
        }
        #endregion

        #region ---- 单位 ----
        /// <summary>1 图形单位 = 多少毫米。配置里显式填了就优先用，否则读 INSUNITS。</summary>
        public static double MmPerUnit(Database db)
        {
            double forced = GlobalConfig.Current.MmPerDrawingUnit;
            if (forced > 0) return forced;
            if (db == null) return 1.0;
            string u;
            try { u = db.Insunits.ToString(); }
            catch { return 1.0; }
            switch (u)
            {
                case "Millimeters": return 1.0;
                case "Centimeters": return 10.0;
                case "Decimeters": return 100.0;
                case "Meters": return 1000.0;
                case "Kilometers": return 1000000.0;
                case "Inches": return 25.4;
                case "Feet": return 304.8;
                case "Yards": return 914.4;
                case "Mils": return 0.0254;
                case "Microinches": return 0.0000254;
                case "Microns": return 0.001;
                default: return 1.0;   // Unitless 等：按 mm 处理，建筑图绝大多数如此
            }
        }

        /// <summary>块参照的插入比例（X/Y，取绝对值）。同一图框常以 1:100、1:150 插入，实测尺寸是纸张 × 比例；
        /// 纸张识别必须先除以插入比例还原，否则 A1 会被认成 84100mm 的自定义纸。取不到/非法时返回 1。
        /// ★ 镜像块的比例是负数：旧代码把负值直接改成 1，镜像图框的纸张会被算成 84100mm 这种离谱值
        ///   （2026-12-12 审计 P0-6）。纸张还原只关心倍率，必须取绝对值；
        ///   方向（旋转/镜像）由 BlockTransform 负责，不要用比例符号去推断。</summary>
        public static Scale3d InsertionScale(BlockReference br)
        {
            if (br == null) return new Scale3d(1, 1, 1);
            try
            {
                Scale3d s = br.ScaleFactors;
                double x = Math.Abs(s.X), y = Math.Abs(s.Y);
                if (x <= 0 || double.IsNaN(x) || double.IsInfinity(x)) x = 1;
                if (y <= 0 || double.IsNaN(y) || double.IsInfinity(y)) y = 1;
                return new Scale3d(x, y, 1);
            }
            catch { return new Scale3d(1, 1, 1); }
        }

        /// <summary>
        /// 块参照是否带旋转或镜像（锚点换算必须走 BlockTransform，不能用轴对齐包围盒近似）。
        /// 旋转角不是 0/90/180/270 的整数倍，或 X/Y 比例为负（镜像）时返回 true。
        /// </summary>
        public static bool IsRotatedOrMirrored(BlockReference br)
        {
            if (br == null) return false;
            try
            {
                Scale3d s = br.ScaleFactors;
                if (s.X < 0 || s.Y < 0) return true;
                double rot = br.Rotation;
                double quarter = Math.PI / 2.0;
                double k = rot / quarter;
                if (Math.Abs(k - Math.Round(k)) > 1e-6) return true;   // 非 90° 整数倍
                long q = (long)Math.Round(k) % 4;
                if (q != 0) return true;                                // 90/180/270 也会让锚点换角
            }
            catch { }
            return false;
        }
        #endregion

        #region ---- 块 / 范围 ----
        /// <summary>
        /// 动态块的 BlockReference.Name 会是 *U123 之类的匿名名，
        /// 必须走 DynamicBlockTableRecord 才能拿到库里登记的真实块名。
        /// </summary>
        public static string EffectiveBlockName(BlockReference br, Transaction tr)
        {
            if (br == null || tr == null) return "";
            try
            {
                ObjectId defId = br.IsDynamicBlock ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                if (defId.IsNull) return br.Name ?? "";
                BlockTableRecord def = tr.GetObject(defId, OpenMode.ForRead) as BlockTableRecord;
                if (def != null && !string.IsNullOrEmpty(def.Name)) return def.Name;
            }
            catch { }
            return br.Name ?? "";
        }

        /// <summary>天正自定义实体/损坏代理对象访问 GeometricExtents 会抛异常，统一包一层。</summary>
        public static Extents3d? TryExtents(Entity ent)
        {
            try
            {
                Extents3d e = ent.GeometricExtents;
                if (double.IsNaN(e.MinPoint.X) || double.IsInfinity(e.MinPoint.X)) return null;
                return e;
            }
            catch { return null; }
        }

        /// <summary>
        /// 动态块的「当前求值后的定义」。★ 这是 P0-5 的核心：
        /// br.BlockTableRecord 指向的是按当前可见性状态求值出来的匿名定义（*U123），
        /// 只含当前真正显示的实体；br.DynamicBlockTableRecord 指向的是原始定义，
        /// 含所有可见性状态下的实体（A1/A3 两种外框都在里面）。
        /// 旧代码对动态块一律取 DynamicBlockTableRecord，当前显示 A3、定义里还有 A1 外框，
        /// 窗口被撑大、纸张认错、锚点偏移——直接违反「外框标准、绝不外扩」。
        /// 块名仍然用 DynamicBlockTableRecord（EffectiveBlockName），几何必须用 BlockTableRecord。
        /// </summary>
        public static ObjectId EvaluatedDefinitionId(BlockReference br)
        {
            if (br == null) return ObjectId.Null;
            try
            {
                // 非动态块两者相同；动态块必须用 BlockTableRecord（求值后的匿名定义）
                return br.BlockTableRecord;
            }
            catch { return ObjectId.Null; }
        }

        /// <summary>
        /// 实体当前是否真正参与显示：自身 Visible + 所在图层未关闭/未冻结。
        /// 块定义遍历时必须按这个过滤，否则动态块里被隐藏的另一种可见性状态、
        /// 关闭图层上的辅助线都会把外框撑大。
        /// </summary>
        public static bool IsEntityDisplayed(Entity e, Transaction tr)
        {
            if (e == null) return false;
            try { if (!e.Visible) return false; } catch { }
            try
            {
                ObjectId lid = e.LayerId;
                if (lid.IsNull) return true;
                LayerTableRecord ltr = tr.GetObject(lid, OpenMode.ForRead) as LayerTableRecord;
                if (ltr == null) return true;
                if (ltr.IsOff || ltr.IsFrozen) return false;
            }
            catch { }
            return true;
        }

        /// <summary>
        /// 图框外框范围的来源与完整性（P0-5：Scan 与点选共用同一套异常判定）。
        /// Source：Definition=块定义几何×块变换（准）；Reference=退回参照自身 extents（可能含属性文字，偏大）。
        /// </summary>
        public sealed class FrameExtentsInfo
        {
            public Extents3d Extents;
            /// <summary>来源：true=块定义法；false=退回参照 extents。</summary>
            public bool FromDefinition;
            /// <summary>定义法是否完整（所有实体都取到了范围，没有因异常被跳过）。</summary>
            public bool Complete;
            /// <summary>定义遍历时因不可见/关闭/冻结被跳过的实体数（>0 说明外框可能偏小，需提示）。</summary>
            public int SkippedHidden;
            /// <summary>定义遍历时取不到范围（天正代理对象等）被跳过的实体数。</summary>
            public int SkippedFailed;
        }

        /// <summary>
        /// 图框外框范围。优先用「块定义几何 × 块变换」而不是 BlockReference.GeometricExtents：
        /// 后者会把属性文字（会签栏、外部附注）算进去，导致打印窗口偏大、图框被缩放。
        /// 块定义法失败（天正自定义对象、xref、代理）时退回参照自身的 extents。
        /// defCache：同批扫描内按块定义缓存局部包围盒——同一图框插 10 次只算 1 次定义，
        /// 否则每张图都要把定义里全部实体重算一遍（卡顿主因之一）。传 null 表示不缓存。
        /// </summary>
        public static Extents3d? FrameExtents(BlockReference br, Transaction tr)
        {
            return FrameExtents(br, tr, null);
        }

        public static Extents3d? FrameExtents(BlockReference br, Transaction tr, Dictionary<ObjectId, Extents3d> defCache)
        {
            FrameExtentsInfo info = FrameExtentsEx(br, tr, defCache);
            if (info == null) return null;
            return info.Extents;
        }

        /// <summary>FrameExtents 的完整版：同时返回来源与完整性，供 Scan / 点选做异常判定。</summary>
        public static FrameExtentsInfo FrameExtentsEx(BlockReference br, Transaction tr,
                                                       Dictionary<ObjectId, Extents3d> defCache)
        {
            if (br == null || tr == null) return null;
            FrameExtentsInfo info = new FrameExtentsInfo();
            try
            {
                // ★ 动态块必须用「求值后的匿名定义」，不能用 DynamicBlockTableRecord（原始定义）
                ObjectId defId = EvaluatedDefinitionId(br);
                if (!defId.IsNull)
                {
                    BlockTableRecord def = tr.GetObject(defId, OpenMode.ForRead) as BlockTableRecord;
                    if (def != null && !def.IsFromExternalReference)
                    {
                        Extents3d local = new Extents3d();
                        bool haveLocal = false;
                        bool cached = false;
                        if (defCache != null && defCache.TryGetValue(defId, out local)) { haveLocal = true; cached = true; }
                        else
                        {
                            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                            bool any = false;
                            foreach (ObjectId id in def)
                            {
                                Entity e = tr.GetObject(id, OpenMode.ForRead) as Entity;
                                if (e == null) continue;
                                if (e is AttributeDefinition) continue;   // 属性定义不计入外框
                                // ★ 隐藏/关闭/冻结的实体不计入外框：动态块里另一种可见性状态的外框
                                //   就在这里被挡掉（2026-12-12 审计 P0-5）。
                                if (!IsEntityDisplayed(e, tr)) { info.SkippedHidden++; continue; }
                                Extents3d? ex = TryExtents(e);
                                if (ex == null) { info.SkippedFailed++; continue; }
                                Extents3d v = ex.Value;
                                minX = Math.Min(minX, v.MinPoint.X); minY = Math.Min(minY, v.MinPoint.Y);
                                maxX = Math.Max(maxX, v.MaxPoint.X); maxY = Math.Max(maxY, v.MaxPoint.Y);
                                any = true;
                            }
                            if (any)
                            {
                                local = new Extents3d(new Point3d(minX, minY, 0), new Point3d(maxX, maxY, 0));
                                haveLocal = true;
                                if (defCache != null) defCache[defId] = local;
                            }
                        }
                        if (haveLocal)
                        {
                            Matrix3d m = br.BlockTransform;
                            Point3d[] pts = {
                                new Point3d(local.MinPoint.X, local.MinPoint.Y, 0), new Point3d(local.MaxPoint.X, local.MinPoint.Y, 0),
                                new Point3d(local.MinPoint.X, local.MaxPoint.Y, 0), new Point3d(local.MaxPoint.X, local.MaxPoint.Y, 0)
                            };
                            for (int i = 0; i < pts.Length; i++) pts[i] = pts[i].TransformBy(m);
                            double ax = double.MaxValue, ay = double.MaxValue, bx = double.MinValue, by = double.MinValue;
                            foreach (Point3d p in pts)
                            {
                                ax = Math.Min(ax, p.X); ay = Math.Min(ay, p.Y);
                                bx = Math.Max(bx, p.X); by = Math.Max(by, p.Y);
                            }
                            // AutoCAD 2014 R19.1 实测：Extents3d 只有 (Point3d,Point3d) 与 () 两个构造，没有 6 参重载。
                            info.Extents = new Extents3d(new Point3d(ax, ay, 0), new Point3d(bx, by, 0));
                            info.FromDefinition = true;
                            // 缓存命中时跳过数无从统计，按「完整」处理（同一批里第一次已统计过）
                            info.Complete = cached || info.SkippedFailed == 0;
                            return info;
                        }
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("块定义范围计算失败，改用参照范围：" + ex.Message); }
            Extents3d? refEx = TryExtents(br);
            if (!refEx.HasValue) return null;
            info.Extents = refEx.Value;
            info.FromDefinition = false;
            info.Complete = false;
            return info;
        }

        /// <summary>
        /// 图框外框是否异常（P0-5：Scan 与点选共用同一套判定）。
        /// 判据：① 定义法不完整；② 定义法与参照显示范围在「宽或高任一维度」上偏差超阈值。
        /// 旧实现只在点选路径按「面积 > 2 倍」判，且 Scan 路径完全不核对——
        /// 大图框套小图框（宽高同比例差 30%）面积只差 1.7 倍会被漏判。
        /// 反方向（显示比定义大）是常态：属性文字在框外，不算异常。
        /// </summary>
        public static bool IsFrameBoundaryAbnormal(FrameExtentsInfo info, BlockReference br, out string reason)
        {
            reason = "";
            if (info == null) { reason = "取不到图框范围"; return true; }
            if (!info.FromDefinition) { reason = "块定义范围不可用，已退回参照显示范围（可能含属性文字，偏大）"; return true; }
            if (info.SkippedFailed > 0) { reason = "块定义里有 " + info.SkippedFailed + " 个实体取不到范围（天正代理对象）"; return true; }
            try
            {
                Extents3d? geo = TryExtents(br);
                if (!geo.HasValue) return false;   // 显示范围取不到，无从核对，不标异常
                double fw = info.Extents.MaxPoint.X - info.Extents.MinPoint.X;
                double fh = info.Extents.MaxPoint.Y - info.Extents.MinPoint.Y;
                double gw = geo.Value.MaxPoint.X - geo.Value.MinPoint.X;
                double gh = geo.Value.MaxPoint.Y - geo.Value.MinPoint.Y;
                if (gw <= 0 || gh <= 0 || fw <= 0 || fh <= 0) return false;
                // 定义法比显示法大 = 有隐藏实体被算进来了（外框失真）
                double rw = fw / gw, rh = fh / gh;
                if (rw > 1.05 || rh > 1.05)
                {
                    reason = "块定义范围比图上显示范围大（宽×" + rw.ToString("0.00") + " 高×" + rh.ToString("0.00")
                           + "），疑似动态块隐藏状态被计入，外框可能失真";
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 一次 GetSelection：用户连续点选，回车结束、Esc 取消。
        /// insertOnly=true 只认 INSERT（PickFrameInsert 用）；false 不过滤，由调用方分类
        /// （点选图框用：这样才能把「点了不是块的东西」单独报出来，而不是让过滤器悄悄吞掉）。
        /// 返回 null = Esc 取消；空列表 = 回车时一个没选。挑选中不碰数据库。
        /// </summary>
        private static List<ObjectId> PickObjects(bool insertOnly, string prompt)
        {
            return PickObjects(Ed, insertOnly, prompt);
        }

        /// <summary>显式 Editor 版本：跨 DWG 时必须用采集图自己的 Editor，绝不拿活动文档的。</summary>
        private static List<ObjectId> PickObjects(Editor ed, bool insertOnly, string prompt)
        {
            if (ed == null) return null;
            PromptSelectionOptions pso = new PromptSelectionOptions();
            pso.MessageForAdding = prompt;
            pso.MessageForRemoval = "\n移除误选对象: ";
            pso.AllowDuplicates = false;
            PromptSelectionResult psr;
            if (insertOnly)
            {
                TypedValue[] filter = { new TypedValue((int)DxfCode.Start, "INSERT") };
                psr = ed.GetSelection(pso, new SelectionFilter(filter));
            }
            else
            {
                psr = ed.GetSelection(pso);
            }
            if (psr.Status == PromptStatus.Cancel) return null;   // Esc：整批取消
            if (psr.Status != PromptStatus.OK || psr.Value == null || psr.Value.Count == 0)
                return new List<ObjectId>();   // 回车时一个没选
            List<ObjectId> ids = new List<ObjectId>();
            foreach (SelectedObject so in psr.Value)
                if (so != null && !so.ObjectId.IsNull) ids.Add(so.ObjectId);
            return ids;
        }

        /// <summary>
        /// 框选录入：只允许选 INSERT。窗选会同时选中图框块、嵌套子块和其他块，
        /// 直接取第一条会「同图框不同拾取点抓到不同块」——所以多选时按优先级挑：
        /// ① 块名已在图框库里登记的；② 否则几何包围盒面积最大的（图框外框一定比里面的子块大）。
        /// 单选 / ESC / 空选时行为不变（单选直接返回，空选返回 Null）。
        /// </summary>
        public static ObjectId PickFrameInsert()
        {
            List<ObjectId> ids = PickObjects(true, "\n框选模型里的图框（支持窗选 / 多选，只认图块）: ");
            if (ids == null || ids.Count == 0) return ObjectId.Null;
            if (ids.Count == 1) return ids[0];

            FrameLibrary lib = null;
            try { lib = FrameLibrary.Load(); } catch { }
            ObjectId best = ObjectId.Null;
            double bestArea = -1;
            try
            {
                Database db = Db;
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (ObjectId id in ids)
                    {
                        BlockReference br = tr.GetObject(id, OpenMode.ForRead) as BlockReference;
                        if (br == null) continue;
                        string name = EffectiveBlockName(br, tr);
                        if (lib != null && FrameScanner.FindConfig(lib, name) != null) return id;  // 库里有的，直接要
                        Extents3d? ex = TryExtents(br);
                        double area = 0;
                        if (ex.HasValue)
                            area = (ex.Value.MaxPoint.X - ex.Value.MinPoint.X)
                                 * (ex.Value.MaxPoint.Y - ex.Value.MinPoint.Y);
                        if (area > bestArea) { bestArea = area; best = id; }
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex) { Logger.Verbose("框选图框挑块失败，退回第一条：" + ex.Message); return ids[0]; }
            return best.IsNull ? ids[0] : best;
        }

        /// <summary>
        /// 点选图框：一次选择拿回全部 ObjectId（null = Esc 取消），不过滤 INSERT，
        /// 由 BlockPicker 再分类——非块对象单独计数回报，不悄悄吞掉。
        /// </summary>
        public static List<ObjectId> PickBlockReferences()
        {
            return PickBlockReferences(Ed);
        }

        /// <summary>显式 Editor 版本：自动编排手动点选走采集图自己的 Editor。</summary>
        public static List<ObjectId> PickBlockReferences(Editor ed)
        {
            return PickObjects(ed, false, "\n点选图框块（可点选多个，回车结束，Esc 取消）: ");
        }

        /// <summary>
        /// 视图缩放到指定 WCS 矩形（「预览选中」用）。
        /// Editor.ZoomWindow 在 2014 是公开 API，但本仓库对版本敏感 API 一律走反射兜底
        /// （与 ShowModalDialog / StartUserInteraction 同款做法）；
        /// 反射失败时改走 ViewTableRecord 改中心点 + 高度；再失败也不抛错，
        /// 用户仍可在让出的交互里自己平移 / 缩放查看。
        /// </summary>
        public static void ZoomToRect(Extents2d r)
        {
            ZoomToRect(Ed, r);
        }

        /// <summary>显式 Editor 版本：采集图的预览缩放只作用于采集图视图。</summary>
        public static void ZoomToRect(Editor ed, Extents2d r)
        {
            if (ed == null) return;
            double w = r.MaxPoint.X - r.MinPoint.X, h = r.MaxPoint.Y - r.MinPoint.Y;
            if (w <= 0 || h <= 0) return;
            try
            {
                MethodInfo m = ed.GetType().GetMethod("ZoomWindow",
                    new[] { typeof(Point3d), typeof(Point3d) });
                if (m != null)
                {
                    m.Invoke(ed, new object[]
                    {
                        new Point3d(r.MinPoint.X, r.MinPoint.Y, 0),
                        new Point3d(r.MaxPoint.X, r.MaxPoint.Y, 0)
                    });
                    try { ed.UpdateScreen(); } catch { }
                    return;
                }
            }
            catch (Exception ex) { Logger.Verbose("ZoomWindow 不可用，改走视图记录：" + ex.Message); }
            try
            {
                using (ViewTableRecord v = ed.GetCurrentView())
                {
                    v.CenterPoint = new Point2d((r.MinPoint.X + r.MaxPoint.X) / 2,
                                                (r.MinPoint.Y + r.MaxPoint.Y) / 2);
                    v.Height = h;
                    v.Width = w;
                    ed.SetCurrentView(v);
                    ed.UpdateScreen();
                }
            }
            catch (Exception ex) { Logger.Verbose("视图缩放失败（不影响返回清单）：" + ex.Message); }
        }

        /// <summary>UCS(1) → WCS(0)：SelectCrossingWindow 要求 WCS 坐标，而 GetPoint 给的是 UCS。</summary>
        public static Point3d UcsToWcs(Point3d ucs)
        {
            if (!_transAvailable) return ucs;
            try
            {
                ResultBuffer from = new ResultBuffer(new TypedValue(5003, 1));
                ResultBuffer to = new ResultBuffer(new TypedValue(5003, 0));
                double[] p = { ucs.X, ucs.Y, ucs.Z };
                double[] r = { 0.0, 0.0, 0.0 };
                int ok = AcedTrans(p, from.UnmanagedObject, to.UnmanagedObject, 0, r);
                from.Dispose(); to.Dispose();
                if (ok != 0) return new Point3d(r[0], r[1], r[2]);
            }
            catch (Exception ex)
            {
                _transAvailable = false;
                Logger.Warn("acedTrans(UCS→WCS) 不可用，按原坐标处理：" + ex.Message);
            }
            return ucs;
        }

        /// <summary>
        /// 连续框选的结束方式。人类习惯全插件统一：Enter = 确认/结束，Esc = 取消。
        /// EmptyFullScan = 用户一个范围都没框就直接回车（= 不框选，扫描全图）。
        /// </summary>
        public enum PickRegionsStatus { Completed, Cancelled, EmptyFullScan }

        public sealed class PickRegionsResult
        {
            public PickRegionsStatus Status;
            public List<Extents2d> Regions = new List<Extents2d>();
            public bool Cancelled { get { return Status == PickRegionsStatus.Cancelled; } }
        }

        /// <summary>
        /// 在模型空间连续框选矩形范围，返回 WCS 的 Extents2d 列表。allowMany=false 时只取一个。
        ///
        /// ★ Esc / Enter 语义（2026-12-12 审计 P0-15，硬性要求）：
        ///   · 第一角点 Esc        → Cancelled：整批取消，绝不能偷偷改成「扫描全图」
        ///   · 第一角点 Enter      → 结束；一个都没框 = EmptyFullScan（不框选、扫全图）
        ///   · 第二角点 Enter      → 放弃「当前这一个」，继续框下一个（前面已框的保留）
        ///   · 第二角点 Esc        → Cancelled：整批取消（与第一角点 Esc 一致）
        /// 旧实现把第一角点的 Esc 和 Enter 都当「结束」，Esc 后会静默全图扫描，
        /// 用户以为取消了、结果整张图被打出来——必须改。
        ///
        /// ★ 2026-12-12 第二轮（用户反馈「框选之后不知道已经选了哪些」）：
        ///   新增 onRegionAdded 回调 —— 每成功框完一个范围（或按 U 撤销一个）立刻回调，
        ///   调用方据此重画红框+序号，做到「框一个见一个」，而不是全部框完才显示。
        ///   回调参数是当前全部已框范围（每次都是完整快照，调用方不用自己累加）。
        ///   新增 U 关键字撤销上一个范围：框错了不用推翻重来。
        /// </summary>
        public static PickRegionsResult PickRegionsWcsEx(string firstPrompt, string nextPrompt, bool allowMany,
                                                         Action<List<Extents2d>> onRegionAdded = null)
        {
            return PickRegionsWcsEx(Ed, firstPrompt, nextPrompt, allowMany, onRegionAdded);
        }

        /// <summary>显式 Editor 版本：跨 DWG 时用采集图的 Editor 交互，不碰别的文档。</summary>
        public static PickRegionsResult PickRegionsWcsEx(Editor ed, string firstPrompt, string nextPrompt,
                                                         bool allowMany, Action<List<Extents2d>> onRegionAdded = null)
        {
            PickRegionsResult res = new PickRegionsResult();
            if (ed == null) { res.Status = PickRegionsStatus.Cancelled; return res; }
            while (true)
            {
                PromptPointOptions ppo = new PromptPointOptions("\n" + (res.Regions.Count == 0 ? firstPrompt : nextPrompt));
                ppo.AllowNone = true;
                // 有已框范围时才提示 U；没有时也给，按了就是空操作（不报错、不打断框选）。
                ppo.Keywords.Add("U", "U", "U=撤销上一个范围");
                PromptPointResult p1 = ed.GetPoint(ppo);
                // Esc（Cancel）= 整批取消；Enter（None）= 结束；Error 同样按取消处理，不猜。
                if (p1.Status == PromptStatus.Cancel || p1.Status == PromptStatus.Error)
                { res.Status = PickRegionsStatus.Cancelled; res.Regions.Clear(); return res; }
                // U = 撤销上一个范围：只回退列表，不结束框选。
                if (p1.Status == PromptStatus.Keyword)
                {
                    if (string.Equals(p1.StringResult, "U", StringComparison.OrdinalIgnoreCase))
                    {
                        if (res.Regions.Count > 0) res.Regions.RemoveAt(res.Regions.Count - 1);
                        if (onRegionAdded != null) onRegionAdded(res.Regions);
                    }
                    continue;
                }
                if (p1.Status != PromptStatus.OK)
                {
                    res.Status = res.Regions.Count == 0 ? PickRegionsStatus.EmptyFullScan : PickRegionsStatus.Completed;
                    return res;
                }
                PromptCornerOptions pco = new PromptCornerOptions("\n指定另一角点（回车放弃本个范围，Esc 取消整批）: ", p1.Value);
                PromptPointResult p2 = ed.GetCorner(pco);
                if (p2.Status == PromptStatus.Cancel || p2.Status == PromptStatus.Error)
                { res.Status = PickRegionsStatus.Cancelled; res.Regions.Clear(); return res; }
                if (p2.Status != PromptStatus.OK) continue;   // 第二角点回车 = 放弃本个，继续框下一个
                Point3d a = UcsToWcs(p1.Value), b = UcsToWcs(p2.Value);
                double x0 = Math.Min(a.X, b.X), x1 = Math.Max(a.X, b.X);
                double y0 = Math.Min(a.Y, b.Y), y1 = Math.Max(a.Y, b.Y);
                if (x1 - x0 > 1e-9 && y1 - y0 > 1e-9)
                {
                    res.Regions.Add(new Extents2d(x0, y0, x1, y1));
                    // ★ 框完一个立刻回调：用户马上能在图上看到这个范围的红框 + 序号。
                    if (onRegionAdded != null) onRegionAdded(res.Regions);
                }
                if (!allowMany) break;
            }
            res.Status = res.Regions.Count == 0 ? PickRegionsStatus.EmptyFullScan : PickRegionsStatus.Completed;
            return res;
        }

        /// <summary>
        /// 旧签名（保留兼容）：只返回区域列表。
        /// ★ 新代码请用 PickRegionsWcsEx —— 旧签名无法区分「Esc 取消」与「回车全图扫描」。
        /// </summary>
        public static List<Extents2d> PickRegionsWcs(string firstPrompt, string nextPrompt, bool allowMany)
        {
            return PickRegionsWcsEx(firstPrompt, nextPrompt, allowMany).Regions;
        }

        /// <summary>
        /// 让用户点一个插入点（生成 CAD 原生 TABLE 目录时用）。
        /// ★ 返回值：OK=有坐标；null=用户回车（用原点）；Esc 由 PickPointEx 的 out cancelled 报告。
        /// </summary>
        public static Point3d? PickPoint(string prompt)
        {
            bool cancelled;
            return PickPointEx(prompt, out cancelled);
        }

        /// <summary>
        /// PickPoint 的完整版：区分「回车（用原点）」与「Esc（整批取消）」。
        /// 旧实现两者都返回 null，调用方一律当原点继续导出——Esc 拦不住。
        /// </summary>
        public static Point3d? PickPointEx(string prompt, out bool cancelled)
        {
            cancelled = false;
            Editor ed = Ed;
            if (ed == null) { cancelled = true; return null; }
            PromptPointOptions ppo = new PromptPointOptions("\n" + prompt);
            ppo.AllowNone = true;
            PromptPointResult r = ed.GetPoint(ppo);
            if (r.Status == PromptStatus.OK) return r.Value;
            if (r.Status == PromptStatus.Cancel || r.Status == PromptStatus.Error) cancelled = true;
            return null;
        }

        /// <summary>
        /// 高亮一批 WCS 矩形窗口内的对象（手动框选批量打印后调用）：让用户框完立刻看到
        /// 「每个范围圈住了哪些图形」。用 SelectCrossingWindow 选中范围内对象再 SetImpliedSelection。
        /// 纯视觉标记，不改数据库；失败安静跳过，不影响出图。
        /// </summary>
        public static void HighlightRegions(IEnumerable<Extents2d> regions)
        {
            if (regions == null) return;
            Editor ed = Ed;
            if (ed == null) return;
            try
            {
                List<ObjectId> all = new List<ObjectId>();
                foreach (Extents2d r in regions)
                {
                    if (r.MaxPoint.X <= r.MinPoint.X || r.MaxPoint.Y <= r.MinPoint.Y) continue;
                    try
                    {
                        PromptSelectionResult psr = ed.SelectCrossingWindow(
                            new Point3d(r.MinPoint.X, r.MinPoint.Y, 0),
                            new Point3d(r.MaxPoint.X, r.MaxPoint.Y, 0));
                        if (psr.Status != PromptStatus.OK || psr.Value == null) continue;
                        foreach (SelectedObject so in psr.Value)
                            if (so != null && !so.ObjectId.IsNull) all.Add(so.ObjectId);
                    }
                    catch { }
                }
                HighlightObjects(all);
            }
            catch (Exception ex) { Logger.Verbose("高亮框选范围跳过：" + ex.Message); }
        }

        /// <summary>手动框选一个矩形窗口（单张打印），返回 DCS 的 Extents2d。</summary>
        public static Extents2d? PickWindowUcs()
        {
            Editor ed = Ed;
            if (ed == null) return null;
            PromptPointOptions ppo = new PromptPointOptions("\n指定打印窗口第一角点: ");
            ppo.AllowNone = false;
            PromptPointResult p1 = ed.GetPoint(ppo);
            if (p1.Status != PromptStatus.OK) return null;
            PromptCornerOptions pco = new PromptCornerOptions("\n指定打印窗口另一角点: ", p1.Value);
            PromptPointResult p2 = ed.GetCorner(pco);
            if (p2.Status != PromptStatus.OK) return null;
            Point2d a = UcsToDcs(p1.Value);
            Point2d b = UcsToDcs(p2.Value);
            return new Extents2d(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        }
        #endregion

        #region ---- 打印机 / 打印样式 ----
        public static List<string> GetPlotDevices()
        {
            List<string> result = new List<string>();
            try
            {
                var psv = PlotSettingsValidator.Current;
                PlotSettings tmp = new PlotSettings(true);
                using (tmp)
                {
                    psv.RefreshLists(tmp);
                    StringCollection list = psv.GetPlotDeviceList();
                    foreach (string s in list) if (!string.IsNullOrEmpty(s)) result.Add(s);
                }
            }
            catch (Exception ex) { Logger.Warn("读取打印机列表失败：" + ex.Message); }
            return result;
        }

        public static List<string> GetPlotStyleSheets()
        {
            List<string> result = new List<string>();
            try
            {
                var psv = PlotSettingsValidator.Current;
                PlotSettings tmp = new PlotSettings(true);
                using (tmp)
                {
                    psv.RefreshLists(tmp);
                    IEnumerable list = psv.GetPlotStyleSheetList() as IEnumerable;
                    if (list != null) foreach (object o in list) if (o != null) result.Add(o.ToString());
                }
            }
            catch (Exception ex) { Logger.Warn("读取 CTB 列表失败：" + ex.Message); }
            if (!result.Contains("monochrome.ctb")) result.Insert(0, "monochrome.ctb");
            if (!result.Contains("Grayscale.ctb")) result.Insert(0, "Grayscale.ctb");
            return result;
        }

        /// <summary>
        /// 系统打印机 / 虚拟打印机：它们只认驱动里装死的几个纸张（通常 A4 / Letter），
        /// 拿它们「导出 A1/A0 的 PDF」必然找不到纸张介质。
        /// ★ 2026-12-12 真机事故根因：本机 AutoCAD 没有 DWG To PDF.pc3，
        ///   ResolvePdfDevice 退到「名字里带 PDF」的第一个设备 = Microsoft Print to PDF，
        ///   于是 4 张 A3/A1/A0 全部「介质缺失」，预览也打不出文件。
        ///   导出 PDF 这件事必须用 AutoCAD 自己的 PDF 设备（支持 A0~A4 与自定义尺寸）。
        /// </summary>
        public static bool IsSystemPrinterDevice(string device)
        {
            if (string.IsNullOrEmpty(device)) return false;
            string n = device.ToLowerInvariant();
            if (n.Contains("dwg to pdf")) return false;          // AutoCAD 自带，允许
            if (n.Contains("autodesk")) return false;            // 其它 Autodesk 虚拟设备，允许
            string[] bad = { "microsoft print to pdf", "microsoft xps", "onenote", "fax",
                             "send to onenote", "adobe pdf", "cutepdf", "foxit" };
            foreach (string b in bad) if (n.Contains(b)) return true;
            return false;
        }

        /// <summary>
        /// 确保「DWG To PDF.pc3」可用：用户 plotter 目录里没有就从 AutoCAD 安装目录的
        /// UserDataCache\Plotters 补一份（这是 AutoCAD 自带的官方配置，不联网、不改系统）。
        /// 返回 true = 现在可用；false = 本机确实没有，err 说明原因。
        /// </summary>
        public static bool EnsureDwgToPdfDevice(out string err)
        {
            err = "";
            List<string> devices = GetPlotDevices();
            // ★ 第十三轮（检查报告 P1-3）：设备名对得上 ≠ 设备是好的。
            //   真机上的 DWG To PDF.pc3 只有 1137 字节（AutoCAD Beta 期的存根），介质表里
            //   连横向 A0 都没有 —— 旧代码看到名字就直接 return true，于是 A0 永远跳级打 B0。
            //   现在校验五种标准幅面：只有「确定残缺」才按坏存根处理（备份现有文件后覆盖官方模板）；
            //   介质列表读不出来（无文档上下文 / 解析异常）视为「无法判断」，绝不冒险覆盖。
            string existingDev = null;
            foreach (string d in devices)
                if (d.IndexOf("DWG To PDF", StringComparison.OrdinalIgnoreCase) >= 0) { existingDev = d; break; }
            bool forceReplace = false;
            if (existingDev != null)
            {
                int state = CheckCoreMedia(existingDev);
                if (state != 0) return true;
                forceReplace = true;
                Logger.Warn("「" + existingDev + "」介质表残缺（缺 A4~A0 中的标准幅面），按坏存根处理：备份后补装官方模板。");
            }

            // 1) 找 AutoCAD 安装目录里的模板（acad.exe 同级 / UserDataCache\Plotters）
            string template = "";
            try
            {
                List<string> roots = new List<string>();
                // 1a) 注册表里的安装位置（本机 AutoCAD 装在 D 盘，只扫 ProgramFiles 会漏）
                try
                {
                    using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine
                        .OpenSubKey(@"SOFTWARE\Autodesk\AutoCAD\R19.1"))
                    {
                        if (k != null)
                            foreach (string sub in k.GetSubKeyNames())
                            {
                                using (Microsoft.Win32.RegistryKey sk = k.OpenSubKey(sub))
                                {
                                    if (sk == null) continue;
                                    object loc = sk.GetValue("AcadLocation");
                                    if (loc != null && loc.ToString().Length > 0) roots.Add(loc.ToString());
                                }
                            }
                    }
                }
                catch (Exception ex) { Logger.Verbose("读注册表 AcadLocation 失败：" + ex.Message); }

                // 1b) 当前进程所在目录（acad.exe 同级）
                try
                {
                    string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                    if (!string.IsNullOrEmpty(exe)) roots.Add(Path.GetDirectoryName(exe));
                }
                catch { }

                // 1c) 各固定盘下的 Program Files\Autodesk\AutoCAD*
                try
                {
                    foreach (DriveInfo di in DriveInfo.GetDrives())
                    {
                        if (di.DriveType != DriveType.Fixed || !di.IsReady) continue;
                        foreach (string pfName in new string[] { "Program Files (x86)", "Program Files" })
                        {
                            string autodesk = Path.Combine(Path.Combine(di.RootDirectory.FullName, pfName), "Autodesk");
                            if (!Directory.Exists(autodesk)) continue;
                            foreach (string acad in Directory.GetDirectories(autodesk, "AutoCAD*"))
                                roots.Add(acad);
                        }
                    }
                }
                catch (Exception ex) { Logger.Verbose("扫描 AutoCAD 安装目录失败：" + ex.Message); }

                foreach (string r in roots)
                {
                    if (string.IsNullOrEmpty(r) || !Directory.Exists(r)) continue;
                    string cand = Path.Combine(Path.Combine(r, "UserDataCache"), Path.Combine("Plotters", "DWG To PDF.pc3"));
                    if (File.Exists(cand)) { template = cand; break; }
                    cand = Path.Combine(Path.Combine(r, "Plotters"), "DWG To PDF.pc3");
                    if (File.Exists(cand)) { template = cand; break; }
                }
            }
            catch (Exception ex) { Logger.Verbose("查找 DWG To PDF 模板失败：" + ex.Message); }

            if (string.IsNullOrEmpty(template))
            {
                err = "本机 AutoCAD 没有 DWG To PDF.pc3，也找不到可复制的模板。请在 CAD 里执行 PLOTTERMANAGER → 添加打印机向导 → 选「DWG To PDF.pc3」。";
                return false;
            }

            // 2) 目标目录：按注册表 PrinterConfigDir 取当前轮廓的 Plotters 目录（见 GetPlotterDirs）
            List<string> targets = GetPlotterDirs();

            bool copied = false;
            string tplStyles = Path.Combine(Path.GetDirectoryName(template), "Plot Styles");
            foreach (string t in targets)
            {
                try
                {
                    // 目录不存在就建（AutoCAD 允许在 profile 目录里放 PC3）
                    if (!Directory.Exists(t)) Directory.CreateDirectory(t);
                    string dst = Path.Combine(t, "DWG To PDF.pc3");
                    if (!File.Exists(dst)) File.Copy(template, dst, false);
                    else if (forceReplace)
                    {
                        // ★ 第十三轮：残缺存根才覆盖，且先留一份带时间戳的备份，用户随时能还原。
                        // ★ 第二轮审核 P1-4：备份失败就不再覆盖——备份没做成还覆盖，用户原有
                        //   （可能是自定义的）PC3 就永久丢了。此处宁可本次不自愈，也不冒不可逆风险。
                        string bak = dst + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                        try
                        {
                            File.Copy(dst, bak, true);
                            FileInfo bfi = new FileInfo(bak);
                            if (!bfi.Exists || bfi.Length <= 0) throw new IOException("备份为空");
                            Logger.Info("已备份残缺 PC3 → " + bak);
                        }
                        catch (Exception exBak)
                        {
                            Logger.Warn("备份残缺 PC3 失败，本目标跳过覆盖以保护原文件：" + exBak.Message);
                            continue;
                        }
                        File.Copy(template, dst, true);
                        Logger.Info("已用官方模板覆盖残缺 PC3 → " + dst);
                    }
                    copied = true;
                    Logger.Info("已补装 DWG To PDF.pc3 → " + t);

                    // ★ 顺带补打印样式表：本机 plotter 目录是空的，连 monochrome.ctb 都没有，
                    //   日志里 `SetCurrentStyleSheet 调用跳过：eInvalidInput` 就是它缺了。
                    //   缺 CTB 时颜色/线宽按默认走，视觉上「不是我要的黑白」。
                    if (Directory.Exists(tplStyles))
                    {
                        string dstStyles = Path.Combine(t, "Plot Styles");
                        if (!Directory.Exists(dstStyles)) Directory.CreateDirectory(dstStyles);
                        foreach (string f in Directory.GetFiles(tplStyles))
                        {
                            string ext = Path.GetExtension(f).ToLowerInvariant();
                            if (ext != ".ctb" && ext != ".stb") continue;
                            string d2 = Path.Combine(dstStyles, Path.GetFileName(f));
                            try { if (!File.Exists(d2)) File.Copy(f, d2, false); } catch { }
                        }
                        Logger.Info("已补齐打印样式表 → " + dstStyles);
                    }
                }
                catch (Exception ex) { Logger.Verbose("复制 PC3 失败：" + t + "：" + ex.Message); }
            }
            if (!copied)
            {
                err = "找到模板但复制失败（plotter 目录不可写）：" + template;
                return false;
            }

            // 3) 重新枚举确认；覆盖过的话必须让介质缓存作废，否则下一次选纸还读旧存根的介质表
            if (forceReplace) PaperMatcher.InvalidateCache();
            devices = GetPlotDevices();
            foreach (string d in devices)
                if (d.IndexOf("DWG To PDF", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            err = "已复制 DWG To PDF.pc3，但 AutoCAD 还没刷新设备列表；请重启 CAD 后重试（或手动 PLOTTERMANAGER 添加）。";
            return false;
        }

        /// <summary>
        /// 校验一个 PC3 是否含 A4/A3/A2/A1/A0 五种标准幅面（任一方向即可）。
        /// 返回 1=完整，0=确定残缺，-1=读不出来（无文档上下文 / 设备名不对）—— -1 时调用方不得覆盖文件。
        /// ★ 第十三轮（检查报告 P1-3）：只按设备名判断可用性的做法，会让坏存根永远留在机器上。
        /// </summary>
        /// <summary>
        /// 本机所有 AutoCAD 轮廓的 Plotters 目录：优先读注册表 PrinterConfigDir（真正生效的目录），
        /// 读不到才按 %APPDATA%\Autodesk\AutoCAD *\R*\*\Plotters 兜底。
        /// v4.0.12：从 EnsureDwgToPdfDevice 抽出来，KB 介质表部署与卸载清理共用同一份。
        /// </summary>
        public static List<string> GetPlotterDirs()
        {
            List<string> targets = new List<string>();
            try
            {
                using (Microsoft.Win32.RegistryKey root = Microsoft.Win32.Registry.CurrentUser
                    .OpenSubKey(@"Software\Autodesk\AutoCAD"))
                {
                    if (root != null)
                        foreach (string ver in root.GetSubKeyNames())
                        {
                            using (Microsoft.Win32.RegistryKey vk = root.OpenSubKey(ver))
                            {
                                if (vk == null) continue;
                                foreach (string prod in vk.GetSubKeyNames())
                                {
                                    if (!prod.StartsWith("ACAD-", StringComparison.OrdinalIgnoreCase)) continue;
                                    using (Microsoft.Win32.RegistryKey pk = vk.OpenSubKey(prod + @"\Profiles"))
                                    {
                                        if (pk == null) continue;
                                        foreach (string pn in pk.GetSubKeyNames())
                                        {
                                            using (Microsoft.Win32.RegistryKey g = pk.OpenSubKey(pn + @"\General"))
                                            {
                                                if (g == null) continue;
                                                object v = g.GetValue("PrinterConfigDir");
                                                if (v == null) continue;
                                                string dir = v.ToString();
                                                if (!string.IsNullOrEmpty(dir) && !targets.Contains(dir)) targets.Add(dir);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                }
            }
            catch (Exception ex) { Logger.Verbose("读注册表 PrinterConfigDir 失败：" + ex.Message); }

            if (targets.Count == 0)
            {
                try
                {
                    string appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                    string acadRoot = Path.Combine(appdata, "Autodesk");
                    if (Directory.Exists(acadRoot))
                    {
                        foreach (string prod in Directory.GetDirectories(acadRoot, "AutoCAD *"))
                            foreach (string rel in Directory.GetDirectories(prod, "R*"))
                                foreach (string loc in Directory.GetDirectories(rel))
                                    targets.Add(Path.Combine(loc, "Plotters"));
                    }
                }
                catch (Exception ex) { Logger.Verbose("枚举 plotter 目录失败：" + ex.Message); }
            }
            return targets;
        }

        /// <summary>找本机 AutoCAD 的 PDF 驱动 pdfplot*.hdi（优先 pdfplot11.hdi=AutoCAD 2014）。</summary>
        public static string FindPdfPlotDriver()
        {
            List<string> roots = new List<string>();
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine
                    .OpenSubKey(@"SOFTWARE\Autodesk\AutoCAD\R19.1"))
                {
                    if (k != null)
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            using (Microsoft.Win32.RegistryKey sk = k.OpenSubKey(sub))
                            {
                                if (sk == null) continue;
                                object loc = sk.GetValue("AcadLocation");
                                if (loc != null && loc.ToString().Length > 0) roots.Add(loc.ToString());
                            }
                        }
                }
            }
            catch { }
            try
            {
                string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                if (!string.IsNullOrEmpty(exe)) roots.Add(Path.GetDirectoryName(exe));
            }
            catch { }
            foreach (string r in roots)
            {
                if (string.IsNullOrEmpty(r)) continue;
                string drv = Path.Combine(r, "drv");
                if (!Directory.Exists(drv)) continue;
                string cand = Path.Combine(drv, "pdfplot11.hdi");
                if (File.Exists(cand)) return cand;
                try
                {
                    string[] any = Directory.GetFiles(drv, "pdfplot*.hdi");
                    if (any.Length > 0) return any[0];
                }
                catch { }
            }
            return "";
        }

        /// <summary>
        /// v4.0.12：部署自带的 PDF 介质表（K_PDF.pmp + K_PDF.pc3，KB_ 前缀介质）。
        ///   · 驱动锁 DWG To PDF（pdfplot*.hdi），PC3 指向同目录 K_PDF.pmp；
        ///   · 标准 A4~A0 横竖 + A2/A1/A3 加长四档 + A0 加长 1/8 步进八档，介质=标称+2mm、内缩 1mm；
        ///   · extraNominalPairs（标称宽,高 成对）：本次需要的自定义尺寸，新尺寸追加一条，同尺寸复用；
        ///   · 不覆盖别的文件；自己的文件有变化才备份后重写；设备要等 AutoCAD 重启后才会出现在设备列表里。
        /// </summary>
        public static bool EnsureKbPdfDevice(IList<double> extraNominalPairs, out string err)
        {
            err = "";
            string driver = FindPdfPlotDriver();
            if (string.IsNullOrEmpty(driver))
            {
                err = "找不到 AutoCAD 的 PDF 驱动（pdfplot*.hdi），无法生成 PDF 介质表";
                return false;
            }
            List<string> dirs = GetPlotterDirs();
            if (dirs.Count == 0)
            {
                err = "找不到 AutoCAD 的 Plotters 目录";
                return false;
            }
            bool any = false;
            foreach (string d in dirs)
            {
                string e;
                if (PdfMediaTable.Deploy(d, driver, extraNominalPairs, out e))
                {
                    any = true;
                    Logger.Info("PDF 介质表已部署：" + Path.Combine(d, PdfMediaTable.Pc3FileName)
                              + "（KB_ 介质 " + PdfMediaTable.LoadEntries(Path.Combine(d, PdfMediaTable.PmpFileName)).Count + " 条）");
                }
                else Logger.Warn("PDF 介质表部署失败：" + d + "：" + e);
            }
            if (any) PaperMatcher.InvalidateCache();
            else err = "Plotters 目录不可写";
            return any;
        }

        /// <summary>v4.0.12：卸载时清掉我们部署的 K_PDF.pc3 / K_PDF.pmp（别家的同名文件不动）。</summary>
        public static int RemoveKbPdfDevice()
        {
            int n = 0;
            foreach (string d in GetPlotterDirs())
            {
                try
                {
                    string pc3 = Path.Combine(d, PdfMediaTable.Pc3FileName);
                    string pmp = Path.Combine(d, PdfMediaTable.PmpFileName);
                    bool ours = (File.Exists(pmp) && PdfMediaTable.IsOurPmp(File.ReadAllText(pmp, Encoding.GetEncoding(28591))))
                             || (File.Exists(pc3) && PdfMediaTable.IsOurPc3(File.ReadAllText(pc3, Encoding.GetEncoding(28591))));
                    if (!ours) continue;
                    n += PdfMediaTable.RemoveDeployed(d);
                }
                catch { }
            }
            return n;
        }

        public static int CheckCoreMedia(string device)
        {
            if (string.IsNullOrEmpty(device)) return -1;
            try
            {
                List<MediaInfo> list = PaperMatcher.ListMedia(device);
                if (list == null || list.Count == 0) return -1;
                double[][] need = new double[][]
                {
                    new double[] { 210, 297 },    // A4
                    new double[] { 297, 420 },    // A3
                    new double[] { 420, 594 },    // A2
                    new double[] { 594, 841 },    // A1
                    new double[] { 841, 1189 }    // A0
                };
                foreach (double[] n in need)
                {
                    bool hit = false;
                    foreach (MediaInfo m in list)
                    {
                        bool ok = (Math.Abs(m.WidthMm - n[0]) <= 2 && Math.Abs(m.HeightMm - n[1]) <= 2)
                               || (Math.Abs(m.WidthMm - n[1]) <= 2 && Math.Abs(m.HeightMm - n[0]) <= 2);
                        if (ok) { hit = true; break; }
                    }
                    if (!hit)
                    {
                        Logger.Info("PC3「" + device + "」缺 " + n[0].ToString("0") + "×" + n[1].ToString("0") + " 介质");
                        return 0;
                    }
                }
                return 1;
            }
            catch (Exception ex)
            {
                Logger.Verbose("校验 PC3 介质失败（按无法判断处理，不覆盖）：" + ex.Message);
                return -1;
            }
        }

        /// <summary>
        /// 按名称找 PC3。
        /// ★ 2026-12-12 真机：绝不能把「导出 PDF」交给系统打印机（只有 A4，A1/A0 全失败）。
        ///   顺序：用户指定且不是系统打印机 → DWG To PDF → 其它 Autodesk 虚拟设备 → 用户指定（保底）。
        /// </summary>
        public static string ResolvePdfDevice(string preferred)
        {
            List<string> devices = GetPlotDevices();
            // ★ v4.0.12：默认优先用自带介质表的 K_PDF.pc3（KB_ 预置标准+加长介质，按档直配不跳级）。
            //   只有用户明确指定了别的设备（且不是默认的 DWG To PDF.pc3）才尊重用户选择。
            bool userPickedOther = !string.IsNullOrWhiteSpace(preferred)
                && preferred.IndexOf("DWG To PDF", StringComparison.OrdinalIgnoreCase) < 0
                && preferred.IndexOf("K_PDF", StringComparison.OrdinalIgnoreCase) < 0
                && !IsSystemPrinterDevice(preferred);
            if (!userPickedOther)
            {
                foreach (string d in devices)
                    if (string.Equals(d, PdfMediaTable.Pc3FileName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(d, "K_PDF", StringComparison.OrdinalIgnoreCase)) return d;
            }
            bool preferredUsable = !string.IsNullOrWhiteSpace(preferred) && !IsSystemPrinterDevice(preferred);
            if (preferredUsable)
                foreach (string d in devices)
                    if (string.Equals(d, preferred, StringComparison.OrdinalIgnoreCase)) return d;
            foreach (string d in devices)
                if (d.IndexOf("DWG To PDF", StringComparison.OrdinalIgnoreCase) >= 0) return d;
            foreach (string d in devices)
                if (!IsSystemPrinterDevice(d) && d.IndexOf("PDF", StringComparison.OrdinalIgnoreCase) >= 0) return d;
            // 实在没有 PDF 设备：返回用户指定值，让上层给出「请安装 DWG To PDF」的明确提示，
            // 而不是静默退到系统打印机再逐张失败。
            return preferred;
        }
        #endregion

        #region ---- 小工具 ----
        public static string SafeFileName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.Replace('/', '_').Replace('\\', '_').Replace(':', '_')
                 .Replace('*', '_').Replace('?', '_').Replace('"', '_')
                 .Replace('<', '_').Replace('>', '_').Replace('|', '_');
            s = s.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim().TrimEnd('.');
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            return s;
        }

        /// <summary>避免同名覆盖：foo.pdf → foo(2).pdf …</summary>
        public static string UniquePath(string fullPath)
        {
            if (!File.Exists(fullPath)) return fullPath;
            if (GlobalConfig.Current.OverwriteExisting) return fullPath;
            string dir = Path.GetDirectoryName(fullPath);
            string name = Path.GetFileNameWithoutExtension(fullPath);
            string ext = Path.GetExtension(fullPath);
            for (int i = 2; i < 10000; i++)
            {
                string p = Path.Combine(dir, name + "(" + i + ")" + ext);
                if (!File.Exists(p)) return p;
            }
            return Path.Combine(dir, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ext);
        }
        #endregion
    }
}
