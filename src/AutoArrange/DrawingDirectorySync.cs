using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Forms;
using System.Xml;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using FlowDirection = System.Windows.Forms.FlowDirection;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot.AutoArrange
{
    /// <summary>
    /// 图纸目录同步（v3.6.7 新增）：
    /// CSV / Excel(.xlsx) / 当前 DWG 的 AutoCAD Table 三种来源 → 按图号匹配图框 →
    /// 预览确认后单事务写入。Excel 走 .NET 4.0 自带的 System.IO.Packaging，
    /// 不引入 EPPlus / NPOI 等任何第三方或收费依赖。
    /// 所有读表与写库都绑定采集图 owner，绝不碰 MdiActiveDocument。
    /// </summary>
    internal static class DrawingDirectorySync
    {
        private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        internal static void Show(Form parent, Document owner, IList<ArrangeRecord> records)
        {
            if (owner == null || owner.Database == null)
            {
                MessageBox.Show(parent, "采集图已关闭，请重新扫描。", "图纸目录同步", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            using (DirectorySyncForm form = new DirectorySyncForm(owner, records))
                form.ShowDialog(parent);
        }

        /// <summary>独立图纸校验入口：不导入目录也能查图号空、图名空、重复号、TAG 缺失。</summary>
        internal static void ShowAudit(Form parent, Document owner, IList<ArrangeRecord> records)
        {
            if (owner == null || owner.Database == null)
            {
                MessageBox.Show(parent, "采集图已关闭，请重新扫描。", "图纸校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            using (AuditForm form = new AuditForm(owner, records)) form.ShowDialog(parent);
        }

        internal static List<DrawingDirectoryCore.FrameInfo> Project(IList<ArrangeRecord> records)
        {
            List<DrawingDirectoryCore.FrameInfo> list = new List<DrawingDirectoryCore.FrameInfo>();
            if (records == null) return list;
            foreach (ArrangeRecord r in records)
            {
                if (r == null || r.Sheet == null) continue;
                Extents2d f = r.Sheet.WindowWcs;
                list.Add(new DrawingDirectoryCore.FrameInfo
                {
                    Handle = r.Handle,
                    DrawNo = r.DrawNo ?? "",
                    Title = r.Title ?? "",
                    NumberTag = r.NumberTag ?? "",
                    TitleTag = r.TitleTag ?? "",
                    X = (f.MinPoint.X + f.MaxPoint.X) * 0.5,
                    Y = (f.MinPoint.Y + f.MaxPoint.Y) * 0.5
                });
            }
            return list;
        }

        // ---------------- 来源读取 ----------------

        internal static List<DrawingDirectoryCore.Row> ReadCsv(string path, DrawingDirectoryCore.FileOptions opt, out string message)
        {
            message = "";
            try
            {
                // 优先 UTF-8；GBK 文件失败后回退系统 ANSI（老 Excel 另存的 CSV 常见）。
                string text;
                try { text = File.ReadAllText(path, new UTF8Encoding(false, true)); }
                catch { text = File.ReadAllText(path, Encoding.Default); }
                return DrawingDirectoryCore.ParseCsv(text, opt);
            }
            catch (System.Exception ex) { message = "读 CSV 失败：" + ex.Message; return new List<DrawingDirectoryCore.Row>(); }
        }

        /// <summary>读 .xlsx：OOXML = zip + XML，全部用 .NET 4.0 自带组件，零收费依赖。</summary>
        internal static List<DrawingDirectoryCore.Row> ReadXlsx(string path, DrawingDirectoryCore.FileOptions opt, out string message)
        {
            message = "";
            List<DrawingDirectoryCore.Row> rows = new List<DrawingDirectoryCore.Row>();
            try
            {
                // xlsx 就是 zip+XML。自己读 central directory + DeflateStream，
                // 不依赖 WindowsBase / EPPlus，Win7 精简版 .NET 4.0 也能跑。
                Dictionary<int, string> shared = new Dictionary<int, string>();
                byte[] sharedBytes = ReadZipEntry(path, "xl/sharedStrings.xml");
                if (sharedBytes != null)
                {
                    XmlDocument ssDoc = new XmlDocument();
                    ssDoc.Load(new MemoryStream(sharedBytes));
                    XmlNamespaceManager ns = new XmlNamespaceManager(ssDoc.NameTable);
                    ns.AddNamespace("m", MainNs);
                    XmlNodeList siNodes = ssDoc.SelectNodes("//m:si", ns);
                    int i = 0;
                    foreach (XmlNode si in siNodes)
                    {
                        StringBuilder sb = new StringBuilder();
                        foreach (XmlNode t in si.SelectNodes(".//m:t", ns)) sb.Append(t.InnerText);
                        shared[i++] = sb.ToString();
                    }
                }

                string sheetPath = "xl/worksheets/sheet1.xml";
                byte[] sheetBytes = ReadZipEntry(path, sheetPath);
                if (sheetBytes == null)
                {
                    byte[] wbBytes = ReadZipEntry(path, "xl/workbook.xml");
                    if (wbBytes != null)
                    {
                        XmlDocument wbd = new XmlDocument();
                        wbd.Load(new MemoryStream(wbBytes));
                        XmlNamespaceManager wns = new XmlNamespaceManager(wbd.NameTable);
                        wns.AddNamespace("m", MainNs);
                        wns.AddNamespace("r", "http://schemas.openxmlformats.org/officeDocument/2006/relationships");
                        XmlNode first = wbd.SelectSingleNode("//m:sheets/m:sheet[1]", wns);
                        string rid = first == null ? "" : Attr(first, "r:id");
                        byte[] relBytes = ReadZipEntry(path, "xl/_rels/workbook.xml.rels");
                        if (relBytes != null && !string.IsNullOrEmpty(rid))
                        {
                            XmlDocument rd = new XmlDocument();
                            rd.Load(new MemoryStream(relBytes));
                            foreach (XmlNode rel in rd.SelectNodes("//*[local-name()='Relationship']"))
                            {
                                if (!string.Equals(Attr(rel, "Id"), rid, StringComparison.Ordinal)) continue;
                                string target = Attr(rel, "Target");
                                if (!string.IsNullOrEmpty(target))
                                {
                                    sheetPath = target.StartsWith("/") ? target.TrimStart('/')
                                        : "xl/" + target.Replace("\\", "/").Replace("../", "");
                                }
                                break;
                            }
                        }
                    }
                    sheetBytes = ReadZipEntry(path, sheetPath);
                }
                if (sheetBytes == null) { message = "xlsx 里找不到工作表；请确认文件未加密。"; return rows; }

                XmlDocument doc = new XmlDocument();
                doc.Load(new MemoryStream(sheetBytes));
                    XmlNamespaceManager nsm = new XmlNamespaceManager(doc.NameTable);
                    nsm.AddNamespace("m", MainNs);
                    XmlNodeList rowNodes = doc.SelectNodes("//m:sheetData/m:row", nsm);
                    int rowIdx = 0;
                    foreach (XmlNode rn in rowNodes)
                    {
                        rowIdx++;
                        if (opt.FirstRowIsHeader && rowIdx == 1) continue;
                        Dictionary<int, string> cells = new Dictionary<int, string>();
                        foreach (XmlNode cn in rn.SelectNodes("m:c", nsm))
                        {
                            int col = ColumnIndex(Attr(cn, "r"));
                            string type = Attr(cn, "t");
                            string val = "";
                            if (type == "s")
                            {
                                int ix;
                                if (int.TryParse(NodeText(cn, "m:v", nsm), out ix) && shared.ContainsKey(ix)) val = shared[ix];
                            }
                            else if (type == "inlineStr")
                            {
                                foreach (XmlNode tn in cn.SelectNodes(".//m:t", nsm)) val += tn.InnerText;
                            }
                            else val = NodeText(cn, "m:v", nsm);
                            cells[col] = val;
                        }
                        string no = Cell(cells, opt.DrawNoColumn), title = Cell(cells, opt.TitleColumn);
                        if (string.IsNullOrWhiteSpace(no) && string.IsNullOrWhiteSpace(title)) continue;
                        rows.Add(new DrawingDirectoryCore.Row
                        {
                            DrawNo = (no ?? "").Trim(), Title = (title ?? "").Trim(),                             SourceRow = rowIdx
                        });
                    }
            }
            catch (System.Exception ex)
            {
                message = "读 Excel 失败：" + ex.Message + "（.xls 请先另存为 .xlsx 或 CSV）";
            }
            return rows;
        }

        /// <summary>
        /// 从 xlsx（zip）取一个 entry：手写 central directory 解析 + DeflateStream。
        /// 只用 .NET 4.0 自带类型，Win7 精简版 / 天正 2014 不需要 WindowsBase 或任何第三方库。
        /// </summary>
        private static byte[] ReadZipEntry(string zipPath, string entryName)
        {
            byte[] all = File.ReadAllBytes(zipPath);
            if (all.Length < 22) return null;
            int eocd = -1;
            int min = Math.Max(0, all.Length - 65558);
            for (int i = all.Length - 22; i >= min; i--)
                if (U32(all, i) == 0x06054b50) { eocd = i; break; }
            if (eocd < 0) return null;
            int count = U16(all, eocd + 10);
            int cdOffset = (int)U32(all, eocd + 16);
            int pos = cdOffset;
            for (int n = 0; n < count; n++)
            {
                if (pos + 46 > all.Length || U32(all, pos) != 0x02014b50) return null;
                int method = U16(all, pos + 10);
                int compSize = (int)U32(all, pos + 20);
                int nameLen = U16(all, pos + 28);
                int extraLen = U16(all, pos + 30);
                int commentLen = U16(all, pos + 32);
                int localOffset = (int)U32(all, pos + 42);
                string name = Encoding.UTF8.GetString(all, pos + 46, nameLen);
                if (string.Equals(name.Replace('\\', '/'), entryName, StringComparison.OrdinalIgnoreCase))
                {
                    if (localOffset + 30 > all.Length || U32(all, localOffset) != 0x04034b50) return null;
                    int lnLen = U16(all, localOffset + 26);
                    int lxLen = U16(all, localOffset + 28);
                    int dataStart = localOffset + 30 + lnLen + lxLen;
                    if (dataStart + compSize > all.Length) return null;
                    if (method == 0)
                    {
                        byte[] stored = new byte[compSize];
                        Buffer.BlockCopy(all, dataStart, stored, 0, compSize);
                        return stored;
                    }
                    if (method == 8)
                    {
                        using (MemoryStream src = new MemoryStream(all, dataStart, compSize, false))
                        using (DeflateStream def = new DeflateStream(src, CompressionMode.Decompress))
                        using (MemoryStream dst = new MemoryStream())
                        {
                            def.CopyTo(dst);
                            return dst.ToArray();
                        }
                    }
                    return null;
                }
                pos += 46 + nameLen + extraLen + commentLen;
            }
            return null;
        }

        private static int U16(byte[] b, int p)
        {
            return b[p] | (b[p + 1] << 8);
        }

        private static uint U32(byte[] b, int p)
        {
            return (uint)(b[p] | (b[p + 1] << 8) | (b[p + 2] << 16) | (b[p + 3] << 24));
        }

        private static string Attr(XmlNode node, string name)
        {
            if (node == null || node.Attributes == null) return "";
            XmlAttribute a = node.Attributes[name];
            return a == null ? "" : a.Value;
        }

        private static string NodeText(XmlNode node, string xpath, XmlNamespaceManager ns)
        {
            XmlNode n = node == null ? null : node.SelectSingleNode(xpath, ns);
            return n == null ? "" : n.InnerText;
        }

        private static string Cell(Dictionary<int, string> cells, int index)
        {
            string v;
            return cells != null && cells.TryGetValue(index, out v) ? v : "";
        }

        private static int ColumnIndex(string refText)
        {
            int idx = 0;
            foreach (char ch in refText ?? "")
            {
                char c = char.ToUpperInvariant(ch);
                if (c < 'A' || c > 'Z') break;
                idx = idx * 26 + (c - 'A' + 1);
            }
            return idx - 1;
        }

        /// <summary>让用户在采集图里点一张 AutoCAD Table 读目录；读的是采集图的库。</summary>
        internal static List<DrawingDirectoryCore.Row> ReadDwgTable(Document owner,
            DrawingDirectoryCore.FileOptions opt, out string message)
        {
            message = "";
            List<DrawingDirectoryCore.Row> rows = new List<DrawingDirectoryCore.Row>();
            try
            {
                PromptEntityOptions peo = new PromptEntityOptions("\n请点选要读取的 AutoCAD 目录表格: ");
                peo.SetRejectMessage("\n只能选 TABLE 表格。");
                peo.AddAllowedClass(typeof(Table), true);
                PromptEntityResult per = owner.Editor.GetEntity(peo);
                if (per.Status != PromptStatus.OK) { message = "已取消"; return rows; }
                using (Transaction tr = owner.Database.TransactionManager.StartTransaction())
                {
                    Table tb = tr.GetObject(per.ObjectId, OpenMode.ForRead) as Table;
                    if (tb == null) { message = "选中的不是表格"; return rows; }
                    int start = opt.FirstRowIsHeader ? 1 : 0;
                    for (int r = start; r < tb.Rows.Count; r++)
                    {
                        string no = TableCell(tb, r, opt.DrawNoColumn);
                        string title = TableCell(tb, r, opt.TitleColumn);
                        if (string.IsNullOrWhiteSpace(no) && string.IsNullOrWhiteSpace(title)) continue;
                        rows.Add(new DrawingDirectoryCore.Row
                        {
                            DrawNo = (no ?? "").Trim(), Title = (title ?? "").Trim(), SourceRow = r + 1
                        });
                    }
                    tr.Commit();
                }
                if (rows.Count == 0) message = "表格里没有读到数据行，请检查图号列/图名列设置。";
            }
            catch (System.Exception ex) { message = "读取 DWG 表格失败：" + ex.Message; }
            return rows;
        }

        private static string TableCell(Table tb, int row, int col)
        {
            try
            {
                if (row < 0 || row >= tb.Rows.Count || col < 0 || col >= tb.Columns.Count) return "";
                return tb.Cells[row, col].TextString ?? "";
            }
            catch { return ""; }
        }

        // ---------------- 写入 ----------------

        /// <summary>按预览计划单事务写入采集图，只改用户勾选的属性。</summary>
        internal static bool Apply(Document owner, IList<ArrangeRecord> records,
                                   IList<DrawingDirectoryCore.PlanItem> plan, out string message)
        {
            message = "";
            if (plan == null || plan.Count == 0) { message = "没有需要写入的变更。"; return false; }
            Dictionary<string, ArrangeRecord> byHandle = new Dictionary<string, ArrangeRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (ArrangeRecord r in records)
                if (r != null && !string.IsNullOrEmpty(r.Handle) && !byHandle.ContainsKey(r.Handle)) byHandle[r.Handle] = r;

            int written = 0;
            try
            {
                using (owner.LockDocument())
                using (Transaction tr = owner.Database.TransactionManager.StartTransaction())
                {
                    foreach (DrawingDirectoryCore.PlanItem p in plan)
                    {
                        ArrangeRecord r;
                        if (p == null || string.IsNullOrEmpty(p.Handle) || !byHandle.TryGetValue(p.Handle, out r)
                            || r.Sheet == null) continue;
                        BlockReference br = tr.GetObject(r.Sheet.BlockId, OpenMode.ForWrite) as BlockReference;
                        if (br == null || br.IsErased) continue;

                        if (p.WriteTitle && !string.IsNullOrWhiteSpace(r.TitleTag))
                        {
                            AttributeReference a = FindAttr(br, tr, r.TitleTag);
                            if (a == null) throw new InvalidOperationException("图框 " + r.Handle + " 缺图名 TAG：" + r.TitleTag);
                            a.TextString = p.NewTitle;
                            r.Title = p.NewTitle; r.OriginalTitle = p.NewTitle;
                            written++;
                        }
                        if (p.WriteDrawNo && !string.IsNullOrWhiteSpace(r.NumberTag))
                        {
                            AttributeReference a = FindAttr(br, tr, r.NumberTag);
                            if (a == null) throw new InvalidOperationException("图框 " + r.Handle + " 缺图号 TAG：" + r.NumberTag);
                            a.TextString = p.DrawNo;
                            r.DrawNo = p.DrawNo; r.OriginalDrawNo = p.DrawNo;
                            written++;
                        }
                    }
                    tr.Commit();
                }
            }
            catch (System.Exception ex) { message = "写入失败，整批未提交：" + ex.Message; return false; }
            message = "目录同步完成：" + written + " 个属性已写入采集图（一次 UNDO 可整批撤销）。";
            AutoArrangeLog.Info(message);
            return true;
        }

        private static AttributeReference FindAttr(BlockReference br, Transaction tr, string tag)
        {
            if (br == null || br.AttributeCollection == null || string.IsNullOrEmpty(tag)) return null;
            foreach (ObjectId id in br.AttributeCollection)
            {
                AttributeReference a = tr.GetObject(id, OpenMode.ForWrite) as AttributeReference;
                if (a != null && string.Equals(a.Tag, tag, StringComparison.OrdinalIgnoreCase)) return a;
            }
            return null;
        }

        // ---------------- 交互窗体 ----------------

        private sealed class DirectorySyncForm : Form
        {
            private readonly Document _owner;
            private readonly IList<ArrangeRecord> _records;
            private readonly ComboBox _source = new ComboBox();
            private readonly TextBox _path = new TextBox();
            private readonly NumericUpDown _noCol = new NumericUpDown();
            private readonly NumericUpDown _titleCol = new NumericUpDown();
            private readonly CheckBox _header = new CheckBox();
            private readonly ComboBox _mode = new ComboBox();
            private readonly DataGridView _plan = new DataGridView();
            private readonly DataGridView _audit = new DataGridView();
            private readonly Label _status = new Label();
            private List<DrawingDirectoryCore.PlanItem> _planData = new List<DrawingDirectoryCore.PlanItem>();
            private List<DrawingDirectoryCore.AuditIssue> _auditData = new List<DrawingDirectoryCore.AuditIssue>();

            internal DirectorySyncForm(Document owner, IList<ArrangeRecord> records)
            {
                _owner = owner;
                _records = records;
                Text = "图纸目录同步 · 采集图 " + owner.Name;
                Font = new System.Drawing.Font("Microsoft YaHei", 9F);
                StartPosition = FormStartPosition.CenterScreen;
                Size = new Size(980, 660);
                MinimumSize = new Size(820, 520);

                FlowLayoutPanel top = new FlowLayoutPanel
                {
                    Dock = DockStyle.Top, Height = 82, FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true, AutoScroll = true, Padding = new Padding(8, 6, 8, 0)
                };
                _source.DropDownStyle = ComboBoxStyle.DropDownList; _source.Width = 130;
                _source.Items.AddRange(new object[] { "CSV 文件", "Excel .xlsx", "当前 DWG 表格" });
                _source.SelectedIndex = 0;
                _path.Width = 280;
                _noCol.Minimum = 1; _noCol.Maximum = 60; _noCol.Value = 1; _noCol.Width = 48;
                _titleCol.Minimum = 1; _titleCol.Maximum = 60; _titleCol.Value = 2; _titleCol.Width = 48;
                _header.Text = "首行表头"; _header.Checked = true; _header.AutoSize = true;
                _mode.DropDownStyle = ComboBoxStyle.DropDownList; _mode.Width = 108;
                _mode.Items.AddRange(new object[] { "仅图名", "仅图号", "仅空白属性", "图名+图号" });
                _mode.SelectedIndex = 0;
                top.Controls.Add(new Label { Text = "来源", AutoSize = true, Padding = new Padding(2, 6, 0, 0) });
                top.Controls.Add(_source);
                top.Controls.Add(_path);
                Button browse = new Button { Text = "浏览…", AutoSize = true, Height = 26 };
                browse.Click += delegate
                {
                    OpenFileDialog ofd = new OpenFileDialog();
                    ofd.Filter = "CSV / Excel|*.csv;*.xlsx|CSV|*.csv|Excel|*.xlsx";
                    if (ofd.ShowDialog(this) == DialogResult.OK) _path.Text = ofd.FileName;
                };
                top.Controls.Add(browse);
                top.Controls.Add(new Label { Text = "图号列", AutoSize = true, Padding = new Padding(4, 6, 0, 0) });
                top.Controls.Add(_noCol);
                top.Controls.Add(new Label { Text = "图名列", AutoSize = true, Padding = new Padding(4, 6, 0, 0) });
                top.Controls.Add(_titleCol);
                top.Controls.Add(_header);
                top.Controls.Add(new Label { Text = "同步方式", AutoSize = true, Padding = new Padding(4, 6, 0, 0) });
                top.Controls.Add(_mode);
                top.Controls.Add(MakeBtn("读取并预览", ReadPreview));

                DataGridView planGrid = _plan;
                InitGrid(planGrid, "写入预览（确认后才落库）");
                planGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "图框句柄", Width = 110 });
                planGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "图号", Width = 120 });
                planGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "当前图名", Width = 170 });
                planGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "目录图名", Width = 170 });
                planGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "动作", Width = 120 });
                planGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "匹配依据", Width = 200 });
                _plan.Dock = DockStyle.Fill;

                Panel mid = new Panel { Dock = DockStyle.Fill };
                Panel upper = new Panel { Dock = DockStyle.Top, Height = 240 };
                upper.Controls.Add(_plan);
                InitGrid(_audit, "校验异常（点一行再按「定位到图框」）");
                _audit.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "类型", Width = 110 });
                _audit.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "图号", Width = 120 });
                _audit.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "说明", Width = 420 });
                _audit.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "句柄", Width = 110 });
                _audit.Dock = DockStyle.Fill;
                mid.Controls.Add(_audit); mid.Controls.Add(upper);

                FlowLayoutPanel bottom = new FlowLayoutPanel
                {
                    Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft,
                    Padding = new Padding(8, 8, 8, 8), WrapContents = false
                };
                bottom.Controls.Add(MakeBtn("关闭", delegate { Close(); }));
                bottom.Controls.Add(MakeBtn("确认写入", ConfirmWrite));
                bottom.Controls.Add(MakeBtn("定位到图框", LocateIssue));
                _status.Dock = DockStyle.Bottom; _status.Height = 26; _status.Padding = new Padding(8, 4, 0, 0);
                _status.Text = "先选来源并读取预览；确认无误后再写入。所有操作只针对采集图。";

                Controls.Add(mid); Controls.Add(_status); Controls.Add(bottom); Controls.Add(top);
            }

            private static Button MakeBtn(string text, EventHandler click)
            {
                Button b = new Button { Text = text, AutoSize = true, Height = 28, Margin = new Padding(4, 0, 0, 0) };
                b.Click += click;
                return b;
            }

            private static void InitGrid(DataGridView g, string caption)
            {
                g.AllowUserToAddRows = false; g.ReadOnly = true; g.RowHeadersVisible = false;
                g.AutoGenerateColumns = false; g.ColumnHeadersHeight = 28; g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
                g.Tag = caption;
            }

            private DrawingDirectoryCore.FileOptions FileOpt()
            {
                return new DrawingDirectoryCore.FileOptions
                {
                    DrawNoColumn = (int)_noCol.Value - 1,
                    TitleColumn = (int)_titleCol.Value - 1,
                    FirstRowIsHeader = _header.Checked
                };
            }

            private DrawingDirectoryCore.SyncMode Mode()
            {
                switch (_mode.SelectedIndex)
                {
                    case 1: return DrawingDirectoryCore.SyncMode.DrawNoOnly;
                    case 2: return DrawingDirectoryCore.SyncMode.OnlyEmpty;
                    case 3: return DrawingDirectoryCore.SyncMode.Both;
                    default: return DrawingDirectoryCore.SyncMode.TitleOnly;
                }
            }

            private void ReadPreview(object sender, EventArgs e)
            {
                string message;
                List<DrawingDirectoryCore.Row> directory;
                if (_source.SelectedIndex == 2)
                {
                    if (_owner.Editor == null) { _status.Text = "采集图没有编辑器，无法点选表格。"; return; }
                    using (Ui.StartInteraction(this))
                        directory = ReadDwgTable(_owner, FileOpt(), out message);
                }
                else
                {
                    string path = _path.Text.Trim();
                    if (!File.Exists(path)) { _status.Text = "请先选择存在的目录文件。"; return; }
                    directory = _source.SelectedIndex == 1
                        ? ReadXlsx(path, FileOpt(), out message) : ReadCsv(path, FileOpt(), out message);
                }
                if (!string.IsNullOrEmpty(message)) { _status.Text = message; return; }
                if (directory.Count == 0) { _status.Text = "目录里没有读到数据行。"; return; }

                List<DrawingDirectoryCore.FrameInfo> frames = Project(_records);
                _planData = DrawingDirectoryCore.BuildPlan(directory, frames, Mode());
                _auditData = DrawingDirectoryCore.Audit(directory, frames);
                _plan.Rows.Clear();
                foreach (DrawingDirectoryCore.PlanItem p in _planData)
                {
                    string action = (p.WriteTitle ? "写图名" : "") + (p.WriteDrawNo ? (p.WriteTitle ? "+" : "") + "写图号" : "");
                    _plan.Rows.Add(p.Handle, p.DrawNo, p.CurrentTitle, p.NewTitle, action, p.Reason);
                }
                _audit.Rows.Clear();
                foreach (DrawingDirectoryCore.AuditIssue a in _auditData)
                    _audit.Rows.Add(a.Code, a.DrawNo, a.Message, a.Handle);
                _status.Text = "目录 " + directory.Count + " 行；待写 " + _planData.Count
                    + " 项；异常 " + _auditData.Count + " 条。确认后再点【确认写入】。";
            }

            private void ConfirmWrite(object sender, EventArgs e)
            {
                if (_planData.Count == 0) { _status.Text = "没有待写入的变更，请先读取预览。"; return; }
                DialogResult ask = MessageBox.Show(this,
                    "将按预览写入 " + _planData.Count + " 个属性到采集图，确定继续？",
                    "图纸目录同步 · 二次确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (ask != DialogResult.Yes) return;
                string message;
                using (Ui.StartInteraction(this))
                {
                    if (!DrawingDirectorySync.Apply(_owner, _records, _planData, out message))
                    { _status.Text = message; return; }
                }
                _status.Text = message;
                _planData.Clear();
                _plan.Rows.Clear();
            }

            private void LocateIssue(object sender, EventArgs e)
            {
                if (_audit.SelectedRows.Count == 0) { _status.Text = "请先选中一条异常。"; return; }
                DrawingDirectoryCore.AuditIssue issue = _auditData.Count > _audit.SelectedRows[0].Index
                    ? _auditData[_audit.SelectedRows[0].Index] : null;
                if (issue == null || string.IsNullOrEmpty(issue.Handle))
                { _status.Text = "这条异常没有对应图框句柄，无法定位。"; return; }
                foreach (ArrangeRecord r in _records)
                {
                    if (r == null || r.Sheet == null || !string.Equals(r.Handle, issue.Handle, StringComparison.OrdinalIgnoreCase)) continue;
                    Extents2d f = r.Sheet.WindowWcs;
                    double mx = Math.Max((f.MaxPoint.X - f.MinPoint.X) * 0.08, 1);
                    double my = Math.Max((f.MaxPoint.Y - f.MinPoint.Y) * 0.08, 1);
                    using (Ui.StartInteraction(this))
                        AcadUtil.ZoomToRect(_owner.Editor, new Extents2d(
                            new Point2d(f.MinPoint.X - mx, f.MinPoint.Y - my),
                            new Point2d(f.MaxPoint.X + mx, f.MaxPoint.Y + my)));
                    _status.Text = "已缩放到图框 " + r.Handle + "。";
                    return;
                }
                _status.Text = "找不到该图框，可能已被删除，请重新扫描。";
            }
        }

        /// <summary>图纸校验独立窗口：不依赖目录的部分先跑，异常行可点击定位到图框。</summary>
        private sealed class AuditForm : Form
        {
            private readonly Document _owner;
            private readonly IList<ArrangeRecord> _records;
            private readonly DataGridView _grid = new DataGridView();
            private readonly List<DrawingDirectoryCore.AuditIssue> _issues;
            private readonly Label _status = new Label();

            internal AuditForm(Document owner, IList<ArrangeRecord> records)
            {
                _owner = owner;
                _records = records;
                Text = "图纸校验 · 采集图 " + owner.Name;
                Font = new System.Drawing.Font("Microsoft YaHei", 9F);
                StartPosition = FormStartPosition.CenterScreen;
                Size = new Size(880, 520);
                MinimumSize = new Size(700, 400);

                _issues = DrawingDirectoryCore.Audit(null, Project(records));
                _grid.AllowUserToAddRows = false; _grid.ReadOnly = true; _grid.RowHeadersVisible = false;
                _grid.AutoGenerateColumns = false; _grid.ColumnHeadersHeight = 28;
                _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
                _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "异常类型", Width = 120 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "图号", Width = 130 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "说明", Width = 420 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "图框句柄", Width = 120 });
                foreach (DrawingDirectoryCore.AuditIssue a in _issues)
                    _grid.Rows.Add(a.Code, a.DrawNo, a.Message, a.Handle);
                _grid.Dock = DockStyle.Fill;

                FlowLayoutPanel bottom = new FlowLayoutPanel
                {
                    Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft,
                    Padding = new Padding(8, 8, 8, 8), WrapContents = false
                };
                Button close = new Button { Text = "关闭", AutoSize = true, Height = 28 };
                close.Click += delegate { Close(); };
                Button locate = new Button { Text = "定位到图框", AutoSize = true, Height = 28 };
                locate.Click += Locate;
                bottom.Controls.Add(close); bottom.Controls.Add(locate);
                _status.Dock = DockStyle.Bottom; _status.Height = 26; _status.Padding = new Padding(8, 4, 0, 0);
                _status.Text = "共 " + _issues.Count + " 条异常；选中一行再点【定位到图框】。";
                Controls.Add(_grid); Controls.Add(_status); Controls.Add(bottom);
            }

            private void Locate(object sender, EventArgs e)
            {
                if (_grid.SelectedRows.Count == 0) { _status.Text = "请先选中一条异常。"; return; }
                DrawingDirectoryCore.AuditIssue issue = _issues.Count > _grid.SelectedRows[0].Index
                    ? _issues[_grid.SelectedRows[0].Index] : null;
                if (issue == null || string.IsNullOrEmpty(issue.Handle))
                { _status.Text = "这条异常没有对应图框，无法定位。"; return; }
                foreach (ArrangeRecord r in _records)
                {
                    if (r == null || r.Sheet == null || !string.Equals(r.Handle, issue.Handle, StringComparison.OrdinalIgnoreCase)) continue;
                    Extents2d f = r.Sheet.WindowWcs;
                    double mx = Math.Max((f.MaxPoint.X - f.MinPoint.X) * 0.08, 1);
                    double my = Math.Max((f.MaxPoint.Y - f.MinPoint.Y) * 0.08, 1);
                    using (Ui.StartInteraction(this))
                        AcadUtil.ZoomToRect(_owner.Editor, new Extents2d(
                            new Point2d(f.MinPoint.X - mx, f.MinPoint.Y - my),
                            new Point2d(f.MaxPoint.X + mx, f.MaxPoint.Y + my)));
                    _status.Text = "已缩放到图框 " + r.Handle + "。";
                    return;
                }
                _status.Text = "找不到该图框，可能已被删除，请重新扫描。";
            }
        }
    }
}
