using Avalonia;
using Avalonia.Controls;

namespace AvaloniaSpi.Controls;

/// <summary>
/// 无状态可复用采样信息面板，仅通过 StyledProperty 接收展示数据。
/// 适用于面板 5（多次连续采样测试）与面板 7（正式实验采样）。
/// </summary>
public partial class SamplingInfoPanel : UserControl
{
    public static readonly StyledProperty<string> HeaderTitleProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, string>(
            nameof(HeaderTitle), "信息展示 — 采样进度与状态监控");

    public static readonly StyledProperty<string> StatusBadgeProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, string>(
            nameof(StatusBadge), "待机就绪");

    public static readonly StyledProperty<string> InputPatternDirectoryProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, string>(
            nameof(InputPatternDirectory), "内置校准样板图");

    public static readonly StyledProperty<string> OutputDataDirectoryProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, string>(
            nameof(OutputDataDirectory), "--");

    public static readonly StyledProperty<double> ProgressPercentProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, double>(
            nameof(ProgressPercent), 0.0);

    public static readonly StyledProperty<string> ProgressDetailTextProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, string>(
            nameof(ProgressDetailText), "0 / 0 帧 (0.0%)");

    public static readonly StyledProperty<string> CsvBufferStatusTextProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, string>(
            nameof(CsvBufferStatusText), "已采 0 行 (已落盘 0 · 内存缓存 0)");

    public static readonly StyledProperty<string> RemainingTimeTextProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, string>(
            nameof(RemainingTimeText), "--");

    public static readonly StyledProperty<string> ElapsedTimeTextProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, string>(
            nameof(ElapsedTimeText), "00分 00.0秒");

    public static readonly StyledProperty<string> CurrentFrameInfoProperty =
        AvaloniaProperty.Register<SamplingInfoPanel, string>(
            nameof(CurrentFrameInfo), "等待启动...");

    public string HeaderTitle
    {
        get => GetValue(HeaderTitleProperty);
        set => SetValue(HeaderTitleProperty, value);
    }

    public string StatusBadge
    {
        get => GetValue(StatusBadgeProperty);
        set => SetValue(StatusBadgeProperty, value);
    }

    public string InputPatternDirectory
    {
        get => GetValue(InputPatternDirectoryProperty);
        set => SetValue(InputPatternDirectoryProperty, value);
    }

    public string OutputDataDirectory
    {
        get => GetValue(OutputDataDirectoryProperty);
        set => SetValue(OutputDataDirectoryProperty, value);
    }

    public double ProgressPercent
    {
        get => GetValue(ProgressPercentProperty);
        set => SetValue(ProgressPercentProperty, value);
    }

    public string ProgressDetailText
    {
        get => GetValue(ProgressDetailTextProperty);
        set => SetValue(ProgressDetailTextProperty, value);
    }

    public string CsvBufferStatusText
    {
        get => GetValue(CsvBufferStatusTextProperty);
        set => SetValue(CsvBufferStatusTextProperty, value);
    }

    public string RemainingTimeText
    {
        get => GetValue(RemainingTimeTextProperty);
        set => SetValue(RemainingTimeTextProperty, value);
    }

    public string ElapsedTimeText
    {
        get => GetValue(ElapsedTimeTextProperty);
        set => SetValue(ElapsedTimeTextProperty, value);
    }

    public string CurrentFrameInfo
    {
        get => GetValue(CurrentFrameInfoProperty);
        set => SetValue(CurrentFrameInfoProperty, value);
    }

    public SamplingInfoPanel()
    {
        InitializeComponent();
    }
}
