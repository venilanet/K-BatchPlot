using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;

namespace MPlot.AutoFrame
{
    /// <summary>一条套框任务：区域 + 匹配 + 排版 + 是否执行。</summary>
    internal sealed class FrameTask
    {
        public int Seq;
        public AFRegion Region;
        public AFScaleMatch Match;
        public AFPlacement Placement;
        public bool Include = true;
        public string Status = "待确认";
        public string Note = "";
    }

    /// <summary>
    /// AutoFrameEngine：整体流程调度。
    /// 扫描 → 识别 → 匹配 → 排版 → 预览 → 确认写入。
    /// ★ 全程绑定采集图 owner；绝不把 A 图数据写到 B 图。
    /// </summary>
    internal static class AutoFrameEngine
    {
        internal sealed class EngineOptions
        {
            public bool IncludeXref = false;
            public bool IncludeNested = true;
            public bool UseEntityBounds = true;   // 手动框选 B 模式
        }

        internal sealed class Plan
        {
            public List<FrameTask> Tasks = new List<FrameTask>();
            public string Message = "";
            public int ScannedEntities;
            public int ExistingFrames;
            public int Regions;
        }

        /// <summary>生成套框计划（不写库、只计算）。手动区域强制保留，不被自动识别覆盖。</summary>
        internal static Plan BuildPlan(Document owner, AutoFrameConfig cfg, EngineOptions opt)
        {
            Plan plan = new Plan();
            if (owner == null || owner.Database == null)
            {
                plan.Message = "采集图已关闭，请重新打开并扫描";
                return plan;
            }

            // 单位确认：none/未知 → 阻止，不静默按 mm 算
            string unit = cfg.ModelUnit;
            if (cfg.DetectUnitFromInsunits) unit = FrameTemplateManager.DetectUnit(owner.Database);
            if (string.IsNullOrEmpty(unit) || unit == "none")
            {
                plan.Message = "图纸单位未确认（INSUNITS=无单位）。请在设置里手动指定 mm/cm/m 后再扫描，避免套错尺寸。";
                AutoFrameLog.Warn(plan.Message);
                return plan;
            }
            double mmPerUnit = PlacementEngine.UnitToMm(unit);

            // 1) 扫描 + 识别
            FrameLibrary lib = null;
            try { lib = FrameLibrary.Load(); } catch { }
            DrawingScanner.ScanOutcome scan = DrawingScanner.Scan(owner, lib, opt.IncludeXref, opt.IncludeNested);
            plan.ScannedEntities = scan.TotalScanned;
            plan.ExistingFrames = scan.ExistingFrames;
            if (!string.IsNullOrEmpty(scan.Warning) && scan.Entities.Count == 0)
            {
                plan.Message = scan.Warning;
                return plan;
            }
            List<AFRegion> regions = RegionDetector.Detect(scan.Entities, cfg.Region);
            plan.Regions = regions.Count;

            // 2) 模板校准闸门：
            //   ★ 自动匹配模式：未校准模板不参与（防止拿纸张名义尺寸套错）。
            //   ★ 固定图框模式：用户已显式指定某个模板，且导入的真实 dwg 自带实测外框，
            //     应尊重用户选择——从「全部模板」解析指定名，不再被校准闸门过滤。
            //     否则选了「指定 A0」却因 A0 未校准而静默回退 A1-H（真机截图实锤）。
            bool fixedMode = cfg.Scale != null && cfg.Scale.Priority == 2;
            List<AFFrameSpec> usableFrames = new List<AFFrameSpec>();
            if (cfg.Frames != null)
                for (int i = 0; i < cfg.Frames.Count; i++)
                    if (cfg.Frames[i] != null && cfg.Frames[i].Calibrated) usableFrames.Add(cfg.Frames[i]);
            List<AFFrameSpec> matchPool = fixedMode ? cfg.Frames : usableFrames;
            if (matchPool == null || matchPool.Count == 0)
            {
                plan.Message = fixedMode
                    ? "没有可用的图框模板。请先在模板管理里导入或确认图框模板。"
                    : "没有已校准的图框模板。请先在模板管理里确认每个图框的单位与有效绘图区，再执行。";
                return plan;
            }

            // 3) 匹配 + 排版
            // ★ 用户定案 2026-12-13：默认固定 A1-H + 1:100，矩形即图框。
            //   若用户显式选了非固定模式(Priority≠2)，保留旧的自动挑图框逻辑；
            //   否则一律用 Fixed()+Direct()，避免小区域被塞进 A4。
            //   ★ 固定模式用 matchPool(全部模板)，自动模式用 usableFrames(已校准)。
            for (int i = 0; i < regions.Count; i++)
            {
                AFRegion r = regions[i];
                FrameTask t = new FrameTask();
                t.Seq = i + 1;
                t.Region = r;
                t.Match = fixedMode
                    ? ScaleMatcher.Fixed(matchPool, cfg.Scale)
                    : ScaleMatcher.Best(r.Width, r.Height, usableFrames, cfg.Scale);
                if (t.Match == null || !t.Match.Feasible)
                {
                    t.Status = "无法匹配";
                    t.Note = t.Match == null ? "无匹配方案" : t.Match.Note;
                    t.Placement = new AFPlacement { RegionId = r.Id, Note = t.Note };
                }
                else
                {
                    t.Placement = fixedMode
                        ? PlacementEngine.Direct(r, t.Match, mmPerUnit)
                        : PlacementEngine.Place(r, t.Match, cfg.Placement);
                    t.Status = "已匹配";
                    t.Note = t.Match.Note;
                }
                plan.Tasks.Add(t);
            }

            // 4) 多图框碰撞处理（只平移图框，不动原始图形）
            List<AFPlacement> placements = new List<AFPlacement>();
            for (int i = 0; i < plan.Tasks.Count; i++)
                if (plan.Tasks[i].Placement != null && plan.Tasks[i].Placement.FrameBox != null)
                    placements.Add(plan.Tasks[i].Placement);
            // ★ 固定模式(矩形即图框)下不做自动错开：平移会破坏「图框居中于图形」的硬要求。
            //   仅在非固定(自动识别)模式下保留碰撞错开。
            if (cfg.Placement.CollisionMode == 1 && !fixedMode)
                PlacementEngine.ResolveCollisions(placements, cfg.Placement);

            // ★ 固定模式：检测图框重叠，只标记预警不平移（居中优先）。
            //   把风险写回任务 Note + 计划汇总消息，让用户在预览/执行前能看到，而不是事后发现。
            if (fixedMode && placements.Count > 1)
            {
                int overlaps = PlacementEngine.MarkOverlaps(placements, cfg.Placement.MinFrameGap);
                if (overlaps > 0)
                {
                    for (int i = 0; i < plan.Tasks.Count; i++)
                        if (plan.Tasks[i].Placement != null && plan.Tasks[i].Placement.RiskOverlap)
                            plan.Tasks[i].Note += "（⚠图框与其他图框重叠，居中优先未平移，请调整框选或比例）";
                    plan.Message += " 警告：" + overlaps + " 个图框重叠（居中优先未自动错开）。";
                    AutoFrameLog.Warn("固定比例模式检测到 " + overlaps + " 个图框重叠，已标记未平移");
                }
            }
            // 容量预警汇总：图形装不下绘图区的任务数
            int over = 0;
            for (int i = 0; i < placements.Count; i++)
                if (placements[i] != null && !placements[i].Fits) over++;
            if (over > 0)
                plan.Message += " 警告：" + over + " 个图形在当前比例下装不下图框，请核对预览（红色）。";

            // 5) 已有图框区域默认跳过
            if (scan.Entities != null)
                for (int i = 0; i < plan.Tasks.Count; i++)
                {
                    AFRegion r = plan.Tasks[i].Region;
                    if (RoughlyHasExistingFrame(r, scan.Entities))
                    {
                        plan.Tasks[i].Include = false;
                        plan.Tasks[i].Note += "（该区域已有图框，默认跳过）";
                    }
                }

            // ★ 修复：把前面累加的风险警告保留下来，别被基础消息覆盖（否则预览/状态栏看不到装不下、重叠预警）。
            string warn = plan.Message;
            plan.Message = "扫描 " + plan.ScannedEntities + " 个图元，识别 " + plan.Regions
                         + " 个平面图，已有图框 " + plan.ExistingFrames + " 个。请核对预览后执行。";
            if (!string.IsNullOrEmpty(warn)) plan.Message += warn;
            return plan;
        }

        /// <summary>区域范围内是否已有图框（粗略：已有图框块中心落在区域内）。</summary>
        private static bool RoughlyHasExistingFrame(AFRegion r, IList<AFEntity> entities)
        {
            if (r == null || r.Box == null || entities == null) return false;
            for (int i = 0; i < entities.Count; i++)
            {
                AFEntity e = entities[i];
                if (e == null || !e.IsFrame || e.Box == null) continue;
                if (r.Box.Intersects(e.Box)) return true;
            }
            return false;
        }

        /// <summary>
        /// 把手动框选区域并入计划（手动优先，不被自动识别覆盖）。
        /// ★ 用户定案 2026-12-13：矩形就是图框本身——一个矩形一个图框，
        ///   固定用 cfg 指定图框(默认A1-H)+指定比例(默认1:100)，不再按尺寸挑最小图框。
        /// </summary>
        internal static void MergeManualRegions(Plan plan, IList<AFRegion> manual,
                                                IList<AFFrameSpec> frames, AutoFrameConfig cfg)
        {
            if (plan == null || manual == null) return;
            double mmPerUnit = PlacementEngine.UnitToMm(cfg == null ? "mm" : cfg.ModelUnit);
            for (int i = 0; i < manual.Count; i++)
            {
                AFRegion r = manual[i];
                FrameTask t = new FrameTask();
                t.Seq = plan.Tasks.Count + 1;
                t.Region = r;
                t.Match = ScaleMatcher.Fixed(frames, cfg.Scale);
                bool ok = t.Match != null && t.Match.Feasible;
                t.Placement = ok ? PlacementEngine.Direct(r, t.Match, mmPerUnit)
                                 : new AFPlacement { RegionId = r.Id };
                t.Status = ok ? "已匹配" : "无法匹配";
                t.Note = ok ? t.Match.Note : "没有可用图框模板";
                if (ok && t.Placement != null)
                {
                    if (!t.Placement.Fits)
                        t.Note += "（⚠图形超出绘图区，当前比例装不下，建议改大比例或换大图框）";
                    t.Note += "（居中于" + (string.IsNullOrEmpty(t.Placement.CenterBasis)
                                  ? "框选区" : (t.Placement.CenterBasis == "graphics" ? "图形" : "框选区")) + "）";
                }
                plan.Tasks.Add(t);
            }
            // 手动框选同样做重叠检测：居中优先不平移，只标记预警。
            List<AFPlacement> mp = new List<AFPlacement>();
            for (int i = 0; i < plan.Tasks.Count; i++)
                if (plan.Tasks[i].Placement != null && plan.Tasks[i].Placement.FrameBox != null
                    && !string.IsNullOrEmpty(plan.Tasks[i].Placement.CenterBasis))
                    mp.Add(plan.Tasks[i].Placement);
            if (mp.Count > 1)
            {
                int overlaps = PlacementEngine.MarkOverlaps(mp, cfg == null ? 0 : cfg.Placement.MinFrameGap);
                if (overlaps > 0)
                    for (int i = 0; i < plan.Tasks.Count; i++)
                        if (plan.Tasks[i].Placement != null && plan.Tasks[i].Placement.RiskOverlap)
                            plan.Tasks[i].Note += "（⚠图框重叠，居中优先未平移）";
            }
        }

        /// <summary>生成预览项：蓝=区域、绿=可套图框、黄=风险、红=无法匹配。</summary>
        internal static List<FramePreview.Item> BuildPreview(Plan plan)
        {
            List<FramePreview.Item> items = new List<FramePreview.Item>();
            if (plan == null) return items;
            for (int i = 0; i < plan.Tasks.Count; i++)
            {
                FrameTask t = plan.Tasks[i];
                if (t == null || t.Region == null || t.Region.Box == null) continue;
                items.Add(new FramePreview.Item { Rect = t.Region.Box, ColorIndex = 5 }); // 区域蓝
                if (t.Placement != null && t.Placement.FrameBox != null)
                {
                    short c = t.Status == "无法匹配" ? (short)1
                            : t.Status == "已匹配" ? (short)3 : (short)2; // 红/绿/黄
                    // ★ 风险可视化：装不下(红) / 图框重叠(黄) 覆盖默认绿色，预览即可发现，不等执行后才发现。
                    if (!t.Placement.Fits || t.Status == "无法匹配") c = (short)1;
                    else if (t.Placement.RiskOverlap) c = (short)2;
                    items.Add(new FramePreview.Item { Rect = t.Placement.FrameBox, ColorIndex = c, Z = 1 });
                }
            }
            return items;
        }
    }
}
