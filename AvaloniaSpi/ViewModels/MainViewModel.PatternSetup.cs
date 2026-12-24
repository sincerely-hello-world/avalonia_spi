using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AvaloniaSpi.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 侧栏面板 3（上半区）：采样图案集合预设下拉 / 自定义路径加载、自然排序扫描与可点击 1×6 缩略图分页预览。
/// </summary>
public partial class MainViewModel
{
    private const int PatternPreviewPageSize = 6;

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".bmp", ".jpg", ".jpeg", ".tif", ".tiff"
    };

    private List<string> _patternFiles = [];
    private CancellationTokenSource? _previewLoadCts;
    private CancellationTokenSource? _previewPageLoadCts;
    private bool _suppressPatternPageReload;
    private bool _patternPreviewDirty = true;

    public bool HasLoadedPatterns => DetectedPatternCount > 0;
    public bool ShowEmptyPreviewHint => !HasPreviewPatterns;

    public ObservableCollection<string> AvailablePatternFolderPresets { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InputPatternDirectoryDisplay))]
    public partial string PatternFolderPath { get; set; } = string.Empty;

    public string InputPatternDirectoryDisplay =>
        string.IsNullOrWhiteSpace(PatternFolderPath)
            ? "内置校准样板图 (未选择外部目录)"
            : PatternFolderPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadedPatterns))]
    [NotifyPropertyChangedFor(nameof(NavStep3Summary))]
    public partial int DetectedPatternCount { get; set; }

    [ObservableProperty]
    public partial string PatternFolderSummary { get; set; } = "可从下拉预设中选择已生成集合，或输入 / 浏览自定义路径";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PatternPreviewPrevPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(PatternPreviewNextPageCommand))]
    public partial int PatternPreviewPageIndex { get; set; } = 1;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PatternPreviewPrevPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(PatternPreviewNextPageCommand))]
    public partial int PatternPreviewTotalPages { get; set; } = 1;

    [ObservableProperty]
    public partial string PatternPreviewRangeText { get; set; } = "第 0 张";

    public ObservableCollection<PatternPreviewItem> PreviewPatterns { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyPreviewHint))]
    public partial bool HasPreviewPatterns { get; set; }

    private void InitializePatternSetup()
    {
        RefreshPatternFolderPresets();
    }

    internal void RefreshPatternFolderPresets(string? preferredSelectPath = null)
    {
        var presets = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(LastGeneratedOutputDirectory) &&
            Directory.Exists(LastGeneratedOutputDirectory) &&
            seen.Add(LastGeneratedOutputDirectory))
        {
            presets.Add(LastGeneratedOutputDirectory);
        }

        string root = PatternOutputRootDirectory?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
        {
            try
            {
                var subDirs = Directory.EnumerateDirectories(root)
                    .OrderByDescending(d =>
                    {
                        try { return Directory.GetLastWriteTimeUtc(d); }
                        catch { return DateTime.MinValue; }
                    })
                    .ToList();

                foreach (var dir in subDirs)
                {
                    if (seen.Add(dir))
                    {
                        presets.Add(dir);
                    }
                }
            }
            catch
            {
                // 忽略目录枚举异常
            }
        }

        string previousPath = PatternFolderPath;
        bool listChanged = presets.Count != AvailablePatternFolderPresets.Count ||
                           presets.Where((t, i) => !string.Equals(t, AvailablePatternFolderPresets[i], StringComparison.OrdinalIgnoreCase)).Any();
        if (listChanged)
        {
            AvailablePatternFolderPresets.Clear();
            foreach (var p in presets)
            {
                AvailablePatternFolderPresets.Add(p);
            }
        }

        if (!string.IsNullOrWhiteSpace(preferredSelectPath))
        {
            if (string.Equals(PatternFolderPath, preferredSelectPath, StringComparison.Ordinal))
            {
                _ = LoadPatternFolderAsync(preferredSelectPath, debounceMs: 0);
            }
            else
            {
                PatternFolderPath = preferredSelectPath;
            }
        }
        else if (string.IsNullOrWhiteSpace(previousPath) && AvailablePatternFolderPresets.Count > 0)
        {
            PatternFolderPath = AvailablePatternFolderPresets[0];
        }
    }

    [RelayCommand]
    private void RefreshPatternPresets()
    {
        RefreshPatternFolderPresets();
    }

    partial void OnPatternFolderPathChanged(string value)
    {
        _ = LoadPatternFolderAsync(value, debounceMs: 220);
    }

    partial void OnPatternPreviewPageIndexChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, Math.Max(1, PatternPreviewTotalPages));
        if (clamped != value)
        {
            PatternPreviewPageIndex = clamped;
            return;
        }

        UpdatePatternPreviewRangeLabel();
        if (!_suppressPatternPageReload)
        {
            SchedulePatternPreviewPageLoad(debounceMs: 120);
        }
    }

    private bool CanPatternPreviewPrevPage() => PatternPreviewPageIndex > 1;
    private bool CanPatternPreviewNextPage() => PatternPreviewPageIndex < PatternPreviewTotalPages;

    [RelayCommand(CanExecute = nameof(CanPatternPreviewPrevPage))]
    private void PatternPreviewPrevPage()
    {
        if (PatternPreviewPageIndex > 1)
        {
            PatternPreviewPageIndex--;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPatternPreviewNextPage))]
    private void PatternPreviewNextPage()
    {
        if (PatternPreviewPageIndex < PatternPreviewTotalPages)
        {
            PatternPreviewPageIndex++;
        }
    }

    [RelayCommand]
    private void LoadPatternPreviewPage()
    {
        SchedulePatternPreviewPageLoad(debounceMs: 0);
    }

    internal void EnsurePatternPreviewLoadedIfDirty()
    {
        if (_patternPreviewDirty)
        {
            SchedulePatternPreviewPageLoad(debounceMs: 0);
        }
    }

    [RelayCommand]
    private async Task BrowsePatternFolderAsync()
    {
        if (PickFolderInteraction is null)
        {
            return;
        }

        var folder = await PickFolderInteraction.Invoke("选择 SPI 采样图案文件夹");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            PatternFolderPath = folder;
        }
    }

    [RelayCommand]
    private Task ReloadPatternFolderAsync() => LoadPatternFolderAsync(PatternFolderPath, debounceMs: 0);

    private void UpdatePatternPreviewRangeLabel()
    {
        if (_patternFiles.Count == 0)
        {
            PatternPreviewRangeText = "内置样板图 (1 张)";
            return;
        }

        int start = (PatternPreviewPageIndex - 1) * PatternPreviewPageSize + 1;
        int end = Math.Min(_patternFiles.Count, start + PatternPreviewPageSize - 1);
        PatternPreviewRangeText = $"第 {start}~{end} / {_patternFiles.Count} 张";
    }

    private void ResetPatternPagination(int totalFiles)
    {
        _suppressPatternPageReload = true;
        try
        {
            PatternPreviewTotalPages = Math.Max(1, (totalFiles + PatternPreviewPageSize - 1) / PatternPreviewPageSize);
            PatternPreviewPageIndex = 1;
        }
        finally
        {
            _suppressPatternPageReload = false;
        }
        UpdatePatternPreviewRangeLabel();
    }

    private async Task LoadPatternFolderAsync(string rawPath, int debounceMs = 0)
    {
        _previewLoadCts?.Cancel();
        _previewLoadCts?.Dispose();
        _previewPageLoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _previewLoadCts = cts;
        var token = cts.Token;

        try
        {
            if (debounceMs > 0)
            {
                await Task.Delay(debounceMs, token);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        ClearPreviewThumbnails();

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            _patternFiles = [];
            DetectedPatternCount = 0;
            ResetPatternPagination(0);
            PatternFolderSummary = "未选择图案目录（当前显示内置校准样板图）";
            _patternPreviewDirty = true;
            NotifyPatternFilesChangedForSamplingTest();
            RefreshProjectionPreviewBitmap();
            SchedulePatternPreviewPageLoad(debounceMs: 0);
            RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
            UpdateSetupChecklist();
            return;
        }

        var path = rawPath.Trim();
        if (!Directory.Exists(path))
        {
            _patternFiles = [];
            DetectedPatternCount = 0;
            ResetPatternPagination(0);
            PatternFolderSummary = "目录不存在，请核对路径";
            SetupGuideMessage = $"图案目录不存在: {path}";
            _patternPreviewDirty = true;
            NotifyPatternFilesChangedForSamplingTest();
            RefreshProjectionPreviewBitmap();
            SchedulePatternPreviewPageLoad(debounceMs: 0);
            RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
            UpdateSetupChecklist();
            return;
        }

        try
        {
            var files = await Task.Run(() =>
                Directory.EnumerateFiles(path)
                    .Where(f => SupportedImageExtensions.Contains(Path.GetExtension(f)))
                    .OrderBy(f => Path.GetFileName(f), NaturalStringComparer.Instance)
                    .ToList(), token);

            if (token.IsCancellationRequested)
            {
                return;
            }

            _patternFiles = files;
            DetectedPatternCount = files.Count;
            ResetPatternPagination(files.Count);

            PatternFolderSummary = files.Count > 0
                ? $"已识别 {files.Count} 张采样图案（可翻页按需预览）"
                : "目录有效，但未找到常见图片文件（.png/.bmp/.jpg/.tif）";
            SetupGuideMessage = files.Count > 0
                ? $"图案加载完成：共 {files.Count} 张图案，首张为 {Path.GetFileName(files[0])}。"
                : "所选目录下未找到图片文件，请更换采样图案文件夹。";

            _patternPreviewDirty = true;
            NotifyPatternFilesChangedForSamplingTest();
            RefreshProjectionPreviewBitmap();
            RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
            UpdateSetupChecklist();

            SchedulePatternPreviewPageLoad(debounceMs: 0);
        }
        catch (OperationCanceledException)
        {
            // 忽略旧任务取消
        }
        catch (Exception ex)
        {
            _patternFiles = [];
            DetectedPatternCount = 0;
            ResetPatternPagination(0);
            PatternFolderSummary = $"读取目录出错: {ex.Message}";
            SetupGuideMessage = $"读取图案目录异常: {ex.Message}";
            RefreshProjectionPreviewBitmap();
            RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
            UpdateSetupChecklist();
        }
    }

    private void SchedulePatternPreviewPageLoad(int debounceMs)
    {
        _previewPageLoadCts?.Cancel();
        _previewPageLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewPageLoadCts = cts;
        var token = cts.Token;

        int pageIndex = PatternPreviewPageIndex;
        int startIdx = (pageIndex - 1) * PatternPreviewPageSize;
        var pageTargets = _patternFiles.Count > 0
            ? _patternFiles
                .Skip(startIdx)
                .Take(PatternPreviewPageSize)
                .Select((path, offset) => (PatternIndex: startIdx + offset, FilePath: path))
                .ToList()
            : null;

        _ = LoadPatternPreviewPageAsync(pageTargets, debounceMs, token);
    }

    private async Task LoadPatternPreviewPageAsync(
        List<(int PatternIndex, string FilePath)>? targets,
        int debounceMs,
        CancellationToken token)
    {
        try
        {
            if (debounceMs > 0)
            {
                await Task.Delay(debounceMs, token);
            }

            var loadedPreviews = await Task.Run(() =>
            {
                var list = new List<PatternPreviewItem>(targets?.Count ?? 1);
                if (targets is null || targets.Count == 0)
                {
                    token.ThrowIfCancellationRequested();
                    using var stream = AssetLoader.Open(new Uri("avares://AvaloniaSpi/Assets/sample-pattern.png"));
                    var thumb = Bitmap.DecodeToWidth(stream, 220, BitmapInterpolationMode.MediumQuality);
                    list.Add(new PatternPreviewItem
                    {
                        IndexLabel = "#1 样板",
                        FileName = "内置校准样板图",
                        Thumbnail = thumb,
                        PatternIndex = 0,
                        FilePath = null,
                        IsBuiltInSample = true
                    });
                    return list;
                }

                foreach (var (patternIndex, file) in targets)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var fs = File.OpenRead(file);
                        var thumb = Bitmap.DecodeToWidth(fs, 220, BitmapInterpolationMode.MediumQuality);
                        list.Add(new PatternPreviewItem
                        {
                            IndexLabel = $"#{patternIndex + 1}",
                            FileName = Path.GetFileName(file),
                            Thumbnail = thumb,
                            PatternIndex = patternIndex,
                            FilePath = file,
                            IsBuiltInSample = false
                        });
                    }
                    catch
                    {
                        // 忽略损坏文件
                    }
                }
                return list;
            }, token);

            if (token.IsCancellationRequested)
            {
                foreach (var item in loadedPreviews) item.Dispose();
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested)
                {
                    foreach (var item in loadedPreviews) item.Dispose();
                    return;
                }

                ClearPreviewThumbnails();
                foreach (var item in loadedPreviews)
                {
                    PreviewPatterns.Add(item);
                }
                HasPreviewPatterns = PreviewPatterns.Count > 0;
                _patternPreviewDirty = false;
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
            // 忽略过期翻页任务
        }
    }

    private void ClearPreviewThumbnails()
    {
        foreach (var item in PreviewPatterns)
        {
            item.Dispose();
        }
        PreviewPatterns.Clear();
        HasPreviewPatterns = false;
    }

    private void DisposePatternSetupResources()
    {
        _previewLoadCts?.Cancel();
        _previewLoadCts?.Dispose();
        _previewLoadCts = null;
        _previewPageLoadCts?.Cancel();
        _previewPageLoadCts?.Dispose();
        _previewPageLoadCts = null;
        ClearPreviewThumbnails();
    }
}
