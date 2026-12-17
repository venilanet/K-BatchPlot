using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MPlot
{
    /// <summary>
    /// 一条文字样式的字体检查结果（纯数据，不依赖 AutoCAD，便于离线自测）。
    /// 标准字体 = TextStyleTableRecord.FontFileName；大字体 = BigFontFileName。
    /// 外部参照带进来的样式同样列出来，但只读、不可替换。
    /// </summary>
    public sealed class FontStyleEntry
    {
        public string StyleName { get; set; }
        public string StandardFont { get; set; }
        public string BigFont { get; set; }
        public string StandardFoundPath { get; set; }
        public string BigFontFoundPath { get; set; }
        public bool HasStandard { get; set; }
        public bool HasBigFont { get; set; }
        public bool StandardMissing { get; set; }
        public bool BigFontMissing { get; set; }
        public bool IsXref { get; set; }
        public string Note { get; set; }

        public bool AnyMissing { get { return StandardMissing || BigFontMissing; } }

        public FontStyleEntry()
        {
            StyleName = ""; StandardFont = ""; BigFont = "";
            StandardFoundPath = ""; BigFontFoundPath = ""; Note = "";
        }
    }

    /// <summary>字体替换列表里的一条候选（v4.0.14：点选式选择，不再只能手输文件名）。</summary>
    public sealed class FontFileChoice
    {
        public string FileName { get; set; }
        public string FullPath { get; set; }
        public string Folder { get; set; }
        public bool Preferred { get; set; }
        public FontFileChoice() { FileName = ""; FullPath = ""; Folder = ""; }
    }

    /// <summary>导出一个字体文件的计划（按文件名去重，同名字体只导第一个来源）。</summary>
    public sealed class FontExportFile
    {
        public string FileName { get; set; }
        public string SourcePath { get; set; }
        public List<string> UsedByStyles { get; private set; }
        /// <summary>true = 目标文件夹已有同名文件，本次按用户选择跳过（未覆盖）。</summary>
        public bool SkippedExisting { get; set; }
        public FontExportFile() { FileName = ""; SourcePath = ""; UsedByStyles = new List<string>(); }
    }

    /// <summary>
    /// 字体文件索引与查找：严格按 CAD 的查找顺序
    ///   图纸所在目录 → 支持文件搜索路径（含各自 Fonts 子目录）→ Windows 字体目录（含用户字体目录）
    /// 先加入的目录优先；同名文件只认先找到的那个。
    /// TrueType 字体除文件名外，还支持按字体家族名（黑体 / SimHei 等，来自注册表字体清单）查。
    /// </summary>
    public sealed class FontFileIndex
    {
        // 小写文件名 -> 完整路径
        private readonly Dictionary<string, string> _byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // 家族名/别名 -> 完整路径
        private readonly Dictionary<string, string> _alias = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _dirs = new List<string>();

        public IList<string> Directories { get { return _dirs; } }
        public int FileCount { get { return _byName.Count; } }
        /// <summary>已索引的全部字体文件（文件名 → 完整路径），供「点选字体」列表使用。</summary>
        public IEnumerable<KeyValuePair<string, string>> Entries { get { return _byName; } }

        /// <summary>登记一个搜索目录（不存在则忽略）。同一文件名先登记的优先。</summary>
        public void AddDirectory(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            string d = dir.Trim().Trim('"');
            if (d.Length == 0) return;
            try { d = Path.GetFullPath(d); } catch { }
            if (!_dirs.Contains(d)) _dirs.Add(d);
            try
            {
                if (!Directory.Exists(d)) return;
                string[] files = Directory.GetFiles(d);
                for (int i = 0; i < files.Length; i++)
                {
                    string name = Path.GetFileName(files[i]);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!_byName.ContainsKey(name)) _byName[name] = files[i];
                }
            }
            catch { /* 目录不可读忽略，不影响其它目录 */ }
        }

        /// <summary>登记单个已找到的字体文件（如 HostApplicationServices.FindFile 查到的路径）。</summary>
        public void AddFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string p = path.Trim().Trim('"');
            string name = FileNameOnly(p);
            if (name.Length == 0) return;
            if (!_byName.ContainsKey(name)) _byName[name] = p;
        }

        /// <summary>登记字体家族别名（如 "黑体" / "SimHei" -> simhei.ttf 路径）。</summary>
        public void AddAlias(string alias, string path)
        {
            if (string.IsNullOrWhiteSpace(alias) || string.IsNullOrWhiteSpace(path)) return;
            string a = alias.Trim();
            if (a.Length == 0 || !File.Exists(path)) return;
            if (!_alias.ContainsKey(a)) _alias[a] = path;
        }

        /// <summary>纯文件查找（不查别名）：fontName 允许带路径、带扩展名或不带扩展名。</summary>
        public string ResolveFile(string fontName)
        {
            if (string.IsNullOrWhiteSpace(fontName)) return "";
            string raw = fontName.Trim().Trim('"');
            if (raw.Length == 0 || raw == "---") return "";
            try { if (File.Exists(raw)) return Path.GetFullPath(raw); } catch { }
            string name = FileNameOnly(raw);
            if (name.Length == 0) return "";
            string p;
            if (_byName.TryGetValue(name, out p)) return p;
            if (name.IndexOf('.') < 0)
            {
                if (_byName.TryGetValue(name + ".shx", out p)) return p;
                if (_byName.TryGetValue(name + ".ttf", out p)) return p;
                if (_byName.TryGetValue(name + ".ttc", out p)) return p;
                if (_byName.TryGetValue(name + ".otf", out p)) return p;
            }
            return "";
        }

        /// <summary>查字体：先按文件名，再按 TrueType 家族别名；找不到返回空串。</summary>
        public string Resolve(string fontName)
        {
            string p = ResolveFile(fontName);
            if (p.Length > 0) return p;
            if (string.IsNullOrWhiteSpace(fontName)) return "";
            string raw = fontName.Trim().Trim('"');
            if (raw.Length == 0 || raw == "---") return "";
            // 家族名可能带 (TrueType)/(OpenType) 后缀或路径
            string fam = FileNameOnly(raw);
            int dot = fam.LastIndexOf('.');
            if (dot > 0)
            {
                string ext = fam.Substring(dot);
                if (ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".otf", StringComparison.OrdinalIgnoreCase))
                    fam = fam.Substring(0, dot);
            }
            string a;
            if (_alias.TryGetValue(fam, out a)) return a;
            if (_alias.TryGetValue(raw, out a)) return a;
            return "";
        }

        /// <summary>从 "C:\xx\yy.shx" 或 "yy.shx" 取文件名（不依赖 Path.GetFileName 的非法字符行为）。</summary>
        public static string FileNameOnly(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string t = s.Trim().Trim('"');
            int slash = t.LastIndexOfAny(new char[] { '\\', '/' });
            if (slash >= 0 && slash + 1 < t.Length) t = t.Substring(slash + 1);
            return t.Trim();
        }

        /// <summary>解析字体：返回找到的完整路径；找不到返回空。占位写法（空/---）不算缺失。</summary>
        public static string ResolveFont(FontFileIndex index, string fontName)
        {
            if (IsNoFont(fontName)) return "";
            if (index == null) return "";
            return index.Resolve(fontName);
        }

        /// <summary>空、--- 等占位写法（CAD 里大字体常用 --- 表示没设大字体）。</summary>
        public static bool IsNoFont(string fontName)
        {
            if (string.IsNullOrWhiteSpace(fontName)) return true;
            string t = fontName.Trim().Trim('"');
            return t.Length == 0 || t == "---" || t == "-";
        }

        /// <summary>TrueType 字体（.ttf/.ttc/.otf）。</summary>
        public static bool IsTrueType(string fontName)
        {
            if (string.IsNullOrWhiteSpace(fontName)) return false;
            string t = FileNameOnly(fontName).ToLowerInvariant();
            return t.EndsWith(".ttf") || t.EndsWith(".ttc") || t.EndsWith(".otf");
        }
    }

    /// <summary>
    /// 字体检查/导出纯逻辑：把（样式名, 标准字体, 大字体, 是否外部参照）转成检查结果、
    /// 规划导出文件清单、生成清单 txt。文件查找全部走 FontFileIndex，不在 UI 里另拼路径。
    /// </summary>
    public static class FontAuditCore
    {
        /// <summary>检查一批样式：解析字体、标记缺失。</summary>
        public static List<FontStyleEntry> Check(IEnumerable<FontStyleEntry> rawStyles, FontFileIndex index)
        {
            List<FontStyleEntry> list = new List<FontStyleEntry>();
            if (rawStyles == null) return list;
            foreach (FontStyleEntry src in rawStyles)
            {
                if (src == null) continue;
                FontStyleEntry e = new FontStyleEntry();
                e.StyleName = (src.StyleName ?? "").Trim();
                e.IsXref = src.IsXref;
                e.Note = src.Note ?? "";
                string std = src.StandardFont ?? "";
                string big = src.BigFont ?? "";
                e.StandardFont = FontFileIndex.IsNoFont(std) ? "" : std.Trim().Trim('"');
                e.BigFont = FontFileIndex.IsNoFont(big) ? "" : big.Trim().Trim('"');
                e.HasStandard = e.StandardFont.Length > 0;
                e.HasBigFont = e.BigFont.Length > 0;
                if (e.HasStandard)
                {
                    e.StandardFoundPath = FontFileIndex.ResolveFont(index, e.StandardFont);
                    e.StandardMissing = string.IsNullOrEmpty(e.StandardFoundPath);
                }
                if (e.HasBigFont)
                {
                    e.BigFontFoundPath = FontFileIndex.ResolveFont(index, e.BigFont);
                    e.BigFontMissing = string.IsNullOrEmpty(e.BigFontFoundPath);
                }
                list.Add(e);
            }
            return list;
        }

        /// <summary>缺失样式列表（标准或大字体有一项缺即算）。</summary>
        public static List<FontStyleEntry> MissingOnly(IEnumerable<FontStyleEntry> styles)
        {
            List<FontStyleEntry> list = new List<FontStyleEntry>();
            if (styles == null) return list;
            foreach (FontStyleEntry e in styles) if (e != null && e.AnyMissing) list.Add(e);
            return list;
        }

        /// <summary>缺失汇总文字（每条一行：样式名 + 缺的文件）。</summary>
        public static List<string> MissingLines(IEnumerable<FontStyleEntry> styles)
        {
            List<string> lines = new List<string>();
            if (styles == null) return lines;
            foreach (FontStyleEntry e in styles)
            {
                if (e == null || !e.AnyMissing) continue;
                string s = "样式「" + e.StyleName + "」";
                if (e.StandardMissing) s += " 缺标准字体 " + e.StandardFont;
                if (e.BigFontMissing) s += (e.StandardMissing ? "；" : "") + "缺大字体 " + e.BigFont;
                if (e.IsXref) s += "（外部参照样式，只读不可替换）";
                lines.Add(s);
            }
            return lines;
        }

        /// <summary>按「标准字体/大字体是否缺失」筛出可替换的样式（外部参照跳过，单独返回）。</summary>
        public static List<FontStyleEntry> ReplacableStyles(IEnumerable<FontStyleEntry> styles, bool standard,
            out List<string> skippedXref)
        {
            List<FontStyleEntry> list = new List<FontStyleEntry>();
            skippedXref = new List<string>();
            if (styles == null) return list;
            foreach (FontStyleEntry e in styles)
            {
                if (e == null) continue;
                bool miss = standard ? e.StandardMissing : e.BigFontMissing;
                if (!miss) continue;
                if (e.IsXref) { skippedXref.Add(e.StyleName ?? ""); continue; }
                list.Add(e);
            }
            return list;
        }

        /// <summary>
        /// 从检查结果规划要导出的字体文件：只导「找到的」标准+大字体，按文件名去重，
        /// 记录每个文件被哪些样式使用。缺失的样式不导出（清单里单列）。
        /// </summary>
        public static List<FontExportFile> BuildExportFiles(IEnumerable<FontStyleEntry> styles)
        {
            List<FontExportFile> files = new List<FontExportFile>();
            Dictionary<string, FontExportFile> map = new Dictionary<string, FontExportFile>(StringComparer.OrdinalIgnoreCase);
            if (styles == null) return files;
            foreach (FontStyleEntry e in styles)
            {
                if (e == null) continue;
                if (e.HasStandard && !e.StandardMissing && !string.IsNullOrEmpty(e.StandardFoundPath))
                    AddUsed(files, map, e.StandardFoundPath, e.StyleName);
                if (e.HasBigFont && !e.BigFontMissing && !string.IsNullOrEmpty(e.BigFontFoundPath))
                    AddUsed(files, map, e.BigFontFoundPath, e.StyleName);
            }
            return files;
        }

        private static void AddUsed(List<FontExportFile> files, Dictionary<string, FontExportFile> map,
            string sourcePath, string styleName)
        {
            string name = FontFileIndex.FileNameOnly(sourcePath);
            if (name.Length == 0) return;
            FontExportFile f;
            if (!map.TryGetValue(name, out f))
            {
                f = new FontExportFile { FileName = name, SourcePath = sourcePath };
                map[name] = f;
                files.Add(f);
            }
            string sn = (styleName ?? "").Trim();
            if (sn.Length > 0 && !f.UsedByStyles.Contains(sn)) f.UsedByStyles.Add(sn);
        }

        /// <summary>目标文件夹里已存在同名文件的清单（用于导出前提示覆盖/跳过）。</summary>
        public static List<string> FindConflicts(IEnumerable<FontExportFile> files, string targetFolder)
        {
            List<string> list = new List<string>();
            if (files == null || string.IsNullOrWhiteSpace(targetFolder)) return list;
            foreach (FontExportFile f in files)
            {
                if (f == null) continue;
                try
                {
                    if (File.Exists(Path.Combine(targetFolder, f.FileName))) list.Add(f.FileName);
                }
                catch { }
            }
            return list;
        }

        /// <summary>
        /// 复制字体到目标文件夹，写清单 txt。
        /// overwrite=false 时已存在的同名文件一律跳过并标在清单里，绝不静默覆盖；
        /// 单文件复制失败记录到 errors 后继续，不中断其余文件。
        /// </summary>
        public static bool ExportFonts(IList<FontStyleEntry> styles, string targetFolder, bool overwrite,
            string drawingName, out string manifestPath, out int copied, out int skippedExisting, out List<string> errors)
        {
            errors = new List<string>();
            copied = 0;
            skippedExisting = 0;
            manifestPath = "";
            if (string.IsNullOrWhiteSpace(targetFolder))
            {
                errors.Add("没有指定导出文件夹。");
                return false;
            }
            try
            {
                if (!Directory.Exists(targetFolder)) Directory.CreateDirectory(targetFolder);
            }
            catch (Exception ex)
            {
                errors.Add("创建导出文件夹失败：" + ex.Message);
                return false;
            }
            List<FontStyleEntry> list = new List<FontStyleEntry>();
            if (styles != null) foreach (FontStyleEntry e in styles) if (e != null) list.Add(e);
            List<FontExportFile> files = BuildExportFiles(list);
            foreach (FontExportFile f in files)
            {
                string dst = Path.Combine(targetFolder, f.FileName);
                try
                {
                    if (File.Exists(dst))
                    {
                        if (!overwrite)
                        {
                            f.SkippedExisting = true;
                            skippedExisting++;
                            continue;
                        }
                    }
                    File.Copy(f.SourcePath, dst, true);
                    copied++;
                }
                catch (Exception ex)
                {
                    errors.Add("复制失败：" + f.FileName + "（" + (ex.Message ?? "") + "）");
                }
            }
            try
            {
                manifestPath = Path.Combine(targetFolder, "字体导出清单.txt");
                File.WriteAllText(manifestPath, BuildManifest(drawingName, targetFolder, list, files, errors), new UTF8Encoding(true));
            }
            catch (Exception ex)
            {
                errors.Add("写清单失败：" + ex.Message);
                manifestPath = "";
            }
            return errors.Count == 0;
        }

        /// <summary>生成字体导出清单 txt 内容（UTF-8 带 BOM，记事本可直接打开）。</summary>
        public static string BuildManifest(string drawingName, string targetFolder,
            IList<FontStyleEntry> styles, IList<FontExportFile> files, IList<string> errors)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("K-BatchPlot 字体导出清单");
            sb.AppendLine("图纸：" + (string.IsNullOrWhiteSpace(drawingName) ? "(未保存)" : drawingName));
            sb.AppendLine("导出时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.AppendLine("导出文件夹：" + (targetFolder ?? ""));
            sb.AppendLine();
            sb.AppendLine("用途：把本文件夹随 DWG 一起发给对方 / 存档；对方把字体文件放进 AutoCAD 的 Fonts 目录");
            sb.AppendLine("（或把本文件夹加入支持文件搜索路径），打开图纸时就不会再提示字体缺失。");
            sb.AppendLine();
            sb.AppendLine("一、已导出字体文件（" + (files == null ? 0 : files.Count) + " 个，按文件名去重）");
            int n = 0;
            if (files != null)
            {
                foreach (FontExportFile f in files)
                {
                    n++;
                    sb.AppendLine("  " + n.ToString() + ". " + f.FileName + "  ← 来源：" + f.SourcePath
                        + (f.SkippedExisting ? "  [目标已有同名文件，按选择跳过未覆盖]" : ""));
                    if (f.UsedByStyles != null && f.UsedByStyles.Count > 0)
                        sb.AppendLine("     使用样式：" + string.Join("、", f.UsedByStyles.ToArray()));
                }
            }
            if (n == 0) sb.AppendLine("  （没有找到可导出的字体文件）");
            sb.AppendLine();
            List<FontStyleEntry> miss = MissingOnly(styles);
            sb.AppendLine("二、缺失字体（未导出，共 " + miss.Count + " 个样式；需向出图方索取或在 CAD 里替换）");
            if (miss.Count == 0) sb.AppendLine("  （无）");
            else
            {
                foreach (FontStyleEntry e in miss)
                {
                    if (e.StandardMissing)
                        sb.AppendLine("  · 样式「" + e.StyleName + "」缺标准字体：" + e.StandardFont
                            + (e.IsXref ? "（外部参照样式）" : ""));
                    if (e.BigFontMissing)
                        sb.AppendLine("  · 样式「" + e.StyleName + "」缺大字体：" + e.BigFont
                            + (e.IsXref ? "（外部参照样式）" : ""));
                }
            }
            sb.AppendLine();
            if (errors != null && errors.Count > 0)
            {
                sb.AppendLine("三、导出过程中的问题（" + errors.Count + " 条）");
                foreach (string err in errors) sb.AppendLine("  · " + err);
                sb.AppendLine();
            }
            sb.AppendLine("四、样式明细（样式名 → 字体文件 → 来源路径 → 是否缺失）");
            sb.AppendLine("  样式名 | 标准字体 | 标准字体来源路径 | 大字体 | 大字体来源路径 | 是否缺失 | 备注");
            if (styles != null)
            {
                foreach (FontStyleEntry e in styles)
                {
                    if (e == null) continue;
                    string std = string.IsNullOrEmpty(e.StandardFont) ? "---" : e.StandardFont;
                    string big = string.IsNullOrEmpty(e.BigFont) ? "---" : e.BigFont;
                    string stdSrc = string.IsNullOrEmpty(e.StandardFoundPath)
                        ? (e.StandardMissing ? "（缺失）" : "") : e.StandardFoundPath;
                    string bigSrc = string.IsNullOrEmpty(e.BigFontFoundPath)
                        ? (e.BigFontMissing ? "（缺失）" : "") : e.BigFontFoundPath;
                    string missText = !e.AnyMissing ? "否"
                        : (e.StandardMissing ? "标准字体缺失" : "") + (e.StandardMissing && e.BigFontMissing ? "、" : "")
                          + (e.BigFontMissing ? "大字体缺失" : "");
                    string note = e.IsXref ? "外部参照样式（只读）" : "";
                    if (!string.IsNullOrEmpty(e.Note)) note += (note.Length > 0 ? "；" : "") + e.Note;
                    sb.AppendLine("  " + e.StyleName + " | " + std + " | " + stdSrc + " | " + big + " | " + bigSrc + " | " + missText + " | " + note);
                }
            }
            return sb.ToString();
        }

        /// <summary>替换字体时的文件名规范化：只保留文件名（样式里存文件名而不是绝对路径）。</summary>
        public static string NormalizeReplacementFont(string pathOrName, string fallback)
        {
            string name = FontFileIndex.FileNameOnly(pathOrName);
            if (name.Length == 0) name = fallback ?? "";
            return name;
        }

        /// <summary>替换前确认文案：列明将改的样式数、外部参照跳过数（不声称字形一致）。</summary>
        public static string BuildReplaceConfirm(bool standard, string newFont, int count, int xrefSkipped)
        {
            string kind = standard ? "标准字体" : "大字体";
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("将把 " + count.ToString() + " 个缺失的" + kind + "样式统一替换为：" + newFont);
            if (xrefSkipped > 0)
                sb.AppendLine("另有 " + xrefSkipped.ToString() + " 个外部参照样式不可修改，会跳过。");
            sb.AppendLine();
            sb.AppendLine("说明：只改样式定义，不改文字内容；替换只解决「能显示」，字形会与原图不同，");
            sb.AppendLine("并不保证与原来的字体效果一致。整个替换在一个事务里完成，可用 UNDO 一次撤销。");
            sb.AppendLine();
            sb.Append("确认替换吗？");
            return sb.ToString();
        }
    }
}
