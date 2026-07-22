/*
 * InMemoryChannel.cs - 进程内内存信道（替代 TCP 中间件 + TcpAudioTransport 路由）
 *
 * 将“上位机↔下位机”的音频物理链路完全在内存中建模，不再使用 socket：
 *   - 下行 (U→L): 上位机 audio_write(交错立体声, 差分编码) → 差分解码为单声道基带
 *                 → 经下行 ChannelModel 施加损伤 → 压入下行 FIFO；下位机 audio_read 取出。
 *   - 上行 (L→U): 下位机 audio_write → 差分解码 → 上行 ChannelModel → 上行 FIFO；上位机 audio_read 取出。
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
    double DlAgcGain, double UlAgcGain);

/// <summary>进程内内存信道：承载上/下行基带并施加物理层损伤，替代 socket 传输。</summary>
public sealed class InMemoryChannel
{
    /// <summary>信道损伤配置（GUI 可实时修改，两方向共用一套参数）。</summary>
    public ChannelConfig Channel { get; }

    /// <summary>链路完全中断（两方向丢弃所有采样，模拟拔线/严重断链）。用于验证自动重连。</summary>
    public volatile bool Blackout;

    private readonly ChannelModel _downlink;   // U→L
    private readonly ChannelModel _uplink;     // L→U

    private readonly SampleFifo _dlFifo = new(1 << 18);  // 下行基带 FIFO（下位机读取）
    private readonly SampleFifo _ulFifo = new(1 << 18);  // 上行基带 FIFO（上位机读取）

    // 遥测：累计字节 / 吞吐
    private long _downlinkBytes, _uplinkBytes;
    private long _lastDlBytes, _lastUlBytes;
    private DateTime _lastTpTime = DateTime.UtcNow;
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

    /// <summary>清空两方向 FIFO 与统计（会话重启时调用）。</summary>
    public void Reset()
    {
        _dlFifo.Clear();
        _ulFifo.Clear();
        Interlocked.Exchange(ref _downlinkBytes, 0);
        Interlocked.Exchange(ref _uplinkBytes, 0);
        _lastDlBytes = _lastUlBytes = 0;
        _lastTpTime = DateTime.UtcNow;
        _dlTpBps = _ulTpBps = 0;
        lock (_waveLock)
        {
            Array.Clear(_dlWave); Array.Clear(_ulWave);
            _dlWavePos = _ulWavePos = 0;
        }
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

    private void WriteDirection(float[] interleaved, int nSamples, ChannelModel model, SampleFifo fifo, bool downlink)
    {
        if (nSamples <= 0) return;
        if (Blackout) return;   // 中断: 采样进入“虚空”, 不入 FIFO(对端收到静默 -> 心跳超时 -> 重连)

        // 差分解码：mono[i] = (L - R) / 2（与 diff_signal.c 一致；抵消共模噪声）
        var mono = new float[nSamples];
        for (int i = 0; i < nSamples; i++)
            mono[i] = (interleaved[2 * i] - interleaved[2 * i + 1]) * 0.5f;

        // 施加物理层损伤（多径/衰落/失真/AWGN/抖动，逐块流式处理）
        float[] outp = model.Process(mono, nSamples);

        fifo.Push(outp, nSamples);
        CaptureWave(downlink, outp, nSamples);
        if (downlink) Interlocked.Add(ref _downlinkBytes, (long)nSamples * sizeof(float));
        else Interlocked.Add(ref _uplinkBytes, (long)nSamples * sizeof(float));
    }

    private void CaptureWave(bool downlink, float[] data, int n)
    {
        lock (_waveLock)
        {
            float[] ring = downlink ? _dlWave : _ulWave;
            int pos = downlink ? _dlWavePos : _ulWavePos;
            for (int i = 0; i < n; i++)
            {
                ring[pos] = data[i];
                pos = (pos + 1) % WaveCap;
            }
            if (downlink) _dlWavePos = pos; else _ulWavePos = pos;
        }
    }

    /// <summary>获取最近波形（按时间顺序，最旧在前）。</summary>
    public float[] GetWaveform(bool downlink)
    {
        lock (_waveLock)
        {
            float[] ring = downlink ? _dlWave : _ulWave;
            int pos = downlink ? _dlWavePos : _ulWavePos;
            var outp = new float[WaveCap];
            for (int i = 0; i < WaveCap; i++) outp[i] = ring[(pos + i) % WaveCap];
            return outp;
        }
    }

    /// <summary>获取中间件遥测快照（复用既有 MiddlewareSnapshot 结构，GUI 无需改动）。</summary>
    public MiddlewareSnapshot GetSnapshot()
    {
        var now = DateTime.UtcNow;
        double dt = (now - _lastTpTime).TotalSeconds;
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
            _downlink.AgcGain, _uplink.AgcGain);
    }

    /* ===================== 内部：单声道浮点环形 FIFO ===================== */

    /// <summary>单声道浮点环形缓冲（单线程压入/取出；满则丢弃最旧样本）。</summary>
    private sealed class SampleFifo
    {
        private readonly float[] _buf;
        private readonly int _cap;
        private int _head, _count;

        public SampleFifo(int capacity) { _cap = capacity; _buf = new float[capacity]; }

        public void Clear() { _head = 0; _count = 0; }

        public void Push(float[] src, int n)
        {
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
