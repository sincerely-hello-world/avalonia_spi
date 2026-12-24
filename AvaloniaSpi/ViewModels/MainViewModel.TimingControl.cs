using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AvaloniaSpi.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaSpi.ViewModels;

/// <summary>
/// 侧栏面板 4：Modbus One-Shot 采集时序与重发参数设置（已移除固定图案切换频率）。
/// 节奏严格由上位机主站驱动：投影图案 i -> 等待稳定时间 -> 0x41(N) 触发采样 -> CRC 校验/重发 -> 翻至下一张。
/// </summary>
public partial class MainViewModel
{
    private CancellationTokenSource? _safetyPopupDebounceCts;

    private string _lastAlertedViolationSignature = string.Empty;
    private bool _isShowingSafetyWarning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep4Summary))]
    public partial int SamplesPerFrame { get; set; } = 3;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavStep4Summary))]
    public partial decimal SettleDelayMs { get; set; } = 75.0m;

    [ObservableProperty]
    public partial int ModbusTimeoutMarginMs { get; set; } = 500;

    [ObservableProperty]
    public partial int ModbusMaxRetries { get; set; } = 3;

    [ObservableProperty]
    public partial bool EnableDifferentialSampling { get; set; }

    [ObservableProperty]
    public partial int EffectiveSampleTimeoutMs { get; set; } = 1200;

    [ObservableProperty]
    public partial double EstimatedFrameDurationMs { get; set; } = 580.0;

    [ObservableProperty]
    public partial string SamplesPerFrameHint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SettleDelayHint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DynamicTimeoutHint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SettingsSummaryText { get; set; } = string.Empty;

    /// <summary>
    /// 全局参数合法性信号：当参数越界时置为 false，锁定测试与正式实验启动。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSafetyLocked))]
    [NotifyPropertyChangedFor(nameof(SafetySignalStatusText))]
    [NotifyPropertyChangedFor(nameof(NavStep4Summary))]
    [NotifyPropertyChangedFor(nameof(NavStep5Summary))]
    [NotifyCanExecuteChangedFor(nameof(ProjectSinglePreviewItemCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunMTestSamplingCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartFormalExperimentCommand))]
    public partial bool IsControlSettingsSafe { get; set; } = true;

    public bool IsSafetyLocked => !IsControlSettingsSafe;

    public string SafetySignalStatusText => IsControlSettingsSafe
        ? "参数检查: [通过] 允许执行单次/M次测试与正式实验"
        : "参数检查: [未通过 · 已锁定] 请修正上方越界参数";

    [ObservableProperty]
    public partial string CurrentSafetyViolationDetail { get; set; } = string.Empty;

    partial void OnSamplesPerFrameChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, ushort.MaxValue);
        if (clamped != value)
        {
            SamplesPerFrame = clamped;
            return;
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: true);
        UpdateSetupChecklist();
    }

    partial void OnSettleDelayMsChanged(decimal value)
    {
        var rounded = Math.Clamp(Math.Round(value, 2), 0m, 100_000m);
        if (rounded != value)
        {
            SettleDelayMs = rounded;
            return;
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: true);
        UpdateSetupChecklist();
    }

    partial void OnModbusTimeoutMarginMsChanged(int value)
    {
        int clamped = Math.Clamp(value, 100, 30_000);
        if (clamped != value)
        {
            ModbusTimeoutMarginMs = clamped;
            return;
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
    }

    partial void OnModbusMaxRetriesChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 10);
        if (clamped != value)
        {
            ModbusMaxRetries = clamped;
            return;
        }
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
    }

    partial void OnEnableDifferentialSamplingChanged(bool value)
    {
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
        UpdateSetupChecklist();
    }

    private void RecalculateTimingAndEvaluateSafety(bool scheduleWarningPopup)
    {
        ushort sps = SelectedAdcSps;
        double singlePointMs = Ads1115SpsCatalog.GetSinglePointMs(sps);
        double acqWindowMs = Ads1115SpsCatalog.CalculateAcquireWindowMs(SamplesPerFrame, sps);
        int timeoutMs = Ads1115SpsCatalog.CalculateRecommendedTimeoutMs(SamplesPerFrame, sps, ModbusTimeoutMarginMs);
        double estFrameMs = Ads1115SpsCatalog.EstimateFrameTotalMs((double)SettleDelayMs, SamplesPerFrame, sps, SelectedBaudRate);

        EffectiveSampleTimeoutMs = timeoutMs;
        EstimatedFrameDurationMs = estFrameMs;

        var violations = new List<string>(3);

        if (SamplesPerFrame < 1 || SamplesPerFrame > ushort.MaxValue)
        {
            violations.Add($"• 单帧采样次数 N ({SamplesPerFrame}) 超出 UInt16 范围 (1 ~ 65535)。");
        }

        if (SettleDelayMs < 0m)
        {
            violations.Add($"• 投影稳定等待时间 ({SettleDelayMs:0.##} ms) 不能为负数。");
        }

        if (ModbusSlaveId < ModbusAdcProtocol.MinSlaveId || ModbusSlaveId > ModbusAdcProtocol.MaxSlaveId)
        {
            violations.Add($"• Modbus 从站地址 ({ModbusSlaveId}) 超出规范范围 (1 ~ 247)。");
        }

        if (ModbusTimeoutMarginMs < 100)
        {
            violations.Add($"• 响应超时额外余量 ({ModbusTimeoutMarginMs} ms) 过小，至少需要 100 ms。");
        }

        SamplesPerFrameHint =
            $"范围 1~65535 | 当前 {sps} SPS ({singlePointMs:F2} ms/点) → 物理采样窗口约 {acqWindowMs:F1} ms";
        SettleDelayHint =
            "上位机切图后等待投影光路稳定的时间（默认 75 ms，下位机不感知此等待）";
        DynamicTimeoutHint =
            $"自动生效超时 = max(500, ceil({acqWindowMs:F0} × 1.35) + {ModbusTimeoutMarginMs}) = {timeoutMs} ms（覆盖 N 次采样，避免误判重发）";

        if (violations.Count == 0)
        {
            IsControlSettingsSafe = true;
            CurrentSafetyViolationDetail = string.Empty;
            _lastAlertedViolationSignature = string.Empty;
            _safetyPopupDebounceCts?.Cancel();
        }
        else
        {
            IsControlSettingsSafe = false;
            CurrentSafetyViolationDetail = string.Join("\n", violations);
            SetupGuideMessage = "参数告警：步骤 4 存在越界参数，请修正后再执行测试或正式实验。";

            if (scheduleWarningPopup)
            {
                ScheduleDebouncedSafetyWarningPopup();
            }
        }

        int basePatternCount = DetectedPatternCount;
        int diffMultiplier = EnableDifferentialSampling ? 2 : 1;
        int totalFrames = basePatternCount * diffMultiplier;
        double totalSeconds = totalFrames > 0 ? (totalFrames * estFrameMs / 1000.0) : 0.0;

        var sb = new StringBuilder();
        sb.AppendLine(
            $"图案数: {basePatternCount} 张 | 差分采样: {(EnableDifferentialSampling ? "开启 (正负双帧 ×2)" : "关闭 (单帧 ×1)")} | 总投影帧: {totalFrames} 帧");
        sb.AppendLine(
            $"控制模式: Modbus RTU One-Shot (从站 #{ModbusSlaveId}, {SelectedBaudRate} bps) | 速率(0x06): {sps} SPS | 每帧(0x41): N={SamplesPerFrame} 次");
        sb.AppendLine(
            $"单帧预算: 稳定等待 {SettleDelayMs:0.##} ms + 物理采集 {acqWindowMs:F1} ms + 通信开销 → 约 {estFrameMs:F1} ms/帧");
        sb.AppendLine(
            $"容错策略: 0x41 动态超时 {timeoutMs} ms | CRC/超时/从站忙(0x06) 最大重发 {ModbusMaxRetries} 次");
        sb.AppendLine(
            $"落盘与背景: CSV 每 {CsvBatchFlushRows} 帧后台批量落盘 | 全黑背景扣除: {(EnableDarkBackgroundSubtraction ? $"开启 (N={DarkBackgroundSampleCount})" : "关闭")}");

        if (acqWindowMs > 10_000.0)
        {
            sb.AppendLine(
                $"提示: 当前单帧物理采样耗时约 {acqWindowMs / 1000.0:F1} s（较长），如需提速请在步骤 2 提高 ADS1115 SPS 或适当减小 N。");
        }

        sb.AppendLine(
            basePatternCount > 0
                ? $"预估整体实验时间: {FormatDuration(TimeSpan.FromSeconds(totalSeconds))} ({totalSeconds:F2} s)"
                : "预估整体实验时间: 选择图案文件夹后自动计算");
        sb.Append(SafetySignalStatusText);

        SettingsSummaryText = sb.ToString();
    }

    private void ScheduleDebouncedSafetyWarningPopup()
    {
        _safetyPopupDebounceCts?.Cancel();
        _safetyPopupDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _safetyPopupDebounceCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => _ = TriggerSafetyWarningIfInvalidAsync(forceEvenIfSame: false));
            }
            catch (OperationCanceledException)
            {
                // 用户仍在输入中
            }
        }, token);
    }

    public Task CommitAndCheckControlSettingsAsync(bool forcePopup = false)
    {
        _safetyPopupDebounceCts?.Cancel();
        RecalculateTimingAndEvaluateSafety(scheduleWarningPopup: false);
        UpdateSetupChecklist();
        return TriggerSafetyWarningIfInvalidAsync(forceEvenIfSame: forcePopup);
    }

    [RelayCommand]
    private async Task ManualValidateSettingsAsync()
    {
        await CommitAndCheckControlSettingsAsync(forcePopup: true);
        if (IsControlSettingsSafe)
        {
            SetupGuideMessage =
                $"参数校验通过：One-Shot 模式 (N={SamplesPerFrame}, {SelectedAdcSps} SPS, 稳定 {SettleDelayMs:0.##} ms, 超时 {EffectiveSampleTimeoutMs} ms)。";
        }
    }

    private async Task TriggerSafetyWarningIfInvalidAsync(bool forceEvenIfSame)
    {
        if (IsControlSettingsSafe || _isShowingSafetyWarning || WarningDialogInteraction is null)
        {
            return;
        }

        string signature = $"{SamplesPerFrame}|{SettleDelayMs}|{ModbusSlaveId}|{ModbusTimeoutMarginMs}";
        if (!forceEvenIfSame && signature == _lastAlertedViolationSignature)
        {
            return;
        }

        _lastAlertedViolationSignature = signature;
        _isShowingSafetyWarning = true;
        try
        {
            string warningBody =
                "检测到「4. 采集时序与 Modbus 重发设置」存在越界参数：\n\n" +
                CurrentSafetyViolationDetail +
                "\n\n测试栏与正式实验启动已暂时锁定，请修正上述参数后再继续。";

            await WarningDialogInteraction.Invoke("采集参数检查未通过", warningBody);
        }
        finally
        {
            _isShowingSafetyWarning = false;
        }
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts.TotalHours >= 1)
        {
            return $"{(int)ts.TotalHours:D2}时 {ts.Minutes:D2}分 {ts.Seconds:D2}.{ts.Milliseconds / 100}秒";
        }
        return $"{ts.Minutes:D2}分 {ts.Seconds:D2}.{ts.Milliseconds / 100}秒";
    }
}
