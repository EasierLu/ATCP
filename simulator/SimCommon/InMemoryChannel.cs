/*
 * InMemoryChannel.cs - 进程内内存信道（替代 TCP 中间件 + TcpAudioTransport 路由）
 *
 * 将“上位机↔下位机”的音频物理链路完全在内存中建模，不再使用 socket：
 *   - 下行 (U→L): 上位机 audio_write(交错立体声, 差分编码) → 差分解码为单声道基带
 *                 → 经下行 ChannelModel 施加损伤 → 压入下行 FIFO；下位机 audio_read 取出。
 *   - 上行 (L→U): 下位机 audio_write → 单声道基带 → 上行 ChannelModel → 上行 FIFO；上位机 audio_read 取出。
 *
 * 与 lib/tests/test_link_robustness.c 的“内存声道”模型一致（差分解码 + 逐块施加损伤），
 * 是经单元测试验证的可靠参考模型。两个方向各自持有独立 ChannelModel（独立滤波器/衰落/抖动状态）。
 *
 * 线程模型：FIFO 的压入/取出只在仿真驱动线程发生（上/下位机由同一线程顺序 tick，
 *           契合 ATCP 库单线程要求），无需加锁；波形/遥测供 GUI 线程读取，波形加锁、
 *           计数用 Interlocked、ChannelModel 的遥测字段为良性竞争（仅用于监控）。
 */

using System;
using System.Threading;

namespace SimCommon;

/// <summary>信道(中继)遥测快照。下行=U→L, 上行=L→U。</summary>
public readonly record struct MiddlewareSnapshot(
    long DownlinkBytes, long UplinkBytes,
    double DownlinkBps, double UplinkBps,
    double DlAppliedSnrDb, double DlSignalDb, double DlNoiseDb,
    double UlAppliedSnrDb, double UlSignalDb, double UlNoiseDb,
    double DlAgcGain, double UlAgcGain)
{
    public long DlClippedSamples { get; init; }
    public long UlClippedSamples { get; init; }
    public long DlDroppedSamples { get; init; }
    public long UlDroppedSamples { get; init; }
    public long BackpressureWrites { get; init; }
    public long MaxTickGapMs { get; init; }
}

/// <summary>进程内内存信道：承载上/下行基带并施加物理层损伤，替代 socket 传输。</summary>
public sealed class InMemoryChannel
{
    /// <summary>信道损伤配置（GUI 可实时修改，两方向共用一套参数）。</summary>
    public ChannelConfig Channel { get; }

    /// <summary>链路完全中断（两方向丢弃所有采样，模拟拔线/严重断链）。用于验证自动重连。</summary>
    public volatile bool Blackout;

    private float[] _mono = [];
    private float[] _silence = [];
    private long _dlClipped, _ulClipped;
    private long _backpressure, _maxTickGap, _lastTick;
    private int _dlBudget, _ulBudget, _fraction, _lowerPpm;
    private long _lowerFraction;
    private ClockResampler? _dlClock, _ulClock;
    private long _sampleMs = -1;
    internal long TimeMs
    {
        get
        {
            long ms = Interlocked.Read(ref _sampleMs);
            return ms >= 0 ? ms : Environment.TickCount64;
        }
    }
    internal uint? SampleTimeMs => _sampleMs < 0 ? null : unchecked((uint)_sampleMs);

    private ChannelModel _downlink;   // U→L
    private ChannelModel _uplink;     // L→U

    private readonly SampleFifo _dlFifo = new(1 << 18);  // 下行基带 FIFO（下位机读取）
    private readonly SampleFifo _ulFifo = new(1 << 18);  // 上行基带 FIFO（上位机读取）

    // 遥测：累计字节 / 吞吐
    private long _downlinkBytes, _uplinkBytes;
    private long _lastDlBytes, _lastUlBytes;
    private long _lastTpTime = Environment.TickCount64;
    private double _dlTpBps, _ulTpBps;

    // 遥测：最近波形（环形缓冲，供频谱/瀑布图）
    private const int WaveCap = 4096;
    private readonly float[] _dlWave = new float[WaveCap];
    private readonly float[] _ulWave = new float[WaveCap];
    private int _dlWavePos, _ulWavePos;
    private readonly object _waveLock = new();

    public InMemoryChannel(ChannelConfig? channel = null)
    {
        Channel = channel ?? new ChannelConfig();
        _downlink = new ChannelModel(Channel, seed: 0x1234);
        _uplink = new ChannelModel(Channel, seed: 0x5678);
    }

    /// <summary>会话重启时一并重建两方向滤波、噪声、衰落和抖动历史。</summary>
    public void Reset() => Reset(0);

    /// <summary>仅在停止驱动时调用。正偏差表示下位机采样时钟更快。</summary>
    public void Reset(int lowerPpm)
    {
        if (lowerPpm is < -200 or > 200) throw new ArgumentOutOfRangeException(nameof(lowerPpm));
        _lowerPpm = lowerPpm;
        _lowerFraction = 0;
        _dlClock = lowerPpm == 0 ? null : new ClockResampler(1_000_000, 1_000_000 + lowerPpm);
        _ulClock = lowerPpm == 0 ? null : new ClockResampler(1_000_000 + lowerPpm, 1_000_000);
        _fraction = _dlBudget = _ulBudget = 0;
        Interlocked.Exchange(ref _sampleMs, -1);
        _downlink = new ChannelModel(Channel, seed: 0x1234);
        _uplink = new ChannelModel(Channel, seed: 0x5678);
        _lastTick = _maxTickGap = _backpressure = 0;
        Interlocked.Exchange(ref _dlClipped, 0);
        Interlocked.Exchange(ref _ulClipped, 0);
        _dlFifo.Clear();
        _ulFifo.Clear();
        Interlocked.Exchange(ref _downlinkBytes, 0);
        Interlocked.Exchange(ref _uplinkBytes, 0);
        _lastDlBytes = _lastUlBytes = 0;
        _lastTpTime = TimeMs;
        _dlTpBps = _ulTpBps = 0;
        lock (_waveLock)
        {
            Array.Clear(_dlWave); Array.Clear(_ulWave);
            _dlWavePos = _ulWavePos = 0;
        }
    }

    // 正数表示连续采样时钟。按千分之一采样结转余数，44.1 kHz 下也不会积累取整误差。
    internal void BeginStep(int stepMs, int sampleRate)
    {
        long now = Environment.TickCount64;
        if (_lastTick != 0) Interlocked.Exchange(ref _maxTickGap, Math.Max(_maxTickGap, now - _lastTick));
        _lastTick = now;
        if (stepMs == 0) return;
        long scaled = (long)sampleRate * stepMs + _fraction;
        _dlBudget = checked((int)(scaled / 1000));
        long lower = (long)sampleRate * stepMs * (1_000_000 + _lowerPpm) + _lowerFraction;
        _ulBudget = checked((int)(lower / 1_000_000_000));
        _lowerFraction = lower % 1_000_000_000;
        _fraction = (int)(scaled % 1000);
        if (_sampleMs < 0)
        {
            Interlocked.Exchange(ref _lastTpTime, 0);
            Interlocked.Exchange(ref _sampleMs, 0);
        }
        Interlocked.Add(ref _sampleMs, stepMs);
    }

    internal void EndStep()
    {
        if (!SampleTimeMs.HasValue) return;
        int size = Math.Max(_dlBudget, _ulBudget);
        if (_silence.Length < size) _silence = new float[size];
        WriteDirection(_silence, _dlBudget, _downlink, _dlFifo, true, 1);
        WriteDirection(_silence, _ulBudget, _uplink, _ulFifo, false, 1);
        _dlBudget = _ulBudget = 0;
    }

    internal int WriteAvailable(char role, float[] samples, int count, int channels)
    {
        bool down = role == 'U';
        int free = (down ? _dlFifo : _ulFifo).Free;
        int n = Math.Min(count, (down ? _dlClock : _ulClock)?.InputCapacity(free) ?? free);
        if (SampleTimeMs.HasValue)
        {
            n = Math.Min(n, down ? _dlBudget : _ulBudget);
            if (down) _dlBudget -= n;
            else _ulBudget -= n;
        }
        if (n < count) Interlocked.Increment(ref _backpressure);
        if (down) WriteDirection(samples, n, _downlink, _dlFifo, true, channels);
        else WriteDirection(samples, n, _uplink, _ulFifo, false, channels);
        return n;
    }

    /* ===================== 上位机侧（下行发送 / 上行接收） ===================== */

    /// <summary>上位机 audio_write：交错立体声(差分) → 差分解码 → 下行损伤 → 下行 FIFO。</summary>
    public void WriteFromUpper(float[] interleaved, int nSamples)
        => WriteDirection(interleaved, nSamples, _downlink, _dlFifo, downlink: true);

    /// <summary>上位机 audio_read：从上行 FIFO 取出（下位机发来的）基带。</summary>
    public int ReadToUpper(float[] dst, int maxSamples) => _ulFifo.Pop(dst, maxSamples);

    /* ===================== 下位机侧（上行发送 / 下行接收） ===================== */

    /// <summary>下位机 audio_write：交错立体声(差分) → 差分解码 → 上行损伤 → 上行 FIFO。</summary>
    public void WriteFromLower(float[] interleaved, int nSamples)
        => WriteDirection(interleaved, nSamples, _uplink, _ulFifo, downlink: false);

    /// <summary>下位机 audio_read：从下行 FIFO 取出（上位机发来的）基带。</summary>
    public int ReadToLower(float[] dst, int maxSamples) => _dlFifo.Pop(dst, maxSamples);

    /* ===================== 内部：方向处理 ===================== */

    private void WriteDirection(float[] interleaved, int nSamples, ChannelModel model, SampleFifo fifo, bool downlink, int channels = 2)
    {
        if (nSamples <= 0) return;
        if (Blackout) return;   // 中断: 采样进入“虚空”, 不入 FIFO(对端收到静默 -> 心跳超时 -> 重连)

        // 差分解码：mono[i] = (L - R) / 2（与 diff_signal.c 一致；抵消共模噪声）
        if (_mono.Length < nSamples) _mono = new float[nSamples];
        if (channels == 1) Array.Copy(interleaved, _mono, nSamples);
        else for (int i = 0; i < nSamples; i++)
            _mono[i] = (interleaved[2 * i] - interleaved[2 * i + 1]) * 0.5f;
        model.ProcessInto(_mono, nSamples, _mono);
        var clock = downlink ? _dlClock : _ulClock;
        int received = nSamples;
        float[] signal = clock == null ? _mono : clock.Process(_mono, nSamples, out received);
        // 接收端重采样之后，按 [-1, 1) 满量程量化。分别记录两方向被限幅的采样数。
        int bits = Channel.AdcBits;
        if (Channel.Enabled && bits > 0)
        {
            int gain = Channel.AdcGain;
            if (bits is < 2 or > 24 || gain < 1) throw new InvalidOperationException("ADC 配置无效。");
            float scale = 1 << (bits - 1);
            int clipped = 0;
            for (int i = 0; i < received; i++)
            {
                float code = MathF.Round(signal[i] * gain * scale, MidpointRounding.AwayFromZero);
                if (code < -scale) { code = -scale; clipped++; }
                if (code >= scale) { code = scale - 1; clipped++; }
                signal[i] = code / scale;
            }
            if (downlink) Interlocked.Add(ref _dlClipped, clipped);
            else Interlocked.Add(ref _ulClipped, clipped);
        }
        fifo.Push(signal, received);
        CaptureWave(downlink, signal, received);
        if (downlink) Interlocked.Add(ref _downlinkBytes, (long)received * sizeof(float));
        else Interlocked.Add(ref _uplinkBytes, (long)received * sizeof(float));
    }

    private void CaptureWave(bool downlink, float[] data, int n)
    {
        lock (_waveLock)
        {
            float[] ring = downlink ? _dlWave : _ulWave;
            int pos = downlink ? _dlWavePos : _ulWavePos;
            int take = Math.Min(WaveCap, n);
            int first = Math.Min(WaveCap - pos, take);
            Array.Copy(data, n - take, ring, pos, first);
            Array.Copy(data, n - take + first, ring, 0, take - first);
            pos = (pos + take) % WaveCap;
            if (downlink) _dlWavePos = pos; else _ulWavePos = pos;
        }
    }

    /// <summary>获取最近波形（按时间顺序，最旧在前）。</summary>
    public float[] GetWaveform(bool downlink)
    {
        var result = new float[WaveCap];
        CopyWaveform(downlink, result);
        return result;
    }

    /// <summary>仅拷贝绘图所需的末尾采样，按时间从旧到新，复用界面缓冲。</summary>
    public void CopyWaveform(bool downlink, Span<float> destination)
    {
        if (destination.Length > WaveCap) throw new ArgumentOutOfRangeException(nameof(destination));
        lock (_waveLock)
        {
            float[] ring = downlink ? _dlWave : _ulWave;
            int pos = downlink ? _dlWavePos : _ulWavePos;
            int start = (pos + WaveCap - destination.Length) % WaveCap;
            int first = Math.Min(WaveCap - start, destination.Length);
            ring.AsSpan(start, first).CopyTo(destination);
            ring.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
        }
    }

    /// <summary>获取中间件遥测快照（复用既有 MiddlewareSnapshot 结构，GUI 无需改动）。</summary>
    public MiddlewareSnapshot GetSnapshot()
    {
        long now = TimeMs;
        double dt = (now - _lastTpTime) / 1000.0;
        long dl = Interlocked.Read(ref _downlinkBytes);
        long ul = Interlocked.Read(ref _uplinkBytes);
        if (dt >= 0.5)
        {
            _dlTpBps = (dl - _lastDlBytes) * 8.0 / dt;
            _ulTpBps = (ul - _lastUlBytes) * 8.0 / dt;
            _lastDlBytes = dl; _lastUlBytes = ul; _lastTpTime = now;
        }

        return new MiddlewareSnapshot(
            dl, ul, _dlTpBps, _ulTpBps,
            _downlink.LastAppliedSnrDb, _downlink.LastSignalPowerDb, _downlink.LastNoisePowerDb,
            _uplink.LastAppliedSnrDb, _uplink.LastSignalPowerDb, _uplink.LastNoisePowerDb,
            _downlink.AgcGain, _uplink.AgcGain)
        {
            DlClippedSamples = Interlocked.Read(ref _dlClipped), UlClippedSamples = Interlocked.Read(ref _ulClipped),
            DlDroppedSamples = _dlFifo.Dropped, UlDroppedSamples = _ulFifo.Dropped,
            BackpressureWrites = Interlocked.Read(ref _backpressure),
            MaxTickGapMs = Interlocked.Read(ref _maxTickGap)
        };
    }

    /* ===================== 内部：单声道浮点环形 FIFO ===================== */

    /// <summary>单声道浮点环形缓冲（单线程压入/取出；满则丢弃最旧样本）。</summary>
    private sealed class SampleFifo
    {
        private readonly float[] _buf;
        private readonly int _cap;
        private int _head, _count;
        private long _dropped;
        public int Free => _cap - _count;
        public long Dropped => Interlocked.Read(ref _dropped);

        public SampleFifo(int capacity) { _cap = capacity; _buf = new float[capacity]; }

        public void Clear() { _head = 0; _count = 0; Interlocked.Exchange(ref _dropped, 0); }

        public void Push(float[] src, int n)
        {
            if (n > Free) Interlocked.Add(ref _dropped, n - Free);
            for (int i = 0; i < n; i++)
            {
                if (_count == _cap)
                {
                    // 满：丢弃最旧（推进 head），保证不越界
                    _head = (_head + 1) % _cap;
                    _count--;
                }
                _buf[(_head + _count) % _cap] = src[i];
                _count++;
            }
        }

        public int Pop(float[] dst, int max)
        {
            int n = Math.Min(max, _count);
            for (int i = 0; i < n; i++)
                dst[i] = _buf[(_head + i) % _cap];
            _head = (_head + n) % _cap;
            _count -= n;
            return n;
        }
    }
}
