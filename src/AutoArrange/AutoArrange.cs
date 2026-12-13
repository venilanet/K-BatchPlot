using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;
using Exception = System.Exception;
using FlowDirection = System.Windows.Forms.FlowDirection;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot.AutoArrange
{
    /// <summary>自动编排模块独立日志；不调用原打印模块 Logger。</summary>
    internal static class AutoArrangeLog
    {
        private static readonly object Gate = new object();
        private static string LogPath
        {
            get { return Path.Combine(FrameLibrary.EnsureDir(), "AutoArrange", "auto-arrange.log"); }
        }

        public static void Write(string level, string message, Exception error)
        {
            try
            {
                string path = LogPath;
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                lock (Gate)
                {
                    FileInfo fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > 1024 * 1024)
                    {
                        string old = path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                        + " [AutoArrange/" + level + "] " + (message ?? "")
                        + (error == null ? "" : " | " + error.ToString()) + Environment.NewLine;
                    File.AppendAllText(path, line, new UTF8Encoding(false));
                }
            }
            catch { }
        }

        public static void Error(string message, Exception error) { Write("ERROR", message, error); }
        public static void Info(string message) { Write("INFO", message, null); }
    }

    internal sealed class ArrangeRecord
    {
        public SheetItem Sheet;
        public string Handle;
        public string Layer;
        public string DynamicName;
        public bool Dynamic;
        public bool Frozen;
        public bool LayerLocked;
        public string NumberTag;
        public string TitleTag;
        public string DrawNo;
        public string Title;
        public string OriginalDrawNo;
        public string OriginalTitle;
        public bool NumberLocked;
        public bool IncludeNumber = true;
        public bool IncludeWrite = true;
    }

    /// <summary>
    /// K-BatchPlot 自动编排 v1：只依赖主工程已有 CAD API 和 FrameScanner，独立窗体、日志、快照。
    /// 本版扫描已录入图框库及其自动识别结果；写入只改用户映射的块属性，不改其它实体。
    /// </summary>
    internal sealed class AutoArrangeForm : Form
    {
        private readonly Document _owner;
        private readonly DataGridView _grid = new DataGridView();
        private readonly ComboBox _scope = new ComboBox();
        private readonly ComboBox _layout = new ComboBox();
        private readonly ComboBox _numberStyle = new ComboBox();
        private readonly TextBox _search = new TextBox();
        private readonly TextBox _prefix = new TextBox();
        private readonly TextBox _fillChar = new TextBox();
        private readonly NumericUpDown _start = new NumericUpDown();
        private readonly NumericUpDown _digits = new NumericUpDown();
        private readonly CheckBox _includeFrozen = new CheckBox();
        private readonly CheckBox _freeze = new CheckBox();
        private readonly Label _status = new Label();
        private readonly List<ArrangeRecord> _records = new List<ArrangeRecord>();
        private bool _internalUpdate;

        public AutoArrangeForm(Document owner)
        {
            _owner = owner;
            Text = "K-BatchPlot · 自动编排";
            // AutoCAD.DatabaseServices 也有 Font，必须写全名，否则 CS0104（外部补丁无编译器时漏掉）。
            Font = new System.Drawing.Font("Microsoft YaHei", 9F);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(1000, 560);
            Size = new Size(1320, 760);
            KeyPreview = true;

            FlowLayoutPanel top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, Height = 88, Padding = new Padding(8),
                FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoScroll = true
            };
            _scope.DropDownStyle = ComboBoxStyle.DropDownList; _scope.Width = 130;
            _scope.Items.AddRange(new object[] { "模型空间", "全部布局", "指定布局" }); _scope.SelectedIndex = 0;
            _layout.DropDownStyle = ComboBoxStyle.DropDownList; _layout.Width = 150;
            _layout.Items.Add("全部布局"); _layout.SelectedIndex = 0;
            _search.Width = 150;
            _prefix.Width = 90;
            _fillChar.Width = 38; _fillChar.Text = "0";
            _numberStyle.DropDownStyle = ComboBoxStyle.DropDownList; _numberStyle.Width = 82;
            _numberStyle.Items.AddRange(new object[] { "数字", "字母序列" }); _numberStyle.SelectedIndex = 0;
            _start.Minimum = 1; _start.Maximum = 999999; _start.Value = 1; _start.Width = 65;
            _digits.Minimum = 1; _digits.Maximum = 6; _digits.Value = 2; _digits.Width = 52;
            _includeFrozen.Text = "包含冻结/锁定图层"; _includeFrozen.AutoSize = true;
            _freeze.Text = "冻结/锁定表格"; _freeze.Checked = true; _freeze.AutoSize = true;
            top.Controls.Add(MakeButton("扫描图框", Scan));
            top.Controls.Add(new Label { Text = "扫描范围", AutoSize = true, Padding = new Padding(4, 8, 0, 0) });
            top.Controls.Add(_scope);
            top.Controls.Add(new Label { Text = "布局筛选", AutoSize = true, Padding = new Padding(4, 8, 0, 0) });
            top.Controls.Add(_layout);
            top.Controls.Add(new Label { Text = "关键字", AutoSize = true, Padding = new Padding(4, 8, 0, 0) });
            top.Controls.Add(_search);
            top.Controls.Add(_includeFrozen);
            top.Controls.Add(_freeze);
            top.Controls.Add(new Label { Text = "编号前缀", AutoSize = true, Padding = new Padding(4, 8, 0, 0) });
            top.Controls.Add(_prefix); top.Controls.Add(new Label { Text = "起始", AutoSize = true, Padding = new Padding(4, 8, 0, 0) });
            top.Controls.Add(_start); top.Controls.Add(new Label { Text = "位数", AutoSize = true, Padding = new Padding(4, 8, 0, 0) });
            top.Controls.Add(_digits); top.Controls.Add(new Label { Text = "编号类型", AutoSize = true, Padding = new Padding(4, 8, 0, 0) });
            top.Controls.Add(_numberStyle); top.Controls.Add(new Label { Text = "填充字符", AutoSize = true, Padding = new Padding(4, 8, 0, 0) }); top.Controls.Add(_fillChar);
            top.Controls.Add(MakeButton("预览编号", PreviewNumbers));
            top.Controls.Add(MakeButton("写入选中图框", WriteSelected));
            top.Controls.Add(MakeButton("导出当前列表", ExportCurrentView));

            _status.Dock = DockStyle.Bottom; _status.Height = 28; _status.Padding = new Padding(8, 5, 0, 0);
            _status.Text = "扫描后先检查映射与图号；写入前会生成 JSON 快照并再次确认。";
            ConfigureGrid();
            Controls.Add(_grid); Controls.Add(_status); Controls.Add(top);

            _search.TextChanged += delegate { RefreshGrid(); };
            _layout.SelectedIndexChanged += delegate { RefreshGrid(); };
            _freeze.CheckedChanged += delegate { SetGridLock(); };
            _scope.SelectedIndexChanged += delegate { _layout.SelectedIndex = 0; };
            _grid.CurrentCellDirtyStateChanged += delegate
            {
                if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            _grid.CellValueChanged += GridCellValueChanged;
            _grid.DataError += delegate(object s, DataGridViewDataErrorEventArgs e) { e.ThrowException = false; };
            _grid.CellEndEdit += delegate { SaveVisibleValues(); };
            KeyDown += FormKeyDown;
            FormClosed += delegate { _records.Clear(); _grid.Rows.Clear(); };
            SetGridLock();
        }

        private static Button MakeButton(string text, EventHandler click)
        {
            Button b = new Button { Text = text, AutoSize = true, Height = 28, Margin = new Padding(4) };
            b.Click += click;
            return b;
        }

        private void ConfigureGrid()
        {
            _grid.Dock = DockStyle.Fill; _grid.AllowUserToAddRows = false; _grid.AllowUserToDeleteRows = false;
            _grid.RowHeadersVisible = false; _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.MultiSelect = true; _grid.AutoGenerateColumns = false; _grid.EditMode = DataGridViewEditMode.EditOnEnter;
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Write", HeaderText = "写入", Width = 48 });
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Number", HeaderText = "参与编号", Width = 64 });
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "LockNo", HeaderText = "锁定图号", Width = 64 });
            AddColumn("Handle", "句柄", 72, true); AddColumn("Layout", "模型/布局", 100, true);
            AddColumn("Layer", "图层", 120, true); AddColumn("Block", "块名", 150, true);
            AddColumn("NoTag", "图号TAG", 95, false); AddColumn("DrawNo", "图号", 140, false);
            AddColumn("TitleTag", "图名TAG", 95, false); AddColumn("Title", "图名", 210, false);
            AddColumn("Dynamic", "动态块", 70, true); AddColumn("Status", "状态", 100, true);
            _grid.Columns["Handle"].Frozen = true;
        }

        private void AddColumn(string name, string caption, int width, bool readOnly)
        {
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = name, HeaderText = caption, Width = width, ReadOnly = readOnly,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
        }

        private void SetGridLock()
        {
            string[] names = { "NoTag", "DrawNo", "TitleTag", "Title" };
            foreach (string name in names) _grid.Columns[name].ReadOnly = _freeze.Checked;
            _status.Text = _freeze.Checked ? "表格已锁定；取消勾选后可编辑图号、图名及属性 TAG 映射。" : "表格已解锁；编辑后按 Ctrl+S 可写入。";
        }

        private void Scan(object sender, EventArgs e)
        {
            try
            {
                if (!IsOwnerActive()) { ShowDocumentWarning(); return; }
                SaveVisibleValues();
                string specifiedLayout = _layout.SelectedItem == null ? "" : _layout.SelectedItem.ToString();
                if (_scope.SelectedIndex == 2 && (string.IsNullOrEmpty(specifiedLayout) || specifiedLayout == "全部布局"))
                { MessageBox.Show(this, "请先选择“全部布局”扫描一次，再选定布局进行指定布局扫描。", "自动编排"); return; }
                Dictionary<string, ArrangeRecord> old = _records.ToDictionary(x => x.Handle, StringComparer.OrdinalIgnoreCase);
                _records.Clear();
                FrameLibrary library;
                using (Logger.BeginScoped(delegate(string level, string message, bool console) { AutoArrangeLog.Write("CAD-" + level, message, null); }))
                    library = FrameLibrary.Load();
                GlobalConfig cfg = MiniJson.ToObject<GlobalConfig>(MiniJson.Stringify(GlobalConfig.Current)); // 副本，不污染原打印配置
                cfg.ScanPaperSpace = _scope.SelectedIndex != 0;
                cfg.ScanXrefFrames = false; // 自动编排 v1 将 Xref 作为只读边界，不进入写入队列
                cfg.AutoRecognizeUnknownFrames = true;
                List<SheetItem> sheets;
                using (Logger.BeginScoped(delegate(string level, string message, bool console) { AutoArrangeLog.Write("CAD-" + level, message, null); }))
                using (_owner.LockDocument()) sheets = FrameScanner.Scan(_owner.Database, library, cfg).Sheets;
                using (_owner.LockDocument())
                using (Transaction tr = _owner.Database.TransactionManager.StartTransaction())
                {
                    foreach (SheetItem sheet in sheets)
                    {
                        try
                        {
                            if (_scope.SelectedIndex == 0 && !string.Equals(sheet.LayoutName, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase)) continue;
                            if (_scope.SelectedIndex != 0 && string.Equals(sheet.LayoutName, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase)) continue;
                            if (_scope.SelectedIndex == 2 && !string.Equals(specifiedLayout, sheet.LayoutName, StringComparison.OrdinalIgnoreCase)) continue;
                            BlockReference br = tr.GetObject(sheet.BlockId, OpenMode.ForRead) as BlockReference;
                            if (br == null || br.IsErased) continue;
                            LayerTableRecord layer = tr.GetObject(br.LayerId, OpenMode.ForRead) as LayerTableRecord;
                            bool frozen = false, layerLocked = false, off = false;
                            if (layer != null) { frozen = layer.IsFrozen; layerLocked = layer.IsLocked; off = layer.IsOff; }
                            if (!_includeFrozen.Checked && (frozen || off || layerLocked)) continue;
                            ArrangeRecord row = ReadRecord(sheet, br, tr, layer, frozen, layerLocked);
                            row.OriginalDrawNo = row.DrawNo ?? ""; row.OriginalTitle = row.Title ?? "";
                            ArrangeRecord previous;
                            if (old.TryGetValue(row.Handle, out previous))
                            {
                                row.DrawNo = previous.DrawNo; row.Title = previous.Title;
                                row.OriginalDrawNo = previous.OriginalDrawNo; row.OriginalTitle = previous.OriginalTitle;
                                row.NumberTag = previous.NumberTag; row.TitleTag = previous.TitleTag;
                                row.NumberLocked = previous.NumberLocked;
                                row.IncludeNumber = previous.IncludeNumber; row.IncludeWrite = previous.IncludeWrite;
                            }
                            _records.Add(row);
                        }
                        catch (System.Exception one) { AutoArrangeLog.Error("单个图框读取失败，已跳过", one); }
                    }
                    tr.Commit();
                }
                FillLayoutFilter();
                if (_scope.SelectedIndex == 2)
                { for (int i = 0; i < _layout.Items.Count; i++) if (string.Equals(_layout.Items[i].ToString(), specifiedLayout, StringComparison.OrdinalIgnoreCase)) { _layout.SelectedIndex = i; break; } }
                RefreshGrid();
                _status.Text = "扫描完成：" + _records.Count + " 个图框。外部参照图框本版不进入写入队列。";
                AutoArrangeLog.Info("扫描完成，图框数=" + _records.Count + "，DWG=" + _owner.Name);
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error("扫描失败", ex);
                _status.Text = "自动编排扫描失败；原打印模块不受影响，详见自动编排独立日志。";
                MessageBox.Show(this, "自动编排扫描失败：" + ex.Message, "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static ArrangeRecord ReadRecord(SheetItem sheet, BlockReference br, Transaction tr,
                                                LayerTableRecord layer, bool frozen, bool layerLocked)
        {
            ArrangeRecord r = new ArrangeRecord
            {
                Sheet = sheet, Handle = br.Handle.ToString(), Layer = layer == null ? "" : layer.Name,
                Dynamic = br.IsDynamicBlock, DynamicName = sheet.BlockName ?? "",
                DrawNo = sheet.DrawNo ?? "", Title = sheet.Title ?? "",
                NumberTag = sheet.Config == null ? "" : (sheet.Config.TagDrawNo ?? ""),
                TitleTag = sheet.Config == null ? "" : (sheet.Config.TagTitle ?? ""),
                Frozen = frozen, LayerLocked = layerLocked
            };
            AttributeCollection attrs = br.AttributeCollection;
            if (attrs != null)
            {
                foreach (ObjectId id in attrs)
                {
                    AttributeReference ar = tr.GetObject(id, OpenMode.ForRead) as AttributeReference;
                    if (ar == null || ar.Invisible) continue;
                    string tag = ar.Tag ?? "";
                    if (string.IsNullOrEmpty(r.NumberTag) && IsNumberTag(tag)) r.NumberTag = tag;
                    if (string.IsNullOrEmpty(r.TitleTag) && IsTitleTag(tag)) r.TitleTag = tag;
                    if (string.Equals(tag, r.NumberTag, StringComparison.OrdinalIgnoreCase)) r.DrawNo = ar.TextString ?? r.DrawNo;
                    if (string.Equals(tag, r.TitleTag, StringComparison.OrdinalIgnoreCase)) r.Title = ar.TextString ?? r.Title;
                }
            }
            return r;
        }

        private static bool IsNumberTag(string tag)
        {
            string[] candidates = { "图号", "图纸编号", "DRAWNO", "DRAW_NO", "SHEET_NO", "SHEETNO", "DWG_NO", "A" };
            return candidates.Contains(tag ?? "", StringComparer.OrdinalIgnoreCase);
        }

        private static bool IsTitleTag(string tag)
        {
            string[] candidates = { "图名", "图纸名称", "TITLE", "SHEET_TITLE", "SHEETNAME", "C" };
            return candidates.Contains(tag ?? "", StringComparer.OrdinalIgnoreCase);
        }

        private void FillLayoutFilter()
        {
            _layout.Items.Clear(); _layout.Items.Add("全部布局");
            foreach (string name in _records.Select(x => x.Sheet.LayoutName).Where(x => !string.IsNullOrEmpty(x) && x != BlockTableRecord.ModelSpace)
                         .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) _layout.Items.Add(name);
            _layout.SelectedIndex = 0;
        }

        private void RefreshGrid()
        {
            SaveVisibleValues();
            _internalUpdate = true;
            try
            {
                _grid.Rows.Clear();
                string query = (_search.Text ?? "").Trim();
                string layoutName = _layout.SelectedItem == null ? "全部布局" : _layout.SelectedItem.ToString();
                IEnumerable<ArrangeRecord> visible = _records.Where(x =>
                    (layoutName == "全部布局" || string.Equals(layoutName, x.Sheet.LayoutName, StringComparison.OrdinalIgnoreCase))
                    && (string.IsNullOrEmpty(query) || Contains(x.Handle, query) || Contains(x.Layer, query)
                        || Contains(x.DynamicName, query) || Contains(x.DrawNo, query) || Contains(x.Title, query)));
                foreach (ArrangeRecord r in visible)
                {
                    int i = _grid.Rows.Add(r.IncludeWrite, r.IncludeNumber, r.NumberLocked, r.Handle,
                        r.Sheet.LayoutName == BlockTableRecord.ModelSpace ? "模型空间" : r.Sheet.LayoutName,
                        r.Layer, r.DynamicName, r.NumberTag, r.DrawNo, r.TitleTag, r.Title,
                        r.Dynamic ? "是" : "否", r.Frozen ? "冻结层" : (r.LayerLocked ? "锁定层" : ""));
                    _grid.Rows[i].Tag = r;
                }
                _status.Text = "当前显示 " + _grid.Rows.Count + " / 扫描 " + _records.Count + " 个图框。";
            }
            finally { _internalUpdate = false; }
        }

        private static bool Contains(string value, string query)
        {
            return (value ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void GridCellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (_internalUpdate || e.RowIndex < 0 || e.ColumnIndex < 0) return;
            ArrangeRecord r = _grid.Rows[e.RowIndex].Tag as ArrangeRecord;
            if (r == null) return;
            SaveRow(r, _grid.Rows[e.RowIndex]);
        }

        private void SaveVisibleValues()
        {
            if (_internalUpdate) return;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                ArrangeRecord r = row.Tag as ArrangeRecord;
                if (r != null) SaveRow(r, row);
            }
        }

        private static void SaveRow(ArrangeRecord r, DataGridViewRow row)
        {
            try
            {
                r.IncludeWrite = Convert.ToBoolean(row.Cells["Write"].Value ?? false);
                r.IncludeNumber = Convert.ToBoolean(row.Cells["Number"].Value ?? false);
                r.NumberLocked = Convert.ToBoolean(row.Cells["LockNo"].Value ?? false);
                r.NumberTag = Convert.ToString(row.Cells["NoTag"].Value) ?? "";
                r.DrawNo = Convert.ToString(row.Cells["DrawNo"].Value) ?? "";
                r.TitleTag = Convert.ToString(row.Cells["TitleTag"].Value) ?? "";
                r.Title = Convert.ToString(row.Cells["Title"].Value) ?? "";
            }
            catch { }
        }

        private void PreviewNumbers(object sender, EventArgs e)
        {
            SaveVisibleValues();
            int n = (int)_start.Value;
            int digits = (int)_digits.Value;
            foreach (ArrangeRecord r in _records)
            {
                if (!r.IncludeNumber || r.NumberLocked) continue;
                string serial;
                if (_numberStyle.SelectedIndex == 1) serial = ToLetters(n);
                else
                {
                    string raw = n.ToString(CultureInfo.InvariantCulture);
                    char fill = string.IsNullOrEmpty(_fillChar.Text) ? '0' : _fillChar.Text[0];
                    serial = new string(fill, Math.Max(0, digits - raw.Length)) + raw;
                }
                r.DrawNo = (_prefix.Text ?? "") + serial;
                n++;
            }
            RefreshGrid();
            _status.Text = "编号预览已更新到表格，尚未写入 DWG。已锁定图号的行已跳过。";
        }

        private static string ToLetters(int number)
        {
            if (number < 1) return "";
            StringBuilder b = new StringBuilder();
            while (number > 0)
            {
                number--;
                b.Insert(0, (char)('A' + (number % 26)));
                number /= 26;
            }
            return b.ToString();
        }

        private void WriteSelected(object sender, EventArgs e)
        {
            bool commitCompleted = false;
            try
            {
                if (!IsOwnerActive()) { ShowDocumentWarning(); return; }
                if (IsReadOnlyDocument(_owner))
                {
                    MessageBox.Show(this, "当前 DWG 为只读或文件标记为只读，自动编排仅允许查看和导出。", "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                SaveVisibleValues();
                HashSet<string> selectedHandles = new HashSet<string>(_grid.SelectedRows.Cast<DataGridViewRow>()
                    .Select(x => x.Tag as ArrangeRecord).Where(x => x != null).Select(x => x.Handle), StringComparer.OrdinalIgnoreCase);
                if (selectedHandles.Count == 0) { MessageBox.Show(this, "请先在表格中选中要写入的图框行。", "自动编排"); return; }
                List<ArrangeRecord> selected = _records.Where(x => selectedHandles.Contains(x.Handle) && x.IncludeWrite &&
                    (!string.Equals(x.DrawNo, x.OriginalDrawNo, StringComparison.Ordinal)
                     || !string.Equals(x.Title, x.OriginalTitle, StringComparison.Ordinal))).ToList();
                if (selected.Count == 0) { MessageBox.Show(this, "选中行中没有已勾选且发生变化的图框。", "自动编排"); return; }
                string missing = selected.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.DrawNo) || string.IsNullOrWhiteSpace(x.NumberTag)
                    || (!string.Equals(x.Title, x.OriginalTitle, StringComparison.Ordinal) && string.IsNullOrWhiteSpace(x.TitleTag))) == null ? "" : "选中项存在空图号、缺少图号 TAG，或改了图名但未配置图名 TAG。";
                if (!string.IsNullOrEmpty(missing)) { MessageBox.Show(this, missing + "已阻断整批写入。", "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                HashSet<string> editedHandles = new HashSet<string>(selected.Select(x => x.Handle), StringComparer.OrdinalIgnoreCase);
                IEnumerable<string> resultingNumbers = _records.Select(x => editedHandles.Contains(x.Handle) ? (x.DrawNo ?? "").Trim() : (x.OriginalDrawNo ?? "").Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x));
                string duplicate = resultingNumbers.GroupBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) == null ? "" : "整份扫描结果中存在重复图号。";
                if (!string.IsNullOrEmpty(duplicate)) { MessageBox.Show(this, duplicate + "已阻断整批写入。", "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                DialogResult confirm = MessageBox.Show(this,
                    "将写入 " + selected.Count + " 个图框的图号/图名属性。\r\n写入前会保存快照；确认继续？",
                    "自动编排 · 二次确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (confirm != DialogResult.Yes) return;

                string snapshot = WriteSnapshot(selected);
                using (_owner.LockDocument())
                using (Transaction tr = _owner.Database.TransactionManager.StartTransaction())
                {
                    foreach (ArrangeRecord r in selected)
                    {
                        BlockReference br = tr.GetObject(r.Sheet.BlockId, OpenMode.ForWrite) as BlockReference;
                        if (br == null || br.IsErased) throw new InvalidOperationException("图框已失效：" + r.Handle);
                        AttributeReference number = FindAttribute(br, tr, r.NumberTag);
                        if (number == null) throw new InvalidOperationException("图框 " + r.Handle + " 缺少图号属性 TAG：" + r.NumberTag);
                        AttributeReference title = string.IsNullOrWhiteSpace(r.TitleTag) ? null : FindAttribute(br, tr, r.TitleTag);
                        if (!string.IsNullOrWhiteSpace(r.TitleTag) && title == null)
                            throw new InvalidOperationException("图框 " + r.Handle + " 缺少图名属性 TAG：" + r.TitleTag);
                        number.TextString = (r.DrawNo ?? "").Trim();
                        if (title != null) title.TextString = (r.Title ?? "").Trim();
                    }
                    tr.Commit();
                    commitCompleted = true;
                }
                foreach (ArrangeRecord r in selected) { r.OriginalDrawNo = (r.DrawNo ?? "").Trim(); r.OriginalTitle = (r.Title ?? "").Trim(); }
                RefreshGrid();
                _status.Text = "写入完成：" + selected.Count + " 个图框；快照：" + Path.GetFileName(snapshot);
                AutoArrangeLog.Info("写入完成，图框数=" + selected.Count + "，快照=" + snapshot);
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error(commitCompleted ? "写入已提交，但完成界面刷新时发生异常" : "批量写入失败，事务未提交", ex);
                MessageBox.Show(this, (commitCompleted ? "图框属性已经提交，但界面刷新失败，请重新扫描确认。" : "写入失败，整批未提交：" + ex.Message)
                    + "\r\n自动编排日志已单独记录。", "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static AttributeReference FindAttribute(BlockReference br, Transaction tr, string tag)
        {
            if (br.AttributeCollection == null) return null;
            foreach (ObjectId id in br.AttributeCollection)
            {
                AttributeReference ar = tr.GetObject(id, OpenMode.ForRead) as AttributeReference;
                if (ar != null && string.Equals(ar.Tag, tag, StringComparison.OrdinalIgnoreCase))
                    return (AttributeReference)tr.GetObject(id, OpenMode.ForWrite);
            }
            return null;
        }

        private string WriteSnapshot(List<ArrangeRecord> rows)
        {
            string dir = Path.Combine(FrameLibrary.EnsureDir(), "AutoArrange", "Snapshots");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            List<object> items = new List<object>();
            foreach (ArrangeRecord r in rows)
            {
                Dictionary<string, object> item = new Dictionary<string, object>();
                item["handle"] = r.Handle; item["block"] = r.DynamicName; item["layout"] = r.Sheet.LayoutName;
                item["layer"] = r.Layer; item["drawNoTag"] = r.NumberTag; item["titleTag"] = r.TitleTag;
                item["beforeDrawNo"] = r.OriginalDrawNo; item["afterDrawNo"] = r.DrawNo;
                item["beforeTitle"] = r.OriginalTitle; item["afterTitle"] = r.Title;
                items.Add(item);
            }
            Dictionary<string, object> root = new Dictionary<string, object>();
            root["created"] = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
            root["drawing"] = _owner.Name; root["items"] = items;
            string safe = Path.GetFileNameWithoutExtension(_owner.Name);
            if (string.IsNullOrEmpty(safe)) safe = "unsaved";
            string path = Path.Combine(dir, safe + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".json");
            File.WriteAllText(path, MiniJson.Stringify(root), new UTF8Encoding(false));
            return path;
        }

        private void ExportCurrentView(object sender, EventArgs e)
        {
            try
            {
                SaveVisibleValues();
                using (SaveFileDialog d = new SaveFileDialog { Filter = "CSV 文件|*.csv", FileName = "自动编排当前视图.csv", OverwritePrompt = true })
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    StringBuilder csv = new StringBuilder();
                    csv.AppendLine("写入,参与编号,锁定图号,句柄,布局,图层,块名,图号TAG,图号,图名TAG,图名,动态块");
                    foreach (ArrangeRecord r in GetCurrentView())
                        csv.AppendLine(string.Join(",", new[] {
                            r.IncludeWrite ? "是" : "否", r.IncludeNumber ? "是" : "否", r.NumberLocked ? "是" : "否",
                            r.Handle, r.Sheet.LayoutName, r.Layer, r.DynamicName, r.NumberTag, r.DrawNo, r.TitleTag, r.Title, r.Dynamic ? "是" : "否"
                        }.Select(CsvCell).ToArray()));
                    File.WriteAllText(d.FileName, csv.ToString(), new UTF8Encoding(true));
                    _status.Text = "已导出当前筛选列表（UTF-8 BOM）：" + d.FileName;
                }
            }
            catch (System.Exception ex) { AutoArrangeLog.Error("CSV 导出失败", ex); MessageBox.Show(this, "导出失败：" + ex.Message, "自动编排"); }
        }

        private IEnumerable<ArrangeRecord> GetCurrentView()
        {
            string query = (_search.Text ?? "").Trim();
            string layoutName = _layout.SelectedItem == null ? "全部布局" : _layout.SelectedItem.ToString();
            return _records.Where(x => (layoutName == "全部布局" || string.Equals(layoutName, x.Sheet.LayoutName, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrEmpty(query) || Contains(x.Handle, query) || Contains(x.Layer, query)
                    || Contains(x.DynamicName, query) || Contains(x.DrawNo, query) || Contains(x.Title, query)));
        }

        private static string CsvCell(string value)
        {
            string s = value ?? "";
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        private void FormKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.A) { _grid.SelectAll(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.S) { WriteSelected(null, EventArgs.Empty); e.Handled = true; }
            else if (e.KeyCode == Keys.Delete && !_freeze.Checked)
            {
                foreach (DataGridViewRow row in _grid.SelectedRows)
                {
                    row.Cells["DrawNo"].Value = ""; row.Cells["Title"].Value = "";
                }
                SaveVisibleValues(); e.Handled = true;
            }
        }

        public bool BelongsTo(Document doc)
        {
            return doc != null && _owner != null && object.ReferenceEquals(doc.Database, _owner.Database);
        }

        public void ActiveDocumentChanged()
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) { BeginInvoke(new MethodInvoker(ActiveDocumentChanged)); return; }
                if (!IsOwnerActive())
                {
                    _records.Clear(); _grid.Rows.Clear();
                    _status.Text = "CAD 已切换到另一张 DWG，当前数据已清空。切回原图后请重新扫描。";
                }
            }
            catch { }
        }

        private bool IsOwnerActive()
        {
            Document active = AcCore.DocumentManager.MdiActiveDocument;
            return active != null && _owner != null && object.ReferenceEquals(active.Database, _owner.Database);
        }

        private void ShowDocumentWarning()
        {
            MessageBox.Show(this, "当前活动 DWG 已改变；请切回原图后重新扫描，禁止跨文档写入。", "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static bool IsReadOnlyDocument(Document doc)
        {
            try
            {
                PropertyInfo p = doc.GetType().GetProperty("IsReadOnly", BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.PropertyType == typeof(bool) && (bool)p.GetValue(doc, null)) return true;
            }
            catch { }
            try
            {
                string path = doc.Name;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;
            }
            catch { return true; }
            return false;
        }
    }

    internal static class AutoArrangeCommands
    {
        private static AutoArrangeForm _form;
        private static bool _hooked;

        public static void Open()
        {
            Document doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { MessageBox.Show("没有活动 DWG 文档。", "自动编排"); return; }
            if (IsReadOnlyDocument(doc)) AutoArrangeLog.Info("以只读查看模式打开：" + doc.Name);
            if (_form != null && !_form.IsDisposed)
            {
                if (_form.BelongsTo(doc)) { _form.Activate(); return; }
                try { _form.Close(); } catch { }
            }
            _form = new AutoArrangeForm(doc);
            _form.FormClosed += delegate { _form = null; };
            if (!_hooked)
            {
                AcCore.DocumentManager.DocumentActivated += delegate { try { if (_form != null) _form.ActiveDocumentChanged(); } catch { } };
                _hooked = true;
            }
            Commands.ShowModelessForm(_form);
        }

        private static bool IsReadOnlyDocument(Document doc)
        {
            try
            {
                PropertyInfo p = doc.GetType().GetProperty("IsReadOnly", BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.PropertyType == typeof(bool) && (bool)p.GetValue(doc, null)) return true;
            }
            catch { }
            try { return !string.IsNullOrEmpty(doc.Name) && File.Exists(doc.Name) && (File.GetAttributes(doc.Name) & FileAttributes.ReadOnly) != 0; }
            catch { return true; }
        }
    }
}
