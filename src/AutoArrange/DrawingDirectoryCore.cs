using System;
using System.Collections.Generic;
using System.Text;

namespace MPlot.AutoArrange
{
    /// <summary>
    /// 图纸目录同步 / 校验的纯逻辑内核（v3.6.7）。
    /// 不引用 AutoCAD 类型，selftest 可以直接编译断言；
    /// Excel / DWG Table 的读取和真正写库由 DrawingDirectorySync 负责。
    /// </summary>
    internal static class DrawingDirectoryCore
    {
        /// <summary>目录同步写入范围。</summary>
        public enum SyncMode { TitleOnly, DrawNoOnly, OnlyEmpty, Both }

        public sealed class Row
        {
            public string DrawNo;
            public string Title;
            public int SourceRow;
        }

        public sealed class FileOptions
        {
            /// <summary>0 基列号。</summary>
            public int DrawNoColumn = 0;
            public int TitleColumn = 1;
            public bool FirstRowIsHeader = true;
        }

        /// <summary>一张图框的最小信息（从 ArrangeRecord 投影出来）。</summary>
        public sealed class FrameInfo
        {
            public string Handle;
            public string DrawNo;
            public string Title;
            public string NumberTag;
            public string TitleTag;
            public double X;
            public double Y;
        }

        public sealed class PlanItem
        {
            public string Handle;
            public string DrawNo;
            public string CurrentTitle;
            public string NewTitle;
            public string CurrentDrawNo;
            public bool WriteTitle;
            public bool WriteDrawNo;
            public string Reason;
        }

        public sealed class AuditIssue
        {
            /// <summary>EmptyDrawNo / EmptyTitle / DuplicateNo / NoFrame / NoDirectory / TitleMismatch / MissingTag。</summary>
            public string Code;
            public string Handle;
            public string DrawNo;
            public string Message;
            /// <summary>点在图上定位用（模型空间坐标）。</summary>
            public double X;
            public double Y;
            public bool CanLocate { get { return !string.IsNullOrEmpty(Handle); } }
        }

        /// <summary>CSV 解析：支持引号包裹、双引号转义、CRLF、UTF-8 BOM；不依赖 VB 运行时。</summary>
        public static List<Row> ParseCsv(string content, FileOptions opt)
        {
            List<Row> rows = new List<Row>();
            if (string.IsNullOrEmpty(content) || opt == null) return rows;
            if (content.Length > 0 && content[0] == '\uFEFF') content = content.Substring(1);

            List<List<string>> grid = new List<List<string>>();
            List<string> cur = new List<string>();
            StringBuilder cell = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < content.Length; i++)
            {
                char ch = content[i];
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < content.Length && content[i + 1] == '"') { cell.Append('"'); i++; }
                        else quoted = false;
                    }
                    else cell.Append(ch);
                }
                else if (ch == '"') quoted = true;
                else if (ch == ',') { cur.Add(cell.ToString()); cell.Length = 0; }
                else if (ch == '\r') { }
                else if (ch == '\n')
                {
                    cur.Add(cell.ToString()); cell.Length = 0;
                    grid.Add(cur); cur = new List<string>();
                }
                else cell.Append(ch);
            }
            if (cell.Length > 0 || cur.Count > 0) { cur.Add(cell.ToString()); grid.Add(cur); }

            int start = opt.FirstRowIsHeader ? 1 : 0;
            for (int r = start; r < grid.Count; r++)
            {
                string no = Cell(grid[r], opt.DrawNoColumn);
                string title = Cell(grid[r], opt.TitleColumn);
                if (string.IsNullOrWhiteSpace(no) && string.IsNullOrWhiteSpace(title)) continue;
                rows.Add(new Row
                {
                    DrawNo = (no ?? "").Trim(),
                    Title = (title ?? "").Trim(),
                    SourceRow = r + 1
                });
            }
            return rows;
        }

        private static string Cell(List<string> cells, int index)
        {
            if (cells == null || index < 0 || index >= cells.Count) return "";
            return cells[index] ?? "";
        }

        /// <summary>按图号匹配图框，生成「预览后确认」的写入计划。只列出真正需要改的行。</summary>
        public static List<PlanItem> BuildPlan(IList<Row> directory, IList<FrameInfo> frames, SyncMode mode)
        {
            List<PlanItem> plan = new List<PlanItem>();
            if (directory == null || frames == null) return plan;

            Dictionary<string, Row> dirByNo = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
            foreach (Row d in directory)
            {
                if (d == null || string.IsNullOrWhiteSpace(d.DrawNo)) continue;
                if (!dirByNo.ContainsKey(d.DrawNo.Trim())) dirByNo[d.DrawNo.Trim()] = d;
            }

            foreach (FrameInfo f in frames)
            {
                if (f == null) continue;
                Row d;
                if (string.IsNullOrWhiteSpace(f.DrawNo) || !dirByNo.TryGetValue(f.DrawNo.Trim(), out d)) continue;

                PlanItem p = new PlanItem
                {
                    Handle = f.Handle,
                    // 写入用目录里 Trim 过的规范图号；图框当前值放 CurrentDrawNo 供比对。
                    DrawNo = d.DrawNo,
                    CurrentTitle = f.Title ?? "",
                    NewTitle = d.Title ?? "",
                    CurrentDrawNo = f.DrawNo ?? "",
                    Reason = "按图号匹配目录第 " + d.SourceRow + " 行"
                };
                if (mode == SyncMode.TitleOnly || mode == SyncMode.Both)
                    p.WriteTitle = !string.Equals(p.CurrentTitle, p.NewTitle, StringComparison.Ordinal);
                if (mode == SyncMode.DrawNoOnly || mode == SyncMode.Both)
                    p.WriteDrawNo = !string.Equals(p.CurrentDrawNo, d.DrawNo, StringComparison.Ordinal);
                if (mode == SyncMode.OnlyEmpty)
                {
                    p.WriteTitle = string.IsNullOrWhiteSpace(p.CurrentTitle) && !string.IsNullOrWhiteSpace(p.NewTitle);
                    p.WriteDrawNo = false;
                }
                if (p.WriteTitle || p.WriteDrawNo) plan.Add(p);
            }
            return plan;
        }

        /// <summary>七类异常一次扫完；每条带句柄与坐标，UI 点击即可缩放到对应图框。</summary>
        public static List<AuditIssue> Audit(IList<Row> directory, IList<FrameInfo> frames)
        {
            List<AuditIssue> issues = new List<AuditIssue>();
            Dictionary<string, int> frameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> frameTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> frameNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> dirNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (frames != null)
            {
                foreach (FrameInfo f in frames)
                {
                    if (f == null) continue;
                    string tagMissing = "";
                    if (string.IsNullOrWhiteSpace(f.NumberTag)) tagMissing = "图号TAG";
                    if (string.IsNullOrWhiteSpace(f.TitleTag)) tagMissing += (tagMissing.Length > 0 ? "、" : "") + "图名TAG";
                    if (tagMissing.Length > 0)
                        issues.Add(NewIssue("MissingTag", f, "缺少 " + tagMissing));

                    if (string.IsNullOrWhiteSpace(f.DrawNo))
                        issues.Add(NewIssue("EmptyDrawNo", f, "图框图号为空"));
                    else
                    {
                        string key = f.DrawNo.Trim();
                        frameNos.Add(key);
                        int c;
                        frameCounts.TryGetValue(key, out c);
                        frameCounts[key] = c + 1;
                        if (!frameTitles.ContainsKey(key)) frameTitles[key] = f.Title ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(f.Title))
                        issues.Add(NewIssue("EmptyTitle", f, "图框图名为空"));
                }
                foreach (KeyValuePair<string, int> kv in frameCounts)
                    if (kv.Value > 1)
                        issues.Add(new AuditIssue
                        {
                            Code = "DuplicateNo", DrawNo = kv.Key,
                            Message = "图号重复 " + kv.Value + " 次"
                        });
            }

            if (directory != null)
            {
                foreach (Row d in directory)
                {
                    if (d == null || string.IsNullOrWhiteSpace(d.DrawNo)) continue;
                    string key = d.DrawNo.Trim();
                    dirNos.Add(key);
                    if (!frameNos.Contains(key))
                    {
                        issues.Add(new AuditIssue
                        {
                            Code = "NoFrame", DrawNo = key,
                            Message = "目录有图号但图中没有对应图框（目录第 " + d.SourceRow + " 行）"
                        });
                        continue;
                    }
                    string fTitle;
                    if (frameTitles.TryGetValue(key, out fTitle)
                        && !string.IsNullOrWhiteSpace(fTitle) && !string.IsNullOrWhiteSpace(d.Title)
                        && !string.Equals(fTitle.Trim(), d.Title.Trim(), StringComparison.Ordinal))
                    {
                        foreach (FrameInfo f in frames)
                            if (f != null && string.Equals((f.DrawNo ?? "").Trim(), key, StringComparison.OrdinalIgnoreCase))
                            {
                                issues.Add(NewIssue("TitleMismatch", f,
                                    "图名不一致：图框「" + fTitle + "」/ 目录「" + d.Title + "」"));
                                break;
                            }
                    }
                }
            }

            // 没给目录时只查图框自身四类问题，不把「目录里没有」误报成异常。
            if (frames != null && directory != null)
                foreach (FrameInfo f in frames)
                    if (f != null && !string.IsNullOrWhiteSpace(f.DrawNo)
                        && !dirNos.Contains(f.DrawNo.Trim()))
                        issues.Add(NewIssue("NoDirectory", f, "图框有图号但目录里没有"));

            return issues;
        }

        private static AuditIssue NewIssue(string code, FrameInfo f, string message)
        {
            return new AuditIssue
            {
                Code = code,
                Handle = f.Handle,
                DrawNo = f.DrawNo,
                Message = message,
                X = f.X,
                Y = f.Y
            };
        }
    }
}
