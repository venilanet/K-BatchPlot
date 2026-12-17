using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace MPlot
{
    public sealed class AttrInfo
    {
        public string Tag { get; set; }
        public string Value { get; set; }
        public Point3d Position { get; set; }
        public bool FromDefinition { get; set; }
        /// <summary>当前可见性状态下是否隐藏（Invisible=1）。隐藏属性图面上不显示，显示模式下不读。</summary>
        public bool Invisible { get; set; }
        /// <summary>值来自动态块实时参数（显示值），不是 ATTRIB 存储值。</summary>
        public bool FromDynamic { get; set; }
    }

    public sealed class TagGuess
    {
        public string TagDrawNo { get; set; }
        public string TagTitle { get; set; }
        public string TagRev { get; set; }
        public double Confidence { get; set; }
        public List<AttrInfo> All { get; set; }
    }

    public sealed class SheetMeta
    {
        public string DrawNo { get; set; }
        public string Title { get; set; }
        public string Rev { get; set; }
        public string Source { get; set; }   // 属性 / 标题栏文字 / 空
        /// <summary>图号 / 图名是从哪来的（属性[Tag] / 动态[Tag] / 定义[Tag] / 标题栏 / 锚点），供清单备注诊断用。</summary>
        public string DrawNoFrom { get; set; }
        public string TitleFrom { get; set; }
        /// <summary>图号 / 图名 / 版次文字在图中的实际位置（WCS），供「自动定位锚点」学习用；读不到时为 null。</summary>
        public Point3d? DrawNoPos { get; set; }
        public Point3d? TitlePos { get; set; }
        public Point3d? RevPos { get; set; }
    }

    /// <summary>
    /// 图框属性读取 + Tag 自动识别。
    /// 面对的现实：天正图框里 Tag 可能是「图号」「TNR」「DRAWING_NO」「图纸编号」甚至纯拼音，
    /// 还有大量老图根本没有块属性、图号图名是标题栏里散着的单行文字/天正图名标注对象。
    /// 所以这里做三层：精确 Tag → 启发式猜 Tag → 标题栏区域文字兜底。
    ///
    /// 动态块特别处理（显示模式，默认）：天正动态图框切换可见性后，图面显示的
    /// 经常不是 ATTRIB 存储值——AttributeReference.TextString 读到的是底层存储值，
    /// 同图框换个拾取点（落在不同子块上）结果还不一样。所以显示模式下：
    /// ① 优先读动态块实时参数（DynamicBlockReferencePropertyCollection）覆盖同名 Tag；
    /// ② 只读顶层块引用自身的属性，不读嵌套子块的属性；
    /// ③ 过滤隐藏属性（Invisible=1）；④ 同 TAG 多条时按策略只留一条。
    /// 原始模式（AttrReadMode.RawAttribute）则只读 ATTRIB 存储值，不过滤、不覆盖。
    /// </summary>
    public static class AttrReader
    {
        private static readonly string[] DrawNoKeys = {
            "图号","图纸编号","图别","编号","工程编号","图 号","图号:","图幅编号",
            "dwgno","drawingno","drawing_no","drawno","drawingnumber","sheetno","sheet_no",
            "no","num","number","tnr","dh","tzh"
        };
        private static readonly string[] TitleKeys = {
            "图名","图纸名称","名称","标题","工程名称","项目名称","图 名","图名:","设计内容",
            "title","name","dwgname","drawingtitle","drawing_name","subject","tm"
        };
        private static readonly string[] RevKeys = {
            "版次","版本","修订","修改版","修改","版本号","版 次","第几版",
            "rev","revision","ver","version","edition","ed","date","日期","出图日期"
        };

        private static readonly Regex Cjk = new Regex(@"[\u4e00-\u9fa5]", RegexOptions.Compiled);
        private static readonly Regex CodeLike = new Regex(@"^[A-Za-z0-9\-_.()（）/+#\s]{2,32}$", RegexOptions.Compiled);
        private static readonly Regex MTextCodes = new Regex(@"\\[A-Za-z][^;]*;|[{]|[}]|\\P|\\~", RegexOptions.Compiled);

        // ---------------------------------------------------------------- 列出属性
        /// <summary>块参照上的属性 + 块定义里的属性定义（属性值可能为空，但 Tag 要让用户看到）。</summary>
        public static List<AttrInfo> ListAttributes(BlockReference br, Transaction tr)
        {
            return ListAttributes(br, tr, null);
        }

        /// <summary>
        /// 块参照上的属性 + 块定义里的属性定义。只读顶层块引用自身的属性，不递归子块 / 嵌套块。
        /// 显示模式（默认）：① 动态块实时参数覆盖同名 Tag；② 过滤隐藏属性（Invisible=1）；
        /// ③ 同 TAG 多条时按策略只留一条。原始模式：不过滤、不覆盖，只做同 TAG 去重。
        /// frameWcs 供同 TAG 去重时判断「是否落在标题栏区域」用，可为空。
        /// </summary>
        public static List<AttrInfo> ListAttributes(BlockReference br, Transaction tr, Extents2d? frameWcs)
        {
            List<AttrInfo> list = new List<AttrInfo>();
            if (br == null || tr == null) return list;
            bool displayMode = GlobalConfig.Current.AttrReadMode == AttrReadMode.DisplayText;

            try
            {
                AttributeCollection col = br.AttributeCollection;
                if (col != null)
                {
                    foreach (ObjectId id in col)
                    {
                        AttributeReference ar = tr.GetObject(id, OpenMode.ForRead) as AttributeReference;
                        if (ar == null) continue;
                        bool invisible = false;
                        try { invisible = ar.Invisible; } catch { }
                        if (displayMode && invisible) continue;   // 隐藏属性当前不显示，不读
                        list.Add(new AttrInfo
                        {
                            Tag = ar.Tag ?? "",
                            Value = CleanText(ar.TextString),
                            Position = ar.Position,
                            FromDefinition = false,
                            Invisible = invisible
                        });
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("读取块属性失败：" + ex.Message); }

            // 动态块实时参数：同名 Tag 时覆盖属性值；无同名属性时作为一条新属性加入
            if (displayMode)
            {
                try
                {
                    Dictionary<string, string> dyn = ReadDynamicProperties(br);
                    foreach (KeyValuePair<string, string> kv in dyn)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                        AttrInfo hit = null;
                        foreach (AttrInfo a in list)
                            if (string.Equals(a.Tag, kv.Key, StringComparison.OrdinalIgnoreCase)) { hit = a; break; }
                        if (hit != null)
                        {
                            hit.Value = kv.Value;
                            hit.FromDynamic = true;
                        }
                        else
                        {
                            list.Add(new AttrInfo
                            {
                                Tag = kv.Key, Value = kv.Value,
                                Position = br.Position, FromDefinition = false, FromDynamic = true
                            });
                        }
                    }
                }
                catch (Exception ex) { Logger.Verbose("动态参数合并失败：" + ex.Message); }
            }

            try
            {
                ObjectId defId = br.IsDynamicBlock ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                if (!defId.IsNull)
                {
                    // ★ v4.0.23：同一次扫描里同一块定义只遍历一次属性定义（模板按定义 Id 缓存，
                    //   BeginTextCache/EndTextCache 清空，绝不跨命令，定义被改后下次重新读）。
                    List<AttrInfo> defAttrs = null;
                    bool hit = _textCacheArmed && _attrDefCache != null
                               && _attrDefCache.TryGetValue(defId, out defAttrs);
                    if (!hit)
                    {
                        BlockTableRecord def = tr.GetObject(defId, OpenMode.ForRead) as BlockTableRecord;
                        defAttrs = ReadAttributeDefinitions(def, tr);
                        if (_textCacheArmed)
                        {
                            if (_attrDefCache == null) _attrDefCache = new Dictionary<ObjectId, List<AttrInfo>>();
                            _attrDefCache[defId] = defAttrs;
                        }
                    }
                    if (defAttrs != null)
                    {
                        foreach (AttrInfo da in defAttrs)
                        {
                            string tag = da.Tag ?? "";
                            if (list.Any(a => string.Equals(a.Tag, tag, StringComparison.OrdinalIgnoreCase))) continue;
                            list.Add(new AttrInfo
                            {
                                Tag = tag,
                                Value = da.Value,
                                Position = da.Position,
                                FromDefinition = true
                            });
                        }
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("读取块属性定义失败：" + ex.Message); }
            return DedupeAttributes(list, frameWcs);
        }

        /// <summary>★ v4.0.23：读一个块定义里的属性定义模板（Tag / 默认值 / 定义内坐标）。</summary>
        private static List<AttrInfo> ReadAttributeDefinitions(BlockTableRecord def, Transaction tr)
        {
            List<AttrInfo> defs = new List<AttrInfo>();
            if (def == null || !def.HasAttributeDefinitions) return defs;
            foreach (ObjectId id in def)
            {
                AttributeDefinition ad = tr.GetObject(id, OpenMode.ForRead) as AttributeDefinition;
                if (ad == null) continue;
                defs.Add(new AttrInfo
                {
                    Tag = ad.Tag ?? "",
                    Value = CleanText(ad.TextString),
                    Position = ad.Position,
                    FromDefinition = true
                });
            }
            return defs;
        }

        /// <summary>
        /// 动态块实时生效参数（GetDynamicBlockProperties 的 .NET 等价物）。
        /// 天正动态图框切换可见性后，图面显示的是动态参数值，不是 ATTRIB 原始存储值，
        /// 所以显示模式下先读这里：参数名与 Tag 同名时，动态值优先。
        /// 只读顶层块引用自身的动态参数，不进子块。非动态块返回空表。
        /// </summary>
        public static Dictionary<string, string> ReadDynamicProperties(BlockReference br)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (br == null || !br.IsDynamicBlock) return map;
            try
            {
                DynamicBlockReferencePropertyCollection props = br.DynamicBlockReferencePropertyCollection;
                if (props == null) return map;
                foreach (DynamicBlockReferenceProperty p in props)
                {
                    if (p == null) continue;
                    string name = (p.PropertyName ?? "").Trim();
                    if (name.Length == 0) continue;
                    object v = null;
                    try { v = p.Value; } catch { }
                    string s = "";
                    if (v != null)
                    {
                        if (v is double) s = ((double)v).ToString("0.####", CultureInfo.InvariantCulture);
                        else if (v is float) s = ((float)v).ToString("0.####", CultureInfo.InvariantCulture);
                        else s = Convert.ToString(v);
                    }
                    if (!map.ContainsKey(name)) map[name] = CleanText(s);
                }
            }
            catch (Exception ex) { Logger.Verbose("读取动态块参数失败：" + ex.Message); }
            return map;
        }

        /// <summary>
        /// 同 TAG 多属性去重（动态块里一个 Tag 常对应多个 ATTRIB，取第一条是随机的）。
        /// 策略按优先级：① 可见的（Invisible=0，当前可见性状态下真正显示的）；
        /// ② 值非空的；③ 来自动态参数的（显示值）；④ 位置落在标题栏区域的；
        /// ⑤ 仍并列时取集合里第一条。被丢掉的记 Verbose 日志，方便对账。
        /// </summary>
        private static List<AttrInfo> DedupeAttributes(List<AttrInfo> list, Extents2d? frameWcs)
        {
            Dictionary<string, List<AttrInfo>> groups = new Dictionary<string, List<AttrInfo>>(StringComparer.OrdinalIgnoreCase);
            List<string> order = new List<string>();
            foreach (AttrInfo a in list)
            {
                string key = (a.Tag ?? "").Trim();
                if (key.Length == 0) continue;
                if (!groups.ContainsKey(key)) { groups[key] = new List<AttrInfo>(); order.Add(key); }
                groups[key].Add(a);
            }
            List<AttrInfo> result = new List<AttrInfo>();
            foreach (string key in order)
            {
                List<AttrInfo> g = groups[key];
                if (g.Count == 1) { result.Add(g[0]); continue; }
                AttrInfo best = g[0];
                int bestScore = ScoreAttr(best, frameWcs);
                for (int i = 1; i < g.Count; i++)
                {
                    int s = ScoreAttr(g[i], frameWcs);
                    if (s > bestScore) { bestScore = s; best = g[i]; }
                }
                Logger.Verbose("同 TAG 去重：" + key + " 共 " + g.Count + " 条，取「" + best.Value + "」"
                    + (best.FromDynamic ? "（动态参数）" : (best.FromDefinition ? "（定义）" : "（属性）")));
                result.Add(best);
            }
            return result;
        }

        private static int ScoreAttr(AttrInfo a, Extents2d? frame)
        {
            int s = 0;
            if (!a.Invisible) s += 8;
            if (!string.IsNullOrWhiteSpace(a.Value)) s += 4;
            if (a.FromDynamic) s += 2;
            if (frame.HasValue && InTitleBar(a.Position, frame.Value)) s += 1;
            if (a.FromDefinition) s -= 2;   // 只有定义、没有实例值时垫底
            return s;
        }

        public static string CleanText(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = MTextCodes.Replace(s, " ");
            s = s.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            return s.Trim().Trim('_', '-', ' ');
        }

        // ---------------------------------------------------------------- 写入用 TAG 解析
        /// <summary>
        /// ★ v4.0.21：写入图号/图名时，为增强属性块解析真正可写的属性 TAG。
        /// 旧实现直接拿图框库配置的 TAG（可能为空或写成了示例值），找不到就退化成单行文字，
        /// 于是图上本来有属性可写的图框被叠写一行单行文字（与属性文字重叠）。
        /// 顺序：配置 TAG（支持 | , ; 多候选，必须真实存在）→ 图上已有值=扫描旧值 → GuessTags 启发式 → 常见通用 TAG。
        /// 没有任何属性或一个都对不上时返回 ""（调用方据此走单行文字兜底）。
        /// </summary>
        public static string ResolveWriteTag(BlockReference br, Transaction tr, string configured,
                                             bool drawNo, string oldValue, Extents2d? frameWcs)
        {
            string cfg = (configured ?? "").Trim();
            if (br == null || tr == null) return cfg;
            List<AttrInfo> attrs;
            List<string> actualTags = new List<string>();
            try
            {
                attrs = ListAttributes(br, tr, frameWcs);
                AttributeCollection col = br.AttributeCollection;
                if (col != null)
                {
                    foreach (ObjectId id in col)
                    {
                        AttributeReference ar = tr.GetObject(id, OpenMode.ForRead) as AttributeReference;
                        if (ar != null && !ar.IsErased) actualTags.Add(ar.Tag ?? "");
                    }
                }
            }
            catch { return cfg; }
            if (actualTags.Count == 0) return cfg;   // 纯文字图框：没有属性，保持原配置走单行文字

            // ① 配置的 TAG（多候选，按真实属性名匹配）
            if (cfg.Length > 0)
            {
                string[] keys = cfg.Split(new[] { '|', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string k0 in keys)
                {
                    string k = k0.Trim();
                    if (k.Length == 0) continue;
                    foreach (string tag in actualTags)
                        if (string.Equals(tag, k, StringComparison.OrdinalIgnoreCase)) return tag;
                }
            }

            // ② 图上已有值 == 扫描旧值：那个属性就是当初读值来源（空格旧值不走这条）
            string oldv = (oldValue ?? "").Trim();
            if (oldv.Length > 0)
            {
                foreach (AttrInfo a in attrs)
                    if (string.Equals((a.Value ?? "").Trim(), oldv, StringComparison.Ordinal))
                        return a.Tag ?? "";
            }

            // ③ 常见通用 TAG（大小写不敏感，必须真实存在；精确命中优先于启发式打分，避免 SU_NO 抢 DR_NO）
            string[] common = drawNo
                ? new[] { "图号", "图纸编号", "DRAWNO", "DRAW_NO", "DR_NO", "DRNO", "SHEET_NO", "SHEETNO", "DWG_NO", "DRAWING_NO", "PRJ_NO", "NO" }
                : new[] { "图名", "图纸名称", "TITLE", "SHEET_TITLE", "SHEETNAME", "DRAWING_TITLE", "DWG_NAME", "SUB_TITLE", "NAME" };
            foreach (string c in common)
            {
                foreach (string tag in actualTags)
                    if (string.Equals(tag, c, StringComparison.OrdinalIgnoreCase)) return tag;
            }

            // ④ 属性名/值启发式（与框选录入同一套 GuessTags）
            TagGuess g = GuessTags(attrs, frameWcs);
            string pick = drawNo ? g.TagDrawNo : g.TagTitle;
            if (!string.IsNullOrEmpty(pick)) return pick;
            return "";
        }

        // ---------------------------------------------------------------- 自动识别 Tag
        /// <summary>框选录入的核心：扫一遍该图框块的所有属性，猜出哪个是图号 / 图名 / 版次。</summary>
        public static TagGuess GuessTags(List<AttrInfo> attrs, Extents2d? frameWcs)
        {
            TagGuess g = new TagGuess { All = attrs, Confidence = 0, TagDrawNo = "", TagTitle = "", TagRev = "" };
            if (attrs == null || attrs.Count == 0) return g;

            // 候选：(类别, 属性, 分数)
            List<Tuple<int, AttrInfo, double>> cand = new List<Tuple<int, AttrInfo, double>>();
            foreach (AttrInfo a in attrs)
            {
                cand.Add(new Tuple<int, AttrInfo, double>(0, a, ScoreTag(a, DrawNoKeys, frameWcs) + ScoreValueAsDrawNo(a.Value)));
                cand.Add(new Tuple<int, AttrInfo, double>(1, a, ScoreTag(a, TitleKeys, frameWcs) + ScoreValueAsTitle(a.Value)));
                cand.Add(new Tuple<int, AttrInfo, double>(2, a, ScoreTag(a, RevKeys, frameWcs) + ScoreValueAsRev(a.Value)));
            }

            bool[] catUsed = new bool[3];
            HashSet<string> tagUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            double total = 0;
            foreach (var c in cand.OrderByDescending(x => x.Item3))
            {
                if (c.Item3 < 5) break;                       // 低于阈值宁可留空让人填
                if (catUsed[c.Item1] || tagUsed.Contains(c.Item2.Tag)) continue;
                catUsed[c.Item1] = true;
                tagUsed.Add(c.Item2.Tag);
                total += c.Item3;
                if (c.Item1 == 0) g.TagDrawNo = c.Item2.Tag;
                else if (c.Item1 == 1) g.TagTitle = c.Item2.Tag;
                else g.TagRev = c.Item2.Tag;
            }
            g.Confidence = total;
            return g;
        }

        private static double ScoreTag(AttrInfo a, string[] keys, Extents2d? frame)
        {
            string tag = (a.Tag ?? "").Replace(" ", "").Replace("_", "").ToLowerInvariant();
            if (tag.Length == 0) return 0;
            double s = 0;
            foreach (string k in keys)
            {
                string kk = k.Replace(" ", "").Replace("_", "").ToLowerInvariant();
                if (tag == kk) { s = Math.Max(s, 12); break; }
                if (tag.Contains(kk)) s = Math.Max(s, kk.Length <= 2 ? 5 : 8);
            }
            // 标题栏里的属性更可能是这三个字段
            if (frame.HasValue && InTitleBar(a.Position, frame.Value)) s += 1.5;
            return s;
        }

        private static bool InTitleBar(Point3d p, Extents2d f)
        {
            double w = f.MaxPoint.X - f.MinPoint.X, h = f.MaxPoint.Y - f.MinPoint.Y;
            if (w <= 0 || h <= 0) return false;
            double rx = (p.X - f.MinPoint.X) / w, ry = (p.Y - f.MinPoint.Y) / h;
            return rx > 0.45 && ry < 0.35;
        }

        private static double ScoreValueAsDrawNo(string v)
        {
            if (string.IsNullOrEmpty(v)) return 0;
            if (v.Trim().Length < 2) return 0;   // 单字不可能是真图号（"J" 这类碎片直接判死）
            double cn = Cjk.Matches(v).Count;
            if (cn >= 2) return -4;                        // 中文多 → 更像图名
            if (!CodeLike.IsMatch(v)) return 0;
            double s = 6;
            if (v.Length >= 4 && v.Length <= 18) s += 2;
            if (Regex.IsMatch(v, @"\d")) s += 1;
            return s;
        }

        private static double ScoreValueAsTitle(string v)
        {
            if (string.IsNullOrEmpty(v)) return 0;
            if (v.Trim().Length < 2) return 0;   // 单字不可能是真图名，与属性路径的单字丢弃规则一致
            int cn = Cjk.Matches(v).Count;
            double s = cn >= 2 ? 6 : 0;
            if (v.Length >= 2 && v.Length <= 40) s += 2;
            if (!Regex.IsMatch(v, @"^\d+$")) s += 1;
            if (cn == 0 && v.Length > 20) s -= 2;
            return s;
        }

        private static double ScoreValueAsRev(string v)
        {
            if (string.IsNullOrEmpty(v)) return 0;
            string t = v.Trim();
            if (t.Length > 12) return -2;
            if (Regex.IsMatch(t, @"^[A-Za-z0-9]{1,3}$")) return 7;
            if (Regex.IsMatch(t, @"^第?[0-9一二三四五六七八九十]+版?$")) return 6;
            if (Regex.IsMatch(t, @"^\d{4}[-/.]\d{1,2}[-/.]\d{1,2}$")) return 4;
            if (Regex.IsMatch(t, @"^[A-Z]?\d{1,2}$")) return 5;
            return 0;
        }

        // 供 FrameScanner 判断「属性路径已读到像样的值」：图号/图名分数达到 5 分即为像样
        // （单字 0 分；"D-XT2"/"DZ-01" 这类 9 分；"J01" 这类 7 分；"26-56" 当图名只有 3 分）。
        internal static bool LooksLikeDrawNo(string v)
        {
            return !string.IsNullOrEmpty(v) && ScoreValueAsDrawNo(v) >= 5;
        }

        internal static bool LooksLikeTitle(string v)
        {
            return !string.IsNullOrEmpty(v) && ScoreValueAsTitle(v) >= 5;
        }

        // ---------------------------------------------------------------- 按配置读值
        public static SheetMeta Read(BlockReference br, Transaction tr, FrameEntry cfg,
                                     Extents2d? frameWcs, bool allowTextFallback)
        {
            SheetMeta m = new SheetMeta { DrawNo = "", Title = "", Rev = "", Source = "" };
            List<AttrInfo> attrs = ListAttributes(br, tr, frameWcs);
            TagGuess guess = null;
            if (string.IsNullOrWhiteSpace(cfg.TagDrawNo) || string.IsNullOrWhiteSpace(cfg.TagTitle) || string.IsNullOrWhiteSpace(cfg.TagRev))
                guess = GuessTags(attrs, frameWcs);

            AttrInfo dn = cfg.ReadDrawNo ? PickInfo(attrs, cfg.TagDrawNo, guess == null ? "" : guess.TagDrawNo) : null;
            AttrInfo tt = cfg.ReadTitle ? PickInfo(attrs, cfg.TagTitle, guess == null ? "" : guess.TagTitle) : null;
            AttrInfo rv = cfg.ReadRev ? PickInfo(attrs, cfg.TagRev, guess == null ? "" : guess.TagRev) : null;
            m.DrawNo = dn == null ? "" : dn.Value;
            m.Title = tt == null ? "" : tt.Value;
            m.Rev = rv == null ? "" : rv.Value;
            m.DrawNoFrom = dn == null ? "" : (dn.FromDynamic ? "动态[" + dn.Tag + "]"
                : (dn.FromDefinition ? "定义[" + dn.Tag + "]" : "属性[" + dn.Tag + "]"));
            m.TitleFrom = tt == null ? "" : (tt.FromDynamic ? "动态[" + tt.Tag + "]"
                : (tt.FromDefinition ? "定义[" + tt.Tag + "]" : "属性[" + tt.Tag + "]"));
            // 位置只记实例属性的（定义里的 Position 是块定义局部坐标，不能当 WCS 锚点）
            if (dn != null && !dn.FromDefinition) m.DrawNoPos = dn.Position;
            if (tt != null && !tt.FromDefinition) m.TitlePos = tt.Position;
            if (rv != null && !rv.FromDefinition) m.RevPos = rv.Position;
            if (!string.IsNullOrEmpty(m.DrawNo) || !string.IsNullOrEmpty(m.Title))
                m.Source = ((dn != null && dn.FromDynamic) || (tt != null && tt.FromDynamic) || (rv != null && rv.FromDynamic))
                    ? "动态块显示值" : "块属性";

            // 单字图号/图名基本不可能是真值（真图号如 D-XT1、真图名至少两字）：
            // 丢弃后用标题栏文字重认，避免把 "J" 这类杂字当成图号进清单。
            // 版次不在此列：版本号 "A" 本来就是单字。
            bool badDn = !string.IsNullOrEmpty(m.DrawNo) && m.DrawNo.Trim().Length < 2;
            bool badTt = !string.IsNullOrEmpty(m.Title) && m.Title.Trim().Length < 2;
            if (badDn) { m.DrawNo = ""; m.DrawNoPos = null; m.DrawNoFrom = ""; }
            if (badTt) { m.Title = ""; m.TitlePos = null; m.TitleFrom = ""; }

            // 逐字段回退：只要有字段空着（或刚丢弃了单字杂值）就用标题栏文字补，只补空字段，不覆盖已读对的值。
            bool needText = badDn || badTt
                || (string.IsNullOrEmpty(m.DrawNo) && string.IsNullOrEmpty(m.Title));
            if (needText && allowTextFallback && frameWcs.HasValue)
            {
                SheetMeta fromText = ReadTitleBarTexts(frameWcs.Value, cfg);
                bool usedText = false;
                if (string.IsNullOrEmpty(m.DrawNo) && !string.IsNullOrEmpty(fromText.DrawNo))
                { m.DrawNo = fromText.DrawNo; m.DrawNoPos = fromText.DrawNoPos; m.DrawNoFrom = "标题栏"; usedText = true; }
                if (string.IsNullOrEmpty(m.Title) && !string.IsNullOrEmpty(fromText.Title))
                { m.Title = fromText.Title; m.TitlePos = fromText.TitlePos; m.TitleFrom = "标题栏"; usedText = true; }
                if (string.IsNullOrEmpty(m.Rev) && !string.IsNullOrEmpty(fromText.Rev))
                { m.Rev = fromText.Rev; m.RevPos = fromText.RevPos; usedText = true; }
                if (usedText)
                {
                    if (string.IsNullOrEmpty(m.Source)) m.Source = "标题栏文字";
                    else if (m.Source != "标题栏文字") m.Source += "＋标题栏文字";
                }
            }
            return m;
        }

        /// <summary>Tag 配置支持 "图号|DRAWING_NO|A" 多候选、忽略大小写、支持 * 通配。</summary>
        private static string Pick(List<AttrInfo> attrs, string configured, string guessed)
        {
            AttrInfo a = PickInfo(attrs, configured, guessed);
            return a == null ? "" : a.Value;
        }

        /// <summary>Pick 的取条目版：返回命中的 AttrInfo（带 FromDynamic / Invisible 标记），没命中返回 null。</summary>
        private static AttrInfo PickInfo(List<AttrInfo> attrs, string configured, string guessed)
        {
            string[] keys = (configured ?? "").Split(new[] { '|', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            List<string> all = new List<string>(keys);
            if (!string.IsNullOrEmpty(guessed)) all.Add(guessed);

            foreach (string k0 in all)
            {
                string k = k0.Trim();
                if (k.Length == 0) continue;
                foreach (AttrInfo a in attrs)
                {
                    bool hit = k.Contains("*")
                        ? MatchWild(a.Tag, k)
                        : string.Equals(a.Tag, k, StringComparison.OrdinalIgnoreCase);
                    if (hit && !string.IsNullOrWhiteSpace(a.Value)) return a;   // 值进列表时已 CleanText 过，无需再 Trim
                }
            }
            // 配置为空且没猜到时，最后按值形态捞一次
            return null;
        }

        private static bool MatchWild(string s, string pattern)
        {
            string re = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            return Regex.IsMatch(s ?? "", re, RegexOptions.IgnoreCase);
        }

        // ---------------------------------------------------------------- 标题栏文字兜底
        /// <summary>
        /// 图框不是块属性（天正「图名标注」、 exploded 图框、纯文字标题栏）时，
        /// 在图框右下标题栏区域做一次交叉窗口选择，按位置和字形猜图号/图名/版次。
        /// </summary>
        public static SheetMeta ReadTitleBarTexts(Extents2d frame, FrameEntry cfg)
        {
            SheetMeta m = new SheetMeta { DrawNo = "", Title = "", Rev = "", Source = "" };
            Editor ed = AcadUtil.Ed;
            Database db = AcadUtil.Db;
            if (ed == null || db == null) return m;

            double w = frame.MaxPoint.X - frame.MinPoint.X;
            double h = frame.MaxPoint.Y - frame.MinPoint.Y;
            if (w <= 0 || h <= 0) return m;

            string hint = (cfg.TitleBarHint ?? "auto").ToLowerInvariant();
            double x0 = frame.MaxPoint.X - w * 0.55, x1 = frame.MaxPoint.X + w * 0.01;
            double y0 = frame.MinPoint.Y - h * 0.01, y1 = frame.MinPoint.Y + h * 0.30;
            if (hint.Contains("left")) { x0 = frame.MinPoint.X - w * 0.01; x1 = frame.MinPoint.X + w * 0.55; }
            if (hint.Contains("top")) { y0 = frame.MaxPoint.Y - h * 0.30; y1 = frame.MaxPoint.Y + h * 0.01; }

            List<Tuple<string, Point3d>> texts = new List<Tuple<string, Point3d>>();
            try
            {
                Point3d p1 = new Point3d(x0, y0, 0), p2 = new Point3d(x1, y1, 0);
                TypedValue[] filter = { new TypedValue((int)DxfCode.Start, "TEXT,MTEXT") };
                PromptSelectionResult r = ed.SelectCrossingWindow(p1, p2, new SelectionFilter(filter));
                if (r.Status == PromptStatus.OK && r.Value != null)
                {
                    using (Transaction tr = db.TransactionManager.StartTransaction())
                    {
                        foreach (SelectedObject so in r.Value)
                        {
                            Entity en = tr.GetObject(so.ObjectId, OpenMode.ForRead) as Entity;
                            if (en == null) continue;
                            string s = GetAnyText(en);
                            if (string.IsNullOrWhiteSpace(s)) continue;
                            Extents3d? ex = AcadUtil.TryExtents(en);
                            Point3d pos = ex.HasValue
                                ? new Point3d((ex.Value.MinPoint.X + ex.Value.MaxPoint.X) / 2,
                                              (ex.Value.MinPoint.Y + ex.Value.MaxPoint.Y) / 2, 0)
                                : Point3d.Origin;
                            texts.Add(new Tuple<string, Point3d>(CleanText(s), pos));
                        }
                        tr.Commit();
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("标题栏文字扫描失败：" + ex.Message); }

            // 天正自定义文字对象不认 TEXT/MTEXT 过滤器时，走统一文字扫描补一次（只在小区域内）。
            // 扫描期间命中全图文字缓存，不再全空间重遍历；平时走实时遍历。
            // 统一扫描覆盖普通文字/多行文字/块属性/块内文字/天正自定义文字/标注，比原来
            // 只看顶层「名字带 Text/TCH 的实体」更全。
            if (texts.Count == 0)
            {
                texts = ScanTextsInRect(x0, y0, x1, y1);
            }

            // 按「从右到左、从上到下」排，标题栏里图名通常在最显眼的一行
            // 胜出的文字同时记下中心点，供「自动定位锚点」学习用
            double bestTitle = -99, bestNo = -99, bestRev = -99;
            Point3d bestTitlePos = Point3d.Origin, bestNoPos = Point3d.Origin, bestRevPos = Point3d.Origin;
            foreach (var t in texts)
            {
                string s = t.Item1;
                if (s.Length == 0 || s.Length > 60) continue;
                double st = ScoreValueAsTitle(s) + (s.Length >= 4 ? 1 : 0);
                if (st > bestTitle) { bestTitle = st; m.Title = s; bestTitlePos = t.Item2; }
                double sn = ScoreValueAsDrawNo(s) + (Cjk.Matches(s).Count == 0 ? 1 : 0);
                if (sn > bestNo && s != m.Title) { bestNo = sn; m.DrawNo = s; bestNoPos = t.Item2; }
                double sr = ScoreValueAsRev(s);
                if (sr > bestRev && s != m.Title && s != m.DrawNo) { bestRev = sr; m.Rev = s; bestRevPos = t.Item2; }
            }
            if (bestTitle < 5) m.Title = "";
            else { m.TitlePos = bestTitlePos; m.TitleFrom = "标题栏"; }
            if (bestNo < 5) m.DrawNo = "";
            else { m.DrawNoPos = bestNoPos; m.DrawNoFrom = "标题栏"; }
            if (bestRev < 5) m.Rev = "";
            else m.RevPos = bestRevPos;
            return m;
        }

        /// <summary>把同一行、横向相邻的非中文文字碎片拼成一个图号（如 "J" + "01" → "J-01"）。
        /// 图框标题栏里的图号常被拆成多个 TEXT 实体，单取最高分/最近的一段只会得到 "J" 这类碎片。
        /// 只拼非中文碎片（中文是「图号」标签或图名，不参与图号拼接）；行差与间隙按矩形尺寸取相对值，
        /// 所以 1:100 与 1:150 的同一图框用同一套阈值。seed 为锚点/最高分的那段文字。</summary>
        private static string MergeDrawNoLine(List<Tuple<string, Point3d>> texts, Tuple<string, Point3d> seed,
                                              double lineTol, double maxGap)
        {
            if (seed == null || string.IsNullOrWhiteSpace(seed.Item1)) return "";
            if (lineTol <= 0) lineTol = 1;
            if (maxGap <= 0) maxGap = 1;
            List<Tuple<string, Point3d>> line = new List<Tuple<string, Point3d>>();
            foreach (Tuple<string, Point3d> t in texts)
            {
                if (string.IsNullOrWhiteSpace(t.Item1)) continue;
                if (Cjk.Matches(t.Item1).Count > 0) continue;
                if (Math.Abs(t.Item2.Y - seed.Item2.Y) > lineTol) continue;
                line.Add(t);
            }
            line.Sort(delegate(Tuple<string, Point3d> a, Tuple<string, Point3d> b)
            { return a.Item2.X.CompareTo(b.Item2.X); });
            int si = line.IndexOf(seed);
            if (si < 0) return seed.Item1.Trim();
            int lo = si, hi = si;
            while (lo > 0 && (line[lo].Item2.X - line[lo - 1].Item2.X) <= maxGap) lo--;
            while (hi < line.Count - 1 && (line[hi + 1].Item2.X - line[hi].Item2.X) <= maxGap) hi++;
            StringBuilder sb = new StringBuilder();
            for (int i = lo; i <= hi; i++) sb.Append(line[i].Item1.Trim());
            return sb.ToString();
        }

        /// <summary>
        /// 「点取图号/图名范围」的核心：读给定 WCS 矩形内的文字，按 prefer 挑出最像的一个值。
        /// prefer: drawno / title / rev / auto。同时覆盖普通 TEXT/MTEXT 与天正自定义文字对象。
        /// 返回清洗后的单个值，读不到返回空串。
        /// </summary>
        public static string ReadRegionValue(Extents2d region, string prefer)
        {
            Point3d center;
            return ReadRegionValueDetailed(region, prefer, out center);
        }

        /// <summary>★ v4.0.22：区域读值同时返回「被选中那段文字的中心点」。
        /// 校准图号/图名时用文字中心当锚点，而不是框选范围中心——范围画得松一点，
        /// 范围中心就会偏出标题格，锚点复核会被判失效，导致图号图名读错。</summary>
        public static string ReadRegionValueDetailed(Extents2d region, string prefer, out Point3d center)
        {
            center = new Point3d((region.MinPoint.X + region.MaxPoint.X) / 2,
                                 (region.MinPoint.Y + region.MaxPoint.Y) / 2, 0);
            List<Tuple<string, Point3d>> texts = ScanTextsInRect(
                region.MinPoint.X, region.MinPoint.Y, region.MaxPoint.X, region.MaxPoint.Y);
            if (texts.Count == 0) return "";

            string p = (prefer ?? "auto").ToLowerInvariant();
            string best = ""; double bestScore = -999;
            Tuple<string, Point3d> bestTuple = null;
            foreach (var t in texts)
            {
                string s = t.Item1;
                if (string.IsNullOrEmpty(s) || s.Length > 60) continue;
                double score;
                if (p == "drawno") score = ScoreValueAsDrawNo(s) + (Cjk.Matches(s).Count == 0 ? 2 : 0);
                else if (p == "title") score = ScoreValueAsTitle(s) + (s.Length >= 4 ? 1 : 0);
                else if (p == "rev") score = ScoreValueAsRev(s);
                else score = Math.Max(ScoreValueAsDrawNo(s), ScoreValueAsTitle(s));  // auto
                if (score > bestScore) { bestScore = score; best = s; bestTuple = t; }
                else if (score == bestScore && bestTuple != null)
                {
                    // 同分时取离区域中心更近的那段：用户框的是位置，中心处的文字最可能是目标。
                    // 防「D-SM1」与属性里残留的「D-SM1J」同分时靠遍历顺序定胜负。
                    double cx = (region.MinPoint.X + region.MaxPoint.X) / 2;
                    double cy = (region.MinPoint.Y + region.MaxPoint.Y) / 2;
                    double dNew = (t.Item2.X - cx) * (t.Item2.X - cx) + (t.Item2.Y - cy) * (t.Item2.Y - cy);
                    double dOld = (bestTuple.Item2.X - cx) * (bestTuple.Item2.X - cx) + (bestTuple.Item2.Y - cy) * (bestTuple.Item2.Y - cy);
                    if (dNew < dOld) { best = s; bestTuple = t; }
                }
            }
            if (bestTuple != null) center = new Point3d(bestTuple.Item2.X, bestTuple.Item2.Y, 0);
            if (bestScore < 3) return "";
            // 图号：最高分的一段再把同行相邻碎片拼上（"J" + "01" → "J-01"），拼完重打分，
            // 拼出来的更好就用拼出来的；拼坏了（分数更低）仍用原来那段。
            // 拼接只补碎片：种子本身已是完整图号（够长且分数够高）时不拼——否则会把同行
            // 的分区字母、标签碎片拼进真图号（"D-XT2" → "JD-XT2"，"D-SM1" → "D-SM1J"）。
            if (p == "drawno" && bestTuple != null
                && (best.Trim().Length <= 3 || ScoreValueAsDrawNo(best) < 5))
            {
                double rectW = region.MaxPoint.X - region.MinPoint.X;
                double rectH = region.MaxPoint.Y - region.MinPoint.Y;
                string merged = MergeDrawNoLine(texts, bestTuple, rectH * 0.5, rectW * 0.6);
                if (!string.IsNullOrEmpty(merged) && merged != best)
                {
                    double ms = ScoreValueAsDrawNo(merged) + (Cjk.Matches(merged).Count == 0 ? 2 : 0);
                    if (ms >= bestScore && ms >= 3) return merged;
                }
            }
            return best;
        }

        /// <summary>
        /// 列出指定 WCS 矩形内的全部文字及中心点，供「点取范围后人工点选确认哪段是图号/图名」用。
        /// 返回列表按位置从上到下、从左到右排序，方便在候选窗里对号入座。
        /// </summary>
        public static List<Tuple<string, Point3d>> ListRegionTexts(Extents2d region)
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            List<Tuple<string, Point3d>> list = ScanTextsInRect(
                region.MinPoint.X, region.MinPoint.Y, region.MaxPoint.X, region.MaxPoint.Y);
            list.Sort(delegate(Tuple<string, Point3d> a, Tuple<string, Point3d> b)
            {
                double dy = b.Item2.Y - a.Item2.Y;
                if (Math.Abs(dy) > 1) return dy > 0 ? 1 : -1;   // 先按 Y 从上到下
                return a.Item2.X < b.Item2.X ? -1 : 1;          // 同一行按 X 从左到右
            });
            sw.Stop();
            // 真机可据此判断「卡」是在取文字还是在画图/弹窗；毫秒来自实测，不写估计值。
            Logger.Info("点取候选文字：区域=(" + region.MinPoint.X.ToString("0") + ","
                + region.MinPoint.Y.ToString("0") + ")~(" + region.MaxPoint.X.ToString("0") + ","
                + region.MaxPoint.Y.ToString("0") + ")，读到 " + list.Count + " 段，耗时 "
                + sw.ElapsedMilliseconds.ToString() + " ms"
                + (_textCacheArmed ? "（走范围缓存）" : "（未武装缓存，全图遍历）"));
            return list;
        }

        /// <summary>
        /// 按「人工点选确认过的锚点」读文字：在锚点附近找中心点最近的文字返回其值。
        /// 录入时用户点选了某段文字 → 存它的精确中心点；批打时每张图按同一相对位置找最近文字。
        /// 比打分猜更准，且不同图框各存各的位置，互不干扰。读不到返回空串。
        /// mergeFragments=true（图号用）：最近的一段再把同行相邻碎片拼上（"J" + "01" → "J-01"）。
        /// </summary>
        public static string ReadAtNearest(double x, double y, double tol)
        {
            double dist;
            return ReadAtNearestDetailed(x, y, tol, false, out dist);
        }

        public static string ReadAtNearest(double x, double y, double tol, bool mergeFragments)
        {
            double dist;
            return ReadAtNearestDetailed(x, y, tol, mergeFragments, out dist);
        }

        /// <summary>
        /// ReadAtNearest 的完整版：同时返回最近文字中心到锚点的距离 dist（欧氏距离）。
        /// 扫描器用它判断锚点是否还指着原来的格子：离得太远说明同名图块在另一张图里
        /// 标题栏布局变了，锚点已失效，读到的值不能信。找不到文字时 dist 为 double.MaxValue。
        /// </summary>
        public static string ReadAtNearestDetailed(double x, double y, double tol, bool mergeFragments, out double dist)
        {
            if (tol <= 0) tol = 500;
            List<Tuple<string, Point3d>> texts = ScanTextsInRect(x - tol, y - tol, x + tol, y + tol);
            string best = ""; double bestDist = double.MaxValue;
            Tuple<string, Point3d> bestTuple = null;
            foreach (Tuple<string, Point3d> t in texts)
            {
                if (string.IsNullOrEmpty(t.Item1)) continue;
                double dx = t.Item2.X - x, dy = t.Item2.Y - y;
                double d = dx * dx + dy * dy;
                if (d < bestDist) { bestDist = d; best = t.Item1; bestTuple = t; }
            }
            dist = bestTuple == null ? double.MaxValue : Math.Sqrt(bestDist);
            Logger.Verbose("锚点读值：中心=(" + x.ToString("0") + "," + y.ToString("0")
                + ") 容差=" + tol.ToString("0") + " 最近=" + best + " 距离=" + dist.ToString("0"));
            // 拼接只补碎片（与 ReadRegionValue 同规则）：种子本身已是完整图号时不拼，
            // 且拼出来的必须比种子分数更高（等分也不拼，防止 "D-XT2" 被拼成 "JD-XT2"）。
            if (mergeFragments && bestTuple != null && Cjk.Matches(best).Count == 0
                && (best.Trim().Length <= 3 || ScoreValueAsDrawNo(best) < 5))
            {
                string merged = MergeDrawNoLine(texts, bestTuple, tol * 0.05, tol * 0.3);
                if (!string.IsNullOrEmpty(merged) && merged.Trim().Length >= 2
                    && ScoreValueAsDrawNo(merged) > ScoreValueAsDrawNo(best))
                {
                    Logger.Verbose("图号拼接：种子=" + best + " → " + merged);
                    return merged;
                }
            }
            return best;
        }

        // 扫描深度/数量上限：防止嵌套块或超大模型拖慢点取交互
        private const int MaxScanDepth = 6;
        private const int MaxScanTexts = 200;

        // ---- 全图文字缓存（卡顿专项）----
        // Scan 武装、EndTextCache 解除；第一次读值时才建缓存（一次全图遍历），
        // 之后每张图的标题栏/锚点/区域读值都从缓存里筛，不再反复全图遍历。
        // 只在 Scan 期间武装；平时（图框库点选等）走实时遍历，不留过期缓存。
        // ★ P0-6：缓存按「空间」建——旧实现模型空间 + 全部布局一起扫，
        //   模型里的图框会读到布局里同坐标的无关文字（图号张冠李戴）。
        private static List<Tuple<string, Point3d>> _textCache;
        // ★ v4.0.23：单次扫描内「块定义属性定义模板」缓存（按定义 ObjectId），只活在 Begin/EndTextCache 之间。
        private static Dictionary<ObjectId, List<AttrInfo>> _attrDefCache;
        private static Database _textCacheDb;
        private static ObjectId _textCacheSpace = ObjectId.Null;
        private static bool _textCacheArmed;
        private const int MaxCacheTexts = 10000;
        /// <summary>截断告警只报一次，避免每张图刷一条一样的日志。</summary>
        private static bool _truncWarned;
        // ★ 第四轮：框选后只建「框内文字缓存」，不再全图遍历。
        //   无框选 / 缓存未武装时仍是全图范围（MinValue..MaxValue），行为向后兼容。
        private static double _cacheX0 = double.MinValue, _cacheY0 = double.MinValue;
        private static double _cacheX1 = double.MaxValue, _cacheY1 = double.MaxValue;

        /// <summary>当前读值所在的空间（ObjectId.Null = 不限空间，扫模型 + 全部布局）。</summary>
        private static ObjectId _scanSpaceId = ObjectId.Null;

        /// <summary>
        /// 指定后续文字扫描只读某个空间（P0-6）。传 ObjectId.Null 恢复「全部空间」。
        /// 调用方在读某张图框前按它的 LayoutId 设置，读完由 EndTextCache 复位。
        /// </summary>
        public static void SetScanSpace(ObjectId spaceId)
        {
            _scanSpaceId = spaceId;
        }

        /// <summary>
        /// 为本次扫描武装文字缓存（只武装、不建；第一次读值时按需建）。
        /// regions 非空时只读这些范围（各范围并集 + 5% 余量）里的文字 —— 框选 8 张图不必扫全图几万行文字。
        /// </summary>
        public static void BeginTextCache(Database db, IList<Extents2d> regions = null)
        {
            _textCache = null;
            _attrDefCache = null;   // ★ v4.0.23：每轮扫描重新缓存属性定义模板
            _truncWarned = false;   // 每轮扫描重新计一次截断告警
            _textCacheDb = db;
            _textCacheSpace = ObjectId.Null;
            _textCacheArmed = db != null;
            _cacheX0 = double.MinValue; _cacheY0 = double.MinValue;
            _cacheX1 = double.MaxValue; _cacheY1 = double.MaxValue;
            if (regions != null && regions.Count > 0)
            {
                double x0 = double.MaxValue, y0 = double.MaxValue;
                double x1 = double.MinValue, y1 = double.MinValue;
                foreach (Extents2d r in regions)
                {
                    if (r == null) continue;
                    x0 = Math.Min(x0, Math.Min(r.MinPoint.X, r.MaxPoint.X));
                    x1 = Math.Max(x1, Math.Max(r.MinPoint.X, r.MaxPoint.X));
                    y0 = Math.Min(y0, Math.Min(r.MinPoint.Y, r.MaxPoint.Y));
                    y1 = Math.Max(y1, Math.Max(r.MinPoint.Y, r.MaxPoint.Y));
                }
                if (x1 > x0 && y1 > y0)
                {
                    double pad = Math.Max(x1 - x0, y1 - y0) * 0.05;
                    _cacheX0 = x0 - pad; _cacheY0 = y0 - pad;
                    _cacheX1 = x1 + pad; _cacheY1 = y1 + pad;
                }
            }
        }

        /// <summary>解除全图文字缓存武装并丢弃缓存，同时复位空间限定。</summary>
        public static void EndTextCache()
        {
            _textCache = null;
            _attrDefCache = null;
            _textCacheDb = null;
            _textCacheSpace = ObjectId.Null;
            _textCacheArmed = false;
            _scanSpaceId = ObjectId.Null;
        }

        /// <summary>
        /// 扫描 WCS 矩形内的「所有文字」，返回 (文字, 中心点 WCS)。
        /// 关键修复：旧版用 SelectCrossingWindow("TEXT,MTEXT") 只能选中模型空间顶层单行/多行文字，
        /// 图框里的图号图名大量是【块属性 ATTRIB / 图块内嵌文字 / 天正自定义文字 / 标注文字】，全都读不到，
        /// 导致点取时报「框选区域里没有文字」。这里改为遍历 + 递归块定义 + 变换矩阵到 WCS 的统一扫描。
        /// </summary>
        private static List<Tuple<string, Point3d>> ScanTextsInRect(double x0, double y0, double x1, double y1)
        {
            // 缓存已武装且是同一张图、同一空间：第一次用时建缓存（一次遍历），之后只筛缓存。
            // ★ P0-6：空间变了缓存必须重建，否则模型图框会读到布局里的文字。
            if (_textCacheArmed && _textCacheDb != null)
            {
                Database cur = AcadUtil.Db;
                if (cur != null && cur == _textCacheDb)
                {
                    if (_textCache == null || _textCacheSpace != _scanSpaceId)
                    {
                        _textCache = ScanTextsCore(_textCacheDb, _scanSpaceId,
                            _cacheX0, _cacheY0, _cacheX1, _cacheY1, MaxCacheTexts);
                        _textCacheSpace = _scanSpaceId;
                    }
                    List<Tuple<string, Point3d>> hit = new List<Tuple<string, Point3d>>();
                    foreach (Tuple<string, Point3d> t in _textCache)
                        if (InRect(t.Item2, x0, y0, x1, y1)) hit.Add(t);
                    return hit;
                }
            }
            return ScanTextsCore(AcadUtil.Db, _scanSpaceId, x0, y0, x1, y1, MaxScanTexts);
        }

        /// <summary>
        /// 一次遍历取矩形内文字（cap 为结果上限；缓存用大上限、全图矩形）。
        /// ★ P0-6：spaceId 非空时只扫该空间（模型/某布局），不再模型 + 全部布局混扫。
        /// </summary>
        private static List<Tuple<string, Point3d>> ScanTextsCore(Database db, ObjectId spaceId,
                                                                  double x0, double y0,
                                                                  double x1, double y1, int cap)
        {
            List<Tuple<string, Point3d>> texts = new List<Tuple<string, Point3d>>();
            if (db == null) return texts;
            if (cap <= 0) cap = MaxScanTexts;

            try
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt == null) { tr.Commit(); return texts; }

                    HashSet<ObjectId> visited = new HashSet<ObjectId>();
                    List<ObjectId> spaces = new List<ObjectId>();
                    if (!spaceId.IsNull)
                    {
                        // 指定空间：只扫它
                        spaces.Add(spaceId);
                    }
                    else
                    {
                        // 模型空间 + 所有布局空间都扫（未指定空间时的旧行为）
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
                    }

                    foreach (ObjectId sid in spaces)
                    {
                        BlockTableRecord btr = tr.GetObject(sid, OpenMode.ForRead) as BlockTableRecord;
                        if (btr == null) continue;
                        foreach (ObjectId id in btr)
                        {
                            if (texts.Count >= cap) break;
                            Entity en = tr.GetObject(id, OpenMode.ForRead) as Entity;
                            if (en == null) continue;
                            // ★ P0-4/P0-6：编号层的临时标记绝不参与文字读取
                            if (IsOverlayEntity(en)) continue;
                            // ★ P0-6：不可见 / 图层关闭 / 冻结的实体图面不显示，不该被读成图号图名
                            if (!AcadUtil.IsEntityDisplayed(en, tr)) continue;
                            CollectTextsRec(en, tr, Matrix3d.Identity, 0, x0, y0, x1, y1, texts, visited, cap);
                        }
                    }
                    tr.Commit();
                }
                // ★ 第十三轮（检查报告 P2-12）：截断绝不能静默。
                //   命中上限后剩余文字根本不参与识别，图号/图名会「莫名读不到」，
                //   用户只看到一片空白却不知道原因。这里明确进日志（每轮只报一次，不刷屏）。
                if (texts.Count >= cap && !_truncWarned)
                {
                    _truncWarned = true;
                    Logger.Warn("文字扫描达到上限 " + cap + " 条，剩余文字未参与识别，图号/图名可能读不到。"
                              + "建议缩小框选范围、或把不相关的图层关掉后再批打。");
                }
            }
            catch (Exception exx) { Logger.Verbose("区域文字扫描失败：" + exx.Message); }
            return texts;
        }

        /// <summary>是否本插件画在图面上的临时编号标记（专用图层上的实体）。</summary>
        private static bool IsOverlayEntity(Entity e)
        {
            try
            {
                if (e == null) return false;
                return string.Equals(e.Layer, SheetOrderOverlay.LayerName, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// 递归收集一个实体里可读取的文字。xform = 从该实体所在坐标系到 WCS 的累计变换。
        /// 覆盖：普通文字 / 多行文字 / 块属性 / 块内文字与嵌套块 / 天正自定义文字 / 标注文字。
        /// 只保留中心点落在目标矩形内的结果（点取哪段就列哪段）。
        /// </summary>
        private static void CollectTextsRec(Entity en, Transaction tr, Matrix3d xform, int depth,
                                            double x0, double y0, double x1, double y1,
                                            List<Tuple<string, Point3d>> texts, HashSet<ObjectId> visited, int cap)
        {
            if (en == null || depth > MaxScanDepth || texts.Count >= cap) return;

            // ---- 1) 块参照：先读块属性，再递归块定义里的文字 ----
            // 只读顶层块引用的属性：嵌套子块的属性不读（depth > 0 时跳过 1a），
            // 否则「同图框不同拾取点抓到不同子块的属性」。块定义里的普通文字仍继续扫（1b），
            // 那是图框自身的显示文字，不是嵌套块属性。
            BlockReference br = en as BlockReference;
            if (br != null)
            {
                // ★ 第十三轮（检查报告 P1-1）：块参照层先做包围盒剪枝。
                //   旧实现即使缓存范围只覆盖 8 个图框，也要把模型空间里每个块参照递归展开到底，
                //   才知道里面的文字落不落在范围里——全图几百个设备块/符号块白跑一遍，
                //   这就是「直达仍要几百毫秒」的残留成本。
                //   先在块参照自身包围盒上跟目标矩形比一次，完全不相交就整棵子树跳过；
                //   包围盒拿不到（天正自定义实体等）时按「相交」处理，绝不为提速丢文字。
                if (!BlockMayReach(br, x0, y0, x1, y1)) return;

                // 1a) 块属性（ATTRIB）：图号图名最常见的存放方式。Position 已是 WCS，不用再变换。
                if (depth == 0)
                {
                    bool displayMode = GlobalConfig.Current.AttrReadMode == AttrReadMode.DisplayText;
                    try
                    {
                        AttributeCollection ac = br.AttributeCollection;
                        if (ac != null)
                            foreach (ObjectId aid in ac)
                            {
                                if (texts.Count >= cap) break;
                                AttributeReference ar = tr.GetObject(aid, OpenMode.ForRead) as AttributeReference;
                                if (ar == null) continue;
                                bool invisible = false;
                                try { invisible = ar.Invisible; } catch { }
                                if (displayMode && invisible) continue;   // 隐藏属性图面不显示
                                string s = CleanText(ar.TextString);
                                if (string.IsNullOrWhiteSpace(s)) continue;
                                Point3d pos = AttributeCenter(ar);
                                if (InRect(pos, x0, y0, x1, y1)) texts.Add(new Tuple<string, Point3d>(s, pos));
                            }
                    }
                    catch (Exception exa) { Logger.Verbose("块属性读取跳过：" + exa.Message); }
                }

                // 1b) 块定义里的内嵌文字：用块变换把局部坐标换算到 WCS
                try
                {
                    // ★ P0-6：动态块必须用「求值后的匿名定义」（与外框同一口径），
                    //   旧实现取 DynamicBlockTableRecord（原始定义），隐藏状态下的文字会被读进来。
                    ObjectId defId = AcadUtil.EvaluatedDefinitionId(br);
                    if (!defId.IsNull && !visited.Contains(defId))
                    {
                        visited.Add(defId);
                        BlockTableRecord def = tr.GetObject(defId, OpenMode.ForRead) as BlockTableRecord;
                        if (def != null)
                        {
                            Matrix3d next = Multiply(xform, br.BlockTransform);
                            foreach (ObjectId cid in def)
                            {
                                if (texts.Count >= cap) break;
                                Entity child = tr.GetObject(cid, OpenMode.ForRead) as Entity;
                                if (child == null) continue;
                                // ★ P0-6：属性定义（AttributeDefinition）只是示例默认值，
                                //   真实值由实例属性（1a）提供；放进候选会与真实值同场竞争。
                                if (child is AttributeDefinition) continue;
                                // ★ P0-6：不可见 / 图层关闭 / 冻结的实体图面不显示，不读
                                if (!AcadUtil.IsEntityDisplayed(child, tr)) continue;
                                CollectTextsRec(child, tr, next, depth + 1, x0, y0, x1, y1, texts, visited, cap);
                            }
                        }
                        visited.Remove(defId);   // 同一块定义被多处引用时都要扫（各实例变换不同）
                    }
                }
                catch (Exception exb) { Logger.Verbose("块内文字读取跳过：" + exb.Message); }
                return;
            }

            // ---- 2) 普通文字 / 多行文字 / 天正自定义文字 / 标注 ----
            string txt = GetAnyText(en);
            if (string.IsNullOrWhiteSpace(txt)) return;
            Extents3d? ex = AcadUtil.TryExtents(en);
            Point3d local;
            if (ex.HasValue)
                local = new Point3d((ex.Value.MinPoint.X + ex.Value.MaxPoint.X) / 2,
                                    (ex.Value.MinPoint.Y + ex.Value.MaxPoint.Y) / 2, ex.Value.MinPoint.Z);
            else
            {
                Point3d? p = TryEntityPosition(en);
                if (!p.HasValue) return;
                local = p.Value;
            }
            Point3d wcs = Transform(local, xform);
            if (InRect(wcs, x0, y0, x1, y1))
                texts.Add(new Tuple<string, Point3d>(CleanText(txt), wcs));
        }

        /// <summary>
        /// 块参照的包围盒是否可能进入目标矩形（第十三轮提速）。
        /// 保守策略：只要拿不到包围盒 / 计算抛异常，就返回 true（照旧递归），
        /// 因为剪枝算错会直接变成「图号读不到」——宁可慢，不可错。
        /// </summary>
        private static bool BlockMayReach(BlockReference br, double x0, double y0, double x1, double y1)
        {
            try
            {
                Extents3d ex = br.GeometricExtents;   // 已是 WCS
                // 空范围（未武装缓存 / 全图）时矩形是 ±MaxValue，这里自然恒为相交，行为不变
                if (ex.MaxPoint.X < x0 || ex.MinPoint.X > x1) return false;
                if (ex.MaxPoint.Y < y0 || ex.MinPoint.Y > y1) return false;
                return true;
            }
            catch { return true; }
        }

        private static bool InRect(Point3d p, double x0, double y0, double x1, double y1)
        {
            return p.X >= x0 && p.X <= x1 && p.Y >= y0 && p.Y <= y1;
        }

        /// <summary>属性文字中心：优先几何包围盒，失败退回 Position，再乘块变换。</summary>
        private static Point3d AttributeCenter(AttributeReference ar)
        {
            try
            {
                Extents3d e = ar.GeometricExtents;
                if (!double.IsNaN(e.MinPoint.X) && !double.IsInfinity(e.MinPoint.X))
                    return new Point3d((e.MinPoint.X + e.MaxPoint.X) / 2,
                                       (e.MinPoint.Y + e.MaxPoint.Y) / 2, e.MinPoint.Z);
            }
            catch { }
            return ar.Position;
        }

        /// <summary>取实体可能的插入点（天正文字/标注反射用）。</summary>
        private static Point3d? TryEntityPosition(Entity en)
        {
            try
            {
                PropertyInfo p = PosProp(en.GetType());
                if (p != null && p.CanRead && p.GetValue(en, null) is Point3d)
                    return (Point3d)p.GetValue(en, null);
            }
            catch { }
            return null;
        }

        /// <summary>矩阵串联：先应用 first，再应用 second（AutoCAD .NET 为左乘）。</summary>
        private static Matrix3d Multiply(Matrix3d first, Matrix3d second)
        {
            try { return first.PreMultiplyBy(second); }
            catch { return second; }
        }

        private static Point3d Transform(Point3d p, Matrix3d m)
        {
            try { return p.TransformBy(m); }
            catch { return p; }
        }

        /// <summary>
        /// 统一取文字：DBText / MText / AttributeDefinition / 标注 / 天正自定义对象（反射兜底）。
        /// 反射覆盖常见属性名，兼容不同版本天正（TCH_TEXT / TCTEXT 等）。
        /// </summary>
        public static string GetAnyText(Entity en)
        {
            if (en == null) return "";
            DBText dt = en as DBText;
            if (dt != null) return dt.TextString;
            MText mt = en as MText;
            if (mt != null) return mt.Text;
            AttributeDefinition ad = en as AttributeDefinition;
            if (ad != null) return ad.TextString;
            // 标注（Dimension）的替换文字：2014 没有公开的 TextOverride 属性，全部走反射兜底
            if (en is Dimension)
            {
                try
                {
                    foreach (PropertyInfo dp in TextProps(en.GetType(), "TextOverride", "DimensionText", "Text"))
                    {
                        string s = Convert.ToString(dp.GetValue(en, null));
                        if (!string.IsNullOrWhiteSpace(s)) return s.Replace("<>", "");
                    }
                }
                catch { }
            }
            try
            {
                foreach (PropertyInfo p in TextProps(en.GetType(),
                    "TextString", "Text", "TextValue", "Content", "Caption"))
                {
                    string s = Convert.ToString(p.GetValue(en, null));
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
            }
            catch { }
            return "";
        }

        // ★ 第十七轮：反射属性按实体类型缓存。
        //   点取图号/图名时 ScanTextsCore 会遍历全图每个实体，旧版对每个 Line / Polyline / Circle
        //   都做 5~8 次 GetProperty + GetValue —— 几万个实体就是几十万次反射，这是交互卡的主因之一。
        //   同一类型的属性集合固定，按 Type 缓存一次后，非文字实体直接拿到空数组，零反射。
        private static readonly Dictionary<Type, PropertyInfo[]> _textProps =
            new Dictionary<Type, PropertyInfo[]>();
        private static readonly object _textPropsLock = new object();

        private static PropertyInfo[] TextProps(Type t, params string[] names)
        {
            PropertyInfo[] cached;
            lock (_textPropsLock)
            {
                if (_textProps.TryGetValue(t, out cached)) return cached;
                List<PropertyInfo> ps = new List<PropertyInfo>();
                foreach (string nm in names)
                {
                    PropertyInfo p = t.GetProperty(nm, BindingFlags.Public | BindingFlags.Instance);
                    if (p != null && p.CanRead) ps.Add(p);
                }
                cached = ps.ToArray();
                _textProps[t] = cached;
                return cached;
            }
        }

        private static readonly Dictionary<Type, PropertyInfo> _posProps =
            new Dictionary<Type, PropertyInfo>();

        private static PropertyInfo PosProp(Type t)
        {
            PropertyInfo cached;
            lock (_textPropsLock)
            {
                if (_posProps.TryGetValue(t, out cached)) return cached;
                cached = t.GetProperty("Position", BindingFlags.Public | BindingFlags.Instance);
                _posProps[t] = cached;
                return cached;
            }
        }
    }
}
