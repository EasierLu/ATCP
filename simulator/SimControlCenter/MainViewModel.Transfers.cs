using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Data;
using Microsoft.Win32;
using SimCommon;

namespace SimControlCenter;

public sealed partial class MainViewModel
{
    public ObservableCollection<TransferViewModel> Transfers { get; } = new();
    public ICollectionView FileRows { get; }
    internal event Action? FilesQueued;
    private long _nextFileOrder;
    private string _saveDirectory = Path.Combine(AppContext.BaseDirectory, "received");
    private string _message = "", _lastEcho = "";
    private int _active, _queued, _paused, _completed, _down, _up, _lastRowCount;
    public int ActiveCount => _active;
    public bool HasActiveTransfers => _active > 0;
    public bool HasTransfers => Transfers.Count > 0;
    public string QueueSummary => $"{_active - _queued - _paused} 进行中" +
        (_paused == 0 ? "" : $"  ·  {_paused} 暂停") + $"  ·  {_queued} 排队  ·  {_completed} 已校验";
    public string DownlinkCount => _down == 0 ? "下行" : $"下行  ·  {_down} 个任务";
    public string UplinkCount => _up == 0 ? "上行" : $"上行  ·  {_up} 个任务";
    public string SaveDirectory
    {
        get => _saveDirectory;
        internal set
        {
            if (HasActiveTransfers || !SetField(ref _saveDirectory, Path.GetFullPath(value))) return;
            if (_sim?.Upper is { } up) up.FileSaveDir = _saveDirectory;
            if (_sim?.Lower is { } low) low.FileSaveDir = _saveDirectory;
            OnPropertyChanged(nameof(FolderName));
        }
    }
    public string FolderName => new DirectoryInfo(SaveDirectory).Name;
    public string[] TextDirections { get; } = ["PC → MCU", "MCU → PC"];
    public int TextDirection { get; set; }
    public string Message
    {
        get => _message;
        set
        {
            if (!SetField(ref _message, value)) return;
            OnPropertyChanged(nameof(MessageLength));
            OnPropertyChanged(nameof(MessageTooLong));
            SendTextCommand.RaiseCanExecuteChanged();
        }
    }
    public int MessageLength => Encoding.UTF8.GetByteCount(Message);
    public bool MessageTooLong => MessageLength > SimulatorOutbox.MaxTextBytes;
    private bool MessageValid => !string.IsNullOrWhiteSpace(Message) && !MessageTooLong;
    public string LastEcho { get => _lastEcho; private set => SetField(ref _lastEcho, value); }

    private ICollectionView CreateFileRows()
    {
        var rows = new ListCollectionView(Transfers);
        rows.SortDescriptions.Add(new(nameof(TransferViewModel.Group), ListSortDirection.Ascending));
        rows.SortDescriptions.Add(new(nameof(TransferViewModel.Order), ListSortDirection.Ascending));
        return rows;
    }

    private void SendText()
    {
        if (!MessageValid || !EnsureRunning()) return;
        var sender = TextDirection == 0 ? _sim!.Downlink : _sim!.Uplink;
        if (sender.TrySendText(Message))
        {
            LastEcho = "已排队，等待对端回显…";
            EnqueueLog($"[文本] {TextDirections[TextDirection]}  ·  {MessageLength} B");
            Message = "";
        }
        else Inform("文本未发送，请检查内容或等待队列腾出空间。", true);
    }

    private void PickFiles(bool downlink)
    {
        var dialog = new OpenFileDialog
        {
            Title = downlink ? "从 PC 发往 MCU" : "从 MCU 发往 PC",
            Multiselect = true, CheckFileExists = true
        };
        if (dialog.ShowDialog() == true) QueueFiles(downlink, dialog.FileNames);
    }

    internal int QueueFiles(bool downlink, IReadOnlyList<string> paths)
    {
        if (!CanSubmit || paths.Count == 0) return 0;
        int added = 0;
        string? failure = null;
        foreach (string path in paths)
        {
            TransferTicket? ticket = null;
            var result = FileQueueResult.Unavailable;
            if (File.Exists(path))
            {
                if (!EnsureRunning()) break;
                result = (downlink ? _sim!.Downlink : _sim!.Uplink).TrySendFile(path, out ticket);
            }
            if (ticket != null)
            {
                var item = new TransferViewModel(this, ticket, path, downlink, ++_nextFileOrder);
                Transfers.Insert(0, item);
                added++;
                EnqueueLog($"[文件] {item.Direction} 已排队  ·  {item.Name}");
                continue;
            }
            string reason = result switch
            {
                FileQueueResult.Full => $"该方向最多等待 {RoleEngine.FileQueueLimit} 个文件",
                FileQueueResult.TooLarge => "单文件不能超过 4 GiB − 1 字节",
                FileQueueResult.InvalidName => "文件名无效",
                FileQueueResult.NotRunning => "仿真已停止",
                _ => "文件不可用，请选择本地文件"
            };
            failure = $"{Path.GetFileName(path)}  ·  {reason}";
            EnqueueLog($"[文件] 未加入 {failure}");
        }
        UpdateTransfers();
        if (added > 0) FilesQueued?.Invoke();
        if (failure != null) Inform($"已加入 {added} 个，{paths.Count - added} 个未加入。{failure}", true);
        else if (added > 0) Inform($"{(downlink ? "PC → MCU" : "MCU → PC")}  ·  已加入 {added} 个文件，接收后自动校验并保存。");
        return added;
    }

    internal void UpdateTransfers()
    {
        int down = 0, up = 0, completed = 0, paused = 0, downQueued = 0, upQueued = 0;
        bool reorder = false;
        // 从最早加入的任务开始计算两个方向各自的排队位置。仅在换组时重排视图。
        for (int i = Transfers.Count - 1; i >= 0; i--)
        {
            var item = Transfers[i];
            if (!item.Finished)
            {
                int group = item.Group;
                item.Refresh();
                reorder |= group != item.Group;
                if (item.Paused) paused++;
                if (item.Stage == TransferStage.Queued)
                    item.QueuePosition = item.Downlink ? ++downQueued : ++upQueued;
                if (item.HasError) Inform($"{item.Name}  ·  {item.Detail}", true);
                else if (item.Completed) Inform($"{item.Name}  ·  SHA-256 校验通过，已保存到 {item.SavedPath}");
            }
            if (item.Completed) completed++;
            if (!item.Finished)
            {
                if (item.Downlink) down++;
                else up++;
            }
        }
        // 保留最近的记录，不移除仍在运行的任务。
        for (int i = Transfers.Count - 1; i >= 0 && Transfers.Count > 100; i--)
            if (Transfers[i].Finished)
            {
                if (Transfers[i].Completed) completed--;
                Transfers.RemoveAt(i);
            }
        if (reorder) FileRows.Refresh();
        int queued = downQueued + upQueued;
        if (_down == down && _up == up && _queued == queued && _paused == paused &&
            _completed == completed && _lastRowCount == Transfers.Count) return;
        _down = down;
        _up = up;
        _queued = queued;
        _paused = paused;
        _active = down + up;
        _completed = completed;
        _lastRowCount = Transfers.Count;
        OnPropertyChanged(nameof(DownlinkCount));
        OnPropertyChanged(nameof(UplinkCount));
        OnPropertyChanged(nameof(HasTransfers));
        OnPropertyChanged(nameof(ActiveCount));
        OnPropertyChanged(nameof(HasActiveTransfers));
        OnPropertyChanged(nameof(QueueSummary));
        NotifyAvailability();
    }

    private void ClearFinished()
    {
        for (int i = Transfers.Count - 1; i >= 0; i--)
            if (Transfers[i].Finished) Transfers.RemoveAt(i);
        UpdateTransfers();
        Inform("已清除结束的任务记录，接收文件保留在磁盘上。");
    }

    private void ChooseFolder()
    {
        var dialog = new OpenFolderDialog { Title = "选择接收文件夹" };
        if (Directory.Exists(SaveDirectory)) dialog.InitialDirectory = SaveDirectory;
        if (dialog.ShowDialog() == true)
        {
            SaveDirectory = dialog.FolderName;
            Inform($"接收位置已更新为 {SaveDirectory}");
        }
    }

    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(SaveDirectory);
            Process.Start(new ProcessStartInfo(SaveDirectory) { UseShellExecute = true });
        }
        catch (Exception ex) { Inform($"无法打开接收文件夹，{ex.Message}", true); }
    }

    internal void RevealFile(string path)
    {
        try
        {
            if (!File.Exists(path)) { Inform("已保存的文件被移动或删除。", true); return; }
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (Exception ex) { Inform($"无法定位文件，{ex.Message}", true); }
    }
}
