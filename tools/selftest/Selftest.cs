using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace MPlot
{
    // ================================================================
    // 测试替身：让「纯逻辑源文件」脱离 AutoCAD 单独编译运行。
    // 这些类在生产代码里分别位于 AcadUtil.cs / Logger.cs，
    // 那三个文件带 CAD 引用，无法脱离 CAD 编译。
    // AcadUtil.SafeFileName 的方法体与生产实现逐字一致（static_check.py 会校验）。
    // ================================================================
    // SheetItem 定义在 FrameScanner.cs（带 CAD 引用）。这里只保留纯数据字段，
    // 字段名与生产类一致；static_check.py 会校验替身字段不超出生产定义。
    public sealed class SheetItem
    {
        public int Seq { get; set; }
        public int Index { get; set; }
        public string BlockName { get; set; }
        public FrameEntry Config { get; set; }
        public string LayoutName { get; set; }
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }
        public bool Rotated { get; set; }
        public string DrawNo { get; set; }
        public string Title { get; set; }
        public string Rev { get; set; }
        public string MetaSource { get; set; }
        public string FileStem { get; set; }
        public string PdfPath { get; set; }
        public bool Plotted { get; set; }
        public bool IsGeneralLayout { get; set; }
        public string Error { get; set; }
        /// <summary>★ 第三批：块名不在图框库、靠「像图框」判据自动收进来的行（清单标红）。</summary>
        public bool UnknownFrame { get; set; }
        /// <summary>★ 第二轮：图号/图名被用户手工改过（批量重读时必须跳过）。</summary>
        public bool ManualDrawNo { get; set; }
        public bool ManualTitle { get; set; }
        /// <summary>★ 第三批：通用型布局标签顺序（Layout.TabOrder）。</summary>
        public int LayoutTabOrder { get; set; }
    }

    internal static class AcadUtil
    {
        public static string SafeFileName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.Replace('/', '_').Replace('\\', '_').Replace(':', '_')
                 .Replace('*', '_').Replace('?', '_').Replace('"', '_')
                 .Replace('<', '_').Replace('>', '_').Replace('|', '_');
            s = s.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim().TrimEnd('.');
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            return s;
        }
    }

    internal static class Logger
    {
        public static void Warn(string s) { Console.WriteLine("    [stub-logger] " + s); }
        public static void Info(string s) { }
        // ★ 生产 Logger.cs 有 Verbose（Logger.cs:40）。Models.cs 的 ConfigStore 会调它，
        //   桩里缺这个方法会让测试工程编译失败 —— 而 run.ps1 以前只判断 exe 是否存在，
        //   于是「编译失败却跑旧 exe 报 PASS」。桩必须与生产签名对齐。
        public static void Verbose(string s) { }
    }

    // PaperPresets / PaperSpec 本来就定义在 Models.cs 里（无 CAD 依赖），直接用真实实现。

    internal static class Program
    {
        private static int _pass, _fail;

        // GlobalConfig.SetDefaults() 是 private，测试里用反射调用它，不改生产代码。
        private static void InitDefaults(GlobalConfig c)
        {
            typeof(GlobalConfig).GetMethod("SetDefaults",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .Invoke(c, null);
        }

        private static void Check(string name, bool ok, string detail)
        {
            if (ok) { _pass++; Console.WriteLine("PASS  " + name + (detail == "" ? "" : "  |  " + detail)); }
            else { _fail++; Console.WriteLine("FAIL  " + name + "  |  " + detail); }
        }

        // v3.6.7：排序 / 目录同步 / 校验的纯逻辑辅助（不依赖 AutoCAD）。
        private static string SortKeys(List<MPlot.AutoArrange.FrameSorter.Item> items)
        {
            return string.Join(",", items.Select(x => x.Key).ToArray());
        }

        private static MPlot.AutoArrange.FrameSorter.Item FItem(string key, double x, double y, double w, double h)
        {
            return new MPlot.AutoArrange.FrameSorter.Item { Key = key, X = x, Y = y, Width = w, Height = h };
        }

        private static bool HasIssue(List<MPlot.AutoArrange.DrawingDirectoryCore.AuditIssue> issues, string code)
        {
            foreach (MPlot.AutoArrange.DrawingDirectoryCore.AuditIssue i in issues)
                if (i.Code == code) return true;
            return false;
        }

        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            string dir = args.Length > 0 ? args[0] : Environment.CurrentDirectory;
            Console.WriteLine("SELFTEST_DIR=" + dir);

            // ------------------------------------------------ 1. MiniJson 往返
            Console.WriteLine("--- 1. MiniJson ---");
            try
            {
                GlobalConfig c = new GlobalConfig();
                InitDefaults(c);
                c.ProjectPrefix = "中文项目\"引号\"\\反斜杠\r\n换行\t制表";
                c.MergePdf = true;
                c.PaperCopies = 3;
                c.WindowMarginMm = 2.5;
                c.TokenMap["X"] = "图名";

                string json = MiniJson.Stringify(c);
                GlobalConfig back = MiniJson.ToObject<GlobalConfig>(json);
                Check("GlobalConfig 往返：字符串转义", back.ProjectPrefix == c.ProjectPrefix,
                      "len=" + back.ProjectPrefix.Length);
                Check("GlobalConfig 往返：bool / int / double",
                      back.MergePdf && back.PaperCopies == 3 && Math.Abs(back.WindowMarginMm - 2.5) < 1e-9,
                      "copies=" + back.PaperCopies);
                Check("GlobalConfig 往返：枚举", back.MergeMode == c.MergeMode && back.ScaleMode == c.ScaleMode,
                      back.MergeMode + " / " + back.ScaleMode);
                Check("GlobalConfig 往返：Dictionary", back.TokenMap.ContainsKey("X") && back.TokenMap["X"] == "图名",
                      "keys=" + back.TokenMap.Count);
                Check("字符串里的换行被正确转义为 \\n", json.Contains("\\n") && !json.Contains("\r\n"),
                      "json len=" + json.Length);

                FrameLibrary lib = FrameLibrary.CreateDefault();
                lib.Frames[0].Note = "A1/图框:\\路径?\"含特殊字符*<>";
                string libJson = MiniJson.Stringify(lib);
                FrameLibrary lib2 = MiniJson.ToObject<FrameLibrary>(libJson);
                Check("FrameLibrary 往返：条目数 / 块名 / 纸张",
                      lib2.Frames.Count == lib.Frames.Count &&
                      lib2.Frames[0].BlockName == lib.Frames[0].BlockName &&
                      lib2.Frames[0].Paper.WidthMm == lib.Frames[0].Paper.WidthMm,
                      "frames=" + lib2.Frames.Count);
                Check("FrameLibrary 往返：特殊字符备注", lib2.Frames[0].Note == lib.Frames[0].Note, lib2.Frames[0].Note);

                // Populate：缺字段必须保留原值（配置文件向后兼容）
                GlobalConfig target = new GlobalConfig(); InitDefaults(target);
                string oldDevice = target.PlotDevice;
                MiniJson.Populate("{\"PaperCopies\":9,\"未知字段\":123}", target);
                Check("Populate 缺字段保留默认值", target.PaperCopies == 9 && target.PlotDevice == oldDevice,
                      "copies=" + target.PaperCopies + " device=" + target.PlotDevice);
            }
            catch (Exception ex) { Check("MiniJson 组", false, ex.GetType().Name + ": " + ex.Message); }

            // ------------------------------------------------ 2. 命名模板
            Console.WriteLine("--- 2. Naming ---");
            try
            {
                GlobalConfig cfg = new GlobalConfig(); InitDefaults(cfg);
                SheetItem s = new SheetItem
                {
                    DrawNo = "JZ-01", Title = "一层平面图", Rev = "A",
                    BlockName = "A1图框", LayoutName = "模型",
                    Config = new FrameEntry { Priority = 10, Paper = PaperPresets.Get("A1"), NameTemplate = Naming.DefaultTemplate }
                };
                Check("默认模板=图号_图名_图框大小",
                      Naming.BuildFileName(s, cfg, 1) == "JZ-01_一层平面图_A1", Naming.BuildFileName(s, cfg, 1));
                Check("旧模板 A_C_B 仍兼容（图号_图名_版次）",
                      Naming.BuildFileName(s, cfg, 1, "A_C_B") == "JZ-01_一层平面图_A", Naming.BuildFileName(s, cfg, 1, "A_C_B"));
                Check("兼容用户口径 A_C_T",
                      Naming.BuildFileName(s, cfg, 1, "A_C_T") == "JZ-01_一层平面图_A",
                      Naming.BuildFileName(s, cfg, 1, "A_C_T"));
                Check("花括号语法 {A}-{C}({B})",
                      Naming.BuildFileName(s, cfg, 1, "{A}-{C}({B})") == "JZ-01-一层平面图(A)",
                      Naming.BuildFileName(s, cfg, 1, "{A}-{C}({B})"));
                string npa = Naming.BuildFileName(s, cfg, 7, "N_P_A");
                Check("序号 / 项目前缀符号", npa.StartsWith("07_") && npa.Contains("JZ-01") && !npa.Contains("__"), npa);
                s.Rev = ""; s.Title = "";
                Check("空字段整段丢弃，不产生双下划线",
                      Naming.BuildFileName(s, cfg, 2, "A_C_B") == "JZ-01", Naming.BuildFileName(s, cfg, 2, "A_C_B"));
                s.Title = "A/B:C*?\"<>|\\名";
                string cleaned = Naming.BuildFileName(s, cfg, 3, "C");
                Check("非法文件名字符全部清洗",
                      cleaned.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) < 0, cleaned);
                s.Title = new string('图', 200);
                Check("超长文件名截断到 110 字", Naming.BuildFileName(s, cfg, 4, "C").Length <= 110,
                      Naming.BuildFileName(s, cfg, 4, "C").Length.ToString());
                Check("Preview 产出 .pdf 预览", Naming.Preview("A_C_B", cfg).EndsWith(".pdf"), Naming.Preview("A_C_B", cfg));
                Check("ValidateTemplate 能报未定义符号",
                      Naming.ValidateTemplate("A_Z_B", cfg).Contains("Z"), Naming.ValidateTemplate("A_Z_B", cfg));
            }
            catch (Exception ex) { Check("Naming 组", false, ex.GetType().Name + ": " + ex.Message); }

            // ------------------------------------------------ 3. 内置 PDF 合并
            Console.WriteLine("--- 3. BuiltInPdfMerge ---");
            try
            {
                List<string> pdfs = new List<string>();
                for (int i = 1; i <= 3; i++) pdfs.Add(Path.Combine(dir, "page" + i + ".pdf"));
                foreach (string p in pdfs)
                    if (!File.Exists(p)) throw new FileNotFoundException("测试 PDF 未生成: " + p);
                string outPdf = Path.Combine(dir, "merged.pdf");
                string err;
                bool ok = BuiltInPdfMerge.Merge(pdfs, outPdf, out err);
                Check("合并 3 个单页 PDF 返回 true", ok, "err=" + err);
                if (ok)
                {
                    FileInfo fi = new FileInfo(outPdf);
                    Check("产物非空", fi.Length > 1000, fi.Length + " bytes");
                    string all = File.ReadAllText(outPdf, Encoding.GetEncoding(28591));
                    Check("产物含 /Count 3", all.Contains("/Count 3"), "");
                    Check("产物 xref + trailer + EOF 齐全",
                          all.Contains("xref") && all.Contains("trailer") && all.TrimEnd().EndsWith("%%EOF"), "");
                }
            }
            catch (Exception ex) { Check("BuiltInPdfMerge 组", false, ex.GetType().Name + ": " + ex.Message); }

            // ------------------------------------------------ 4. 导出前检查辅助
            Console.WriteLine("--- 4. Preflight helpers ---");
            try
            {
                Check("保留名 CON / PRN / AUX / NUL",
                      Naming.IsReservedFileName("CON") && Naming.IsReservedFileName("prn")
                      && Naming.IsReservedFileName("AUX") && Naming.IsReservedFileName("nul"), "");
                Check("保留名带扩展名也认（CON.txt）", Naming.IsReservedFileName("CON.txt"), "");
                Check("COM1 / COM9 / LPT1 是保留名，COM10 不是",
                      Naming.IsReservedFileName("COM1") && Naming.IsReservedFileName("COM9")
                      && Naming.IsReservedFileName("LPT1") && !Naming.IsReservedFileName("COM10"), "");
                Check("正常图号不是保留名（D-XT1）", !Naming.IsReservedFileName("D-XT1")
                      && !Naming.IsReservedFileName("") && !Naming.IsReservedFileName(null), "");
                Check("非法字符：斜杠 / 冒号 / 星号 / 控制符",
                      Naming.HasIllegalFileNameChars("A/B") && Naming.HasIllegalFileNameChars("A:B")
                      && Naming.HasIllegalFileNameChars("A*B") && Naming.HasIllegalFileNameChars("A\tB"), "");
                Check("非法字符：以点或空格结尾也算",
                      Naming.HasIllegalFileNameChars("A.") && Naming.HasIllegalFileNameChars("A "), "");
                Check("正常文件名无非法字符", !Naming.HasIllegalFileNameChars("D-XT1_配电系统图一")
                      && !Naming.HasIllegalFileNameChars(""), "");

                List<SheetItem> fix1 = new List<SheetItem>
                {
                    new SheetItem { FileStem = "A/B" },
                    new SheetItem { FileStem = "正常名" },
                    new SheetItem { FileStem = "C:D" }
                };
                int n1 = Naming.SanitizeStems(fix1);
                Check("SanitizeStems：非法字符替换为 _，返回改动张数",
                      n1 == 2 && fix1[0].FileStem == "A_B" && fix1[1].FileStem == "正常名" && fix1[2].FileStem == "C_D",
                      "n=" + n1 + " " + fix1[0].FileStem + " / " + fix1[2].FileStem);

                List<SheetItem> fix2 = new List<SheetItem>
                {
                    new SheetItem { FileStem = "A" },
                    new SheetItem { FileStem = "a" },
                    new SheetItem { FileStem = "B" },
                    new SheetItem { FileStem = "A" },
                    new SheetItem { FileStem = "" }
                };
                int n2 = Naming.FixDuplicateFileNames(fix2);
                // Windows 文件名大小写不敏感：a_01.pdf 与 A_01.pdf 是同一个文件，
                // 生产实现必须跳过已用后缀，第四张只能拿到 A_02。旧断言写 A_01 是错的。
                Check("FixDuplicateFileNames：忽略大小写，跳过已用的 _01 后缀",
                      n2 == 2 && fix2[0].FileStem == "A" && fix2[1].FileStem == "a_01"
                      && fix2[2].FileStem == "B" && fix2[3].FileStem == "A_02" && fix2[4].FileStem == "",
                      "n=" + n2 + " " + string.Join(",", fix2.ConvertAll(x => x.FileStem).ToArray()));
                Check("FullFileName 补 .pdf 后缀",
                      Naming.FullFileName(fix2[0]) == "A.pdf" && Naming.FullFileName(null) == ".pdf", "");
                Check("NormalizeMergedFileName：空名兜底/补后缀/去路径与非法字符/保留大小写",
                      Naming.NormalizeMergedFileName(null) == "图纸合集.pdf"
                      && Naming.NormalizeMergedFileName("  ") == "图纸合集.pdf"
                      && Naming.NormalizeMergedFileName("工程合集") == "工程合集.pdf"
                      && Naming.NormalizeMergedFileName("工程合集.PDF") == "工程合集.PDF"
                      && Naming.NormalizeMergedFileName("D:\\out\\合集") == "D__out_合集.pdf"
                      && Naming.NormalizeMergedFileName("a/b?c*") == "a_b_c_.pdf", "");

                PaperSpec ps;
                Check("TryParseDisplay：A1", PaperPresets.TryParseDisplay("A1", out ps)
                      && ps.WidthMm == 841 && ps.HeightMm == 594, "");
                Check("TryParseDisplay：A1+1/2", PaperPresets.TryParseDisplay("A1+1/2", out ps)
                      && ps.Preset == "A1+1/2", "");
                Check("TryParseDisplay：A1 841×594mm（带尺寸后缀也认）",
                      PaperPresets.TryParseDisplay("A1 841×594mm", out ps) && ps.Preset == "A1", "");
                Check("TryParseDisplay：自定义 880×640mm 还原实测尺寸",
                      PaperPresets.TryParseDisplay("自定义 880×640mm", out ps)
                      && ps.IsCustom && ps.WidthMm == 880 && ps.HeightMm == 640, "");
                Check("TryParseDisplay：裸「自定义」回默认 A1 尺寸",
                      PaperPresets.TryParseDisplay("自定义", out ps) && ps.IsCustom, "");
                Check("TryParseDisplay：未知名 / 坏尺寸返回 false",
                      !PaperPresets.TryParseDisplay("ZZZ", out ps)
                      && !PaperPresets.TryParseDisplay("自定义 abc", out ps)
                      && !PaperPresets.TryParseDisplay("", out ps), "");
            }
            catch (Exception ex) { Check("Preflight helpers 组", false, ex.GetType().Name + ": " + ex.Message); }

            // ------------------------------------------------ 5. ConfigStore 原子落盘（第二批 P0-3）
            Console.WriteLine("--- 5. ConfigStore ---");
            try
            {
                string csDir = Path.Combine(dir, "cfgstore");
                if (Directory.Exists(csDir)) Directory.Delete(csDir, true);
                Directory.CreateDirectory(csDir);
                string cfg = Path.Combine(csDir, "frames.json");

                // ① 首次写入：无旧文件，走 Move 落地
                ConfigStore.AtomicWriteAllText(cfg, "{\"v\":1}");
                Check("原子写：首次写入落地",
                      File.Exists(cfg) && File.ReadAllText(cfg, Encoding.UTF8) == "{\"v\":1}", "");

                // ② 覆盖写入：旧内容必须留成 .bak，新内容替换成功
                ConfigStore.AtomicWriteAllText(cfg, "{\"v\":2}");
                string bak = cfg + ".bak";
                Check("原子写：覆盖后新内容生效",
                      File.ReadAllText(cfg, Encoding.UTF8) == "{\"v\":2}", "");
                Check("原子写：旧内容留成 .bak 可人工救回",
                      File.Exists(bak) && File.ReadAllText(bak, Encoding.UTF8) == "{\"v\":1}", "");

                // ③ 不得残留临时文件
                string[] leftovers = Directory.GetFiles(csDir, "*.tmp-*");
                Check("原子写：成功路径不残留临时文件", leftovers.Length == 0,
                      "tmp=" + leftovers.Length);

                // ④ 写空内容必须抛异常，且绝不能拿空文件替换掉好文件
                bool threw = false;
                try { ConfigStore.AtomicWriteAllText(cfg, ""); }
                catch (IOException) { threw = true; }
                Check("原子写：空内容被拒绝",
                      threw && File.ReadAllText(cfg, Encoding.UTF8) == "{\"v\":2}", "threw=" + threw);
                Check("原子写：空内容失败后仍不残留临时文件",
                      Directory.GetFiles(csDir, "*.tmp-*").Length == 0, "");

                // ⑤ 坏文件隔离：原文件改名保留，内容一个字节都不能丢
                string bad = Path.Combine(csDir, "broken.json");
                File.WriteAllText(bad, "{这不是合法JSON", new UTF8Encoding(false));
                string kept = ConfigStore.QuarantineCorrupt(bad);
                Check("坏文件隔离：返回改名后的路径", !string.IsNullOrEmpty(kept) && kept.Contains(".corrupt-"), kept);
                Check("坏文件隔离：原路径已移走", !File.Exists(bad), "");
                Check("坏文件隔离：内容完整保留",
                      !string.IsNullOrEmpty(kept) && File.Exists(kept)
                      && File.ReadAllText(kept, Encoding.UTF8) == "{这不是合法JSON", "");
                Check("坏文件隔离：文件不存在时返回空串",
                      ConfigStore.QuarantineCorrupt(Path.Combine(csDir, "不存在.json")) == "", "");

                // ⑥ 生产代码必须暴露 LastLoadError 供 UI 弹窗（只做反射存在性检查，
                //    不真调 Load()，避免动到用户真实 %AppData%\MPlot\frames.json）
                bool hasLibErr = typeof(FrameLibrary).GetProperty("LastLoadError") != null;
                bool hasCfgErr = typeof(GlobalConfig).GetProperty("LastLoadError") != null;
                Check("FrameLibrary / GlobalConfig 都暴露 LastLoadError", hasLibErr && hasCfgErr,
                      "lib=" + hasLibErr + " cfg=" + hasCfgErr);

                try { Directory.Delete(csDir, true); } catch { }
            }
            catch (Exception ex) { Check("ConfigStore 组", false, ex.GetType().Name + ": " + ex.Message); }

            // ============================================================ 第 7 组：PDF 头校验（加密软件）
            // 依据：MSteel 帮助文档写明装了加密客户端（IP-Guard/亿赛通/天锐绿盾）的机器上，
            //       刚生成的 PDF 会被换成加密容器，合并时读到的是密文 → 合并失败或产出坏 PDF。
            // 要求：能认出「像 PDF」「被加密」「没写完」「不存在」四种，且原因里有可执行提示。
            Console.WriteLine();
            Console.WriteLine("--- 第 7 组：PDF 头校验（加密软件 / 截断 / 缺失）---");
            try
            {
                string dir7 = Path.Combine(Path.GetTempPath(), "mplot_selftest_pdfhead_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir7);

                // ① 正常 PDF 头
                string good = Path.Combine(dir7, "good.pdf");
                byte[] goodBytes = new byte[200];
                byte[] sig = Encoding.ASCII.GetBytes("%PDF-1.4\n");
                Array.Copy(sig, goodBytes, sig.Length);
                File.WriteAllBytes(good, goodBytes);
                string why1;
                Check("正常 %PDF- 头判为可读", BuiltInPdfMerge.LooksLikePdf(good, out why1), why1);

                // ② 加密容器：长度够但头是随机二进制
                string enc = Path.Combine(dir7, "enc.pdf");
                byte[] encBytes = new byte[512];
                Random rnd = new Random(20261212);
                rnd.NextBytes(encBytes);
                File.WriteAllBytes(enc, encBytes);
                string why2;
                bool ok2 = BuiltInPdfMerge.LooksLikePdf(enc, out why2);
                Check("加密容器判为不可读", !ok2, why2);
                Check("加密原因里给出「加密软件/白名单」可执行提示",
                      !string.IsNullOrEmpty(why2) && (why2.Contains("加密") || why2.Contains("白名单")), why2);

                // ③ 没写完：文件过小
                string cut = Path.Combine(dir7, "cut.pdf");
                File.WriteAllBytes(cut, Encoding.ASCII.GetBytes("%PDF-1.4"));
                string why3;
                bool ok3 = BuiltInPdfMerge.LooksLikePdf(cut, out why3);
                Check("截断文件判为不可读", !ok3, why3);
                Check("截断原因里说明「没写完 / 截断」",
                      !string.IsNullOrEmpty(why3) && (why3.Contains("没写完") || why3.Contains("截断")), why3);

                // ④ 文件不存在
                string why4;
                Check("文件不存在判为不可读且不抛异常",
                      !BuiltInPdfMerge.LooksLikePdf(Path.Combine(dir7, "不存在.pdf"), out why4)
                      && !string.IsNullOrEmpty(why4), why4);

                // ⑤ 拒绝误伤：正文里出现 %PDF- 但不在开头的文件必须仍判不可读
                string fake = Path.Combine(dir7, "fake.pdf");
                byte[] fakeBytes = new byte[300];
                fakeBytes[0] = (byte)'X';
                byte[] inner = Encoding.ASCII.GetBytes("%PDF-1.7\n");
                Array.Copy(inner, 0, fakeBytes, 100, inner.Length);
                File.WriteAllBytes(fake, fakeBytes);
                string why5;
                Check("%PDF- 出现在中间不算合法头", !BuiltInPdfMerge.LooksLikePdf(fake, out why5), why5);

                try { Directory.Delete(dir7, true); } catch { }
            }
            catch (Exception ex) { Check("PDF 头校验组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 第 8 组：自动排序（六种模式 / 坐标容差 / 图框尺寸不同）---");
            try
            {
                var sortItems = new List<MPlot.AutoArrange.FrameSorter.Item>();
                sortItems.Add(FItem("A1", 0, 200, 100, 100));
                sortItems.Add(FItem("A2", 300, 198, 100, 100));   // 与 A1 同行，Y 差 2
                sortItems.Add(FItem("B1", 2, 100, 100, 100));
                sortItems.Add(FItem("B2", 302, 101, 100, 100));
                var sopt = new MPlot.AutoArrange.FrameSorter.Options();
                string row = SortKeys(MPlot.AutoArrange.FrameSorter.Sort(sortItems, sopt));
                Check("默认先按行再按列", row == "A1,A2,B1,B2", row);
                sopt.Mode = MPlot.AutoArrange.FrameSorter.SortMode.RightToLeft;
                string r2l = SortKeys(MPlot.AutoArrange.FrameSorter.Sort(sortItems, sopt));
                Check("从右到左：行内 X 降序", r2l == "A2,A1,B2,B1", r2l);
                sopt.Mode = MPlot.AutoArrange.FrameSorter.SortMode.ColumnFirst;
                string col = SortKeys(MPlot.AutoArrange.FrameSorter.Sort(sortItems, sopt));
                Check("先按列再按行", col == "A1,B1,A2,B2", col);
                sopt.Mode = MPlot.AutoArrange.FrameSorter.SortMode.BottomToTop;
                string b2t = SortKeys(MPlot.AutoArrange.FrameSorter.Sort(sortItems, sopt));
                Check("从下到上：列内 Y 升序", b2t == "B1,A1,B2,A2", b2t);
                var mixed = new List<MPlot.AutoArrange.FrameSorter.Item> {
                    FItem("S", 0, 200.5, 20, 20), FItem("L", 200, 200, 200, 100) };
                sopt.Mode = MPlot.AutoArrange.FrameSorter.SortMode.RowFirst;
                string mx = SortKeys(MPlot.AutoArrange.FrameSorter.Sort(mixed, sopt));
                Check("图框尺寸不同且 Y 有误差仍归同一行", mx == "S,L", mx);
                Check("同一批排序可复现（刷新不会悄悄改序）",
                      SortKeys(MPlot.AutoArrange.FrameSorter.Sort(sortItems,
                          new MPlot.AutoArrange.FrameSorter.Options())) == row, row);
            }
            catch (Exception ex) { Check("自动排序组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 第 9 组：目录同步（图名单独改 / 图号单独改 / CSV）---");
            try
            {
                var dirRows = new List<MPlot.AutoArrange.DrawingDirectoryCore.Row> {
                    new MPlot.AutoArrange.DrawingDirectoryCore.Row { DrawNo = "D-01", Title = "新图名", SourceRow = 2 } };
                var frames = new List<MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo> {
                    new MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo {
                        Handle = "H1", DrawNo = "D-01", Title = "旧图名", NumberTag = "NO", TitleTag = "NAME" } };
                var t = MPlot.AutoArrange.DrawingDirectoryCore.BuildPlan(dirRows,frames,
                    MPlot.AutoArrange.DrawingDirectoryCore.SyncMode.TitleOnly);
                Check("只改图名：只写图名不碰图号",
                      t.Count == 1 && t[0].WriteTitle && !t[0].WriteDrawNo, t.Count.ToString());
                var fn = new List<MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo> {
                    new MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo {
                        Handle = "H1", DrawNo = " D-01 ", Title = "旧图名", NumberTag = "NO", TitleTag = "NAME" } };
                var n = MPlot.AutoArrange.DrawingDirectoryCore.BuildPlan(dirRows,fn,
                    MPlot.AutoArrange.DrawingDirectoryCore.SyncMode.DrawNoOnly);
                Check("只改图号：只写图号且不依赖图名变化",
                      n.Count == 1 && n[0].WriteDrawNo && !n[0].WriteTitle && n[0].DrawNo == "D-01",
                      n.Count.ToString());
                var b = MPlot.AutoArrange.DrawingDirectoryCore.BuildPlan(dirRows,fn,
                    MPlot.AutoArrange.DrawingDirectoryCore.SyncMode.Both);
                Check("同时改：两个字段分别写入",
                      b.Count == 1 && b[0].WriteTitle && b[0].WriteDrawNo, b.Count.ToString());
                var fe = new List<MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo> {
                    new MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo {
                        Handle = "H1", DrawNo = "D-01", Title = "", NumberTag = "NO", TitleTag = "NAME" } };
                var e = MPlot.AutoArrange.DrawingDirectoryCore.BuildPlan(dirRows,fe,
                    MPlot.AutoArrange.DrawingDirectoryCore.SyncMode.OnlyEmpty);
                Check("仅空白属性：只补空图名",
                      e.Count == 1 && e[0].WriteTitle && !e[0].WriteDrawNo, e.Count.ToString());
                string csv = "\uFEFF图号,图名\r\n\"D,02\",\"含,逗号标题\"\r\n";
                var cr = MPlot.AutoArrange.DrawingDirectoryCore.ParseCsv(csv,
                    new MPlot.AutoArrange.DrawingDirectoryCore.FileOptions());
                Check("CSV BOM + 引号逗号解析",
                      cr.Count == 1 && cr[0].DrawNo == "D,02" && cr[0].Title == "含,逗号标题", cr.Count.ToString());
            }
            catch (Exception ex) { Check("目录同步组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 第 10 组：图纸校验七类异常 + 重复图号 ---");
            try
            {
                var dirA = new List<MPlot.AutoArrange.DrawingDirectoryCore.Row> {
                    new MPlot.AutoArrange.DrawingDirectoryCore.Row { DrawNo = "D-01", Title = "目录名", SourceRow = 2 },
                    new MPlot.AutoArrange.DrawingDirectoryCore.Row { DrawNo = "D-99", Title = "孤立", SourceRow = 3 } };
                var fr = new List<MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo> {
                    new MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo { Handle = "H1", DrawNo = "D-01", Title = "图框名", NumberTag = "NO", TitleTag = "NAME" },
                    new MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo { Handle = "H2", DrawNo = "", Title = "", NumberTag = "", TitleTag = "" },
                    new MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo { Handle = "H3", DrawNo = "D-03", Title = "X", NumberTag = "NO", TitleTag = "NAME" },
                    new MPlot.AutoArrange.DrawingDirectoryCore.FrameInfo { Handle = "H4", DrawNo = "D-03", Title = "X", NumberTag = "NO", TitleTag = "NAME" } };
                var issues = MPlot.AutoArrange.DrawingDirectoryCore.Audit(dirA, fr);
                Check("图号空被报出", HasIssue(issues, "EmptyDrawNo"), issues.Count.ToString());
                Check("图名空被报出", HasIssue(issues, "EmptyTitle"), issues.Count.ToString());
                Check("重复图号被报出", HasIssue(issues, "DuplicateNo"), issues.Count.ToString());
                Check("目录有号无图框被报出", HasIssue(issues, "NoFrame"), issues.Count.ToString());
                Check("图框有号无目录被报出", HasIssue(issues, "NoDirectory"), issues.Count.ToString());
                Check("图名不一致被报出", HasIssue(issues, "TitleMismatch"), issues.Count.ToString());
                Check("TAG 缺失被报出", HasIssue(issues, "MissingTag"), issues.Count.ToString());
                Check("异常记录可定位到图框", issues.Any(i => i.CanLocate && i.Handle == "H2"), issues.Count.ToString());
            }
            catch (Exception ex) { Check("图纸校验组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("RESULT PASS=" + _pass + " FAIL=" + _fail);
            return _fail == 0 ? 0 : 1;
        }
    }
}
