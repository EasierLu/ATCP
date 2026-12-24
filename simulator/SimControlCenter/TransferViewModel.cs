using System.Diagnostics;
using System.IO;
using SimCommon;

namespace SimControlCenter;

/// <summary>一个文件一行。以接收端的实际字节数计算速度，提交完毕后继续等落盘结果。</summary>
public sealed class TransferViewModel : ObservableObject
{
    private readonly MainViewModel _owner;
    private readonly TransferTicket _ticket;
    private readonly long _order;
    private int _queuePosition;
    private readonly Stopwatch _elapsed = new();
    private TransferProgress _progress;
    private long _lastBytes, _lastMs;
    private double _bytesPerSecond;

    public string SourcePath { get; }
    public string Name => _ticket.Name;
    public bool Downlink { get; }
    public string Direction => Downlink ? "PC → MCU" : "MCU → PC";
    public TransferStage Stage => _progress.Stage;
    public bool Finished => _progress.Finished;
    public int Group => Finished ? 2 : Stage == TransferStage.Queued ? 1 : 0;
    public long Order => Finished ? -_order : _order;
    internal int QueuePosition
    {
        get => _queuePosition;
        set { if (SetField(ref _queuePosition, value)) OnPropertyChanged(nameof(Detail)); }
    }
    public bool Paused => _progress.Paused;
    public bool Completed => Stage == TransferStage.Completed;
    public bool HasError => Stage is TransferStage.Failed or TransferStage.Interrupted;
    public bool CanPause => _progress.CanPause;
    public bool CanCancel => _progress.CanCancel;
    public string PauseLabel => _progress.Paused ? "继续" : "暂停";
    public string RetryLabel => Completed ? "再发一次" : "重试";
    public string SavedPath => _progress.SavedPath;
    public string PathHint => Completed ? SavedPath : SourcePath;
    public string Status => _progress.Paused ? "已暂停" : Stage switch
    {
        TransferStage.Queued => "排队中",
        TransferStage.Hashing => "计算摘要",
        TransferStage.Sending => "传输中",
        TransferStage.Submitted => "等待接收",
        TransferStage.Completed => "已校验",
        TransferStage.Cancelling => "取消中",
        TransferStage.Cancelled => "已取消",
        TransferStage.Interrupted => "已中断",
        _ => "失败"
    };
    public double Percent => Completed ? 100 : _progress.Total == 0 ? 0 :
        (Stage == TransferStage.Hashing ? _progress.Hashed : _progress.Received) * 100.0 / _progress.Total;
    public double SubmittedPercent => _progress.Total == 0 ? 0 : 100.0 * _progress.Submitted / _progress.Total;
    public string PercentLabel => Stage == TransferStage.Hashing ? $"摘要 {Math.Floor(Percent)}%" : $"{Math.Floor(Percent)}%";

    public string Detail
    {
        get
        {
            var p = _progress;
            string size = FormatBytes(p.Total);
            if (p.Error.Length > 0) return p.Error;
            if (Completed) return $"{size}  ·  SHA-256 一致  ·  {Path.GetFileName(p.SavedPath)}";
            if (Stage == TransferStage.Queued) return $"{size}  ·  {(Downlink ? "下行" : "上行")}队列第 {QueuePosition} 个";
            if (Stage == TransferStage.Hashing) return $"正在计算 SHA-256  ·  {FormatBytes(p.Hashed)} / {size}";
            string line = $"已收 {FormatBytes(p.Received)} / {size}  ·  已提交 {FormatBytes(p.Submitted)}";
            if (!Finished && !p.Paused && _bytesPerSecond > 0)
            {
                line += $"  ·  {FormatBytes((long)_bytesPerSecond)}/s";
                if (p.Received < p.Total)
                    line += $"  ·  约剩 {Duration((p.Total - p.Received) / _bytesPerSecond)}";
            }
            return line;
        }
    }

    public RelayCommand PauseCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand RetryCommand { get; }
    public RelayCommand RevealCommand { get; }

    internal TransferViewModel(MainViewModel owner, TransferTicket ticket, string path, bool downlink, long order)
    {
        _owner = owner;
        _ticket = ticket;
        _order = order;
        SourcePath = path;
        Downlink = downlink;
        PauseCommand = new(() => { _ticket.SetPaused(!_progress.Paused); _owner.UpdateTransfers(); });
        CancelCommand = new(() => { _ticket.Cancel(); _owner.UpdateTransfers(); });
        RetryCommand = new(() => _owner.QueueFiles(Downlink, [SourcePath]), () => _owner.CanSubmit);
        RevealCommand = new(() => _owner.RevealFile(SavedPath));
        Refresh();
    }

    internal void Refresh()
    {
        var p = _ticket.Progress;
        if (p.Stage == TransferStage.Queued || p.Paused || p.Finished) _elapsed.Stop();
        else _elapsed.Start();
        long ms = _elapsed.ElapsedMilliseconds;
        bool measure = !p.Finished && ms - _lastMs >= 1000;
        if (!measure && p == _progress) return;
        if (measure)
        {
            double speed = (p.Received - _lastBytes) * 1000.0 / (ms - _lastMs);
            _bytesPerSecond = _bytesPerSecond == 0 ? speed : 0.5 * (_bytesPerSecond + speed);
            if (_bytesPerSecond < 1) _bytesPerSecond = 0;
            _lastBytes = p.Received;
            _lastMs = ms;
        }
        _progress = p;
        RaiseAll();
    }

    internal static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F2} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F2} MiB",
        >= 1024 => $"{bytes / 1024.0:F1} KiB",
        _ => $"{bytes} B"
    };

    private static string Duration(double seconds) => seconds switch
    {
        < 60 => $"{Math.Ceiling(seconds)} 秒",
        < 3600 => $"{Math.Ceiling(seconds / 60)} 分钟",
        _ => $"{seconds / 3600:F1} 小时"
    };
}
