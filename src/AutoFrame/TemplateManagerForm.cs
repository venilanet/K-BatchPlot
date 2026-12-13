using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;
using FlowDirection = System.Windows.Forms.FlowDirection;

namespace MPlot.AutoFrame
{
    /// <summary>
    /// 模板管理：显示每个图框的实际尺寸/单位/有效绘图区，用户手动校准后保存。
    /// ★ 有效绘图区不能拿标准纸张代替：必须由用户从模板实测或手动填写，Calibrated 才置 true。
    /// </summary>
    internal sealed class TemplateManagerForm : Form
    {
        private readonly AutoFrameConfig _cfg;
        private readonly DataGridView _grid = new DataGridView();
        private readonly Label _tip = new Label();
        private readonly TextBox _folder = new TextBox();
        private readonly int _colCount = 13; // 新增「来源文件」列

        public TemplateManagerForm(Document owner, AutoFrameConfig cfg)
        {
            _cfg = cfg;
            Text = "图框模板管理 - 指定路径 / 单位与有效绘图区校准";
            Font = new System.Drawing.Font("Microsoft YaHei", 9F);
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(1020, 600);
            MinimumSize = new Size(820, 460);

            // 顶部：图框指定路径 + 浏览 + 扫描文件夹导入（用户反馈①：缺少指定路径放图框）
            FlowLayoutPanel top = new FlowLayoutPanel {
                Dock = DockStyle.Top, Height = 46, FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(8, 8, 8, 2), WrapContents = false
            };
            top.Controls.Add(new Label { Text = "图框文件夹：", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
            _folder.Width = 560;
            _folder.Text = string.IsNullOrEmpty(_cfg.TemplateFolder) ? "" : _cfg.TemplateFolder;
            top.Controls.Add(_folder);
            Button browse = new Button { Text = "浏览…", Width = 70, Height = 28 };
            browse.Click += OnBrowseFolder;
            top.Controls.Add(browse);
            Button scan = new Button { Text = "扫描文件夹导入图框", Width = 168, Height = 28 };
            scan.Click += OnScanFolder;
            top.Controls.Add(scan);
            Controls.Add(top);

            string[] cols = { "图框名", "块名", "单位", "外框宽(mm)", "外框高(mm)",
                              "有效宽(mm)", "有效高(mm)", "偏X(mm)", "偏Y(mm)", "标题栏", "允许旋转", "已校准", "来源文件" };
            for (int i = 0; i < cols.Length; i++)
                _grid.Columns.Add("c" + i, cols[i]);
            _grid.Dock = DockStyle.Fill;
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _grid.RowHeadersVisible = false;
            _grid.AllowUserToAddRows = false;
            FillGrid(_cfg.Frames);

            _tip.Dock = DockStyle.Top;
            _tip.Height = 58;
            _tip.Padding = new Padding(10, 8, 10, 0);
            _tip.Text = "图框文件夹放常用图框 .dwg/.dxf，每个文件按模型空间整体外框当作一个图框。"
                      + "\n默认固定 A1-H + 1:100，手动框一个矩形=原地放一个图框；导入的模板需量过有效绘图区才勾选「已校准」。";

            FlowLayoutPanel bottom = new FlowLayoutPanel {
                Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8)
            };
            Button ok = new Button { Text = "保存", Width = 90, Height = 32 };
            ok.Click += OnSave;
            Button cancel = new Button { Text = "取消", Width = 90, Height = 32 };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            bottom.Controls.Add(ok);
            bottom.Controls.Add(cancel);

            Controls.Add(_grid);
            Controls.Add(_tip);
            Controls.Add(bottom);
        }

        /// <summary>保留已有校准数据：按名合并，已存在的模板不重复导入。</summary>
        private void FillGrid(IList<AFFrameSpec> frames)
        {
            _grid.Rows.Clear();
            if (frames == null) return;
            for (int i = 0; i < frames.Count; i++)
            {
                AFFrameSpec f = frames[i];
                _grid.Rows.Add(f.Name, f.BlockName, f.Unit, f.OuterW.ToString("0.#"), f.OuterH.ToString("0.#"),
                    f.ContentW.ToString("0.#"), f.ContentH.ToString("0.#"),
                    f.ContentOffsetX.ToString("0.#"), f.ContentOffsetY.ToString("0.#"),
                    f.HasTitleBlock ? "有" : "无", f.AllowRotate ? "是" : "否", f.Calibrated ? "是" : "否",
                    string.IsNullOrEmpty(f.TemplatePath) ? "" : System.IO.Path.GetFileName(f.TemplatePath));
            }
        }

        private void OnBrowseFolder(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择存放图框 .dwg/.dxf 的文件夹";
                string cur = _folder.Text.Trim();
                if (System.IO.Directory.Exists(cur)) dlg.SelectedPath = cur;
                if (dlg.ShowDialog(this) == DialogResult.OK) _folder.Text = dlg.SelectedPath;
            }
        }

        private void OnScanFolder(object sender, EventArgs e)
        {
            string folder = _folder.Text.Trim();
            if (string.IsNullOrEmpty(folder) || !System.IO.Directory.Exists(folder))
            {
                MessageBox.Show(this, "请先选择存在的图框文件夹。", "模板管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _cfg.TemplateFolder = folder;
            try
            {
                List<AFFrameSpec> imported = FrameTemplateManager.ImportFromFolder(folder, _cfg.ModelUnit);
                if (imported.Count == 0)
                {
                    MessageBox.Show(this, "该文件夹未找到可识别的图框文件。\n每个 .dwg/.dxf 按其模型空间整体外框当作一个图框；"
                        + "\n请确认文件夹里确实有 .dwg/.dxf 且模型空间有图元。详情见 %APPDATA%\\MPlot\\AutoFrame\\auto-frame.log。",
                        "模板管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                // 先落盘当前表格里的编辑（避免导入覆盖用户未保存的校准）
                ReadGridToConfig();
                int added = 0;
                for (int i = 0; i < imported.Count; i++)
                {
                    bool dup = false;
                    for (int k = 0; k < _cfg.Frames.Count; k++)
                    {
                        AFFrameSpec exist = _cfg.Frames[k];
                        if (string.Equals(exist.BlockName, imported[i].BlockName, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(exist.TemplatePath, imported[i].TemplatePath, StringComparison.OrdinalIgnoreCase))
                        { dup = true; break; }
                    }
                    if (!dup) { _cfg.Frames.Add(imported[i]); added++; }
                }
                FillGrid(_cfg.Frames);
                MessageBox.Show(this, "扫描完成：识别 " + imported.Count + " 个候选图框，新增 " + added
                    + " 个。\n请核对尺寸与有效绘图区，量过后再勾选「已校准」并保存。",
                    "模板管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "扫描失败：" + ex.Message, "模板管理", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OnSave(object sender, EventArgs e)
        {
            try
            {
                _cfg.TemplateFolder = _folder.Text.Trim();
                ReadGridToConfig();
                _cfg.Save();
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "保存失败：" + ex.Message, "模板管理", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>把表格当前编辑写回配置（扫描导入前与保存时共用）。</summary>
        private void ReadGridToConfig()
        {
            for (int i = 0; i < _grid.Rows.Count && i < _cfg.Frames.Count; i++)
            {
                DataGridViewRow r = _grid.Rows[i];
                AFFrameSpec f = _cfg.Frames[i];
                f.Name = Str(r, 0, f.Name);
                f.BlockName = Str(r, 1, f.BlockName);
                f.Unit = Str(r, 2, f.Unit);
                f.OuterW = Num(r, 3, f.OuterW);
                f.OuterH = Num(r, 4, f.OuterH);
                f.ContentW = Num(r, 5, f.ContentW);
                f.ContentH = Num(r, 6, f.ContentH);
                f.ContentOffsetX = Num(r, 7, f.ContentOffsetX);
                f.ContentOffsetY = Num(r, 8, f.ContentOffsetY);
                f.HasTitleBlock = Str(r, 9, "无") == "有";
                f.AllowRotate = Str(r, 10, "是") == "是";
                bool cal = Str(r, 11, "否") == "是";
                // 闸门：有效绘图区必须为正且不超过外框，才允许标记已校准
                if (cal && (f.ContentW <= 0 || f.ContentH <= 0 || f.ContentW > f.OuterW || f.ContentH > f.OuterH))
                {
                    MessageBox.Show(this, "图框 " + f.Name + " 的有效绘图区非法（须 >0 且不超过外框），已取消其「已校准」。",
                        "模板管理", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    cal = false;
                }
                f.Calibrated = cal;
            }
        }

        private static string Str(DataGridViewRow r, int c, string fallback)
        {
            if (r.Cells[c].Value == null) return fallback;
            string s = r.Cells[c].Value.ToString().Trim();
            return string.IsNullOrEmpty(s) ? fallback : s;
        }

        private static double Num(DataGridViewRow r, int c, double fallback)
        {
            double d;
            if (r.Cells[c].Value != null && double.TryParse(r.Cells[c].Value.ToString(), out d)) return d;
            return fallback;
        }
    }
}
