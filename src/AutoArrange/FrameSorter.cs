using System;
using System.Collections.Generic;
using System.Linq;

namespace MPlot.AutoArrange
{
    /// <summary>
    /// 自动编排「真正的自动排序」（v3.6.7 新增）。
    ///
    /// 刻意做成纯逻辑类：不引用任何 AutoCAD 类型，selftest 可以直接编译断言，
    /// 真机只是把 SheetItem.WindowWcs 的中心/尺寸喂进来。
    ///
    /// 六种模式的定义（主轴 = 分组轴，次轴 = 组内顺序）：
    ///   RowFirst / LeftToRight       : 按行（Y 降序分行），行内 X 升序（左到右）
    ///   RightToLeft                  : 按行分行，行内 X 降序（右到左）
    ///   ColumnFirst / TopToBottom    : 按列（X 升序分列），列内 Y 降序（上到下）
    ///   BottomToTop                  : 按列分列，列内 Y 升序（下到上）
    /// 默认 RowFirst = 先按行、再按列。
    ///
    /// 同一行/列不要求坐标完全相等：按图框短边的比例算容差（可配置），
    /// 用组内滚动均值当代表值，避免误差累计把一整行拆成两行。
    /// 旋转图框的 WindowWcs 是轴对齐外接框，中心仍然可靠；宽高互换不影响短边容差。
    /// </summary>
    internal static class FrameSorter
    {
        public enum SortMode
        {
            LeftToRight,
            RightToLeft,
            TopToBottom,
            BottomToTop,
            RowFirst,
            ColumnFirst
        }

        public sealed class Item
        {
            /// <summary>稳定标识（用图框句柄），只用于打破完全同坐标的平局。</summary>
            public string Key;
            /// <summary>图框有效边界中心 X。</summary>
            public double X;
            /// <summary>图框有效边界中心 Y。</summary>
            public double Y;
            /// <summary>图框宽（图形单位）。</summary>
            public double Width;
            /// <summary>图框高（图形单位）。</summary>
            public double Height;
            /// <summary>旋转角（度）。仅记录，不参与排序判据。</summary>
            public double Rotation;
        }

        public sealed class Options
        {
            public SortMode Mode = SortMode.RowFirst;
            /// <summary>同行/同列容差 = 图框短边均值 × 本比例。默认 0.5。</summary>
            public double ToleranceRatio = 0.5;
            /// <summary>容差下限（图形单位），防止 0/极小尺寸图框把容差压成 0。</summary>
            public double MinTolerance = 1.0;
        }

        /// <summary>返回排好序的新列表（不修改传入集合）。</summary>
        public static List<Item> Sort(IEnumerable<Item> source, Options opt)
        {
            List<Item> result = new List<Item>();
            if (source == null) return result;
            if (opt == null) opt = new Options();

            List<Item> items = source.Where(i => i != null && !string.IsNullOrEmpty(i.Key)).ToList();
            if (items.Count <= 1) { result.AddRange(items); return result; }

            // 「从左到右 / 从右到左 / 先按行」= 行优先（主轴 Y 分行，行内按 X）；
            // 「从上到下 / 从下到上 / 先按列」= 列优先（主轴 X 分列，列内按 Y）。
            bool rowMajor = opt.Mode == SortMode.LeftToRight
                            || opt.Mode == SortMode.RightToLeft
                            || opt.Mode == SortMode.RowFirst;
            bool xDesc = opt.Mode == SortMode.RightToLeft;
            bool yDesc = opt.Mode != SortMode.BottomToTop;
            double tol = ComputeTolerance(items, opt);

            // ① 主轴排序：行优先时 Y 大（上）的行在前；列优先时 X 小（左）的列在前。
            List<Item> ordered = items
                .OrderBy(i => rowMajor ? -i.Y : i.X)
                .ThenBy(i => i.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // ② 按主轴相邻差值分组；组内代表值滚动取均值，抑制误差累计。
            List<List<Item>> groups = new List<List<Item>>();
            List<Item> current = null;
            double representative = 0;
            foreach (Item it in ordered)
            {
                double v = rowMajor ? it.Y : it.X;
                if (current == null || Math.Abs(v - representative) > tol)
                {
                    current = new List<Item>();
                    groups.Add(current);
                    representative = v;
                }
                current.Add(it);
                double sum = 0;
                for (int k = 0; k < current.Count; k++) sum += rowMajor ? current[k].Y : current[k].X;
                representative = sum / current.Count;
            }

            // ③ 组内按次轴排序：X 组（同列）内从上到下；Y 组（同行）内从左到右。
            foreach (List<Item> g in groups)
            {
                IEnumerable<Item> seq = rowMajor
                    ? (xDesc
                        ? g.OrderByDescending(i => i.X).ThenBy(i => i.Key, StringComparer.OrdinalIgnoreCase)
                        : g.OrderBy(i => i.X).ThenBy(i => i.Key, StringComparer.OrdinalIgnoreCase))
                    : (yDesc
                        ? g.OrderBy(i => -i.Y).ThenBy(i => i.Key, StringComparer.OrdinalIgnoreCase)
                        : g.OrderBy(i => i.Y).ThenBy(i => i.Key, StringComparer.OrdinalIgnoreCase));
                result.AddRange(seq);
            }
            return result;
        }

        /// <summary>返回排序后元素在原列表中的下标（UI 重排 _records 用）。</summary>
        public static List<int> SortIndexes(IEnumerable<Item> source, Options opt)
        {
            List<Item> src = source == null ? new List<Item>() : source.ToList();
            List<Item> sorted = Sort(src, opt);
            List<int> indexes = new List<int>();
            foreach (Item it in sorted)
                for (int i = 0; i < src.Count; i++)
                    if (object.ReferenceEquals(src[i], it)) { indexes.Add(i); break; }
            return indexes;
        }

        private static double ComputeTolerance(List<Item> items, Options opt)
        {
            double ratio = opt.ToleranceRatio > 0 ? opt.ToleranceRatio : 0.5;
            double min = opt.MinTolerance > 0 ? opt.MinTolerance : 1.0;
            double sum = 0;
            int n = 0;
            foreach (Item it in items)
            {
                double shortSide = Math.Min(Math.Abs(it.Width), Math.Abs(it.Height));
                if (shortSide > 0) { sum += shortSide; n++; }
            }
            double avgShort = n == 0 ? 0 : sum / n;
            return Math.Max(min, avgShort * ratio);
        }
    }
}
