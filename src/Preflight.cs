using System;
using System.Collections.Generic;
using System.Text;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    /// <summary>
    /// 导出前预检：把「一定会打出错图」的环境问题在开打之前一次性说清楚，
    /// 而不是打完一堆空白/偏移的 PDF 让用户自己猜。
    ///
    /// 依据 MSteel 帮助文档里写明的真机故障（公开技术说明，非源码）：
    ///   ① 视角不是完全俯视 → 打印窗口按 DCS 换算，输出会整体偏移或整张空白；
    ///   ② 图框所在图层被设为「不打印」→ CAD 自己就不画，预览/导出全是空白；
    ///   ③ 图里用了真彩色 → 黑白打印样式（monochrome.ctb）对真彩色不生效，出来还是彩色。
    ///
    /// 全部只读、不改图、不写数据库；任何一项探测失败都只是「没结论」，绝不阻断流程。
    /// </summary>
    public static class Preflight
    {
        /// <summary>单块内检查的实体上限：超大块（上万实体）不值得为一句提示扫全量。</summary>
        private const int MaxEntitiesPerBlock = 400;

        /// <summary>
        /// 视角 / UCS / 视觉样式检查。返回空串 = 一切正常；否则是可读的中文警告。
        /// 用系统变量而不是 Database 属性：VIEWDIR / WORLDVIEW / VSCURRENT 在所有版本都在，
        /// 且取的就是「当前视口正在用的值」，比读 ViewportTable 记录更接近用户看到的样子。
        /// </summary>
        public static string CheckView()
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                object vd = AcCore.GetSystemVariable("VIEWDIR");
                Point3d dir = vd is Point3d ? (Point3d)vd : new Point3d(0, 0, 1);
                // 俯视 = 视线方向接近 (0,0,1)。留 1e-6 余量，避免数值噪声误报。
                if (Math.Abs(dir.X) > 1e-6 || Math.Abs(dir.Y) > 1e-6)
                    sb.AppendLine("· 当前不是俯视视角（VIEWDIR = "
                        + dir.X.ToString("0.###") + "," + dir.Y.ToString("0.###") + "," + dir.Z.ToString("0.###")
                        + "）。打印窗口按图纸坐标换算，斜视/轴测下输出的位置会整体偏移，甚至打出空白。"
                        + "建议先执行 PLAN 命令回车两下回到俯视再批打。");
            }
            catch (Exception ex) { Logger.Verbose("预检 VIEWDIR 失败：" + ex.Message); }

            try
            {
                object wv = AcCore.GetSystemVariable("WORLDVIEW");
                int worldView = 1;
                try { worldView = Convert.ToInt32(wv); } catch { }
                if (worldView == 0)
                    sb.AppendLine("· 当前用的是自定义 UCS 坐标系（WORLDVIEW=0）。打印窗口一律按世界坐标（WCS）计算，"
                        + "UCS 与 WCS 不一致时窗口位置会偏。建议先执行 UCS 命令选「世界」再批打。");
            }
            catch (Exception ex) { Logger.Verbose("预检 WORLDVIEW 失败：" + ex.Message); }

            try
            {
                object vs = AcCore.GetSystemVariable("VSCURRENT");
                string style = vs == null ? "" : Convert.ToString(vs);
                if (!string.IsNullOrEmpty(style)
                    && style.IndexOf("3D", StringComparison.OrdinalIgnoreCase) >= 0
                    && style.IndexOf("2D", StringComparison.OrdinalIgnoreCase) < 0)
                    sb.AppendLine("· 当前视觉样式是「" + style + "」（三维样式）。三维着色下打印会丢线、丢填充，"
                        + "建议切回「二维线框」（VSCURRENT → 二维线框）再批打。");
            }
            catch (Exception ex) { Logger.Verbose("预检 VSCURRENT 失败：" + ex.Message); }

            return sb.ToString();
        }

        /// <summary>
        /// 图框层面的检查：图层不打印 / 真彩色。
        /// 返回逐条中文警告（可能为空列表）。只读，不改任何东西。
        /// </summary>
        public static List<string> CheckFrames(Database db, IList<SheetItem> sheets)
        {
            List<string> warns = new List<string>();
            if (db == null || sheets == null || sheets.Count == 0) return warns;

            int notPlottable = 0, trueColor = 0;
            string firstNotPlottable = "", firstTrueColor = "";
            HashSet<string> layerSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> colorBlockSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (SheetItem s in sheets)
                    {
                        if (s == null || s.BlockId.IsNull) continue;
                        BlockReference br = null;
                        try { br = tr.GetObject(s.BlockId, OpenMode.ForRead) as BlockReference; }
                        catch { }
                        if (br == null) continue;

                        // ---- ① 图框所在图层不打印 ----
                        try
                        {
                            string layerName = br.Layer ?? "";
                            if (layerName.Length > 0 && layerSeen.Add(layerName))
                            {
                                LayerTableRecord ltr = null;
                                try { ltr = tr.GetObject(br.LayerId, OpenMode.ForRead) as LayerTableRecord; }
                                catch { }
                                if (ltr != null && !ltr.IsPlottable)
                                {
                                    notPlottable++;
                                    if (firstNotPlottable.Length == 0)
                                        firstNotPlottable = layerName + "（" + (s.BlockName ?? "未命名图框") + "）";
                                }
                            }
                        }
                        catch (Exception ex) { Logger.Verbose("预检图层失败：" + ex.Message); }

                        // ---- ② 块内实体真彩色（黑白 CTB 对它无效）----
                        try
                        {
                            string bn = s.BlockName ?? "";
                            if (bn.Length > 0 && colorBlockSeen.Contains(bn)) continue;
                            BlockTableRecord btr = null;
                            try { btr = tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) as BlockTableRecord; }
                            catch { }
                            if (btr == null) continue;
                            colorBlockSeen.Add(bn);

                            int scanned = 0;
                            foreach (ObjectId id in btr)
                            {
                                if (scanned >= MaxEntitiesPerBlock) break;
                                scanned++;
                                Entity e = null;
                                try { e = tr.GetObject(id, OpenMode.ForRead) as Entity; }
                                catch { }
                                if (e == null) continue;
                                if (IsTrueColor(e))
                                {
                                    trueColor++;
                                    if (firstTrueColor.Length == 0)
                                        firstTrueColor = bn.Length > 0 ? bn : "图框块";
                                    break;
                                }
                            }
                        }
                        catch (Exception ex) { Logger.Verbose("预检真彩色失败：" + ex.Message); }
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex) { Logger.Verbose("预检图框失败：" + ex.Message); }

            if (notPlottable > 0)
                warns.Add("· 有 " + notPlottable + " 个图层被设为「不打印」（图层特性里的打印机图标带红叉），"
                    + "例如：" + firstNotPlottable + "。这些图框 CAD 本身就不会画出来，导出会是空白页；"
                    + "请在图层管理器里把该图层的打印打开（或执行 LAYER → 勾上打印）。");
            if (trueColor > 0)
                warns.Add("· 图框内有 " + trueColor + " 处用的是真彩色（不是 256 索引色），"
                    + "例如：" + firstTrueColor + "。黑白打印样式（monochrome.ctb）对真彩色不生效，"
                    + "导出可能仍是彩色；要纯黑白请把这些实体改为 ByLayer 的索引色（如 7 号色）。");

            return warns;
        }

        /// <summary>单个实体是否真彩色（ByLayer/ByBlock/索引色都不算）。探测失败一律当「不是」。</summary>
        private static bool IsTrueColor(Entity e)
        {
            try
            {
                Color c = e.Color;
                if (c == null) return false;
                // IsByAci == true  = 256 索引色（含 ByLayer/ByBlock 解析后的结果），黑白 CTB 管得住
                // IsByAci == false = 真彩色 / 配色簿颜色，CTB 管不住
                if (c.IsByAci) return false;
                if (c.ColorMethod == ColorMethod.ByAci) return false;
                if (c.ColorMethod == ColorMethod.ByLayer) return false;
                if (c.ColorMethod == ColorMethod.ByBlock) return false;
                if (c.ColorMethod == ColorMethod.None) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>把预检结果拼成一段可读文本（没有问题时返回空串）。</summary>
        public static string Describe(string viewWarn, List<string> frameWarns)
        {
            StringBuilder sb = new StringBuilder();
            if (!string.IsNullOrEmpty(viewWarn)) sb.Append(viewWarn);
            if (frameWarns != null)
                foreach (string w in frameWarns)
                    if (!string.IsNullOrEmpty(w)) sb.AppendLine(w);
            return sb.ToString();
        }
    }
}
