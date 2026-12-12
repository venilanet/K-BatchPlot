using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Extents2d = Autodesk.AutoCAD.DatabaseServices.Extents2d;
// 注意：不要整段 using Autodesk.AutoCAD.DatabaseServices——它里面也有 FlowDirection，
// 会和 WinForms 的 FlowDirection 冲突（CS0104；2026-11-19 真机编译已踩过一次）。
// 需要的类型用别名逐个引（Extents2d / ObjectId）。
using ObjectId = Autodesk.AutoCAD.DatabaseServices.ObjectId;
using Transaction = Autodesk.AutoCAD.DatabaseServices.Transaction;
using BlockReference = Autodesk.AutoCAD.DatabaseServices.BlockReference;
using OpenMode = Autodesk.AutoCAD.DatabaseServices.OpenMode;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    /// <summary>
    /// 图框型完整流程的确认/编辑窗口（复刻 M-BatchPlot「批量打印到文件(图框型)」的核心交互）。
    /// 扫描结果进来后：可在列表里改图号/图名/版次/纸张/比例/文件名，可定位、批量改、图号重排、
    /// 纸张统计、导出目录 CSV、重复图号/文件名标红；「点选图框」可在图上连续点选块追加进清单；「确认导出 PDF」前走统一导出前检查
    /// （BatchEngine.PreflightCheck）：非法字符自动替换为 _、重复文件名可一键自动修复、
    /// 目标 PDF 已存在时选覆盖/跳过/另存为，检查未通过只列问题、不导出。
    /// 新增：导出状态列、图纸方向列、完整 PDF 文件名、纸张实际尺寸、筛选、排序。
    /// </summary>
    public sealed class FrameBatchForm: Form
    {
        private readonly List<SheetItem> _items;
        private readonly DataGridView _grid = new DataGridView();
        private readonly ComboBox _paper = Ui.D(PaperPresets.Names, 170,
        PaperPresets.Names.Contains("A3")? 3: 0);
        private readonly TextBox _den = Ui.T("0", 70); // 0 = 用自动/已配置比例
        private readonly Label _stat = Ui.L("", 780);
        private readonly GlobalConfig _cfg = GlobalConfig.Current;
        private readonly FrameLibrary _lib;
        private readonly ComboBox _filter;
        private readonly ComboBox _sort;
        private readonly EventHandler _sortHandler;
        private readonly Button _confirmBtn;
        // 合并选项直接放在导出确认页：不用先去「打印设置」翻开关，本次导出即刻生效。
        private readonly CheckBox _mergePdf;
        private readonly TextBox _mergedName;
        private HashSet<int> _errorRows = new HashSet<int>();
        // ★ 第二轮：预览生成期间拒绝重入（生成时禁用按钮 + 标志位，绝不 DoEvents 重入）。
        private bool _previewing;
        private readonly List<string> _previewTemp = new List<string>();

        public bool Confirmed { get; private set;}
        /// <summary>★ 第二轮：用户在清单里点了「重新框选」——外层要关掉本轮、回图上重框再扫，不用取消重来。</summary>
        public bool ReselectRequested { get; private set; }

        // ★ 第四轮：清单改为非模态后，外层命令已经返回，不能再靠 using + ShowDialog 等结果。
        //   三个回调由 Commands 装配：确认导出 / 重新框选 / 取消。为 null 时仍走老的模态路径，
        //   保证图框库「开始批打」等其它调用方不受影响。
        public Action<FrameBatchForm> ConfirmHandler { get; set; }
        public Action<FrameBatchForm> ReselectHandler { get; set; }
        public Action<FrameBatchForm> CancelHandler { get; set; }
        /// <summary>窗口关闭（含右上角 X / Esc）时通知外层释放非模态引用。</summary>
        public Action<FrameBatchForm> ClosedHandler { get; set; }
        /// <summary>非模态期间图纸被切走/关闭时返回 false；关键操作前调用，提示并关窗。</summary>
        public Func<bool> DocumentGuard { get; set; }

        private readonly List<KeyValuePair<Control, bool>> _busyState = new List<KeyValuePair<Control, bool>>();
        private bool _busy;

        /// <summary>导出执行期间禁用全部操作，防重入（非模态窗口不会自动挡住点击）。</summary>
        public void SetBusy(bool busy)
        {
            try
            {
                _busy = busy;
                if (busy)
                {
                    _busyState.Clear();
                    foreach (Control c in Controls) _busyState.Add(new KeyValuePair<Control, bool>(c, c.Enabled));
                    foreach (KeyValuePair<Control, bool> kv in _busyState) kv.Key.Enabled = false;
                    UseWaitCursor = true;
                }
                else
                {
                    foreach (KeyValuePair<Control, bool> kv in _busyState)
                    {
                        try { kv.Key.Enabled = kv.Value; } catch { }
                    }
                    _busyState.Clear();
                    UseWaitCursor = false;
                }
            }
            catch { }
            Application.DoEvents();
        }

        /// <summary>图纸仍是最初那张才继续；否则提示并关窗（非模态必需）。</summary>
        private bool DocOk()
        {
            if (DocumentGuard == null) return true;
            if (DocumentGuard()) return true;
            try { Ui.Warn("这张清单对应的图纸已关闭或切换到别的图纸，请重新点「批打 PDF」。"); } catch { }
            try { Close(); } catch { }
            return false;
        }
        public List<SheetItem> Items { get { return _items;}}
        /// <summary>本页勾选的合并开关与合集文件名（已做文件名清洗，直接写回配置即可）。</summary>
        public bool MergePdf { get { return _mergePdf != null && _mergePdf.Checked; } }
        public string MergedFileName { get { return _mergedName == null ? "图纸合集.pdf" : Naming.NormalizeMergedFileName(_mergedName.Text); } }

        // 列索引
        private const int C_NO = 0, C_PREVIEW = 1, C_DN = 2, C_TITLE = 3, C_REV = 4,
        C_PAPER = 5, C_DEN = 6, C_FILE = 7, C_STATUS = 8, C_ORIENT = 9, C_DEL = 10;

        public FrameBatchForm(List<SheetItem> items, FrameLibrary lib)
        {
            _items = items?? new List<SheetItem>();
            _lib = lib ?? new FrameLibrary();
            Text = "批打 PDF —— 确认图纸清单";
            Font = Ui.Font9;
            StartPosition = FormStartPosition.CenterScreen;
            // ★ 第三轮：原版声明 dpiAware=true，界面按系统 DPI 整体缩放，所以在 125%/150% 缩放下也不压字。
            //   WinForms 默认不缩放（AutoScaleDimensions 为空），高分屏上控件会挤在一起。
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            ClientSize = new Size(1120, 700);
            MinimumSize = new Size(900, 560);

            // ★ 第三轮（参照原版）：清单窗不再有任何顶部说明文字。
            //   原版主对话框是「清单占 73% + 底部两行」，用户看图不看字；
            //   旧版两轮压字都源于这段会换行的长提示。说明只在状态行给一句、其余进右键菜单和「使用说明.txt」。

            // ★ 第三轮（参照原版「序号、顺序设置」）：排序方式二选一为主 ——
            //   按图框优先级+图号 / 按图中位置（上到下、行内左到右）；另保留图名、纸张两种。
            //   选过就记住（写回 cfg.SortMode），下次打开还是上次的方式。
            _filter = Ui.D(new[] { "全部图纸", "重复图号", "重复文件名", "文件名为空", "异常图纸"}, 118, 0);
            _filter.SelectedIndexChanged += delegate { ApplyFilter();};
            _sort = Ui.D(new[] { "按图框优先级+图号", "按图号", "按图中位置", "按布局顺序", "按图名", "按纸张"}, 132, SortIndexOf(_cfg.SortMode));
            _sortHandler = delegate { SortList(); };
            _sort.SelectedIndexChanged += _sortHandler;
            _mergePdf = Ui.C("合并导出为一个 PDF", _cfg.MergePdf);
            _mergedName = Ui.T(_cfg.MergedFileName, 240);

            _grid.Dock = DockStyle.Fill;
            _grid.AllowUserToAddRows = false;
            _grid.RowHeadersVisible = true;
            _grid.Font = Ui.Font9;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            AddColumns();
            _grid.CellEndEdit += delegate(object s, DataGridViewCellEventArgs e) { OnCellEndEdit(e);};
            // ★ P0-7：行内按钮改由 CellMouseDown 处理（只认左键），CellClick 不再触发任何动作。
            // 纸张下拉框选完立即提交（否则要等单元格失焦才触发 CellValueChanged）
            _grid.CurrentCellDirtyStateChanged += delegate(object s, EventArgs e)
            {
                if (_grid.CurrentCell != null && _grid.CurrentCell.ColumnIndex == C_PAPER && _grid.IsCurrentCellDirty)
                    try { _grid.CommitEdit(DataGridViewDataErrorContexts.Commit); } catch { }
            };
            _grid.CellValueChanged += delegate(object s, DataGridViewCellEventArgs e) { OnCellValueChanged(e);};
            // ★ P0-7：单击列头不再做任何批量修改（原来点纸张/比例列头会按顶部旧值批量改全部可见行，
            //   无确认、文案与实际范围矛盾；双击排序前单击已先改了数据）。批量改只走明确的按钮，
            //   且按钮执行前会显示「将改 N 张」并要求确认。排序统一走 SortByColumn（改 _items 再 RefreshGrid）。
            _grid.ColumnHeaderMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;   // 只响应左键
                // 单击列头 = 按该列排序（不再隐式改数据）
                SortByColumn(e.ColumnIndex);
            };
            _grid.ColumnHeaderMouseDoubleClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                SortByColumn(e.ColumnIndex);
            };
            // ★ P0-7：行内按钮只响应左键。旧实现不判鼠标键，右键点「删」直接删行。
            _grid.CellMouseDown += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if (e.RowIndex < 0 || e.RowIndex >= _items.Count) return;
                if (e.ColumnIndex == C_PREVIEW) { PreviewRow(e.RowIndex); return; }
                if (e.ColumnIndex == C_DEL) { DeleteRowAt(e.RowIndex); return; }
            };
            // 纸张下拉框：格值不在下拉列表里时不弹报错框（没有纸张的行格值是空的）
            _grid.DataError += delegate(object s, DataGridViewDataErrorEventArgs e) { e.ThrowException = false; };
            // ★ 第三批：按人类习惯补两个操作 —— Delete = 删选中行，双击只读列 = 预览。
            //   （双击可编辑列仍然是进编辑态，不能抢走；双击行内按钮列由 CellMouseDown 处理。）
            _grid.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Delete) return;
                if (_grid.IsCurrentCellInEditMode) return;   // 正在改字，Delete 归编辑器
                if (SelectedIndices().Count == 0) return;
                DeleteSelected();
                e.Handled = true;
            };
            _grid.CellDoubleClick += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (e.RowIndex < 0 || e.RowIndex >= _items.Count) return;
                if (e.ColumnIndex != C_NO && e.ColumnIndex != C_FILE
                    && e.ColumnIndex != C_STATUS && e.ColumnIndex != C_ORIENT) return;
                PreviewRow(e.RowIndex);
            };
            _grid.RowPostPaint += delegate(object s, DataGridViewRowPostPaintEventArgs e) { PaintRowNo(e);};

            // ================================================================
            // 界面布局（第三轮，按 MSteel 原版比例重做）
            //
            // 原版主对话框 543×292 对话单位：清单 ListView 占 529×212（约 73% 高度），
            // 下面只有两行 —— 设置行（打印样式/输出格式/合并/存储路径）+ 按钮行（打印/取消）。
            // 没有说明段落、没有高级折叠、没有顶部按钮墙，所以怎么拉都不压字。
            //
            // 旧版把 226px 的顶部提示 + 152px 的高级面板堆在列表上面，列表只剩一半高度，
            // 换行文字还算不准高度，压字压了两轮。现在：
            //   · 列表 Fill 占主体（约 85%）
            //   · 底部固定 88px：设置行（筛选/排序/批量纸张/比例/合并）+ 按钮行
            //   · 批量工具（命名规则/图号重排/纸张统计/导出 CSV/清编号/图框库/上移下移…）
            //     全部收进列表右键菜单 —— 不常用的东西不占界面。
            // ================================================================
            Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 88, Padding = new Padding(10, 2, 10, 4) };

            // 按钮行：Dock=Bottom，高 42。左半边是查看类操作，右半边是「取消 / 导出」。
            Panel btnBar = new Panel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(0, 4, 0, 2) };
            FlowLayoutPanel btnLeft = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false, AutoSize = false, Padding = new Padding(0)
            };
            // ★ 第四轮：全部按文字实测宽度，125% DPI 下也不截断（真机截图曾截成「定位图名/图」）。
            btnLeft.Controls.Add(Ui.B("预览选中", delegate { PreviewSelected();}, 0));
            btnLeft.Controls.Add(Ui.B("预览全部", delegate { PreviewAll();}, 0));
            btnLeft.Controls.Add(Ui.B("定位图名/图号", delegate { LocateFieldsWithMinimize();}, 0));
            btnLeft.Controls.Add(Ui.B("回图上看编号", delegate { ShowOrderMarks();}, 0));
            btnLeft.Controls.Add(Ui.B("生成目录", delegate { ExportCsv();}, 0));
            FlowLayoutPanel btnRight = new FlowLayoutPanel
            {
                Dock = DockStyle.Right, Width = 300, FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false, AutoSize = false, Padding = new Padding(0)
            };
            _confirmBtn = Ui.B("导出 PDF (" + _items.Count + " 张)", delegate { Confirm();}, 190);
            btnRight.Controls.Add(_confirmBtn);
            btnRight.Controls.Add(Ui.B("取消", delegate { CancelForm();}, 90));
            // 先后顺序：先加 Fill、后加 Right（WinForms 最后加入的先停靠）
            btnBar.Controls.Add(btnLeft);
            btnBar.Controls.Add(btnRight);

            // 设置行：Dock=Top，高 40，一行放完。宽度不够时自动换行也不会压字（容器固定高 + 内部可滚）。
            FlowLayoutPanel setRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, Height = 40, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false, AutoSize = false, Padding = new Padding(0, 2, 0, 0),
                AutoScroll = true
            };
            _filter.Width = 118;
            _sort.Width = 132;
            _paper.Width = 140;
            _mergedName.Width = 150;
            setRow.Controls.Add(Ui.L("筛选"));
            setRow.Controls.Add(_filter);
            setRow.Controls.Add(Ui.L("排序"));
            setRow.Controls.Add(_sort);
            setRow.Controls.Add(Ui.L("纸张"));
            setRow.Controls.Add(_paper);
            setRow.Controls.Add(Ui.B("应用", delegate { ApplyPaperToSelected();}, 54));
            setRow.Controls.Add(Ui.L("比例"));
            setRow.Controls.Add(_den);
            setRow.Controls.Add(Ui.B("应用", delegate { ApplyDenToSelected();}, 54));
            setRow.Controls.Add(_mergePdf);
            setRow.Controls.Add(_mergedName);
            bottom.Controls.Add(setRow);
            bottom.Controls.Add(btnBar);

            // ================================================================
            // 右键菜单：原版把「序号排序 / 生成目录 / 中断打印」放在按钮行，
            // 其余批量操作靠列头点击。我们保留常用三个在按钮行，其余全进右键菜单 ——
            // 界面干净，功能不丢，也不会再出现「按钮墙压字」。
            // ================================================================
            ContextMenuStrip menu = new ContextMenuStrip { Font = Ui.Font9 };
            menu.Items.Add("预览选中行", null, delegate { PreviewSelected();});
            menu.Items.Add("预览全部", null, delegate { PreviewAll();});
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("定位图名 / 图号（就地校准）", null, delegate { LocateFieldsWithMinimize();});
            menu.Items.Add("在图上高亮选中图纸", null, delegate { LocateSelected();});
            menu.Items.Add("回图上看编号", null, delegate { ShowOrderMarks();});
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("上移", null, delegate { MoveRow(-1);});
            menu.Items.Add("下移", null, delegate { MoveRow(1);});
            menu.Items.Add("图号重排", null, delegate { Renumber();});
            menu.Items.Add("序号格式…（位数/起始/前缀）", null, delegate { EditIndexFormat();});
            menu.Items.Add("应用命名规则", null, delegate { ApplyNamingToSelected();});
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("删除选中行", null, delegate { DeleteSelected();});
            menu.Items.Add("清空清单", null, delegate { ClearList();});
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("纸张统计", null, delegate { ShowStat();});
            menu.Items.Add("导出目录 CSV", null, delegate { ExportCsv();});
            menu.Items.Add("管理图框库", null, delegate { ManageLibrary();});
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("点选图框追加", null, delegate { PickBlocks();});
            menu.Items.Add("重新框选（回图上重选）", null, delegate { Reselect();});
            menu.Items.Add("清除图上编号", null, delegate { SheetOrderOverlay.Clear();});
            _grid.ContextMenuStrip = menu;

            // 状态行：贴窗体最底（WinForms 规则：最后加入的子控件最先停靠）。
            // 只显示一张统计/提示，不进按钮区，也不占列表高度。
            _stat.Dock = DockStyle.Bottom;
            _stat.AutoSize = false;
            _stat.Height = 24;
            _stat.TextAlign = ContentAlignment.MiddleLeft;
            _stat.Padding = new Padding(12, 0, 0, 0);

            Controls.Add(_grid);      // Fill：最后停靠，拿剩余高度（约 85%）
            Controls.Add(bottom);     // Bottom：设置行 + 按钮行
            Controls.Add(_stat);      // Bottom：贴最底的状态行
            // ★ 无论确认导出、取消还是异常关闭，临时编号与高亮都不能留在图上（审计 P0-4）。
            FormClosing += delegate(object sClose, FormClosingEventArgs eClose)
            {
                // ★ 第十三轮（检查报告 P2-9）：导出进行中不许关窗。
                //   旧版 SetBusy 只禁用子控件，右上角 × 照样能关；窗口一关，回调与进度窗全成孤儿，
                //   导出还在后台写文件，用户却以为已经取消了。
                if (_busy && eClose.CloseReason == CloseReason.UserClosing)
                {
                    eClose.Cancel = true;
                    Ui.Warn("正在导出，请等这一批结束再关窗口（或点进度窗里的「取消」）。");
                    return;
                }
                try { if (ClosedHandler != null) ClosedHandler(this); } catch { }
                try { SheetOrderOverlay.Clear(); } catch { }
                try { AcadUtil.ClearHighlight(); } catch { }
                // ★ 第二轮：预览临时文件关清单即清理（正被阅读器占用时删不掉就留着，不报错）。
                foreach (string p in _previewTemp)
                {
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
                _previewTemp.Clear();
            };
            // 屏幕约束：DPI 放大后窗体可能超出工作区，显示时按可用区域收一下（列表仍 Fill 自适应）。
            Shown += delegate
            {
                try
                {
                    Rectangle wa = Screen.FromControl(this).WorkingArea;
                    int maxW = Math.Max(880, wa.Width - 40);
                    int maxH = Math.Max(520, wa.Height - 60);
                    if (Width > maxW || Height > maxH)
                        Size = new Size(Math.Min(Width, maxW), Math.Min(Height, maxH));
                }
                catch { }
                FitColumns();
            };
            Resize += delegate { FitColumns(); };
            RefreshGrid();
            // ★ 第四轮：清单打开就选中第一行并整行高亮，用户一眼知道校准按钮会作用于哪一行。
            if (_grid.Rows.Count > 0)
            {
                _grid.Rows[0].Selected = true;
                _grid.CurrentCell = _grid.Rows[0].Cells[C_NO];
            }
        }

        /// <summary>
        /// 表格列宽随窗口伸缩：短列定宽，图名/文件名吃掉剩余宽度，最大化后不留灰色空区。
        /// .NET 4.0 没有 DataGridViewColumn.MaximumWidth，所以手动分配，不用 Fill 模式。
        /// </summary>
        private void FitColumns()
        {
            try
            {
                if (_grid.Columns.Count < 11) return;
                int fixedSum = 0;
                foreach (DataGridViewColumn col in _grid.Columns)
                    if (col.Name != "cTitle" && col.Name != "cFile") fixedSum += col.Width;
                int rest = _grid.ClientSize.Width - 2 - fixedSum;
                if (rest < 300) rest = 300;                 // 窄窗保底，允许横向滚动
                int title = (int)(rest * 0.45);
                if (title < 130) title = 130;
                _grid.Columns["cTitle"].Width = title;
                _grid.Columns["cFile"].Width = rest - title;
            }
            catch { }
        }

        /// <summary>定位校准时把清单最小化，腾出 CAD 图面；结束后恢复原窗口状态。</summary>
        private void LocateFieldsWithMinimize()
        {
            FormWindowState old = WindowState;
            try
            {
                WindowState = FormWindowState.Minimized;
                Application.DoEvents();
                LocateFields();
            }
            finally
            {
                try { WindowState = old; } catch { }
            }
        }

        private void AddColumns()
        {
            _grid.Columns.Add("cNo", "序号");
            _grid.Columns["cNo"].Width = 46;
            _grid.Columns["cNo"].ReadOnly = true;
            // 行内预览按钮：每行一个「预览」，点一下按当前这行的纸张/比例渲染打印效果看
            // （备注列已删：来源信息用不上，纸张/比例/预览才是核对要用的）
            DataGridViewButtonColumn prev = new DataGridViewButtonColumn
            {
                Name = "cPreview", HeaderText = "预览", Text = "预览",
                UseColumnTextForButtonValue = true, Width = 54
            };
            _grid.Columns.Add(prev);
            _grid.Columns.Add("cDn", "图号 (A)");
            _grid.Columns["cDn"].Width = 150;
            _grid.Columns.Add("cTitle", "图名 (C)");
            _grid.Columns["cTitle"].Width = 220;
            _grid.Columns.Add("cRev", "版次 (B)");
            _grid.Columns["cRev"].Width = 70;
            // 纸张列改下拉框：每行点一下就能改纸张（A0/A1/A2/A3/A4/加长/自定义），不用再双击打字
            DataGridViewComboBoxColumn paperCol = new DataGridViewComboBoxColumn
            {
                Name = "cPaper", HeaderText = "纸张 ▲", Width = 110,
                FlatStyle = FlatStyle.Flat, DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
                ToolTipText = "点此列头可统一修改全部图纸的纸张"
            };
            foreach (string n in PaperPresets.Names) paperCol.Items.Add(n);
            _grid.Columns.Add(paperCol);
            _grid.Columns.Add("cDen", "比例 ▲");
            _grid.Columns["cDen"].Width = 84;
            _grid.Columns["cDen"].ToolTipText = "点此列头可统一修改全部图纸的打印比例";
            _grid.Columns.Add("cFile", "文件名");
            _grid.Columns["cFile"].Width = 300;
            _grid.Columns.Add("cStatus", "导出状态");
            _grid.Columns["cStatus"].Width = 76;
            _grid.Columns["cStatus"].ReadOnly = true;
            _grid.Columns.Add("cOrient", "方向");
            _grid.Columns["cOrient"].Width = 54;
            _grid.Columns["cOrient"].ReadOnly = true;
            // 行内删除按钮：每行一个「删」按钮，单击即删除该行，无需先选中整行
            DataGridViewButtonColumn del = new DataGridViewButtonColumn
            {
                Name = "cDel", HeaderText = "删除", Text = "删",
                UseColumnTextForButtonValue = true, Width = 44
            };
            _grid.Columns.Add(del);
            // ★ P0-7：所有列禁止内置排序。旧实现没设 SortMode，点列头会触发 DataGridView 自带排序：
            //   网格行顺序变了、_items 没变，而全窗靠「行号 = _items 下标」对应，
            //   随后预览/删除/改名/导出会把内容写进另一张图。排序只能改 _items 后 RefreshGrid。
            foreach (DataGridViewColumn col in _grid.Columns)
                col.SortMode = DataGridViewColumnSortMode.NotSortable;
            // ★ 第四轮：表格列宽随窗口伸缩。旧实现全部固定宽（合计约 1200px），
            //   窗口最大化后右侧留下大片灰色空区，文件名/导出状态列还被截成「区域…」。
            //   现在：短列锁死宽度，图名 + 文件名两列 Fill 吃掉剩余宽度，窗口多大表格就多宽。
            // 不用 AutoSizeColumnsMode.Fill：.NET 4.0 的 DataGridViewColumn 没有 MaximumWidth，
            // 短列会被 Fill 一起拉宽（序号列也跟着变胖）。改用 FitColumns 手动分配：
            // 短列保持定宽，图名 + 文件名两列吃掉剩余宽度。
            // 图号/图名列允许编辑（参考插件：这些是可编辑列）
            _grid.Columns["cDn"].ReadOnly = false;
            _grid.Columns["cTitle"].ReadOnly = false;
            _grid.Columns["cRev"].ReadOnly = false;
            _grid.Columns["cPaper"].ReadOnly = false;
            _grid.Columns["cDen"].ReadOnly = false;
            _grid.Columns["cFile"].ReadOnly = false;
        }

        /// <summary>
        /// 把 MetaSource 长串压成 2-4 个字，塞进「状态」列（列宽只有 76）。
        /// 顺序有意义：先认最可靠、最能说明「这行值是怎么来的」的那一种。
        /// </summary>
        private static string ShortSource(string metaSource)
        {
            string m = metaSource ?? "";
            if (m.IndexOf("区域校准") >= 0) return "区域校准";
            if (m.IndexOf("标题栏") >= 0) return "标题栏";
            if (m.IndexOf("动态") >= 0) return "动态值";
            if (m.IndexOf("属性") >= 0) return "属性";
            if (m.IndexOf("自动") >= 0) return "自动识别";
            return "";
        }

        /// <summary>纸张列显示实际尺寸：预设只显示名称，自定义显示「自定义 宽×高mm」。</summary>
        private static string PaperDisplay(SheetItem s)
        {
            if (s.Config == null || s.Config.Paper == null) return "";
            PaperSpec p = s.Config.Paper;
            if (p.IsCustom)
                return "自定义 " + p.WidthMm.ToString("0.#", CultureInfo.InvariantCulture)
            + "×" + p.HeightMm.ToString("0.#", CultureInfo.InvariantCulture) + "mm";
            return p.Preset?? "";
        }

        /// <summary>图纸方向：图框实测宽 ≥ 高为横向，否则纵向；通用布局图无实测尺寸时按纸张（已旋转则换向）。</summary>
        private static string OrientText(SheetItem s)
        {
            double w = s.WidthMm, h = s.HeightMm;
            if (w <= 0 || h <= 0)
            {
                if (s.Config == null || s.Config.Paper == null) return "";
                w = s.Config.Paper.WidthMm; h = s.Config.Paper.HeightMm;
                if (s.Rotated) { double t = w; w = h; h = t;}
            }
            if (w <= 0 || h <= 0) return "";
            return w >= h? "横向": "纵向";
        }

        /// <summary>纸张下拉框的格值：只给预设名（必须在下拉列表里）；没有纸张时给 null（空串会触发下拉框报错）。</summary>
        private static string PaperPresetName(SheetItem s)
        {
            if (s.Config == null || s.Config.Paper == null) return null;
            return s.Config.Paper.Preset;
        }

        /// <summary>行级手动分母是否生效：只有「自定义比例」模式下才生效；
        /// 自动模式下行级手动分母一律不生效（第十一轮），显示与导出都按自动比例，
        /// 否则格子里写 1:100*、实际打出的是自动比例，会误导人。</summary>
        private bool HasManualDen(SheetItem s)
        {
            if (s.Config == null || s.Config.ScaleDenominator <= 0) return false;
            return _cfg == null || _cfg.ScaleMode != ScaleMode.AutoFromFrame;
        }

        /// <summary>标称有效比例分母（不含留白）：手动分母优先（仅自定义比例模式），
        /// 其次全局自定义，再按实测÷纸张算；ScaleToFit/OneToOne 不用数字比例，返回 0。</summary>
        private double EffectiveDen(SheetItem s)
        {
            if (HasManualDen(s))
                return s.Config.ScaleDenominator;
            return EffectiveDenAuto(s);
        }

        /// <summary>自动分母（不看手动设置）：全局自定义用全局分母，自动模式按实测÷纸张算。
        /// 供 SyncScaleCell 判断「用户填的值是不是就是自动值」用。</summary>
        private double EffectiveDenAuto(SheetItem s)
        {
            if (_cfg == null) return 0;
            if (_cfg.ScaleMode == ScaleMode.Custom)
                return _cfg.CustomScaleDenominator > 0 ? _cfg.CustomScaleDenominator : 0;
            if (_cfg.ScaleMode == ScaleMode.AutoFromFrame)
            {
                if (s.Config == null || s.Config.Paper == null) return 0;
                try { return PaperMatcher.ComputeScaleDenominator(s.WidthMm, s.HeightMm, s.Config, s.Rotated); }
                catch { return 0; }
            }
            return 0;
        }

        /// <summary>比例列显示：导出时真正用的标称比例。自动=实测尺寸÷纸张（改纸张即变）；
        /// 手动填过分母的加 *（不随纸张变）；ScaleToFit 显示「适应」，1:1 显示「1:1」。
        /// 注意：显示的是标称比例（不含 2mm 留白），导出时实际比例会再大一点点（1:100→约1:100.5），
        /// 差不到 1%，不影响看字大小的判断；预览图是带留白的真实导出效果。</summary>
        private string ScaleText(SheetItem s)
        {
            if (HasManualDen(s))
                return "1:" + s.Config.ScaleDenominator.ToString("0.####", CultureInfo.InvariantCulture) + "*";
            double den = EffectiveDen(s);
            if (den <= 0)
            {
                ScaleMode mode = _cfg == null ? ScaleMode.AutoFromFrame : _cfg.ScaleMode;
                if (mode == ScaleMode.ScaleToFit) return "适应";
                if (mode == ScaleMode.OneToOne) return "1:1";
                return "";
            }
            return "1:" + den.ToString("0.####", CultureInfo.InvariantCulture);
        }

        /// <summary>比例格悬停说明：自动还是手动，超 1:200 提醒字可能偏小。</summary>
        private string ScaleTip(SheetItem s)
        {
            if (HasManualDen(s))
                return "手动比例 1:" + s.Config.ScaleDenominator.ToString("0.####", CultureInfo.InvariantCulture) + "，不随纸张变化（双击清空=自动）";
            double den = EffectiveDen(s);
            if (den <= 0) return "";
            string tip = "自动比例 1:" + den.ToString("0.####", CultureInfo.InvariantCulture) + "（实测÷纸张，改纸张即变）";
            if (den >= 200) tip += "；超过 1:200，打印后文字可能偏小，请核对";
            return tip;
        }

        /// <summary>解析比例格的输入：接受「1:100」「1:100*」「100」，清空=自动。</summary>
        private static bool ParseDenCell(string text, out double den)
        {
            den = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim();
            if (t.StartsWith("1:", StringComparison.OrdinalIgnoreCase)) t = t.Substring(2);
            if (t.EndsWith("*")) t = t.Substring(0, t.Length - 1);
            t = t.Trim();
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out den) && den > 0;
        }

        private static double PaperArea(SheetItem s)
        {
            if (s.Config == null || s.Config.Paper == null) return 0;
            return s.Config.Paper.WidthMm * s.Config.Paper.HeightMm;
        }

        /// <summary>第四轮计时：表格全表刷新耗时，供命令行分段输出，不再猜「是不是清单卡」。</summary>
        public static long LastRefreshMs;

        private void RefreshGrid()
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            _grid.Rows.Clear();
            for (int i = 0; i < _items.Count; i++)
            {
                SheetItem s = _items[i];
                int ri = _grid.Rows.Add(
                (i + 1).ToString(),
                "预览",
                s.DrawNo?? "",
                s.Title?? "",
                s.Rev?? "",
                PaperPresetName(s),
                ScaleText(s),
                string.IsNullOrEmpty(s.FileStem)? "": Naming.FullFileName(s),
                // ★ 第二轮：未导出时状态列显示「图号图名是从哪来的」（属性/标题栏/区域校准…），
                //   用户一眼知道哪几行是猜的、该点「定位图名/图号」；导出后照常显示成功/失败。
                (s.Status == SheetStatus.Pending && ShortSource(s.MetaSource).Length > 0)
                    ? ShortSource(s.MetaSource) : SheetStatusNames.Text(s.Status),
                OrientText(s),
                "删");
                DataGridViewRow row = _grid.Rows[ri];
                // 纸张格悬停显示完整尺寸（下拉只显示预设名，自定义的尺寸放提示里）
                row.Cells[C_PAPER].ToolTipText = PaperDisplay(s);
                // 比例格悬停说明自动/手动；1:200 以上标橙色，提醒打印后文字可能偏小
                row.Cells[C_DEN].ToolTipText = ScaleTip(s);
                if (EffectiveDen(s) >= 200) row.Cells[C_DEN].Style.ForeColor = Color.DarkOrange;
                DataGridViewCell sc = row.Cells[C_STATUS];
                if (s.Status == SheetStatus.Success) sc.Style.ForeColor = Color.Green;
                else if (s.Status == SheetStatus.Failed) sc.Style.ForeColor = Color.Red;
                else if (s.Status == SheetStatus.Skipped) sc.Style.ForeColor = Color.Gray;
                // ★ 第三批：未录入图框库、靠「像图框」自动收进来的行整行标橙底，
                //   让用户一眼看到「这行不是图框库里的，可能是误收的设备块」——删掉即可。
                if (s.UnknownFrame)
                {
                    row.DefaultCellStyle.BackColor = Color.FromArgb(255, 244, 214);
                    row.Cells[C_NO].ToolTipText = "块名不在图框库，按实测尺寸自动识别（" + (s.MetaSource ?? "") + "）";
                }
                // ★ 第二轮：图号可能是猜的 —— 图号为空、或取值来自标题栏文字/自动识别。
                //   把「图号」格标出来并给提示，用户就知道该选中这一行点「定位图名/图号」校准。
                string mSrc = s.MetaSource ?? "";
                bool guessedDn = string.IsNullOrEmpty((s.DrawNo ?? "").Trim())
                              || mSrc.IndexOf("标题栏") >= 0
                              || mSrc.IndexOf("自动") >= 0;
                row.Cells[C_STATUS].ToolTipText = mSrc.Length == 0 ? "没读到来源" : "图号/图名来源：" + mSrc;
                if (guessedDn && !s.ManualDrawNo)
                {
                    row.Cells[C_DN].Style.BackColor = Color.FromArgb(255, 235, 235);
                    row.Cells[C_DN].ToolTipText = "图号是猜的或没读到（来源："
                        + (mSrc.Length == 0 ? "未读到" : mSrc)
                        + "）。选中这一行 → 点顶部「定位图名/图号」框一下即可校准。";
                }
            }
            ComputeErrorRows();
            MarkDuplicates();
            ApplyFilter();
            UpdateStat();
            UpdateConfirmButton();
            // 清单被删行 / 排序 / 上移下移后，图上的大数字跟着新顺序更新，避免看到的序号与导出顺序不符
            SheetOrderOverlay.RefreshIfVisible(_items);
            LastRefreshMs = sw.ElapsedMilliseconds;
        }

        /// <summary>算出导出前检查会报错的行号集合（不含输出目录检查：只看单张图纸自身问题）。</summary>
        private void ComputeErrorRows()
        {
            _errorRows = new HashSet<int>();
            try
            {
                PreflightResult chk = BatchEngine.PreflightCheck(_items, "", _cfg);
                foreach (PreflightIssue iss in chk.Issues)
                    if (iss.Severity == PreflightSeverity.Error && iss.RowIndex >= 0)
                        _errorRows.Add(iss.RowIndex);
            }
            catch {}
        }

        /// <summary>重复图号集合与重复文件名集合（忽略大小写）。</summary>
        private void DupSets(out HashSet<string> dnDup, out HashSet<string> fileDup)
        {
            Dictionary<string, int> dn = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, int> fl = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (SheetItem s in _items)
            {
                string d = (s.DrawNo?? "").Trim();
                string f = (s.FileStem?? "").Trim();
                if (d.Length > 0) { if (!dn.ContainsKey(d)) dn[d] = 0; dn[d]++;}
                if (f.Length > 0) { if (!fl.ContainsKey(f)) fl[f] = 0; fl[f]++;}
            }
            dnDup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            fileDup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, int> kv in dn) if (kv.Value > 1) dnDup.Add(kv.Key);
            foreach (KeyValuePair<string, int> kv in fl) if (kv.Value > 1) fileDup.Add(kv.Key);
        }

        /// <summary>图号/文件名重复的以红色显示（参考插件「图号、文件名检错，重复标红」）；空文件名也标红。</summary>
        private void MarkDuplicates()
        {
            HashSet<string> dnDup, fileDup;
            DupSets(out dnDup, out fileDup);
            Color def = _grid.DefaultCellStyle.ForeColor;
            for (int i = 0; i < _items.Count && i < _grid.Rows.Count; i++)
            {
                SheetItem s = _items[i];
                DataGridViewRow row = _grid.Rows[i];
                string d = (s.DrawNo?? "").Trim();
                string f = (s.FileStem?? "").Trim();
                row.Cells[C_DN].Style.ForeColor =
                (d.Length > 0 && dnDup.Contains(d))? Color.Red: def;
                row.Cells[C_FILE].Style.ForeColor =
                (f.Length == 0 || (f.Length > 0 && fileDup.Contains(f)))? Color.Red: def;
            }
        }

        /// <summary>按筛选下拉框隐藏不匹配的行（行号与 _items 下标保持一一对应）。
        /// ★ 筛选变更必须清掉「被隐藏行的选中态」：否则批量/删除/定位仍会作用于看不见的行，
        ///   而确认导出时却导出全部，用户完全无感（审计 P1）。</summary>
        private void ApplyFilter()
        {
            if (_filter == null) return;
            HashSet<string> dnDup, fileDup;
            DupSets(out dnDup, out fileDup);
            int mode = _filter.SelectedIndex; // 0 全部 1 重复图号 2 重复文件名 3 文件名为空 4 异常图纸
            // 隐藏当前单元格所在行会抛异常：先挪开 CurrentCell
            try { if (_grid.CurrentCell != null) _grid.CurrentCell = null; } catch { }
            for (int i = 0; i < _items.Count && i < _grid.Rows.Count; i++)
            {
                SheetItem s = _items[i];
                string d = (s.DrawNo ?? "").Trim();
                string f = (s.FileStem ?? "").Trim();
                bool show = true;
                if (mode == 1) show = d.Length > 0 && dnDup.Contains(d);
                else if (mode == 2) show = f.Length > 0 && fileDup.Contains(f);
                else if (mode == 3) show = f.Length == 0;
                else if (mode == 4) show = _errorRows.Contains(i);
                _grid.Rows[i].Visible = show;
                if (!show) _grid.Rows[i].Selected = false;
            }
        }

        private void SyncRow(int row)
        {
            if (row < 0 || row >= _items.Count || row >= _grid.Rows.Count) return;
            DataGridViewRow gr = _grid.Rows[row];
            SheetItem s = _items[row];
            s.DrawNo = Cell(gr, C_DN);
            s.Title = Cell(gr, C_TITLE);
            s.Rev = Cell(gr, C_REV);
            // 文件名列显示完整 PDF 文件名（xxx.pdf），存回时去掉.pdf 后缀
            string fileRaw = Cell(gr, C_FILE);
            if (fileRaw.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                fileRaw = fileRaw.Substring(0, fileRaw.Length - 4);
            s.FileStem = fileRaw;
            InvalidateDecisionIfTargetChanged(s);   // ★ P0-13：改名后旧的跳过/覆盖决定作废
            // 纸张列是下拉框，只给预设名；同一预设不动（自定义的实测尺寸得以保留），
            // 下拉选「自定义」（不带尺寸）时用本行实测尺寸，不重置成 841×594
            string pn = Cell(gr, C_PAPER);
            if (!string.IsNullOrEmpty(pn))
            {
                string name = pn.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
                PaperSpec cur = s.Config == null ? null : s.Config.Paper;
                if (cur != null && string.Equals(cur.Preset, name, StringComparison.OrdinalIgnoreCase))
                {
                    // 同一预设，不动
                }
                else if (string.Equals(name, "自定义", StringComparison.OrdinalIgnoreCase)
                    && pn.Trim() == "自定义")
                {
                    if (s.Config == null) s.Config = new FrameEntry();
                    s.Config.Paper = MakeCustomPaper(s);
                    // 改纸张，比例就跟回自动（与 ApplyPaperToSelected 同款规则）：
                    // 手动分母清掉，否则 A0 改 A3 后比例还锁在 1:100，整张图打不下、
                    // 只出局部（2026-11-19 真机反馈）。要锁定比例，改完纸张后再填分母。
                    s.Config.ScaleNumerator = 0;
                    s.Config.ScaleDenominator = 0;
                }
                else
                {
                    PaperSpec ps;
                    if (PaperPresets.TryParseDisplay(pn, out ps))
                    {
                        if (s.Config == null) s.Config = new FrameEntry();
                        s.Config.Paper = ps;
                        // 改纸张，比例就跟回自动（同上）。
                        s.Config.ScaleNumerator = 0;
                        s.Config.ScaleDenominator = 0;
                    }
                }
            }
            // 注意：这里不读比例格。比例格显示的是自动算出来的“1:100”，
            // 若 SyncRow 把它当成手填分母锁死，之后改纸张比例再也不跟——
            // 预览、定位、点选等操作都会同步全行，全表比例会被一次锁死
            // （2026-11-19 真机反馈：批量设 A3 后比例仍是 1:100* / 1:200*）。
            // 比例只有用户真正双击改了才算手动，见 SyncScaleCell（只从 CellEndEdit 调）。
            // 实时刷新：重复标红、底部统计、确认按钮状态（不重新应用筛选，避免正在改的行突然被隐藏）
            MarkDuplicates();
            UpdateStat();
            UpdateConfirmButton();
        }

        /// <summary>比例格只有用户真正双击改了才算手动（只从 OnCellEndEdit 调，SyncRow 不调）。
        /// 接受「1:100」「1:100*」「100」，清空=自动；填的值与自动算出的分母相同
        /// 时恢复自动（不锁死——否则只是打开格子看一眼也会把自动比例锁成手动）。</summary>
        private void SyncScaleCell(int row)
        {
            if (row < 0 || row >= _items.Count || row >= _grid.Rows.Count) return;
            SheetItem s = _items[row];
            string denRaw = Cell(_grid.Rows[row], C_DEN);
            double den;
            if (ParseDenCell(denRaw, out den))
            {
                double autoDen = EffectiveDenAuto(s);
                if (autoDen > 0 && Math.Abs(den - autoDen) < 0.001)
                {
                    // 填的值就是自动值，恢复自动，不锁死
                    if (s.Config != null) { s.Config.ScaleNumerator = 0; s.Config.ScaleDenominator = 0; }
                }
                else if (_cfg != null && _cfg.ScaleMode == ScaleMode.AutoFromFrame)
                {
                    // 第十一轮：自动模式下手动分母不生效，填了也不存，避免又锁死。
                    // 要锁定比例，先在打印设置里把出图比例改成「自定义比例」。
                    Ui.Warn("当前是「自动按图框反算比例」模式，手动分母不会生效；要锁定比例，请先在打印设置里把出图比例改成「自定义比例」。");
                }
                else
                {
                    if (s.Config == null) s.Config = new FrameEntry();
                    s.Config.ScaleNumerator = 1;
                    s.Config.ScaleDenominator = den;
                }
            }
            else if (s.Config != null)
            {
                s.Config.ScaleNumerator = 0;
                s.Config.ScaleDenominator = 0;
            }
            RefreshGrid();
            if (row >= 0 && row < _grid.Rows.Count) _grid.Rows[row].Selected = true;
        }

        /// <summary>单元格编辑结束：先同步整行；只有比例格是用户真正改了才按手动处理
        /// （SyncRow 不读比例格，见 SyncScaleCell）。</summary>
        private void OnCellEndEdit(DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _items.Count) return;
            // ★ 第二轮：记住「这一行的图号/图名是人工改的」，供「定位图名/图号」批量重读时跳过。
            //   必须在 SyncRow（把格子值写回对象）之前比较，否则永远相等、记不下来。
            if (e.ColumnIndex == C_DN || e.ColumnIndex == C_TITLE)
            {
                SheetItem s0 = _items[e.RowIndex];
                string now = Cell(_grid.Rows[e.RowIndex], e.ColumnIndex);
                if (e.ColumnIndex == C_DN)
                {
                    if (!string.Equals(now, s0.DrawNo ?? "", StringComparison.Ordinal)) s0.ManualDrawNo = true;
                }
                else
                {
                    if (!string.Equals(now, s0.Title ?? "", StringComparison.Ordinal)) s0.ManualTitle = true;
                }
            }
            SyncRow(e.RowIndex);
            if (e.ColumnIndex == C_DEN) SyncScaleCell(e.RowIndex);
        }

        private static string Cell(DataGridViewRow r, int c)
        {
            return r.Cells[c].Value == null? "": r.Cells[c].Value.ToString().Trim();
        }

        private void OnCellClick(DataGridViewCellEventArgs e)
        {
            // ★ P0-7：行内按钮已改由 CellMouseDown 处理（只认左键），这里不再做任何动作，
            //   避免右键点击也触发删除。
        }

        /// <summary>行内删除按钮：删掉指定行并按新顺序重编序号（序号必须与导出顺序一致）。</summary>
        private void DeleteRowAt(int row)
        {
            if (row < 0 || row >= _items.Count) return;
            SheetItem s = _items[row];
            string label = (s.DrawNo ?? "") + " " + (s.Title ?? "");
            _items.RemoveAt(row);
            RenumberIndex();
            RefreshGrid();
            if (_items.Count == 0) Ui.Warn("清单已空。已删除「" + label.Trim() + "」。");
        }

        /// <summary>按当前顺序重编 Index（目录/结果/汇总/合并顺序都以它为准）。</summary>
        private void RenumberIndex()
        {
            for (int i = 0; i < _items.Count; i++) _items[i].Index = i + 1;
        }

        /// <summary>纸张下拉框改了值：写回该行并重算文件名，比例列跟着纸张变；刷新推迟到当前
        /// 单元格事件结束后再做，避免在提交中途清行。</summary>
        private void OnCellValueChanged(DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _items.Count) return;
            if (e.ColumnIndex != C_PAPER) return;
            SyncRow(e.RowIndex);
            SheetItem s = _items[e.RowIndex];
            s.FileStem = Naming.BuildFileName(s, _cfg, e.RowIndex + 1);
            InvalidateDecisionIfTargetChanged(s);   // ★ P0-13：改纸张导致文件名变，旧决定作废
            int row = e.RowIndex;
            BeginInvoke(new Action(delegate
            {
                if (IsDisposed || !IsHandleCreated) return;
                RefreshGrid();
                if (row >= 0 && row < _grid.Rows.Count) _grid.Rows[row].Selected = true;
            }));
        }

        private void PaintRowNo(DataGridViewRowPostPaintEventArgs e)
        {
            // 序号列已显示，这里不重复绘制；保留钩子以便将来加行号图标
        }

        private List<int> SelectedIndices()
        {
            List<int> idx = new List<int>();
            foreach (DataGridViewRow r in _grid.SelectedRows)
                if (r.Index >= 0 && r.Index < _items.Count) idx.Add(r.Index);
            idx.Sort();
            return idx;
        }

        private List<int> VisibleIndices()
        {
            List<int> v = new List<int>();
            for (int i = 0; i < _grid.Rows.Count; i++)
                if (_grid.Rows[i].Visible) v.Add(i);
            return v;
        }

        /// <summary>批量操作的目标行：选中了就只改选中行，没选中就改全部可见行（筛选后只改筛出来的行）。</summary>
        private List<int> TargetIndices()
        {
            List<int> idx = SelectedIndices();
            if (idx.Count > 0) return idx;
            return VisibleIndices();
        }

        private List<SheetItem> SelectedItems()
        {
            List<SheetItem> sel = new List<SheetItem>();
            foreach (int i in SelectedIndices()) sel.Add(_items[i]);
            return sel;
        }

        /// <summary>
        /// 生成一张「自定义」纸张（P0-8）。
        /// ★ 绝不能直接拿模型实测尺寸当纸张尺寸：s.WidthMm 是「纸张 × 插入比例」的模型尺寸，
        ///   A0 图框 1:100 插入时它是 118900mm，选「自定义」会变成 118900×84100mm 的「纸」，
        ///   自动比例约 1:1，预览和导出全错。
        /// 还原顺序：① 当前纸张就是自定义 → 保留它的尺寸；
        ///           ② 否则按「模型尺寸 ÷ 当前有效比例分母」还原出真实纸张尺寸；
        ///           ③ 还原不出来（ScaleToFit / 1:1 等无数字比例）→ 保留当前纸张尺寸。
        /// </summary>
        private PaperSpec MakeCustomPaper(SheetItem s)
        {
            PaperSpec cur = s.Config == null ? null : s.Config.Paper;
            if (cur != null && cur.IsCustom && cur.WidthMm > 0 && cur.HeightMm > 0
                && cur.WidthMm <= 10000 && cur.HeightMm <= 10000)
                return cur.Clone();

            double den = EffectiveDen(s);
            if (den > 0 && s.WidthMm > 0 && s.HeightMm > 0)
            {
                double w = s.WidthMm / den, h = s.HeightMm / den;
                if (w > 0 && h > 0 && w <= 10000 && h <= 10000)
                    return new PaperSpec { Preset = "自定义", WidthMm = w, HeightMm = h, IsCustom = true };
            }

            PaperSpec fallback = cur != null ? cur.Clone() : PaperPresets.Get("A1");
            fallback.Preset = "自定义";
            fallback.IsCustom = true;
            return fallback;
        }

        /// <summary>批量操作前的统一确认：明确告诉用户「将改 N 张」，避免点一下就改掉全部可见行。</summary>
        private bool ConfirmBatch(string action, int count)
        {
            if (count <= 0) { Ui.Warn("清单为空"); return false; }
            return MessageBox.Show("即将" + action + " " + count + " 张图纸，确定继续吗？",
                "批量操作确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }

        private void ApplyPaperToSelected()
        {
            List<int> idx = TargetIndices();
            if (!ConfirmBatch("把纸张改成「" + (_paper.Text ?? "").Trim() + "」", idx.Count)) return;
            string pt = (_paper.Text ?? "").Trim();
            PaperSpec ps = PaperPresets.Get(pt);
            if (ps == null) return;
            int keptManual = 0;
            foreach (int i in idx)
            {
                // ★ 2026-12-12 第三轮：改纸张只重算「按命名规则算出来的」文件名，
                //   用户手改过的文件名绝不覆盖（审计 P1：旧实现无条件 BuildFileName，
                //   用户改了 12 张的文件名，批量把 A0 改成 A3 之后全部被打回默认名）。
                //   判定方法：现名 ≠ 用改之前的配置按规则算出的名字 = 手改过。
                string oldStem = Naming.BuildFileName(_items[i], _cfg, i + 1);
                bool handEdited = !string.Equals((_items[i].FileStem ?? "").Trim(),
                                                 (oldStem ?? "").Trim(), StringComparison.Ordinal);

                if (_items[i].Config == null) _items[i].Config = new FrameEntry();
                // ★ P0-8：选「自定义」时用还原后的真实纸张尺寸，绝不能用模型实测尺寸
                if (pt == "自定义")
                    _items[i].Config.Paper = MakeCustomPaper(_items[i]);
                else
                    // ★ 每行独立一份 PaperSpec：旧实现多行共享同一个对象，改一张串改全部（审计 P2）
                    _items[i].Config.Paper = ps.Clone();
                // 改纸张，比例就跟回自动：手动分母清掉，否则 A0 改 A3 后比例还锁在
                // 1:100，整张图打不下、只出局部（2026-11-19 真机反馈：A0→A3 只打了局部）。
                // 要锁定比例，改完纸张后再在比例格里填分母（或顶部「应用比例」）。
                _items[i].Config.ScaleNumerator = 0;
                _items[i].Config.ScaleDenominator = 0;
                // 文件名里的「图框大小」取自纸张：改纸张必须同步重算文件名，
                // 否则纸张列变了、文件名还留着旧的 _自定义（2026-11-19 真机反馈）。
                // 手改过的名字跳过重算，只计数，事后明确告知。
                if (handEdited) keptManual++;
                else _items[i].FileStem = Naming.BuildFileName(_items[i], _cfg, i + 1);
                InvalidateDecisionIfTargetChanged(_items[i]);   // ★ P0-13
            }
            RenumberIndex();
            RefreshGrid();
            if (keptManual > 0)
                Ui.Info("已改纸张。其中 " + keptManual + " 行的文件名是你手动改过的，已保留不动；"
                    + "要按新纸张重新生成文件名，选中这些行点右键「应用命名规则」。");
        }

        private void ApplyDenToSelected()
        {
            List<int> idx = TargetIndices();
            if (idx.Count == 0) { Ui.Warn("清单为空"); return;}
            double den;
            if (!double.TryParse(_den.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out den) || den < 0)
            { Ui.Warn("比例分母请填大于等于 0 的数字，例如 100；填 0 = 清回自动"); return;}
            if (!ConfirmBatch(den == 0 ? "把比例清回自动" : ("把比例锁定为 1:" + den.ToString("0.####", CultureInfo.InvariantCulture)), idx.Count)) return;
            // 第十一轮：自动模式下填正数分母不生效（行级手动分母不存），提示改模式；
            // 填 0 本来就是清回自动，照常执行（正好清掉旧清单里被锁死的行）。
            if (den > 0 && _cfg != null && _cfg.ScaleMode == ScaleMode.AutoFromFrame)
            {
                Ui.Warn("当前是「自动按图框反算比例」模式，手动分母不会生效；要锁定比例，请先在打印设置里把出图比例改成「自定义比例」。");
                return;
            }
            foreach (int i in idx)
            {
                if (_items[i].Config == null) _items[i].Config = new FrameEntry();
                // 填 0 = 清回自动（解锁被锁死的行）；填正数 = 锁定手动比例
                if (den == 0)
                {
                    _items[i].Config.ScaleNumerator = 0;
                    _items[i].Config.ScaleDenominator = 0;
                }
                else
                {
                    // 与自动值相同就不锁（见 SyncScaleCell 的同款规则），否则只是打开看一眼也会锁死
                    double autoDen = EffectiveDenAuto(_items[i]);
                    if (autoDen > 0 && Math.Abs(den - autoDen) < 0.001)
                    {
                        _items[i].Config.ScaleNumerator = 0;
                        _items[i].Config.ScaleDenominator = 0;
                    }
                    else
                    {
                        _items[i].Config.ScaleNumerator = 1;
                        _items[i].Config.ScaleDenominator = den;
                    }
                }
            }
            RefreshGrid();
        }

        /// <summary>应用命名规则：按当前命名模板重新生成选中行（没选中则全部可见行）的文件名。</summary>
        private void ApplyNamingToSelected()
        {
            List<int> idx = TargetIndices();
            if (!ConfirmBatch("按命名规则重算文件名", idx.Count)) return;
            foreach (int i in idx)
            {
                _items[i].FileStem = Naming.BuildFileName(_items[i], _cfg, i + 1);
                InvalidateDecisionIfTargetChanged(_items[i]);   // ★ P0-13
            }
            RefreshGrid();
        }

        private void DeleteSelected()
        {
            List<int> idx = SelectedIndices();
            if (idx.Count == 0) { Ui.Warn("请先选中要删除的行"); return;}
            if (!ConfirmBatch("删除", idx.Count)) return;
            // ★ 先按下标降序删：按 SelectedRows 的枚举顺序删会删错行（审计 P2）
            idx.Sort();
            for (int i = idx.Count - 1; i >= 0; i--) _items.RemoveAt(idx[i]);
            RenumberIndex();
            RefreshGrid();
        }

        /// <summary>上移/下移：选中的多行一起移动一格。做法：按显示顺序扫一遍，选中的行只有当
        /// 相邻（上/下）一行没被选中时才跟它交换——这样连续选中的一块整体平移、相对顺序不变；
        /// 已到顶/到底的行不动，其余选中的行照常移动。移动后恢复全部选中。</summary>
        private void MoveRow(int delta)
        {
            List<SheetItem> sel = SelectedItems();
            if (sel.Count == 0) { Ui.Warn("请先选中要移动的行"); return;}
            HashSet<SheetItem> selSet = new HashSet<SheetItem>(sel);
            List<int> visible = VisibleIndices();
            if (delta < 0)
            {
                // 上移：从上往下扫；选中的行只有当上面一行没被选中时才上移一格
                for (int p = 1; p < visible.Count; p++)
                {
                    int cur = visible[p], above = visible[p - 1];
                    if (selSet.Contains(_items[cur]) && !selSet.Contains(_items[above]))
                    {
                        SheetItem tmp = _items[cur]; _items[cur] = _items[above]; _items[above] = tmp;
                        visible[p] = above; visible[p - 1] = cur;
                    }
                }
            }
            else
            {
                // 下移：从下往上扫；选中的行只有当下面一行没被选中时才下移一格
                for (int p = visible.Count - 2; p >= 0; p--)
                {
                    int cur = visible[p], below = visible[p + 1];
                    if (selSet.Contains(_items[cur]) && !selSet.Contains(_items[below]))
                    {
                        SheetItem tmp = _items[cur]; _items[cur] = _items[below]; _items[below] = tmp;
                        visible[p] = below; visible[p + 1] = cur;
                    }
                }
            }
            RenumberIndex();
            RefreshGrid();
            foreach (SheetItem s in sel)
            {
                int i = _items.IndexOf(s);
                if (i >= 0 && i < _grid.Rows.Count) _grid.Rows[i].Selected = true;
            }
        }

        /// <summary>排序：默认顺序 = 扫描顺序（Seq）；图号/图名用自然排序；纸张按面积再按名称。排序后恢复选中。</summary>
        private void SortList()
        {
            if (_items.Count <= 1) return;
            List<SheetItem> sel = SelectedItems();
            int mode = _sort.SelectedIndex;
            SortItemsBy(mode);
            RenumberIndex();
            RefreshGrid();
            foreach (SheetItem s in sel)
            {
                int idx = _items.IndexOf(s);
                if (idx >= 0 && idx < _grid.Rows.Count) _grid.Rows[idx].Selected = true;
            }
            // ★ 第三轮：原版「序号、顺序设置」选完就记住。0~3 是全局偏好，写回配置；
            //   4/5 是本清单临时视图，不污染全局设置。
            if (mode >= 0 && mode <= 3)
            {
                SortMode want = SortModeOfIndex(mode);
                if (_cfg.SortMode != want)
                {
                    _cfg.SortMode = want;
                    try { _cfg.Save(); } catch (Exception ex) { Logger.Verbose("记住排序方式失败：" + ex.Message); }
                }
            }
            // ★ 排序变了，图上红框里的数字必须跟着变（原版要求：红框数字 = 最终打印顺序）。
            try { SheetOrderOverlay.RefreshIfVisible(_items); } catch (Exception ex) { Logger.Verbose("排序后刷新编号失败：" + ex.Message); }
        }

        /// <summary>下拉索引 ↔ 配置里的 SortMode（只覆盖 0~3；4 图名 / 5 纸张 / 6 文件名是清单局部排序）。</summary>
        internal static int SortIndexOf(SortMode m)
        {
            if (m == SortMode.DrawNo) return 1;
            if (m == SortMode.BlockPosition) return 2;
            if (m == SortMode.LayoutOrder) return 3;
            return 0;
        }

        private static SortMode SortModeOfIndex(int i)
        {
            if (i == 1) return SortMode.DrawNo;
            if (i == 2) return SortMode.BlockPosition;
            if (i == 3) return SortMode.LayoutOrder;
            return SortMode.Priority;
        }

        /// <summary>真正重排 _items（不改网格、不改选中）。
        /// mode：0~3 走 FrameScanner.Sort（与原版两种排序规则一致）；4 图名；5 纸张；6 文件名（仅列头用）。</summary>
        private void SortItemsBy(int mode)
        {
            if (mode >= 0 && mode <= 3)
            {
                // ★ 复用扫描器里的排序内核（含图框优先级 / 图中位置两种原版规则），
                //   不在这里重写一遍，避免两处规则不一致。
                SortMode keep = _cfg.SortMode;
                List<SheetItem> sorted;
                try
                {
                    _cfg.SortMode = SortModeOfIndex(mode);
                    sorted = FrameScanner.Sort(_items, _cfg);
                }
                finally { _cfg.SortMode = keep; }
                _items.Clear();
                _items.AddRange(sorted);
                return;
            }
            if (mode == 4)
            {
                List<SheetItem> sorted = FrameScanner.NaturalSort(_items, x => x.Title ?? "");
                _items.Clear(); _items.AddRange(sorted);
            }
            else if (mode == 5)
            {
                _items.Sort(delegate(SheetItem a, SheetItem b)
                {
                    int c = PaperArea(a).CompareTo(PaperArea(b));
                    if (c != 0) return c;
                    return string.Compare(PaperDisplay(a), PaperDisplay(b), StringComparison.OrdinalIgnoreCase);
                });
            }
            else if (mode == 6)
            {
                List<SheetItem> sorted = FrameScanner.NaturalSort(_items, x => x.FileStem ?? "");
                _items.Clear(); _items.AddRange(sorted);
            }
            else
            {
                _items.Sort(delegate(SheetItem a, SheetItem b) { return a.Seq.CompareTo(b.Seq); });
            }
        }

        /// <summary>
        /// 点列头排序（唯一允许的排序入口）。
        /// ★ P0-7：只能改 _items 再 RefreshGrid；网格内置排序必须全程关闭（SortMode=NotSortable）。
        /// 同值重选也要生效：旧实现靠 _sort.SelectedIndex 触发 SelectedIndexChanged，
        /// 已经选中的项再点一次不会触发，等于没反应（审计 P2）。
        /// </summary>
        private void SortByColumn(int columnIndex)
        {
            if (_items.Count <= 1) return;
            int mode;
            if (columnIndex == C_DN) mode = 1;
            else if (columnIndex == C_TITLE) mode = 4;
            else if (columnIndex == C_PAPER) mode = 5;
            else if (columnIndex == C_FILE) mode = 6;
            else return;   // 序号/预览/版次/状态/方向/删除列不排序

            List<SheetItem> sel = SelectedItems();
            SortItemsBy(mode);
            RenumberIndex();
            // 同步下拉显示（不依赖它的 SelectedIndexChanged）。本清单独有的图名/纸张/文件名排序，
            // 下拉里没有对应项时保持原选择，也不写回配置。
            if (_sort != null && mode <= 3 && _sort.SelectedIndex != mode)
            {
                _sort.SelectedIndexChanged -= _sortHandler;
                _sort.SelectedIndex = mode;
                _sort.SelectedIndexChanged += _sortHandler;
            }
            RefreshGrid();
            foreach (SheetItem s in sel)
            {
                int idx = _items.IndexOf(s);
                if (idx >= 0 && idx < _grid.Rows.Count) _grid.Rows[idx].Selected = true;
            }
            try { SheetOrderOverlay.RefreshIfVisible(_items); } catch (Exception ex) { Logger.Verbose("排序后刷新编号失败：" + ex.Message); }
        }

        /// <summary>
        /// ★ 第三轮（参照原版「序号、顺序设置」）：序号格式小窗 —— 位数 / 起始 / 前缀 / 后缀。
        /// 改完立刻重算全清单文件名，并把设置写回配置（下次打开还是这套格式）。
        /// 因为会覆盖手工改过的文件名，所以先明确告知会重算几张、用户点确定才动手。
        /// </summary>
        private void EditIndexFormat()
        {
            try { _grid.EndEdit(); } catch { }
            int digits, startNum; string pre, suf;
            using (IndexFormatForm f = new IndexFormatForm(_cfg))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                digits = f.Digits; startNum = f.StartValue; pre = f.Prefix; suf = f.Suffix;
            }
            bool changed = digits != _cfg.IndexDigits || startNum != _cfg.IndexStart
                || (pre ?? "") != (_cfg.IndexPrefix ?? "") || (suf ?? "") != (_cfg.IndexSuffix ?? "");
            if (!changed) return;
            if (_items.Count > 0)
            {
                DialogResult ok = MessageBox.Show(
                    "序号格式会应用到清单里全部 " + _items.Count + " 张图纸，\r\n"
                    + "包括你在表格里手工改过的文件名（会被重新生成）。\r\n\r\n继续吗？",
                    "序号格式", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                if (ok != DialogResult.Yes) return;
            }
            _cfg.IndexDigits = digits;
            _cfg.IndexStart = startNum;
            _cfg.IndexPrefix = pre;
            _cfg.IndexSuffix = suf;
            try { _cfg.Save(); } catch (Exception ex) { Logger.Verbose("保存序号格式失败：" + ex.Message); }
            for (int i = 0; i < _items.Count; i++)
                _items[i].FileStem = Naming.BuildFileName(_items[i], _cfg, i + 1);
            MarkDuplicates();
            RefreshGrid();
            UpdateStat();
        }

        /// <summary>图号重排：按当前顺序给目标行（选中行，没选就全部可见行）重新编号为 图号前缀+序号。</summary>
        private void Renumber()
        {
            if (_items.Count == 0) return;
            List<int> idx = TargetIndices();
            string prefix = "T-";
            if (DialogResult.OK!= InputBox("图号重排", "输入新图号前缀（序号自动从 1 递增）:", ref prefix)) return;
            int n = 1;
            foreach (int i in idx)
            {
                _items[i].DrawNo = prefix + n.ToString("00");
                n++;
            }
            RefreshGrid();
        }

        /// <summary>预览单张：点某行的「预览」，按当前这行的纸张/比例设置，用与导出完全相同的
        /// 请求打一份临时 PDF 并用系统默认阅读器打开——预览的就是最终要交付的 PDF。
        /// 不依赖本机有没有图片打印机（精简版 AutoCAD/天正常常一个都没有）。
        /// 预览 PDF 只写系统临时目录，绝不碰输出目录、绝不覆盖真实文件。</summary>
        private void PreviewRow(int row)
        {
            if (row < 0 || row >= _items.Count) return;
            // 先把正在编辑的单元格提交回 _items，否则预览用的是旧纸张/旧比例
            try { _grid.EndEdit(); } catch { }
            for (int i = 0; i < _items.Count; i++) SyncRow(i);
            SheetItem s = _items[row];
            string err = "";
            string pdf = "";
            try
            {
                Cursor = Cursors.WaitCursor;
                PlotRequest req = BatchEngine.BuildSinglePreviewRequest(s, _cfg);
                if (req == null) err = "打印请求为空";
                // ★ 第十三轮（检查报告 P1-4）：预览与导出的介质判定必须一致。
                //   旧预览不查 MediaMissing，介质缺失时照样用默认纸打出一份 PDF 给人看，
                //   等真导出才逐张失败——预览反而误导人。
                else if (req.MediaMissing)
                    err = "设备「" + req.Device + "」里没有这张图（"
                        + s.WidthMm.ToString("0") + "×" + s.HeightMm.ToString("0")
                        + "mm）需要的纸张，导出同样会失败。请先补介质或改打印设备。";
                else pdf = Plotter.RenderPreviewPdf(req, out err);
            }
            catch (Exception ex) { err = ex.Message; Logger.Verbose("单张预览失败：" + ex.Message); }
            finally { Cursor = Cursors.Default; }
            if (string.IsNullOrEmpty(pdf)) { Ui.Warn("预览生成失败：" + err); return; }

            string caption = (s.DrawNo ?? "") + " " + (s.Title ?? "") + " · " + PaperDisplay(s) + " · " + ScaleText(s);
            string openErr = "";
            if (!Plotter.OpenWithDefaultApp(pdf, out openErr))
            {
                Ui.Warn("预览 PDF 已生成，但没能自动打开：\n" + openErr + "\n\n预览文件位置：\n" + pdf);
            }
            else
            {
                AcadUtil.Say("预览 PDF 已打开：" + caption + "（临时文件，不影响正式导出）");
            }
            RefreshGrid();
        }

        // ================================================================ 第二轮：重新框选 / 预览 / 定位校准
        /// <summary>
        /// 「重新框选」：关掉清单回图上重框，外层会再跑一轮框选+扫描。
        /// 不丢图框库、不丢设置；清单里的本次改动会重建（先问一句）。
        /// </summary>
        private void Reselect()
        {
            if (_items.Count > 0)
            {
                DialogResult r = MessageBox.Show(
                    "重新框选会按新范围重新扫描，当前清单（" + _items.Count + " 张）里改过的图号/纸张/删行会重建。\r\n\r\n继续吗？",
                    "重新框选", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }
            try { _grid.EndEdit(); } catch { }
            if (!DocOk()) return;
            ReselectRequested = true;
            Confirmed = false;
            SheetOrderOverlay.Clear();
            AcadUtil.ClearHighlight();
            // 非模态：外层命令早已返回，交给回调重新走一轮「选择 → 扫描 → 清单」。
            if (ReselectHandler != null) { ReselectHandler(this); return; }
            Close();
        }

        /// <summary>取消按钮：非模态时也要清图上标记与高亮。</summary>
        private void CancelForm()
        {
            if (!DocOk()) return;
            Confirmed = false;
            if (CancelHandler != null) { CancelHandler(this); return; }
            Close();
        }

        /// <summary>预览选中：把选中的行（可多选）按各自纸张/比例出临时 PDF，合成一本打开。</summary>
        private void PreviewSelected()
        {
            List<int> idx = SelectedIndices();
            if (idx.Count == 0) { Ui.Warn("请先选中要预览的行（按住 Ctrl 可多选）"); return; }
            PreviewMany(idx, "预览选中");
        }

        /// <summary>预览全部：按清单顺序把全部图纸出成一本临时 PDF 打开翻看。</summary>
        private void PreviewAll()
        {
            if (_items.Count == 0) { Ui.Warn("清单为空，没有可预览的图纸"); return; }
            List<int> all = new List<int>();
            for (int i = 0; i < _items.Count; i++) all.Add(i);
            PreviewMany(all, "预览全部");
        }

        /// <summary>
        /// 逐张出临时 PDF 再合成一本打开。
        /// ★ 与正式导出共用 BatchEngine.BuildSinglePreviewRequest + Plotter.RenderPreviewPdf，
        ///   纸张/比例/留白/方向/样式完全同一套，预览所见 = 导出所得。
        /// ★ 纸张边就是 PDF 页边：图框是否布满、边线有没有被裁、留白多少，直接看页面即可。
        /// ★ 某张失败不静默跳过：逐张列明「第几张 图号 图名：原因」，成功的照常出。
        /// ★ 生成期间不 DoEvents（不给重入机会），只刷新统计文字提示进度。
        /// </summary>
        private void PreviewMany(List<int> rows, string title)
        {
            if (_previewing) return;
            if (AcadUtil.Ed == null) { Ui.Warn("没有打开的图纸"); return; }
            _previewing = true;
            string oldStat = _stat.Text;
            try
            {
                try { _grid.EndEdit(); } catch { }
                for (int i = 0; i < _items.Count; i++) SyncRow(i);

                List<string> pdfs = new List<string>();
                List<string> failed = new List<string>();
                Cursor = Cursors.WaitCursor;
                for (int k = 0; k < rows.Count; k++)
                {
                    int i = rows[k];
                    if (i < 0 || i >= _items.Count) continue;
                    SheetItem s = _items[i];
                    _stat.Text = title + "：正在生成第 " + (k + 1) + " / " + rows.Count + " 张…";
                    try { _stat.Refresh(); } catch { }
                    string err = "", pdf = "";
                    try
                    {
                        PlotRequest req = BatchEngine.BuildSinglePreviewRequest(s, _cfg);
                        if (req == null) err = "打印请求为空";
                        else if (req.MediaMissing)
                            err = "设备「" + req.Device + "」里没有这张图需要的纸张，导出同样会失败（请先补介质）";
                        else pdf = Plotter.RenderPreviewPdf(req, out err);
                    }
                    catch (Exception ex) { err = ex.Message; }
                    if (string.IsNullOrEmpty(pdf))
                        failed.Add("第 " + (i + 1) + " 张 " + ((s.DrawNo ?? "") + " " + (s.Title ?? "")).Trim() + "：" + err);
                    else { pdfs.Add(pdf); _previewTemp.Add(pdf); }
                }
                _stat.Text = title + "：已生成 " + pdfs.Count + " 张" + (failed.Count > 0 ? "，失败 " + failed.Count + " 张" : "") + "…";
                try { _stat.Refresh(); } catch { }

                if (pdfs.Count == 0)
                {
                    Ui.Warn(title + " 全部失败，没有可打开的文件。\r\n\r\n" + string.Join("\r\n", failed.ToArray()));
                    return;
                }

                string openPath = pdfs[0];
                if (pdfs.Count > 1)
                {
                    string dir = Path.Combine(Path.GetTempPath(), "MPlotPrintPreview");
                    try { Directory.CreateDirectory(dir); } catch { }
                    string merged = Path.Combine(dir, "preview_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")
                        + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".pdf");
                    string merr = "";
                    bool ok = false;
                    try { ok = BuiltInPdfMerge.Merge(pdfs, merged, out merr); }
                    catch (Exception ex) { merr = ex.Message; }
                    if (ok && File.Exists(merged)) { openPath = merged; _previewTemp.Add(merged); }
                    else
                    {
                        Ui.Warn("预览合成一本失败，先打开第一张。\r\n原因：" + merr
                            + "\r\n\r\n各张临时 PDF 都已生成，位置：\r\n" + Path.GetDirectoryName(pdfs[0]));
                    }
                }

                string openErr = "";
                if (!Plotter.OpenWithDefaultApp(openPath, out openErr))
                    Ui.Warn("预览 PDF 已生成，但没能自动打开：\r\n" + openErr + "\r\n\r\n文件位置：\r\n" + openPath);
                else
                    AcadUtil.Say(title + "：已生成 " + pdfs.Count + " 张" + (pdfs.Count > 1 ? "（合成一本）" : "") + "，已打开。临时文件，不影响正式导出。");

                if (failed.Count > 0)
                    MessageBox.Show("以下 " + failed.Count + " 张预览失败（其余 " + pdfs.Count + " 张已生成）：\r\n\r\n"
                                    + string.Join("\r\n", failed.ToArray()),
                                    title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _previewing = false;
                Cursor = Cursors.Default;
                _stat.Text = oldStat;
                UpdateStat();
            }
        }

        /// <summary>
        /// 「定位图名/图号」——图名或图号读错时的直达校准（第二轮新增）。
        ///
        /// 为什么需要：自动识别进来的图框，图号/图名常常是按 Tag 猜的，猜错只能手改文字，
        /// 或者进「管理图框库」重录再全图重扫（那还会覆盖手工修改）。这里给一条最短路径：
        ///   选中读错的那行 → 点本按钮 → 回图上先框「图号」范围、再框「图名」范围
        ///   → 读到的文字当场给你确认（不对可重框）→ 存成该块名的区域与锚点
        ///   → 只重读清单里同块名的行，不重扫全图、不丢删行/排序/纸张修改。
        /// 坐标按块局部包围盒归一化（P0-6 逆变换），旋转/镜像图框同样正确。未知块会新建库条目入库。
        /// 手工改过图号/图名的行不覆盖，并报「跳过几行」。
        /// </summary>
        private void LocateFields()
        {
            if (!DocOk()) return;
            if (AcadUtil.Ed == null) { Ui.Warn("没有打开的图纸"); return; }
            if (_items.Count == 0) { Ui.Warn("清单是空的，没有可校准的图纸"); return; }
            // ★ 第四轮：不再因为「没选中 / 多选」弹窗打断。清单默认已选中第一行；
            //   这里再兜一次底：当前行优先，其次第一行，多选只用其中第一行。
            List<int> idx = SelectedIndices();
            int row;
            if (idx.Count > 0) row = idx[0];
            else if (_grid.CurrentRow != null && _grid.CurrentRow.Index >= 0
                     && _grid.CurrentRow.Index < _items.Count) row = _grid.CurrentRow.Index;
            else row = 0;
            if (_grid.Rows.Count > row && !_grid.Rows[row].Selected)
            {
                _grid.ClearSelection();
                _grid.Rows[row].Selected = true;
            }
            try { _grid.EndEdit(); } catch { }
            for (int i = 0; i < _items.Count; i++) SyncRow(i);

            SheetItem s = _items[row];
            if (s.BlockId.IsNull)
            {
                Ui.Warn("这一行不是图框块（矩形兜底或手动框选进来的），没有块可以定位。\r\n请直接双击「图号」「图名」单元格改文字。");
                return;
            }
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { Ui.Warn("没有打开的图纸"); return; }

            FrameScanner.FrameGeom geom = null;
            ObjectId ownerBtr = ObjectId.Null;
            string blockName = s.BlockName ?? "";
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                try
                {
                    BlockReference br = tr.GetObject(s.BlockId, OpenMode.ForRead) as BlockReference;
                    if (br != null)
                    {
                        geom = FrameScanner.BuildGeom(br, tr, s.WindowWcs);
                        ownerBtr = br.OwnerId;
                    }
                }
                catch (Exception ex) { Logger.Warn("定位图名/图号：读取图框块失败 " + ex.Message); }
                tr.Commit();
            }
            if (geom == null) { Ui.Warn("读不到这个图框块，无法校准"); return; }

            double dnx0 = 0, dny0 = 0, dnx1 = 0, dny1 = 0;
            double ttx0 = 0, tty0 = 0, ttx1 = 0, tty1 = 0;
            bool hasDn = false, hasTt = false;
            string dnText = "", ttText = "";

            using (Ui.StartInteraction(this))
            {
                AcadUtil.ZoomToRect(ExpandRect(s.WindowWcs, 0.08));
                AcadUtil.Say("校准「" + ((s.DrawNo ?? "") + " " + (s.Title ?? "")).Trim() + "」：\r\n"
                    + "  ① 先框「图号」所在范围  ② 再框「图名」所在范围\r\n"
                    + "  每步 Esc = 跳过该项，回车 = 不用框选直接结束");

                // ① 图号（最多重框 5 次，避免死循环）
                for (int attempt = 0; attempt < 5 && !hasDn; attempt++)
                {
                    AcadUtil.PickRegionsResult r = AcadUtil.PickRegionsWcsEx(
                        "框选【图号】所在范围（Esc=跳过图号）: ", "", false);
                    if (r.Cancelled || r.Regions.Count == 0) break;
                    Extents2d rect = ClampRect(r.Regions[0], s.WindowWcs);
                    if (!TryToLocalNorm(geom, rect, out dnx0, out dny0, out dnx1, out dny1))
                    { Ui.Warn("这个范围换算不到图框内（可能框到图框外面了），请重框"); continue; }
                    AttrReader.SetScanSpace(ownerBtr);
                    string v = AttrReader.ReadRegionValue(rect, "drawno");
                    AttrReader.SetScanSpace(ObjectId.Null);
                    if (ConfirmRead("图号", v)) { hasDn = true; dnText = v; }
                }

                // ② 图名
                for (int attempt = 0; attempt < 5 && !hasTt; attempt++)
                {
                    AcadUtil.PickRegionsResult r = AcadUtil.PickRegionsWcsEx(
                        "框选【图名】所在范围（Esc=跳过图名）: ", "", false);
                    if (r.Cancelled || r.Regions.Count == 0) break;
                    Extents2d rect = ClampRect(r.Regions[0], s.WindowWcs);
                    if (!TryToLocalNorm(geom, rect, out ttx0, out tty0, out ttx1, out tty1))
                    { Ui.Warn("这个范围换算不到图框内（可能框到图框外面了），请重框"); continue; }
                    AttrReader.SetScanSpace(ownerBtr);
                    string v = AttrReader.ReadRegionValue(rect, "title");
                    AttrReader.SetScanSpace(ObjectId.Null);
                    if (ConfirmRead("图名", v)) { hasTt = true; ttText = v; }
                }
            }
            AttrReader.SetScanSpace(ObjectId.Null);

            if (!hasDn && !hasTt)
            {
                AcadUtil.Say("没有框选任何范围，本次未改动图框库。");
                return;
            }

            // ---- 写回图框库（未知块新建条目入库） ----
            FrameEntry entry = FrameScanner.FindConfig(_lib, blockName);
            bool created = false;
            if (entry == null)
            {
                entry = new FrameEntry
                {
                    BlockName = blockName,
                    NameTemplate = Naming.DefaultTemplate,
                    Priority = _lib.Frames.Count + 1
                };
                entry.Paper = (s.Config != null && s.Config.Paper != null) ? s.Config.Paper.Clone() : new PaperSpec();
                _lib.Frames.Add(entry);
                created = true;
            }
            // 归一化坐标一律写新语义（块局部包围盒），旋转/镜像图框才正确。
            entry.AnchorSpace = 1;
            if (hasDn)
            {
                entry.DnX0 = dnx0; entry.DnY0 = dny0; entry.DnX1 = dnx1; entry.DnY1 = dny1;
                entry.DnAnchorX = (dnx0 + dnx1) / 2; entry.DnAnchorY = (dny0 + dny1) / 2;
                entry.DnSample = dnText; entry.ReadDrawNo = true;
            }
            if (hasTt)
            {
                entry.TtX0 = ttx0; entry.TtY0 = tty0; entry.TtX1 = ttx1; entry.TtY1 = tty1;
                entry.TtAnchorX = (ttx0 + ttx1) / 2; entry.TtAnchorY = (tty0 + tty1) / 2;
                entry.TtSample = ttText; entry.ReadTitle = true;
            }
            try { _lib.Save(); }
            catch (Exception ex) { Ui.Warn("图框库保存失败，本次校准只在本次生效：\r\n" + ex.Message); }

            // ---- 只重读清单里同块名的行（不重扫全图，不动删行/排序/纸张） ----
            int updated = 0, skippedManual = 0, skippedOther = 0;
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                try
                {
                    for (int i = 0; i < _items.Count; i++)
                    {
                        SheetItem it = _items[i];
                        if (!string.Equals(it.BlockName ?? "", blockName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (it.BlockId.IsNull) { skippedOther++; continue; }
                        if (it.ManualDrawNo || it.ManualTitle) { skippedManual++; continue; }
                        try
                        {
                            BlockReference br = tr.GetObject(it.BlockId, OpenMode.ForRead) as BlockReference;
                            if (br == null) { skippedOther++; continue; }
                            AttrReader.SetScanSpace(br.OwnerId);
                            SheetMeta meta = AttrReader.Read(br, tr, entry, it.WindowWcs, true);
                            it.DrawNo = meta.DrawNo ?? "";
                            it.Title = meta.Title ?? "";
                            it.Rev = meta.Rev ?? "";
                            it.Config = entry.Clone();
                            it.MetaSource = "区域校准";
                            it.PosAutoDetected = false;
                            it.FileStem = Naming.BuildFileName(it, _cfg, i + 1);
                            updated++;
                        }
                        catch (Exception ex) { Logger.Warn("重读第 " + (i + 1) + " 行失败：" + ex.Message); skippedOther++; }
                    }
                }
                finally
                {
                    AttrReader.SetScanSpace(ObjectId.Null);
                    tr.Commit();
                }
            }
            RefreshGrid();

            string msg = "已按框选位置校准块「" + blockName + "」：" + (hasDn ? "图号 " + (string.IsNullOrEmpty(dnText) ? "（空）" : dnText) + "  " : "")
                       + (hasTt ? "图名 " + (string.IsNullOrEmpty(ttText) ? "（空）" : ttText) : "")
                       + "\r\n\r\n同块名共更新 " + updated + " 行"
                       + (skippedManual > 0 ? "，跳过 " + skippedManual + " 行（手工改过图号/图名，不覆盖）" : "")
                       + (skippedOther > 0 ? "，跳过 " + skippedOther + " 行（非图框块/读取失败）" : "")
                       + (created ? "\r\n这个块名原来不在图框库，已新建条目保存。" : "\r\n图框库条目已更新。");
            Ui.Info(msg);
        }

        /// <summary>把 WCS 矩形换算成块局部归一化矩形；任一角点换算失败返回 false。</summary>
        private static bool TryToLocalNorm(FrameScanner.FrameGeom geom, Extents2d rect,
                                           out double x0, out double y0, out double x1, out double y1)
        {
            x0 = y0 = x1 = y1 = 0;
            double ax, ay, bx, by;
            if (!geom.WcsToLocalNorm(new Point3d(rect.MinPoint.X, rect.MinPoint.Y, 0), out ax, out ay)) return false;
            if (!geom.WcsToLocalNorm(new Point3d(rect.MaxPoint.X, rect.MaxPoint.Y, 0), out bx, out by)) return false;
            x0 = Math.Min(ax, bx); x1 = Math.Max(ax, bx);
            y0 = Math.Min(ay, by); y1 = Math.Max(ay, by);
            return (x1 - x0) > 1e-6 && (y1 - y0) > 1e-6;
        }

        /// <summary>把框选矩形裁到图框范围内（用户框大了一点也不至于存出 0~1 以外的坐标）。</summary>
        private static Extents2d ClampRect(Extents2d r, Extents2d frame)
        {
            double x0 = Math.Max(Math.Min(r.MinPoint.X, r.MaxPoint.X), Math.Min(frame.MinPoint.X, frame.MaxPoint.X));
            double x1 = Math.Min(Math.Max(r.MinPoint.X, r.MaxPoint.X), Math.Max(frame.MinPoint.X, frame.MaxPoint.X));
            double y0 = Math.Max(Math.Min(r.MinPoint.Y, r.MaxPoint.Y), Math.Min(frame.MinPoint.Y, frame.MaxPoint.Y));
            double y1 = Math.Min(Math.Max(r.MinPoint.Y, r.MaxPoint.Y), Math.Max(frame.MinPoint.Y, frame.MaxPoint.Y));
            if (x1 <= x0) { x1 = x0 + 1e-6; }
            if (y1 <= y0) { y1 = y0 + 1e-6; }
            return new Extents2d(x0, y0, x1, y1);
        }

        private static Extents2d ExpandRect(Extents2d r, double ratio)
        {
            double w = Math.Abs(r.MaxPoint.X - r.MinPoint.X), h = Math.Abs(r.MaxPoint.Y - r.MinPoint.Y);
            double mx = w * ratio, my = h * ratio;
            return new Extents2d(Math.Min(r.MinPoint.X, r.MaxPoint.X) - mx, Math.Min(r.MinPoint.Y, r.MaxPoint.Y) - my,
                                 Math.Max(r.MinPoint.X, r.MaxPoint.X) + mx, Math.Max(r.MinPoint.Y, r.MaxPoint.Y) + my);
        }

        /// <summary>读完文字当场让用户确认：不对就重框，绝不闷头存错值。</summary>
        private static bool ConfirmRead(string what, string value)
        {
            string v = string.IsNullOrEmpty(value) ? "（没读到文字）" : value;
            return MessageBox.Show("框选范围内读到的" + what + "是：\r\n\r\n        " + v
                                   + "\r\n\r\n对吗？\r\n「是」= 保存并继续    「否」= 重新框选",
                                   "确认" + what, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }

        /// <summary>
        /// 图面编号：把当前清单按打印顺序画成红框+大数字，直接回 CAD 图上看漏框/漏打。
        /// 和「定位」一样临时让出交互权，可平移缩放，按回车回清单；清单里删行/排序后
        /// RefreshGrid 会自动按新顺序重画，不会留下旧序号。
        /// </summary>
        private void ShowOrderMarks()
        {
            try { _grid.EndEdit(); } catch { }
            for (int i = 0; i < _items.Count; i++) SyncRow(i);
            if (_items.Count == 0) { Ui.Warn("清单为空，没有可编号的图纸"); return; }
            if (AcadUtil.Ed == null) { Ui.Warn("没有打开的图纸"); return; }

            SheetOrderOverlay.Show(_items);
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (SheetItem s in _items)
            {
                Extents2d r = s.WindowWcs;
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
                    AcadUtil.Say("图面编号：" + _items.Count + " 张，红色框内数字=打印顺序；没编号的图框=本次没选中。可平移/缩放，按回车返回清单");
                    PromptStringOptions pso = new PromptStringOptions("\n图面编号已显示，可平移/缩放查看，按回车返回清单: ");
                    pso.AllowSpaces = true;
                    try { AcadUtil.Ed.GetString(pso); }
                    catch (Exception ex) { Logger.Verbose("编号查看返回失败：" + ex.Message); }
                }
            }
            RefreshGrid();
        }

        /// <summary>
        /// 定位选中图纸：不在缩略图里看，直接回 CAD 图上看。
        /// WinForms 模态窗做不到无模式，但本仓库已有现成机制 Ui.StartInteraction
        /// （ManualPickForm「在图上框选范围」就是这么做的）：临时让出 CAD 交互权，
        /// Zoom 到选中图框 → 用户可平移 / 缩放查看 → 回车回到清单。
        /// 窗体本身不关闭、_items 是同一个对象，表格里已改的图号 / 版次 / 纸张 / 比例全部保留；
        /// 为防正在编辑的单元格还没提交，先 EndEdit 再全行 SyncRow。
        /// 旧实现（ThumbnailMaker 生成 PNG 缩略图）已废弃：它依赖 PublishToWeb PNG.pc3，
        /// 机器上没有就直接报「预览生成失败」，而且缩略图本来也看不清图面细节。
        /// </summary>
        private void LocateSelected()
        {
            List<int> idx = SelectedIndices();
            if (idx.Count == 0) { Ui.Warn("请先选中要定位的行"); return;}
            if (AcadUtil.Ed == null) { Ui.Warn("没有打开的图纸"); return;}

            // 先把正在编辑的单元格提交回 _items，否则返回后那格的修改会丢
            try { _grid.EndEdit();} catch {}
            for (int i = 0; i < _items.Count; i++) SyncRow(i);

            // 选中行的并集外框，留 5% 边距，别让图框贴着视口边
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (int i in idx)
            {
                Extents2d r = _items[i].WindowWcs;
                x0 = Math.Min(x0, r.MinPoint.X); y0 = Math.Min(y0, r.MinPoint.Y);
                x1 = Math.Max(x1, r.MaxPoint.X); y1 = Math.Max(y1, r.MaxPoint.Y);
            }
            if (x1 <= x0 || y1 <= y0) { Ui.Warn("选中行没有有效的图框范围"); return;}
            double mx = (x1 - x0) * 0.05, my = (y1 - y0) * 0.05;
            Extents2d view = new Extents2d(x0 - mx, y0 - my, x1 + mx, y1 + my);

            using (Ui.StartInteraction(this))
            {
                AcadUtil.ZoomToRect(view);
                AcadUtil.Say("已定位到选中图框（" + idx.Count + " 张），可平移 / 缩放查看；按回车返回清单");
                PromptStringOptions pso = new PromptStringOptions("\n已定位到选中图框，可平移/缩放查看，按回车返回清单: ");
                pso.AllowSpaces = true;
                try { AcadUtil.Ed.GetString(pso);}
                catch (Exception ex) { Logger.Verbose("定位返回失败：" + ex.Message);}
            }
            // 回到清单：数据都在 _items 里，刷新一次并恢复选中行
            RefreshGrid();
            foreach (int i in idx)
                if (i >= 0 && i < _grid.Rows.Count) _grid.Rows[i].Selected = true;
        }

        /// <summary>
        /// 点选图框：先把正在编辑的单元格提交回 _items，再临时让出 CAD 交互权，
        /// 在图上连续点选图框块（回车结束，Esc 取消），解析后追加进清单。
        /// 追加不覆盖：已在清单里的块不重复加入，用户已改的图号/纸张等原样保留。
        /// Esc 取消时清单原样不动；挑选中不碰数据库，解析完事务即关。
        /// </summary>
        private void PickBlocks()
        {
            if (AcadUtil.Ed == null) { Ui.Warn("没有打开的图纸"); return;}
            try { _grid.EndEdit();} catch { }
            for (int i = 0; i < _items.Count; i++) SyncRow(i);
            HashSet<ObjectId> existing = new HashSet<ObjectId>();
            int maxSeq = 0;
            foreach (SheetItem s in _items)
            {
                if (!s.BlockId.IsNull) existing.Add(s.BlockId);
                if (s.Seq > maxSeq) maxSeq = s.Seq;
            }
            BlockPicker.PickResult pr = null;
            using (Ui.StartInteraction(this))
            {
                pr = BlockPicker.PickAndBuildSheets(_lib, _cfg, existing, maxSeq + 1);
            }
            if (pr == null) { Ui.Warn("没有打开的图纸"); return;}
            if (pr.Canceled) return;   // Esc：清单原样不动
            foreach (SheetItem s in pr.Added) _items.Add(s);
            RefreshGrid();
            if (pr.Notes.Count > 0)
                MessageBox.Show(string.Join("\r\n", pr.Notes.ToArray()), "点选图框", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>清空清单：只清窗口里的清单，不改动图纸本身；先确认（清单里的修改会一起丢弃）。</summary>
        private void ClearList()
        {
            if (_items.Count == 0) return;
            DialogResult r = MessageBox.Show("确定要清空清单吗？共 " + _items.Count + " 张，清单里的修改也会一起丢弃（不会改动图纸本身）。",
            "清空清单", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return;
            _items.Clear();
            RefreshGrid();
        }

        private void ShowStat()
        {
            Dictionary<string, int> byPaper = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int total = 0;
            foreach (SheetItem s in _items)
            {
                string p = PaperDisplay(s);
                if (string.IsNullOrEmpty(p)) p = "(未设)";
                if (!byPaper.ContainsKey(p)) byPaper[p] = 0;
                byPaper[p]++; total++;
            }
            StringBuilder sb = new StringBuilder();
            sb.Append("共 ").Append(total).Append(" 张；");
            foreach (KeyValuePair<string, int> kv in byPaper.OrderBy(x => x.Key))
                sb.Append(kv.Key).Append(" ").Append(kv.Value).Append(" 张 ");
            MessageBox.Show(sb.ToString(), "纸张统计", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>导出图纸目录 CSV（UTF-8 BOM，Excel 可直接双击打开）。</summary>
        private void ExportCsv()
        {
            if (_items.Count == 0) { Ui.Warn("列表为空，没有可导出的目录"); return;}
            SaveFileDialog sfd = new SaveFileDialog
            {
                Filter = "CSV 文件 (*.csv)|*.csv",
                FileName = "图纸目录_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".csv"
            };
            if (DialogResult.OK!= sfd.ShowDialog(this)) return;
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.Append("\uFEFF"); // UTF-8 BOM，Excel 中文不乱码
                sb.Append("序号,图号,图名,版次,图框大小,比例,文件名,来源\r\n");
                for (int i = 0; i < _items.Count; i++)
                {
                    SheetItem s = _items[i];
                    sb.Append(Csv((i + 1).ToString(CultureInfo.InvariantCulture))).Append(',').Append(Csv(s.DrawNo)).Append(',')
                    .Append(Csv(s.Title)).Append(',').Append(Csv(s.Rev)).Append(',')
                    .Append(Csv(PaperDisplay(s))).Append(',')
                    .Append(Csv(ScaleText(s)))
                    .Append(',').Append(Csv(string.IsNullOrEmpty(s.FileStem)? "": Naming.FullFileName(s))).Append(',')
                    .Append(Csv(s.MetaSource)).Append("\r\n");
                }
                File.WriteAllText(sfd.FileName, sb.ToString(), new UTF8Encoding(true));
                MessageBox.Show("目录已导出：" + sfd.FileName, "导出目录", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { Ui.Warn("导出失败：" + ex.Message);}
        }

        private static string Csv(string s)
        {
            string v = (s?? "").Replace("\"", "\"\"");
            if (v.IndexOf(',') >= 0 || v.IndexOf('"') >= 0 || v.IndexOf('\n') >= 0)
                v = "\"" + v + "\"";
            return v;
        }

        /// <summary>从清单直接打开图框库管理窗口（库已配置时 MP_FRAME 会跳过它，需要时在这里回去）。
        /// 改完图框库后重新扫描，替换当前清单（用户手工改过的图号/纸张会丢，故先确认）。</summary>
        private void ManageLibrary()
        {
            try { _grid.EndEdit();} catch {}
            for (int i = 0; i < _items.Count; i++) SyncRow(i);
            FrameLibrary lib = _lib;
            using (FrameLibraryForm f = new FrameLibraryForm(lib))
            {
                f.StartPosition = FormStartPosition.CenterParent;
                f.ShowDialog(this);
                lib = f.Library;
            }
            // 用户改了图框库后，重新扫描替换清单；已做的行级修改不保留（先提醒）
            if (_items.Count > 0 && MessageBox.Show(
                "图框库已更新。是否立即按新库重新扫描？\r\n（当前清单里手工改过的图号/纸张/比例会被覆盖）",
                "重新扫描", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                var doc = AcCore.DocumentManager.MdiActiveDocument;
                if (doc != null)
                {
                    ScanResult scan = FrameScanner.Scan(doc.Database, lib, _cfg);
                    _items.Clear();
                    _items.AddRange(scan.Sheets);
                    RefreshGrid();
                }
            }
        }

        private void UpdateStat()
        {
            HashSet<string> dnDup, fileDup;
            DupSets(out dnDup, out fileDup);
            int emptyFile = 0;
            foreach (SheetItem s in _items)
                if (string.IsNullOrEmpty((s.FileStem?? "").Trim())) emptyFile++;
            StringBuilder sb = new StringBuilder();
            sb.Append("共 ").Append(_items.Count).Append(" 张");
            sb.Append("；重复图号 ").Append(dnDup.Count).Append(" 种");
            sb.Append("；重复文件名 ").Append(fileDup.Count).Append(" 种");
            if (emptyFile > 0) sb.Append("；文件名为空 ").Append(emptyFile).Append(" 张");
            _stat.Text = sb.ToString();
        }

        private void UpdateConfirmButton()
        {
            // ★ 第三批：按钮直接写「导出 N 张」，用户不用先数一遍清单。
            _confirmBtn.Text = "导出 PDF (" + _items.Count + " 张)";
            _confirmBtn.Enabled = _items.Count > 0;
        }

        // ================= 导出前检查（规格 A 的清单端） =================

        private enum PreflightUiAction { BackToList, AutoFixDuplicates}
        private enum ExistingAction { Cancel, OverwriteAll, SkipAll, SaveAsAll}

        private void Confirm()
        {
            try { _grid.EndEdit();} catch {}
            for (int i = 0; i < _items.Count; i++) SyncRow(i);
            if (_items.Count == 0) { Ui.Warn("清单为空，没有可导出的图纸"); return;}
            // ★ 全部被标记为「跳过」时有效张数为 0：旧实现仍会确认导出 0 张，
            //   合并选项还会写回配置（审计 P1）。这里直接拦截。
            int valid = 0;
            foreach (SheetItem s in _items) if (s.Status != SheetStatus.Skipped) valid++;
            if (valid == 0)
            {
                Ui.Warn("清单里 " + _items.Count + " 张全部处于「已跳过」状态，没有可导出的图纸。\r\n"
                      + "请先在导出前检查里改成「覆盖」或「另存为」，或补填文件名后再导出。");
                return;
            }
            if (!DocOk()) return;
            RenumberIndex();   // 序号必须与导出顺序一致
            if (!RunPreflightFlow()) return; // 用户选择回清单修改，或检查未通过
            Confirmed = true;
            // 红框/大数字只是核对用的辅助标记，确认导出后先擦掉，绝不让它混进 PDF
            SheetOrderOverlay.Clear();
            AcadUtil.ClearHighlight();
            // 非模态：外层命令早已返回，导出改在回调里做；模态路径行为不变。
            if (ConfirmHandler != null) { ConfirmHandler(this); return; }
            Close();
        }

        /// <summary>
        /// 导出前检查流程（与引擎内 BatchEngine.Execute 的二次检查用同一套规则）：
        /// ① 非法字符自动替换为 _ 并直接显示在清单里；② 重复文件名可一键自动修复（_01/_02），
        /// 否则回清单；③ 目标 PDF 已存在：全部覆盖 / 全部跳过 / 全部另存为（三选一）；
        /// ④ 其余错误列出「第 N 行 · 图号 · 原因」，回清单修改；⑤ 重复图号只警告，可确认继续。
        /// 循环直到检查干净或用户回清单。
        /// </summary>
        private bool RunPreflightFlow()
        {
            string outDir = CurrentOutDir();
            while (true)
            {
                int fixedChars = Naming.SanitizeStems(_items);
                if (fixedChars > 0)
                {
                    RefreshGrid();
                    Logger.Verbose("导出前检查：已将 " + fixedChars + " 个文件名中的非法字符替换为 _");
                }
                PreflightResult chk = BatchEngine.PreflightCheck(_items, outDir, _cfg);

                if (chk.CountOf(PreflightIssueKind.DuplicateFileName) > 0)
                {
                    PreflightUiAction act = ShowIssuesDialog("文件名重复，请处理", chk, true);
                    if (act == PreflightUiAction.AutoFixDuplicates)
                    {
                        Naming.FixDuplicateFileNames(_items);
                        RefreshGrid();
                        continue; // 重新检查（修复后仍可能有其他问题）
                    }
                    return false;
                }

                List<PreflightIssue> exists = new List<PreflightIssue>();
                foreach (PreflightIssue iss in chk.Issues)
                    if (iss.Kind == PreflightIssueKind.FileExists) exists.Add(iss);
                if (exists.Count > 0)
                {
                    ExistingAction act = ShowExistingDialog(exists, outDir);
                    if (act == ExistingAction.Cancel) return false;
                    _outDirForDecision = outDir;   // ★ P0-13：决定绑定到这个输出目录
                    ApplyExistingChoice(act, exists, outDir);
                    RefreshGrid();
                    continue; // 重新检查（另存为可能产生新重复；跳过后不再检查这些行）
                }

                if (chk.HasErrors)
                {
                    ShowIssuesDialog("导出前检查未通过", chk, false);
                    return false;
                }

                int dupDn = chk.CountOf(PreflightIssueKind.DuplicateDrawNo);
                if (dupDn > 0)
                {
                    DialogResult r = MessageBox.Show(
                    "清单里有 " + dupDn + " 处重复图号（已标红），仍要继续导出吗？\r\n（重复图号不影响导出，每张图仍单独生成一页 PDF。）",
                    "重复图号提醒", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (r!= DialogResult.Yes) return false;
                }
                return true;
            }
        }

        private string CurrentOutDir()
        {
            try
            {
                string docName = "";
                if (AcadUtil.Ed!= null && AcadUtil.Ed.Document!= null)
                    docName = AcadUtil.Ed.Document.Name?? "";
                return _cfg.EffectiveOutputDir(docName);
            }
            catch { return _cfg.EffectiveOutputDir("");}
        }

        /// <summary>问题列表窗：只列问题，不导出；重复文件名时可一键自动修复。</summary>
        private PreflightUiAction ShowIssuesDialog(string title, PreflightResult chk, bool canAutoFixDup)
        {
            StringBuilder sb = new StringBuilder();
            foreach (PreflightIssue iss in chk.Issues)
                sb.Append(iss.ToString()).Append("\r\n");
            Form f = new Form
            {
                Text = title, Font = Ui.Font9, StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
                ClientSize = new Size(560, 320)
            };
            TextBox tb = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Text = sb.ToString(), Dock = DockStyle.Fill, Font = Ui.Font9
            };
            f.Controls.Add(tb);
            FlowLayoutPanel b = new FlowLayoutPanel
            { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(8)};
            PreflightUiAction act = PreflightUiAction.BackToList;
            if (canAutoFixDup && chk.CountOf(PreflightIssueKind.DuplicateFileName) > 0)
                b.Controls.Add(Ui.B("自动修复重复文件名", delegate
            {
                act = PreflightUiAction.AutoFixDuplicates;
                f.DialogResult = DialogResult.OK; f.Close();
            }, 170));
            b.Controls.Add(Ui.B("返回清单修改", delegate
            {
                act = PreflightUiAction.BackToList;
                f.DialogResult = DialogResult.Cancel; f.Close();
            }, 130));
            f.Controls.Add(b);
            f.ShowDialog(this);
            using (f) {}
            return act;
        }

        /// <summary>目标 PDF 已存在：全部覆盖 / 全部跳过 / 全部另存为 / 取消。</summary>
        private ExistingAction ShowExistingDialog(List<PreflightIssue> exists, string outDir)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("以下 ").Append(exists.Count).Append(" 个目标 PDF 已经存在（").Append(outDir).Append("）：\r\n\r\n");
            foreach (PreflightIssue iss in exists)
                sb.Append(iss.ToString()).Append("\r\n");
            sb.Append("\r\n覆盖会替换原文件；跳过则这几张本次不导出；另存为会自动换一个不重名的文件名。");
            Form f = new Form
            {
                Text = "目标 PDF 已存在", Font = Ui.Font9, StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
                ClientSize = new Size(560, 300)
            };
            TextBox tb = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Text = sb.ToString(), Dock = DockStyle.Fill, Font = Ui.Font9
            };
            f.Controls.Add(tb);
            FlowLayoutPanel b = new FlowLayoutPanel
            { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(8)};
            ExistingAction act = ExistingAction.Cancel;
            b.Controls.Add(Ui.B("取消", delegate
            {
                act = ExistingAction.Cancel;
                f.DialogResult = DialogResult.Cancel; f.Close();
            }, 80));
            b.Controls.Add(Ui.B("全部另存为", delegate
            {
                act = ExistingAction.SaveAsAll;
                f.DialogResult = DialogResult.OK; f.Close();
            }, 110));
            b.Controls.Add(Ui.B("全部跳过", delegate
            {
                act = ExistingAction.SkipAll;
                f.DialogResult = DialogResult.OK; f.Close();
            }, 96));
            b.Controls.Add(Ui.B("全部覆盖", delegate
            {
                act = ExistingAction.OverwriteAll;
                f.DialogResult = DialogResult.OK; f.Close();
            }, 96));
            f.Controls.Add(b);
            f.ShowDialog(this);
            using (f) {}
            return act;
        }

        private void ApplyExistingChoice(ExistingAction act, List<PreflightIssue> exists, string outDir)
        {
            foreach (PreflightIssue iss in exists)
            {
                if (iss.RowIndex < 0 || iss.RowIndex >= _items.Count) continue;
                SheetItem s = _items[iss.RowIndex];
                // ★ P0-13：决定绑定当时的目标路径，路径一变就作废重问
                string target = Path.Combine(outDir, (s.FileStem ?? "").Trim() + ".pdf");
                s.DecisionTarget = target;
                if (act == ExistingAction.OverwriteAll) s.AllowOverwrite = true;
                else if (act == ExistingAction.SkipAll)
                {
                    s.Status = SheetStatus.Skipped;
                    s.Error = "目标 PDF 已存在，已跳过";
                }
            }
            if (act == ExistingAction.SaveAsAll) ApplySaveAs(exists, outDir);
        }

        /// <summary>
        /// ★ P0-13：目标路径变了（改名 / 改纸张导致文件名变）就清掉之前的「跳过/覆盖」决定，
        /// 否则会出现「选了全部跳过 → 回清单改新文件名 → 仍不导出且无提示」
        /// 与「选了全部覆盖 → 改名指向另一个既有文件 → 不再询问直接覆盖」。
        /// </summary>
        private void InvalidateDecisionIfTargetChanged(SheetItem s)
        {
            if (s == null) return;
            if (string.IsNullOrEmpty(s.DecisionTarget)) return;
            string cur = "";
            try { cur = Path.Combine(_outDirForDecision ?? "", (s.FileStem ?? "").Trim() + ".pdf"); }
            catch { }
            if (!string.Equals(cur, s.DecisionTarget, StringComparison.OrdinalIgnoreCase))
            {
                s.DecisionTarget = "";
                s.AllowOverwrite = false;
                if (s.Status == SheetStatus.Skipped)
                {
                    s.Status = SheetStatus.Pending;
                    s.Error = "";
                }
            }
        }

        /// <summary>做「跳过/覆盖」决定时的输出目录（决定要绑定到这个目录下的目标路径）。</summary>
        private string _outDirForDecision = "";

        /// <summary>全部另存为：每行换一个既不存在于磁盘、也不与清单内其他文件名冲突的新名。</summary>
        private void ApplySaveAs(List<PreflightIssue> exists, string outDir)
        {
            HashSet<string> taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SheetItem s in _items) taken.Add((s.FileStem?? "").Trim());
            foreach (PreflightIssue iss in exists)
            {
                if (iss.RowIndex < 0 || iss.RowIndex >= _items.Count) continue;
                SheetItem s = _items[iss.RowIndex];
                string stem = (s.FileStem?? "").Trim();
                taken.Remove(stem);
                string cand = BatchEngine.UniqueStemFor(outDir, stem);
                int n = 1;
                while (taken.Contains(cand)
                    || File.Exists(Path.Combine(outDir, cand + ".pdf"))
                || File.Exists(Path.Combine(outDir, cand + ".PDF")))
                {
                    cand = stem + "_" + n.ToString("00");
                    n++;
                }
                s.FileStem = cand;
                taken.Add(cand);
            }
        }

        /// <summary>简易输入窗（WinForms 自带，无外部依赖）。</summary>
        private static DialogResult InputBox(string title, string prompt, ref string value)
        {
            Form f = new Form
            {
                Text = title, Font = Ui.Font9, StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
                ClientSize = new Size(380, 130)
            };
            f.Controls.Add(Ui.L(prompt, 360));
            TextBox tb = new TextBox { Text = value, Width = 340, Location = new Point(20, 34), Font = Ui.Font9};
            f.Controls.Add(tb);
            FlowLayoutPanel b = new FlowLayoutPanel
            { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(8)};
            b.Controls.Add(Ui.B("确定", delegate { f.DialogResult = DialogResult.OK; f.Close();}, 80));
            b.Controls.Add(Ui.B("取消", delegate { f.DialogResult = DialogResult.Cancel; f.Close();}, 80));
            f.Controls.Add(b);
            f.AcceptButton = null;
            DialogResult r = f.ShowDialog();
            if (r == DialogResult.OK) value = tb.Text.Trim();
            using (f) {}
            return r;
        }
    }
}
