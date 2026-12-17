using System;

namespace MPlot
{
    /// <summary>
    /// 图框写入的纯逻辑判定（不依赖 AutoCAD，便于自测）。
    /// 原则：绝不根据样式名/字段名猜 TAG；但调用方显式允许时，缺 TAG 且有值可以退化为单行文字。
    /// </summary>
    public static class FrameWritePolicy
    {
        public static bool UseTextFallback(bool allowFallback, string tag, string newValue)
        {
            return allowFallback
                && string.IsNullOrWhiteSpace(tag)
                && !string.IsNullOrWhiteSpace(newValue);
        }

        /// <summary>
        /// ★ v4.0.17：非块参照图框（没有 BlockReference，图名/图号是散落的文字或根本还没有）
        /// 是否允许直接写单行文字。只要调用方显式允许 + 图框句柄无效 + 新值非空即可——
        /// 这类图框没有属性可写，也没有属性可回读核对，唯一出路就是写单行文字。
        /// </summary>
        public static bool PureTextAllowed(bool allowFallback, bool blockIdIsNull, string newValue)
        {
            return allowFallback && blockIdIsNull && !string.IsNullOrWhiteSpace(newValue);
        }
    }
}
