using System;
using System.Collections.Generic;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;
using AcDoc = Autodesk.AutoCAD.ApplicationServices.Document;

namespace MPlot
{
    /// <summary>一条「清单 → 图框属性」写入请求（v4.0.13）。</summary>
    public sealed class FrameAttrEdit
    {
        /// <summary>调用方回查行的键（清单行下标字符串 / 自动编排的块句柄）。</summary>
        public string Key { get; set; }
        /// <summary>界面文字：第 N 行 · 图号 / 图框 句柄。</summary>
        public string Label { get; set; }
        public ObjectId BlockId { get; set; }
        public string NumberTag { get; set; }
        public string TitleTag { get; set; }
        public string OldDrawNo { get; set; }
        public string OldTitle { get; set; }
        public string NewDrawNo { get; set; }
        public string NewTitle { get; set; }
        /// <summary>false = 只参与查重/对比，不写入（自动编排里没勾选的行）。</summary>
        public bool Eligible { get; set; }
        public bool NumberChanged { get; set; }
        public bool TitleChanged { get; set; }
        /// <summary>v4.0.14：缺 TAG / 图上找不到属性时，允许退化成单行文字（清单写入才开，自动编排保持旧行为）。</summary>
        public bool AllowTextFallback { get; set; }
        /// <summary>本字段实际以单行文字写入，而不是写属性。</summary>
        public bool NumberAsText { get; set; }
        /// <summary>本字段实际以单行文字写入，而不是写属性。</summary>
        public bool TitleAsText { get; set; }
        /// <summary>★ v4.0.15：扫描时定位到的原文位置；单行文字兜底优先落回这里，找不到才用图框右下角。</summary>
        public Point3d? DrawNoPos { get; set; }
        public Point3d? TitlePos { get; set; }
        /// <summary>
        /// ★ v4.0.17：非块参照图框（图框不是块、图名图号是散落文字或还没有）写单行文字时的目标空间
        /// （模型空间 / 布局的图纸空间 BlockTableRecord）。NoBlock=true 时必须给值。
        /// </summary>
        public ObjectId SpaceId { get; set; }
        /// <summary>★ v4.0.17：显式标记本图框没有 BlockReference，只能写单行文字，绝不能按属性写。</summary>
        public bool NoBlock { get; set; }
        /// <summary>★ v4.0.17：图框短边（mm，纸面），用于单行文字字高自适应。</summary>
        public double FrameShortSideMm { get; set; }
        /// <summary>★ v4.0.19：图框短边（图纸单位，模型空间实测），字高按「纸面 4mm × 出图比例」换算。</summary>
        public double FrameShortSideUnits { get; set; }
        /// <summary>★ v4.0.20：该图框自己的出图比例分母（与比例列/打印同源：自动=实测÷纸张，手动锁定=锁定值）。
        /// 单行文字字高 = 纸面 4mm × 本分母自动反推（1:50→200、1:100→400、1:200→800）。</summary>
        public double FrameScaleDen { get; set; }

        public FrameAttrEdit()
        {
            Key = ""; Label = ""; NumberTag = ""; TitleTag = "";
            OldDrawNo = ""; OldTitle = ""; NewDrawNo = ""; NewTitle = "";
            Eligible = true;
            AllowTextFallback = false; NumberAsText = false; TitleAsText = false;
            SpaceId = ObjectId.Null; NoBlock = false; FrameShortSideMm = 0; FrameShortSideUnits = 0; FrameScaleDen = 0;
        }
    }

    public sealed class FrameAttrIssue
    {
        public string Key { get; set; }
        public string Label { get; set; }
        public string Message { get; set; }
        public FrameAttrIssue() { Key = ""; Label = ""; Message = ""; }
        public override string ToString() { return (Label ?? "") + "：" + (Message ?? ""); }
    }

    public sealed class FrameAttrPlan
    {
        public List<FrameAttrEdit> Writes { get; set; }
        public List<FrameAttrIssue> Skipped { get; set; }
        public List<FrameAttrIssue> Blocking { get; set; }
        public bool HasDuplicate { get; set; }
        public string DuplicateMessage { get; set; }
        public string ScopeNote { get; set; }
        public bool Blocked { get { return Blocking != null && Blocking.Count > 0; } }
        public FrameAttrPlan()
        {
            Writes = new List<FrameAttrEdit>();
            Skipped = new List<FrameAttrIssue>();
            Blocking = new List<FrameAttrIssue>();
            DuplicateMessage = ""; ScopeNote = "";
        }
        public string BlockingMessage
        {
            get
            {
                if (Blocking == null || Blocking.Count == 0) return "";
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < Blocking.Count; i++) sb.AppendLine(Blocking[i].ToString());
                return sb.ToString();
            }
        }
    }

    public sealed class FrameAttrWriteResult
    {
        public bool Committed { get; set; }
        public int Written { get; set; }
        public List<FrameAttrEdit> WrittenRows { get; set; }
        public List<FrameAttrIssue> Skipped { get; set; }
        public string Message { get; set; }
        public FrameAttrWriteResult()
        {
            WrittenRows = new List<FrameAttrEdit>();
            Skipped = new List<FrameAttrIssue>();
            Message = "";
        }
    }

    /// <summary>
    /// 图框属性（图号/图名）共享写入函数（v4.0.13）：清单窗口「写入图框」与自动编排共用，
    /// 不再各写一套逻辑。
    ///   1) 只处理与扫描原始值不同的字段；图号/图名分别判断，只改图名不被图号空/TAG 缺失拦住；
    ///   2) 空值跳过并列明，绝不猜 TAG；清单写入可显式允许 TAG 缺失时改单行文字（自动编排仍整批阻断）；
    ///      图号重复做提示（清单内 + 调用方补充的跨图框查重）；
    ///   3) 写入前 + 事务内逐个回读图上当前值，与扫描原始值不一致（图上被手工改过）即阻断该行，不覆盖手改；
    ///   4) 整批单事务提交，一次 UNDO 可撤销；写入前统一校验采集图仍是活动图。
    /// </summary>
    public static class FrameAttrWriter
    {
        /// <summary>
        /// ★ v4.0.17：解析一张图框所在的图纸空间（用于非块图框写单行文字）。
        /// 优先按 LayoutId 取布局的 BlockTableRecordId（图纸空间布局）；没有布局或取不到时退回模型空间。
        /// </summary>
        public static ObjectId ResolveSpaceId(Database db, ObjectId layoutId)
        {
            if (db == null) return ObjectId.Null;
            try
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    if (!layoutId.IsNull)
                    {
                        Layout lo = tr.GetObject(layoutId, OpenMode.ForRead) as Layout;
                        if (lo != null)
                        {
                            ObjectId btr = lo.BlockTableRecordId;
                            if (!btr.IsNull) { tr.Commit(); return btr; }
                        }
                    }
                    BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    ObjectId ms = (bt != null && bt.Has(BlockTableRecord.ModelSpace))
                        ? bt[BlockTableRecord.ModelSpace] : ObjectId.Null;
                    tr.Commit();
                    return ms;
                }
            }
            catch { return db.CurrentSpaceId; }
        }

        /// <summary>文档有效性：采集图还开着、且是当前活动图；返回空串 = 可写。</summary>
        public static string CheckDocument(AcDoc doc)
        {
            if (doc == null) return "没有打开的图纸，无法写入。";
            AcDoc active = AcCore.DocumentManager.MdiActiveDocument;
            if (active == null) return "当前没有活动图纸，无法写入图框属性。";
            if (!object.ReferenceEquals(active, doc))
                return "当前活动图纸已不是清单对应的那张图（可能已切换或关闭），已阻断写入，未修改任何图框。";
            try
            {
                Database db = doc.Database;
                if (db == null) return "清单对应的图纸已关闭，无法写入。";
            }
            catch
            {
                return "清单对应的图纸已关闭，无法写入。";
            }
            return "";
        }

        /// <summary>
        /// 生成写入计划（只读，不改图）：
        ///   · 逐行判断改了哪个字段并做字段级校验（空值 / TAG 缺失 / 句柄无效）；
        ///   · 计算生效后的图号并查重；
        ///   · 回读图上当前属性值，与扫描原始值不一致的行阻断（blockOnInvalid=true 整批阻断，否则跳过该行）。
        /// blockOnInvalid：自动编排为 true（旧行为整批阻断）；清单回写为 false（逐行跳过后列明）。
        /// </summary>
        public static FrameAttrPlan BuildPlan(Database db, IEnumerable<FrameAttrEdit> rows, bool blockOnInvalid)
        {
            FrameAttrPlan plan = new FrameAttrPlan();
            List<FrameAttrEdit> all = new List<FrameAttrEdit>();
            if (rows != null) foreach (FrameAttrEdit r in rows) if (r != null) all.Add(r);

            // ★ v4.0.21：块图框先解析「真正可写的属性 TAG」——图框库配置的 TAG 为空或写成示例值时，
            //   按图上属性名 / 扫描旧值找到图号、图名属性，有属性就写属性；
            //   绝不能直接判定「缺 TAG」去叠写一行单行文字盖在属性文字上。
            //   只有图框本身没有匹配属性（纯文字图框）才留给下面走单行文字兜底。
            if (db != null)
            {
                try
                {
                    using (Transaction trTag = db.TransactionManager.StartTransaction())
                    {
                        for (int ti = 0; ti < all.Count; ti++)
                        {
                            FrameAttrEdit te = all[ti];
                            if (te.BlockId.IsNull) continue;
                            BlockReference tbr = null;
                            try { tbr = trTag.GetObject(te.BlockId, OpenMode.ForRead) as BlockReference; }
                            catch { }
                            if (tbr == null || tbr.IsErased) continue;
                            te.NumberTag = AttrReader.ResolveWriteTag(tbr, trTag, te.NumberTag, true, te.OldDrawNo, null);
                            te.TitleTag = AttrReader.ResolveWriteTag(tbr, trTag, te.TitleTag, false, te.OldTitle, null);
                        }
                        trTag.Commit();
                    }
                }
                catch (Exception exTag) { Logger.Verbose("写入 TAG 解析失败（按原配置继续）：" + exTag.Message); }
            }

            // 1) 判断改动 + 字段级校验
            HashSet<FrameAttrEdit> writeSet = new HashSet<FrameAttrEdit>();
            for (int i = 0; i < all.Count; i++)
            {
                FrameAttrEdit r = all[i];
                string oldNo = (r.OldDrawNo ?? "").Trim();
                string oldTt = (r.OldTitle ?? "").Trim();
                string newNo = (r.NewDrawNo ?? "").Trim();
                string newTt = (r.NewTitle ?? "").Trim();
                r.NewDrawNo = newNo;
                r.NewTitle = newTt;
                bool noCh = !string.Equals(newNo, oldNo, StringComparison.Ordinal);
                bool ttCh = !string.Equals(newTt, oldTt, StringComparison.Ordinal);
                r.NumberChanged = noCh;
                r.TitleChanged = ttCh;
                if (!noCh && !ttCh) continue;
                if (!r.Eligible) continue;
                List<string> problems = new List<string>();
                r.NumberAsText = false;
                r.TitleAsText = false;
                // ★ v4.0.17：非块图框（图框本身不是块参照）没有属性也无法定位属性 TAG，
                //   唯一出路就是写单行文字。只要调用方允许兜底且新值非空，就标记文字写入，
                //   绝不再用「图框句柄无效」把整行跳过——这正是「有些图框写不进」的根因。
                bool pureText = FrameWritePolicy.PureTextAllowed(r.AllowTextFallback, r.BlockId.IsNull,
                                                                 noCh ? newNo : newTt);
                if (noCh)
                {
                    if (newNo.Length == 0) problems.Add("图号为空，跳过不写");
                    else if (r.NoBlock || (pureText && r.BlockId.IsNull)) r.NumberAsText = true;
                    else if (string.IsNullOrWhiteSpace(r.NumberTag))
                    {
                        // ★ v4.0.14：清单写入允许缺 TAG 时退化为单行文字，不再因为不猜 TAG 而完全写不进。
                        if (FrameWritePolicy.UseTextFallback(r.AllowTextFallback, r.NumberTag, newNo)) r.NumberAsText = true;
                        else problems.Add("缺少图号 TAG，跳过不写（不猜 TAG）");
                    }
                }
                if (ttCh)
                {
                    if (newTt.Length == 0) problems.Add("图名为空，跳过不写");
                    else if (r.NoBlock || (pureText && r.BlockId.IsNull)) r.TitleAsText = true;
                    else if (FrameWritePolicy.UseTextFallback(r.AllowTextFallback, r.TitleTag, newTt)) r.TitleAsText = true;
                    else if (string.IsNullOrWhiteSpace(r.TitleTag)) problems.Add("缺少图名 TAG，跳过不写（不猜 TAG）");
                }
                if (r.BlockId.IsNull && !r.NumberAsText && !r.TitleAsText)
                    problems.Add("图框句柄无效，跳过不写");
                if (problems.Count > 0)
                {
                    FrameAttrIssue iss = new FrameAttrIssue
                    {
                        Key = r.Key, Label = r.Label,
                        Message = string.Join("；", problems.ToArray())
                    };
                    if (blockOnInvalid) plan.Blocking.Add(iss);
                    else plan.Skipped.Add(iss);
                    continue;
                }
                plan.Writes.Add(r);
                writeSet.Add(r);
            }

            // 2) 图号查重：生效后的图号（改过且会写入的行用新值，其余仍按图上旧值）
            Dictionary<string, List<string>> byNo = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            List<string> noOrder = new List<string>();
            for (int i = 0; i < all.Count; i++)
            {
                FrameAttrEdit r = all[i];
                string no = writeSet.Contains(r) && r.NumberChanged ? r.NewDrawNo : (r.OldDrawNo ?? "").Trim();
                if (no.Length == 0) continue;
                List<string> who;
                if (!byNo.TryGetValue(no, out who)) { who = new List<string>(); byNo[no] = who; noOrder.Add(no); }
                string lbl = string.IsNullOrWhiteSpace(r.Label) ? ("图框 " + (i + 1)) : r.Label;
                who.Add(lbl);
            }
            List<string> dupLines = new List<string>();
            for (int i = 0; i < noOrder.Count; i++)
            {
                string no = noOrder[i];
                List<string> who = byNo[no];
                if (who.Count > 1)
                    dupLines.Add("图号「" + no + "」重复 " + who.Count + " 次：" + string.Join("、", who.ToArray()));
            }
            if (dupLines.Count > 0)
            {
                plan.HasDuplicate = true;
                plan.DuplicateMessage = string.Join(Environment.NewLine, dupLines.ToArray());
            }

            // 3) 回读图上当前值防覆盖（只读事务）
            if (db != null && plan.Writes.Count > 0)
            {
                List<FrameAttrEdit> ok = new List<FrameAttrEdit>();
                try
                {
                    using (Transaction tr = db.TransactionManager.StartTransaction())
                    {
                        for (int i = 0; i < plan.Writes.Count; i++)
                        {
                            FrameAttrEdit r = plan.Writes[i];
                            string reason;
                            if (VerifyCurrent(brOf(tr, r), tr, r, out reason)) ok.Add(r);
                            else
                            {
                                FrameAttrIssue iss = new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = reason };
                                if (blockOnInvalid) plan.Blocking.Add(iss);
                                else plan.Skipped.Add(iss);
                            }
                        }
                        tr.Commit();
                    }
                }
                catch (Exception ex)
                {
                    plan.Blocking.Add(new FrameAttrIssue { Label = "回读校验", Message = "读取图上当前图号/图名失败：" + ex.Message });
                    ok.Clear();
                }
                plan.Writes = ok;
            }
            return plan;
        }

        private static BlockReference brOf(Transaction tr, FrameAttrEdit r)
        {
            try
            {
                if (r.BlockId.IsNull) return null;
                return tr.GetObject(r.BlockId, OpenMode.ForRead) as BlockReference;
            }
            catch { return null; }
        }

        /// <summary>回读图上当前值：只检查本次改动的字段；不一致/属性缺失返回 false 并给出原因。</summary>
        private static bool VerifyCurrent(BlockReference br, Transaction tr, FrameAttrEdit r, out string reason)
        {
            reason = "";
            // ★ v4.0.17：非块图框本就没有 BlockReference，br 为空是正常情况。
            //   它只有单行文字写入、没有属性可回读核对，直接放行；交由 Commit 用 SpaceId 落文字。
            if (r.BlockId.IsNull && r.NoBlock)
            {
                if (r.NumberAsText || r.TitleAsText) return true;
                reason = "非块图框没有可写的文字字段"; return false;
            }
            if (br == null || br.IsErased) { reason = "图框已删除或失效，跳过不写"; return false; }
            if (r.NumberChanged && !r.NumberAsText)
            {
                AttributeReference a = FindAttrRead(br, tr, r.NumberTag);
                if (a == null)
                {
                    if (r.AllowTextFallback) { r.NumberAsText = true; }
                    else { reason = "图上找不到图号属性 TAG：" + r.NumberTag + "，跳过不写"; return false; }
                }
                else
                {
                    string cur = (a.TextString ?? "").Trim();
                    string old = (r.OldDrawNo ?? "").Trim();
                    // ★ v4.0.21：属性原本为空、扫描旧值来自标题栏散字或锚点读值时，允许补写进该属性；
                    //   只有属性里已有别的非空值（可能被人手工改过）才阻断覆盖。
                    if (!string.Equals(cur, old, StringComparison.Ordinal) && !(cur.Length == 0 && old.Length > 0))
                    {
                        reason = "图上图号已被手工修改（现为「" + cur + "」，扫描时为「" + old + "」），阻断该行不覆盖手改";
                        return false;
                    }
                }
            }
            if (r.TitleChanged && !r.TitleAsText)
            {
                AttributeReference a = FindAttrRead(br, tr, r.TitleTag);
                if (a == null)
                {
                    if (r.AllowTextFallback) { r.TitleAsText = true; }
                    else { reason = "图上找不到图名属性 TAG：" + r.TitleTag + "，跳过不写"; return false; }
                }
                else
                {
                    string cur = (a.TextString ?? "").Trim();
                    string old = (r.OldTitle ?? "").Trim();
                    if (!string.Equals(cur, old, StringComparison.Ordinal) && !(cur.Length == 0 && old.Length > 0))
                    {
                        reason = "图上图名已被手工修改（现为「" + cur + "」，扫描时为「" + old + "」），阻断该行不覆盖手改";
                        return false;
                    }
                }
            }
            return true;
        }

        private static AttributeReference FindAttrRead(BlockReference br, Transaction tr, string tag)
        {
            if (br == null || br.AttributeCollection == null) return null;
            string want = (tag ?? "").Trim();
            if (want.Length == 0) return null;
            try
            {
                foreach (ObjectId id in br.AttributeCollection)
                {
                    AttributeReference ar = tr.GetObject(id, OpenMode.ForRead) as AttributeReference;
                    if (ar != null && !ar.IsErased && string.Equals((ar.Tag ?? "").Trim(), want, StringComparison.OrdinalIgnoreCase))
                        return ar;
                }
            }
            catch { }
            return null;
        }

        private static AttributeReference OpenAttrForWrite(BlockReference br, Transaction tr, string tag)
        {
            if (br == null || br.AttributeCollection == null) return null;
            string want = (tag ?? "").Trim();
            if (want.Length == 0) return null;
            try
            {
                foreach (ObjectId id in br.AttributeCollection)
                {
                    AttributeReference ar = tr.GetObject(id, OpenMode.ForRead) as AttributeReference;
                    if (ar != null && !ar.IsErased && string.Equals((ar.Tag ?? "").Trim(), want, StringComparison.OrdinalIgnoreCase))
                        return (AttributeReference)tr.GetObject(id, OpenMode.ForWrite);
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// v4.0.14：图框没有对应属性 TAG（或图上属性丢失）时的兜底——在图框内写单行文字。
        /// ★ v4.0.19：字高按「纸面 4mm × 出图比例」换算（1:100 的 A2 图框 → 400 图纸单位），
        ///   不再用 2.5~5 固定上限（那样 1:100 图框里只有 5 单位高，根本看不见）。
        /// 与图框同层、同空间；优先落回扫描定位到的标题栏位置，定位不到则落图框右下角。
        /// 只写值本身，不加「图号：」前缀，方便用户后续直接双击文字改。
        /// </summary>
        private static bool AddFallbackText(Transaction tr, BlockReference br, Database db,
                                            string value, bool isNumber, Point3d? preferred,
                                            ObjectId spaceId, double frameShortSideMm, double frameShortSideUnits,
                                            double frameScaleDen, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(value)) return true;
            try
            {
                // ★ v4.0.17：br 为空 = 非块图框，用显式传入的 SpaceId 作为容器；否则用块所在空间。
                ObjectId owner = br == null ? spaceId : br.OwnerId;
                if (owner.IsNull) { error = "没有可用的图纸空间，单行文字未写入"; return false; }
                BlockTableRecord space = tr.GetObject(owner, OpenMode.ForWrite) as BlockTableRecord;
                if (space == null) { error = "图框所在空间打不开，单行文字未写入"; return false; }

                // paperShort = 纸面短边(mm)；shortSideUnits = 图纸单位下的图框短边
                double paperShort = frameShortSideMm > 1 ? frameShortSideMm : 420.0;
                double shortSideUnits = frameShortSideUnits > 1 ? frameShortSideUnits : 0;
                double minX = 0, minY = 0, maxX = 0, maxY = 0;
                double z = 0;
                if (br != null)
                {
                    if (br.IsErased) { error = "图框已删除，单行文字未写入"; return false; }
                    minX = br.Position.X; minY = br.Position.Y; maxX = br.Position.X; maxY = br.Position.Y;
                    z = br.Position.Z;
                    try
                    {
                        Extents3d ext = br.GeometricExtents;
                        double w = ext.MaxPoint.X - ext.MinPoint.X;
                        double h = ext.MaxPoint.Y - ext.MinPoint.Y;
                        if (w > 1 && h > 1)
                        {
                            minX = ext.MinPoint.X; minY = ext.MinPoint.Y;
                            maxX = ext.MaxPoint.X; maxY = ext.MaxPoint.Y;
                            if (shortSideUnits <= 1) shortSideUnits = Math.Min(w, h);
                        }
                    }
                    catch { }
                }
                if (shortSideUnits <= 1) shortSideUnits = paperShort;   // 兜底：没有实测范围时按 1:1 处理
                // ★ v4.0.20：字高按「本图框自己的出图比例」自动反推，不写死 400：
                //   scaleDen 优先用与比例列/打印同源的出图比例分母（自动模式=实测÷纸张，手动锁定=锁定值）；
                //   调用方没给时再用 图纸短边÷纸面短边 反推；1:50→200、1:100→400、1:200→800（纸面 4mm 基准）。
                double scaleDen = frameScaleDen > 0.0001 ? frameScaleDen : 0;
                if (scaleDen <= 0) scaleDen = shortSideUnits / paperShort;
                if (double.IsNaN(scaleDen) || double.IsInfinity(scaleDen) || scaleDen <= 0) scaleDen = 1.0;
                double height = 4.0 * scaleDen;
                double pad = height * 1.5;
                double x, y;
                bool centerAtPreferred = false;   // ★ v4.0.21：扫描锚点=原文字中心 → 单行文字要居中对准锚点
                if (preferred.HasValue)
                {
                    // ★ v4.0.17：非块图框直接采用扫描定位点（无块范围可比对），不再因「超出范围」被丢弃。
                    if (br == null
                        || (preferred.Value.X >= minX - pad * 4 && preferred.Value.X <= maxX + pad * 4
                            && preferred.Value.Y >= minY - pad * 4 && preferred.Value.Y <= maxY + pad * 4))
                    {
                        x = preferred.Value.X;
                        y = preferred.Value.Y;
                        z = preferred.Value.Z;
                        centerAtPreferred = true;
                    }
                    else
                    {
                        x = maxX - Math.Max(pad * 2, Math.Min((maxX - minX) * 0.34, value.Length * height * 0.9 + pad));
                        y = minY + Math.Max(pad * 1.5, (maxY - minY) * 0.06);
                        if (!isNumber) y += height * 1.7;
                    }
                }
                else
                {
                    x = maxX - Math.Max(pad * 2, Math.Min((maxX - minX) * 0.34, value.Length * height * 0.9 + pad));
                    y = minY + Math.Max(pad * 1.5, (maxY - minY) * 0.06);
                    if (!isNumber) y += height * 1.7;
                }

                DBText text = new DBText();
                try { text.SetDatabaseDefaults(db); } catch { }
                text.TextString = value;
                text.Height = height;
                text.Position = new Point3d(x, y, z);
                if (centerAtPreferred)
                {
                    // ★ v4.0.21：图框库锚点记的是「原文字中心点」（见 FrameLibraryForm.PickRegion），
                    //   旧实现按 DBText 默认左下基线插入，文字整体偏右偏上，图名长时明显不居中/偏出格。
                    //   这里改为水平+垂直居中，让文字中心落在锚点上；图号、图名一致。
                    try
                    {
                        text.HorizontalMode = TextHorizontalMode.TextCenter;
                        text.VerticalMode = TextVerticalMode.TextVerticalMid;
                        text.AlignmentPoint = new Point3d(x, y, z);
                    }
                    catch { }
                }
                if (br != null) { try { if (!br.LayerId.IsNull) text.LayerId = br.LayerId; } catch { } }
                try
                {
                    TextStyleTable st = tr.GetObject(db.TextStyleTableId, OpenMode.ForRead) as TextStyleTable;
                    if (st != null && st.Has("Standard")) text.TextStyleId = st["Standard"];
                }
                catch { }
                space.AppendEntity(text);
                tr.AddNewlyCreatedDBObject(text, true);
                return true;
            }
            catch (Exception ex)
            {
                error = "单行文字写入失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 执行写入计划：单事务、单次 UNDO 可撤；事务内再回读一次防覆盖，
        /// 被跳过/被阻断的行写入 result.Skipped 列明；失败整批不提交。
        /// </summary>
        public static FrameAttrWriteResult Commit(AcDoc doc, FrameAttrPlan plan)
        {
            FrameAttrWriteResult res = new FrameAttrWriteResult();
            if (plan == null || plan.Writes == null || plan.Writes.Count == 0)
            {
                res.Message = "没有需要写入的修改。";
                return res;
            }
            string docErr = CheckDocument(doc);
            if (docErr.Length > 0) { res.Message = docErr; return res; }
            if (plan.Skipped != null) foreach (FrameAttrIssue s in plan.Skipped) res.Skipped.Add(s);
            bool commitDone = false;
            int textFallbackCount = 0;
            try
            {
                using (doc.LockDocument())
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    for (int i = 0; i < plan.Writes.Count; i++)
                    {
                        FrameAttrEdit r = plan.Writes[i];
                        // ★ v4.0.17：非块图框没有 BlockReference，直接写单行文字（用 SpaceId 定位空间），
                        //   绝不在「打开图框」这里把整行跳过——这是非块图框写不进的直接原因。
                        if (r.BlockId.IsNull && r.NoBlock)
                        {
                            string nbTextErr;
                            bool textOk = true;
                            if (r.NumberAsText && !AddFallbackText(tr, null, doc.Database, r.NewDrawNo, true,
                                    r.DrawNoPos, r.SpaceId, r.FrameShortSideMm, r.FrameShortSideUnits, r.FrameScaleDen, out nbTextErr))
                            { res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = nbTextErr }); textOk = false; }
                            if (textOk && r.TitleAsText && !AddFallbackText(tr, null, doc.Database, r.NewTitle, false,
                                    r.TitlePos, r.SpaceId, r.FrameShortSideMm, r.FrameShortSideUnits, r.FrameScaleDen, out nbTextErr))
                            { res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = nbTextErr }); textOk = false; }
                            if (!textOk) continue;
                            if (r.NumberAsText) textFallbackCount++;
                            if (r.TitleAsText) textFallbackCount++;
                            res.WrittenRows.Add(r);
                            continue;
                        }
                        BlockReference br = null;
                        try
                        {
                            if (r.BlockId.IsNull) { res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = "图框句柄无效，跳过不写" }); continue; }
                            br = tr.GetObject(r.BlockId, OpenMode.ForWrite) as BlockReference;
                        }
                        catch (Exception exOpen)
                        {
                            res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = "图框打不开（可能已删除）：" + exOpen.Message });
                            continue;
                        }
                        if (br == null || br.IsErased)
                        {
                            res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = "图框已删除或失效，跳过不写" });
                            continue;
                        }
                        AttributeReference numAttr = null, ttAttr = null;
                        // 先完成本行的全部可写性检查；有任一项失败就整行跳过，绝不写一半。
                        if (r.NumberChanged && !r.NumberAsText)
                        {
                            numAttr = OpenAttrForWrite(br, tr, r.NumberTag);
                            if (numAttr == null)
                            {
                                if (r.AllowTextFallback) r.NumberAsText = true;
                                else { res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = "图上找不到图号属性 TAG：" + r.NumberTag + "，跳过不写" }); continue; }
                            }
                            else
                            {
                                string cur = (numAttr.TextString ?? "").Trim();
                                string old = (r.OldDrawNo ?? "").Trim();
                                if (!string.Equals(cur, old, StringComparison.Ordinal) && !(cur.Length == 0 && old.Length > 0))
                                {
                                    res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = "图上图号已被手工修改（现为「" + cur + "」，扫描时为「" + old + "」），阻断该行不覆盖手改" });
                                    continue;
                                }
                            }
                        }
                        if (r.TitleChanged && !r.TitleAsText)
                        {
                            ttAttr = OpenAttrForWrite(br, tr, r.TitleTag);
                            if (ttAttr == null)
                            {
                                if (r.AllowTextFallback) r.TitleAsText = true;
                                else { res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = "图上找不到图名属性 TAG：" + r.TitleTag + "，跳过不写" }); continue; }
                            }
                            else
                            {
                                string cur = (ttAttr.TextString ?? "").Trim();
                                string old = (r.OldTitle ?? "").Trim();
                                if (!string.Equals(cur, old, StringComparison.Ordinal) && !(cur.Length == 0 && old.Length > 0))
                                {
                                    res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = "图上图名已被手工修改（现为「" + cur + "」，扫描时为「" + old + "」），阻断该行不覆盖手改" });
                                    continue;
                                }
                            }
                        }
                        // ★ v4.0.14：缺 TAG / 图上没属性的字段用单行文字落到图框内左下角。
                        string textErr;
                        if (r.NumberAsText && !AddFallbackText(tr, br, doc.Database, r.NewDrawNo, true, r.DrawNoPos, r.SpaceId, r.FrameShortSideMm, r.FrameShortSideUnits, r.FrameScaleDen, out textErr))
                        { res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = textErr }); continue; }
                        if (r.TitleAsText && !AddFallbackText(tr, br, doc.Database, r.NewTitle, false, r.TitlePos, r.SpaceId, r.FrameShortSideMm, r.FrameShortSideUnits, r.FrameScaleDen, out textErr))
                        { res.Skipped.Add(new FrameAttrIssue { Key = r.Key, Label = r.Label, Message = textErr }); continue; }
                        if (r.NumberChanged && !r.NumberAsText) numAttr.TextString = r.NewDrawNo;
                        if (r.TitleChanged && !r.TitleAsText) ttAttr.TextString = r.NewTitle;
                        if (r.NumberAsText) textFallbackCount++;
                        if (r.TitleAsText) textFallbackCount++;
                        res.WrittenRows.Add(r);
                    }
                    if (res.WrittenRows.Count == 0)
                    {
                        tr.Abort();
                        res.Committed = false;
                        res.Message = "没有图框被写入（全部被跳过，详见列明）。";
                        return res;
                    }
                    tr.Commit();
                    commitDone = true;
                    res.Committed = true;
                    res.Written = res.WrittenRows.Count;
                    res.Message = "已写入 " + res.Written + " 个图框。"
                        + (textFallbackCount > 0 ? "其中 " + textFallbackCount + " 项因缺 TAG 已改用单行文字写在图框左下角。" : "");
                }
            }
            catch (Exception ex)
            {
                if (!commitDone)
                {
                    res.Committed = false;
                    res.Written = 0;
                    res.WrittenRows.Clear();
                    res.Message = "写入失败，整批未提交：" + ex.Message;
                }
                else
                {
                    res.Message = "图框属性已提交，但收尾异常：" + ex.Message;
                }
            }
            return res;
        }

        /// <summary>
        /// 跨图框查重（清单写入前用）：扫模型空间里未列入清单、但块名与清单图框相同且配置了图号 TAG 的图框，
        /// 读出它们的图号；返回 图号 → "块「块名」(句柄 XX)"（同名图号只记第一个）。otherCount 为扫到的此类图框数。
        /// </summary>
        public static Dictionary<string, string> ScanOtherFrameNumbers(Database db, IList<SheetItem> items, out int otherCount)
        {
            otherCount = 0;
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (db == null || items == null) return map;
            HashSet<ObjectId> listed = new HashSet<ObjectId>();
            Dictionary<string, string> tagByBlock = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < items.Count; i++)
            {
                SheetItem s = items[i];
                if (s == null) continue;
                if (!s.BlockId.IsNull) listed.Add(s.BlockId);
                string bn = (s.BlockName ?? "").Trim();
                if (bn.Length == 0 || tagByBlock.ContainsKey(bn)) continue;
                string tag = s.Config == null ? "" : (s.Config.TagDrawNo ?? "").Trim();
                if (tag.Length > 0) tagByBlock[bn] = tag;
            }
            if (tagByBlock.Count == 0) return map;
            try
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt != null && bt.Has(BlockTableRecord.ModelSpace))
                    {
                        BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
                        if (ms != null)
                        {
                            foreach (ObjectId id in ms)
                            {
                                if (listed.Contains(id)) continue;
                                BlockReference br = null;
                                try { br = tr.GetObject(id, OpenMode.ForRead) as BlockReference; } catch { }
                                if (br == null) continue;
                                string bn = AcadUtil.EffectiveBlockName(br, tr);
                                string tag;
                                if (string.IsNullOrEmpty(bn) || !tagByBlock.TryGetValue(bn, out tag)) continue;
                                otherCount++;
                                AttributeReference ar = FindAttrRead(br, tr, tag);
                                if (ar == null) continue;
                                string no = (ar.TextString ?? "").Trim();
                                if (no.Length == 0) continue;
                                if (!map.ContainsKey(no))
                                {
                                    string handle = "";
                                    try { handle = br.Handle.ToString(); } catch { }
                                    map[no] = "块「" + bn + "」(句柄 " + handle + ")";
                                }
                            }
                        }
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex) { Logger.Verbose("跨图框查重跳过：" + ex.Message); }
            return map;
        }
    }
}
