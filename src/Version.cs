namespace MPlot
{
    /// <summary>
    /// ★ 第三批「单一版本号来源」（审计 P2）：
    /// 程序集版本、PackageContents 的 AppVersion、启动提示、关于窗口全部读这里，
    /// 不再各处写死（旧版本是程序集 1.0.0.0 / AppVersion 1.0.0 / 启动日志 v1.0.0 /
    /// CHANGELOG v2026.12.12-overlay-merge 四处不一致）。
    /// 改版本号只改这一处，然后同步 Properties\AssemblyInfo.cs 与 Bundle\PackageContents.xml。
    /// </summary>
    public static class AppVersion
    {
        /// <summary>语义化版本号：三批审计改造（不再打错图 / 不再丢文件 / 简单易用）完成后升到 3.0.0。</summary>
        public const string Version = "3.0.0";

        /// <summary>发布日期（发布前手动更新）。</summary>
        public const string BuildDate = "2026-12-12";

        /// <summary>短版本，如 v3.0.0。</summary>
        public static string Text { get { return "v" + Version; } }

        /// <summary>完整显示名，如「K-批量打印 v3.0.0（2026-12-12）」。</summary>
        public static string Full { get { return "K-批量打印 " + Text + "（" + BuildDate + "）"; } }
    }
}
