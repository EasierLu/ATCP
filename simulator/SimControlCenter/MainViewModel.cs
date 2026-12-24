using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Data;
using SimCommon;

namespace SimControlCenter;

public sealed record Option<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>界面线程编排任务和显示快照。两份原生模块只由 LoopbackSimulator 的线程驱动。</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly ChannelConfig _channel = new();
    private readonly ConcurrentQueue<string> _logQueue = new();
    private readonly ConcurrentQueue<TextReceipt> _textQueue = new();
    private readonly Stopwatch _runTime = new();
    private LoopbackSimulator? _sim;
    private bool _isRunning, _stopping, _connected, _closing;
    private string _status = "未启动", _notice = "可直接拖入文件或发送文本，模拟器将自动启动。";
    private bool _warning, _blackout;
    private RoleMode _trafficMode = RoleMode.Interactive;
    private int _prbsPayload = 2040;
    private string _logSearch = "";
    private const int HistoryLimit = 180;
    private readonly List<double> _times = new();
    private long? _firstSampleMs;
    private readonly List<double> _upGoodput = new(), _upSnr = new(), _lowGoodput = new(), _lowSnr = new();

    public MetricsViewModel Metrics { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();
    public System.ComponentModel.ICollectionView VisibleLogs { get; }
    public IReadOnlyList<double> UpperGoodputHist => _upGoodput;
    public IReadOnlyList<double> UpperSnrHist => _upSnr;
    public IReadOnlyList<double> LowerGoodputHist => _lowGoodput;
    public IReadOnlyList<double> LowerSnrHist => _lowSnr;
    public IReadOnlyList<double> SampleTimes => _times;
    internal int RunNumber { get; private set; }
    public bool IsRunning => _isRunning;
    public bool NotRunning => !_isRunning;
    public bool IsConnected { get => _connected; private set => SetField(ref _connected, value); }
    public bool CanSubmit => !_stopping && !IsSweeping && !_closing;
    public bool CanControlChannel => !_stopping && !IsSweeping;
    public bool IsStopping => _stopping;
    public string StatusText { get => _status; private set => SetField(ref _status, value); }
    public string Notice { get => _notice; private set => SetField(ref _notice, value); }
    public bool IsWarning { get => _warning; private set => SetField(ref _warning, value); }
    public string RunTime => _runTime.Elapsed.TotalHours >= 1
        ? _runTime.Elapsed.ToString(@"hh\:mm\:ss") : _runTime.Elapsed.ToString(@"mm\:ss");
    public string LogSearch
    {
        get => _logSearch;
        set { if (SetField(ref _logSearch, value)) VisibleLogs.Refresh(); }
    }
    public bool FollowLog { get; set; } = true;
    public Option<RoleMode>[] TrafficOptions { get; } =
    [
        new(RoleMode.Interactive, "手动收发"), new(RoleMode.Text, "每秒回显"),
        new(RoleMode.Prbs, "下行 PRBS"), new(RoleMode.Stress, "双向压测")
    ];
    public RoleMode TrafficMode
    {
        get => _trafficMode;
        set
        {
            if (!SetField(ref _trafficMode, value)) return;
            _sim?.SetTraffic(value, PrbsPayloadBytes);
            OnPropertyChanged(nameof(PrbsActive));
            OnPropertyChanged(nameof(TrafficHint));
            OnPropertyChanged(nameof(SweepHint));
            if (IsRunning) EnqueueLog($"[流量] {TrafficOptions.First(x => x.Value == value).Label}");
        }
    }
    public bool PrbsActive => TrafficMode is RoleMode.Prbs or RoleMode.Stress;
    public string TrafficHint => TrafficMode switch
    {
        RoleMode.Prbs => "PC 持续发送伪随机数据，MCU 校验。文件优先发送。",
        RoleMode.Stress => "两端同时发送和校验伪随机数据。文件优先发送。",
        RoleMode.Text => "PC 每秒发送一条测试消息，MCU 收到后回显。",
        _ => "空闲时仅维持连接。可随时发文件、发文本或切换测试流量。"
    };
    public int[] PrbsSizes { get; } = [56, 64, 256, 512, 2040, 8184];
    public int PrbsPayloadBytes
    {
        get => _prbsPayload;
        set
        {
            if (value < 16 || value > 8184 || !SetField(ref _prbsPayload, value)) return;
            _sim?.SetTraffic(TrafficMode, value);
            OnPropertyChanged(nameof(SubmissionText));
            OnPropertyChanged(nameof(SweepResultInfo));
        }
    }
    public string SubmissionText => $"净荷 + 8 B 帧头，每次提交 {PrbsPayloadBytes + 8} B";

    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand ApplyProfileCommand { get; }
    public RelayCommand ResetProfileCommand { get; }
    public RelayCommand RevertProfileCommand { get; }
    public RelayCommand BlackoutCommand { get; }
    public RelayCommand RunSweepCommand { get; }
    public RelayCommand StopSweepCommand { get; }
    public RelayCommand ExportCsvCommand { get; }
    public RelayCommand SendUpperFileCommand { get; }
    public RelayCommand SendLowerFileCommand { get; }
    public RelayCommand SendTextCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand ChooseFolderCommand { get; }
    public RelayCommand ClearFinishedCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public RelayCommand CopyLogCommand { get; }
    internal Func<bool>? ConfirmStop { get; set; }

    public MainViewModel()
    {
        FileRows = CreateFileRows();
        VisibleLogs = CollectionViewSource.GetDefaultView(LogLines);
        VisibleLogs.Filter = x => ((string)x).Contains(LogSearch, StringComparison.OrdinalIgnoreCase);
        StartCommand = new(Start, () => !IsRunning && CanSubmit);
        StopCommand = new(async () =>
        {
            if (!HasActiveTransfers || ConfirmStop?.Invoke() != false) await StopAsync();
        }, () => IsRunning && !_stopping);
        ResetProfileCommand = new(() => LoadProfile(new()));
        RevertProfileCommand = new(() => LoadProfile(_activeProfile), () => PendingProfile);
        ApplyProfileCommand = new(async () => { await StopAsync(); if (!_closing) Start(); },
            () => PendingProfile && CanSubmit && !HasActiveTransfers);
        BlackoutCommand = new(ToggleBlackout, () => IsRunning && CanControlChannel);
        RunSweepCommand = new(RunSweep, () => CanSubmit && !HasActiveTransfers && !Blackout && SweepValid);
        StopSweepCommand = new(() => _sweepCts?.Cancel(), () => IsSweeping);
        ExportCsvCommand = new(ExportCsv, () => SweepResults.Count > 0);
        SendUpperFileCommand = new(() => PickFiles(true), () => CanSubmit);
        SendLowerFileCommand = new(() => PickFiles(false), () => CanSubmit);
        SendTextCommand = new(SendText, () => CanSubmit && MessageValid);
        OpenFolderCommand = new(OpenFolder);
        ChooseFolderCommand = new(ChooseFolder, () => CanSubmit && !HasActiveTransfers && (!IsRunning || _sim?.Ready == true));
        ClearFinishedCommand = new(ClearFinished, () => Transfers.Any(t => t.Finished));
        ClearLogCommand = new(() => { _logQueue.Clear(); LogLines.Clear(); });
        CopyLogCommand = new(CopyLog);
        EnqueueLog("[模拟器] 已就绪。收发文件和文本时自动建立连接。");
    }

    public bool Blackout
    {
        get => _blackout;
        private set
        {
            if (!SetField(ref _blackout, value)) return;
            OnPropertyChanged(nameof(BlackoutLabel));
            OnPropertyChanged(nameof(SweepHint));
            RunSweepCommand.RaiseCanExecuteChanged();
        }
    }
    public string BlackoutLabel => Blackout ? "恢复线路" : "模拟拔线";

    private void ToggleBlackout()
    {
        if (_sim == null || !CanControlChannel) return;
        Blackout = !Blackout;
        _sim.Channel.Blackout = Blackout;
        Inform(Blackout ? "已模拟拔线。持续断线将中断当前文件，等待中的文件保留。" : "已恢复线路，正在检查连接。", Blackout);
        Refresh();
    }

    private bool EnsureRunning()
    {
        if (!CanSubmit) return false;
        if (!IsRunning) Start();
        return _sim != null && IsRunning;
    }

    private void Start()
    {
        if (IsRunning || !CanSubmit) return;
        var profile = SelectedProfile;
        var cfg = AtcpConfig.Default();
        cfg.SampleRate = profile.Rate;
        cfg.QamOrder = profile.Qam;
        cfg.MaxQamOrder = Math.Max(cfg.MaxQamOrder, cfg.QamOrder);
        cfg.AdaptiveModulation = profile.Adaptive ? 1 : 0;
        cfg.SubHigh = cfg.SubLow + profile.Carriers - 1;
        try
        {
            _sim = new LoopbackSimulator(_channel, TrafficMode, cfg, prbsPayload: PrbsPayloadBytes, saveDir: SaveDirectory)
            {
                Logger = EnqueueLog, TextReceived = _textQueue.Enqueue,
                SampleClockStepMs = profile.SampleClock ? 10 : 0,
                ClockOffsetPpm = profile.SampleClock ? profile.Ppm : 0
            };
            _sim.Start();
            _activeProfile = profile;
            _isRunning = true;
            RunNumber++;
            _runTime.Restart();
            _times.Clear();
            _firstSampleMs = null;
            _upGoodput.Clear();
            _lowGoodput.Clear();
            _upSnr.Clear();
            _lowSnr.Clear();
            Metrics.Update(default, default, default);
            LastEcho = "";
            StatusText = "启动中";
            Inform($"正在建立连接  ·  {ProfileSummary}");
            NotifyAvailability();
        }
        catch (Exception ex)
        {
            _sim?.Stop();
            _sim = null;
            _isRunning = false;
            StatusText = "启动失败";
            Inform($"启动失败，{ex.Message}", true);
            NotifyAvailability();
        }
    }

    private async Task StopAsync(string? error = null)
    {
        if (_stopping || _sim == null) return;
        _stopping = true;
        StatusText = "停止中";
        _sweepCts?.Cancel();
        NotifyAvailability();
        var sim = _sim;
        await Task.Run(sim.Stop);
        _runTime.Stop();
        _sim = null;
        _isRunning = false;
        _stopping = false;
        IsConnected = false;
        Blackout = false;
        Metrics.Update(default, default, default);
        UpdateTransfers();
        StatusText = error == null ? "已停止" : "运行异常";
        Inform(error == null ? "仿真已停止，传输记录和扫描结果已保留。" : $"仿真已停止，{error}", error != null);
        NotifyAvailability();
    }

    public void Shutdown()
    {
        _closing = true;
        _sweepCts?.Cancel();
        _sim?.Stop();
        _sim = null;
    }

    // 由 DispatcherTimer 在 UI 线程刷新。未运行时仍接收停止消息，避免使用失效的引擎实例。
    public void Refresh()
    {
        while (_logQueue.TryDequeue(out var line))
        {
            LogLines.Add(line);
            if (LogLines.Count > 600) LogLines.RemoveAt(0);
        }
        while (_textQueue.TryDequeue(out var message))
        {
            if (message.IsEcho)
                LastEcho = $"{(message.Receiver == 'U' ? "PC" : "MCU")} 收到回显  ·  {message.Text}";
        }
        UpdateTransfers();
        var sim = _sim;
        if (sim == null || _stopping) return;
        if (sim.Error is { } error) { _ = StopAsync(error); return; }
        OnPropertyChanged(nameof(RunTime));
        if (!sim.Ready || sim.Upper is not { } upper || sim.Lower is not { } lower) return;
        var up = upper.GetSnapshot();
        var low = lower.GetSnapshot();
        var mid = sim.Channel.GetSnapshot();
        Metrics.Update(up, low, mid);
        bool connected = !Blackout && Metrics.UpperConnected && Metrics.LowerConnected &&
                         up.Diagnostics.SessionId != 0 && up.Diagnostics.SessionId == low.Diagnostics.SessionId;
        bool reconnecting = up.State == AtcpState.Reconnecting || low.State == AtcpState.Reconnecting ||
                            up.Stats.ReconnectCount + low.Stats.ReconnectCount > 0;
        if (StatusText == "启动中") ChooseFolderCommand.RaiseCanExecuteChanged();
        StatusText = Blackout ? "模拟断线" : connected ? "已连接" : reconnecting ? "重连中" : "握手中";
        if (IsConnected != connected)
        {
            IsConnected = connected;
            if (connected && !IsSweeping && !HasActiveTransfers)
                Inform($"双端已连接  ·  会话 {up.Diagnostics.SessionId:X8}");
            else if (!connected && !Blackout) Inform("链路中断，等待重新连接。正在传输的文件需重新发送。", true);
        }
        _firstSampleMs ??= low.TimeMs;
        Push(_times, (low.TimeMs - _firstSampleMs.Value) / 1000.0);
        Push(_upGoodput, connected ? up.GoodputBps / 1000.0 : double.NaN);
        Push(_upSnr, connected ? up.Stats.SnrDb : double.NaN);
        Push(_lowGoodput, connected ? low.GoodputBps / 1000.0 : double.NaN);
        Push(_lowSnr, connected ? low.Stats.SnrDb : double.NaN);
    }

    internal void CopyWaveform(bool downlink, float[] samples)
    {
        if (_sim == null || Blackout) Array.Clear(samples);
        else _sim.Channel.CopyWaveform(downlink, samples);
    }
    private static void Push(List<double> list, double value)
    {
        list.Add(value);
        if (list.Count > HistoryLimit) list.RemoveAt(0);
    }

    private void EnqueueLog(string text) => _logQueue.Enqueue($"{DateTime.Now:HH:mm:ss}  {text}");

    internal void Inform(string message, bool warning = false)
    {
        Notice = message;
        IsWarning = warning;
        EnqueueLog($"[控制] {message}");
    }

    private void CopyLog()
    {
        string text = string.Join(Environment.NewLine, VisibleLogs.Cast<string>());
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); Inform("已复制当前筛选的日志。"); }
        catch (Exception ex) { Inform($"无法复制日志，{ex.Message}", true); }
    }

    private void NotifyAvailability()
    {
        foreach (string property in new[] { nameof(IsRunning), nameof(NotRunning), nameof(CanSubmit),
            nameof(IsStopping), nameof(CanControlChannel), nameof(SweepHint), nameof(RunTime) })
            OnPropertyChanged(property);
        ProfileChanged();
        foreach (var command in new[] { StartCommand, StopCommand, RunSweepCommand, StopSweepCommand,
            ExportCsvCommand, BlackoutCommand, SendUpperFileCommand, SendLowerFileCommand, SendTextCommand,
            ChooseFolderCommand, ClearFinishedCommand })
            command.RaiseCanExecuteChanged();
        foreach (var item in Transfers) item.RetryCommand.RaiseCanExecuteChanged();
    }
}
