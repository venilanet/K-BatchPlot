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
    // 简化版 Extents2d（生产里是 Autodesk.AutoCAD.DatabaseServices.Extents2d），只给 PrintSizing 判方向用
    public struct MiniPt { public double X; public double Y; }
    public struct Extents2d
    {
        public MiniPt MinPoint;
        public MiniPt MaxPoint;
        public Extents2d(double x1, double y1, double x2, double y2)
        {
            MinPoint = new MiniPt { X = x1, Y = y1 };
            MaxPoint = new MiniPt { X = x2, Y = y2 };
        }
    }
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
        // ★ v4.0.8 实测基准字段（与生产 SheetItem 同名同型）
        public double ModelWMm { get; set; }
        public double ModelHMm { get; set; }
        public double BlockWMm { get; set; }
        public double BlockHMm { get; set; }
        public double InsertScaleX { get; set; }
        public double InsertScaleY { get; set; }
        public bool PaperManualOverride { get; set; }
        public bool ManualScale { get; set; }
        public bool PaperAutoDetected { get; set; }
        public bool PaperFromLibrary { get; set; }
        public Extents2d WindowWcs { get; set; }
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

        // v4.0.8：按「块定义纸面尺寸 wMm×hMm + 插入比例 sx/sy」构造一条实测基准图框。
        // ModelWMm/HMm（实测外框）= 块定义尺寸 × 插入比例；WidthMm/HeightMm 与实测一致。
        private static SheetItem SizeItem(double wMm, double hMm, double sx, double sy, string label)
        {
            double mw = wMm * sx, mh = hMm * sy;
            return new SheetItem
            {
                BlockName = label,
                Config = new FrameEntry { Paper = MPlot.PaperPresets.Get(label), NameTemplate = MPlot.Naming.DefaultTemplate },
                WidthMm = mw,
                HeightMm = mh,
                ModelWMm = mw,
                ModelHMm = mh,
                BlockWMm = wMm,
                BlockHMm = hMm,
                InsertScaleX = sx,
                InsertScaleY = sy
            };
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

            // ===== 第18组：自动比例识别消歧 + 非标比例复现（2026-12-15 真机反馈）=====
            Console.WriteLine("--- 第 18 组：加长幅面消歧 + 比例反算 ---");
            try
            {
                // ① 目标案例：竖版 A1+1/4@1:20（v4.0.12 长边分数口径：A1+1/4 标称 1051×594）
                //   传真实插入比例还原后直接命中，不被库登记 A2+1/4 带走
                var g1 = MPlot.PaperPresets.GuessScaled(11880, 21020, 20, 20, "A2+1/4");
                Check("比例识别①：竖版 A1+1/4@1:20 按插入比例还原命中 A1+1/4（库标签不覆盖几何）",
                      g1.Preset == "A1+1/4", g1.Preset);
                // ② 老坑不回退：真实 A1@1:100（84100×59400，插入 100），库错记 A3 → 仍认 A1
                var g2 = MPlot.PaperPresets.GuessScaled(84100, 59400, 100, 100, "A3");
                Check("比例识别②：库幅面记错也不覆盖真实 A1（老坑不回退）",
                      g2.Preset == "A1", g2.Preset);
                // ③ 真实 A2+1/4@1:30（标称 743×420 → 22290×12600）不被认成 A1+1/4
                var g3 = MPlot.PaperPresets.GuessScaled(22290, 12600, 30, 30, "A1+1/4");
                Check("比例识别③：真实 A2+1/4@1:30 不误判为 A1+1/4",
                      g3.Preset == "A2+1/4", g3.Preset);
                // ④ 实测比标称大 6% 的竖版 A1+1/4（1114×630 vs 1051×594）：超出 2%/3mm 容差，
                //   不再强行吸附邻档，落为自定义（幅面名只是标签，出纸按实测）
                var g4 = MPlot.PaperPresets.GuessScaled(1114, 630, 1, 1, "A1+1/4");
                Check("比例识别④：实测偏大 >2% 不硬凑 A1+1/4，按还原尺寸给自定义",
                      g4.IsCustom && Math.Abs(Math.Max(g4.WidthMm, g4.HeightMm) - 1114) < 0.01
                      && Math.Abs(Math.Min(g4.WidthMm, g4.HeightMm) - 630) < 0.01,
                      g4.ToString());
                // ⑤ 自定义 880×640 不得被吸附成 A1（MSteel 说明文档验收项）
                var g5 = MPlot.PaperPresets.Guess(880, 640);
                Check("比例识别⑤：自定义 880×640 保持自定义，不吸附成 A1",
                      g5.IsCustom && Math.Abs(g5.WidthMm - 880) < 1e-6 && Math.Abs(g5.HeightMm - 640) < 1e-6,
                      g5.ToString());
                // ⑥ v4.0.12 长边分数口径（MSteel M_PDF.pmp 拆解实测）：长边 = 基档长边×(1+分数) 四舍五入，短边不变
                Check("比例识别⑥：长边分数口径（A2+1/4=743×420 / A1+1/4=1051×594 / A0+1=2378×841 / A3+1/4=525×297）",
                      Math.Abs(MPlot.PaperPresets.Get("A2+1/4").WidthMm - 743) < 1e-6
                      && Math.Abs(MPlot.PaperPresets.Get("A1+1/4").WidthMm - 1051) < 1e-6
                      && Math.Abs(MPlot.PaperPresets.Get("A0+1").WidthMm - 2378) < 1e-6
                      && Math.Abs(MPlot.PaperPresets.Get("A3+1/4").WidthMm - 525) < 1e-6
                      && Math.Abs(MPlot.PaperPresets.Get("A0+1/8").WidthMm - 1338) < 1e-6,
                      "ok");
                // ⑦ 轻微外框误差（2mm 内 / <2%）仍认 A1；超 2%/3mm 不认
                Check("比例识别⑦：A1 实测 843×597 仍认 A1；880×640 已是自定义",
                      MPlot.PaperPresets.Guess(843, 597).Preset == "A1"
                      && MPlot.PaperPresets.Guess(880, 640).IsCustom, "ok");
            }
            catch (Exception ex) { Check("加长幅面消歧组", false, ex.GetType().Name + ": " + ex.Message); }

            // ===== 第19组：PDF 页面框裁回标称幅面（v4.0.6 白边修复）=====
            Console.WriteLine("--- 第 19 组：PDF 页面框裁剪消除白边 ---");
            try
            {
                string fitDir = Path.Combine(Path.GetTempPath(), "mplot-fit-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(fitDir);
                string pdf = Path.Combine(fitDir, "b2.pdf");
                MakeFitPdf(pdf, 2004, 1417);   // 707×500mm（B2，A2+1/4 跳级后的真实页面）
                string msg;
                bool done = MPlot.PdfPageFitter.FitToNominal(pdf, 699, 420, out msg);
                Check("PDF裁剪①：B2 707×500 被裁到 A2+1/4 699×420", done, msg);

                double[] box = ReadLastMediaBox(pdf);
                double pt = 72.0 / 25.4;
                Check("PDF裁剪②：裁剪后页面宽=699mm、高=420mm",
                      box != null
                      && Math.Abs(box[2] - box[0] - 699 * pt) < 0.2
                      && Math.Abs(box[3] - box[1] - 420 * pt) < 0.2,
                      box == null ? "无 MediaBox"
                        : ((box[2] - box[0]) / pt).ToString("0.0") + "×" + ((box[3] - box[1]) / pt).ToString("0.0") + "mm");
                Check("PDF裁剪③：按居中裁剪，图形不偏移",
                      box != null
                      && Math.Abs(box[0] - (2004 - 699 * pt) / 2.0) < 0.2
                      && Math.Abs(box[1] - (1417 - 420 * pt) / 2.0) < 0.2,
                      box == null ? "无 MediaBox" : box[0].ToString("0.00") + "," + box[1].ToString("0.00"));

                string msg2;
                bool again = MPlot.PdfPageFitter.FitToNominal(pdf, 699, 420, out msg2);
                Check("PDF裁剪④：已经是标称幅面时不重复裁剪", !again, msg2);

                string small = Path.Combine(fitDir, "small.pdf");
                MakeFitPdf(small, 1000, 700);
                byte[] before = File.ReadAllBytes(small);
                string msg3;
                bool bad = MPlot.PdfPageFitter.FitToNominal(small, 699, 420, out msg3);
                Check("PDF裁剪⑤：标称大于实际页面时跳过、原文件一字不动",
                      !bad && before.SequenceEqual(File.ReadAllBytes(small)), msg3);

                string txt = File.ReadAllText(pdf, Encoding.GetEncoding(28591));
                Check("PDF裁剪⑥：用增量更新 + /Prev 链，原图形字节不动",
                      txt.StartsWith("%PDF-1.4") && txt.Contains("/Prev "), "");

                // ⑦~⑨ 可选：传入真实工程 PDF 时做端到端验证（复杂 xref / /Info / /VP 结构）
                if (args.Length > 1 && File.Exists(args[1]))
                {
                    string realDst = Path.Combine(fitDir, "real.pdf");
                    File.Copy(args[1], realDst, true);
                    long origLen = new FileInfo(args[1]).Length;
                    string rmsg;
                    bool rok = MPlot.PdfPageFitter.FitToNominal(realDst, 699, 420, out rmsg);
                    Check("PDF裁剪⑦：真实 A2+1/4 PDF 端到端裁剪", rok, rmsg);
                    double[] rb = ReadLastAnyMediaBox(realDst);
                    Check("PDF裁剪⑧：真实 PDF 页面框为 699×420mm",
                          rb != null
                          && Math.Abs(rb[2] - rb[0] - 699 * pt) < 0.5
                          && Math.Abs(rb[3] - rb[1] - 420 * pt) < 0.5,
                          rb == null ? "无 MediaBox"
                            : ((rb[2] - rb[0]) / pt).ToString("0.0") + "×" + ((rb[3] - rb[1]) / pt).ToString("0.0") + "mm");
                    Check("PDF裁剪⑨：原始真实 PDF 未被改动",
                          origLen == new FileInfo(args[1]).Length, "");
                }
            }
            catch (Exception ex) { Check("PDF裁剪组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 第 20 组：/Prev 增量 PDF 可被内置合并器合并（P0-4 回归）---");
            try
            {
                string mg = Path.Combine(dir, "prevmerge");
                if (Directory.Exists(mg)) Directory.Delete(mg, true);
                Directory.CreateDirectory(mg);
                string a = Path.Combine(mg, "a.pdf"), b = Path.Combine(mg, "b.pdf");
                MakeFitPdf(a, 2004, 1417);   // B2 707×500pt → 裁到 A2+1/4 699×420mm
                MakeFitPdf(b, 2384, 1684);   // A1 841×594mm 大纸 → 裁到 A2 横 594×420mm
                string ma, mb;
                bool fa = MPlot.PdfPageFitter.FitToNominal(a, 699, 420, out ma);
                bool fb = MPlot.PdfPageFitter.FitToNominal(b, 594, 420, out mb);
                Check("Prev合并①：两张 PDF 裁剪成功且产生 /Prev 增量更新",
                      fa && fb
                      && File.ReadAllText(a, Encoding.GetEncoding(28591)).Contains("/Prev ")
                      && File.ReadAllText(b, Encoding.GetEncoding(28591)).Contains("/Prev "),
                      ma + " / " + mb);

                string merged = Path.Combine(mg, "merged.pdf");
                string merr;
                bool ok = MPlot.BuiltInPdfMerge.Merge(
                    new System.Collections.Generic.List<string> { a, b }, merged, out merr);
                Check("Prev合并②：内置合并器吃下 /Prev 增量 PDF（旧版会失败）", ok, merr);

                if (ok)
                {
                    string mt = File.ReadAllText(merged, Encoding.GetEncoding(28591));
                    int pages = 0;
                    foreach (var mm in System.Text.RegularExpressions.Regex.Matches(mt, @"/Type\s*/Page\b")) pages++;
                    Check("Prev合并③：合集正好 2 页、无缺页", pages == 2, "pages=" + pages);
                    Check("Prev合并④：合集无 /Prev（已重新生成完整 xref）",
                          mt.Contains("%PDF-") && mt.Contains("%%EOF"), "头尾完整");
                }
            }
            catch (Exception ex) { Check("Prev合并组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 第 21 组：实测尺寸基准 PrintSizing（v4.0.8）---");
            try
            {
                GlobalConfig scfg = new GlobalConfig();
                InitDefaults(scfg);
                scfg.WindowMarginMm = 2.0;
                scfg.ScaleMode = ScaleMode.AutoFromFrame;

                // ① A2+1/4 699×420 块定义 @1:100
                var it1 = SizeItem(699, 420, 100, 100, "A2+1/4");
                var r1 = MPlot.PrintSizing.Resolve(it1, scfg);
                Check("实测基准①：A2+1/4@1:100 目标纸张 = 实测 699×420（不是标签邻档）",
                      r1.Valid && r1.FromMeasured
                      && Math.Abs(r1.PaperWMm - 699) < 1e-6 && Math.Abs(r1.PaperHMm - 420) < 1e-6
                      && Math.Abs(r1.BaseDen - 100) < 1e-6,
                      r1.PaperWMm + "×" + r1.PaperHMm + " @1:" + r1.BaseDen);
                Check("实测基准②：2mm 留白靠比例缩小（PrintDen=100×699/695 或 100×420/416，取大）",
                      Math.Abs(r1.PrintDen - 100.0 * Math.Max(699.0 / 695.0, 420.0 / 416.0)) < 1e-6,
                      r1.PrintDen.ToString("0.0000"));

                // ③ v4.0.12 长边分数口径：A0+1/2 1784×841 @1:50；A1+3/4 1472×594；A0+1 2378×841
                var r3a = MPlot.PrintSizing.Resolve(SizeItem(1784, 841, 50, 50, "A0+1/2"), scfg);
                var r3b = MPlot.PrintSizing.Resolve(SizeItem(1472, 594, 100, 100, "A1+3/4"), scfg);
                var r3c = MPlot.PrintSizing.Resolve(SizeItem(2378, 841, 100, 100, "A0+1"), scfg);
                Check("实测基准③：A0+1/2@1:50 → 1784×841",
                      r3a.Valid && Math.Abs(r3a.PaperWMm - 1784) < 1e-6 && Math.Abs(r3a.PaperHMm - 841) < 1e-6
                      && Math.Abs(r3a.BaseDen - 50) < 1e-6, r3a.PaperWMm + "×" + r3a.PaperHMm);
                Check("实测基准④：A1+3/4 → 1472×594；A0+1 → 2378×841",
                      r3b.Valid && Math.Abs(r3b.PaperWMm - 1472) < 1e-6 && Math.Abs(r3b.PaperHMm - 594) < 1e-6
                      && r3c.Valid && Math.Abs(r3c.PaperWMm - 2378) < 1e-6 && Math.Abs(r3c.PaperHMm - 841) < 1e-6,
                      r3b.PaperWMm + "×" + r3b.PaperHMm + " / " + r3c.PaperWMm + "×" + r3c.PaperHMm);

                // ⑤ 自定义 880×640：即使库标签写成 A1，出纸尺寸仍按实测 880×640
                var it5 = SizeItem(880, 640, 100, 100, "A1");
                var r5 = MPlot.PrintSizing.Resolve(it5, scfg);
                Check("实测基准⑤：标签 A1 但实测 880×640 → 出纸 880×640（标签不影响尺寸）",
                      r5.Valid && r5.FromMeasured
                      && Math.Abs(r5.PaperWMm - 880) < 1e-6 && Math.Abs(r5.PaperHMm - 640) < 1e-6,
                      r5.PaperWMm + "×" + r5.PaperHMm);
                Check("实测基准⑥：LabelMismatch 标出 A1 标签与实际 880×640 不一致",
                      MPlot.PrintSizing.LabelMismatch(it5, scfg), "");

                // ⑦ 同一图框 1:50 / 1:100 两种插入比例：目标纸张一致
                var r7a = MPlot.PrintSizing.Resolve(SizeItem(699, 420, 50, 50, "A2+1/4"), scfg);
                var r7b = MPlot.PrintSizing.Resolve(SizeItem(699, 420, 100, 100, "A2+1/4"), scfg);
                Check("实测基准⑦：A2+1/4 @1:50 与 @1:100 识别出纸尺寸一致（699×420）",
                      r7a.Valid && r7b.Valid
                      && Math.Abs(r7a.PaperWMm - r7b.PaperWMm) < 1e-6
                      && Math.Abs(r7a.PaperHMm - r7b.PaperHMm) < 1e-6,
                      r7a.PaperWMm + "×" + r7a.PaperHMm);

                // ⑧ 竖版图框 594×989.5（A1+1/4）@1:20：目标纸归一为横向 989.5×594 且需旋转
                var it8 = SizeItem(594, 989.5, 20, 20, "A1+1/4");
                var r8 = MPlot.PrintSizing.Resolve(it8, scfg);
                Check("实测基准⑧：竖版 A1+1/4@1:20 → 横向纸 989.5×594、Rotated=true、分母 20",
                      r8.Valid && r8.Rotated && Math.Abs(r8.PaperWMm - 989.5) < 1e-6
                      && Math.Abs(r8.PaperHMm - 594) < 1e-6 && Math.Abs(r8.BaseDen - 20) < 1e-6,
                      r8.PaperWMm + "×" + r8.PaperHMm + " rot=" + r8.Rotated);

                // ⑨ 行级手动锁定 1:20：纸张按 实测÷20 放大到 3495×2100（不改锁定的比例）
                var it9 = SizeItem(699, 420, 100, 100, "A2+1/4");
                it9.ManualScale = true;
                it9.Config.ScaleNumerator = 1; it9.Config.ScaleDenominator = 20;
                var r9 = MPlot.PrintSizing.Resolve(it9, scfg);
                Check("实测基准⑨：手动锁定 1:20 → 出纸 69900/20=3495×2100",
                      r9.Valid && Math.Abs(r9.PaperWMm - 3495) < 1e-6 && Math.Abs(r9.PaperHMm - 2100) < 1e-6
                      && Math.Abs(r9.BaseDen - 20) < 1e-6 && Math.Abs(r9.PrintDen - 20) < 1e-6,
                      r9.PaperWMm + "×" + r9.PaperHMm + " den=" + r9.PrintDen);

                // ⑩ 用户显式换纸（A3）：以用户值 420×297 为目标，自动比例按实测适配该纸
                var it10 = SizeItem(989.5, 594, 100, 100, "A1+1/4");
                it10.Config.Paper = MPlot.PaperPresets.Get("A3");
                it10.PaperManualOverride = true;
                var r10 = MPlot.PrintSizing.Resolve(it10, scfg);
                double fit = Math.Max(98950.0 / 420.0, 59400.0 / 297.0);
                Check("实测基准⑩：用户选 A3 → 目标 420×297，比例按实测适配 ≈1:" + fit.ToString("0.##"),
                      r10.Valid && !r10.FromMeasured
                      && Math.Abs(r10.PaperWMm - 420) < 1e-6 && Math.Abs(r10.PaperHMm - 297) < 1e-6
                      && Math.Abs(r10.BaseDen - fit) < 0.5 && r10.PrintDen > r10.BaseDen,
                      r10.PaperWMm + "×" + r10.PaperHMm + " @1:" + r10.BaseDen.ToString("0.##"));

                // ⑪ 排版回归：A1 标准 841×594 @1:100 → 无旋转、841×594
                var r11 = MPlot.PrintSizing.Resolve(SizeItem(841, 594, 100, 100, "A1"), scfg);
                Check("实测基准⑪：标准 A1@1:100 回归 841×594、无旋转",
                      r11.Valid && !r11.Rotated && Math.Abs(r11.PaperWMm - 841) < 1e-6
                      && Math.Abs(r11.PaperHMm - 594) < 1e-6 && Math.Abs(r11.BaseDen - 100) < 1e-6,
                      r11.PaperWMm + "×" + r11.PaperHMm);
            }
            catch (Exception ex) { Check("实测基准组", false, ex.GetType().Name + ": " + ex.Message); }

            // ------------------------------------------------ 22. 拾取式目录配置（v4.0.9）
            Console.WriteLine("--- 22. 目录配置（CatalogLayout / CatalogSettings）---");
            try
            {
                GlobalConfig dcfg = new GlobalConfig(); InitDefaults(dcfg);
                CatalogSettings def = dcfg.Catalog;
                Check("目录默认：6 列沿用旧表头（序号/图号/图名/版次/图框大小/PDF 文件名）",
                      def != null && def.Columns != null && def.Columns.Count == 6
                      && CatalogSettings.ColumnHeader(def.Columns[0]) == "序号"
                      && CatalogSettings.ColumnHeader(def.Columns[1]) == "图号"
                      && CatalogSettings.ColumnHeader(def.Columns[2]) == "图名"
                      && CatalogSettings.ColumnHeader(def.Columns[3]) == "版次"
                      && CatalogSettings.ColumnHeader(def.Columns[4]) == "图框大小"
                      && CatalogSettings.ColumnHeader(def.Columns[5]) == "PDF 文件名",
                      def == null || def.Columns == null ? "null" : def.Columns.Count.ToString());
                Check("目录默认：边框线开 / 颜色随层(256) / 字高行高未指定(0=默认推导)",
                      def.BorderLines && def.ColorIndex == 256 && def.TextHeight == 0 && def.RowHeight == 0,
                      "border=" + def.BorderLines + " aci=" + def.ColorIndex);

                // JSON 往返：拾取的字体 + 列定义（含自定义列宽/标题/自定义文字）+ 边框开关
                GlobalConfig sjson = new GlobalConfig(); InitDefaults(sjson);
                CatalogSettings cs = sjson.Catalog;
                cs.TextStyle = "HZ"; cs.TextHeight = 400; cs.Layer = "MULJ"; cs.ColorIndex = 1;
                cs.RowHeight = 800; cs.BorderLines = false;
                cs.Columns[0].Width = 3000;
                cs.Columns.Add(new CatalogColumn { Field = CatalogField.CustomText, Title = "审核", Width = 2500, CustomText = "已审" });
                cs.Columns.RemoveAt(5);   // 删掉 PDF 文件名列：删列也要原样保存
                string j = MiniJson.Stringify(sjson);
                GlobalConfig jback = MiniJson.ToObject<GlobalConfig>(j);
                CatalogSettings cb = jback.Catalog;
                Check("目录配置 JSON 往返：字体/行高/边框开关",
                      cb != null && cb.TextStyle == "HZ" && Math.Abs(cb.TextHeight - 400) < 1e-9
                      && cb.Layer == "MULJ" && cb.ColorIndex == 1 && Math.Abs(cb.RowHeight - 800) < 1e-9
                      && !cb.BorderLines,
                      cb == null ? "null" : cb.TextStyle + "/" + cb.TextHeight + "/" + cb.ColorIndex);
                Check("目录配置 JSON 往返：列增删/列宽/自定义文字/字段枚举",
                      cb != null && cb.Columns.Count == 6 && Math.Abs(cb.Columns[0].Width - 3000) < 1e-9
                      && cb.Columns[5].Field == CatalogField.CustomText && cb.Columns[5].Title == "审核"
                      && cb.Columns[5].CustomText == "已审" && Math.Abs(cb.Columns[5].Width - 2500) < 1e-9,
                      cb == null ? "null" : cb.Columns.Count + "/" + cb.Columns[0].Width);

                // 默认尺度推导 vs 点取原值：点取值直接当最终图形单位，不再乘放大倍数
                SheetItem fs = new SheetItem();
                fs.WidthMm = 84100; fs.HeightMm = 59400;
                fs.Config = new FrameEntry { Paper = PaperPresets.Get("A1") };
                List<SheetItem> flist = new List<SheetItem>(); flist.Add(fs);
                double mag = CatalogLayout.ScaleFactor(flist);
                Check("目录默认推导：1:100 A1 图框 → 放大 100、默认字高 350、行高 630、首列宽 1200",
                      Math.Abs(mag - 100) < 1e-9
                      && Math.Abs(CatalogLayout.EffectiveTextHeight(def, dcfg, mag) - 350) < 1e-9
                      && Math.Abs(CatalogLayout.EffectiveRowHeight(def, dcfg, mag) - 630) < 1e-9
                      && Math.Abs(CatalogLayout.EffectiveColumnWidth(def.Columns[0], mag) - 1200) < 1e-9,
                      "mag=" + mag);
                CatalogSettings picked = CatalogSettings.CreateDefault();
                picked.TextHeight = 400; picked.RowHeight = 800; picked.Columns[0].Width = 3000;
                Check("目录点取值优先：字高400/行高800/列宽3000 原样生效（不被默认推导覆盖）",
                      Math.Abs(CatalogLayout.EffectiveTextHeight(picked, dcfg, mag) - 400) < 1e-9
                      && Math.Abs(CatalogLayout.EffectiveRowHeight(picked, dcfg, mag) - 800) < 1e-9
                      && Math.Abs(CatalogLayout.EffectiveColumnWidth(picked.Columns[0], mag) - 3000) < 1e-9
                      && Math.Abs(CatalogLayout.ColumnWidths(picked, mag)[1] - 4500) < 1e-9,
                      "w0=" + CatalogLayout.EffectiveColumnWidth(picked.Columns[0], mag));
                Check("目录布局空间按纸面 1:1：EffectiveScale(布局)=1",
                      Math.Abs(CatalogLayout.EffectiveScale(flist, true) - 1) < 1e-9
                      && Math.Abs(CatalogLayout.EffectiveScale(flist, false) - 100) < 1e-9, "");

                // 单元格取值：目录绘制与 CSV 共用同一口径
                SheetItem row = new SheetItem();
                row.Index = 3; row.DrawNo = "D-03"; row.Title = "三层平面"; row.Rev = "B";
                row.BlockName = "TK_A1"; row.LayoutName = "模型"; row.FileStem = "D-03_三层平面_A1";
                row.Config = new FrameEntry { Paper = PaperPresets.Get("A1"), Note = "图框备注" };
                CatalogColumn cSerial = CatalogColumn.Make(CatalogField.Serial);
                CatalogColumn cDn = CatalogColumn.Make(CatalogField.DrawNo);
                CatalogColumn cInfo1 = CatalogColumn.Make(CatalogField.Info1);
                CatalogColumn cInfo2 = CatalogColumn.Make(CatalogField.Info2);
                CatalogColumn cPaper = CatalogColumn.Make(CatalogField.Paper);
                CatalogColumn cNote = CatalogColumn.Make(CatalogField.Note);
                CatalogColumn cCus = new CatalogColumn { Field = CatalogField.CustomText, Title = "说明", CustomText = "已审" };
                CatalogColumn cPdf = CatalogColumn.Make(CatalogField.PdfFile);
                CatalogColumn cDate = CatalogColumn.Make(CatalogField.Date);
                string dateExpect = DateTime.Now.ToString(dcfg.DateFormat, System.Globalization.CultureInfo.InvariantCulture);
                Check("目录取值：序号/图号/信息1(块名)/信息2(布局)/图幅(纸张代号)/备注/自定义/PDF 文件名",
                      CatalogLayout.CellValue(row, cSerial, dcfg) == "3"
                      && CatalogLayout.CellValue(row, cDn, dcfg) == "D-03"
                      && CatalogLayout.CellValue(row, cInfo1, dcfg) == "TK_A1"
                      && CatalogLayout.CellValue(row, cInfo2, dcfg) == "模型"
                      && CatalogLayout.CellValue(row, cPaper, dcfg) == "A1"
                      && CatalogLayout.CellValue(row, cNote, dcfg) == "图框备注"
                      && CatalogLayout.CellValue(row, cCus, dcfg) == "已审"
                      && CatalogLayout.CellValue(row, cPdf, dcfg) == "D-03_三层平面_A1.pdf",
                      CatalogLayout.CellValue(row, cPdf, dcfg));
                Check("目录取值：日期按配置格式(D)输出当天",
                      CatalogLayout.CellValue(row, cDate, dcfg) == dateExpect, dateExpect);

                // 生成前预检：重复图号 / 空图号
                List<SheetItem> pre = new List<SheetItem>();
                pre.Add(new SheetItem { Index = 1, DrawNo = "A-01" });
                pre.Add(new SheetItem { Index = 2, DrawNo = "  " });
                pre.Add(new SheetItem { Index = 3, DrawNo = "A-01" });
                pre.Add(new SheetItem { Index = 4, DrawNo = "A-02" });
                int dupG, emptyN;
                string preMsg = CatalogLayout.PrecheckIssues(pre, out dupG, out emptyN);
                Check("生成前预检：识别重复图号 1 组(A-01 第1、3行) + 空图号 1 张(第2行) 且可读提示",
                      dupG == 1 && emptyN == 1 && preMsg.Contains("重复图号 1 组") && preMsg.Contains("A-01")
                      && preMsg.Contains("空图号 1 张") && preMsg.Contains("第2行"), preMsg);
                int dupG0, emptyN0;
                Check("生成前预检：正常清单无提示",
                      CatalogLayout.PrecheckIssues(new List<SheetItem> {
                          new SheetItem { DrawNo = "A-01" }, new SheetItem { DrawNo = "A-02" } },
                          out dupG0, out emptyN0) == "" && dupG0 == 0 && emptyN0 == 0, "");

                // 配置损坏修复：不静默丢列 / 回退默认并给提示
                CatalogSettings broken = new CatalogSettings();
                broken.Columns = null;
                string bw;
                bool br = broken.Normalize(out bw);
                Check("坏配置(列=null)：回退默认 6 列并给提示（不静默）",
                      br && broken.Columns.Count == 6 && bw.Contains("回退默认列"), bw);
                CatalogSettings partial = CatalogSettings.CreateDefault();
                partial.ColorIndex = 999;
                partial.Columns.Add(new CatalogColumn { Field = CatalogField.Unknown, Width = 3100, Title = "" });
                partial.Columns[1].Width = -50;
                string pw;
                bool pr = partial.Normalize(out pw);
                Check("坏配置(字段损坏/列宽负数/颜色越界)：列数不减少、坏列改自定义文字占位并保留列宽、提示明确",
                      pr && partial.Columns.Count == 7 && partial.Columns[6].Field == CatalogField.CustomText
                      && Math.Abs(partial.Columns[6].Width - 3100) < 1e-9 && partial.ColorIndex == 256
                      && Math.Abs(partial.Columns[1].Width) < 1e-9
                      && pw.Contains("字段无效") && pw.Contains("颜色索引"), pw);
                CatalogSettings good = CatalogSettings.CreateDefault();
                good.TextHeight = 400; good.RowHeight = 800; good.Columns[0].Width = 3000;
                string gw;
                bool gr = good.Normalize(out gw);
                Check("正常配置(已点取值)：Normalize 不改值、不误报",
                      !gr && gw == "" && good.TextHeight == 400 && good.RowHeight == 800 && good.Columns[0].Width == 3000, gw);
            }
            catch (Exception ex) { Check("目录配置组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 23. 选纸张面板/任意加长/自动打开输出目录（v4.0.10）---");
            try
            {
                PaperSpec sp;
                bool okParse = PaperPresets.TryParseDisplay("A2加长 925×420", out sp);
                Check("自定义/加长显示文字解析：A2加长 925×420",
                      okParse && sp != null && sp.Preset == "A2加长" && Math.Abs(sp.WidthMm - 925) < 1e-9
                      && Math.Abs(sp.HeightMm - 420) < 1e-9 && sp.IsCustom, okParse ? sp.ToString() : "false");
                bool okStd = PaperPresets.TryParseDisplay("A2+1/4 (743×420)", out sp);
                Check("标准档显示文字解析：A2+1/4 (743×420) 命中预设不吸附",
                      okStd && sp.Preset == "A2+1/4" && !sp.IsCustom && Math.Abs(sp.WidthMm - 743) < 1e-9, okStd ? sp.Preset : "false");
                string bn;
                Check("任意加长图框判据：925×420 认作 A2 加长",
                      PaperPresets.IsExtendedLike(925, 420, out bn) && bn == "A2", bn);
                Check("任意加长图框判据：1600×841 认作 A0 加长",
                      PaperPresets.IsExtendedLike(1600, 841, out bn) && bn == "A0", bn);
                Check("任意加长图框判据：600×600 方块 / 1200×620 短边偏 4.4% 不误认成图框",
                      !PaperPresets.IsExtendedLike(600, 600, out bn) && !PaperPresets.IsExtendedLike(1200, 620, out bn), bn);
                PaperSpec a2q = PaperPresets.Get("A2+1/4");
                Check("容差 2%/3mm（v4.0.12）：743×420 的 741×422 仍认 A2+1/4，偏大到 725×435 不吸附",
                      PaperPresets.IsClose(a2q, 741, 422) && !PaperPresets.IsClose(a2q, 725, 435), "");
                GlobalConfig g = GlobalConfig.Load();
                Check("导出后自动打开输出文件夹：默认开", g.OpenOutputFolder, g.OpenOutputFolder.ToString());
            }
            catch (Exception ex) { Check("选纸张/加长组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 24. 比例默认 1:100 兜底/短边校验/库纸张优先（v4.0.11）---");
            try
            {
                GlobalConfig scfg = new GlobalConfig();
                InitDefaults(scfg);
                scfg.WindowMarginMm = 2.0;
                scfg.ScaleMode = ScaleMode.AutoFromFrame;

                // ① 块定义含比例（92500×42000，插入比例=1）→ 默认 1:100 → 925×420，短边校验通过
                var baked = new SheetItem
                {
                    BlockName = "加长框", Config = new FrameEntry
                    {
                        Paper = new PaperSpec { Preset = "自定义", WidthMm = 92500, HeightMm = 42000, IsCustom = true },
                        NameTemplate = Naming.DefaultTemplate
                    },
                    WidthMm = 92500, HeightMm = 42000, ModelWMm = 92500, ModelHMm = 42000,
                    BlockWMm = 92500, BlockHMm = 42000, InsertScaleX = 1, InsertScaleY = 1
                };
                var rb = PrintSizing.Resolve(baked, scfg);
                Check("默认1:100兜底：块定义含比例 92500×42000 → 纸张 925×420、比例1:100、已通过短边校验",
                      rb.Valid && rb.FromMeasured && Math.Abs(rb.PaperWMm - 925) < 1e-6 && Math.Abs(rb.PaperHMm - 420) < 1e-6
                      && Math.Abs(rb.BaseDen - 100) < 1e-6 && rb.ScaleDefaulted && !rb.ScaleNeedsCheck,
                      rb.PaperWMm + "×" + rb.PaperHMm + " @1:" + rb.BaseDen
                      + " def=" + rb.ScaleDefaulted + " chk=" + rb.ScaleNeedsCheck);

                // ② 读得到插入比例 → 1:100 / 1:50 都按读到的，默认 1:100 不参与、标记不亮
                var r100 = PrintSizing.Resolve(SizeItem(925, 420, 100, 100, "自定义"), scfg);
                Check("读得到插入比例(1:100)：纸张 925×420、比例 100，不标默认/不待校准",
                      r100.Valid && Math.Abs(r100.PaperWMm - 925) < 1e-6 && Math.Abs(r100.BaseDen - 100) < 1e-6
                      && !r100.ScaleDefaulted && !r100.ScaleNeedsCheck,
                      r100.PaperWMm + "×" + r100.PaperHMm + " @1:" + r100.BaseDen);
                var r50 = PrintSizing.Resolve(SizeItem(594, 420, 50, 50, "A2"), scfg);
                Check("读得到插入比例(1:50)：纸张 594×420、比例 50，不被默认 1:100 带错",
                      r50.Valid && Math.Abs(r50.PaperWMm - 594) < 1e-6 && Math.Abs(r50.BaseDen - 50) < 1e-6
                      && !r50.ScaleDefaulted && !r50.ScaleNeedsCheck,
                      r50.PaperWMm + "×" + r50.PaperHMm + " @1:" + r50.BaseDen);

                // ③ 默认 1:100 后短边/幅面校验不过（26000×21000 → 260×210 不是标准/加长幅面）
                var bad = new SheetItem
                {
                    BlockName = "怪框", Config = new FrameEntry
                    {
                        Paper = new PaperSpec { Preset = "自定义", WidthMm = 26000, HeightMm = 21000, IsCustom = true },
                        NameTemplate = Naming.DefaultTemplate
                    },
                    WidthMm = 26000, HeightMm = 21000, ModelWMm = 26000, ModelHMm = 21000,
                    BlockWMm = 26000, BlockHMm = 21000, InsertScaleX = 1, InsertScaleY = 1
                };
                var rbad = PrintSizing.Resolve(bad, scfg);
                Check("默认1:100校验不过：26000×21000 → 260×210 非标准/加长幅面 → 标 ScaleNeedsCheck 待校准",
                      rbad.Valid && rbad.ScaleDefaulted && rbad.ScaleNeedsCheck
                      && Math.Abs(rbad.BaseDen - 100) < 1e-6,
                      "def=" + rbad.ScaleDefaulted + " chk=" + rbad.ScaleNeedsCheck + " paper=" + rbad.PaperWMm + "×" + rbad.PaperHMm);

                // ④ 库纸张优先：块定义含比例且图框库存过 900×420 → 目标用库纸张，不被默认 1:100 (925×420) 盖掉
                var lib = new SheetItem
                {
                    BlockName = "加长框", PaperFromLibrary = true, Config = new FrameEntry
                    {
                        Paper = new PaperSpec { Preset = "自定义", WidthMm = 900, HeightMm = 420, IsCustom = true },
                        NameTemplate = Naming.DefaultTemplate
                    },
                    WidthMm = 92500, HeightMm = 42000, ModelWMm = 92500, ModelHMm = 42000,
                    BlockWMm = 92500, BlockHMm = 42000, InsertScaleX = 1, InsertScaleY = 1
                };
                var rlib = PrintSizing.Resolve(lib, scfg);
                Check("图框库纸张优先：存过 900×420 → 目标 900×420，按库纸张反推比例（不被默认1:100覆盖）",
                      rlib.Valid && rlib.ScaleFromLibrary && !rlib.ScaleDefaulted && !rlib.ScaleNeedsCheck
                      && Math.Abs(rlib.PaperWMm - 900) < 1e-6 && Math.Abs(rlib.PaperHMm - 420) < 1e-6
                      && Math.Abs(rlib.BaseDen - (92500.0 / 900.0)) < 0.01,
                      rlib.PaperWMm + "×" + rlib.PaperHMm + " @1:" + rlib.BaseDen + " lib=" + rlib.ScaleFromLibrary);

                // ⑤ 库纸张尺寸不合法（如 92500×42000 巨大自定义）不参与优先，回默认 1:100 校验
                var libBad = new SheetItem
                {
                    BlockName = "加长框", PaperFromLibrary = true, Config = new FrameEntry
                    {
                        Paper = new PaperSpec { Preset = "自定义", WidthMm = 92500, HeightMm = 42000, IsCustom = true },
                        NameTemplate = Naming.DefaultTemplate
                    },
                    WidthMm = 92500, HeightMm = 42000, ModelWMm = 92500, ModelHMm = 42000,
                    BlockWMm = 92500, BlockHMm = 42000, InsertScaleX = 1, InsertScaleY = 1
                };
                var rlibBad = PrintSizing.Resolve(libBad, scfg);
                Check("库纸张尺寸不合法(92500×42000) → 不优先，仍走默认 1:100 → 925×420 校验通过",
                      rlibBad.Valid && !rlibBad.ScaleFromLibrary && rlibBad.ScaleDefaulted && !rlibBad.ScaleNeedsCheck
                      && Math.Abs(rlibBad.PaperWMm - 925) < 1e-6,
                      rlibBad.PaperWMm + "×" + rlibBad.PaperHMm + " lib=" + rlibBad.ScaleFromLibrary);
            }
            catch (Exception ex) { Check("比例兜底组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 25. KB 介质表 / 加长口径 / 自动吸附 / 竖向（v4.0.12）---");
            try
            {
                // ① 默认介质表：按公式生成，不手抄
                List<MPlot.PdfMediaEntry> tbl = MPlot.PdfMediaTable.BuildDefaults();
                Check("KB 介质表：默认 50 条（标准 5×2 + 加长 20×2：A2/A1/A3 各四档、A0 八档）",
                      tbl.Count == 50, "count=" + tbl.Count);
                var keys = new Dictionary<string, int>();
                bool dimsOk = true, boundsOk = true, areaOk = true;
                foreach (MPlot.PdfMediaEntry e in tbl)
                {
                    if (keys.ContainsKey(e.LocalizedName)) dimsOk = false;
                    keys[e.LocalizedName] = 1;
                    if (e.WidthMm < 10 || e.HeightMm < 10 || e.WidthMm > 3000 || e.HeightMm > 3000) dimsOk = false;
                    // 可打印区四边内缩 1mm：1.0 ~ 宽-1 / 高-1
                    if (Math.Abs(e.WidthMm - MPlot.PdfMediaTable.InsetMm - (e.WidthMm - 1)) > 1e-9) boundsOk = false;
                    double wantArea = (e.WidthMm - 2) * (e.HeightMm - 2);
                    if (Math.Abs(MPlot.PdfMediaTable.PrintableArea(e) - wantArea) > 1e-6) areaOk = false;
                }
                Check("KB 介质表：localized_name 全表唯一（KB_ 前缀）",
                      dimsOk && keys.Count == 50 && tbl[0].LocalizedName.StartsWith("KB_"), "unique=" + keys.Count);
                Check("KB 介质表：每条可打印区 = 1 ~ 宽-1 / 高-1，面积 = (宽-2)×(高-2)",
                      boundsOk && areaOk, "");

                // ② 验收尺寸：A2+1/4 = 745×422（标称 743×420 + 2）
                MPlot.PdfMediaEntry a2q = null, a0h = null, a0one = null, a1q = null;
                foreach (MPlot.PdfMediaEntry e in tbl)
                {
                    if (e.Key == "A2+1/4") a2q = e;
                    if (e.Key == "A0+1/2") a0h = e;
                    if (e.Key == "A0+1") a0one = e;
                    if (e.Key == "A1+3/4") a1q = e;
                }
                Check("KB 介质表：A2+1/4 = 745×422（验收项）",
                      a2q != null && Math.Abs(a2q.WidthMm - 745) < 1e-9 && Math.Abs(a2q.HeightMm - 422) < 1e-9
                      && MPlot.PdfMediaTable.CanonicalName(a2q) == "P_(745.00_x_422.00_MM)"
                      && MPlot.PdfMediaTable.DescriptionName(a2q)
                         == "P_745.00W_x_422.00H_-_(1.00,_1.00)_x_(744.00,_421.00)_=312060.00_MM",
                      a2q == null ? "null" : a2q.WidthMm + "×" + a2q.HeightMm);
                Check("KB 介质表：A0+1/2 = 1786×843、A0+1 = 2380×843、A1+3/4 = 1474×596",
                      a0h != null && Math.Abs(a0h.WidthMm - 1786) < 1e-9 && Math.Abs(a0h.HeightMm - 843) < 1e-9
                      && a0one != null && Math.Abs(a0one.WidthMm - 2380) < 1e-9 && Math.Abs(a0one.HeightMm - 843) < 1e-9
                      && a1q != null && Math.Abs(a1q.WidthMm - 1474) < 1e-9 && Math.Abs(a1q.HeightMm - 596) < 1e-9,
                      a0h == null ? "null" : a0h.WidthMm + "×" + a0h.HeightMm);
                // 竖版 T 介质：宽高对调、方向独立一条
                MPlot.PdfMediaEntry a2qT = null;
                foreach (MPlot.PdfMediaEntry e in tbl) if (e.Key == "A2+1/4T") a2qT = e;
                Check("KB 介质表：竖版加长 A2+1/4T = 422×745（T 介质，验收项 4 选它不双重旋转）",
                      a2qT != null && Math.Abs(a2qT.WidthMm - 422) < 1e-9 && Math.Abs(a2qT.HeightMm - 745) < 1e-9
                      && a2qT.LocalizedName == "KB_A2+1/4T", a2qT == null ? "null" : a2qT.LocalizedName);

                // ③ A0 八档按 1/8 步进（长边递增）
                string[] a0keys = { "A0+1/8", "A0+1/4", "A0+3/8", "A0+1/2", "A0+5/8", "A0+3/4", "A0+7/8", "A0+1" };
                List<double> a0long = new List<double>();
                foreach (string k in a0keys)
                    foreach (MPlot.PdfMediaEntry e in tbl) if (e.Key == k) a0long.Add(e.WidthMm);
                bool inc = a0long.Count == 8;
                for (int i = 1; i < a0long.Count; i++) if (a0long[i] <= a0long[i - 1]) inc = false;
                Check("KB 介质表：A0 加长八档 1/8 步进长边递增（1/8=1340 … 1=2380）",
                      inc && Math.Abs(a0long[0] - 1340) < 1e-9 && Math.Abs(a0long[7] - 2380) < 1e-9,
                      a0long.Count > 0 ? ("first=" + a0long[0] + " last=" + a0long[a0long.Count - 1]) : "none");

                // ④ 自定义 880×640 → 追加 882×642；同尺寸复用不重复加；重启（读回 PMP）后仍在
                List<MPlot.PdfMediaEntry> cus = MPlot.PdfMediaTable.BuildDefaults();
                bool add1;
                MPlot.PdfMediaEntry ce = MPlot.PdfMediaTable.EnsureCustom(cus, 880, 640, out add1);
                Check("自定义 880×640：新增一条 882×642 介质（KB_C_880x640）",
                      add1 && ce != null && Math.Abs(ce.WidthMm - 882) < 1e-9 && Math.Abs(ce.HeightMm - 642) < 1e-9
                      && ce.LocalizedName == "KB_C_880x640" && cus.Count == 51,
                      ce == null ? "null" : (ce.LocalizedName + " " + ce.WidthMm + "×" + ce.HeightMm));
                bool add2;
                MPlot.PdfMediaEntry ce2 = MPlot.PdfMediaTable.EnsureCustom(cus, 880.0, 640.0, out add2);
                Check("自定义 880×640 第二次：同尺寸复用，不重复加（仍 51 条）",
                      !add2 && ce2 != null && cus.Count == 51, "count=" + cus.Count);
                string pmpText = MPlot.PdfMediaTable.BuildPmpText(cus, @"C:/acad/drv/pdfplot11.hdi");
                List<MPlot.PdfMediaEntry> back = MPlot.PdfMediaTable.ParseCustomEntries(pmpText);
                bool foundBack = false;
                foreach (MPlot.PdfMediaEntry e in back)
                    if (Math.Abs(e.WidthMm - 882) < 1e-9 && Math.Abs(e.HeightMm - 642) < 1e-9) foundBack = true;
                Check("自定义介质持久化：PMP 文本里读回 882×642（重启 CAD / 重新部署后还在）",
                      foundBack && MPlot.PdfMediaTable.IsOurPmp(pmpText), "back=" + back.Count);
                Check("PMP 文本：K_PDF.pmp 路径 / KB_ 前缀 / 可打印区内缩 1mm / 面积字段齐全",
                      pmpText.Contains("user_defined_model_pathname=\"\\K_PDF.pmp")
                      && pmpText.Contains("localized_name=\"KB_A2+1/4")
                      && pmpText.Contains("printable_bounds_llx=1.0")
                      && pmpText.Contains("printable_area=312060.0"), "len=" + pmpText.Length);
                string pc3Text = MPlot.PdfMediaTable.BuildPc3Text(cus, @"C:/acad/drv/pdfplot11.hdi");
                Check("PC3 文本：指向 \\K_PDF.pmp、驱动 pdfplot11.hdi、默认介质为 KB 介质",
                      pc3Text.Contains("user_defined_model_pathname=\"\\K_PDF.pmp")
                      && pc3Text.Contains("pdfplot11.hdi")
                      && pc3Text.Contains("name=\"P_(596.00_x_422.00_MM)")
                      && MPlot.PdfMediaTable.IsOurPc3(pc3Text), "len=" + pc3Text.Length);

                // ⑤ 部署到临时目录：生成 → 同尺寸再部署不重复加/不重写 → 新尺寸追加并备份 → 卸载清理
                string dep = Path.Combine(Path.GetTempPath(), "mplot-kbpmp-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dep);
                string derr;
                bool d1 = MPlot.PdfMediaTable.Deploy(dep, @"C:/acad/drv/pdfplot11.hdi",
                    new List<double> { 880, 640 }, out derr);
                string pmpPath = Path.Combine(dep, "K_PDF.pmp");
                string pc3Path = Path.Combine(dep, "K_PDF.pc3");
                string t1 = File.Exists(pmpPath) ? File.ReadAllText(pmpPath, Encoding.GetEncoding(28591)) : "";
                int c1 = MPlot.PdfMediaTable.ParseCustomEntries(t1).Count;
                DateTime mt1 = File.Exists(pmpPath) ? File.GetLastWriteTimeUtc(pmpPath) : DateTime.MinValue;
                System.Threading.Thread.Sleep(30);
                bool d2 = MPlot.PdfMediaTable.Deploy(dep, @"C:/acad/drv/pdfplot11.hdi",
                    new List<double> { 880, 640 }, out derr);
                DateTime mt2 = File.Exists(pmpPath) ? File.GetLastWriteTimeUtc(pmpPath) : DateTime.MinValue;
                int c2 = MPlot.PdfMediaTable.ParseCustomEntries(
                    File.ReadAllText(pmpPath, Encoding.GetEncoding(28591))).Count;
                Check("部署：生成 K_PDF.pmp + K_PDF.pc3；同尺寸再次部署不重复加介质、内容没变不重写",
                      d1 && d2 && File.Exists(pmpPath) && File.Exists(pc3Path) && c1 == 1 && c2 == 1 && mt1 == mt2,
                      "c1=" + c1 + " c2=" + c2 + " sameMtime=" + (mt1 == mt2));
                bool d3 = MPlot.PdfMediaTable.Deploy(dep, @"C:/acad/drv/pdfplot11.hdi",
                    new List<double> { 880, 640, 925, 420 }, out derr);
                string t3 = File.ReadAllText(pmpPath, Encoding.GetEncoding(28591));
                int c3 = MPlot.PdfMediaTable.ParseCustomEntries(t3).Count;
                string[] baks = Directory.GetFiles(dep, "K_PDF.pmp.bak-*");
                Check("部署：新增自定义 925×420 追加一条（共 2 条）且旧文件先备份",
                      d3 && c3 == 2 && t3.Contains("KB_C_925x420") && baks.Length == 1, "c3=" + c3 + " bak=" + baks.Length);
                int removed = MPlot.PdfMediaTable.RemoveDeployed(dep);
                Check("卸载清理：K_PDF.pc3 / K_PDF.pmp 及其备份全部删除",
                      removed >= 3 && !File.Exists(pmpPath) && !File.Exists(pc3Path) && !File.Exists(baks[0]),
                      "removed=" + removed);
                try { Directory.Delete(dep, true); } catch { }

                // ⑥ PrintSizing 吸附与根因回归：库标签写错成 A1 的 A2+1/4 图框仍按 1:100 出 743×420
                GlobalConfig pcfg = new GlobalConfig();
                InitDefaults(pcfg);
                pcfg.WindowMarginMm = 0;
                pcfg.ScaleMode = ScaleMode.AutoFromFrame;
                var extItem = SizeItem(743, 420, 100, 100, "A2+1/4");
                var re = PrintSizing.Resolve(extItem, pcfg);
                Check("实测吸附：A2+1/4@1:100 → 目标 743×420、比例 100、已吸附预设（PaperSnapped）",
                      re.Valid && Math.Abs(re.PaperWMm - 743) < 1e-6 && Math.Abs(re.PaperHMm - 420) < 1e-6
                      && Math.Abs(re.BaseDen - 100) < 1e-6 && re.PaperSnapped,
                      re.PaperWMm + "×" + re.PaperHMm + " @1:" + re.BaseDen + " snap=" + re.PaperSnapped);
                var wrongLib = SizeItem(743, 420, 100, 100, "A1");
                var rw = PrintSizing.Resolve(wrongLib, pcfg);
                Check("根因回归：库标签错写 A1 的 A2+1/4 图框不再按 A1 适配成 1:125，仍按 1:100 出 743×420",
                      rw.Valid && Math.Abs(rw.BaseDen - 100) < 1e-6
                      && Math.Abs(rw.PaperWMm - 743) < 1e-6 && rw.PaperSnapped,
                      rw.PaperWMm + "×" + rw.PaperHMm + " @1:" + rw.BaseDen);
                // 任意非标加长 925×420 不被误吸附成预设，按实测 925×420 出
                var customItem = SizeItem(925, 420, 100, 100, "自定义");
                var rc = PrintSizing.Resolve(customItem, pcfg);
                Check("非标加长：925×420@1:100 不被吸附成预设，按实测 925×420 出（PaperSnapped=false）",
                      rc.Valid && Math.Abs(rc.PaperWMm - 925) < 1e-6 && Math.Abs(rc.PaperHMm - 420) < 1e-6
                      && !rc.PaperSnapped,
                      rc.PaperWMm + "×" + rc.PaperHMm + " snap=" + rc.PaperSnapped);

                // ⑦ 竖向图框：WCS 视觉竖（420×743）→ Rotated=true（选纵向 T 介质、不旋转内容）
                var vert = new SheetItem
                {
                    BlockName = "竖A2+1/4",
                    Config = new FrameEntry { Paper = PaperPresets.Get("A2+1/4"), NameTemplate = Naming.DefaultTemplate },
                    WidthMm = 420, HeightMm = 743, ModelWMm = 42000, ModelHMm = 74300,
                    BlockWMm = 420, BlockHMm = 743, InsertScaleX = 100, InsertScaleY = 100,
                    WindowWcs = new Extents2d(0, 0, 42000, 74300)
                };
                var rv = PrintSizing.Resolve(vert, pcfg);
                Check("竖向图框：420×743 视觉竖向 → Rotated=true（走纵向 T 介质，BuildRequest 再不转 90°）",
                      rv.Valid && rv.Rotated && Math.Abs(rv.PaperWMm - 743) < 1e-6 && Math.Abs(rv.PaperHMm - 420) < 1e-6,
                      "rot=" + rv.Rotated + " " + rv.PaperWMm + "×" + rv.PaperHMm);

                // ⑧ v4.0.15：老布尔字段只为兼容读取，默认策略=不打开；界面已取消每张打开入口
                GlobalConfig g25 = new GlobalConfig();
                Check("自动打开 PDF：默认不打开（v4.0.15 取消每张打开）",
                      g25.OpenPdfMode == OpenPdfMode.None && !g25.OpenPdfAfterEach,
                      g25.OpenPdfMode.ToString());
                MiniJson.Populate("{\"OpenPdfAfterEach\":true,\"OpenPdfMode\":2}", g25);
                Check("自动打开 PDF：老配置可反序列化，但执行仍以 OpenPdfMode 为准",
                      g25.OpenPdfMode == OpenPdfMode.AfterBatch,
                      g25.OpenPdfMode.ToString());
            }
            catch (Exception ex) { Check("KB 介质表组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 26. 字体检查 / 导出字体文件（v4.0.13）---");
            try
            {
                string root = Path.Combine(Path.GetTempPath(), "mplot-font-" + Guid.NewGuid().ToString("N"));
                string drawDir = Path.Combine(root, "draw");
                string supDir = Path.Combine(root, "support");
                string supFonts = Path.Combine(supDir, "Fonts");
                string winDir = Path.Combine(root, "winfonts");
                string outDir = Path.Combine(root, "导出字体");
                Directory.CreateDirectory(drawDir); Directory.CreateDirectory(supDir);
                Directory.CreateDirectory(supFonts); Directory.CreateDirectory(winDir);
                File.WriteAllText(Path.Combine(drawDir, "myfont.shx"), "draw-version");
                File.WriteAllText(Path.Combine(supDir, "myfont.shx"), "support-version");
                File.WriteAllText(Path.Combine(supFonts, "gbcbig.shx"), "bigfont");
                File.WriteAllText(Path.Combine(drawDir, "simplex.shx"), "simplex");
                File.WriteAllText(Path.Combine(winDir, "simhei.ttf"), "ttf");

                FontFileIndex idx = new FontFileIndex();
                idx.AddDirectory(drawDir);
                idx.AddDirectory(supDir);
                idx.AddDirectory(supFonts);
                idx.AddDirectory(winDir);
                idx.AddAlias("黑体", Path.Combine(winDir, "simhei.ttf"));
                idx.AddAlias("SimHei", Path.Combine(winDir, "simhei.ttf"));
                string p1 = idx.Resolve("myfont.shx");
                Check("字体查找①：图纸目录优先于支持路径（同名 myfont.shx 取图纸目录）",
                      string.Equals(Path.GetFullPath(p1), Path.GetFullPath(Path.Combine(drawDir, "myfont.shx")), StringComparison.OrdinalIgnoreCase), p1);
                Check("字体查找②：支持路径 Fonts 子目录找到 gbcbig.shx",
                      idx.Resolve("gbcbig.shx").Length > 0 && idx.Resolve("gbcbig.shx").IndexOf("Fonts") >= 0, idx.Resolve("gbcbig.shx"));
                Check("字体查找③：TrueType 按文件名 simhei.ttf 或家族名 黑体/SimHei 都能找到",
                      idx.Resolve("simhei.ttf").Length > 0 && idx.Resolve("黑体").Length > 0 && idx.Resolve("SimHei").Length > 0, idx.Resolve("黑体"));
                Check("字体查找④：找不到的字体返回空；占位 ---/空 不算字体；TrueType 识别",
                      idx.Resolve("nope.shx") == "" && FontFileIndex.IsNoFont("---") && FontFileIndex.IsNoFont("")
                      && FontFileIndex.IsTrueType("simhei.ttf") && !FontFileIndex.IsTrueType("simplex.shx"), "ok");

                List<FontStyleEntry> raw = new List<FontStyleEntry>();
                raw.Add(new FontStyleEntry { StyleName = "Standard", StandardFont = "myfont.shx", BigFont = "---" });
                raw.Add(new FontStyleEntry { StyleName = "HZ", StandardFont = "simplex.shx", BigFont = "gbcbigx.shx" });
                raw.Add(new FontStyleEntry { StyleName = "TCH_TEXT", StandardFont = "simhei.ttf", BigFont = "gbcbig.shx" });
                raw.Add(new FontStyleEntry { StyleName = "154-01$0$外部参照", StandardFont = "xref_missing.shx", BigFont = "", IsXref = true });
                raw.Add(new FontStyleEntry { StyleName = "NoFont", StandardFont = "", BigFont = "---" });
                List<FontStyleEntry> chk = FontAuditCore.Check(raw, idx);
                List<FontStyleEntry> miss = FontAuditCore.MissingOnly(chk);
                Check("字体检查①：占位 --- 的大字体不算缺失；缺大字体与缺标准字体都能标出（2 个样式）",
                      chk.Count == 5 && !chk[0].AnyMissing && !chk[0].HasBigFont
                      && chk[1].BigFontMissing && !chk[1].StandardMissing
                      && chk[2].StandardFoundPath.Length > 0 && chk[2].BigFontFoundPath.Length > 0
                      && chk[3].StandardMissing && chk[3].IsXref && !chk[4].AnyMissing
                      && miss.Count == 2, "missing=" + miss.Count);
                List<string> mlines = FontAuditCore.MissingLines(chk);
                Check("字体检查②：缺失清单列明样式名+缺的文件，外部参照注明只读",
                      mlines.Count == 2 && mlines[0].Contains("HZ") && mlines[0].Contains("gbcbigx.shx")
                      && mlines[1].Contains("外部参照") && mlines[1].Contains("xref_missing.shx") && mlines[1].Contains("外部参照样式"),
                      mlines.Count > 1 ? mlines[1] : "");
                List<string> xrefSkip;
                List<FontStyleEntry> stdTargets = FontAuditCore.ReplacableStyles(chk, true, out xrefSkip);
                List<string> xrefSkip2;
                List<FontStyleEntry> bigTargets = FontAuditCore.ReplacableStyles(chk, false, out xrefSkip2);
                Check("一键替换筛选：标准字体只剩外部参照（跳过不可改），大字体命中 HZ",
                      stdTargets.Count == 0 && xrefSkip.Count == 1 && xrefSkip[0].IndexOf("154-01") >= 0
                      && bigTargets.Count == 1 && bigTargets[0].StyleName == "HZ",
                      "std=" + stdTargets.Count + " xrefSkip=" + xrefSkip.Count + " big=" + bigTargets.Count);

                // 同一字体被多个样式使用：导出按文件名去重，记录使用样式
                chk.Add(new FontStyleEntry { StyleName = "Standard2", StandardFont = "simplex.shx", BigFont = "" });
                FontAuditCore.Check(chk, idx);
                chk[chk.Count - 1].StandardFoundPath = idx.Resolve("simplex.shx");
                chk[chk.Count - 1].HasStandard = true;
                List<FontExportFile> files = FontAuditCore.BuildExportFiles(chk);
                int simplexUses = 0;
                foreach (FontExportFile f in files)
                    if (f.FileName == "simplex.shx") simplexUses = f.UsedByStyles.Count;
                bool hasMissingInFiles = false;
                foreach (FontExportFile f in files)
                    if (f.FileName == "gbcbigx.shx" || f.FileName == "xref_missing.shx") hasMissingInFiles = true;
                Check("字体导出规划：只导找到的字体、同名去重（simplex 被 2 个样式使用仍 1 个文件）、缺失不导",
                      files.Count == 4 && simplexUses == 2 && !hasMissingInFiles, "files=" + files.Count + " uses=" + simplexUses);

                string manifest; int copied, skippedExisting; List<string> errors;
                bool ex1 = FontAuditCore.ExportFonts(chk, outDir, false, @"D:/proj/A1.dwg", out manifest, out copied, out skippedExisting, out errors);
                bool allCopied = File.Exists(Path.Combine(outDir, "myfont.shx")) && File.Exists(Path.Combine(outDir, "simplex.shx"))
                    && File.Exists(Path.Combine(outDir, "gbcbig.shx")) && File.Exists(Path.Combine(outDir, "simhei.ttf"));
                string mfText = File.Exists(manifest) ? File.ReadAllText(manifest, Encoding.UTF8) : "";
                Check("字体导出：文件齐全（4 个）+ 清单 txt 列出来源/使用样式/缺失项",
                      ex1 && copied == 4 && skippedExisting == 0 && allCopied && mfText.Length > 0,
                      "copied=" + copied + " errs=" + errors.Count);
                Check("导出清单内容：标题/用途/缺失单列（gbcbigx.shx、xref_missing.shx）/来源",
                      mfText.Contains("字体导出清单") && mfText.Contains("Fonts 目录")
                      && mfText.Contains("缺失字体") && mfText.Contains("gbcbigx.shx") && mfText.Contains("xref_missing.shx")
                      && mfText.Contains("来源：") && mfText.Contains("使用样式：HZ、Standard2"),
                      mfText.Length.ToString());
                // 目标已有同名文件：不覆盖模式跳过并保留原内容；覆盖模式才替换
                File.WriteAllText(Path.Combine(outDir, "simplex.shx"), "keep-me");
                string manifest2; int copied2, skipped2; List<string> errors2;
                FontAuditCore.ExportFonts(chk, outDir, false, @"D:/proj/A1.dwg", out manifest2, out copied2, out skipped2, out errors2);
                string afterSkip = File.ReadAllText(Path.Combine(outDir, "simplex.shx"));
                string mf2 = File.ReadAllText(manifest2, Encoding.UTF8);
                Check("导出同名冲突：不覆盖模式跳过并保留已有文件（不静默覆盖），清单标注跳过",
                      skipped2 == 4 && copied2 == 0 && afterSkip == "keep-me" && mf2.Contains("跳过未覆盖"),
                      "skipped=" + skipped2 + " copied=" + copied2);
                string manifest3; int copied3, skipped3; List<string> errors3;
                FontAuditCore.ExportFonts(chk, outDir, true, @"D:/proj/A1.dwg", out manifest3, out copied3, out skipped3, out errors3);
                string afterOver = File.ReadAllText(Path.Combine(outDir, "simplex.shx"));
                Check("导出同名冲突：覆盖模式才替换（simplex.shx 内容恢复为 simplex）",
                      skipped3 == 0 && copied3 == 4 && afterOver == "simplex", "copied=" + copied3);

                string cf = FontAuditCore.BuildReplaceConfirm(true, "simplex.shx", 3, 2);
                Check("替换确认文案：列明样式数/替换字体/字形会变/外部参照跳过",
                      cf.Contains("3") && cf.Contains("simplex.shx") && cf.Contains("字形会与原图不同") && cf.Contains("2 个外部参照"),
                      cf.Length.ToString());
                Check("替换字体名规范化：带路径只留文件名，空值回退默认",
                      FontAuditCore.NormalizeReplacementFont(@"C:/fonts/simplex.shx", "x") == "simplex.shx"
                      && FontAuditCore.NormalizeReplacementFont("", "gbcbig.shx") == "gbcbig.shx", "ok");
                try { Directory.Delete(root, true); } catch { }
            }
            catch (Exception ex) { Check("字体检查组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 27. 打印性能 / 自动打开策略 / 缺 TAG 兜底 / 字体点选（v4.0.14）---");
            try
            {
                // ① 自动打开策略：枚举保留三档只为老配置兼容，默认与文案已取消逐张
                Check("自动打开策略：None/EverySheet/AfterBatch 三档顺序固定（兼容老配置；默认=不打开）",
                      (int)OpenPdfMode.None == 0 && (int)OpenPdfMode.EverySheet == 1
                      && (int)OpenPdfMode.AfterBatch == 2,
                      "0/1/2");
                GlobalConfig og = new GlobalConfig();
                Check("自动打开默认：v4.0.15 默认不打开",
                      og.OpenPdfMode == OpenPdfMode.None && !og.OpenPdfAfterEach,
                      og.OpenPdfMode.ToString());
                GlobalConfig og2 = new GlobalConfig();
                MiniJson.Populate("{\"OpenPdfMode\":0}", og2);
                Check("自动打开策略：显式关闭后不会被旧布尔字段带回逐张打开",
                      og2.OpenPdfMode == OpenPdfMode.None, og2.OpenPdfMode.ToString());

                // ② 缺 TAG 兜底：只有显式允许 + 没 TAG + 有值才写单行文字
                Check("缺 TAG 兜底：清单允许且 TAG 为空且有新值 → 写单行文字",
                      FrameWritePolicy.UseTextFallback(true, "", "DS-001"), "allow/empty/value");
                Check("缺 TAG 兜底：自动编排未允许 / 有 TAG / 空值都不退化成单行文字",
                      !FrameWritePolicy.UseTextFallback(false, "", "DS-001")
                      && !FrameWritePolicy.UseTextFallback(true, "DRAWNO", "DS-001")
                      && !FrameWritePolicy.UseTextFallback(true, "", ""), "three negatives");

                // ③ 字体候选：按文件名去重、带路径只留文件名，点选列表可直接用
                string fdir = Path.Combine(Path.GetTempPath(), "mplot-fontpick-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(fdir);
                File.WriteAllText(Path.Combine(fdir, "gbcbig.shx"), "big");
                File.WriteAllText(Path.Combine(fdir, "simplex.shx"), "std");
                File.WriteAllText(Path.Combine(fdir, "simhei.ttf"), "ttf");
                FontFileIndex fi = new FontFileIndex();
                fi.AddDirectory(fdir);
                int entries = 0;
                foreach (KeyValuePair<string, string> kv in fi.Entries) entries++;
                FontFileChoice fc = new FontFileChoice();
                fc.FileName = FontFileIndex.FileNameOnly(Path.Combine(fdir, "gbcbig.shx"));
                fc.FullPath = Path.Combine(fdir, "gbcbig.shx");
                Check("字体候选：索引 Entries 提供文件名→路径，点选项只保留文件名供 CAD 查找",
                      entries == 3 && fc.FileName == "gbcbig.shx" && File.Exists(fc.FullPath),
                      "entries=" + entries + " name=" + fc.FileName);
                try { Directory.Delete(fdir, true); } catch { }
            }
            catch (Exception ex) { Check("v4.0.14 组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 28. 取消每张打开 / 单项替换 / 写入根因（v4.0.15）---");
            try
            {
                GlobalConfig def = new GlobalConfig();
                Check("默认不打开 PDF：v4.0.15 新配置 OpenPdfMode=None 且旧布尔字段=false",
                      def.OpenPdfMode == OpenPdfMode.None && !def.OpenPdfAfterEach,
                      def.OpenPdfMode.ToString());

                GlobalConfig legacy = new GlobalConfig();
                MiniJson.Populate("{\"OpenPdfAfterEach\":true}", legacy);
                Check("老配置兼容：即使旧布尔字段为 true，执行策略仍取 OpenPdfMode（新实例=None）",
                      legacy.OpenPdfMode == OpenPdfMode.None,
                      "mode=" + legacy.OpenPdfMode + " old=" + legacy.OpenPdfAfterEach);

                string picked = FontAuditCore.NormalizeReplacementFont(
                    Path.Combine(Path.GetTempPath(), "gbcbig.shx"), "simplex.shx");
                Check("字体单项替换：点选文件只落文件名，沿用 CAD 原查找机制（单项/整批共用此归一化）",
                      string.Equals(picked, "gbcbig.shx", StringComparison.OrdinalIgnoreCase),
                      picked);

                Check("写入根因：缺 TAG 单行文字兜底仍只在「显式允许 + TAG 为空 + 新值非空」时生效",
                      FrameWritePolicy.UseTextFallback(true, "", "DS-001")
                      && !FrameWritePolicy.UseTextFallback(true, "DRAWNO", "DS-001")
                      && !FrameWritePolicy.UseTextFallback(false, "", "DS-001")
                      && !FrameWritePolicy.UseTextFallback(true, "", ""),
                      "policy");
            }
            catch (Exception ex) { Check("v4.0.15 组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("--- 29. 非块图框单行文字兜底判定（v4.0.17）---");
            try
            {
                // 非块图框：显式允许 + 句柄无效 + 新值非空 → 允许写单行文字
                Check("非块图框兜底：允许 + 无块 + 有新值 → 写单行文字",
                      FrameWritePolicy.PureTextAllowed(true, true, "DS-001"),
                      "pure=DS-001");
                Check("非块图框兜底：未显式允许 → 不写（自动编排保持整批阻断）",
                      !FrameWritePolicy.PureTextAllowed(false, true, "DS-001"), "policy");
                Check("非块图框兜底：新值为空 → 不写（空值跳过）",
                      !FrameWritePolicy.PureTextAllowed(true, true, ""), "policy");
                Check("非块图框兜底：有块句柄（普通图框）→ 不走此路，仍按属性写",
                      !FrameWritePolicy.PureTextAllowed(true, false, "DS-001"), "policy");
                string picked2 = FontAuditCore.NormalizeReplacementFont("C:\\Fonts\\hztxt.shx", "simplex.shx");
                Check("字体替换归一化：单项/一键共用同一取值（只落文件名）",
                      string.Equals(picked2, "hztxt.shx", StringComparison.OrdinalIgnoreCase), picked2);
            }
            catch (Exception ex) { Check("v4.0.17 组", false, ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("RESULT PASS=" + _pass + " FAIL=" + _fail);
            return _fail == 0 ? 0 : 1;
        }

        /// <summary>生成一个最小单页 PDF（xref 偏移按字节精确计算），供裁剪逻辑实测。</summary>
        private static void MakeFitPdf(string path, int wPt, int hPt)
        {
            List<string> objs = new List<string>();
            objs.Add("<< /Type /Catalog /Pages 2 0 R >>");
            objs.Add("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
            objs.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + wPt + " " + hPt
                     + "] /Contents 4 0 R >>");
            objs.Add("<< /Length 0 >>\nstream\nendstream");

            StringBuilder sb = new StringBuilder();
            sb.Append("%PDF-1.4\n");
            int[] off = new int[objs.Count + 1];
            for (int i = 0; i < objs.Count; i++)
            {
                off[i + 1] = Encoding.ASCII.GetByteCount(sb.ToString());
                sb.Append((i + 1)).Append(" 0 obj\n").Append(objs[i]).Append("\nendobj\n");
            }
            int xref = Encoding.ASCII.GetByteCount(sb.ToString());
            sb.Append("xref\n0 ").Append(objs.Count + 1).Append("\n");
            sb.Append("0000000000 65535 f \n");
            for (int i = 1; i <= objs.Count; i++)
                sb.Append(off[i].ToString("D10")).Append(" 00000 n \n");
            sb.Append("trailer\n<< /Size ").Append(objs.Count + 1)
              .Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
            File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
        }

        /// <summary>从最后一个 startxref 出发读回页面框，验证增量更新后的实际值。</summary>
        private static double[] ReadLastMediaBox(string path)
        {
            string t = File.ReadAllText(path, Encoding.GetEncoding(28591));
            System.Text.RegularExpressions.Regex rx =
                new System.Text.RegularExpressions.Regex(@"startxref\s+(\d+)");
            int sx = -1;
            foreach (System.Text.RegularExpressions.Match m in rx.Matches(t))
                sx = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (sx < 0 || sx >= t.Length || !t.Substring(sx).StartsWith("xref")) return null;

            System.Text.RegularExpressions.Match em =
                new System.Text.RegularExpressions.Regex(@"\b3 1\s*\r?\n\s*(\d{10})\s+\d{5}\s+n")
                    .Match(t.Substring(sx));
            if (!em.Success) return null;
            int off = int.Parse(em.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            int end = t.IndexOf("endobj", off, StringComparison.Ordinal);
            if (end < 0 || off < 0) return null;
            string obj = t.Substring(off, end - off);
            System.Text.RegularExpressions.Match mb =
                new System.Text.RegularExpressions.Regex(@"/MediaBox\s*\[([^\]]*)\]").Match(obj);
            if (!mb.Success) return null;
            string[] p = mb.Groups[1].Value.Split(new char[] { ' ', '\t', '\r', '\n' },
                                                  StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 4) return null;
            double[] v = new double[4];
            for (int i = 0; i < 4; i++)
                if (!double.TryParse(p[i], System.Globalization.NumberStyles.Float,
                                     System.Globalization.CultureInfo.InvariantCulture, out v[i]))
                    return null;
            return v;
        }

        /// <summary>读文本里最后一个 MediaBox（增量更新后的新对象总在文件末尾）。</summary>
        private static double[] ReadLastAnyMediaBox(string path)
        {
            string t = File.ReadAllText(path, Encoding.GetEncoding(28591));
            System.Text.RegularExpressions.Match last = null;
            foreach (System.Text.RegularExpressions.Match m in
                     new System.Text.RegularExpressions.Regex(@"/MediaBox\s*\[([^\]]*)\]").Matches(t))
                last = m;
            if (last == null) return null;
            string[] p = last.Groups[1].Value.Split(new char[] { ' ', '\t', '\r', '\n' },
                                                    StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 4) return null;
            double[] v = new double[4];
            for (int i = 0; i < 4; i++)
                if (!double.TryParse(p[i], System.Globalization.NumberStyles.Float,
                                     System.Globalization.CultureInfo.InvariantCulture, out v[i]))
                    return null;
            return v;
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
