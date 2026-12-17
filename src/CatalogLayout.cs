using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MPlot
{
    /// <summary>
    /// 目录列可绑定的字段。★ Unknown = 0 只用来识别「配置里字段名损坏/缺失」，
    /// 不能作为真实列：JSON 里写了不认识的字段名时 MiniJson 会落到 Unknown，
    /// Normalize 据此提示并修复，而不是静默把它当成第一列（序号）。
    /// </summary>
    public enum CatalogField
    {
        Unknown = 0,
        Serial = 1,
        DrawNo = 2,
        Title = 3,
        Rev = 4,
        Date = 5,
        Info1 = 6,
        Info2 = 7,
        Paper = 8,
        Note = 9,
        CustomText = 10,
        PdfFile = 11
    }

    /// <summary>目录字段的中文名、默认表头、默认列宽（纸面 mm，未点取时按图框放大倍数换算）。</summary>
    public static class CatalogFields
    {
        /// <summary>下拉框可选字段（顺序即界面顺序）。</summary>
        public static readonly CatalogField[] All =
        {
            CatalogField.Serial, CatalogField.DrawNo, CatalogField.Title, CatalogField.Rev,
            CatalogField.Date, CatalogField.Info1, CatalogField.Info2, CatalogField.Paper,
            CatalogField.Note, CatalogField.CustomText, CatalogField.PdfFile
        };

        public static bool IsKnown(CatalogField f)
        {
            return f >= CatalogField.Serial && f <= CatalogField.PdfFile;
        }

        public static string DisplayName(CatalogField f)
        {
            switch (f)
            {
                case CatalogField.Serial: return "序号";
                case CatalogField.DrawNo: return "图号";
                case CatalogField.Title: return "图名";
                case CatalogField.Rev: return "版次";
                case CatalogField.Date: return "日期";
                case CatalogField.Info1: return "信息1";
                case CatalogField.Info2: return "信息2";
                case CatalogField.Paper: return "图幅（图框大小）";
                case CatalogField.Note: return "备注";
                case CatalogField.CustomText: return "自定义文字";
                case CatalogField.PdfFile: return "PDF 文件名";
                default: return "（未选字段）";
            }
        }

        public static CatalogField FromDisplay(string text)
        {
            string t = (text ?? "").Trim();
            for (int i = 0; i < All.Length; i++)
                if (string.Equals(DisplayName(All[i]), t, StringComparison.Ordinal)) return All[i];
            // 兼容纯字段名（如 CSV/旧配置里只写「图幅」「图框大小」）
            if (t == "图幅" || t == "图框大小") return CatalogField.Paper;
            if (t == "序号") return CatalogField.Serial;
            if (t == "图号") return CatalogField.DrawNo;
            if (t == "图名") return CatalogField.Title;
            if (t == "版次") return CatalogField.Rev;
            if (t == "日期") return CatalogField.Date;
            if (t == "信息1") return CatalogField.Info1;
            if (t == "信息2") return CatalogField.Info2;
            if (t == "备注") return CatalogField.Note;
            if (t == "自定义文字") return CatalogField.CustomText;
            if (t == "PDF 文件名" || t == "PDF文件名") return CatalogField.PdfFile;
            return CatalogField.Unknown;
        }

        /// <summary>默认表头。★「图幅」沿用旧 CSV 表头「图框大小」，默认导出口径与旧版逐列一致。</summary>
        public static string DefaultTitle(CatalogField f)
        {
            switch (f)
            {
                case CatalogField.Serial: return "序号";
                case CatalogField.DrawNo: return "图号";
                case CatalogField.Title: return "图名";
                case CatalogField.Rev: return "版次";
                case CatalogField.Date: return "日期";
                case CatalogField.Info1: return "信息1";
                case CatalogField.Info2: return "信息2";
                case CatalogField.Paper: return "图框大小";
                case CatalogField.Note: return "备注";
                case CatalogField.CustomText: return "自定义文字";
                case CatalogField.PdfFile: return "PDF 文件名";
                default: return "";
            }
        }

        /// <summary>未点取/未手改时的默认列宽（纸面 mm，生成时 × 图框放大倍数）。</summary>
        public static double DefaultWidthMm(CatalogField f)
        {
            switch (f)
            {
                case CatalogField.Serial: return 12;
                case CatalogField.DrawNo: return 45;
                case CatalogField.Title: return 95;
                case CatalogField.Rev: return 18;
                case CatalogField.Date: return 30;
                case CatalogField.Info1: return 30;
                case CatalogField.Info2: return 30;
                case CatalogField.Paper: return 26;
                case CatalogField.Note: return 40;
                case CatalogField.CustomText: return 40;
                case CatalogField.PdfFile: return 120;
                default: return 30;
            }
        }
    }

    /// <summary>一列目录的定义：绑定字段、表头、列宽（图形单位，0=未指定的默认值）、自定义文字。</summary>
    public sealed class CatalogColumn
    {
        public CatalogField Field { get; set; }
        public string Title { get; set; }
        /// <summary>图形单位；0 = 未点取/未手改，生成时按 CatalogFields.DefaultWidthMm × 图框放大倍数推导。</summary>
        public double Width { get; set; }
        public string CustomText { get; set; }

        public CatalogColumn()
        {
            Field = CatalogField.Unknown;   // 缺字段的损坏配置会被 Normalize 认出来
            Title = "";
            Width = 0;
            CustomText = "";
        }

        public static CatalogColumn Make(CatalogField field)
        {
            CatalogColumn c = new CatalogColumn();
            c.Field = field;
            c.Title = CatalogFields.DefaultTitle(field);
            c.Width = 0;
            c.CustomText = "";
            return c;
        }

        public CatalogColumn Clone()
        {
            CatalogColumn c = new CatalogColumn();
            c.Field = Field;
            c.Title = Title;
            c.Width = Width;
            c.CustomText = CustomText;
            return c;
        }
    }

    /// <summary>
    /// 拾取式目录配置（随 GlobalConfig 一起存 config.json）。
    /// 字体参数、列定义（字段/列宽）、行高、边框开关都在这里；损坏时 Normalize 回退默认并给出提示。
    /// </summary>
    public sealed class CatalogSettings
    {
        /// <summary>字型（文字样式名）。空 = 当前/Standard。</summary>
        public string TextStyle { get; set; }
        /// <summary>文字高度（图形单位）。0 = 默认：TableTextHeightMm × 图框放大倍数。</summary>
        public double TextHeight { get; set; }
        /// <summary>文字/边框图层。空 = "0"。</summary>
        public string Layer { get; set; }
        /// <summary>ACI 颜色索引：0=随块，1~255=索引色，256=随层（默认）。</summary>
        public int ColorIndex { get; set; }
        /// <summary>全表统一行高（图形单位）。0 = 默认：有效字高 × 1.8。</summary>
        public double RowHeight { get; set; }
        /// <summary>是否绘制目录内容边框线（默认开）。</summary>
        public bool BorderLines { get; set; }
        public List<CatalogColumn> Columns { get; set; }

        public CatalogSettings()
        {
            TextStyle = "";
            TextHeight = 0;
            Layer = "";
            ColorIndex = 256;
            RowHeight = 0;
            BorderLines = true;
            Columns = null;
        }

        /// <summary>开箱默认：沿用旧目录 6 列（序号/图号/图名/版次/图框大小/PDF 文件名），列宽走默认推导。</summary>
        public static CatalogSettings CreateDefault()
        {
            CatalogSettings s = new CatalogSettings();
            s.Columns = CreateDefaultColumns();
            return s;
        }

        public static List<CatalogColumn> CreateDefaultColumns()
        {
            List<CatalogColumn> cols = new List<CatalogColumn>();
            cols.Add(CatalogColumn.Make(CatalogField.Serial));
            cols.Add(CatalogColumn.Make(CatalogField.DrawNo));
            cols.Add(CatalogColumn.Make(CatalogField.Title));
            cols.Add(CatalogColumn.Make(CatalogField.Rev));
            cols.Add(CatalogColumn.Make(CatalogField.Paper));
            cols.Add(CatalogColumn.Make(CatalogField.PdfFile));
            return cols;
        }

        /// <summary>列标题：用户填了就用用户的，空则按字段默认表头。</summary>
        public static string ColumnHeader(CatalogColumn c)
        {
            if (c == null) return "";
            string t = (c.Title ?? "").Trim();
            return t.Length > 0 ? t : CatalogFields.DefaultTitle(c.Field);
        }

        public CatalogSettings Clone()
        {
            CatalogSettings c = new CatalogSettings();
            c.TextStyle = TextStyle;
            c.TextHeight = TextHeight;
            c.Layer = Layer;
            c.ColorIndex = ColorIndex;
            c.RowHeight = RowHeight;
            c.BorderLines = BorderLines;
            c.Columns = new List<CatalogColumn>();
            if (Columns != null)
                foreach (CatalogColumn col in Columns)
                    if (col != null) c.Columns.Add(col.Clone());
            return c;
        }

        /// <summary>
        /// 校验并修复：不静默丢列（坏列改为自定义文字列占位并保留原列宽/列数），
        /// 列列表缺失/为空才回退默认列。返回 true 表示做过修复，warning 为可读提示（没修复时为空串）。
        /// </summary>
        public bool Normalize(out string warning)
        {
            warning = "";
            bool repaired = false;
            List<string> notes = new List<string>();

            if (TextStyle == null) { TextStyle = ""; repaired = true; }
            if (Layer == null) { Layer = ""; repaired = true; }
            if (double.IsNaN(TextHeight) || double.IsInfinity(TextHeight) || TextHeight < 0 || TextHeight > 1e9)
            { TextHeight = 0; repaired = true; notes.Add("字高无效，已回退默认字高"); }
            if (double.IsNaN(RowHeight) || double.IsInfinity(RowHeight) || RowHeight < 0 || RowHeight > 1e9)
            { RowHeight = 0; repaired = true; notes.Add("行高无效，已回退默认行高"); }
            if (ColorIndex < 0 || ColorIndex > 256)
            { ColorIndex = 256; repaired = true; notes.Add("颜色索引越界，已回退随层(256)"); }

            if (Columns == null || Columns.Count == 0)
            {
                Columns = CreateDefaultColumns();
                repaired = true;
                notes.Add("目录列配置缺失/为空，已回退默认列（6 列）");
            }
            else
            {
                for (int i = 0; i < Columns.Count; i++)
                {
                    CatalogColumn c = Columns[i];
                    if (c == null)
                    {
                        Columns[i] = CatalogColumn.Make(CatalogField.CustomText);
                        repaired = true;
                        notes.Add("第 " + (i + 1) + " 列为空，已用自定义文字列占位（未减少列数）");
                        continue;
                    }
                    if (c.Title == null) { c.Title = ""; repaired = true; }
                    if (c.CustomText == null) { c.CustomText = ""; repaired = true; }
                    if (!CatalogFields.IsKnown(c.Field))
                    {
                        c.Field = CatalogField.CustomText;
                        if (string.IsNullOrWhiteSpace(c.Title)) c.Title = CatalogFields.DefaultTitle(CatalogField.CustomText);
                        repaired = true;
                        notes.Add("第 " + (i + 1) + " 列字段无效，已改为「自定义文字」占位（列宽保留）");
                    }
                    if (double.IsNaN(c.Width) || double.IsInfinity(c.Width) || c.Width < 0 || c.Width > 1e9)
                    {
                        c.Width = 0;
                        repaired = true;
                        notes.Add("第 " + (i + 1) + " 列列宽无效，已回退默认列宽");
                    }
                }
            }

            if (repaired && notes.Count > 0)
                warning = "目录配置已修复：" + string.Join("；", notes.ToArray()) + "。";
            return repaired;
        }
    }

    /// <summary>
    /// 目录的纯逻辑：默认尺度推导、单元格取值、重复/空图号预检。
    /// 不引用 AutoCAD（可参加 selftest 自测）；真正画线/写字在 Catalog.DrawCatalog。
    /// </summary>
    public static class CatalogLayout
    {
        public const double DefaultTextHeightMm = 3.5;

        /// <summary>图框放大倍数（与旧 Catalog.CreateTable 同口径：首张有效图框 模型宽 ÷ 纸张宽，最小 1）。</summary>
        public static double ScaleFactor(List<SheetItem> sheets)
        {
            double mag = 1;
            if (sheets == null) return mag;
            for (int i = 0; i < sheets.Count; i++)
            {
                SheetItem s = sheets[i];
                if (s == null || s.Config == null || s.Config.Paper == null) continue;
                double pw = s.Config.Paper.WidthMm;
                if (pw <= 0) continue;
                if (s.WidthMm > 0) return Math.Max(1, s.WidthMm / pw);
            }
            return mag;
        }

        /// <summary>布局空间（图纸空间）里按纸面 1:1 出目录，默认尺寸不再乘图框放大倍数。</summary>
        public static double EffectiveScale(List<SheetItem> sheets, bool inPaperSpace)
        {
            return inPaperSpace ? 1.0 : ScaleFactor(sheets);
        }

        public static double DefaultTextHeight(GlobalConfig cfg, double mag)
        {
            double mm = cfg != null ? cfg.TableTextHeightMm : 0;
            if (mm <= 0 || double.IsNaN(mm) || double.IsInfinity(mm)) mm = DefaultTextHeightMm;
            if (mm < 1.5) mm = 1.5;
            return mm * Math.Max(0.01, mag);
        }

        public static double EffectiveTextHeight(CatalogSettings st, GlobalConfig cfg, double mag)
        {
            if (st != null && st.TextHeight > 0) return st.TextHeight;
            return DefaultTextHeight(cfg, mag);
        }

        public static double EffectiveRowHeight(CatalogSettings st, GlobalConfig cfg, double mag)
        {
            if (st != null && st.RowHeight > 0) return st.RowHeight;
            return EffectiveTextHeight(st, cfg, mag) * 1.8;
        }

        public static double EffectiveColumnWidth(CatalogColumn col, double mag)
        {
            if (col == null) return 0;
            if (col.Width > 0) return col.Width;
            return CatalogFields.DefaultWidthMm(col.Field) * Math.Max(0.01, mag);
        }

        /// <summary>各列有效列宽（图形单位）：点取/手改的正值直接用，未指定的按纸面默认宽 × 放大倍数。</summary>
        public static double[] ColumnWidths(CatalogSettings st, double mag)
        {
            List<CatalogColumn> cols = st != null && st.Columns != null ? st.Columns : CatalogSettings.CreateDefaultColumns();
            double[] w = new double[cols.Count];
            for (int i = 0; i < cols.Count; i++) w[i] = EffectiveColumnWidth(cols[i], mag);
            return w;
        }

        public static double TotalWidth(CatalogSettings st, double mag)
        {
            double[] w = ColumnWidths(st, mag);
            double sum = 0;
            for (int i = 0; i < w.Length; i++) sum += w[i];
            return sum;
        }

        /// <summary>单元格文字（目录绘制与 CSV 导出共用，保证两处内容一致）。</summary>
        public static string CellValue(SheetItem s, CatalogColumn col, GlobalConfig cfg)
        {
            if (s == null || col == null) return "";
            switch (col.Field)
            {
                case CatalogField.Serial:
                    return s.Index > 0 ? s.Index.ToString(CultureInfo.InvariantCulture) : "";
                case CatalogField.DrawNo:
                    return s.DrawNo ?? "";
                case CatalogField.Title:
                    return s.Title ?? "";
                case CatalogField.Rev:
                    return s.Rev ?? "";
                case CatalogField.Date:
                    return Today(cfg);
                case CatalogField.Info1:
                    return s.BlockName ?? "";
                case CatalogField.Info2:
                    return s.LayoutName ?? "";
                case CatalogField.Paper:
                    return (s.Config != null && s.Config.Paper != null) ? (s.Config.Paper.Preset ?? "") : "";
                case CatalogField.Note:
                    return s.Config != null ? (s.Config.Note ?? "") : "";
                case CatalogField.CustomText:
                    return col.CustomText ?? "";
                case CatalogField.PdfFile:
                    return string.IsNullOrEmpty(s.PdfPath)
                        ? (s.FileStem ?? "") + ".pdf"
                        : Path.GetFileName(s.PdfPath);
                default:
                    return "";
            }
        }

        private static string Today(GlobalConfig cfg)
        {
            string fmt = cfg != null && !string.IsNullOrWhiteSpace(cfg.DateFormat) ? cfg.DateFormat.Trim() : "yyyyMMdd";
            try { return DateTime.Now.ToString(fmt, CultureInfo.InvariantCulture); }
            catch { return DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture); }
        }

        /// <summary>
        /// 生成前预检：重复图号（按图号分组）与空图号。返回可直接弹给人看的提示（没有问题时为空串），
        /// 同时给出重复组数/空图号张数，调用方决定「提示但可继续」。
        /// </summary>
        public static string PrecheckIssues(List<SheetItem> sheets, out int dupGroupCount, out int emptyCount)
        {
            dupGroupCount = 0;
            emptyCount = 0;
            if (sheets == null || sheets.Count == 0) return "";

            Dictionary<string, List<int>> byDn = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            List<string> order = new List<string>();
            List<int> empties = new List<int>();
            for (int i = 0; i < sheets.Count; i++)
            {
                SheetItem s = sheets[i];
                if (s == null) continue;
                int row = i + 1;
                string dn = (s.DrawNo ?? "").Trim();
                if (dn.Length == 0) { empties.Add(row); continue; }
                if (!byDn.ContainsKey(dn)) { byDn[dn] = new List<int>(); order.Add(dn); }
                byDn[dn].Add(row);
            }

            List<string> dups = new List<string>();
            for (int k = 0; k < order.Count; k++)
            {
                string dn = order[k];
                List<int> rows = byDn[dn];
                if (rows.Count <= 1) continue;
                List<string> rs = new List<string>();
                for (int j = 0; j < rows.Count; j++) rs.Add(rows[j].ToString(CultureInfo.InvariantCulture));
                dups.Add(dn + "（第" + string.Join("、", rs.ToArray()) + "行）");
            }
            dupGroupCount = dups.Count;
            emptyCount = empties.Count;

            StringBuilder sb = new StringBuilder();
            if (dups.Count > 0)
            {
                sb.Append("重复图号 ").Append(dups.Count).Append(" 组：");
                for (int i = 0; i < dups.Count && i < 8; i++)
                {
                    if (i > 0) sb.Append("；");
                    sb.Append(dups[i]);
                }
                if (dups.Count > 8) sb.Append(" 等");
                sb.Append("\r\n");
            }
            if (empties.Count > 0)
            {
                sb.Append("空图号 ").Append(empties.Count).Append(" 张：第");
                for (int i = 0; i < empties.Count && i < 12; i++)
                {
                    if (i > 0) sb.Append("、");
                    sb.Append(empties[i].ToString(CultureInfo.InvariantCulture));
                }
                if (empties.Count > 12) sb.Append(" 等");
                sb.Append("行\r\n");
            }
            return sb.ToString();
        }
    }
}
