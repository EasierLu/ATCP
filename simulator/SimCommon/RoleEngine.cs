/*
 * RoleEngine.cs - 上位机/下位机可复用引擎（进程内内存信道版）
 *
 * 将上/下位机主逻辑抽象为可复用引擎：
 *   - 封装 InMemoryAudioTransport(内存信道) + ATCP 实例 + tick 循环
 *   - 暴露线程安全遥测快照(RoleSnapshot)供 GUI 绑定
 *   - 双向文件和文本随时可发，后台流量可在自动回显、单向 PRBS、双向压力和空闲之间切换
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

/// <summary>后台流量。保留 File 供旧调用方使用，所有档位均可收发文件和文本。</summary>
public enum RoleMode { Text = 0, Prbs = 1, Stress = 2, Interactive = 3, File = Interactive }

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
    public long PrbsPayloadReceived { get; init; }
}

/// <summary>上/下位机引擎基类。</summary>
public abstract class RoleEngine : IDisposable
{
    protected readonly AtcpLib _lib;
    protected readonly AtcpConfig _config;
    protected readonly InMemoryChannel _channel;
    public RoleMode Mode { get; private set; }
    public SimulatorOutbox Outbox { get; internal init; } = new(trackReceipts: false);
    internal SimulatorOutbox? PeerOutbox { get; init; }
    internal Action<TextReceipt>? TextReceived { get; init; }
    private int PayloadBytes { get; set; }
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
    private long _prbsPayloadReceived;

    // 吞吐（goodput）计算
    private long _lastGpBytes;
    private long _lastGpTime;
    private double _goodputBps;

    private readonly SimFrame _decoder;
    private readonly byte[] _receive = new byte[4096];
    private readonly byte[] _prbsFrame = new byte[SimFrame.MaxBytes];
    private bool _prbsPending;
    private int _prbsLength;
    private readonly Queue<byte[]> _echoes = new();
    private byte[]? _message;
    private uint _textSeq;
    private long _nextAutoText;

    public const int FileQueueLimit = 8;
    private readonly FileTxState _fileTx = new();
    private readonly FileRxState _fileRx = new();
    private TransferTicket? _ticket;
    private uint _rxId, _rejectedRxId;
    private readonly byte[] _fileSendBuf = new byte[SimFrame.FileChunk];
    private int _pendingBytes;
    private long _fileSubmitted;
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
        PayloadBytes = _prbs.PayloadBytes;
        _decoder = new SimFrame(ReceiveRecord);
        _fileRx.FileCompleted += SaveReceivedFile;
    }

    // 仅在两端 tick 之间调整。尚未提交的 PRBS 帧未推进序号，可以按新净荷重建。
    internal void SetTraffic(RoleMode mode, int payloadBytes)
    {
        if (Mode == mode && PayloadBytes == payloadBytes) return;
        Mode = mode;
        PayloadBytes = payloadBytes;
        _prbsPending = false;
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
        _lastGpBytes = _rxBytesTotal = _prbsPayloadReceived = _appSent = _appReceived = 0;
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
        Outbox.Open();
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
                if (_ticket != null || _fileRx.Active)
                    Log($"[{Role}] 连接中断，已取消未完成的文件传输，恢复后请重新发送。");
                ClearApplicationSession();
            }
            _prevState = state;
            _sessionId = diagnostics.SessionId;
        }

        if (state == AtcpState.Connected)
        {
            try { PumpApplication(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or
                                       UnauthorizedAccessException or DecoderFallbackException)
            {
                Log($"[{Role}] 应用流中止，将重建会话。{ex.Message}");
                ClearApplicationSession();
                _lib.Disconnect(_inst);
                DoConnect(_inst);
                state = _prevState = _lib.GetState(_inst);
                diagnostics = _lib.GetDiagnostics(_inst);
                _sessionId = diagnostics.SessionId;
            }
        }
        PublishSnapshot(state, diagnostics);
    }

    protected abstract int DoConnect(IntPtr inst);

    // 所有记录共用一条有序流。先收后发，优先处理短消息和文件，再用剩余带宽生成测试流量。
    private void PumpApplication()
    {
        while (_echoes.Count < 16)
        {
            var status = (AtcpStatus)_lib.Recv(_inst, _receive, (nuint)_receive.Length, out nuint n);
            if (status == AtcpStatus.ErrBufferEmpty) break;
            if (status != AtcpStatus.Ok) throw new IOException($"读取应用流失败 ({status})");
            if (n == 0) break;
            _rxBytesTotal += (long)n;
            _prbsPayloadReceived += _decoder.Feed(_receive.AsSpan(0, (int)n));
        }

        if (_message == null)
        {
            if (_echoes.TryDequeue(out var reply)) _message = reply;
            else if (Outbox.TakeText() is { } text) _message = MakeMessage(RecordKind.Text, ++_textSeq, text);
        }
        if (_message != null)
        {
            if (Send(_message, _message.Length))
            {
                _appSent++;
                _message = null;
            }
            return;
        }

        if (_ticket == null && Outbox.TakeFile() is { } request) StartFile(request);
        if (_ticket != null && PumpFile(_ticket)) return;

        if (Mode == RoleMode.Stress || (Mode == RoleMode.Prbs && Role == 'U'))
        {
            if (!_prbsPending)
            {
                _prbsLength = SimFrame.HeaderBytes + PayloadBytes;
                _prbs.PrepareFrame(_prbsFrame.AsSpan(0, _prbsLength));
                _prbsPending = true;
            }
            if (Send(_prbsFrame, _prbsLength))
            {
                _prbs.Submitted();
                _prbsPending = false;
                _appSent++;
            }
        }
        else if (Role == 'U' && Mode == RoleMode.Text && _channel.TimeMs >= _nextAutoText)
        {
            _nextAutoText = _channel.TimeMs + 1000;
            _message = MakeMessage(RecordKind.Text, ++_textSeq, Encoding.UTF8.GetBytes($"Hello MCU! #{_textSeq}"));
        }
    }

    private bool Send(byte[] frame, int n)
    {
        var status = (AtcpStatus)_lib.Send(_inst, frame, (nuint)n);
        if (status == AtcpStatus.ErrBusy) return false;
        if (status != AtcpStatus.Ok) throw new IOException($"提交应用记录失败 ({status})");
        return true;
    }

    private static byte[] MakeMessage(RecordKind kind, uint id, ReadOnlySpan<byte> text)
    {
        var frame = new byte[SimFrame.HeaderBytes + text.Length];
        SimFrame.WriteHeader(frame, kind, id, text.Length);
        text.CopyTo(frame.AsSpan(SimFrame.HeaderBytes));
        return frame;
    }

    private void ReceiveRecord(RecordKind kind, uint id, ReadOnlySpan<byte> frame)
    {
        var payload = frame[SimFrame.HeaderBytes..];
        switch (kind)
        {
            case RecordKind.Prbs:
                _prbs.AcceptRecord(id, payload);
                _appReceived++;
                break;
            case RecordKind.Text:
            case RecordKind.Echo:
                string text = FileFrame.Utf8.GetString(payload);
                bool echo = kind == RecordKind.Echo;
                if (!echo) _echoes.Enqueue(MakeMessage(RecordKind.Echo, id, payload));
                _appReceived++;
                TextReceived?.Invoke(new(Role, text, echo));
                Log($"[{Role}] {(echo ? "收到回显" : "收到文本")} {text}");
                break;
            case RecordKind.FileData:
                if (id == _rejectedRxId) break;
                if (_fileRx.Active && id != _rxId)
                    throw new InvalidDataException("上一个文件尚未结束，收到了另一文件的数据。");
                _rxId = id;
                _fileRx.SaveDirectory = FileSaveDir;
                long received = _fileRx.Active ? _fileRx.Received : 0;
                try { _fileRx.Feed(payload); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                           InvalidDataException or DecoderFallbackException)
                {
                    // 记录间有明确边界，单文件写盘失败无需中断反向传输或重建链路。
                    _rejectedRxId = id;
                    PeerOutbox?.ReportReceipt(id, received, "", $"接收失败，{ex.Message}");
                    Log($"[{Role}] 接收文件失败，{ex.Message}");
                    break;
                }
                if (!_fileRx.Complete) PeerOutbox?.ReportReceipt(id, _fileRx.Received);
                break;
            case RecordKind.FileCancel:
                if (_rxId == id && _fileRx.Active)
                {
                    _fileRx.ClearCurrent();
                    _fileRxSavedPath = "";
                }
                PeerOutbox?.ReportCancellation(id);
                break;
        }
    }

    public void SendFile(byte[] bytes, string name)
    {
        FileQueueResult result = TrySendFile(bytes, name);
        if (result != FileQueueResult.Queued)
            throw new InvalidOperationException($"文件未入队 {name} ({result})");
    }

    public FileQueueResult TrySendFile(byte[] bytes, string name) => Outbox.TrySendFile(bytes, name, out _);
    public FileQueueResult TrySendFile(string path) => Outbox.TrySendFile(path, out _);

    private void StartFile(SimulatorOutbox.Request request)
    {
        var ticket = request.Ticket;
        try
        {
            Stream source = request.Bytes != null
                ? new MemoryStream(request.Bytes, writable: false)
                : new FileStream(request.Path!, FileMode.Open, FileAccess.Read, FileShare.Read,
                                 65536, FileOptions.SequentialScan);
            _fileTx.Begin(ticket.Name, source);
            _ticket = ticket;
            _fileSubmitted = 0;
            Log($"[{Role}] 开始发送 {ticket.Name} ({_fileTx.FileLength} 字节)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Outbox.Finish(ticket, TransferStage.Failed, ex.Message);
            Log($"[{Role}] 无法打开文件 {ticket.Name}，已跳过。{ex.Message}");
        }
    }

    // 返回 true 表示本轮占用发送槽。忙时保存原分块，下一轮重试，不回退或重复读取源文件。
    private bool PumpFile(TransferTicket ticket)
    {
        var progress = ticket.Progress;
        if (progress.Paused) return false;
        if (progress.Stage is TransferStage.Cancelling or TransferStage.Failed)
        {
            // 已提交的数据可能仍在途。让对端先处理取消记录并清理临时文件，再把任务置为结束。
            if (progress.Stage == TransferStage.Cancelling && _fileSubmitted > 0)
            {
                SimFrame.WriteHeader(_fileSendBuf, RecordKind.FileCancel, ticket.Id, 0);
                if (!Send(_fileSendBuf, SimFrame.HeaderBytes)) return true;
            }
            if (progress.Stage == TransferStage.Cancelling)
            {
                if (_fileSubmitted == 0 || PeerOutbox == null) Outbox.FinishCancellation(ticket);
                if (progress.Error.Length == 0) Log($"[{Role}] 取消发送 {ticket.Name}");
            }
            _fileTx.ClearCurrent();
            _pendingBytes = 0;
            _fileSubmitted = 0;
            _ticket = null;
            return true;
        }

        try
        {
            if (_fileTx.Hashing)
            {
                _fileTx.HashStep();
                ticket.Hashed(_fileTx.HashedBytes, _fileTx.FileLength);
                if (_fileTx.Hashing) return true;
            }
            if (_pendingBytes == 0)
            {
                int n = _fileTx.ReadChunk(_fileSendBuf.AsSpan(SimFrame.HeaderBytes));
                SimFrame.WriteHeader(_fileSendBuf, RecordKind.FileData, ticket.Id, n);
                _pendingBytes = n + SimFrame.HeaderBytes;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ticket.Cancel($"读取源文件失败，{ex.Message}");
            Log($"[{Role}] 读取 {ticket.Name} 失败，{ex.Message}");
            return true;
        }
        lock (ticket.SubmissionGate)
        {
            if (ticket.Progress is { Paused: true } or { Stage: TransferStage.Cancelling }) return true;
            if (!Send(_fileSendBuf, _pendingBytes)) return true;
            _fileSubmitted = _fileTx.PayloadSent;
            ticket.Submitted(_fileSubmitted, !_fileTx.Active);
            _pendingBytes = 0;
            if (!_fileTx.Active)
            {
                _appSent++;
                _ticket = null;
            }
        }
        return true;
    }

    private void ClearApplicationSession()
    {
        _decoder.Reset();
        _prbsPending = false;
        _message = null;
        _echoes.Clear();
        _nextAutoText = 0;
        _pendingBytes = 0;
        _fileSubmitted = 0;
        _ticket?.Finish(TransferStage.Interrupted, "会话中断，请重新发送");
        _ticket = null;
        Outbox.EndSession();
        _fileTx.ClearCurrent();
        _fileRx.ClearCurrent();
        _fileRxSavedPath = "";
        _rxId = _rejectedRxId = 0;
    }

    private void SaveReceivedFile()
    {
        _fileRxSavedPath = "";
        string error = "";
        if (!_fileRx.Verified) error = "SHA-256 校验失败";
        else
        {
            try
            {
                string safe = MakeSafeName(_fileRx.Name);
                _fileRxSavedPath = _fileRx.Commit($"recv_{Role}_{safe}");
                _appReceived++;
                Log($"[{Role}] 校验通过并保存 {_fileRx.Name} ({_fileRx.FileLength} 字节) → {_fileRxSavedPath}");
            }
            catch (Exception ex) { error = $"保存失败，{ex.Message}"; }
        }
        if (error.Length > 0) Log($"[{Role}] {_fileRx.Name} {error}");
        PeerOutbox?.ReportReceipt(_rxId, _fileRx.Received, _fileRxSavedPath, error);
    }

    private static string MakeSafeName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.TrimEnd(' ', '.');
        if (name.Length > 160)
        {
            string ext = Path.GetExtension(name);
            if (ext.Length > 32) ext = "";
            int length = 160 - ext.Length;
            if (char.IsHighSurrogate(name[length - 1])) length--;
            name = name[..length].TrimEnd(' ', '.') + ext;
        }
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
            Diagnostics = diagnostics, TimeMs = now, ReceivedBytes = rxBytes,
            PrbsPayloadReceived = _prbsPayloadReceived
        };
        var file = new FileTransferSnapshot(
            _ticket != null, _fileTx.Name, _fileTx.FileLength, _fileSubmitted,
            _fileRx.Active, _fileRx.Name, _fileRx.FileLength, _fileRx.Received,
            _fileRx.Complete, _fileRx.Verified, _fileRx.Complete ? _fileRxSavedPath : "", _fileRx.CompletedCount)
        { Queued = Outbox.WaitingCount, Hashing = _fileTx.Hashing };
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
        Outbox.Close();
        ClearApplicationSession();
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

    public UpperEngine(AtcpLib lib, AtcpConfig config, RoleMode mode, InMemoryChannel channel,
        int prbsOrder = 15, int prbsPayload = 64)
        : base(lib, config, mode, channel, prbsOrder, prbsPayload) { }

    protected override int DoConnect(IntPtr inst) => _lib.Connect(inst);
}

/// <summary>下位机引擎（被动端：atcp_accept）。</summary>
public sealed class LowerEngine : RoleEngine
{
    public override char Role => 'L';
    protected override string ConnectVerb => "atcp_accept";

    public LowerEngine(AtcpLib lib, AtcpConfig config, RoleMode mode, InMemoryChannel channel,
        int prbsOrder = 15, int prbsPayload = 64)
        : base(lib, config, mode, channel, prbsOrder, prbsPayload) { }

    protected override int DoConnect(IntPtr inst) => _lib.Accept(inst);
}
