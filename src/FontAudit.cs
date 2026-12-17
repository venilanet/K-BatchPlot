using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;
using Autodesk.AutoCAD.DatabaseServices;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;
using AcDoc = Autodesk.AutoCAD.ApplicationServices.Document;

namespace MPlot
{
    /// <summary>
    /// 字体检查 / 导出 / 一键替换的 AutoCAD 侧实现（v4.0.13）。
    ///   · 检查：遍历 TextStyleTable 全部样式（含外部参照带进来的），取 FontFileName / BigFontFileName；
    ///     按 CAD 查找顺序（图纸目录 → 支持路径及其 Fonts → Windows 字体目录）解析，再用
    ///     HostApplicationServices.FindFile 兜底；
    ///   · 替换：单事务修改样式定义（只改字体、不改文字），外部参照样式只读跳过，一次 UNDO 可撤；
    ///   · 导出：把找到的标准/大字体复制到目标文件夹 + 写清单 txt。
    /// 只读检查不修改图纸；替换必须由调用方二次确认。
    /// </summary>
    public static class FontAudit
    {
        // ---------------------------------------------------------------- 索引 / 收集

        /// <summary>按 CAD 查找顺序建立字体索引（先加入的目录优先）。</summary>
        public static FontFileIndex BuildIndex(string drawingDir)
        {
            FontFileIndex idx = new FontFileIndex();
            try
            {
                if (!string.IsNullOrWhiteSpace(drawingDir))
                {
                    idx.AddDirectory(drawingDir);
                    idx.AddDirectory(Path.Combine(drawingDir, "Fonts"));
                }
            }
            catch { }

            // 支持文件搜索路径（系统变量 ACAD，分号分隔），每个目录及其 Fonts 子目录
            try
            {
                object v = AcCore.GetSystemVariable("ACAD");
                string acad = v == null ? "" : Convert.ToString(v);
                if (!string.IsNullOrEmpty(acad))
                {
                    foreach (string raw in acad.Split(';'))
                    {
                        string d = (raw ?? "").Trim().Trim('"');
                        if (d.Length == 0) continue;
                        idx.AddDirectory(d);
                        try { idx.AddDirectory(Path.Combine(d, "Fonts")); } catch { }
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("读支持路径 ACAD 失败：" + ex.Message); }

            // AutoCAD 程序目录 Fonts
            try
            {
                string exe = "";
                try { exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName; } catch { }
                if (!string.IsNullOrEmpty(exe))
                    idx.AddDirectory(Path.Combine(Path.GetDirectoryName(exe), "Fonts"));
            }
            catch { }

            // Windows 字体目录 + 当前用户字体目录（TrueType）
            string winFonts = "";
            try { winFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts); } catch { }
            if (string.IsNullOrEmpty(winFonts))
            {
                try { winFonts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts"); } catch { }
            }
            if (!string.IsNullOrEmpty(winFonts)) idx.AddDirectory(winFonts);
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(local))
                    idx.AddDirectory(Path.Combine(Path.Combine(Path.Combine(local, "Microsoft"), "Windows"), "Fonts"));
            }
            catch { }

            // TrueType 家族名（黑体 / SimHei 等）-> 文件名：从注册表已安装字体清单登记别名
            try { RegisterFontAliases(idx, Registry.LocalMachine); } catch { }
            try { RegisterFontAliases(idx, Registry.CurrentUser); } catch { }
            return idx;
        }

        private static void RegisterFontAliases(FontFileIndex idx, RegistryKey root)
        {
            try
            {
                using (RegistryKey k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts"))
                {
                    if (k == null) return;
                    foreach (string valueName in k.GetValueNames())
                    {
                        if (string.IsNullOrWhiteSpace(valueName)) continue;
                        object val = k.GetValue(valueName);
                        string file = val == null ? "" : Convert.ToString(val);
                        if (string.IsNullOrWhiteSpace(file)) continue;
                        string path = idx.ResolveFile(file);
                        if (path.Length == 0) continue;
                        string clean = valueName;
                        int p = clean.IndexOf('(');
                        if (p > 0) clean = clean.Substring(0, p);
                        clean = clean.Trim();
                        if (clean.Length > 0) idx.AddAlias(clean, path);
                        // 也登记去掉空格的写法（如 SimHei / 黑体）
                        if (clean.IndexOf(' ') > 0) idx.AddAlias(clean.Replace(" ", ""), path);
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("读注册表字体清单跳过：" + ex.Message); }
        }

        /// <summary>HostApplicationServices.FindFile 兜底（反射调用，避免不同版本签名差异编译失败）。</summary>
        private static string FindViaCad(string fontName, Database db)
        {
            if (FontFileIndex.IsNoFont(fontName) || db == null) return "";
            try
            {
                Type t = typeof(TextStyleTable).Assembly.GetType("Autodesk.AutoCAD.DatabaseServices.HostApplicationServices");
                if (t == null) return "";
                object cur = null;
                PropertyInfo curP = t.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
                if (curP != null) cur = curP.GetValue(null, null);
                if (cur == null) return "";
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                {
                    if (m.Name != "FindFile") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != 3) continue;
                    object arg3 = null;
                    if (ps[2].ParameterType.IsEnum)
                        arg3 = Enum.Parse(ps[2].ParameterType, "Default");
                    else if (ps[2].ParameterType.IsValueType)
                        arg3 = Activator.CreateInstance(ps[2].ParameterType);
                    object target = m.IsStatic ? null : cur;
                    object r = m.Invoke(target, new object[] { fontName, db, arg3 });
                    string s = r as string;
                    if (!string.IsNullOrEmpty(s) && File.Exists(s)) return s;
                }
            }
            catch (Exception ex) { Logger.Verbose("HostApplicationServices.FindFile 跳过：" + ex.Message); }
            return "";
        }

        private static bool IsDependent(TextStyleTableRecord rec)
        {
            if (rec == null) return false;
            try
            {
                string[] names = { "IsDependent", "IsXrefDependent", "IsXRef", "IsFromXref" };
                for (int i = 0; i < names.Length; i++)
                {
                    PropertyInfo p = rec.GetType().GetProperty(names[i], BindingFlags.Public | BindingFlags.Instance);
                    if (p != null && p.PropertyType == typeof(bool))
                        return (bool)p.GetValue(rec, null);
                }
            }
            catch { }
            return false;
        }

        /// <summary>从指定数据库读全部文字样式并解析字体（不弹窗、不改图）。</summary>
        public static List<FontStyleEntry> CollectFromDatabase(Database db, out string drawingName, out string drawingDir)
        {
            drawingName = "";
            drawingDir = "";
            List<FontStyleEntry> raw = new List<FontStyleEntry>();
            if (db == null) return new List<FontStyleEntry>();
            try { drawingName = db.Filename ?? ""; } catch { }
            try { drawingDir = string.IsNullOrEmpty(drawingName) ? "" : Path.GetDirectoryName(drawingName); } catch { }
            FontFileIndex idx = BuildIndex(drawingDir);
            try
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    TextStyleTable st = tr.GetObject(db.TextStyleTableId, OpenMode.ForRead) as TextStyleTable;
                    if (st != null)
                    {
                        foreach (ObjectId id in st)
                        {
                            TextStyleTableRecord rec = null;
                            try { rec = tr.GetObject(id, OpenMode.ForRead) as TextStyleTableRecord; } catch { }
                            if (rec == null) continue;
                            FontStyleEntry e = new FontStyleEntry();
                            try { e.StyleName = rec.Name ?? ""; } catch { }
                            try { e.StandardFont = rec.FileName ?? ""; } catch { }
                            try { e.BigFont = rec.BigFontFileName ?? ""; } catch { }
                            e.IsXref = IsDependent(rec);
                            raw.Add(e);
                        }
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex) { Logger.Warn("读取文字样式失败：" + ex.Message); }

            // HostApplicationServices.FindFile 兜底：索引里没找到的字体再问一次 CAD 自己
            for (int i = 0; i < raw.Count; i++)
            {
                if (!FontFileIndex.IsNoFont(raw[i].StandardFont) && idx.Resolve(raw[i].StandardFont).Length == 0)
                {
                    string p = FindViaCad(raw[i].StandardFont, db);
                    if (p.Length > 0) idx.AddFile(p);
                }
                if (!FontFileIndex.IsNoFont(raw[i].BigFont) && idx.Resolve(raw[i].BigFont).Length == 0)
                {
                    string p = FindViaCad(raw[i].BigFont, db);
                    if (p.Length > 0) idx.AddFile(p);
                }
            }
            return FontAuditCore.Check(raw, idx);
        }

        /// <summary>收集当前活动图纸的字体检查结果。</summary>
        public static List<FontStyleEntry> Collect(out string drawingName, out string drawingDir)
        {
            drawingName = "";
            drawingDir = "";
            AcDoc doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) return new List<FontStyleEntry>();
            try { return CollectFromDatabase(doc.Database, out drawingName, out drawingDir); }
            catch (Exception ex) { Logger.Warn("字体检查失败：" + ex.Message); return new List<FontStyleEntry>(); }
        }

        /// <summary>导出前轻量检查：返回缺失样式列表（失败时返回空，不阻断导出）。</summary>
        public static List<FontStyleEntry> CheckBeforeExport(Database db)
        {
            try
            {
                string dn, dd;
                List<FontStyleEntry> styles = CollectFromDatabase(db, out dn, out dd);
                return FontAuditCore.MissingOnly(styles);
            }
            catch (Exception ex)
            {
                Logger.Verbose("导出前字体检查跳过：" + ex.Message);
                return new List<FontStyleEntry>();
            }
        }

        /// <summary>导出前缺失提示文字（最多列 maxLines 条，超出注明还有多少条）。</summary>
        public static string MissingSummaryText(IList<FontStyleEntry> missing, int maxLines)
        {
            if (missing == null || missing.Count == 0) return "";
            List<string> lines = FontAuditCore.MissingLines(missing);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("检测到 " + missing.Count + " 个文字样式缺失字体文件（导出后对应文字可能显示空白或乱码）：");
            for (int i = 0; i < lines.Count && i < maxLines; i++) sb.AppendLine("  · " + lines[i]);
            if (lines.Count > maxLines) sb.AppendLine("  … 还有 " + (lines.Count - maxLines) + " 条，完整清单请点菜单「字体检查」查看。");
            return sb.ToString();
        }

        // ---------------------------------------------------------------- 一键替换

        /// <summary>默认替换字体所在目录（优先含 simplex.shx / gbcbig.shx 的支持路径，其次 Windows 字体目录）。</summary>
        public static string FindFontsDirForDialog()
        {
            try
            {
                string drawingDir = "";
                AcDoc doc = AcCore.DocumentManager.MdiActiveDocument;
                if (doc != null)
                {
                    try { drawingDir = Path.GetDirectoryName(doc.Database.Filename ?? ""); } catch { }
                }
                FontFileIndex idx = BuildIndex(drawingDir);
                foreach (string d in idx.Directories)
                {
                    try
                    {
                        if (Directory.Exists(d)
                            && (File.Exists(Path.Combine(d, "simplex.shx")) || File.Exists(Path.Combine(d, "gbcbig.shx"))))
                            return d;
                    }
                    catch { }
                }
            }
            catch { }
            try
            {
                string wf = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
                if (!string.IsNullOrEmpty(wf) && Directory.Exists(wf)) return wf;
            }
            catch { }
            return "";
        }

        /// <summary>
        /// v4.0.14：列出发给「选择字体文件」窗口的候选。
        /// 大字体只用 SHX（参考 MSteel 的大字体列表）；标准字体同时给 SHX / TTF / TTC / OTF。
        /// preferredName（如 gbcbig.shx / simplex.shx）排在列表靠前并预选。
        /// </summary>
        public static List<FontFileChoice> AvailableFonts(bool standard, string preferredName)
        {
            List<FontFileChoice> list = new List<FontFileChoice>();
            try
            {
                string drawingDir = "";
                AcDoc doc = AcCore.DocumentManager.MdiActiveDocument;
                if (doc != null)
                {
                    try { drawingDir = Path.GetDirectoryName(doc.Database.Filename ?? ""); } catch { }
                }
                FontFileIndex idx = BuildIndex(drawingDir);
                foreach (KeyValuePair<string, string> kv in idx.Entries)
                {
                    string name = kv.Key ?? "";
                    string ext = Path.GetExtension(name);
                    if (standard)
                    {
                        if (!(ext.Equals(".shx", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".otf", StringComparison.OrdinalIgnoreCase))) continue;
                    }
                    else
                    {
                        if (!ext.Equals(".shx", StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    FontFileChoice c = new FontFileChoice();
                    c.FileName = name;
                    c.FullPath = kv.Value ?? "";
                    try { c.Folder = Path.GetDirectoryName(c.FullPath) ?? ""; } catch { }
                    c.Preferred = string.Equals(name, preferredName, StringComparison.OrdinalIgnoreCase);
                    list.Add(c);
                }
            }
            catch (Exception ex) { Logger.Verbose("读取字体候选列表跳过：" + ex.Message); }
            list.Sort(delegate(FontFileChoice a, FontFileChoice b)
            {
                if (a == null || b == null) return 0;
                if (a.Preferred != b.Preferred) return a.Preferred ? -1 : 1;
                int byName = string.Compare(a.FileName, b.FileName, StringComparison.OrdinalIgnoreCase);
                return byName != 0 ? byName : string.Compare(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        /// <summary>
        /// 一键替换所有缺失的标准字体 / 大字体：只改样式定义（单事务，可一次 UNDO 撤销），
        /// 外部参照样式只读跳过并返回名称。调用前必须由界面二次确认。
        /// </summary>
        public static bool ReplaceMissing(bool standard, string newFont, out int changed,
            out List<string> skippedXref, out string message)
        {
            changed = 0;
            skippedXref = new List<string>();
            message = "";
            AcDoc doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { message = "没有打开的图纸。"; return false; }
            string dn, dd;
            List<FontStyleEntry> before = Collect(out dn, out dd);
            List<string> xrefTmp;
            List<FontStyleEntry> targets = FontAuditCore.ReplacableStyles(before, standard, out xrefTmp);
            skippedXref = xrefTmp;
            if (targets.Count == 0)
            {
                message = "没有缺失且可替换的" + (standard ? "标准字体" : "大字体") + "样式。";
                return false;
            }
            HashSet<string> targetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FontStyleEntry e in targets) if (!string.IsNullOrEmpty(e.StyleName)) targetNames.Add(e.StyleName);
            string fontName = FontAuditCore.NormalizeReplacementFont(newFont, standard ? "simplex.shx" : "gbcbig.shx");
            if (fontName.Length == 0) { message = "没有指定替换字体。"; return false; }
            int ch;
            List<string> sk;
            string m;
            bool ok = ReplaceCore(standard, fontName, targetNames, out ch, out sk, out m);
            changed = ch;
            if (sk != null) foreach (string s in sk) if (!skippedXref.Contains(s)) skippedXref.Add(s);
            message = m;
            if (ok)
                Logger.Info("字体检查：一键替换" + (standard ? "标准字体" : "大字体") + " -> " + fontName
                    + "，修改 " + changed + " 个样式，跳过外部参照 " + skippedXref.Count + " 个。");
            return ok;
        }

        /// <summary>
        /// ★ v4.0.17：单项替换与一键替换共用的唯一写入核心。
        /// 之前单项替换另写一套（先 ForRead 再 ForWrite 同一对象、并对缺失状态做二次判定），
        /// 真机表现为「双击能选字体但替换不生效，一键替换却成功」。统一到这里后两条路径行为完全一致。
        /// </summary>
        private static bool ReplaceCore(bool standard, string fontName, HashSet<string> targetNames,
            out int changed, out List<string> skippedXref, out string message)
        {
            changed = 0;
            skippedXref = new List<string>();
            message = "";
            AcDoc doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { message = "没有打开的图纸。"; return false; }
            try
            {
                using (doc.LockDocument())
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    TextStyleTable st = tr.GetObject(doc.Database.TextStyleTableId, OpenMode.ForRead) as TextStyleTable;
                    if (st == null) { message = "图纸里没有文字样式表。"; return false; }
                    foreach (ObjectId id in st)
                    {
                        TextStyleTableRecord rec = null;
                        try { rec = tr.GetObject(id, OpenMode.ForRead) as TextStyleTableRecord; } catch { }
                        if (rec == null) continue;
                        string nm = "";
                        try { nm = rec.Name ?? ""; } catch { }
                        if (!targetNames.Contains(nm)) continue;
                        if (IsDependent(rec))
                        {
                            if (!skippedXref.Contains(nm)) skippedXref.Add(nm);
                            continue;
                        }
                        try
                        {
                            // 直接按写模式打开；不再另存一个 ForRead 引用，避免同一对象重复打开导致写入丢失。
                            TextStyleTableRecord w = tr.GetObject(id, OpenMode.ForWrite) as TextStyleTableRecord;
                            if (w == null)
                            {
                                if (!skippedXref.Contains(nm)) skippedXref.Add(nm);
                                continue;
                            }
                            if (standard) w.FileName = fontName;
                            else w.BigFontFileName = fontName;
                            changed++;
                        }
                        catch (Exception exRow)
                        {
                            if (!skippedXref.Contains(nm)) skippedXref.Add(nm);
                            Logger.Verbose("替换样式「" + nm + "」跳过：" + exRow.Message);
                        }
                    }
                    if (changed == 0)
                    {
                        tr.Abort();
                        message = "没有样式被修改（可能样式不存在或全部属于外部参照）。";
                        return false;
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex)
            {
                changed = 0;
                message = "替换失败，未提交：" + ex.Message;
                return false;
            }
            message = "已把 " + changed + " 个样式的" + (standard ? "标准字体" : "大字体") + "替换为 " + fontName + "。";
            return true;
        }

        /// <summary>
        /// ★ v4.0.15：只替换选中的那一个文字样式（字体检查窗口里点选一行 → 选字体 → 这里落盘）。
        /// 不碰其他样式；外部参照样式只读跳过；单事务，可一次 UNDO 撤销。
        /// </summary>
        public static bool ReplaceOne(bool standard, string styleName, string newFont, out string message)
        {
            message = "";
            AcDoc doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { message = "没有打开的图纸。"; return false; }
            string want = (styleName ?? "").Trim();
            if (want.Length == 0) { message = "没有指定要替换的文字样式。"; return false; }
            string fontName = FontAuditCore.NormalizeReplacementFont(newFont, standard ? "simplex.shx" : "gbcbig.shx");
            if (fontName.Length == 0) { message = "没有指定替换字体。"; return false; }

            // ★ v4.0.17：走与「一键替换」完全相同的写入核心，只把目标限定为这一个样式。
            //   不再单独实现一套替换逻辑——那是「双击能选、替换不生效」的根因。
            HashSet<string> targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            targets.Add(want);
            int changed;
            List<string> skipped;
            bool ok = ReplaceCore(standard, fontName, targets, out changed, out skipped, out message);
            if (!ok) return false;
            if (skipped != null && skipped.Count > 0)
            {
                message = "文字样式「" + want + "」属于外部参照，只读不可替换。";
                return false;
            }
            message = "已把样式「" + want + "」的" + (standard ? "标准字体" : "大字体")
                + "替换为 " + fontName + "。可用 U（UNDO）撤销。";
            Logger.Info("字体检查：单项替换 样式=" + want + " " + (standard ? "标准字体" : "大字体")
                + " -> " + fontName);
            return true;
        }

        // ---------------------------------------------------------------- 导出

        /// <summary>默认导出文件夹：图纸所在目录下的「字体文件」；未保存的图退回「我的文档\字体文件」。</summary>
        public static string DefaultExportFolder(string drawingDir)
        {
            string baseDir = drawingDir;
            if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
            {
                try { baseDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); } catch { }
            }
            if (string.IsNullOrWhiteSpace(baseDir)) baseDir = Path.GetTempPath();
            return Path.Combine(baseDir, "字体文件");
        }
    }
}
