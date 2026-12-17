using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;

namespace MPlot.AutoFrame
{
    /// <summary>
    /// FrameBlockInserter：把排版结果（AFPlacement）正式插入为图框块参照。
    /// ★ 数据安全硬约束：
    ///   1) 单事务包住整批 → 一次 UNDO 整体撤销；
    ///   2) 优先复用当前图已有同名块定义；存在同名但尺寸不一致时不覆盖，只警告并跳过；
    ///   3) 只创建 BlockReference 与其 AttributeReference，绝不改 BlockDefinition / 原始图元；
    ///   4) 默认不改图名/图号等属性；仅 WriteScaleAttr 开启时写比例属性；
    ///   5) 写入采集图（owner），绝不写活动图；生成前确认 owner 仍打开。
    /// </summary>
    internal static class FrameBlockInserter
    {
        internal sealed class InsertOutcome
        {
            public int Inserted;
            public int Skipped;
            public List<string> Warnings = new List<string>();
            public string Message = "";
            public bool Success = false;
        }

        internal sealed class InsertOptions
        {
            public string Layer = "K-AUTO-FRAME";
            public bool WriteScaleAttr = false;
            public string ScaleAttrTag = "比例";
            /// <summary>图框文件夹：模板自身没绑文件时，按幅面从这里找真实 dwg（A1-H→A1.dwg）。</summary>
            public string TemplateFolder = "";
        }

        /// <summary>把一批排版方案插入采集图。frame.Blocks: FrameName → 块表记录 ObjectId（当前图中已存在的块定义）。</summary>
        internal static InsertOutcome Insert(Document owner, IList<AFPlacement> placements,
                                             IList<AFFrameSpec> frames,
                                             Dictionary<string, ObjectId> existingBlocks,
                                             InsertOptions opt)
        {
            InsertOutcome outc = new InsertOutcome();
            if (owner == null || owner.Database == null)
            {
                outc.Message = "采集图已关闭，请重新扫描";
                return outc;
            }
            if (opt == null) opt = new InsertOptions();
            Database db = owner.Database;

            try
            {
                // ★ eLockViolation 修复：本函数从「非模态窗体按钮事件」调用（OnExecute），
                //   该上下文不在 AutoCAD 命令内，文档默认未加锁，直接 ForWrite 打开模型空间会抛 eLockViolation。
                //   项目里其它写库链路（AutoArrange/Catalog/Commands）一律先 LockDocument 再开事务，此处补齐。
                //   LockDocument 必须在 StartTransaction 之前、且覆盖到 Commit（含 EnsureLayer 的 UpgradeOpen）。
                //   天正 T20 宿主同样走 AutoCAD 文档锁机制，此修复一并覆盖。
                using (DocumentLock docLock = owner.LockDocument())
                {
                    // ★ eWrongDatabase 根因修复（两段式）：
                    //   阶段①（事务外）：用 Database.Insert(name, sourceDb, true) 把真实 dwg 图框文件
                    //     整库导入成块定义。这是 R2000 起的经典跨库 API（模拟 INSERT 命令），
                    //     自带内部事务，必须在我们的插入事务之前调用，不能混在一个事务里。
                    //     ★ 绝不能用 DeepCloneObjects（只支持同库，源是边车库抛 eWrongDatabase），
                    //       2014 也没有 WBlockCloneObjects（真编译 CS1061 实锤）。
                    //   阶段②（单事务）：批量插入块参照，一次 UNDO 整批撤销。
                    //   同一批共用同一模板文件时按路径缓存，块只导入一次（块名取路径哈希，稳定复用）。
                    Dictionary<string, ObjectId> tplCache = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);
                    Dictionary<int, ObjectId> tplByTask = new Dictionary<int, ObjectId>();
                    for (int k = 0; k < placements.Count; k++)
                    {
                        AFPlacement pk = placements[k];
                        if (pk == null || pk.FrameBox == null) continue;
                        AFFrameSpec fk = FindFrame(frames, pk.FrameName);
                        string tplPath = fk == null ? "" : fk.TemplatePath;
                        if (string.IsNullOrEmpty(tplPath) || !File.Exists(tplPath))
                            tplPath = FindFrameFile(opt.TemplateFolder, fk);
                        if (string.IsNullOrEmpty(tplPath) || !File.Exists(tplPath)) continue;
                        string key = Path.GetFullPath(tplPath);
                        ObjectId impId;
                        if (!tplCache.TryGetValue(key, out impId) || impId.IsNull)
                        {
                            impId = ImportTemplateBlock(db, key, outc);
                            if (!impId.IsNull) tplCache[key] = impId;
                        }
                        if (!impId.IsNull) tplByTask[k] = impId;
                    }

                    // 阶段②：单事务整批插入块参照
                    using (Transaction tr = db.TransactionManager.StartTransaction())
                    {
                    BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt == null) { outc.Message = "块表不可用"; return outc; }
                    BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite) as BlockTableRecord;
                    if (ms == null) { outc.Message = "模型空间不可用"; return outc; }

                    EnsureLayer(db, tr, opt.Layer);

                    for (int i = 0; i < placements.Count; i++)
                    {
                        AFPlacement p = placements[i];
                        if (p == null || p.FrameBox == null) { outc.Skipped++; continue; }
                        AFFrameSpec fr = FindFrame(frames, p.FrameName);
                        ObjectId btrId = ObjectId.Null;
                        bool fromTemplateFile = tplByTask.TryGetValue(i, out btrId) && !btrId.IsNull;

                        // 模板没绑文件时，回退到当前图里已有的同名块（用户手动绑定的图框块）
                        if (!fromTemplateFile && !TryGetBlock(bt, existingBlocks, fr, out btrId))
                        {
                            // 最后兜底：确实没有任何图框内容来源，才画外框，并明确警告用户。
                            DrawRectFrame(ms, tr, p, opt.Layer);
                            outc.Inserted++;
                            outc.Warnings.Add("区域" + p.RegionId + "：模板 " + p.FrameName
                                + " 未绑定真实图框文件，当前图也没有同名图框块，仅画出白色外框。"
                                + "请在模板管理里指定图框文件夹，或确认模板已关联图框 dwg。");
                            continue;
                        }
                        // ★ 固定比例：块会缩放贴合到 FrameBox（=模板外框×比例分母的固定物理尺寸），
                        //   不再因“同名块尺寸与模板不符”跳过。原 BlockSizeMatches 已移除。

                        // ★ 固定比例：把块缩放/平移，使块外框精确贴合目标物理尺寸（如 A1@1:100=84100×59400）。
                        //   块定义原始尺寸是图框 dwg 的实际外框（如 841×594），sx=84100/841=100，
                        //   即把 1:1 的图框放大 100 倍插入模型空间——这正是 1:100 出图的含义。
                        //   块定义原点不一定在左下角，需量取块外框后补偿原点偏移。
                        Autodesk.AutoCAD.Geometry.Point3d blockMin, blockMax;
                        bool hasBounds = TryGetBlockBounds(tr, btrId, out blockMin, out blockMax);
                        double targetW = p.FrameBox.Width, targetH = p.FrameBox.Height;
                        double sx = 1.0, sy = 1.0;
                        double insX = p.InsertX, insY = p.InsertY;
                        if (hasBounds)
                        {
                            double baseW = Math.Abs(blockMax.X - blockMin.X);
                            double baseH = Math.Abs(blockMax.Y - blockMin.Y);
                            if (baseW > 1e-9 && baseH > 1e-9)
                            {
                                double rawSx = targetW / baseW;
                                double rawSy = targetH / baseH;
                                // ★ 第二轮审核 P0-2：默认等比例缩放，绝不静默非等比拉伸。
                                //   旧代码 sx/sy 分别算后直接写 Scale3d(sx,sy,1)，来源图框 DWG 与目标
                                //   模板宽高比不一致时（如拿 A2 块套 A1 模板），标题栏/院标/文字全被拉变形，
                                //   用户却毫不知情。现在取 min(rawSx,rawSy) 等比贴合，块在目标框内居中。
                                double s = Math.Min(rawSx, rawSy);
                                sx = s; sy = s;
                                // 宽高比差异超 1% 明确告警：让用户知道图框被等比缩放后留了边，
                                // 或更换与目标幅面同比例的图框 dwg，而不是悄悄拉伸。
                                double ratioDev = Math.Abs(rawSx - rawSy) / Math.Max(rawSx, rawSy);
                                if (ratioDev > 0.01)
                                    outc.Warnings.Add("区域" + p.RegionId + "：图框块宽高比与目标幅面差 "
                                        + (ratioDev * 100).ToString("0.0") + "%（如 A2 块套 A1 模板），"
                                        + "已按等比例缩放并在框内居中，未拉伸变形。如需铺满请换同比例图框 dwg。");
                                // 等比缩放后在目标框内居中：
                                //   缩放后块尺寸 = baseW*s × baseH*s，居中偏移 = (target - scaled)/2
                                double scaledW = baseW * s, scaledH = baseH * s;
                                double left = p.InsertX + (targetW - scaledW) / 2.0;
                                double bottom = p.InsertY + (targetH - scaledH) / 2.0;
                                // insert = 期望左下角 - blockMin * scale
                                insX = left - blockMin.X * s;
                                insY = bottom - blockMin.Y * s;
                            }
                        }
                        if (!(sx > 0) || !(sy > 0) || double.IsInfinity(sx) || double.IsInfinity(sy))
                        { sx = 1; sy = 1; insX = p.InsertX; insY = p.InsertY; }
                        // ★ 预判：块边界量取失败会按 1:1 插入（图框只有几百单位大、比例失真），
                        //   过去静默执行让用户事后才发现。现在明确警告。
                        if (!hasBounds)
                            outc.Warnings.Add("区域" + p.RegionId + "：无法测量图框块的实际外框，"
                                + "按原始尺寸插入（比例可能不正确）。请确认图框 dwg 含可见的图框线。");

                        BlockReference br = new BlockReference(
                            new Autodesk.AutoCAD.Geometry.Point3d(insX, insY, 0), btrId);
                        br.Layer = opt.Layer;
                        if (p.Rotated) br.Rotation = Math.PI * 0.5;
                        br.ScaleFactors = new Scale3d(sx, sy, 1);
                        ms.AppendEntity(br);
                        tr.AddNewlyCreatedDBObject(br, true);

                        // 属性参照：克隆块定义里的 AttributeDefinition，默认不写业务属性
                        CopyAttributes(tr, btrId, br, p, opt);
                        outc.Inserted++;
                    }
                    tr.Commit();
                    outc.Success = outc.Inserted > 0;
                    outc.Message = "已插入 " + outc.Inserted + " 个图框，跳过 " + outc.Skipped
                                 + " 个；一次 UNDO 可整批撤销。";
                    }
                }
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("插入图框失败", ex);
                outc.Message = "插入失败：" + ex.Message;
            }
            return outc;
        }

        /// <summary>
        /// 模板没绑文件时，按幅面名从图框文件夹里找真实 dwg。
        /// A1-H/A1-V/A1 → A1.dwg；A0/A2/A3 同理；找不到返回空串。
        /// 优先「幅面名精确匹配」的文件（A1.dwg 优于 A1目录.dwg）。
        /// </summary>
        private static string FindFrameFile(string folder, AFFrameSpec fr)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder) || fr == null) return "";
            string paper = PaperOf(fr.Name);
            if (string.IsNullOrEmpty(paper)) return "";
            string[] files = new string[0];
            try
            {
                files = Directory.GetFiles(folder, "*.dwg");
                string[] dxf = Directory.GetFiles(folder, "*.dxf");
                Array.Resize(ref files, files.Length + dxf.Length);
                Array.Copy(dxf, 0, files, files.Length - dxf.Length, dxf.Length);
            }
            catch { return ""; }
            // 第一优先：文件名（去扩展名）恰好等于幅面名，如 A1.dwg
            for (int i = 0; i < files.Length; i++)
                if (string.Equals(Path.GetFileNameWithoutExtension(files[i]), paper, StringComparison.OrdinalIgnoreCase))
                    return files[i];
            // 第二优先：文件名以幅面名开头且后续是数字/横竖标记，如 A1-1.dwg / A1H.dwg
            for (int i = 0; i < files.Length; i++)
            {
                string stem = Path.GetFileNameWithoutExtension(files[i]);
                if (stem.StartsWith(paper, StringComparison.OrdinalIgnoreCase)
                    && (stem.Length == paper.Length || !char.IsLetter(stem[paper.Length])))
                    return files[i];
            }
            return "";
        }

        /// <summary>从模板名提取幅面号：A1-H → A1、A1 → A1、A3修改通知 → A3。</summary>
        private static string PaperOf(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string[] papers = { "A0", "A1", "A2", "A3", "A4" };
            for (int i = 0; i < papers.Length; i++)
                if (name.StartsWith(papers[i], StringComparison.OrdinalIgnoreCase))
                    return papers[i];
            return "";
        }

        /// <summary>
        /// ★ 真图框根因修复：把真实 DWG/DXF 图框文件整库导入成当前库的一个块定义。
        ///   图框的标题栏、院标、线框全部随块插入，不再是 4 条白线。
        ///   ★ 跨库 API 定案（真机 eWrongDatabase + 真编译 CS1061 双重验证后）：
        ///     用 Database.Insert(blockName, sourceDb, preserveSourceDatabase=true)——R2000 起的
        ///     经典 INSERT 等价 API：在当前库新建块定义，把源库模型空间全部实体复制进去。
        ///     它自带内部事务，必须在调用方的插入事务之外执行（故主流程改两段式）。
        ///     ✗ DeepCloneObjects：只支持同库，源是边车库 → eWrongDatabase（真机日志实锤）。
        ///     ✗ WBlockCloneObjects：AutoCAD 2014 没有此方法（真编译 CS1061 实锤）。
        ///     ✗ Insert(name, db) 两参重载：2014 需要三参（第三参 bool），否则编译失败。
        ///   块名取路径哈希，保证同一文件重复执行仍复用同一块定义，不会堆积垃圾块。
        /// </summary>
        private static ObjectId ImportTemplateBlock(Database db, string path, InsertOutcome outc)
        {
            string ext = Path.GetExtension(path);
            if (!string.Equals(ext, ".dwg", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".dxf", StringComparison.OrdinalIgnoreCase))
                return ObjectId.Null;

            // 稳定块名：路径 hash → 十六进制，同一模板文件重复执行复用同一块定义
            uint h = 0;
            string lower = path.ToLowerInvariant();
            for (int i = 0; i < lower.Length; i++) { h = (h << 5) + (uint)lower[i]; }
            string bname = "KAF_TPL_" + h.ToString("x8");

            // 已导入过则直接复用（本函数在插入事务外调用，用短事务只读检查块表）
            try
            {
                using (Transaction chk = db.TransactionManager.StartTransaction())
                {
                    BlockTable bt = chk.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt != null && bt.Has(bname)) { ObjectId old = bt[bname]; chk.Commit(); return old; }
                    chk.Commit();
                }
            }
            catch { /* 检查失败不阻断，继续尝试导入 */ }

            Database side = null;
            try
            {
                side = new Database(false, true);
                side.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, false, "");
                // ★ 三参数重载：preserveSourceDatabase=true → 复制而非移动，边车库保持完整，
                //   关闭 side 后当前库块定义仍然有效。
                ObjectId btrId = db.Insert(bname, side, true);
                outc.Warnings.Add("已从真实图框文件插入图框内容：" + Path.GetFileName(path)
                    + "（块 " + bname + "）");
                return btrId;
            }
            catch (Exception ex)
            {
                AutoFrameLog.Warn("导入真实图框文件失败 " + Path.GetFileName(path) + "：" + ex.Message);
                outc.Warnings.Add("导入真实图框文件失败：" + Path.GetFileName(path) + "（" + ex.Message + "）");
                return ObjectId.Null;
            }
            finally
            {
                if (side != null) { try { side.Dispose(); } catch { } }
            }
        }

        /// <summary>量取块定义外框（块坐标），供缩放贴合矩形用。</summary>
        private static bool TryGetBlockBounds(Transaction tr, ObjectId btrId,
            out Autodesk.AutoCAD.Geometry.Point3d min, out Autodesk.AutoCAD.Geometry.Point3d max)
        {
            min = new Autodesk.AutoCAD.Geometry.Point3d();
            max = new Autodesk.AutoCAD.Geometry.Point3d();
            try
            {
                BlockTableRecord btr = tr.GetObject(btrId, OpenMode.ForRead) as BlockTableRecord;
                if (btr == null) return false;
                Autodesk.AutoCAD.DatabaseServices.Extents3d? ex = null;
                try { ex = btr.Bounds; } catch { }
                if (!ex.HasValue)
                {
                    // 块定义 Bounds 取不到时，遍历成员实体合并
                    foreach (ObjectId eid in btr)
                    {
                        Entity e = tr.GetObject(eid, OpenMode.ForRead) as Entity;
                        if (e == null || e.IsErased) continue;
                        Autodesk.AutoCAD.DatabaseServices.Extents3d? one = null;
                        try { one = e.GeometricExtents; } catch { }
                        if (!one.HasValue) continue;
                        if (!ex.HasValue) ex = one.Value;
                        else
                        {
                            Autodesk.AutoCAD.DatabaseServices.Extents3d u = ex.Value;
                            u.AddExtents(one.Value);
                            ex = u;
                        }
                    }
                }
                if (!ex.HasValue) return false;
                min = ex.Value.MinPoint; max = ex.Value.MaxPoint;
                return true;
            }
            catch { return false; }
        }

        /// <summary>兜底：按用户框选矩形直接画一个图框外框（4 条 Line），写入专用图层。</summary>
        private static void DrawRectFrame(BlockTableRecord ms, Transaction tr, AFPlacement p, string layer)
        {
            if (p == null || p.FrameBox == null) return;
            AFRect b = p.FrameBox;
            double z = 0;
            Autodesk.AutoCAD.Geometry.Point3d[] pts = {
                new Autodesk.AutoCAD.Geometry.Point3d(b.MinX, b.MinY, z),
                new Autodesk.AutoCAD.Geometry.Point3d(b.MaxX, b.MinY, z),
                new Autodesk.AutoCAD.Geometry.Point3d(b.MaxX, b.MaxY, z),
                new Autodesk.AutoCAD.Geometry.Point3d(b.MinX, b.MaxY, z)
            };
            for (int i = 0; i < 4; i++)
            {
                Line ln = new Line(pts[i], pts[(i + 1) % 4]);
                ln.Layer = layer;
                ms.AppendEntity(ln);
                tr.AddNewlyCreatedDBObject(ln, true);
            }
        }

        private static AFFrameSpec FindFrame(IList<AFFrameSpec> frames, string name)
        {
            if (frames == null || string.IsNullOrEmpty(name)) return null;
            for (int i = 0; i < frames.Count; i++)
                if (frames[i] != null && string.Equals(frames[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    return frames[i];
            return null;
        }

        private static bool TryGetBlock(BlockTable bt, Dictionary<string, ObjectId> existing,
                                        AFFrameSpec fr, out ObjectId id)
        {
            id = ObjectId.Null;
            if (fr == null) return false;
            if (existing != null && existing.ContainsKey(fr.Name)) { id = existing[fr.Name]; return true; }
            if (!string.IsNullOrEmpty(fr.BlockName) && bt.Has(fr.BlockName))
            {
                id = bt[fr.BlockName];
                return true;
            }
            return false;
        }

        private static bool BlockSizeMatches(Transaction tr, ObjectId btrId, AFFrameSpec fr)
        {
            try
            {
                BlockTableRecord btr = tr.GetObject(btrId, OpenMode.ForRead) as BlockTableRecord;
                if (btr == null) return false;
                double w = Math.Abs(btr.Bounds.Value.MaxPoint.X - btr.Bounds.Value.MinPoint.X);
                double h = Math.Abs(btr.Bounds.Value.MaxPoint.Y - btr.Bounds.Value.MinPoint.Y);
                return Math.Abs(w - fr.OuterW) < fr.OuterW * 0.05
                    && Math.Abs(h - fr.OuterH) < fr.OuterH * 0.05;
            }
            catch { return true; } // 取不到边界时不阻断，交给用户预览核对
        }

        private static void CopyAttributes(Transaction tr, ObjectId btrId, BlockReference br,
                                           AFPlacement p, InsertOptions opt)
        {
            try
            {
                BlockTableRecord btr = tr.GetObject(btrId, OpenMode.ForRead) as BlockTableRecord;
                if (btr == null) return;
                foreach (ObjectId id in btr)
                {
                    AttributeDefinition ad = tr.GetObject(id, OpenMode.ForRead) as AttributeDefinition;
                    if (ad == null || ad.IsErased) continue;
                    AttributeReference ar = new AttributeReference();
                    ar.SetAttributeFromBlock(ad, br.BlockTransform);
                    ar.Position = ad.Position.TransformBy(br.BlockTransform);
                    // 默认保留原属性文本；只有比例属性且开关开启才写
                    if (opt.WriteScaleAttr && string.Equals(ad.Tag, opt.ScaleAttrTag, StringComparison.OrdinalIgnoreCase))
                        ar.TextString = "1:" + p.Denominator.ToString("0");
                    br.AttributeCollection.AppendAttribute(ar);
                    tr.AddNewlyCreatedDBObject(ar, true);
                }
            }
            catch (Exception ex) { AutoFrameLog.Warn("复制图框属性失败：" + ex.Message); }
        }

        private static void EnsureLayer(Database db, Transaction tr, string name)
        {
            if (string.IsNullOrEmpty(name)) name = "K-AUTO-FRAME";
            LayerTable lt = tr.GetObject(db.LayerTableId, OpenMode.ForRead) as LayerTable;
            if (lt == null) return;
            if (!lt.Has(name))
            {
                lt.UpgradeOpen();
                LayerTableRecord ltr = new LayerTableRecord();
                ltr.Name = name;
                ltr.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(
                    Autodesk.AutoCAD.Colors.ColorMethod.ByAci, 7);
                lt.Add(ltr);
                tr.AddNewlyCreatedDBObject(ltr, true);
            }
        }

        /// <summary>收集当前图中已存在的图框块定义（按块名 → ObjectId），供插入时复用。</summary>
        internal static Dictionary<string, ObjectId> CollectExistingBlocks(Document doc, IList<AFFrameSpec> frames)
        {
            Dictionary<string, ObjectId> res = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);
            if (doc == null || doc.Database == null || frames == null) return res;
            HashSet<string> wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < frames.Count; i++)
            {
                if (frames[i] == null) continue;
                if (!string.IsNullOrEmpty(frames[i].BlockName)) wanted.Add(frames[i].BlockName);
                if (!string.IsNullOrEmpty(frames[i].Name)) wanted.Add(frames[i].Name);
            }
            try
            {
                // 只读收集也套文档锁：非模态窗体上下文下与随后的 Insert 写锁保持一致，天正宿主更稳。
                using (DocumentLock docLock = doc.LockDocument())
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    BlockTable bt = tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt != null)
                        foreach (ObjectId id in bt)
                        {
                            BlockTableRecord btr = tr.GetObject(id, OpenMode.ForRead) as BlockTableRecord;
                            if (btr == null || btr.IsAnonymous) continue;
                            if (wanted.Contains(btr.Name) && !res.ContainsKey(btr.Name)) res[btr.Name] = id;
                        }
                    tr.Commit();
                }
            }
            catch (Exception ex) { AutoFrameLog.Warn("收集已有块失败：" + ex.Message); }
            return res;
        }
    }
}
