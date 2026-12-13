using System;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Exception = System.Exception;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot.AutoFrame
{
    /// <summary>V2 自动套图框命令入口（独立异常边界，绝不影响原批打功能）。</summary>
    internal static class AutoFrameCommands
    {
        private static AutoFrameForm _form;
        private static Document _owner;

        public static void Open()
        {
            Document doc = AcCore.DocumentManager.MdiActiveDocument;
            if (doc == null)
            {
                MessageBox.Show("没有活动 DWG 文档。", "自动套图框");
                return;
            }
            // 窗口已开且属于同一采集图：直接激活，避免重复实例
            if (_form != null && !_form.IsDisposed && _owner == doc)
            {
                try { _form.Activate(); } catch { }
                return;
            }
            if (_form != null && !_form.IsDisposed)
            {
                try { _form.Close(); } catch { }
                FramePreview.Clear();
            }
            _owner = doc;
            try
            {
                _form = new AutoFrameForm(doc);
                _form.FormClosed += delegate { _form = null; _owner = null; FramePreview.Clear(); };
                Commands.ShowModelessForm(_form);
                AutoFrameLog.Info("自动套图框窗口已打开：" + doc.Name);
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("打开自动套图框失败", ex);
                MessageBox.Show("自动套图框模块暂不可用；批量打印功能仍可正常使用。\r\n" + ex.Message,
                    "K-BatchPlot 自动套图框", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
