using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;
using FlowDirection = System.Windows.Forms.FlowDirection;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot.AutoFrame
{
    /// <summary>
    /// K-BatchPlot V2 自动套图框独立窗口。
    /// 五区：A识别设置 / B图框设置 / C出图比例 / D排版设置 / E操作按钮 + 任务列表。
    /// ★ 所有 CAD 交互前用 Ui.StartInteraction(this)，保证 CAD 聚焦与重绘。
    /// ★ 全程绑定采集图 _owner，绝不写活动图。
    /// </summary>
    internal sealed partial class AutoFrameForm : Form
    {
        private readonly Document _owner;
        private AutoFrameConfig _cfg;
        private AutoFrameEngine.Plan _plan;
        private readonly List<AFRegion> _manualRegions = new List<AFRegion>();
        /// <summary>替换模式：待冻结旧框的区域范围（扫描旧框时填充）。</summary>
        private readonly List<AFRect> _replaceBoxes = new List<AFRect>();

        private readonly DataGridView _grid = new DataGridView();
        private readonly ComboBox _scope = new ComboBox();
        private readonly ComboBox _frameType = new ComboBox();
        private readonly ComboBox _scaleMode = new ComboBox();
        private readonly ComboBox _scale = new ComboBox();
        private readonly Label _status = new Label();
        private readonly TextBox _unit = new TextBox();
        private readonly CheckBox _autoUnit = new CheckBox();
        private readonly CheckBox _includeXref = new CheckBox();
        private readonly CheckBox _includeNested = new CheckBox();
        private readonly CheckBox _center = new CheckBox();
        private readonly CheckBox _allowRotate = new CheckBox();
        private readonly CheckBox _entityBounds = new CheckBox();
        private readonly CheckBox _replaceMode = new CheckBox();
        private readonly NumericUpDown _minArea = new NumericUpDown();
        private readonly NumericUpDown _gap = new NumericUpDown();
        private readonly NumericUpDown _margin = new NumericUpDown();
        private readonly NumericUpDown _frameGap = new NumericUpDown();
        /// <summary>防止 RefreshGrid 程序化填表时触发 CellValueChanged 连锁重算。</summary>
        private bool _suppressGridEvents = false;

        private static readonly string[] ScaleList = {
            "1:20","1:30","1:50","1:75","1:100","1:125","1:150","1:200","1:250","1:300","1:500"
        };

        public AutoFrameForm(Document owner)
        {
            _owner = owner;
            _cfg = AutoFrameConfig.Current;
            Text = "K-批量打印 - 自动套图框";
            Font = new System.Drawing.Font("Microsoft YaHei", 9F);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(1120, 720);
            Size = new Size(1360, 860);
            KeyPreview = true;

            BuildUi();
            LoadConfigToUi();
        }

        private static GroupBox Group(string title, int width)
        {
            return new GroupBox { Text = title, Width = width, Height = 150, Padding = new Padding(8) };
        }

        private static Label L(string text, int w = 0)
        {
            return new Label { Text = text, AutoSize = w == 0, Width = w, Padding = new Padding(0, 6, 4, 0) };
        }

        private void BuildUi()
        {
            // 顶部四区用 FlowLayoutPanel，避免绝对定位把控件挤出可视区（自动编排踩过的坑）
            FlowLayoutPanel top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, Height = 188, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true, AutoScroll = true, Padding = new Padding(8), BackColor = Color.White
            };

            // A 图纸识别设置
            GroupBox ga = new GroupBox { Text = "A. 图纸识别设置", Width = 440, Height = 172, Padding = new Padding(8) };
            FlowLayoutPanel fa = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = true };
            fa.Controls.Add(L("识别范围", 64));
            _scope.Items.AddRange(new object[] { "整个模型空间", "当前选择区域", "手动框选" });
            _scope.SelectedIndex = 0; _scope.Width = 150;
            fa.Controls.Add(_scope);
            _includeXref.Text = "识别外部参照"; _includeXref.AutoSize = true; _includeXref.Checked = false;
            _includeNested.Text = "识别嵌套块"; _includeNested.AutoSize = true; _includeNested.Checked = true;
            fa.Controls.Add(_includeXref);
            fa.Controls.Add(_includeNested);
            fa.Controls.Add(L("最小面积(m²)", 82));
            _minArea.Width = 70; _minArea.Minimum = 0; _minArea.Maximum = 10000; _minArea.Value = 1;
            fa.Controls.Add(_minArea);
            fa.Controls.Add(L("间隔容差(mm)", 86));
            _gap.Width = 70; _gap.Minimum = 0; _gap.Maximum = 100000; _gap.Value = 0;
            fa.Controls.Add(_gap);
            ga.Controls.Add(fa);
            top.Controls.Add(ga);

            // B 图框设置
            GroupBox gb = new GroupBox { Text = "B. 图框设置", Width = 300, Height = 172, Padding = new Padding(8) };
            FlowLayoutPanel fb = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            fb.Controls.Add(L("图框类型（模板在「模板管理」维护）"));
            _frameType.Items.Add("自动匹配全部图框");
            // 动态列出当前配置里的全部图框模板（A0-A4 横竖 + 用户从文件夹导入的）
            try
            {
                AutoFrameConfig cfg0 = AutoFrameConfig.Current;
                if (cfg0.Frames != null)
                    for (int i = 0; i < cfg0.Frames.Count; i++)
                        if (cfg0.Frames[i] != null) _frameType.Items.Add("指定 " + cfg0.Frames[i].Name);
            }
            catch { }
            _frameType.SelectedIndex = 0; _frameType.Width = 260;
            fb.Controls.Add(_frameType);
            Button btnTpl = new Button { Text = "模板管理（单位/有效绘图区校准）", Width = 260, Height = 30 };
            btnTpl.Click += OpenTemplateManager;
            fb.Controls.Add(btnTpl);
            gb.Controls.Add(fb);
            top.Controls.Add(gb);

            // C 出图比例
            GroupBox gc = new GroupBox { Text = "C. 出图比例", Width = 300, Height = 172, Padding = new Padding(8) };
            FlowLayoutPanel fc = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            _scaleMode.Items.AddRange(new object[] { "自动选择最佳比例", "优先指定比例", "固定比例（不自动改）" });
            _scaleMode.SelectedIndex = 0; _scaleMode.Width = 260;
            fc.Controls.Add(_scaleMode);
            FlowLayoutPanel fc2 = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, Width = 270, Height = 32 };
            fc2.Controls.Add(L("比例", 36));
            _scale.Items.AddRange(ScaleList); _scale.SelectedIndex = 2; _scale.Width = 90;
            fc2.Controls.Add(_scale);
            fc.Controls.Add(fc2);
            fc.Controls.Add(L("模型单位", 64));
            _unit.Width = 60; _unit.Text = "mm";
            _autoUnit.Text = "按 INSUNITS 自动"; _autoUnit.AutoSize = true; _autoUnit.Checked = true;
            FlowLayoutPanel fu = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, Width = 270, Height = 32 };
            fu.Controls.Add(_unit); fu.Controls.Add(_autoUnit);
            fc.Controls.Add(fu);
            gc.Controls.Add(fc);
            top.Controls.Add(gc);

            // D 排版设置
            GroupBox gd = new GroupBox { Text = "D. 排版设置", Width = 280, Height = 172, Padding = new Padding(8) };
            FlowLayoutPanel fd = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            _center.Text = "图形在有效绘图区居中"; _center.AutoSize = true; _center.Checked = true;
            _allowRotate.Text = "允许图框旋转90°"; _allowRotate.AutoSize = true; _allowRotate.Checked = true;
            _entityBounds.Text = "框选按实体实际范围（否则严格用框）"; _entityBounds.AutoSize = true; _entityBounds.Checked = true;
            _replaceMode.Text = "替换旧图框模式（冻结旧框后插本院图框）"; _replaceMode.AutoSize = true; _replaceMode.Checked = false;
            fd.Controls.Add(_center); fd.Controls.Add(_allowRotate); fd.Controls.Add(_entityBounds);
            fd.Controls.Add(_replaceMode);
            FlowLayoutPanel fm = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, Width = 260, Height = 32 };
            fm.Controls.Add(L("内边距", 44));
            _margin.Width = 55; _margin.Minimum = 0; _margin.Maximum = 500; _margin.Value = 10;
            fm.Controls.Add(_margin);
            fm.Controls.Add(L("框间距", 44));
            _frameGap.Width = 55; _frameGap.Minimum = 0; _frameGap.Maximum = 5000; _frameGap.Value = 50;
            fm.Controls.Add(_frameGap);
            fd.Controls.Add(fm);
            gd.Controls.Add(fd);
            top.Controls.Add(gd);

            // 中部：任务列表
            Panel mid = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 4) };
            _grid.Dock = DockStyle.Fill;
            _grid.AllowUserToAddRows = false;
            _grid.RowHeadersVisible = false;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _grid.ColumnHeadersHeight = 32;
            _grid.CellDoubleClick += GridCellDoubleClick;
            // ★ 行内编辑：推荐图框/比例列可逐行改，改完立即重排版+重预警。
            _grid.CellValueChanged += GridCellValueChanged;
            _grid.CellValidating += GridCellValidating;
            mid.Controls.Add(_grid);

            // 底部：操作按钮（FlowLayoutPanel 保证可见）
            FlowLayoutPanel bottom = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom, Height = 88, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true, AutoScroll = true, Padding = new Padding(8, 6, 8, 6)
            };
            bottom.Controls.Add(MakeBtn("扫描图纸", OnScan));
            bottom.Controls.Add(MakeBtn("扫描旧图框", OnScanOldFrames));
            bottom.Controls.Add(MakeBtn("手动框选", OnManualPick));
            bottom.Controls.Add(MakeBtn("连续框选", OnContinuousPick));
            bottom.Controls.Add(MakeBtn("删除所选区域", OnDeleteSelected));
            bottom.Controls.Add(MakeBtn("清空区域", OnClearRegions));
            bottom.Controls.Add(MakeBtn("预览套框", OnPreview));
            bottom.Controls.Add(MakeBtn("执行套框", OnExecute));
            bottom.Controls.Add(MakeBtn("恢复默认设置", OnRestoreDefaults));
            bottom.Controls.Add(MakeBtn("关闭", OnClose));
            _status.AutoSize = false; _status.Dock = DockStyle.Bottom; _status.Height = 40;
            _status.Padding = new Padding(10, 10, 10, 0);
            _status.Text = "就绪。先扫描图纸或用鼠标框选平面图。";

            Controls.Add(mid);
            Controls.Add(bottom);
            Controls.Add(_status);
            Controls.Add(top);
        }

        private static Button MakeBtn(string text, EventHandler click)
        {
            Button b = new Button { Text = text, AutoSize = true, Height = 32, Padding = new Padding(6, 4, 6, 4) };
            b.Click += click;
            return b;
        }
    }
}
