using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MPlot
{
    /// <summary>一条 PDF 介质定义（PMP 里的一条纸）。WidthMm/HeightMm 是【介质尺寸】= 标称 + 2mm。</summary>
    public sealed class PdfMediaEntry
    {
        /// <summary>档位键：A4 / A4T / A2+1/4 / A2+1/4T / C_880x640（自定义）。</summary>
        public string Key { get; set; }
        /// <summary>PMP localized_name：KB_ 前缀，如 KB_A2+1/4、KB_C_880x640。</summary>
        public string LocalizedName { get; set; }
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }
        public bool Custom { get; set; }

        public double NominalWidthMm { get { return WidthMm - PdfMediaTable.MediaBleedMm; } }
        public double NominalHeightMm { get { return HeightMm - PdfMediaTable.MediaBleedMm; } }
    }

    /// <summary>
    /// v4.0.12：K-BatchPlot 自带 PDF 介质表（K_PDF.pmp + K_PDF.pc3）。
    ///
    /// 借鉴 MSteel M_PDF.pmp 的实测口径（不复制其文件、不手抄 42 条尺寸）：
    ///   · 介质尺寸 = 标称幅面 + 2mm（宽高各 +2），可打印区四边内缩 1mm（1.0 ~ 宽-1 / 高-1）；
    ///   · 加长档按「基档长边 × (1 + 分数) 四舍五入到整 mm」算，短边保持基档短边
    ///     （A2+1/4 = 594×1.25 → 743×420 标称 → 745×422 介质，与对方 745×422 完全一致）；
    ///   · 标准档 A4~A0 横竖各一条，A0 加长 1/8 步进八档，A1/A2/A3 加长四档（1/4 步进），横竖各一；
    ///   · 自定义宽高：按「宽+2、高+2」追加一条同尺寸介质（如自定义 880×640 → 882×642），同尺寸复用不重复加。
    ///
    /// 纯逻辑（不依赖 AutoCAD），可进 selftest；真正部署到 Plotters 目录时由 AcadUtil 调 Deploy。
    /// </summary>
    public static class PdfMediaTable
    {
        public const string Pc3FileName = "K_PDF.pc3";
        public const string PmpFileName = "K_PDF.pmp";
        public const string PmpSubDir = "PMP Files";
        public const string Prefix = "KB_";
        public const string Marker = "KB_MEDIA_TABLE_V1";
        /// <summary>介质 = 标称 + 2mm（与 MSteel M_PDF.pmp 一致）。</summary>
        public const double MediaBleedMm = 2.0;
        /// <summary>可打印区四边内缩 1mm。</summary>
        public const double InsetMm = 1.0;

        // 基档标称尺寸（横向：宽 ≥ 高）
        private static readonly string[] BaseNames = { "A4", "A3", "A2", "A1", "A0" };
        private static readonly double[] BaseW = { 297, 420, 594, 841, 1189 };
        private static readonly double[] BaseH = { 210, 297, 420, 594, 841 };

        // 加长档分数（字符串即档名的一部分；尺寸一律按公式算，不写死）
        private static readonly string[] A4Ext = new string[0];
        private static readonly string[] A3Ext = { "1/4", "1/2", "3/4", "1" };
        private static readonly string[] A2Ext = { "1/4", "1/2", "3/4", "1" };
        private static readonly string[] A1Ext = { "1/4", "1/2", "3/4", "1" };
        private static readonly string[] A0Ext = { "1/8", "1/4", "3/8", "1/2", "5/8", "3/4", "7/8", "1" };

        /// <summary>按公式生成整套默认介质（标准档 + 加长档，每条横竖各一）。</summary>
        public static List<PdfMediaEntry> BuildDefaults()
        {
            List<PdfMediaEntry> list = new List<PdfMediaEntry>();
            for (int i = 0; i < BaseNames.Length; i++)
            {
                string bn = BaseNames[i];
                double bw = BaseW[i], bh = BaseH[i];
                // 标准档：标称 + 2mm
                AddMedia(list, bn, bw, bh, false);
                AddMedia(list, bn + "T", bh, bw, false);
                // 加长档：基档长边 × (1 + 分数) 四舍五入到整 mm，短边不变
                string[] fracs = ExtFor(bn);
                for (int f = 0; f < fracs.Length; f++)
                {
                    double k = ParseFraction(fracs[f]);
                    if (k <= 0) continue;
                    double nl = Math.Round(bw * (1.0 + k), 0, MidpointRounding.AwayFromZero);
                    if (nl <= bw) continue;
                    string key = bn + "+" + fracs[f];
                    AddMedia(list, key, nl, bh, false);
                    AddMedia(list, key + "T", bh, nl, false);
                }
            }
            return list;
        }

        private static string[] ExtFor(string baseName)
        {
            switch (baseName)
            {
                case "A4": return A4Ext;
                case "A3": return A3Ext;
                case "A2": return A2Ext;
                case "A1": return A1Ext;
                default: return A0Ext;
            }
        }

        private static double ParseFraction(string frac)
        {
            if (string.IsNullOrEmpty(frac)) return 0;
            string[] p = frac.Split('/');
            if (p.Length == 1)
            {
                int whole;
                return int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out whole) && whole > 0
                    ? whole : 0;
            }
            if (p.Length != 2) return 0;
            int num, den;
            if (!int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out num)) return 0;
            if (!int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out den)) return 0;
            if (num <= 0 || den <= 0) return 0;
            return (double)num / den;
        }

        /// <summary>标称尺寸 → 介质尺寸（宽高各 +2mm）并追加。</summary>
        private static void AddMedia(List<PdfMediaEntry> list, string key, double nominalW, double nominalH, bool custom)
        {
            list.Add(new PdfMediaEntry
            {
                Key = key,
                LocalizedName = Prefix + key,
                WidthMm = nominalW + MediaBleedMm,
                HeightMm = nominalH + MediaBleedMm,
                Custom = custom
            });
        }

        /// <summary>在已有介质表里按介质尺寸找同款（容差 0.51mm，已含 +2 口径比较）。</summary>
        public static PdfMediaEntry FindByNominal(List<PdfMediaEntry> entries, double nominalW, double nominalH)
        {
            if (entries == null) return null;
            double tw = nominalW + MediaBleedMm, th = nominalH + MediaBleedMm;
            foreach (PdfMediaEntry e in entries)
            {
                if (Math.Abs(e.WidthMm - tw) <= 0.51 && Math.Abs(e.HeightMm - th) <= 0.51) return e;
            }
            return null;
        }

        /// <summary>
        /// 自定义宽高入表：按「宽+2、高+2」追加介质；同尺寸已存在则复用（added=false）。
        /// 标称宽高取整到 mm（与图框实测口径一致，避免 880.0001 生成两条）。
        /// </summary>
        public static PdfMediaEntry EnsureCustom(List<PdfMediaEntry> entries, double nominalW, double nominalH,
                                                 out bool added)
        {
            added = false;
            if (entries == null) return null;
            double nw = Math.Round(nominalW, 0, MidpointRounding.AwayFromZero);
            double nh = Math.Round(nominalH, 0, MidpointRounding.AwayFromZero);
            if (nw < 10 || nh < 10 || nw > 5000 || nh > 5000) return null;
            PdfMediaEntry hit = FindByNominal(entries, nw, nh);
            if (hit != null) return hit;
            string key = "C_" + F0(nw) + "x" + F0(nh);
            string uniq = key;
            int n = 2;
            while (KeyExists(entries, uniq)) { uniq = key + "_" + n.ToString(CultureInfo.InvariantCulture); n++; }
            PdfMediaEntry e = new PdfMediaEntry
            {
                Key = uniq,
                LocalizedName = Prefix + uniq,
                WidthMm = nw + MediaBleedMm,
                HeightMm = nh + MediaBleedMm,
                Custom = true
            };
            entries.Add(e);
            added = true;
            return e;
        }

        private static bool KeyExists(List<PdfMediaEntry> entries, string key)
        {
            foreach (PdfMediaEntry e in entries)
                if (string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // ------------------------------------------------------------ PMP / PC3 文本生成
        /// <summary>生成 K_PDF.pmp 文本（字段口径照 AutoCAD PC3 文本格式实测结构）。</summary>
        public static string BuildPmpText(List<PdfMediaEntry> entries, string driverPath)
        {
            if (entries == null) entries = new List<PdfMediaEntry>();
            StringBuilder sb = new StringBuilder(64 * 1024);
            sb.Append("PIAFILEVERSION_2.0,PC3VER1\n");
            sb.Append("meta{\n");
            sb.Append("user_defined_model_pathname=\"\\").Append(PmpFileName).Append('\n');
            sb.Append("user_defined_model_basename=\"\n");
            sb.Append("driver_pathname=\"").Append(driverPath ?? "").Append('\n');
            sb.Append("driver_version=\"1\n");
            sb.Append("driver_tag_line=\"PDF ePlot - by Autodesk\n");
            sb.Append("toolkit_version=1\n");
            sb.Append("driver_type=3\n");
            sb.Append("canonical_family_name=\"Autodesk ePlot\n");
            sb.Append("show_custom_first=TRUE\n");
            sb.Append("truetype_as_text=TRUE\n");
            sb.Append("canonical_model_name=\"pdf\n");
            sb.Append("localized_family_name=\"Autodesk ePlot (PDF)\n");
            sb.Append("localized_model_name=\"DWG To PDF\n");
            sb.Append("file_only=TRUE\n");
            sb.Append("model_abilities=\"000550055000\n");
            sb.Append("udm_description=\"").Append(Marker).Append('\n');
            sb.Append("short_net_name=\"\n");
            sb.Append("friendly_net_name=\"\n");
            sb.Append("dm_driver_version=0\n");
            sb.Append("default_system_cfg=FALSE\n");
            sb.Append("platform=\"2,6,2\n");
            sb.Append("locale=\"4B00409\n");
            sb.Append("config_description=\"\n");
            sb.Append("config_autospool=FALSE\n");
            sb.Append("}\n");
            sb.Append("udm{\n");
            sb.Append("calibration{\n_x=1.0\n_y=1.0\n}\n");
            sb.Append("media{\n");
            sb.Append("abilities=\"500005500500505555000005550000000550000500000500000\n");
            sb.Append("caps_state=\"000000000000000000000000000000000000000000000000000\n");
            sb.Append("ui_owner=\"11111111111111111111110\n");
            sb.Append("size_max_x=5080.0\nsize_max_y=5080.0\n");
            sb.Append("size{\n");
            for (int i = 0; i < entries.Count; i++)
            {
                PdfMediaEntry e = entries[i];
                sb.Append(i.ToString(CultureInfo.InvariantCulture)).Append("{\n");
                sb.Append("caps_type=2\n");
                sb.Append("name=\"").Append(CanonicalName(e)).Append('\n');
                sb.Append("localized_name=\"").Append(e.LocalizedName).Append('\n');
                sb.Append("media_description_name=\"").Append(DescriptionName(e)).Append('\n');
                sb.Append("media_group=15\n");
                sb.Append("landscape_mode=TRUE\n");
                sb.Append("}\n");
            }
            sb.Append("}\n");
            sb.Append("description{\n");
            for (int i = 0; i < entries.Count; i++)
            {
                PdfMediaEntry e = entries[i];
                sb.Append(i.ToString(CultureInfo.InvariantCulture)).Append("{\n");
                sb.Append("caps_type=2\n");
                sb.Append("name=\"").Append(DescriptionName(e)).Append('\n');
                sb.Append("media_bounds_urx=").Append(F1(e.WidthMm)).Append('\n');
                sb.Append("media_bounds_ury=").Append(F1(e.HeightMm)).Append('\n');
                sb.Append("printable_bounds_llx=").Append(F1(InsetMm)).Append('\n');
                sb.Append("printable_bounds_lly=").Append(F1(InsetMm)).Append('\n');
                sb.Append("printable_bounds_urx=").Append(F1(e.WidthMm - InsetMm)).Append('\n');
                sb.Append("printable_bounds_ury=").Append(F1(e.HeightMm - InsetMm)).Append('\n');
                sb.Append("printable_area=").Append(F1(PrintableArea(e))).Append('\n');
                sb.Append("dimensional=TRUE\n");
                sb.Append("}\n");
            }
            sb.Append("}\n");
            sb.Append("}\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        /// <summary>生成配套 K_PDF.pc3 文本：驱动锁 DWG To PDF（pdfplot*.hdi），介质走 \K_PDF.pmp。</summary>
        public static string BuildPc3Text(List<PdfMediaEntry> entries, string driverPath)
        {
            if (entries == null || entries.Count == 0) entries = BuildDefaults();
            // PC3 里记一张「当前介质」：选 A2 横向（596×422，默认介质表里必有）
            PdfMediaEntry cur = entries[0];
            foreach (PdfMediaEntry e in entries)
                if (string.Equals(e.Key, "A2", StringComparison.OrdinalIgnoreCase)) { cur = e; break; }

            StringBuilder sb = new StringBuilder(8192);
            sb.Append("PIAFILEVERSION_2.0,PC3VER1\n");
            sb.Append("meta{\n");
            sb.Append("user_defined_model_pathname=\"\\").Append(PmpFileName).Append('\n');
            sb.Append("user_defined_model_basename=\"\n");
            sb.Append("driver_pathname=\"").Append(driverPath ?? "").Append('\n');
            sb.Append("driver_version=\"1\n");
            sb.Append("driver_tag_line=\"PDF ePlot - by Autodesk\n");
            sb.Append("toolkit_version=1\n");
            sb.Append("driver_type=3\n");
            sb.Append("canonical_family_name=\"Autodesk ePlot\n");
            sb.Append("show_custom_first=TRUE\n");
            sb.Append("truetype_as_text=TRUE\n");
            sb.Append("canonical_model_name=\"pdf\n");
            sb.Append("localized_family_name=\"Autodesk ePlot (PDF)\n");
            sb.Append("localized_model_name=\"DWG To PDF\n");
            sb.Append("file_only=TRUE\n");
            sb.Append("model_abilities=\"000550055000\n");
            sb.Append("udm_description=\"").Append(Marker).Append('\n');
            sb.Append("short_net_name=\"\n");
            sb.Append("friendly_net_name=\"\n");
            sb.Append("dm_driver_version=0\n");
            sb.Append("default_system_cfg=FALSE\n");
            sb.Append("platform=\"2,6,2\n");
            sb.Append("locale=\"4B00409\n");
            sb.Append("config_description=\"\n");
            sb.Append("config_autospool=FALSE\n");
            sb.Append("}\n");
            sb.Append("media{\n");
            sb.Append("selection_method=2\n");
            sb.Append("type=\"\n");
            sb.Append("dm_orientation=1\n");
            sb.Append("actual_printable_bounds_llx=").Append(F1(InsetMm)).Append('\n');
            sb.Append("actual_printable_bounds_lly=").Append(F1(InsetMm)).Append('\n');
            sb.Append("actual_printable_bounds_urx=").Append(F1(cur.WidthMm - InsetMm)).Append('\n');
            sb.Append("actual_printable_bounds_ury=").Append(F1(cur.HeightMm - InsetMm)).Append('\n');
            sb.Append("number_of_copies=1\n");
            sb.Append("size{\n");
            sb.Append("name=\"").Append(CanonicalName(cur)).Append('\n');
            sb.Append("group=0\n");
            sb.Append("landscape_mode=TRUE\n");
            sb.Append("longplot_reduction=1.0\n");
            sb.Append("media_description{\n");
            sb.Append("printable_bounds_llx=").Append(F1(InsetMm)).Append('\n');
            sb.Append("printable_bounds_lly=").Append(F1(InsetMm)).Append('\n');
            sb.Append("printable_bounds_urx=").Append(F1(cur.WidthMm - InsetMm)).Append('\n');
            sb.Append("printable_bounds_ury=").Append(F1(cur.HeightMm - InsetMm)).Append('\n');
            sb.Append("printable_area=").Append(PrintableArea(cur).ToString("0.00000", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("dimensional=TRUE\n");
            sb.Append("media_bounds{\n");
            sb.Append("urx=").Append(F1(cur.WidthMm)).Append('\n');
            sb.Append("ury=").Append(F1(cur.HeightMm)).Append('\n');
            sb.Append("}\n}\n}\n}\n");
            sb.Append("io{\n");
            sb.Append("type=2\n");
            sb.Append("pathname=\"\n");
            sb.Append("allsysvalid=FALSE\n");
            sb.Append("plot_to_file=TRUE\n");
            sb.Append("}\n");
            sb.Append("res_color_mem{\n");
            sb.Append("name=\"RGB\n");
            sb.Append("num_colors=16777216\n");
            sb.Append("color_depth=32\n");
            sb.Append("num_undithered_colors=16777216\n");
            sb.Append("color_system=1\n");
            sb.Append("dm_color=1\n");
            sb.Append("lines_overwrite=TRUE\n");
            sb.Append("resolution{\n");
            sb.Append("name=\"Default\n");
            sb.Append("phys_resolution_x=600.0\n");
            sb.Append("phys_resolution_y=600.0\n");
            sb.Append("addr_resolution_x=1.0\n");
            sb.Append("addr_resolution_y=1.0\n");
            sb.Append("effective_resolution_x=600.0\n");
            sb.Append("effective_resolution_y=600.0\n");
            sb.Append("}\n}\n");
            sb.Append("custom{\n");
            AppendCustom(sb, 0, "Custom_Raster_Resolution", "TRUE");
            AppendCustom(sb, 1, "Custom_DWF_Resolution", "TRUE");
            AppendCustom(sb, 2, "Custom_Monochrome_Resolution", "TRUE");
            AppendCustom(sb, 3, "Custom_Gradient_Resolution", "TRUE");
            AppendCustom(sb, 4, "Hardcopy_Resolution", "1100");
            AppendCustom(sb, 5, "Raster_Limit", "200");
            AppendCustom(sb, 6, "Monochrome_Raster_Limit", "200");
            AppendCustom(sb, 7, "Gradient_Limit", "200");
            AppendCustom(sb, 8, "All_As_Geometry", "FALSE");
            AppendCustom(sb, 9, "Capture", "2");
            AppendCustom(sb, 10, "Resolution", "14");
            AppendCustom(sb, 11, "Font_Capture", "TRUE");
            AppendCustom(sb, 12, "Include_Layer", "TRUE");
            AppendCustom(sb, 13, "View_New_File", "FALSE");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static void AppendCustom(StringBuilder sb, int idx, string name, string value)
        {
            sb.Append(idx.ToString(CultureInfo.InvariantCulture)).Append("{\n");
            sb.Append("name=\"").Append(name).Append('\n');
            sb.Append("value=").Append(value).Append('\n');
            sb.Append("}\n");
        }

        /// <summary>PMP 里的 canonical 介质名：P_(宽_x_高_MM)，允许 PaperMatcher 解析出毫米尺寸。</summary>
        public static string CanonicalName(PdfMediaEntry e)
        {
            return "P_(" + F2(e.WidthMm) + "_x_" + F2(e.HeightMm) + "_MM)";
        }

        /// <summary>描述名：P_宽W_x_高H_-_(1.00,_1.00)_x_(宽-1,_高-1)_=面积_MM（面积 = 可打印区面积）。</summary>
        public static string DescriptionName(PdfMediaEntry e)
        {
            return "P_" + F2(e.WidthMm) + "W_x_" + F2(e.HeightMm) + "H_-_("
                 + F2(InsetMm) + ",_" + F2(InsetMm) + ")_x_("
                 + F2(e.WidthMm - InsetMm) + ",_" + F2(e.HeightMm - InsetMm) + ")_="
                 + F2(PrintableArea(e)) + "_MM";
        }

        /// <summary>可打印区面积 = (宽-2) × (高-2)，与 MSteel M_PDF.pmp 实测一致（A4 297×210=62370）。</summary>
        public static double PrintableArea(PdfMediaEntry e)
        {
            double w = e.WidthMm - 2 * InsetMm, h = e.HeightMm - 2 * InsetMm;
            return w > 0 && h > 0 ? w * h : 0;
        }

        private static string F0(double v) { return v.ToString("0", CultureInfo.InvariantCulture); }
        private static string F1(double v) { return v.ToString("0.0", CultureInfo.InvariantCulture); }
        private static string F2(double v) { return v.ToString("0.00", CultureInfo.InvariantCulture); }

        // ------------------------------------------------------------ 读回 / 部署
        /// <summary>从已有 K_PDF.pmp 文本里读回自定义介质（KB_C_ 开头），用于重启/重部署后保留。</summary>
        public static List<PdfMediaEntry> ParseCustomEntries(string pmpText)
        {
            List<PdfMediaEntry> list = new List<PdfMediaEntry>();
            if (string.IsNullOrEmpty(pmpText)) return list;
            string[] lines = pmpText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string l = lines[i];
                const string tag = "localized_name=\"" + Prefix + "C_";
                int at = l.IndexOf(tag, StringComparison.Ordinal);
                if (at < 0) continue;
                string key = l.Substring(at + "localized_name=\"".Length).Trim();
                if (key.Length <= Prefix.Length) continue;
                string body = key.Substring(Prefix.Length + 2);   // 去掉 "C_"
                string[] wh = body.Split(new char[] { 'x', 'X' });
                double w, h;
                if (wh.Length != 2) continue;
                if (!double.TryParse(wh[0], NumberStyles.Float, CultureInfo.InvariantCulture, out w)) continue;
                if (!double.TryParse(wh[1], NumberStyles.Float, CultureInfo.InvariantCulture, out h)) continue;
                if (w < 10 || h < 10 || w > 5000 || h > 5000) continue;
                PdfMediaEntry e = new PdfMediaEntry
                {
                    Key = key.Substring(Prefix.Length),
                    LocalizedName = key,
                    WidthMm = w + MediaBleedMm,
                    HeightMm = h + MediaBleedMm,
                    Custom = true
                };
                // 同尺寸去重
                bool dup = false;
                foreach (PdfMediaEntry x in list)
                    if (Math.Abs(x.WidthMm - e.WidthMm) <= 0.51 && Math.Abs(x.HeightMm - e.HeightMm) <= 0.51) { dup = true; break; }
                if (!dup) list.Add(e);
            }
            return list;
        }

        /// <summary>已有 PMP 是否是我们生成的（含 Marker / KB_ 前缀）。</summary>
        public static bool IsOurPmp(string pmpText)
        {
            if (string.IsNullOrEmpty(pmpText)) return false;
            return pmpText.IndexOf(Marker, StringComparison.Ordinal) >= 0
                || pmpText.IndexOf(Prefix, StringComparison.Ordinal) >= 0;
        }

        /// <summary>已有 PC3 是否是我们生成的。</summary>
        public static bool IsOurPc3(string pc3Text)
        {
            if (string.IsNullOrEmpty(pc3Text)) return false;
            return pc3Text.IndexOf(PmpFileName, StringComparison.OrdinalIgnoreCase) >= 0
                && pc3Text.IndexOf(Marker, StringComparison.Ordinal) >= 0;
        }

        public static List<PdfMediaEntry> LoadEntries(string pmpPath)
        {
            List<PdfMediaEntry> entries = BuildDefaults();
            try
            {
                if (File.Exists(pmpPath))
                {
                    string text = File.ReadAllText(pmpPath, Encoding.GetEncoding(28591));
                    foreach (PdfMediaEntry c in ParseCustomEntries(text))
                    {
                        if (FindByNominal(entries, c.NominalWidthMm, c.NominalHeightMm) == null)
                            entries.Add(c);
                    }
                }
            }
            catch { }
            return entries;
        }

        /// <summary>
        /// 部署到指定 Plotters 目录：生成/更新 K_PDF.pmp + K_PDF.pc3。
        ///   · 不覆盖其他文件；同名文件若是别人写的（非本程序标记）也先备份再写，备份文件名带时间戳；
        ///   · 内容无变化不重写（避免每次导出都刷盘/刷时间戳）；
        ///   · extraNominalPairs：本次需要的自定义标称尺寸（w,h,w,h…），同尺寸复用、新尺寸追加；
        ///   · PMP 同时写到目录根和其下的 PMP Files 子目录（AutoCAD 两种查找位置都覆盖）。
        /// </summary>
        public static bool Deploy(string plotterDir, string driverPath, IList<double> extraNominalPairs,
                                  out string error)
        {
            error = "";
            if (string.IsNullOrEmpty(plotterDir)) { error = "Plotters 目录为空"; return false; }
            if (string.IsNullOrEmpty(driverPath)) { error = "驱动路径为空"; return false; }
            try
            {
                if (!Directory.Exists(plotterDir)) Directory.CreateDirectory(plotterDir);
                string pc3Path = Path.Combine(plotterDir, Pc3FileName);
                string pmpPath = Path.Combine(plotterDir, PmpFileName);

                List<PdfMediaEntry> entries = LoadEntries(pmpPath);
                if (extraNominalPairs != null)
                {
                    for (int i = 0; i + 1 < extraNominalPairs.Count; i += 2)
                    {
                        bool added;
                        EnsureCustom(entries, extraNominalPairs[i], extraNominalPairs[i + 1], out added);
                    }
                }
                string pmpText = BuildPmpText(entries, driverPath);
                string pc3Text = BuildPc3Text(entries, driverPath);

                WriteIfChanged(pc3Path, pc3Text);
                WriteIfChanged(pmpPath, pmpText);

                string sub = Path.Combine(plotterDir, PmpSubDir);
                if (Directory.Exists(sub))
                {
                    try { WriteIfChanged(Path.Combine(sub, PmpFileName), pmpText); }
                    catch { }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static void WriteIfChanged(string path, string text)
        {
            Encoding enc = Encoding.GetEncoding(28591);
            byte[] bytes = enc.GetBytes(text);
            if (File.Exists(path))
            {
                try
                {
                    byte[] old = File.ReadAllBytes(path);
                    if (BytesEqual(old, bytes)) return;
                    string bak = path + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    if (!File.Exists(bak)) File.Copy(path, bak, true);
                }
                catch { }
            }
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Copy(tmp, path, true);
            try { File.Delete(tmp); } catch { }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>清理本程序部署的文件（卸载用）：只删 K_PDF.pc3 / K_PDF.pmp 及其备份。</summary>
        public static int RemoveDeployed(string plotterDir)
        {
            int removed = 0;
            if (string.IsNullOrEmpty(plotterDir)) return 0;
            foreach (string dir in new string[]
            {
                plotterDir,
                Path.Combine(plotterDir, PmpSubDir)
            })
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    foreach (string pat in new string[] { "K_PDF.pc3", "K_PDF.pmp", "K_PDF.pc3.bak-*", "K_PDF.pmp.bak-*" })
                    {
                        foreach (string f in Directory.GetFiles(dir, pat))
                        {
                            try { File.Delete(f); removed++; } catch { }
                        }
                    }
                }
                catch { }
            }
            return removed;
        }
    }
}
