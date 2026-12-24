using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NModbus;
using NModbus.IO;
using NModbus.Serial;

namespace AvaloniaSpi.Services;

public enum SerialDisplayMode
{
    ParsedText,
    Hex
}

public enum ModbusErrorKind
{
    None,
    PortClosed,
    InvalidArgument,
    Timeout,
    CrcOrFramingError,
    SlaveBusy,
    SlaveException,
    IoError,
    Cancelled
}

public readonly record struct ModbusSpsWriteResult(
    bool Success,
    ushort ActiveSps,
    ushort RateCode,
    double ElapsedMs,
    int Attempts,
    ModbusErrorKind ErrorKind,
    string Message);

public readonly record struct ModbusSampleMeanResult(
    bool Success,
    ushort SampleCount,
    float MeanAdcRaw,
    double Voltage,
    double ElapsedMs,
    int Attempts,
    ModbusErrorKind ErrorKind,
    string Message);

/// <summary>
/// 基于 NModbus / NModbus.Serial 的 Modbus RTU 主站串口服务（One-Shot 纯主从模式）：
/// 1. 标准功能码 0x06：写保持寄存器 0x0000 配置 ADS1115 速率代码 (0..7)；
/// 2. 自定义功能码 0x41：单次触发采 N 次并返回 32-bit float32 大端序均值；
/// 3. 所有串口事务通过 SemaphoreSlim 半双工串行化并在后台线程执行，零阻塞 UI；
/// 4. 内建动态超时、清缓冲、CRC/超时/从站忙 (0x06) 幂等重发，以及 100 槽结构体环形日志缓冲。
/// </summary>
public sealed class ModbusSerialService : IDisposable
{
    public const int DefaultMonitorCapacity = 100;

    private enum MonitorEntryKind : byte
    {
        TxWriteRate,
        RxWriteRateOk,
        TxSampleMean,
        RxSampleMeanOk,
        AttemptError
    }

    private readonly record struct MonitorEntry(
        DateTime Timestamp,
        MonitorEntryKind Kind,
        byte SlaveId,
        ushort SampleCountOrSps,
        ushort RateCode,
        float MeanAdcRaw,
        double ElapsedMs,
        int Attempt,
        int MaxAttempts,
        ModbusErrorKind ErrorKind,
        string? ErrorDetail,
        byte[]? WireBytes);

    /// <summary>
    /// 旁路记录 NModbus RTU 原始 TX/RX 字节流，用于第 3 页 HEX 帧诊断。
    /// </summary>
    private sealed class MonitoringStreamResource(IStreamResource inner) : IStreamResource
    {
        private readonly object _bufLock = new();
        private readonly List<byte> _txBuf = new(16);
        private readonly List<byte> _rxBuf = new(16);

        public int InfiniteTimeout => inner.InfiniteTimeout;

        public int ReadTimeout
        {
            get => inner.ReadTimeout;
            set => inner.ReadTimeout = value;
        }

        public int WriteTimeout
        {
            get => inner.WriteTimeout;
            set => inner.WriteTimeout = value;
        }

        public void BeginTransaction()
        {
            lock (_bufLock)
            {
                _txBuf.Clear();
                _rxBuf.Clear();
            }
        }

        public byte[] TakeTxBytes()
        {
            lock (_bufLock)
            {
                var copy = _txBuf.ToArray();
                _txBuf.Clear();
                return copy;
            }
        }

        public byte[] TakeRxBytes()
        {
            lock (_bufLock)
            {
                var copy = _rxBuf.ToArray();
                _rxBuf.Clear();
                return copy;
            }
        }

        public void DiscardInBuffer() => inner.DiscardInBuffer();

        public int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            if (read > 0)
            {
                lock (_bufLock)
                {
                    for (int i = 0; i < read; i++)
                    {
                        _rxBuf.Add(buffer[offset + i]);
                    }
                }
            }
            return read;
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            if (count > 0)
            {
                lock (_bufLock)
                {
                    for (int i = 0; i < count; i++)
                    {
                        _txBuf.Add(buffer[offset + i]);
                    }
                }
            }
            inner.Write(buffer, offset, count);
        }

        public void Dispose() => inner.Dispose();
    }

    private readonly SemaphoreSlim _busLock = new(1, 1);
    private readonly object _monitorLock = new();
    private readonly MonitorEntry[] _monitorRing = new MonitorEntry[DefaultMonitorCapacity];
    private readonly IModbusFactory _factory;

    private int _monitorHead;
    private int _monitorCount;
    private long _monitorVersion;

    private SerialPort? _serialPort;
    private MonitoringStreamResource? _monitoringStream;
    private IModbusSerialMaster? _master;
    private bool _usingCustomTestStream;
    private string? _customPortLabel;

    private long _totalTransactions;
    private long _successTransactions;
    private long _totalRetries;
    private int _hasLatestMean;
    private float _latestMeanAdcRaw;

    public bool IsOpen => _usingCustomTestStream
        ? _master is not null
        : _serialPort?.IsOpen == true && _master is not null;

    public string? CurrentPortName => _usingCustomTestStream
        ? _customPortLabel
        : _serialPort?.PortName;

    public long TotalTransactionCount => Interlocked.Read(ref _totalTransactions);
    public long SuccessTransactionCount => Interlocked.Read(ref _successTransactions);
    public long TotalRetryCount => Interlocked.Read(ref _totalRetries);
    public bool HasLatestMean => Volatile.Read(ref _hasLatestMean) != 0;
    public float LatestMeanAdcRaw => Volatile.Read(ref _latestMeanAdcRaw);
    public double LatestVoltage => LatestMeanAdcRaw * ModbusAdcProtocol.VoltsPerLsb;

    public event Action<string>? ErrorOccurred;

    public ModbusSerialService()
    {
        _factory = new ModbusFactory(
            [new SampleMeanFunctionService()],
            includeBuiltIn: true);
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
        int baudRate = 115200,
        int dataBits = 8,
        StopBits stopBits = StopBits.One,
        Parity parity = Parity.None)
    {
        Close();

        if (string.IsNullOrWhiteSpace(portName))
        {
            throw new ArgumentException("串口名称不能为空。", nameof(portName));
        }

        var port = new SerialPort(portName.Trim(), baudRate, parity, dataBits, stopBits)
        {
            Handshake = Handshake.None,
            DtrEnable = true,
            RtsEnable = false,
            ReadBufferSize = 4096,
            ReadTimeout = 1000,
            WriteTimeout = 500
        };

        port.Open();
        port.DiscardInBuffer();
        port.DiscardOutBuffer();

        var adapter = new SerialPortAdapter(port);
        var monitor = new MonitoringStreamResource(adapter);
        var master = _factory.CreateRtuMaster(monitor);
        ConfigureMasterTransport(master, 1000);

        _serialPort = port;
        _monitoringStream = monitor;
        _master = master;
        _usingCustomTestStream = false;
        _customPortLabel = null;
        ResetStats();
    }

    /// <summary>
    /// 供自动化自检 (--self-test) 注入内存 Mock IStreamResource，端到端走真实 NModbus RTU 编解码与 CRC。
    /// </summary>
    internal void OpenWithCustomResourceForTest(IStreamResource resource, string label = "MOCK-RTU")
    {
        Close();

        var monitor = new MonitoringStreamResource(resource);
        var master = _factory.CreateRtuMaster(monitor);
        ConfigureMasterTransport(master, 500);

        _serialPort = null;
        _monitoringStream = monitor;
        _master = master;
        _usingCustomTestStream = true;
        _customPortLabel = label;
        ResetStats();
    }

    public void Close()
    {
        var master = _master;
        var monitor = _monitoringStream;
        var port = _serialPort;

        _master = null;
        _monitoringStream = null;
        _serialPort = null;
        _usingCustomTestStream = false;
        _customPortLabel = null;

        try { master?.Dispose(); } catch { }
        try { monitor?.Dispose(); } catch { }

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
    }

    public void ResetStats()
    {
        Interlocked.Exchange(ref _totalTransactions, 0);
        Interlocked.Exchange(ref _successTransactions, 0);
        Interlocked.Exchange(ref _totalRetries, 0);
        Volatile.Write(ref _hasLatestMean, 0);
        Volatile.Write(ref _latestMeanAdcRaw, 0f);
    }

    /// <summary>
    /// 指令① (0x06)：写保持寄存器 0x0000 配置 ADS1115 数据速率代码 (0..7)。
    /// 全程在独立后台线程通过 SemaphoreSlim 串行化执行。
    /// </summary>
    public Task<ModbusSpsWriteResult> WriteSpsRateAsync(
        byte slaveId,
        ushort targetSps,
        int timeoutMs = 800,
        int maxRetries = 3,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            if (slaveId < ModbusAdcProtocol.MinSlaveId || slaveId > ModbusAdcProtocol.MaxSlaveId)
            {
                return new ModbusSpsWriteResult(
                    false, 0, 0, 0, 0, ModbusErrorKind.InvalidArgument,
                    $"Modbus 从站地址无效: {slaveId}（允许范围 1~247）。");
            }

            if (!Ads1115SpsCatalog.TryGetCode(targetSps, out ushort rateCode))
            {
                return new ModbusSpsWriteResult(
                    false, 0, 0, 0, 0, ModbusErrorKind.InvalidArgument,
                    $"不支持的 ADS1115 速率: {targetSps} SPS。");
            }

            int effectiveTimeout = Math.Clamp(timeoutMs, 200, 10_000);
            int maxAttempts = Math.Max(1, Math.Max(0, maxRetries) + 1);
            var totalSw = Stopwatch.StartNew();

            await _busLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref _totalTransactions);
                ModbusErrorKind lastErrorKind = ModbusErrorKind.PortClosed;
                string lastErrorMsg = "串口尚未打开，无法下发 0x06 速率指令。";

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var master = _master;
                    var monitor = _monitoringStream;
                    if (!IsOpen || master is null || monitor is null)
                    {
                        return new ModbusSpsWriteResult(
                            false, 0, rateCode, totalSw.Elapsed.TotalMilliseconds, attempt - 1,
                            ModbusErrorKind.PortClosed, "串口尚未打开，无法下发 0x06 速率指令。");
                    }

                    var attemptSw = Stopwatch.StartNew();
                    try
                    {
                        PrepareAttempt(master, monitor, effectiveTimeout);
                        master.WriteSingleRegister(slaveId, ModbusAdcProtocol.SpsHoldingRegisterAddress, rateCode);
                        attemptSw.Stop();

                        byte[] txBytes = monitor.TakeTxBytes();
                        byte[] rxBytes = monitor.TakeRxBytes();
                        AppendMonitorEntry(new MonitorEntry(
                            DateTime.Now, MonitorEntryKind.TxWriteRate, slaveId, targetSps, rateCode, 0f,
                            attemptSw.Elapsed.TotalMilliseconds, attempt, maxAttempts, ModbusErrorKind.None, null, txBytes));
                        AppendMonitorEntry(new MonitorEntry(
                            DateTime.Now, MonitorEntryKind.RxWriteRateOk, slaveId, targetSps, rateCode, 0f,
                            attemptSw.Elapsed.TotalMilliseconds, attempt, maxAttempts, ModbusErrorKind.None, null, rxBytes));

                        Interlocked.Increment(ref _successTransactions);
                        return new ModbusSpsWriteResult(
                            true, targetSps, rateCode, totalSw.Elapsed.TotalMilliseconds, attempt, ModbusErrorKind.None,
                            $"0x06 速率配置成功: {targetSps} SPS (代码 {rateCode}, 从站 #{slaveId}, {attemptSw.Elapsed.TotalMilliseconds:F1} ms, 尝试 {attempt}/{maxAttempts})");
                    }
                    catch (Exception ex)
                    {
                        attemptSw.Stop();
                        var (kind, retryable, detail, fatalDisconnect) = ClassifyException(ex, cancellationToken);
                        lastErrorKind = kind;
                        lastErrorMsg = detail;

                        byte[] txBytes = monitor.TakeTxBytes();
                        byte[] rxBytes = monitor.TakeRxBytes();
                        AppendMonitorEntry(new MonitorEntry(
                            DateTime.Now, MonitorEntryKind.TxWriteRate, slaveId, targetSps, rateCode, 0f,
                            attemptSw.Elapsed.TotalMilliseconds, attempt, maxAttempts, ModbusErrorKind.None, null, txBytes));
                        AppendMonitorEntry(new MonitorEntry(
                            DateTime.Now, MonitorEntryKind.AttemptError, slaveId, targetSps, rateCode, 0f,
                            attemptSw.Elapsed.TotalMilliseconds, attempt, maxAttempts, kind, detail, rxBytes));

                        if (fatalDisconnect)
                        {
                            ErrorOccurred?.Invoke($"串口连接异常中断: {ex.Message}");
                            break;
                        }

                        if (!retryable || attempt >= maxAttempts)
                        {
                            break;
                        }

                        Interlocked.Increment(ref _totalRetries);
                        SafeDiscardInBuffer(monitor);
                        int backoffMs = kind == ModbusErrorKind.SlaveBusy ? 50 : 20;
                        await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
                    }
                }

                return new ModbusSpsWriteResult(
                    false, 0, rateCode, totalSw.Elapsed.TotalMilliseconds, maxAttempts, lastErrorKind,
                    $"0x06 速率配置失败 ({targetSps} SPS): {lastErrorMsg}");
            }
            catch (OperationCanceledException)
            {
                return new ModbusSpsWriteResult(
                    false, 0, rateCode, totalSw.Elapsed.TotalMilliseconds, 0, ModbusErrorKind.Cancelled,
                    "0x06 速率配置已取消。");
            }
            finally
            {
                _busLock.Release();
            }
        }, cancellationToken);
    }

    /// <summary>
    /// 指令② (0x41)：单次触发下位机现场采集 N 次并返回 32-bit IEEE-754 float 均值。
    /// 全程在独立后台线程执行，遇 CRC 错误/超时/从站忙 (0x06) 自动清缓冲幂等重发。
    /// </summary>
    public Task<ModbusSampleMeanResult> SampleMeanAsync(
        byte slaveId,
        ushort sampleCount,
        int timeoutMs,
        int maxRetries = 3,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            if (slaveId < ModbusAdcProtocol.MinSlaveId || slaveId > ModbusAdcProtocol.MaxSlaveId)
            {
                return new ModbusSampleMeanResult(
                    false, sampleCount, 0f, 0.0, 0, 0, ModbusErrorKind.InvalidArgument,
                    $"Modbus 从站地址无效: {slaveId}（允许范围 1~247）。");
            }

            if (sampleCount < 1)
            {
                return new ModbusSampleMeanResult(
                    false, sampleCount, 0f, 0.0, 0, 0, ModbusErrorKind.InvalidArgument,
                    "单次采集次数 N 必须 >= 1。");
            }

            int effectiveTimeout = Math.Clamp(timeoutMs, 500, 600_000);
            int maxAttempts = Math.Max(1, Math.Max(0, maxRetries) + 1);
            var totalSw = Stopwatch.StartNew();

            await _busLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref _totalTransactions);
                ModbusErrorKind lastErrorKind = ModbusErrorKind.PortClosed;
                string lastErrorMsg = "串口尚未打开，无法下发 0x41 采样指令。";
                int attemptsExecuted = 0;

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    attemptsExecuted = attempt;

                    var master = _master;
                    var monitor = _monitoringStream;
                    if (!IsOpen || master is null || monitor is null)
                    {
                        return new ModbusSampleMeanResult(
                            false, sampleCount, 0f, 0.0, totalSw.Elapsed.TotalMilliseconds, attempt - 1,
                            ModbusErrorKind.PortClosed, "串口尚未打开，无法下发 0x41 采样指令。");
                    }

                    var attemptSw = Stopwatch.StartNew();
                    try
                    {
                        PrepareAttempt(master, monitor, effectiveTimeout);
                        var request = new SampleMeanRequestMessage(slaveId, sampleCount);
                        var response = master.ExecuteCustomMessage<SampleMeanResponseMessage>(request);
                        attemptSw.Stop();

                        if (response.SlaveAddress != slaveId)
                        {
                            throw new IOException($"响应从站地址不匹配：期望 {slaveId}，实际 {response.SlaveAddress}。");
                        }

                        byte[] txBytes = monitor.TakeTxBytes();
                        byte[] rxBytes = monitor.TakeRxBytes();
                        float mean = response.MeanAdcRaw;
                        double voltage = mean * ModbusAdcProtocol.VoltsPerLsb;

                        Volatile.Write(ref _latestMeanAdcRaw, mean);
                        Volatile.Write(ref _hasLatestMean, 1);
                        Interlocked.Increment(ref _successTransactions);

                        AppendMonitorEntry(new MonitorEntry(
                            DateTime.Now, MonitorEntryKind.TxSampleMean, slaveId, sampleCount, 0, 0f,
                            attemptSw.Elapsed.TotalMilliseconds, attempt, maxAttempts, ModbusErrorKind.None, null, txBytes));
                        AppendMonitorEntry(new MonitorEntry(
                            DateTime.Now, MonitorEntryKind.RxSampleMeanOk, slaveId, sampleCount, 0, mean,
                            attemptSw.Elapsed.TotalMilliseconds, attempt, maxAttempts, ModbusErrorKind.None, null, rxBytes));

                        return new ModbusSampleMeanResult(
                            true, sampleCount, mean, voltage, totalSw.Elapsed.TotalMilliseconds, attempt, ModbusErrorKind.None,
                            $"均值 {mean:F3} ({voltage:+0.0000;-0.0000;0.0000} V) | N={sampleCount} | 耗时 {totalSw.Elapsed.TotalMilliseconds:F1} ms | 尝试 {attempt}/{maxAttempts}");
                    }
                    catch (Exception ex)
                    {
                        attemptSw.Stop();
                        var (kind, retryable, detail, fatalDisconnect) = ClassifyException(ex, cancellationToken);
                        lastErrorKind = kind;
                        lastErrorMsg = detail;

                        byte[] txBytes = monitor.TakeTxBytes();
                        byte[] rxBytes = monitor.TakeRxBytes();
                        AppendMonitorEntry(new MonitorEntry(
                            DateTime.Now, MonitorEntryKind.TxSampleMean, slaveId, sampleCount, 0, 0f,
                            attemptSw.Elapsed.TotalMilliseconds, attempt, maxAttempts, ModbusErrorKind.None, null, txBytes));
                        AppendMonitorEntry(new MonitorEntry(
                            DateTime.Now, MonitorEntryKind.AttemptError, slaveId, sampleCount, 0, 0f,
                            attemptSw.Elapsed.TotalMilliseconds, attempt, maxAttempts, kind, detail, rxBytes));

                        if (fatalDisconnect)
                        {
                            ErrorOccurred?.Invoke($"串口连接异常中断: {ex.Message}");
                            break;
                        }

                        if (!retryable || attempt >= maxAttempts)
                        {
                            break;
                        }

                        Interlocked.Increment(ref _totalRetries);
                        SafeDiscardInBuffer(monitor);
                        int backoffMs = kind == ModbusErrorKind.SlaveBusy ? 50 : 20;
                        await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
                    }
                }

                return new ModbusSampleMeanResult(
                    false, sampleCount, 0f, 0.0, totalSw.Elapsed.TotalMilliseconds, attemptsExecuted, lastErrorKind,
                    $"0x41 采样失败 (N={sampleCount}, 尝试 {attemptsExecuted}/{maxAttempts}): {lastErrorMsg}");
            }
            catch (OperationCanceledException)
            {
                return new ModbusSampleMeanResult(
                    false, sampleCount, 0f, 0.0, totalSw.Elapsed.TotalMilliseconds, 0, ModbusErrorKind.Cancelled,
                    "0x41 采样已取消。");
            }
            finally
            {
                _busLock.Release();
            }
        }, cancellationToken);
    }

    private static void ConfigureMasterTransport(IModbusSerialMaster master, int readTimeoutMs)
    {
        master.Transport.Retries = 0; // 由本服务统一控制重试、清缓冲、取消响应与日志记录
        master.Transport.SlaveBusyUsesRetryCount = true; // 防止从站持续返回 0x06 忙时在 NModbus 内部无限死循环重试
        master.Transport.WaitToRetryMilliseconds = 50;
        master.Transport.ReadTimeout = readTimeoutMs;
        master.Transport.WriteTimeout = 500;
    }

    private static void PrepareAttempt(IModbusSerialMaster master, MonitoringStreamResource monitor, int timeoutMs)
    {
        SafeDiscardInBuffer(monitor);
        monitor.BeginTransaction();
        monitor.ReadTimeout = timeoutMs;
        monitor.WriteTimeout = 500;
        master.Transport.ReadTimeout = timeoutMs;
        master.Transport.WriteTimeout = 500;
    }

    private static void SafeDiscardInBuffer(MonitoringStreamResource monitor)
    {
        try
        {
            monitor.DiscardInBuffer();
        }
        catch
        {
            // 忽略个别驱动不支持 DiscardInBuffer 的情况
        }
    }

    private (ModbusErrorKind Kind, bool Retryable, string Detail, bool FatalDisconnect) ClassifyException(
        Exception ex,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || ex is OperationCanceledException)
        {
            return (ModbusErrorKind.Cancelled, false, "操作已取消", false);
        }

        if (ex is SlaveException slaveEx)
        {
            if (slaveEx.SlaveExceptionCode == ModbusAdcProtocol.SlaveBusyExceptionCode)
            {
                return (ModbusErrorKind.SlaveBusy, true, "从站忙 (异常码 0x06)，退避重发", false);
            }
            return (ModbusErrorKind.SlaveException, false, $"从站返回 Modbus 异常码 0x{slaveEx.SlaveExceptionCode:X2}: {slaveEx.Message}", false);
        }

        if (ex is TimeoutException)
        {
            return (ModbusErrorKind.Timeout, true, "等待从站应答超时", false);
        }

        if (ex is FormatException)
        {
            return (ModbusErrorKind.CrcOrFramingError, true, $"帧格式校验失败: {ex.Message}", false);
        }

        if (ex is IOException ioEx)
        {
            // NModbus 在 CRC 不匹配、短读、从站无有效帧头时抛出 IOException
            bool isChecksumOrFrame =
                ioEx.Message.Contains("checksum", StringComparison.OrdinalIgnoreCase) ||
                ioEx.Message.Contains("match", StringComparison.OrdinalIgnoreCase) ||
                ioEx.Message.Contains("frame", StringComparison.OrdinalIgnoreCase) ||
                ioEx.Message.Contains("byte", StringComparison.OrdinalIgnoreCase);

            if (isChecksumOrFrame)
            {
                return (ModbusErrorKind.CrcOrFramingError, true, $"CRC/帧校验失败: {ioEx.Message}", false);
            }

            if (!_usingCustomTestStream && _serialPort?.IsOpen != true)
            {
                return (ModbusErrorKind.PortClosed, false, $"串口已断开: {ioEx.Message}", true);
            }

            return (ModbusErrorKind.IoError, true, $"串口 I/O 异常: {ioEx.Message}", false);
        }

        if (ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is ObjectDisposedException)
        {
            return (ModbusErrorKind.PortClosed, false, $"串口连接中断: {ex.Message}", true);
        }

        return (ModbusErrorKind.IoError, true, ex.Message, false);
    }

    // =========================================================================
    // 固定容量结构体环形缓冲（定时快照按需格式化）
    // =========================================================================

    private void AppendMonitorEntry(in MonitorEntry entry)
    {
        lock (_monitorLock)
        {
            _monitorRing[_monitorHead] = entry;
            _monitorHead = (_monitorHead + 1) % _monitorRing.Length;
            if (_monitorCount < _monitorRing.Length)
            {
                _monitorCount++;
            }
            _monitorVersion++;
        }
    }

    public bool TryGetMonitorSnapshot(
        ref long lastVersion,
        ref SerialDisplayMode lastMode,
        SerialDisplayMode requestedMode,
        int maxLines,
        out IReadOnlyList<string> lines)
    {
        MonitorEntry[] copied;
        long currentVersion;

        lock (_monitorLock)
        {
            if (_monitorVersion == lastVersion && lastMode == requestedMode)
            {
                lines = [];
                return false;
            }

            currentVersion = _monitorVersion;
            int take = Math.Min(Math.Max(1, maxLines), _monitorCount);
            if (take == 0)
            {
                lastVersion = currentVersion;
                lastMode = requestedMode;
                lines = [];
                return true;
            }

            copied = new MonitorEntry[take];
            int capacity = _monitorRing.Length;
            for (int i = 0; i < take; i++)
            {
                int idx = (_monitorHead - 1 - i + capacity) % capacity;
                copied[i] = _monitorRing[idx];
            }
        }

        var formatted = new string[copied.Length];
        for (int i = 0; i < copied.Length; i++)
        {
            formatted[i] = FormatMonitorEntry(in copied[i], requestedMode);
        }

        lastVersion = currentVersion;
        lastMode = requestedMode;
        lines = formatted;
        return true;
    }

    public void ClearPendingDisplayMessages()
    {
        lock (_monitorLock)
        {
            Array.Clear(_monitorRing, 0, _monitorRing.Length);
            _monitorHead = 0;
            _monitorCount = 0;
            _monitorVersion++;
        }
    }

    private static string FormatMonitorEntry(in MonitorEntry entry, SerialDisplayMode mode)
    {
        string timeTag = entry.Timestamp.ToString("HH:mm:ss.fff");
        string hex = entry.WireBytes is { Length: > 0 }
            ? ModbusAdcProtocol.FormatHex(entry.WireBytes)
            : "(空)";

        string body = entry.Kind switch
        {
            MonitorEntryKind.TxWriteRate => mode == SerialDisplayMode.Hex
                ? $"TX [0x06 #{entry.Attempt}/{entry.MaxAttempts}]: {hex}"
                : $"TX 0x06 从站#{entry.SlaveId} -> 设速率 {entry.SampleCountOrSps} SPS (代码 {entry.RateCode}, 尝试 {entry.Attempt}/{entry.MaxAttempts})",

            MonitorEntryKind.RxWriteRateOk => mode == SerialDisplayMode.Hex
                ? $"RX [0x06 OK {entry.ElapsedMs:F1}ms]: {hex}"
                : $"RX 0x06 OK 回显确认 | {entry.SampleCountOrSps} SPS | {entry.ElapsedMs:F1} ms",

            MonitorEntryKind.TxSampleMean => mode == SerialDisplayMode.Hex
                ? $"TX [0x41 #{entry.Attempt}/{entry.MaxAttempts}]: {hex}"
                : $"TX 0x41 从站#{entry.SlaveId} -> 采集 N={entry.SampleCountOrSps} (尝试 {entry.Attempt}/{entry.MaxAttempts})",

            MonitorEntryKind.RxSampleMeanOk => mode == SerialDisplayMode.Hex
                ? $"RX [0x41 OK {entry.ElapsedMs:F1}ms]: {hex}"
                : $"RX 0x41 OK | 均值={entry.MeanAdcRaw:F3} ({entry.MeanAdcRaw * ModbusAdcProtocol.VoltsPerLsb:+0.0000;-0.0000;0.0000} V) | {entry.ElapsedMs:F1} ms",

            MonitorEntryKind.AttemptError => mode == SerialDisplayMode.Hex
                ? $"RX [ERR {entry.ErrorKind} {entry.ElapsedMs:F1}ms]: {hex}"
                : $"ERR [{entry.ErrorKind}] ({entry.Attempt}/{entry.MaxAttempts}, {entry.ElapsedMs:F1} ms) {entry.ErrorDetail}",

            _ => hex
        };

        return $"[{timeTag}] {body}";
    }

    public void Dispose()
    {
        Close();
        _busLock.Dispose();
    }
}
