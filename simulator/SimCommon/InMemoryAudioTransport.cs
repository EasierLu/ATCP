/*
 * InMemoryAudioTransport.cs - 进程内内存音频传输（替代 TcpAudioTransport）
 *
 * 将 ATCP 的 audio_write / audio_read / get_time_ms 平台回调绑定到共享的 InMemoryChannel，
 * 按角色路由，不使用任何 socket：
 *   上位机(U): audio_write → 下行；audio_read → 上行
 *   下位机(L): audio_write → 上行；audio_read → 下行
 *
 * ATCP 库始终以 nChannels=2 调用 audio_write（差分交错），以 nChannels=1 调用 audio_read（单声道），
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
    private readonly long _startTicks;

    private double _txRms, _rxRms;
    private readonly object _statsLock = new();

    public Action<string>? Logger { get; set; }

    public InMemoryAudioTransport(InMemoryChannel channel, char role)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _role = role;
        _writeDelegate = OnAudioWrite;
        _readDelegate = OnAudioRead;
        _timeDelegate = OnGetTimeMs;
        _startTicks = Environment.TickCount64;
    }

    /// <summary>创建 AtcpPlatform，将函数指针指向本对象回调。</summary>
    public AtcpPlatform CreatePlatform() => new()
    {
        audio_write = Marshal.GetFunctionPointerForDelegate(_writeDelegate),
        audio_read = Marshal.GetFunctionPointerForDelegate(_readDelegate),
        get_time_ms = Marshal.GetFunctionPointerForDelegate(_timeDelegate),
        user_data = IntPtr.Zero,
    };

    /// <summary>兼容接口（内存信道无需缓冲区大小，保留以对齐既有调用点）。</summary>
    public void SetAudioBufSize(int size) { /* no-op for in-memory transport */ }

    private int OnAudioWrite(IntPtr samples, int nSamples, int nChannels, IntPtr userData)
    {
        try
        {
            if (nSamples <= 0) return 0;
            int totalFloats = nSamples * nChannels;
            var all = new float[totalFloats];
            Marshal.Copy(samples, all, 0, totalFloats);

            // ATCP 始终以 2 声道(差分交错)写出；若非 2 声道则退化为直接单声道复制。
            if (nChannels == 2)
            {
                if (_role == 'U') _channel.WriteFromUpper(all, nSamples);
                else _channel.WriteFromLower(all, nSamples);
            }
            else
            {
                // 退化路径：构造 (s, -s) 交错后按同一路径处理
                var interleaved = new float[nSamples * 2];
                for (int i = 0; i < nSamples; i++) { interleaved[2 * i] = all[i]; interleaved[2 * i + 1] = -all[i]; }
                if (_role == 'U') _channel.WriteFromUpper(interleaved, nSamples);
                else _channel.WriteFromLower(interleaved, nSamples);
            }

            UpdateRms(ref _txRms, all, totalFloats);
            return nSamples;
        }
        catch (Exception ex)
        {
            Logger?.Invoke($"[Transport-{_role}] audio_write 错误: {ex.Message}");
            return -1;
        }
    }

    private int OnAudioRead(IntPtr samples, int nSamples, int nChannels, IntPtr userData)
    {
        try
        {
            if (nSamples <= 0) return 0;
            var buf = new float[nSamples];
            int got = _role == 'U' ? _channel.ReadToUpper(buf, nSamples)
                                   : _channel.ReadToLower(buf, nSamples);
            if (got > 0)
            {
                Marshal.Copy(buf, 0, samples, got);
                UpdateRms(ref _rxRms, buf, got);
            }
            return got;
        }
        catch (Exception ex)
        {
            Logger?.Invoke($"[Transport-{_role}] audio_read 错误: {ex.Message}");
            return 0;
        }
    }

    private uint OnGetTimeMs(IntPtr userData)
        => (uint)((Environment.TickCount64 - _startTicks) & 0xFFFFFFFF);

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
        return new TransportSnapshot(0, 0, 0, 0, 0, 0, tx, rx);
    }

    public void Dispose() => GC.SuppressFinalize(this);
}

/// <summary>传输层遥测快照（不可变）。TxRms/RxRms 用作信号强度指示。</summary>
public readonly record struct TransportSnapshot(
    long WriteCalls, long WriteSamples,
    long ReadCalls, long ReadSamples,
    long ReadWithData, long ReadZero,
    double TxRms, double RxRms);
