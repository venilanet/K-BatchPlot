using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace MPlot
{
    /// <summary>
    /// 点选图框块批量导出：用户在图上连续点选多个块参照，回车结束、Esc 取消；
    /// 只处理用户明确选中的顶层 BlockReference，不扫描整图、不猜矩形/多段线/嵌套块。
    ///
    /// 解析复用 Scan 同一套机制：AcadUtil.FrameExtents 取框、AttrReader.Read 读图号/图名
    /// （动态块显示值优先、只读顶层属性、过滤隐藏属性、同 TAG 打分去重）、
    /// 库内 FrameEntry 的 TAG 映射 + 标题栏文字兜底；纸张按实测尺寸自动识别。
    ///
    /// 动态块边界风险（未在真机验证前不承诺）：FrameExtents 读的是动态块定义里的全部实体
    /// （含当前可见性状态下隐藏的实体），算出的框可能比图上实际显示的大。
    /// 所以每个动态块都拿参照自身的显示范围（GeometricExtents）交叉核对：
    /// 定义法面积超过显示法 2 倍就只标「边界异常」不丢弃，窗口仍用定义法的大框
    /// （宁可多留白边，也绝不静默裁切），等真机实测后再定要不要收紧。
    /// 点取范围/锚点细化与 Scan 共用同一套机制（FrameScanner.ApplyRegionAnchor）：用户在
    /// 图框库里框选过图号/图名范围或点取过锚点的，点选时也按每张图框的实际包围盒换算回
    /// WCS 读当前图的文字，相对坐标与比例无关；读不到才保留属性值。第八轮之前本路径
    /// 不套用这套机制，框选的范围白框了（属性里带 J 的旧值一直赢），已修复。
    /// </summary>
    public static class BlockPicker
    {
        /// <summary>一次点选的结果：新加入清单的图纸 + 给用户的一次性说明。</summary>
        public sealed class PickResult
        {
            public List<SheetItem> Added = new List<SheetItem>();
            public List<string> Notes = new List<string>();
            public bool Canceled;   // Esc：整批取消，清单原样不动
        }

        /// <summary>
        /// 点选并解析。先一次 GetSelection 拿全部 ObjectId（挑选中不碰数据库），
        /// 再开一个只读事务逐个解析；解析完事务即关，不跨用户交互持有。
        /// existingIds 是清单里已有的 BlockId（去重用，重复点选不重复加入、不覆盖用户已改数据）；
        /// startSeq 是新行 Seq 的起始值（一般取清单现有最大 Seq + 1）。
        /// 返回 null 表示没有打开的图纸。
        /// </summary>
        public static PickResult PickAndBuildSheets(FrameLibrary lib, GlobalConfig cfg,
            HashSet<ObjectId> existingIds, int startSeq)
        {
            return PickAndBuildSheets(AcadUtil.Doc, lib, cfg, existingIds, startSeq);
        }

        /// <summary>显式目标文档版本：Editor / Database 全部取自采集图，杜绝 A 图数据写进 B 图。</summary>
        public static PickResult PickAndBuildSheets(
            Autodesk.AutoCAD.ApplicationServices.Document owner, FrameLibrary lib, GlobalConfig cfg,
            HashSet<ObjectId> existingIds, int startSeq)
        {
            Autodesk.AutoCAD.EditorInput.Editor ed = owner == null ? null : owner.Editor;
            Database db = owner == null ? null : owner.Database;
            if (ed == null || db == null) return null;
            if (lib == null) lib = FrameLibrary.Load();
            if (cfg == null) cfg = GlobalConfig.Current;
            if (existingIds == null) existingIds = new HashSet<ObjectId>();

            PickResult res = new PickResult();
            List<ObjectId> ids = AcadUtil.PickBlockReferences(ed);
            if (ids == null) { res.Canceled = true; return res; }   // Esc：整批取消
            if (ids.Count == 0) { res.Notes.Add("没有选中任何对象。"); return res; }

            double mmPerUnit = AcadUtil.MmPerUnit(db);
            int skippedDup = 0, skippedNonBlock = 0, noMeta = 0, abnormal = 0;
            int seq = startSeq;
            HashSet<ObjectId> seenInPick = new HashSet<ObjectId>();
            // 同批点选内按块定义缓存局部包围盒：同一图框点 10 次只算 1 次定义
            Dictionary<ObjectId, Extents3d> defCache = new Dictionary<ObjectId, Extents3d>();

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                foreach (ObjectId id in ids)
                {
                    if (!seenInPick.Add(id)) { skippedDup++; continue; }   // 本次点选内重复
                    BlockReference br = tr.GetObject(id, OpenMode.ForRead) as BlockReference;
                    if (br == null) { skippedNonBlock++; continue; }        // 不是块参照
                    if (existingIds.Contains(id)) { skippedDup++; continue; }   // 已在清单里

                    string name = AcadUtil.EffectiveBlockName(br, tr);
                    FrameEntry f = FrameScanner.FindConfig(lib, name);
                    FrameEntry fc;
                    if (f != null)
                    {
                        fc = f.Clone();   // 每张图独立一份配置，库内原条目不动
                    }
                    else
                    {
                        // 未知块：临时条目，不猜 TAG、不自动入库；纸张置空，走实测自动识别。
                        fc = new FrameEntry { BlockName = name };
                        fc.Paper = null;
                    }

                    // ★ P0-5：与 Scan 共用 FrameExtentsEx + IsFrameBoundaryAbnormal，
                    //   动态块用求值后的匿名定义、隐藏/关闭/冻结实体不计入外框，
                    //   异常判据由「面积 > 2 倍」改为「宽或高任一维度 > 1.05 倍」。
                    AcadUtil.FrameExtentsInfo fex = AcadUtil.FrameExtentsEx(br, tr, defCache);
                    bool boundaryAbnormal = false;
                    Extents2d wcs;
                    double wMm = 0, hMm = 0;
                    if (fex == null)
                    {
                        // 取不到框：行照样保留（不丢弃用户明确选中的图框），窗口留空，
                        // 导出前检查会报「图纸打印范围无效」，请用户删掉或处理该行。
                        wcs = new Extents2d(0, 0, 0, 0);
                        boundaryAbnormal = true;
                    }
                    else
                    {
                        Extents3d e = fex.Extents;
                        double x0 = e.MinPoint.X, y0 = e.MinPoint.Y;
                        double x1 = e.MaxPoint.X, y1 = e.MaxPoint.Y;
                        string abnormalReason;
                        boundaryAbnormal = AcadUtil.IsFrameBoundaryAbnormal(fex, br, out abnormalReason);
                        if (x1 - x0 <= 0 || y1 - y0 <= 0)
                        {
                            wcs = new Extents2d(0, 0, 0, 0);
                            boundaryAbnormal = true;
                        }
                        else
                        {
                            wcs = new Extents2d(x0, y0, x1, y1);
                            wMm = (x1 - x0) * mmPerUnit;
                            hMm = (y1 - y0) * mmPerUnit;
                        }
                    }

                    // ★ P0-6：几何上下文（块局部坐标 + BlockTransform），锚点/区域/纸张都走它
                    FrameScanner.FrameGeom geom = FrameScanner.BuildGeom(br, tr, wcs);

                    // ★ P0-6：文字只在本图框所在空间里读（模型/布局分开）
                    try
                    {
                        BlockTableRecord ownerBtr = tr.GetObject(br.OwnerId, OpenMode.ForRead) as BlockTableRecord;
                        if (ownerBtr != null) AttrReader.SetScanSpace(ownerBtr.ObjectId);
                    }
                    catch { }

                    SheetMeta meta = AttrReader.Read(br, tr, fc, wcs, cfg.TitleBarTextFallback);

                    // 区域/锚点细化（与 Scan 同一套，见 FrameScanner.ApplyRegionAnchor）：
                    // 用户在图框库里框选过图号/图名范围或点取过锚点的，按每张图框的块局部坐标
                    // + BlockTransform 换算回 WCS 读当前图的文字（旋转/镜像同样正确）。
                    FrameScanner.ApplyRegionAnchor(fc, geom, meta, fc.HasDnAnchor, fc.HasTtAnchor);

                    bool paperAuto = false;
                    // 只有实测尺寸有效时才按尺寸定纸张；取不到框的行保持原纸张（临时条目为空），
                    // 不拿 0×0 去猜一张假纸张。★ P0-6：纸张由「块局部宽高 × abs(插入比例)」得出，
                    // 不再用旋转后的轴对齐包围盒（任意角度旋转时宽高失真，A1 会被认成自定义）。
                    Scale3d sc = AcadUtil.InsertionScale(br);
                    double lwMm = (geom.LocalBox.MaxPoint.X - geom.LocalBox.MinPoint.X) * mmPerUnit;
                    double lhMm = (geom.LocalBox.MaxPoint.Y - geom.LocalBox.MinPoint.Y) * mmPerUnit;
                    double cw = lwMm > 0 ? lwMm * sc.X : wMm / sc.X;
                    double ch = lhMm > 0 ? lhMm * sc.Y : hMm / sc.Y;
                    double baseW = sc.X > 0 ? cw / sc.X : cw;
                    double baseH = sc.Y > 0 ? ch / sc.Y : ch;
                    if (cw > 0 && ch > 0
                        && (fc.Paper == null || !FrameScanner.PaperMatches(fc.Paper, baseW, baseH) || fc.Paper.IsCustom))
                    {
                        PaperSpec g = PaperPresets.GuessScaled(cw, ch, sc.X, sc.Y,
                            fc.Paper == null ? "" : fc.Paper.Preset);
                        // ★ 第三批（审计 P1-9）：未知块的纸张不能留空——留空则比例算不出、
                        //   预检直接报错，「没录入也能先用」就不成立。猜不到标准幅面时
                        //   用「自定义（还原后宽×高）」落地，并在来源里标未录入。
                        // ★ v4.0.12：块定义纸面尺寸合理时，任意加长/自定义也覆盖库里的旧标准档
                        //   （与 FrameScanner 同一口径，避免库写 A1 把 A1+1/4 认成 A1 → 比例 1:125）。
                        bool saneCustom = g != null && g.IsCustom
                            && g.WidthMm >= 10 && g.WidthMm <= 5000 && g.HeightMm >= 10 && g.HeightMm <= 5000;
                        if (g != null && (!g.IsCustom || fc.Paper == null || saneCustom)) { fc.Paper = g; paperAuto = true; }
                    }
                    bool rotated = FrameScanner.NeedsRotation(wMm, hMm, fc.Paper, cfg.RotateToBestFit);

                    ObjectId layoutId = ObjectId.Null;
                    string layoutName = "";
                    try
                    {
                        BlockTableRecord btr = tr.GetObject(br.OwnerId, OpenMode.ForRead) as BlockTableRecord;
                        if (btr != null)
                        {
                            layoutId = FrameScanner.GetLayoutId(btr, tr);
                            layoutName = btr.Name ?? "";
                        }
                    }
                    catch { }

                    SheetItem item = new SheetItem
                    {
                        Seq = seq,
                        Index = seq,
                        BlockName = name,
                        Config = fc,
                        BlockId = id,
                        LayoutId = layoutId,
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
                        MetaSource = BuildMetaSource(meta, paperAuto, cw, ch, sc, boundaryAbnormal)
                                     + (f == null ? "；未录入·自动识别（块名不在图框库，纸张按实测自动识别，请核对）" : ""),
                        PaperAutoDetected = paperAuto,
                        PaperFromLibrary = FrameScanner.IsLibraryPaperKept(f, fc.Paper),
                        PosAutoDetected = meta.DrawNoPos.HasValue || meta.TitlePos.HasValue,
                        UnknownFrame = (f == null),
                        Center = new Point3d(
                            (wcs.MinPoint.X + wcs.MaxPoint.X) / 2,
                            (wcs.MinPoint.Y + wcs.MaxPoint.Y) / 2, 0)
                    };
                    try
                    {
                        SheetPrintSize psz = PrintSizing.Resolve(item, cfg);
                        if (psz.Valid) item.Rotated = psz.Rotated;
                    }
                    catch { }
                    item.FileStem = Naming.BuildFileName(item, cfg, seq);
                    res.Added.Add(item);
                    existingIds.Add(id);
                    seq++;

                    if (string.IsNullOrEmpty(item.DrawNo) && string.IsNullOrEmpty(item.Title)) noMeta++;
                    if (boundaryAbnormal) abnormal++;
                }
                tr.Commit();
            }
            // ★ P0-6：本路径不走文字缓存，结束时必须复位空间限定，否则会污染后续读值
            AttrReader.SetScanSpace(ObjectId.Null);

            if (res.Added.Count > 0)
                res.Notes.Add("已加入 " + res.Added.Count + " 张图框。");
            if (skippedDup > 0)
                res.Notes.Add("已跳过 " + skippedDup + " 个重复选择（已在清单里，不重复加入、不覆盖已改数据）。");
            if (skippedNonBlock > 0)
                res.Notes.Add("已跳过 " + skippedNonBlock + " 个非块对象（该对象不是块参照）。");
            if (noMeta > 0)
                res.Notes.Add("其中 " + noMeta + " 张没有读到图号/图名，已标「待补充」，可在清单里手动填写。");
            if (abnormal > 0)
                res.Notes.Add("其中 " + abnormal + " 张边界异常（取不到框，或动态块显示范围与块定义范围差异大），请核对后再导出。");
            if (res.Added.Count == 0 && skippedDup == 0 && skippedNonBlock == 0)
                res.Notes.Add("没有加入任何图框。");
            return res;
        }

        /// <summary>点选行的备注：来源「点选」+ 图号来源 + 纸张自动/实测 + 位置自动 + 待补充/边界异常。
        /// 实测尺寸显示「插入比例还原后」的尺寸（与纸张识别同一依据），比例不是 1 时后缀 @1:100。</summary>
        private static string BuildMetaSource(SheetMeta meta, bool paperAuto, double cw, double ch, Scale3d sc, bool boundaryAbnormal)
        {
            string src = "点选";
            if (!string.IsNullOrEmpty(meta.Source)) src += "·" + meta.Source;
            if (!string.IsNullOrEmpty(meta.DrawNo) && !string.IsNullOrEmpty(meta.DrawNoFrom))
                src += "；图号←" + meta.DrawNoFrom;
            if (paperAuto)
                src += "；纸张自动；实测" + ((int)Math.Round(cw)).ToString()
                     + "×" + ((int)Math.Round(ch)).ToString() + "mm" + FrameScanner.ScaleNote(sc);
            if (meta.DrawNoPos.HasValue || meta.TitlePos.HasValue)
                src += "；位置自动";
            if (string.IsNullOrEmpty(meta.DrawNo) && string.IsNullOrEmpty(meta.Title))
                src += "；待补充";
            if (boundaryAbnormal)
                src += "；边界异常";
            return src;
        }
    }
}
