using System;
using System.Collections.Generic;

namespace MPlot.AutoFrame.Core
{
    /// <summary>
    /// V2 自动套图框：纯逻辑基础数据结构。
    /// ★ 本文件及 Core/ 下所有文件一律不引用 AutoCAD / System.Drawing ——
    ///   目的是让 selftest 能把它们单独编译成 exe 真跑断言，而不需要启动 CAD。
    ///   CAD 宿主层（DrawingScanner / FramePreview / FrameBlockInserter）负责把实体喂进来、把结果写回去。
    /// </summary>

    /// <summary>纯 double 二维轴对齐矩形（WCS，单位 mm）。</summary>
    public sealed class AFRect
    {
        public double MinX;
        public double MinY;
        public double MaxX;
        public double MaxY;

        public AFRect() { }
        public AFRect(double x0, double y0, double x1, double y1)
        {
            MinX = Math.Min(x0, x1); MinY = Math.Min(y0, y1);
            MaxX = Math.Max(x0, x1); MaxY = Math.Max(y0, y1);
        }

        public double Width { get { return MaxX - MinX; } }
        public double Height { get { return MaxY - MinY; } }
        public double CenterX { get { return (MinX + MaxX) * 0.5; } }
        public double CenterY { get { return (MinY + MaxY) * 0.5; } }
        public double Area { get { return Width * Height; } }
        public double Diagonal { get { return Math.Sqrt(Width * Width + Height * Height); } }
        public bool IsValid { get { return Width > 0 && Height > 0 && !double.IsInfinity(Area) && !double.IsNaN(Area); } }

        public AFRect Clone() { return new AFRect(MinX, MinY, MaxX, MaxY); }

        public void Union(AFRect other)
        {
            if (other == null) return;
            MinX = Math.Min(MinX, other.MinX); MinY = Math.Min(MinY, other.MinY);
            MaxX = Math.Max(MaxX, other.MaxX); MaxY = Math.Max(MaxY, other.MaxY);
        }

        public static AFRect UnionAll(IList<AFRect> rects)
        {
            AFRect r = null;
            for (int i = 0; i < rects.Count; i++)
            {
                if (rects[i] == null || !rects[i].IsValid) continue;
                if (r == null) r = rects[i].Clone();
                else r.Union(rects[i]);
            }
            return r;
        }

        /// <summary>两矩形最短边距（重叠/相交返回 0），用于连通判定，避免要求坐标完全相等。</summary>
        public double EdgeDistance(AFRect b)
        {
            if (b == null) return double.MaxValue;
            double dx = Math.Max(0.0, Math.Max(MinX, b.MinX) - Math.Min(MaxX, b.MaxX));
            double dy = Math.Max(0.0, Math.Max(MinY, b.MinY) - Math.Min(MaxY, b.MaxY));
            return Math.Sqrt(dx * dx + dy * dy);
        }

        public bool Intersects(AFRect b)
        {
            if (b == null) return false;
            return MinX < b.MaxX && MaxX > b.MinX && MinY < b.MaxY && MaxY > b.MinY;
        }

        public AFRect Expanded(double d)
        {
            return new AFRect(MinX - d, MinY - d, MaxX + d, MaxY + d);
        }

        public AFRect Intersect(AFRect b)
        {
            if (b == null || !Intersects(b)) return null;
            return new AFRect(Math.Max(MinX, b.MinX), Math.Max(MinY, b.MinY),
                              Math.Min(MaxX, b.MaxX), Math.Min(MaxY, b.MaxY));
        }
    }

    /// <summary>一个被扫描到的模型空间实体（已抽象掉 AutoCAD 类型）。</summary>
    public sealed class AFEntity
    {
        public string Handle = "";
        public string Layer = "";
        public string TypeName = "";
        public string BlockName = "";
        public AFRect Box;
        /// <summary>是否外部参照内的实体。</summary>
        public bool IsXref;
        /// <summary>是否已存在的图框（用于跳过，不参与平面图识别）。</summary>
        public bool IsFrame;
        /// <summary>文字（房间名/灯具编号/标注文字）。</summary>
        public bool IsText;
        /// <summary>尺寸标注。</summary>
        public bool IsDimension;
        /// <summary>块参照。</summary>
        public bool IsBlockRef;
        /// <summary>闭合轮廓（房间/墙体围合），平面图强特征。</summary>
        public bool IsClosedOutline;
        /// <summary>疑似设备块（灯具/开关/插座/配电箱）。</summary>
        public bool IsDeviceBlock;
        /// <summary>引线标注。</summary>
        public bool IsLeader;
        /// <summary>是否嵌套块内部实体。</summary>
        public bool IsNested;
        /// <summary>是否被用户排除（手动框选/人工剔除）。</summary>
        public bool Excluded;

        public bool IsUsable { get { return !Excluded && !IsFrame && Box != null && Box.IsValid; } }
    }

    /// <summary>识别出的一个独立平面图区域。</summary>
    public sealed class AFRegion
    {
        public int Id;
        public string Name = "";
        /// <summary>有效范围（异常图元已剔除，仅用于计算，不改原始图元）。</summary>
        public AFRect Box;
        /// <summary>
        /// 框选范围内「实际图形内容」的外包框（WCS图形单位）。
        /// 手动框选时 Box=用户拖的矩形，ContentBox=框内真实实体的范围；
        /// 居中优先用 ContentBox 的中心（图形真正中心），避免用户框偏导致图形不居中。
        /// 无实体/自动识别时为空，退回用 Box 中心。
        /// </summary>
        public AFRect ContentBox;
        public List<AFEntity> Members = new List<AFEntity>();
        public int EntityCount;
        public int TextCount;
        public int DimCount;
        public int BlockCount;
        public int OutlineCount;
        public int DeviceCount;
        public double AspectRatio;   // 宽/高，>=1
        public bool Excluded;
        /// <summary>区域来源：auto=自动识别 / manual=手动框选（手动框选优先，不被聚类改动）。</summary>
        public string Source = "auto";
        /// <summary>状态：pending/ok/warn/error。</summary>
        public string Status = "pending";
        public string Note = "";

        public double CenterX { get { return Box == null ? 0 : Box.CenterX; } }
        public double CenterY { get { return Box == null ? 0 : Box.CenterY; } }
        public double Width { get { return Box == null ? 0 : Box.Width; } }
        public double Height { get { return Box == null ? 0 : Box.Height; } }
    }

    /// <summary>区域识别参数（可持久化）。字段一律写成属性，MiniJson 只反射属性。</summary>
    public sealed class AFRegionOptions
    {
        /// <summary>实体间距容差(mm)；<=0 时按实体中位对角线自动取 2 倍。</summary>
        public double GapTolerance { get; set; }
        /// <summary>单个区域合并后最大跨度(mm)；<=0 时按实体中位对角线自动取 20 倍。防止无限合并成一张图。</summary>
        public double MaxMergeSpan { get; set; }
        /// <summary>最小区域面积(mm²)。</summary>
        public double MinArea { get; set; }
        /// <summary>最小图元数。</summary>
        public int MinEntityCount { get; set; }
        /// <summary>异常图元剔除：成员中心到区域中位中心距离超过 K×中位距离则忽略（只算范围，不删图元）。</summary>
        public double OutlierFactor { get; set; }
        /// <summary>文字/标注是否纳入范围（真，除非确认是远距说明）。</summary>
        public bool IncludeTextAndDim { get; set; }
        /// <summary>是否识别外部参照内实体。</summary>
        public bool IncludeXref { get; set; }
        /// <summary>是否识别嵌套块内实体。</summary>
        public bool IncludeNested { get; set; }
        /// <summary>两个都具备完整结构（房间轮廓+设备块）的区域，即使距离近也优先保持独立，不合并。</summary>
        public bool KeepCompleteApart { get; set; }
        /// <summary>完整结构判定的最小图元数。</summary>
        public int CompleteMinEntities { get; set; }

        public AFRegionOptions()
        {
            GapTolerance = 0; MaxMergeSpan = 0; MinArea = 1000000; MinEntityCount = 6;
            OutlierFactor = 4.0; IncludeTextAndDim = true; IncludeXref = false;
            IncludeNested = true; KeepCompleteApart = true; CompleteMinEntities = 12;
        }

        public AFRegionOptions Clone()
        {
            return new AFRegionOptions
            {
                GapTolerance = GapTolerance, MaxMergeSpan = MaxMergeSpan, MinArea = MinArea,
                MinEntityCount = MinEntityCount, OutlierFactor = OutlierFactor,
                IncludeTextAndDim = IncludeTextAndDim, IncludeXref = IncludeXref,
                IncludeNested = IncludeNested, KeepCompleteApart = KeepCompleteApart,
                CompleteMinEntities = CompleteMinEntities
            };
        }
    }
}
