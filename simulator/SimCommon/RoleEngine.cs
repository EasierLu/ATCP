/*
 * RoleEngine.cs - 上位机/下位机可复用引擎（进程内内存信道版）
 *
 * 将上/下位机主逻辑抽象为可复用引擎：
 *   - 封装 InMemoryAudioTransport(内存信道) + ATCP 实例 + tick 循环
 *   - 暴露线程安全遥测快照(RoleSnapshot)供 GUI 绑定
 *   - 支持 Text(文本回显) / Prbs(伪随机序列性能测试) / Stress(双向压力) / File(文件发送模拟) 四种模式
 *
 * 关键：ATCP 库为“单实例/单进程 + 单线程”设计（全局 FFT plan 非线程安全）。
 *   同一进程内运行上/下位机两个实例时，必须：
 *     (1) 各自加载独立的 DLL 副本(atcp.dll / atcp2.dll)以隔离全局状态；
 *     (2) 由同一线程顺序驱动两个实例的 TickOnce()。
 *   上/下位机经共享的 InMemoryChannel 直接在内存中互联，不使用任何 socket。
 */

using System;
using System.IO;
using System.Text;
using System.Threading;

namespace SimCommon;

/// <summary>引擎工作模式。Stress = 双向压力；File = 文件发送模拟（双向可各自发送）。</summary>
public enum RoleMode { Text = 0, Prbs = 1, Stress = 2, File = 3 }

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
    protected readonly InMemoryChannel _channel;
    public RoleMode Mode { get; }
    public Action<string>? Logger { get; set; }

    protected InMemoryAudioTransport? _transport;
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

    // PRBS / 压力测试收发状态
    private byte[]? _prbsPending;
    private readonly byte[] _prbsRecvBuf = new byte[4096];

    // ===== 文件发送模拟状态 =====
    private const int FileChunk = 2048;
    private readonly object _fileLock = new();
    private (string name, byte[] bytes)? _sendRequest;
    private readonly FileTxState _fileTx = new();
    private readonly FileRxState _fileRx = new();
    private byte[]? _fileTxPending;
    private readonly byte[] _fileRecvBuf = new byte[4096];
    private int _fileRxSavedCount;
    private volatile string _fileRxSavedPath = "";
    /// <summary>接收文件保存目录（默认可执行目录下 received/）。</summary>
    public string FileSaveDir { get; set; } = Path.Combine(AppContext.BaseDirectory, "received");

    /// <summary>是否按 PRBS 逻辑收发/统计（PRBS 单向 或 Stress 双向）。</summary>
    protected bool IsPrbsLike => Mode == RoleMode.Prbs || Mode == RoleMode.Stress;

    public abstract char Role { get; }
    protected abstract string ConnectVerb { get; }

    protected RoleEngine(AtcpLib lib, AtcpConfig config, RoleMode mode, InMemoryChannel channel,
        int prbsOrder, int prbsPayload)
    {
        _lib = lib;
        _config = config;
        Mode = mode;
        _channel = channel;
        _prbs = new PrbsTester(prbsOrder, prbsPayload);
    }

    protected void Log(string m) => (Logger ?? Console.WriteLine).Invoke(m);

    /// <summary>
    /// 创建 ATCP 实例并完成预热（不启动内部线程）。
    /// 用于外部单线程驱动（GUI 进程内编排）：多实例必须由同一线程驱动，
    /// 因为 ATCP 库的全局 FFT plan 非线程安全。
    /// </summary>
    public void Prepare()
    {
        _transport = new InMemoryAudioTransport(_channel, Role) { Logger = Logger };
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

    /// <summary>自驱动启动（内部线程）。适用于独立单实例场景。</summary>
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
    /// 驱动一次协议栈 tick + 数据处理。外部驱动线程（GUI）应对上/下位机顺序调用本方法，
    /// 以避免 ATCP 库全局状态在多实例并发时崩溃。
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

    /* ===== 文件发送模拟 ===== */

    /// <summary>请求发送一个文件（GUI 线程调用；由仿真线程在空闲时开始）。</summary>
    public void SendFile(byte[] bytes, string name)
    {
        lock (_fileLock) _sendRequest = (name, bytes ?? Array.Empty<byte>());
        Log($"[{Role}] 请求发送文件: {name} ({bytes?.Length ?? 0} 字节)");
    }

    /// <summary>文件模式：泵动发送(分块) + 接收重组 + 完成后校验保存。</summary>
    protected void PumpFileTransfer(IntPtr inst)
    {
        // 空闲时接受新的发送请求
        if (!_fileTx.Active && _fileTxPending == null)
        {
            (string name, byte[] bytes)? req = null;
            lock (_fileLock) { if (_sendRequest.HasValue) { req = _sendRequest; _sendRequest = null; } }
            if (req.HasValue)
            {
                _fileTx.Begin(req.Value.name, req.Value.bytes);
                CountSentApp();
                Log($"[{Role}] 开始发送文件: {req.Value.name} ({req.Value.bytes.Length} 字节)");
            }
        }

        // 发送：分块推进（ErrBusy 时保留当前块下 tick 重试）
        _fileTxPending ??= _fileTx.NextChunk(FileChunk);
        if (_fileTxPending != null)
        {
            int rc = _lib.Send(inst, _fileTxPending, (nuint)_fileTxPending.Length);
            if ((AtcpStatus)rc == AtcpStatus.Ok) _fileTxPending = null;
        }

        // 接收：排空所有已交付字节喂给重组器
        while (true)
        {
            int r = Recv(_fileRecvBuf, out int got);
            if ((AtcpStatus)r == AtcpStatus.Ok && got > 0) _fileRx.Feed(_fileRecvBuf, got);
            else break;
        }

        // 完成: 每个已完成的传输保存并校验一次(支持连续多文件)
        if (_fileRx.CompletedCount > _fileRxSavedCount)
        {
            _fileRxSavedCount = _fileRx.CompletedCount;
            CountReceivedApp();
            try
            {
                Directory.CreateDirectory(FileSaveDir);
                string safe = MakeSafeName(_fileRx.Name);
                string path = Path.Combine(FileSaveDir, $"recv_{Role}_{safe}");
                File.WriteAllBytes(path, _fileRx.Payload ?? Array.Empty<byte>());
                _fileRxSavedPath = path;
                Log($"[{Role}] 文件接收完成: {_fileRx.Name} ({_fileRx.FileLength} 字节) " +
                    $"完整性={(_fileRx.Verified ? "一致✓" : "不一致✗")} → {path}");
            }
            catch (Exception ex) { Log($"[{Role}] 保存接收文件失败: {ex.Message}"); }
        }
    }

    private static string MakeSafeName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "file.bin";
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    /// <summary>文件传输遥测快照（GUI 线程调用）。</summary>
    public FileTransferSnapshot GetFileSnapshot() => new(
        _fileTx.Active, _fileTx.Name, _fileTx.FileLength, _fileTx.PayloadSent,
        _fileRx.Active, _fileRx.Name, _fileRx.FileLength, _fileRx.Received,
        _fileRx.Complete, _fileRx.Verified, _fileRxSavedPath, _fileRx.CompletedCount);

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

    public UpperEngine(AtcpLib lib, AtcpConfig config, RoleMode mode, InMemoryChannel channel,
        int prbsOrder = 15, int prbsPayload = 64)
        : base(lib, config, mode, channel, prbsOrder, prbsPayload) { }

    protected override int DoConnect(IntPtr inst) => _lib.Connect(inst);

    protected override void OnConnectedTick(IntPtr inst)
    {
        if (Mode == RoleMode.File) { PumpFileTransfer(inst); return; }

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

    public LowerEngine(AtcpLib lib, AtcpConfig config, RoleMode mode, InMemoryChannel channel,
        int prbsOrder = 15, int prbsPayload = 64)
        : base(lib, config, mode, channel, prbsOrder, prbsPayload) { }

    protected override int DoConnect(IntPtr inst) => _lib.Accept(inst);

    protected override void OnConnectedTick(IntPtr inst)
    {
        if (Mode == RoleMode.File) { PumpFileTransfer(inst); return; }

        // 双向压力：下位机也持续发送 PRBS（上行），并校验下行接收 → 两个方向各自统计 BER。
        if (Mode == RoleMode.Stress)
        {
            PrbsSend(inst);
            PrbsRecvCheck(inst);
            return;
        }

        // 单向下行测试：仅校验下行 PRBS（不回显），洁净隔离下行信道性能。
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
