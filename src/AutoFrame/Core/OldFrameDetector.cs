using System;
using System.Collections.Generic;

namespace MPlot.AutoFrame.Core
{
    /// <summary>
    /// V2 批量替换图框：旧图框识别（纯逻辑，不依赖 AutoCAD / 块名）。
    /// ★ 设计要点（2026-12-13 用户定案）：
    ///   1) 旧框来自「其他设计院」，块名是中文/任意名，绝不能靠块名匹配——只按几何特征判定；
    ///   2) 标准 A0-A3 幅面宽高比都≈√2(1.414)，比例无关（图框常被按出图比例放大插入），
    ///      所以用「长边/短边」接近 √2 + 绝对尺寸足够大来判定，不用固定 mm 尺寸；
    ///   3) 只识别「大块参照」或「大闭合矩形」，宁可漏判让用户手动框选补充，也不误伤设备块/图形。
    /// </summary>
    public static class OldFrameDetector
    {
        /// <summary>√2 附近的标准幅面长宽比容差（A0-A3 横竖都≈1.414）。</summary>
        public const double DefaultAspectTol = 0.18;
        /// <summary>旧框短边最小尺寸（图形单位/mm）——过滤设备块、表格、小图形。A3@1:50 短边≈14850。</summary>
        public const double DefaultMinShortSide = 8000;

        /// <summary>
        /// 矩形是否像一张标准幅面图框：长宽比接近 √2 且短边足够大。
        /// 比例无关：图框按 1:100 放大后比例不变，故只看比值与相对大小。
        /// </summary>
        public static bool IsPaperLike(AFRect box, double minShortSide, double aspectTol)
        {
            if (box == null || !box.IsValid) return false;
            if (!(minShortSide > 0)) minShortSide = DefaultMinShortSide;
            if (!(aspectTol > 0)) aspectTol = DefaultAspectTol;
            double w = box.Width, h = box.Height;
            double shortSide = Math.Min(w, h), longSide = Math.Max(w, h);
            if (shortSide < minShortSide) return false;
            double ratio = shortSide > 0 ? longSide / shortSide : 0;
            return Math.Abs(ratio - 1.41421356) <= aspectTol;
        }

        /// <summary>使用默认阈值的便捷重载。</summary>
        public static bool IsPaperLike(AFRect box)
        {
            return IsPaperLike(box, DefaultMinShortSide, DefaultAspectTol);
        }

        /// <summary>
        /// 从扫描实体里挑出「疑似旧图框」的块参照 / 闭合矩形，每个生成一个 Source="oldframe" 的区域。
        /// ★ 排除设备块、已被识别为本院图框的实体、以及太小/比例不符的实体。
        /// </summary>
        public static List<AFRegion> Detect(List<AFEntity> entities, double minShortSide, double aspectTol)
        {
            List<AFRegion> res = new List<AFRegion>();
            if (entities == null) return res;
            for (int i = 0; i < entities.Count; i++)
            {
                AFEntity e = entities[i];
                if (e == null || e.Box == null || !e.Box.IsValid) continue;
                if (e.IsDeviceBlock || e.IsFrame || e.IsXref) continue;
                // 只看宿主级块参照或闭合矩形：院框图框绝大多数是块，散线图框至少有个闭合外框。
                if (!e.IsBlockRef && !e.IsClosedOutline) continue;
                if (!IsPaperLike(e.Box, minShortSide, aspectTol)) continue;

                AFRegion r = new AFRegion();
                r.Id = res.Count + 1;
                r.Source = "oldframe";
                r.Status = "ok";
                r.Box = e.Box.Clone();
                r.Name = "旧图框" + r.Id.ToString("00");
                r.Members.Add(e);
                r.EntityCount = 1;
                r.AspectRatio = e.Box.Width >= e.Box.Height
                    ? e.Box.Width / Math.Max(1, e.Box.Height)
                    : e.Box.Height / Math.Max(1, e.Box.Width);
                r.Note = (e.IsBlockRef ? "块参照 " : "闭合矩形 ") + (e.BlockName ?? "");
                res.Add(r);
            }
            return res;
        }

        /// <summary>去重：中心与外框都高度重合的旧框只保留一个（块参照 + 散线外框常被重复识别）。</summary>
        public static List<AFRegion> Dedup(List<AFRegion> regions, double centerTol)
        {
            List<AFRegion> res = new List<AFRegion>();
            if (regions == null) return res;
            if (!(centerTol > 0)) centerTol = 50;
            for (int i = 0; i < regions.Count; i++)
            {
                AFRegion r = regions[i];
                if (r == null || r.Box == null) continue;
                bool dup = false;
                for (int j = 0; j < res.Count; j++)
                {
                    AFRegion k = res[j];
                    if (k == null || k.Box == null) continue;
                    double dc = Math.Sqrt(
                        Math.Pow(r.Box.CenterX - k.Box.CenterX, 2) +
                        Math.Pow(r.Box.CenterY - k.Box.CenterY, 2));
                    if (dc <= centerTol && Math.Abs(r.Box.Width - k.Box.Width) <= centerTol
                        && Math.Abs(r.Box.Height - k.Box.Height) <= centerTol)
                    {
                        dup = true;
                        // 块参照优先保留（信息更全：含标题栏属性）
                        if (r.Members.Count > 0 && r.Members[0].IsBlockRef
                            && (k.Members.Count == 0 || !k.Members[0].IsBlockRef))
                            res[j] = r;
                        break;
                    }
                }
                if (!dup) res.Add(r);
            }
            // 重新编号，保证 Seq 连续
            for (int i = 0; i < res.Count; i++) res[i].Id = i + 1;
            return res;
        }
    }
}
