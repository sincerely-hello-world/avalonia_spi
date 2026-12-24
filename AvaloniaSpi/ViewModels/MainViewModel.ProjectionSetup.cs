using System;
using System.Globalization;
using System.IO;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using AvaloniaSpi.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 侧栏面板 3（下半区）：投影图案等比缩放尺寸（有效区域与缩放后图案严格一致）、位置偏移与背景颜色设置，实时预览与副屏校准投射。
/// </summary>
public partial class MainViewModel
{
    private bool _hasUserCustomizedProjectionRegion;
    private bool _isUpdatingProjectionGeometry;
    private bool _isUpdatingProjectionColor;
    private string? _selectedProjectionPreviewFilePath;
    private bool _selectedProjectionPreviewIsBuiltIn = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxProjectionRegionWidth))]
    [NotifyPropertyChangedFor(nameof(MaxProjectionRegionHeight))]
    [NotifyPropertyChangedFor(nameof(MaxProjectionOffsetX))]
    [NotifyPropertyChangedFor(nameof(ProjectionLayoutSummaryText))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    [NotifyPropertyChangedFor(nameof(NavStep3Summary))]
    public partial int TargetScreenWidth { get; set; } = 1920;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxProjectionRegionWidth))]
    [NotifyPropertyChangedFor(nameof(MaxProjectionRegionHeight))]
    [NotifyPropertyChangedFor(nameof(MaxProjectionOffsetY))]
    [NotifyPropertyChangedFor(nameof(ProjectionLayoutSummaryText))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    [NotifyPropertyChangedFor(nameof(NavStep3Summary))]
    public partial int TargetScreenHeight { get; set; } = 1080;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxProjectionRegionWidth))]
    [NotifyPropertyChangedFor(nameof(MaxProjectionRegionHeight))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    public partial int PatternNaturalWidth { get; set; } = 1024;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxProjectionRegionWidth))]
    [NotifyPropertyChangedFor(nameof(MaxProjectionRegionHeight))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    public partial int PatternNaturalHeight { get; set; } = 1024;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxProjectionOffsetX))]
    [NotifyPropertyChangedFor(nameof(ProjectionLayoutSummaryText))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    [NotifyPropertyChangedFor(nameof(NavStep3Summary))]
    public partial int ProjectionRegionWidth { get; set; } = 1080;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxProjectionOffsetY))]
    [NotifyPropertyChangedFor(nameof(ProjectionLayoutSummaryText))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    [NotifyPropertyChangedFor(nameof(NavStep3Summary))]
    public partial int ProjectionRegionHeight { get; set; } = 1080;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectionLayoutSummaryText))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    public partial int ProjectionRegionOffsetX { get; set; } = 420;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectionLayoutSummaryText))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    public partial int ProjectionRegionOffsetY { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep3Summary))]
    [NotifyPropertyChangedFor(nameof(ProjectionLayoutSummaryText))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    public partial string ProjectionBackgroundHex { get; set; } = "#000000";

    [ObservableProperty]
    public partial Color ProjectionBackgroundColor { get; set; } = Colors.Black;

    [ObservableProperty]
    public partial IBrush ProjectionBackgroundBrush { get; set; } = Brushes.Black;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPreviewRegionBorder))]
    public partial bool ShowPreviewRegionGuide { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPreviewRegionBorder))]
    public partial bool EnablePreviewDragAdjust { get; set; }

    public bool ShowPreviewRegionBorder => ShowPreviewRegionGuide || EnablePreviewDragAdjust;

    [ObservableProperty]
    public partial Bitmap? ProjectionPreviewBitmap { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    public partial string ProjectionPreviewPatternLabel { get; set; } = "当前预览图案: 内置校准样板图";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectionSetupTestButtonText))]
    [NotifyPropertyChangedFor(nameof(NavStep3Summary))]
    [NotifyPropertyChangedFor(nameof(ProjectionSettingsSummaryText))]
    public partial bool IsProjectionSetupTestActive { get; set; }

    private double PatternAspectRatio =>
        (double)Math.Max(1, PatternNaturalWidth) / Math.Max(1, PatternNaturalHeight);

    public int MaxProjectionRegionWidth
    {
        get
        {
            double ratio = PatternAspectRatio;
            if (TargetScreenWidth / ratio <= TargetScreenHeight)
            {
                return Math.Max(1, TargetScreenWidth);
            }

            return Math.Clamp((int)Math.Round(TargetScreenHeight * ratio), 1, Math.Max(1, TargetScreenWidth));
        }
    }

    public int MaxProjectionRegionHeight
    {
        get
        {
            double ratio = PatternAspectRatio;
            if (TargetScreenWidth / ratio <= TargetScreenHeight)
            {
                return Math.Clamp((int)Math.Round(TargetScreenWidth / ratio), 1, Math.Max(1, TargetScreenHeight));
            }

            return Math.Max(1, TargetScreenHeight);
        }
    }

    public int MaxProjectionOffsetX => Math.Max(0, TargetScreenWidth - ProjectionRegionWidth);
    public int MaxProjectionOffsetY => Math.Max(0, TargetScreenHeight - ProjectionRegionHeight);

    public string ProjectionSetupTestButtonText =>
        IsProjectionSetupTestActive ? "关闭投影测试" : "开启投影测试 (投射到界面B)";

    public string ProjectionLayoutSummaryText
    {
        get
        {
            double widthPct = TargetScreenWidth > 0 ? ProjectionRegionWidth * 100.0 / TargetScreenWidth : 0;
            double heightPct = TargetScreenHeight > 0 ? ProjectionRegionHeight * 100.0 / TargetScreenHeight : 0;
            return $"目标屏: {TargetScreenWidth}×{TargetScreenHeight} px  |  " +
                   $"缩放后图案: {ProjectionRegionWidth}×{ProjectionRegionHeight} px ({widthPct:F0}% × {heightPct:F0}%)  |  " +
                   $"偏移: ({ProjectionRegionOffsetX}, {ProjectionRegionOffsetY})  |  " +
                   $"背景: {ProjectionBackgroundHex}";
        }
    }

    public string ProjectionSettingsSummaryText
    {
        get
        {
            double widthPct = TargetScreenWidth > 0 ? ProjectionRegionWidth * 100.0 / TargetScreenWidth : 0;
            double heightPct = TargetScreenHeight > 0 ? ProjectionRegionHeight * 100.0 / TargetScreenHeight : 0;
            double ratio = PatternAspectRatio;
            string testStatus = IsProjectionSetupTestActive ? "投射开启中" : "未开启";

            return
                $"目标投影屏: {TargetScreenWidth}×{TargetScreenHeight} px | 图案原始尺寸: {PatternNaturalWidth}×{PatternNaturalHeight} px (宽高比 {ratio:0.##}:1)\n" +
                $"缩放后投影区域: {ProjectionRegionWidth}×{ProjectionRegionHeight} px ({widthPct:F1}% × {heightPct:F1}%) | 位置偏移: X={ProjectionRegionOffsetX} px, Y={ProjectionRegionOffsetY} px\n" +
                $"背景颜色: {ProjectionBackgroundHex} (RGB: {ProjectionBackgroundColor.R}, {ProjectionBackgroundColor.G}, {ProjectionBackgroundColor.B}) | 缩放模式: 等比锁定, 无畸变变形, 最近邻无插值\n" +
                $"{ProjectionPreviewPatternLabel} | 副屏校准状态: {testStatus}";
        }
    }

    partial void OnProjectionRegionWidthChanged(int value)
    {
        if (_isUpdatingProjectionGeometry) return;

        double ratio = PatternAspectRatio;
        int maxW = Math.Max(1, MaxProjectionRegionWidth);
        int maxH = Math.Max(1, MaxProjectionRegionHeight);
        int w = Math.Clamp(value, 1, maxW);
        int h = Math.Clamp((int)Math.Round(w / ratio), 1, maxH);

        _hasUserCustomizedProjectionRegion = true;
        ApplyAspectLockedGeometry(w, h, clampOffsetsOnly: true);
    }

    partial void OnProjectionRegionHeightChanged(int value)
    {
        if (_isUpdatingProjectionGeometry) return;

        double ratio = PatternAspectRatio;
        int maxW = Math.Max(1, MaxProjectionRegionWidth);
        int maxH = Math.Max(1, MaxProjectionRegionHeight);
        int h = Math.Clamp(value, 1, maxH);
        int w = Math.Clamp((int)Math.Round(h * ratio), 1, maxW);

        _hasUserCustomizedProjectionRegion = true;
        ApplyAspectLockedGeometry(w, h, clampOffsetsOnly: true);
    }

    partial void OnProjectionRegionOffsetXChanged(int value)
    {
        if (_isUpdatingProjectionGeometry) return;

        int clamped = Math.Clamp(value, 0, MaxProjectionOffsetX);
        if (clamped != value)
        {
            ProjectionRegionOffsetX = clamped;
            return;
        }

        SyncProjectionLayoutToScreenB();
    }

    partial void OnProjectionRegionOffsetYChanged(int value)
    {
        if (_isUpdatingProjectionGeometry) return;

        int clamped = Math.Clamp(value, 0, MaxProjectionOffsetY);
        if (clamped != value)
        {
            ProjectionRegionOffsetY = clamped;
            return;
        }

        SyncProjectionLayoutToScreenB();
    }

    partial void OnProjectionBackgroundHexChanged(string value)
    {
        if (_isUpdatingProjectionColor) return;
        if (string.IsNullOrWhiteSpace(value)) return;

        string normalized = value.Trim();
        if (normalized.StartsWith('#'))
        {
            normalized = normalized[1..];
        }

        if (normalized.Length != 6 ||
            !byte.TryParse(normalized.AsSpan(0, 2), NumberStyles.HexNumber, null, out byte r) ||
            !byte.TryParse(normalized.AsSpan(2, 2), NumberStyles.HexNumber, null, out byte g) ||
            !byte.TryParse(normalized.AsSpan(4, 2), NumberStyles.HexNumber, null, out byte b))
        {
            return;
        }

        _isUpdatingProjectionColor = true;
        try
        {
            var color = Color.FromRgb(r, g, b);
            ProjectionBackgroundColor = color;
            ProjectionBackgroundBrush = new SolidColorBrush(color);
            string formatted = $"#{r:X2}{g:X2}{b:X2}";
            if (!string.Equals(ProjectionBackgroundHex, formatted, StringComparison.Ordinal))
            {
                ProjectionBackgroundHex = formatted;
            }
        }
        finally
        {
            _isUpdatingProjectionColor = false;
        }

        SyncProjectionLayoutToScreenB();
    }

    public void SetProjectionRegionOffsetFromDrag(int offsetX, int offsetY)
    {
        if (!CanEditParametersAndIdle || !EnablePreviewDragAdjust)
        {
            return;
        }

        int clampedX = Math.Clamp(offsetX, 0, MaxProjectionOffsetX);
        int clampedY = Math.Clamp(offsetY, 0, MaxProjectionOffsetY);
        if (clampedX == ProjectionRegionOffsetX && clampedY == ProjectionRegionOffsetY)
        {
            return;
        }

        _hasUserCustomizedProjectionRegion = true;
        _isUpdatingProjectionGeometry = true;
        try
        {
            ProjectionRegionOffsetX = clampedX;
            ProjectionRegionOffsetY = clampedY;
        }
        finally
        {
            _isUpdatingProjectionGeometry = false;
        }

        NotifyProjectionGeometryProperties();
    }

    public void UpdateTargetScreenSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        _isUpdatingProjectionGeometry = true;
        try
        {
            TargetScreenWidth = width;
            TargetScreenHeight = height;

            int maxW = Math.Max(1, MaxProjectionRegionWidth);
            int maxH = Math.Max(1, MaxProjectionRegionHeight);

            if (!_hasUserCustomizedProjectionRegion)
            {
                ProjectionRegionWidth = maxW;
                ProjectionRegionHeight = maxH;
                ProjectionRegionOffsetX = Math.Max(0, (width - maxW) / 2);
                ProjectionRegionOffsetY = Math.Max(0, (height - maxH) / 2);
            }
            else
            {
                double ratio = PatternAspectRatio;
                int w = Math.Clamp(ProjectionRegionWidth, 1, maxW);
                int h = Math.Clamp((int)Math.Round(w / ratio), 1, maxH);
                ProjectionRegionWidth = w;
                ProjectionRegionHeight = h;
                ProjectionRegionOffsetX = Math.Clamp(ProjectionRegionOffsetX, 0, Math.Max(0, width - w));
                ProjectionRegionOffsetY = Math.Clamp(ProjectionRegionOffsetY, 0, Math.Max(0, height - h));
            }
        }
        finally
        {
            _isUpdatingProjectionGeometry = false;
        }

        NotifyProjectionGeometryProperties();
    }

    private void ApplyAspectLockedGeometry(int width, int height, bool clampOffsetsOnly)
    {
        _isUpdatingProjectionGeometry = true;
        try
        {
            ProjectionRegionWidth = width;
            ProjectionRegionHeight = height;

            int maxOffX = Math.Max(0, TargetScreenWidth - width);
            int maxOffY = Math.Max(0, TargetScreenHeight - height);

            if (clampOffsetsOnly)
            {
                ProjectionRegionOffsetX = Math.Clamp(ProjectionRegionOffsetX, 0, maxOffX);
                ProjectionRegionOffsetY = Math.Clamp(ProjectionRegionOffsetY, 0, maxOffY);
            }
            else
            {
                ProjectionRegionOffsetX = maxOffX / 2;
                ProjectionRegionOffsetY = maxOffY / 2;
            }
        }
        finally
        {
            _isUpdatingProjectionGeometry = false;
        }

        NotifyProjectionGeometryProperties();
    }

    private void NotifyProjectionGeometryProperties()
    {
        OnPropertyChanged(nameof(MaxProjectionRegionWidth));
        OnPropertyChanged(nameof(MaxProjectionRegionHeight));
        OnPropertyChanged(nameof(MaxProjectionOffsetX));
        OnPropertyChanged(nameof(MaxProjectionOffsetY));
        OnPropertyChanged(nameof(ProjectionLayoutSummaryText));
        OnPropertyChanged(nameof(ProjectionSettingsSummaryText));
        OnPropertyChanged(nameof(NavStep3Summary));
        UpdateSetupChecklist();
        SyncProjectionLayoutToScreenB();
    }

    [RelayCommand]
    private void ApplyPresetRegionMaxFit()
    {
        _hasUserCustomizedProjectionRegion = true;
        ApplyAspectLockedGeometry(MaxProjectionRegionWidth, MaxProjectionRegionHeight, clampOffsetsOnly: false);
        SetupGuideMessage = $"已按图案比例设为最大等比尺寸 ({ProjectionRegionWidth}×{ProjectionRegionHeight} px) 并居中。";
    }

    [RelayCommand]
    private void ApplyPresetRegion75()
    {
        double ratio = PatternAspectRatio;
        int maxW = Math.Max(1, MaxProjectionRegionWidth);
        int maxH = Math.Max(1, MaxProjectionRegionHeight);
        int w = Math.Clamp((int)Math.Round(maxW * 0.75), 1, maxW);
        int h = Math.Clamp((int)Math.Round(w / ratio), 1, maxH);

        _hasUserCustomizedProjectionRegion = true;
        ApplyAspectLockedGeometry(w, h, clampOffsetsOnly: false);
        SetupGuideMessage = $"已设为最大等比尺寸的 75% ({ProjectionRegionWidth}×{ProjectionRegionHeight} px) 并居中。";
    }

    [RelayCommand]
    private void ApplyPresetRegion50()
    {
        double ratio = PatternAspectRatio;
        int maxW = Math.Max(1, MaxProjectionRegionWidth);
        int maxH = Math.Max(1, MaxProjectionRegionHeight);
        int w = Math.Clamp((int)Math.Round(maxW * 0.5), 1, maxW);
        int h = Math.Clamp((int)Math.Round(w / ratio), 1, maxH);

        _hasUserCustomizedProjectionRegion = true;
        ApplyAspectLockedGeometry(w, h, clampOffsetsOnly: false);
        SetupGuideMessage = $"已设为最大等比尺寸的 50% ({ProjectionRegionWidth}×{ProjectionRegionHeight} px) 并居中。";
    }

    [RelayCommand]
    private void CenterProjectionHorizontally()
    {
        ProjectionRegionOffsetX = Math.Max(0, (TargetScreenWidth - ProjectionRegionWidth) / 2);
        SetupGuideMessage = $"已将投影图案水平居中 (X={ProjectionRegionOffsetX} px)。";
    }

    [RelayCommand]
    private void CenterProjectionVertically()
    {
        ProjectionRegionOffsetY = Math.Max(0, (TargetScreenHeight - ProjectionRegionHeight) / 2);
        SetupGuideMessage = $"已将投影图案垂直居中 (Y={ProjectionRegionOffsetY} px)。";
    }

    [RelayCommand]
    private void ApplyPresetBackgroundColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return;
        }
        ProjectionBackgroundHex = hex;
        SetupGuideMessage = $"投影背景色已切换为 {ProjectionBackgroundHex}。";
    }

    private bool CanRunProjectionSetupTest() =>
        ExperimentState == ExperimentRunState.Idle && !IsMTestRunning;

    [RelayCommand(CanExecute = nameof(CanRunProjectionSetupTest))]
    private void ToggleProjectionSetupTest()
    {
        if (IsProjectionSetupTestActive)
        {
            IsProjectionSetupTestActive = false;
            CloseProjectionScreenInteraction?.Invoke();
            SetupGuideMessage = "已关闭投影区域校准测试。";
            return;
        }

        if (IsSingleProjectionActive)
        {
            IsSingleProjectionActive = false;
        }

        var projVm = EnsureProjectionScreenOpenInteraction?.Invoke();
        if (projVm is null)
        {
            SetupGuideMessage = "无法打开副屏投影窗口，请检查显示器连接。";
            return;
        }

        ApplyProjectionLayoutTo(projVm);

        string? activeFile = !_selectedProjectionPreviewIsBuiltIn &&
                             !string.IsNullOrEmpty(_selectedProjectionPreviewFilePath) &&
                             File.Exists(_selectedProjectionPreviewFilePath)
            ? _selectedProjectionPreviewFilePath
            : (_patternFiles.Count > 0 ? _patternFiles[0] : null);

        if (!string.IsNullOrEmpty(activeFile))
        {
            projVm.SetPatternFromFile(activeFile, invert: false);
            SetupGuideMessage = $"界面 B 校准投射已开启 ({ProjectionRegionWidth}×{ProjectionRegionHeight}, {ProjectionBackgroundHex})，图案: {Path.GetFileName(activeFile)}。调整参数可实时同步，按 Esc 退出。";
        }
        else
        {
            projVm.LoadSamplePattern(invert: false);
            SetupGuideMessage = $"界面 B 校准投射已开启 ({ProjectionRegionWidth}×{ProjectionRegionHeight}, {ProjectionBackgroundHex})，图案: 内置校准样板图。调整参数可实时同步，按 Esc 退出。";
        }

        IsProjectionSetupTestActive = true;
    }

    /// <summary>
    /// 点击第 3 页上方 1×6 缩略图时，将对应图案加载到投影区域实时预览（若副屏校准已开启则同步推送至界面 B）。
    /// </summary>
    [RelayCommand]
    private void SelectPatternForProjectionPreview(PatternPreviewItem? item)
    {
        if (item is null)
        {
            return;
        }

        Bitmap? next = null;
        string label;
        bool useBuiltIn = item.IsBuiltInSample || string.IsNullOrWhiteSpace(item.FilePath);

        if (!useBuiltIn && File.Exists(item.FilePath))
        {
            try
            {
                using var fs = File.OpenRead(item.FilePath);
                next = new Bitmap(fs);
                label = $"当前预览图案: {item.IndexLabel} · {item.FileName}";
                _selectedProjectionPreviewFilePath = item.FilePath;
                _selectedProjectionPreviewIsBuiltIn = false;
            }
            catch (Exception ex)
            {
                SetupGuideMessage = $"加载预览图案失败 ({item.FileName}): {ex.Message}";
                return;
            }
        }
        else
        {
            try
            {
                using var stream = AssetLoader.Open(new Uri("avares://AvaloniaSpi/Assets/sample-pattern.png"));
                next = new Bitmap(stream);
                label = $"当前预览图案: {item.IndexLabel} · {item.FileName}";
                _selectedProjectionPreviewFilePath = null;
                _selectedProjectionPreviewIsBuiltIn = true;
            }
            catch (Exception ex)
            {
                SetupGuideMessage = $"加载内置样板图失败: {ex.Message}";
                return;
            }
        }

        ApplyLoadedProjectionPreviewBitmap(next, label);

        if (IsProjectionSetupTestActive)
        {
            var projVm = EnsureProjectionScreenOpenInteraction?.Invoke();
            if (projVm is not null)
            {
                ApplyProjectionLayoutTo(projVm);
                if (!_selectedProjectionPreviewIsBuiltIn && !string.IsNullOrEmpty(_selectedProjectionPreviewFilePath))
                {
                    projVm.SetPatternFromFile(_selectedProjectionPreviewFilePath, invert: false);
                }
                else
                {
                    projVm.LoadSamplePattern(invert: false);
                }
            }
        }

        SetupGuideMessage = IsProjectionSetupTestActive
            ? $"已切换投影实时预览与副屏校准图案：{item.IndexLabel} ({item.FileName})"
            : $"已加载至投影区域实时预览：{item.IndexLabel} ({item.FileName})";
    }

    public void ApplyProjectionLayoutTo(ProjectionViewModel projVm)
    {
        projVm.ApplyProjectionLayout(
            TargetScreenWidth,
            TargetScreenHeight,
            ProjectionRegionWidth,
            ProjectionRegionHeight,
            ProjectionRegionOffsetX,
            ProjectionRegionOffsetY,
            ProjectionBackgroundColor);
    }

    private void SyncProjectionLayoutToScreenB()
    {
        SyncProjectionLayoutInteraction?.Invoke(
            TargetScreenWidth,
            TargetScreenHeight,
            ProjectionRegionWidth,
            ProjectionRegionHeight,
            ProjectionRegionOffsetX,
            ProjectionRegionOffsetY,
            ProjectionBackgroundColor);
    }

    private void RefreshProjectionPreviewBitmap()
    {
        Bitmap? next = null;
        string label = "当前预览图案: 内置校准样板图";

        string? preferred = !_selectedProjectionPreviewIsBuiltIn &&
                            !string.IsNullOrEmpty(_selectedProjectionPreviewFilePath) &&
                            _patternFiles.Exists(p => string.Equals(p, _selectedProjectionPreviewFilePath, StringComparison.Ordinal))
            ? _selectedProjectionPreviewFilePath
            : (_patternFiles.Count > 0 ? _patternFiles[0] : null);

        if (!string.IsNullOrEmpty(preferred))
        {
            try
            {
                using var fs = File.OpenRead(preferred);
                next = new Bitmap(fs);
                label = $"当前预览图案: {Path.GetFileName(preferred)}";
                _selectedProjectionPreviewFilePath = preferred;
                _selectedProjectionPreviewIsBuiltIn = false;
            }
            catch
            {
                next = null;
            }
        }

        if (next is null)
        {
            _selectedProjectionPreviewFilePath = null;
            _selectedProjectionPreviewIsBuiltIn = true;
            try
            {
                using var stream = AssetLoader.Open(new Uri("avares://AvaloniaSpi/Assets/sample-pattern.png"));
                next = new Bitmap(stream);
            }
            catch
            {
                next = null;
            }
        }

        ApplyLoadedProjectionPreviewBitmap(next, label);
    }

    private void ApplyLoadedProjectionPreviewBitmap(Bitmap? next, string label)
    {
        var prev = ProjectionPreviewBitmap;
        ProjectionPreviewBitmap = next;
        ProjectionPreviewPatternLabel = label;
        prev?.Dispose();

        int natW = next is not null && next.PixelSize.Width > 0 ? next.PixelSize.Width : 1024;
        int natH = next is not null && next.PixelSize.Height > 0 ? next.PixelSize.Height : 1024;

        _isUpdatingProjectionGeometry = true;
        try
        {
            PatternNaturalWidth = natW;
            PatternNaturalHeight = natH;
        }
        finally
        {
            _isUpdatingProjectionGeometry = false;
        }

        if (!_hasUserCustomizedProjectionRegion)
        {
            ApplyAspectLockedGeometry(MaxProjectionRegionWidth, MaxProjectionRegionHeight, clampOffsetsOnly: false);
        }
        else
        {
            double ratio = PatternAspectRatio;
            int maxW = Math.Max(1, MaxProjectionRegionWidth);
            int maxH = Math.Max(1, MaxProjectionRegionHeight);
            int w = Math.Clamp(ProjectionRegionWidth, 1, maxW);
            int h = Math.Clamp((int)Math.Round(w / ratio), 1, maxH);
            ApplyAspectLockedGeometry(w, h, clampOffsetsOnly: true);
        }
    }

    private void DisposeProjectionPreviewBitmap()
    {
        ProjectionPreviewBitmap?.Dispose();
        ProjectionPreviewBitmap = null;
    }
}
