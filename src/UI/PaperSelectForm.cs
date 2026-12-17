using System;
using System.Drawing;
using System.Windows.Forms;

namespace MPlot
{
    /// <summary>选纸张面板的结果类型：标准幅面 / 标准或加长档 / 自定义宽高。</summary>
    public enum PaperPickKind { None, Standard, Extended, Custom }

    public sealed class PaperPick
    {
        public PaperPickKind Kind { get; set; }
        /// <summary>标准档或「或加长」档的基档名：A4/A3/A2/A1/A0。</summary>
        public string BaseName { get; set; }
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }
    }

    /// <summary>
    /// v4.0.12：两列按钮「选择纸张」面板（参照 MSteel 原版，不用下拉翻找、不用打字）：
    ///   左列标准幅面 A4/A3/A2/A1/A0；右列只保留加长幅面「A4加长…A0加长」
    ///   （按图框实测长边自动匹配到 A1+1/4 等具体档位，比例保持原值，不再放大）；
    ///   底部「自定义纸张…」打开宽×高可编辑的小对话框。
    /// 点一下即返回结果；Esc / 取消 / 关闭 = 不改。
    /// </summary>
    public sealed class PaperSelectForm : Form
    {
        private bool _applied, _inChild;
        private readonly double _prefillW, _prefillH;
        public PaperPick Pick { get; private set; }

        private static readonly string[] Bases = { "A4", "A3", "A2", "A1", "A0" };

        public PaperSelectForm(int count, double prefillWmm, double prefillHmm)
        {
            Pick = new PaperPick();
            _prefillW = prefillWmm > 0 ? prefillWmm : 841;
            _prefillH = prefillHmm > 0 ? prefillHmm : 594;

            Text = "选择纸张（应用到选中的 " + Math.Max(1, count) + " 张）";
            Font = Ui.Font9;
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
            ClientSize = new Size(540, 470);
            KeyPreview = true;
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            };

            Label head = new Label
            {
                Dock = DockStyle.Top, Height = 46, Padding = new Padding(12, 8, 12, 4),
                Text = "点一下即选好：左列标准幅面（按基档）；右列只保留加长档，按图框实测自动匹配具体规格（如 A1+1/4 1051×594）。",
                Font = Ui.Font9
            };

            TableLayoutPanel tbl = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6,
                Padding = new Padding(12, 4, 12, 4)
            };
            tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42F));
            tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58F));
            tbl.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
            for (int r = 1; r < 6; r++) tbl.RowStyles.Add(new RowStyle(SizeType.Percent, 20F));

            tbl.Controls.Add(CellLabel("标准幅面"), 0, 0);
            tbl.Controls.Add(CellLabel("加长幅面（自动匹配档位）"), 1, 0);
            for (int i = 0; i < Bases.Length; i++)
            {
                string b = Bases[i];
                Button left = MkButton(b, delegate
                {
                    Pick.Kind = PaperPickKind.Standard;
                    Pick.BaseName = b;
                    _applied = true;
                    DialogResult = DialogResult.OK;
                    Close();
                });
                Button right = MkButton(b + "加长", delegate
                {
                    Pick.Kind = PaperPickKind.Extended;
                    Pick.BaseName = b;
                    _applied = true;
                    DialogResult = DialogResult.OK;
                    Close();
                });
                tbl.Controls.Add(left, 0, i + 1);
                tbl.Controls.Add(right, 1, i + 1);
            }

            Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 96, Padding = new Padding(12, 4, 12, 6) };
            Button custom = new Button
            {
                Text = "自定义纸张…（宽 × 高，可编辑）", Dock = DockStyle.Top, Height = 40,
                FlatStyle = FlatStyle.System, Font = new Font(Ui.Font9.FontFamily, 10f)
            };
            custom.Click += delegate
            {
                _inChild = true;
                try
                {
                    using (PaperSizeForm sf = new PaperSizeForm(_prefillW, _prefillH))
                    {
                        if (sf.ShowDialog(this) == DialogResult.OK)
                        {
                            Pick.Kind = PaperPickKind.Custom;
                            Pick.WidthMm = sf.WidthMm;
                            Pick.HeightMm = sf.HeightMm;
                            _applied = true;
                            DialogResult = DialogResult.OK;
                        }
                    }
                }
                finally { _inChild = false; }
                if (_applied) Close();
            };
            Button cancel = new Button
            {
                Text = "取消（Esc）", Dock = DockStyle.Bottom, Height = 32,
                FlatStyle = FlatStyle.System, Font = Ui.Font9
            };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            bottom.Controls.Add(custom);
            bottom.Controls.Add(cancel);

            Controls.Add(tbl);
            Controls.Add(bottom);
            Controls.Add(head);
            AcceptButton = null;
            CancelButton = cancel;

            // 点面板外部 / 切走焦点 = 取消不改；打开自定义子弹窗时不触发。
            Deactivate += delegate
            {
                if (_applied || _inChild || !Visible) return;
                DialogResult = DialogResult.Cancel;
                Close();
            };
        }

        private static Label CellLabel(string text)
        {
            return new Label
            {
                Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.DimGray, Font = Ui.Font9
            };
        }

        private static Button MkButton(string text, EventHandler click)
        {
            Button b = new Button
            {
                Text = text, Dock = DockStyle.Fill, FlatStyle = FlatStyle.System,
                Font = new Font(Ui.Font9.FontFamily, 10f), Margin = new Padding(4)
            };
            b.Click += click;
            return b;
        }
    }

    /// <summary>
    /// v4.0.10：自定义纸张尺寸小对话框：宽 × 高两个数字框（mm，10~5000，可带小数），
    /// 宽框默认全选可直接打字；确定/取消。非法输入拦截并提示，不应用不崩溃。
    /// </summary>
    public sealed class PaperSizeForm : Form
    {
        private readonly NumericUpDown _w, _h;
        public double WidthMm { get; private set; }
        public double HeightMm { get; private set; }

        public PaperSizeForm(double wmm, double hmm)
        {
            Text = "自定义纸张"; Font = Ui.Font9;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
            ClientSize = new Size(380, 170);
            KeyPreview = true;

            double w = Clamp(wmm), h = Clamp(hmm);
            _w = Ui.N(w, 10, 5000, 2, 110);
            _h = Ui.N(h, 10, 5000, 2, 110);

            Label title = Ui.L("纸张尺寸（mm）：", 0, 340);
            FlowLayoutPanel row = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true,
                Margin = new Padding(0, 4, 0, 4)
            };
            row.Controls.Add(_w);
            Label x = new Label { Text = "×", AutoSize = true, Padding = new Padding(4, 6, 4, 0), Font = Ui.Font9 };
            row.Controls.Add(x);
            row.Controls.Add(_h);

            Label note = new Label
            {
                Text = "宽、高为 10~5000mm 的正数，可带小数（如 700、699.5）。确定后应用到选中行，取消不改。",
                Width = 350, Height = 34, Font = Ui.Font9, ForeColor = Color.DimGray
            };

            FlowLayoutPanel p = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                Padding = new Padding(14, 10, 10, 6), AutoScroll = false
            };
            p.Controls.Add(title);
            p.Controls.Add(row);
            p.Controls.Add(note);

            FlowLayoutPanel b = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(8, 6, 10, 6)
            };
            Button ok = Ui.B("确定", delegate { Accept(); }, 92);
            Button cancel = Ui.B("取消", delegate { DialogResult = DialogResult.Cancel; Close(); }, 92);
            b.Controls.Add(ok);
            b.Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;

            Controls.Add(p);
            Controls.Add(b);

            Shown += delegate
            {
                try { _w.Focus(); _w.Select(0, _w.Text.Length); } catch { }
            };
        }

        private static double Clamp(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v) || v <= 0) return 841;
            if (v < 10) return 10;
            if (v > 5000) return 5000;
            return v;
        }

        private void Accept()
        {
            double w, h;
            if (!double.TryParse((_w.Text ?? "").Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.CurrentCulture, out w)
                || !double.TryParse((_h.Text ?? "").Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.CurrentCulture, out h)
                || double.IsNaN(w) || double.IsNaN(h) || w < 10 || w > 5000 || h < 10 || h > 5000)
            {
                Ui.Warn("纸张宽、高需为 10~5000mm 的正数（可带小数），请检查后再确定。");
                return;
            }
            WidthMm = w;
            HeightMm = h;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
