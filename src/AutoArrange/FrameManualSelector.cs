using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot.AutoArrange
{
    /// <summary>
    /// 增量需求1：手动选择图框（单选/框选），与全图扫描并行。
    /// 完全复用 BlockPicker（点选识别+属性读取，与全图扫描同一套逻辑）和
    /// FrameScanner.ScanInRegions（框选范围识别），本类只做「拿回图框 + 去重 + 图层过滤」，
    /// 不改任何 DWG 实体、不触发写入、不碰原有扫描/编号/写入业务。
    /// CAD 交互的让权（Ui.StartInteraction）由调用窗体负责，本类不弹窗、不 Hide 窗体。
    /// </summary>
    internal static class FrameManualSelector
    {
        /// <summary>选取来源，写入 ArrangeRecord.Source（表格新增「来源」列）。</summary>
        internal const string SourceScan = "自动扫描";
        internal const string SourcePick = "手动点选";
        internal const string SourceWindow = "手动框选";

        internal sealed class PickOutcome
        {
            public List<SheetItem> Sheets = new List<SheetItem>();
            public List<string> Notes = new List<string>();
            /// <summary>Esc：用户整批取消，调用方不得改动现有表格数据。</summary>
            public bool Canceled;
        }

        /// <summary>
        /// 手动点选：一次 GetSelection 拿全部块参照回车结束、Esc 取消。
        /// 复用 BlockPicker.PickAndBuildSheets —— 识别/属性读取/纸张与全图扫描完全一致。
        /// existingIds 是表格里已有的 BlockId，重复点选不重复加入（BlockPicker 内部已去重）。
        /// </summary>
        internal static PickOutcome PickSingle(Document owner, FrameLibrary lib, GlobalConfig cfg,
                                               HashSet<ObjectId> existingIds, int startSeq)
        {
            PickOutcome outcome = new PickOutcome();
            if (owner == null || owner.Editor == null || owner.Database == null)
            {
                outcome.Notes.Add("采集图不可用，请重新扫描。");
                return outcome;
            }
            BlockPicker.PickResult pr = BlockPicker.PickAndBuildSheets(owner, lib, cfg, existingIds, startSeq);
            if (pr == null)
            {
                outcome.Notes.Add("没有打开的图纸。");
                return outcome;
            }
            outcome.Canceled = pr.Canceled;
            outcome.Sheets.AddRange(pr.Added);
            outcome.Notes.AddRange(pr.Notes);
            return outcome;
        }

        /// <summary>
        /// 手动框选：拉矩形范围，识别框内符合当前模板的图框块，批量返回。
        /// 复用 FrameScanner.ScanInRegions —— 框选交叠比筛选、图框识别、图号图名读取
        /// 与批打「手动框选范围」完全一致；只认范围内的块，框外一律不收。
        /// 图层过滤沿用 _includeFrozen 口径：默认跳过冻结/锁定/关闭图层。
        /// </summary>
        internal static PickOutcome PickWindow(Document owner, FrameLibrary lib, GlobalConfig cfg,
                                               HashSet<ObjectId> existingIds, bool includeFrozen,
                                               int startSeq)
        {
            PickOutcome outcome = new PickOutcome();
            if (owner == null || owner.Database == null)
            {
                outcome.Notes.Add("没有打开的图纸。");
                return outcome;
            }

            // 框选范围（Esc=整批取消，回车结束）。这里不画临时编号，交给预览模块按复选框决定。
            // ★ v3.6.7：必须用采集图自己的 Editor 交互，绝不拿 MdiActiveDocument 的编辑器。
            AcadUtil.PickRegionsResult rr = AcadUtil.PickRegionsWcsEx(
                owner.Editor,
                "\n框选图框范围（拉矩形，回车结束，Esc 取消）: ",
                "\n继续框选（回车结束）: ", true);
            if (rr == null || rr.Cancelled)
            {
                outcome.Canceled = true;
                return outcome;
            }
            List<Extents2d> regions = rr.Regions;
            if (regions == null || regions.Count == 0)
            {
                outcome.Notes.Add("没有框选到任何范围。");
                return outcome;
            }

            List<SheetItem> scanned;
            using (owner.LockDocument())
                scanned = FrameScanner.ScanInRegions(owner.Database, lib, cfg, regions).Sheets;

            int added = 0, skippedDup = 0, skippedLayer = 0;
            using (Transaction tr = owner.Database.TransactionManager.StartTransaction())
            {
                foreach (SheetItem s in scanned)
                {
                    if (s == null || s.BlockId.IsNull) continue;
                    if (existingIds == null) existingIds = new HashSet<ObjectId>();
                    if (existingIds.Contains(s.BlockId)) { skippedDup++; continue; }
                    if (!includeFrozen && IsHiddenLayer(s.BlockId, tr)) { skippedLayer++; continue; }
                    s.Seq = startSeq + added;
                    s.Index = s.Seq;
                    s.FileStem = Naming.BuildFileName(s, cfg, s.Seq);
                    outcome.Sheets.Add(s);
                    existingIds.Add(s.BlockId);
                    added++;
                }
                tr.Commit();
            }

            if (added > 0) outcome.Notes.Add("框选加入 " + added + " 张图框。");
            if (skippedDup > 0) outcome.Notes.Add("跳过 " + skippedDup + " 个已在表格里的图框。");
            if (skippedLayer > 0) outcome.Notes.Add("跳过 " + skippedLayer + " 个冻结/锁定/关闭图层上的图框（要包含请在窗口勾选「包含冻结/锁定图层」）。");
            if (added == 0 && skippedDup == 0 && skippedLayer == 0)
                outcome.Notes.Add("框内没有识别到符合当前模板的图框块。");
            return outcome;
        }

        /// <summary>块参照所在图层是否冻结/锁定/关闭——与全图扫描口径一致。</summary>
        private static bool IsHiddenLayer(ObjectId blockId, Transaction tr)
        {
            try
            {
                BlockReference br = tr.GetObject(blockId, OpenMode.ForRead) as BlockReference;
                if (br == null) return true;
                LayerTableRecord layer = tr.GetObject(br.LayerId, OpenMode.ForRead) as LayerTableRecord;
                if (layer == null) return false;
                return layer.IsFrozen || layer.IsLocked || layer.IsOff;
            }
            catch { return false; }
        }

        /// <summary>表格已有图框的 BlockId 集合（交给窗体在追加前构造，避免重复）。</summary>
        internal static HashSet<ObjectId> ExistingIds(IEnumerable<SheetItem> sheets)
        {
            HashSet<ObjectId> set = new HashSet<ObjectId>();
            if (sheets == null) return set;
            foreach (SheetItem s in sheets)
                if (s != null && !s.BlockId.IsNull) set.Add(s.BlockId);
            return set;
        }
    }
}
