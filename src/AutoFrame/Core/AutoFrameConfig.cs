using System;
using System.Collections.Generic;
using System.IO;

namespace MPlot.AutoFrame.Core
{
    /// <summary>
    /// 自动套图框配置（独立 JSON，不污染现有 GlobalConfig）。
    /// 用项目现成 MiniJson 序列化，零第三方依赖，兼容 .NET 4.0 / Win7。
    /// </summary>
    public sealed class AutoFrameConfig
    {
        public string Version { get; set; }
        /// <summary>功能总开关（菜单独立控制）。</summary>
        public bool Enabled { get; set; }
        /// <summary>图框模板文件夹（相对 %APPDATA%\MPlot 或绝对路径）。</summary>
        public string TemplateFolder { get; set; }
        /// <summary>模型空间单位：mm/cm/m/none。none=未确认，禁止套框。</summary>
        public string ModelUnit { get; set; }
        /// <summary>是否使用 INSUNITS 自动判断（false=用 ModelUnit）。</summary>
        public bool DetectUnitFromInsunits { get; set; }

        public AFRegionOptions Region { get; set; }
        public AFScaleOptions Scale { get; set; }
        public AFPlacementOptions Placement { get; set; }
        /// <summary>图框模板列表（含用户校准过的有效绘图区）。</summary>
        public List<AFFrameSpec> Frames { get; set; }
        /// <summary>专用图层名。</summary>
        public string FrameLayer { get; set; }
        /// <summary>是否自动把比例写入图框比例属性（默认关，避免改已有属性）。</summary>
        public bool WriteScaleAttr { get; set; }

        /// <summary>当前配置结构版本。1.3=默认图框文件夹指向真实 dwg、插入时克隆真实图框内容（修白框）。</summary>
        public const string CurrentVersion = "1.3";

        /// <summary>默认图框文件夹：用户 2026-12-13 指定的真实图框位置（A0-A4 dwg）。</summary>
        public const string DefaultTemplateFolder = @"C:\Users\Lenovo\Downloads\打印图框";

        public AutoFrameConfig()
        {
            Version = CurrentVersion; Enabled = true; TemplateFolder = DefaultTemplateFolder;
            ModelUnit = "mm"; DetectUnitFromInsunits = true;
            Region = new AFRegionOptions(); Scale = new AFScaleOptions();
            Placement = new AFPlacementOptions(); Frames = new List<AFFrameSpec>();
            FrameLayer = "K-AUTO-FRAME"; WriteScaleAttr = false;
        }

        public static string ConfigPath
        {
            get { return Path.Combine(FrameDir(), "auto-frame.json"); }
        }

        private static string FrameDir()
        {
            // 与现有图框库同根：%APPDATA%\MPlot
            string appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appdata, "MPlot");
        }

        public static AutoFrameConfig Current
        {
            get
            {
                AutoFrameConfig c = null;
                try
                {
                    if (File.Exists(ConfigPath))
                        c = MiniJson.ToObject<AutoFrameConfig>(File.ReadAllText(ConfigPath));
                }
                catch { }
                if (c == null) c = Default();
                // 存量升级：旧版本（<1.1）只有 4 个未校准模板，会导致「没有已校准模板」弹窗死结。
                // 升级时保留用户已经点过「已校准」的模板（含其真实尺寸），只补齐缺失的标准模板。
                Upgrade(c);
                if (c.Region == null) c.Region = new AFRegionOptions();
                if (c.Scale == null) c.Scale = new AFScaleOptions();
                if (c.Placement == null) c.Placement = new AFPlacementOptions();
                if (c.Frames == null) c.Frames = new List<AFFrameSpec>();
                return c;
            }
        }

        /// <summary>
        /// 标准图框来源：GB/T 14689 幅面尺寸（mm）。
        /// 横=H（宽>高），竖=V（高>宽）。有效绘图区按常规装订边推算：
        /// 左侧装订 25mm、其余三边 10mm，标题栏置于右侧/底部。
        /// ★ 这些是纸张标准值，不是某个设计院图框的实测值；作为「开箱即用」的默认，
        ///   标记 Calibrated=true 让用户能立即套框；用户从文件夹导入的真实图框仍需校准。
        /// </summary>
        public static AutoFrameConfig Default()
        {
            AutoFrameConfig c = new AutoFrameConfig();
            // ★ 用户定案（2026-12-13）：不要 A4（工程出图太小），只保留 A0-A3。
            //   横版（A0 最大）
            c.Frames.Add(MakeStd("A0-H", 1189, 841, true));
            c.Frames.Add(MakeStd("A1-H", 841, 594, true));
            c.Frames.Add(MakeStd("A2-H", 594, 420, true));
            c.Frames.Add(MakeStd("A3-H", 420, 297, true));
            // 竖版
            c.Frames.Add(MakeStd("A0-V", 841, 1189, false));
            c.Frames.Add(MakeStd("A1-V", 594, 841, false));
            c.Frames.Add(MakeStd("A2-V", 420, 594, false));
            c.Frames.Add(MakeStd("A3-V", 297, 420, false));
            // 默认固定 A1-H + 1:100
            c.Scale.Priority = 2;
            c.Scale.FixedFrame = "A1-H";
            c.Scale.FixedDenominator = 100;
            c.Scale.AllowRotate = false;
            return c;
        }

        /// <summary>标准幅面模板：landscape=true 宽>高；否则高>宽（竖版）。</summary>
        private static AFFrameSpec MakeStd(string name, double w, double h, bool landscape)
        {
            AFFrameSpec f = new AFFrameSpec();
            f.Name = name;
            f.BlockName = "";

            f.Unit = "mm";
            f.OuterW = w; f.OuterH = h;
            // 装订边左 25mm，其余 10mm；标题栏侧留 60mm 给标题栏避让
            double left = 25, other = 10, title = 60;
            f.ContentW = Math.Max(1, w - left - other - (landscape ? title : 0));
            f.ContentH = Math.Max(1, h - other * 2 - (landscape ? 0 : title));
            f.ContentOffsetX = left;
            f.ContentOffsetY = other;
            f.HasTitleBlock = true;
            f.TitleBlockSide = landscape ? "right" : "bottom";
            f.AllowRotate = false; // 标准横竖各一份，不再自动旋转
            f.Calibrated = true;   // 开箱即用：标准值即已校准
            return f;
        }

        /// <summary>
        /// 存量配置升级：旧版本只有 4 个未校准占位模板，直接用会弹「没有已校准模板」。
        /// 策略：用户已手动校准 true 的模板原样保留（尊重真实尺寸），其余标准模板用 1.1 全套重建。
        /// 只补标准幅面，不删除用户自定义块模板。
        /// </summary>
        private static void Upgrade(AutoFrameConfig c)
        {
            if (c == null) return;
            string v = c.Version ?? "";
            bool needUpgrade = string.CompareOrdinal(v, CurrentVersion) < 0;
            if (!needUpgrade) return;

            // 1.2 迁移（含从 1.0/1.1 跨版本升级）：
            //   · 删掉内置的 A4 标准模板（A4-H/A4-V，无 BlockName/TemplatePath 的纯标准项）；
            //     用户自己绑定了真实块或文件的 A4 模板保留。
            //   · 默认固定图框改 A1-H、比例 1:100；仅当旧配置从未显式选过固定图框时才套用，尊重用户既有选择。
            if (c.Frames != null)
            {
                List<AFFrameSpec> kept = new List<AFFrameSpec>();
                for (int i = 0; i < c.Frames.Count; i++)
                {
                    AFFrameSpec f = c.Frames[i];
                    if (f == null) continue;
                    bool isStdA4 = (string.Equals(f.Name, "A4-H", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(f.Name, "A4-V", StringComparison.OrdinalIgnoreCase))
                                && string.IsNullOrEmpty(f.BlockName)
                                && string.IsNullOrEmpty(f.TemplatePath);
                    if (!isStdA4) kept.Add(f);
                }
                c.Frames = kept;
            }
            // 旧版本(<1.2)若没有真正的固定图框选择，套用新默认值
            if (c.Scale != null && string.IsNullOrEmpty(c.Scale.FixedFrame))
            {
                c.Scale.Priority = 2;
                c.Scale.FixedFrame = "A1-H";
                c.Scale.FixedDenominator = 100;
                c.Scale.AllowRotate = false;
            }
            // 1.3 迁移：老配置的 TemplateFolder 指向内置空目录 AutoFrame\Frames（里面没有真实 dwg），
            //   导致插入时找不到图框文件只能画白框。改指向用户指定的真实图框文件夹。
            if (string.IsNullOrEmpty(c.TemplateFolder)
                || string.Equals(c.TemplateFolder, "AutoFrame\\Frames", StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(c.TemplateFolder))
                c.TemplateFolder = DefaultTemplateFolder;
            // 1.0/1.1 的老配置只有 4 个未校准占位模板时会弹「没有已校准模板」死结，
            // 补入 A0-A3 标准免校准模板（保留用户已校准/绑定真实块的项）。
            if (c.Frames == null || c.Frames.Count == 0)
            {
                c.Frames = Default().Frames;
            }
            else
            {
                AutoFrameConfig fresh = Default();
                for (int i = 0; i < fresh.Frames.Count; i++)
                {
                    AFFrameSpec sf = fresh.Frames[i];
                    bool exists = false;
                    for (int j = 0; j < c.Frames.Count; j++)
                        if (c.Frames[j] != null && string.Equals(c.Frames[j].Name, sf.Name, StringComparison.OrdinalIgnoreCase))
                        { exists = true; break; }
                    if (!exists) c.Frames.Add(sf);
                }
            }
            c.Version = CurrentVersion;
            c.Save();
        }

        public void Save()
        {
            try
            {
                string dir = Path.GetDirectoryName(ConfigPath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(ConfigPath, MiniJson.Stringify(this));
            }
            catch { }
        }
    }
}
