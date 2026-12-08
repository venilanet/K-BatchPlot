using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Autodesk.AutoCAD.Runtime;
// 本机 AutoCAD 2014 的 acdbmgd 里也有 Autodesk.AutoCAD.Runtime.Exception，
// 不给 System.Exception 起别名会触发 CS0104；Extents2d 只在这一处用，用别名避免引入整个命名空间。
using Exception = System.Exception;
using Extents2d = Autodesk.AutoCAD.DatabaseServices.Extents2d;
using Autodesk.AutoCAD.Geometry;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

[assembly: ExtensionApplication(typeof(MPlot.Plugin))]
[assembly: CommandClass(typeof(MPlot.Commands))]

namespace MPlot
{
    /// <summary>.bundle 自动加载入口：建配置、挂菜单、提示命令。</summary>
    public sealed class Plugin : IExtensionApplication
    {
        public void Initialize()
        {
            try
            {
                FrameLibrary.EnsureDir();
                if (!File.Exists(FrameLibrary.DefaultPath)) FrameLibrary.CreateDefault().Save();
                if (!File.Exists(GlobalConfig.ConfigPath)) GlobalConfig.Current.Save();

                AcadUtil.EnsureMenuBarVisible();
                bool menu = MenuBuilder.EnsureMenu();

                // 导出前整批预览闸门已撤（2026-11-19）：清单里每行点「预览」已能逐张核对，
                // 导出前再整批渲染是多余的，还拖时间。BatchEngine.PreviewHook 保持未注册
                // （null），导出跳过整批预览、预检通过后直接出图。PrintPreviewForm 与
                // PreviewHook 机制保留，想恢复整批预览时重新注册钩子即可。

                // 有些单位用精简 CUI / 权限受限，Initialize 阶段 COM 菜单接口还没就绪，
                // 首次创建会失败。切图纸时重试一次；再挂一个 Idle 兜底，保证「装完重启就有菜单」。
                // lambda 让编译器自行推断委托类型，避免不同版本委托签名差异导致编译失败。
                AcCore.DocumentManager.DocumentActivated += (s, e) =>
                {
                    try { if (!MenuBuilder.IsMenuCreated && !MenuBuilder.Uninstalled) MenuBuilder.EnsureMenu(); }
                    catch { }
                };
                try
                {
                    EventInfo idle = typeof(AcCore).GetEvent("Idle");
                    MethodInfo onIdle = typeof(Plugin).GetMethod("OnIdle",
                        BindingFlags.NonPublic | BindingFlags.Static);
                    if (idle != null && idle.EventHandlerType != null && onIdle != null)
                    {
                        Delegate h = Delegate.CreateDelegate(idle.EventHandlerType, onIdle);
                        idle.AddEventHandler(null, h);
                    }
                }
                catch (Exception ex) { Logger.Verbose("Idle 事件不可用（不影响命令）：" + ex.Message); }

                Logger.Info("K-批量打印 v1.0.0 已加载；菜单=" + menu);
                AcadUtil.Say("K-批量打印 已加载。MP_FRAME 图框型批打 / MP_GENERAL 通用型批打 / MP_PRINTSET 打印设置。");
                if (!menu)
                    AcadUtil.Say("菜单未自动挂上（不影响功能），输入 MP_MENU 可重建，或直接敲命令。");
            }
            catch (Exception ex)
            {
                Logger.Error("插件初始化异常", ex);
                AcadUtil.Say("K-批量打印 初始化异常：" + ex.Message);
            }
        }

        /// <summary>CAD 空闲后重试挂菜单；已挂上就直接短路，不重复插入；已卸载绝不重建。</summary>
        private static void OnIdle(object sender, EventArgs e)
        {
            try { if (!MenuBuilder.IsMenuCreated && !MenuBuilder.Uninstalled) MenuBuilder.EnsureMenu(); }
            catch { }
        }

        public void Terminate()
        {
            // 进程即将退出，无状态需要释放；菜单保留在 CUI 里，下次启动直接可见。
        }
    }

    /// <summary>菜单里的 4 项 + 1 个重建菜单命令（MP_MENU，不显示在菜单上）。所有入口都可用命令行直接调用。</summary>
    public static class Commands
    {
        // ---------------------------------------------------------------- 对话框工具
        /// <summary>优先用 AutoCAD 的 ShowModalDialog（有正确父窗口），版本差异用反射兜底。</summary>
        public static void ShowForm(Form f)
        {
            f.StartPosition = FormStartPosition.CenterScreen;
            try
            {
                MethodInfo m = typeof(AcApp).GetMethod("ShowModalDialog",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Form) }, null);
                if (m != null) { m.Invoke(null, new object[] { f }); return; }
            }
            catch (Exception ex) { Logger.Verbose("ShowModalDialog 不可用，改用 WinForms：" + ex.Message); }
            f.ShowDialog();
        }

        /// <summary>
        /// AutoCAD .NET API 只能在主线程调用，所以批打同步执行、进度条靠 DoEvents 刷新。
        /// 不 Task.Run / 不 BackgroundWorker —— 那样会在跨线程访问 Database 时直接崩。
        /// 结果窗里点了「重试失败项」或「重新合并」时，在这里循环再跑一轮（只重试失败项 / 只重跑合并），
        /// 直到用户在结果窗里点关闭为止。
        /// </summary>
        public static BatchResult RunWithProgress(string title,
            Func<Action<int, int, string>, Func<bool>, BatchResult> work)
        {
            ProgressForm pf = new ProgressForm(title);
            try
            {
                Func<Action<int, int, string>, Func<bool>, BatchResult> job = work;
                BatchResult r = null;
                while (true)
                {
                    pf.ResetCancel();
                    pf.Show();
                    System.Windows.Forms.Application.DoEvents();
                    Action<int, int, string> prog = delegate(int cur, int total, string msg)
                    {
                        pf.SetProgress(cur, total, msg);
                        System.Windows.Forms.Application.DoEvents();
                    };
                    Func<bool> canceled = delegate { return pf.CancelRequested; };
                    r = job(prog, canceled);
                    pf.Hide();
                    System.Windows.Forms.Application.DoEvents();
                    ResultAction act = ShowResult(r, title);
                    if (act == ResultAction.RetryFailed && r != null && r.Failed > 0)
                    {
                        BatchResult prev = r;
                        job = delegate(Action<int, int, string> p, Func<bool> c)
                        { return BatchEngine.RetrySheets(prev, p, c); };
                        continue;
                    }
                    if (act == ResultAction.Remerge && r != null && r.MergeFailed)
                    {
                        BatchResult prev = r;
                        job = delegate(Action<int, int, string> p, Func<bool> c)
                        { return BatchEngine.RetryMergeOnly(prev, p, c); };
                        continue;
                    }
                    return r;
                }
            }
            finally { pf.Dispose(); }
        }

        private static ResultAction ShowResult(BatchResult r, string title)
        {
            if (r == null) return ResultAction.None;
            try
            {
                using (ResultForm f = new ResultForm(r, title)) { ShowForm(f); return f.Action; }
            }
            catch (Exception ex) { Logger.Warn("结果窗口显示失败：" + ex.Message); return ResultAction.None; }
        }

        /// <summary>需要往 DWG 里插入原生 TABLE 时，先在 CAD 里点一个位置（必须在窗口关闭后）。</summary>
        private static Point3d? AskTablePoint()
        {
            GlobalConfig cfg = GlobalConfig.Current;
            if (!cfg.CatalogTable) return null;
            if (!cfg.TableAskForInsertPoint) return Point3d.Origin;
            AcadUtil.Say("请在图纸上点选「图纸目录表格」的插入位置（回车 = 原点 0,0）");
            return AcadUtil.PickPoint("指定图纸目录表格插入点（回车用原点）: ");
        }

        /// <summary>
        /// 询问用自动扫描还是手动框选。返回 true=手动框选，false=自动扫描，null=用户取消。
        /// 通用型 / 图框型两个入口都先过这里，满足「两种都要能手动框选」。
        /// 记忆化：用户选过一次（且勾了「记住」）后就存进 config，下次直接进，不再打断；
        /// 想换方式，在「打印设置」里把「批打方式」改回「每次询问」即可。
        /// </summary>
        private static bool? AskManualMode()
        {
            // 已记住上次选择：直接进，不弹窗（省一次点击）
            if (GlobalConfig.Current.LastManualMode.HasValue)
                return GlobalConfig.Current.LastManualMode.Value;

            Form f = new Form
            {
                Text = "选择批打方式", Font = new System.Drawing.Font("Microsoft YaHei", 9F),
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false, MaximizeBox = false,
                ClientSize = new System.Drawing.Size(430, 230)
            };
            bool? result = null;
            CheckBox remember = new CheckBox
            {
                Text = "记住我的选择（下次不再问；可在「打印设置」里改回）",
                Checked = true, AutoSize = true,
                Font = new System.Drawing.Font("Microsoft YaHei", 9F)
            };
            FlowLayoutPanel p = new FlowLayoutPanel
            { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill, Padding = new Padding(14) };
            p.Controls.Add(new Label
            {
                Text = "请选择打印范围来源：", AutoSize = true,
                Font = new System.Drawing.Font("Microsoft YaHei", 9F)
            });
            p.Controls.Add(new Label
            {
                Text = "自动扫描：按布局 / 已录入图框批量打印", AutoSize = true,
                Font = new System.Drawing.Font("Microsoft YaHei", 9F), ForeColor = System.Drawing.Color.Gray
            });
            p.Controls.Add(new Label
            {
                Text = "手动框选：在图上连续框选范围，每张一个 PDF", AutoSize = true,
                Font = new System.Drawing.Font("Microsoft YaHei", 9F), ForeColor = System.Drawing.Color.Gray
            });
            p.Controls.Add(remember);
            FlowLayoutPanel b = new FlowLayoutPanel
            { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
            b.Controls.Add(Ui.B("取消", delegate { f.Close(); }, 80));
            b.Controls.Add(Ui.B("手动框选", delegate { result = true; f.Close(); }, 100));
            b.Controls.Add(Ui.B("自动扫描", delegate { result = false; f.Close(); }, 100));
            f.Controls.Add(p); f.Controls.Add(b);
            using (f) ShowForm(f);
            if (result.HasValue && remember.Checked)
            {
                GlobalConfig.Current.LastManualMode = result.Value;
                GlobalConfig.Current.Save();
            }
            return result;
        }

        /// <summary>手动框选批量打印的公共流程（通用型 / 图框型共用）。</summary>
        private static void RunManualPick(string title)
        {
            using (ManualPickForm f = new ManualPickForm())
            {
                ShowForm(f);
                if (!f.PrintRequested) return;
                System.Collections.Generic.List<ManualPickItem> picks = f.Items;
                PaperSpec paper = f.Paper;
                RunWithProgress(title, delegate(Action<int, int, string> p, Func<bool> c)
                {
                    return BatchEngine.RunManualBatch(picks, paper, p, c);
                });
            }
        }

        // ================================================================ 1 批打到文件 (通用型)
        [CommandMethod("MP_GENERAL")]
        public static void General()
        {
            try
            {
                bool? manual = AskManualMode();
                if (manual == null) return;
                if (manual.Value) { RunManualPick("批打到文件 (通用型) · 手动框选"); return; }
                Point3d? pt = AskTablePoint();
                RunWithProgress("批打到文件 (通用型)", delegate(Action<int, int, string> p, Func<bool> c)
                {
                    return BatchEngine.RunGeneralBatch(p, c, pt);
                });
            }
            catch (Exception ex) { Logger.Error("通用型批打失败", ex); MessageBox.Show("通用型批打失败：" + ex.Message); }
        }

        /// <summary>
        /// 图框型：让用户框选要打印的图框范围（可连续框多个）。直接回车 = 不框选，扫描全图。
        /// 复刻参考插件「执行命令后选择要打印的图框」。
        /// </summary>
        private static List<Extents2d> PickFrameRegions()
        {
            List<Extents2d> regions = new List<Extents2d>();
            try
            {
                AcadUtil.Say("图框型：框选要打印的图框范围\n"
                    + "  · 依次点「第一角点 → 第二角点」框一个范围\n"
                    + "  · 框完一个可继续框下一个，扫描后命中的图框会在图上高亮\n"
                    + "  · 全部框完按回车；直接回车 = 不框选、扫描全图");
                List<Extents2d> got = AcadUtil.PickRegionsWcs(
                    "框选图框范围 · 第一角点（回车=扫描全图）: ",
                    "框选下一范围 · 第一角点（回车结束）: ", true);
                if (got != null) regions.AddRange(got);
            }
            catch (Exception ex) { Logger.Verbose("框选图框范围已结束：" + ex.Message); }
            return regions;
        }

        // ================================================================ 2 批打到文件 (图框型) ★核心
        [CommandMethod("MP_FRAME")]
        public static void Frame()
        {
            try
            {
                bool? manual = AskManualMode();
                if (manual == null) return;
                if (manual.Value) { RunManualPick("批打到文件 (图框型) · 手动框选"); return; }

                FrameLibrary lib = FrameLibrary.Load();

                // ★ 一键直达（2026-12）：图框库已经有有效条目时，不再先开三标签页管理窗口，
                // 直接扫描出清单，省一次穿过大窗口。用户仍可在清单里点「管理图框库」回去调整。
                // 库为空（首次使用 / 全删光）才引导先录入。
                if (lib == null || lib.Active.Count() == 0)
                {
                    // 零配置兜底：新手不用先搞懂块名/Tag，直接「快速出图」——
                    // 用一个通配「*」图框 + 矩形兜底 + 纸张自动识别，把全图所有图框块扫出来，
                    // 图号图名读不到就用「图01/图02」兜底。想精细控制再进图框库录入。
                    DialogResult quick = MessageBox.Show(
                        "还没录入任何图框。\n\n"
                        + "【是】快速出图：自动把图上所有图框按张打成 PDF（图号图名读不到会自动编「图01、图02…」）。\n"
                        + "【否】先录入图框：以后能精确控制纸张、命名、图号图名位置。\n\n"
                        + "提示：两种方式随时都能在图框库里补录、切换。",
                        "K-批量打印", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (quick == DialogResult.Cancel) return;

                    if (quick == DialogResult.Yes)
                    {
                        // 注入一个通配「*」的通用图框配置（仅本次，不落盘），直接扫描
                        FrameEntry any = new FrameEntry
                        {
                            BlockName = "*",
                            Paper = PaperPresets.Get("A1"),
                            Priority = 1,
                            NameTemplate = Naming.DefaultTemplate,
                            Note = "零配置通用图框（自动识别，图号图名读不到时用「图01…」兜底）"
                        };
                        lib.Frames.Add(any);
                        RunFrameScanAndConfirm(lib);
                        return;
                    }

                    // 用户选择先录入：走原来的图框库管理窗口
                    bool startBatch = false, catalogOnly = false;
                    using (FrameLibraryForm f = new FrameLibraryForm(lib ?? new FrameLibrary()))
                    {
                        ShowForm(f);
                        startBatch = f.StartBatchRequested;
                        catalogOnly = f.CatalogOnlyRequested;
                        lib = f.Library;
                    }
                    if (!startBatch && !catalogOnly) return;
                    lib.Renumber();
                    lib.Save();
                    if (catalogOnly) { GenerateCatalogOnly(lib); return; }
                    RunFrameScanAndConfirm(lib);
                    return;
                }

                // 库已配置：直接扫描，让用户先看清单；如需调整图框库再点清单里的「管理图框库」
                lib.Save();
                RunFrameScanAndConfirm(lib);
            }
            catch (Exception ex) { Logger.Error("图框型批打失败", ex); MessageBox.Show("图框型批打失败：" + ex.Message); }
        }

        /// <summary>图框型核心后半段：框选范围 → 扫描 → 可编辑清单确认 → 打印。库已就绪时直接调用。</summary>
        private static void RunFrameScanAndConfirm(FrameLibrary lib)
        {
            // ---- 复刻参考插件图框型：框选范围 → 扫描范围内图框 → 可编辑清单确认 → 打印 ----
            List<Extents2d> regions = PickFrameRegions();
            var acDoc = AcCore.DocumentManager.MdiActiveDocument;
            if (acDoc == null) return;
            // 扫描没有进度条（大图第一次扫描要全图读一次文字），命令行先报一声、扫完再报用时，
            // 免得用户以为卡死了反复点。
            AcadUtil.Say("正在扫描图框…");
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            ScanResult scan = FrameScanner.ScanInRegions(acDoc.Database, lib, GlobalConfig.Current, regions);
            AcadUtil.Say("扫描完成，共 " + scan.Sheets.Count + " 张，用时 " + sw.Elapsed.TotalSeconds.ToString("0.0") + " 秒。");
            // 高亮命中的图框：框选后让用户一眼看到圈住了哪些，而不是只能看命令行数字（复刻 MSteel）。
            try
            {
                var hitIds = scan.Sheets.Where(x => !x.BlockId.IsNull).Select(x => x.BlockId).ToList();
                if (hitIds.Count > 0) AcadUtil.HighlightObjects(hitIds);
            }
            catch { }
            if (scan.Warnings.Count > 0)
                Logger.Warn("图框扫描提示：" + string.Join("；", scan.Warnings.ToArray()));
            if (scan.Sheets.Count == 0)
            {
                // 扫描不到图框也不直接走人：给用户开空白清单的机会，清单里点「点选图框」逐个加入。
                DialogResult r = MessageBox.Show("没有找到可打印的图框。\n请确认：①已录入图框信息；②框选范围内确有图框；③或直接回车扫描全图。\n\n要打开空白清单、手动点选图框吗？",
                                "K-批量打印", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
                // 落空清单继续走：用户可在清单里点「点选图框」逐个加入
            }

            List<SheetItem> confirmed;
            using (FrameBatchForm ff = new FrameBatchForm(scan.Sheets, lib))
            {
                ShowForm(ff);
                if (!ff.Confirmed) return;
                confirmed = ff.Items;
            }

            Point3d? pt = AskTablePoint();
            RunWithProgress("批打到文件 (图框型)", delegate(Action<int, int, string> p, Func<bool> c)
            {
                return BatchEngine.RunConfirmedSheets(confirmed, pt, p, c);
            });
        }

        /// <summary>「生成图纸目录」按钮：只扫描/排序/出目录，不打印 PDF。</summary>
        private static void GenerateCatalogOnly(FrameLibrary lib)
        {
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { MessageBox.Show("请先打开一张 DWG"); return; }
            GlobalConfig cfg = GlobalConfig.Current;
            ScanResult scan = FrameScanner.Scan(doc.Database, lib, cfg);
            string dir = cfg.EffectiveOutputDir(doc.Name);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string csv = Path.Combine(dir, string.IsNullOrWhiteSpace(cfg.CatalogCsvName) ? "图纸目录.csv" : cfg.CatalogCsvName);
            bool ok = Catalog.WriteCsv(scan.Sheets, csv);
            string msg = "扫描到 " + scan.Sheets.Count + " 张图纸\r\n目录：" + csv + (ok ? "（已生成）" : "（生成失败）");
            if (cfg.CatalogTable)
            {
                Point3d? pt = AskTablePoint();
                string err;
                bool t = Catalog.CreateTable(scan.Sheets, pt ?? Point3d.Origin, cfg, out err);
                msg += "\r\nDWG 内表格：" + (t ? "已生成" : "失败 " + err);
            }
            if (scan.UnmatchedBlockNames.Count > 0)
                msg += "\r\n\r\n未录入的图框块：" + string.Join("、", scan.UnmatchedBlockNames.ToArray());
            MessageBox.Show(msg, "生成图纸目录", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ================================================================ 3 打印设置
        [CommandMethod("MP_PRINTSET")]
        public static void PrintSettings()
        {
            try { using (SettingsForm f = new SettingsForm()) ShowForm(f); }
            catch (Exception ex) { Logger.Error("打印设置窗口失败", ex); }
        }

        // ================================================================ 附：重建菜单
        [CommandMethod("MP_MENU")]
        public static void RebuildMenu()
        {
            if (MenuBuilder.Uninstalled)
            {
                MessageBox.Show("本会话已一键卸载，菜单不再重建。\r\n如需恢复使用，请重新运行一键安装并重启 CAD。",
                                "K-批量打印", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            bool ok = MenuBuilder.RebuildMenu();
            MessageBox.Show(ok ? "菜单已重建：" + MenuBuilder.MenuTitle
                               : "菜单创建失败，可直接输入 MP_GENERAL / MP_FRAME / MP_PRINTSET 使用。",
                            "K-批量打印", MessageBoxButtons.OK,
                            ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        // ================================================================ 附：一键卸载
        [CommandMethod("MP_UNINSTALL")]
        public static void Uninstall()
        {
            try
            {
                DialogResult r = MessageBox.Show(
                    "确定要一键卸载「K-批量打印」吗？\n\n"
                    + "将执行：移除顶部菜单；停用自动加载（下次启动 CAD 不再加载）；\n"
                    + "清理受信任位置；按需加载注册表项只清理属于本插件的；主程序 DLL 安排在下次开机时删除。\n"
                    + "图框库、设置与日志（%APPDATA%\\MPlot）会保留，重装后可继续用。\n"
                    + "本次 CAD 会话里命令仍可用，关闭 CAD 后彻底生效。",
                    "一键卸载 K-批量打印", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (r != DialogResult.Yes) return;
                string report = Uninstaller.Uninstall();
                MessageBox.Show(report, "一键卸载 K-批量打印", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { Logger.Error("一键卸载失败", ex); }
        }
    }
}
