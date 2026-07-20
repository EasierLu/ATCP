/*
 * MiddlewareEngine.cs - 中间件引擎（信道中继 + 损伤注入）
 *
 * 3 通道 TCP 中继，替代物理音频线缆：
 *   9001 L-Channel : U→L 下行（承载 OFDM 信号）→ 施加下行信道模型
 *   9002 R-Channel : 差分右声道（模拟器中未被下位机使用）→ 直通
 *   9003 Mic-Channel: L→U 上行（承载 OFDM 信号）→ 施加上行信道模型
 *
 * 承载信号方向的字节流按 float32 解释，经 ChannelModel 处理后再转发；
 * 其余方向/通道直通。ChannelConfig 由 GUI 实时调节，两个方向共用一套参数、
 * 但各自持有独立的 ChannelModel（独立的滤波器/衰落/抖动状态）。
 */

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SimCommon;

/// <summary>通道在中继中的信号角色。</summary>
public enum ChannelRole { None = 0, Downlink = 1, Uplink = 2 }

/// <summary>中间件遥测快照。</summary>
public readonly record struct MiddlewareSnapshot(
    long DownlinkBytes, long UplinkBytes,
    double DownlinkBps, double UplinkBps,
    double DlAppliedSnrDb, double DlSignalDb, double DlNoiseDb,
    double UlAppliedSnrDb, double UlSignalDb, double UlNoiseDb,
    double DlAgcGain, double UlAgcGain);

/// <summary>中间件引擎：信道中继 + 物理层损伤注入。</summary>
public sealed class MiddlewareEngine : IDisposable
{
    /// <summary>信道损伤配置（GUI 可实时修改）。</summary>
    public ChannelConfig Channel { get; }
    public Action<string>? Logger { get; set; }

    private readonly ChannelModel _downlink;   // 9001 U→L
    private readonly ChannelModel _uplink;     // 9003 L→U

    private CancellationTokenSource? _cts;
    private readonly List<Task> _tasks = new();

    // 遥测：字节 / 吞吐
    private long _downlinkBytes, _uplinkBytes;
    private long _lastDlBytes, _lastUlBytes;
    private DateTime _lastTpTime = DateTime.UtcNow;
    private double _dlTpBps, _ulTpBps;

    // 遥测：最近波形（环形缓冲）
    private const int WaveCap = 4096;
    private readonly float[] _dlWave = new float[WaveCap];
    private readonly float[] _ulWave = new float[WaveCap];
    private int _dlWavePos, _ulWavePos;
    private readonly object _waveLock = new();

    public MiddlewareEngine(ChannelConfig? channel = null)
    {
        Channel = channel ?? new ChannelConfig();
        _downlink = new ChannelModel(Channel, seed: 0x1234);
        _uplink = new ChannelModel(Channel, seed: 0x5678);
    }

    private void Log(string m) => (Logger ?? Console.WriteLine).Invoke(m);

    /// <summary>启动 3 个通道监听（立即返回）。</summary>
    public void Start(int lPort = 9001, int rPort = 9002, int micPort = 9003)
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        // 在线程池上运行中继循环，避免捕获调用方(可能是 UI)的 SynchronizationContext。
        _tasks.Add(Task.Run(() => RunChannel("L-Channel", lPort, ChannelRole.Downlink, ct)));
        _tasks.Add(Task.Run(() => RunChannel("R-Channel", rPort, ChannelRole.None, ct)));
        _tasks.Add(Task.Run(() => RunChannel("Mic-Channel", micPort, ChannelRole.Uplink, ct)));
        Log("[Middleware] 已启动，监听 9001/9002/9003。");
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { Task.WaitAll(_tasks.ToArray(), 1500); } catch { /* ignore */ }
        _tasks.Clear();
        _cts?.Dispose();
        _cts = null;
        Log("[Middleware] 已停止。");
    }

    /* ================================================================
     * 通道中继
     * ================================================================ */

    private async Task RunChannel(string name, int port, ChannelRole role, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        Log($"[{name}] 监听端口 {port}...");

        while (!ct.IsCancellationRequested)
        {
            TcpClient? upper = null, lower = null;
            try
            {
                var c1 = await AcceptWithCancel(listener, ct).ConfigureAwait(false);
                var s1 = c1.GetStream();
                char r1 = (char)s1.ReadByte();

                var c2 = await AcceptWithCancel(listener, ct).ConfigureAwait(false);
                var s2 = c2.GetStream();
                char r2 = (char)s2.ReadByte();

                if (r1 == 'U') { upper = c1; lower = c2; }
                else { upper = c2; lower = c1; }

                Log($"[{name}] 双端就绪 (角色 {r1}/{r2})，开始中继...");

                var us = upper.GetStream();
                var ls = lower.GetStream();

                // U→L：下行方向（若为 Downlink 通道则施加下行模型）
                var t1 = RelayAsync(name, us, ls,
                    role == ChannelRole.Downlink ? _downlink : null,
                    role == ChannelRole.Downlink ? ChannelRole.Downlink : ChannelRole.None, ct);

                // L→U：上行方向（若为 Uplink 通道则施加上行模型）
                var t2 = RelayAsync(name, ls, us,
                    role == ChannelRole.Uplink ? _uplink : null,
                    role == ChannelRole.Uplink ? ChannelRole.Uplink : ChannelRole.None, ct);

                await Task.WhenAny(t1, t2).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log($"[{name}] 会话错误: {ex.Message}"); }
            finally
            {
                upper?.Dispose();
                lower?.Dispose();
                if (!ct.IsCancellationRequested)
                    Log($"[{name}] 会话结束，等待新连接...");
            }
        }

        listener.Stop();
    }

    private static async Task<TcpClient> AcceptWithCancel(TcpListener listener, CancellationToken ct)
    {
        using var reg = ct.Register(() => listener.Stop());
        try { return await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (SocketException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
    }

    /// <summary>
    /// 单方向中继。model 非空时把字节流按 float32 解释、施加损伤、再转发（含跨读partial-float 处理）；
    /// 否则原样转发。
    /// </summary>
    private async Task RelayAsync(string channel, NetworkStream from, NetworkStream to,
        ChannelModel? model, ChannelRole capture, CancellationToken ct)
    {
        byte[] buffer = new byte[65536];
        byte[] carry = new byte[4];
        int carryLen = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await from.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0) { Log($"[{channel}] {capture} 连接关闭"); break; }

                if (model == null)
                {
                    // 直通
                    await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    await to.FlushAsync(ct).ConfigureAwait(false);
                    continue;
                }

                // 合并 carry + 本次读入，取完整 float 处理
                int total = carryLen + n;
                int nFloats = total / 4;
                int rem = total % 4;

                if (nFloats > 0)
                {
                    byte[] fbytes = new byte[nFloats * 4];
                    Array.Copy(carry, 0, fbytes, 0, carryLen);
                    Array.Copy(buffer, 0, fbytes, carryLen, nFloats * 4 - carryLen);

                    float[] fin = new float[nFloats];
                    Buffer.BlockCopy(fbytes, 0, fin, 0, nFloats * 4);

                    float[] fout = model.Process(fin, nFloats);
                    CaptureWave(capture, fout, nFloats);

                    byte[] outb = new byte[nFloats * 4];
                    Buffer.BlockCopy(fout, 0, outb, 0, nFloats * 4);
                    await to.WriteAsync(outb.AsMemory(0, outb.Length), ct).ConfigureAwait(false);
                    await to.FlushAsync(ct).ConfigureAwait(false);

                    if (capture == ChannelRole.Downlink) Interlocked.Add(ref _downlinkBytes, nFloats * 4);
                    else if (capture == ChannelRole.Uplink) Interlocked.Add(ref _uplinkBytes, nFloats * 4);

                    // 保存尾部余数
                    carryLen = rem;
                    for (int i = 0; i < rem; i++) carry[i] = buffer[n - rem + i];
                }
                else
                {
                    // 不足一个 float，暂存
                    for (int i = 0; i < n; i++) carry[carryLen + i] = buffer[i];
                    carryLen += n;
                }
            }
        }
        catch (OperationCanceledException) { /* 正常退出 */ }
        catch (IOException ex) { Log($"[{channel}] {capture} IO错误: {ex.Message}"); }
    }

    /* ================================================================
     * 遥测
     * ================================================================ */

    private void CaptureWave(ChannelRole role, float[] data, int n)
    {
        bool downlink = role == ChannelRole.Downlink;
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

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}
