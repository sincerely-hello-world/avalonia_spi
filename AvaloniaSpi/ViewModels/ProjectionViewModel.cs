using System;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 界面 B（副屏全屏投影窗口）的视图模型，支持原图（正片）与反色互补图（差分负片）切换显示。
/// </summary>
public partial class ProjectionViewModel : ViewModelBase, IDisposable
{
    [ObservableProperty]
    public partial Bitmap? CurrentPattern { get; set; }

    public event Action? StopRequested;

    public ProjectionViewModel()
    {
        LoadSamplePattern(invert: false);
    }

    public void LoadSamplePattern(bool invert = false)
    {
        using var stream = AssetLoader.Open(new Uri("avares://AvaloniaSpi/Assets/sample-pattern.png"));
        var bmp = new Bitmap(stream);
        if (invert)
        {
            var inverted = CreateInvertedBitmap(bmp);
            bmp.Dispose();
            SwapCurrentPattern(inverted);
        }
        else
        {
            SwapCurrentPattern(bmp);
        }
    }

    public void SetPatternFromFile(string filePath, bool invert = false)
    {
        var bmp = new Bitmap(filePath);
        if (invert)
        {
            var inverted = CreateInvertedBitmap(bmp);
            bmp.Dispose();
            SwapCurrentPattern(inverted);
        }
        else
        {
            SwapCurrentPattern(bmp);
        }
    }

    private void SwapCurrentPattern(Bitmap next)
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
