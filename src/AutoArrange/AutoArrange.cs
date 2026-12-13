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
        public static void Warn(string message) { Write("WARN", message, null); }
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
        /// <summary>增量需求1：图框来源（自动扫描 / 手动点选 / 手动框选）。</summary>
        public string Source = FrameManualSelector.SourceScan;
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
        // ---- 增量需求1/2：手动选取 + 预览 ----
        private readonly CheckBox _clearBeforePick = new CheckBox();
        private readonly CheckBox _previewToggle = new CheckBox();
        private readonly ComboBox _sortMode = new ComboBox();
        private readonly List<ArrangeRecord> _records = new List<ArrangeRecord>();
        private bool _internalUpdate;
        /// <summary>v3.6.7：用户手动上移/下移过顺序；筛选与刷新只能过滤，绝不重排。</summary>
        private bool _manualOrder;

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
                // v3.6.7 多加了排序工具条，放宽高度并保留滚动，按钮绝不被挤没。
                Dock = DockStyle.Top, Height = 180, Padding = new Padding(8),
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
            _clearBeforePick.Text = "选取前清空列表"; _clearBeforePick.AutoSize = true;
            _previewToggle.Text = "在CAD预览图框与图号"; _previewToggle.AutoSize = true;
            _sortMode.DropDownStyle = ComboBoxStyle.DropDownList; _sortMode.Width = 112;
            _sortMode.Items.AddRange(new object[] {
                "先按行再按列", "先按列再按行", "从左到右", "从右到左", "从上到下", "从下到上" });
            _sortMode.SelectedIndex = 0;   // 默认：先按行、再按列
            top.Controls.Add(MakeButton("扫描图框", Scan));
            // ---- 增量需求1：手动点选 / 框选（和全图扫描并行）----
            top.Controls.Add(MakeButton("手动点选图框", PickSingle));
            top.Controls.Add(MakeButton("框选选取图框", PickWindow));
            top.Controls.Add(_clearBeforePick);
            // ---- 增量需求2：CAD 临时预览开关 ----
            top.Controls.Add(_previewToggle);
            // ---- v3.6.7：自动排序 + 手动顺序（编号严格按当前 _records 顺序生成）----
            top.Controls.Add(new Label { Text = "排序", AutoSize = true, Padding = new Padding(6, 8, 0, 0) });
            top.Controls.Add(_sortMode);
            top.Controls.Add(MakeButton("自动排序", AutoSort));
            top.Controls.Add(MakeButton("上移", MoveUp));
            top.Controls.Add(MakeButton("下移", MoveDown));
            top.Controls.Add(MakeButton("恢复自动排序", RestoreAutoSort));
            top.Controls.Add(MakeButton("排序编号预览", PreviewSortedNumbers));
            // ---- v3.6.7：图纸目录同步（Excel/CSV/DWG表） + 图纸校验 ----
            top.Controls.Add(MakeButton("目录同步", SyncDirectory));
            top.Controls.Add(MakeButton("图纸校验", RunValidation));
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

            // ---- 增量需求2/3：底部操作按钮（清理预览残留 / 导出CAD目录）----
            FlowLayoutPanel bottom = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom, Height = 42, FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(6, 5, 0, 0), WrapContents = false
            };
            bottom.Controls.Add(MakeButton("图上预览", PreviewOnCAD));
            bottom.Controls.Add(MakeButton("清理预览残留", ClearPreviewResidue));
            bottom.Controls.Add(MakeButton("导出CAD目录", ExportCadCatalog));

            _status.Dock = DockStyle.Bottom; _status.Height = 28; _status.Padding = new Padding(8, 5, 0, 0);
            _status.Text = "扫描后先检查映射与图号；写入前会生成 JSON 快照并再次确认。";
            ConfigureGrid();
            // Dock 顺序：Fill 先加，Bottom 后加，Top 最后加，否则 Fill 会把 Bottom/Top 盖住
            Controls.Add(_grid); Controls.Add(_status); Controls.Add(bottom); Controls.Add(top);

            _previewToggle.CheckedChanged += delegate
            {
                if (!_previewToggle.Checked)
                {
                    FramePreviewRenderer.Clear();
                    _status.Text = "已关闭 CAD 预览，临时红框与图号已清除。";
                    return;
                }
                // ★ 勾选预览必须让 CAD 拿到交互焦点并触发重绘，Transient 图形才显示；
                //   只在这里静默 Render 是「勾了没反应」的根因。走与批打一致的让权流程。
                PreviewOnCAD(null, EventArgs.Empty);
            };
            _search.TextChanged += delegate { RefreshGrid(); };
            _layout.SelectedIndexChanged += delegate { RefreshGrid(); };
            _freeze.CheckedChanged += delegate { SetGridLock(); };
            _scope.SelectedIndexChanged += delegate { _layout.SelectedIndex = 0; };
            _grid.CurrentCellDirtyStateChanged += delegate
            {
                if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            _grid.CellValueChanged += GridCellValueChanged;
            _grid.SelectionChanged += delegate { if (_previewToggle.Checked) RefreshPreview(); }; // 选中行红框加粗
            _grid.DataError += delegate(object s, DataGridViewDataErrorEventArgs e) { e.ThrowException = false; };
            _grid.CellEndEdit += delegate { SaveVisibleValues(); };
            KeyDown += FormKeyDown;
            FormClosed += delegate { FramePreviewRenderer.Clear(); _records.Clear(); _grid.Rows.Clear(); }; // 关窗清预览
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
            _grid.ColumnHeadersHeight = 34; // 中文表头（参与编号/图号TAG/图名TAG）默认行高压字，固定放宽
            _grid.MultiSelect = true; _grid.AutoGenerateColumns = false; _grid.EditMode = DataGridViewEditMode.EditOnEnter;
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Write", HeaderText = "写入", Width = 48 });
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Number", HeaderText = "参与编号", Width = 64 });
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "LockNo", HeaderText = "锁定图号", Width = 64 });
            AddColumn("Handle", "句柄", 72, true); AddColumn("Layout", "模型/布局", 100, true);
            AddColumn("Layer", "图层", 120, true); AddColumn("Block", "块名", 150, true);
            AddColumn("NoTag", "图号TAG", 95, false); AddColumn("DrawNo", "图号", 140, false);
            AddColumn("TitleTag", "图名TAG", 95, false); AddColumn("Title", "图名", 210, false);
            AddColumn("Dynamic", "动态块", 70, true); AddColumn("Status", "状态", 100, true);
            AddColumn("Source", "来源", 90, true);   // 增量需求1：自动扫描 / 手动点选 / 手动框选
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
                if (!EnsureOwnerActive()) return;
                SaveVisibleValues();
                if (_previewToggle.Checked) FramePreviewRenderer.Clear();   // 重新扫描先清旧预览
                string specifiedLayout = _layout.SelectedItem == null ? "" : _layout.SelectedItem.ToString();
                if (_scope.SelectedIndex == 2 && (string.IsNullOrEmpty(specifiedLayout) || specifiedLayout == "全部布局"))
                { MessageBox.Show(this, "请先选择“全部布局”扫描一次，再选定布局进行指定布局扫描。", "自动编排"); return; }
                Dictionary<string, ArrangeRecord> old = _records.ToDictionary(x => x.Handle, StringComparer.OrdinalIgnoreCase);
                _records.Clear();
                _manualOrder = false;   // 重扫是全新数据，手动顺序作废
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
                            row.Source = FrameManualSelector.SourceScan;   // 全图扫描来源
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
                RefreshPreview();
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
                // ★ v3.6.7：搜索/布局筛选只过滤 visible，绝不重排 _records；
                //   手动上移/下移过的顺序一直保留到用户主动重扫或自动排序。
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
                        r.Dynamic ? "是" : "否", r.Frozen ? "冻结层" : (r.LayerLocked ? "锁定层" : ""),
                        r.Source ?? FrameManualSelector.SourceScan);
                    _grid.Rows[i].Tag = r;
                }
                _status.Text = "当前显示 " + _grid.Rows.Count + " / 扫描 " + _records.Count + " 个图框。"
                    + (_manualOrder ? "（手动顺序已保留，筛选不会覆盖）" : "");
            }
            finally { _internalUpdate = false; }
        }

        private static bool Contains(string value, string query)
        {
            return (value ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ==================== 增量需求1：手动点选 / 框选图框 ====================

        private void PickSingle(object sender, EventArgs e)
        {
            try
            {
                if (!EnsureOwnerActive()) return;
                SaveVisibleValues();
                if (_clearBeforePick.Checked) ClearRows();
                FrameLibrary lib = LibraryForPick();
                GlobalConfig cfg = ConfigForPick();
                HashSet<ObjectId> existing = FrameManualSelector.ExistingIds(_records.Select(x => x.Sheet));
                int startSeq = _records.Count == 0 ? 1 : _records.Max(x => x.Sheet.Seq) + 1;
                FrameManualSelector.PickOutcome result;
                using (Ui.StartInteraction(this))
                    result = FrameManualSelector.PickSingle(_owner, lib, cfg, existing, startSeq);
                ApplyPickResult(result, FrameManualSelector.SourcePick);
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error("手动点选失败", ex);
                MessageBox.Show(this, "手动点选失败：" + ex.Message, "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void PickWindow(object sender, EventArgs e)
        {
            try
            {
                if (!EnsureOwnerActive()) return;
                SaveVisibleValues();
                if (_clearBeforePick.Checked) ClearRows();
                FrameLibrary lib = LibraryForPick();
                GlobalConfig cfg = ConfigForPick();
                HashSet<ObjectId> existing = FrameManualSelector.ExistingIds(_records.Select(x => x.Sheet));
                int startSeq = _records.Count == 0 ? 1 : _records.Max(x => x.Sheet.Seq) + 1;
                FrameManualSelector.PickOutcome result;
                using (Ui.StartInteraction(this))
                    result = FrameManualSelector.PickWindow(_owner, lib, cfg, existing, _includeFrozen.Checked, startSeq);
                ApplyPickResult(result, FrameManualSelector.SourceWindow);
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error("框选图框失败", ex);
                MessageBox.Show(this, "框选图框失败：" + ex.Message, "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private FrameLibrary LibraryForPick()
        {
            using (Logger.BeginScoped(delegate(string level, string message, bool console) { AutoArrangeLog.Write("CAD-" + level, message, null); }))
                return FrameLibrary.Load();
        }

        /// <summary>
        /// v3.6.7：手动选取不再固定只扫模型空间。
        /// 采集图当前停在布局标签时打开布局扫描，点选/框选都能拿到当前布局里的图框；
        /// 结果仍由 ApplyPickResult 用采集图 _owner.Database 写入，绝不落到别的图。
        /// </summary>
        private GlobalConfig ConfigForPick()
        {
            GlobalConfig cfg = MiniJson.ToObject<GlobalConfig>(MiniJson.Stringify(GlobalConfig.Current));
            bool inLayout = false;
            try
            {
                using (Transaction tr = _owner.Database.TransactionManager.StartTransaction())
                {
                    BlockTableRecord cur = tr.GetObject(_owner.Database.CurrentSpaceId, OpenMode.ForRead) as BlockTableRecord;
                    inLayout = cur != null && !string.Equals(cur.Name, BlockTableRecord.ModelSpace, StringComparison.Ordinal);
                    tr.Commit();
                }
            }
            catch (System.Exception ex) { AutoArrangeLog.Warn("判断采集图当前空间失败，按模型空间处理：" + ex.Message); }
            cfg.ScanPaperSpace = inLayout;
            cfg.ScanXrefFrames = false;
            cfg.AutoRecognizeUnknownFrames = true;
            AutoArrangeLog.Info("手动选取空间配置：" + (inLayout ? "当前布局（含布局扫描）" : "模型空间"));
            return cfg;
        }

        private void ClearRows()
        {
            _records.Clear();
            _manualOrder = false;
            _grid.Rows.Clear();
            if (_previewToggle.Checked) FramePreviewRenderer.Clear();
        }

        /// <summary>把手动选取的 SheetItem 复用 ReadRecord 转成 ArrangeRecord 追加（Esc 取消时原样不动）。</summary>
        private void ApplyPickResult(FrameManualSelector.PickOutcome result, string source)
        {
            if (result == null) return;
            if (result.Canceled) { _status.Text = "已取消选取，表格未改动。"; return; }
            if (result.Sheets.Count == 0)
            {
                _status.Text = "没有新增图框。" + string.Join(" ", result.Notes.ToArray());
                AutoArrangeLog.Info("手动选取无新增：" + string.Join(" ", result.Notes.ToArray()));
                RefreshGrid();
                return;
            }
            using (_owner.LockDocument())
            using (Transaction tr = _owner.Database.TransactionManager.StartTransaction())
            {
                foreach (SheetItem sheet in result.Sheets)
                {
                    try
                    {
                        BlockReference br = tr.GetObject(sheet.BlockId, OpenMode.ForRead) as BlockReference;
                        if (br == null || br.IsErased) continue;
                        LayerTableRecord layer = tr.GetObject(br.LayerId, OpenMode.ForRead) as LayerTableRecord;
                        bool frozen = false, layerLocked = false;
                        if (layer != null) { frozen = layer.IsFrozen; layerLocked = layer.IsLocked; }
                        ArrangeRecord row = ReadRecord(sheet, br, tr, layer, frozen, layerLocked);
                        row.Source = source;   // 手动点选 / 手动框选
                        row.OriginalDrawNo = row.DrawNo ?? ""; row.OriginalTitle = row.Title ?? "";
                        _records.Add(row);
                    }
                    catch (System.Exception one) { AutoArrangeLog.Error("手动图框建行失败，已跳过", one); }
                }
                tr.Commit();
            }
            RefreshGrid();
            RefreshPreview();
            _status.Text = "已" + source + "追加 " + result.Sheets.Count + " 张。" + string.Join(" ", result.Notes.ToArray());
            AutoArrangeLog.Info(source + "追加 " + result.Sheets.Count + " 张，现共 " + _records.Count + " 张。");
        }

        // ==================== 增量需求2：CAD 临时预览 ====================

        private void RefreshPreview()
        {
            if (!_previewToggle.Checked) { FramePreviewRenderer.Clear(); return; }
            try
            {
                FramePreviewRenderer.Render(BuildPreviewRows(), _owner == null ? null : _owner.Database);
            }
            catch (System.Exception ex) { AutoArrangeLog.Error("刷新 CAD 预览失败", ex); }
        }

        /// <summary>把当前表格行转成预览数据（RefreshPreview / PreviewOnCAD 共用）。</summary>
        private List<FramePreviewRenderer.Row> BuildPreviewRows()
        {
            SaveVisibleValues();
            HashSet<string> selected = new HashSet<string>(_grid.SelectedRows.Cast<DataGridViewRow>()
                .Select(x => x.Tag as ArrangeRecord).Where(x => x != null)
                .Select(x => x.Handle), StringComparer.OrdinalIgnoreCase);
            List<FramePreviewRenderer.Row> rows = new List<FramePreviewRenderer.Row>();
            foreach (ArrangeRecord r in _records)
            {
                if (r == null || r.Sheet == null || r.Sheet.WindowWcs == null) continue;
                rows.Add(new FramePreviewRenderer.Row
                {
                    Frame = r.Sheet.WindowWcs,
                    DrawNo = r.DrawNo ?? "",
                    IncludeNumber = r.IncludeNumber,
                    Selected = selected.Contains(r.Handle)
                });
            }
            return rows;
        }

        /// <summary>
        /// 图上预览（真机验证路径，与批打 ShowOrderMarks 一致）：
        /// 先从活动文档画 Transient，再让 CAD 拿到交互焦点并缩放到图框范围触发重绘，
        /// 否则 Transient 图形在 WinForms 复选框事件里画了也看不到。
        /// </summary>
        private void PreviewOnCAD(object sender, EventArgs e)
        {
            try
            {
                if (!EnsureOwnerActive("图上预览")) return;
                if (!_previewToggle.Checked) _previewToggle.Checked = true;
                List<FramePreviewRenderer.Row> rows = BuildPreviewRows();
                if (rows.Count == 0)
                {
                    _status.Text = "没有可预览的图框，请先扫描或手动选取。";
                    return;
                }
                FramePreviewRenderer.Render(rows, _owner == null ? null : _owner.Database);
                if (!FramePreviewRenderer.Visible)
                {
                    _status.Text = "预览未画出：请先点一下 CAD 绘图区，再点【图上预览】。详见自动编排日志。";
                    AutoArrangeLog.Warn("图上预览：Transient 未生效，提示用户切回 CAD 视图重试。");
                    return;
                }

                double x0 = double.MaxValue, y0 = double.MaxValue;
                double x1 = double.MinValue, y1 = double.MinValue;
                foreach (FramePreviewRenderer.Row r in rows)
                {
                    Extents2d f = r.Frame;
                    x0 = Math.Min(x0, Math.Min(f.MinPoint.X, f.MaxPoint.X));
                    y0 = Math.Min(y0, Math.Min(f.MinPoint.Y, f.MaxPoint.Y));
                    x1 = Math.Max(x1, Math.Max(f.MinPoint.X, f.MaxPoint.X));
                    y1 = Math.Max(y1, Math.Max(f.MaxPoint.Y, f.MaxPoint.Y));
                }
                if (_owner.Editor == null) { _status.Text = "预览已画到图上；采集图无活动编辑器，无法自动缩放。"; return; }
                if (x1 > x0 && y1 > y0)
                {
                    double mx = (x1 - x0) * 0.06, my = (y1 - y0) * 0.06;
                    using (Ui.StartInteraction(this))
                    {
                        AcadUtil.ZoomToRect(_owner.Editor, new Extents2d(
                            new Autodesk.AutoCAD.Geometry.Point2d(x0 - mx, y0 - my),
                            new Autodesk.AutoCAD.Geometry.Point2d(x1 + mx, y1 + my)));
                        Autodesk.AutoCAD.EditorInput.PromptStringOptions opt =
                            new Autodesk.AutoCAD.EditorInput.PromptStringOptions("\n已显示红框与图号，按回车返回自动编排窗口: ");
                        opt.AllowSpaces = true;
                        try { _owner.Editor.GetString(opt); }
                        catch { }
                    }
                }
                _status.Text = "图上已标出 " + FramePreviewRenderer.Count / 2 + " 处红框与红色图号（临时图形，不写入 DWG）；回车已返回窗口。";
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error("图上预览失败", ex);
                _status.Text = "图上预览失败：" + ex.Message;
            }
        }

        private void ClearPreviewResidue(object sender, EventArgs e)
        {
            FramePreviewRenderer.Clear();
            _status.Text = "已清理全部 CAD 临时预览图形（红框与图号文字）；图纸永久实体未改动。";
            AutoArrangeLog.Info("兜底清理预览残留完成。");
        }

        // ==================== 增量需求3：导出 CAD 目录 ====================

        private void ExportCadCatalog(object sender, EventArgs e)
        {
            try
            {
                if (!EnsureOwnerActive()) return;
                SaveVisibleValues();
                List<CadTableExporter.Row> rows = _records.Select(r => new CadTableExporter.Row
                {
                    Index = r.Sheet == null ? "" : r.Sheet.Index.ToString(),
                    DrawNo = r.DrawNo ?? "",
                    Title = r.Title ?? "",
                    // 图框大小与批打目录 Catalog.PaperCode 同源：纸张代号 A0/A1/A2/A3…
                    PaperSize = (r.Sheet != null && r.Sheet.Config != null && r.Sheet.Config.Paper != null)
                        ? (r.Sheet.Config.Paper.Preset ?? "") : "",
                    IncludeNumber = r.IncludeNumber
                }).ToList();
                if (rows.Count == 0) { MessageBox.Show(this, "表格里没有可导出的图框。", "自动编排"); return; }

                CadTableExporter.Options opt = new CadTableExporter.Options();
                string message;
                using (Ui.StartInteraction(this))
                {
                    if (!CadTableExporter.Export(_owner, rows, opt, out message))
                    {
                        if (message != "已取消") MessageBox.Show(this, "生成 CAD 目录失败：" + message, "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }
                _status.Text = message;
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error("导出 CAD 目录失败", ex);
                MessageBox.Show(this, "导出 CAD 目录失败：" + ex.Message, "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void GridCellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (_internalUpdate || e.RowIndex < 0 || e.ColumnIndex < 0) return;
            ArrangeRecord r = _grid.Rows[e.RowIndex].Tag as ArrangeRecord;
            if (r == null) return;
            SaveRow(r, _grid.Rows[e.RowIndex]);
            // 增量需求2：改了图号/参与编号，CAD 预览文字实时刷新
            if (_previewToggle.Checked &&
                (string.Equals(_grid.Columns[e.ColumnIndex].Name, "DrawNo", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(_grid.Columns[e.ColumnIndex].Name, "Number", StringComparison.OrdinalIgnoreCase)))
                RefreshPreview();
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

        // ==================== v3.6.7：自动排序 / 手动顺序 ====================

        private static FrameSorter.SortMode ModeFromSelection(int index)
        {
            switch (index)
            {
                case 0: return FrameSorter.SortMode.RowFirst;
                case 1: return FrameSorter.SortMode.ColumnFirst;
                case 2: return FrameSorter.SortMode.LeftToRight;
                case 3: return FrameSorter.SortMode.RightToLeft;
                case 4: return FrameSorter.SortMode.TopToBottom;
                case 5: return FrameSorter.SortMode.BottomToTop;
                default: return FrameSorter.SortMode.RowFirst;
            }
        }

        /// <summary>把序号/目录序号按当前 _records 顺序重排（编号唯一来源）。</summary>
        private void RenumberByOrder()
        {
            for (int i = 0; i < _records.Count; i++)
            {
                if (_records[i] == null || _records[i].Sheet == null) continue;
                _records[i].Sheet.Index = i + 1;
                _records[i].Sheet.Seq = i + 1;
            }
        }

        /// <summary>按用户选的六种模式之一重排；结果直接决定编号与目录顺序。</summary>
        private void AutoSort(object sender, EventArgs e)
        {
            try
            {
                if (!EnsureOwnerActive()) return;
                SaveVisibleValues();
                List<FrameSorter.Item> items = new List<FrameSorter.Item>();
                foreach (ArrangeRecord r in _records)
                {
                    if (r == null || r.Sheet == null) continue;
                    Extents2d f = r.Sheet.WindowWcs;
                    items.Add(new FrameSorter.Item
                    {
                        Key = r.Handle ?? Guid.NewGuid().ToString("N"),
                        X = (f.MinPoint.X + f.MaxPoint.X) * 0.5,
                        Y = (f.MinPoint.Y + f.MaxPoint.Y) * 0.5,
                        Width = Math.Abs(f.MaxPoint.X - f.MinPoint.X),
                        Height = Math.Abs(f.MaxPoint.Y - f.MinPoint.Y),
                        Rotation = r.Sheet.Rotated ? 90 : 0
                    });
                }
                FrameSorter.Options opt = new FrameSorter.Options { Mode = ModeFromSelection(_sortMode.SelectedIndex) };
                List<FrameSorter.Item> sorted = FrameSorter.Sort(items, opt);

                Dictionary<string, ArrangeRecord> byKey = new Dictionary<string, ArrangeRecord>(StringComparer.OrdinalIgnoreCase);
                foreach (ArrangeRecord r in _records)
                    if (r != null && !string.IsNullOrEmpty(r.Handle) && !byKey.ContainsKey(r.Handle)) byKey[r.Handle] = r;
                List<ArrangeRecord> reordered = new List<ArrangeRecord>();
                foreach (FrameSorter.Item it in sorted)
                {
                    ArrangeRecord hit;
                    if (byKey.TryGetValue(it.Key, out hit)) reordered.Add(hit);
                }
                // 没有可用句柄的行不能丢，统一追加到末尾。
                HashSet<ArrangeRecord> used = new HashSet<ArrangeRecord>(reordered);
                foreach (ArrangeRecord r in _records) if (r != null && !used.Contains(r)) reordered.Add(r);

                _records.Clear();
                _records.AddRange(reordered);
                RenumberByOrder();
                _manualOrder = false;
                RefreshGrid();
                RefreshPreview();
                _status.Text = "已按「" + _sortMode.Text + "」重排 " + _records.Count
                    + " 张图框；编号与目录序号已同步（未写 DWG，按 Ctrl+S 写入）。";
                AutoArrangeLog.Info("自动排序完成，模式=" + _sortMode.Text + "，张数=" + _records.Count);
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error("自动排序失败", ex);
                MessageBox.Show(this, "自动排序失败：" + ex.Message, "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>手动上/下移：只搬动选中行，不重算坐标；刷新与筛选不会覆盖。</summary>
        private void MoveSelected(int delta)
        {
            SaveVisibleValues();
            List<ArrangeRecord> sel = _grid.SelectedRows.Cast<DataGridViewRow>()
                .Select(x => x.Tag as ArrangeRecord).Where(x => x != null).ToList();
            if (sel.Count == 0) { _status.Text = "请先在表格里选中要移动的行。"; return; }
            if (delta < 0)
            {
                for (int i = 1; i < _records.Count; i++)
                {
                    if (!sel.Contains(_records[i]) || sel.Contains(_records[i - 1])) continue;
                    ArrangeRecord prev = _records[i - 1];
                    _records[i - 1] = _records[i]; _records[i] = prev;
                }
            }
            else
            {
                for (int i = _records.Count - 2; i >= 0; i--)
                {
                    if (!sel.Contains(_records[i]) || sel.Contains(_records[i + 1])) continue;
                    ArrangeRecord next = _records[i + 1];
                    _records[i + 1] = _records[i]; _records[i] = next;
                }
            }
            RenumberByOrder();
            _manualOrder = true;   // 搜索/布局筛选只过滤，绝不按坐标重新排序
            RefreshGrid();
            HashSet<string> handles = new HashSet<string>(sel.Select(x => x.Handle), StringComparer.OrdinalIgnoreCase);
            foreach (DataGridViewRow row in _grid.Rows)
            {
                ArrangeRecord r = row.Tag as ArrangeRecord;
                row.Selected = r != null && handles.Contains(r.Handle);
            }
            RefreshPreview();
            _status.Text = "已手动调整顺序；编号与目录序号已同步，后续刷新/筛选不会覆盖。";
            AutoArrangeLog.Info("手动调整顺序，移动 " + sel.Count + " 行，delta=" + delta);
        }

        private void MoveUp(object sender, EventArgs e) { MoveSelected(-1); }
        private void MoveDown(object sender, EventArgs e) { MoveSelected(1); }
        private void RestoreAutoSort(object sender, EventArgs e) { AutoSort(sender, e); }

        /// <summary>排序后编号预览：按当前顺序重生成编号，并同步图上红框图号。</summary>
        private void PreviewSortedNumbers(object sender, EventArgs e)
        {
            PreviewNumbers(sender, e);
            RefreshPreview();
            _status.Text = "已按当前顺序重新生成编号并刷新图上预览（尚未写 DWG）。";
        }

        private void SyncDirectory(object sender, EventArgs e)
        {
            try
            {
                if (!EnsureOwnerActive()) return;
                SaveVisibleValues();
                DrawingDirectorySync.Show(this, _owner, _records);
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error("目录同步失败", ex);
                MessageBox.Show(this, "目录同步失败：" + ex.Message, "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void RunValidation(object sender, EventArgs e)
        {
            try
            {
                if (!EnsureOwnerActive()) return;
                SaveVisibleValues();
                DrawingDirectorySync.ShowAudit(this, _owner, _records);
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error("图纸校验失败", ex);
                MessageBox.Show(this, "图纸校验失败：" + ex.Message, "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void WriteSelected(object sender, EventArgs e)
        {
            bool commitCompleted = false;
            try
            {
                if (!EnsureOwnerActive()) return;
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
                // ★ v3.6.7：按「实际改了哪个字段」分别校验。
                //   旧逻辑无条件要求图号非空 + 图号 TAG 存在，导致纯改图名被图号空拦死；
                //   反过来图名 TAG 缺失也不该拦住纯改图号。两者互不牵连。
                string missing = "";
                foreach (ArrangeRecord r in selected)
                {
                    bool noChanged = !string.Equals(r.DrawNo, r.OriginalDrawNo, StringComparison.Ordinal);
                    bool titleChanged = !string.Equals(r.Title, r.OriginalTitle, StringComparison.Ordinal);
                    if (!noChanged && !titleChanged) continue;
                    if (noChanged && string.IsNullOrWhiteSpace(r.DrawNo))
                    { missing = "图框 " + r.Handle + " 的图号为空，不能写入图号。"; break; }
                    if (noChanged && string.IsNullOrWhiteSpace(r.NumberTag))
                    { missing = "图框 " + r.Handle + " 缺少图号 TAG，不能写入图号。"; break; }
                    if (titleChanged && string.IsNullOrWhiteSpace(r.TitleTag))
                    { missing = "图框 " + r.Handle + " 缺少图名 TAG，不能写入图名。"; break; }
                    if (titleChanged && string.IsNullOrWhiteSpace(r.Title))
                    { missing = "图框 " + r.Handle + " 的图名为空，不能写入图名。"; break; }
                }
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
                        bool noChanged = !string.Equals(r.DrawNo, r.OriginalDrawNo, StringComparison.Ordinal);
                        bool titleChanged = !string.Equals(r.Title, r.OriginalTitle, StringComparison.Ordinal);
                        BlockReference br = tr.GetObject(r.Sheet.BlockId, OpenMode.ForWrite) as BlockReference;
                        if (br == null || br.IsErased) throw new InvalidOperationException("图框已失效：" + r.Handle);
                        // 只写真正改过的字段：纯图名修改绝不碰图号属性，反之亦然。
                        if (noChanged)
                        {
                            AttributeReference number = FindAttribute(br, tr, r.NumberTag);
                            if (number == null) throw new InvalidOperationException("图框 " + r.Handle + " 缺少图号属性 TAG：" + r.NumberTag);
                            number.TextString = (r.DrawNo ?? "").Trim();
                        }
                        if (titleChanged)
                        {
                            AttributeReference title = FindAttribute(br, tr, r.TitleTag);
                            if (title == null) throw new InvalidOperationException("图框 " + r.Handle + " 缺少图名属性 TAG：" + r.TitleTag);
                            title.TextString = (r.Title ?? "").Trim();
                        }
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
            return SameDocument(doc, _owner);
        }

        public void ActiveDocumentChanged()
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) { BeginInvoke(new MethodInvoker(ActiveDocumentChanged)); return; }
                // 切到别的 DWG 不再清空数据：扫描/写入始终针对采集时那张图的 _owner.Database，
                // 不会写错图。只有采集图被真正关闭时才提示重扫（见 IsOwnerActive）。
                FramePreviewRenderer.Clear();   // 切换 CAD 文档一律清预览（临时图形只属于采集图）
                if (!IsOwnerActive())
                {
                    _records.Clear(); _grid.Rows.Clear();
                    _status.Text = "采集图已关闭，当前数据已清空。请重新打开该图并重新扫描。";
                }
            }
            catch { }
        }

        /// <summary>
        /// 采集图是否仍打开可用。不再用 ReferenceEquals(active.Database, _owner.Database)：
        /// AutoCAD 里 Database 托管包装引用不稳定，切文档/重建都会误判，导致点扫描就被拦。
        /// 身份用 Document 对象自身或文件名判定，稳定；扫描和写入都只认 _owner.Database。
        /// </summary>
        private bool IsOwnerActive()
        {
            if (_owner == null) return false;
            try
            {
                foreach (Document doc in AcCore.DocumentManager)
                    if (SameDocument(doc, _owner)) return true;
            }
            catch { }
            return false;
        }

        private static bool SameDocument(Document a, Document b)
        {
            if (a == null || b == null) return false;
            if (object.ReferenceEquals(a, b)) return true;
            try
            {
                string an = a.Name, bn = b.Name;
                return !string.IsNullOrEmpty(an) && string.Equals(an, bn, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>按调用方方法名给出中文动作名（frame2 = 业务方法，frame1 = EnsureOwnerActive）。</summary>
        private string DescribeAction()
        {
            try
            {
                string m = new System.Diagnostics.StackFrame(2).GetMethod().Name;
                if (m == "Scan") return "扫描图框";
                if (m == "PickSingle") return "手动点选";
                if (m == "PickWindow") return "框选图框";
                if (m == "PreviewOnCAD") return "图上预览";
                if (m == "ExportCadCatalog") return "导出 CAD 目录";
                if (m == "WriteSelected") return "写入图框";
                if (m == "AutoSort") return "自动排序";
                if (m == "SyncDirectory") return "目录同步";
                if (m == "RunValidation") return "图纸校验";
            }
            catch { }
            return "当前操作";
        }

        private bool EnsureOwnerActive() { return EnsureOwnerActive(DescribeAction()); }

        /// <summary>
        /// v3.6.7 所有交互/写库操作的统一闸门：采集图必须仍打开且是当前活动文档。
        /// 不是活动图时尝试激活采集图；激活不了就阻止，绝不借用别的 DWG 的 Editor / Database。
        /// </summary>
        private bool EnsureOwnerActive(string action)
        {
            if (!IsOwnerActive()) { ShowDocumentWarning(); return false; }
            Document active = AcCore.DocumentManager.MdiActiveDocument;
            if (active != null && SameDocument(active, _owner)) return true;
            try
            {
                System.Reflection.MethodInfo mi = _owner.GetType().GetMethod("Activate",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                    null, System.Type.EmptyTypes, null);
                if (mi != null) mi.Invoke(_owner, null);
                active = AcCore.DocumentManager.MdiActiveDocument;
                if (active != null && SameDocument(active, _owner)) return true;
            }
            catch (System.Exception ex) { AutoArrangeLog.Warn("激活采集图失败（" + action + "）：" + ex.Message); }
            MessageBox.Show(this,
                "当前活动图纸不是采集图；已阻止「" + action + "」。\r\n请切回采集图后重试，避免把数据写到别的 DWG。",
                "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        private void ShowDocumentWarning()
        {
            MessageBox.Show(this, "采集图框所在的 DWG 已关闭；请重新打开该图并重新扫描。", "自动编排", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
