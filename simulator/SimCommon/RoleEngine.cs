/*
 * RoleEngine.cs - 上位机/下位机可复用引擎
 *
 * 将原 SimUpper/SimLower 的 Program.cs 主逻辑抽象为可复用引擎：
 *   - 封装 TcpAudioTransport + ATCP 实例 + tick 循环（后台线程）
 *   - 暴露线程安全遥测快照（RoleSnapshot）供 GUI 绑定
 *   - 支持 Text（文本回显）与 Prbs（伪随机序列性能测试）两种模式
 *
 * 并发说明：atcp_get_stats/state/link_quality 均为 const 只读，GUI 线程与 tick 线程
 *           并发调用仅可能读到瞬时不一致值（监控用途可接受），无内存安全问题。
 */

using System;
using System.Text;
using System.Threading;

namespace SimCommon;

/// <summary>引擎工作模式。Stress = 双向压力测试（上下位机同时发送确定性 PRBS 并各自校验 BER）。</summary>
public enum RoleMode { Text = 0, Prbs = 1, Stress = 2 }

/// <summary>角色（上/下位机）遥测快照。</summary>
public readonly record struct RoleSnapshot(
    char Role,
    AtcpState State,
    int LinkQuality,
    AtcpStats Stats,
    long AppSent,
    long AppReceived,
    double TxRms,
    double RxRms,
    double GoodputBps,
    bool PrbsMode,
    PrbsSnapshot Prbs);

/// <summary>上/下位机引擎基类。</summary>
public abstract class RoleEngine : IDisposable
{
    protected readonly AtcpLib _lib;
    protected readonly AtcpConfig _config;
    protected readonly string _host;
    public RoleMode Mode { get; }
    public Action<string>? Logger { get; set; }

    protected TcpAudioTransport? _transport;
    protected IntPtr _inst;
    private AtcpPlatform _platform;   // 保持引用以防 GC
    private Thread? _thread;
    private volatile bool _running;
    private AtcpState _prevState = AtcpState.Idle;

    protected readonly PrbsTester _prbs;

    // 应用层计数
    private long _appSent;
    private long _appReceived;
    private long _rxBytesTotal;

    // 吞吐（goodput）计算
    private long _lastGpBytes;
    private DateTime _lastGpTime = DateTime.UtcNow;
    private double _goodputBps;

    // PRBS / 压力测试收发状态（Stress 模式下上下位机双向同时收发）
    private byte[]? _prbsPending;
    private readonly byte[] _prbsRecvBuf = new byte[4096];

    /// <summary>是否按 PRBS 逻辑收发/统计（PRBS 单向 或 Stress 双向）。</summary>
    protected bool IsPrbsLike => Mode == RoleMode.Prbs || Mode == RoleMode.Stress;

    public abstract char Role { get; }
    protected abstract string ConnectVerb { get; }

    protected RoleEngine(AtcpLib lib, AtcpConfig config, RoleMode mode, string host, int prbsOrder, int prbsPayload)
    {
        _lib = lib;
        _config = config;
        Mode = mode;
        _host = host;
        _prbs = new PrbsTester(prbsOrder, prbsPayload);
    }

    protected void Log(string m) => (Logger ?? Console.WriteLine).Invoke(m);

    /// <summary>
    /// 建立连接并完成预热（不启动内部线程）。
    /// 用于外部单线程驱动（GUI 进程内编排）：多实例必须由同一线程驱动，
    /// 因为 ATCP 库的全局 FFT plan (g_fft_plan) 非线程安全，多实例并发会崩溃。
    /// </summary>
    public void Prepare()
    {
        _transport = new TcpAudioTransport { Logger = Logger };
        _transport.Connect(_host, 9001, 9002, 9003, Role);

        var cfg = _config;
        _platform = _transport.CreatePlatform();
        _inst = _lib.CreateWithConfig(ref cfg, ref _platform);
        if (_inst == IntPtr.Zero)
            throw new InvalidOperationException($"[{Role}] atcp_create 失败（请检查 atcp.dll）");

        _transport.SetAudioBufSize(_lib.GetAudioBufSize(_inst));

        int rc = DoConnect(_inst);
        Log($"[{Role}] {ConnectVerb} → {(AtcpStatus)rc}");

        // 预热一次 tick：确定性触发 QAM/FFT 建表。
        try { _lib.Tick(_inst); } catch { /* ignore warmup */ }
    }

    /// <summary>自驱动启动（内部线程）。适用于独立进程（控制台）单实例场景。</summary>
    public void Start()
    {
        Prepare();
        _running = true;
        _thread = new Thread(SelfLoop) { IsBackground = true, Name = $"Engine-{Role}" };
        _thread.Start();
    }

    private void SelfLoop()
    {
        while (_running)
        {
            TickOnce();
            Thread.Sleep(12);
        }
    }

    /// <summary>
    /// 驱动一次协议栈 tick + 数据处理。
    /// 外部驱动线程（GUI）应对多个实例顺序调用本方法，
    /// 以避免 ATCP 库全局 FFT plan 等非线程安全状态在多实例并发时崩溃。
    /// </summary>
    public void TickOnce()
    {
        if (_inst == IntPtr.Zero) return;
        try { _lib.Tick(_inst); }
        catch (Exception ex) { Log($"[{Role}] atcp_tick 异常: {ex.Message}"); }

        var state = _lib.GetState(_inst);
        if (state != _prevState)
        {
            Log($"[{Role}] 状态: {_prevState} → {state}");
            _prevState = state;
        }

        if (state == AtcpState.Connected)
        {
            try { OnConnectedTick(_inst); }
            catch (Exception ex) { Log($"[{Role}] 数据处理异常: {ex.Message}"); }
        }
    }

    /* ===== 供子类实现/使用的方法 ===== */

    protected abstract int DoConnect(IntPtr inst);
    protected abstract void OnConnectedTick(IntPtr inst);

    protected int Recv(byte[] buf, out int received)
    {
        int rc = _lib.Recv(_inst, buf, (nuint)buf.Length, out nuint got);
        received = (int)got;
        if ((AtcpStatus)rc == AtcpStatus.Ok && received > 0)
            Interlocked.Add(ref _rxBytesTotal, received);
        return rc;
    }

    protected void CountReceivedApp() => Interlocked.Increment(ref _appReceived);
    protected void CountSentApp() => Interlocked.Increment(ref _appSent);

    /// <summary>PRBS/压力测试：发送一帧确定性载荷（ErrBusy 时保留待发以保证 seq 连续）。</summary>
    protected void PrbsSend(IntPtr inst)
    {
        _prbsPending ??= _prbs.BuildFrame();
        int rc = _lib.Send(inst, _prbsPending, (nuint)_prbsPending.Length);
        if ((AtcpStatus)rc == AtcpStatus.Ok) { CountSentApp(); _prbsPending = null; }
    }

    /// <summary>PRBS/压力测试：接收并逐比特校验（统计交付 BER / 丢帧）。</summary>
    protected void PrbsRecvCheck(IntPtr inst)
    {
        int r = Recv(_prbsRecvBuf, out int received);
        if ((AtcpStatus)r == AtcpStatus.Ok && received > 0)
        {
            CountReceivedApp();
            _prbs.Feed(_prbsRecvBuf, received);
        }
    }

    /// <summary>获取遥测快照（GUI 线程调用）。</summary>
    public RoleSnapshot GetSnapshot()
    {
        AtcpState state = _inst != IntPtr.Zero ? _lib.GetState(_inst) : AtcpState.Idle;
        AtcpStats stats = _inst != IntPtr.Zero ? _lib.GetStats(_inst) : default;
        int lq = _inst != IntPtr.Zero ? _lib.GetLinkQuality(_inst) : 0;
        var ts = _transport?.GetSnapshot() ?? default;

        long rxBytes = Interlocked.Read(ref _rxBytesTotal);
        var now = DateTime.UtcNow;
        double dt = (now - _lastGpTime).TotalSeconds;
        if (dt >= 0.5)
        {
            _goodputBps = (rxBytes - _lastGpBytes) * 8.0 / dt;
            _lastGpBytes = rxBytes;
            _lastGpTime = now;
        }

        return new RoleSnapshot(Role, state, lq, stats,
            Interlocked.Read(ref _appSent), Interlocked.Read(ref _appReceived),
            ts.TxRms, ts.RxRms, _goodputBps,
            IsPrbsLike, _prbs.Snapshot());
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(800);
        _thread = null;
        if (_inst != IntPtr.Zero)
        {
            try { _lib.Disconnect(_inst); } catch { /* ignore */ }
            try { _lib.Destroy(_inst); } catch { /* ignore */ }
            _inst = IntPtr.Zero;
        }
        _transport?.Dispose();
        _transport = null;
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}

/// <summary>上位机引擎（主动端：atcp_connect）。</summary>
public sealed class UpperEngine : RoleEngine
{
    public override char Role => 'U';
    protected override string ConnectVerb => "atcp_connect";

    private DateTime _lastSend = DateTime.MinValue;
    private int _textSeq;
    private readonly byte[] _recvBuf = new byte[4096];

    public UpperEngine(AtcpLib lib, AtcpConfig config, RoleMode mode, string host = "127.0.0.1",
        int prbsOrder = 15, int prbsPayload = 64)
        : base(lib, config, mode, host, prbsOrder, prbsPayload) { }

    protected override int DoConnect(IntPtr inst) => _lib.Connect(inst);

    protected override void OnConnectedTick(IntPtr inst)
    {
        // PRBS(单向下行) 与 Stress(双向) 上位机行为一致：持续发送 + 校验接收。
        if (IsPrbsLike)
        {
            PrbsSend(inst);
            PrbsRecvCheck(inst);
            return;
        }

        // --- 文本模式：发送 ---
        if ((DateTime.UtcNow - _lastSend).TotalMilliseconds >= 10)
        {
            string msg = $"[Upper→Lower #{_textSeq}] Hello MCU! {DateTime.Now:HH:mm:ss.fff}";
            byte[] data = Encoding.UTF8.GetBytes(msg);
            int rc = _lib.Send(inst, data, (nuint)data.Length);
            if ((AtcpStatus)rc == AtcpStatus.Ok)
            {
                _textSeq++; CountSentApp();
                _lastSend = DateTime.UtcNow;
                Log($"[U] 发送 #{_textSeq}: {msg}");
            }
            else if ((AtcpStatus)rc != AtcpStatus.ErrBusy)
            {
                _lastSend = DateTime.UtcNow;
            }
        }

        // --- 文本模式：接收 ---
        int r = Recv(_recvBuf, out int received);
        if ((AtcpStatus)r == AtcpStatus.Ok && received > 0)
        {
            CountReceivedApp();
            Log($"[U] 收到: {Encoding.UTF8.GetString(_recvBuf, 0, received)}");
        }
    }
}

/// <summary>下位机引擎（被动端：atcp_accept）。</summary>
public sealed class LowerEngine : RoleEngine
{
    public override char Role => 'L';
    protected override string ConnectVerb => "atcp_accept";

    private readonly byte[] _recvBuf = new byte[4096];

    public LowerEngine(AtcpLib lib, AtcpConfig config, RoleMode mode, string host = "127.0.0.1",
        int prbsOrder = 15, int prbsPayload = 64)
        : base(lib, config, mode, host, prbsOrder, prbsPayload) { }

    protected override int DoConnect(IntPtr inst) => _lib.Accept(inst);

    protected override void OnConnectedTick(IntPtr inst)
    {
        // 双向压力：下位机也持续发送 PRBS（上行 QPSK），并校验下行接收 → 两个方向各自统计 BER。
        if (Mode == RoleMode.Stress)
        {
            PrbsSend(inst);
            PrbsRecvCheck(inst);
            return;
        }

        // 单向下行测试：仅校验下行 PRBS（不回显）。
        // 保持上行 9003 仅承载 ACK（轻载），使下行 ARQ 窗口持续推进，
        // 同时洁净地隔离出下行信道性能（供 SNR 扫描测量）。
        if (Mode == RoleMode.Prbs)
        {
            PrbsRecvCheck(inst);
            return;
        }

        // --- 文本回显 ---
        int r = Recv(_recvBuf, out int received);
        if ((AtcpStatus)r == AtcpStatus.Ok && received > 0)
        {
            CountReceivedApp();
            string recvMsg = Encoding.UTF8.GetString(_recvBuf, 0, received);
            Log($"[L] 收到: {recvMsg}");
            byte[] echo = Encoding.UTF8.GetBytes($"[Echo] {recvMsg}");
            int rc = _lib.Send(inst, echo, (nuint)echo.Length);
            if ((AtcpStatus)rc == AtcpStatus.Ok) CountSentApp();
        }
    }
}
