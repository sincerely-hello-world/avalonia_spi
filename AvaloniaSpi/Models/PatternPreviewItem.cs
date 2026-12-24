using System;
using System.Collections.Generic;
using Avalonia.Media.Imaging;

namespace AvaloniaSpi.Models;

/// <summary>
/// 左侧图案加载栏下方的横向缩略预览项（最多展示 3 张）。
/// </summary>
public sealed class PatternPreviewItem : IDisposable
{
    public required string IndexLabel { get; init; }
    public required string FileName { get; init; }
    public required Bitmap Thumbnail { get; init; }
    public int PatternIndex { get; init; }
    public string? FilePath { get; init; }
    public bool IsBuiltInSample { get; init; }

    public void Dispose()
    {
        Thumbnail.Dispose();
    }
}

/// <summary>
/// 自然文件名排序器，确保 pattern_2.png 排在 pattern_10.png 之前。
/// </summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int ix = 0, iy = 0;
        while (ix < x.Length && iy < y.Length)
        {
            if (char.IsDigit(x[ix]) && char.IsDigit(y[iy]))
            {
                int startX = ix;
                while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                int startY = iy;
                while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                var spanX = x.AsSpan(startX, ix - startX).TrimStart('0');
                var spanY = y.AsSpan(startY, iy - startY).TrimStart('0');

                if (spanX.Length != spanY.Length)
                {
                    return spanX.Length.CompareTo(spanY.Length);
                }

                int digitCmp = spanX.SequenceCompareTo(spanY);
                if (digitCmp != 0)
                {
                    return digitCmp;
                }

                // 数值相同（例如 01 与 1），按原始数字位数决定稳定顺序
                int lenCmp = (ix - startX).CompareTo(iy - startY);
                if (lenCmp != 0)
                {
                    return lenCmp;
                }
            }
            else
            {
                char cx = char.ToUpperInvariant(x[ix]);
                char cy = char.ToUpperInvariant(y[iy]);
                if (cx != cy)
                {
                    return cx.CompareTo(cy);
                }
                ix++;
                iy++;
            }
        }

        return (x.Length - ix).CompareTo(y.Length - iy);
    }
}
