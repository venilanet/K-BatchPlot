using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace MPlot
{
    /// <summary>批打队列里的一张图。图框型和通用型共用这一个结构。</summary>
    public sealed class SheetItem
    {
        public int Seq { get; set; }                 // 扫描顺序
        public int Index { get; set; }               // 排序后的目录序号
        public string BlockName { get; set; }
        public FrameEntry Config { get; set; }
        public ObjectId BlockId { get; set; }
        public ObjectId LayoutId { get; set; }
        public string LayoutName { get; set; }

        public Extents2d WindowWcs { get; set; }
        public Extents2d WindowDcs { get; set; }
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }
        public bool Rotated { get; set; }
        /// <summary>★ v4.0.8 实测基准：模型空间里的图框外框宽高（块局部盒 × 插入比例，mm，不含旋转失真）。</summary>
        public double ModelWMm { get; set; }
        public double ModelHMm { get; set; }
        /// <summary>块定义局部外框宽高（mm），即纸面原始尺寸（未乘插入比例）。</summary>
        public double BlockWMm { get; set; }
        public double BlockHMm { get; set; }
        /// <summary>块参照插入比例（绝对值，X/Y）。</summary>
        public double InsertScaleX { get; set; }
        public double InsertScaleY { get; set; }
        /// <summary>★ v4.0.8：用户在清单里手工指定过纸张（预设或自定义尺寸）。
        /// 为 true 时以用户填的尺寸为目标，不再被实测自动基准覆盖；换行重扫时按新识别重建。</summary>
        public bool PaperManualOverride { get; set; }

        public string DrawNo { get; set; }
        public string Title { get; set; }
        public string Rev { get; set; }
        public string MetaSource { get; set; }
        /// <summary>★ v4.0.13：扫描时读到的原始图号/图名（清单「写入图框」只写与原始值不同的字段，
        /// 回读图上当前值也拿它比对；写入成功后同步为新值）。</summary>
        public string OriginalDrawNo { get; set; }
        public string OriginalTitle { get; set; }
        /// <summary>★ v4.0.15：扫描时定位到的图号/图名文字位置；缺 TAG 写单行文字兜底时优先落回这里。</summary>
        public Point3d? DrawNoPos { get; set; }
        public Point3d? TitlePos { get; set; }

        public string FileStem { get; set; }
        public string PdfPath { get; set; }
        public bool Plotted { get; set; }
        public bool IsGeneralLayout { get; set; }
        public string Error { get; set; }
        /// <summary>本张图纸的独立导出状态（待导出 / 正在导出 / 成功 / 失败 / 已跳过）。</summary>
        public SheetStatus Status { get; set; }
        /// <summary>目标 PDF 已存在时用户明确选了「覆盖」才为 true；默认 false，绝不悄悄覆盖。</summary>
        public bool AllowOverwrite { get; set; }
        /// <summary>
        /// ★ P0-13：用户做「跳过/覆盖」决定时对应的目标 PDF 路径（不含扩展名的完整路径）。
        /// 旧实现只写 AllowOverwrite / Status=Skipped 就再也不复位：回清单改文件名或改纸张后，
        /// 仍静默跳过或仍无条件覆盖另一个既有文件。现在决定绑定当时的目标路径，
        /// 路径一变就清除决定，由下一次预检重新询问。
        /// </summary>
        public string DecisionTarget { get; set; }
        /// <summary>本次任务里本张图纸的临时 PDF 路径（任务临时目录内），成功后才移到最终文件名。</summary>
        public string TempPdfPath { get; set; }
        public Point3d Center { get; set; }
        /// <summary>本张纸张是按实测尺寸自动识别的（库内纸张对不上时自动纠正），不是照抄库内配置。</summary>
        public bool PaperAutoDetected { get; set; }
        /// <summary>★ v4.0.11：本张纸张仍沿用图框库里存过的条目（用户手动校准/存为默认后的纸张）。
        /// 块定义已把比例画进去（尺寸 &gt;5000mm）时，库纸张优先于「默认 1:100」猜测。</summary>
        public bool PaperFromLibrary { get; set; }
        /// <summary>本张图号/图名的位置是自动定位到的（属性位置或标题栏文字位置）。</summary>
        public bool PosAutoDetected { get; set; }
        /// <summary>
        /// ★ 第三批：本张图框的块名不在图框库里，是靠「像图框」判据自动收进来的。
        /// 清单里必须标红提醒（可能误收设备块/家具块），用户删行即可。
        /// </summary>
        public bool UnknownFrame { get; set; }
        /// <summary>
        /// ★ 第二轮：这一行的图号/图名是用户在清单里手工改过的。
        /// 「定位图名/图号」批量重读同块名行时必须跳过这些行，绝不覆盖人工输入。
        /// </summary>
        public bool ManualDrawNo { get; set; }
        public bool ManualTitle { get; set; }
        /// <summary>
        /// ★ v4.0.2：这一行的打印比例是用户在清单里显式手填锁定的（如把自动识别的
        /// 1:30.0715 改成 1:20）。与 ManualDrawNo/ManualTitle 同款语义：
        /// 自动识别模式下 HasManualDen 只认这个标记，刷新/重读/重扫一律不清、不覆盖；
        /// 只有用户点「恢复自动比例」才清掉并回到自动反算。手动比例模式下此标记不影响
        /// 原有 Config.ScaleDenominator 行为（那条路径本来就以配置为准）。
        /// </summary>
        public bool ManualScale { get; set; }
        /// <summary>★ 第三批：通用型的布局标签顺序（Layout.TabOrder），出图顺序按它排而不是按名字。</summary>
        public int LayoutTabOrder { get; set; }
    }

    /// <summary>手动框选的一个打印范围及其识别到的图号/图名，供批量打印使用。</summary>
    public sealed class ManualPickItem
    {
        public Extents2d WindowWcs { get; set; }
        public string DrawNo { get; set; }
        public string Title { get; set; }
        public string Rev { get; set; }
        public string FileStem { get; set; }
        public string MetaSource { get; set; }
        public ManualPickItem()
        {
            DrawNo = ""; Title = ""; Rev = ""; FileStem = ""; MetaSource = "";
        }
    }

    public sealed class ScanResult
    {
        public List<SheetItem> Sheets { get; set; }
        public List<string> UnmatchedBlockNames { get; set; }
        public List<string> Warnings { get; set; }
        public ScanResult()
        {
            Sheets = new List<SheetItem>();
            UnmatchedBlockNames = new List<string>();
            Warnings = new List<string>();
        }
    }

    /// <summary>
    /// 扫描模型空间（可选布局）里的图框，匹配图框库，产出批打队列。
    /// 覆盖：普通块 / 动态块 / 同块多实例 / 旋转图框 / 嵌套图框去重 /
    ///       图框不是块而是普通闭合矩形的老图 / 未录入块名提示。
    /// 每张图单独 Clone 一份图框配置：纸张按实测尺寸自动识别（库内纸张对不上时纠正，
    /// 标准幅面进预设、非标尺寸进自定义），图名/图号位置自动学习锚点；
    /// 库内原条目不动，手动点取校准（区域/锚点/Tag）优先级最高。
    /// </summary>
    public static class FrameScanner
    {
        /// <summary>
        /// 同批扫描内学到的锚点：某块名图框的图号/图名归一化位置（相对图框外框 0~1）。
        /// 第一张同名图框读到位置后记下来，后续同名图框直接按位置读，不用再打分猜。
        /// 只在当次扫描内有效，不写回图框库；要固化进库仍用「点取图号/图名范围」人工点选确认。
        /// </summary>
        private sealed class LearnedAnchor
        {
            public bool HasDn; public double DnX; public double DnY;
            public bool HasTt; public double TtX; public double TtY;
        }

        /// <summary>一次扫描的共享状态：全图路径与直达路径共用，避免两套建行逻辑分叉。</summary>
        private sealed class ScanCtx
        {
            public Transaction Tr;
            public Database Db;
            public FrameLibrary Lib;
            public GlobalConfig Cfg;
            public ScanResult Res;
            public double MmPerUnit;
            public double MarginUnits;
            public List<Extents2d> Regions;
            public HashSet<ObjectId> ExactIds;
            public HashSet<string> Unmatched;
            public HashSet<string> AbnormalBlocks;
            public Dictionary<string, LearnedAnchor> LearnedAnchors;
            public Dictionary<ObjectId, Extents3d> DefCache;
            public int Seq;
            public long FindMs;
            public bool FindMarked;
            public System.Diagnostics.Stopwatch SwFind;
            public System.Diagnostics.Stopwatch SwRead;
        }
        /// <summary>
        /// 一张图框的几何上下文（P0-6：锚点/区域必须按块局部坐标换算，不能用轴对齐包围盒近似）。
        ///
        /// 旧实现把锚点存成「相对 WCS 轴对齐包围盒的归一化坐标」，应用时只做 x0 + anchorX * fw：
        ///   · 图框旋转 90° → 标题栏换到另一个角，锚点指错位置；
        ///   · 任意角度旋转 → 轴对齐包围盒宽高失真，锚点与纸张同时错；
        ///   · 镜像（负比例）→ 旧代码还把负比例改成 1，方向信息彻底丢失。
        /// 现在锚点一律相对「块定义局部包围盒」归一化，换算走 BlockTransform，
        /// 录入走逆变换——旋转、镜像、任意角度都正确。
        /// </summary>
        public sealed class FrameGeom
        {
            /// <summary>轴对齐 WCS 包围盒：打印窗口仍然用它（外框标准、绝不外扩）。</summary>
            public Extents2d Wcs;
            /// <summary>块定义局部包围盒（未变换）。</summary>
            public Extents3d LocalBox;
            /// <summary>局部 → WCS 的块变换。</summary>
            public Matrix3d ToWcs;
            public bool HasTransform;
            public bool RotatedOrMirrored;

            /// <summary>局部包围盒归一化点 → WCS 点。</summary>
            public Point3d LocalNormToWcs(double nx, double ny)
            {
                double lw = LocalBox.MaxPoint.X - LocalBox.MinPoint.X;
                double lh = LocalBox.MaxPoint.Y - LocalBox.MinPoint.Y;
                if (lw <= 0 || lh <= 0) return new Point3d(Wcs.MinPoint.X, Wcs.MinPoint.Y, 0);
                Point3d local = new Point3d(LocalBox.MinPoint.X + nx * lw, LocalBox.MinPoint.Y + ny * lh, 0);
                if (!HasTransform) return local;
                try { return local.TransformBy(ToWcs); }
                catch { return local; }
            }

            /// <summary>局部包围盒归一化矩形 → WCS 轴对齐包围盒（旋转后取包络）。</summary>
            public Extents2d LocalNormRectToWcs(double x0, double y0, double x1, double y1)
            {
                Point3d a = LocalNormToWcs(x0, y0), b = LocalNormToWcs(x1, y1);
                return new Extents2d(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
                                     Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
            }

            /// <summary>WCS 点 → 局部包围盒归一化坐标（录入时用，逆变换）。</summary>
            public bool WcsToLocalNorm(Point3d p, out double nx, out double ny)
            {
                nx = 0; ny = 0;
                double lw = LocalBox.MaxPoint.X - LocalBox.MinPoint.X;
                double lh = LocalBox.MaxPoint.Y - LocalBox.MinPoint.Y;
                if (lw <= 0 || lh <= 0) return false;
                Point3d local = p;
                if (HasTransform)
                {
                    try { local = p.TransformBy(ToWcs.Inverse()); }
                    catch { return false; }
                }
                nx = (local.X - LocalBox.MinPoint.X) / lw;
                ny = (local.Y - LocalBox.MinPoint.Y) / lh;
                return true;
            }
        }

        /// <summary>构建一张图框的几何上下文（Scan / 点选 / 录入共用）。</summary>
        public static FrameGeom BuildGeom(BlockReference br, Transaction tr, Extents2d wcs)
        {
            return BuildGeom(br, tr, wcs, null);
        }

        /// <summary>★ v4.0.23：带单次扫描内块定义包围盒缓存的版本。
        /// 同一张图框在 FrameExtentsEx 里刚算过定义包围盒，这里直接复用，不再二次遍历块定义；
        /// 缓存只挂在单次扫描上下文（或单次选择事务）里，绝不跨命令，块定义修改后下次重新算。</summary>
        public static FrameGeom BuildGeom(BlockReference br, Transaction tr, Extents2d wcs,
                                          Dictionary<ObjectId, Extents3d> defCache)
        {
            FrameGeom g = new FrameGeom();
            g.Wcs = wcs;
            g.LocalBox = new Extents3d(new Point3d(0, 0, 0), new Point3d(1, 1, 0));
            if (br == null || tr == null) return g;
            try
            {
                g.ToWcs = br.BlockTransform;
                g.HasTransform = true;
                g.RotatedOrMirrored = AcadUtil.IsRotatedOrMirrored(br);
            }
            catch { g.HasTransform = false; }
            try
            {
                // 局部包围盒：按「当前求值后的定义」里真实显示的实体算（P0-5 同源）
                ObjectId defId = AcadUtil.EvaluatedDefinitionId(br);
                if (!defId.IsNull)
                {
                    Extents3d cached;
                    if (defCache != null && defCache.TryGetValue(defId, out cached))
                    {
                        g.LocalBox = cached;
                        return g;
                    }
                    BlockTableRecord def = tr.GetObject(defId, OpenMode.ForRead) as BlockTableRecord;
                    if (def != null)
                    {
                        double minX = double.MaxValue, minY = double.MaxValue;
                        double maxX = double.MinValue, maxY = double.MinValue;
                        bool any = false;
                        foreach (ObjectId id in def)
                        {
                            Entity e = tr.GetObject(id, OpenMode.ForRead) as Entity;
                            if (e == null || e is AttributeDefinition) continue;
                            if (!AcadUtil.IsEntityDisplayed(e, tr)) continue;
                            Extents3d? ex = AcadUtil.TryExtents(e);
                            if (ex == null) continue;
                            Extents3d v = ex.Value;
                            minX = Math.Min(minX, v.MinPoint.X); minY = Math.Min(minY, v.MinPoint.Y);
                            maxX = Math.Max(maxX, v.MaxPoint.X); maxY = Math.Max(maxY, v.MaxPoint.Y);
                            any = true;
                        }
                        if (any)
                        {
                            g.LocalBox = new Extents3d(new Point3d(minX, minY, 0), new Point3d(maxX, maxY, 0));
                            if (defCache != null) defCache[defId] = g.LocalBox;
                        }
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("构建图框几何上下文失败：" + ex.Message); }
            return g;
        }

        /// <summary>
        /// 区域/锚点细化（Scan 与点选图框共用）：若图框库里点取过图号/图名范围或锚点，
        /// 按每张图框的实际几何换算出 WCS 区域/锚点读当前图的文字。区域/锚点读取优先于
        /// 属性读取（位置是用户明确指定的），仍读不到才保留属性值。人工锚点来源标「点选确认」，
        /// 本批学到的锚点标「自动定位」。dnAnchorManual / ttAnchorManual 表示锚点是否来自
        /// 图框库人工点取（是则永远优先，否则是本批学到的，在属性已读到像样值时不覆盖）。
        ///
        /// ★ P0-6：换算一律走 FrameGeom（块局部坐标 + BlockTransform），不再用轴对齐包围盒近似。
        ///   AnchorSpace=0 的存量条目（按旧语义录入）在旋转/镜像图框上不做换算——
        ///   宁可退回属性/标题栏，也不用数学上错误的锚点读出错图号。
        /// </summary>
        internal static void ApplyRegionAnchor(FrameEntry fc, FrameGeom geom, SheetMeta meta,
                                               bool dnAnchorManual, bool ttAnchorManual)
        {
            if (fc == null || meta == null || geom == null) return;
            if (!fc.HasDrawNoRegion && !fc.HasTitleRegion && !fc.HasDnAnchor && !fc.HasTtAnchor) return;
            double fw = geom.Wcs.MaxPoint.X - geom.Wcs.MinPoint.X;
            double fh = geom.Wcs.MaxPoint.Y - geom.Wcs.MinPoint.Y;
            if (fw <= 0 || fh <= 0) return;
            // 旧语义锚点 + 旋转/镜像图框 = 数学上不可用，直接放弃锚点与区域
            bool legacy = fc.AnchorSpace == 0;
            if (legacy && geom.RotatedOrMirrored)
            {
                Logger.Verbose("锚点跳过：旧版按轴对齐包围盒录入的锚点，在旋转/镜像图框上不可用，退回属性/标题栏。");
                return;
            }
            string attrDn = meta.DrawNo ?? "", attrTt = meta.Title ?? "";
            // 图号：优先按锚点找最近文字（最准），读不到再回退到区域内打分猜。
            if (fc.HasDrawNoRegion || fc.HasDnAnchor)
            {
                string v = "";
                bool fromAnchor = false;
                if (fc.HasDnAnchor)
                {
                    Point3d ap = AnchorPointWcs(fc, geom, true);
                    // 容差按图框实际尺寸算（相对量），不再用「+50 图纸单位」这种绝对值：
                    // 单位是米或 1:1 插入时 50 个单位能覆盖半张图，锚点形同虚设（审计 P1）。
                    double tol = fc.HasDrawNoRegion
                        ? Math.Max(fc.DnX1 - fc.DnX0, fc.DnY1 - fc.DnY0) * Math.Max(fw, fh) * 1.5
                        : Math.Max(fw, fh) * 0.03;
                    if (tol <= 0) tol = Math.Max(fw, fh) * 0.03;
                    double nearestDist;
                    v = AttrReader.ReadAtNearestDetailed(ap.X, ap.Y, tol, true, out nearestDist);
                    // 锚点离最近文字太远 → 同名图块在另一张图里标题栏布局变了，
                    // 锚点已失效：不信任读到的值，清空后走区域/属性回退。
                    if (!string.IsNullOrEmpty(v) && nearestDist > tol * 0.25)
                    {
                        Logger.Verbose("锚点失效：图号锚点离最近文字 "
                            + nearestDist.ToString("0") + "（容差 " + tol.ToString("0")
                            + "），疑似布局变化，读到的 " + v + " 作废。");
                        v = "";
                    }
                    // 本批学到的锚点（自动定位）只是上一张的位置推测：属性路径已经读到
                    // 像样的图号时不覆盖，只在属性没读到或读到的不像图号时补位。
                    // 人工点取的锚点（点选确认）永远优先，不受这条限制。
                    else if (!string.IsNullOrEmpty(v) && !dnAnchorManual
                        && AttrReader.LooksLikeDrawNo(meta.DrawNo))
                    {
                        Logger.Verbose("锚点跳过：自动定位读到 " + v + "，属性已读到 "
                            + meta.DrawNo + "，保留属性值。");
                        v = "";
                    }
                    // 单字不可能是真图号（属性路径已有同样规则）："J" 这类碎片不覆盖已读值，
                    // 且要把 v 清空，让后面的区域读值还有机会跑，而不是被碎片堵住。
                    if (!string.IsNullOrEmpty(v) && v.Trim().Length < 2) v = "";
                    fromAnchor = !string.IsNullOrEmpty(v);
                }
                if (string.IsNullOrEmpty(v) && fc.HasDrawNoRegion)
                {
                    Extents2d r = RegionWcs(fc, geom, true);
                    v = AttrReader.ReadRegionValue(r, "drawno");
                    if (!string.IsNullOrEmpty(v) && v.Trim().Length < 2) v = "";
                }
                if (!string.IsNullOrEmpty(v))
                {
                    meta.DrawNo = v;
                    meta.Source = fromAnchor
                        ? (dnAnchorManual ? "点选确认" : "自动定位")
                        : (fc.HasDrawNoRegion ? "点选确认" : meta.Source);
                    if (fromAnchor)
                    {
                        Point3d ap = AnchorPointWcs(fc, geom, true);
                        meta.DrawNoPos = new Point3d(ap.X, ap.Y, 0);
                        meta.DrawNoFrom = "锚点";
                    }
                    else if (fc.HasDrawNoRegion)
                        meta.DrawNoPos = null; // 区域打分猜的，位置不确定，不拿来学习锚点
                }
            }
            // 图名：同样优先锚点
            if (fc.HasTitleRegion || fc.HasTtAnchor)
            {
                string v = "";
                bool fromAnchor = false;
                if (fc.HasTtAnchor)
                {
                    Point3d ap = AnchorPointWcs(fc, geom, false);
                    double tol = fc.HasTitleRegion
                        ? Math.Max(fc.TtX1 - fc.TtX0, fc.TtY1 - fc.TtY0) * Math.Max(fw, fh) * 1.5
                        : Math.Max(fw, fh) * 0.03;
                    if (tol <= 0) tol = Math.Max(fw, fh) * 0.03;
                    double nearestDist;
                    v = AttrReader.ReadAtNearestDetailed(ap.X, ap.Y, tol, false, out nearestDist);
                    // 同图号锚点：离得太远说明布局变了，不信任；自动定位的锚点在
                    // 属性已读到像样图名时不覆盖（"26-56" 这类设计号当图名只有 3 分）。
                    if (!string.IsNullOrEmpty(v) && nearestDist > tol * 0.25)
                    {
                        Logger.Verbose("锚点失效：图名锚点离最近文字 "
                            + nearestDist.ToString("0") + "（容差 " + tol.ToString("0")
                            + "），疑似布局变化，读到的 " + v + " 作废。");
                        v = "";
                    }
                    else if (!string.IsNullOrEmpty(v) && !ttAnchorManual
                        && AttrReader.LooksLikeTitle(meta.Title))
                    {
                        Logger.Verbose("锚点跳过：自动定位读到 " + v + "，属性已读到 "
                            + meta.Title + "，保留属性值。");
                        v = "";
                    }
                    // 单字不可能是真图名：同图号，碎片不覆盖、且清空后让区域回退能跑。
                    if (!string.IsNullOrEmpty(v) && v.Trim().Length < 2) v = "";
                    fromAnchor = !string.IsNullOrEmpty(v);
                }
                if (string.IsNullOrEmpty(v) && fc.HasTitleRegion)
                {
                    Extents2d r = RegionWcs(fc, geom, false);
                    v = AttrReader.ReadRegionValue(r, "title");
                    if (!string.IsNullOrEmpty(v) && v.Trim().Length < 2) v = "";
                }
                if (!string.IsNullOrEmpty(v))
                {
                    meta.Title = v;
                    meta.Source = fromAnchor
                        ? (ttAnchorManual ? "点选确认" : "自动定位")
                        : (fc.HasTitleRegion ? "点选确认" : meta.Source);
                    if (fromAnchor)
                    {
                        Point3d ap = AnchorPointWcs(fc, geom, false);
                        meta.TitlePos = new Point3d(ap.X, ap.Y, 0);
                        meta.TitleFrom = "锚点";
                    }
                    else if (fc.HasTitleRegion)
                        meta.TitlePos = null;
                }
            }
            // ★ v4.0.18：缺 TAG / 非块图框写单行文字的落点兜底。
            //   标题栏的图号/图名格常常本来就是空的（等着用户填）——空则锚点处读不到文字，
            //   旧逻辑只在「读到值」时才记 DrawNoPos/TitlePos，于是空格的落点被丢掉，
            //   写入时 AddFallbackText 拿不到 preferred，文字就掉到图框角落，视觉上「标题栏仍空」。
            //   锚点（用户点选或从同批学到）本身就是标题栏格坐标，只要配置有效就应作为写入落点。
            if (!meta.DrawNoPos.HasValue && fc.HasDnAnchor)
            {
                Point3d ap = AnchorPointWcs(fc, geom, true);
                meta.DrawNoPos = new Point3d(ap.X, ap.Y, ap.Z);
            }
            if (!meta.TitlePos.HasValue && fc.HasTtAnchor)
            {
                Point3d ap = AnchorPointWcs(fc, geom, false);
                meta.TitlePos = new Point3d(ap.X, ap.Y, ap.Z);
            }
            Logger.Verbose("图号细化：属性图号=" + attrDn + " 最终图号=" + meta.DrawNo
                + "；属性图名=" + attrTt + " 最终图名=" + meta.Title + "；来源=" + meta.Source);
        }

        /// <summary>
        /// 锚点归一化坐标 → WCS 点。
        /// AnchorSpace=1（新语义）：相对块定义局部包围盒，走 BlockTransform，旋转/镜像都正确。
        /// AnchorSpace=0（存量旧数据）：相对 WCS 轴对齐包围盒——只在非旋转非镜像图框上数学成立，
        /// 调用方（ApplyRegionAnchor）已保证那种情况不会走到这里。
        /// </summary>
        internal static Point3d AnchorPointWcs(FrameEntry fc, FrameGeom geom, bool drawNo)
        {
            double ax = drawNo ? fc.DnAnchorX : fc.TtAnchorX;
            double ay = drawNo ? fc.DnAnchorY : fc.TtAnchorY;
            if (fc.AnchorSpace != 0 && geom != null) return geom.LocalNormToWcs(ax, ay);
            double x0 = geom.Wcs.MinPoint.X, y0 = geom.Wcs.MinPoint.Y;
            double fw = geom.Wcs.MaxPoint.X - x0, fh = geom.Wcs.MaxPoint.Y - y0;
            return new Point3d(x0 + ax * fw, y0 + ay * fh, 0);
        }

        /// <summary>区域归一化坐标 → WCS 矩形（语义同 AnchorPointWcs）。</summary>
        internal static Extents2d RegionWcs(FrameEntry fc, FrameGeom geom, bool drawNo)
        {
            double x0 = drawNo ? fc.DnX0 : fc.TtX0, y0 = drawNo ? fc.DnY0 : fc.TtY0;
            double x1 = drawNo ? fc.DnX1 : fc.TtX1, y1 = drawNo ? fc.DnY1 : fc.TtY1;
            if (fc.AnchorSpace != 0 && geom != null) return geom.LocalNormRectToWcs(x0, y0, x1, y1);
            double ox = geom.Wcs.MinPoint.X, oy = geom.Wcs.MinPoint.Y;
            double fw = geom.Wcs.MaxPoint.X - ox, fh = geom.Wcs.MaxPoint.Y - oy;
            return new Extents2d(ox + x0 * fw, oy + y0 * fh, ox + x1 * fw, oy + y1 * fh);
        }
        public static ScanResult Scan(Database db, FrameLibrary lib, GlobalConfig cfg)
        {
            return Scan(db, lib, cfg, null);
        }

        /// <summary>regions：用户框选的范围（MP_FRAME 框选定范围）；只扫框内图框，
        /// 框外在算包围盒、读文字之前就跳过。null/空 = 全图扫描。
        /// ★ 文字缓存的武装/解除用 try/finally 包住：旧实现中途抛异常会把旧缓存留在静态字段里，
        ///   下一次扫描读到上一张图的文字（审计 P1）。</summary>
        public static ScanResult Scan(Database db, FrameLibrary lib, GlobalConfig cfg, List<Extents2d> regions)
        {
            return Scan(db, lib, cfg, regions, null);
        }

        /// <summary>
        /// ★ v3.2.2：exactIds = 用户「亲手点选」的图框块，这些块无条件收进清单，不参与交叠比过滤。
        ///   原因（MUSE 复核指出、代码核实成立）：点选按块外框取范围，扫描按图框包围盒算窗口；
        ///   动态块 / 嵌套块 / 块内含框外大注释时两者尺寸可能差很多，交叠比不足 50% 就被过滤，
        ///   表现为「明明点了却不在清单里」。点谁就收谁，才符合直觉。
        ///   框选（窗口选择）仍按交叠比过滤 —— 那是「圈一片」的合理语义。
        /// </summary>
        public static ScanResult Scan(Database db, FrameLibrary lib, GlobalConfig cfg, List<Extents2d> regions,
                                      HashSet<ObjectId> exactIds)
        {
            ScanResult res = new ScanResult();
            if (db == null || lib == null) return res;
            // ★ 第四轮：框选后只建框内文字缓存，不再为每个图框全图遍历文字。
            AttrReader.BeginTextCache(db, regions);
            try { return ScanCore(db, lib, cfg, regions, exactIds); }
            finally { AttrReader.EndTextCache(); }
        }

        /// <summary>句柄命中 = 用户亲点，跳过一切范围过滤。</summary>
        private static bool IsExact(ObjectId id, HashSet<ObjectId> exactIds)
        {
            return exactIds != null && !id.IsNull && exactIds.Contains(id);
        }

        /// <summary>第四轮：给命令行计时输出用的两段细分（找图框 / 读图号图名）。只读统计，不影响结果。</summary>
        public static string LastPhaseTimings = "";

        /// <summary>
        /// 一张图框块 → 清单行。全图/区域路径与选择集直达路径共用，识别行为完全一致；
        /// 区别只在「枚举哪些 ObjectId」，不在「怎么建行」。
        /// </summary>
        private static void ProcessOneBlock(ScanCtx ctx, ObjectId id, BlockReference br,
                                            BlockTableRecord btr, string layoutName)
        {
            try
            {
            // ★ 本插件自己画在图上的编号标记（旧版本写进数据库的残留）绝不能当图框扫进来
            if (IsOverlayEntity(br)) return;

            string name = AcadUtil.EffectiveBlockName(br, ctx.Tr);
            FrameEntry f = FindConfig(ctx.Lib, name);
            bool unknownFrame = false;
            if (f == null)
            {
                if (!string.IsNullOrEmpty(name)) ctx.Unmatched.Add(name);
                // ★ 第三批「没录入也能先用」：未录入的块不再一律跳过。
                //   开启 AutoRecognizeUnknownFrames 时先建临时条目（不入库），
                //   后面用 LooksLikeFrame 判「像不像图框」，像才收进清单。
                if (!ctx.Cfg.AutoRecognizeUnknownFrames || string.IsNullOrEmpty(name)) return;
                unknownFrame = true;
                f = new FrameEntry { BlockName = name, Paper = null };
            }

            // 外部参照里的图框默认不收
            if (!ctx.Cfg.ScanXrefFrames && IsFromXref(br, ctx.Tr)) return;

            // 框选预过滤：框外的图框直接跳过，不算包围盒、不读文字
            // （以前是全图扫完再筛，框选不省时间；大图上这是卡顿主因之一）。
            // ★ 判据由「图框中心是否在框内」改为「交叠面积占图框面积的比例」：
            //   框住 80% 但不含中心会漏选，中心在框内而大半在框外会误选（审计 P1）。
            // ★ v3.2.2：用户亲点的块（ctx.ExactIds）不过滤，点谁就收谁。
            if (ctx.Regions != null && ctx.Regions.Count > 0 && !IsExact(br.ObjectId, ctx.ExactIds))
            {
                Extents3d? rough = AcadUtil.TryExtents(br);
                if (rough.HasValue)
                {
                    Extents2d rr = new Extents2d(rough.Value.MinPoint.X, rough.Value.MinPoint.Y,
                                                rough.Value.MaxPoint.X, rough.Value.MaxPoint.Y);
                    if (!OverlapsAnyRegion(rr, ctx.Regions, ctx.Cfg.RegionOverlapRatio)) return;
                }
                // 粗范围取不到时不跳过，交给后面的精确过滤
            }

            AcadUtil.FrameExtentsInfo fex = AcadUtil.FrameExtentsEx(br, ctx.Tr, ctx.DefCache);
            if (fex == null)
            {
                ctx.Res.Warnings.Add("图框「" + name + "」无法取得包围盒，已跳过（可能是天正代理对象）");
                return;
            }
            string abnormalReason;
            bool boundaryAbnormal = AcadUtil.IsFrameBoundaryAbnormal(fex, br, out abnormalReason);
            if (boundaryAbnormal) ctx.AbnormalBlocks.Add(name);

            Extents3d e = fex.Extents;
            double x0 = e.MinPoint.X - ctx.MarginUnits, y0 = e.MinPoint.Y - ctx.MarginUnits;
            double x1 = e.MaxPoint.X + ctx.MarginUnits, y1 = e.MaxPoint.Y + ctx.MarginUnits;
            if (x1 - x0 <= 0 || y1 - y0 <= 0) return;

            Extents2d wcs = new Extents2d(x0, y0, x1, y1);
            double wMm = (x1 - x0) * ctx.MmPerUnit;
            double hMm = (y1 - y0) * ctx.MmPerUnit;

            // 几何上下文：锚点/区域换算必须走块局部坐标 + BlockTransform（P0-6）
            // ★ v4.0.23：复用本批扫描的块定义缓存，同一块定义不再二次遍历
            FrameGeom geom = BuildGeom(br, ctx.Tr, wcs, ctx.DefCache);

            // 每张图单独一份配置：纸张按「插入比例还原后的尺寸」自动识别，锚点按本批学习结果补齐。
            // 库内原条目不动；同一块名不同可见性/不同比例时，各张按各自还原尺寸出纸。
            // ★ P0-6：纸张由「块局部宽高 × abs(scaleX/scaleY)」得出，
            //   不再用旋转后的轴对齐包围盒（任意角度旋转时宽高失真，A1 会被认成自定义）。
            FrameEntry fc = f.Clone();
            bool paperAuto = false;
            Scale3d sc = AcadUtil.InsertionScale(br);
            double lwMm = (geom.LocalBox.MaxPoint.X - geom.LocalBox.MinPoint.X) * ctx.MmPerUnit;
            double lhMm = (geom.LocalBox.MaxPoint.Y - geom.LocalBox.MinPoint.Y) * ctx.MmPerUnit;
            double cw = lwMm > 0 ? lwMm * sc.X : wMm / sc.X;
            double ch = lhMm > 0 ? lhMm * sc.Y : hMm / sc.Y;
            // ★ v4.0.23：未录入块在「猜纸张 / 读属性文字」之前就判像不像图框。
            //   旧实现排在读属性之后：设备块/家具块也要把属性、标题栏文字全扫一遍才被丢掉。
            if (unknownFrame && !LooksLikeFrame(name, cw, ch)) return;
            // ★ v4.0.8：库纸张与「还原后的块定义纸面尺寸」比（旧实现拿含插入缩放的 cw/ch 去比 841×594，
            //   1:100 图框每次都被判不一致而重猜）。幅面名仅标签，容差 <2%（单边≤3mm）。
            double baseW = sc.X > 0 ? cw / sc.X : cw;
            double baseH = sc.Y > 0 ? ch / sc.Y : ch;
            if (fc.Paper == null || !PaperMatches(fc.Paper, baseW, baseH) || fc.Paper.IsCustom)
            {
                PaperSpec g = PaperPresets.GuessScaled(cw, ch, sc.X, sc.Y,
                    fc.Paper == null ? "" : fc.Paper.Preset);
                // ★ 第三批：库纸张为空（未录入 / 点选的未知块）时，自定义也必须接受——
                //   否则纸张留空、比例算不出、预检直接报错，「没录入也能先用」就不成立（审计 P1-9）。
                // ★ v4.0.12：已录入条目在「块定义纸面尺寸本身合理（10~5000mm）」时，任意加长/自定义
                //   也要覆盖库里的旧标准档——旧实现只认非自定义，库写 A1 时 A1+1/4（1051×594）
                //   对不上旧预设、GuessScaled 返回自定义，于是保留库 A1 → 后面按 A1 算成 1:125。
                //   只有块定义已含比例（还原后 >5000mm 的巨大自定义）才不覆盖库纸张。
                bool saneCustom = g != null && g.IsCustom
                    && g.WidthMm >= 10 && g.WidthMm <= 5000 && g.HeightMm >= 10 && g.HeightMm <= 5000;
                if (g != null && (!g.IsCustom || fc.Paper == null || saneCustom)) { fc.Paper = g; paperAuto = true; }
                // 猜不到标准幅面时保留库纸张；真正出纸尺寸由 PrintSizing 按实测外框算，不受标签影响。
            }
            // （未录入块的「像不像图框」判定已提前到 cw/ch 之后，读属性之前）
            bool dnAnchorManual = f.HasDnAnchor, ttAnchorManual = f.HasTtAnchor;
            // ★ 学习键加布局 + 纸张 + 方向 + 动态状态：旧实现只按块名记第一张，
            //   第一张错就带偏整批（审计 P1）。本批学到的锚点一律按局部坐标存（AnchorSpace=1）。
            string learnKey = name + "|" + (layoutName ?? "") + "|"
                + (fc.Paper == null ? "" : fc.Paper.Preset) + "|"
                + (geom.RotatedOrMirrored ? "R" : "N") + "|" + (br.IsDynamicBlock ? "D" : "S");
            LearnedAnchor learned;
            if (ctx.LearnedAnchors.TryGetValue(learnKey, out learned))
            {
                if (!fc.HasDnAnchor && learned.HasDn) { fc.DnAnchorX = learned.DnX; fc.DnAnchorY = learned.DnY; }
                if (!fc.HasTtAnchor && learned.HasTt) { fc.TtAnchorX = learned.TtX; fc.TtAnchorY = learned.TtY; }
                if ((learned.HasDn || learned.HasTt) && fc.AnchorSpace == 0 && !geom.RotatedOrMirrored)
                    fc.AnchorSpace = 1;   // 本批学到的锚点按局部坐标存
            }

            bool rotated = NeedsRotation(wMm, hMm, fc.Paper, ctx.Cfg.RotateToBestFit);

            // ★ P0-6：文字只在本图框所在空间里读（模型/布局分开），
            //   否则模型图框会读到布局里同坐标的无关文字，图号张冠李戴。
            AttrReader.SetScanSpace(btr.ObjectId);
            // ★ 第四轮计时：第一次读值标志「找图框」段结束；读值计时可重复 Start/Stop 累加。
            if (!ctx.FindMarked) { ctx.FindMs = ctx.SwFind.ElapsedMilliseconds; ctx.FindMarked = true; }
            ctx.SwRead.Start();
            SheetMeta meta = AttrReader.Read(br, ctx.Tr, fc, wcs, ctx.Cfg.TitleBarTextFallback);
            ctx.SwRead.Stop();
            // 区域/锚点细化（与点选图框共用，见 ApplyRegionAnchor）：按每张图框的
            // 块局部坐标 + BlockTransform 换算出 WCS 区域读当前图的文字。
            ApplyRegionAnchor(fc, geom, meta, dnAnchorManual, ttAnchorManual);

            // 学习锚点：本次读到的图号/图名位置换算回块局部归一化坐标记下来，供同批后续同名图框用。
            if (meta.DrawNoPos.HasValue || meta.TitlePos.HasValue)
            {
                LearnedAnchor la;
                if (!ctx.LearnedAnchors.TryGetValue(learnKey, out la)) la = new LearnedAnchor();
                double nx, ny;
                if (meta.DrawNoPos.HasValue && !la.HasDn
                    && geom.WcsToLocalNorm(meta.DrawNoPos.Value, out nx, out ny))
                { la.HasDn = true; la.DnX = nx; la.DnY = ny; }
                if (meta.TitlePos.HasValue && !la.HasTt
                    && geom.WcsToLocalNorm(meta.TitlePos.Value, out nx, out ny))
                { la.HasTt = true; la.TtX = nx; la.TtY = ny; }
                ctx.LearnedAnchors[learnKey] = la;
            }
            SheetItem item = new SheetItem
            {
                Seq = ++ctx.Seq,
                BlockName = name,
                Config = fc,   // 每张图独立的配置：纸张已按实测尺寸自动识别，锚点已按本批学习结果补齐
                BlockId = id,
                LayoutId = GetLayoutId(btr, ctx.Tr),
                LayoutName = layoutName,
                WindowWcs = wcs,
                WindowDcs = AcadUtil.WcsRectToDcs(wcs),
                WidthMm = wMm,
                HeightMm = hMm,
                Rotated = rotated,
                ModelWMm = cw,
                ModelHMm = ch,
                BlockWMm = lwMm,
                BlockHMm = lhMm,
                InsertScaleX = sc.X,
                InsertScaleY = sc.Y,
                DrawNo = meta.DrawNo ?? "",
                Title = meta.Title ?? "",
                Rev = meta.Rev ?? "",
                OriginalDrawNo = meta.DrawNo ?? "",
                OriginalTitle = meta.Title ?? "",
                DrawNoPos = meta.DrawNoPos,
                TitlePos = meta.TitlePos,
                MetaSource = (meta.Source ?? "")
                    + (!string.IsNullOrEmpty(meta.DrawNo) && !string.IsNullOrEmpty(meta.DrawNoFrom) ? "；图号←" + meta.DrawNoFrom : "")
                    + (paperAuto ? "；纸张自动；实测" + ((int)Math.Round(cw)).ToString() + "×" + ((int)Math.Round(ch)).ToString() + "mm" + ScaleNote(sc) : "")
                    + ((meta.DrawNoPos.HasValue || meta.TitlePos.HasValue) ? "；位置自动" : "")
                    + (boundaryAbnormal ? "；边界异常" : "")
                    + (unknownFrame ? "；未录入·自动识别（块名不在图框库，纸张按实测自动识别，请核对）" : ""),
                PaperAutoDetected = paperAuto,
                PaperFromLibrary = IsLibraryPaperKept(f, fc.Paper),
                PosAutoDetected = meta.DrawNoPos.HasValue || meta.TitlePos.HasValue,
                UnknownFrame = unknownFrame,
                Center = new Point3d((x0 + x1) / 2, (y0 + y1) / 2, 0)
            };
            try
            {
                SheetPrintSize psz = PrintSizing.Resolve(item, ctx.Cfg);
                if (psz.Valid) item.Rotated = psz.Rotated;
            }
            catch { }
            ctx.Res.Sheets.Add(item);
            }
            catch (Exception exOne)
            {
                ctx.Res.Warnings.Add("图框处理失败：" + exOne.Message);
            }
        }

        private static ScanResult ScanCore(Database db, FrameLibrary lib, GlobalConfig cfg, List<Extents2d> regions,
                                           HashSet<ObjectId> exactIds)
        {
            return ScanCore(db, lib, cfg, regions, exactIds, null, false);
        }

        /// <summary>directIds != null = 第六轮选择集直达：只处理用户选中的块，不枚举全图实体。</summary>
        private static ScanResult ScanCore(Database db, FrameLibrary lib, GlobalConfig cfg, List<Extents2d> regions,
                                           HashSet<ObjectId> exactIds, HashSet<ObjectId> directIds,
                                           bool noRectFallback)
        {
            System.Diagnostics.Stopwatch swFind = System.Diagnostics.Stopwatch.StartNew();
            System.Diagnostics.Stopwatch swRead = new System.Diagnostics.Stopwatch();
            long findMs = 0;
            bool findMarked = false;
            LastPhaseTimings = "";
            ScanResult res = new ScanResult();

            double mmPerUnit = AcadUtil.MmPerUnit(db);
            // 留白改为「纸张不放大、内容按比例缩小」实现，打印窗口就用图框原尺寸，不再外扩。
            // （外扩会把 A1 撑过 841mm 导致跳到 A0，产生巨大白边；见 README / 工作日志）
            double marginUnits = 0;
            HashSet<string> unmatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> abnormalBlocks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int seq = 0;
            // 同批扫描内学到的图名/图号锚点（按块名+布局+纸张+方向+动态状态），只在当次扫描内复用
            Dictionary<string, LearnedAnchor> learnedAnchors =
                new Dictionary<string, LearnedAnchor>(StringComparer.OrdinalIgnoreCase);
            // 同批扫描内按块定义缓存局部包围盒：同一图框插 10 次只算 1 次定义
            Dictionary<ObjectId, Extents3d> defCache = new Dictionary<ObjectId, Extents3d>();

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                // ---- 收集要扫描的空间 ----
                List<Tuple<ObjectId, string>> spaces = new List<Tuple<ObjectId, string>>();
                BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt != null && bt.Has(BlockTableRecord.ModelSpace))
                    spaces.Add(new Tuple<ObjectId, string>(bt[BlockTableRecord.ModelSpace], BlockTableRecord.ModelSpace));

                if (cfg.ScanPaperSpace)
                {
                    try
                    {
                        DBDictionary lays = tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead) as DBDictionary;
                        if (lays != null)
                        {
                            foreach (DBDictionaryEntry de in lays)
                            {
                                Layout lo = tr.GetObject(de.Value, OpenMode.ForRead) as Layout;
                                if (lo == null || lo.ModelType) continue;
                                if (!lo.BlockTableRecordId.IsNull)
                                    spaces.Add(new Tuple<ObjectId, string>(lo.BlockTableRecordId, de.Key));
                            }
                        }
                    }
                    catch (Exception ex) { res.Warnings.Add("布局枚举失败：" + ex.Message); }
                }

                ScanCtx ctx = new ScanCtx
                {
                    Tr = tr, Db = db, Lib = lib, Cfg = cfg, Res = res,
                    MmPerUnit = mmPerUnit, MarginUnits = marginUnits,
                    Regions = regions, ExactIds = exactIds,
                    Unmatched = unmatched, AbnormalBlocks = abnormalBlocks,
                    LearnedAnchors = learnedAnchors, DefCache = defCache,
                    SwFind = swFind, SwRead = swRead
                };
                foreach (var space in spaces)
                {
                    BlockTableRecord btr = tr.GetObject(space.Item1, OpenMode.ForRead) as BlockTableRecord;
                    if (btr == null) continue;
                    if (directIds != null)
                    {
                        // ★ 第六轮第 3 条：直达只 tr.GetObject 用户选中的块，绝不枚举模型空间全部实体。
                        foreach (ObjectId id in directIds)
                        {
                            if (id.IsNull) continue;
                            try
                            {
                                BlockReference br = tr.GetObject(id, OpenMode.ForRead) as BlockReference;
                                if (br == null || br.OwnerId != btr.ObjectId) continue;
                                ProcessOneBlock(ctx, id, br, btr, space.Item2);
                            }
                            catch (Exception exOne) { res.Warnings.Add("读取选中图框失败：" + exOne.Message); }
                        }
                    }
                    else
                    {
                        foreach (ObjectId id in btr)
                        {
                            try
                            {
                                BlockReference br = tr.GetObject(id, OpenMode.ForRead) as BlockReference;
                                if (br == null) continue;
                                ProcessOneBlock(ctx, id, br, btr, space.Item2);
                            }
                            catch (Exception exOne) { res.Warnings.Add("读取图框块失败：" + exOne.Message); }
                        }
                    }
                }
                seq = ctx.Seq;
                findMs = ctx.FindMs;
                findMarked = ctx.FindMarked;
                tr.Commit();
            }

            // ---- 图框不是块时：闭合矩形兜底 ----
            // 找到块图框时不再全图扫矩形：老图兜底只在没有块图框时才跑；大图上全量
            // 多段线扫描 + 逐个标题栏读值是卡顿来源之一，块图存在时矩形基本是图纸内容而非图框。
            if (cfg.RectFrameFallback && !noRectFallback && res.Sheets.Count == 0)
            {
                int before = res.Sheets.Count;
                List<SheetItem> rects = ScanRectangleFrames(db, lib, cfg, mmPerUnit, marginUnits, ref seq);
                res.Sheets.AddRange(rects);
                if (rects.Count > 0 && before == 0)
                    res.Warnings.Add("未找到任何已录入的图框块，已用「矩形图框兜底」识别到 " + rects.Count + " 张；建议把图框做成块以启用图号图名属性。");
            }

            // ---- 嵌套 / 重叠图框去重（★ 按布局分组：多布局同坐标同尺寸的图会被误删，审计 P1）----
            res.Sheets = Deduplicate(res.Sheets, cfg.DuplicateIouThreshold);

            // ---- 排序 ----
            res.Sheets = Sort(res.Sheets, cfg);

            // ---- 编号 + 文件名（序号 N 依赖排序后的位置）----
            for (int i = 0; i < res.Sheets.Count; i++)
            {
                SheetItem s = res.Sheets[i];
                s.Index = i + 1;
                s.FileStem = Naming.BuildFileName(s, cfg, i + 1);
            }

            res.UnmatchedBlockNames = unmatched.OrderBy(x => x).ToList();
            if (!findMarked) findMs = swFind.ElapsedMilliseconds;
            LastPhaseTimings = "其中：找图框 " + findMs.ToString() + " ms，读图号图名 "
                + swRead.ElapsedMilliseconds.ToString() + " ms（块包围盒按定义缓存，命中 "
                + defCache.Count.ToString() + " 种）";
            if (abnormalBlocks.Count > 0)
                res.Warnings.Add("有 " + abnormalBlocks.Count + " 种图框的外框异常（动态块隐藏状态/代理对象），"
                    + "外框可能失真，请核对：" + string.Join("、", abnormalBlocks.Take(8).ToArray())
                    + (abnormalBlocks.Count > 8 ? " …" : ""));
            return res;
        }

        /// <summary>
        /// 本插件自己画的图面编号标记（旧版本写进数据库的残留）。扫描与矩形兜底必须排除，
        /// 否则会把红框当成图框、会把编号数字当成图号读进去（审计 P0-4）。
        /// 新版本改用 Transient Graphics 不写数据库，这条只是清理历史残留用。
        /// </summary>
        internal static bool IsOverlayEntity(Entity e)
        {
            if (e == null) return false;
            try
            {
                string layer = e.Layer;
                if (!string.IsNullOrEmpty(layer)
                    && string.Equals(layer, SheetOrderOverlay.LayerName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 图框与任一框选范围的交叠面积是否达到图框自身面积的比例阈值。
        /// 语义：框住图框的一半以上才算选中（默认 0.5，可在设置里改）。
        /// 旧实现按「图框中心是否落在框内」判定：框住 80% 但不含中心会漏选，
        /// 中心在框内而大半在框外会误选（审计 P1）。
        /// </summary>
        private static bool OverlapsAnyRegion(Extents2d frame, List<Extents2d> regions, double ratio)
        {
            if (regions == null || regions.Count == 0) return true;
            double fa = (frame.MaxPoint.X - frame.MinPoint.X) * (frame.MaxPoint.Y - frame.MinPoint.Y);
            if (fa <= 0) return true;   // 退化图框不预过滤，交给后面精确处理
            if (ratio <= 0) ratio = 0.5;
            foreach (Extents2d r in regions)
            {
                double iw = Math.Min(frame.MaxPoint.X, r.MaxPoint.X) - Math.Max(frame.MinPoint.X, r.MinPoint.X);
                double ih = Math.Min(frame.MaxPoint.Y, r.MaxPoint.Y) - Math.Max(frame.MinPoint.Y, r.MinPoint.Y);
                if (iw <= 0 || ih <= 0) continue;
                if ((iw * ih) / fa >= ratio) return true;
            }
            return false;
        }

        /// <summary>比例备注：还原用的插入比例不是 1 时标注，如 @1:100（X/Y 不同时标 @100×150）。internal：BlockPicker 复用。</summary>
        internal static string ScaleNote(Scale3d sc)
        {
            if (sc.X == 1 && sc.Y == 1) return "";
            if (sc.X == sc.Y) return "@1:" + ScaleNum(sc.X);
            return "@" + ScaleNum(sc.X) + "×" + ScaleNum(sc.Y);
        }

        private static string ScaleNum(double v)
        {
            return Math.Abs(v - Math.Round(v)) < 0.001 ? ((int)Math.Round(v)).ToString() : v.ToString("0.##");
        }

        /// <summary>
        /// 图框型「框选打印范围」：扫描时就只处理框内图框（预过滤），扫完再按交叠面积复核一次。
        /// 区域为空 / null = 不过滤（全图）。用于复刻参考插件「执行命令后选择要打印的图框」。
        /// ★ 复核判据与预过滤统一为「交叠面积占图框面积 ≥ 阈值」，不再用「中心是否在框内」。
        /// </summary>
        /// <summary>
        /// ★ 第六轮第 3 条：选择集直达清单。
        /// 只 tr.GetObject 用户选中的图框块建行，不枚举模型空间/布局实体。
        /// ★ 第七轮卡顿根因修复：文字仍只读标题栏附近，但必须「一次遍历建缓存」。
        ///   AutoCAD .NET 没有「按坐标直接查文字」的 API：不建缓存时 AttrReader 每次
        ///   ScanTextsInRect 都会开新事务遍历整个空间并递归块定义，8 张图 = 几十次全图扫，
        ///   这才是框选后卡住的真凶。改为按选中图框范围武装一次缓存：
        ///   遍历一次、只收图框范围内的文字，之后每张图从缓存筛，识别逻辑完全不变。
        /// </summary>
        public static ScanResult ScanDirect(Database db, FrameLibrary lib, GlobalConfig cfg,
                                            HashSet<ObjectId> ids, List<Extents2d> regions)
        {
            ScanResult res = new ScanResult();
            if (db == null || lib == null || ids == null || ids.Count == 0) return res;
            LastPhaseTimings = "";
            // 清掉上一轮残留的空间限定；随后按选中图框范围武装一次性文字缓存。
            AttrReader.EndTextCache();
            AttrReader.BeginTextCache(db, regions);
            try
            {
                res = ScanCore(db, lib, cfg, null, ids, ids, true);
                LastPhaseTimings = "直达路径（按选中图框范围只遍历一次文字）：" + LastPhaseTimings;
                return res;
            }
            finally { AttrReader.EndTextCache(); }
        }

        public static ScanResult ScanInRegions(Database db, FrameLibrary lib, GlobalConfig cfg,
                                               List<Extents2d> regions)
        {
            return ScanInRegions(db, lib, cfg, regions, null);
        }

        /// <summary>
        /// ★ v3.2.2：exactIds = 用户亲手点选的图框块。这些块即使和图框包围盒交叠比不足也保留，
        ///   避免「点了却不在清单里」。框选区域仍按交叠比复核。
        /// </summary>
        public static ScanResult ScanInRegions(Database db, FrameLibrary lib, GlobalConfig cfg,
                                               List<Extents2d> regions, HashSet<ObjectId> exactIds)
        {
            ScanResult res = Scan(db, lib, cfg, regions, exactIds);
            if (res == null || regions == null || regions.Count == 0) return res;
            double ratio = cfg == null ? 0.5 : cfg.RegionOverlapRatio;
            List<SheetItem> kept = new List<SheetItem>();
            foreach (SheetItem s in res.Sheets)
                if (IsExact(s.BlockId, exactIds) || OverlapsAnyRegion(s.WindowWcs, regions, ratio)) kept.Add(s);
            res.Sheets = kept;
            // 过滤后重排序号与文件名，避免序号跳号
            for (int i = 0; i < res.Sheets.Count; i++)
            {
                res.Sheets[i].Index = i + 1;
                res.Sheets[i].Seq = i + 1;
                res.Sheets[i].FileStem = Naming.BuildFileName(res.Sheets[i], cfg, i + 1);
            }
            return res;
        }

        // ---------------------------------------------------------------- 匹配
        /// <summary>
        /// ★ 第三批「像图框」判据：未录入图框库的块，只有满足下列条件之一才自动收进清单。
        ///   ① 块名带图框关键词（图框 / 图幅 / 图签 / frame / title / tk）；
        ///   ② 按实测尺寸反推能命中标准幅面（GuessScaled 返回非自定义）。
        /// 一律排除：近似正方形、细长条（长宽比 &gt; 4）、比 A4 小得多的块——
        /// 否则图纸里的设备块、家具块会全涌进清单。
        /// 误收的行在清单里标红（UnknownFrame），用户删掉即可；
        /// 关掉 AutoRecognizeUnknownFrames 就退回「只认图框库」的旧行为。
        /// </summary>
        public static bool LooksLikeFrame(string blockName, double measuredW, double measuredH)
        {
            if (measuredW <= 0 || measuredH <= 0) return false;
            double lo = Math.Min(measuredW, measuredH);
            double hi = Math.Max(measuredW, measuredH);
            if (lo < 120 || hi < 180) return false;      // 比 A4（297×210）小得多 → 不是图框
            double ratio = hi / lo;
            if (ratio < 1.05) return false;               // 近似正方形 → 不是图框
            if (ratio > 4.0) return false;                // 细长条 → 不是图框

            string n = (blockName ?? "").ToLowerInvariant();
            if (n.Contains("图框") || n.Contains("图幅") || n.Contains("图签")
                || n.Contains("frame") || n.Contains("title") || n.Contains("tk"))
                return true;

            // 实测尺寸可能是「纸张 × 插入比例」（A1 以 1:100 插入 = 84100×59400），
            // GuessScaled 内部会遍历常见比例反推标准幅面，所以这里能认出来。
            PaperSpec g = PaperPresets.GuessScaled(measuredW, measuredH, 1, 1, "");
            if (g != null && !g.IsCustom) return true;
            // ★ v4.0.10：任意「加大/加长」图框（非 GB 1/4 整档，如 925×420、1261×594 等）：
            //   旧判据要求命中标准预设，收紧容差后这类未录入块会被静默丢掉（真机反馈 4 个加长框只认 1 个）。
            //   短边符合某个基档短边 + 长边在合理加长范围内即认（设备块不会恰好短边=210/297/420/594/841）。
            double[] divs = { 1, 1.25, 2, 2.5, 4, 5, 10, 12.5, 20, 25, 30, 40, 50, 100, 125, 150, 200, 250, 300, 500, 1000 };
            foreach (double d in divs)
            {
                string extBase;
                if (PaperPresets.IsExtendedLike(measuredW / d, measuredH / d, out extBase)) return true;
            }
            return false;
        }

        /// <summary>★ v4.0.11：扫描后仍保留的纸张是否就是图框库条目里存的纸张
        /// （用户校准并存为默认后，下次扫描同块名直接认；需尺寸合法 ≤5000mm）。</summary>
        internal static bool IsLibraryPaperKept(FrameEntry f, PaperSpec fcPaper)
        {
            if (f == null || f.Paper == null || fcPaper == null) return false;
            PaperSpec p = f.Paper;
            if (p.WidthMm < 10 || p.HeightMm < 10 || p.WidthMm > 5000 || p.HeightMm > 5000) return false;
            return string.Equals(p.Preset ?? "", fcPaper.Preset ?? "", StringComparison.Ordinal)
                && Math.Abs(p.WidthMm - fcPaper.WidthMm) < 0.05
                && Math.Abs(p.HeightMm - fcPaper.HeightMm) < 0.05
                && p.IsCustom == fcPaper.IsCustom;
        }

        public static FrameEntry FindConfig(FrameLibrary lib, string blockName)
        {
            if (lib == null || string.IsNullOrEmpty(blockName)) return null;
            string n = blockName.Trim();
            FrameEntry best = null;
            int bestScore = int.MinValue;
            foreach (FrameEntry f in lib.Active)
            {
                string p = (f.BlockName ?? "").Trim();
                bool exact = string.Equals(p, n, StringComparison.OrdinalIgnoreCase);
                bool wild = false;
                if (!exact && (p.IndexOf('*') >= 0 || p.IndexOf('?') >= 0))
                {
                    string re = "^" + Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                    wild = Regex.IsMatch(n, re, RegexOptions.IgnoreCase);
                }
                if (!exact && !wild) continue;

                // ★ v4.0.22：同名条目可能有多条（旧版录入新图框直接追加，重复时旧实现只认第一条，
                //   新录入的图号/图名锚点被忽略，批打仍按旧配置读出错图号图名）。
                //   精确块名永远优先于通配；同分时优先带人工锚点/区域的条目，再优先较新录入的（Seq 大）。
                int score = exact ? 100000 : 0;
                if (f.HasDnAnchor) score += 400;
                if (f.HasTtAnchor) score += 400;
                if (f.HasDrawNoRegion) score += 100;
                if (f.HasTitleRegion) score += 100;
                if (!string.IsNullOrEmpty(f.TagDrawNo)) score += 20;
                if (!string.IsNullOrEmpty(f.TagTitle)) score += 20;
                if (!string.IsNullOrEmpty(f.TagRev)) score += 10;
                score += Math.Max(0, Math.Min(900, f.Seq));
                if (score > bestScore) { bestScore = score; best = f; }
            }
            return best;
        }

        private static bool IsFromXref(BlockReference br, Transaction tr)
        {
            try
            {
                ObjectId defId = br.IsDynamicBlock ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                if (defId.IsNull) return false;
                BlockTableRecord def = tr.GetObject(defId, OpenMode.ForRead) as BlockTableRecord;
                return def != null && def.IsFromExternalReference;
            }
            catch { return false; }
        }

        /// <summary>图框所在空间对应的布局（模型空间返回 Null，由 Plotter 回退到当前布局）。internal：BlockPicker 复用。</summary>
        internal static ObjectId GetLayoutId(BlockTableRecord btr, Transaction tr)
        {
            try
            {
                if (btr.LayoutId.IsNull) return ObjectId.Null;
                return btr.LayoutId;
            }
            catch { return ObjectId.Null; }
        }

        /// <summary>库内纸张与「还原后的块定义纸面尺寸」是否一致（v4.0.8：相对误差和&lt;2% 或单边≤3mm，含 90° 旋转）。
        /// internal：BlockPicker 复用。</summary>
        internal static bool PaperMatches(PaperSpec p, double wMm, double hMm)
        {
            return PaperPresets.IsClose(p, wMm, hMm);
        }

        /// <summary>竖向图框配横向纸张时是否需要旋转 90°。internal：BlockPicker 复用。</summary>
        internal static bool NeedsRotation(double wMm, double hMm, PaperSpec paper, bool enabled)
        {
            if (!enabled || paper == null || paper.HeightMm <= 0 || hMm <= 0) return false;
            bool framePortrait = wMm / hMm < 0.85;
            bool paperLandscape = paper.WidthMm / paper.HeightMm > 1.15;
            return framePortrait && paperLandscape;
        }

        // ---------------------------------------------------------------- 去重
        /// <summary>
        /// 嵌套 / 重叠图框去重。★ 按布局分组后再比：旧实现只看 WindowWcs 重叠，
        /// 多布局里同坐标同尺寸的两张图会被误删成一张（审计 P1）。
        /// 阈值语义是「交叠面积 / 较小者面积」，大框套小框必然命中——这是有意为之
        /// （嵌套图框只保留外层），但只在同一布局内比较。
        /// </summary>
        private static List<SheetItem> Deduplicate(List<SheetItem> items, double threshold)
        {
            List<SheetItem> result = new List<SheetItem>();
            foreach (var grp in items.GroupBy(x => x.LayoutId))
            {
                List<SheetItem> local = new List<SheetItem>();
                foreach (SheetItem s in grp.OrderBy(x => x.Config == null ? 999 : x.Config.Priority)
                                            .ThenByDescending(x => x.WidthMm * x.HeightMm))
                {
                    bool dup = false;
                    foreach (SheetItem k in local)
                    {
                        double ratio = OverlapRatio(s.WindowWcs, k.WindowWcs);
                        if (ratio >= threshold) { dup = true; break; }
                    }
                    if (!dup) local.Add(s);
                }
                result.AddRange(local);
            }
            return result;
        }

        /// <summary>交叠面积 / 较小者面积 —— 用 min 而不是 union，才能抓到「大图框套小图框」。</summary>
        private static double OverlapRatio(Extents2d a, Extents2d b)
        {
            double iw = Math.Min(a.MaxPoint.X, b.MaxPoint.X) - Math.Max(a.MinPoint.X, b.MinPoint.X);
            double ih = Math.Min(a.MaxPoint.Y, b.MaxPoint.Y) - Math.Max(a.MinPoint.Y, b.MinPoint.Y);
            if (iw <= 0 || ih <= 0) return 0;
            double aa = (a.MaxPoint.X - a.MinPoint.X) * (a.MaxPoint.Y - a.MinPoint.Y);
            double ba = (b.MaxPoint.X - b.MinPoint.X) * (b.MaxPoint.Y - b.MinPoint.Y);
            double small = Math.Min(aa, ba);
            return small <= 0 ? 0 : (iw * ih) / small;
        }

        // ---------------------------------------------------------------- 排序
        public static List<SheetItem> Sort(List<SheetItem> items, GlobalConfig cfg)
        {
            List<SheetItem> sorted;
            switch (cfg.SortMode)
            {
                case SortMode.DrawNo:
                    // 数字感知的自然排序（A-2 排在 A-10 前）
                    sorted = NaturalSort(items, x => x.DrawNo ?? "");
                    break;
                case SortMode.LayoutOrder:
                    sorted = items.OrderBy(x => x.LayoutName ?? "").ThenBy(x => x.Seq).ToList();
                    break;
                case SortMode.BlockPosition:
                    sorted = items.OrderByDescending(x => x.Center.Y).ThenBy(x => x.Center.X).ToList();
                    break;
                default:
                    sorted = items.OrderBy(x => x.Config == null ? 999 : x.Config.Priority)
                                  .ThenBy(x => x.DrawNo ?? "").ThenBy(x => x.Seq).ToList();
                    break;
            }
            return ApplyDescending(sorted, cfg.SortDescending);
        }

        private static List<T> ApplyDescending<T>(List<T> list, bool desc)
        {
            if (!desc) return list;
            list.Reverse();
            return list;
        }

        /// <summary>按 key 做数字感知自然排序（把 "A-10" 拆成 A / 10 比较）。</summary>
        public static List<T> NaturalSort<T>(IEnumerable<T> src, Func<T, string> key)
        {
            return src.OrderBy(x => key(x) ?? "", new NaturalComparer()).ToList();
        }

        private sealed class NaturalComparer : IComparer<string>
        {
            private static readonly Regex Split = new Regex(@"(\d+)", RegexOptions.Compiled);
            public int Compare(string a, string b)
            {
                a = a ?? ""; b = b ?? "";
                string[] pa = Split.Split(a), pb = Split.Split(b);
                int n = Math.Min(pa.Length, pb.Length);
                for (int i = 0; i < n; i++)
                {
                    bool na = i % 2 == 1, nb = i % 2 == 1;
                    if (na && nb)
                    {
                        long va, vb;
                        if (long.TryParse(pa[i], out va) && long.TryParse(pb[i], out vb) && va != vb)
                            return va.CompareTo(vb);
                    }
                    int c = string.Compare(pa[i], pb[i], StringComparison.CurrentCultureIgnoreCase);
                    if (c != 0) return c;
                }
                return pa.Length.CompareTo(pb.Length);
            }
        }

        // ---------------------------------------------------------------- 矩形图框兜底
        /// <summary>
        /// 老图常见「图框就是一组线/一条闭合多段线」。这里只认尺寸严格等于
        /// 某张库内纸张 × 常见出图比例的闭合矩形，避免把门窗框、轴网框误收进来。
        /// </summary>
        private static List<SheetItem> ScanRectangleFrames(Database db, FrameLibrary lib, GlobalConfig cfg,
                                                            double mmPerUnit, double marginUnits, ref int seq)
        {
            List<SheetItem> result = new List<SheetItem>();
            List<FrameEntry> configs = lib.Active.ToList();
            if (configs.Count == 0) return result;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt == null || !bt.Has(BlockTableRecord.ModelSpace)) { tr.Commit(); return result; }
                BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
                if (ms == null) { tr.Commit(); return result; }

                foreach (ObjectId id in ms)
                {
                    Polyline pl = tr.GetObject(id, OpenMode.ForRead) as Polyline;
                    if (pl == null || !pl.Closed || pl.NumberOfVertices < 4 || pl.NumberOfVertices > 8) continue;
                    // ★ 本插件自己的编号红框（旧版残留）不是图框，必须排除（审计 P0-4）
                    if (IsOverlayEntity(pl)) continue;
                    // ★ 隐藏/关闭/冻结图层上的东西不参与显示，不可能是要打的图框
                    if (!AcadUtil.IsEntityDisplayed(pl, tr)) continue;
                    // ★ 必须是真的直角闭合矩形：旧实现只看顶点数与闭合，
                    //   斜四边形、圆角多段线、任意闭合多段线都会被当成图框（审计 P1）。
                    if (!IsAxisAlignedRect(pl)) continue;
                    Extents3d? ex = AcadUtil.TryExtents(pl);
                    if (!ex.HasValue) continue;
                    Extents3d e = ex.Value;
                    double w = (e.MaxPoint.X - e.MinPoint.X) * mmPerUnit;
                    double h = (e.MaxPoint.Y - e.MinPoint.Y) * mmPerUnit;
                    if (w < 180 || h < 180) continue;             // 排除小构件

                    foreach (FrameEntry f in configs)
                    {
                        if (f.Paper == null) continue;
                        double rx = w / f.Paper.WidthMm, ry = h / f.Paper.HeightMm;
                        if (rx <= 0 || ry <= 0) continue;
                        if (Math.Abs(rx - ry) / Math.Max(rx, ry) > 0.03) continue;
                        double ratio = (rx + ry) / 2;
                        double snapped = PaperMatcher.ComputeScaleDenominator(w, h, f, false);
                        if (Math.Abs(snapped - ratio) / ratio > 0.02) continue;   // 只认标准出图比例

                        Extents2d wcs = new Extents2d(e.MinPoint.X - marginUnits, e.MinPoint.Y - marginUnits,
                                                      e.MaxPoint.X + marginUnits, e.MaxPoint.Y + marginUnits);
                        // ★ 每张必须 Clone：旧实现直接把库条目对象塞进 SheetItem.Config，
                        //   改一张会串改其他张和图框库本身（审计 P1）。
                        FrameEntry fc = f.Clone();
                        SheetMeta meta = cfg.TitleBarTextFallback
                            ? AttrReader.ReadTitleBarTexts(wcs, fc)
                            : new SheetMeta { DrawNo = "", Title = "", Rev = "" };
                        result.Add(new SheetItem
                        {
                            Seq = ++seq,
                            BlockName = "(矩形图框)",
                            Config = fc,
                            LayoutId = ms.LayoutId,
                            LayoutName = BlockTableRecord.ModelSpace,
                            WindowWcs = wcs,
                            WindowDcs = AcadUtil.WcsRectToDcs(wcs),
                            WidthMm = w, HeightMm = h,
                            ModelWMm = w, ModelHMm = h,
                            Rotated = NeedsRotation(w, h, fc.Paper, cfg.RotateToBestFit),
                            DrawNo = meta.DrawNo ?? "", Title = meta.Title ?? "", Rev = meta.Rev ?? "",
                            OriginalDrawNo = meta.DrawNo ?? "", OriginalTitle = meta.Title ?? "",
                            DrawNoPos = meta.DrawNoPos, TitlePos = meta.TitlePos,
                            MetaSource = (string.IsNullOrEmpty(meta.DrawNo + meta.Title) ? "" : "标题栏文字")
                                + (!string.IsNullOrEmpty(meta.DrawNo) && !string.IsNullOrEmpty(meta.DrawNoFrom) ? "；图号←" + meta.DrawNoFrom : "")
                                + ((meta.DrawNoPos.HasValue || meta.TitlePos.HasValue) ? "；位置自动" : ""),
                            PosAutoDetected = meta.DrawNoPos.HasValue || meta.TitlePos.HasValue,
                            Center = new Point3d((e.MinPoint.X + e.MaxPoint.X) / 2, (e.MinPoint.Y + e.MaxPoint.Y) / 2, 0)
                        });
                        break;
                    }
                }
                tr.Commit();
            }
            return result;
        }

        /// <summary>
        /// 多段线是否构成一个轴对齐的直角矩形（四条边、每条边都是水平或垂直、无圆弧）。
        /// 矩形兜底只认真正的图框：斜四边形、圆角框、任意闭合多段线一律不收。
        /// </summary>
        private static bool IsAxisAlignedRect(Polyline pl)
        {
            if (pl == null || !pl.Closed) return false;
            int n = pl.NumberOfVertices;
            if (n < 4 || n > 5) return false;   // 4 个顶点；5 个时允许一个重复的闭合点
            try
            {
                List<Point2d> pts = new List<Point2d>();
                for (int i = 0; i < n; i++)
                {
                    // 有圆弧（凸度非 0）的直接排除：圆角框不是标准图框外框
                    if (Math.Abs(pl.GetBulgeAt(i)) > 1e-9) return false;
                    pts.Add(pl.GetPoint2dAt(i));
                }
                if (pts.Count == 5)
                {
                    if (pts[0].GetDistanceTo(pts[4]) > 1e-6) return false;
                    pts.RemoveAt(4);
                }
                if (pts.Count != 4) return false;
                double tol = Math.Max(
                    Math.Max(Math.Abs(pts[0].X - pts[2].X), Math.Abs(pts[0].Y - pts[2].Y)), 1e-9) * 1e-6;
                for (int i = 0; i < 4; i++)
                {
                    Point2d a = pts[i], b = pts[(i + 1) % 4];
                    bool horiz = Math.Abs(a.Y - b.Y) <= tol;
                    bool vert = Math.Abs(a.X - b.X) <= tol;
                    if (!horiz && !vert) return false;   // 斜边
                }
                return true;
            }
            catch { return false; }
        }

        // ---------------------------------------------------------------- 通用型：布局清单
        public static List<SheetItem> ScanLayouts(Database db, GlobalConfig cfg)
        {
            List<SheetItem> result = new List<SheetItem>();
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                try
                {
                    DBDictionary lays = tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead) as DBDictionary;
                    if (lays != null)
                    {
                        int i = 0;
                        foreach (DBDictionaryEntry de in lays)
                        {
                            Layout lo = tr.GetObject(de.Value, OpenMode.ForRead) as Layout;
                            if (lo == null || lo.ModelType) continue;
                            // ★ 第三批（审计 P1）：按布局标签顺序（TabOrder）排，不再按布局名字母序——
                            //   用户在 CAD 里排好的标签顺序才是出图顺序；名字排序会把「A、B、A:B」打乱。
                            int tab = 0;
                            try { tab = lo.TabOrder; } catch { }
                            // 空布局检测：布局自己的块表记录里一个实体都没有 → 打出来就是一张空白页。
                            // 不直接跳过（万一判断有偏差会丢图），标出来让用户在确认清单里取消勾选。
                            bool empty = false;
                            try
                            {
                                BlockTableRecord lbtr = tr.GetObject(lo.BlockTableRecordId, OpenMode.ForRead) as BlockTableRecord;
                                empty = (lbtr == null);
                                if (lbtr != null)
                                {
                                    bool any = false;
                                    foreach (ObjectId oid in lbtr) { any = true; break; }
                                    empty = !any;
                                }
                            }
                            catch { }
                            result.Add(new SheetItem
                            {
                                Seq = ++i,
                                IsGeneralLayout = true,

                                LayoutId = de.Value,
                                LayoutName = de.Key,
                                LayoutTabOrder = tab,
                                BlockName = de.Key,
                                Config = new FrameEntry { Priority = i, NameTemplate = "N_C" },
                                DrawNo = "", Title = de.Key, Rev = "",
                                MetaSource = (empty ? "空布局（布局内没有任何实体，打出来是空白页，建议取消勾选）" : "")
                                            + (tab > 0 ? "" : "；标签顺序未知"),
                                Center = Point3d.Origin
                            });
                        }
                    }
                }
                catch (Exception ex) { Logger.Warn("布局扫描失败：" + ex.Message); }
                tr.Commit();
            }
            // ★ 排序：按布局标签顺序（TabOrder）。旧实现按名字排，与用户在 CAD 里排的标签顺序不一致。
            //   OrderBy 是稳定排序，TabOrder 取不到（0）时保持字典原顺序。
            result = result.OrderBy(x => x.LayoutTabOrder).ToList();
            for (int i = 0; i < result.Count; i++)
            {
                result[i].Index = i + 1;
                result[i].FileStem = AcadUtil.SafeFileName(result[i].LayoutName ?? ("布局" + (i + 1)));
            }
            return result;
        }
    }
}
