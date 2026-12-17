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
        private FrameLibrary _lib;
        // ★ v4.0.13：采集时的活动图纸（写入图框属性前校验它仍是活动图，绝不写到别的图）
        private readonly Autodesk.AutoCAD.ApplicationServices.Document _doc;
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
        // ★ v4.0.9：选中行按住上下拖动调整顺序（松手后重排 _items 并重编序号）
        private bool _dragPending, _dragging;
        /// <summary>v4.0.10：刚拖完行松手时吞掉随之而来的纸张格 Click，避免拖完弹选纸面板。</summary>
        private bool _suppressPaperClick;
        private int _dragRow = -1;
        private Point _dragStart;
        private List<SheetItem> _dragItems = new List<SheetItem>();
        private int _dropPos = -1;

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
            _doc = AcCore.DocumentManager.MdiActiveDocument;
            SnapshotOriginals(_items);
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
                if (e.KeyCode == Keys.Escape && _dragging)
                {
                    EndRowDrag(false);
                    e.Handled = true;
                    return;
                }
                if (e.KeyCode != Keys.Delete) return;
                if (_grid.IsCurrentCellInEditMode) return;   // 正在改字，Delete 归编辑器
                if (SelectedIndices().Count == 0) return;
                DeleteSelected();
                e.Handled = true;
            };
            // ★ v4.0.10：纸张列点一下 = 弹出两列「选择纸张」面板（标准 / 或加长 / 自定义），
            //   应用到选中行（未选中则先选中本行；多选则整组应用）。
            _grid.CellMouseClick += delegate(object s, DataGridViewCellMouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if (e.RowIndex < 0 || e.RowIndex >= _items.Count) return;
                if (e.ColumnIndex != C_PAPER) return;
                if (_suppressPaperClick) { _suppressPaperClick = false; return; }
                if (_busy || _dragging) return;
                // 延后到点击事件结束再弹面板，避免在网格事件里嵌套模态窗引发重入
                int rr = e.RowIndex;
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    if (rr >= 0 && rr < _items.Count) OpenPaperPanelForCell(rr);
                }));
            };
            _grid.CellDoubleClick += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (e.RowIndex < 0 || e.RowIndex >= _items.Count) return;
                // 序号列可手填改序（v4.0.10），双击不再当预览；文件名/状态/方向仍双击预览
                if (e.ColumnIndex != C_FILE
                    && e.ColumnIndex != C_STATUS && e.ColumnIndex != C_ORIENT) return;
                PreviewRow(e.RowIndex);
            };
            _grid.RowPostPaint += delegate(object s, DataGridViewRowPostPaintEventArgs e) { PaintRowNo(e);};

            // ★ v4.0.9：选中行可按住拖动排顺序 —— 拖到目标位置（行上半=插到该行前，下半=插到该行后），
            //   松手后重排 _items、重编序号；Esc 取消拖动。编辑单元格/行内按钮不触发拖动。
            _grid.MouseDown += delegate(object s, MouseEventArgs e)
            {
                _dragPending = false; _dragging = false; _dragRow = -1; _dropPos = -1;
                _suppressPaperClick = false;
                if (e.Button != MouseButtons.Left || _busy) return;
                if (_grid.IsCurrentCellInEditMode) return;
                DataGridView.HitTestInfo hit = _grid.HitTest(e.X, e.Y);
                if (hit.RowIndex < 0 || hit.RowIndex >= _items.Count) return;
                if (hit.ColumnIndex == C_PREVIEW || hit.ColumnIndex == C_DEL) return;
                _dragPending = true;
                _dragRow = hit.RowIndex;
                _dragStart = e.Location;
            };
            _grid.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left)
                {
                    if (!_dragging) _dragPending = false;
                    return;
                }
                if (!_dragPending && !_dragging) return;
                if (_grid.IsCurrentCellInEditMode) { _dragPending = false; return; }   // 正在编辑序号/图号等，不当拖动
                if (_dragPending && !_dragging)
                {
                    // 只认上下方向的拖动意图，避免左右滑动误触发重排
                    if (Math.Abs(e.Y - _dragStart.Y) < 6) return;
                    BeginRowDrag();
                }
                if (_dragging) UpdateRowDrag(e.Y);
            };
            _grid.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if (_dragging) EndRowDrag(true);
                else { _dragPending = false; _dragRow = -1; }
            };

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
            btnLeft.Controls.Add(Ui.B("生成目录", delegate { GenerateCatalog();}, 0));
            // ★ v4.0.13：清单改过的图号/图名攒批确认后写回图上对应图框属性（不编辑一格就自动写图）
            btnLeft.Controls.Add(Ui.B("写入图框", delegate { WriteEditsToFrames();}, 0));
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
            // ★ v4.0.2：手动锁定的比例一键恢复自动识别（0=清回自动不再要求切模式）
            setRow.Controls.Add(Ui.B("恢复自动比例", delegate { RestoreAutoScale();}, 104));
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
            menu.Items.Add("选纸张…（弹出面板，选中行）", null, delegate { OpenPaperPanel(); });
            menu.Items.Add("自定义纸张尺寸…（选中行）", null, delegate { EditPaperDialog(); });
            menu.Items.Add("把选中行纸张存为图框库默认（同块名）", null, delegate { SavePaperAsLibraryDefault(); });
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
                if ((_busy || _previewing) && eClose.CloseReason == CloseReason.UserClosing)
                {
                    eClose.Cancel = true;
                    Ui.Warn("正在导出/预览，请等这一批结束再关窗口（或点进度窗里的「取消」）。");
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
            // ★ v4.0.10：序号可直接手填改顺序（输入 1~N 回车，整行移到该位置并重编序号）；
            //   也可选中行后按住上下拖动排序（蓝色插入线）。
            _grid.Columns["cNo"].ReadOnly = false;
            _grid.Columns["cNo"].ToolTipText = "两种排序：① 直接输入序号回车，整行移到该位置；② 选中行后按住上下拖动（蓝线=插入位置）";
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
            // ★ v4.0.10：纸张列改为只读文本列，显示「幅面标签 (实际尺寸mm)」；单击格子弹两列面板选纸
            //   （标准幅面 / 或加长 / 自定义纸张…），详见 PaperSelectForm。原下拉框保留在底部设行。
            DataGridViewTextBoxColumn paperCol = new DataGridViewTextBoxColumn
            {
                Name = "cPaper", HeaderText = "纸张 ▲", Width = 165, ReadOnly = true,
                ToolTipText = "点单元格弹出选纸张面板：左列标准幅面，右列「或加长」，底部自定义纸张（宽×高可编辑）"
            };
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

        /// <summary>纸张列显示：标签 + 实际出纸尺寸（实测基准，v4.0.8）。自定义显示「自定义 宽×高mm」。</summary>
        private static string PaperDisplay(SheetItem s)
        {
            SheetPrintSize sz = null;
            try { sz = PrintSizing.Resolve(s, GlobalConfig.Current); } catch { }
            return PaperDisplay(s, sz);
        }

        /// <summary>★ v4.0.23：带预计算尺寸的版本（清单刷新每行只解析一次，不再反复 Resolve）。</summary>
        private static string PaperDisplay(SheetItem s, SheetPrintSize sz)
        {
            if (s.Config == null || s.Config.Paper == null) return "";
            PaperSpec p = s.Config.Paper;
            double w = (sz != null && sz.Valid) ? sz.PaperWMm : p.WidthMm;
            double h = (sz != null && sz.Valid) ? sz.PaperHMm : p.HeightMm;
            string dim = w.ToString("0.#", CultureInfo.InvariantCulture)
                       + "×" + h.ToString("0.#", CultureInfo.InvariantCulture);
            if (p.IsCustom)
            {
                // v4.0.10：任意加长档显示「A2加长 925×420」；纯自定义显示「自定义 700×420mm」
                string nm = (p.Preset ?? "").Trim();
                if (nm.Length > 0 && nm != "自定义" && nm.EndsWith("加长", StringComparison.Ordinal))
                    return nm + " " + dim;
                return "自定义 " + dim + "mm";
            }
            string label = p.Preset ?? "";
            if (PrintSizing.LabelMismatch(s, GlobalConfig.Current, sz))
                return label + " (实测" + dim + ")";
            return label + " (" + dim + ")";
        }

        /// <summary>纸张格悬停：实测还原尺寸 / 识别幅面标签 / 将出纸张尺寸 三组数值一起给出（v4.0.8）。</summary>
        private static string PaperTip(SheetItem s)
        {
            SheetPrintSize sz = null;
            try { sz = PrintSizing.Resolve(s, GlobalConfig.Current); } catch { }
            return PaperTip(s, sz);
        }

        /// <summary>★ v4.0.23：带预计算尺寸的版本。</summary>
        private static string PaperTip(SheetItem s, SheetPrintSize sz)
        {
            if (s.Config == null || s.Config.Paper == null) return "";
            PaperSpec p = s.Config.Paper;
            string pLabel = p.IsCustom
                ? (((p.Preset ?? "").Trim().EndsWith("加长", StringComparison.Ordinal)) ? p.Preset : "自定义")
                : (p.Preset ?? "");
            string tip = "识别幅面标签：" + pLabel;
            double mw = s.ModelWMm > 0 ? s.ModelWMm : s.WidthMm;
            double mh = s.ModelHMm > 0 ? s.ModelHMm : s.HeightMm;
            double sx = s.InsertScaleX > 0 ? s.InsertScaleX : 1;
            double sy = s.InsertScaleY > 0 ? s.InsertScaleY : 1;
            if (mw > 0 && mh > 0)
            {
                double bw = s.BlockWMm > 0 ? s.BlockWMm : mw / sx;
                double bh = s.BlockHMm > 0 ? s.BlockHMm : mh / sy;
                tip += "；实测还原：" + bw.ToString("0.#", CultureInfo.InvariantCulture)
                    + "×" + bh.ToString("0.#", CultureInfo.InvariantCulture) + "mm";
                if (Math.Abs(sx - 1) > 1e-6 || Math.Abs(sy - 1) > 1e-6)
                    tip += "（插入比例 " + sx.ToString("0.##", CultureInfo.InvariantCulture)
                        + (Math.Abs(sx - sy) > 1e-6 ? "×" + sy.ToString("0.##", CultureInfo.InvariantCulture) : "") + "）";
            }
            try
            {
                if (sz != null && sz.Valid)
                {
                    tip += "；将出纸张：" + sz.PaperWMm.ToString("0.##", CultureInfo.InvariantCulture)
                        + "×" + sz.PaperHMm.ToString("0.##", CultureInfo.InvariantCulture) + "mm"
                        + "；比例 1:" + sz.BaseDen.ToString("0.####", CultureInfo.InvariantCulture);
                    if (sz.FromMeasured) tip += "（实测基准）";
                }
            }
            catch { }
            if (PrintSizing.LabelMismatch(s, GlobalConfig.Current, sz))
                tip += "\r\n⚠ 幅面标签与实际尺寸不一致；幅面名只作显示，实际出纸以「将出纸张」为准";
            return tip;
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

        /// <summary>行级手动分母是否生效。
        /// ★ v4.0.2 起：自动识别模式下也允许「显式手填锁定」——自动识别的 1:30.0715
        /// 这类非标比例用户可以改成 1:20，改完 ManualScale=true，显示与导出都按锁定值，
        /// 刷新/重扫不覆盖。没有锁定时才走自动反算（与第十一轮一致，避免打开格子看一眼
        /// 就锁死）。手动比例模式保持原行为：Config.ScaleDenominator>0 即生效。</summary>
        private bool HasManualDen(SheetItem s)
        {
            if (s.Config == null || s.Config.ScaleDenominator <= 0) return false;
            if (_cfg != null && _cfg.ScaleMode == ScaleMode.AutoFromFrame)
                return s.ManualScale;   // 自动模式：只认用户显式锁定的行
            return true;                // 其它模式（自定义等）：沿用原有配置行为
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
                try
                {
                    double ad = PrintSizing.AutoDen(s, _cfg);
                    if (ad > 0) return ad;
                }
                catch { }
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
            SheetPrintSize psz = null;
            try
            {
                if (_cfg != null && _cfg.ScaleMode == ScaleMode.AutoFromFrame)
                    psz = PrintSizing.Resolve(s, _cfg);
            }
            catch { }
            return ScaleText(s, psz, EffectiveDen(s));
        }

        /// <summary>★ v4.0.23：带预计算比例/尺寸的版本（清单刷新用）。</summary>
        private string ScaleText(SheetItem s, SheetPrintSize psz, double den)
        {
            if (HasManualDen(s))
                return "1:" + s.Config.ScaleDenominator.ToString("0.####", CultureInfo.InvariantCulture) + "*";
            // ★ v4.0.11：默认 1:100 兜底但短边校验未通过 → 比例列显示「待校准」（标橙）。
            if (psz != null && psz.Valid && psz.ScaleNeedsCheck) return "待校准";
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
            SheetPrintSize sz = null;
            try { sz = PrintSizing.Resolve(s, _cfg); } catch { }
            return ScaleTip(s, sz, den);
        }

        /// <summary>★ v4.0.23：带预计算尺寸/比例的版本。</summary>
        private string ScaleTip(SheetItem s, SheetPrintSize sz, double den)
        {
            if (HasManualDen(s))
                return "手动比例 1:" + s.Config.ScaleDenominator.ToString("0.####", CultureInfo.InvariantCulture) + "，不随纸张变化（双击清空=自动）";
            if (den <= 0) return "";
            string tip;
            if (sz != null && sz.Valid && sz.ScaleNeedsCheck)
            {
                tip = "⚠ 比例待校准：没读到块参照真实插入比例，按默认 1:100 换算出的幅面短边对不上标准幅面（可能不是 1:100 画的）。\r\n"
                    + "请核对：在此格直接填正确比例（如 1:50 / 1:100）回车即锁定，或点纸张格选尺寸/自定义；\r\n"
                    + "改好后右键「把选中行纸张存为图框库默认（同块名）」，同块名图框下次直接认。";
            }
            else if (sz != null && sz.Valid && sz.ScaleFromLibrary)
            {
                tip = "比例 1:" + den.ToString("0.####", CultureInfo.InvariantCulture)
                    + "（按图框库默认纸张反推；改纸张即变）";
            }
            else if (sz != null && sz.Valid && sz.ScaleDefaulted)
            {
                tip = "默认比例 1:" + den.ToString("0.####", CultureInfo.InvariantCulture)
                    + "（未读到块参照真实插入比例，按默认 1:100 计算并已通过短边校验；请核对，可在此格填正确比例回车锁定）";
            }
            else
            {
                tip = "自动比例 1:" + den.ToString("0.####", CultureInfo.InvariantCulture)
                    + "（实测外框÷有效比例；改纸张即变）";
            }
            if (sz != null && sz.Valid)
                tip += "；将出纸张 " + sz.PaperWMm.ToString("0.##", CultureInfo.InvariantCulture)
                    + "×" + sz.PaperHMm.ToString("0.##", CultureInfo.InvariantCulture) + "mm";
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
            // ★ v4.0.23：整表重绘期间挂起布局（N 行时不再每加一行都触发重排/重绘），结束统一恢复。
            _grid.SuspendLayout();
            try
            {
            _grid.Rows.Clear();
            for (int i = 0; i < _items.Count; i++)
            {
                SheetItem s = _items[i];
                // ★ v4.0.23：每行只解析一次尺寸/比例，供纸张/比例/提示/高亮共用（旧版一行解析 5 次以上）
                SheetPrintSize szPaper = null, szCfg = null;
                try { szPaper = PrintSizing.Resolve(s, GlobalConfig.Current); } catch { }
                try { szCfg = PrintSizing.Resolve(s, _cfg); } catch { }
                double effDen = 0;
                try { effDen = EffectiveDen(s); } catch { }
                int ri = _grid.Rows.Add(
                (i + 1).ToString(),
                "预览",
                s.DrawNo?? "",
                s.Title?? "",
                s.Rev?? "",
                PaperDisplay(s, szPaper),
                ScaleText(s, szCfg, effDen),
                string.IsNullOrEmpty(s.FileStem)? "": Naming.FullFileName(s),
                // ★ 第二轮：未导出时状态列显示「图号图名是从哪来的」（属性/标题栏/区域校准…），
                //   用户一眼知道哪几行是猜的、该点「定位图名/图号」；导出后照常显示成功/失败。
                (s.Status == SheetStatus.Pending && ShortSource(s.MetaSource).Length > 0)
                    ? ShortSource(s.MetaSource) : SheetStatusNames.Text(s.Status),
                OrientText(s),
                "删");
                DataGridViewRow row = _grid.Rows[ri];
                // 纸张格悬停显示三组数值（实测/标签/将出纸张）；识别标签与实际出纸不一致时标橙提醒
                row.Cells[C_PAPER].ToolTipText = PaperTip(s, szPaper);
                if (PrintSizing.LabelMismatch(s, _cfg, szCfg))
                    row.Cells[C_PAPER].Style.ForeColor = Color.DarkOrange;
                // 比例格悬停说明自动/手动；1:200 以上标橙色，提醒打印后文字可能偏小
                row.Cells[C_DEN].ToolTipText = ScaleTip(s, szCfg, effDen);
                bool denNeedsCheck = szCfg != null && szCfg.Valid && szCfg.ScaleNeedsCheck;
                if (denNeedsCheck) row.Cells[C_DEN].Style.ForeColor = Color.DarkOrange;
                else if (effDen >= 200) row.Cells[C_DEN].Style.ForeColor = Color.DarkOrange;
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
            // ★ v4.0.23：导出前检查（PreflightCheck 全表逐行解析）不再每次刷新都算；
            //   只有筛选切到「异常图纸」时才按需计算，普通刷新只做列表更新。
            MarkDuplicates();
            ApplyFilter();
            UpdateStat();
            UpdateConfirmButton();
            // 清单被删行 / 排序 / 上移下移后，图上的大数字跟着新顺序更新，避免看到的序号与导出顺序不符
            SheetOrderOverlay.RefreshIfVisible(_items);
            }
            finally
            {
                _grid.ResumeLayout();
                LastRefreshMs = sw.ElapsedMilliseconds;
            }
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
            // ★ v4.0.23：只有筛选「异常图纸」时才跑全表导出前检查；其它筛选/普通刷新不再白算。
            if (mode == 4) ComputeErrorRows();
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
            SyncRowCore(row);
            MarkDuplicates();
            UpdateStat();
            UpdateConfirmButton();
        }

        /// <summary>只把该行单元格写回 _items，不刷新全表状态。</summary>
        private void SyncRowCore(int row)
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
            // ★ v4.0.5：纸张是否真的从旧值改了。必须在改 Config.Paper 之前按「旧配置」
            //   算出用于判定手改的基准名：当前 FileStem 若本来就是按旧纸张算出来的规则名，
            //   说明用户没手改过文件名，纸张变了就应当让文件名里的幅面标识跟着变。
            string oldStemByRule = Naming.BuildFileName(s, _cfg, row + 1);
            bool handEditedFile = !string.Equals((s.FileStem ?? "").Trim(),
                                                 (oldStemByRule ?? "").Trim(), StringComparison.Ordinal);
            bool paperChanged = false;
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
                    s.PaperManualOverride = true;   // ★ v4.0.8：用户显式改纸张，以用户指定尺寸为目标
                    // 改纸张，比例就跟回自动（与 ApplyPaperToSelected 同款规则）：
                    // 手动分母清掉，否则 A0 改 A3 后比例还锁在 1:100，整张图打不下、
                    // 只出局部（2026-11-19 真机反馈）。要锁定比例，改完纸张后再填分母。
                    s.Config.ScaleNumerator = 0;
                    s.Config.ScaleDenominator = 0;
                    paperChanged = true;
                }
                else
                {
                    PaperSpec ps;
                    if (PaperPresets.TryParseDisplay(pn, out ps))
                    {
                        if (s.Config == null) s.Config = new FrameEntry();
                        s.Config.Paper = ps;
                        s.PaperManualOverride = true;   // ★ v4.0.8：用户显式改纸张，以用户指定尺寸为目标
                        // 改纸张，比例就跟回自动（同上）。
                        s.Config.ScaleNumerator = 0;
                        s.Config.ScaleDenominator = 0;
                        paperChanged = true;
                    }
                }
            }
            // ★ v4.0.5 根因修复：纸张变了，文件名里的「图框大小」必须同步变。
            //   旧实现在 OnCellValueChanged 里重算一次 FileStem，但紧接着失焦触发的
            //   CellEndEdit→SyncRow 又把文件名格里的旧显示值（还是旧幅面）写回，覆盖新名，
            //   结果「打印纸张=A2+1/4、文件名却=…A1+1_4.pdf」。这里在 SyncRow 内直接按
            //   新配置重算并同步写回格子，保证两个事件顺序下结果一致。手改过的名字保留。
            if (paperChanged)
            {
                s.ManualScale = false;
                if (!handEditedFile)
                {
                    s.FileStem = Naming.BuildFileName(s, _cfg, row + 1);
                    gr.Cells[C_FILE].Value = Naming.FullFileName(s);
                }
                InvalidateDecisionIfTargetChanged(s);
            }
            // 注意：这里不读比例格。比例格显示的是自动算出来的“1:100”，
            // 若 SyncRow 把它当成手填分母锁死，之后改纸张比例再也不跟——
            // 预览、定位、点选等操作都会同步全行，全表比例会被一次锁死
            // （2026-11-19 真机反馈：批量设 A3 后比例仍是 1:100* / 1:200*）。
            // 比例只有用户真正双击改了才算手动，见 SyncScaleCell（只从 CellEndEdit 调）。
        }

        /// <summary>★ v4.0.23：批量同步全部行——每行只写回自身数据，全部完成后统一算一次
        /// 重复标红/底部统计/按钮状态。旧实现每个整表动作都逐行调 SyncRow，每行触发一次全表
        /// MarkDuplicates + UpdateStat（各自全表扫描），N 行就是 O(N²)，大清单点按钮明显卡顿。</summary>
        private void SyncAllRows()
        {
            for (int i = 0; i < _items.Count; i++) SyncRowCore(i);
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
                    // 填的值就是自动值，恢复自动，不锁死（含清掉 v4.0.2 的锁定标记）
                    if (s.Config != null) { s.Config.ScaleNumerator = 0; s.Config.ScaleDenominator = 0; }
                    s.ManualScale = false;
                }
                else
                {
                    // ★ v4.0.2：自动识别模式下也接受手填锁定（如 1:30.0715 → 1:20）。
                    // 只有用户真正改了比例格才走到这里（SyncRow 不读比例格），故可放心锁定。
                    if (s.Config == null) s.Config = new FrameEntry();
                    s.Config.ScaleNumerator = 1;
                    s.Config.ScaleDenominator = den;
                    s.ManualScale = true;
                }
            }
            else
            {
                // 清空比例格 = 恢复自动识别
                if (s.Config != null)
                {
                    s.Config.ScaleNumerator = 0;
                    s.Config.ScaleDenominator = 0;
                }
                s.ManualScale = false;
            }
            RefreshGrid();
            if (row >= 0 && row < _grid.Rows.Count) _grid.Rows[row].Selected = true;
        }

        /// <summary>单元格编辑结束：先同步整行；只有比例格是用户真正改了才按手动处理
        /// （SyncRow 不读比例格，见 SyncScaleCell）。</summary>
        private void OnCellEndEdit(DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _items.Count) return;
            // ★ v4.0.10：序号列手填改顺序——不在 CellEndEdit 里同步重建网格（会触发
            //   SetCurrentCellAddressCore 可重入异常），延后到本次编辑事件结束后再移动。
            if (e.ColumnIndex == C_NO)
            {
                int row = e.RowIndex;
                string raw = Cell(_grid.Rows[row], C_NO);
                int target;
                bool ok = int.TryParse((raw ?? "").Trim(), out target);
                if (!ok || target < 1 || target > _items.Count)
                {
                    AcadUtil.Say("序号需为 1~" + _items.Count + " 的整数，已还原原序号");
                    BeginInvoke(new Action(delegate
                    {
                        if (IsDisposed || !IsHandleCreated) return;
                        RefreshGrid();
                        if (row >= 0 && row < _grid.Rows.Count) _grid.Rows[row].Selected = true;
                    }));
                    return;
                }
                if (target - 1 == row) return;
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    MoveRowToPosition(row, target - 1);
                }));
                return;
            }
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
            if (e.ColumnIndex == C_DEN)
            {
                int rr = e.RowIndex;
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    SyncScaleCell(rr);
                }));
            }
        }

        /// <summary>★ v4.0.10：把 from 行整行移到 to 下标（0 基），重编序号并刷新（图面编号/导出/目录顺序同步）。</summary>
        private void MoveRowToPosition(int from, int to)
        {
            if (from < 0 || from >= _items.Count) return;
            if (to < 0) to = 0;
            if (to >= _items.Count) to = _items.Count - 1;
            if (to == from)
            {
                RefreshGrid();
                if (from < _grid.Rows.Count) _grid.Rows[from].Selected = true;
                return;
            }
            SheetItem s = _items[from];
            _items.RemoveAt(from);
            _items.Insert(to, s);
            RenumberIndex();
            RefreshGrid();
            try
            {
                _grid.ClearSelection();
                if (to < _grid.Rows.Count)
                {
                    _grid.Rows[to].Selected = true;
                    _grid.CurrentCell = _grid.Rows[to].Cells[C_NO];
                }
            }
            catch { }
            try { SheetOrderOverlay.RefreshIfVisible(_items); } catch { }
            Logger.Info("手填序号排序：第 " + (from + 1) + " 行移到第 " + (to + 1) + " 行，序号已重编");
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
            // 序号列已显示，这里只负责拖动排序时的插入位置指示线（行顶/行底 3px 蓝线）
            if (!_dragging || _dropPos < 0) return;
            List<int> vis = VisibleIndices();
            if (vis.Count == 0) return;
            int drawRow;
            bool bottom = false;
            if (_dropPos <= 0) drawRow = vis[0];
            else if (_dropPos >= vis.Count) { drawRow = vis[vis.Count - 1]; bottom = true; }
            else drawRow = vis[_dropPos];
            if (e.RowIndex != drawRow) return;
            try
            {
                Rectangle r = e.RowBounds;
                using (SolidBrush b = new SolidBrush(Color.FromArgb(0, 120, 215)))
                {
                    int y = bottom ? r.Bottom - 3 : r.Top;
                    e.Graphics.FillRectangle(b, r.Left, y, r.Width, 3);
                }
            }
            catch { }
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

            // ★ v4.0.8：自动模式直接用实测基准解析出的目标纸张尺寸（含旋转归一）
            try
            {
                SheetPrintSize sz = PrintSizing.Resolve(s, _cfg);
                if (sz.Valid && sz.FromMeasured)
                    return new PaperSpec { Preset = "自定义", WidthMm = sz.PaperWMm, HeightMm = sz.PaperHMm, IsCustom = true };
            }
            catch { }
            double den = EffectiveDen(s);
            double mw = s.ModelWMm > 0 ? s.ModelWMm : s.WidthMm;
            double mh = s.ModelHMm > 0 ? s.ModelHMm : s.HeightMm;
            if (den > 0 && mw > 0 && mh > 0)
            {
                double w = Math.Max(mw, mh) / den, h = Math.Min(mw, mh) / den;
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
            if (idx.Count == 0) { Ui.Warn("清单为空"); return; }
            string pt = (_paper.Text ?? "").Trim();
            PaperSpec ps = PaperPresets.Get(pt);
            if (ps == null) return;
            // ★ P0-8：选「自定义」时用还原后的真实纸张尺寸，绝不能用模型实测尺寸
            if (pt == "自定义")
                ApplyPaperSpecs(idx, delegate(SheetItem s) { return MakeCustomPaper(s); }, "把纸张改成「自定义」");
            else
            {
                PaperSpec template = ps.Clone();
                ApplyPaperSpecs(idx, delegate(SheetItem s) { return template.Clone(); }, "把纸张改成「" + pt + "」");
            }
        }

        /// <summary>
        /// v4.0.10：统一的「按选中行套用纸张」实现（顶部「应用」、纸张列面板、自定义尺寸、图框库都用它）：
        ///   · 每行独立一份 PaperSpec（旧实现多行共享同一对象，改一张串改全部）；
        ///   · 手改过的文件名保留不动、只计数告知；其余按新纸张重算文件名中的图幅；
        ///   · 改纸张即清掉手动锁定的比例、标记 PaperManualOverride（之后重扫/校准不覆盖）。
        /// </summary>
        private void ApplyPaperSpecs(List<int> idx, Func<SheetItem, PaperSpec> build, string actionLabel)
        {
            if (idx == null || idx.Count == 0) { Ui.Warn("清单为空"); return; }
            if (!ConfirmBatch(actionLabel, idx.Count)) return;
            int keptManual = 0;
            foreach (int i in idx)
            {
                if (i < 0 || i >= _items.Count) continue;
                SheetItem s = _items[i];
                // 判定方法：现名 ≠ 用改之前的配置按规则算出的名字 = 手改过。
                string oldStem = Naming.BuildFileName(s, _cfg, i + 1);
                bool handEdited = !string.Equals((s.FileStem ?? "").Trim(),
                                                 (oldStem ?? "").Trim(), StringComparison.Ordinal);
                PaperSpec ps = null;
                try { ps = build(s); } catch (Exception ex) { Logger.Verbose("生成纸张规格失败：" + ex.Message); }
                if (ps == null) continue;
                if (s.Config == null) s.Config = new FrameEntry();
                s.Config.Paper = ps;
                s.PaperManualOverride = true;   // ★ v4.0.8：用户显式指定纸张/尺寸
                // 改纸张，比例就跟回自动：手动分母清掉，否则 A0 改 A3 后比例还锁在 1:100，
                // 整张图打不下、只出局部（2026-11-19 真机反馈）。要锁定比例，改完纸张后再填分母。
                s.Config.ScaleNumerator = 0;
                s.Config.ScaleDenominator = 0;
                s.ManualScale = false;
                if (handEdited) keptManual++;
                else s.FileStem = Naming.BuildFileName(s, _cfg, i + 1);
                InvalidateDecisionIfTargetChanged(s);   // ★ P0-13
            }
            RenumberIndex();
            RefreshGrid();
            try
            {
                _grid.ClearSelection();
                foreach (int i in idx)
                    if (i >= 0 && i < _grid.Rows.Count && _grid.Rows[i].Visible) _grid.Rows[i].Selected = true;
            }
            catch { }
            if (keptManual > 0)
                Ui.Info("已改纸张。其中 " + keptManual + " 行的文件名是你手动改过的，已保留不动；"
                    + "要按新纸张重新生成文件名，选中这些行点右键「应用命名规则」。");
        }

        /// <summary>v4.0.12：加长档：档位锁定到基档，短边=基档短边，长边=图框实际长边（不小于基档），
        /// 先按 MSteel 长边分数档位表自动匹配（A1+1/4 1051×594 等），匹配不到才落「A1加长 实测长×短」；
        /// 比例仍按实测反算（1:100 的图选完加长仍是 1:100，不再被库里的标准档带成 1:125/1:150）。</summary>
        private PaperSpec BuildExtendedPaper(SheetItem s, string baseName)
        {
            PaperSpec bs = PaperPresets.Get(baseName);
            double baseLong = Math.Max(bs.WidthMm, bs.HeightMm);
            double baseShort = Math.Min(bs.WidthMm, bs.HeightMm);
            double w = 0, h = 0;
            // 取「实测还原」尺寸：必须同时清掉手动覆盖和「库纸张优先」两个标记，
            // 否则库里的 A1 会盖过图框实际尺寸，选加长反而按 A1 算出 1:125。
            bool oldOv = s.PaperManualOverride;
            bool oldLib = s.PaperFromLibrary;
            try
            {
                s.PaperManualOverride = false;
                s.PaperFromLibrary = false;
                SheetPrintSize sz = PrintSizing.Resolve(s, _cfg);
                if (sz.Valid && sz.FromMeasured) { w = sz.PaperWMm; h = sz.PaperHMm; }
            }
            catch { }
            finally { s.PaperManualOverride = oldOv; s.PaperFromLibrary = oldLib; }
            // 兜底：块定义本身就是纸面尺寸时（块局部宽高 10~5000mm）直接用它，
            // 不依赖 PrintSizing 的猜测结果（例如块里画了比例、y 方向又被拉伸的图框）。
            if (w <= 0 || h <= 0)
            {
                double bw = s.BlockWMm, bh = s.BlockHMm;
                if (bw >= 10 && bw <= 5000 && bh >= 10 && bh <= 5000)
                { w = Math.Max(bw, bh); h = Math.Min(bw, bh); }
            }
            if (w <= 0 || h <= 0)
            {
                PaperSpec cur = s.Config == null ? null : s.Config.Paper;
                if (cur != null && cur.WidthMm > 0 && cur.HeightMm > 0)
                {
                    w = Math.Max(cur.WidthMm, cur.HeightMm);
                    h = Math.Min(cur.WidthMm, cur.HeightMm);
                }
            }
            if (w <= 0 || h <= 0) { w = baseLong; h = baseShort; }
            double longSide = Math.Max(w, h);
            // 图框长边小于基档标准长边（说明它本来就是标准档而不是加长）→ 按基档标准给，不硬造加长
            double useLong = longSide > baseLong * 1.005 ? longSide : baseLong;
            double useShort = baseShort;
            if (useLong <= baseLong + 0.5) return bs.Clone();
            PaperSpec g = PaperPresets.Guess(useLong, useShort);
            if (g != null && !g.IsCustom && g.Preset != null
                && g.Preset.StartsWith(baseName + "+", StringComparison.OrdinalIgnoreCase))
                return g;
            return new PaperSpec { Preset = baseName + "加长", WidthMm = useLong, HeightMm = useShort, IsCustom = true };
        }

        /// <summary>v4.0.10：点纸张格 → 两列选纸张面板（左标准幅面 / 右「或加长」/ 底自定义纸张）。</summary>
        private void OpenPaperPanelForCell(int row)
        {
            if (row < 0 || row >= _items.Count) return;
            try { if (_grid.IsCurrentCellInEditMode) _grid.EndEdit(); } catch { }
            if (!_grid.Rows[row].Selected)
            {
                _grid.ClearSelection();
                _grid.Rows[row].Selected = true;
            }
            OpenPaperPanel();
        }

        /// <summary>打开选纸张面板并应用结果到选中行（点外/Esc/取消 = 不改）。</summary>
        private void OpenPaperPanel()
        {
            List<int> idx = SelectedIndices();
            if (idx.Count == 0)
            {
                int r = _grid.CurrentCell != null ? _grid.CurrentCell.RowIndex : -1;
                if (r >= 0 && r < _items.Count) idx.Add(r);
            }
            if (idx.Count == 0) { Ui.Warn("请先选中要改纸张的行"); return; }
            SheetItem first = _items[idx[0]];
            double pw = 0, ph = 0;
            try
            {
                SheetPrintSize sz = PrintSizing.Resolve(first, _cfg);
                if (sz.Valid && sz.FromMeasured) { pw = sz.PaperWMm; ph = sz.PaperHMm; }
            }
            catch { }
            if (pw <= 0 || ph <= 0)
            {
                PaperSpec cp = first.Config == null ? null : first.Config.Paper;
                if (cp != null) { pw = cp.WidthMm; ph = cp.HeightMm; }
            }
            if (pw <= 0 || ph <= 0) { pw = 841; ph = 594; }
            PaperPick pick = null;
            using (PaperSelectForm pf = new PaperSelectForm(idx.Count, pw, ph))
            {
                if (pf.ShowDialog(this) != DialogResult.OK) return;
                pick = pf.Pick;
            }
            if (pick == null || pick.Kind == PaperPickKind.None) return;
            if (pick.Kind == PaperPickKind.Standard)
            {
                string bn = pick.BaseName;
                ApplyPaperSpecs(idx, delegate(SheetItem s) { return PaperPresets.Get(bn); },
                    "把纸张改成「" + bn + "」");
            }
            else if (pick.Kind == PaperPickKind.Extended)
            {
                string bn = pick.BaseName;
                ApplyPaperSpecs(idx, delegate(SheetItem s) { return BuildExtendedPaper(s, bn); },
                    "把纸张改成「" + bn + "加长（按实测自动匹配档位）」");
            }
            else if (pick.Kind == PaperPickKind.Custom)
            {
                double cw = pick.WidthMm, ch = pick.HeightMm;
                ApplyPaperSpecs(idx, delegate(SheetItem s)
                {
                    return new PaperSpec { Preset = "自定义", WidthMm = cw, HeightMm = ch, IsCustom = true };
                }, "把纸张改成自定义 " + cw.ToString("0.##", CultureInfo.InvariantCulture)
                    + "×" + ch.ToString("0.##", CultureInfo.InvariantCulture) + "mm");
            }
        }

        /// <summary>v4.0.10：对选中行打开「自定义纸张」小对话框（宽×高 mm，10~5000 可带小数），
        /// 预填本行当前纸张尺寸；确定后应用到选中行并以用户值为准（PaperManualOverride=true）。</summary>
        private void EditPaperDialog()
        {
            try { _grid.EndEdit(); } catch { }
            SyncAllRows();
            List<int> idx = SelectedIndices();
            if (idx.Count == 0 && _grid.CurrentCell != null
                && _grid.CurrentCell.RowIndex >= 0 && _grid.CurrentCell.RowIndex < _items.Count)
                idx.Add(_grid.CurrentCell.RowIndex);
            if (idx.Count == 0) { Ui.Warn("请先选中要改纸张尺寸的行"); return; }
            SheetItem first = _items[idx[0]];
            double pw = 0, ph = 0;
            try
            {
                SheetPrintSize sz = PrintSizing.Resolve(first, _cfg);
                if (sz.Valid && sz.FromMeasured) { pw = sz.PaperWMm; ph = sz.PaperHMm; }
            }
            catch { }
            if (pw <= 0 || ph <= 0)
            {
                PaperSpec cp = first.Config == null ? null : first.Config.Paper;
                if (cp != null) { pw = cp.WidthMm; ph = cp.HeightMm; }
            }
            if (pw <= 0 || ph <= 0) { pw = 841; ph = 594; }
            using (PaperSizeForm sf = new PaperSizeForm(pw, ph))
            {
                if (sf.ShowDialog(this) != DialogResult.OK) return;
                double cw = sf.WidthMm, ch = sf.HeightMm;
                ApplyPaperSpecs(idx, delegate(SheetItem s)
                {
                    return new PaperSpec { Preset = "自定义", WidthMm = cw, HeightMm = ch, IsCustom = true };
                }, "把纸张改成自定义 " + cw.ToString("0.##", CultureInfo.InvariantCulture)
                    + "×" + ch.ToString("0.##", CultureInfo.InvariantCulture) + "mm");
            }
        }

        /// <summary>v4.0.10：把本行纸张存为图框库同块名的默认纸张（存后下次框选/扫描同块名图框直接用）。
        /// 块名未在库里则新增一条（不再靠识别猜）。</summary>
        private void SavePaperAsLibraryDefault()
        {
            try { _grid.EndEdit(); } catch { }
            SyncAllRows();
            List<int> idx = SelectedIndices();
            if (idx.Count == 0 && _grid.CurrentCell != null
                && _grid.CurrentCell.RowIndex >= 0 && _grid.CurrentCell.RowIndex < _items.Count)
                idx.Add(_grid.CurrentCell.RowIndex);
            if (idx.Count == 0) { Ui.Warn("请先选中要保存纸张的行"); return; }
            try
            {
                FrameLibrary lib = FrameLibrary.Load();
                if (lib.Frames == null) lib.Frames = new List<FrameEntry>();
                int updated = 0, added = 0, skipped = 0;
                foreach (int i in idx)
                {
                    if (i < 0 || i >= _items.Count) continue;
                    SheetItem s = _items[i];
                    string bn = (s.BlockName ?? "").Trim();
                    PaperSpec pp = LibraryPaperFor(s);
                    if (bn.Length == 0 || pp == null) { skipped++; continue; }
                    FrameEntry hit = null;
                    foreach (FrameEntry f in lib.Frames)
                        if (!f.Deleted && string.Equals((f.BlockName ?? "").Trim(), bn, StringComparison.OrdinalIgnoreCase))
                        { hit = f; break; }
                    if (hit != null)
                    {
                        hit.Paper = pp.Clone();
                        updated++;
                    }
                    else
                    {
                        FrameEntry nf = new FrameEntry
                        {
                            BlockName = bn, Paper = pp.Clone(), Priority = 10,
                            NameTemplate = Naming.DefaultTemplate
                        };
                        lib.Frames.Add(nf);
                        added++;
                    }
                }
                if (updated + added > 0)
                {
                    lib.Save();
                    Logger.Info("纸张存为图框库默认：更新 " + updated + " 条，新增 " + added + " 条");
                    Ui.Info("已存为图框库默认纸张：更新 " + updated + " 条、新增 " + added + " 条"
                        + (skipped > 0 ? "（跳过 " + skipped + " 行：无块名或无纸张）" : "")
                        + "。\r\n下次扫描/框选同块名图框时直接使用该纸张。");
                }
                else Ui.Warn("没有可保存的纸张（选中行没有块名或没有纸张规格）。");
            }
            catch (Exception ex)
            {
                Logger.Warn("存为图框库默认纸张失败：" + ex.Message);
                Ui.Warn("保存到图框库失败：" + ex.Message);
            }
        }

        /// <summary>★ v4.0.11：存图框库默认时，若当前纸张是「比例画进块里」留下的巨大自定义
        /// （如 92500×42000），按实际将出纸张（实测÷比例，如 925×420）存，下次同块名按它反推直接认。</summary>
        private PaperSpec LibraryPaperFor(SheetItem s)
        {
            if (s == null || s.Config == null || s.Config.Paper == null) return null;
            PaperSpec pp = s.Config.Paper;
            bool huge = pp.WidthMm < 10 || pp.HeightMm < 10 || pp.WidthMm > 5000 || pp.HeightMm > 5000;
            try
            {
                SheetPrintSize sz = PrintSizing.Resolve(s, _cfg);
                if (sz.Valid)
                {
                    bool targetSane = sz.PaperWMm >= 10 && sz.PaperWMm <= 5000
                                   && sz.PaperHMm >= 10 && sz.PaperHMm <= 5000;
                    bool differs = Math.Abs(sz.PaperWMm - pp.WidthMm) > 0.05
                                || Math.Abs(sz.PaperHMm - pp.HeightMm) > 0.05;
                    if (targetSane && (huge || (pp.IsCustom && differs)))
                    {
                        string nm = (pp.Preset ?? "").Trim();
                        if (nm.Length == 0) nm = "自定义";
                        return new PaperSpec
                        {
                            Preset = nm, WidthMm = sz.PaperWMm, HeightMm = sz.PaperHMm, IsCustom = true
                        };
                    }
                }
            }
            catch { }
            return pp.Clone();
        }

        private void ApplyDenToSelected()
        {
            List<int> idx = TargetIndices();
            if (idx.Count == 0) { Ui.Warn("清单为空"); return;}
            double den;
            if (!double.TryParse(_den.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out den) || den < 0)
            { Ui.Warn("比例分母请填大于等于 0 的数字，例如 100；填 0 = 清回自动"); return;}
            if (!ConfirmBatch(den == 0 ? "把比例清回自动" : ("把比例锁定为 1:" + den.ToString("0.####", CultureInfo.InvariantCulture)), idx.Count)) return;
            // ★ v4.0.2：填 0 = 清回自动识别（解锁）；填正数 = 锁定手动比例，
            // 自动识别模式下同样生效（不再要求先切「自定义比例」模式）。
            foreach (int i in idx)
            {
                if (_items[i].Config == null) _items[i].Config = new FrameEntry();
                if (den == 0)
                {
                    _items[i].Config.ScaleNumerator = 0;
                    _items[i].Config.ScaleDenominator = 0;
                    _items[i].ManualScale = false;
                }
                else
                {
                    // 与自动值相同就不锁（见 SyncScaleCell 的同款规则），否则只是打开看一眼也会锁死
                    double autoDen = EffectiveDenAuto(_items[i]);
                    if (autoDen > 0 && Math.Abs(den - autoDen) < 0.001)
                    {
                        _items[i].Config.ScaleNumerator = 0;
                        _items[i].Config.ScaleDenominator = 0;
                        _items[i].ManualScale = false;
                    }
                    else
                    {
                        _items[i].Config.ScaleNumerator = 1;
                        _items[i].Config.ScaleDenominator = den;
                        _items[i].ManualScale = true;
                    }
                }
            }
            RefreshGrid();
        }

        /// <summary>v4.0.2：行 identity = 块名 + 窗口中心（整表重扫后据此找回同一张图的手动比例）。</summary>
        private static string SheetKey(SheetItem s)
        {
            if (s == null) return "";
            double cx = (s.WindowWcs.MinPoint.X + s.WindowWcs.MaxPoint.X) * 0.5;
            double cy = (s.WindowWcs.MinPoint.Y + s.WindowWcs.MaxPoint.Y) * 0.5;
            return (s.BlockName ?? "") + "|"
                 + cx.ToString("F1", CultureInfo.InvariantCulture) + ","
                 + cy.ToString("F1", CultureInfo.InvariantCulture);
        }

        /// <summary>v4.0.2：整表重扫前快照所有手动锁定比例，重扫后按块名+窗口写回。</summary>
        private Dictionary<string, KeyValuePair<double, double>> CaptureManualScales()
        {
            Dictionary<string, KeyValuePair<double, double>> snap =
                new Dictionary<string, KeyValuePair<double, double>>();
            for (int i = 0; i < _items.Count; i++)
            {
                SheetItem s = _items[i];
                if (s.ManualScale && s.Config != null && s.Config.ScaleDenominator > 0)
                    snap[SheetKey(s)] = new KeyValuePair<double, double>(
                        s.Config.ScaleNumerator, s.Config.ScaleDenominator);
            }
            return snap;
        }

        private void RestoreManualScales(Dictionary<string, KeyValuePair<double, double>> snap)
        {
            if (snap == null || snap.Count == 0) return;
            int n = 0;
            for (int i = 0; i < _items.Count; i++)
            {
                SheetItem s = _items[i];
                KeyValuePair<double, double> v;
                if (!snap.TryGetValue(SheetKey(s), out v)) continue;
                if (s.Config == null) s.Config = new FrameEntry();
                s.Config.ScaleNumerator = v.Key;
                s.Config.ScaleDenominator = v.Value;
                s.ManualScale = true;
                n++;
            }
            if (n > 0) Logger.Info("重新识别后恢复 " + n + " 行手动锁定比例（纸张幅面按新识别结果）");
        }

        /// <summary>★ v4.0.2：把选中行的比例恢复成自动识别（清手动锁定），不改纸张幅面。</summary>
        private void RestoreAutoScale()
        {
            List<int> idx = TargetIndices();
            if (idx.Count == 0) { Ui.Warn("清单为空"); return; }
            int n = 0;
            foreach (int i in idx)
            {
                SheetItem s = _items[i];
                if (!s.ManualScale) continue;
                if (s.Config != null)
                {
                    s.Config.ScaleNumerator = 0;
                    s.Config.ScaleDenominator = 0;
                }
                s.ManualScale = false;
                n++;
            }
            RefreshGrid();
            Ui.Info(n > 0
                ? "已把 " + n + " 行的比例恢复为自动识别（纸张幅面不变）。"
                : "所选行没有手动锁定的比例，无需恢复。");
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

        // ================================================================ 选中行拖动排序（v4.0.9）
        /// <summary>按住选中的行上下拖动：开始拖动时选中集已确定（多选则整块移动，保持相对顺序）。</summary>
        private void BeginRowDrag()
        {
            _dragPending = false;
            if (_items.Count == 0) return;
            if (_dragRow < 0 || _dragRow >= _items.Count) _dragRow = 0;
            if (!_grid.Rows[_dragRow].Selected)
            {
                _grid.ClearSelection();
                _grid.Rows[_dragRow].Selected = true;
            }
            List<SheetItem> items = new List<SheetItem>();
            foreach (int i in SelectedIndices()) items.Add(_items[i]);
            if (items.Count == 0) return;
            _dragItems = items;
            _dragging = true;
            _dropPos = -1;
            try { _grid.Cursor = Cursors.SizeNS; } catch { }
        }

        /// <summary>按鼠标 Y 计算插入边界（0..可见行数）：落在行上半 → 该行前，下半 → 下一行前。</summary>
        private void UpdateRowDrag(int y)
        {
            if (!_dragging) return;
            List<int> vis = VisibleIndices();
            if (vis.Count == 0) { _dropPos = 0; return; }
            int pos = vis.Count;
            for (int k = 0; k < vis.Count; k++)
            {
                Rectangle rr = _grid.GetRowDisplayRectangle(vis[k], false);
                if (rr.Height <= 0) continue;
                int mid = rr.Top + rr.Height / 2;
                if (y < mid) { pos = k; break; }
            }
            if (pos != _dropPos)
            {
                _dropPos = pos;
                _grid.Invalidate();
            }
            try { _grid.Cursor = Cursors.SizeNS; } catch { }
        }

        private void EndRowDrag(bool apply)
        {
            List<SheetItem> moved = _dragItems;
            int pos = _dropPos;
            bool doApply = apply && _dragging && moved != null && moved.Count > 0 && pos >= 0;
            _dragPending = false; _dragging = false; _dragRow = -1; _dropPos = -1;
            _dragItems = new List<SheetItem>();
            try { _grid.Cursor = Cursors.Default; } catch { }
            try { _grid.Invalidate(); } catch { }
            if (!doApply) return;
            _suppressPaperClick = true;
            MoveItemsToBoundary(moved, pos);
        }

        /// <summary>
        /// 把选中的一组图纸移到当前可见顺序的 boundary 位置（0=第一行前，可见行数=最后一行后），
        /// 其余行相对顺序不变；随后重编序号并刷新（图面编号/导出顺序/目录顺序同步）。
        /// </summary>
        private void MoveItemsToBoundary(List<SheetItem> moved, int boundary)
        {
            if (moved == null || moved.Count == 0) return;
            List<int> vis = VisibleIndices();
            HashSet<SheetItem> moveSet = new HashSet<SheetItem>(moved);
            SheetItem anchor = null;
            for (int k = Math.Max(0, boundary); k < vis.Count; k++)
            {
                SheetItem cand = _items[vis[k]];
                if (!moveSet.Contains(cand)) { anchor = cand; break; }
            }
            List<SheetItem> ordered = new List<SheetItem>();
            for (int i = 0; i < _items.Count; i++)
                if (moveSet.Contains(_items[i])) ordered.Add(_items[i]);
            foreach (SheetItem s in ordered) _items.Remove(s);
            int insertAt = anchor != null ? _items.IndexOf(anchor) : _items.Count;
            if (insertAt < 0) insertAt = _items.Count;
            _items.InsertRange(insertAt, ordered);
            RenumberIndex();
            RefreshGrid();
            try
            {
                _grid.ClearSelection();
                foreach (SheetItem s in ordered)
                {
                    int i = _items.IndexOf(s);
                    if (i >= 0 && i < _grid.Rows.Count && _grid.Rows[i].Visible) _grid.Rows[i].Selected = true;
                }
            }
            catch { }
            Logger.Info("清单拖动排序：移动 " + ordered.Count + " 行插入到第 " + (insertAt + 1) + " 行前，序号已重编");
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
            SyncAllRows();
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
            if (rows == null || rows.Count == 0) return;
            // ★ v4.0.23：多张预览先确认张数（逐张出临时 PDF 较耗时，「预览全部」误点一下不再默默跑整本）
            if (rows.Count > 1)
            {
                if (MessageBox.Show(this,
                        title + "：将逐张生成 " + rows.Count + " 张临时预览 PDF，再合成一本打开。\r\n"
                        + "预览只写系统临时目录，不影响正式导出。继续吗？",
                        "预览", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
            }
            _previewing = true;
            string oldStat = _stat.Text;
            bool canceledPreview = false;
            ProgressForm pf = null;
            try
            {
                try { _grid.EndEdit(); } catch { }
                SyncAllRows();

                // ★ v4.0.23：预览期间禁用清单控件、拦关窗，并给可取消的进度窗（旧版只靠 _previewing 防重入，
                //   按钮/右上角 X 仍可点，逐张之间也没有取消检查）。
                SetBusy(true);
                pf = new ProgressForm(title);
                pf.Show(this);
                Application.DoEvents();

                List<string> pdfs = new List<string>();
                List<string> failed = new List<string>();
                for (int k = 0; k < rows.Count; k++)
                {
                    if (pf.CancelRequested) { canceledPreview = true; break; }
                    int i = rows[k];
                    if (i < 0 || i >= _items.Count) continue;
                    SheetItem s = _items[i];
                    pf.SetProgress(k + 1, rows.Count, title + "：正在生成第 " + (k + 1) + " / " + rows.Count + " 张…");
                    Application.DoEvents();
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
                try { pf.Hide(); } catch { }
                if (canceledPreview)
                {
                    Ui.Info(title + " 已取消：已生成 " + pdfs.Count + " 张临时 PDF（未合并打开）。");
                    return;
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
                try { if (pf != null) { pf.Hide(); pf.Dispose(); } } catch { }
                _previewing = false;
                SetBusy(false);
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
            SyncAllRows();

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
            Point3d dnCenter = Point3d.Origin, ttCenter = Point3d.Origin;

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
                    Point3d vc;
                    string v = AttrReader.ReadRegionValueDetailed(rect, "drawno", out vc);
                    AttrReader.SetScanSpace(ObjectId.Null);
                    if (ConfirmRead("图号", v)) { hasDn = true; dnText = v; dnCenter = vc; }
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
                    Point3d vc;
                    string v = AttrReader.ReadRegionValueDetailed(rect, "title", out vc);
                    AttrReader.SetScanSpace(ObjectId.Null);
                    if (ConfirmRead("图名", v)) { hasTt = true; ttText = v; ttCenter = vc; }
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
                double ax, ay;
                if (!TryLocalNormPoint(geom, dnCenter, out ax, out ay))
                { ax = (dnx0 + dnx1) / 2; ay = (dny0 + dny1) / 2; }
                entry.DnAnchorX = Math.Max(0, Math.Min(1, ax));
                entry.DnAnchorY = Math.Max(0, Math.Min(1, ay));
                entry.DnSample = dnText; entry.ReadDrawNo = true;
            }
            if (hasTt)
            {
                entry.TtX0 = ttx0; entry.TtY0 = tty0; entry.TtX1 = ttx1; entry.TtY1 = tty1;
                double ax, ay;
                if (!TryLocalNormPoint(geom, ttCenter, out ax, out ay))
                { ax = (ttx0 + ttx1) / 2; ay = (tty0 + tty1) / 2; }
                entry.TtAnchorX = Math.Max(0, Math.Min(1, ax));
                entry.TtAnchorY = Math.Max(0, Math.Min(1, ay));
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
                            // ★ v4.0.22：校准后必须按刚保存的锚点/区域再细化一次；旧实现只读属性，
                            //   图上属性为空或与标题栏文字不一致时，校准完清单仍显示错值。
                            try
                            {
                                FrameScanner.FrameGeom gCal = FrameScanner.BuildGeom(br, tr, it.WindowWcs);
                                FrameScanner.ApplyRegionAnchor(entry, gCal, meta, entry.HasDnAnchor, entry.HasTtAnchor);
                            }
                            catch (Exception exCal) { Logger.Verbose("校准重读锚点细化失败：" + exCal.Message); }
                            it.DrawNo = meta.DrawNo ?? "";
                            it.Title = meta.Title ?? "";
                            it.Rev = meta.Rev ?? "";
                            // ★ 第二轮审核（第三方报告 P0-4）：定位校准只更新图号/图名/版次，
                            //   不再整份 Clone 覆盖本行 Config。旧代码把本行配置整份替换成库默认，会把
                            //   用户在清单里逐行改过的纸张/比例/模板悄悄改回图框库的默认值——
                            //   同块名两张图设了不同纸张时，校准任意一张的图号，另一张纸张一并被改。
                            //   校准的是图号图名锚点，与纸张比例无关，故这里保留本行 Config 原样。
                            it.MetaSource = "区域校准";
                            // ★ v4.0.13：重新从图上读到的值就是新的「原始值」基准
                            it.OriginalDrawNo = it.DrawNo ?? "";
                            it.OriginalTitle = it.Title ?? "";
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

        /// <summary>★ v4.0.22：WCS 点 → 块局部归一化坐标（校准锚点用文字中心时换算）。</summary>
        private static bool TryLocalNormPoint(FrameScanner.FrameGeom geom, Point3d p,
                                              out double nx, out double ny)
        {
            nx = ny = 0;
            if (geom == null) return false;
            if (geom.WcsToLocalNorm(new Point3d(p.X, p.Y, 0), out nx, out ny))
            {
                nx = Math.Max(0, Math.Min(1, nx));
                ny = Math.Max(0, Math.Min(1, ny));
                return true;
            }
            return false;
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
            SyncAllRows();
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
            SyncAllRows();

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
            SyncAllRows();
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
            SnapshotOriginals(pr.Added);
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

        /// <summary>v4.0.13：为清单行补记扫描原始图号/图名（只补 null，不覆盖已有基准）。</summary>
        private static void SnapshotOriginals(IEnumerable<SheetItem> items)
        {
            if (items == null) return;
            foreach (SheetItem s in items)
            {
                if (s == null) continue;
                if (s.OriginalDrawNo == null) s.OriginalDrawNo = s.DrawNo ?? "";
                if (s.OriginalTitle == null) s.OriginalTitle = s.Title ?? "";
            }
        }

        /// <summary>
        /// v4.0.13：把清单里改过的图号/图名批量写回图上对应图框属性（与自动编排共用 FrameAttrWriter）。
        ///   · 只写与扫描原始值不同的字段；图号/图名分别判断；
        ///   · 空值、TAG 缺失跳过并列明；重复图号提示（清单内 + 模型空间同块名未列入清单的图框）；
        ///   · 回读图上当前值防覆盖（图上手工改过则阻断该行），整批单事务可一次 UNDO；
        ///   · 写成功后同步原始值、文件名按新图号图名重算，红框序号不变。
        /// </summary>
        private void WriteEditsToFrames()
        {
            try { _grid.EndEdit(); } catch { }
            SyncAllRows();
            if (_items.Count == 0) { Ui.Warn("清单为空，没有可写入的图框。"); return; }
            if (!DocOk()) return;
            Autodesk.AutoCAD.ApplicationServices.Document doc = _doc ?? AcCore.DocumentManager.MdiActiveDocument;
            // 统一 DocOk：采集图还开着、且是当前活动图
            string docErr = FrameAttrWriter.CheckDocument(doc);
            if (docErr.Length > 0) { Ui.Warn(docErr); return; }
            // ★ v4.0.15：这里绝不能再补 SnapshotOriginals —— 原始值必须在扫描进清单时就定下来。
            //   若拖到这里才补，用户第一次填的图名会被当成「原始值」，于是判定为没改、一个字也写不进图上。

            List<FrameAttrEdit> edits = new List<FrameAttrEdit>();
            for (int i = 0; i < _items.Count; i++)
            {
                SheetItem s = _items[i];
                FrameAttrEdit e = new FrameAttrEdit();
                e.Key = i.ToString(CultureInfo.InvariantCulture);
                string noNow = (s.DrawNo ?? "").Trim();
                e.Label = "第 " + (i + 1) + " 行" + (noNow.Length > 0 ? " · " + noNow : "");
                e.BlockId = s.BlockId;
                e.NumberTag = s.Config == null ? "" : (s.Config.TagDrawNo ?? "").Trim();
                e.TitleTag = s.Config == null ? "" : (s.Config.TagTitle ?? "").Trim();
                e.OldDrawNo = s.OriginalDrawNo ?? "";
                e.OldTitle = s.OriginalTitle ?? "";
                e.NewDrawNo = s.DrawNo ?? "";
                e.NewTitle = s.Title ?? "";
                // ★ v4.0.15：把扫描定位位置带给兜底写入，缺 TAG 时单行文字落回原标题栏位置。
                e.DrawNoPos = s.DrawNoPos;
                e.TitlePos = s.TitlePos;
                // ★ v4.0.19：字高基准——纸面短边(mm，取图框库纸张 A2=420) + 图纸单位短边（取打印窗口 WindowWcs）。
                //   注意 s.WidthMm 是「图纸单位」不是纸面 mm（1:100 A2 图框它是 42000），纸面尺寸必须取 Config.Paper。
                //   两者比值=出图比例：1:100 → 42000/420=100 → 字高 4mm×100=400 图纸单位；其它纸张/比例等比。
                double paperShort = 420.0;
                if (s.Config != null && s.Config.Paper != null
                    && s.Config.Paper.WidthMm > 1 && s.Config.Paper.HeightMm > 1)
                    paperShort = Math.Min(s.Config.Paper.WidthMm, s.Config.Paper.HeightMm);
                e.FrameShortSideMm = paperShort;
                double wcsW = Math.Abs(s.WindowWcs.MaxPoint.X - s.WindowWcs.MinPoint.X);
                double wcsH = Math.Abs(s.WindowWcs.MaxPoint.Y - s.WindowWcs.MinPoint.Y);
                e.FrameShortSideUnits = (wcsW > 1 && wcsH > 1) ? Math.Min(wcsW, wcsH) : 0;
                // ★ v4.0.20：每张图按自己的出图比例自动反推字高（与比例列/打印同一套分母：自动=实测÷纸张，手动锁定=锁定值）。
                //   不同比例各自换算：1:50→200、1:100→400、1:200→800，不再只对单一比例写死。
                double scaleDen = 0;
                try { scaleDen = EffectiveDen(s); } catch { scaleDen = 0; }
                e.FrameScaleDen = (scaleDen > 0 && !double.IsNaN(scaleDen) && !double.IsInfinity(scaleDen)) ? scaleDen : 0;
                // ★ v4.0.17：非块图框（没有 BlockReference）——图名/图号是散落文字或还没有。
                //   这类图框不能按属性写，只能写单行文字；给出落点、空间、字高基准，绝不再整行跳过。
                if (s.BlockId.IsNull)
                {
                    e.NoBlock = true;
                    e.SpaceId = FrameAttrWriter.ResolveSpaceId(doc.Database, s.LayoutId);
                    // 非块图框没有属性位置可回读；用扫描定位点，没有就用图框中心，保证文字有落点。
                    if (!e.DrawNoPos.HasValue) e.DrawNoPos = s.Center;
                    if (!e.TitlePos.HasValue)
                    {
                        Point3d c = s.Center;
                        double dy = Math.Max(0, e.FrameShortSideUnits * 0.02);
                        e.TitlePos = new Point3d(c.X, c.Y + dy, c.Z);
                    }
                }
                // ★ v4.0.14：清单写入允许缺 TAG 时退化为单行文字；自动编排仍保持整批阻断。
                e.AllowTextFallback = true;
                edits.Add(e);
            }
            FrameAttrPlan plan = FrameAttrWriter.BuildPlan(doc.Database, edits, false);

            if (plan.Writes.Count == 0)
            {
                StringBuilder nb = new StringBuilder();
                nb.AppendLine("没有需要写入图框的修改（图号/图名与扫描时相同，或修改行被跳过）。");
                if (plan.Skipped.Count > 0)
                {
                    nb.AppendLine();
                    nb.AppendLine("以下行跳过不写：");
                    for (int k = 0; k < plan.Skipped.Count && k < 12; k++) nb.AppendLine("  · " + plan.Skipped[k].ToString());
                    if (plan.Skipped.Count > 12) nb.AppendLine("  … 还有 " + (plan.Skipped.Count - 12) + " 行");
                }
                // ★ v4.0.15：把「清单单元格本身是空的」单独说清楚，避免用户以为点了写入图框却没反应。
                List<string> emptyTargets = new List<string>();
                for (int i = 0; i < _items.Count; i++)
                {
                    SheetItem s = _items[i];
                    if (s == null) continue;
                    if (string.IsNullOrWhiteSpace(s.DrawNo)) emptyTargets.Add("第 " + (i + 1) + " 行：清单「图号」为空，无法写入");
                    if (string.IsNullOrWhiteSpace(s.Title)) emptyTargets.Add("第 " + (i + 1) + " 行：清单「图名」为空，无法写入");
                }
                if (emptyTargets.Count > 0)
                {
                    nb.AppendLine();
                    nb.AppendLine("清单里这些字段是空的（要先在表格里填上值，再点写入图框）：");
                    for (int k = 0; k < emptyTargets.Count && k < 12; k++) nb.AppendLine("  · " + emptyTargets[k]);
                    if (emptyTargets.Count > 12) nb.AppendLine("  … 还有 " + (emptyTargets.Count - 12) + " 条");
                }
                MessageBox.Show(this, nb.ToString(), "写入图框", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // ★ v4.0.23：跨图框查重只在实际有写入时才做（旧版无条件扫整个模型空间，没有要写的也白扫一遍）。
            //   模型空间里同块名、未列入清单的图框也查一遍（能查多少查多少，明示范围）
            int otherCount = 0;
            Dictionary<string, string> others = FrameAttrWriter.ScanOtherFrameNumbers(doc.Database, _items, out otherCount);
            List<string> otherDup = new List<string>();
            if (others.Count > 0)
            {
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _items.Count; i++)
                {
                    string dn = (_items[i].DrawNo ?? "").Trim();
                    if (dn.Length == 0) continue;
                    string desc;
                    if (seen.Add(dn) && others.TryGetValue(dn, out desc))
                        otherDup.Add("图号「" + dn + "」与图中未列入清单的同类图框重复：" + desc);
                }
            }
            bool anyDup = plan.HasDuplicate || otherDup.Count > 0;
            string scopeNote = "查重范围：清单内 " + _items.Count + " 张 + 模型空间同块名其他图框 " + otherCount + " 个。";

            // 二次确认：逐张列明旧值 → 新值
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("将把清单里改过的图号/图名写入图上对应图框属性（共 " + plan.Writes.Count + " 张）：");
            int shown = 0;
            foreach (FrameAttrEdit r in plan.Writes)
            {
                shown++;
                if (shown > 15) continue;
                List<string> parts = new List<string>();
                if (r.NumberChanged)
                    parts.Add("图号 " + ((r.OldDrawNo ?? "").Trim().Length == 0 ? "（空）" : r.OldDrawNo.Trim()) + " → " + r.NewDrawNo);
                if (r.TitleChanged)
                    parts.Add("图名 " + ((r.OldTitle ?? "").Trim().Length == 0 ? "（空）" : r.OldTitle.Trim()) + " → " + r.NewTitle);
                sb.AppendLine("  · " + r.Label + "：" + string.Join("；", parts.ToArray()));
            }
            if (plan.Writes.Count > 15) sb.AppendLine("  … 还有 " + (plan.Writes.Count - 15) + " 张");
            if (plan.Skipped.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("以下行跳过不写（" + plan.Skipped.Count + " 张）：");
                for (int k = 0; k < plan.Skipped.Count && k < 10; k++) sb.AppendLine("  · " + plan.Skipped[k].ToString());
                if (plan.Skipped.Count > 10) sb.AppendLine("  … 还有 " + (plan.Skipped.Count - 10) + " 条");
            }
            if (anyDup)
            {
                sb.AppendLine();
                sb.AppendLine("⚠ 重复图号提示：");
                if (plan.HasDuplicate && !string.IsNullOrEmpty(plan.DuplicateMessage)) sb.AppendLine(plan.DuplicateMessage);
                for (int k = 0; k < otherDup.Count && k < 8; k++) sb.AppendLine(otherDup[k]);
                if (otherDup.Count > 8) sb.AppendLine("  … 还有 " + (otherDup.Count - 8) + " 条");
                sb.AppendLine(scopeNote);
            }
            sb.AppendLine();
            sb.AppendLine("整批在一个事务里写入（可一次 UNDO 撤销）；写入后清单原始值同步更新、文件名按新图号图名重算，红框序号不变。");
            sb.AppendLine("图框缺少图号/图名属性 TAG 的行，不再直接跳过：会用单行文字补写（优先落回扫描定位到的标题栏位置，定位不到则落图框右下角）。");
            sb.Append(anyDup ? "图号有重复，仍要写入吗？" : "确认写入吗？");
            DialogResult dr = MessageBox.Show(this, sb.ToString(), "写入图框 · 二次确认",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (dr != DialogResult.Yes) return;

            FrameAttrWriteResult res = FrameAttrWriter.Commit(doc, plan);
            if (res.Committed)
            {
                // 写后同步：原始值更新为新值，文件名按新图号/图名重算（修文件名不跟随图号的旧问题）
                int synced = 0;
                foreach (FrameAttrEdit r in res.WrittenRows)
                {
                    int idx;
                    if (!int.TryParse(r.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx)) continue;
                    if (idx < 0 || idx >= _items.Count) continue;
                    SheetItem s = _items[idx];
                    if (r.NumberChanged) s.DrawNo = r.NewDrawNo;
                    if (r.TitleChanged) s.Title = r.NewTitle;
                    s.OriginalDrawNo = r.NewDrawNo;
                    s.OriginalTitle = r.NewTitle;
                    s.FileStem = Naming.BuildFileName(s, _cfg, idx + 1);
                    InvalidateDecisionIfTargetChanged(s);
                    synced++;
                }
                RefreshGrid();
                StringBuilder rb = new StringBuilder();
                rb.AppendLine("已写入图框：" + res.Written + " 张，图上图号/图名已更新；清单原始值已同步"
                    + (synced > 0 ? "，文件名已按新图号图名重算。" : "。"));
                if (!string.IsNullOrEmpty(res.Message)) rb.AppendLine(res.Message);
                if (res.Skipped.Count > 0)
                {
                    rb.AppendLine();
                    rb.AppendLine("跳过 " + res.Skipped.Count + " 行：");
                    for (int k = 0; k < res.Skipped.Count && k < 10; k++) rb.AppendLine("  · " + res.Skipped[k].ToString());
                    if (res.Skipped.Count > 10) rb.AppendLine("  … 还有 " + (res.Skipped.Count - 10) + " 条");
                }
                rb.AppendLine();
                rb.AppendLine("如需撤销这次写入：在 CAD 命令行执行一次 U（UNDO）。");
                MessageBox.Show(this, rb.ToString(), "写入图框", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Logger.Info("清单写入图框：" + res.Written + " 张；跳过 " + res.Skipped.Count + " 行；本次查重同类其他图框 " + otherCount + " 个");
            }
            else
            {
                StringBuilder eb = new StringBuilder();
                eb.AppendLine(res.Message);
                if (res.Skipped.Count > 0)
                {
                    eb.AppendLine("跳过 " + res.Skipped.Count + " 行：");
                    for (int k = 0; k < res.Skipped.Count && k < 10; k++) eb.AppendLine("  · " + res.Skipped[k].ToString());
                    if (res.Skipped.Count > 10) eb.AppendLine("  … 还有 " + (res.Skipped.Count - 10) + " 条");
                }
                MessageBox.Show(this, eb.ToString(), "写入图框", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Logger.Warn("清单写入图框未完成：" + res.Message);
            }
        }

        /// <summary>自动编排写入图框后提示：当前清单数据可能过期（图号/图名已被别处改动）。</summary>
        public void NotifyExternalFrameWrite()
        {
            try
            {
                if (IsDisposed) return;
                _stat.ForeColor = Color.DarkOrange;
                _stat.Text = "提示：自动编排刚修改了图框属性，本清单的图号/图名可能已过期，请重新扫描后再写入/导出。";
                string msg = "自动编排刚修改了图上图框属性，当前清单里的图号/图名可能已过期。\r\n"
                    + "建议关掉本清单重新点「批打 PDF」扫描（或点「重新框选」），再写入 / 导出，避免用旧数据覆盖刚写入的值。";
                if (Visible) MessageBox.Show(this, msg, "批打 PDF · 清单可能过期", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else Ui.Warn(msg, "批打 PDF · 清单可能过期");
            }
            catch { }
        }

        /// <summary>
        /// ★ v4.0.9 生成目录（拾取式）：
        ///   打开目录设置（字体/列/边框，配置存 config.json）→ 重复/空图号提示（可继续）→
        ///   图上点取目录左上角 → 用普通直线 + 普通文字逐格绘制（非 Table）→ 按同一份列配置导出 CSV。
        /// Esc 取消插入点：不绘制、不写 CSV、清单保留（不关清单）。
        /// </summary>
        private void GenerateCatalog()
        {
            if (_items.Count == 0) { Ui.Warn("列表为空，没有可生成的目录"); return; }
            if (!DocOk()) return;
            // 先把正在编辑的格子提交回 _items，并按当前顺序重编序号（目录内容取生成那一刻的清单）
            try { _grid.EndEdit(); } catch { }
            SyncAllRows();
            RenumberIndex();

            using (CatalogForm f = new CatalogForm(_items, _cfg))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
            }

            int dupGroups, emptyCount;
            string issues = CatalogLayout.PrecheckIssues(_items, out dupGroups, out emptyCount);
            if (issues.Length > 0)
            {
                string warn = "生成目录前检查到：\r\n\r\n" + issues
                    + "\r\n仍要继续生成目录吗？\r\n（选「是」继续；选「否」返回清单修改后重新点「生成目录」）";
                if (MessageBox.Show(warn, "生成图纸目录", MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                {
                    AcadUtil.Say("已取消生成目录（清单保留）。");
                    return;
                }
            }

            bool cancelled = false;
            Point3d? pt = null;
            using (Ui.StartInteraction(this))
            {
                AcadUtil.Say("请在图上点取「图纸目录」左上角插入点（回车 = 原点 0,0；Esc = 取消生成，不留残留）");
                pt = AcadUtil.PickPointEx("指定图纸目录左上角插入点（回车用原点，Esc 取消生成）: ", out cancelled);
            }
            if (cancelled)
            {
                AcadUtil.Say("已按 Esc 取消生成目录：未绘制、未写 CSV，清单保留。");
                return;
            }

            Point3d topLeft = pt ?? Point3d.Origin;
            string err;
            if (!Catalog.DrawCatalog(_items, topLeft, _cfg, out err))
            {
                MessageBox.Show("生成目录失败（事务已回滚，图面无残留）：\r\n" + err,
                    "生成图纸目录", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string csvPath = "";
            bool csvFailed = false;
            if (_cfg.CatalogCsv)
            {
                try
                {
                    Autodesk.AutoCAD.ApplicationServices.Document doc = AcCore.DocumentManager.MdiActiveDocument;
                    string dir = _cfg.EffectiveOutputDir(doc == null ? "" : doc.Name);
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string name = string.IsNullOrWhiteSpace(_cfg.CatalogCsvName) ? "图纸目录.csv" : _cfg.CatalogCsvName.Trim();
                    csvPath = Path.Combine(dir, name);
                    if (Catalog.WriteCsv(_items, csvPath, _cfg)) csvFailed = false;
                    else { csvPath = ""; csvFailed = true; }
                }
                catch (Exception ex)
                {
                    Logger.Warn("目录 CSV 写出失败：" + ex.Message);
                    csvPath = "";
                    csvFailed = true;
                }
            }

            string msg = "目录已生成：" + _items.Count + " 张图纸（直线 + 文字，非 Table）。";
            if (csvPath.Length > 0) msg += "\r\nCSV 已导出（列与图面目录一致）：" + csvPath;
            else if (csvFailed) msg += "\r\nCSV 导出失败，详见日志。";
            AcadUtil.Say(msg.Replace("\r\n", " "));
            MessageBox.Show(msg, "生成图纸目录", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>导出图纸目录 CSV（UTF-8 BOM，Excel 可直接双击打开；列/内容跟随当前目录配置）。</summary>
        private void ExportCsv()
        {
            if (_items.Count == 0) { Ui.Warn("列表为空，没有可导出的目录"); return;}
            try { _grid.EndEdit(); } catch { }
            SyncAllRows();
            SaveFileDialog sfd = new SaveFileDialog
            {
                Filter = "CSV 文件 (*.csv)|*.csv",
                FileName = "图纸目录_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".csv"
            };
            if (DialogResult.OK!= sfd.ShowDialog(this)) return;
            try
            {
                if (!Catalog.WriteCsv(_items, sfd.FileName, _cfg))
                {
                    Ui.Warn("导出失败，详见日志。");
                    return;
                }
                MessageBox.Show("目录已导出（列与目录设置一致）：\r\n" + sfd.FileName, "导出目录", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { Ui.Warn("导出失败：" + ex.Message);}
        }

        /// <summary>从清单直接打开图框库管理窗口（库已配置时 MP_FRAME 会跳过它，需要时在这里回去）。
        /// 改完图框库后重新扫描，替换当前清单（用户手工改过的图号/纸张会丢，故先确认）。</summary>
        private void ManageLibrary()
        {
            try { _grid.EndEdit();} catch {}
            SyncAllRows();
            FrameLibrary lib = _lib;
            using (FrameLibraryForm f = new FrameLibraryForm(lib))
            {
                f.StartPosition = FormStartPosition.CenterParent;
                f.ShowDialog(this);
                lib = f.Library;
            }
            // ★ v4.0.22：窗口里若导入/重置过图框库，_lib 指向的是旧实例；不更新的话后续校准、
            //   再次打开图框库、另存都会用旧库，甚至把新库覆盖回旧内容。
            _lib = lib;
            // 用户改了图框库后，重新扫描替换清单。
            // ★ v4.0.2：手动锁定的比例不再被覆盖——重扫前快照，重扫后按块名+窗口写回；
            //   图号/纸张仍按新库重识别（弹窗文案同步更新，不再谎称比例会丢）。
            Dictionary<string, KeyValuePair<double, double>> scaleSnap = CaptureManualScales();
            if (_items.Count > 0 && MessageBox.Show(
                "图框库已更新。是否立即按新库重新扫描？\r\n（图号/纸张按新库重识别；手工锁定的比例会保留）",
                "重新扫描", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                var doc = AcCore.DocumentManager.MdiActiveDocument;
                if (doc != null)
                {
                    ScanResult scan = FrameScanner.Scan(doc.Database, lib, _cfg);
                    _items.Clear();
                    _items.AddRange(scan.Sheets);
                    SnapshotOriginals(_items);
                    RestoreManualScales(scaleSnap);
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
            SyncAllRows();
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
                // ★ v4.0.11：有「默认 1:100 但短边校验未过」的待校准行 → 导出前汇总确认，可取消回清单。
                List<PreflightIssue> unverified = new List<PreflightIssue>();
                foreach (PreflightIssue iss in chk.Issues)
                    if (iss.Kind == PreflightIssueKind.ScaleUnverified) unverified.Add(iss);
                if (unverified.Count > 0)
                {
                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("有 " + unverified.Count + " 张图框的比例是默认 1:100，但换算后短边对不上标准幅面（可能不是 1:100 画的）：");
                    for (int k = 0; k < unverified.Count && k < 5; k++) sb.AppendLine("  " + unverified[k].ToString());
                    if (unverified.Count > 5) sb.AppendLine("  … 还有 " + (unverified.Count - 5) + " 张");
                    sb.AppendLine("清单里这些行的比例格已标橙「待校准」。");
                    sb.AppendLine("建议先取消：在「比例」格填正确比例回车锁定（或点纸张格选尺寸），右键「把选中行纸张存为图框库默认（同块名）」，下次同块名直接认。");
                    sb.AppendLine("仍要按默认 1:100 导出吗？");
                    DialogResult ru = MessageBox.Show(sb.ToString(), "比例待校准",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (ru != DialogResult.Yes) return false;
                }
                // ★ v4.0.13：导出前轻量字体检查——有缺失先汇总提示，用户选继续才出图，
                //   不许静默出图后才发现文字空白/乱码。
                try
                {
                    Autodesk.AutoCAD.ApplicationServices.Document fdoc = AcCore.DocumentManager.MdiActiveDocument;
                    if (fdoc != null)
                    {
                        List<FontStyleEntry> fm = FontAudit.CheckBeforeExport(fdoc.Database);
                        if (fm.Count > 0)
                        {
                            string fw = FontAudit.MissingSummaryText(fm, 8);
                            Logger.Warn("导出前字体检查：" + string.Join("；", FontAuditCore.MissingLines(fm).ToArray()));
                            DialogResult rf = MessageBox.Show(this,
                                fw + "\r\n可先点菜单「字体检查」查看 / 替换 / 导出字体。\r\n仍要按现在这样继续导出吗？",
                                "K-批量打印 · 字体缺失提醒", MessageBoxButtons.YesNo,
                                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                            if (rf != DialogResult.Yes) return false;
                        }
                    }
                }
                catch (Exception exFont) { Logger.Verbose("导出前字体检查失败（不影响导出）：" + exFont.Message); }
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
