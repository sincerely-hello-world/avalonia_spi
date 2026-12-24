using System;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaSpi.Services.PatternGeneration;

/// <summary>
/// FSI 傅里叶单像素成像投影图案生成器（接口预留，当前版本暂未实现）。
/// </summary>
public sealed class FourierFsiPatternGenerator : IPatternGenerator
{
    public PatternGenerationMethod Method => PatternGenerationMethod.FourierFsi;
    public string DisplayName => "FSI 傅里叶方法（预留，暂未实现）";
    public string Description => "预留基于傅里叶频谱相移条纹的投影图案生成扩展点。";
    public bool IsImplemented => false;

    public PatternGenerationPlan BuildPlan(PatternGenerationOptions options)
    {
        throw new NotSupportedException("FSI 傅里叶投影图案生成方法已预留接口，当前版本暂未实现。");
    }

    public Task<PatternGenerationResult> GenerateAsync(
        PatternGenerationOptions options,
        IProgress<PatternGenerationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("FSI 傅里叶投影图案生成方法已预留接口，当前版本暂未实现。");
    }
}
