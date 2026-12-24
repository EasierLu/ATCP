using System.Text;

namespace SimCommon;

public enum TransferStage { Queued, Hashing, Sending, Submitted, Cancelling, Cancelled, Completed, Interrupted, Failed }

/// <summary>单文件的双端进度。Submitted 只代表本地提交，Completed 必须由对端校验落盘触发。</summary>
public readonly record struct TransferProgress(TransferStage Stage, long Total, long Hashed = 0,
    long Submitted = 0, long Received = 0, bool Paused = false, string SavedPath = "", string Error = "")
{
    public bool Finished => Stage is TransferStage.Completed or TransferStage.Cancelled
        or TransferStage.Interrupted or TransferStage.Failed;
    public bool CanPause => Stage is TransferStage.Hashing or TransferStage.Sending;
    public bool CanCancel => Stage == TransferStage.Queued || CanPause;
}

/// <summary>UI 可保留句柄查看结果，不持有文件内容或流。只有仿真线程读写文件和调用原生接口。</summary>
public sealed class TransferTicket
{
    private readonly object _gate = new();
    private TransferProgress _progress;
    public uint Id { get; }
    public string Name { get; }

    internal TransferTicket(uint id, string name, long size)
    {
        Id = id;
        Name = name;
        _progress = new(TransferStage.Queued, size);
    }

    public TransferProgress Progress { get { lock (_gate) return _progress; } }

    public bool SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (!_progress.CanPause) return false;
            _progress = _progress with { Paused = paused };
            return true;
        }
    }

    public bool Cancel() => Cancel("");

    // 读取源文件失败也需要结束接收端已开始的临时文件。
    internal bool Cancel(string error)
    {
        lock (_gate)
        {
            if (!_progress.CanCancel) return false;
            var stage = _progress.Stage == TransferStage.Queued ? TransferStage.Cancelled : TransferStage.Cancelling;
            _progress = _progress with { Stage = stage, Paused = false, Error = error };
            return true;
        }
    }

    internal bool Begin()
    {
        lock (_gate)
        {
            if (_progress.Stage != TransferStage.Queued) return false;
            _progress = _progress with { Stage = TransferStage.Hashing };
            return true;
        }
    }

    internal void Hashed(long bytes, long total)
    {
        lock (_gate)
        {
            if (_progress.Stage == TransferStage.Cancelling) return;
            _progress = _progress with { Total = total, Hashed = bytes,
                Stage = bytes == total ? TransferStage.Sending : TransferStage.Hashing };
        }
    }

    // 仿真线程在同一把锁内检查暂停和取消、调用非阻塞的 atcp_send 并更新提交位置。
    internal object SubmissionGate => _gate;

    internal void Submitted(long bytes, bool final)
        => _progress = _progress with { Submitted = bytes,
            Stage = final ? TransferStage.Submitted : TransferStage.Sending };

    internal void ReportReceipt(long received, string? savedPath, string error)
    {
        lock (_gate)
        {
            var stage = savedPath == null ? _progress.Stage :
                savedPath.Length == 0 ? TransferStage.Failed : TransferStage.Completed;
            _progress = _progress with { Received = received, Stage = stage, SavedPath = savedPath ?? "",
                Paused = savedPath == null && _progress.Paused, Error = savedPath == null ? _progress.Error : error };
        }
    }

    internal void Finish(TransferStage stage, string error = "")
    {
        lock (_gate)
        {
            if (!_progress.Finished)
                _progress = _progress with { Stage = stage, Error = error, Paused = false };
        }
    }
}

public readonly record struct TextReceipt(char Receiver, string Text, bool IsEcho);

/// <summary>一个方向的有界发送队列。启动即接受请求，握手完成才开始出队。</summary>
public sealed class SimulatorOutbox
{
    internal readonly record struct Request(TransferTicket Ticket, byte[]? Bytes, string? Path);
    private readonly object _gate = new();
    private readonly List<Request> _waiting = new();
    private readonly Queue<byte[]> _texts = new();
    // 仅仿真线程访问，两个端点用记录 ID 汇报接收进度。此表不参与传输。
    private readonly Dictionary<uint, TransferTicket> _inFlight = new();
    private readonly bool _trackReceipts;
    private uint _nextId;
    private int _queuedBytes;
    private bool _open;

    internal SimulatorOutbox(bool trackReceipts) => _trackReceipts = trackReceipts;
    internal void Open() { lock (_gate) _open = true; }
    public int WaitingCount { get { lock (_gate) { PruneCancelled(); return _waiting.Count; } } }
    public const int MaxTextBytes = SimFrame.TextLimit;

    public bool TrySendText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextBytes) return false;
        lock (_gate)
        {
            if (!_open || _texts.Count >= 16) return false;
            try
            {
                if (FileFrame.Utf8.GetByteCount(text) > MaxTextBytes) return false;
                _texts.Enqueue(FileFrame.Utf8.GetBytes(text));
                return true;
            }
            catch (EncoderFallbackException) { return false; }
        }
    }

    internal byte[]? TakeText()
    {
        lock (_gate) return _texts.TryDequeue(out var bytes) ? bytes : null;
    }

    public FileQueueResult TrySendFile(string path, out TransferTicket? ticket)
    {
        ticket = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return FileQueueResult.Unavailable;
            return Enqueue(info.Name, info.Length, null, info.FullName, out ticket);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return FileQueueResult.Unavailable;
        }
    }

    public FileQueueResult TrySendFile(byte[] bytes, string name, out TransferTicket? ticket)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return Enqueue(name, bytes.Length, bytes, null, out ticket);
    }

    private FileQueueResult Enqueue(string name, long size, byte[]? bytes, string? path, out TransferTicket? ticket)
    {
        ticket = null;
        if (!FileFrame.ValidName(name)) return FileQueueResult.InvalidName;
        if (size > uint.MaxValue || bytes?.Length > FileFrame.MemoryLimit) return FileQueueResult.TooLarge;
        lock (_gate)
        {
            if (!_open) return FileQueueResult.NotRunning;
            PruneCancelled();
            if (_waiting.Count >= RoleEngine.FileQueueLimit || bytes?.Length > FileFrame.MemoryLimit - _queuedBytes)
                return FileQueueResult.Full;
            if (++_nextId == 0) _nextId++;
            ticket = new(_nextId, name, size);
            _waiting.Add(new(ticket, (byte[]?)bytes?.Clone(), path));
            _queuedBytes += bytes?.Length ?? 0;
            return FileQueueResult.Queued;
        }
    }

    private void PruneCancelled()
    {
        for (int i = _waiting.Count - 1; i >= 0; i--)
        {
            if (_waiting[i].Ticket.Progress.Stage != TransferStage.Cancelled) continue;
            _queuedBytes -= _waiting[i].Bytes?.Length ?? 0;
            _waiting.RemoveAt(i);
        }
    }

    internal Request? TakeFile()
    {
        lock (_gate)
        {
            while (_waiting.Count > 0)
            {
                var item = _waiting[0];
                _waiting.RemoveAt(0);
                _queuedBytes -= item.Bytes?.Length ?? 0;
                if (!item.Ticket.Begin()) continue;
                if (_trackReceipts) _inFlight.Add(item.Ticket.Id, item.Ticket);
                return item;
            }
            return null;
        }
    }

    internal void Finish(TransferTicket ticket, TransferStage stage, string error = "")
    {
        _inFlight.Remove(ticket.Id);
        ticket.Finish(stage, error);
    }

    internal void ReportReceipt(uint id, long received, string? savedPath = null, string error = "")
    {
        if (!_inFlight.TryGetValue(id, out var ticket)) return;
        ticket.ReportReceipt(received, savedPath, error);
        if (savedPath != null) _inFlight.Remove(id);
    }

    internal void ReportCancellation(uint id)
    {
        if (_inFlight.TryGetValue(id, out var ticket)) FinishCancellation(ticket);
    }

    internal void FinishCancellation(TransferTicket ticket)
    {
        string error = ticket.Progress.Error;
        Finish(ticket, error.Length == 0 ? TransferStage.Cancelled : TransferStage.Failed, error);
    }

    internal void EndSession()
    {
        foreach (var ticket in _inFlight.Values)
            ticket.Finish(TransferStage.Interrupted, "会话中断，请重新发送");
        _inFlight.Clear();
    }

    internal void Close()
    {
        lock (_gate)
        {
            _open = false;
            foreach (var req in _waiting) req.Ticket.Finish(TransferStage.Cancelled, "仿真已停止");
            _waiting.Clear();
            _queuedBytes = 0;
            _texts.Clear();
        }
        EndSession();
    }
}
