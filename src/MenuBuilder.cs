using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace MPlot
{
    public sealed class MenuItemDef
    {
        public string Label { get; set; }
        public string Command { get; set; }
        public MenuItemDef(string label, string command) { Label = label; Command = command; }
    }

    /// <summary>
    /// 顶部菜单栏「K-批量打印」：既有批打 / 图框库 / 设置 / 卸载入口保持；
    /// 自动编排菜单项受单独配置开关控制，关闭时既有菜单结构不变。
    ///
    /// 旧版是「批打到文件 (通用型) / 批打到文件 (图框型) / 打印设置 / 一键卸载」四项，
    /// 第一次用的人得先做选择题（我该点哪个？），与「最简单、最直观」的最高原则冲突。
    /// 现在唯一入口是「批打 PDF」= MP_BATCH：直接扫描全图 → 确认清单 → 导出。
    /// MP_FRAME（框选范围）/ MP_GENERAL（通用型）命令仍然保留，只是不再占菜单位，
    /// 需要时从清单的「高级」入口或命令行调用。
    ///
    /// 为什么用 COM 的 dynamic 而不是生成 CUIX：
    ///   1) 老批打工具就是往当前菜单组 Add PopupMenu + InsertInMenuBar，行为一致；
    ///   2) 不需要引用 AcCui.dll，也不需要随包带一个二进制 .cuix，避开 AutoCAD 版本差异；
    ///   3) dynamic 走 IDispatch 后期绑定，Interop 类型库版本换了也不会编译失败。
    /// 菜单若因权限/精简 CUI 配置创建失败，命令仍可直接在命令行调用（MP_MENU 可重建菜单）。
    /// </summary>
    public static class MenuBuilder
    {
        public const string MenuTitle = "K-批量打印";

        public static MenuItemDef[] Items
        {
            get
            {
                // ★ v3.6.7：菜单顺序固定为 批打 PDF / 图框库 / 打印设置 / 自动编排 / 一键卸载。
                //   自动编排继续受独立开关 EnableAutoArrange 控制；关掉时只剩前三项 + 卸载，
                //   既有菜单结构与顺序不变。
                List<MenuItemDef> items = new List<MenuItemDef> {
                    new MenuItemDef("批打 PDF", "MP_BATCH"),
                    // ★ 第四轮：图框库原来只藏在清单右键里，用户以为没有这个功能。菜单给常驻入口。
                    new MenuItemDef("图框库", "MP_LIBRARY"),
                    new MenuItemDef("打印设置", "MP_PRINTSET"),
                    // ★ v4.0.13：字体是出图前的事，紧挨打印设置放，用户找得到。
                    // ★ v4.0.14：按反馈把「导出字体文件」从主菜单移除；仍在字体检查窗口里保留按钮，
                    //   命令行 MP_FONTEXPORT 也可用，避免污染批打菜单。
                    new MenuItemDef("字体检查", "MP_FONTCHECK")
                };
                // 自动编排紧跟字体/导出之后（v4.0.13 菜单顺序：批打 PDF、图框库、打印设置、
                // 字体检查、导出字体文件、自动编排、[自动套图框]、一键卸载），两者都受独立开关控制。
                try { if (GlobalConfig.Current.EnableAutoArrange) items.Add(new MenuItemDef("自动编排", "KB_AutoArrange")); }
                catch { /* 配置异常时只隐藏新增菜单，不影响既有菜单。 */ }
                // V2：自动套图框受独立开关 EnableAutoFrame 控制；关闭时菜单结构不变。
                try { if (MPlot.AutoFrame.Core.AutoFrameConfig.Current.Enabled) items.Add(new MenuItemDef("自动套图框", "KB_AutoFrame")); }
                catch { }
                items.Add(new MenuItemDef("一键卸载…", "MP_UNINSTALL"));
                return items.ToArray();
            }
        }

        /// <summary>菜单上不显示、但仍然可用的命令（清单「高级」入口 / 命令行）。</summary>
        public static readonly MenuItemDef[] HiddenCommands = {
            new MenuItemDef("批打到文件 · 框选范围（图框型）", "MP_FRAME"),
            new MenuItemDef("批打到文件 · 按布局（通用型）",   "MP_GENERAL"),
            new MenuItemDef("导出字体文件", "MP_FONTEXPORT"),
            new MenuItemDef("版本自检（查当前加载的 DLL 版本/路径）", "MP_VERSION"),
            new MenuItemDef("重建菜单",                       "MP_MENU")
        };

        private static bool _ok;

        public static bool IsMenuCreated { get { return _ok; } }

        /// <summary>本会话已一键卸载：Idle/切图/MP_MENU 都不再重建菜单。
        /// 只屏蔽本次 CAD 会话；下次启动 CAD 时是新进程，标志归零（若 .bundle 还在则正常加载）。</summary>
        private static bool _uninstalled;

        // 磁盘已卸载标志（%APPDATA%\MPlot\uninstalled.flag）：MP_UNINSTALL 写盘，
        // 一键安装时安装器删掉。光靠内存标志不够——重启 CAD 是新进程，标志归零，
        // 若 .bundle 改名失败（Program Files 非提权）插件仍会加载、菜单又建回来。
        // 磁盘标志让重启后的插件也认得「已卸载」，菜单绝不重建，并顺手把 CUI 里
        // 残留的菜单摘掉。只读一次（首次访问 Uninstalled / EnsureMenu 时）。
        private static bool _diskFlagChecked;
        private static bool _flagCleanupDone;

        private static string UninstalledFlagPath()
        {
            try { return Path.Combine(FrameLibrary.EnsureDir(), "uninstalled.flag"); }
            catch { return ""; }
        }

        /// <summary>写磁盘已卸载标志（尽力而为，写失败不报错）。</summary>
        public static void SetUninstalledFlag()
        {
            try
            {
                string p = UninstalledFlagPath();
                if (!string.IsNullOrEmpty(p))
                    File.WriteAllText(p, "uninstalled " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        new UTF8Encoding(false));
            }
            catch { }
        }

        private static void ReadDiskFlagOnce()
        {
            if (_diskFlagChecked) return;
            _diskFlagChecked = true;
            string p = UninstalledFlagPath();
            if (!string.IsNullOrEmpty(p))
            {
                try { if (File.Exists(p)) _uninstalled = true; } catch { }
            }
        }

        public static bool Uninstalled
        {
            get
            {
                ReadDiskFlagOnce();
                return _uninstalled;
            }
        }

        /// <summary>一键卸载时调用：记下本会话已卸载，并把菜单已创建标志清掉。</summary>
        public static void MarkUninstalled()
        {
            _uninstalled = true;
            _ok = false;
            SetUninstalledFlag();
        }

        public static bool EnsureMenu()
        {
            if (_ok) return true;
            if (Uninstalled)
            {
                // 已卸载：绝不重建；顺手把 CUI 里残留的菜单摘掉（只做一次），
                // 否则 CUI 记住的菜单在重启后还会出现。
                if (!_flagCleanupDone)
                {
                    _flagCleanupDone = true;
                    try { RemoveMenu(); } catch { }
                }
                return false;
            }
            try
            {
                AcadUtil.EnsureMenuBarVisible();

                dynamic acad = AcApp.AcadApplication;      // COM AcadApplication
                dynamic bar = acad.MenuBar;

                // 菜单可能已经挂在菜单栏上（CUI 会记住它）。但绝不能因为「已存在」就跳过：
                // 旧版本写入的宏是 ^C^C_MP_FRAME，在 AutoCAD 2014 + 天正下会被当成整串
                // 命令名报「未知命令」。所以每次启动都要用当前代码重建条目、刷新宏，
                // 只在「不在菜单栏」时才插入，避免每开一张图多一个菜单。
                bool inMenuBar = false;
                ForEachComItem((object)bar, delegate(object o)
                {
                    dynamic pop = o;
                    if (SameTitle((string)pop.Name)) inMenuBar = true;
                });

                // 天正会额外加载自己的菜单组，别盲用 Item(0)：先按名字找 ACAD 主组。
                dynamic group = null;
                ForEachComItem((object)acad.MenuGroups, delegate(object o)
                {
                    dynamic g = o;
                    if (group == null && string.Equals((string)g.Name, "ACAD", StringComparison.OrdinalIgnoreCase))
                        group = o;
                });
                if (group == null) group = acad.MenuGroups.Item(0);
                dynamic menus = group.Menus;

                // 同组里可能已有同名 PopupMenu（上次插入过但没挂上菜单栏）
                dynamic newPop = null;
                ForEachComItem((object)menus, delegate(object o)
                {
                    dynamic p = o;
                    if (newPop == null && SameTitle((string)p.Name)) newPop = o;
                });
                if (newPop == null) newPop = menus.Add(MenuTitle);

                // 清掉旧条目再按清单重建，保证旧的错误宏一条不残留。
                // COM 集合索引可能是 0-based 也可能是 1-based，两套都试。
                try
                {
                    int n = (int)newPop.Count;
                    if (ClearItems(newPop, n, 1)) { }
                    else ClearItems(newPop, n, 0);
                }
                catch { }

                // ★ 关键修复：菜单宏绝不能带 ^C^C_ 前缀。
                // AutoCAD 2014 + 天正里，通过 COM 写进去的宏若含 ^C^C_，
                // CAD 会把整串当成命令名，点击就报「未知命令 ^C^C_MP_FRAME」（实测截图）。
                // 直接写纯命令名（末尾空格用于提交），点菜单 = 命令行敲 MP_FRAME。
                for (int i = 0; i < Items.Length; i++)
                    newPop.AddMenuItem(i + 1, Items[i].Label, Items[i].Command + " ");

                if (!inMenuBar) newPop.InsertInMenuBar(bar.Count + 1);
                _ok = true;
                Logger.Info("菜单栏已挂载：" + MenuTitle);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn("菜单栏自动创建失败（命令仍可直接输入）：" + ex.Message);
                return false;
            }
        }

        /// <summary>按指定基准删除 PopupMenu 的全部条目；成功返回 true，索引不兼容返回 false。</summary>
        private static bool ClearItems(dynamic pop, int count, int baseIndex)
        {
            try
            {
                for (int k = count - 1; k >= 0; k--) pop.Item(k + baseIndex).Delete();
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// COM 集合的 Item 索引在不同 AutoCAD / 天正版本里可能是 0-based 也可能是 1-based。
        /// 两套都试一遍：原来只要第一次 Item 抛异常，整个查找就被 catch 吞掉，
        /// 结果要么重复插入菜单、要么找不到 ACAD 主菜单组。
        /// </summary>
        // 形参必须是 object 而不是 dynamic：dynamic 形参会让整个调用变成动态调度，
        // C# 5 下 lambda/匿名方法不能作为动态调度的实参（CS1977，真编译时抓到）。
        private static void ForEachComItem(object collectionObject, Action<object> action)
        {
            dynamic collection = collectionObject;
            for (int b = 0; b <= 1; b++)
            {
                try
                {
                    int count = (int)collection.Count;
                    for (int i = 0; i < count; i++) action((object)collection.Item(i + b));
                    return;
                }
                catch { /* 换另一套索引基准重试 */ }
            }
        }

        private static bool SameTitle(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            string a = s.Replace("&", "").Replace(" ", "");
            string b = MenuTitle.Replace(" ", "");
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>手动重建菜单（辅助功能里可用；命令行 MP_MENU 也能调）。</summary>
        public static bool RebuildMenu()
        {
            _ok = false;
            return EnsureMenu();
        }

        /// <summary>
        /// 一键卸载时从菜单栏与 ACAD 菜单组里彻底移除本插件的弹出菜单。
        /// 先找对象、再统一删除，避免边遍历边删导致 COM 集合索引错位。
        /// </summary>
        public static bool RemoveMenu()
        {
            try
            {
                dynamic acad = AcApp.AcadApplication;
                dynamic bar = acad.MenuBar;

                object barPop = null;
                ForEachComItem((object)bar, delegate(object o)
                {
                    try { if (barPop == null && SameTitle((string)((dynamic)o).Name)) barPop = o; } catch { }
                });
                if (barPop != null)
                {
                    try { ((dynamic)barPop).RemoveFromMenuBar(); } catch { }
                }

                dynamic group = null;
                ForEachComItem((object)acad.MenuGroups, delegate(object o)
                {
                    dynamic g = o;
                    if (group == null && string.Equals((string)g.Name, "ACAD", StringComparison.OrdinalIgnoreCase))
                        group = o;
                });
                if (group == null) group = acad.MenuGroups.Item(0);
                dynamic menus = group.Menus;

                object menuPop = null;
                ForEachComItem((object)menus, delegate(object o)
                {
                    try { if (menuPop == null && SameTitle((string)((dynamic)o).Name)) menuPop = o; } catch { }
                });
                if (menuPop != null)
                {
                    try { ((dynamic)menuPop).Delete(); } catch { }
                }

                _ok = false;
                Logger.Info("菜单栏已移除：" + MenuTitle);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn("菜单栏移除失败：" + ex.Message);
                return false;
            }
        }

        public static string CommandListText()
        {
            List<string> lines = new List<string>();
            foreach (MenuItemDef d in Items) lines.Add("  " + d.Label.PadRight(24) + " → " + d.Command);
            lines.Add("  —— 以下不在菜单上，需要时直接敲命令 ——");
            foreach (MenuItemDef d in HiddenCommands) lines.Add("  " + d.Label.PadRight(24) + " → " + d.Command);
            return string.Join(Environment.NewLine, lines.ToArray());
        }
    }
}
