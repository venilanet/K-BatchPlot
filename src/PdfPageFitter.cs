using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MPlot
{
    /// <summary>
    /// 把「跳级纸张」生成的 PDF 页面框居中裁到图框标称幅面，消除白边。
    ///
    /// 背景：DWG To PDF.pc3 的介质表里没有 A2+1/4（699×420）这类加长幅面，
    /// MatchDetailed 只能挑能装下的 B2（707×500），PDF 页面因此比图框高 80mm，
    /// 上下各多出约 40mm 白边。CAD 打印时无法指定不存在的介质，只能在 PDF 层面收页面框。
    ///
    /// 做法：在 PDF 末尾追加一段「增量更新」，重新声明 Page 对象，只替换 /MediaBox
    /// 和 /CropBox 的数值。原文件字节一个都不改，图形内容、比例、字体全部原样保留；
    /// 符合 PDF 规范，阅读器从最后一个 startxref 读到新对象，其余对象沿 /Prev 继承。
    ///
    /// 不动图形、不动比例、不动原字节 —— 这是本修复能安全交付的前提。
    /// </summary>
    public static class PdfPageFitter
    {
        private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);
        private static readonly Regex RxStartXref = new Regex(@"startxref\s+(\d+)", RegexOptions.Compiled);
        private static readonly Regex RxMedia = new Regex(@"/MediaBox\s*\[([^\]]*)\]", RegexOptions.Compiled);
        private static readonly Regex RxCrop = new Regex(@"/CropBox\s*\[([^\]]*)\]", RegexOptions.Compiled);
        private static readonly Regex RxPage = new Regex(@"/Type\s*/Page(?![sA-Za-z])", RegexOptions.Compiled);
        private static readonly Regex RxTrailerValue = new Regex(@"/(Size|Root|Info|ID|Prev)\s+([^/<>\[\]]+?)(?=\s*/|\s*>>|$)", RegexOptions.Compiled);

        /// <summary>把 PDF 页面框居中裁到标称幅面。返回 true 表示确实改了文件。</summary>
        public static bool FitToNominal(string pdfPath, double nominalWMm, double nominalHMm, out string msg)
        {
            msg = "";
            try
            {
                if (string.IsNullOrEmpty(pdfPath) || !File.Exists(pdfPath))
                { msg = "PDF 不存在，跳过裁剪"; return false; }
                if (nominalWMm <= 0 || nominalHMm <= 0)
                { msg = "没有标称幅面，跳过裁剪"; return false; }

                byte[] original = File.ReadAllBytes(pdfPath);
                string text = Latin1.GetString(original);
                if (!text.StartsWith("%PDF-", StringComparison.Ordinal))
                { msg = "不是标准 PDF（可能被加密软件改写），跳过裁剪"; return false; }
                if (Regex.IsMatch(text, @"/Encrypt\b"))
                { msg = "PDF 已加密，跳过裁剪"; return false; }

                Match sxMatch = LastStartXref(text);
                if (!sxMatch.Success)
                { msg = "找不到 startxref，跳过裁剪"; return false; }
                int lastXref = ParseInt(sxMatch.Groups[1].Value, -1);
                if (lastXref <= 0 || lastXref >= text.Length || !StartsWithAt(text, lastXref, "xref"))
                { msg = "使用 xref 流或结构异常，跳过裁剪"; return false; }

                // 沿 /Prev 链收集对象偏移：Page 对象常在最初版本里，不能被后面的增量更新挡住。
                Dictionary<int, int> offsets = new Dictionary<int, int>();
                Dictionary<string, string> trailer = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!ReadXrefChain(text, lastXref, offsets, trailer, 0))
                { msg = "xref 表解析失败，跳过裁剪"; return false; }

                string pageChunk = null;
                int pageNum = -1;
                foreach (KeyValuePair<int, int> kv in offsets)
                {
                    if (kv.Key <= 0 || kv.Value < 0 || kv.Value >= text.Length) continue;
                    int end = text.IndexOf("endobj", kv.Value, StringComparison.Ordinal);
                    if (end < 0 || end - kv.Value > 200000) continue;
                    string chunk = text.Substring(kv.Value, end - kv.Value);
                    if (!RxPage.IsMatch(chunk)) continue;
                    if (RxMedia.IsMatch(chunk)) { pageChunk = chunk; pageNum = kv.Key; break; }
                }
                if (pageChunk == null || pageNum < 0)
                { msg = "找不到带 MediaBox 的页面对象，跳过裁剪"; return false; }

                Match box = RxMedia.Match(pageChunk);
                double[] cur = ParseBox(box.Groups[1].Value);
                if (cur == null)
                { msg = "MediaBox 数值不可解析，跳过裁剪"; return false; }

                double curW = cur[2] - cur[0], curH = cur[3] - cur[1];
                double ptPerMm = 72.0 / 25.4;
                double wantW = nominalWMm * ptPerMm, wantH = nominalHMm * ptPerMm;
                if (curW <= 0 || curH <= 0)
                { msg = "页面框退化，跳过裁剪"; return false; }

                // ★ v4.0.8：目标纸按横向传入，但实际页面可能是纵向（纵向介质旋转 90° 使用）。
                //   按长宽比自动选目标方向：页面纵向时裁成「高×宽」，不因尺寸方向不符跳过裁剪。
                double aspectCur = curW / curH;
                bool swapTarget = Math.Abs(aspectCur - wantH / wantW) < Math.Abs(aspectCur - wantW / wantH) - 1e-6;
                double fitW = swapTarget ? wantH : wantW;
                double fitH = swapTarget ? wantW : wantH;
                // ★ v4.0.12：自定义介质是「标称+2mm」（A2+1/4 743×420 → 介质 745×422）。
                //   页面=标称+2 时属于正常成品，不裁；超过 2.2mm 才视为跳级大纸、裁回目标。
                if (Math.Abs(curW - fitW) <= 2.2 && Math.Abs(curH - fitH) <= 2.2)
                { msg = "页面已是目标幅面（含介质 +2mm），无需裁剪"; return false; }
                if (fitW > curW + 0.5 || fitH > curH + 0.5)
                {
                    msg = string.Format("目标 {0:0.##}×{1:0.##}mm 大于实际页面 {2:0.##}×{3:0.##}mm，不能靠裁剪补救",
                                        fitW / ptPerMm, fitH / ptPerMm, curW / ptPerMm, curH / ptPerMm);
                    Logger.Warn("PDF 页面裁剪跳过：" + msg);
                    return false;
                }

                double dx = (curW - fitW) / 2.0, dy = (curH - fitH) / 2.0;
                double[] fit = new double[] { cur[0] + dx, cur[1] + dy, cur[2] - dx, cur[3] - dy };

                int q = pageChunk.IndexOf("<<");
                int r = pageChunk.LastIndexOf(">>");
                if (q < 0 || r <= q)
                { msg = "页面对象字典结构异常，跳过裁剪"; return false; }
                string dict = pageChunk.Substring(q, r - q + 2);
                // 注意：MediaBox 的 Match 来自 pageChunk，而 dict 从 "<<" 开始，
                // 两者 Index 不同——ReplaceBox 必须在 dict 上重新匹配，不能复用旧 Match。
                dict = ReplaceBox(dict, RxMedia, fit);
                Match crop = RxCrop.Match(dict);
                if (crop.Success)
                {
                    double[] cb = ParseBox(crop.Groups[1].Value);
                    if (cb != null)
                    {
                        double cw = cb[2] - cb[0], ch = cb[3] - cb[1];
                        if (cw > 0 && ch > 0 && fitW <= cw + 0.5 && fitH <= ch + 0.5)
                        {
                            double cx = (cw - fitW) / 2.0, cy = (ch - fitH) / 2.0;
                            dict = ReplaceBox(dict, RxCrop,
                                new double[] { cb[0] + cx, cb[1] + cy, cb[2] - cx, cb[3] - cy });
                        }
                        else
                        {
                            // CropBox 比标称还小：直接去掉，让 MediaBox 生效，避免继续裁掉内容。
                            dict = RxCrop.Replace(dict, "");
                        }
                    }
                }

                string append = "\n" + pageNum.ToString(CultureInfo.InvariantCulture)
                                + " 0 obj\n" + dict + "\nendobj\n";
                int objOffset = original.Length + 1;   // append 以 \n 开头，偏移指向 "N 0 obj"
                int xrefPos = original.Length + append.Length;
                int size = ParseInt(trailer.ContainsKey("Size") ? trailer["Size"] : "", pageNum + 1);
                if (size <= pageNum) size = pageNum + 1;

                append += "xref\n0 1\n0000000000 65535 f \n"
                          + pageNum.ToString(CultureInfo.InvariantCulture) + " 1\n"
                          + objOffset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n";
                StringBuilder tb = new StringBuilder();
                tb.Append("trailer\n<< /Size ").Append(size.ToString(CultureInfo.InvariantCulture));
                tb.Append(" /Root ").Append(ValueOr(trailer, "Root", "1 0 R"));
                if (trailer.ContainsKey("Info")) tb.Append(" /Info ").Append(trailer["Info"]);
                if (trailer.ContainsKey("ID")) tb.Append(" /ID ").Append(trailer["ID"]);
                tb.Append(" /Prev ").Append(lastXref.ToString(CultureInfo.InvariantCulture));
                tb.Append(" >>\nstartxref\n").Append(xrefPos.ToString(CultureInfo.InvariantCulture))
                  .Append("\n%%EOF\n");
                append += tb.ToString();

                byte[] bytes = Latin1.GetBytes(text + append);
                string tmp = pdfPath + ".fit.tmp";
                File.WriteAllBytes(tmp, bytes);

                // 写回前自检：最后一个 startxref 必须指向新对象，且里面是我们算出的 MediaBox。
                string check = Latin1.GetString(bytes);
                Match sx2 = LastStartXref(check);
                if (!sx2.Success || !Verify(check, ParseInt(sx2.Groups[1].Value, -1), pageNum, fit))
                {
                    try { File.Delete(tmp); } catch { }
                    msg = "裁剪后自检未通过，原 PDF 保持不变";
                    Logger.Warn("PDF 页面裁剪：" + msg);
                    return false;
                }

                File.Copy(tmp, pdfPath, true);
                try { File.Delete(tmp); } catch { }

                msg = string.Format("已从 {0:0.#}×{1:0.#}mm 裁到目标 {2:0.##}×{3:0.##}mm（居中，消除约 {4:0.#}mm 白边）",
                                    curW / ptPerMm, curH / ptPerMm, fitW / ptPerMm, fitH / ptPerMm,
                                    Math.Max(curW - fitW, curH - fitH) / ptPerMm);
                Logger.Info("PDF 页面裁剪：" + msg + " → " + Path.GetFileName(pdfPath));
                return true;
            }
            catch (Exception ex)
            {
                msg = "裁剪异常：" + ex.Message;
                Logger.Warn("PDF 页面裁剪失败：" + ex.Message);
                return false;
            }
        }

        private static string ValueOr(Dictionary<string, string> d, string key, string fallback)
        {
            string v;
            return d.TryGetValue(key, out v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;
        }

        private static bool Verify(string text, int xrefPos, int pageNum, double[] fit)
        {
            if (xrefPos <= 0 || xrefPos >= text.Length || !StartsWithAt(text, xrefPos, "xref")) return false;
            string tail = text.Substring(xrefPos);
            Match m = Regex.Match(tail, pageNum.ToString(CultureInfo.InvariantCulture)
                + @"\s+1\s*\r?\n\s*(\d{10})\s+\d{5}\s+n", RegexOptions.Compiled);
            if (!m.Success) return false;
            int off = ParseInt(m.Groups[1].Value, -1);
            if (off < 0 || off >= text.Length) return false;
            int end = text.IndexOf("endobj", off, StringComparison.Ordinal);
            if (end < 0) return false;
            string obj = text.Substring(off, end - off);
            double[] got = ParseBox(RxMedia.Match(obj).Groups[1].Value);
            if (got == null) return false;
            for (int i = 0; i < 4; i++)
                if (Math.Abs(got[i] - fit[i]) > 0.05) return false;
            return true;
        }

        private static string ReplaceBox(string dict, Regex rx, double[] val)
        {
            Match m = rx.Match(dict);
            if (!m.Success) return dict;
            string nums = string.Join(" ", Array.ConvertAll(val,
                x => x.ToString("0.##", CultureInfo.InvariantCulture)));
            string repl = rx == RxMedia
                ? "/MediaBox [" + nums + "]"
                : "/CropBox [" + nums + "]";
            return dict.Substring(0, m.Index) + repl + dict.Substring(m.Index + m.Length);
        }

        private static int ParseInt(string s, int fallback)
        {
            int v;
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        private static Match LastStartXref(string text)
        {
            Match last = Match.Empty;
            foreach (Match m in RxStartXref.Matches(text)) last = m;
            return last;
        }

        private static bool StartsWithAt(string text, int pos, string token)
        {
            return pos >= 0 && pos + token.Length <= text.Length
                   && string.CompareOrdinal(text, pos, token, 0, token.Length) == 0;
        }

        private static double[] ParseBox(string inside)
        {
            if (string.IsNullOrEmpty(inside)) return null;
            string[] parts = inside.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) return null;
            double[] v = new double[4];
            for (int i = 0; i < 4; i++)
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]))
                    return null;
            return v;
        }

        /// <summary>读 xref 及 /Prev 链；旧偏移不覆盖新偏移（新版本优先）。</summary>
        private static bool ReadXrefChain(string text, int pos, Dictionary<int, int> offsets,
                                          Dictionary<string, string> trailer, int depth)
        {
            if (depth > 16 || pos <= 0 || pos >= text.Length) return false;
            if (!StartsWithAt(text, pos, "xref")) return false;
            int p = pos + 4;
            int guard = 0;
            string trailerText = "";
            while (guard++ < 4096)
            {
                int nl = text.IndexOf('\n', p);
                if (nl < 0) break;
                string line = text.Substring(p, nl - p).TrimEnd('\r');
                p = nl + 1;
                if (line.TrimStart().StartsWith("trailer", StringComparison.Ordinal))
                {
                    int sx = text.IndexOf("startxref", p, StringComparison.Ordinal);
                    int stop = sx < 0 ? Math.Min(text.Length, p + 4096) : sx;
                    trailerText = text.Substring(p, stop - p);
                    break;
                }
                string[] head = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (head.Length != 2) continue;
                int start = ParseInt(head[0], -1), count = ParseInt(head[1], -1);
                if (start < 0 || count < 0 || count > 1000000) continue;
                for (int i = 0; i < count; i++)
                {
                    nl = text.IndexOf('\n', p);
                    if (nl < 0) return false;
                    string e = text.Substring(p, nl - p).TrimEnd('\r');
                    p = nl + 1;
                    string[] f = e.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length < 3 || f[2] != "n") continue;
                    int num = start + i, off = ParseInt(f[0], -1);
                    if (num >= 0 && off >= 0 && !offsets.ContainsKey(num)) offsets[num] = off;
                }
            }
            if (trailerText.Length == 0) return false;
            foreach (Match m in RxTrailerValue.Matches(trailerText))
            {
                string key = m.Groups[1].Value, val = m.Groups[2].Value.Trim();
                if (!trailer.ContainsKey(key)) trailer[key] = val;
            }
            string prev;
            if (trailer.TryGetValue("Prev", out prev))
            {
                int pv = ParseInt(prev, -1);
                if (pv > 0 && pv != pos) return ReadXrefChain(text, pv, offsets, trailer, depth + 1);
            }
            return true;
        }
    }
}
