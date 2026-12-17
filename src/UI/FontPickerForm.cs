using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace MPlot
{
    /// <summary>
    /// v4.0.14：字体文件点选窗口（参照 MSteel「选择大字体文件」）。
    /// 列出 AutoCAD 支持路径 / 图纸目录 / Fonts 目录里的字体，单击一项即可选择，双击直接确认；
    /// 也保留「浏览文件…」兜底，能选列表外的字体。替换时只取文件名，沿用 CAD 原查找机制。
    /// </summary>
    public sealed class FontPickerForm : Form
    {
        private readonly IList<FontFileChoice> _all;
        private readonly TextBox _filter = new TextBox();
        private readonly ListView _list = new ListView();
        private readonly string _defaultName;

        public string SelectedFontName { get; private set; }

        public FontPickerForm(IList<FontFileChoice> choices, bool standard, string defaultName)
        {
            _all = choices ?? new List<FontFileChoice>();
            _defaultName = defaultName ?? "";
            Text = standard ? "选择标准字体文件" : "选择大字体文件";
            Font = Ui.Font9;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            ClientSize = new Size(720, 480);
            MinimumSize = new Size(520, 360);
            SelectedFontName = "";

            Panel top = new Panel { Dock = DockStyle.Top, Height = 42, Padding = new Padding(10, 10, 10, 4) };
            Label lab = new Label { Text = "输入关键字筛选，或直接单击列表里的字体文件：", AutoSize = true, Dock = DockStyle.Left, Width = 300, Padding = new Padding(0, 4, 0, 0) };
            _filter.Dock = DockStyle.Fill;
            _filter.Margin = new Padding(10, 0, 0, 0);
            top.Controls.Add(_filter);
            top.Controls.Add(lab);

            _list.Dock = DockStyle.Fill;
            _list.View = View.Details;
            _list.FullRowSelect = true;
            _list.MultiSelect = false;
            _list.HideSelection = false;
            _list.GridLines = false;
            _list.Font = Ui.Font9;
            _list.Columns.Add("字体文件", 240, HorizontalAlignment.Left);
            _list.Columns.Add("所在目录", 430, HorizontalAlignment.Left);
            _list.DoubleClick += delegate { if (AcceptFromList()) DialogResult = DialogResult.OK; };

            Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 48, Padding = new Padding(10, 8, 10, 8) };
            FlowLayoutPanel row = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false, AutoSize = false
            };
            Button bBrowse = Ui.B("浏览文件…", delegate { Browse(); }, 110);
            Button bCancel = Ui.B("取消", delegate { DialogResult = DialogResult.Cancel; }, 80);
            Button bOk = Ui.B("确定", delegate
            {
                if (!AcceptFromList() && !AcceptFromTypedText()) return;
                DialogResult = DialogResult.OK;
            }, 80);
            row.Controls.Add(bOk);
            row.Controls.Add(bCancel);
            row.Controls.Add(bBrowse);
            bottom.Controls.Add(row);

            Controls.Add(_list);
            Controls.Add(bottom);
            Controls.Add(top);
            _filter.TextChanged += delegate { Fill(); };
            Fill();
            ActiveControl = _filter;
        }

        private void Fill()
        {
            try
            {
                string key = (_filter.Text ?? "").Trim();
                _list.Items.Clear();
                ListViewItem select = null;
                for (int i = 0; i < _all.Count; i++)
                {
                    FontFileChoice c = _all[i];
                    if (c == null) continue;
                    if (key.Length > 0 && c.FileName.IndexOf(key, StringComparison.OrdinalIgnoreCase) < 0
                        && c.Folder.IndexOf(key, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    ListViewItem it = new ListViewItem(c.FileName);
                    it.SubItems.Add(c.Folder);
                    it.Tag = c;
                    _list.Items.Add(it);
                    if (select == null && string.Equals(c.FileName, _defaultName, StringComparison.OrdinalIgnoreCase))
                        select = it;
                }
                if (select != null)
                {
                    select.Selected = true;
                    try { select.EnsureVisible(); } catch { }
                }
            }
            catch { }
        }

        private bool AcceptFromList()
        {
            if (_list.SelectedItems.Count == 0) return false;
            FontFileChoice c = _list.SelectedItems[0].Tag as FontFileChoice;
            if (c == null || string.IsNullOrWhiteSpace(c.FileName)) return false;
            SelectedFontName = c.FileName;
            return true;
        }

        private bool AcceptFromTypedText()
        {
            string name = (_filter.Text ?? "").Trim().Trim('"');
            if (name.Length == 0) return false;
            SelectedFontName = FontFileIndex.FileNameOnly(name);
            return SelectedFontName.Length > 0;
        }

        private void Browse()
        {
            try
            {
                using (OpenFileDialog d = new OpenFileDialog())
                {
                    d.Title = Text;
                    d.Filter = "字体文件 (*.shx;*.ttf;*.ttc;*.otf)|*.shx;*.ttf;*.ttc;*.otf|SHX 字体 (*.shx)|*.shx|所有文件 (*.*)|*.*";
                    d.FileName = _defaultName;
                    string dir = FontAudit.FindFontsDirForDialog();
                    if (!string.IsNullOrEmpty(dir)) d.InitialDirectory = dir;
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    SelectedFontName = Path.GetFileName(d.FileName);
                    DialogResult = DialogResult.OK;
                }
            }
            catch (Exception ex) { Ui.Warn("打开字体文件失败：" + ex.Message, Text); }
        }
    }
}
