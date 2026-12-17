using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Autodesk.AutoCAD.EditorInput;
using MPlot.AutoArrange;
using Extents2d = Autodesk.AutoCAD.DatabaseServices.Extents2d;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    // ================================================================ 控件小工厂 / CAD 交互
    internal static class Ui
    {
        public static readonly Font Font9 = new Font("Microsoft YaHei", 9F);

        /// <summary>
        /// 文本标签。
        /// w &gt; 0     = 固定宽度、单行不换行（用于「图号」「纸张」这类短标题）。
        /// maxWidth &gt; 0 = 自动换行 + 自动撑高，最大宽度卡在 maxWidth（用于长说明）。
        /// 两者都不给 = 完全 AutoSize，长说明会一路拉成一行、溢出压住下面的控件
        /// （2026-12-12 第二轮真机反馈的「高级里压字」就是这么来的）。
        /// 长说明一律走 maxWidth，不要再用「AutoSize 且不设上限」。
        /// </summary>
        public static Label L(string text, int w = 0, int maxWidth = 0)
        {
            Label l = new Label { Text = text, AutoSize = w == 0, Font = Font9, Padding = new Padding(0, 6, 4, 0) };
            if (maxWidth > 0) { l.AutoSize = true; l.MaximumSize = new Size(maxWidth, 0); }
            else if (w > 0) { l.AutoSize = false; l.Width = w; }
            return l;
        }
        /// <summary>
        /// ★ 第五轮：按当前字体与系统 DPI 实测文字宽度，给固定宽标签列用。
        /// 125% 缩放下 9pt 中文实际比 96 DPI 宽三成以上，写死 160px 会截断首字/末字，
        /// 或被同一行的输入框盖住。取所有标签的最大值 + 边距，保证任何一行都放得下。
        /// </summary>
        public static int TextWidth(string text)
        {
            try
            {
                return TextRenderer.MeasureText(text ?? "", Font9, new Size(4096, 64),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            }
            catch { return (text ?? "").Length * 14; }
        }
        public static int LabelColumnWidth(IEnumerable<string> labels, int margin)
        {
            int w = 0;
            foreach (string s in labels) w = Math.Max(w, TextWidth(s));
            return w + margin;
        }

        public static TextBox T(string value, int w = 160)
        {
            return new TextBox { Text = value ?? "", Width = w, Font = Font9 };
        }
        public static CheckBox C(string text, bool v)
        {
            return new CheckBox { Text = text, Checked = v, AutoSize = true, Font = Font9, Padding = new Padding(0, 4, 8, 0) };
        }
        public static ComboBox D(IEnumerable<string> items, int w = 180, int selected = 0)
        {
            ComboBox c = new ComboBox { Width = w, Font = Font9, DropDownStyle = ComboBoxStyle.DropDownList };
            foreach (string s in items) c.Items.Add(s);
            if (c.Items.Count > 0) c.SelectedIndex = Math.Max(0, Math.Min(selected, c.Items.Count - 1));
            return c;
        }
        public static NumericUpDown N(double value, double min, double max, int decimals = 1, int w = 90)
        {
            NumericUpDown n = new NumericUpDown
            {
                Width = w, Font = Font9, DecimalPlaces = decimals,
                Minimum = (decimal)min, Maximum = (decimal)max,
                Increment = decimals == 0 ? 1 : (decimal)Math.Pow(10, -decimals),
                Value = (decimal)Math.Max(min, Math.Min(max, value))
            };
            return n;
        }
        /// <summary>
        /// 按钮。★ 第四轮：w &lt;= 0 时按文字自动宽度 —— 固定宽度在 125% DPI 下会把
        /// 「定位图名/图号」「回图上看编号」截成半个词（真机截图反馈）。
        /// 凡是需要完整文字的按钮一律传 0，不再手工估宽度。
        /// </summary>
        public static Button B(string text, EventHandler click, int w = 100)
        {
            Button b = new Button { Text = text, Height = 30, Font = Font9,
                Padding = new Padding(6, 0, 6, 0) };
            if (w > 0) b.Width = w;
            else { b.AutoSize = true; b.AutoSizeMode = AutoSizeMode.GrowAndShrink; b.MinimumSize = new Size(40, 30); }
            if (click != null) b.Click += click;
            return b;
        }
        public static FlowLayoutPanel Row(params Control[] items)
        {
            FlowLayoutPanel p = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 2, 0, 2), Font = Font9
            };
            foreach (Control c in items) p.Controls.Add(c);
            return p;
        }
        public static GroupBox G(string title)
        {
            return new GroupBox { Text = title, Font = Font9, AutoSize = true, Padding = new Padding(8) };
        }

        /// <summary>
        /// 模态对话框里要回 CAD 点选对象/框选时，必须用 Editor.StartUserInteraction：
        /// 它临时让出 CAD 交互权、结束后自动恢复窗体。直接 Hide/Show 在 ShowDialog 的消息循环里会卡住。
        /// </summary>
        public static IDisposable StartInteraction(Form f)
        {
            try
            {
                Editor ed = AcadUtil.Ed;
                if (ed != null)
                {
                    MethodInfo m = ed.GetType().GetMethod("StartUserInteraction", new[] { typeof(Form) });
                    if (m != null)
                    {
                        object o = m.Invoke(ed, new object[] { f });
                        IDisposable d = o as IDisposable;
                        if (d != null) return d;
                    }
                }
            }
            catch (Exception ex) { Logger.Verbose("StartUserInteraction 不可用，改用 Hide/Show：" + ex.Message); }
            f.Hide();
            return new HideRestore(f);
        }

        private sealed class HideRestore : IDisposable
        {
            private readonly Form _f;
            internal HideRestore(Form f) { _f = f; }
            public void Dispose() { try { _f.Show(); _f.BringToFront(); } catch { } }
        }

        public static void Info(string msg, string title = "K-批量打印")
        { MessageBox.Show(msg, title, MessageBoxButtons.OK, MessageBoxIcon.Information); }
        public static void Warn(string msg, string title = "K-批量打印")
        { MessageBox.Show(msg, title, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    // ================================================================ 进度
    public sealed class ProgressForm : Form
    {
        private readonly Label _msg = Ui.L("准备中…", 0);
        private readonly ProgressBar _bar = new ProgressBar { Width = 480, Height = 20 };
        public bool CancelRequested { get; private set; }

        /// <summary>结果窗里点了「重试失败项」/「重新合并」要再跑一轮时，先把上轮的取消状态清掉。</summary>
        public void ResetCancel() { CancelRequested = false; }

        public ProgressForm(string title)
        {
            Text = title; Font = Ui.Font9;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = false; MaximizeBox = false;
            ClientSize = new Size(520, 130);
            _msg.AutoSize = false; _msg.Width = 490; _msg.Height = 36; _msg.Padding = new Padding(6);
            Button cancel = Ui.B("取消", delegate { CancelRequested = true; }, 90);
            FlowLayoutPanel p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill, Padding = new Padding(12) };
            p.Controls.Add(_msg); p.Controls.Add(_bar); p.Controls.Add(cancel);
            Controls.Add(p);
        }
        public void SetProgress(int cur, int total, string msg)
        {
            _msg.Text = msg ?? "";
            _bar.Maximum = Math.Max(1, total);
            _bar.Value = Math.Min(_bar.Maximum, Math.Max(0, cur));
        }
    }

    // ================================================================ 序号格式
    /// <summary>
    /// ★ 第三轮（参照原版「序号、顺序设置」窗）：序号格式小窗 —— 位数 / 起始值 / 前缀 / 后缀 + 实时示例。
    ///
    /// 为什么单独开小窗而不是塞进清单顶部：原版就是这么分的（清单只放清单，格式另开一个窗）。
    /// 塞在清单顶部会第三次造成"按钮墙压字"，而且这些设置一年改一次，不该占常驻位置。
    /// </summary>
    public sealed class IndexFormatForm : Form
    {
        private readonly NumericUpDown _digits;
        private readonly NumericUpDown _start;
        private readonly TextBox _pre;
        private readonly TextBox _suf;
        private readonly Label _sample;

        public int Digits { get { return (int)_digits.Value; } }
        public int StartValue { get { return (int)_start.Value; } }
        public string Prefix { get { return (_pre.Text ?? "").Trim(); } }
        public string Suffix { get { return (_suf.Text ?? "").Trim(); } }

        public IndexFormatForm(GlobalConfig cfg)
        {
            Text = "序号格式（文件名里的 {序号}）";
            Font = Ui.Font9;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; MaximizeBox = false;
            // 与清单窗一致：按系统 DPI 整体缩放，高分屏不挤压
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            ClientSize = new Size(380, 250);

            _digits = Ui.N(cfg == null ? 2 : cfg.IndexDigits, 1, 6, 0, 70);
            _start = Ui.N(cfg == null ? 1 : cfg.IndexStart, 0, 9999, 0, 70);
            _pre = Ui.T(cfg == null ? "" : (cfg.IndexPrefix ?? ""), 150);
            _suf = Ui.T(cfg == null ? "" : (cfg.IndexSuffix ?? ""), 150);
            _sample = Ui.L("", 0);

            int y = 14;
            Label d = Ui.L("位数", 44); d.Location = new Point(14, y + 3);
            _digits.Location = new Point(60, y);
            Label s = Ui.L("起始", 44); s.Location = new Point(150, y + 3);
            _start.Location = new Point(196, y);
            Controls.Add(d); Controls.Add(_digits); Controls.Add(s); Controls.Add(_start);

            y += 38;
            Label p = Ui.L("前缀", 44); p.Location = new Point(14, y + 3);
            _pre.Location = new Point(60, y);
            Controls.Add(p); Controls.Add(_pre);

            y += 38;
            Label u = Ui.L("后缀", 44); u.Location = new Point(14, y + 3);
            _suf.Location = new Point(60, y);
            Controls.Add(u); Controls.Add(_suf);

            y += 44;
            _sample.Location = new Point(14, y);
            _sample.AutoSize = false;
            _sample.Width = 350;
            _sample.Height = 26;
            Controls.Add(_sample);

            y += 40;
            Button ok = Ui.B("确定", null, 90);
            ok.DialogResult = DialogResult.OK;
            Button cancel = Ui.B("取消", null, 90);
            cancel.DialogResult = DialogResult.Cancel;
            ok.Location = new Point(170, y);
            cancel.Location = new Point(270, y);
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;

            EventHandler upd = delegate { UpdateSample(); };
            _digits.ValueChanged += upd;
            _start.ValueChanged += upd;
            _pre.TextChanged += upd;
            _suf.TextChanged += upd;
            UpdateSample();
        }

        private void UpdateSample()
        {
            string s = "";
            for (int i = 1; i <= 3; i++)
            {
                if (s.Length > 0) s += "    ";
                s += Naming.FormatIndex(i, Digits, StartValue, Prefix, Suffix);
            }
            _sample.Text = "前 3 张的文件名会带：" + s;
        }
    }

    // ================================================================ 结果
    /// <summary>关闭结果窗后调用方要做的事：无 / 只重试失败项 / 只重跑合并。</summary>
    public enum ResultAction { None, RetryFailed, Remerge }

    // ================================================================ 结果
    public sealed class ResultForm : Form
    {
        private readonly BatchResult _r;
        private readonly DataGridView _grid = new DataGridView();
        private readonly ComboBox _filter;
        public ResultAction Action { get; private set; }

        public ResultForm(BatchResult r, string title)
        {
            _r = r;
            Action = ResultAction.None;
            Text = title + " · 结果"; Font = Ui.Font9;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(880, 520);
            MinimizeBox = false;

            Label head = Ui.L("", 0);
            head.AutoSize = false; head.Width = 860; head.Padding = new Padding(10, 8, 10, 0);
            string h = string.Format("成功 {0} 张 / 失败 {1} 张 / 跳过 {2} 张{3}\r\n输出目录：{4}",
                r.Success, r.Failed, r.Skipped, r.Canceled ? "（已取消）" : "", r.OutputDir);
            if (!string.IsNullOrEmpty(r.MergedPath)) h += "\r\nPDF 合集：" + Path.GetFileName(r.MergedPath);
            else if (r.MergeFailed) h += "\r\nPDF 合集：合并失败（单页 PDF 已保留，可点「重新合并」）";
            if (!string.IsNullOrEmpty(r.CsvPath)) h += "　　图纸目录：" + Path.GetFileName(r.CsvPath);
            if (!string.IsNullOrEmpty(r.SummaryFile)) h += "　　结果清单：" + Path.GetFileName(r.SummaryFile);
            head.Text = h;
            // ★ 2026-12-12 真机：标题区行数随内容变（2~4 行），固定 66px 装不下 → 与下面筛选行、表格叠字。
            //   按实际行数算高度（9pt 每行约 18px + 上下留白）。
            head.Height = 18 * (1 + CountLines(h)) + 10;

            _filter = Ui.D(new[] { "全部", "成功", "失败", "已跳过", "待导出" }, 110, 0);
            _filter.SelectedIndexChanged += delegate { ApplyFilter(); };

            FlowLayoutPanel top = new FlowLayoutPanel
            { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Top, AutoSize = false,
              WrapContents = false, Padding = new Padding(0, 0, 0, 2) };
            top.Controls.Add(head);
            top.Controls.Add(Ui.Row(Ui.L("按状态筛选", 80), _filter,
                Ui.L("失败项可点下方「重试失败项」；合集失败可点「重新合并」。", 520)));
            // 高度 = 标题 + 一行筛选（30）+ 边距
            top.Height = head.Height + 40;

            _grid.Dock = DockStyle.Fill;
            _grid.AllowUserToAddRows = false;
            _grid.RowHeadersVisible = false;
            _grid.Font = Ui.Font9;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.ReadOnly = true;
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            _grid.Columns.Add("cNo", "序号"); _grid.Columns["cNo"].Width = 46;
            _grid.Columns.Add("cDn", "图号"); _grid.Columns["cDn"].Width = 130;
            _grid.Columns.Add("cTitle", "图名"); _grid.Columns["cTitle"].Width = 200;
            _grid.Columns.Add("cFile", "文件名"); _grid.Columns["cFile"].Width = 240;
            _grid.Columns.Add("cStatus", "状态"); _grid.Columns["cStatus"].Width = 70;
            _grid.Columns.Add("cErr", "错误信息 / 备注"); _grid.Columns["cErr"].Width = 180;
            FillGrid();

            TextBox warn = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Bottom, Height = 76, Font = Ui.Font9, WordWrap = true
            };
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (string w in r.Warnings) sb.AppendLine("[提示] " + w);
            warn.Text = sb.ToString();

            FlowLayoutPanel bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
            Button retry = Ui.B("重试失败项", delegate { Action = ResultAction.RetryFailed; Close(); }, 120);
            retry.Enabled = r.Failed > 0;
            Button remerge = Ui.B("重新合并", delegate { Action = ResultAction.Remerge; Close(); }, 100);
            remerge.Enabled = r.MergeFailed;
            Button csv = Ui.B("导出CSV结果清单", delegate { ExportResultCsv(); }, 150);
            Button close = Ui.B("关闭", delegate { Close(); });
            Button open = Ui.B("打开输出目录", delegate
            {
                try { if (!string.IsNullOrEmpty(r.OutputDir) && Directory.Exists(r.OutputDir)) Process.Start(r.OutputDir); }
                catch (Exception ex) { Ui.Warn(ex.Message); }
            }, 130);
            Button log = Ui.B("查看日志", delegate
            {
                try { if (File.Exists(Logger.SessionFile)) Process.Start(Logger.SessionFile); }
                catch (Exception ex) { Ui.Warn(ex.Message); }
            });
            bottom.Controls.Add(close); bottom.Controls.Add(csv); bottom.Controls.Add(remerge);
            bottom.Controls.Add(retry); bottom.Controls.Add(open); bottom.Controls.Add(log);
            // ★ 2026-12-12 真机：顺序反了。WinForms 的 Dock 按相反 z 序排布——先加的控件最后停靠。
            //   旧代码最后加 _grid（Dock=Fill），它就最先占满整块客户区，顶部标题和底部按钮全被压在表格底下
            //   （截图里「按状态」下拉与提示文字叠在一起、表格第一行被标题盖住，就是这个原因）。
            Controls.Add(_grid);
            Controls.Add(top);
            Controls.Add(warn);
            Controls.Add(bottom);
        }

        /// <summary>数一段文字里有几处换行（用来算标题区需要几行高）。</summary>
        private static int CountLines(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int n = 0;
            foreach (char c in s) if (c == '\n') n++;
            return n;
        }

        private void FillGrid()
        {
            _grid.Rows.Clear();
            foreach (SheetItem s in _r.Sheets)
            {
                int row = _grid.Rows.Add(
                    s.Index.ToString("00"),
                    s.DrawNo ?? "",
                    s.Title ?? "",
                    Naming.FullFileName(s),
                    SheetStatusNames.Text(s.Status),
                    s.Status == SheetStatus.Failed || s.Status == SheetStatus.Skipped ? (s.Error ?? "") : "");
                DataGridViewRow gr = _grid.Rows[row];
                gr.Tag = s.Status;
                if (s.Status == SheetStatus.Success) gr.Cells[4].Style.ForeColor = Color.Green;
                else if (s.Status == SheetStatus.Failed) gr.Cells[4].Style.ForeColor = Color.Red;
                else if (s.Status == SheetStatus.Skipped) gr.Cells[4].Style.ForeColor = Color.Gray;
            }
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            string f = _filter == null ? "全部" : _filter.Text;
            foreach (DataGridViewRow row in _grid.Rows)
            {
                SheetStatus st = row.Tag is SheetStatus ? (SheetStatus)row.Tag : SheetStatus.Pending;
                bool show = f == "全部"
                    || (f == "成功" && st == SheetStatus.Success)
                    || (f == "失败" && st == SheetStatus.Failed)
                    || (f == "已跳过" && st == SheetStatus.Skipped)
                    || (f == "待导出" && (st == SheetStatus.Pending || st == SheetStatus.Exporting));
                row.Visible = show;
            }
        }

        private void ExportResultCsv()
        {
            SaveFileDialog sfd = new SaveFileDialog
            {
                Filter = "CSV 文件 (*.csv)|*.csv",
                FileName = "导出结果_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".csv"
            };
            if (DialogResult.OK != sfd.ShowDialog(this)) return;
            try
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append("\uFEFF");
                sb.Append("序号,图号,图名,文件名,状态,错误信息,PDF路径\r\n");
                foreach (SheetItem s in _r.Sheets)
                {
                    sb.Append(Csv(s.Index.ToString("00"))).Append(',').Append(Csv(s.DrawNo)).Append(',')
                      .Append(Csv(s.Title)).Append(',').Append(Csv(Naming.FullFileName(s))).Append(',')
                      .Append(Csv(SheetStatusNames.Text(s.Status))).Append(',').Append(Csv(s.Error)).Append(',')
                      .Append(Csv(s.PdfPath)).Append("\r\n");
                }
                File.WriteAllText(sfd.FileName, sb.ToString(), new System.Text.UTF8Encoding(true));
                MessageBox.Show("结果清单已导出：" + sfd.FileName, "导出CSV结果清单", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { Ui.Warn("导出失败：" + ex.Message); }
        }

        private static string Csv(string s)
        {
            string v = (s ?? "").Replace("\"", "\"\"");
            if (v.IndexOf(',') >= 0 || v.IndexOf('"') >= 0 || v.IndexOf('\n') >= 0)
                v = "\"" + v + "\"";
            return v;
        }
    }

    // ================================================================ 单张打印
    public sealed class SinglePlotForm : Form
    {
        private readonly TextBox _stem = Ui.T("", 260);
        private readonly ComboBox _paper;
        private readonly NumericUpDown _w, _h;
        private readonly ComboBox _scale;
        private readonly NumericUpDown _den;
        public bool Confirmed { get; private set; }
        public string FileStem { get { return _stem.Text.Trim(); } }
        public ScaleMode Mode { get; private set; }
        public double ScaleDenominator { get { return (double)_den.Value; } }
        public PaperSpec Paper { get; private set; }

        public SinglePlotForm()
        {
            Text = "单张打印到文件"; Font = Ui.Font9;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog; MinimizeBox = false; MaximizeBox = false;
            ClientSize = new Size(470, 340);

            _stem.Text = "单张图纸_" + DateTime.Now.ToString("yyyyMMdd_HHmm");
            _paper = Ui.D(PaperPresets.Names, 200, 1);
            _paper.SelectedIndexChanged += delegate
            {
                PaperSpec spec = PaperPresets.Get(_paper.Text);
                _w.Value = (decimal)spec.WidthMm; _h.Value = (decimal)spec.HeightMm;
                _w.Enabled = _h.Enabled = spec.IsCustom;
            };
            _w = Ui.N(841, 1, 10000, 1); _h = Ui.N(594, 1, 10000, 1);
            _w.Enabled = _h.Enabled = false;
            _scale = Ui.D(new[] { "自动按图框比例", "布满纸张 (ScaleToFit)", "1:1", "自定义比例" }, 200, 0);
            _den = Ui.N(100, 0.01, 100000, 2);

            FlowLayoutPanel p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill, Padding = new Padding(12) };
            p.Controls.Add(Ui.L("点【确定】后，会在 CAD 里请你框选两角点作为打印窗口。", 440));
            p.Controls.Add(Ui.Row(Ui.L("文件名", 70), _stem));
            p.Controls.Add(Ui.Row(Ui.L("纸张", 70), _paper, Ui.L("宽mm"), _w, Ui.L("高mm"), _h));
            p.Controls.Add(Ui.Row(Ui.L("比例", 70), _scale, Ui.L("1 :"), _den));
            p.Controls.Add(Ui.L("提示：图框在模型里放大画时，选「布满纸张」最省事；", 440));
            p.Controls.Add(Ui.L("      想保持精确出图比例，用「自定义比例」填 1:100 之类。", 440));
            FlowLayoutPanel b = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(6) };
            b.Controls.Add(Ui.B("确定", delegate { Accept(); }));
            b.Controls.Add(Ui.B("取消", delegate { Close(); }));
            Controls.Add(p); Controls.Add(b);
        }

        private void Accept()
        {
            Paper = PaperPresets.Get(_paper.Text);
            if (Paper.IsCustom) { Paper.WidthMm = (double)_w.Value; Paper.HeightMm = (double)_h.Value; }
            switch (_scale.SelectedIndex)
            {
                case 1: Mode = ScaleMode.ScaleToFit; break;
                case 2: Mode = ScaleMode.OneToOne; break;
                case 3: Mode = ScaleMode.Custom; break;
                default: Mode = ScaleMode.AutoFromFrame; break;
            }
            Confirmed = true;
            Close();
        }
    }

    // ================================================================ 打印设置（★第三批：唯一设置入口）
    /// <summary>
    /// ★ 第三批「设置收敛一处 + 删死开关」：
    ///   · 菜单只有「打印设置」一个入口；原来的「其余设置」窗已并入这里，不再有两个窗口写同一份 config.json。
    ///   · 日常区只留三件事：输出位置、四边留白、合集开关 + 合集名；纸张默认跟图框，不用设。
    ///   · 其余全部收进默认折叠的「高级」面板。
    ///   · 死设置已删：整批「打印前预览」开关（用户改不了、UI 从不注册）；
    ///     「默认打印机 / 打印份数」没有对应的命令入口（批打到纸张的命令已下线），不再给控件，
    ///     免得用户改了以为生效。config.json 里的旧字段会被忽略，不影响读取。
    ///   · 互斥联动：勾选「居中打印」时偏移输入框自动禁用（居中时偏移本来就不生效）。
    ///   · 留白软上限：超过 20mm 时给出警告（图纸会明显缩小），但不硬性禁止。
    ///   · 保存失败必须让用户知道：落盘失败时把内存回滚成保存前的值，
    ///     绝不出现「内存已改、磁盘没改」的静默不一致（审计 P1）。
    /// </summary>
    public sealed class SettingsForm : Form
    {
        // ---- 日常 ----
        private readonly TextBox _out, _merged;
        private readonly NumericUpDown _margin;
        private readonly CheckBox _merge;
        private readonly Label _marginWarn;
        // ---- 高级：打印参数 ----
        private readonly ComboBox _dev, _ctb, _colorMode, _scale;
        private readonly CheckBox _styles, _lw, _center, _rot;
        private readonly NumericUpDown _ox, _oy, _num, _den;
        // ---- 高级：输出 / 合并 / 目录 / 命名 ----
        private readonly TextBox _gs, _csv, _prefix, _date;
        private readonly CheckBox _overwrite, _keep, _bg, _csvOn, _table, _askPt, _desc, _autoArrange, _openOut;
        private readonly ComboBox _openPdf;
        private readonly ComboBox _mergeMode, _sort;
        // ---- 增量需求2：自动编排 CAD 预览参数 ----
        private readonly NumericUpDown _pvLineW, _pvTextH, _pvOffset;

        public SettingsForm()
        {
            Text = "打印设置"; Font = Ui.Font9; StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = false;
            // ★ 第五轮：标签列宽按真实字体+DPI 实测，不再猜 160px。
            //   125% 缩写下写死的 160px 把「PDF 打印机」「打印偏移 X/Y」「项目前缀 P」切掉首字/末字。
            //   取所有标签里最长的一条 + 16px 左右边距，任何一行都不会被相邻控件覆盖。
            int lw = Ui.LabelColumnWidth(new[]
            {
                "输出位置", "四边留白 (mm)", "PDF 打印机(PC3)", "打印样式 CTB", "颜色输出",
                "打印偏移 X/Y (mm)", "出图比例", "自定义比例", "分子", "分母",
                "Ghostscript", "合并通道", "排序方式", "CSV 文件名", "字高mm",
                "项目前缀 P", "日期格式 D", "合集文件名",
                "预览红框线宽", "预览图号字高", "标注偏移距离"
            }, 16);
            ClientSize = new Size(Math.Max(760, lw + 560), 720);
            GlobalConfig c = GlobalConfig.Current;

            // ---- 日常控件 ----
            _out = Ui.T(c.OutputDir, 330);
            _merged = Ui.T(c.MergedFileName, 200);
            _merge = Ui.C("导出后合并成一份图纸合集 PDF", c.MergePdf);
            _margin = Ui.N(c.WindowMarginMm, 0, 100, 1);
            _marginWarn = Ui.L("", 0);
            _marginWarn.ForeColor = Color.DarkOrange;
            _margin.ValueChanged += delegate { UpdateMarginWarn(); };
            UpdateMarginWarn();

            // ---- 高级控件：打印参数 ----
            List<string> devices = AcadUtil.GetPlotDevices();
            if (!devices.Contains(c.PlotDevice)) devices.Insert(0, c.PlotDevice);
            _dev = Ui.D(devices, 330, Math.Max(0, devices.IndexOf(c.PlotDevice)));
            List<string> ctbs = AcadUtil.GetPlotStyleSheets();
            if (!ctbs.Contains(c.StyleSheet)) ctbs.Insert(0, c.StyleSheet);
            _ctb = Ui.D(ctbs, 230, Math.Max(0, ctbs.IndexOf(c.StyleSheet)));
            _colorMode = Ui.D(new[] { "按 CTB 自行选择", "彩色（不指定 CTB）", "黑白 monochrome.ctb", "灰度 Grayscale.ctb" },
                              260, (int)c.ColorMode);
            _colorMode.SelectedIndexChanged += delegate
            {
                if (_colorMode.SelectedIndex == 1) SelectCtb("");
                else if (_colorMode.SelectedIndex == 2) SelectCtb("monochrome.ctb");
                else if (_colorMode.SelectedIndex == 3) SelectCtb("Grayscale.ctb");
            };
            _styles = Ui.C("按打印样式打印（CTB 生效）", c.PlotWithPlotStyles);
            _lw = Ui.C("打印线宽", c.PlotWithLineweights);
            _center = Ui.C("居中打印", c.PlotCentered);
            _rot = Ui.C("图框旋转 90° 时自动旋转纸张", c.RotateToBestFit);
            _ox = Ui.N(c.PlotOffsetX, -500, 500, 1); _oy = Ui.N(c.PlotOffsetY, -500, 500, 1);
            _num = Ui.N(c.CustomScaleNumerator, 0.01, 10000, 2);
            _den = Ui.N(c.CustomScaleDenominator, 0.01, 100000, 2);
            // 顺序必须与 ScaleMode 枚举一致：AutoFromFrame / OneToOne / ScaleToFit / Custom
            _scale = Ui.D(new[] { "自动按图框反算比例（推荐）", "强制 1:1", "布满纸张 ScaleToFit", "自定义比例" },
                          260, (int)c.ScaleMode);
            // ★ 互斥联动：居中时偏移不生效，直接禁用，避免「改了没反应」。
            _center.CheckedChanged += delegate { _ox.Enabled = !_center.Checked; _oy.Enabled = !_center.Checked; };
            _ox.Enabled = !_center.Checked; _oy.Enabled = !_center.Checked;

            // ---- 高级控件：输出 / 合并 / 目录 / 命名 ----
            _gs = Ui.T(c.GhostscriptPath, 330);
            _csv = Ui.T(c.CatalogCsvName, 200);
            _prefix = Ui.T(c.ProjectPrefix, 160);
            _date = Ui.T(c.DateFormat, 120);
            _overwrite = Ui.C("同名文件直接覆盖", c.OverwriteExisting);
            _keep = Ui.C("合并后保留单页 PDF（推荐）", c.KeepSinglePdfsAfterMerge);
            _openOut = Ui.C("导出完成后自动打开输出文件夹", c.OpenOutputFolder);
            // ★ v4.0.15：按用户要求撤掉「逐张打开 PDF」入口，只留不打开 / 整批结束打开一次；默认不打开。
            _openPdf = Ui.D(new[]
            {
                "不自动打开 PDF（默认，最快）",
                "整批完成后打开一次（可选）"
            }, 380, c.OpenPdfMode == OpenPdfMode.AfterBatch ? 1 : 0);
            _bg = Ui.C("关闭后台打印（推荐，保证合并前文件已落盘）", c.DisableBackgroundPlot);
            _csvOn = Ui.C("生成图纸目录 CSV（Excel 直接打开）", c.CatalogCsv);
            _table = Ui.C("批打后在图面生成目录（普通直线 + 文字，非 Table）", c.CatalogTable);
            _askPt = Ui.C("生成图面目录时询问左上角插入点", c.TableAskForInsertPoint);
            _desc = Ui.C("目录降序", c.SortDescending);
            _autoArrange = Ui.C("启用自动编排模块（仅控制菜单入口；命令 KB_AutoArrange 仍可用）", c.EnableAutoArrange);
            // 自动编排预览参数（0 = 按图框短边比例自动）
            FramePreviewRenderer.Options pv = FramePreviewRenderer.CurrentOptions;
            _pvLineW = Ui.N(pv.LineWidth, 0, 10000, 2);
            _pvTextH = Ui.N(pv.TextHeight, 0, 10000, 2);
            _pvOffset = Ui.N(pv.Offset, 0, 10000, 2);
            _mergeMode = Ui.D(new[] { "GS 优先（失败切内置合并）", "内置合并优先（零依赖，推荐）", "只用 Ghostscript" },
                              280, (int)c.MergeMode);
            _sort = Ui.D(new[] { "按排序优先级", "按图号（数字感知）", "按布局顺序", "按图框位置（从上到下）" },
                         220, (int)c.SortMode);

            FlowLayoutPanel p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill, Padding = new Padding(12), AutoScroll = true };

            // ---- 日常区：第一次用的人只看这一段 ----
            p.Controls.Add(Ui.L("── 日常（这三项基本够用）──"));
            p.Controls.Add(Ui.Row(Ui.L("输出位置", lw), _out, Ui.B("浏览", delegate { BrowseFolder(_out); }, 0)));
            p.Controls.Add(Ui.L("留空 = 当前 DWG 同目录下的「PDF输出」文件夹", 0, 600));
            p.Controls.Add(Ui.Row(Ui.L("四边留白 (mm)", lw), _margin, _marginWarn));
            p.Controls.Add(Ui.L("纸张默认跟图框：A1 图框就打 A1，这里不用设。留白靠比例缩小实现，图框外框绝不外扩。", 0, 600));
            p.Controls.Add(Ui.Row(_merge, Ui.L("合集文件名"), _merged));
            p.Controls.Add(Ui.L("不用写 .pdf；留空 = 图纸合集.pdf", 0, 600));

            // ---- 高级区：★ 第二轮按用户要求默认展开（原话「高级里面的还是不用隐藏吧」）----
            //   每次打开都默认展开，用户可手动收起；不记忆上次状态，免得收起后再也找不到。
            Button advBtn = Ui.B("收起高级", null, 0);   // ★ 第五轮：按钮按文字实测宽度，不再写死 90
            int contentWidth = Math.Max(720, lw + 520);
            Panel adv = new Panel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Width = contentWidth, Visible = true, Padding = new Padding(0, 4, 0, 0)
            };
            FlowLayoutPanel af = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = contentWidth - 12
            };
            af.Controls.Add(Ui.L("── 打印参数 ──"));
            af.Controls.Add(Ui.Row(Ui.L("PDF 打印机(PC3)", lw), _dev));
            af.Controls.Add(Ui.Row(Ui.L("打印样式 CTB", lw), _ctb));
            af.Controls.Add(Ui.Row(Ui.L("颜色输出", lw), _colorMode, Ui.L("快捷预设，选完可直接改 CTB")));
            af.Controls.Add(Ui.Row(_styles, _lw, _center));
            af.Controls.Add(Ui.Row(Ui.L("打印偏移 X/Y (mm)", lw), _ox, _oy, Ui.L("居中时偏移不生效，已自动禁用")));
            af.Controls.Add(Ui.Row(Ui.L("出图比例", lw), _scale));
            af.Controls.Add(Ui.Row(Ui.L("自定义比例", lw), Ui.L("分子"), _num, Ui.L("分母"), _den));
            af.Controls.Add(Ui.Row(_rot));
            af.Controls.Add(Ui.L("── 输出与合并 ──"));
            af.Controls.Add(Ui.Row(_overwrite, _bg));
            af.Controls.Add(Ui.Row(Ui.L("Ghostscript", lw), _gs, Ui.B("浏览", delegate { BrowseExe(_gs); }, 0),
                                  Ui.B("自动探测", delegate { DetectGs(); }, 0)));
            af.Controls.Add(Ui.Row(Ui.L("合并通道", lw), _mergeMode));
            af.Controls.Add(Ui.Row(_keep));
            af.Controls.Add(Ui.Row(_openOut));
            af.Controls.Add(Ui.Row(Ui.L("自动打开 PDF"), _openPdf));
            af.Controls.Add(Ui.L("没有 GS 也能合并（内置零依赖合并器）；所有通道都失败时单页 PDF 全部保留。", 0, 560));
            af.Controls.Add(Ui.L("── 图纸目录 ──"));
            af.Controls.Add(Ui.Row(Ui.L("排序方式", lw), _sort, _desc));
            af.Controls.Add(Ui.Row(_csvOn, Ui.L("CSV 文件名"), _csv));
            af.Controls.Add(Ui.Row(_table, _askPt));
            af.Controls.Add(Ui.Row(
                Ui.B("目录设置（拾取式：字体/列宽/行高/边框）…", delegate
                {
                    using (CatalogForm cf = new CatalogForm(null, GlobalConfig.Current)) cf.ShowDialog(this);
                }, 0),
                Ui.L("目录推荐用拾取式配置：点图上文字取字型/字高/图层/颜色，增加列时点取列宽行高；在清单里点「生成目录」即按此配置画线+文字并导出同列 CSV。", 0, 600)));
            af.Controls.Add(Ui.L("── 新增模块 ──"));
            af.Controls.Add(Ui.Row(_autoArrange));
            af.Controls.Add(Ui.L("自动编排使用独立窗口和日志；关闭此项会隐藏菜单入口，不改动批量打印功能。", 0, 600));
            af.Controls.Add(Ui.L("── 自动编排 CAD 预览（0 = 按图框短边自动）──"));
            af.Controls.Add(Ui.Row(Ui.L("预览红框线宽", lw), _pvLineW, Ui.L("图形单位，0=短边2.5%")));
            af.Controls.Add(Ui.Row(Ui.L("预览图号字高", lw), _pvTextH, Ui.L("图形单位，0=短边8%")));
            af.Controls.Add(Ui.Row(Ui.L("标注偏移距离", lw), _pvOffset, Ui.L("相对右上角，0=短边4%")));
            af.Controls.Add(Ui.L("── 命名 ──"));
            af.Controls.Add(Ui.Row(Ui.L("项目前缀 P", lw), _prefix, Ui.L("日期格式 D"), _date));
            af.Controls.Add(Ui.L("── 辅助 ──"));
            af.Controls.Add(Ui.Row(
                Ui.B("辅助功能…", delegate { using (ToolsForm t = new ToolsForm()) t.ShowDialog(this); }, 120),
                Ui.B("刷新设备列表", delegate { PaperMatcher.InvalidateCache(); Ui.Info("已刷新，重开本窗口生效"); }, 120)));
            adv.Controls.Add(af);

            advBtn.Click += delegate
            {
                adv.Visible = !adv.Visible;
                advBtn.Text = adv.Visible ? "收起高级" : "展开高级";
            };
            p.Controls.Add(Ui.Row(advBtn, Ui.L("打印机、CTB、比例、合并通道、目录、命名等不常用设置在这里。", 0, 400)));
            p.Controls.Add(adv);

            FlowLayoutPanel b = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(6) };
            b.Controls.Add(Ui.B("保存", delegate { Save(); }));
            b.Controls.Add(Ui.B("取消", delegate { Close(); }));
            Controls.Add(p); Controls.Add(b);
            // 用户拉宽/缩窄窗口时两栏内容跟着变，右侧不再留固定 580px 的灰色空区。
            Resize += delegate
            {
                try
                {
                    int w = Math.Max(lw + 520, ClientSize.Width - 40);
                    adv.Width = w;
                    af.Width = w - 12;
                }
                catch { }
            };
        }

        /// <summary>留白软上限提示：超过 20mm 图纸会明显缩小，提醒但不禁止。</summary>
        private void UpdateMarginWarn()
        {
            double v = (double)_margin.Value;
            if (v > 20) _marginWarn.Text = "留白偏大（>20mm），图纸会明显缩小";
            else if (v <= 0) _marginWarn.Text = "0 = 贴边，图框线可能落到不可打印区";
            else _marginWarn.Text = "";
        }

        private void SelectCtb(string name)
        {
            for (int i = 0; i < _ctb.Items.Count; i++)
                if (string.Equals(_ctb.Items[i].ToString(), name, StringComparison.OrdinalIgnoreCase))
                { _ctb.SelectedIndex = i; return; }
            if (name == "") { _ctb.Text = ""; return; }
            _ctb.Items.Insert(0, name); _ctb.SelectedIndex = 0;
        }

        private void BrowseFolder(TextBox t)
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
                if (d.ShowDialog() == DialogResult.OK) t.Text = d.SelectedPath;
        }

        private void BrowseExe(TextBox t)
        {
            using (OpenFileDialog d = new OpenFileDialog { Filter = "gswin64c.exe|gswin64c.exe;gswin32c.exe|所有 EXE|*.exe" })
                if (d.ShowDialog() == DialogResult.OK) t.Text = d.FileName;
        }

        private void DetectGs()
        {
            string p = PdfMerger.FindGhostscript(GlobalConfig.Current);
            if (string.IsNullOrEmpty(p)) Ui.Warn("没找到 Ghostscript，可手动指定，或直接使用内置合并通道。");
            else { _gs.Text = p; Ui.Info("已找到：" + p); }
        }

        private void Save()
        {
            GlobalConfig c = GlobalConfig.Current;
            bool autoArrangeWasEnabled = c.EnableAutoArrange;
            // 保存前的快照：落盘失败时用它把内存回滚，保证「内存 = 磁盘」。
            string before = "";
            try { before = MiniJson.Stringify(c); } catch { }

            List<string> clamped = new List<string>();
            int colorIdx = Clamp(_colorMode, 0, 3, "颜色输出", clamped);
            int scaleIdx = Clamp(_scale, 0, 3, "出图比例", clamped);
            int mergeIdx = Clamp(_mergeMode, 0, 2, "合并通道", clamped);
            int sortIdx = Clamp(_sort, 0, 3, "排序方式", clamped);

            c.OutputDir = _out.Text.Trim();
            c.MergedFileName = _merged.Text.Trim();
            c.MergePdf = _merge.Checked;
            c.EnableAutoArrange = _autoArrange.Checked;
            c.WindowMarginMm = (double)_margin.Value;

            c.PlotDevice = _dev.Text; c.StyleSheet = _ctb.Text;
            c.ColorMode = (ColorMode)colorIdx;
            c.PlotWithPlotStyles = _styles.Checked; c.PlotWithLineweights = _lw.Checked;
            c.PlotCentered = _center.Checked; c.RotateToBestFit = _rot.Checked;
            c.PlotOffsetX = (double)_ox.Value; c.PlotOffsetY = (double)_oy.Value;
            c.ScaleMode = (ScaleMode)scaleIdx;
            c.CustomScaleNumerator = (double)_num.Value; c.CustomScaleDenominator = (double)_den.Value;
            // ★ DefaultPrinter / PaperCopies 不再从界面写：没有对应的命令入口，给控件只会让人以为改了生效。

            c.GhostscriptPath = _gs.Text.Trim();
            c.MergeMode = (MergeMode)mergeIdx;
            c.OverwriteExisting = _overwrite.Checked; c.KeepSinglePdfsAfterMerge = _keep.Checked;
            c.OpenOutputFolder = _openOut.Checked;
            int openPdfIdx = Math.Max(0, Math.Min(1, _openPdf.SelectedIndex));
            c.OpenPdfMode = openPdfIdx == 1 ? OpenPdfMode.AfterBatch : OpenPdfMode.None;
            c.OpenPdfAfterEach = false; // v4.0.15：旧字段恒 false，彻底取消每张打开
            c.DisableBackgroundPlot = _bg.Checked;
            c.CatalogCsv = _csvOn.Checked; c.CatalogCsvName = _csv.Text.Trim();
            c.CatalogTable = _table.Checked; c.TableAskForInsertPoint = _askPt.Checked;
            c.SortMode = (SortMode)sortIdx; c.SortDescending = _desc.Checked;
            c.ProjectPrefix = _prefix.Text; c.DateFormat = _date.Text.Trim();

            // 自动编排预览参数：独立 JSON，不污染打印配置（增量需求2）
            FramePreviewRenderer.Options pv = FramePreviewRenderer.CurrentOptions;
            pv.LineWidth = (double)_pvLineW.Value;
            pv.TextHeight = (double)_pvTextH.Value;
            pv.Offset = (double)_pvOffset.Value;
            FramePreviewRenderer.SaveOptions();

            try
            {
                c.Save();   // 原子落盘（第二批 ConfigStore：临时文件 + 替换 + .bak）
            }
            catch (Exception ex)
            {
                // ★ 落盘失败：内存回滚成保存前的值，绝不「内存已改、磁盘没改」后静默走人。
                try { GlobalConfig.RestoreFromJson(c, before); } catch { }
                Ui.Warn("设置保存失败，磁盘上的设置没有改动：\r\n" + ex.Message
                        + "\r\n\r\n请检查 %APPDATA%\\MPlot 目录的写入权限后重试。");
                return;
            }
            PaperMatcher.InvalidateCache();
            if (autoArrangeWasEnabled != c.EnableAutoArrange)
            {
                try { MenuBuilder.RebuildMenu(); }
                catch (System.Exception menuError) { MPlot.AutoArrange.AutoArrangeLog.Error("切换菜单入口失败；打印设置已保存", menuError); }
            }
            string msg = "打印设置已保存";
            if (clamped.Count > 0)
                msg += "\r\n\r\n以下下拉项的值不在可选范围内，已按默认值保存：\r\n· " + string.Join("\r\n· ", clamped.ToArray());
            Ui.Info(msg);
            Close();
        }

        /// <summary>下拉索引越界时钳位并记一笔（审计 P1：旧实现钳位后静默写回，用户不知道）。</summary>
        private static int Clamp(ComboBox cb, int lo, int hi, string name, List<string> notes)
        {
            int v = cb.SelectedIndex;
            if (v < lo || v > hi) { notes.Add(name); return lo; }
            return v;
        }
    }

    // ================================================================ 通用型确认清单（★第三批）
    /// <summary>
    /// ★ 第三批「通用型也给确认清单」：旧实现点「通用型」直接开打，用户看不到要打哪些布局，
    /// 空布局会打出空白页、顺序也不按 CAD 标签顺序。现在先按 TabOrder 列出来、默认全勾，
    /// 空布局标出提示，用户取消勾选后再导出。
    /// Enter = 确认导出，Esc = 取消（全插件统一习惯）。
    /// </summary>
    public sealed class GeneralConfirmForm : Form
    {
        private readonly CheckedListBox _list = new CheckedListBox();
        private readonly List<SheetItem> _all;
        private readonly Button _ok;
        public bool Confirmed { get; private set; }
        public List<SheetItem> Selected { get; private set; }

        public GeneralConfirmForm(List<SheetItem> sheets)
        {
            _all = sheets ?? new List<SheetItem>();
            Text = "批打 PDF（按布局）—— 确认清单";
            Font = Ui.Font9;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(640, 460);
            MinimizeBox = false; MaximizeBox = false;

            Label hint = Ui.L("下面是当前 DWG 的全部布局，已按 CAD 标签顺序排列。取消勾选不想打的；标了「空布局」的打出来是空白页。", 0);
            hint.AutoSize = true;
            hint.MaximumSize = new Size(610, 0);

            _list.Dock = DockStyle.Fill;
            _list.Font = Ui.Font9;
            _list.CheckOnClick = true;
            for (int i = 0; i < _all.Count; i++)
            {
                SheetItem sh = _all[i];
                string txt = (i + 1).ToString("00") + "  " + (sh.LayoutName ?? "")
                             + (string.IsNullOrEmpty(sh.MetaSource) ? "" : "   [" + sh.MetaSource + "]");
                _list.Items.Add(txt, true);
            }
            // ItemCheck 触发时 CheckedItems 还没更新，按 e.NewValue 手工修正计数
            _list.ItemCheck += delegate(object s2, ItemCheckEventArgs e)
            {
                int n = _list.CheckedItems.Count + (e.NewValue == CheckState.Checked ? 1 : -1);
                UpdateOk(n);
            };

            _ok = Ui.B("导出 PDF (0 张)", delegate { Confirm(); }, 170);
            FlowLayoutPanel b = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
            b.Controls.Add(_ok);
            b.Controls.Add(Ui.B("取消", delegate { Close(); }, 90));

            Panel top = new Panel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10, 8, 10, 4) };
            top.Controls.Add(hint);

            Controls.Add(_list);
            Controls.Add(top);
            Controls.Add(b);

            // ★ Enter = 确认导出，Esc = 取消（全插件统一，不许例外）
            AcceptButton = _ok;
            KeyPreview = true;
            KeyDown += delegate(object s3, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { Confirmed = false; Close(); e.Handled = true; }
            };
            UpdateOk(_all.Count);
        }

        private void UpdateOk(int n)
        {
            if (n < 0) n = 0;
            _ok.Text = "导出 PDF (" + n + " 张)";
            _ok.Enabled = n > 0;
        }

        private void Confirm()
        {
            Selected = new List<SheetItem>();
            for (int i = 0; i < _list.Items.Count && i < _all.Count; i++)
                if (_list.GetItemChecked(i)) Selected.Add(_all[i]);
            // 取消勾选后重排序号与文件名，不能跳号
            for (int i = 0; i < Selected.Count; i++)
            {
                Selected[i].Index = i + 1;
                Selected[i].Seq = i + 1;
                Selected[i].FileStem = AcadUtil.SafeFileName(Selected[i].LayoutName ?? ("布局" + (i + 1)));
            }
            Confirmed = Selected.Count > 0;
            Close();
        }
    }

    // ================================================================ 辅助功能
    public sealed class ToolsForm : Form
    {
        private readonly TextBox _out = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both,
            Width = 540, Height = 300, Font = new Font("Consolas", 9F), WordWrap = false
        };

        public ToolsForm()
        {
            Text = "辅助功能"; Font = Ui.Font9; StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(590, 450); MinimizeBox = false;
            FlowLayoutPanel p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill, Padding = new Padding(10), AutoScroll = true };
            p.Controls.Add(Ui.Row(
                Ui.B("检查未录入图框", delegate { CheckUnmatched(); }, 130),
                Ui.B("预演文件名", delegate { PreviewNames(); }, 110),
                Ui.B("导出完整明细", delegate { ExportDetail(); }, 120)));
            p.Controls.Add(Ui.Row(
                Ui.B("重建菜单", delegate { MenuBuilder.RebuildMenu(); Ui.Info("菜单已尝试重建"); }, 100),
                Ui.B("打开配置目录", delegate { OpenDir(); }, 120),
                Ui.B("查看日志", delegate { OpenLog(); }, 100)));
            p.Controls.Add(Ui.Row(
                Ui.B("刷新设备/纸张缓存", delegate { PaperMatcher.InvalidateCache(); Ui.Info("已刷新"); }, 160),
                Ui.B("清理临时响应文件", delegate { CleanTemp(); }, 150)));
            p.Controls.Add(Ui.L("说明：以上操作均为只读取/只生成本地文件，不会删除任何 PDF 或图纸对象。", 0, 550));
            p.Controls.Add(_out);
            Controls.Add(p);
        }

        private void CheckUnmatched()
        {
            var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
            if (doc == null) { Ui.Warn("请先打开 DWG"); return; }
            ScanResult r = FrameScanner.Scan(doc.Database, FrameLibrary.Load(), GlobalConfig.Current);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.AppendLine("已录入图框匹配到 " + r.Sheets.Count + " 张");
            sb.AppendLine("未录入的图框块（" + r.UnmatchedBlockNames.Count + " 种）：");
            foreach (string s in r.UnmatchedBlockNames) sb.AppendLine("  " + s);
            foreach (string w in r.Warnings) sb.AppendLine("[提示] " + w);
            _out.Text = sb.ToString();
        }

        private void PreviewNames()
        {
            var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
            if (doc == null) { Ui.Warn("请先打开 DWG"); return; }
            GlobalConfig cfg = GlobalConfig.Current;
            ScanResult r = FrameScanner.Scan(doc.Database, FrameLibrary.Load(), cfg);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.AppendLine("序号  图号        图名                  PDF 文件名                        信息来源");
            foreach (SheetItem s in r.Sheets)
                sb.AppendLine(s.Index.ToString("00") + "    " + Pad(s.DrawNo, 11) + Pad(s.Title, 20)
                    + Pad((s.FileStem ?? "") + ".pdf", 32) + (s.MetaSource ?? ""));
            sb.AppendLine("\r\n共 " + r.Sheets.Count + " 张；这一步只扫描和命名，不打印、不写 PDF。");
            _out.Text = sb.ToString();
        }
        private static string Pad(string s, int n)
        {
            s = s ?? ""; return s.Length >= n ? s.Substring(0, n) : s + new string(' ', n - s.Length);
        }

        private void ExportDetail()
        {
            var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
            if (doc == null) { Ui.Warn("请先打开 DWG"); return; }
            ScanResult r = FrameScanner.Scan(doc.Database, FrameLibrary.Load(), GlobalConfig.Current);
            string path = Path.Combine(GlobalConfig.Current.EffectiveOutputDir(doc.Name), "批打明细.csv");
            if (!Directory.Exists(Path.GetDirectoryName(path))) Directory.CreateDirectory(Path.GetDirectoryName(path));
            bool ok = Catalog.WriteDetailCsv(r.Sheets, path);
            _out.Text = ok ? "明细已导出：" + path : "导出失败，详见日志";
        }

        private void OpenDir()
        { try { Process.Start(FrameLibrary.EnsureDir()); } catch (Exception ex) { Ui.Warn(ex.Message); } }
        private void OpenLog()
        { try { if (File.Exists(Logger.SessionFile)) Process.Start(Logger.SessionFile); } catch (Exception ex) { Ui.Warn(ex.Message); } }

        /// <summary>只列出，不删除；删除必须用户自己确认（本插件不擅自删用户文件）。</summary>
        private void CleanTemp()
        {
            string[] files = Directory.GetFiles(Path.GetTempPath(), "mplot_gs_*.rsp");
            _out.Text = "GS 临时响应文件 " + files.Length + " 个（未删除）：\r\n"
                + string.Join("\r\n", files) + "\r\n\r\n确认要删的话，请到 " + Path.GetTempPath() + " 手动清理。";
        }
    }

    // ================================================================ 说明窗口
    public sealed class InfoForm : Form
    {
        // 不叫 Show：避免与 Form.Show() 同名产生隐藏警告
        public static void ShowInfo(string title, string text, bool showCommands = false)
        {
            using (InfoForm f = new InfoForm(title, text, showCommands)) f.ShowDialog();
        }
        private InfoForm(string title, string text, bool showCommands)
        {
            Text = title; Font = Ui.Font9; StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(650, 500); MinimizeBox = false;
            TextBox tb = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both,
                Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei", 10F), Text = text
            };
            FlowLayoutPanel b = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
            b.Controls.Add(Ui.B("关闭", delegate { Close(); }));
            if (showCommands)
                b.Controls.Add(Ui.B("查看全部命令", delegate { Ui.Info(MenuBuilder.CommandListText()); }, 130));
            Controls.Add(tb); Controls.Add(b);
        }
    }

    // ================================================================ 纸张编辑
    public sealed class PaperEditForm : Form
    {
        private readonly ComboBox _preset;
        private readonly NumericUpDown _w, _h;
        public PaperSpec Result { get; private set; }

        public PaperEditForm(PaperSpec current)
        {
            Text = "对应纸张"; Font = Ui.Font9; StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog; MinimizeBox = false; MaximizeBox = false;
            ClientSize = new Size(420, 200);
            PaperSpec c = current ?? PaperPresets.Get("A1");
            _preset = Ui.D(PaperPresets.Names, 200, Math.Max(0, Array.IndexOf(PaperPresets.Names, c.Preset ?? "A1")));
            _w = Ui.N(c.WidthMm, 1, 10000, 1); _h = Ui.N(c.HeightMm, 1, 10000, 1);
            _w.Enabled = _h.Enabled = c.IsCustom;
            _preset.SelectedIndexChanged += delegate
            {
                PaperSpec spec = PaperPresets.Get(_preset.Text);
                _w.Value = (decimal)spec.WidthMm; _h.Value = (decimal)spec.HeightMm;
                _w.Enabled = _h.Enabled = spec.IsCustom;
            };
            FlowLayoutPanel p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill, Padding = new Padding(12) };
            p.Controls.Add(Ui.Row(Ui.L("规格", 70), _preset));
            p.Controls.Add(Ui.Row(Ui.L("宽 mm", 70), _w, Ui.L("高 mm"), _h));
            p.Controls.Add(Ui.L("加长规格按 GB/T 14689：沿长边按短边 1/4 递增。", 0, 380));
            p.Controls.Add(Ui.L("自定义/加长幅面若 PC3 里没有对应纸：用更大的介质打印，落盘后把 PDF 页面框居中裁到目标尺寸（±2mm 校验），留白靠比例缩小实现。", 0, 380));
            FlowLayoutPanel b = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(6) };
            b.Controls.Add(Ui.B("确定", delegate { Accept(); }));
            b.Controls.Add(Ui.B("取消", delegate { Close(); }));
            Controls.Add(p); Controls.Add(b);
        }
        private void Accept()
        {
            Result = PaperPresets.Get(_preset.Text);
            Result.WidthMm = (double)_w.Value; Result.HeightMm = (double)_h.Value;
            DialogResult = DialogResult.OK; Close();
        }
    }

    // ★ 2026-12-12 审计 P0-9 / P0-14：整批预览窗（PrintPreviewForm）与单张图片预览窗
    //   （SingleSheetPreviewForm）已删除，不再留半死不活的死代码：
    //   · P0-9：旧预览用 PickPreviewMedia 只比宽高比挑图片介质，预览与导出必然可能脱节；
    //     设备探测还是大小写敏感的 Contains，自建 PC3 / 物理打印机名含 PNG 会被误选。
    //   · P0-14：旧预览生成期间确认/取消/重生成按钮全部可用（DoEvents 重入）——
    //     生成途中点确认，未生成的失败张不进警告直接导出；点取消关窗后循环还在往已关窗体加缩略图。
    //   用户已确认走「一键到确认清单 → 看一眼 → 导出 PDF」三步流程，整批预览不再恢复。
    //   清单行「预览」改为直接出 PDF（Plotter.RenderPreviewPdf，复用真实导出链路），
    //   预览所见 = 导出所得，不再有第二套介质/比例逻辑。

    // ================================================================ 手动框选批量打印
    /// <summary>
    /// 手动框选模式：用户可连续框选任意多个矩形范围，每个范围一张 PDF。
    /// 图号/图名自动从框选区域读（可编辑补填），纸张默认 A3。
    /// 通用型 / 图框型两个入口共用本窗口。
    /// </summary>
    public sealed class ManualPickForm : Form
    {
        private readonly ComboBox _paper;
        private readonly NumericUpDown _w, _h;
        private readonly DataGridView _grid = new DataGridView();
        private readonly Label _hint = Ui.L("还没框选。点【在图上框选范围】后可连续框多个，回车结束。", 700);
        private readonly List<ManualPickItem> _items = new List<ManualPickItem>();
        private readonly List<Extents2d> _rects = new List<Extents2d>();
        private readonly GlobalConfig _cfg = GlobalConfig.Current;
        private readonly FlowLayoutPanel _thumbs = new FlowLayoutPanel
        { FlowDirection = FlowDirection.LeftToRight, Dock = DockStyle.Bottom, Height = 132,
          AutoScroll = true, Padding = new Padding(6), WrapContents = false };
        private readonly Label _thumbTip = Ui.L("缩略图：框选后自动生成，点图可放大（失败不影响出图）", 460);
        private readonly CheckBox _mergePdf;
        private readonly TextBox _mergedName;

        public bool PrintRequested { get; private set; }
        public PaperSpec Paper { get; private set; }
        public List<ManualPickItem> Items { get { return _items; } }
        /// <summary>手动框选页的合并选项，确认打印后写回配置再走统一打印流水线。</summary>
        public bool MergePdf { get { return _mergePdf != null && _mergePdf.Checked; } }
        public string MergedFileName { get { return _mergedName == null ? "图纸合集.pdf" : Naming.NormalizeMergedFileName(_mergedName.Text); } }

        public ManualPickForm()
        {
            Text = "手动框选批量打印"; Font = Ui.Font9;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(860, 600); MinimumSize = new Size(720, 500);

            _paper = Ui.D(PaperPresets.Names, 200, PaperPresets.Names.Contains("A3") ? 3 : 0);
            _paper.SelectedIndexChanged += delegate
            {
                PaperSpec spec = PaperPresets.Get(_paper.Text);
                _w.Value = (decimal)Math.Min(10000, Math.Max(1, spec.WidthMm));
                _h.Value = (decimal)Math.Min(10000, Math.Max(1, spec.HeightMm));
                _w.Enabled = _h.Enabled = spec.IsCustom;
            };
            _w = Ui.N(420, 1, 10000, 1); _h = Ui.N(297, 1, 10000, 1);
            _w.Enabled = _h.Enabled = false;
            _mergePdf = Ui.C("合并导出为一个 PDF", _cfg.MergePdf);
            _mergedName = Ui.T(_cfg.MergedFileName, 220);

            _grid.Dock = DockStyle.Fill;
            _grid.AllowUserToAddRows = false; _grid.RowHeadersVisible = false;
            _grid.Font = Ui.Font9; _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _grid.Columns.Add("colNo", "序号");
            _grid.Columns.Add("colDn", "图号 (A)");
            _grid.Columns.Add("colTitle", "图名 (C)");
            _grid.Columns.Add("colRev", "版次 (B)");
            _grid.Columns.Add("colSize", "范围尺寸mm");
            _grid.Columns.Add("colSrc", "来源");
            _grid.Width = 820; _grid.Height = 380;
            _grid.CellEndEdit += delegate(object s, DataGridViewCellEventArgs e) { SyncRow(e.RowIndex); };

            FlowLayoutPanel p = new FlowLayoutPanel
            { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(10) };
            p.Controls.Add(Ui.L("① 选纸张（默认 A3）与比例后，点【在图上框选范围】。可连续框多个，每个回车确认一个，全部框完再按回车结束；框完会显示红框+顺序数字，点【图面编号】可回图上核对。", 0, 820));
            p.Controls.Add(Ui.Row(Ui.L("纸张", 60), _paper, Ui.L("宽mm"), _w, Ui.L("高mm"), _h,
                                  Ui.L("比例"), Ui.L(ScaleLabel(), 220)));
            p.Controls.Add(Ui.Row(Ui.B("在图上框选范围（可连续）", delegate { PickRanges(); }, 220),
                                  Ui.B("删除选中", delegate { DeleteSelected(); }, 100),
                                  Ui.B("清空", delegate { ClearAll(); }, 80),
                                  Ui.B("图面编号", delegate { ShowOrderMarks(); }, 96),
                                  Ui.B("清编号", delegate { SheetOrderOverlay.Clear(); }, 76)));
            p.Controls.Add(_hint);
            p.Controls.Add(_grid);

            // ★ 底部两行用固定高度 Panel + 明确 Dock：AutoSize 的 RightToLeft 嵌套会把按钮裁掉
            //   （2026-12-12 真机反馈「确认打印按键都没有见到」的同一类根因）。
            Panel b = new Panel { Dock = DockStyle.Bottom, Height = 78, Padding = new Padding(8, 4, 8, 6) };
            FlowLayoutPanel btnRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Right, Width = 220, FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false, AutoSize = false, Padding = new Padding(0, 4, 0, 0)
            };
            btnRow.Controls.Add(Ui.B("开始打印", delegate { Print(); }, 110));
            btnRow.Controls.Add(Ui.B("取消", delegate { Close(); }, 90));
            b.Controls.Add(btnRow);

            FlowLayoutPanel mergeRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, Height = 32, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false, AutoSize = false
            };
            mergeRow.Controls.Add(_mergePdf);
            mergeRow.Controls.Add(Ui.L("合集文件名", 76));
            mergeRow.Controls.Add(_mergedName);
            mergeRow.Controls.Add(Ui.L("留空 = 图纸合集.pdf；确认后写回打印设置", 260));
            b.Controls.Add(mergeRow);
            Controls.Add(p); Controls.Add(_thumbs); Controls.Add(b);
            Paper = PaperPresets.Get("A3");
        }

        private string ScaleLabel()
        {
            if (_cfg.ScaleMode == ScaleMode.Custom)
                return "1:" + (_cfg.CustomScaleDenominator > 0 ? _cfg.CustomScaleDenominator.ToString("0.##") : "100");
            if (_cfg.ScaleMode == ScaleMode.OneToOne) return "1:1";
            if (_cfg.ScaleMode == ScaleMode.ScaleToFit) return "布满纸张";
            return "自动按范围反算（推荐）";
        }

        private void PickRanges()
        {
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { Ui.Warn("请先打开 DWG"); return; }
            List<Extents2d> got;
            using (Ui.StartInteraction(this))
            {
                AcadUtil.Say("开始框选打印范围：\n"
                    + "  · 依次点「第一角点 → 第二角点」框一个范围\n"
                    + "  · 框完一个可继续框下一个；框完后图上会标出红色框 + 居中大数字\n"
                    + "  · 全部框完，在第一角点处直接按回车结束");
                got = AcadUtil.PickRegionsWcs(
                    "框选第 " + (_rects.Count + 1) + " 个范围 · 第一角点（回车=结束）: ",
                    "框选下一范围 · 第一角点（回车=结束）: ", true);
            }
            if (got == null || got.Count == 0) { _hint.Text = "本次没有框选到范围（已取消）。"; return; }
            // ★ 第十三轮（检查报告 P3）：这里原来调 HighlightRegions 把框到的实体设成虚线高亮，
            //   和扫描路径的「只要红框、不要高亮」不一致（用户明确要求过）。
            //   现在两条路径统一：框完直接画 Transient 红框 + 顺序编号，高亮一律不设。
            double mmPer = AcadUtil.MmPerUnit(doc.Database);
            foreach (Extents2d r in got)
            {
                ManualPickItem it = new ManualPickItem { WindowWcs = r, MetaSource = "手动框选" };
                // 从框选区域读图号 / 图名；读不到就留空，用户在表格里补填
                it.DrawNo = AttrReader.ReadRegionValue(r, "drawno");
                it.Title = AttrReader.ReadRegionValue(r, "title");
                _rects.Add(r); _items.Add(it);
            }
            RefreshGrid();
            RefreshThumbs();
            SheetOrderOverlay.ShowManual(_items);
            _hint.Text = "已框选 " + _items.Count + " 个范围，图上已标红色顺序编号。图号/图名自动读到的可直接改；读不到的请双击单元格补填。";
        }

        /// <summary>为已框选范围生成缩略图并显示在一排；生成失败只跳过，不影响出图。</summary>
        private void RefreshThumbs()
        {
            _thumbs.Controls.Clear();
            if (_rects.Count == 0) return;
            List<string> pngs = new List<string>();
            try { pngs = ThumbnailMaker.Generate(_rects); }
            catch (Exception ex) { Logger.Verbose("缩略图生成异常：" + ex.Message); }

            for (int i = 0; i < _rects.Count; i++)
            {
                string png = i < pngs.Count ? pngs[i] : "";
                if (string.IsNullOrEmpty(png) || !File.Exists(png))
                {
                    _thumbs.Controls.Add(Ui.L("第" + (i + 1) + "张\n(预览失败)", 92));
                    continue;
                }
                PictureBox box = new PictureBox
                {
                    Width = 104, Height = 92, SizeMode = PictureBoxSizeMode.Zoom,
                    BorderStyle = BorderStyle.FixedSingle, Cursor = Cursors.Hand, Tag = png
                };
                try
                {
                    // 用副本载入，避免锁定文件导致下次覆盖失败
                    using (FileStream fs = new FileStream(png, FileMode.Open, FileAccess.Read))
                        box.Image = Image.FromStream(fs);
                }
                catch { }
                box.Click += delegate(object s, EventArgs e)
                {
                    PictureBox me = s as PictureBox;
                    if (me == null || me.Tag == null) return;
                    ShowBigImage(me.Tag.ToString());
                };
                _thumbs.Controls.Add(box);
            }
        }

        private static void ShowBigImage(string png)
        {
            if (string.IsNullOrEmpty(png) || !File.Exists(png)) return;
            Form f = new Form
            {
                Text = "图框预览", Font = Ui.Font9, StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(900, 700)
            };
            PictureBox pic = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
            try
            {
                using (FileStream fs = new FileStream(png, FileMode.Open, FileAccess.Read))
                    pic.Image = Image.FromStream(fs);
            }
            catch { }
            f.Controls.Add(pic);
            using (f) f.ShowDialog();
        }

        private void RefreshGrid()
        {
            _grid.Rows.Clear();
            double mmPer = AcadUtil.MmPerUnit(AcadUtil.Db);
            for (int i = 0; i < _items.Count; i++)
            {
                ManualPickItem it = _items[i];
                double w = (it.WindowWcs.MaxPoint.X - it.WindowWcs.MinPoint.X) * mmPer;
                double h = (it.WindowWcs.MaxPoint.Y - it.WindowWcs.MinPoint.Y) * mmPer;
                _grid.Rows.Add((i + 1).ToString(), it.DrawNo, it.Title, it.Rev,
                               w.ToString("0") + "×" + h.ToString("0"), it.MetaSource);
            }
            SheetOrderOverlay.RefreshManualIfVisible(_items);
        }

        private void SyncRow(int row)
        {
            if (row < 0 || row >= _items.Count || _grid.Rows.Count <= row) return;
            DataGridViewRow gr = _grid.Rows[row];
            ManualPickItem it = _items[row];
            it.DrawNo = Cell(gr, 1); it.Title = Cell(gr, 2); it.Rev = Cell(gr, 3);
        }
        private static string Cell(DataGridViewRow r, int c)
        {
            return r.Cells[c].Value == null ? "" : r.Cells[c].Value.ToString().Trim();
        }

        private void DeleteSelected()
        {
            if (_grid.SelectedRows.Count == 0) { Ui.Warn("请先选中一行"); return; }
            for (int i = _grid.SelectedRows.Count - 1; i >= 0; i--)
            {
                int idx = _grid.SelectedRows[i].Index;
                if (idx >= 0 && idx < _items.Count) { _items.RemoveAt(idx); _rects.RemoveAt(idx); }
            }
            RefreshGrid(); RefreshThumbs();
        }
        private void ClearAll()
        {
            _items.Clear(); _rects.Clear(); RefreshGrid(); RefreshThumbs();
            _hint.Text = "已清空。点【在图上框选范围】重新框选。";
        }

        /// <summary>把手动框选的范围按清单顺序画成红框+大数字，回图上核对漏框/漏打。</summary>
        private void ShowOrderMarks()
        {
            if (_rects.Count == 0) { Ui.Warn("还没框选任何范围"); return; }
            if (AcadUtil.Ed == null) { Ui.Warn("没有打开的图纸"); return; }
            SheetOrderOverlay.ShowManual(_items);
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (Extents2d r in _rects)
            {
                x0 = Math.Min(x0, Math.Min(r.MinPoint.X, r.MaxPoint.X));
                y0 = Math.Min(y0, Math.Min(r.MinPoint.Y, r.MaxPoint.Y));
                x1 = Math.Max(x1, Math.Max(r.MinPoint.X, r.MaxPoint.X));
                y1 = Math.Max(y1, Math.Max(r.MinPoint.Y, r.MaxPoint.Y));
            }
            if (x1 > x0 && y1 > y0)
            {
                double mx = (x1 - x0) * 0.05, my = (y1 - y0) * 0.05;
                using (Ui.StartInteraction(this))
                {
                    AcadUtil.ZoomToRect(new Extents2d(x0 - mx, y0 - my, x1 + mx, y1 + my));
                    AcadUtil.Say("图面编号：" + _items.Count + " 个范围，红色框内数字=打印顺序；按回车返回清单");
                    PromptStringOptions pso = new PromptStringOptions("\n图面编号已显示，可平移/缩放查看，按回车返回清单: ");
                    pso.AllowSpaces = true;
                    try { AcadUtil.Ed.GetString(pso); }
                    catch (Exception ex) { Logger.Verbose("编号查看返回失败：" + ex.Message); }
                }
            }
        }

        private void Print()
        {
            for (int i = 0; i < _items.Count; i++) SyncRow(i);
            if (_items.Count == 0) { Ui.Warn("还没框选任何范围"); return; }
            Paper = PaperPresets.Get(_paper.Text);
            if (Paper.IsCustom) { Paper.WidthMm = (double)_w.Value; Paper.HeightMm = (double)_h.Value; }
            // 核对用的红框/数字绝不进 PDF：确认打印前先擦掉（图层本身也已设成不打印）
            SheetOrderOverlay.Clear();
            PrintRequested = true;
            Close();
        }
    }
}
