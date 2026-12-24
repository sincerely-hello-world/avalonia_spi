using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AvaloniaSpi.Services;

/// <summary>
/// 全局 YAML 配置模型：汇总投影加载与区域设置（面板 3）、采集时序与重发（面板 4）及正式实验（面板 7）参数。
/// </summary>
public sealed class GlobalSpiConfig
{
    public int SchemaVersion { get; set; } = 1;

    public PatternSetupConfig PatternSetup { get; set; } = new();

    public TimingControlConfig TimingControl { get; set; } = new();

    public ProjectionSetupConfig ProjectionSetup { get; set; } = new();

    public FormalExperimentConfig FormalExperiment { get; set; } = new();
}

public sealed class PatternSetupConfig
{
    public string PatternFolderPath { get; set; } = string.Empty;
}

public sealed class TimingControlConfig
{
    public int SamplesPerFrame { get; set; } = 3;
    public decimal SettleDelayMs { get; set; } = 75.0m;
    public int ModbusTimeoutMarginMs { get; set; } = 500;
    public int ModbusMaxRetries { get; set; } = 3;
    public int CsvBatchFlushRows { get; set; } = ExperimentCsvWriter.DefaultBatchFlushRowThreshold;
    public bool EnableDifferentialSampling { get; set; }
    public bool EnableDarkBackgroundSubtraction { get; set; } = true;
    public int DarkBackgroundSampleCount { get; set; } = 20;
}

public sealed class ProjectionSetupConfig
{
    public int RegionWidth { get; set; } = 1080;
    public int RegionHeight { get; set; } = 1080;
    public int RegionOffsetX { get; set; } = 420;
    public int RegionOffsetY { get; set; }
    public string BackgroundHex { get; set; } = "#000000";
    public bool ShowPreviewRegionGuide { get; set; } = true;
    public bool EnablePreviewDragAdjust { get; set; }
}

public sealed class FormalExperimentConfig
{
    public string CsvOutputDirectory { get; set; } = string.Empty;
    public string LiveReconstructionAlgorithm { get; set; } = nameof(WalshReconstructionAlgorithm.InverseWalshTransform);
    public bool LiveReconClipNegative { get; set; } = true;
}

/// <summary>
/// 全局 YAML 配置文件序列化、反序列化与异步读写服务（使用 YamlDotNet）。
/// </summary>
public static class GlobalConfigService
{
    public const string DefaultConfigFileName = "spi_config.yaml";

    private static readonly Regex TrailingTimestampRegex =
        new(@"_\d{8}_\d{6}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string BuildTimestampedConfigFileName(string? baseFilePath = null, DateTime? timestamp = null)
    {
        string fileName = string.IsNullOrWhiteSpace(baseFilePath)
            ? DefaultConfigFileName
            : Path.GetFileName(baseFilePath.Trim());
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = DefaultConfigFileName;
        }

        string ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".yaml";
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = Path.GetFileNameWithoutExtension(DefaultConfigFileName);
        }

        stem = TrailingTimestampRegex.Replace(stem, string.Empty);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = Path.GetFileNameWithoutExtension(DefaultConfigFileName);
        }

        DateTime effectiveTime = timestamp ?? DateTime.Now;
        return $"{stem}_{effectiveTime:yyyyMMdd_HHmmss}{ext}";
    }

    private static readonly ISerializer YamlSerializer = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build();

    private static readonly IDeserializer YamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public static string GetDefaultConfigPath() =>
        Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), DefaultConfigFileName);

    public static string SerializeToYaml(GlobalSpiConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return YamlSerializer.Serialize(config);
    }

    public static GlobalSpiConfig DeserializeFromYaml(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return new GlobalSpiConfig();
        }

        return YamlDeserializer.Deserialize<GlobalSpiConfig>(yaml) ?? new GlobalSpiConfig();
    }

    public static GlobalSpiConfig LoadFromFile(string path)
    {
        string yaml = File.ReadAllText(path, Encoding.UTF8);
        return DeserializeFromYaml(yaml);
    }

    public static async Task<GlobalSpiConfig> LoadFromFileAsync(string path, CancellationToken ct = default)
    {
        string yaml = await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
        return DeserializeFromYaml(yaml);
    }

    public static async Task SaveToFileAsync(string path, GlobalSpiConfig config, CancellationToken ct = default)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string yaml = SerializeToYaml(config);
        await File.WriteAllTextAsync(path, yaml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct)
            .ConfigureAwait(false);
    }
}
