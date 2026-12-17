using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;
using FlowDirection = System.Windows.Forms.FlowDirection;

namespace MPlot
{
    /// <summary>
    /// 拾取式「图纸目录设置」窗：
    ///   1) 目录字体设置：点图上任意文字（DBText/MText/块属性）拾取 字型/字高/图层/颜色，显示结果，仍可手改；
    ///   2) 目录内容设置：列可增删/上移下移，每列绑定字段；「增加列」后在图上点取两点量出列宽和行高
    ///      （横向=列宽，纵向=行高；行高全表统一，以最后一次点取为准，可手改）；边框线开关默认开；
    ///   3) 确认导出：配置落盘（config.json 的 Catalog 节），由调用方让用户点目录左上角插入点后
    ///      用普通直线 + 普通文字绘制（禁止 Table），并按同一份列配置导出 CSV。
    /// 所有数值单位都是图形单位（不是 mm）；未点取/未手改时按 字高mm × 图框放大 推导默认值。
    /// </summary>
    public sealed class CatalogForm : Form
    {
        private readonly GlobalConfig _cfg;
        private readonly List<SheetItem> _sheets;
        private readonly CatalogSettings _settings;
        private readonly List<CatalogColumn> _cols;
        private readonly double _mag;
        private readonly bool _inPaperSpace;
        private readonly string _settingsWarning;

        private NumericUpDown _textH, _rowH, _color;
        private TextBox _style, _layer;
        private Label _pickInfo, _sizeInfo, _cfgWarn;
        private CheckBox _border, _csv;
        private DataGridView _colsGrid;
        private Button _okBtn;
        private bool _loading;
        private bool _textTouched, _rowTouched;

        /// <summary>确认后的完整目录配置（含列/字体/边框），调用方直接从 _cfg.Catalog 取也可以。</summary>
        public CatalogSettings Result { get { return _settings; } }

        public CatalogForm(List<SheetItem> sheets, GlobalConfig cfg)
        {
            _cfg = cfg ?? GlobalConfig.Current;
            _sheets = sheets == null ? new List<SheetItem>() : new List<SheetItem>(sheets);

            // 从「打印设置」进入时没有清单：只为拿到图框放大倍数（与绘制时同口径）当场扫一遍；失败不影响配置。
            if (_sheets.Count == 0)
            {
                try
                {
                    Document d = AcCore.DocumentManager.MdiActiveDocument;
                    if (d != null)
                    {
                        ScanResult sr = FrameScanner.Scan(d.Database, FrameLibrary.Load(), _cfg);
                        if (sr != null && sr.Sheets != null) _sheets = sr.Sheets;
                    }
                }
                catch (Exception ex) { Logger.Verbose("目录设置：预扫描仅用于取放大倍数失败（忽略）：" + ex.Message); }
            }

            CatalogSettings src = _cfg.Catalog ?? CatalogSettings.CreateDefault();
            _settings = src.Clone();
            string warn;
            _settings.Normalize(out warn);
            _settingsWarning = warn ?? "";
            // 已保存过点取/手改的值：初始即视为「已点取」，不手改也原样保留，绝不悄悄退回默认
            _textTouched = _settings.TextHeight > 0;
            _rowTouched = _settings.RowHeight > 0;
            _cols = new List<CatalogColumn>();
            foreach (CatalogColumn c in _settings.Columns) _cols.Add(c.Clone());

            bool inPaper = false;
            try
            {
                Document d0 = AcCore.DocumentManager.MdiActiveDocument;
                if (d0 != null) inPaper = Catalog.IsCurrentSpacePaper(d0.Database);
            }
            catch { }
            _inPaperSpace = inPaper;
            _mag = CatalogLayout.EffectiveScale(_sheets, _inPaperSpace);

            double effTextH = CatalogLayout.EffectiveTextHeight(_settings, _cfg, _mag);
            double effRowH = CatalogLayout.EffectiveRowHeight(_settings, _cfg, _mag);
            int aci = Math.Max(0, Math.Min(256, _settings.ColorIndex));

            Text = "图纸目录设置（拾取式配置）";
            Font = Ui.Font9;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(860, 730);
            MinimumSize = new Size(760, 600);
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;

            _style = Ui.T(_settings.TextStyle ?? "", 110);
            _textH = Ui.N(effTextH, 0.01, 100000, 2, 100);
            _layer = Ui.T(_settings.Layer ?? "", 100);
            _color = Ui.N(aci, 0, 256, 0, 65);
            _rowH = Ui.N(effRowH, 0.01, 100000, 2, 100);
            _pickInfo = Ui.L("", 0, 550);
            _sizeInfo = Ui.L("", 0, 770);
            _border = Ui.C("绘制目录内容边框线（取消勾选=只写文字、不画线）", _settings.BorderLines);
            _csv = Ui.C("同时导出目录 CSV（Excel 可直接打开，列与目录一致）", _cfg.CatalogCsv);

            _textH.ValueChanged += delegate { if (!_loading) { _textTouched = true; UpdatePickInfo(); } };
            _rowH.ValueChanged += delegate { if (!_loading) { _rowTouched = true; } };

            // ---------------- 根容器 ----------------
            FlowLayoutPanel root = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoScroll = true, Padding = new Padding(10), Font = Ui.Font9
            };

            string topWarn = _settingsWarning.Length > 0 ? _settingsWarning : (GlobalConfig.LastCatalogWarning ?? "");
            if (topWarn.Length > 0)
            {
                _cfgWarn = Ui.L(topWarn + "（请检查列/字段后点「确认导出」保存修复结果）", 0, 810);
                _cfgWarn.ForeColor = Color.Firebrick;
                root.Controls.Add(_cfgWarn);
            }

            // ---------------- 1. 目录字体设置 ----------------
            GroupBox g1 = new GroupBox
            {
                Text = "1、目录字体设置", Font = Ui.Font9, Width = 815, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8)
            };
            FlowLayoutPanel f1 = new FlowLayoutPanel
            {
                Location = new Point(10, 24), FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = 790
            };
            f1.Controls.Add(Ui.Row(
                Ui.B("选择字符获取参数", delegate { PickFontParams(); }, 0),
                _pickInfo));
            f1.Controls.Add(Ui.Row(
                Ui.L("字型（文字样式）", 112), _style,
                Ui.L("字高（图形单位）", 112), _textH,
                Ui.L("图层", 44), _layer,
                Ui.L("颜色 ACI", 72), _color,
                Ui.L("256=随层", 0)));
            f1.Controls.Add(Ui.L("点「选择字符获取参数」后到图上点任意文字/多行文字/块属性即可取字型、字高、图层、颜色；未拾取时用默认值，不强制。", 0, 790));
            g1.Controls.Add(f1);

            // ---------------- 2. 目录内容设置 ----------------
            GroupBox g2 = new GroupBox
            {
                Text = "2、目录内容设置", Font = Ui.Font9, Width = 815, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8)
            };
            FlowLayoutPanel f2 = new FlowLayoutPanel
            {
                Location = new Point(10, 24), FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = 790
            };

            _colsGrid = new DataGridView
            {
                Width = 780, Height = 200, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                RowHeadersVisible = true, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false, Font = Ui.Font9, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
                EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2
            };
            DataGridViewComboBoxColumn fieldCol = new DataGridViewComboBoxColumn
            {
                Name = "colField", HeaderText = "字段", Width = 160, FlatStyle = FlatStyle.Flat,
                DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton
            };
            foreach (CatalogField f in CatalogFields.All) fieldCol.Items.Add(CatalogFields.DisplayName(f));
            _colsGrid.Columns.Add(fieldCol);
            _colsGrid.Columns.Add("colTitle", "列标题（表头）");
            _colsGrid.Columns["colTitle"].Width = 140;
            _colsGrid.Columns.Add("colWidth", "列宽（图形单位）");
            _colsGrid.Columns["colWidth"].Width = 140;
            _colsGrid.Columns.Add("colCustom", "自定义文字");
            _colsGrid.Columns["colCustom"].Width = 290;
            _colsGrid.CurrentCellDirtyStateChanged += delegate
            {
                if (_colsGrid.IsCurrentCellDirty && _colsGrid.CurrentCell != null && _colsGrid.CurrentCell.ColumnIndex == 0)
                    try { _colsGrid.CommitEdit(DataGridViewDataErrorContexts.Commit); } catch { }
            };
            // ★ 防 SetCurrentCellAddressCore 可重入异常（真机 v4.0.9 截图）：
            //   CellValueChanged / CellEndEdit 里绝不同步改网格（Rows.Clear / 改 CurrentCell / 写其他单元格都会重入），
            //   模型同步当场做，网格回写一律 BeginInvoke 延后到本次编辑事件结束之后。
            _colsGrid.CellValueChanged += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (_loading || e.RowIndex < 0 || e.RowIndex >= _cols.Count || e.ColumnIndex < 0) return;
                SyncColFromGrid(e.RowIndex, e.ColumnIndex, false);
            };
            _colsGrid.CellEndEdit += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (_loading || e.RowIndex < 0 || e.RowIndex >= _cols.Count || e.ColumnIndex < 0) return;
                int row = e.RowIndex, col = e.ColumnIndex;
                SyncColFromGrid(row, col, false);
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    if (row >= _cols.Count || row >= _colsGrid.Rows.Count) return;
                    bool keep = _loading;
                    _loading = true;
                    try
                    {
                        SyncColFromGrid(row, col, true);
                        if (col == 1 && _cols[row].Title.Length == 0)
                            _colsGrid.Rows[row].Cells[1].Value = CatalogSettings.ColumnHeader(_cols[row]);
                        if (col == 2)
                        {
                            // 列宽：清空/非法 → 非正数不生效，显示回当前有效列宽
                            double w;
                            if (TryParseDouble(Convert.ToString(_colsGrid.Rows[row].Cells[2].Value ?? ""), out w) && w > 0)
                                _cols[row].Width = w;
                            else if (Convert.ToString(_colsGrid.Rows[row].Cells[2].Value ?? "").Trim().Length == 0)
                                _cols[row].Width = 0;
                            _colsGrid.Rows[row].Cells[2].Value =
                                CatalogLayout.EffectiveColumnWidth(_cols[row], _mag).ToString("0.##", CultureInfo.InvariantCulture);
                        }
                    }
                    catch { }
                    finally { _loading = keep; }
                }));
            };
            _colsGrid.DataError += delegate(object s, DataGridViewDataErrorEventArgs e) { e.ThrowException = false; };

            f2.Controls.Add(_colsGrid);
            f2.Controls.Add(Ui.Row(
                Ui.B("增加列（图上点取宽/高）", delegate { AddColumnByPick(); }, 0),
                Ui.B("删除列", delegate { DeleteColumn(); }, 0),
                Ui.B("上移列", delegate { MoveColumn(-1); }, 0),
                Ui.B("下移列", delegate { MoveColumn(1); }, 0),
                Ui.L("列可增删、调序；每列绑定一个字段", 0)));
            f2.Controls.Add(_sizeInfo);
            f2.Controls.Add(Ui.Row(
                Ui.L("行高（图形单位）", 112), _rowH,
                Ui.L("全表统一：点取增加列时以最后一次点取的行高为准，未点取时默认 = 字高 × 1.8", 0, 620)));
            f2.Controls.Add(Ui.Row(_border));
            f2.Controls.Add(Ui.Row(_csv));
            f2.Controls.Add(Ui.L("「增加列」后在图上点取目录格两个角点：横向差=该列列宽，纵向差=行高（同时设为全表统一行高）；Esc 取消则不增加。列宽/行高/字高都是图形单位，显示值可直接手改；未手改的走默认推导。", 0, 780));
            g2.Controls.Add(f2);

            root.Controls.Add(g1);
            root.Controls.Add(g2);

            // ---------------- 底部按钮 ----------------
            FlowLayoutPanel bar = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 50,
                Padding = new Padding(10, 8, 10, 8), Font = Ui.Font9
            };
            _okBtn = Ui.B("确认导出", delegate { ConfirmOk(); }, 140);
            Button cancelBtn = Ui.B("取消", delegate { DialogResult = DialogResult.Cancel; Close(); }, 90);
            bar.Controls.Add(_okBtn);
            bar.Controls.Add(cancelBtn);
            AcceptButton = _okBtn;
            CancelButton = cancelBtn;

            Label foot = Ui.L("点「确认导出」保存本配置 → 在图上点取目录左上角插入点（Esc 取消不生成、清单保留）。", 0, 470);
            foot.Dock = DockStyle.Bottom;
            foot.Height = 26;
            foot.Padding = new Padding(14, 6, 0, 0);
            foot.ForeColor = Color.DimGray;

            Controls.Add(root);
            Controls.Add(foot);
            Controls.Add(bar);

            _loading = true;
            try
            {
                FillColsGrid(0);
                UpdatePickInfo();
            }
            finally { _loading = false; }

            _sizeInfo.Text = "当前图框放大倍数 " + _mag.ToString("0.##", CultureInfo.InvariantCulture)
                + (_inPaperSpace ? "（当前为布局空间，按纸面 1:1 出目录）" : "")
                + "；未点取/未手改的列宽、字高、行高按此倍数由默认纸面尺寸推导。";
        }

        // ================================================================ 字体拾取
        private void UpdatePickInfo()
        {
            if (_pickInfo == null) return;
            string style = (_style.Text ?? "").Trim();
            string layer = (_layer.Text ?? "").Trim();
            double th = (double)_textH.Value;
            int ci = (int)_color.Value;
            _pickInfo.Text = "当前：字型=" + (style.Length > 0 ? style : "(默认/Standard)")
                + "，字高=" + th.ToString("0.##", CultureInfo.InvariantCulture)
                + "，图层=" + (layer.Length > 0 ? layer : "0")
                + "，颜色=" + ColorLabel(ci)
                + (_textTouched ? "（已拾取/手改）" : "（默认推导：纸面 " + SafeCfgTextH().ToString("0.##", CultureInfo.InvariantCulture) + "mm × 放大）");
        }

        private double SafeCfgTextH()
        {
            double mm = _cfg != null ? _cfg.TableTextHeightMm : 0;
            if (mm <= 0 || double.IsNaN(mm) || double.IsInfinity(mm)) mm = CatalogLayout.DefaultTextHeightMm;
            return Math.Max(1.5, mm);
        }

        private static string ColorLabel(int ci)
        {
            if (ci == 256) return "256（随层 ByLayer）";
            if (ci == 0) return "0（随块 ByBlock）";
            switch (ci)
            {
                case 1: return "1（红）";
                case 2: return "2（黄）";
                case 3: return "3（绿）";
                case 4: return "4（青）";
                case 5: return "5（蓝）";
                case 6: return "6（洋红）";
                case 7: return "7（白/黑）";
                case 8: return "8（深灰）";
                case 9: return "9（浅灰）";
                default: return ci.ToString(CultureInfo.InvariantCulture);
            }
        }

        /// <summary>点图上任意文字对象，取其字型/字高/图层/颜色填入上方控件（显示可确认，仍可手改）。</summary>
        private void PickFontParams()
        {
            Document doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null || AcadUtil.Ed == null) { Ui.Warn("请先打开一张图纸"); return; }
            try
            {
                using (Ui.StartInteraction(this))
                {
                    Editor ed = doc.Editor;
                    for (int attempt = 0; attempt < 5; attempt++)
                    {
                        PromptEntityOptions peo = new PromptEntityOptions(
                            "\n请点选图上一个文字对象（单行文字/多行文字/块属性）获取目录字体参数（Esc 取消）: ");
                        peo.AllowNone = true;
                        PromptEntityResult per = ed.GetEntity(peo);
                        if (per.Status != PromptStatus.OK || per.ObjectId.IsNull)
                        {
                            _pickInfo.Text = "已取消拾取，字体参数保持不变";
                            return;
                        }
                        string style, layer, why;
                        double height;
                        int color;
                        if (!ReadTextParams(doc, per.ObjectId, per.PickedPoint, out style, out height, out layer, out color, out why))
                        {
                            AcadUtil.Say((why.Length > 0 ? why : "点选的不是文字对象") + "，请重点（Esc 取消）");
                            continue;
                        }
                        _loading = true;
                        try
                        {
                            if (style.Length > 0) _style.Text = style;
                            if (height > 0) _textH.Value = ClampNum(_textH, height);
                            if (layer.Length > 0) _layer.Text = layer;
                            _color.Value = Math.Max(_color.Minimum, Math.Min(_color.Maximum, color));
                        }
                        finally { _loading = false; }
                        _textTouched = true;
                        _pickInfo.Text = "已拾取：字型=" + (style.Length > 0 ? style : "(未命名/默认)")
                            + "，字高=" + height.ToString("0.##", CultureInfo.InvariantCulture)
                            + "，图层=" + (layer.Length > 0 ? layer : "0")
                            + "，颜色=" + ColorLabel(color);
                        return;
                    }
                    _pickInfo.Text = "连续 5 次都没点到文字对象，已结束拾取（参数保持不变）";
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("拾取字符参数失败：" + ex.Message);
                Ui.Warn("拾取失败：" + ex.Message);
            }
        }

        private static decimal ClampNum(NumericUpDown n, double v)
        {
            decimal d;
            try { d = (decimal)v; } catch { d = n.Minimum; }
            if (d < n.Minimum) d = n.Minimum;
            if (d > n.Maximum) d = n.Maximum;
            return d;
        }

        /// <summary>
        /// 读取文字对象的 字型/字高/图层/颜色：
        /// DBText 覆盖单行文字与块属性（AttributeReference 继承 DBText）；MText 为多行文字；
        /// 点到块参照时（在 CAD 里直接点图框上的属性，选中的往往是 INSERT）按点取位置找最近的属性文字。
        /// </summary>
        private static bool ReadTextParams(Document doc, ObjectId id, Point3d pickedPoint, out string style,
                                           out double height, out string layer, out int color, out string why)
        {
            style = ""; height = 0; layer = ""; color = 256; why = "";
            try
            {
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    Entity ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                    if (ent == null) { why = "取不到对象"; return false; }
                    DBText dt = ent as DBText;   // 含 AttributeReference
                    MText mt = ent as MText;
                    if (dt != null)
                    {
                        height = dt.Height;
                        layer = dt.Layer ?? "";
                        color = ReadColorIndex(dt);
                        style = ReadStyleName(dt, tr);
                        return true;
                    }
                    if (mt != null)
                    {
                        height = mt.TextHeight;
                        layer = mt.Layer ?? "";
                        color = ReadColorIndex(mt);
                        style = ReadStyleName(mt, tr);
                        return true;
                    }
                    BlockReference br = ent as BlockReference;
                    if (br != null)
                    {
                        AttributeReference best = null;
                        double bestD = double.MaxValue;
                        try
                        {
                            if (br.AttributeCollection != null)
                            {
                                foreach (ObjectId aid in br.AttributeCollection)
                                {
                                    AttributeReference ar = tr.GetObject(aid, OpenMode.ForRead) as AttributeReference;
                                    if (ar == null) continue;
                                    double d = 1e30;
                                    try { d = pickedPoint.DistanceTo(ar.Position); } catch { }
                                    if (best == null || d < bestD) { best = ar; bestD = d; }
                                }
                            }
                        }
                        catch (Exception exAttr) { Logger.Verbose("读取块属性参数跳过：" + exAttr.Message); }
                        if (best != null)
                        {
                            height = best.Height;
                            layer = best.Layer ?? "";
                            color = ReadColorIndex(best);
                            style = ReadStyleName(best, tr);
                            return true;
                        }
                        why = "点选的是块参照（块里没有可读的属性文字）；请点文字/多行文字/块属性";
                        return false;
                    }
                    why = "点选的是 " + ent.GetType().Name + "，不是文字对象；请点文字/多行文字/属性文字";
                    return false;
                }
            }
            catch (Exception ex)
            {
                why = "读取文字参数失败：" + ex.Message;
                return false;
            }
        }

        private static int ReadColorIndex(Entity ent)
        {
            try
            {
                if (ent.Color == null) return 256;
                Autodesk.AutoCAD.Colors.ColorMethod m = ent.Color.ColorMethod;
                if (m == Autodesk.AutoCAD.Colors.ColorMethod.ByLayer) return 256;
                if (m == Autodesk.AutoCAD.Colors.ColorMethod.ByBlock) return 0;
                return (int)ent.Color.ColorIndex;
            }
            catch { return 256; }
        }

        /// <summary>用反射读 TextStyleName/TextStyleId，避免不同 CAD 版本属性名差异直接编译/运行失败。</summary>
        private static string ReadStyleName(Entity ent, Transaction tr)
        {
            try
            {
                PropertyInfo p = ent.GetType().GetProperty("TextStyleName");
                if (p != null)
                {
                    object o = p.GetValue(ent, null);
                    if (o != null)
                    {
                        string s = o.ToString();
                        if (s.Length > 0) return s;
                    }
                }
            }
            catch { }
            try
            {
                PropertyInfo p = ent.GetType().GetProperty("TextStyleId");
                if (p != null)
                {
                    object o = p.GetValue(ent, null);
                    if (o is ObjectId)
                    {
                        ObjectId sid = (ObjectId)o;
                        if (!sid.IsNull)
                        {
                            SymbolTableRecord rec = tr.GetObject(sid, OpenMode.ForRead) as SymbolTableRecord;
                            if (rec != null && !string.IsNullOrEmpty(rec.Name)) return rec.Name;
                        }
                    }
                }
            }
            catch { }
            return "";
        }

        // ================================================================ 列编辑
        private void FillColsGrid(int selectRow)
        {
            bool old = _loading;
            _loading = true;
            try
            {
                try { if (_colsGrid.IsCurrentCellInEditMode) _colsGrid.EndEdit(); } catch { }
                _colsGrid.Rows.Clear();
                for (int i = 0; i < _cols.Count; i++)
                {
                    CatalogColumn c = _cols[i];
                    double w = CatalogLayout.EffectiveColumnWidth(c, _mag);
                    _colsGrid.Rows.Add(
                        CatalogFields.DisplayName(c.Field),
                        CatalogSettings.ColumnHeader(c),
                        w.ToString("0.##", CultureInfo.InvariantCulture),
                        c.CustomText ?? "");
                }
                if (_colsGrid.Rows.Count > 0)
                {
                    int idx = selectRow;
                    if (idx < 0 || idx >= _colsGrid.Rows.Count) idx = 0;
                    try
                    {
                        _colsGrid.CurrentCell = _colsGrid.Rows[idx].Cells[0];
                        _colsGrid.Rows[idx].Selected = true;
                    }
                    catch { }
                }
            }
            finally { _loading = old; }
        }

        /// <summary>
        /// 把指定列（editedCol：0 字段 / 1 标题 / 2 列宽 / 3 自定义文字）的网格编辑同步回 _cols。
        /// ★ 只回写用户真正编辑的那一格：列宽格平时显示的是「默认推导值」，若顺手回写会把它固化成用户值，
        ///   导致未点取的列宽不再随图框放大倍数走。
        /// </summary>
        private void SyncColFromGrid(int i, int editedCol, bool updateGrid)
        {
            if (editedCol < 0 || i < 0 || i >= _cols.Count || i >= _colsGrid.Rows.Count) return;
            DataGridViewRow r = _colsGrid.Rows[i];
            CatalogColumn c = _cols[i];

            if (editedCol == 0)
            {
                string fn = Convert.ToString(r.Cells[0].Value ?? "");
                CatalogField nf = CatalogFields.FromDisplay(fn);
                if (CatalogFields.IsKnown(nf) && nf != c.Field)
                {
                    CatalogField old = c.Field;
                    c.Field = nf;
                    if (string.IsNullOrWhiteSpace(c.Title) || c.Title == CatalogFields.DefaultTitle(old))
                    {
                        c.Title = CatalogFields.DefaultTitle(nf);
                        if (updateGrid)
                        {
                            bool keep = _loading;
                            _loading = true;
                            try { r.Cells[1].Value = c.Title; } catch { } finally { _loading = keep; }
                        }
                    }
                }
            }
            else if (editedCol == 1)
            {
                string title = Convert.ToString(r.Cells[1].Value ?? "").Trim();
                c.Title = title;   // 清空 = 回落该字段默认表头（ColumnHeader 会兜底）
            }
            else if (editedCol == 2)
            {
                double w;
                if (TryParseDouble(Convert.ToString(r.Cells[2].Value ?? ""), out w) && w > 0)
                    c.Width = w;
            }
            else if (editedCol == 3)
            {
                c.CustomText = Convert.ToString(r.Cells[3].Value ?? "");
            }
        }

        private static bool TryParseDouble(string s, out double v)
        {
            return double.TryParse((s ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                || double.TryParse((s ?? "").Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out v);
        }

        private int SelectedColIndex()
        {
            try
            {
                if (_colsGrid.CurrentRow != null) return _colsGrid.CurrentRow.Index;
                if (_colsGrid.SelectedRows.Count > 0) return _colsGrid.SelectedRows[0].Index;
            }
            catch { }
            return -1;
        }

        private CatalogField NextUnusedField()
        {
            for (int k = 0; k < CatalogFields.All.Length; k++)
            {
                CatalogField f = CatalogFields.All[k];
                bool used = false;
                for (int i = 0; i < _cols.Count; i++) if (_cols[i].Field == f) { used = true; break; }
                if (!used) return f;
            }
            return CatalogField.CustomText;
        }

        /// <summary>增加列：先加一行，再到图上点取两点量出列宽/行高；Esc 取消则撤掉新列，不留改动。</summary>
        private void AddColumnByPick()
        {
            Document doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null || AcadUtil.Ed == null) { Ui.Warn("请先打开一张图纸"); return; }
            try { if (_colsGrid.IsCurrentCellInEditMode) _colsGrid.EndEdit(); } catch { }

            CatalogField nf = NextUnusedField();
            CatalogColumn col = CatalogColumn.Make(nf);
            _cols.Add(col);
            int newIndex = _cols.Count - 1;
            FillColsGrid(newIndex);

            bool cancelled = false, ok = false;
            double w = 0, h = 0;
            string err = "";
            try
            {
                using (Ui.StartInteraction(this))
                {
                    Editor ed = doc.Editor;
                    PromptPointOptions p1o = new PromptPointOptions("\n请点取目录格的第一个角点（量取列宽/行高；Esc 取消增加列）: ");
                    p1o.AllowNone = false;
                    PromptPointResult p1 = ed.GetPoint(p1o);
                    if (p1.Status != PromptStatus.OK)
                    {
                        cancelled = true;
                    }
                    else
                    {
                        PromptCornerOptions p2o = new PromptCornerOptions(
                            "\n请点取对角点（横向=列宽，纵向=行高；Esc 取消增加列）: ", p1.Value);
                        PromptPointResult p2 = ed.GetCorner(p2o);
                        if (p2.Status != PromptStatus.OK)
                        {
                            cancelled = true;
                        }
                        else
                        {
                            Point3d a = AcadUtil.UcsToWcs(p1.Value);
                            Point3d b = AcadUtil.UcsToWcs(p2.Value);
                            w = Math.Abs(b.X - a.X);
                            h = Math.Abs(b.Y - a.Y);
                            if (w <= 1e-6 || h <= 1e-6) err = "量取的宽或高为 0，未增加列";
                            else ok = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                cancelled = true;
                err = ex.Message;
            }

            if (cancelled || !ok)
            {
                _cols.RemoveAt(newIndex);
                FillColsGrid(Math.Max(0, newIndex - 1));
                _sizeInfo.Text = cancelled
                    ? "已按 Esc 取消增加列：未新增列，配置不变"
                    : ("未增加列：" + err);
                if (!cancelled && err.Length > 0) Ui.Warn(err);
                return;
            }

            col.Width = w;
            // 行高全表统一：以最后一次点取的行高为准（可手改）
            _settings.RowHeight = Math.Max(0.01, h);
            _rowTouched = true;
            _loading = true;
            try { _rowH.Value = ClampNum(_rowH, h); } finally { _loading = false; }
            FillColsGrid(newIndex);
            _sizeInfo.Text = "已增加列：列宽 " + w.ToString("0.##", CultureInfo.InvariantCulture)
                + "，行高 " + h.ToString("0.##", CultureInfo.InvariantCulture)
                + "（行高已设为全表统一行高，可手改；单位=图形单位）";
        }

        private void DeleteColumn()
        {
            try { if (_colsGrid.IsCurrentCellInEditMode) _colsGrid.EndEdit(); } catch { }
            int idx = SelectedColIndex();
            if (idx < 0) { Ui.Warn("请先选中要删除的列"); return; }
            if (_cols.Count <= 1) { Ui.Warn("目录至少保留 1 列"); return; }
            _cols.RemoveAt(idx);
            FillColsGrid(Math.Min(idx, _cols.Count - 1));
            _sizeInfo.Text = "已删除第 " + (idx + 1) + " 列（确认导出后生效）";
        }

        private void MoveColumn(int delta)
        {
            try { if (_colsGrid.IsCurrentCellInEditMode) _colsGrid.EndEdit(); } catch { }
            int idx = SelectedColIndex();
            if (idx < 0) { Ui.Warn("请先选中要移动的列"); return; }
            int to = idx + delta;
            if (to < 0 || to >= _cols.Count) return;
            CatalogColumn tmp = _cols[idx];
            _cols[idx] = _cols[to];
            _cols[to] = tmp;
            FillColsGrid(to);
            _sizeInfo.Text = "已" + (delta < 0 ? "上移" : "下移") + "第 " + (idx + 1) + " 列到第 " + (to + 1) + " 列";
        }

        // ================================================================ 确认导出
        private void ConfirmOk()
        {
            try { if (_colsGrid.IsCurrentCellInEditMode) _colsGrid.EndEdit(); } catch { }
            if (_cols.Count == 0) { Ui.Warn("目录至少保留 1 列"); return; }
            for (int i = 0; i < _cols.Count; i++)
            {
                if (!CatalogFields.IsKnown(_cols[i].Field))
                {
                    Ui.Warn("第 " + (i + 1) + " 列还没有选择字段，请先选择字段");
                    return;
                }
            }

            _settings.Columns = _cols;
            _settings.BorderLines = _border.Checked;
            _settings.TextStyle = (_style.Text ?? "").Trim();
            _settings.Layer = (_layer.Text ?? "").Trim();
            _settings.ColorIndex = (int)_color.Value;
            _settings.TextHeight = _textTouched ? (double)_textH.Value : 0;
            _settings.RowHeight = _rowTouched ? (double)_rowH.Value : 0;

            string warn;
            if (_settings.Normalize(out warn) && warn.Length > 0) Logger.Warn(warn);

            string before = "";
            try { before = MiniJson.Stringify(_cfg); } catch { }
            GlobalConfig cfg = _cfg;
            cfg.Catalog = _settings;
            cfg.CatalogCsv = _csv.Checked;
            try
            {
                cfg.Save();
            }
            catch (Exception ex)
            {
                try { GlobalConfig.RestoreFromJson(cfg, before); } catch { }
                Ui.Warn("目录配置保存失败，磁盘上的设置没有改动：\r\n" + ex.Message
                    + "\r\n\r\n请检查配置目录写入权限后重试。");
                return;
            }
            try { GlobalConfig.ClearCatalogWarning(); } catch { }
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
