using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Autodesk.AutoCAD.Runtime;
// 本机 AutoCAD 2014 的 acdbmgd 里也有 Autodesk.AutoCAD.Runtime.Exception，
// 不给 System.Exception 起别名会触发 CS0104；Extents2d 只在这一处用，用别名避免引入整个命名空间。
using Exception = System.Exception;
using Extents2d = Autodesk.AutoCAD.DatabaseServices.Extents2d;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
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
                // ★ P0-3：文件存在但损坏时，Load 会把坏文件改名保留并给出原因，
                //   这里必须弹窗告知——旧实现静默回落默认库，用户下次保存就把原数据覆盖没了。
                if (!File.Exists(FrameLibrary.DefaultPath)) FrameLibrary.CreateDefault().Save();
                if (!File.Exists(GlobalConfig.ConfigPath)) GlobalConfig.Current.Save();
                string loadErr = "";
                try { FrameLibrary lib0 = FrameLibrary.Load(); loadErr = FrameLibrary.LastLoadError ?? ""; } catch { }
                if (string.IsNullOrEmpty(loadErr))
                {
                    try { GlobalConfig cfg0 = GlobalConfig.Load(); loadErr = GlobalConfig.LastLoadError ?? ""; } catch { }
                }
                if (!string.IsNullOrEmpty(loadErr))
                {
                    Logger.Warn("配置/图框库损坏提示：" + loadErr);
                    try { Ui.Warn(loadErr); } catch { }
                }

                AcadUtil.EnsureMenuBarVisible();
                bool menu = MenuBuilder.EnsureMenu();

                // 导出前整批预览闸门已撤（2026-11-19）：清单里每行点「预览」已能逐张核对，
                // 导出前再整批渲染是多余的，还拖时间。
                // ★ 2026-12-12 审计 P0-9 / P0-14：整批预览窗与图片预览窗已彻底删除
                //   （旧预览用图片介质、只比宽高比，与导出必然可能脱节；生成期间还能重入点确认）。
                //   清单行「预览」直接出 PDF（复用真实导出链路），预览所见 = 导出所得。
                // ★ 第三批：连 BatchEngine 里的预览闸门代码与 PreviewBeforePrint 配置一起删掉
                //   （用户改不了、UI 从不注册，纯死开关）。预览只剩清单行「预览」一条路。

                // 有些单位用精简 CUI / 权限受限，Initialize 阶段 COM 菜单接口还没就绪，
                // 首次创建会失败。切图纸时重试一次；再挂一个 Idle 兜底，保证「装完重启就有菜单」。
                // lambda 让编译器自行推断委托类型，避免不同版本委托签名差异导致编译失败。
                AcCore.DocumentManager.DocumentActivated += (s, e) =>
                {
                    try
                    {
                        // ★ 切文档 = 上一张图的临时编号必须作废（Transient 标记是按文档记的）
                        SheetOrderOverlay.Clear();
                        AcadUtil.ClearHighlight();
                        // ★ 第四轮：非模态清单留在别的图纸上会导出错图，切走即失效关窗。
                        if (Commands.HasModelessBatch && !Commands.BatchDocValid())
                        {
                            Commands.CloseBatchForm();
                            try { AcadUtil.Say("已切换图纸，原来的批打清单已自动关闭，请在新图纸上重新点「批打 PDF」。"); } catch { }
                        }
                        if (!MenuBuilder.IsMenuCreated && !MenuBuilder.Uninstalled) MenuBuilder.EnsureMenu();
                    }
                    catch { }
                };
                // ★ 一次性迁移：清理旧版本真写进图纸的编号标记（审计 P0-4）。
                //   新版用 Transient 不写库，但老用户图纸里可能已经存了红框和数字。
                try { SheetOrderOverlay.PurgeLegacyMarks(); } catch { }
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

                Logger.Info(AppVersion.Full + " 已加载；菜单=" + menu);
                // ★ 第三批：只教一个入口。旧的「图框型 / 通用型」两个入口会让第一次用的人先做选择题。
                AcadUtil.Say(AppVersion.Full + " 已加载。点菜单「批打 PDF」即可出图（命令 MP_BATCH）。");
                if (!menu)
                    AcadUtil.Say("菜单未自动挂上（不影响功能），输入 MP_MENU 可重建，或直接敲 MP_BATCH。");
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

        // ---------------------------------------------------------------- 非模态清单（第四轮）
        // 用户要求：清单打开后 CAD 能自由缩放平移、窗口能拖动/最小化，且不关清单。
        // AutoCAD 2014 提供 Application.ShowModelessDialog；反射调用，缺失时退回 Form.Show。
        private static FrameBatchForm _modelessBatch;
        private static Autodesk.AutoCAD.ApplicationServices.Document _batchDoc;

        public static void ShowModelessForm(Form f)
        {
            f.StartPosition = FormStartPosition.CenterScreen;
            bool shown = false;
            try
            {
                MethodInfo m = typeof(AcApp).GetMethod("ShowModelessDialog",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Form) }, null);
                if (m != null) { m.Invoke(null, new object[] { f }); shown = true; }
            }
            catch (Exception ex) { Logger.Verbose("ShowModelessDialog 不可用，改用 WinForms：" + ex.Message); }

            // ★ 第十一轮：不再「显示完就撒手」。
            //   真机问题：在 AutoCAD「打印 / 打印预览」状态下点批打，任务栏明明有窗口，
            //   点它却顶不出来。CAD 的预览窗会抢前台，ShowModelessDialog 建的窗口也可能
            //   落到屏幕可视区之外，两种都表现为「窗口不存在」。
            ForceFormVisible(f, !shown);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_SHOWWINDOW = 0x0040;

        /// <summary>
        /// 让一个非模态窗口真正出现在用户眼前：出屏就搬回来、最小化就还原、
        /// 然后置顶抢前台再取消置顶。最后把位置 / 可见状态写日志，下次一眼可查。
        /// </summary>
        internal static void ForceFormVisible(Form f, bool needShow)
        {
            if (f == null) return;
            try
            {
                if (needShow && !f.Visible) f.Show();

                System.Drawing.Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
                System.Drawing.Rectangle b = f.Bounds;
                bool offScreen = b.Right <= wa.Left || b.Left >= wa.Right
                                 || b.Bottom <= wa.Top || b.Top >= wa.Bottom;
                if (offScreen || b.Width < 120 || b.Height < 120)
                {
                    Logger.Info("清单窗口不在可视区或尺寸异常（" + b + "），改到屏幕中央。");
                    int w = b.Width < 120 ? 1120 : b.Width;
                    int h = b.Height < 120 ? 700 : b.Height;
                    f.StartPosition = FormStartPosition.Manual;
                    f.Size = new System.Drawing.Size(w, h);
                    f.Location = new System.Drawing.Point(
                        wa.Left + Math.Max(0, (wa.Width - w) / 2),
                        wa.Top + Math.Max(0, (wa.Height - h) / 2));
                }
                if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;

                f.BringToFront();
                f.Activate();
                // 置顶再取消：打印预览窗会抢前台，这一下能把我们的窗口顶上来。
                try
                {
                    SetWindowPos(f.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_SHOWWINDOW);
                    SetWindowPos(f.Handle, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE);
                }
                catch (Exception exTop) { Logger.Verbose("置顶失败：" + exTop.Message); }

                Logger.Info("清单窗口已请求置前：位置=" + f.Bounds + " 可见=" + f.Visible
                    + " 状态=" + f.WindowState);
            }
            catch (Exception ex)
            {
                Logger.Warn("清单窗口置前失败（窗口可能已创建但不可见）：" + ex.ToString());
            }
        }

        /// <summary>清单对应的图纸是否仍是当前图纸（切图/关图后清单必须失效）。</summary>
        internal static bool HasModelessBatch { get { return _modelessBatch != null; } }

        internal static bool BatchDocValid()
        {
            if (_batchDoc == null) return false;
            try
            {
                Autodesk.AutoCAD.ApplicationServices.Document cur =
                    AcCore.DocumentManager.MdiActiveDocument;
                return cur != null && cur == _batchDoc;
            }
            catch { return false; }
        }

        /// <summary>★ v4.0.13：自动编排写入图框属性后，若同一张图的批打清单还开着，提示清单数据可能过期。</summary>
        internal static void NotifyExternalFrameWrite(Autodesk.AutoCAD.ApplicationServices.Document doc)
        {
            try
            {
                if (_modelessBatch == null || _batchDoc == null || doc == null) return;
                if (!object.ReferenceEquals(_batchDoc, doc)) return;
                if (_modelessBatch.IsDisposed) return;
                _modelessBatch.NotifyExternalFrameWrite();
            }
            catch { }
        }

        internal static void CloseBatchForm()
        {
            FrameBatchForm f = _modelessBatch;
            _modelessBatch = null;
            try { if (f != null) f.Close(); } catch { }
            try { SheetOrderOverlay.Clear(); } catch { }
            try { AcadUtil.ClearHighlight(); } catch { }
        }

        /// <summary>
        /// 非模态清单点「导出 PDF」后的真正执行体。
        /// 注意：Editor.GetPoint（目录表格插入点）必须在 DocumentLock 之外调用；
        /// 真正改图/出图的批次才放进 using(DocumentLock)；进度窗与结果窗在锁外显示。
        /// </summary>
        private static void DoModelessConfirm(FrameBatchForm form, List<SheetItem> confirmed)
        {
            try
            {
                if (!BatchDocValid())
                {
                    Ui.Warn("这张清单对应的图纸已关闭或切换，请重新点「批打 PDF」。");
                    CloseBatchForm();
                    return;
                }
                form.SetBusy(true);
                ApplyMergeOptions(form.MergePdf, form.MergedFileName);
                bool tableCancelled = false;
                Point3d? pt = null;
                try { pt = AskTablePoint(out tableCancelled); }
                catch (Exception exPoint)
                {
                    // 非模态窗口回调里 Editor.GetPoint 在部分 CAD 版本会报 eInvalidContext。
                    // 这里不让它打断整批导出：退回原点并说清楚，用户可在设置里关掉「询问插入点」。
                    Logger.Warn("非模态下取目录表格插入点失败，改用原点：" + exPoint.Message);
                    AcadUtil.Say("无法在浮动清单里取表格插入点，已用原点 (0,0)；要指定位置请在打印设置里关掉「询问插入点」。");
                    pt = Point3d.Origin;
                }
                if (tableCancelled)
                {
                    // ★ 第十三轮：Esc 取消只取消这一次导出，清单必须留着让人改完再点。
                    //   旧版直接 return，而 SetBusy(true) 已经禁用了全部按钮 —— 窗口变成死的，
                    //   用户只能关掉重开。这里把 busy 复位，清单原样保留。
                    AcadUtil.Say("已按 Esc 取消本次导出，清单保留；改完可再点「导出 PDF」。");
                    try { form.SetBusy(false); } catch { }
                    return;
                }
                Autodesk.AutoCAD.ApplicationServices.Document doc = _batchDoc;
                RunWithProgress("批打到文件 (图框型)", delegate(Action<int, int, string> p, Func<bool> c)
                {
                    using (doc.LockDocument())
                        return BatchEngine.RunConfirmedSheets(confirmed, pt, p, c);
                });
            }
            catch (Exception ex)
            {
                Logger.Error("非模态清单导出失败", ex);
                MessageBox.Show("导出失败：" + ex.Message, "K-批量打印", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                try { form.SetBusy(false); } catch { }
                CloseBatchForm();
            }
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
                bool openedOut = false;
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
                    // ★ 第十三轮（检查报告 P2-8）：每一轮（含「重试失败项」「重新合并」）都要在文档锁内跑。
                    //   旧版只有第一次导出外面套了 using(LockDocument())，重试那轮在锁外写文件/改设置，
                    //   在部分 CAD 版本会报 eLockViolation 或静默失败。同一线程嵌套加锁是允许的。
                    Autodesk.AutoCAD.ApplicationServices.Document jobDoc =
                        AcCore.DocumentManager.MdiActiveDocument;
                    if (jobDoc != null) { using (jobDoc.LockDocument()) { r = job(prog, canceled); } }
                    else r = job(prog, canceled);
                    // ★ v4.0.10：导出成功后自动打开输出文件夹（设置里可关）；重试轮不重复弹。
                    if (!openedOut && r != null && r.Success > 0 && GlobalConfig.Current.OpenOutputFolder)
                    {
                        openedOut = true;
                        OpenOutputFolderQuiet(r.OutputDir);
                    }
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

        /// <summary>v4.0.10：导出完成后用资源管理器打开输出目录；失败只记日志，绝不影响导出结果。</summary>
        internal static void OpenOutputFolderQuiet(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) return;
                System.Diagnostics.ProcessStartInfo psi =
                    new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + dir + "\"");
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
                Logger.Info("导出完成：已自动打开输出文件夹 " + dir);
            }
            catch (Exception ex) { Logger.Verbose("自动打开输出文件夹失败（忽略）：" + ex.Message); }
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

        /// <summary>需要往 DWG 里生成目录（普通直线+文字）时，先在 CAD 里点一个左上角位置（必须在窗口关闭后）。</summary>
        /// <summary>
        /// 把导出确认页（图框型清单 / 手动框选清单）上的合并选项写回配置。
        /// 必须在用户点了确认之后才写；取消时设置不动。写回后保存，下次打开确认页仍显示上次的选择。
        /// </summary>
        private static void ApplyMergeOptions(bool merge, string mergedName)
        {
            GlobalConfig cfg = GlobalConfig.Current;
            cfg.MergePdf = merge;
            cfg.MergedFileName = Naming.NormalizeMergedFileName(mergedName);
            try { cfg.Save(); }
            catch (Exception ex) { Logger.Warn("保存合并 PDF 设置失败（本次导出仍生效）：" + ex.Message); }
        }

        /// <summary>
        /// 需要往 DWG 里生成图面目录（普通直线+文字，非 Table）时，先点一个左上角位置（必须在窗口关闭后）。
        /// ★ Esc = 取消整批导出 / 取消生成目录（审计 P0-15）：旧实现把 Esc 和回车都当原点继续导出，拦不住。
        /// </summary>
        private static Point3d? AskTablePoint(out bool cancelled)
        {
            cancelled = false;
            GlobalConfig cfg = GlobalConfig.Current;
            if (!cfg.CatalogTable) return null;
            if (!cfg.TableAskForInsertPoint) return Point3d.Origin;
            AcadUtil.Say("请在图纸上点取「图纸目录」左上角插入位置（直线+文字逐格绘制；回车 = 原点 0,0；Esc = 取消）");
            return AcadUtil.PickPointEx("指定图纸目录左上角插入点（回车用原点，Esc 取消）: ", out cancelled);
        }

        private static Point3d? AskTablePoint()
        {
            bool ignored;
            return AskTablePoint(out ignored);
        }

        /// <summary>手动框选批量打印的公共流程（图框库窗口「手动框选」按钮调用）。</summary>
        internal static void RunManualPick(string title)
        {
            SheetOrderOverlay.Clear();   // 上一轮编号先擦掉，避免跟本次框选混在一起
            using (ManualPickForm f = new ManualPickForm())
            {
                ShowForm(f);
                if (!f.PrintRequested) return;
                System.Collections.Generic.List<ManualPickItem> picks = f.Items;
                PaperSpec paper = f.Paper;
                ApplyMergeOptions(f.MergePdf, f.MergedFileName);
                RunWithProgress(title, delegate(Action<int, int, string> p, Func<bool> c)
                {
                    return BatchEngine.RunManualBatch(picks, paper, p, c);
                });
            }
        }

        // ================================================================ 0 批打 PDF（★唯一需要记住的入口）
        /// <summary>
        /// ★ 主按钮（2026-12-12 第二轮按用户习惯返工）：
        ///   点「批打 PDF」→ **先选图框**（点选/框选，选中对象原生高亮；v3.3.1 起选择阶段不画编号）
        ///   → 回车后只扫描框内图框 → 扫描完成才画一次最终顺序编号 → 确认清单 → 导出。
        ///   直接回车不框选 = 扫描全图（保留，但必须是用户主动回车，不能点一下菜单就自动全图）。
        ///
        /// 为什么要框选：用户原话「不能先框选需要打的图……而不是一点击就自动扫描图框」。
        /// 第三批把主按钮做成「一点全图」是错的；能框选的 MP_FRAME 又被降级成隐藏命令、
        /// 还要先过图框库窗口，用户在菜单里根本找不到框选入口。
        ///   现在主按钮就是框选路径，图框库只从清单「高级 → 管理图框库」或设置进入。
        /// </summary>
        [CommandMethod("MP_BATCH")]
        public static void Batch()
        {
            try
            {
                FrameLibrary lib = FrameLibrary.Load();
                RunFrameScanAndConfirm(lib, true);
            }
            catch (Exception ex) { Logger.Error("批打 PDF 失败", ex); MessageBox.Show("批打 PDF 失败：" + ex.Message); }
        }

        // ================================================================ 1 批打到文件 (通用型)
        [CommandMethod("MP_GENERAL")]
        public static void General()
        {
            try
            {
                // ★ 第三批：通用型也先给确认清单（旧实现点命令直接开打，用户看不到要打哪些布局，
                //   空布局会打出空白页）。布局按 CAD 标签顺序（TabOrder）列出，默认全勾。
                var doc = AcCore.DocumentManager.MdiActiveDocument;
                if (doc == null) { MessageBox.Show("请先打开一张 DWG"); return; }
                List<SheetItem> sheets = FrameScanner.ScanLayouts(doc.Database, GlobalConfig.Current);
                if (sheets.Count == 0)
                {
                    MessageBox.Show("当前 DWG 没有可打印的布局（模型空间不计入通用型）。\r\n要打模型空间里的图框，请用菜单「批打 PDF」。",
                                    "K-批量打印", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                List<SheetItem> picked;
                using (GeneralConfirmForm f = new GeneralConfirmForm(sheets))
                {
                    ShowForm(f);
                    if (!f.Confirmed) { AcadUtil.Say("已取消，本次未导出任何图纸。"); return; }
                    picked = f.Selected;
                }
                Point3d? pt = AskTablePoint();
                RunWithProgress("批打到文件 (通用型)", delegate(Action<int, int, string> p, Func<bool> c)
                {
                    return BatchEngine.RunGeneralBatch(picked, p, c, pt);
                });
            }
            catch (Exception ex) { Logger.Error("通用型批打失败", ex); MessageBox.Show("通用型批打失败：" + ex.Message); }
        }

        /// <summary>
        /// 主按钮 / 图框型共用：让用户框选要打印的图框范围（可连续框多个）。
        /// ★ Esc = 整批取消（返回 cancelled=true，调用方必须直接退出，绝不能偷偷全图扫描）；
        ///   回车 = 结束；一个都没框就回车 = 不框选、扫描全图（返回空列表）。
        /// ★ 第二轮：每框完一个范围立刻回调画红框+序号（onRegionAdded），
        ///   用户能看见自己圈了哪些；U 键撤销上一个。
        /// 人类习惯全插件统一：Enter 确认/结束，Esc 取消。
        /// </summary>
        /// <summary>
        /// 选要打印的图框。
        /// ★ 2026-12-12 真机反馈「只能框选，不能一个一个选择」——改成 AutoCAD 原生的选择集：
        ///   点一下图框（边线或内部）= 选这一张，也可以直接框选多张，两种都行，跟平时选图元完全一样。
        ///   取每个图框块的外框作为打印范围，下游「按范围扫描」的逻辑一行都不用改。
        ///   什么都不选直接回车 = 扫描全图；Esc = 取消。
        /// </summary>
        /// <summary>把三维包围盒压成二维范围加进列表；退化（宽或高为 0）返回 false。</summary>
        private static bool AddRegion(Extents3d ex, List<Extents2d> regions)
        {
            try
            {
                double x0 = Math.Min(ex.MinPoint.X, ex.MaxPoint.X);
                double x1 = Math.Max(ex.MinPoint.X, ex.MaxPoint.X);
                double y0 = Math.Min(ex.MinPoint.Y, ex.MaxPoint.Y);
                double y1 = Math.Max(ex.MinPoint.Y, ex.MaxPoint.Y);
                if (x1 - x0 <= 1e-9 || y1 - y0 <= 1e-9) return false;
                regions.Add(new Extents2d(x0, y0, x1, y1));
                return true;
            }
            catch (Exception exOne)
            {
                Logger.Verbose("取包围盒失败：" + exOne.Message);
                return false;
            }
        }

        /// <summary>
        /// ★ 第五轮：找出「被另一个候选完全包含」的小范围下标。
        /// 图框块里常套着图签块 / 会签块，框选时会被一起选进来；
        /// 只删严格包含关系里的范围，两个不同图框交叠（都不完整包含）时两个都保留。
        /// 面积相等且互相包含（重复选到同一个框）时只留前面的一个。
        /// </summary>
        private static List<int> FindContainedRegions(IList<Extents2d> rects)
        {
            List<int> drop = new List<int>();
            if (rects == null || rects.Count < 2) return drop;
            double[] area = new double[rects.Count];
            for (int i = 0; i < rects.Count; i++)
            {
                double w = Math.Abs(rects[i].MaxPoint.X - rects[i].MinPoint.X);
                double h = Math.Abs(rects[i].MaxPoint.Y - rects[i].MinPoint.Y);
                area[i] = w * h;
            }
            for (int i = 0; i < rects.Count; i++)
            {
                if (drop.Contains(i)) continue;
                for (int j = 0; j < rects.Count; j++)
                {
                    if (i == j || drop.Contains(j)) continue;
                    if (!ContainsRect(rects[i], rects[j])) continue;
                    bool strictlySmaller = area[i] > area[j] * 1.0000001;
                    bool duplicateEarlier = Math.Abs(area[i] - area[j]) <= Math.Max(area[i], area[j]) * 1e-9 && i < j;
                    if (strictlySmaller || duplicateEarlier) drop.Add(j);
                }
            }
            return drop;
        }

        /// <summary>outer 是否完整包住 inner（带极小容差，防止浮点误差误判）。</summary>
        private static bool ContainsRect(Extents2d outer, Extents2d inner)
        {
            double ow = Math.Abs(outer.MaxPoint.X - outer.MinPoint.X);
            double oh = Math.Abs(outer.MaxPoint.Y - outer.MinPoint.Y);
            double eps = Math.Max(1e-6, Math.Min(ow, oh) * 1e-6);
            return inner.MinPoint.X >= outer.MinPoint.X - eps
                && inner.MaxPoint.X <= outer.MaxPoint.X + eps
                && inner.MinPoint.Y >= outer.MinPoint.Y - eps
                && inner.MaxPoint.Y <= outer.MaxPoint.Y + eps;
        }

        /// <summary>
        /// 闭合的 4 顶点矩形多段线？（散线画的老图框常见这种）
        /// 判据：闭合 + 4 顶点 + 相邻边两两垂直 + 对边长度相等（2% 容差）。
        /// 用「垂直 + 对边相等」而不是「边平行于 XY 轴」，倾斜/旋转画出来的矩形也能认。
        /// </summary>
        private static bool IsRectPolyline(Autodesk.AutoCAD.DatabaseServices.Polyline pl)
        {
            try
            {
                if (!pl.Closed || pl.NumberOfVertices != 4) return false;
                Point2d p0 = pl.GetPoint2dAt(0), p1 = pl.GetPoint2dAt(1);
                Point2d p2 = pl.GetPoint2dAt(2), p3 = pl.GetPoint2dAt(3);
                Vector2d a = p1 - p0, b = p2 - p1, c = p3 - p2, d = p0 - p3;
                double la = a.Length, lb = b.Length, lc = c.Length, ld = d.Length;
                if (la < 1e-6 || lb < 1e-6 || lc < 1e-6 || ld < 1e-6) return false;
                // 点积 ≈ 0 = 直角；容差按两条边长度缩放，避免大尺寸图误判
                if (Math.Abs(a.X * b.X + a.Y * b.Y) > la * lb * 1e-3) return false;
                if (Math.Abs(b.X * c.X + b.Y * c.Y) > lb * lc * 1e-3) return false;
                if (Math.Abs(c.X * d.X + c.Y * d.Y) > lc * ld * 1e-3) return false;
                if (Math.Abs(la - lc) > Math.Max(la, lc) * 0.02) return false;
                if (Math.Abs(lb - ld) > Math.Max(lb, ld) * 0.02) return false;
                return true;
            }
            catch (Exception exOne)
            {
                Logger.Verbose("矩形多段线判定失败：" + exOne.Message);
                return false;
            }
        }

        /// <summary>
        /// ★ v3.2.2：pickedIds = 用户亲手点选到的图框块句柄。
        ///   下游 ScanInRegions 拿它做「点谁就收谁」的免过滤白名单，
        ///   根治「点了却被交叠比过滤掉、清单里没有」的问题。
        /// ★ 第五轮：lib 用于「只认图框库块名」过滤；非图框块（设备/符号/嵌套块）
        ///   在成范围前就被丢掉，绝不把上百个块画成红框编号。
        /// </summary>
        private static List<Extents2d> PickFrameRegions(FrameLibrary lib, out bool cancelled, out List<ObjectId> pickedIds)
        {
            cancelled = false;
            pickedIds = new List<ObjectId>();
            List<Extents2d> regions = new List<Extents2d>();
            Editor ed = AcadUtil.Ed;
            if (ed == null) { cancelled = true; return regions; }
            try
            {
                AcadUtil.Say("选择要打印的图框\n"
                    + "  · 点一下图框 = 选这一张；按住左键框一片 = 选多张（两种都行）\n"
                    + "  · 图框如果是散线画的闭合矩形（不是块），点它也能指定范围\n"
                    + "  · 选完按回车开始扫描；什么都不选直接回车 = 扫描全图\n"
                    + "  · 按 Esc = 取消本次批打（不会偷偷改成全图扫描）");

                PromptSelectionOptions pso = new PromptSelectionOptions();
                pso.MessageForAdding = "\n点选或框选要打印的图框（回车=全图，Esc=取消）: ";
                pso.AllowDuplicates = false;
                // 认两种：块参照（图框通常是块）+ 轻量多段线（老图/别人给的图，图框是散线画的闭合矩形）。
                // 用 -4 的 <OR ... OR> 而不是逗号串，后者在 .NET 选择过滤里不保证生效。
                SelectionFilter filter = new SelectionFilter(new TypedValue[]
                {
                    new TypedValue((int)DxfCode.Operator, "<OR"),
                    new TypedValue((int)DxfCode.Start, "INSERT"),
                    new TypedValue((int)DxfCode.Start, "LWPOLYLINE"),
                    new TypedValue((int)DxfCode.Operator, "OR>")
                });

                // ★ 关键防呆：用户明明选了东西、但选中的不是图框块时，绝不能当成「什么都没选 → 全图扫描」，
                //   否则会把整张图所有图框都打出去。这里必须在原地重选，直到选到有效图框或用户回车/Esc。
                int guard = 0;
                while (guard++ < 20)
                {
                    PromptSelectionResult psr = ed.GetSelection(pso, filter);
                    if (psr.Status == PromptStatus.Cancel || psr.Status == PromptStatus.Error)
                    {
                        cancelled = true;
                        SheetOrderOverlay.Clear();
                        AcadUtil.Say("已按 Esc 取消本次批打，未扫描、未导出任何图纸。");
                        return regions;
                    }
                    // 回车 / 空选择 = 全图扫描（沿用旧语义）
                    if (psr.Status != PromptStatus.OK || psr.Value == null || psr.Value.Count == 0)
                        return regions;

                    Autodesk.AutoCAD.ApplicationServices.Document doc = ed.Document;
                    if (doc != null && doc.Database != null)
                    {
                        int pickedBlocks = 0, pickedRects = 0, ignored = 0;
                        // ★ 第五轮：先收集候选，再统一过滤 + 去重；不再「选一个画一个编号」。
                        List<Extents2d> candidates = new List<Extents2d>();
                        List<ObjectId> candidateIds = new List<ObjectId>();
                        // ★ v4.0.23：单次选择内共享块定义包围盒缓存（只活在本事务里，不跨命令）。
                        //   同一图框块/设备块在框选里出现 N 次，块定义只遍历 1 次；图框库或块定义被改后下次选择重新算。
                        Dictionary<ObjectId, Extents3d> defCache = new Dictionary<ObjectId, Extents3d>();
                        using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                        {
                            foreach (SelectedObject so in psr.Value)
                            {
                                if (so == null) continue;
                                try
                                {
                                    object obj = tr.GetObject(so.ObjectId, OpenMode.ForRead);
                                    BlockReference br = obj as BlockReference;
                                    if (br != null)
                                    {
                                        // ★ v4.0.4 真机修复（点 A1 图框「没反应」）：
                                        //   旧代码裸调 br.GeometricExtents，天正自定义/动态块会抛 eInvalidExtents，
                                        //   被外层 catch 吞掉 → 这个图框被静默忽略、不进白名单，用户看着就是「点了没反应」。
                                        //   扫描入口早用 AcadUtil.FrameExtentsEx（块定义几何×变换 + 参照兜底），
                                        //   这里改成同一套稳健取法，并从块定义拿真实块名（动态块匿名名认不出库）。
                                        string bname = "";
                                        try { bname = AcadUtil.EffectiveBlockName(br, tr); } catch { }
                                        if (string.IsNullOrEmpty(bname)) { try { bname = br.Name; } catch { } }
                                        FrameEntry cfgEntry = FrameScanner.FindConfig(lib, bname);
                                        bool known = cfgEntry != null;

                                        Extents3d? bexOpt = null;
                                        AcadUtil.FrameExtentsInfo fex = AcadUtil.FrameExtentsEx(br, tr, defCache);
                                        if (fex != null)
                                        {
                                            Extents3d fx = fex.Extents;
                                            double tx = Math.Abs(fx.MaxPoint.X - fx.MinPoint.X);
                                            double ty = Math.Abs(fx.MaxPoint.Y - fx.MinPoint.Y);
                                            if (tx > 1e-6 && ty > 1e-6) bexOpt = fx;
                                        }
                                        // 定义法、参照法都取不到（纯代理对象/动态块全隐藏）：若块已在图框库登记，
                                        // 用库里登记的幅面尺寸 × 插入比例造一个以插入点为中心的真实范围，
                                        // 保证「点谁收谁」——否则这张图框永远进不了清单。
                                        if (!bexOpt.HasValue && known && cfgEntry.Paper != null
                                            && cfgEntry.Paper.WidthMm > 0 && cfgEntry.Paper.HeightMm > 0)
                                        {
                                            double mmPerUnit = AcadUtil.MmPerUnit(br.Database);
                                            Scale3d sc = AcadUtil.InsertionScale(br);
                                            double w = cfgEntry.Paper.WidthMm / mmPerUnit * sc.X;
                                            double h = cfgEntry.Paper.HeightMm / mmPerUnit * sc.Y;
                                            Point3d ip = br.Position;
                                            bexOpt = new Extents3d(
                                                new Point3d(ip.X - w / 2, ip.Y - h / 2, ip.Z),
                                                new Point3d(ip.X + w / 2, ip.Y + h / 2, ip.Z));
                                            Logger.Info("点选兜底：块「" + bname + "」外框取不到，"
                                                + "按图框库登记幅面造范围 " + w.ToString("F1") + "×" + h.ToString("F1"));
                                        }

                                        if (!bexOpt.HasValue)
                                        {
                                            ignored++;
                                            Logger.Verbose("选择过滤：块「" + bname + "」外框取不到且库未登记幅面，已忽略");
                                            continue;
                                        }
                                        Extents3d bex = bexOpt.Value;
                                        double cw = Math.Abs(bex.MaxPoint.X - bex.MinPoint.X);
                                        double ch = Math.Abs(bex.MaxPoint.Y - bex.MinPoint.Y);
                                        // 图框库块名 或 标准幅面尺寸判据，二者满足其一才收；
                                        // 设备块/符号块/嵌套块在这里就被排除，不进 regions、不画编号。
                                        if (!known && !FrameScanner.LooksLikeFrame(bname, cw, ch))
                                        {
                                            ignored++;
                                            Logger.Verbose("选择过滤：非图框块 " + bname
                                                + "（" + cw.ToString("F0") + "×" + ch.ToString("F0") + "）已忽略");
                                            continue;
                                        }
                                        if (AddRegion(bex, candidates))
                                        {
                                            candidateIds.Add(br.ObjectId);  // ★ 亲点白名单（只放图框块）
                                            pickedBlocks++;
                                        }
                                        else ignored++;
                                        continue;
                                    }
                                    // ★ v3.2.2：图框是散线闭合矩形（不是块）时，点它也能当范围用；
                                    //   范围里的图签/图框块照常识别。非矩形的多段线忽略并计数。
                                    Autodesk.AutoCAD.DatabaseServices.Polyline pl =
                                        obj as Autodesk.AutoCAD.DatabaseServices.Polyline;
                                    if (pl != null)
                                    {
                                        if (IsRectPolyline(pl) && AddRegion(pl.GeometricExtents, candidates))
                                        {
                                            candidateIds.Add(ObjectId.Null);
                                            pickedRects++;
                                        }
                                        else ignored++;
                                        continue;
                                    }
                                    ignored++;
                                }
                                catch (Exception exOne)
                                {
                                    ignored++;
                                    Logger.Verbose("取图框外框跳过：" + exOne.Message);
                                }
                            }
                            tr.Commit();
                        }
                        // ★ 第五轮：大图框完全包含的小范围去重（块内图签/设备块被一起框中时只留大图框）。
                        List<int> drop = FindContainedRegions(candidates);
                        for (int i = 0; i < candidates.Count; i++)
                        {
                            if (drop.Contains(i)) { ignored++; continue; }
                            regions.Add(candidates[i]);
                            if (i < candidateIds.Count && !candidateIds[i].IsNull) pickedIds.Add(candidateIds[i]);
                        }
                        if (regions.Count > 0)
                        {
                            Logger.Info("选择完成：块 " + pickedBlocks + " 个 / 矩形多段线 " + pickedRects
                                        + " 个 / 忽略 " + ignored + " 个");
                            AcadUtil.Say("选中 " + psr.Value.Count + " 个对象，识别图框 " + regions.Count + " 张"
                                + "（其中 " + pickedBlocks + " 个是图框块、" + pickedRects + " 个是散线矩形；"
                                + "其余 " + ignored + " 个设备块/符号块/被包含的小块已忽略）。");
                        }
                    }

                    if (regions.Count > 0) break;
                    // 选了东西但一个有效范围都没有：提示后原地重选（不退出、不乱扫全图）
                    AcadUtil.Say("选中的 " + psr.Value.Count + " 个对象里没有可用的图框。"
                        + "请重新点选图框块（或闭合的矩形多段线），或直接回车 = 扫描全图。");
                    regions.Clear();
                    pickedIds.Clear();
                }

                if (regions.Count > 0)
                {
                    // ★ 第五轮：选择阶段不再画任何红框/数字——框选一片时曾瞬间冒出上百个编号。
                    // ★ 第七轮：GetSelection 的原生虚线高亮也算「高亮」，选完立刻清掉；
                    //   图中只留下扫描完成后画的 Transient 红框 + 居中大数字。
                    AcadUtil.ClearHighlight();
                    AcadUtil.Say("已选 " + regions.Count + " 张图框作为打印范围；正在识别图号图名…");
                }
            }
            catch (Exception ex) { Logger.Verbose("选图框已结束：" + ex.Message); }
            return regions;
        }

        // ================================================================ 2 批打到文件 (图框型) ★核心
        [CommandMethod("MP_FRAME")]
        public static void Frame()
        {
            try
            {
                FrameLibrary lib = FrameLibrary.Load();

                // 直接开图框库管理窗口（不再弹「选择批打方式」窗）：让用户看清已录入的图框、
                // 核对块名/纸张/命名，再点「开始批打」进入框选扫描；手动框选也在本窗口里。
                bool startBatch = false, catalogOnly = false, manualPick = false;
                using (FrameLibraryForm f = new FrameLibraryForm(lib))
                {
                    ShowForm(f);
                    startBatch = f.StartBatchRequested;
                    catalogOnly = f.CatalogOnlyRequested;
                    manualPick = f.ManualPickRequested;
                    lib = f.Library;
                }
                // 手动框选：不按图框库扫描，直接转去图上连续框选范围（每个范围一张 PDF）
                if (manualPick)
                {
                    RunManualPick("批打到文件 · 手动框选");
                    return;
                }
                if (!startBatch && !catalogOnly) return;   // 取消 / 只保存配置

                lib.Renumber();
                lib.Save();

                if (catalogOnly)
                {
                    GenerateCatalogOnly(lib);
                    return;
                }

                RunFrameScanAndConfirm(lib, true);
            }
            catch (Exception ex) { Logger.Error("图框型批打失败", ex); MessageBox.Show("图框型批打失败：" + ex.Message); }
        }

        /// <summary>
        /// 图框型主流程。askRegions=true 时先框选；清单里点「重新框选」会回到图上重框，
        /// 不用取消重来（第二轮用户要求）。循环出口只有两个：导出完成 / 用户取消。
        /// </summary>
        private static void RunFrameScanAndConfirm(FrameLibrary lib, bool askRegions)
        {
            // ★ 2026-12-12 第三轮：开打前先清自己的临时文件。
            //   MSteel 帮助文档明确写「临时文件堆积会导致打印越来越慢」；
            //   系统盘被占满时 DWG To PDF 还会直接写出 0 字节 PDF。
            //   只清本插件自己的目录/前缀，不碰 %TEMP% 里别人的文件。
            TempClean.RunAll();
            while (true)
            {
                bool reselect;
                RunFrameScanAndConfirmOnce(lib, askRegions, out reselect);
                if (!reselect) return;
                // 用户点了「重新框选」：回图上重框，旧编号已在里面清掉。
                askRegions = true;
            }
        }

        /// <summary>
        /// 图框型核心后半段：框选范围 → 扫描 → 可编辑清单确认 → 打印。库已就绪时直接调用。
        /// </summary>
        /// <param name="askRegions">
        /// true = 先让用户框选范围（菜单「批打 PDF」与 MP_FRAME 都走这条）；
        /// false = 直接扫描全图（只给内部/兼容用）。
        /// </param>
        /// <param name="reselect">true = 用户在清单里点了「重新框选」，外层要再跑一轮。</param>
        /// <summary>
        /// ★ v3.2.2：扫不到图框时的「布局提示」。
        /// ScanPaperSpace 默认 false（只扫模型空间），图框若画在布局里就会一张都扫不到，
        /// 而提示只有「没找到图框」——用户会以为插件坏了（MUSE 复核补充、代码核实成立）。
        /// 这里只读统计：有几个布局、其中几个含块参照；含块的布局>0 且当前没扫布局时才提示，
        /// 不改默认行为、不动图纸。任何异常一律静默返回空串，绝不因为统计失败打断批打。
        /// </summary>
        private static string LayoutHint(Database db, GlobalConfig cfg)
        {
            if (db == null) return "";
            if (cfg != null && cfg.ScanPaperSpace) return "";   // 已经在扫布局了，不用提示
            int layouts = 0, withBlocks = 0;
            try
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    DBDictionary ld = tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead) as DBDictionary;
                    if (ld != null)
                    {
                        foreach (DBDictionaryEntry e in ld)
                        {
                            Layout lo = tr.GetObject(e.Value, OpenMode.ForRead) as Layout;
                            if (lo == null) continue;
                            if (string.Equals(lo.LayoutName, "Model", StringComparison.OrdinalIgnoreCase)) continue;
                            layouts++;
                            try
                            {
                                BlockTableRecord btr = tr.GetObject(lo.BlockTableRecordId, OpenMode.ForRead) as BlockTableRecord;
                                if (btr == null) continue;
                                int n = 0;
                                foreach (ObjectId id in btr)
                                {
                                    if (n >= 20) break;          // 只判「有没有」，不数完，避免大布局拖慢
                                    if (tr.GetObject(id, OpenMode.ForRead) is BlockReference) n++;
                                }
                                if (n > 0) withBlocks++;
                            }
                            catch (Exception exOne) { Logger.Verbose("统计布局内块失败：" + exOne.Message); }
                        }
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex) { Logger.Verbose("统计布局失败：" + ex.Message); return ""; }
            if (withBlocks <= 0) return "";
            return "另外：这张图有 " + layouts + " 个布局（图纸空间），其中 " + withBlocks
                 + " 个布局里有图框块，而当前设置「不同时扫描图纸空间布局」。\n"
                 + "如果图框是画在布局里的，请到「设置 → 同时扫描图纸空间布局」打勾后重试。\n\n";
        }

        private static void RunFrameScanAndConfirmOnce(FrameLibrary lib, bool askRegions, out bool reselect)
        {
            reselect = false;
            // ★ v4.0.23：框选/扫描阶段的 Info/Verbose 日志也进内存缓冲（v4.0.17 只缓冲了导出阶段）。
            //   旧版每个被忽略块都同步 File.AppendAllText（开→写→关），选择阶段块多时明显卡手；
            //   现在整个「框选→扫描→画编号→开清单」阶段进缓冲，结束/异常统一刷盘，绝不丢日志。
            Logger.BeginBuffered();
            try
            {
            // ★ 第四轮：分段计时。用户问「框选后卡是选择慢还是扫描慢」——不再猜，命令行直接给毫秒数。
            System.Diagnostics.Stopwatch swAll = System.Diagnostics.Stopwatch.StartNew();
            long selectMs = 0;
            // ---- 复刻参考插件图框型：框选范围 → 扫描范围内图框 → 可编辑清单确认 → 打印 ----
            SheetOrderOverlay.Clear();   // 先擦掉上一轮残留的编号，避免把旧标记当成新结果
            List<Extents2d> regions = new List<Extents2d>();
            // ★ v3.2.2：亲手点选的图框块进白名单，扫描时不做交叠比过滤（点谁就收谁）
            HashSet<ObjectId> pickedIds = new HashSet<ObjectId>();
            if (askRegions)
            {
                bool cancelled;
                List<ObjectId> ids;
                regions = PickFrameRegions(lib, out cancelled, out ids);
                if (ids != null) foreach (ObjectId id in ids) pickedIds.Add(id);
                // ★ Esc = 整批取消：清编号、清高亮、直接走人，绝不能改成全图扫描（审计 P0-15）。
                if (cancelled) { SheetOrderOverlay.Clear(); AcadUtil.ClearHighlight(); return; }
            }
            // ★ 第十三轮（检查报告 P3）：把「人工操作时间」和「插件处理时间」分开报。
            //   旧版 selectMs 从命令开始一直计到回车，里面绝大部分是用户在点选/拖框，
            //   却写成「选择/框选 XXXms」，看着像插件自己慢。
            long userMs = swAll.ElapsedMilliseconds;
            selectMs = 0;   // 选择结果的后处理（白名单/去重）已在 PickFrameRegions 内完成，毫秒可忽略
            AcadUtil.Say("[计时] 你框选/点选用了 " + userMs.ToString() + " ms（人工操作，不算插件耗时），"
                + "选中 " + regions.Count + " 个范围。");
            // ★ 第五轮：选择阶段不画编号（原生高亮即可），扫描完成后只画一次最终顺序编号。
            var acDoc = AcCore.DocumentManager.MdiActiveDocument;
            if (acDoc == null) { SheetOrderOverlay.Clear(); return; }
            try
            {
                // ★ 第六轮第 3 条：选中 INSERT 直达清单，不再回头全图重扫。
                //   只有「空选=全图」和「直达 0 张」两种情况才走 ScanInRegions，且命令行写明走了哪条路。
                ScanResult scan;
                if (pickedIds.Count > 0)
                {
                    // ★ 第十三轮（检查报告 P2-11）：混合选择（图框块 + 散线矩形）时不再静默漏图。
                    //   直达只收块，散线矩形不在清单里；旧版一个字都不说，用户以为全打上了。
                    if (regions.Count > pickedIds.Count)
                        AcadUtil.Say("注意：这 " + (regions.Count - pickedIds.Count)
                            + " 个范围是散线矩形（不是图框块），直达清单只收选中的图框块，它们不会出现在清单里；"
                            + "要按散线范围出图，请用菜单里的「手动框选范围」。");
                    AcadUtil.Say("选中的图框直接建清单（不回头全图扫描）…");
                    System.Diagnostics.Stopwatch swDirect = System.Diagnostics.Stopwatch.StartNew();
                    scan = FrameScanner.ScanDirect(acDoc.Database, lib, GlobalConfig.Current, pickedIds, regions);
                    AcadUtil.Say("[计时] 选择集直达建清单 " + swDirect.ElapsedMilliseconds.ToString()
                        + " ms，共 " + scan.Sheets.Count + " 张；" + FrameScanner.LastPhaseTimings + "。");
                    if (scan.Sheets.Count == 0)
                    {
                        AcadUtil.Say("直达未识别到图框，退回按框选区域扫描（仅此情况遍历全图）…");
                        System.Diagnostics.Stopwatch swFallback = System.Diagnostics.Stopwatch.StartNew();
                        scan = FrameScanner.ScanInRegions(acDoc.Database, lib, GlobalConfig.Current, regions, pickedIds);
                        AcadUtil.Say("[计时] 兜底区域扫描 " + swFallback.ElapsedMilliseconds.ToString()
                            + " ms，共 " + scan.Sheets.Count + " 张；" + FrameScanner.LastPhaseTimings + "。");
                    }
                }
                else
                {
                    // 空选直接回车 = 用户明确要全图扫描；或只选了散线矩形没有块可直达。
                    AcadUtil.Say("正在扫描图框（全图 / 框选区域）…");
                    System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                    scan = FrameScanner.ScanInRegions(acDoc.Database, lib, GlobalConfig.Current, regions, pickedIds);
                    AcadUtil.Say("[计时] 扫描图框 + 读图号图名 " + sw.ElapsedMilliseconds.ToString()
                        + " ms，共 " + scan.Sheets.Count + " 张；" + FrameScanner.LastPhaseTimings + "。");
                }
                // 扫描结果按打印顺序重新标注；没编号的图框就是本次没纳入打印，一眼能看出漏选。
                System.Diagnostics.Stopwatch swDraw = System.Diagnostics.Stopwatch.StartNew();
                SheetOrderOverlay.Show(scan.Sheets);
                AcadUtil.Say("[计时] 画红框+序号 " + swDraw.ElapsedMilliseconds.ToString() + " ms；"
                    + "图上已标出 " + scan.Sheets.Count + " 个顺序编号，没编号的图框=本次没选中。");
                // ★ 第七轮：用户明确「取消高亮，保留红色框就行」。
                //   旧版这里主动 SetImpliedSelection 把命中图框设成虚线高亮，和红框叠在一起，
                //   图上像两套标记；现在只保留 Transient 红框 + 大数字，高亮一律清掉。
                AcadUtil.ClearHighlight();
                if (scan.Warnings.Count > 0)
                    Logger.Warn("图框扫描提示：" + string.Join("；", scan.Warnings.ToArray()));
                if (scan.Sheets.Count == 0)
                {
                    // 扫描不到图框也不直接走人：给用户开空白清单的机会，清单里点「点选图框」逐个加入。
                    string layoutHint = LayoutHint(acDoc.Database, GlobalConfig.Current);
                    DialogResult r = MessageBox.Show("没有找到可打印的图框。\n请确认：①已录入图框信息；②框选范围内确有图框；③或直接回车扫描全图。\n\n"
                                    + layoutHint
                                    + "如果这张图以前能扫到、现在突然扫不到，多半是图纸本身有错误：\n"
                                    + "先在命令行执行 AUDIT 回车，选「是(Y)」修复，存盘后再批打。\n\n"
                                    + "图框若是散线画的、不是块，本插件按块识别图框，请改用菜单「手动框选范围」按范围出图。\n\n"
                                    + "要打开空白清单、手动点选图框吗？",
                                    "K-批量打印", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (r != DialogResult.Yes) { SheetOrderOverlay.Clear(); AcadUtil.ClearHighlight(); return; }
                    // 落空清单继续走：用户可在清单里点「点选图框」逐个加入
                }

                // ★ 2026-12-12 第三轮：导出前预检（视角 / 不打印图层 / 真彩色）。
                //   依据 MSteel 帮助文档写明的真机故障：非俯视 → 输出偏移或空白；
                //   图框图层不打印 → 整页空白；真彩色 → 黑白 CTB 失效。
                //   只提示、不阻断、不改图；用户选「否」就照原样继续（默认按钮也是「否」）。
                try
                {
                    if (scan.Sheets.Count > 0)
                    {
                        string viewWarn = Preflight.CheckView();
                        List<string> frameWarns = Preflight.CheckFrames(acDoc.Database, scan.Sheets);
                        string found = Preflight.Describe(viewWarn, frameWarns);
                        if (found.Trim().Length > 0)
                        {
                            Logger.Warn("导出前预检：" + found.Replace("\r\n", " ").Replace("\n", " "));
                            DialogResult stop = MessageBox.Show(
                                "导出前检查发现下面这些情况，可能让导出的 PDF 空白、位置偏移或不是黑白：\n\n"
                                + found
                                + "\n要现在停下、把图调整好再批打吗？\n（点「否」= 我知道，按现在这样继续导出）",
                                "K-批量打印 · 导出前检查",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                            if (stop == DialogResult.Yes)
                            {
                                AcadUtil.Say("已停下：请先按提示调整视角 / 图层 / 颜色，再重新批打。");
                                SheetOrderOverlay.Clear();
                                AcadUtil.ClearHighlight();
                                return;
                            }
                        }
                    }
                }
                catch (Exception ex) { Logger.Verbose("导出前预检失败（不影响批打）：" + ex.Message); }

                // ★ 第十三轮（检查报告 P2-6）：清单已经开着就别再开第二个。
                //   旧版直接 new，前一个窗口既没关也没人管 —— 两个清单各带一套旧数据，
                //   用户点哪个都不知道在导出哪一份。现在只把已有窗口叫到前面。
                if (_modelessBatch != null)
                {
                    try
                    {
                        _modelessBatch.Show();
                        _modelessBatch.BringToFront();
                        _modelessBatch.Activate();
                    }
                    catch (Exception exShow) { Logger.Verbose("唤出已有清单失败：" + exShow.Message); }
                    AcadUtil.Say("清单窗口已经开着，已切到前面。要重新框选请点清单里的「重新框选」。");
                    return;
                }
                // ★ 第四轮：清单改非模态。命令在这里返回，CAD 立刻恢复可用；
                //   窗口自身靠回调完成导出 / 重选 / 取消，关窗与异常路径统一清标记。
                FrameBatchForm ff = new FrameBatchForm(scan.Sheets, lib);
                _modelessBatch = ff;
                _batchDoc = acDoc;
                ff.DocumentGuard = delegate { return BatchDocValid(); };
                ff.ConfirmHandler = delegate(FrameBatchForm form)
                {
                    List<SheetItem> picked = new List<SheetItem>(form.Items);
                    DoModelessConfirm(form, picked);
                };
                ff.ReselectHandler = delegate(FrameBatchForm form)
                {
                    CloseBatchForm();
                    RunFrameScanAndConfirm(lib, true);
                };
                ff.CancelHandler = delegate(FrameBatchForm form)
                {
                    AcadUtil.Say("已取消，未导出任何图纸。");
                    CloseBatchForm();
                };
                ff.ClosedHandler = delegate(FrameBatchForm form)
                {
                    if (_modelessBatch == form) _modelessBatch = null;
                };
                System.Diagnostics.Stopwatch swForm = System.Diagnostics.Stopwatch.StartNew();
                ShowModelessForm(ff);
                AcadUtil.Say("[计时] 清单打开 " + swForm.ElapsedMilliseconds.ToString()
                    + " ms（含表格刷新 " + FrameBatchForm.LastRefreshMs.ToString() + " ms）；全流程合计 "
                    + swAll.ElapsedMilliseconds.ToString() + " ms。清单可拖动/最小化，CAD 里可自由缩放平移看图。");
                // 非模态路径不在 finally 里清标记——标记要留到用户确认/取消时才清。
                return;
            }
            finally
            {
                // 只有模态路径（异常、上方提前 return）才在这里兜底清理；
                // 非模态已把 _modelessBatch 设好，标记交给 CloseBatchForm 处理。
                if (_modelessBatch == null)
                {
                    SheetOrderOverlay.Clear();
                    AcadUtil.ClearHighlight();
                }
            }
            }
            finally
            {
                Logger.Flush();   // ★ v4.0.23：刷出框选/扫描阶段缓冲的日志
            }
        }

        /// <summary>「生成图纸目录」按钮：只扫描/排序/出目录，不打印 PDF（目录 = 普通直线 + 文字，非 Table；CSV 列与图面一致）。</summary>
        private static void GenerateCatalogOnly(FrameLibrary lib)
        {
            var doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null) { MessageBox.Show("请先打开一张 DWG"); return; }
            GlobalConfig cfg = GlobalConfig.Current;
            ScanResult scan = FrameScanner.Scan(doc.Database, lib, cfg);

            // 生成前提示重复图号/空图号：明示但允许继续（选「否」则什么都不生成）
            int dupGroups, emptyCount;
            string issues = CatalogLayout.PrecheckIssues(scan.Sheets, out dupGroups, out emptyCount);
            if (issues.Length > 0)
            {
                string warn = "生成目录前检查到：\r\n\r\n" + issues + "\r\n仍要继续生成目录吗？";
                if (MessageBox.Show(warn, "生成图纸目录", MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                {
                    AcadUtil.Say("已取消生成图纸目录。");
                    return;
                }
            }

            // 需要画图面目录时先点插入点：Esc 取消 → 不画图面目录、也不写 CSV（不残留）
            Point3d? pt = null;
            bool cancelled = false;
            if (cfg.CatalogTable)
            {
                pt = AskTablePoint(out cancelled);
                if (cancelled)
                {
                    MessageBox.Show("已按 Esc 取消生成图纸目录：未绘制图面目录、未写 CSV，图纸未改动。",
                        "生成图纸目录", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
            }

            string dir = cfg.EffectiveOutputDir(doc.Name);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string csv = Path.Combine(dir, string.IsNullOrWhiteSpace(cfg.CatalogCsvName) ? "图纸目录.csv" : cfg.CatalogCsvName);
            bool ok = Catalog.WriteCsv(scan.Sheets, csv, cfg);
            string msg = "扫描到 " + scan.Sheets.Count + " 张图纸\r\n目录：" + csv + (ok ? "（已生成）" : "（生成失败）");
            if (cfg.CatalogTable)
            {
                string err;
                bool t = Catalog.DrawCatalog(scan.Sheets, pt ?? Point3d.Origin, cfg, out err);
                msg += "\r\nDWG 内目录（普通直线+文字，非 Table）：" + (t ? "已生成" : "失败 " + err);
            }
            if (scan.UnmatchedBlockNames.Count > 0)
                msg += "\r\n\r\n未录入的图框块：" + string.Join("、", scan.UnmatchedBlockNames.ToArray());
            MessageBox.Show(msg, "生成图纸目录", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ================================================================ 2b 图框库（第四轮：菜单常驻入口）
        /// <summary>
        /// 只打开图框库管理窗：录入/修改/增删/导入导出图框，不启动批打。
        /// 用户从菜单进来看得见「图框库」这个功能；要批打时从库窗里点「开始批打 PDF」，
        /// 或直接用菜单「批打 PDF」。
        /// </summary>
        [CommandMethod("MP_LIBRARY")]
        public static void OpenLibrary()
        {
            try
            {
                FrameLibrary lib = FrameLibrary.Load();
                using (FrameLibraryForm f = new FrameLibraryForm(lib))
                {
                    ShowForm(f);
                    // 只在用户点了库窗里的「开始批打 / 生成目录 / 手动框选」时继续，否则仅保存改动。
                    bool startBatch = f.StartBatchRequested, catalogOnly = f.CatalogOnlyRequested;
                    bool manualPick = f.ManualPickRequested;
                    lib = f.Library;
                    if (manualPick) { RunManualPick("批打到文件 · 手动框选"); return; }
                    if (!startBatch && !catalogOnly) return;
                    lib.Renumber();
                    lib.Save();
                    if (catalogOnly) { GenerateCatalogOnly(lib); return; }
                    RunFrameScanAndConfirm(lib, true);
                }
            }
            catch (Exception ex) { Logger.Error("图框库窗口失败", ex); MessageBox.Show("图框库打开失败：" + ex.Message); }
        }

        // ================================================================ 3 打印设置
        [CommandMethod("MP_PRINTSET")]
        public static void PrintSettings()
        {
            try { using (SettingsForm f = new SettingsForm()) ShowForm(f); }
            catch (Exception ex) { Logger.Error("打印设置窗口失败", ex); }
        }

        // ================================================================ 3b 字体检查 / 导出字体文件（v4.0.13）
        [CommandMethod("MP_FONTCHECK")]
        public static void FontCheck()
        {
            try { FontUi.RunCheck(); }
            catch (Exception ex)
            {
                Logger.Error("字体检查入口失败", ex);
                MessageBox.Show("字体检查失败：" + ex.Message, "字体检查", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        [CommandMethod("MP_FONTEXPORT")]
        public static void FontExport()
        {
            try { FontUi.RunExport(null); }
            catch (Exception ex)
            {
                Logger.Error("导出字体文件入口失败", ex);
                MessageBox.Show("导出字体文件失败：" + ex.Message, "导出字体文件", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // ★ v4.0.16：版本自检命令。真机反馈「改了没生效」时，一敲就知道当前 CAD 实际加载的
        //   是哪一版 DLL、文件路径与修改时间，避免再靠猜。在线索不清时这是第一排查手段。
        [CommandMethod("MP_VERSION")]
        public static void VersionCheck()
        {
            try
            {
                string dll = "";
                string modified = "";
                try
                {
                    System.Reflection.Assembly asm = typeof(Plugin).Assembly;
                    dll = asm.Location;
                    modified = System.IO.File.GetLastWriteTime(dll).ToString("yyyy-MM-dd HH:mm:ss");
                }
                catch (Exception ex) { dll = "(读不到 DLL 路径：" + ex.Message + ")"; }
                GlobalConfig cfg = GlobalConfig.Current;
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("K-批量打印 版本自检");
                sb.AppendLine("------------------------------------------------");
                sb.AppendLine("当前加载版本：" + AppVersion.Full);
                sb.AppendLine("DLL 路径：" + dll);
                sb.AppendLine("DLL 修改时间：" + modified);
                sb.AppendLine("打印设备：" + (string.IsNullOrEmpty(cfg.PlotDevice) ? "(未设置)" : cfg.PlotDevice));
                sb.AppendLine("自动打开 PDF：" + cfg.OpenPdfMode);
                sb.AppendLine("配置版本：" + cfg.ConfigVersion);
                sb.AppendLine("------------------------------------------------");
                sb.AppendLine("若版本号不是最新 / DLL 时间很旧：说明 CAD 加载的还是旧插件，");
                sb.AppendLine("请完全关闭 CAD，重跑「一键安装.bat」，再重启 CAD 后敲本命令确认。");
                string report = sb.ToString();
                Logger.Info("版本自检：" + AppVersion.Text + " / " + dll);
                try { AcadUtil.Say(AppVersion.Text + " 已加载（MP_VERSION 可查看完整自检）。"); } catch { }
                MessageBox.Show(report, "版本自检 · " + AppVersion.Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Logger.Error("版本自检失败", ex);
                try { MessageBox.Show("版本自检失败：" + ex.Message, "版本自检", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                catch { }
            }
        }

        // ================================================================ 新增：自动编排（独立异常边界，备用命令入口）
        [CommandMethod("KB_AutoArrange")]
        public static void AutoArrange()
        {
            try { MPlot.AutoArrange.AutoArrangeCommands.Open(); }
            catch (Exception ex)
            {
                MPlot.AutoArrange.AutoArrangeLog.Error("自动编排入口失败；主插件继续可用", ex);
                try { MessageBox.Show("自动编排模块暂不可用；批量打印功能仍可继续使用。\r\n" + ex.Message,
                    "K-BatchPlot 自动编排", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                catch { }
            }
        }

        // ================================================================ V2 自动套图框（独立异常边界）
        [CommandMethod("KB_AutoFrame")]
        public static void AutoFrame()
        {
            try { MPlot.AutoFrame.AutoFrameCommands.Open(); }
            catch (Exception ex)
            {
                MPlot.AutoFrame.AutoFrameLog.Error("自动套图框入口失败；主插件继续可用", ex);
                try { MessageBox.Show("自动套图框模块暂不可用；批量打印功能仍可继续使用。\r\n" + ex.Message,
                    "K-BatchPlot 自动套图框", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                catch { }
            }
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
            MessageBox.Show(ok ? "菜单已重建：" + MenuBuilder.MenuTitle + "\r\n\r\n" + MenuBuilder.CommandListText()
                               : "菜单创建失败，可直接输入 MP_BATCH 使用。",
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
