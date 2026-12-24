using AvaloniaSpi.ViewModels;

namespace AvaloniaSpi.Models;

/// <summary>
/// 第 7 页（正式实验前「配置检查」）中的单项核查结果条目。
/// </summary>
public sealed class ConfigCheckItem
{
    public required string Section { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public required string StatusLabel { get; init; }
    public required bool IsOk { get; init; }
    public required bool IsWarn { get; init; }
    public required bool IsError { get; init; }
    public required DashboardPage NavigateTargetPage { get; init; }
    public required string ActionLabel { get; init; }
}
