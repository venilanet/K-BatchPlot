using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
#if MPLOT_PDFSHARP
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
#endif

namespace MPlot
{
    /// <summary>
    /// 单页 PDF → 一份图纸合集。
    /// 三通道，任一失败自动切下一个，全部失败时保留全部单页 PDF 并在日志里说明，绝不丢文件：
    ///   1) 内置合并（默认，纯 C# 零依赖，装完就能用，不需要 GS / NuGet / 联网）
    ///   2) Ghostscript（碰到对象流 / 加密 / 增量更新的 PDF 时兜底，压缩和字体处理最稳）
    ///   3) PdfSharp（仅在编译期显式启用 MPLOT_PDFSHARP 时才存在）
    /// </summary>
    public static class PdfMerger
    {
        public static bool Merge(List<string> files, string outputPath, GlobalConfig cfg,
                                 out string error, out string channel)
        {
            error = ""; channel = "";
            List<string> valid = (files ?? new List<string>())
                .Where(f => !string.IsNullOrEmpty(f) && File.Exists(f) && new FileInfo(f).Length > 0)
                .ToList();
            if (valid.Count == 0) { error = "没有可合并的 PDF"; return false; }
            // ★ P0-11：调用方已校验「应合并张数 = 实际存在非空数」；
            //   这里再兜一层：有效数少于传入数就明说丢了哪些，绝不静默少页还报成功。
            int expected = files == null ? 0 : files.Count;
            if (valid.Count != expected)
            {
                List<string> lost = (files ?? new List<string>())
                    .Where(f => string.IsNullOrEmpty(f) || !File.Exists(f) || new FileInfo(f).Length == 0)
                    .Select(f => string.IsNullOrEmpty(f) ? "(空路径)" : Path.GetFileName(f)).ToList();
                error = "应合并 " + expected + " 张，实际可用 " + valid.Count + " 张；缺失："
                      + string.Join("、", lost.Take(10).ToArray()) + (lost.Count > 10 ? " …" : "");
                Logger.Warn("PDF 合并已取消（防缺页合集）：" + error);
                return false;
            }

            string dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            // ★ P0-12：先写同目录临时文件，校验通过才原子替换最终名。
            //   旧实现直接往最终名写，失败只删 0 字节半成品——非空残缺合集会留在原名下，
            //   重合并生成 (2)，用户极易误交损坏文件；而且失败时旧的好合集也没了。
            string tmpOut = outputPath + ".merging-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".pdf";
            bool gsFirst = cfg.MergeMode == MergeMode.GhostscriptFirst;
            List<string> errors = new List<string>();
            string[] order = gsFirst ? new[] { "gs", "builtin" } : new[] { "builtin", "gs" };
            foreach (string c in order)
            {
                if (cfg.MergeMode == MergeMode.GhostscriptOnly && c == "builtin") continue;
                string e;
                bool ok = c == "gs"
                    ? MergeWithGhostscript(valid, tmpOut, cfg, out e)
                    : MergeWithBuiltInOrPdfSharp(valid, tmpOut, out e, out channel);
                if (ok)
                {
                    // 校验产物：非空 + 头尾完整 + 页数与应合并数一致
                    string verr;
                    if (ValidateMerged(tmpOut, valid.Count, out verr))
                    {
                        if (c == "gs") channel = "Ghostscript";
                        else if (string.IsNullOrEmpty(channel)) channel = "内置合并";
                        string rerr;
                        if (AtomicReplace(tmpOut, outputPath, out rerr))
                        {
                            Logger.Info("合并产物已校验并归位：" + outputPath);
                            return true;
                        }
                        e = "归位失败：" + rerr;
                    }
                    else
                    {
                        e = "合并产物校验未通过：" + verr;
                    }
                }
                channel = "";
                errors.Add((c == "gs" ? "Ghostscript" : "内置合并") + "：" + e);
                TryDeletePartial(tmpOut);
            }
            // 失败：临时文件已清，最终名保持原样（旧的完好合集还在）
            try { if (File.Exists(tmpOut)) File.Delete(tmpOut); } catch { }
            error = string.Join(" | ", errors.ToArray());
            Logger.Warn("PDF 合并失败（单页文件与已有合集均已保留）：" + error);
            return false;
        }

        /// <summary>
        /// 校验合并产物（P0-12）：非空 + PDF 头 + 尾部 EOF + 页数与应合并数一致。
        /// 页数取 /Type /Page 出现次数（不含 /Pages）；数不准时只要求头尾完整，不因误判拦下好文件。
        /// </summary>
        private static bool ValidateMerged(string path, int expectedPages, out string error)
        {
            error = "";
            try
            {
                if (!File.Exists(path)) { error = "产物不存在"; return false; }
                FileInfo fi = new FileInfo(path);
                if (fi.Length <= 0) { error = "产物为空文件"; return false; }
                if (fi.Length < 100) { error = "产物过小（" + fi.Length + " 字节），不像有效 PDF"; return false; }

                byte[] head = new byte[8];
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int n = fs.Read(head, 0, head.Length);
                    string hs = System.Text.Encoding.ASCII.GetString(head, 0, Math.Max(0, n));
                    if (!hs.StartsWith("%PDF-", StringComparison.OrdinalIgnoreCase))
                    { error = "文件头不是 %PDF-"; return false; }

                    int tailLen = (int)Math.Min(2048, fs.Length);
                    byte[] tail = new byte[tailLen];
                    fs.Seek(-tailLen, SeekOrigin.End);
                    int tn = fs.Read(tail, 0, tailLen);
                    string ts = System.Text.Encoding.ASCII.GetString(tail, 0, Math.Max(0, tn));
                    if (ts.IndexOf("%%EOF", StringComparison.Ordinal) < 0)
                    { error = "文件尾缺少 %%EOF（PDF 未写完整）"; return false; }
                }

                // 页数核对：数 /Type /Page（排除 /Pages）
                if (expectedPages > 0)
                {
                    int pages = CountPages(path);
                    if (pages > 0 && pages != expectedPages)
                    {
                        error = "页数不符：应 " + expectedPages + " 页，实际 " + pages + " 页";
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex) { error = "校验异常：" + ex.Message; return false; }
        }

        /// <summary>数 PDF 里的 /Type /Page 对象数（排除 /Pages）；数不出来返回 0（不拦）。</summary>
        private static int CountPages(string path)
        {
            try
            {
                string s = File.ReadAllText(path, System.Text.Encoding.ASCII);
                int cnt = 0;
                int i = 0;
                while (true)
                {
                    i = s.IndexOf("/Type", i, StringComparison.Ordinal);
                    if (i < 0) break;
                    int j = i + 5;
                    while (j < s.Length && (s[j] == ' ' || s[j] == '\r' || s[j] == '\n' || s[j] == '\t')) j++;
                    if (j < s.Length && s[j] == '/')
                    {
                        int k = j + 1;
                        while (k < s.Length && char.IsLetter(s[k])) k++;
                        string nm = s.Substring(j + 1, Math.Max(0, k - j - 1));
                        if (string.Equals(nm, "Page", StringComparison.Ordinal)) cnt++;
                    }
                    i += 5;
                }
                return cnt;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 原子归位（P0-12）：成功前绝不删旧文件。
        /// 优先 File.Replace（原子 + 自动留 .bak）；不可用时退回「先备份旧文件再 Move」。
        /// 失败时旧文件保持原样，并给出可恢复路径。
        /// </summary>
        private static bool AtomicReplace(string tmp, string final, out string error)
        {
            error = "";
            try
            {
                if (File.Exists(final))
                {
                    try
                    {
                        File.Replace(tmp, final, final + ".bak", true);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        // ★ 第二轮审核 P1-4：备份必须成功且非空，才允许删旧文件。
                        Logger.Verbose("File.Replace 失败，改用备份 + Move：" + ex.Message);
                        string bak = final + ".bak";
                        File.Copy(final, bak, true);                 // 失败直接抛 → 外层 catch 保住旧合集
                        FileInfo bfi = new FileInfo(bak);
                        if (!bfi.Exists || bfi.Length <= 0)
                            throw new IOException("备份文件为空，放弃替换以保护旧合集");
                        File.Delete(final);
                        File.Move(tmp, final);
                        return true;
                    }
                }
                File.Move(tmp, final);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message + "（新合集仍在：" + tmp + "，旧合集未动；可手动把新文件改名为 "
                      + Path.GetFileName(final) + "）";
                return false;
            }
        }

        /// <summary>先用零依赖内置合并；遇到不支持的 PDF 结构时，若编译启用了 PdfSharp 再试它。</summary>
        private static bool MergeWithBuiltInOrPdfSharp(List<string> files, string outputPath,
                                                       out string error, out string channel)
        {
            channel = "";
            string eBuiltIn;
            if (BuiltInPdfMerge.Merge(files, outputPath, out eBuiltIn))
            { channel = "内置合并"; error = ""; return true; }

#if MPLOT_PDFSHARP
            string eSharp;
            if (MergeWithPdfSharp(files, outputPath, out eSharp))
            { channel = "PdfSharp"; error = ""; return true; }
            error = "内置合并：" + eBuiltIn + "；PdfSharp：" + eSharp;
#else
            error = eBuiltIn + "（可安装 Ghostscript 并在「图框信息库 → 其它 → GS 路径」指定以合并这类 PDF）";
#endif
            return false;
        }

        private static void TryDeletePartial(string p)
        {
            try { if (File.Exists(p) && new FileInfo(p).Length == 0) File.Delete(p); } catch { }
        }

        // ---------------------------------------------------------------- Ghostscript
        public static string FindGhostscript(GlobalConfig cfg)
        {
            if (!string.IsNullOrWhiteSpace(cfg.GhostscriptPath) && File.Exists(cfg.GhostscriptPath))
                return cfg.GhostscriptPath;
            string[] roots = {
                Environment.GetEnvironmentVariable("ProgramFiles"),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
                @"C:\Program Files", @"D:\Program Files", @"D:\gs"
            };
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                string gsRoot = Path.Combine(root, "gs");
                if (!Directory.Exists(gsRoot)) continue;
                foreach (string sub in Directory.GetDirectories(gsRoot).OrderByDescending(x => x))
                {
                    foreach (string exe in new[] { "gswin64c.exe", "gswin32c.exe" })
                    {
                        string p = Path.Combine(sub, "bin", exe);
                        if (File.Exists(p)) return p;
                    }
                }
            }
            return "";
        }

        private static bool MergeWithGhostscript(List<string> files, string outputPath, GlobalConfig cfg, out string error)
        {
            error = "";
            string exe = FindGhostscript(cfg);
            if (string.IsNullOrEmpty(exe))
            { error = "未找到 gswin64c.exe，请在「图框信息库 → 其它 → GS 路径」里指定"; return false; }

            // GS 支持 @responsefile，避免图纸多时命令行超 32K 上限
            string rsp = Path.Combine(Path.GetTempPath(), "mplot_gs_" + Guid.NewGuid().ToString("N") + ".rsp");
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("-q");
                sb.AppendLine("-dNOPAUSE");
                sb.AppendLine("-dBATCH");
                sb.AppendLine("-dSAFER");
                sb.AppendLine("-sDEVICE=pdfwrite");
                sb.AppendLine("-dPDFSETTINGS=/prepress");
                sb.AppendLine("-dCompatibilityLevel=1.5");
                sb.AppendLine("-sOutputFile=" + Quote(outputPath));
                sb.AppendLine("-f");
                foreach (string f in files) sb.AppendLine(Quote(f));
                File.WriteAllText(rsp, sb.ToString(), Encoding.UTF8);

                ProcessStartInfo psi = new ProcessStartInfo(exe, "@" + Quote(rsp));
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                using (Process p = Process.Start(psi))
                {
                    // ★ 2026-12-12 第三轮修死锁：旧代码先 ReadToEnd(stdout) 再 ReadToEnd(stderr)。
                    //   GS 在图纸多/有警告时会把 stderr 写满管道缓冲区（约 4KB）后阻塞，
                    //   而这边还在等 stdout 读到 EOF —— 双方互等，进程永久卡住（界面假死）。
                    //   改成两个管道都用异步事件收集，主线程只负责 WaitForExit。
                    StringBuilder so = new StringBuilder();
                    StringBuilder se = new StringBuilder();
                    p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e != null && e.Data != null) { lock (so) { so.AppendLine(e.Data); } }
                    };
                    p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e != null && e.Data != null) { lock (se) { se.AppendLine(e.Data); } }
                    };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    if (!p.WaitForExit(180000))
                    {
                        try { p.Kill(); } catch { }
                        // 杀进程后也要等一下，避免僵尸进程继续占着输出文件
                        try { p.WaitForExit(5000); } catch { }
                        error = "Ghostscript 超时（180 秒未完成，已中断）";
                        return false;
                    }
                    // WaitForExit(超时) 返回 true 之后还要无参再调一次，才能保证异步输出全部读完
                    try { p.WaitForExit(); } catch { }

                    string soText, seText;
                    lock (so) { soText = so.ToString(); }
                    lock (se) { seText = se.ToString(); }
                    if (p.ExitCode != 0) { error = "GS 退出码 " + p.ExitCode + "：" + Truncate(seText + soText); return false; }
                }
                return File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
            }
            catch (Exception ex) { error = ex.Message; return false; }
            finally { try { if (File.Exists(rsp)) File.Delete(rsp); } catch { } }
        }

        // Windows 路径里的反斜杠原样保留（GS 不做 C 风格转义，多加一杠反而找不到文件）
        private static string Quote(string s) { return "\"" + (s ?? "") + "\""; }
        private static string Truncate(string s) { s = s ?? ""; return s.Length > 400 ? s.Substring(0, 400) : s; }

        // ---------------------------------------------------------------- PdfSharp
        private static bool MergeWithPdfSharp(List<string> files, string outputPath, out string error)
        {
#if MPLOT_PDFSHARP
            error = "";
            PdfDocument outDoc = null;
            try
            {
                outDoc = new PdfDocument();
                foreach (string f in files)
                {
                    using (PdfDocument src = PdfReader.Open(f, PdfDocumentOpenMode.Import))
                    {
                        for (int i = 0; i < src.PageCount; i++) outDoc.AddPage(src.Pages[i]);
                    }
                }
                outDoc.Save(outputPath);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Verbose("PdfSharp 合并失败（CAD PDF 常见对象流不兼容，会自动切 GS）：" + ex);
                return false;
            }
            finally { if (outDoc != null) { try { outDoc.Dispose(); } catch { } } }
#else
            error = "编译时未启用 MPLOT_PDFSHARP，请配置 GS 路径启用 Ghostscript 合并";
            return false;
#endif
        }

        /// <summary>合并成功后按配置清理单页 PDF。只删本次生成的、且必须在 UI 里二次确认过。</summary>
        public static int CleanupSingles(List<string> files, string keepMergedPath)
        {
            return CleanupSingles(files, keepMergedPath, null);
        }

        /// <summary>
        /// 合并成功后按配置清理单页 PDF（带归属校验）：
        /// 只删本次任务文件列表里的文件，且文件必须位于 baseDir（本次输出目录）之下，
        /// 绝不删其他任务或用户已有的文件。baseDir 为空时不做目录校验（兼容旧调用）。
        /// </summary>
        public static int CleanupSingles(List<string> files, string keepMergedPath, string baseDir)
        {
            int n = 0;
            string baseFull = "";
            if (!string.IsNullOrEmpty(baseDir))
            {
                try { baseFull = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar; }
                catch { baseFull = ""; }
            }
            foreach (string f in files)
            {
                if (string.IsNullOrEmpty(f) || !File.Exists(f)) continue;
                if (string.Equals(f, keepMergedPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(baseFull))
                {
                    string full;
                    try { full = Path.GetFullPath(f); }
                    catch { continue; }
                    if (!full.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Warn("单页 PDF 不在本次输出目录内，拒绝清理：" + f);
                        continue;
                    }
                }
                try { File.Delete(f); n++; }
                catch (Exception ex) { Logger.Warn("单页 PDF 清理失败：" + f + " / " + ex.Message); }
            }
            return n;
        }
    }
}
