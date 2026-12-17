using System;

namespace MPlot
{
    /// <summary>
    /// 一张图纸的最终出纸尺寸与比例（v4.0.8 实测基准）。
    /// PaperWMm/PaperHMm 是横向（宽≥高）目标纸张尺寸；Rotated 表示图框纵向需要旋转 90° 打印。
    /// </summary>
    public sealed class SheetPrintSize
    {
        public double PaperWMm { get; set; }
        public double PaperHMm { get; set; }
        /// <summary>不含留白的比例分母（清单显示用，如 1:100）。</summary>
        public double BaseDen { get; set; }
        /// <summary>实际下发给 Plotter 的比例分母（自动模式下含 2mm 留白缩小因子）。</summary>
        public double PrintDen { get; set; }
        public bool Rotated { get; set; }
        /// <summary>目标纸张尺寸是否来自「实测外框 ÷ 有效比例」（非预设标称）。</summary>
        public bool FromMeasured { get; set; }
        /// <summary>★ v4.0.11：读不到真实插入比例，长度按默认 1:100 兜底算出来的。</summary>
        public bool ScaleDefaulted { get; set; }
        /// <summary>★ v4.0.11：默认 1:100 的幅面/短边校验未通过，比例待手动校准（清单标橙）。</summary>
        public bool ScaleNeedsCheck { get; set; }
        /// <summary>★ v4.0.11：比例按图框库里存过的纸张反推（用户校准并存库后同块名直接认）。</summary>
        public bool ScaleFromLibrary { get; set; }
        /// <summary>★ v4.0.12：目标纸张尺寸已吸附到识别命中的标准/加长预设标称值（用于对齐介质标称+2）。</summary>
        public bool PaperSnapped { get; set; }
        public bool Valid { get; set; }
    }

    /// <summary>
    /// 实测尺寸基准（v4.0.8，借鉴 MSteel 批打「实测范围多大就生成多大的纸」）。
    ///
    /// 旧链路把「识别出的预设幅面名」当基准：先吸附到预设表，再拿预设标称尺寸算比例和选纸；
    /// 只要吸附错一档，纸张、比例、白边全错。新链路：
    ///   ① 自动模式：有效比例 = 块参照插入比例（由块定义纸面尺寸还原），
    ///      目标纸张 = 图框实测外框 ÷ 有效比例 —— 幅面名只做显示标签；
    ///   ② 用户手工改过纸张（Preset/Custom）才以用户填的尺寸为目标，自动比例反过来适配它；
    ///   ③ 留白默认 2mm：纸张不放大，靠把打印比例再乘 (纸张/(纸张-2×留白)) 缩小内容实现；
    ///   ④ 本类不依赖 AutoCAD，纯逻辑可进 selftest。
    /// </summary>
    public static class PrintSizing
    {
        /// <summary>★ v4.0.11：块定义含比例、读不到真实插入比例时的默认兜底分母。</summary>
        public const double DefaultGuessDen = 100.0;

        private static readonly double[] CommonDen = {
            1, 1.25, 1.5, 2, 2.5, 3, 4, 5, 10, 15, 20, 25, 30, 40, 50, 60, 75,
            100, 125, 150, 200, 250, 300, 400, 500, 600, 750, 1000, 1500, 2000, 5000
        };

        /// <summary>解析一张图纸的目标纸张与比例。</summary>
        public static SheetPrintSize Resolve(SheetItem s, GlobalConfig cfg)
        {
            return Compute(s, cfg, false);
        }

        /// <summary>自动基准分母（忽略行级手动锁定，清单 SyncScaleCell 判断「填的值是否等于自动值」用）。</summary>
        public static double AutoDen(SheetItem s, GlobalConfig cfg)
        {
            if (s == null || cfg == null || cfg.ScaleMode != ScaleMode.AutoFromFrame) return 0;
            SheetPrintSize r = Compute(s, cfg, true);
            return r.Valid ? r.BaseDen : 0;
        }

        /// <summary>用户填写的纸张尺寸是否与当前自动识别的幅面标签不一致（用于清单高亮，超过 2mm 即算不一致）。</summary>
        public static bool LabelMismatch(SheetItem s, GlobalConfig cfg)
        {
            return LabelMismatch(s, cfg, null);
        }

        /// <summary>★ v4.0.23：带预计算尺寸的重载（清单刷新每行只解析一次，避免重复 Resolve）。</summary>
        public static bool LabelMismatch(SheetItem s, GlobalConfig cfg, SheetPrintSize r)
        {
            if (s == null || s.Config == null || s.Config.Paper == null) return false;
            PaperSpec p = s.Config.Paper;
            if (p.IsCustom) return false;
            if (r == null) r = Resolve(s, cfg);
            if (r == null || !r.Valid) return false;
            double pw = Math.Max(p.WidthMm, p.HeightMm), ph = Math.Min(p.WidthMm, p.HeightMm);
            double tw = Math.Max(r.PaperWMm, r.PaperHMm), th = Math.Min(r.PaperWMm, r.PaperHMm);
            return Math.Abs(pw - tw) > 2.0 || Math.Abs(ph - th) > 2.0;
        }

        private static SheetPrintSize Compute(SheetItem s, GlobalConfig cfg, bool ignoreManualLock)
        {
            SheetPrintSize r = new SheetPrintSize();
            r.BaseDen = 1;
            r.PrintDen = 1;
            r.Valid = false;
            if (s == null || cfg == null || s.Config == null) return r;
            FrameEntry fe = s.Config;
            PaperSpec paper = fe.Paper;
            r.Rotated = s.Rotated;

            double mw = s.ModelWMm > 0 ? s.ModelWMm : s.WidthMm;
            double mh = s.ModelHMm > 0 ? s.ModelHMm : s.HeightMm;
            bool hasModel = mw > 0 && mh > 0;
            double presetW = paper != null && paper.WidthMm > 0 ? paper.WidthMm : 0;
            double presetH = paper != null && paper.HeightMm > 0 ? paper.HeightMm : 0;
            if (!hasModel || paper == null || presetW <= 0 || presetH <= 0) return r;

            bool autoMode = cfg.ScaleMode == ScaleMode.AutoFromFrame;
            bool manualLocked = !ignoreManualLock && fe.ScaleDenominator > 0
                && (!autoMode || s.ManualScale);

            // ---- ① 自动模式且用户没有手工改过纸张：实测外框 ÷ 有效比例 ----
            // ★ v4.0.11：块定义不像纸面尺寸（比例已画进块里，如 92500×42000）且
            //   图框库里存过合法纸张（用户校准/存库）时，库纸张优先于默认 1:100，
            //   走下面 ② 以库纸张为目标反推比例——「存图框库后同块名直接认」。
            bool libPaperAuthoritative = autoMode && !s.PaperManualOverride && s.PaperFromLibrary
                && !IsBlockDefSane(s, mw, mh)
                && presetW >= 10 && presetW <= 5000 && presetH >= 10 && presetH <= 5000;
            if (autoMode && !s.PaperManualOverride && !libPaperAuthoritative)
            {
                bool defaulted = false, needsCheck = false;
                double den = manualLocked
                    ? fe.ScaleDenominator
                    : AutoBaseDen(s, mw, mh, paper, out defaulted, out needsCheck);
                if (!manualLocked)
                {
                    r.ScaleDefaulted = defaulted;
                    r.ScaleNeedsCheck = needsCheck;
                }
                if (den > 0 && !double.IsNaN(den) && !double.IsInfinity(den))
                {
                    double rawW = mw / den, rawH = mh / den;
                    double pw = Math.Max(rawW, rawH), ph = Math.Min(rawW, rawH);
                    if (pw >= 10 && ph >= 10 && pw <= 10000 && ph <= 10000)
                    {
                        // ★ v4.0.12：实测尺寸命中标准/加长预设（容差 2%/3mm）时吸附到预设标称值。
                        //   介质表按「标称+2mm」预置，吸附后目标=标称、页面=标称+2，尺寸和比例都稳定；
                        //   任意非标加长（如 925×420）命中不了预设，仍按实测原样出。
                        PaperSpec snap = PaperPresets.Guess(pw, ph);
                        if (snap != null && !snap.IsCustom)
                        {
                            pw = Math.Max(snap.WidthMm, snap.HeightMm);
                            ph = Math.Min(snap.WidthMm, snap.HeightMm);
                            r.PaperSnapped = true;
                        }
                        r.PaperWMm = pw;
                        r.PaperHMm = ph;
                        r.BaseDen = den;
                        r.PrintDen = ApplyMarginDen(den, pw, ph, cfg.WindowMarginMm, manualLocked);
                        // ★ v4.0.12：竖向判定用图形的「视觉方向」（WCS 外框宽高），不能用块局部宽高：
                        //   横向图框块旋转 90° 插入成竖向时，局部仍是 841×594 → 旧实现判成横向，
                        //   结果纵向图框按横向纸、不旋转打出去，只打出两条竖边（真机截图）。
                        r.Rotated = cfg.RotateToBestFit && FrameIsPortrait(s, mw, mh) && (pw / ph > 1.15);
                        r.FromMeasured = true;
                        r.Valid = true;
                        return r;
                    }
                }
                // 实测解析失败（如异常尺寸）：退回下面按预设尺寸算，避免整张打不了
            }

            // ---- ② 用户手工改过纸张 / 非自动模式 / 库纸张优先：以预设或自定义尺寸为目标 ----
            double w = presetW, h = presetH;
            double baseDen;
            if (cfg.ScaleMode == ScaleMode.AutoFromFrame)
            {
                baseDen = manualLocked ? fe.ScaleDenominator : FitDen(mw, mh, w, h);
                if (baseDen <= 0 || double.IsNaN(baseDen) || double.IsInfinity(baseDen)) baseDen = 1;
            }
            else if (cfg.ScaleMode == ScaleMode.Custom)
            {
                baseDen = cfg.CustomScaleDenominator > 0 ? cfg.CustomScaleDenominator : 1;
            }
            else
            {
                // ScaleToFit / OneToOne：比例不按数字分母算
                baseDen = 1;
            }

            r.PaperWMm = w;
            r.PaperHMm = h;
            r.BaseDen = baseDen;
            r.PrintDen = cfg.ScaleMode == ScaleMode.AutoFromFrame
                ? ApplyMarginDen(baseDen, w, h, cfg.WindowMarginMm, manualLocked)
                : baseDen;
            r.Rotated = cfg.RotateToBestFit && FrameIsPortrait(s, mw, mh) && (w / h > 1.15);
            r.FromMeasured = false;
            r.ScaleFromLibrary = libPaperAuthoritative;
            r.Valid = true;
            return r;
        }

        /// <summary>图框在图纸上的视觉方向是否竖向：WCS 实测宽高有效时以它为准（块旋转 90° 也能正确判断），
        /// 否则退回块局部宽高比。</summary>
        private static bool FrameIsPortrait(SheetItem s, double mw, double mh)
        {
            if (s != null && s.WidthMm > 0 && s.HeightMm > 0
                && s.WindowWcs.MaxPoint.X > s.WindowWcs.MinPoint.X
                && s.WindowWcs.MaxPoint.Y > s.WindowWcs.MinPoint.Y)
                return s.WidthMm / s.HeightMm < 0.85;
            if (mw <= 0 || mh <= 0) return false;
            return mw / mh < 0.85;
        }

        /// <summary>留白通过「比例再缩小」实现：纸张保持目标尺寸不动，内容缩到 纸张−2×留白 内。</summary>
        private static double ApplyMarginDen(double baseDen, double w, double h, double marginMm, bool manualLocked)
        {
            if (baseDen <= 0) return 1;
            if (manualLocked) return baseDen;   // 手填比例保持精确，不叠加留白因子
            double m = marginMm;
            if (m <= 0 || w <= 2 * m || h <= 2 * m) return baseDen;
            double factor = Math.Max(w / (w - 2 * m), h / (h - 2 * m));
            return baseDen * factor;
        }

        /// <summary>块定义局部尺寸是否在纸面合理范围（30~5000mm）；超过说明比例画进了块里。</summary>
        private static bool IsBlockDefSane(SheetItem s, double mw, double mh)
        {
            double sx = s.InsertScaleX > 0 ? s.InsertScaleX : 0;
            double sy = s.InsertScaleY > 0 ? s.InsertScaleY : 0;
            double bw = s.BlockWMm > 0 ? s.BlockWMm : (sx > 0 ? mw / sx : mw);
            double bh = s.BlockHMm > 0 ? s.BlockHMm : (sy > 0 ? mh / sy : mh);
            return bw >= 30 && bw <= 5000 && bh >= 30 && bh <= 5000;
        }

        /// <summary>
        /// 自动比例分母（按块定义还原插入比例）。v4.0.11 顺序：
        ///   ① 块定义是纸面尺寸（30~5000mm）且读得到插入比例 → 直接用插入比例（1:50/1:150 不被带错）；
        ///   ② 块定义含比例（>5000mm）→ 标准/加长预设反推（1:100 画成 84100 等可还原）；
        ///   ③ 仍不行（任意加长预设套不上）→ 默认 1:100，并校验换算后短边/幅面是否合法：
        ///      合法=按 1:100 用并标记「默认」；不合法=needsCheck 标橙待手动校准。
        /// </summary>
        private static double AutoBaseDen(SheetItem s, double mw, double mh, PaperSpec label,
                                          out bool defaulted, out bool needsCheck)
        {
            defaulted = false;
            needsCheck = false;
            double sx = s.InsertScaleX > 0 ? s.InsertScaleX : 0;
            double sy = s.InsertScaleY > 0 ? s.InsertScaleY : 0;
            double bw = s.BlockWMm > 0 ? s.BlockWMm : (sx > 0 ? mw / sx : mw);
            double bh = s.BlockHMm > 0 ? s.BlockHMm : (sy > 0 ? mh / sy : mh);
            bool blockSane = bw >= 30 && bw <= 5000 && bh >= 30 && bh <= 5000;
            if (blockSane && sx > 0 && sy > 0)
            {
                double d = Math.Max(sx, sy);
                return SnapCommon(d, 0.002);
            }

            // ② 块定义内含比例（如 1:100 画成 74300×42000）：先按常见比例反推，
            //    能命中标准/加长预设（含 MSteel 长边分数档）就用反推出来的比例。
            //    ★ v4.0.12：这一步必须放在「按库标签适配」之前——旧实现直接按库里的 A1 适配，
            //    把 A1+1/4（1051×594 @1:100）算成 1:125、A1+1/2 算成 1:150（真机截图），
            //    库标签只该在几何完全对不上预设时做兜底参考。
            foreach (double d in CommonDen)
            {
                if (d <= 0) continue;
                double w = mw / d, h = mh / d;
                if (w < 50 || h < 50 || w > 5000 || h > 5000) continue;
                PaperSpec g = PaperPresets.Guess(w, h);
                if (g != null && !g.IsCustom) return d;
            }
            // ③ 标签适配：只有算出来的比例是常见出图比例（1:50/1:100/1:125/1:150…）才采信，
            //    否则就是库标签与几何不符（如库写 A1、实际是任意加长），不能拿它硬套。
            if (label != null && !label.IsCustom && label.WidthMm > 0 && label.HeightMm > 0)
            {
                double d0 = FitDen(mw, mh, label.WidthMm, label.HeightMm);
                if (d0 > 0 && IsCommonDen(SnapCommon(d0, 0.004))) return d0;
            }
            // ④ 读不到真实插入比例、预设标签都还原不出比例：默认 1:100，并验算出来的幅面是否合法。
            defaulted = true;
            double gw = mw / DefaultGuessDen, gh = mh / DefaultGuessDen;
            if (!LooksLikeLegalPaper(gw, gh)) needsCheck = true;
            return DefaultGuessDen;
        }

        /// <summary>是否常见出图比例（吸附后与原值误差 0.4% 内）。</summary>
        private static bool IsCommonDen(double d)
        {
            if (d <= 0) return false;
            foreach (double c in CommonDen)
                if (Math.Abs(d - c) / c <= 0.004) return true;
            return false;
        }

        /// <summary>v4.0.11：默认 1:100 换算后的尺寸是否像合法幅面（标准档，或短边对得上基档的加长档）。</summary>
        private static bool LooksLikeLegalPaper(double w, double h)
        {
            if (w <= 0 || h <= 0) return false;
            double lo = Math.Min(w, h), hi = Math.Max(w, h);
            if (lo < 10 || hi > 5000) return false;
            if (hi < lo * 1.15) return false;
            string ext;
            if (PaperPresets.IsExtendedLike(w, h, out ext)) return true;
            PaperSpec g = PaperPresets.Guess(w, h);
            return g != null && !g.IsCustom;
        }

        /// <summary>让内容刚好装进目标纸的比例分母；纵向图框 vs 横向目标纸时先交换模型宽高。</summary>
        private static double FitDen(double mw, double mh, double targetW, double targetH)
        {
            if (mw <= 0 || mh <= 0 || targetW <= 0 || targetH <= 0) return 0;
            bool rotated = (mw / mh < 0.85) && (targetW / targetH > 1.15);
            double ew = rotated ? mh : mw;
            double eh = rotated ? mw : mh;
            double r = Math.Max(ew / targetW, eh / targetH);
            if (r <= 0 || double.IsNaN(r) || double.IsInfinity(r)) return 0;
            // 仅吸附到「更大且 0.3% 以内」的常见比例（吸附后内容只会更小，绝不超出纸张）
            double best = r;
            foreach (double c in CommonDen)
            {
                if (c < r - 1e-9) continue;
                if ((c - r) / c >= 0.003) continue;
                if (ew / c <= targetW + 1e-6 && eh / c <= targetH + 1e-6 && c < best) best = c;
            }
            return best;
        }

        private static double SnapCommon(double d, double tol)
        {
            if (d <= 0) return 1;
            foreach (double c in CommonDen)
                if (Math.Abs(d - c) / c <= tol) return c;
            return d;
        }
    }
}
