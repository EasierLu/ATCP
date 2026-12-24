/*
 * InMemoryAudioTransport.cs - 进程内内存音频传输（替代 TcpAudioTransport）
 *
 * 将 ATCP 的 audio_write / audio_read / get_time_ms 平台回调绑定到共享的 InMemoryChannel，
 * 按角色路由，不使用任何 socket：
 *   上位机(U): audio_write → 下行；audio_read → 上行
 *   下位机(L): audio_write → 上行；audio_read → 下行
 *
 * ATCP 库以 nChannels=1 或 2 调用 audio_write（单声道或差分交错），以 nChannels=1 调用 audio_read（单声道），
 * 故按角色而非声道数路由（与既有约定一致）。本对象生命周期须覆盖 ATCP 实例整个生命周期
 * （委托实例需保持引用以防 GC 回收函数指针）。
 */

using System;
using System.Runtime.InteropServices;

namespace SimCommon;

/// <summary>进程内内存音频传输层：把平台回调接到共享 InMemoryChannel，替代真实声卡/网络 I/O。</summary>
public sealed class InMemoryAudioTransport : IDisposable
{
    private readonly InMemoryChannel _channel;
    private readonly char _role;  // 'U' = 上位机, 'L' = 下位机

    // 托管委托实例 —— 必须保持引用以防 GC 回收
    private readonly AudioWriteFunc _writeDelegate;
    private readonly AudioReadFunc _readDelegate;
    private readonly GetTimeMsFunc _timeDelegate;
    private readonly AtcpLogFunc _logDelegate;
    private static readonly AtcpAllocateFunc AllocateDelegate = Allocate;
    private static readonly AtcpDeallocateFunc DeallocateDelegate = (ptr, _) => Marshal.FreeHGlobal(ptr);
    private readonly long _startTicks;

    private double _txRms, _rxRms;
    private float[] _buffer = [];
    private long _writes, _reads, _txSamples, _rxSamples, _withData;
    private readonly object _statsLock = new();

    public Action<string>? Logger { get; set; }

    public InMemoryAudioTransport(InMemoryChannel channel, char role)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _role = role;
        _writeDelegate = OnAudioWrite;
        _readDelegate = OnAudioRead;
        _timeDelegate = OnGetTimeMs;
        _logDelegate = OnNativeLog;
        _startTicks = Environment.TickCount64;
    }

    /// <summary>创建 AtcpPlatform，将函数指针指向本对象回调。</summary>
    public AtcpPlatform CreatePlatform() => new()
    {
        audio_write = Marshal.GetFunctionPointerForDelegate(_writeDelegate),
        audio_read = Marshal.GetFunctionPointerForDelegate(_readDelegate),
        get_time_ms = Marshal.GetFunctionPointerForDelegate(_timeDelegate),
        user_data = IntPtr.Zero,
        allocate = Marshal.GetFunctionPointerForDelegate(AllocateDelegate),
        deallocate = Marshal.GetFunctionPointerForDelegate(DeallocateDelegate),
        log = Marshal.GetFunctionPointerForDelegate(_logDelegate),
    };

    // 由平台统一管理一次实例分配，同样支持移除了系统堆调用的原生库。
    private static IntPtr Allocate(nuint bytes, IntPtr userData)
    {
        try { return Marshal.AllocHGlobal(checked((nint)bytes)); }
        catch (Exception ex) when (ex is OutOfMemoryException or OverflowException) { return IntPtr.Zero; }
    }

    private void OnNativeLog(AtcpStatus status, IntPtr message, IntPtr userData)
    {
        // 状态切换由 RoleEngine 统一记录会话号。托管异常不能穿过 C 回调边界。
        if (status == AtcpStatus.Ok) return;
        try { Logger?.Invoke($"[ATCP-{_role}] {status} {Marshal.PtrToStringUTF8(message)}"); }
        catch (Exception) { /* 日志接收端出错时仍允许原生库处理重连。 */ }
    }

    private void ReportIoFailure(string operation, Exception error)
    {
        try { Logger?.Invoke($"[Transport-{_role}] {operation} 错误 {error}"); }
        catch (Exception) { /* 保持音频回调的错误返回值。 */ }
    }

    public void SetAudioBufSize(int size)
    {
        if (_buffer.Length < size) _buffer = new float[size];
    }

    private int OnAudioWrite(IntPtr samples, int nSamples, int nChannels, IntPtr userData)
    {
        try
        {
            if (nSamples <= 0) return 0;
            if (nChannels is < 1 or > 2) return -1;
            int totalFloats = checked(nSamples * nChannels);
            SetAudioBufSize(totalFloats);
            Marshal.Copy(samples, _buffer, 0, totalFloats);
            int sent = _channel.WriteAvailable(_role, _buffer, nSamples, nChannels);
            Interlocked.Increment(ref _writes);
            Interlocked.Add(ref _txSamples, sent);
            UpdateRms(ref _txRms, _buffer, sent * nChannels);
            return sent;
        }
        catch (Exception ex)
        {
            ReportIoFailure("audio_write", ex);
            return -1;
        }
    }

    private int OnAudioRead(IntPtr samples, int nSamples, int nChannels, IntPtr userData)
    {
        try
        {
            if (nSamples <= 0) return 0;
            if (nChannels != 1) return -1;
            SetAudioBufSize(nSamples);
            var buf = _buffer;
            Interlocked.Increment(ref _reads);
            int got = _role == 'U' ? _channel.ReadToUpper(buf, nSamples)
                                   : _channel.ReadToLower(buf, nSamples);
            if (got > 0)
            {
                Interlocked.Increment(ref _withData);
                Interlocked.Add(ref _rxSamples, got);
                Marshal.Copy(buf, 0, samples, got);
                UpdateRms(ref _rxRms, buf, got);
            }
            return got;
        }
        catch (Exception ex)
        {
            ReportIoFailure("audio_read", ex);
            return -1;
        }
    }

    private uint OnGetTimeMs(IntPtr userData)
        => _channel.SampleTimeMs ?? unchecked((uint)(Environment.TickCount64 - _startTicks));

    private void UpdateRms(ref double ema, float[] data, int n)
    {
        if (n <= 0) return;
        double sum = 0.0;
        for (int i = 0; i < n; i++) sum += (double)data[i] * data[i];
        double rms = Math.Sqrt(sum / n);
        lock (_statsLock) ema = 0.1 * rms + 0.9 * ema;
    }

    /// <summary>传输层遥测快照（TxRms/RxRms 用于信号强度显示）。</summary>
    public TransportSnapshot GetSnapshot()
    {
        double tx, rx;
        lock (_statsLock) { tx = _txRms; rx = _rxRms; }
        long reads = Interlocked.Read(ref _reads), withData = Interlocked.Read(ref _withData);
        return new TransportSnapshot(Interlocked.Read(ref _writes), Interlocked.Read(ref _txSamples),
            reads, Interlocked.Read(ref _rxSamples), withData, reads - withData, tx, rx);
    }

    public void Dispose() => GC.SuppressFinalize(this);
}

/// <summary>传输层遥测快照（不可变）。TxRms/RxRms 用作信号强度指示。</summary>
public readonly record struct TransportSnapshot(
    long WriteCalls, long WriteSamples,
    long ReadCalls, long ReadSamples,
    long ReadWithData, long ReadZero,
    double TxRms, double RxRms);
