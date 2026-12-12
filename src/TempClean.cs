using System;
using System.Collections.Generic;
using System.IO;

namespace MPlot
{
    /// <summary>
    /// 临时文件清理。MSteel 帮助文档里写明：临时文件堆积会让打印越来越慢，
    /// 而且系统盘被占满后 DWG To PDF 会直接失败（写出 0 字节 PDF）。
    ///
    /// 清理范围严格限定在「本插件自己建的目录/前缀」：
    ///   %TEMP%\MPlotPrintPreview\preview_*.pdf   （预览）
    ///   %TEMP%\MPlotThumbs\...                    （缩略图缓存）
    ///   %TEMP%\MPlotTask_*\                       （单次批打任务的临时页）
    /// 绝不按通配符删 %TEMP% 下的其它文件。
    /// </summary>
    public static class TempClean
    {
        /// <summary>文件/目录多久算「旧」，超过就清。7 天：足够用户复盘上周的预览，又不至于堆到占满盘。</summary>
        private const int KeepDays = 7;
        /// <summary>预览 PDF 最多留多少个（按修改时间留最新的）。</summary>
        private const int KeepPreviewFiles = 40;

        public static void RunAll()
        {
            Safe(CleanPreview);
            Safe(CleanThumbs);
            Safe(CleanTaskDirs);
        }

        private static void Safe(Action a)
        {
            try { a(); }
            catch (Exception ex) { Logger.Verbose("临时文件清理失败（不影响批打）：" + ex.Message); }
        }

        /// <summary>清理预览 PDF：先按「超过 7 天」删，再按数量只留最新 40 个。</summary>
        private static void CleanPreview()
        {
            string dir = Path.Combine(Path.GetTempPath(), "MPlotPrintPreview");
            if (!Directory.Exists(dir)) return;

            DateTime limit = DateTime.Now.AddDays(-KeepDays);
            List<FileInfo> all = new List<FileInfo>();
            foreach (string f in Directory.GetFiles(dir, "preview_*.pdf"))
            {
                FileInfo fi = null;
                try { fi = new FileInfo(f); } catch { }
                if (fi == null || !fi.Exists) continue;
                // 正在被阅读器打开的预览文件删不掉，这是正常的，跳过就好
                if (fi.LastWriteTime < limit) { TryDeleteFile(f); continue; }
                all.Add(fi);
            }

            if (all.Count <= KeepPreviewFiles) return;
            all.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTime.CompareTo(a.LastWriteTime); });
            for (int i = KeepPreviewFiles; i < all.Count; i++) TryDeleteFile(all[i].FullName);
        }

        /// <summary>缩略图缓存：只按时间清，不按数量（清单里每行都要用，删多了会重算变慢）。</summary>
        private static void CleanThumbs()
        {
            string dir = Path.Combine(Path.GetTempPath(), "MPlotThumbs");
            if (!Directory.Exists(dir)) return;
            DateTime limit = DateTime.Now.AddDays(-KeepDays);
            foreach (string f in Directory.GetFiles(dir))
            {
                try { if (File.GetLastWriteTime(f) < limit) TryDeleteFile(f); }
                catch { }
            }
        }

        /// <summary>单次任务的临时页目录：MPlotTask_ 前缀 + 超过 7 天。任务失败/异常退出的残留就靠这里收。</summary>
        private static void CleanTaskDirs()
        {
            string root = Path.GetTempPath();
            DateTime limit = DateTime.Now.AddDays(-KeepDays);
            foreach (string d in Directory.GetDirectories(root, "MPlotTask_*"))
            {
                try
                {
                    DirectoryInfo di = new DirectoryInfo(d);
                    if (di.LastWriteTime < limit) di.Delete(true);
                }
                catch { }
            }
            // GS 的响应文件如果进程被强杀会残留，一并清（同名规则：mplot_gs_*.rsp）
            foreach (string f in Directory.GetFiles(root, "mplot_gs_*.rsp"))
            {
                try { if (File.GetLastWriteTime(f) < limit) TryDeleteFile(f); }
                catch { }
            }
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { }
        }
    }
}
