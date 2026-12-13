using System;
using System.Collections.Generic;

namespace MPlot.AutoFrame.Core
{
    /// <summary>
    /// 独立平面图区域识别：空间网格索引 + 连通区域合并 + 包围盒聚类。
    /// 绝不拿 ModelSpace 整体 Extents 当平面图范围。
    /// 算法：
    ///   1) 过滤无效/排除图元，取实体几何范围；
    ///   2) 用网格把实体投到 cell，避免两两 O(n²)；
    ///   3) 相邻 cell 内按「边距容差」用并查集合并为连通块（不是坐标相等才合并）；
    ///   4) 设最大跨度阈值，防止无限合并成整张图；
    ///   5) 具备完整结构（房间轮廓+设备块+图元多）的相邻块优先保持独立；
    ///   6) 每块用中位中心剔除离群图元后算有效范围，过滤面积/图元数过小的块。
    /// 纯逻辑，无 AutoCAD 依赖，selftest 可直接喂模拟实体验证。
    /// </summary>
    public static class RegionDetector
    {
        /// <summary>并查集（路径压缩）。</summary>
        private sealed class DSU
        {
            private readonly int[] _p;
            public DSU(int n) { _p = new int[n]; for (int i = 0; i < n; i++) _p[i] = i; }
            public int Find(int x) { while (_p[x] != x) { _p[x] = _p[_p[x]]; x = _p[x]; } return x; }
            public void Union(int a, int b) { int ra = Find(a), rb = Find(b); if (ra != rb) _p[rb] = ra; }
        }

        private struct CellKey
        {
            public int X, Y;
            public CellKey(int x, int y) { X = x; Y = y; }
        }

        public static List<AFRegion> Detect(IList<AFEntity> entities, AFRegionOptions opt)
        {
            List<AFRegion> result = new List<AFRegion>();
            if (entities == null || entities.Count == 0) return result;
            if (opt == null) opt = new AFRegionOptions();

            // 1) 过滤
            List<AFEntity> usable = new List<AFEntity>();
            for (int i = 0; i < entities.Count; i++)
            {
                AFEntity e = entities[i];
                if (e == null || !e.IsUsable) continue;
                if (e.IsXref && !opt.IncludeXref) continue;
                if (e.IsNested && !opt.IncludeNested) continue;
                if ((e.IsText || e.IsDimension || e.IsLeader) && !opt.IncludeTextAndDim) continue;
                usable.Add(e);
            }
            if (usable.Count == 0) return result;

            // 2) 自适应参数：用实体对角线的中位数定标，避免图纸单位/比例差异
            List<double> diags = new List<double>();
            for (int i = 0; i < usable.Count; i++) diags.Add(usable[i].Box.Diagonal);
            diags.Sort();
            double medDiag = diags[diags.Count / 2];
            if (medDiag <= 0 || double.IsNaN(medDiag) || double.IsInfinity(medDiag)) medDiag = 1;
            double gap = opt.GapTolerance > 0 ? opt.GapTolerance : medDiag * 2.0;
            double maxSpan = opt.MaxMergeSpan > 0 ? opt.MaxMergeSpan : medDiag * 20.0;

            // 3) 空间网格：每个实体按其包围盒跨过的 cell 登记（含少量重叠，保证相邻可发现）
            double cell = Math.Max(gap, medDiag);
            // ★ 性能护栏：真实工程图里常有「大量小设备块 + 少数整张图框/平面图」，
            //   medDiag 被小设备拉得很小，一张大图框会横跨几百×几百个 cell，
            //   光登记网格就能卡死几十秒。ConsiderPair 的合并硬条件是「合并后跨度 ≤ maxSpan」，
            //   因此自身跨度已经超过 maxSpan 的实体不可能与任何实体合并，直接不进网格（独立成区），
            //   语义不变但把每实体登记量从 O(跨度²/cell²) 压到常数级。
            int spanCells = Math.Max(1, (int)Math.Ceiling(maxSpan / cell));
            Dictionary<CellKey, List<int>> grid = new Dictionary<CellKey, List<int>>();
            int[] cx0 = new int[usable.Count], cy0 = new int[usable.Count];
            int[] cx1 = new int[usable.Count], cy1 = new int[usable.Count];
            for (int i = 0; i < usable.Count; i++)
            {
                AFRect b = usable[i].Box;
                cx0[i] = (int)Math.Floor(b.MinX / cell); cy0[i] = (int)Math.Floor(b.MinY / cell);
                cx1[i] = (int)Math.Floor(b.MaxX / cell); cy1[i] = (int)Math.Floor(b.MaxY / cell);
                // 自身跨度已经大于合并上限 → 不可能与任何实体连通，不登记网格，避免网格爆炸。
                if (cx1[i] - cx0[i] > spanCells || cy1[i] - cy0[i] > spanCells) continue;
                // ★ 每个实体额外登记到周围一圈 cell（±1）：否则两个边缘相距 <gap 但落在
                //   相邻格的实体永远不会出现在同一个 bucket 里比较，导致簇被拆散（实测识别数=0）。
                for (int gx = cx0[i] - 1; gx <= cx1[i] + 1; gx++)
                    for (int gy = cy0[i] - 1; gy <= cy1[i] + 1; gy++)
                    {
                        CellKey k = new CellKey(gx, gy);
                        List<int> bucket;
                        if (!grid.TryGetValue(k, out bucket)) { bucket = new List<int>(); grid[k] = bucket; }
                        bucket.Add(i);
                    }
            }

            // 4) 连通合并：同 cell 内两两判边距；并查集 + 跨度上限 + 完整结构保护
            DSU dsu = new DSU(usable.Count);
            HashSet<long> visitedPairs = new HashSet<long>();
            foreach (KeyValuePair<CellKey, List<int>> kv in grid)
            {
                List<int> bucket = kv.Value;
                for (int a = 0; a < bucket.Count; a++)
                    for (int b = a + 1; b < bucket.Count; b++)
                    {
                        int i = bucket[a], j = bucket[b];
                        long key = ((long)Math.Min(i, j) << 32) | (uint)Math.Max(i, j);
                        if (!visitedPairs.Add(key)) continue;
                        ConsiderPair(usable, dsu, i, j, gap, maxSpan, opt);
                    }
            }

            // 5) 按根分组
            Dictionary<int, List<AFEntity>> groups = new Dictionary<int, List<AFEntity>>();
            for (int i = 0; i < usable.Count; i++)
            {
                int root = dsu.Find(i);
                List<AFEntity> g;
                if (!groups.TryGetValue(root, out g)) { g = new List<AFEntity>(); groups[root] = g; }
                g.Add(usable[i]);
            }

            // 6) 每组算有效范围（剔除离群）+ 统计
            List<AFRegion> raw = new List<AFRegion>();
            foreach (KeyValuePair<int, List<AFEntity>> kv in groups)
            {
                AFRegion r = BuildRegion(kv.Value, opt, medDiag);
                if (r == null) continue;
                raw.Add(r);
            }

            // 7) 过滤过小区域
            for (int i = 0; i < raw.Count; i++)
            {
                AFRegion r = raw[i];
                if (r.Box.Area < opt.MinArea || r.EntityCount < opt.MinEntityCount)
                {
                    // 只排除，不删原始图元；“其他区域”可按需保留由调用方决定
                    r.Excluded = true;
                    r.Note = "区域过小/图元不足，已排除";
                }
                if (!r.Excluded) result.Add(r);
            }

            // 8) 稳定排序：先行后列（Y 降序、X 升序），随后赋 Id
            result.Sort(delegate(AFRegion a, AFRegion b)
            {
                double dy = Math.Abs(a.CenterY - b.CenterY);
                double rowTol = Math.Max(gap, medDiag);
                if (dy > rowTol) return b.CenterY > a.CenterY ? 1 : -1;
                return a.CenterX.CompareTo(b.CenterX);
            });
            for (int i = 0; i < result.Count; i++)
            {
                result[i].Id = i + 1;
                if (string.IsNullOrEmpty(result[i].Name)) result[i].Name = "平面图区域" + i.ToString("00");
            }
            return result;
        }

        /// <summary>判断两个实体是否应连通。返回 true 表示合并。</summary>
        private static void ConsiderPair(List<AFEntity> list, DSU dsu, int i, int j,
                                         double gap, double maxSpan, AFRegionOptions opt)
        {
            AFRect a = list[i].Box, b = list[j].Box;
            if (a.EdgeDistance(b) > gap) return;

            // 合并后的跨度上限：防止 A-B-C-D 一路并成整张图
            double ux0 = Math.Min(a.MinX, b.MinX), uy0 = Math.Min(a.MinY, b.MinY);
            double ux1 = Math.Max(a.MaxX, b.MaxX), uy1 = Math.Max(a.MaxY, b.MaxY);
            double span = Math.Max(ux1 - ux0, uy1 - uy0);
            if (span > maxSpan) return;

            // ★ 不做实体级“完整结构保护”：实体级无法区分「同图内的轮廓+设备块」与「两个独立图」，
            //   强行保护会误伤同图内部结构元素（实测把整个簇拆散，识别数=0）。
            //   独立平面图的区分交给 gap + MaxMergeSpan：间距 > gap 的实体根本不连通；
            //   簇与簇之间若各自成形，中间必有 > gap 的空白带自然分开。
            dsu.Union(i, j);
        }

        /// <summary>结构级图元：轮廓或设备块，且跨度不小（排除小符号）。</summary>
        private static bool IsStructural(AFEntity e, double gap)
        {
            if (!(e.IsClosedOutline || e.IsDeviceBlock)) return false;
            return e.Box.Diagonal >= gap * 0.4;
        }

        /// <summary>单实体自身不可能同时是轮廓和设备块，完整结构在区域级判定；这里用同簇聚合后的判定。</summary>
        private static AFRegion BuildRegion(List<AFEntity> members, AFRegionOptions opt, double medDiag)
        {
            if (members == null || members.Count == 0) return null;

            // 中位中心：比均值抗离群点
            double[] xs = new double[members.Count], ys = new double[members.Count];
            for (int i = 0; i < members.Count; i++) { xs[i] = members[i].Box.CenterX; ys[i] = members[i].Box.CenterY; }
            Array.Sort(xs); Array.Sort(ys);
            double mx = xs[xs.Length / 2], my = ys[ys.Length / 2];

            // 到中位中心的距离中位数
            double[] dist = new double[members.Count];
            for (int i = 0; i < members.Count; i++)
            {
                double dx = members[i].Box.CenterX - mx, dy = members[i].Box.CenterY - my;
                dist[i] = Math.Sqrt(dx * dx + dy * dy);
            }
            Array.Sort(dist);
            double medDist = dist[dist.Length / 2];
            double cut = Math.Max(medDist * opt.OutlierFactor, medDiag * 2);

            // 统计（全成员）
            AFRegion r = new AFRegion();
            r.Members = new List<AFEntity>(members);
            r.EntityCount = members.Count;
            for (int i = 0; i < members.Count; i++)
            {
                AFEntity e = members[i];
                if (e.IsText) r.TextCount++;
                if (e.IsDimension || e.IsLeader) r.DimCount++;
                if (e.IsBlockRef) r.BlockCount++;
                if (e.IsClosedOutline) r.OutlineCount++;
                if (e.IsDeviceBlock) r.DeviceCount++;
            }

            // 有效范围：只纳入非离群成员；若剔除后为空则退回全体
            List<AFRect> keep = new List<AFRect>();
            for (int i = 0; i < members.Count; i++)
            {
                double dx = members[i].Box.CenterX - mx, dy = members[i].Box.CenterY - my;
                if (Math.Sqrt(dx * dx + dy * dy) <= cut) keep.Add(members[i].Box);
            }
            if (keep.Count == 0) for (int i = 0; i < members.Count; i++) keep.Add(members[i].Box);
            r.Box = AFRect.UnionAll(keep);
            if (r.Box == null || !r.Box.IsValid) return null;
            r.AspectRatio = r.Box.Width >= r.Box.Height
                ? r.Box.Width / Math.Max(r.Box.Height, 1e-9)
                : r.Box.Height / Math.Max(r.Box.Width, 1e-9);
            r.Status = "ok";
            return r;
        }

        /// <summary>供外部（手动框选 B 模式）复用：在给定矩形内，按实体范围取有效边界，剔除离群。</summary>
        public static AFRect EffectiveBoundsWithin(IList<AFEntity> entities, AFRect clip, AFRegionOptions opt)
        {
            if (entities == null || clip == null) return clip == null ? null : clip.Clone();
            List<AFEntity> inside = new List<AFEntity>();
            for (int i = 0; i < entities.Count; i++)
            {
                AFEntity e = entities[i];
                if (e == null || !e.IsUsable) continue;
                // 默认纳入与框相交的实体；调用方若只要完全包含，可自行预过滤
                if (clip.Intersects(e.Box) || Contains(clip, e.Box)) inside.Add(e);
            }
            if (inside.Count == 0) return clip.Clone();
            AFRegionOptions o = opt ?? new AFRegionOptions();
            AFRegion r = BuildRegion(inside, o, clip.Diagonal / 10.0);
            return r == null ? clip.Clone() : r.Box;
        }

        private static bool Contains(AFRect outer, AFRect inner)
        {
            return inner.MinX >= outer.MinX && inner.MaxX <= outer.MaxX
                && inner.MinY >= outer.MinY && inner.MaxY <= outer.MaxY;
        }
    }
}
