using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace AvaloniaSpi.Services;

public enum SerialDisplayMode
{
    ParsedText,
    Hex
}

public readonly record struct SpsConfigResult(
    bool Success,
    ushort ActiveSps,
    AdcReplyStatus Status,
    string Message);

/// <summary>
/// 高频（默认 460800）串口通信服务：
/// 1. 持续读取二进制流并使用 AdcStreamParser 解码 16 字节帧（0x01 采样帧、0x91 应答帧）；
/// 2. 支持空闲“暂停读取”（保持串口打开并占用，停止高频读取解析；测试实验、正式实验及 0x11 指令期间自动无缝接管恢复读取）；
/// 3. 支持 0x11 设置 ADS1115 SPS 档位请求与 500ms 超时重试同步，应答瞬间在流内清空旧样本；
/// 4. 支持 TXT 解析与 16 进制 HEX 双模式显示。
/// </summary>
public sealed class SerialPortService : IDisposable
{
    private readonly object _captureLock = new();
    private readonly object _replyLock = new();
    private readonly object _pauseGateLock = new();
    private readonly ConcurrentQueue<string> _uiMessageQueue = new();
    private readonly List<short> _capturedSamples = new(32);

    private SerialPort? _serialPort;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;

    // 空闲暂停读取控制（测试与正式实验通过引用计数自动覆盖）
    private volatile bool _pauseIdleReading;
    private int _activeSessionCount;
    private volatile bool _resetParserAndDiscardRequested;
    private TaskCompletionSource<bool> _resumeGate = CreateSignaledGate();

    // 后台异步写文件日志通道
    private Channel<string>? _fileLogChannel;
    private CancellationTokenSource? _fileLogCts;
    private Task? _fileLogTask;

    // 0x11 -> 0x91 请求握手跟踪
    private uint _requestIdCounter;
    private uint _pendingRequestId;
    private ushort _pendingTargetSps;
    private TaskCompletionSource<AdcDecodedFrame>? _pendingReplyTcs;

    // 当前帧图案的 ADC 采样收集状态
    private bool _isCapturingFrame;
    private int _captureMaxPoints;
    private TaskCompletionSource<bool>? _captureFullOrFirstPointTcs;

    // 序号连续性与最新读数统计
    private bool _hasLastSequence;
    private uint _lastSequence;
    private long _totalSampleCount;
    private short _latestAdcRaw;

    public bool IsOpen => _serialPort?.IsOpen == true;
    public string? CurrentPortName => _serialPort?.PortName;

    public SerialDisplayMode DisplayMode { get; set; } = SerialDisplayMode.ParsedText;

    /// <summary>
    /// 空闲时暂停高频串口解析读取（保持打开并占用串口；测试与正式实验会自动临时激活读取）。
    /// </summary>
    public bool PauseIdleReading
    {
        get => _pauseIdleReading;
        set
        {
            lock (_pauseGateLock)
            {
                if (_pauseIdleReading == value)
                {
                    return;
                }

                _pauseIdleReading = value;
                UpdatePauseGateLocked(requestFlushOnWake: !value);
            }
        }
    }

    /// <summary>
    /// 当前是否正处于实际暂停读取挂起状态。
    /// </summary>
    public bool IsCurrentlyReadPaused
    {
        get
        {
            lock (_pauseGateLock)
            {
                return _pauseIdleReading && _activeSessionCount <= 0;
            }
        }
    }

    private volatile bool _enableFileLogging;
    public bool EnableFileLogging
    {
        get => _enableFileLogging;
        set
        {
            _enableFileLogging = value;
            if (value)
            {
                EnsureFileLoggerRunning();
            }
        }
    }

    public string LogFilePath { get; } =
        Path.Combine(ExperimentCsvWriter.ResolveWorkspaceRoot(), "logs", "mcu_serial_log.txt");

    public long TotalSampleCount => Interlocked.Read(ref _totalSampleCount);
    public short LatestAdcRaw => Volatile.Read(ref _latestAdcRaw);
    public double LatestVoltage => LatestAdcRaw * AdcDecodedFrame.VoltsPerLsb;

    public event Action<string>? ErrorOccurred;

    private static TaskCompletionSource<bool> CreateSignaledGate()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult(true);
        return tcs;
    }

    private static TaskCompletionSource<bool> CreateBlockedGate() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 开启强制活跃读取作用域（供 0x11 指令同步、M 次采样测试、正式实验使用）。
    /// 即使勾选了“暂停读取”，在此作用域内也会全速读取解析，退出作用域后自动恢复空闲暂停设置。
    /// </summary>
    public IDisposable AcquireActiveReadingScope()
    {
        lock (_pauseGateLock)
        {
            bool wasPaused = _pauseIdleReading && _activeSessionCount == 0;
            _activeSessionCount++;
            UpdatePauseGateLocked(requestFlushOnWake: wasPaused);
        }

        return new ActiveReadingScope(this);
    }

    private void ReleaseActiveReadingScope()
    {
        lock (_pauseGateLock)
        {
            if (_activeSessionCount > 0)
            {
                _activeSessionCount--;
            }
            UpdatePauseGateLocked(requestFlushOnWake: false);
        }
    }

    private void UpdatePauseGateLocked(bool requestFlushOnWake)
    {
        bool shouldPause = _pauseIdleReading && _activeSessionCount <= 0;
        if (shouldPause)
        {
            if (_resumeGate.Task.IsCompleted)
            {
                _resumeGate = CreateBlockedGate();
            }
        }
        else
        {
            if (requestFlushOnWake)
            {
                // 在唤醒读取循环前先清理串口驱动积压的陈旧缓冲，保证后续实验/指令读到最新实时帧
                try
                {
                    if (_serialPort?.IsOpen == true)
                    {
                        _serialPort.DiscardInBuffer();
                    }
                }
                catch
                {
                    // 忽略个别驱动不支持 DiscardInBuffer 的情况
                }
                _resetParserAndDiscardRequested = true;
                _hasLastSequence = false;
            }

            _resumeGate.TrySetResult(true);
        }
    }

    private sealed class ActiveReadingScope(SerialPortService owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseActiveReadingScope();
            }
        }
    }

    public static IReadOnlyList<string> GetAvailablePorts()
    {
        var ports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var p in SerialPort.GetPortNames())
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    ports.Add(p);
                }
            }
        }
        catch
        {
            // 忽略平台枚举异常
        }

        if (OperatingSystem.IsLinux() && Directory.Exists("/dev"))
        {
            try
            {
                foreach (var dev in Directory.EnumerateFiles("/dev", "ttyACM*")
                             .Concat(Directory.EnumerateFiles("/dev", "ttyUSB*")))
                {
                    ports.Add(dev);
                }
            }
            catch
            {
                // 忽略权限受限
            }
        }

        return ports.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Open(
        string portName,
        int baudRate = 460800,
        int dataBits = 8,
        StopBits stopBits = StopBits.One,
        Parity parity = Parity.None)
    {
        ClosePortOnly();

        if (string.IsNullOrWhiteSpace(portName))
        {
            throw new ArgumentException("串口名称不能为空。", nameof(portName));
        }

        var port = new SerialPort(portName.Trim(), baudRate, parity, dataBits, stopBits)
        {
            Handshake = Handshake.None,
            DtrEnable = true,
            RtsEnable = false,
            ReadBufferSize = 16384,
            ReadTimeout = 500,
            WriteTimeout = 500
        };

        port.Open();
        _serialPort = port;

        _hasLastSequence = false;
        Interlocked.Exchange(ref _totalSampleCount, 0);
        ClearFrameCapture();

        lock (_pauseGateLock)
        {
            UpdatePauseGateLocked(requestFlushOnWake: false);
        }

        if (_enableFileLogging)
        {
            EnsureFileLoggerRunning();
            EnqueueFileLog($"=== [{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] 串口已打开: {port.PortName} ({baudRate}, {dataBits}, {stopBits}, {parity}) ===");
        }

        _readCts = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadLoopAsync(port, _readCts.Token));
    }

    public void Close()
    {
        ClosePortOnly();
    }

    private void ClosePortOnly()
    {
        var cts = _readCts;
        _readCts = null;
        cts?.Cancel();

        // 确保被暂停门控挂起的读取任务能立即响应取消退出
        lock (_pauseGateLock)
        {
            _resumeGate.TrySetResult(true);
        }

        CancelPendingReply();
        ClearFrameCapture();

        var port = _serialPort;
        _serialPort = null;

        if (port is not null)
        {
            try
            {
                if (port.IsOpen)
                {
                    port.Close();
                }
            }
            catch
            {
                // 忽略底层关闭异常
            }
            finally
            {
                port.Dispose();
            }
        }

        cts?.Dispose();
    }

    /// <summary>
    /// 按 PROTOCOL.md 规范发送 0x11 配置 ADS1115 SPS 档位并等待 0x91 应答（500ms 超时重试，最多 3 次）。
    /// 自动开启活跃读取作用域，不受“空闲暂停读取”勾选影响。
    /// </summary>
    public async Task<SpsConfigResult> ConfigureSpsAsync(
        ushort targetSps,
        int maxRetries = 3,
        CancellationToken cancellationToken = default)
    {
        var port = _serialPort;
        if (port is null || !port.IsOpen)
        {
            return new SpsConfigResult(false, 0, AdcReplyStatus.AdcError, "串口尚未打开，无法配置 MCU 采样档位。");
        }

        if (!AdcProtocolCodec.IsSupportedSps(targetSps))
        {
            return new SpsConfigResult(false, 0, AdcReplyStatus.BadRate, $"不支持的 SPS 档位: {targetSps}（仅支持 128/250/475/860）。");
        }

        using var activeScope = AcquireActiveReadingScope();

        uint requestId = Interlocked.Increment(ref _requestIdCounter);
        byte[] requestFrame = AdcProtocolCodec.EncodeSetRateRequest(requestId, targetSps);

        for (int attempt = 1; attempt <= Math.Max(1, maxRetries); attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var tcs = new TaskCompletionSource<AdcDecodedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_replyLock)
            {
                _pendingRequestId = requestId;
                _pendingTargetSps = targetSps;
                _pendingReplyTcs = tcs;
            }

            try
            {
                await port.BaseStream.WriteAsync(requestFrame, cancellationToken).ConfigureAwait(false);
                await port.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                RecordTxFrame(requestFrame, requestId, targetSps, attempt);
            }
            catch (Exception ex)
            {
                CancelPendingReply();
                return new SpsConfigResult(false, 0, AdcReplyStatus.AdcError, $"发送 0x11 配置帧失败: {ex.Message}");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(500));

            try
            {
                var reply = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (reply.ReplyStatus == AdcReplyStatus.Ok && reply.CurrentSps == targetSps)
                {
                    return new SpsConfigResult(
                        true,
                        reply.CurrentSps,
                        AdcReplyStatus.Ok,
                        $"MCU 采样档位同步成功: {reply.CurrentSps} SPS (请求 #{requestId})");
                }

                string reason = reply.ReplyStatus switch
                {
                    AdcReplyStatus.BadRate => "下位机返回不支持该 SPS 档位 (Status=1)",
                    AdcReplyStatus.AdcError => "下位机 ADS1115 I²C 配置失败，请检查供电与接线 (Status=2)",
                    AdcReplyStatus.BadReserved => "保留字段校验失败 (Status=3)",
                    _ => $"应答档位不匹配 (状态={(uint)reply.ReplyStatus}, 返回 SPS={reply.CurrentSps})"
                };

                return new SpsConfigResult(false, reply.CurrentSps, reply.ReplyStatus, reason);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lock (_replyLock)
                {
                    if (ReferenceEquals(_pendingReplyTcs, tcs))
                    {
                        _pendingReplyTcs = null;
                    }
                }
            }
        }

        return new SpsConfigResult(
            false,
            0,
            AdcReplyStatus.AdcError,
            $"等待 MCU 0x91 应答超时（已连续重试 {maxRetries} 次，请确认下位机固件与串口连接）。");
    }

    private void CancelPendingReply()
    {
        lock (_replyLock)
        {
            _pendingReplyTcs?.TrySetCanceled();
            _pendingReplyTcs = null;
        }
    }

    // =========================================================================
    // 单帧图案采样窗口精确收集 API
    // =========================================================================

    public void BeginFrameSampleCapture(int maxPoints)
    {
        lock (_captureLock)
        {
            _capturedSamples.Clear();
            _captureMaxPoints = Math.Max(1, maxPoints);
            _isCapturingFrame = true;
            _captureFullOrFirstPointTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public int GetCapturedSampleCount()
    {
        lock (_captureLock)
        {
            return _capturedSamples.Count;
        }
    }

    public async Task<bool> WaitForAtLeastOneSampleAsync(TimeSpan graceTimeout, CancellationToken token)
    {
        TaskCompletionSource<bool>? waiter = null;
        lock (_captureLock)
        {
            if (_capturedSamples.Count > 0)
            {
                return true;
            }

            if (!_isCapturingFrame)
            {
                return false;
            }

            _captureFullOrFirstPointTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiter = _captureFullOrFirstPointTcs;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(graceTimeout);
        try
        {
            await waiter.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // 宽限期仍无数据
        }

        return GetCapturedSampleCount() > 0;
    }

    public short[] EndFrameSampleCapture()
    {
        lock (_captureLock)
        {
            _isCapturingFrame = false;
            _captureFullOrFirstPointTcs = null;
            if (_capturedSamples.Count == 0)
            {
                return [];
            }
            var copy = _capturedSamples.ToArray();
            _capturedSamples.Clear();
            return copy;
        }
    }

    public void ClearFrameCapture()
    {
        lock (_captureLock)
        {
            _isCapturingFrame = false;
            _capturedSamples.Clear();
            _captureFullOrFirstPointTcs = null;
        }
    }

    // =========================================================================
    // UI 节流拉取与日志文件管理
    // =========================================================================

    public int DrainDisplayMessages(List<string> destination, int maxItems = 100)
    {
        int count = 0;
        while (_uiMessageQueue.TryDequeue(out var msg))
        {
            destination.Add(msg);
            count++;
        }

        if (destination.Count > maxItems)
        {
            destination.RemoveRange(0, destination.Count - maxItems);
        }

        return count;
    }

    public void ClearPendingDisplayMessages()
    {
        while (_uiMessageQueue.TryDequeue(out _))
        {
        }
    }

    private void EnqueueUiMessage(string formatted)
    {
        _uiMessageQueue.Enqueue(formatted);
        while (_uiMessageQueue.Count > 250 && _uiMessageQueue.TryDequeue(out _))
        {
        }
    }

    public void EnsureLogFileExists()
    {
        var dir = Path.GetDirectoryName(LogFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (!File.Exists(LogFilePath))
        {
            File.WriteAllText(
                LogFilePath,
                $"# SPI 上位机 MCU 串口采集日志 (创建于 {DateTime.Now:yyyy-MM-dd HH:mm:ss}){Environment.NewLine}",
                Encoding.UTF8);
        }
    }

    private void EnsureFileLoggerRunning()
    {
        if (_fileLogChannel is not null && _fileLogTask is { IsCompleted: false })
        {
            return;
        }

        EnsureLogFileExists();
        _fileLogCts?.Cancel();
        _fileLogCts?.Dispose();

        _fileLogChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(8192)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _fileLogCts = new CancellationTokenSource();
        var reader = _fileLogChannel.Reader;
        var token = _fileLogCts.Token;

        _fileLogTask = Task.Run(async () =>
        {
            try
            {
                var stream = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                await using var writer = new StreamWriter(stream, Encoding.UTF8);
                while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var line))
                    {
                        await writer.WriteLineAsync(line).ConfigureAwait(false);
                    }
                    await writer.FlushAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"写入串口 txt 日志出错: {ex.Message}");
            }
        });
    }

    private void EnqueueFileLog(string line)
    {
        _fileLogChannel?.Writer.TryWrite(line);
    }

    public void OpenLogFileInSystemViewer()
    {
        EnsureLogFileExists();
        ExperimentCsvWriter.OpenPathInSystemViewer(LogFilePath);
    }

    // =========================================================================
    // 后台二进制流读取与协议帧分发
    // =========================================================================

    private async Task ReadLoopAsync(SerialPort port, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        var parser = new AdcStreamParser();
        var unalignedBytes = new List<byte>(64);

        try
        {
            var stream = port.BaseStream;
            while (!token.IsCancellationRequested && port.IsOpen)
            {
                // 若开启了“空闲暂停读取”且当前没有测试/正式实验作用域，在此挂起停止高频读取，但保持占用串口
                Task gateTask;
                lock (_pauseGateLock)
                {
                    gateTask = _resumeGate.Task;
                }

                if (!gateTask.IsCompleted)
                {
                    unalignedBytes.Clear();
                    parser.Reset();
                    await gateTask.WaitAsync(token).ConfigureAwait(false);
                    if (token.IsCancellationRequested || !port.IsOpen)
                    {
                        break;
                    }
                }

                if (_resetParserAndDiscardRequested)
                {
                    _resetParserAndDiscardRequested = false;
                    unalignedBytes.Clear();
                    parser.Reset();
                }

                int bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token)
                    .ConfigureAwait(false);

                if (bytesRead <= 0)
                {
                    continue;
                }

                // 若读取返回瞬间用户刚勾上空闲暂停，则直接丢弃本批空闲数据不再执行高频解析
                if (IsCurrentlyReadPaused)
                {
                    unalignedBytes.Clear();
                    parser.Reset();
                    continue;
                }

                var now = DateTime.Now;
                string timeTag = now.ToString("HH:mm:ss.fff");
                string fullTimeTag = now.ToString("yyyy-MM-dd HH:mm:ss.fff");

                for (int i = 0; i < bytesRead; i++)
                {
                    byte b = buffer[i];
                    if (parser.PushByte(b, out var frame, dropped =>
                        {
                            unalignedBytes.Add(dropped);
                            if (dropped == (byte)'\n' || unalignedBytes.Count >= 32)
                            {
                                FlushUnalignedBytes(unalignedBytes, timeTag, fullTimeTag);
                            }
                        }))
                    {
                        if (unalignedBytes.Count > 0)
                        {
                            FlushUnalignedBytes(unalignedBytes, timeTag, fullTimeTag);
                        }

                        HandleDecodedFrame(in frame, timeTag, fullTimeTag);
                    }
                }

                if (unalignedBytes.Count > 0)
                {
                    FlushUnalignedBytes(unalignedBytes, timeTag, fullTimeTag);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            ErrorOccurred?.Invoke($"串口接收异常中断: {ex.Message}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void HandleDecodedFrame(in AdcDecodedFrame frame, string uiTimeTag, string fileTimeTag)
    {
        var mode = DisplayMode;
        string body;

        if (frame.IsRateReply)
        {
            TaskCompletionSource<AdcDecodedFrame>? matchedTcs = null;
            lock (_replyLock)
            {
                if (_pendingReplyTcs is not null && frame.RequestId == _pendingRequestId)
                {
                    if (frame.ReplyStatus == AdcReplyStatus.Ok && frame.CurrentSps == _pendingTargetSps)
                    {
                        lock (_captureLock)
                        {
                            _capturedSamples.Clear();
                        }
                        _hasLastSequence = false;
                    }

                    matchedTcs = _pendingReplyTcs;
                    _pendingReplyTcs = null;
                }
            }
            matchedTcs?.TrySetResult(frame);

            body = mode == SerialDisplayMode.Hex
                ? $"RX: {frame.ToHexString()}"
                : $"RX ACK #{frame.RequestId} | Status={frame.ReplyStatus}({(uint)frame.ReplyStatus}) | SPS={frame.CurrentSps}";
        }
        else if (frame.IsSample)
        {
            short raw = frame.AdcRawInt16;
            Volatile.Write(ref _latestAdcRaw, raw);
            Interlocked.Increment(ref _totalSampleCount);

            string gapHint = string.Empty;
            if (_hasLastSequence)
            {
                uint delta = unchecked(frame.Sequence - _lastSequence);
                if (delta == 0 || delta > 1_000_000)
                {
                    gapHint = " [序号重置]";
                }
                else if (delta > 1)
                {
                    gapHint = $" [跳+{delta - 1}]";
                }
            }
            _lastSequence = frame.Sequence;
            _hasLastSequence = true;

            TaskCompletionSource<bool>? signalTcs = null;
            lock (_captureLock)
            {
                if (_isCapturingFrame && _capturedSamples.Count < _captureMaxPoints)
                {
                    _capturedSamples.Add(raw);
                    if (_captureFullOrFirstPointTcs is not null)
                    {
                        signalTcs = _captureFullOrFirstPointTcs;
                        _captureFullOrFirstPointTcs = null;
                    }
                }
            }
            signalTcs?.TrySetResult(true);

            body = mode == SerialDisplayMode.Hex
                ? $"RX: {frame.ToHexString()}"
                : $"#{frame.Sequence} | {frame.TimestampUs} us | ADC={raw} ({frame.Voltage:+0.0000;-0.0000;0.0000} V){gapHint}";
        }
        else
        {
            body = mode == SerialDisplayMode.Hex
                ? $"RX: {frame.ToHexString()}"
                : $"RX 未知类型 0x{frame.RawType:X2} | {frame.ToHexString()}";
        }

        EnqueueUiMessage($"[{uiTimeTag}] {body}");
        if (_enableFileLogging)
        {
            EnqueueFileLog($"[{fileTimeTag}] {body}");
        }
    }

    private void RecordTxFrame(byte[] frame, uint requestId, ushort targetSps, int attempt)
    {
        var now = DateTime.Now;
        string body = DisplayMode == SerialDisplayMode.Hex
            ? $"TX: {AdcProtocolCodec.FormatHex(frame)}"
            : $"TX CMD #{requestId} -> 设置 {targetSps} SPS (第{attempt}次)";

        EnqueueUiMessage($"[{now:HH:mm:ss.fff}] {body}");
        if (_enableFileLogging)
        {
            EnqueueFileLog($"[{now:yyyy-MM-dd HH:mm:ss.fff}] {body}");
        }
    }

    private void FlushUnalignedBytes(List<byte> bytes, string uiTimeTag, string fileTimeTag)
    {
        if (bytes.Count == 0)
        {
            return;
        }

        var raw = bytes.ToArray();
        bytes.Clear();

        string body;
        if (DisplayMode == SerialDisplayMode.Hex)
        {
            body = $"RX(RAW): {AdcProtocolCodec.FormatHex(raw)}";
        }
        else
        {
            var text = Encoding.UTF8.GetString(raw).Trim('\r', '\n');
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }
            body = $"RAW: {text}";
        }

        EnqueueUiMessage($"[{uiTimeTag}] {body}");
        if (_enableFileLogging)
        {
            EnqueueFileLog($"[{fileTimeTag}] {body}");
        }
    }

    public void Dispose()
    {
        ClosePortOnly();

        _fileLogChannel?.Writer.TryComplete();
        _fileLogCts?.Cancel();
        _fileLogCts?.Dispose();
    }
}
