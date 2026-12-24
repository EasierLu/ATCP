/*
 * RoleEngine.cs - 上位机/下位机可复用引擎（进程内内存信道版）
 *
 * 将上/下位机主逻辑抽象为可复用引擎：
 *   - 封装 InMemoryAudioTransport(内存信道) + ATCP 实例 + tick 循环
 *   - 暴露线程安全遥测快照(RoleSnapshot)供 GUI 绑定
 *   - 支持 Text(文本回显) / Prbs(伪随机序列性能测试) / Stress(双向压力) / File(文件发送模拟) 四种模式
 *
 * 关键：ATCP 库为“单实例/单进程 + 单线程”设计（共享 FFT 工作区 非线程安全）。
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
    PrbsSnapshot Prbs)
{
    public AtcpDiagnostics Diagnostics { get; init; }
    public long TimeMs { get; init; }
    public long ReceivedBytes { get; init; }
}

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
    private uint _sessionId;
    private int _ownerThreadId;
    private readonly object _snapshotLock = new();
    private RoleSnapshot _snapshot;
    private FileTransferSnapshot _fileSnapshot;

    protected readonly PrbsTester _prbs;

    // 应用层计数
    private long _appSent;
    private long _appReceived;
    private long _rxBytesTotal;

    // 吞吐（goodput）计算
    private long _lastGpBytes;
    private long _lastGpTime;
    private double _goodputBps;

    // PRBS / 压力测试收发状态
    private readonly byte[] _prbsFrame;
    private bool _prbsPending;
    private readonly byte[] _prbsRecvBuf = new byte[4096];

    // ===== 文件发送模拟状态 =====
    private const int FileChunk = 2048;
    private readonly object _fileLock = new();
    private readonly record struct FileRequest(string Name, byte[]? Bytes, string? Path);
    public const int FileQueueLimit = 8;
    private readonly Queue<FileRequest> _requests = new();
    private int _queuedBytes;
    private bool _acceptFiles;
    private readonly FileTxState _fileTx = new();
    private readonly FileRxState _fileRx = new();
    private readonly byte[] _fileSendBuf = new byte[FileChunk];
    private int _pendingBytes;
    private readonly byte[] _fileRecvBuf = new byte[4096];
    private string _fileRxSavedPath = "";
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
        _prbsFrame = new byte[_prbs.FrameSize];
        _fileRx.FileCompleted += SaveReceivedFile;
    }

    protected void Log(string m) => (Logger ?? Console.WriteLine).Invoke(m);

    /// <summary>
    /// 创建 ATCP 实例并完成预热（不启动内部线程）。
    /// 用于外部单线程驱动（GUI 进程内编排）：多实例必须由同一线程驱动，
    /// 因为 ATCP 库的共享 FFT 工作区 非线程安全。
    /// </summary>
    public void Prepare()
    {
        if (_inst != IntPtr.Zero) throw new InvalidOperationException("引擎已初始化。");
        _ownerThreadId = Environment.CurrentManagedThreadId;
        _lastGpTime = _channel.TimeMs;
        _lastGpBytes = _rxBytesTotal = _appSent = _appReceived = 0;
        _goodputBps = 0;
        _prbs.Reset();
        _prbsPending = false;
        _transport = new InMemoryAudioTransport(_channel, Role) { Logger = Logger };
        var cfg = _config;
        _platform = _transport.CreatePlatform();
        // PC 端使用差分声卡，MCU 端使用单声道 DAC。
        cfg.TxChannels = Role == 'L' ? 1 : 2;
        var validation = _lib.Validate(ref cfg);
        if (validation != AtcpStatus.Ok)
            throw new ArgumentException($"[{Role}] 原生配置校验失败 ({validation})");
        nuint bytes = _lib.MemoryRequired(ref cfg);
        _inst = _lib.CreateWithConfig(ref cfg, ref _platform);
        if (_inst == IntPtr.Zero)
            throw new InvalidOperationException($"[{Role}] ATCP 初始化失败，实例需要 {bytes} 字节，请检查分配器和平台回调。");
        if (_lib.GetDiagnostics(_inst).InstanceBytes != bytes)
            throw new InvalidOperationException($"[{Role}] 实例大小与创建前查询不一致。");

        _transport.SetAudioBufSize(_lib.GetAudioBufSize(_inst));

        int rc = DoConnect(_inst);
        Log($"[{Role}] {ConnectVerb} → {(AtcpStatus)rc}");
        if (rc != 0) throw new InvalidOperationException($"{ConnectVerb}: {(AtcpStatus)rc}");
        TickOnce();
        lock (_fileLock) _acceptFiles = Mode == RoleMode.File;
    }

    /// <summary>自驱动启动（内部线程）。适用于独立单实例场景。</summary>
    public void Start()
    {
        if (_thread != null || _inst != IntPtr.Zero) throw new InvalidOperationException("引擎已启动。");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running = true;
        _thread = new Thread(() => SelfLoop(ready)) { IsBackground = true, Name = $"Engine-{Role}" };
        _thread.Start();
        ready.Task.GetAwaiter().GetResult();
    }

    private void SelfLoop(TaskCompletionSource ready)
    {
        try
        {
            Prepare();
            ready.SetResult();
            while (_running)
            {
                TickOnce();
                Thread.Sleep(12);
            }
        }
        catch (Exception ex)
        {
            if (!ready.TrySetException(ex)) Log($"[{Role}] 引擎异常: {ex.Message}");
        }
        finally
        {
            _running = false;
            ReleaseInstance();
        }
    }

    private void CheckOwner()
    {
        if (_ownerThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("必须由创建实例的线程调用原生库。");
    }

    /// <summary>
    /// 驱动一次协议栈 tick + 数据处理。外部驱动线程（GUI）应对上/下位机顺序调用本方法，
    /// 以避免 ATCP 库全局状态在多实例并发时崩溃。
    /// </summary>
    public void TickOnce()
    {
        if (_inst == IntPtr.Zero) return;
        CheckOwner();
        var result = (AtcpStatus)_lib.Tick(_inst);
        if (result != AtcpStatus.Ok) Log($"[{Role}] atcp_tick → {result}");

        var state = _lib.GetState(_inst);
        var diagnostics = _lib.GetDiagnostics(_inst);
        if (state != _prevState || _sessionId != diagnostics.SessionId)
        {
            Log($"[{Role}] {_prevState} → {state}，会话 {diagnostics.SessionId:X8}");
            if (_prevState == AtcpState.Connected)
            {
                _prbs.DiscardPartial();
                _prbsPending = false;
                OnSessionEnded();
            }
            if (Mode == RoleMode.File && _prevState == AtcpState.Connected)
            {
                // 原生层重连时清空 ARQ 窗口。取块偏移不能作为对端已收到的偏移。
                if (_fileTx.Active || _pendingBytes > 0 || _fileRx.Active)
                    Log($"[{Role}] 连接中断，已取消未完成的文件传输，恢复后请重新发送。");
                ClearFileSession();
            }
            _prevState = state;
            _sessionId = diagnostics.SessionId;
        }

        if (state == AtcpState.Connected)
        {
            try { OnConnectedTick(_inst); }
            catch (Exception ex) { Log($"[{Role}] 数据处理异常: {ex.Message}"); }
        }
        PublishSnapshot(state, diagnostics);
    }

    /* ===== 供子类实现/使用的方法 ===== */

    protected abstract int DoConnect(IntPtr inst);
    protected abstract void OnConnectedTick(IntPtr inst);
    protected virtual void OnSessionEnded() { }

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
        if (!_prbsPending)
        {
            _prbs.PrepareFrame(_prbsFrame);
            _prbsPending = true;
        }
        var rc = (AtcpStatus)_lib.Send(inst, _prbsFrame, (nuint)_prbsFrame.Length);
        if (rc == AtcpStatus.Ok)
        {
            _prbs.Submitted();
            CountSentApp();
            _prbsPending = false;
        }
        else if (rc != AtcpStatus.ErrBusy) throw new IOException($"PRBS 提交失败 ({rc})");
    }

    /// <summary>PRBS/压力测试：接收并逐比特校验（统计交付 BER / 丢帧）。</summary>
    protected void PrbsRecvCheck(IntPtr inst)
    {
        while ((AtcpStatus)Recv(_prbsRecvBuf, out int received) == AtcpStatus.Ok && received > 0)
        {
            int complete = _prbs.FeedAndCount(_prbsRecvBuf.AsSpan(0, received));
            Interlocked.Add(ref _appReceived, complete);
        }
    }

    /* ===== 文件发送模拟 ===== */

    /// <summary>供已有调用方使用。队列满时显式失败，GUI 可使用 TrySendFile。</summary>
    public void SendFile(byte[] bytes, string name)
    {
        FileQueueResult result = TrySendFile(bytes, name);
        if (result != FileQueueResult.Queued)
            throw new InvalidOperationException($"文件未入队 {name} ({result})");
    }

    public FileQueueResult TrySendFile(byte[] bytes, string name)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (!FileFrame.ValidName(name)) return FileQueueResult.InvalidName;
        if (bytes.Length > FileFrame.MemoryLimit) return FileQueueResult.TooLarge;
        lock (_fileLock)
        {
            if (!_acceptFiles) return FileQueueResult.NotRunning;
            if (_requests.Count >= FileQueueLimit || bytes.Length > FileFrame.MemoryLimit - _queuedBytes)
                return FileQueueResult.Full;
            _requests.Enqueue(new(name, (byte[])bytes.Clone(), null));
            _queuedBytes += bytes.Length;
        }
        return FileQueueResult.Queued;
    }

    public FileQueueResult TrySendFile(string path)
    {
        string full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!FileFrame.ValidName(info.Name)) return FileQueueResult.InvalidName;
        if (!info.Exists) return FileQueueResult.Unavailable;
        if (info.Length > uint.MaxValue) return FileQueueResult.TooLarge;
        lock (_fileLock)
        {
            if (!_acceptFiles) return FileQueueResult.NotRunning;
            if (_requests.Count >= FileQueueLimit) return FileQueueResult.Full;
            _requests.Enqueue(new(info.Name, null, full));
        }
        return FileQueueResult.Queued;
    }

    private void StartNextFile()
    {
        FileRequest request;
        lock (_fileLock)
        {
            if (!_requests.TryDequeue(out request)) return;
            _queuedBytes -= request.Bytes?.Length ?? 0;
        }
        try
        {
            Stream source = request.Bytes != null
                ? new MemoryStream(request.Bytes, writable: false)
                : new FileStream(request.Path!, FileMode.Open, FileAccess.Read, FileShare.Read,
                                 65536, FileOptions.SequentialScan);
            _fileTx.Begin(request.Name, source);
            Log($"[{Role}] 开始发送 {request.Name} ({_fileTx.FileLength} 字节)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log($"[{Role}] 无法打开文件 {request.Name}，已跳过。{ex.Message}");
        }
    }

    protected void PumpFileTransfer(IntPtr inst)
    {
        try
        {
            if (!_fileTx.Active && _pendingBytes == 0) StartNextFile();
            _fileTx.HashStep();
            if (_pendingBytes == 0) _pendingBytes = _fileTx.ReadChunk(_fileSendBuf);
            if (_pendingBytes > 0)
            {
                var result = (AtcpStatus)_lib.Send(inst, _fileSendBuf, (nuint)_pendingBytes);
                if (result == AtcpStatus.Ok)
                {
                    _pendingBytes = 0;
                    if (!_fileTx.Active) CountSentApp();
                }
                else if (result != AtcpStatus.ErrBusy)
                    throw new IOException($"文件提交失败 ({result})");
            }

            _fileRx.SaveDirectory = FileSaveDir;
            while ((AtcpStatus)Recv(_fileRecvBuf, out int got) == AtcpStatus.Ok && got > 0)
                _fileRx.Feed(_fileRecvBuf, got);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or
                                   UnauthorizedAccessException or DecoderFallbackException)
        {
            // 半个文件之后无法在原字节流内寻找可靠的头部边界。保留尚未开始的队列。
            Log($"[{Role}] 文件流中止，将重建会话。{ex.Message}");
            ClearFileSession();
            _lib.Disconnect(inst);
            DoConnect(inst);
        }
    }

    private void ClearFileSession()
    {
        _pendingBytes = 0;
        _fileTx.ClearCurrent();
        _fileRx.ClearCurrent();
        _fileRxSavedPath = "";
    }

    private void SaveReceivedFile()
    {
        _fileRxSavedPath = "";
        if (!_fileRx.Verified)
        {
            Log($"[{Role}] 文件校验失败，未保存 {_fileRx.Name}");
            return;
        }
        try
        {
            string safe = MakeSafeName(_fileRx.Name);
            _fileRxSavedPath = _fileRx.Commit($"recv_{Role}_{safe}");
            CountReceivedApp();
            Log($"[{Role}] 校验通过并保存 {_fileRx.Name} ({_fileRx.FileLength} 字节) → {_fileRxSavedPath}");
        }
        catch (Exception ex) { Log($"[{Role}] 保存接收文件失败 {ex.Message}"); }
    }

    private static string MakeSafeName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (name.Length > 160)
            name = name[..(char.IsHighSurrogate(name[159]) ? 159 : 160)];
        name = name.TrimEnd(' ', '.');
        return name.Length == 0 ? "file.bin" : name;
    }

    /// <summary>文件传输遥测快照（GUI 线程调用）。</summary>
    public FileTransferSnapshot GetFileSnapshot()
    {
        lock (_snapshotLock) return _fileSnapshot;
    }

    /// <summary>读取最近一次 tick 发布的快照，不跨线程访问原生实例或文件重组状态。</summary>
    public RoleSnapshot GetSnapshot()
    {
        lock (_snapshotLock) return _snapshot;
    }

    private void PublishSnapshot(AtcpState state, AtcpDiagnostics diagnostics)
    {
        AtcpStats stats = _lib.GetStats(_inst);
        int lq = _lib.GetLinkQuality(_inst);
        var ts = _transport?.GetSnapshot() ?? default;

        long rxBytes = Interlocked.Read(ref _rxBytesTotal);
        long now = _channel.TimeMs;
        double dt = (now - _lastGpTime) / 1000.0;
        if (dt >= 0.5)
        {
            _goodputBps = (rxBytes - _lastGpBytes) * 8.0 / dt;
            _lastGpBytes = rxBytes;
            _lastGpTime = now;
        }

        var snapshot = new RoleSnapshot(Role, state, lq, stats,
            Interlocked.Read(ref _appSent), Interlocked.Read(ref _appReceived),
            ts.TxRms, ts.RxRms, _goodputBps,
            IsPrbsLike, _prbs.Snapshot())
        {
            Diagnostics = diagnostics, TimeMs = now, ReceivedBytes = rxBytes
        };
        long submitted = Math.Max(0, _fileTx.PayloadSent - _pendingBytes);
        int queued;
        lock (_fileLock) queued = _requests.Count;
        var file = new FileTransferSnapshot(
            _fileTx.Active || _pendingBytes > 0, _fileTx.Name, _fileTx.FileLength, submitted,
            _fileRx.Active, _fileRx.Name, _fileRx.FileLength, _fileRx.Received,
            _fileRx.Complete, _fileRx.Verified, _fileRx.Complete ? _fileRxSavedPath : "", _fileRx.CompletedCount)
        { Queued = queued, Hashing = _fileTx.Hashing };
        lock (_snapshotLock)
        {
            _snapshot = snapshot;
            _fileSnapshot = file;
        }
    }

    public void Stop()
    {
        _running = false;
        var worker = _thread;
        if (worker != null)
        {
            if (worker == Thread.CurrentThread) return;
            worker.Join();
            _thread = null;
            return;
        }
        ReleaseInstance();
    }

    private void ReleaseInstance()
    {
        if (_inst != IntPtr.Zero)
        {
            CheckOwner();
            try { _lib.Disconnect(_inst); } catch { /* ignore */ }
            try { _lib.Destroy(_inst); } catch { /* ignore */ }
            _inst = IntPtr.Zero;
        }
        _transport?.Dispose();
        _transport = null;
        _prevState = AtcpState.Idle;
        _sessionId = 0;
        OnSessionEnded();
        if (Mode == RoleMode.File)
        {
            lock (_fileLock)
            {
                _acceptFiles = false;
                _requests.Clear();
                _queuedBytes = 0;
            }
            ClearFileSession();
        }
        lock (_snapshotLock)
        {
            _snapshot = _snapshot with { State = AtcpState.Idle };
            _fileSnapshot = default;
        }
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

    private long _lastSend = -10;
    private int _textSeq;
    private readonly byte[] _recvBuf = new byte[4096];

    public UpperEngine(AtcpLib lib, AtcpConfig config, RoleMode mode, InMemoryChannel channel,
        int prbsOrder = 15, int prbsPayload = 64)
        : base(lib, config, mode, channel, prbsOrder, prbsPayload) { }

    protected override int DoConnect(IntPtr inst) => _lib.Connect(inst);
    protected override void OnSessionEnded() => _lastSend = -10;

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
        if (_channel.TimeMs - _lastSend >= 10)
        {
            string msg = $"[Upper→Lower #{_textSeq}] Hello MCU! {DateTime.Now:HH:mm:ss.fff}";
            byte[] data = Encoding.UTF8.GetBytes(msg);
            int rc = _lib.Send(inst, data, (nuint)data.Length);
            if ((AtcpStatus)rc == AtcpStatus.Ok)
            {
                _textSeq++; CountSentApp();
                _lastSend = _channel.TimeMs;
                Log($"[U] 发送 #{_textSeq}: {msg}");
            }
            else if ((AtcpStatus)rc != AtcpStatus.ErrBusy)
            {
                _lastSend = _channel.TimeMs;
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

    private byte[]? _echoPending;
    protected override void OnSessionEnded() => _echoPending = null;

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

        // 发送槽仍忙时暂缓读取，让接收窗口向对端传递背压。
        if (_echoPending == null)
        {
            int r = Recv(_recvBuf, out int received);
            if ((AtcpStatus)r != AtcpStatus.Ok || received <= 0) return;
            CountReceivedApp();
            string recvMsg = Encoding.UTF8.GetString(_recvBuf, 0, received);
            Log($"[L] 收到 {recvMsg}");
            _echoPending = Encoding.UTF8.GetBytes($"[Echo] {recvMsg}");
        }
        var rc = (AtcpStatus)_lib.Send(inst, _echoPending, (nuint)_echoPending.Length);
        if (rc == AtcpStatus.Ok)
        {
            CountSentApp();
            _echoPending = null;
        }
        else if (rc != AtcpStatus.ErrBusy) throw new IOException($"回显提交失败 ({rc})");
    }
}
