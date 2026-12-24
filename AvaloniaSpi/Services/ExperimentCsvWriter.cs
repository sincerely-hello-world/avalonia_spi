using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace AvaloniaSpi.Services;

/// <summary>
/// 单像素成像采样数据 CSV 单均值列无锁队列 + 独立后台线程批量写入器（正式实验与 M 次采样测试共用）。
/// 数据采集线程调用 WriteFrameMeanRow 时零锁、零字符串格式化、零磁盘 I/O，仅向 Channel 投递轻量结构体，避免阻塞数据流。
/// 格式：Pattern,ADC_Mean（保留 4 位小数，完全兼容第 9 页真实 CSV 重建解析器）。
/// </summary>
public sealed class ExperimentCsvWriter : IDisposable
{
    public const int DefaultBatchFlushRowThreshold = 200;
    public const int DefaultBatchFlushByteThreshold = 64 * 1024;
    private const int StreamBufferSize = 64 * 1024;

    private enum WriteCommandKind : byte
    {
        AppendRow,
        Flush
    }

    private readonly record struct WriteCommand(
        WriteCommandKind Kind,
        string? PatternId,
        double MeanAdc,
        TaskCompletionSource<bool>? FlushBarrier);

    private readonly StreamWriter _writer;
    private readonly StringBuilder _rowBuffer = new(16 * 1024);
    private readonly Channel<WriteCommand> _writeChannel =
        Channel.CreateUnbounded<WriteCommand>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
    private readonly Task _writerTask;

    private int _bufferedRowCount;
    private int _writtenRowCount;
    private int _flushedRowCount;
    private int _batchFlushCount;
    private int _disposed;
    private Exception? _backgroundWriteError;

    public string FilePath { get; }
    public int BatchFlushRowThreshold { get; }
    public int BatchFlushByteThreshold { get; }

    public int WrittenRowCount => Volatile.Read(ref _writtenRowCount);
    public int FlushedRowCount => Volatile.Read(ref _flushedRowCount);
    public int PendingRowCount => Math.Max(0, WrittenRowCount - FlushedRowCount);
    public int BatchFlushCount => Volatile.Read(ref _batchFlushCount);

    /// <summary>
    /// 解析工作区顶层存储目录（无论从工作区根目录还是 AvaloniaSpi 子目录启动，均统一指向顶层 data/、logs/ 与 spi_config.yaml）。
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

    public ExperimentCsvWriter(
        string outputDirectory,
        string filePrefix,
        int batchFlushRowThreshold = DefaultBatchFlushRowThreshold,
        int batchFlushByteThreshold = DefaultBatchFlushByteThreshold)
    {
        BatchFlushRowThreshold = Math.Max(1, batchFlushRowThreshold);
        BatchFlushByteThreshold = Math.Max(1024, batchFlushByteThreshold);
        Directory.CreateDirectory(outputDirectory);

        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        FilePath = Path.Combine(outputDirectory, $"{filePrefix}_{timestamp}.csv");

        var stream = new FileStream(
            FilePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: StreamBufferSize);
        _writer = new StreamWriter(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: StreamBufferSize);

        // 单均值列表头: Pattern,ADC_Mean
        _writer.WriteLine("Pattern,ADC_Mean");
        _writer.Flush();

        // 独占独立后台长运行线程负责格式化、攒批与磁盘写入
        _writerTask = Task.Factory.StartNew(
            WriteLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// 无锁投递单帧图案均值至后台写入线程（采集热路径零格式化、零锁、零 I/O）。
    /// </summary>
    public void WriteFrameMeanRow(string patternIdentifier, double meanAdc)
    {
        if (!double.IsFinite(meanAdc))
        {
            throw new ArgumentException($"单帧 ADC 均值必须为有限数值，实际为 {meanAdc}。", nameof(meanAdc));
        }

        ThrowIfFaultedOrDisposed();

        if (!_writeChannel.Writer.TryWrite(new WriteCommand(WriteCommandKind.AppendRow, patternIdentifier, meanAdc, null)))
        {
            ThrowIfFaultedOrDisposed();
            throw new ObjectDisposedException(nameof(ExperimentCsvWriter));
        }

        Interlocked.Increment(ref _writtenRowCount);
    }

    /// <summary>
    /// 非阻塞请求后台线程将当前内存缓冲立即刷盘（供 UI 暂停路径使用，不卡 UI 线程）。
    /// </summary>
    public void RequestFlush()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _backgroundWriteError) is not null)
        {
            return;
        }

        _writeChannel.Writer.TryWrite(new WriteCommand(WriteCommandKind.Flush, null, 0.0, null));
    }

    /// <summary>
    /// 异步请求后台线程刷盘并等待所有已投递记录落盘完成。
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        var existingError = Volatile.Read(ref _backgroundWriteError);
        if (existingError is not null)
        {
            throw new IOException($"后台批量写入 CSV 失败: {existingError.Message}", existingError);
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_writeChannel.Writer.TryWrite(new WriteCommand(WriteCommandKind.Flush, null, 0.0, barrier)))
        {
            return;
        }

        await barrier.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Flush()
    {
        FlushAsync().GetAwaiter().GetResult();
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var cmd in _writeChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (cmd.Kind == WriteCommandKind.AppendRow)
                {
                    AppendEscapedCsvField(_rowBuffer, cmd.PatternId ?? string.Empty);
                    _rowBuffer.Append(',').Append(cmd.MeanAdc.ToString("F4", CultureInfo.InvariantCulture));
                    _rowBuffer.Append(Environment.NewLine);
                    _bufferedRowCount++;

                    if (_bufferedRowCount >= BatchFlushRowThreshold || _rowBuffer.Length >= BatchFlushByteThreshold)
                    {
                        FlushBufferToDisk();
                    }
                }
                else
                {
                    FlushBufferToDisk();
                    cmd.FlushBarrier?.TrySetResult(true);
                }
            }

            // Channel 正常关闭时将残留行全部刷盘
            FlushBufferToDisk();
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _backgroundWriteError, ex);
            while (_writeChannel.Reader.TryRead(out var remaining))
            {
                remaining.FlushBarrier?.TrySetException(ex);
            }
        }
    }

    private void FlushBufferToDisk()
    {
        if (_bufferedRowCount <= 0)
        {
            return;
        }

        _writer.Write(_rowBuffer.ToString());
        _writer.Flush();
        Interlocked.Add(ref _flushedRowCount, _bufferedRowCount);
        Interlocked.Increment(ref _batchFlushCount);
        _rowBuffer.Clear();
        _bufferedRowCount = 0;
    }

    private void ThrowIfFaultedOrDisposed()
    {
        var err = Volatile.Read(ref _backgroundWriteError);
        if (err is not null)
        {
            throw new IOException($"后台批量写入 CSV 失败: {err.Message}", err);
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ExperimentCsvWriter));
        }
    }

    private static void AppendEscapedCsvField(StringBuilder target, string field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return;
        }

        if (field.IndexOfAny([',', '"', '\n', '\r']) < 0)
        {
            target.Append(field);
            return;
        }

        target.Append('"');
        for (int i = 0; i < field.Length; i++)
        {
            char c = field[i];
            if (c == '"')
            {
                target.Append("\"\"");
            }
            else
            {
                target.Append(c);
            }
        }
        target.Append('"');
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _writeChannel.Writer.TryComplete();

        try
        {
            _writerTask.GetAwaiter().GetResult();
        }
        catch
        {
            // 确保底层流仍然安全释放
        }
        finally
        {
            _writer.Flush();
            _writer.Dispose();
        }
    }
}
