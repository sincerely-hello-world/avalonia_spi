using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace AvaloniaSpi.Services;

/// <summary>
/// 单像素成像采样数据 CSV 多列实时写入器（正式实验与 M 次采样测试共用）。
/// 格式：首列为采样图案标识，第 2 至 K+1 列为该帧采集到的 Int16 ADC 数值（允许少点留空，但至少有 1 列有效数据）。
/// </summary>
public sealed class ExperimentCsvWriter : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly int _expectedSamplesPerFrame;

    public string FilePath { get; }
    public int WrittenRowCount { get; private set; }

    /// <summary>
    /// 解析工作区顶层存储目录（无论从工作区根目录还是 AvaloniaSpi 子目录启动，均统一指向顶层 data/ 与 logs/）。
    /// </summary>
    public static string ResolveWorkspaceRoot()
    {
        string cwd = Directory.GetCurrentDirectory();
        var parent = Directory.GetParent(cwd);
        if (string.Equals(Path.GetFileName(cwd), "AvaloniaSpi", StringComparison.OrdinalIgnoreCase) &&
            parent is not null &&
            (File.Exists(Path.Combine(parent.FullName, "mise.toml")) ||
             Directory.Exists(Path.Combine(parent.FullName, "data")) ||
             Directory.Exists(Path.Combine(parent.FullName, "logs"))))
        {
            return parent.FullName;
        }

        return cwd;
    }

    public ExperimentCsvWriter(string outputDirectory, string filePrefix, int expectedSamplesPerFrame)
    {
        if (expectedSamplesPerFrame < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedSamplesPerFrame), "每帧采样点数至少为 1。");
        }

        _expectedSamplesPerFrame = expectedSamplesPerFrame;
        Directory.CreateDirectory(outputDirectory);

        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        FilePath = Path.Combine(outputDirectory, $"{filePrefix}_{timestamp}.csv");

        var stream = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.Read);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // 写入表头: Pattern,ADC_1,ADC_2,...,ADC_K
        var header = new StringBuilder("Pattern");
        for (int i = 1; i <= _expectedSamplesPerFrame; i++)
        {
            header.Append(",ADC_").Append(i);
        }
        _writer.WriteLine(header.ToString());
        _writer.Flush();
    }

    /// <summary>
    /// 写入单帧图案采集结果。要求 samples 至少包含 1 个有效采样点；不足 expectedSamplesPerFrame 的列留空补齐逗号。
    /// </summary>
    public void WriteFrameRow(string patternIdentifier, IReadOnlyList<short> samples)
    {
        if (samples is null || samples.Count == 0)
        {
            throw new InvalidOperationException("单帧有效 ADC 采样点数不能为 0（至少需要 1 列有效数据）。");
        }

        var row = new StringBuilder(64);
        row.Append(EscapeCsvField(patternIdentifier));

        int validCount = Math.Min(samples.Count, _expectedSamplesPerFrame);
        for (int i = 0; i < validCount; i++)
        {
            row.Append(',').Append(samples[i]);
        }

        // 若少于目标点数（例如设定 3 点实收 2 点），补齐空列逗号保持多列结构对齐
        for (int i = validCount; i < _expectedSamplesPerFrame; i++)
        {
            row.Append(',');
        }

        _writer.WriteLine(row.ToString());
        _writer.Flush();
        WrittenRowCount++;
    }

    private static string EscapeCsvField(string field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return string.Empty;
        }

        if (field.Contains(',') || field.Contains('"') || field.Contains('\n') || field.Contains('\r'))
        {
            return $"\"{field.Replace("\"", "\"\"")}\"";
        }

        return field;
    }

    public static void OpenPathInSystemViewer(string path)
    {
        ProcessStartInfo psi;
        if (OperatingSystem.IsLinux())
        {
            psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(path);
        }
        else if (OperatingSystem.IsMacOS())
        {
            psi = new ProcessStartInfo("open") { UseShellExecute = false };
            psi.ArgumentList.Add(path);
        }
        else
        {
            psi = new ProcessStartInfo(path) { UseShellExecute = true };
        }

        Process.Start(psi);
    }

    public void Dispose()
    {
        _writer.Flush();
        _writer.Dispose();
    }
}
