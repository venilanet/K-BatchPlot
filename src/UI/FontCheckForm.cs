using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot
{
    /// <summary>
    /// 字体检查结果窗口（v4.0.13，参照 MSteel 字体文件检查）：
    ///   · 表格四列：序号 / 字体样式名称 / 标准字体文件 / 大字体文件；缺失字体红色显示；
    ///   · 右下「显示全部字体样式」：取消勾选只看缺失行；标题提示「以下红色字体文件缺失」；
    ///   · 底部「替换选中字体…」（v4.0.15 单项点选替换，双击行也可）+ 两个整批替换 / 导出 / 确定；
    ///   · 检查不修改图纸；替换只改样式定义，二次确认 + 单事务可撤销，外部参照样式跳过并提示。
    /// </summary>
    public sealed class FontCheckForm : Form
    {
        private readonly List<FontStyleEntry> _styles;
        private readonly List<FontStyleEntry> _rowMap = new List<FontStyleEntry>();
        private readonly DataGridView _grid = new DataGridView();
        private readonly Label _title = new Label();
        private readonly Label _hint = new Label();
        private readonly CheckBox _showAll = new CheckBox();
        private Button _bSelected;
        private bool _refreshing;

        public FontCheckForm(List<FontStyleEntry> styles, bool showAll)
        {
            _styles = styles ?? new List<FontStyleEntry>();
            Text = "字体检查";
            Font = Ui.Font9;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            ClientSize = new Size(900, 560);
            MinimumSize = new Size(720, 420);

            Panel top = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(10, 8, 10, 4) };
            _title.Dock = DockStyle.Fill;
            _title.AutoSize = false;
            _title.TextAlign = ContentAlignment.MiddleLeft;
            _title.Font = new Font(Ui.Font9, FontStyle.Bold);
            top.Controls.Add(_title);

            _grid.Dock = DockStyle.Fill;
            _grid.ReadOnly = true;
            _grid.AllowUserToAddRows = false;
            _grid.AllowUserToDeleteRows = false;
            _grid.RowHeadersVisible = false;
            _grid.Font = Ui.Font9;
            _grid.BackgroundColor = SystemColors.Window;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.MultiSelect = false;
            _grid.DoubleClick += delegate { DoReplaceSelected(); };
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            _grid.ScrollBars = ScrollBars.Both;
            _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            _grid.ColumnHeadersHeight = 30;
            _grid.Columns.Add("cNo", "序号");
            _grid.Columns["cNo"].Width = 50;
            _grid.Columns.Add("cStyle", "字体样式名称");
            _grid.Columns["cStyle"].Width = 260;
            _grid.Columns.Add("cStd", "标准字体文件");
            _grid.Columns["cStd"].Width = 260;
            _grid.Columns.Add("cBig", "大字体文件");
            _grid.Columns["cBig"].Width = 220;
            foreach (DataGridViewColumn col in _grid.Columns) col.SortMode = DataGridViewColumnSortMode.NotSortable;
            _grid.DataError += delegate(object s, DataGridViewDataErrorEventArgs e) { e.ThrowException = false; };

            Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 118, Padding = new Padding(10, 4, 10, 6) };
            _hint.Text = "单项替换：单击选中一行 → 点「替换选中字体…」或双击该行；下一步可在字体列表里单击选中字体文件。";
            _hint.AutoSize = true;
            _hint.Font = Ui.Font9;
            _hint.ForeColor = Color.DimGray;
            _hint.Dock = DockStyle.Bottom;
            _hint.Padding = new Padding(0, 2, 0, 0);
            FlowLayoutPanel checkRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, Height = 28, FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false, AutoSize = false, Padding = new Padding(0)
            };
            _showAll.Text = "显示全部字体样式";
            _showAll.AutoSize = true;
            _showAll.Font = Ui.Font9;
            _showAll.Checked = showAll;
            _showAll.Padding = new Padding(0, 4, 4, 0);
            _showAll.CheckedChanged += delegate
            {
                if (_refreshing) return;
                RefreshRows();
            };
            checkRow.Controls.Add(_showAll);

            FlowLayoutPanel btnRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false, AutoSize = false, Padding = new Padding(0)
            };
            _bSelected = Ui.B("替换选中字体…", delegate { DoReplaceSelected(); }, 0);
            Button bStd = Ui.B("一键替换所有缺失的标准字体文件", delegate { DoReplace(true); }, 0);
            Button bBig = Ui.B("一键替换所有缺失的大字体文件", delegate { DoReplace(false); }, 0);
            Button bExport = Ui.B("导出字体文件…", delegate { FontUi.RunExport(this); }, 0);
            Button bOk = Ui.B("确定", delegate { Close(); }, 80);
            btnRow.Controls.Add(_bSelected);
            btnRow.Controls.Add(bStd);
            btnRow.Controls.Add(bBig);
            btnRow.Controls.Add(bExport);
            btnRow.Controls.Add(bOk);
            // 先加 Fill / Bottom，再加 Top（WinForms 最后加入的先停靠）：btnRow 占剩余高度，checkRow 贴底栏顶
            bottom.Controls.Add(btnRow);
            bottom.Controls.Add(_hint);
            bottom.Controls.Add(checkRow);

            // 先加 Fill、后加 Bottom/Top（WinForms 最后加入的先停靠）
            Controls.Add(_grid);
            Controls.Add(bottom);
            Controls.Add(top);

            RefreshRows();
        }

        private void RefreshRows()
        {
            _refreshing = true;
            try
            {
                List<FontStyleEntry> missing = FontAuditCore.MissingOnly(_styles);
                bool anyMissing = missing.Count > 0;
                if (anyMissing)
                {
                    _title.Text = "以下红色字体文件缺失（共 " + missing.Count + " 个样式，全部样式 " + _styles.Count + " 个）";
                    _title.ForeColor = Color.Red;
                }
                else
                {
                    _title.Text = "无字体文件缺失（共 " + _styles.Count + " 个样式）";
                    _title.ForeColor = Color.Green;
                }
                List<FontStyleEntry> rows = _showAll.Checked ? _styles : missing;
                _grid.Rows.Clear();
                _rowMap.Clear();
                int idx = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    FontStyleEntry e = rows[i];
                    if (e == null) continue;
                    _rowMap.Add(e);
                    idx++;
                    string std = e.HasStandard ? e.StandardFont : "---";
                    string big = e.HasBigFont ? e.BigFont : "---";
                    string styleName = (e.StyleName ?? "") + (e.IsXref ? "（外部参照）" : "");
                    int ri = _grid.Rows.Add(idx.ToString(), styleName, std, big);
                    DataGridViewRow r = _grid.Rows[ri];
                    r.Cells[0].ToolTipText = "序号";
                    r.Cells[1].ToolTipText = string.IsNullOrEmpty(e.Note) ? styleName : (styleName + "：" + e.Note);
                    r.Cells[2].ToolTipText = !e.HasStandard ? "未设置标准字体"
                        : (e.StandardMissing ? "缺失：未在图纸目录 / 支持路径 / 字体目录找到 " + e.StandardFont
                                            : "位置：" + e.StandardFoundPath);
                    r.Cells[3].ToolTipText = !e.HasBigFont ? "未设置大字体"
                        : (e.BigFontMissing ? "缺失：未在图纸目录 / 支持路径 / 字体目录找到 " + e.BigFont
                                            : "位置：" + e.BigFontFoundPath);
                    if (e.StandardMissing) r.Cells[2].Style.ForeColor = Color.Red;
                    if (e.BigFontMissing) r.Cells[3].Style.ForeColor = Color.Red;
                }
            }
            finally { _refreshing = false; }
        }

        /// <summary>★ v4.0.15：选中一行只替换这一行对应的字体，不再强制整批替换。</summary>
        private void DoReplaceSelected()
        {
            try
            {
                int row = _grid.CurrentRow == null ? -1 : _grid.CurrentRow.Index;
                if (row < 0 || row >= _rowMap.Count)
                {
                    MessageBox.Show(this, "请先在上方表格单击选中一个字体样式（缺失行默认只显示缺失项）。",
                        "字体检查", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                FontStyleEntry e = _rowMap[row];
                if (e == null) return;
                if (e.IsXref)
                {
                    MessageBox.Show(this, "样式「" + e.StyleName + "」来自外部参照，只读不可替换。",
                        "字体检查", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                bool missStd = e.StandardMissing;
                bool missBig = e.BigFontMissing;
                bool hasStd = e.HasStandard;
                bool hasBig = e.HasBigFont;
                bool standard;
                if (missStd && missBig)
                {
                    DialogResult which = MessageBox.Show(this,
                        "样式「" + e.StyleName + "」的标准字体和大字体都缺失。\r\n\r\n"
                        + "是(Y) = 只替换标准字体\r\n否(N) = 只替换大字体\r\n取消 = 不替换",
                        "字体检查 · 选择要替换的项",
                        MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
                    if (which == DialogResult.Cancel) return;
                    standard = (which == DialogResult.Yes);
                }
                else if (missStd) standard = true;
                else if (missBig) standard = false;
                else if (hasStd && !hasBig) standard = true;    // 都在但只有一个字段有值：替换那个
                else if (!hasStd && hasBig) standard = false;
                else if (hasStd && hasBig)
                {
                    // ★ v4.0.16：字体文件能找到、但用户就是想换成别的（字形/出图方要求）。
                    //   旧版在这里一键判定为无需处理并直接返回，正是「不能单项替换」的根因。
                    DialogResult which = MessageBox.Show(this,
                        "样式「" + e.StyleName + "」的字体都能找到，但仍可单独指定替换。\r\n\r\n"
                        + "是(Y) = 替换标准字体（当前：" + e.StandardFont + "）\r\n"
                        + "否(N) = 替换大字体（当前：" + e.BigFont + "）\r\n"
                        + "取消 = 不替换",
                        "字体检查 · 选择要替换的项",
                        MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
                    if (which == DialogResult.Cancel) return;
                    standard = (which == DialogResult.Yes);
                }
                else standard = true;   // 两个字段都空：默认当标准字体处理

                string kind = standard ? "标准字体" : "大字体";
                string oldFont = standard ? e.StandardFont : e.BigFont;
                string defaultFont = standard ? "simplex.shx" : "gbcbig.shx";
                List<FontFileChoice> choices = FontAudit.AvailableFonts(standard, defaultFont);
                string chosen = "";
                using (FontPickerForm pick = new FontPickerForm(choices, standard, defaultFont))
                {
                    if (pick.ShowDialog(this) != DialogResult.OK) return;
                    chosen = pick.SelectedFontName;
                }
                if (string.IsNullOrWhiteSpace(chosen)) chosen = defaultFont;
                string confirm = "只替换一个样式：\r\n\r\n"
                    + "  样式：" + e.StyleName + "\r\n"
                    + "  项目：" + kind + "\r\n"
                    + "  原值：" + (string.IsNullOrEmpty(oldFont) ? "（空）" : oldFont) + "\r\n"
                    + "  新值：" + chosen + "\r\n\r\n"
                    + "其他字体样式不会被改动。确认替换？";
                if (MessageBox.Show(this, confirm, "字体检查 · 单项替换确认",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
                string msg;
                bool ok = FontAudit.ReplaceOne(standard, e.StyleName, chosen, out msg);
                string dn, dd;
                _styles.Clear();
                _styles.AddRange(FontAudit.Collect(out dn, out dd));
                RefreshRows();
                MessageBox.Show(this, ok ? msg : ("替换未完成：" + msg), "字体检查",
                    MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                Logger.Warn("单项替换字体失败：" + ex.Message);
                MessageBox.Show(this, "单项替换失败：" + ex.Message, "字体检查", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void DoReplace(bool standard)
        {
            try
            {
                string dn, dd;
                List<FontStyleEntry> fresh = FontAudit.Collect(out dn, out dd);
                _styles.Clear();
                _styles.AddRange(fresh);
                RefreshRows();
                List<string> xref;
                List<FontStyleEntry> targets = FontAuditCore.ReplacableStyles(_styles, standard, out xref);
                string kind = standard ? "标准字体" : "大字体";
                if (targets.Count == 0)
                {
                    MessageBox.Show(this,
                        "没有缺失且可替换的" + kind + "。"
                        + (xref.Count > 0 ? "\r\n（有 " + xref.Count + " 个外部参照样式缺失，只读不可修改。）" : ""),
                        "字体检查", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                string defaultFont = standard ? "simplex.shx" : "gbcbig.shx";
                // ★ v4.0.14：按真机截图改成点选式字体列表（可筛选、单击选中、双击确定），
                //   保留「浏览文件…」兜底，不再强制打开系统文件对话框手输。
                List<FontFileChoice> choices = FontAudit.AvailableFonts(standard, defaultFont);
                string chosen = "";
                using (FontPickerForm pick = new FontPickerForm(choices, standard, defaultFont))
                {
                    if (pick.ShowDialog(this) != DialogResult.OK) return;
                    chosen = pick.SelectedFontName;
                }
                if (string.IsNullOrWhiteSpace(chosen)) chosen = defaultFont;
                string confirm = FontAuditCore.BuildReplaceConfirm(standard, chosen, targets.Count, xref.Count);
                if (MessageBox.Show(this, confirm, "字体检查 · 替换确认",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
                int changed;
                List<string> skipped;
                string msg;
                bool ok = FontAudit.ReplaceMissing(standard, chosen, out changed, out skipped, out msg);
                _styles.Clear();
                _styles.AddRange(FontAudit.Collect(out dn, out dd));
                RefreshRows();
                if (ok)
                {
                    string extra = (skipped != null && skipped.Count > 0)
                        ? "\r\n外部参照样式已跳过：" + string.Join("、", skipped.ToArray()) : "";
                    MessageBox.Show(this, msg + extra
                        + "\r\n如需还原：在 CAD 命令行输入 U（UNDO）一次即可撤销整批替换。",
                        "字体检查", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show(this, "替换未完成：" + msg + "\r\n没有修改任何样式。",
                        "字体检查", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("一键替换字体失败：" + ex.Message);
                MessageBox.Show(this, "替换失败：" + ex.Message, "字体检查", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    /// <summary>字体检查 / 导出的界面流程入口（命令与窗口按钮共用）。</summary>
    internal static class FontUi
    {
        public static void RunCheck()
        {
            try
            {
                if (AcCore.DocumentManager.MdiActiveDocument == null) { Ui.Warn("请先打开一张图纸。"); return; }
                string dn, dd;
                List<FontStyleEntry> styles = FontAudit.Collect(out dn, out dd);
                List<FontStyleEntry> missing = FontAuditCore.MissingOnly(styles);
                bool showAll = false;
                if (missing.Count == 0)
                {
                    DialogResult r = MessageBox.Show(
                        "无字体文件缺失！是否继续查看所有的字体样式？", "字体检查",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (r != DialogResult.Yes)
                    {
                        AcadUtil.Say("字体检查：无字体文件缺失（共 " + styles.Count + " 个文字样式）。");
                        return;
                    }
                    showAll = true;
                }
                else
                {
                    Logger.Info("字体检查：缺失 " + missing.Count + " 个样式：" + string.Join("；", FontAuditCore.MissingLines(missing).ToArray()));
                }
                using (FontCheckForm f = new FontCheckForm(styles, showAll)) Commands.ShowForm(f);
            }
            catch (Exception ex)
            {
                Logger.Warn("字体检查窗口失败：" + ex.Message);
                MessageBox.Show("字体检查失败：" + ex.Message, "字体检查", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>导出当前图纸字体文件：选文件夹（默认图纸目录下「字体文件」）→ 同名冲突提示覆盖/跳过 → 复制 + 清单 txt。</summary>
        public static void RunExport(IWin32Window owner)
        {
            try
            {
                if (AcCore.DocumentManager.MdiActiveDocument == null) { Ui.Warn("请先打开一张图纸。"); return; }
                string dn, dd;
                List<FontStyleEntry> styles = FontAudit.Collect(out dn, out dd);
                List<FontExportFile> files = FontAuditCore.BuildExportFiles(styles);
                if (files.Count == 0)
                {
                    MessageBox.Show(owner,
                        "这张图纸没有找到可导出的字体文件（所有样式都缺失或未设置字体）。\r\n"
                        + "仍会生成清单 txt，列出缺失项，方便向出图方索取。",
                        "导出字体文件", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                string def = FontAudit.DefaultExportFolder(dd);
                bool createdDefault = false;
                try
                {
                    if (!Directory.Exists(def)) { Directory.CreateDirectory(def); createdDefault = true; }
                }
                catch { }
                string folder = "";
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = "选择导出字体文件的文件夹（默认：图纸目录下的「字体文件」子文件夹）";
                    d.ShowNewFolderButton = true;
                    try
                    {
                        if (Directory.Exists(def)) d.SelectedPath = def;
                        else if (!string.IsNullOrEmpty(dd) && Directory.Exists(dd)) d.SelectedPath = dd;
                    }
                    catch { }
                    if (d.ShowDialog(owner) != DialogResult.OK)
                    {
                        if (createdDefault)
                        {
                            try
                            {
                                if (Directory.Exists(def) && Directory.GetFileSystemEntries(def).Length == 0)
                                    Directory.Delete(def);
                            }
                            catch { }
                        }
                        return;
                    }
                    folder = d.SelectedPath;
                }
                if (string.IsNullOrWhiteSpace(folder)) return;
                bool overwrite = true;
                List<string> conflicts = FontAuditCore.FindConflicts(files, folder);
                if (conflicts.Count > 0)
                {
                    StringBuilder cs = new StringBuilder();
                    for (int i = 0; i < conflicts.Count && i < 8; i++) cs.AppendLine("  · " + conflicts[i]);
                    if (conflicts.Count > 8) cs.AppendLine("  … 共 " + conflicts.Count + " 个");
                    DialogResult r = MessageBox.Show(owner,
                        "目标文件夹里已有 " + conflicts.Count + " 个同名字体文件：\r\n" + cs.ToString()
                        + "\r\n是(Y) = 覆盖这些同名文件\r\n否(N) = 跳过已存在的（不覆盖）\r\n取消 = 不导出",
                        "导出字体文件", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (r == DialogResult.Cancel) return;
                    overwrite = (r == DialogResult.Yes);
                }
                string manifest;
                int copied, skipped;
                List<string> errors;
                FontAuditCore.ExportFonts(styles, folder, overwrite, dn, out manifest, out copied, out skipped, out errors);
                List<FontStyleEntry> missing = FontAuditCore.MissingOnly(styles);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("字体导出完成：" + copied + " 个文件 → " + folder);
                if (!string.IsNullOrEmpty(manifest)) sb.AppendLine("清单：" + manifest);
                if (skipped > 0) sb.AppendLine("已有同名文件按选择跳过 " + skipped + " 个（未覆盖）。");
                if (missing.Count > 0) sb.AppendLine("缺失未导出：" + missing.Count + " 个样式（清单第二节已单列，需向出图方索取或替换）。");
                if (errors != null && errors.Count > 0)
                {
                    sb.AppendLine("以下文件处理失败（其余已继续，不中断）：");
                    for (int i = 0; i < errors.Count && i < 8; i++) sb.AppendLine("  · " + errors[i]);
                    if (errors.Count > 8) sb.AppendLine("  … 还有 " + (errors.Count - 8) + " 条，详见清单 txt。");
                }
                sb.AppendLine();
                sb.AppendLine("把导出的字体文件夹随 DWG 一起发给对方 / 存档，对方把字体放进 AutoCAD 的 Fonts 目录或支持路径即可避免缺失。");
                MessageBox.Show(owner, sb.ToString(), "导出字体文件",
                    MessageBoxButtons.OK,
                    (errors != null && errors.Count > 0) ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                Logger.Info("字体导出：folder=" + folder + " copied=" + copied + " skipped=" + skipped
                    + " missing=" + missing.Count + " errors=" + (errors == null ? 0 : errors.Count));
            }
            catch (Exception ex)
            {
                Logger.Warn("导出字体失败：" + ex.Message);
                MessageBox.Show(owner, "导出字体失败：" + ex.Message, "导出字体文件", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
