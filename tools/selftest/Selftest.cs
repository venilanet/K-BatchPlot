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

            Console.WriteLine("--- 第 11 组：自动套图框 · 独立平面图识别 ---");
            try
            {
                var ents = new List<MPlot.AutoFrame.Core.AFEntity>();
                // 区域A：密集簇，中心(0,0)，30×20，含轮廓+设备块+文字
                AddCluster(ents, 0, 0, 30000, 20000, 12, true);
                // 区域B：另一个完整平面图，中心(60000,0)
                AddCluster(ents, 60000, 0, 30000, 20000, 12, true);
                // 区域C：小图例，图元少，应被过滤
                AddCluster(ents, 120000, 0, 2000, 1500, 3, false);
                // 远距说明文字：孤立，应被剔除出范围或单独过滤
                ents.Add(new MPlot.AutoFrame.Core.AFEntity {
                    Handle = "far", TypeName = "MText", IsText = true,
                    Box = new MPlot.AutoFrame.Core.AFRect(500000, 500000, 501000, 501000) });

                var opt = new MPlot.AutoFrame.Core.AFRegionOptions();
                opt.MinArea = 100000; opt.MinEntityCount = 4;
                opt.GapTolerance = 2500; opt.MaxMergeSpan = 80000;
                var regions = MPlot.AutoFrame.Core.RegionDetector.Detect(ents, opt);
                if (regions.Count != 2) Console.WriteLine("    [诊断] 区域数=" + regions.Count
                    + " 输入图元=" + ents.Count);
                Check("识别出 2 个独立平面图（图例/远字被滤）",
                      regions.Count == 2, "count=" + regions.Count);
                if (regions.Count >= 2)
                {
                    Check("两平面图未被错误合并",
                          Math.Abs(regions[0].Box.CenterX - regions[1].Box.CenterX) > 10000,
                          regions[0].Box.CenterX + " vs " + regions[1].Box.CenterX);
                    bool noFar = regions.TrueForAll(r => r.Box.MaxX < 200000);
                    Check("远距说明文字未撑大区域范围", noFar, "");
                }
                // 近距但各自完整的两个区域：应保持独立
                var near = new List<MPlot.AutoFrame.Core.AFEntity>();
                AddCluster(near, 0, 0, 20000, 20000, 15, true);
                AddCluster(near, 26000, 0, 20000, 20000, 15, true);
                var nearRegions = MPlot.AutoFrame.Core.RegionDetector.Detect(near,
                    new MPlot.AutoFrame.Core.AFRegionOptions {
                        MinArea = 100000, MinEntityCount = 4, GapTolerance = 1500, MaxMergeSpan = 60000 });
                Check("距离近但均完整的两图不被合并",
                      nearRegions.Count == 2, "count=" + nearRegions.Count);
            }
            catch (Exception ex) { Check("自动套框识别组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 第 12 组：自动套图框 · 图框/比例匹配 ---");
            try
            {
                var frames = new List<MPlot.AutoFrame.Core.AFFrameSpec> {
                    new MPlot.AutoFrame.Core.AFFrameSpec { Name="A1", OuterW=841, OuterH=594, ContentW=760, ContentH=480, Calibrated=true },
                    new MPlot.AutoFrame.Core.AFFrameSpec { Name="A2", OuterW=594, OuterH=420, ContentW=520, ContentH=340, Calibrated=true },
                    new MPlot.AutoFrame.Core.AFFrameSpec { Name="A3", OuterW=420, OuterH=297, ContentW=360, ContentH=230, Calibrated=true }
                };
                var sopt = new MPlot.AutoFrame.Core.AFScaleOptions();
                sopt.MarginMm = 10;
                // 本组测的是 Best() 自动匹配策略本身；新默认值 Priority=2(固定A1-H)是 UI 口径，
                // 这里显式回到 Priority=4(综合最佳)以覆盖自动匹配分支。
                sopt.Priority = 4;
                // 平面图 32000×18000mm：1:50 → 640×360，A1 有效(740×460)可容纳；A2(500×320) 高 360>320 不行
                var m = MPlot.AutoFrame.Core.ScaleMatcher.Best(32000, 18000, frames, sopt);
                Check("大平面图匹配到 A1 + 1:50",
                      m.Feasible && m.FrameName == "A1" && Math.Abs(m.Denominator - 50) < 1e-9,
                      m.FrameName + " 1:" + m.Denominator + " feasible=" + m.Feasible);
                // 小平面图 8000×5000mm：大比例优先 → 1:20 只有 A2 装得下(400×250 ≤ 500×320)，A3(340×230)装不下
                var ms = MPlot.AutoFrame.Core.ScaleMatcher.Best(8000, 5000, frames, sopt);
                Check("小平面图大比例优先选 A2@1:20",
                      ms.Feasible && ms.FrameName == "A2" && Math.Abs(ms.Denominator - 20) < 1e-9,
                      ms.FrameName + " 1:" + ms.Denominator);
                // 同比例下选较小图框：优先小图框模式
                sopt.Priority = 1;
                var ms2 = MPlot.AutoFrame.Core.ScaleMatcher.Best(8000, 5000, frames, sopt);
                Check("优先小图框模式生效",
                      ms2.Feasible && ms2.Frame == frames[2], ms2.FrameName + " 1:" + ms2.Denominator);
                sopt.Priority = 4;
                // 固定比例模式
                sopt.Priority = 3; sopt.FixedDenominator = 100;
                var mf = MPlot.AutoFrame.Core.ScaleMatcher.Best(32000, 18000, frames, sopt);
                Check("固定比例模式只出 1:100",
                      Math.Abs(mf.Denominator - 100) < 1e-9, "1:" + mf.Denominator);
                // 无法容纳：超大图
                sopt = new MPlot.AutoFrame.Core.AFScaleOptions();
                var mfail = MPlot.AutoFrame.Core.ScaleMatcher.Best(5000000, 4000000, frames, sopt);
                Check("无法容纳时明确报 error 不静默",
                      !mfail.Feasible && mfail.Note.Contains("没有图框"), mfail.Note);
                // 单位换算
                Check("单位换算 cm=10 / m=1000",
                      MPlot.AutoFrame.Core.PlacementEngine.UnitToMm("cm") == 10
                      && MPlot.AutoFrame.Core.PlacementEngine.UnitToMm("m") == 1000, "");
            }
            catch (Exception ex) { Check("自动套框匹配组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 第 13 组：自动套图框 · 排版居中/碰撞 ---");
            try
            {
                var fr = new MPlot.AutoFrame.Core.AFFrameSpec {
                    Name="A1", OuterW=841, OuterH=594, ContentW=760, ContentH=480,
                    ContentOffsetX=40, ContentOffsetY=57, Calibrated=true };
                var region = new MPlot.AutoFrame.Core.AFRegion {
                    Id=1, Box=new MPlot.AutoFrame.Core.AFRect(10000, 10000, 42000, 28000) };
                var match = new MPlot.AutoFrame.Core.AFScaleMatch {
                    Frame=fr, FrameName="A1", Denominator=50, Feasible=true };
                var p = MPlot.AutoFrame.Core.PlacementEngine.Place(region, match,
                    new MPlot.AutoFrame.Core.AFPlacementOptions { Center=true });
                // 有效绘图区中心应等于区域中心(26000,19000)
                Check("图形居中于有效绘图区（非纸张中心）",
                      Math.Abs(p.ContentBox.CenterX - 26000) < 1e-6
                      && Math.Abs(p.ContentBox.CenterY - 19000) < 1e-6,
                      p.ContentBox.CenterX + "," + p.ContentBox.CenterY);
                // 标题栏避让：内容区左边应偏移 40
                Check("标题栏避让：内容区偏移生效",
                      Math.Abs((p.ContentBox.MinX - p.FrameBox.MinX) - 40) < 1e-6, "");
                // 碰撞检测
                var p2 = new MPlot.AutoFrame.Core.AFPlacement {
                    FrameBox = new MPlot.AutoFrame.Core.AFRect(p.FrameBox.MinX+10, p.FrameBox.MinY, p.FrameBox.MaxX+10, p.FrameBox.MaxY) };
                var hits = MPlot.AutoFrame.Core.PlacementEngine.DetectCollisions(
                    new List<MPlot.AutoFrame.Core.AFPlacement> { p, p2 }, 50);
                Check("图框重叠被检测出", hits.Count == 1, "hits=" + hits.Count);
                var resolved = new List<MPlot.AutoFrame.Core.AFPlacement> { p, p2 };
                MPlot.AutoFrame.Core.PlacementEngine.ResolveCollisions(resolved,
                    new MPlot.AutoFrame.Core.AFPlacementOptions { MinFrameGap=50, CollisionMode=1 });
                var hits2 = MPlot.AutoFrame.Core.PlacementEngine.DetectCollisions(resolved, 50);
                Check("自动错开后不再重叠", hits2.Count == 0, "hits=" + hits2.Count);
            }
            catch (Exception ex) { Check("自动套框排版组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 第 14 组：自动套图框 · 配置持久化 ---");
            try
            {
                var c = MPlot.AutoFrame.Core.AutoFrameConfig.Default();
                // 用户定案 2026-12-13：去掉 A4，A0-A3 横竖共 8 个；默认固定 A1-H + 1:100
                Check("默认含 A0-A3 横竖 8 个标准模板（无 A4）",
                      c.Frames.Count == 8 && !c.Frames.Exists(f => f.Name == "A4-H")
                          && !c.Frames.Exists(f => f.Name == "A4-V"), "n=" + c.Frames.Count);
                Check("横竖齐全：A0-H/A3-V 都在",
                      c.Frames.Exists(f => f.Name == "A0-H") && c.Frames.Exists(f => f.Name == "A3-V"), "");
                Check("默认固定图框 A1-H + 比例 1:100",
                      c.Scale.Priority == 2 && c.Scale.FixedFrame == "A1-H"
                          && Math.Abs(c.Scale.FixedDenominator - 100) < 1e-9, "");
                Check("标准模板开箱免校准（解除无已校准模板弹窗）",
                      c.Frames.TrueForAll(f => f.Calibrated), "");
                Check("标准模板有效绘图区为正且不超过外框",
                      c.Frames.TrueForAll(f => f.ContentW > 0 && f.ContentH > 0
                          && f.ContentW <= f.OuterW && f.ContentH <= f.OuterH), "");
                Check("默认图框文件夹指向真实 dwg 路径（修白框）",
                      c.TemplateFolder == @"C:\Users\Lenovo\Downloads\打印图框"
                          && c.Version == "1.3", c.TemplateFolder + " v" + c.Version);
                string json = MiniJson.Stringify(c);
                var back = MiniJson.ToObject<MPlot.AutoFrame.Core.AutoFrameConfig>(json);
                Check("配置 JSON 往返：模板数与单位",
                      back.Frames.Count == 8 && back.ModelUnit == "mm", json.Length + " chars");
                Check("配置 JSON 往返：图框文件夹路径保留",
                      back.TemplateFolder == c.TemplateFolder, back.TemplateFolder);
            }
            catch (Exception ex) { Check("自动套框配置组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 第 15 组：自动套图框 · 矩形即图框（固定A1+1:100 / 无自动拆分）---");
            try
            {
                var frames = new List<MPlot.AutoFrame.Core.AFFrameSpec> {
                    new MPlot.AutoFrame.Core.AFFrameSpec { Name="A1-H", OuterW=841, OuterH=594, ContentW=746, ContentH=504, Calibrated=true },
                    new MPlot.AutoFrame.Core.AFFrameSpec { Name="A0-H", OuterW=1189, OuterH=841, ContentW=1104, ContentH=784, Calibrated=true }
                };
                var opt = new MPlot.AutoFrame.Core.AFScaleOptions(); // 默认 Priority=2 / A1-H / 1:100
                // 固定模式：任意尺寸矩形都拿 A1-H + 1:100，不再挑最小（杜绝 10 区域全 A4）
                var m1 = MPlot.AutoFrame.Core.ScaleMatcher.Fixed(frames, opt);
                Check("固定匹配：任意矩形都拿 A1-H + 1:100",
                      m1.Feasible && m1.FrameName == "A1-H" && Math.Abs(m1.Denominator - 100) < 1e-9,
                      m1.FrameName + " 1:" + m1.Denominator);
                var m2 = MPlot.AutoFrame.Core.ScaleMatcher.Fixed(frames, opt);
                Check("固定匹配：同一图框不因区域大小改变（不再塞小图框）",
                      m2.FrameName == m1.FrameName, m1.FrameName + " vs " + m2.FrameName);
                // Direct 排版：图框外框 = 模板物理尺寸×比例，与框选矩形大小无关（mm单位）
                //   A1-H 841×594mm @1:100 → 84100×59400 图形单位
                var region = new MPlot.AutoFrame.Core.AFRegion {
                    Id = 7, Box = new MPlot.AutoFrame.Core.AFRect(1000, 2000, 4300, 3750) };
                var place = MPlot.AutoFrame.Core.PlacementEngine.Direct(region, m1, 1.0);
                Check("固定比例排版：外框=84100×59400（模板841×594@1:100），不随矩形变",
                      place.FrameBox != null && Math.Abs(place.FrameBox.Width - 84100) < 1e-6
                          && Math.Abs(place.FrameBox.Height - 59400) < 1e-6,
                      place.FrameBox == null ? "null" : place.FrameBox.Width + "×" + place.FrameBox.Height);
                // 图形中心=矩形中心(2650,2875)；有效绘图区默认 offset(40,30)→(4000,3000)，
                //   ContentW=746→74600, H=504→50400，偏移与尺寸都按1:100放大。
                //   中心对齐 → insertX=2650-(4000+37300)=-38650, insertY=2875-(3000+25200)=-25325
                Check("固定比例排版：图框绘图区中心对齐框选矩形中心（含标题栏偏移×比例）",
                      Math.Abs(place.InsertX - (-38650)) < 1e-6
                          && Math.Abs(place.InsertY - (-25325)) < 1e-6
                          && Math.Abs(place.Denominator - 100) < 1e-9,
                      place.InsertX + "," + place.InsertY);
                // 换个更大的矩形，图框尺寸不变（只平移定位）——杜绝"框多大套多大"
                var region2 = new MPlot.AutoFrame.Core.AFRegion {
                    Id = 8, Box = new MPlot.AutoFrame.Core.AFRect(50000, 60000, 90000, 90000) };
                var place2 = MPlot.AutoFrame.Core.PlacementEngine.Direct(region2, m1, 1.0);
                Check("固定比例排版：矩形变大图框尺寸不变（仍是84100×59400）",
                      place2.FrameBox != null && Math.Abs(place2.FrameBox.Width - 84100) < 1e-6
                          && Math.Abs(place2.FrameBox.Height - 59400) < 1e-6,
                      place2.FrameBox == null ? "null" : place2.FrameBox.Width + "×" + place2.FrameBox.Height);
                // cm 单位（1图形单位=10mm）：A1@1:100 → 8410×5940 图形单位
                var place3 = MPlot.AutoFrame.Core.PlacementEngine.Direct(region, m1, 10.0);
                Check("固定比例排版：cm单位换算正确（8410×5940）",
                      place3.FrameBox != null && Math.Abs(place3.FrameBox.Width - 8410) < 1e-6
                          && Math.Abs(place3.FrameBox.Height - 5940) < 1e-6,
                      place3.FrameBox == null ? "null" : place3.FrameBox.Width + "×" + place3.FrameBox.Height);

                // ===== 第16组：图形居中 + 容量/重叠预判（2026-12-13 全面排查）=====
                Console.WriteLine("--- 第 16 组：自动套图框 · 图形居中与风险预判 ---");
                // ① 无内容框时居中基准=框选矩形中心，且绘图区中心=图形中心（锁死数学）
                Check("居中①：无内容框时基准=框选矩形中心",
                      place.CenterBasis == "rect", place.CenterBasis);
                double ccx = place.ContentBox.CenterX, ccy = place.ContentBox.CenterY;
                Check("居中①：绘图区中心=图形中心(框选矩形2650,2875)",
                      Math.Abs(ccx - 2650) < 1e-6 && Math.Abs(ccy - 2875) < 1e-6,
                      ccx + "," + ccy);
                // ② 有内容框（图形比框偏）时，改用图形实际中心居中
                var regionG = new MPlot.AutoFrame.Core.AFRegion {
                    Id = 9, Box = new MPlot.AutoFrame.Core.AFRect(1000, 2000, 4300, 3750),
                    ContentBox = new MPlot.AutoFrame.Core.AFRect(2000, 2500, 3500, 3500) }; // 中心(2750,3000)
                var placeG = MPlot.AutoFrame.Core.PlacementEngine.Direct(regionG, m1, 1.0);
                Check("居中②：有内容框时基准=图形实际中心",
                      placeG.CenterBasis == "graphics"
                          && Math.Abs(placeG.ContentBox.CenterX - 2750) < 1e-6
                          && Math.Abs(placeG.ContentBox.CenterY - 3000) < 1e-6,
                      placeG.CenterBasis + " " + placeG.ContentBox.CenterX + "," + placeG.ContentBox.CenterY);
                // ③ 容量预判：小图形装得下；大图形标 Overflow
                Check("预判③：小图形装得下(Fits=true)", place.Fits && place.OverflowW <= 0 && place.OverflowH <= 0,
                      place.OverflowW + "," + place.OverflowH);
                var regionBig = new MPlot.AutoFrame.Core.AFRegion {
                    Id = 10, Box = new MPlot.AutoFrame.Core.AFRect(0, 0, 100000, 70000),
                    ContentBox = new MPlot.AutoFrame.Core.AFRect(0, 0, 100000, 70000) }; // >74600×50400
                var placeBig = MPlot.AutoFrame.Core.PlacementEngine.Direct(regionBig, m1, 1.0);
                Check("预判③：大图形装不下(OverflowW>0,Fits=false)",
                      !placeBig.Fits && placeBig.OverflowW > 0,
                      "overflow=" + placeBig.OverflowW + "×" + placeBig.OverflowH);
                // ④ 无效框拒绝：宽=0
                var regionBad = new MPlot.AutoFrame.Core.AFRegion {
                    Id = 11, Box = new MPlot.AutoFrame.Core.AFRect(1000, 2000, 1000, 3750) };
                var placeBad = MPlot.AutoFrame.Core.PlacementEngine.Direct(regionBad, m1, 1.0);
                Check("预判④：退化框拒绝(FrameBox=null,Note提示无效)",
                      placeBad.FrameBox == null && placeBad.Note.Contains("无效"),
                      placeBad.Note);
                // ⑤ 重叠标记：只标记不平移，图框中心保持不变
                var po1 = MPlot.AutoFrame.Core.PlacementEngine.Direct(
                    new MPlot.AutoFrame.Core.AFRegion { Id = 1, Box = new MPlot.AutoFrame.Core.AFRect(0, 0, 100, 100) }, m1, 1.0);
                var po2 = MPlot.AutoFrame.Core.PlacementEngine.Direct(
                    new MPlot.AutoFrame.Core.AFRegion { Id = 2, Box = new MPlot.AutoFrame.Core.AFRect(500, 500, 600, 600) }, m1, 1.0);
                double oxBefore = po2.InsertX, oyBefore = po2.InsertY;
                int marked = MPlot.AutoFrame.Core.PlacementEngine.MarkOverlaps(
                    new List<MPlot.AutoFrame.Core.AFPlacement> { po1, po2 }, 0);
                Check("预判⑤：重叠标记2个且不平移(居中优先)",
                      marked == 2 && po1.RiskOverlap && po2.RiskOverlap
                          && Math.Abs(po2.InsertX - oxBefore) < 1e-9 && Math.Abs(po2.InsertY - oyBefore) < 1e-9,
                      "marked=" + marked);
            }
            catch (Exception ex) { Check("居中与风险预判组", false, ex.GetType().Name + ": " + ex.Message); }

            // ===== 第17组：可编辑图框/指定图框不回退 + 批量替换旧框识别（2026-12-13）=====
            Console.WriteLine("--- 第 17 组：指定图框解析 + 旧图框识别 ---");
            try
            {
                // ① 指定幅面名 A0 命中未校准的导入模板 A0-A0（真机「指定 A0 却显示 A1」根因）
                var framesAll = new List<MPlot.AutoFrame.Core.AFFrameSpec> {
                    new MPlot.AutoFrame.Core.AFFrameSpec { Name="A1-H", OuterW=841, OuterH=594, ContentW=746, ContentH=504, Calibrated=true },
                    new MPlot.AutoFrame.Core.AFFrameSpec { Name="A0-A0", OuterW=1189, OuterH=841, ContentW=1104, ContentH=784, Calibrated=false, TemplatePath="A0.dwg" }
                };
                var optA0 = new MPlot.AutoFrame.Core.AFScaleOptions();
                optA0.Priority = 2; optA0.FixedFrame = "A0"; optA0.FixedDenominator = 100;
                var mA0 = MPlot.AutoFrame.Core.ScaleMatcher.Fixed(framesAll, optA0);
                Check("指定图框①：指定A0命中未校准的A0-A0变体，不回退A1",
                      mA0.Feasible && mA0.FrameName == "A0-A0" && !mA0.Note.Contains("回退"),
                      mA0.FrameName + " / " + mA0.Note);
                // ② 精确名指定同样命中
                optA0.FixedFrame = "A0-A0";
                var mA0b = MPlot.AutoFrame.Core.ScaleMatcher.Fixed(framesAll, optA0);
                Check("指定图框②：精确名A0-A0命中", mA0b.FrameName == "A0-A0" && !mA0b.Note.Contains("回退"), mA0b.FrameName);
                // ③ 找不到指定名时回退但明确标注（不再静默）
                optA0.FixedFrame = "A9-不存在";
                var mFb = MPlot.AutoFrame.Core.ScaleMatcher.Fixed(framesAll, optA0);
                Check("指定图框③：找不到时回退且Note明确标注", mFb.Note.Contains("回退") && mFb.Note.Contains("A9"), mFb.Note);

                // ④ 旧框几何判定：A1 幅面(841×594 放大100倍)命中；小设备块不命中
                var A1FrameBox = new MPlot.AutoFrame.Core.AFRect(0, 0, 84100, 59400);
                Check("旧框识别④：标准幅面大框命中", MPlot.AutoFrame.Core.OldFrameDetector.IsPaperLike(A1FrameBox), "84100×59400");
                var smallBlock = new MPlot.AutoFrame.Core.AFRect(0, 0, 800, 600);
                Check("旧框识别⑤：小设备块不命中", !MPlot.AutoFrame.Core.OldFrameDetector.IsPaperLike(smallBlock), "800×600");

                // ⑥ 从实体识别旧框：块参照命中，设备块/小图形排除
                var ents = new List<MPlot.AutoFrame.Core.AFEntity> {
                    new MPlot.AutoFrame.Core.AFEntity { Handle="1", IsBlockRef=true, BlockName="设计院图框", Box=A1FrameBox },
                    new MPlot.AutoFrame.Core.AFEntity { Handle="2", IsBlockRef=true, IsDeviceBlock=true, Box=smallBlock }
                };
                var oldRegs = MPlot.AutoFrame.Core.OldFrameDetector.Detect(ents, 8000, 0.18);
                Check("旧框识别⑥：块参照识别为旧框，设备块排除", oldRegs.Count == 1
                      && oldRegs[0].Source == "oldframe" && oldRegs[0].Box.Width == 84100,
                      "count=" + oldRegs.Count);

                // ⑦ 去重：块参照 + 同位置闭合矩形 → 保留块参照，只留1个
                var dupEnts = new List<MPlot.AutoFrame.Core.AFEntity> {
                    new MPlot.AutoFrame.Core.AFEntity { Handle="1", IsBlockRef=true, BlockName="院框", Box=new MPlot.AutoFrame.Core.AFRect(0,0,84100,59400) },
                    new MPlot.AutoFrame.Core.AFEntity { Handle="2", IsClosedOutline=true, Box=new MPlot.AutoFrame.Core.AFRect(5,5,84105,59405) }
                };
                var dupRegs = MPlot.AutoFrame.Core.OldFrameDetector.Dedup(
                    MPlot.AutoFrame.Core.OldFrameDetector.Detect(dupEnts, 8000, 0.18), 50);
                Check("旧框识别⑦：块+外框去重为1个", dupRegs.Count == 1 && dupRegs[0].Members[0].IsBlockRef,
                      "count=" + dupRegs.Count);
            }
            catch (Exception ex) { Check("指定图框与旧框识别组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("RESULT PASS=" + _pass + " FAIL=" + _fail);
            return _fail == 0 ? 0 : 1;
        }

        private static void AddCluster(List<MPlot.AutoFrame.Core.AFEntity> list,
            double cx, double cy, double w, double h, int count, bool complete)
        {
            double step = Math.Max(w, h) / 8.0;
            for (int i = 0; i < count; i++)
            {
                double ox = -w/2 + (i % 4) * step;
                double oy = -h/2 + ((i / 4) % 4) * step;
                bool structEl = complete && i < 2;
                list.Add(new MPlot.AutoFrame.Core.AFEntity {
                    Handle = "c" + cx + "_" + i, TypeName = structEl ? "LWPOLYLINE" : "LINE",
                    IsClosedOutline = structEl && i == 0,
                    IsDeviceBlock = structEl && i == 1,
                    IsBlockRef = structEl && i == 1,
                    Box = new MPlot.AutoFrame.Core.AFRect(cx+ox, cy+oy, cx+ox+step*0.6, cy+oy+step*0.6)
                });
            }
        }
    }
}
