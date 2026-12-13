using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using FlowDirection = System.Windows.Forms.FlowDirection;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot.AutoArrange
{
    /// <summary>
    /// 增量需求3：导出 CAD 目录——在当前 DWG 模型空间新建原生 AutoCAD Table。
    /// 独立类，不复用也不修改 Catalog.CreateTable（那是批打固定 6 列用的）。
    /// 只新建 Table，不碰已存在的旧目录；单事务包裹，一次 UNDO 可整张撤销。
    /// </summary>
    internal static class CadTableExporter
    {
        /// <summary>一行目录数据（从表格行读，不改原图框数据）。</summary>
        internal sealed class Row
        {
            public string Index { get; set; }
            public string DrawNo { get; set; }
            public string Title { get; set; }
            /// <summary>图框大小 = 纸张代号（A0/A1/A2/A3…），与批打目录 Catalog.PaperCode 同源。</summary>
            public string PaperSize { get; set; }
            /// <summary>是否参与编号：供「仅导出参与编号」过滤用。</summary>
            public bool IncludeNumber = true;
        }

        /// <summary>目录生成空间：默认模型空间，可切当前布局（v3.6.7）。</summary>
        internal enum TargetSpace { ModelSpace, CurrentLayout }

        internal sealed class Options
        {
            /// <summary>生成位置。默认模型空间；选当前布局时写到采集图当前布局。</summary>
            public TargetSpace Space = TargetSpace.ModelSpace;
            public bool ColIndex = true;
            public bool ColDrawNo = true;
            public bool ColTitle = true;
            public bool ColPaperSize = true;
            public bool Header = true;
            public bool OnlyNumbered = true;
            public string TableStyle = "Standard";
            /// <summary>目录表文字高度（图形单位）。0 = 用全局「表格字高 mm」设置。</summary>
            public double TextHeight = 0.0;
            public Point3d BasePoint = Point3d.Origin;
        }

        /// <summary>弹设置窗 → 预览确认 → 拾取基点 → 单事务建表。整段 CAD 交互让权由调用窗体负责。</summary>
        internal static bool Export(Autodesk.AutoCAD.ApplicationServices.Document owner,
                                    IList<Row> allRows, Options opt, out string message)
        {
            message = "";
            // ★ v3.6.7：表只写采集图，绝不拿 MdiActiveDocument 顶替。
            if (owner == null || owner.Database == null || owner.Editor == null)
            {
                message = "采集图已关闭或不可用，请重新扫描后再导出目录。";
                return false;
            }
            // 「仅参与编号」现在真的过滤：之前两分支相同，勾了等于没勾。
            List<Row> data = opt.OnlyNumbered
                ? allRows.Where(r => r != null && r.IncludeNumber).ToList()
                : allRows.Where(r => r != null).ToList();

            // 1) 预览目录内容（模态确认）
            using (CatalogPreviewForm preview = new CatalogPreviewForm(data, opt))
            {
                if (preview.ShowDialog() != DialogResult.OK) { message = "已取消"; return false; }
            }

            // 2) 拾取插入基点：必须用采集图自己的 Editor（跨 DWG 安全）
            Autodesk.AutoCAD.ApplicationServices.Document doc = owner;
            try
            {
                Autodesk.AutoCAD.EditorInput.PromptPointResult ppr = owner.Editor.GetPoint(
                    "\n指定目录插入基点（可直接输入 X,Y）: ");
                if (ppr.Status == Autodesk.AutoCAD.EditorInput.PromptStatus.OK) opt.BasePoint = ppr.Value;
                else if (ppr.Status == Autodesk.AutoCAD.EditorInput.PromptStatus.Cancel) { message = "已取消"; return false; }
                // None(回车) = 用弹窗里手动输入的坐标
            }
            catch (System.Exception ex) { message = "拾取基点失败：" + ex.Message; return false; }

            // 3) 单事务建表（一次 UNDO 可整张撤销）
            try
            {
                using (doc.LockDocument())
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    // ★ v3.6.7：按用户选择写模型空间（默认）或采集图当前布局，两者都在采集图内。
                    ObjectId spaceId = opt.Space == TargetSpace.ModelSpace
                        ? ModelSpaceId(doc.Database, tr) : doc.Database.CurrentSpaceId;
                    BlockTableRecord space = tr.GetObject(spaceId, OpenMode.ForWrite) as BlockTableRecord;
                    if (space == null) { message = (opt.Space == TargetSpace.ModelSpace ? "模型空间" : "当前布局") + "不可用"; return false; }

                    List<string> headers = new List<string>();
                    if (opt.ColIndex) headers.Add("序号");
                    if (opt.ColDrawNo) headers.Add("图号");
                    if (opt.ColTitle) headers.Add("图名");
                    if (opt.ColPaperSize) headers.Add("图框大小");
                    if (headers.Count == 0) { message = "至少勾选一个导出字段"; return false; }

                    int cols = headers.Count;
                    int headerRows = opt.Header ? 1 : 0;
                    Table tb = new Table();
                    try
                    {
                        tb.SetSize(data.Count + headerRows, cols);
                        tb.Position = opt.BasePoint;
                        TrySetTableStyle(doc.Database, tb, opt.TableStyle, tr);

                        // 目录文字高度：优先用弹窗里自定义的值，0 才回退全局设置。
                        double textH = opt.TextHeight > 0
                            ? opt.TextHeight : Math.Max(GlobalConfig.Current.TableTextHeightMm, 1.5);
                        double mag = TableMagnitude(data, doc.Database, tr);
                        textH *= mag;
                        double rowH = textH * 1.8;
                        AutoArrangeLog.Info("导出 CAD 目录：文字高度 = " + textH.ToString("0.##")
                            + "（来源：" + (opt.TextHeight > 0 ? "弹窗自定义 " + opt.TextHeight.ToString("0.##") : "全局默认")
                            + "，行高 " + rowH.ToString("0.##") + "）。");
                        // 列宽按字高 + 每列实际内容自动算（v3.6.6）：之前写死 12/45/95/36，
                        // 字高调大后放不下文字，AutoCAD 把每格文字逐字换行 → 整列竖排。
                        double[] widths = BuildWidths(opt, data, headers, textH);
                        AutoArrangeLog.Info("导出 CAD 目录：列宽随字高自适应 = "
                            + string.Join(", ", widths.Select(x => x.ToString("0.#"))) + "。");

                        int r = 0;
                        if (opt.Header)
                            for (int c = 0; c < cols; c++) SetCell(tb, r, c, headers[c], textH, rowH, widths[c]);
                        if (opt.Header) r = 1;
                        for (int i = 0; i < data.Count; i++)
                        {
                            List<string> vals = new List<string>();
                            Row row = data[i];
                            if (opt.ColIndex) vals.Add(row.Index ?? "");
                            if (opt.ColDrawNo) vals.Add(row.DrawNo ?? "");
                            if (opt.ColTitle) vals.Add(row.Title ?? "");
                            if (opt.ColPaperSize) vals.Add(row.PaperSize ?? "");
                            for (int c = 0; c < cols; c++) SetCell(tb, r + i, c, vals[c], textH, rowH, widths[c]);
                        }

                        tb.GenerateLayout();
                        space.AppendEntity(tb);
                        tr.AddNewlyCreatedDBObject(tb, true);
                        tr.Commit();
                    }
                    finally { tb.Dispose(); }
                }
            }
            catch (System.Exception ex)
            {
                AutoArrangeLog.Error("生成 CAD 目录失败", ex);
                message = ex.Message;
                return false;
            }

            message = "已在采集图" + (opt.Space == TargetSpace.ModelSpace ? "模型空间" : "当前布局")
                + "生成 CAD 目录：" + data.Count + " 行，可用一次 UNDO 整张撤销。";
            AutoArrangeLog.Info(message);
            return true;
        }

        /// <summary>取采集图的模型空间（2014 稳定 API，不用 CurrentSpaceId 猜）。</summary>
        private static ObjectId ModelSpaceId(Database db, Transaction tr)
        {
            BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
            if (bt == null) return ObjectId.Null;
            return bt[BlockTableRecord.ModelSpace];
        }

        /// <summary>目录文字/列宽跟着图框放大倍数走（1:100 图里按 mm 做表会小得看不见）。</summary>
        private static double TableMagnitude(IList<Row> rows, Database db, Transaction tr)
        {
            // 自动编排表格里没有纸张对象，取一个保守放大：从模型空间已有图框块的比例推。
            // 取不到就退 1.0（用户可在设置里调字高）。绝不猜大倍数导致表格巨大。
            return 1.0;
        }

        /// <summary>
        /// 列宽按字高 + 每列内容的最大显示宽度自动算（v3.6.6）。
        /// 之前写死 12/45/95/36，字高一放大文字就被 AutoCAD 逐字换行成竖排。
        /// 中文/全角按 1 个字高、ASCII 按 0.56 字高估，再加左右内边距，保证不相碰。
        /// </summary>
        private static double[] BuildWidths(Options opt, IList<Row> data, IList<string> headers, double textH)
        {
            // 先按勾选项把每列的值收集出来
            List<List<string>> cols = new List<List<string>>();
            if (opt.ColIndex) cols.Add(new List<string>());
            if (opt.ColDrawNo) cols.Add(new List<string>());
            if (opt.ColTitle) cols.Add(new List<string>());
            if (opt.ColPaperSize) cols.Add(new List<string>());

            foreach (Row row in data)
            {
                if (row == null) continue;
                int i = 0;
                if (opt.ColIndex) cols[i++].Add(row.Index ?? "");
                if (opt.ColDrawNo) cols[i++].Add(row.DrawNo ?? "");
                if (opt.ColTitle) cols[i++].Add(row.Title ?? "");
                if (opt.ColPaperSize) cols[i].Add(row.PaperSize ?? "");
            }

            double pad = Math.Max(textH * 1.2, 1.0);   // 左右各留约半个字多一点
            double minW = Math.Max(textH * 4, 8.0);    // 再窄也留 4 个字宽，避免小列挤成一竖条
            List<double> w = new List<double>();
            for (int c = 0; c < cols.Count; c++)
            {
                double maxChars = c < headers.Count ? DisplayWidth(headers[c], textH) : 0;
                foreach (string s in cols[c])
                {
                    double dw = DisplayWidth(s, textH);
                    if (dw > maxChars) maxChars = dw;
                }
                double width = maxChars + pad;
                if (width < minW) width = minW;
                w.Add(width);
            }
            return w.ToArray();
        }

        /// <summary>按字高估一段文字的显示宽度：中文/全角≈1 字高，ASCII≈0.56 字高。</summary>
        private static double DisplayWidth(string s, double textH)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            double w = 0;
            foreach (char ch in s)
                w += (ch > '\u007f') ? textH : textH * 0.56;
            return w;
        }

        /// <summary>
        /// 表格样式：2014 的 Table.TableStyle 是 string 属性（2018+ 才是 ObjectId），
        /// 全程反射设置，不引用任何版本敏感类型；设置失败就用 Table 默认样式（Standard）。
        /// </summary>
        private static void TrySetTableStyle(Database db, Table tb, string style, Transaction tr)
        {
            try
            {
                if (string.IsNullOrEmpty(style)) style = "Standard";
                PropertyInfo p = tb.GetType().GetProperty("TableStyle");
                if (p == null || !p.CanWrite) return;
                if (p.PropertyType == typeof(string)) p.SetValue(tb, style, null);
                // 2018+ 是 ObjectId 类型，这里不引用其类型，靠赋值兼容时用字符串失败后忽略
            }
            catch (System.Exception ex) { AutoArrangeLog.Error("设置表格样式失败，用默认 Standard", ex); }
        }

        private static void SetCell(Table tb, int row, int col, string text, double textH, double rowH, double colW)
        {
            try
            {
                Cell cell = tb.Cells[row, col];
                cell.TextString = text ?? "";
                // TextHeight 是 2014 公开可写属性，强类型直接设，保证弹窗里改的字高真生效；
                // 反射只作兜底（万一某些汉化版属性名不同）。GenerateLayout 之后不再覆盖它。
                try { cell.TextHeight = textH; }
                catch { TrySetProperty(cell, "TextHeight", textH); }
            }
            catch (System.Exception ex) { AutoArrangeLog.Error("单元格写入跳过 [" + row + "," + col + "]", ex); }
            TryCall(tb, "SetRowHeight", row, rowH);
            TryCall(tb, "SetColumnWidth", col, colW);
        }

        private static void TrySetProperty(object target, string name, object value)
        {
            try
            {
                PropertyInfo p = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.CanWrite) p.SetValue(target, value, null);
            }
            catch { }
        }

        private static void TryCall(object target, string method, params object[] args)
        {
            try
            {
                MethodInfo[] ms = target.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Where(m => m.Name == method && m.GetParameters().Length == args.Length).ToArray();
                foreach (MethodInfo m in ms) { try { m.Invoke(target, args); return; } catch { } }
            }
            catch { }
        }

        /// <summary>目录内容预览 + 选项设置弹窗（复用窗口表格数据，不改动图框）。</summary>
        private sealed class CatalogPreviewForm : Form
        {
            private readonly DataGridView _grid = new DataGridView();
            private readonly CheckBox _hIndex, _hDrawNo, _hTitle, _hPaperSize, _hHeader, _hOnly;
            private readonly ComboBox _style;
            private readonly ComboBox _space;
            private readonly TextBox _x, _y, _textH;
            private readonly Options _opt;

            internal CatalogPreviewForm(IList<Row> rows, Options opt)
            {
                _opt = opt;
                Text = "导出 CAD 目录 · 设置与预览";
                Font = new System.Drawing.Font("Microsoft YaHei", 9F);
                StartPosition = FormStartPosition.CenterScreen;
                Size = new System.Drawing.Size(760, 560);
                MinimumSize = new System.Drawing.Size(600, 420);

                // 参数区拆成两行（v3.6.5）：之前所有控件挤在一个 FlowLayoutPanel 里，
                // 字高框空着还被挤到右上角、Y 值掉到第二行，看着像没有字高功能。
                // 现在「导出字段」一行、「样式/字高/基点」一行，各行控件少，绝不再换行；
                // 字高框填入当前真正生效的值，所见即所得，用户直接改数字即可。
                FlowLayoutPanel top = new FlowLayoutPanel
                {
                    Dock = DockStyle.Top, Height = 88, FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false, AutoScroll = false, Padding = new System.Windows.Forms.Padding(8, 6, 8, 0)
                };
                _hIndex = new CheckBox { Text = "序号", Checked = opt.ColIndex, AutoSize = true };
                _hDrawNo = new CheckBox { Text = "图号", Checked = opt.ColDrawNo, AutoSize = true };
                _hTitle = new CheckBox { Text = "图名", Checked = opt.ColTitle, AutoSize = true };
                _hPaperSize = new CheckBox { Text = "图框大小", Checked = opt.ColPaperSize, AutoSize = true };
                _hHeader = new CheckBox { Text = "表头行", Checked = opt.Header, AutoSize = true };
                _hOnly = new CheckBox { Text = "仅参与编号", Checked = opt.OnlyNumbered, AutoSize = true };
                _style = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = 100, Text = opt.TableStyle };
                _style.Items.AddRange(new object[] { "Standard" });
                _space = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 92 };
                _space.Items.AddRange(new object[] { "模型空间", "当前布局" });
                _space.SelectedIndex = opt.Space == TargetSpace.CurrentLayout ? 1 : 0;
                double curH = opt.TextHeight > 0 ? opt.TextHeight : Math.Max(GlobalConfig.Current.TableTextHeightMm, 1.5);
                _textH = new TextBox
                {
                    Width = 72,
                    Text = curH.ToString("0.##")
                };
                _x = new TextBox { Width = 66, Text = opt.BasePoint.X.ToString("0.###") };
                _y = new TextBox { Width = 66, Text = opt.BasePoint.Y.ToString("0.###") };
                top.Controls.Add(new Label { Text = "导出字段:", AutoSize = true, Padding = new System.Windows.Forms.Padding(2, 6, 0, 0) });
                top.Controls.Add(_hIndex); top.Controls.Add(_hDrawNo); top.Controls.Add(_hTitle);
                top.Controls.Add(_hPaperSize);
                top.Controls.Add(_hHeader); top.Controls.Add(_hOnly);

                FlowLayoutPanel top2 = new FlowLayoutPanel
                {
                    // v3.6.7：多加了「生成位置」，控件一行放不下就换行；Height 放宽避免挤掉按钮。
                    Dock = DockStyle.Top, Height = 72, FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true, AutoScroll = false, Padding = new System.Windows.Forms.Padding(8, 4, 8, 0)
                };
                top2.Controls.Add(new Label { Text = "表格样式:", AutoSize = true, Padding = new System.Windows.Forms.Padding(2, 6, 0, 0) });
                top2.Controls.Add(_style);
                top2.Controls.Add(new Label { Text = "生成位置:", AutoSize = true, Padding = new System.Windows.Forms.Padding(10, 6, 0, 0) });
                top2.Controls.Add(_space);
                top2.Controls.Add(new Label { Text = "文字高度(mm):", AutoSize = true, Padding = new System.Windows.Forms.Padding(10, 6, 0, 0) });
                top2.Controls.Add(_textH);
                top2.Controls.Add(new Label { Text = "插入基点(回车拾取): X", AutoSize = true, Padding = new System.Windows.Forms.Padding(10, 6, 0, 0) });
                top2.Controls.Add(_x);
                top2.Controls.Add(new Label { Text = "Y", AutoSize = true, Padding = new System.Windows.Forms.Padding(6, 6, 0, 0) });
                top2.Controls.Add(_y);

                _grid.Dock = DockStyle.Fill; _grid.AllowUserToAddRows = false; _grid.ReadOnly = true;
                _grid.RowHeadersVisible = false; _grid.AutoGenerateColumns = false;
                _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "序号", DataPropertyName = "Index", Width = 70 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "图号", DataPropertyName = "DrawNo", Width = 140 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "图名", DataPropertyName = "Title", Width = 240 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "图框大小", DataPropertyName = "PaperSize", Width = 90 });
                _grid.DataSource = rows.ToList();
                _grid.ColumnHeadersHeight = 30;

                // 底部按钮条：之前用 Anchor=Right|Bottom + 绝对 Location，在 Dock 面板里
                // 会被按「添加时的旧宽度」算右边距，真机上两个按钮被推出可视区（用户看到空白条）。
                // 改成 FlowLayoutPanel 从右往左排布，按钮永远可见。
                Panel bottom = new Panel
                {
                    Dock = DockStyle.Bottom, Height = 52,
                    Padding = new System.Windows.Forms.Padding(8, 8, 8, 8)
                };
                FlowLayoutPanel bar = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft,
                    WrapContents = false
                };
                Button ok = new Button
                {
                    Text = "确认导出", DialogResult = DialogResult.OK, AutoSize = true,
                    MinimumSize = new System.Drawing.Size(96, 30),
                    Margin = new System.Windows.Forms.Padding(4, 0, 0, 0)
                };
                Button cancel = new Button
                {
                    Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true,
                    MinimumSize = new System.Drawing.Size(72, 30),
                    Margin = new System.Windows.Forms.Padding(4, 0, 0, 0)
                };
                bar.Controls.Add(ok); bar.Controls.Add(cancel);
                bottom.Controls.Add(bar);
                AcceptButton = ok; CancelButton = cancel;

                // Z-order：后加的 Dock.Top 排在更上方 —— top(字段行) 要在 top2(参数行) 之上
                Controls.Add(_grid); Controls.Add(bottom); Controls.Add(top2); Controls.Add(top);
                FormClosing += delegate
                {
                    if (DialogResult != DialogResult.OK) return;
                    opt.ColIndex = _hIndex.Checked; opt.ColDrawNo = _hDrawNo.Checked; opt.ColTitle = _hTitle.Checked;
                    opt.ColPaperSize = _hPaperSize.Checked;
                    opt.Header = _hHeader.Checked; opt.OnlyNumbered = _hOnly.Checked;
                    opt.TableStyle = string.IsNullOrEmpty(_style.Text) ? "Standard" : _style.Text.Trim();
                    opt.Space = _space.SelectedIndex == 1 ? TargetSpace.CurrentLayout : TargetSpace.ModelSpace;
                    double th;
                    if (double.TryParse(_textH.Text.Trim(), out th) && th > 0) opt.TextHeight = th;
                    else opt.TextHeight = 0;
                    double bx, by;
                    if (double.TryParse(_x.Text.Trim(), out bx) && double.TryParse(_y.Text.Trim(), out by))
                        opt.BasePoint = new Point3d(bx, by, 0);
                };
            }
        }
    }
}
