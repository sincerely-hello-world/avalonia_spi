using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using AvaloniaSpi.Services.PatternGeneration;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 界面 B（副屏全屏投影窗口）的视图模型，支持原图（正片）与反色互补图（差分负片）切换显示，
/// 以及有效投影区域尺寸、位置与背景色动态调整。
/// </summary>
public partial class ProjectionViewModel : ViewModelBase, IDisposable
{
    [ObservableProperty]
    public partial Bitmap? CurrentPattern { get; set; }

    [ObservableProperty]
    public partial double ScreenWidth { get; set; } = 1920;

    [ObservableProperty]
    public partial double ScreenHeight { get; set; } = 1080;

    [ObservableProperty]
    public partial double RegionWidth { get; set; } = 1080;

    [ObservableProperty]
    public partial double RegionHeight { get; set; } = 1080;

    [ObservableProperty]
    public partial double RegionOffsetX { get; set; } = 420;

    [ObservableProperty]
    public partial double RegionOffsetY { get; set; }

    [ObservableProperty]
    public partial IBrush BackgroundBrush { get; set; } = Brushes.Black;

    public event Action? StopRequested;

    public ProjectionViewModel()
    {
        LoadSamplePattern(invert: false);
    }

    public void ApplyProjectionLayout(
        double screenWidth,
        double screenHeight,
        double regionWidth,
        double regionHeight,
        double offsetX,
        double offsetY,
        Color backgroundColor)
    {
        ScreenWidth = Math.Max(1, screenWidth);
        ScreenHeight = Math.Max(1, screenHeight);
        RegionWidth = Math.Clamp(regionWidth, 1, ScreenWidth);
        RegionHeight = Math.Clamp(regionHeight, 1, ScreenHeight);
        RegionOffsetX = Math.Clamp(offsetX, 0, Math.Max(0, ScreenWidth - RegionWidth));
        RegionOffsetY = Math.Clamp(offsetY, 0, Math.Max(0, ScreenHeight - RegionHeight));
        BackgroundBrush = new SolidColorBrush(backgroundColor);
    }

    public void ShowSolidBlack()
    {
        BackgroundBrush = Brushes.Black;
        SwapCurrentPattern(CreateSolidBlackBitmap());
    }

    public void LoadSamplePattern(bool invert = false)
    {
        SwapCurrentPattern(DecodeSamplePatternBitmap(invert));
    }

    public void SetPatternFromFile(string filePath, bool invert = false)
    {
        SwapCurrentPattern(DecodePatternBitmapFromFile(filePath, invert));
    }

    public static Bitmap CreateSolidBlackBitmap()
    {
        byte[] blackPng = GrayscalePngEncoder.Encode(8, 8, new byte[64]);
        using var ms = new MemoryStream(blackPng, writable: false);
        return new Bitmap(ms);
    }

    public static Bitmap DecodeSamplePatternBitmap(bool invert = false)
    {
        using var stream = AssetLoader.Open(new Uri("avares://AvaloniaSpi/Assets/sample-pattern.png"));
        var bmp = new Bitmap(stream);
        if (!invert)
        {
            return bmp;
        }

        var inverted = CreateInvertedBitmap(bmp);
        bmp.Dispose();
        return inverted;
    }

    public static Bitmap DecodePatternBitmapFromFile(string filePath, bool invert = false)
    {
        var bmp = new Bitmap(filePath);
        if (!invert)
        {
            return bmp;
        }

        var inverted = CreateInvertedBitmap(bmp);
        bmp.Dispose();
        return inverted;
    }

    public void SwapCurrentPattern(Bitmap next)
    {
        var previous = CurrentPattern;
        CurrentPattern = next;
        previous?.Dispose();
    }

    /// <summary>
    /// 生成差分采样所需的负片（RGB 逐通道反色 255 - value）。
    /// </summary>
    private static WriteableBitmap CreateInvertedBitmap(Bitmap source)
    {
        var wb = new WriteableBitmap(source.PixelSize, source.Dpi, null, AlphaFormat.Unpremul);
        using (var fb = wb.Lock())
        {
            source.CopyPixels(fb);
            int totalBytes = fb.RowBytes * fb.Size.Height;
            var pixels = new byte[totalBytes];
            Marshal.Copy(fb.Address, pixels, 0, totalBytes);

            int widthBytes = fb.Size.Width * 4;
            for (int y = 0; y < fb.Size.Height; y++)
            {
                int rowStart = y * fb.RowBytes;
                for (int x = 0; x < widthBytes; x += 4)
                {
                    int idx = rowStart + x;
                    pixels[idx] = (byte)(255 - pixels[idx]);         // B / R
                    pixels[idx + 1] = (byte)(255 - pixels[idx + 1]); // G
                    pixels[idx + 2] = (byte)(255 - pixels[idx + 2]); // R / B
                    pixels[idx + 3] = 255;                           // Alpha 保持不透明
                }
            }

            Marshal.Copy(pixels, 0, fb.Address, totalBytes);
        }

        return wb;
    }

    public void RequestStop()
    {
        StopRequested?.Invoke();
    }

    public void Dispose()
    {
        CurrentPattern?.Dispose();
        CurrentPattern = null;
    }
}
