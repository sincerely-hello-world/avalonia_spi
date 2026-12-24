using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using AvaloniaSpi.Models;
using AvaloniaSpi.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 侧栏面板 6（位于「正式实验采样」之前）：
/// 将面板 3（投影加载与区域设置）、4（采集时序与重发）、7（正式实验）汇总为一份全局 YAML 配置，提供实验前全项检查与导入/导出/保存。
/// </summary>
public partial class MainViewModel
{
    private string _lastSavedGlobalYamlSnapshot = string.Empty;
    private bool _isApplyingGlobalConfig;

    public ObservableCollection<ConfigCheckItem> ConfigCheckItems { get; } = [];

    [ObservableProperty]
    public partial string GlobalConfigFilePath { get; set; } = GlobalConfigService.GetDefaultConfigPath();

    [ObservableProperty]
    public partial string GlobalConfigYamlPreview { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep6Summary))]
    public partial bool IsPreFlightReady { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep6Summary))]
    public partial bool HasUnsavedConfigChanges { get; set; }

    [ObservableProperty]
    public partial string ConfigSyncStatusText { get; set; } = "尚未加载或保存全局 YAML 配置";

    [ObservableProperty]
    public partial string PreFlightSummaryText { get; set; } = "请点击「刷新检查」核对全部实验前参数";

    [ObservableProperty]
    public partial int PreFlightErrorCount { get; set; }

    [ObservableProperty]
    public partial int PreFlightWarningCount { get; set; }

    public string NavStep6Summary => !IsPreFlightReady
        ? $"有 {PreFlightErrorCount} 项阻塞"
        : (HasUnsavedConfigChanges ? "待保存 YAML" : "检查通过");

    private void InitializeGlobalConfig()
    {
        GlobalConfigFilePath = GlobalConfigService.GetDefaultConfigPath();
        if (File.Exists(GlobalConfigFilePath))
        {
            try
            {
                var loaded = GlobalConfigService.LoadFromFile(GlobalConfigFilePath);
                ApplyGlobalConfig(loaded, applyPatternFolder: true);
                _lastSavedGlobalYamlSnapshot = GlobalConfigService.SerializeToYaml(CaptureCurrentGlobalConfig());
                HasUnsavedConfigChanges = false;
                ConfigSyncStatusText = $"已自动加载全局配置: {Path.GetFileName(GlobalConfigFilePath)}";
            }
            catch (Exception ex)
            {
                ConfigSyncStatusText = $"启动加载 YAML 失败（已使用默认值）: {ex.Message}";
                _lastSavedGlobalYamlSnapshot = string.Empty;
            }
        }
        else
        {
            ConfigSyncStatusText = $"默认配置文件尚未创建: {Path.GetFileName(GlobalConfigFilePath)}";
            _lastSavedGlobalYamlSnapshot = string.Empty;
        }

        RefreshConfigCheck();
    }

    public GlobalSpiConfig CaptureCurrentGlobalConfig()
    {
        return new GlobalSpiConfig
        {
            SchemaVersion = 1,
            PatternSetup = new PatternSetupConfig
            {
                PatternFolderPath = PatternFolderPath ?? string.Empty
            },
            TimingControl = new TimingControlConfig
            {
                SamplesPerFrame = SamplesPerFrame,
                SettleDelayMs = SettleDelayMs,
                ModbusTimeoutMarginMs = ModbusTimeoutMarginMs,
                ModbusMaxRetries = ModbusMaxRetries,
                CsvBatchFlushRows = CsvBatchFlushRows,
                EnableDifferentialSampling = EnableDifferentialSampling,
                EnableDarkBackgroundSubtraction = EnableDarkBackgroundSubtraction,
                DarkBackgroundSampleCount = DarkBackgroundSampleCount
            },
            ProjectionSetup = new ProjectionSetupConfig
            {
                RegionWidth = ProjectionRegionWidth,
                RegionHeight = ProjectionRegionHeight,
                RegionOffsetX = ProjectionRegionOffsetX,
                RegionOffsetY = ProjectionRegionOffsetY,
                BackgroundHex = ProjectionBackgroundHex,
                ShowPreviewRegionGuide = ShowPreviewRegionGuide,
                EnablePreviewDragAdjust = EnablePreviewDragAdjust
            },
            FormalExperiment = new FormalExperimentConfig
            {
                CsvOutputDirectory = CsvOutputDirectory,
                LiveReconstructionAlgorithm = FormalLiveReconstruction.SelectedAlgorithmOption?.Algorithm.ToString()
                    ?? nameof(WalshReconstructionAlgorithm.InverseWalshTransform),
                LiveReconClipNegative = FormalLiveReconstruction.ClipNegativeValues
            }
        };
    }

    public void ApplyGlobalConfig(GlobalSpiConfig config, bool applyPatternFolder)
    {
        ArgumentNullException.ThrowIfNull(config);
        _isApplyingGlobalConfig = true;
        try
        {
            // 3. 图案加载
            if (applyPatternFolder && config.PatternSetup is { } s2 &&
                !string.IsNullOrWhiteSpace(s2.PatternFolderPath))
            {
                PatternFolderPath = s2.PatternFolderPath;
            }

            // 4. 采集时序、Modbus 重发、CSV 落盘阈值与全黑背景扣除
            if (config.TimingControl is { } s4)
            {
                SamplesPerFrame = Math.Clamp(s4.SamplesPerFrame, 1, ushort.MaxValue);
                SettleDelayMs = Math.Clamp(s4.SettleDelayMs, 0m, 100_000m);
                ModbusTimeoutMarginMs = Math.Clamp(s4.ModbusTimeoutMarginMs, 100, 30_000);
                ModbusMaxRetries = Math.Clamp(s4.ModbusMaxRetries, 0, 10);
                CsvBatchFlushRows = Math.Clamp(s4.CsvBatchFlushRows, 10, 10000);
                EnableDifferentialSampling = s4.EnableDifferentialSampling;
                EnableDarkBackgroundSubtraction = s4.EnableDarkBackgroundSubtraction;
                DarkBackgroundSampleCount = Math.Clamp(s4.DarkBackgroundSampleCount, 1, ushort.MaxValue);
            }

            // 3. 投影区域设置
            if (config.ProjectionSetup is { } s5)
            {
                if (!string.IsNullOrWhiteSpace(s5.BackgroundHex))
                {
                    ProjectionBackgroundHex = s5.BackgroundHex;
                }
                ShowPreviewRegionGuide = s5.ShowPreviewRegionGuide;
                EnablePreviewDragAdjust = s5.EnablePreviewDragAdjust;

                if (s5.RegionWidth > 0 && s5.RegionHeight > 0)
                {
                    _hasUserCustomizedProjectionRegion = true;
                    _isUpdatingProjectionGeometry = true;
                    try
                    {
                        int w = Math.Clamp(s5.RegionWidth, 1, Math.Max(1, TargetScreenWidth));
                        int h = Math.Clamp(s5.RegionHeight, 1, Math.Max(1, TargetScreenHeight));
                        ProjectionRegionWidth = w;
                        ProjectionRegionHeight = h;
                        ProjectionRegionOffsetX = Math.Clamp(s5.RegionOffsetX, 0, Math.Max(0, TargetScreenWidth - w));
                        ProjectionRegionOffsetY = Math.Clamp(s5.RegionOffsetY, 0, Math.Max(0, TargetScreenHeight - h));
                    }
                    finally
                    {
                        _isUpdatingProjectionGeometry = false;
                    }
                    NotifyProjectionGeometryProperties();
                }
            }

            // 7. 正式实验
            if (config.FormalExperiment is { } s8)
            {
                if (!string.IsNullOrWhiteSpace(s8.CsvOutputDirectory))
                {
                    CsvOutputDirectory = s8.CsvOutputDirectory;
                }

                var parsedAlg = Enum.TryParse<WalshReconstructionAlgorithm>(s8.LiveReconstructionAlgorithm, ignoreCase: true, out var alg)
                    ? alg
                    : FormalLiveReconstruction.SelectedAlgorithmOption.Algorithm;
                FormalLiveReconstruction.ApplyAlgorithmSetting(parsedAlg, s8.LiveReconClipNegative);
            }
        }
        finally
        {
            _isApplyingGlobalConfig = false;
        }

        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
        UpdateSetupChecklist();
    }

    [RelayCommand]
    public void RefreshConfigCheck()
    {
        if (_isApplyingGlobalConfig)
        {
            return;
        }

        var currentConfig = CaptureCurrentGlobalConfig();
        string yaml = GlobalConfigService.SerializeToYaml(currentConfig);
        GlobalConfigYamlPreview = yaml;
        HasUnsavedConfigChanges = !string.Equals(yaml, _lastSavedGlobalYamlSnapshot, StringComparison.Ordinal);

        ConfigCheckItems.Clear();
        int errors = 0;
        int warnings = 0;

        void AddItem(string section, string title, string detail, bool isOk, bool isWarn, bool isError, DashboardPage target, string actionLabel)
        {
            if (isError) errors++;
            else if (isWarn) warnings++;
            ConfigCheckItems.Add(new ConfigCheckItem
            {
                Section = section,
                Title = title,
                Detail = detail,
                StatusLabel = isError ? "阻塞" : (isWarn ? "警告" : "通过"),
                IsOk = isOk,
                IsWarn = isWarn,
                IsError = isError,
                NavigateTargetPage = target,
                ActionLabel = actionLabel
            });
        }

        // 1. 面板 2：ADC串口数据设置
        if (IsSerialOpen)
        {
            AddItem(
                "面板 2",
                "ADC串口数据设置 (Modbus RTU)",
                $"已连接 {SelectedPort} @ {SelectedBaudRate} bps · 从站 #{ModbusSlaveId} · 默认速率 {SelectedAdcSps} SPS",
                isOk: true, isWarn: false, isError: false,
                DashboardPage.SerialMcu, "去查看");
        }
        else
        {
            AddItem(
                "面板 2",
                "ADC串口数据设置 (Modbus RTU)",
                "串口尚未打开！请先前往面板 2 打开串口并验证 0x06/0x41 通信后再启动正式实验。",
                isOk: false, isWarn: false, isError: true,
                DashboardPage.SerialMcu, "去连接");
        }

        // 2. 面板 3：采样图案加载
        if (DetectedPatternCount > 0 && !string.IsNullOrWhiteSpace(PatternFolderPath) && Directory.Exists(PatternFolderPath))
        {
            AddItem(
                "面板 3",
                "采样图案文件夹",
                $"已加载 {DetectedPatternCount} 张图案 · {PatternFolderPath}",
                isOk: true, isWarn: false, isError: false,
                DashboardPage.ProjectionAndPatternSetup, "去调整");
        }
        else
        {
            AddItem(
                "面板 3",
                "采样图案文件夹",
                "当前未加载外部图案目录，正式实验将仅使用内置样板图进行验证。",
                isOk: false, isWarn: true, isError: false,
                DashboardPage.ProjectionAndPatternSetup, "去加载");
        }

        // 3. 面板 3：投影区域设置
        bool regionValid = ProjectionRegionWidth >= 1 &&
                           ProjectionRegionHeight >= 1 &&
                           ProjectionRegionOffsetX >= 0 &&
                           ProjectionRegionOffsetY >= 0 &&
                           ProjectionRegionOffsetX + ProjectionRegionWidth <= TargetScreenWidth &&
                           ProjectionRegionOffsetY + ProjectionRegionHeight <= TargetScreenHeight;
        if (regionValid)
        {
            AddItem(
                "面板 3",
                "投影区域与背景",
                $"区域 {ProjectionRegionWidth}×{ProjectionRegionHeight} px @ ({ProjectionRegionOffsetX},{ProjectionRegionOffsetY}) · 背景 {ProjectionBackgroundHex} · 目标屏 {TargetScreenWidth}×{TargetScreenHeight}",
                isOk: true, isWarn: false, isError: false,
                DashboardPage.ProjectionAndPatternSetup, "去调整");
        }
        else
        {
            AddItem(
                "面板 3",
                "投影区域越界",
                $"当前投影区域 ({ProjectionRegionWidth}×{ProjectionRegionHeight} @ {ProjectionRegionOffsetX},{ProjectionRegionOffsetY}) 超出目标屏 ({TargetScreenWidth}×{TargetScreenHeight})！",
                isOk: false, isWarn: false, isError: true,
                DashboardPage.ProjectionAndPatternSetup, "去修正");
        }

        // 4. 面板 4：采集时序、动态超时、重试、落盘阈值与背景扣除
        bool hasNegPatternFiles = _patternFiles.Any(p =>
            Path.GetFileName(p).Contains("_neg", StringComparison.OrdinalIgnoreCase));
        if (!IsControlSettingsSafe)
        {
            AddItem(
                "面板 4",
                "采集时序与重试参数",
                $"参数校验未通过：{CurrentSafetyViolationDetail}",
                isOk: false, isWarn: false, isError: true,
                DashboardPage.TimingControl, "去修正");
        }
        else if (hasNegPatternFiles && EnableDifferentialSampling)
        {
            AddItem(
                "面板 4",
                "检测到重复差分风险",
                "图案文件已包含 _neg 互补负片，同时开启了「差分采样」，会导致双倍重复反色！建议关闭其一。",
                isOk: false, isWarn: true, isError: false,
                DashboardPage.TimingControl, "去检查");
        }
        else
        {
            AddItem(
                "面板 4",
                "采集时序、重试、落盘与背景策略",
                $"N={SamplesPerFrame} | 稳定等待 {SettleDelayMs:0.##} ms | 动态超时 {EffectiveSampleTimeoutMs} ms | 最多重发 {ModbusMaxRetries} 次 | 差分 {(EnableDifferentialSampling ? "开" : "关")} | CSV 阈值 {CsvBatchFlushRows} 帧 | 背景扣除 {(EnableDarkBackgroundSubtraction ? $"开 (N={DarkBackgroundSampleCount})" : "关")}",
                isOk: true, isWarn: false, isError: false,
                DashboardPage.TimingControl, "去调整");
        }

        // 5. 面板 7：正式实验 CSV 与在线重建
        if (string.IsNullOrWhiteSpace(CsvOutputDirectory))
        {
            AddItem(
                "面板 7",
                "CSV 输出目录",
                "CSV 输出目录为空，请先设置有效的保存目录。",
                isOk: false, isWarn: false, isError: true,
                DashboardPage.FormalExperiment, "去设置");
        }
        else
        {
            AddItem(
                "面板 7",
                "CSV 输出目录与在线重建",
                $"目录 {CsvOutputDirectory} | 算法 {FormalLiveReconstruction.SelectedAlgorithmOption?.ShortLabel} | 负值裁剪 {(FormalLiveReconstruction.ClipNegativeValues ? "开" : "关")}",
                isOk: true, isWarn: false, isError: false,
                DashboardPage.FormalExperiment, "去调整");
        }

        // 6. 全局 YAML 文件同步状态
        if (!File.Exists(GlobalConfigFilePath))
        {
            AddItem(
                "YAML",
                "全局配置文件状态",
                $"尚未保存至 {GlobalConfigFilePath}；建议点击「保存 YAML」固化本次实验参数。",
                isOk: false, isWarn: true, isError: false,
                DashboardPage.ConfigCheck, "待保存");
        }
        else if (HasUnsavedConfigChanges)
        {
            AddItem(
                "YAML",
                "全局配置文件有未保存更改",
                $"当前面板 3/4/7 参数与 {Path.GetFileName(GlobalConfigFilePath)} 不一致，建议保存后再开始实验。",
                isOk: false, isWarn: true, isError: false,
                DashboardPage.ConfigCheck, "待保存");
        }
        else
        {
            AddItem(
                "YAML",
                "全局配置文件已同步",
                $"与 {GlobalConfigFilePath} 完全一致。",
                isOk: true, isWarn: false, isError: false,
                DashboardPage.ConfigCheck, "已同步");
        }

        PreFlightErrorCount = errors;
        PreFlightWarningCount = warnings;
        IsPreFlightReady = errors == 0;

        PreFlightSummaryText = errors > 0
            ? $"检查未通过：{errors} 项阻塞错误、{warnings} 项提醒，请先处理阻塞项后再启动正式实验。"
            : (warnings > 0
                ? $"可执行实验（0 项阻塞，{warnings} 项提醒，请确认提醒内容）。"
                : "全部检查通过（0 错误、0 警告），可放心进入面板 7 启动正式实验！");
    }

    [RelayCommand]
    private async Task SaveGlobalYamlConfigAsync()
    {
        try
        {
            var cfg = CaptureCurrentGlobalConfig();
            string path = string.IsNullOrWhiteSpace(GlobalConfigFilePath)
                ? GlobalConfigService.GetDefaultConfigPath()
                : GlobalConfigFilePath.Trim();
            GlobalConfigFilePath = path;

            await GlobalConfigService.SaveToFileAsync(path, cfg);
            _lastSavedGlobalYamlSnapshot = GlobalConfigService.SerializeToYaml(cfg);
            HasUnsavedConfigChanges = false;
            ConfigSyncStatusText = $"已保存全局 YAML 配置 ({DateTime.Now:HH:mm:ss}): {path}";
            SetupGuideMessage = $"已保存全局 YAML 配置至 {path}";
            RefreshConfigCheck();
        }
        catch (Exception ex)
        {
            ConfigSyncStatusText = $"保存 YAML 失败: {ex.Message}";
            SetupGuideMessage = $"保存全局 YAML 配置失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ReloadGlobalYamlConfigAsync()
    {
        if (string.IsNullOrWhiteSpace(GlobalConfigFilePath) || !File.Exists(GlobalConfigFilePath))
        {
            ConfigSyncStatusText = "未找到指定的 YAML 配置文件，请先保存或导入。";
            return;
        }

        try
        {
            var cfg = await GlobalConfigService.LoadFromFileAsync(GlobalConfigFilePath);
            ApplyGlobalConfig(cfg, applyPatternFolder: true);
            _lastSavedGlobalYamlSnapshot = GlobalConfigService.SerializeToYaml(CaptureCurrentGlobalConfig());
            HasUnsavedConfigChanges = false;
            ConfigSyncStatusText = $"已重新加载 YAML ({DateTime.Now:HH:mm:ss}): {GlobalConfigFilePath}";
            SetupGuideMessage = $"已从 {GlobalConfigFilePath} 加载全局配置（面板 2/4/5/8）。";
            RefreshConfigCheck();
        }
        catch (Exception ex)
        {
            ConfigSyncStatusText = $"加载 YAML 失败: {ex.Message}";
            SetupGuideMessage = $"加载全局 YAML 配置失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportGlobalYamlConfigAsync()
    {
        if (PickFileInteraction is null)
        {
            return;
        }

        var path = await PickFileInteraction.Invoke("导入全局 YAML 配置文件", ["*.yaml", "*.yml"]);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var cfg = await GlobalConfigService.LoadFromFileAsync(path);
            GlobalConfigFilePath = path;
            ApplyGlobalConfig(cfg, applyPatternFolder: true);
            _lastSavedGlobalYamlSnapshot = GlobalConfigService.SerializeToYaml(CaptureCurrentGlobalConfig());
            HasUnsavedConfigChanges = false;
            ConfigSyncStatusText = $"已导入 YAML 配置: {path}";
            SetupGuideMessage = $"已导入并应用全局 YAML 配置: {path}";
            RefreshConfigCheck();
        }
        catch (Exception ex)
        {
            ConfigSyncStatusText = $"导入 YAML 失败: {ex.Message}";
            SetupGuideMessage = $"导入全局 YAML 配置失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportGlobalYamlConfigAsync()
    {
        if (PickSaveFileInteraction is null)
        {
            return;
        }

        var path = await PickSaveFileInteraction.Invoke(
            "导出全局 YAML 配置文件",
            GlobalConfigService.BuildTimestampedConfigFileName(GlobalConfigFilePath),
            ["*.yaml", "*.yml"]);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var cfg = CaptureCurrentGlobalConfig();
            await GlobalConfigService.SaveToFileAsync(path, cfg);
            GlobalConfigFilePath = path;
            _lastSavedGlobalYamlSnapshot = GlobalConfigService.SerializeToYaml(cfg);
            HasUnsavedConfigChanges = false;
            ConfigSyncStatusText = $"已导出 YAML 配置: {path}";
            SetupGuideMessage = $"已导出全局 YAML 配置至: {path}";
            RefreshConfigCheck();
        }
        catch (Exception ex)
        {
            ConfigSyncStatusText = $"导出 YAML 失败: {ex.Message}";
            SetupGuideMessage = $"导出全局 YAML 配置失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenGlobalYamlFile()
    {
        try
        {
            if (File.Exists(GlobalConfigFilePath))
            {
                ExperimentCsvWriter.OpenPathInSystemViewer(GlobalConfigFilePath);
            }
            else
            {
                string? dir = Path.GetDirectoryName(GlobalConfigFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                    ExperimentCsvWriter.OpenPathInSystemViewer(dir);
                }
            }
        }
        catch (Exception ex)
        {
            ConfigSyncStatusText = $"打开配置文件失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ResetGlobalYamlDefaultsAsync()
    {
        if (ConfirmDialogInteraction is not null)
        {
            bool confirmed = await ConfirmDialogInteraction.Invoke(
                "确认恢复默认配置",
                "确定要将面板 3（投影区域）、面板 4（采集时序、重试、落盘阈值与背景扣除）及面板 7（CSV 输出与在线重建）的参数恢复为默认值吗？\n\n注：此操作仅重置当前界面参数，不会立即覆盖磁盘上的 YAML 配置文件。",
                "确认恢复默认",
                true);
            if (!confirmed)
            {
                return;
            }
        }

        var defaults = new GlobalSpiConfig
        {
            FormalExperiment = new FormalExperimentConfig
            {
                CsvOutputDirectory = Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "data")
            }
        };
        ApplyGlobalConfig(defaults, applyPatternFolder: false);
        ConfigSyncStatusText = "已恢复面板 3/4/7 默认参数（未覆盖磁盘 YAML，需点击「保存 YAML」生效）。";
        RefreshConfigCheck();
    }

    [RelayCommand]
    private async Task HandleConfigCheckItemActionAsync(ConfigCheckItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (string.Equals(item.Section, "YAML", StringComparison.OrdinalIgnoreCase) && item.IsWarn)
        {
            try
            {
                string? targetDir = null;
                if (!string.IsNullOrWhiteSpace(GlobalConfigFilePath))
                {
                    targetDir = Path.GetDirectoryName(GlobalConfigFilePath.Trim());
                }
                if (string.IsNullOrWhiteSpace(targetDir))
                {
                    targetDir = ExperimentCsvWriter.ResolveWorkspaceRoot();
                }

                string targetPath = Path.Combine(
                    targetDir,
                    GlobalConfigService.BuildTimestampedConfigFileName(GlobalConfigFilePath));
                var cfg = CaptureCurrentGlobalConfig();
                await GlobalConfigService.SaveToFileAsync(targetPath, cfg);

                GlobalConfigFilePath = targetPath;
                _lastSavedGlobalYamlSnapshot = GlobalConfigService.SerializeToYaml(cfg);
                HasUnsavedConfigChanges = false;
                ConfigSyncStatusText = $"已按默认导出名保存全局 YAML 配置 ({DateTime.Now:HH:mm:ss}): {targetPath}";
                SetupGuideMessage = $"已保存全局 YAML 配置至 {targetPath}";
                RefreshConfigCheck();
            }
            catch (Exception ex)
            {
                ConfigSyncStatusText = $"保存 YAML 失败: {ex.Message}";
                SetupGuideMessage = $"保存全局 YAML 配置失败: {ex.Message}";
            }
            return;
        }

        SelectedPage = item.NavigateTargetPage;
    }

    private void NotifyConfigDirtyIfInitialized()
    {
        if (_isApplyingGlobalConfig)
        {
            return;
        }

        if (SelectedPage == DashboardPage.ConfigCheck)
        {
            RefreshConfigCheck();
        }
        else if (!string.IsNullOrEmpty(_lastSavedGlobalYamlSnapshot))
        {
            string current = GlobalConfigService.SerializeToYaml(CaptureCurrentGlobalConfig());
            HasUnsavedConfigChanges = !string.Equals(current, _lastSavedGlobalYamlSnapshot, StringComparison.Ordinal);
        }
    }
}
