using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SimCommon;

namespace SimControlCenter;

/// <summary>SNR 扫描结果行。</summary>
public sealed record SweepRow(
    double AppliedSnrDb, double LibSnrDb, double GoodputKbps,
    long Retransmits, long SeqGaps, double DeliveredBer);

/// <summary>
/// 主视图模型：合并后的单一仿真。上/下位机两个 ATCP 实例(atcp.dll + atcp2.dll 隔离副本)
/// 与信道模型全部在本进程内、由单线程编排(LoopbackSimulator)，经内存信道直接互联，
/// 不再使用 socket / 子进程 / 文件 IPC。提供信道实时调参、指标遥测、PRBS/压力测试、
/// SNR 扫描，以及双向文件发送模拟(带 SHA-256 完整性校验)。
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    // 默认开启 AWGN(SNR=30dB) 作为损伤演示。
    private readonly ChannelConfig _channel = new() { SnrDb = 30.0, AwgnEnabled = true };
    private LoopbackSimulator? _sim;

    private readonly ConcurrentQueue<string> _logQueue = new();
    private CancellationTokenSource? _sweepCts;
    private bool _stopping;

    // 图表历史
    private readonly List<double> _upGoodput = new();
    private readonly List<double> _upSnr = new();
    private readonly List<double> _lowGoodput = new();
    private readonly List<double> _lowSnr = new();
    private const int HistCap = 180;

    public MetricsViewModel Metrics { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();
    public ObservableCollection<SweepRow> SweepResults { get; } = new();

    public IReadOnlyList<double> UpperGoodputHist => _upGoodput;
    public IReadOnlyList<double> UpperSnrHist => _upSnr;
    public IReadOnlyList<double> LowerGoodputHist => _lowGoodput;
    public IReadOnlyList<double> LowerSnrHist => _lowSnr;

    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand ApplyPresetCommand { get; }
    public RelayCommand RunSweepCommand { get; }
    public RelayCommand StopSweepCommand { get; }
    public RelayCommand ExportCsvCommand { get; }
    public RelayCommand SendUpperFileCommand { get; }
    public RelayCommand SendLowerFileCommand { get; }

    public MainViewModel()
    {
        StartCommand = new RelayCommand(Start, () => !IsRunning);
        StopCommand = new RelayCommand(Stop, () => IsRunning);
        ApplyPresetCommand = new RelayCommand(ApplyPreset);
        RunSweepCommand = new RelayCommand(RunSweep, () => IsRunning && (ModeIsPrbs || StressMode) && !IsSweeping);
        StopSweepCommand = new RelayCommand(() => _sweepCts?.Cancel(), () => IsSweeping);
        ExportCsvCommand = new RelayCommand(ExportCsv, () => SweepResults.Count > 0);
        SendUpperFileCommand = new RelayCommand(() => PickAndSend(upper: true), () => IsRunning && ModeIsFile);
        SendLowerFileCommand = new RelayCommand(() => PickAndSend(upper: false), () => IsRunning && ModeIsFile);

        EnqueueLog("[控制中心] 就绪。选择模式/信道参数后点击 [启动]。（全部在本进程内内存互联，无 socket）");
    }

    /* ===================== 运行状态 ===================== */
    private bool _isRunning;
    public bool IsRunning { get => _isRunning; private set { if (SetField(ref _isRunning, value)) { OnPropertyChanged(nameof(NotRunning)); RaiseCommands(); } } }
    public bool NotRunning => !_isRunning;

    private bool _isSweeping;
    public bool IsSweeping { get => _isSweeping; private set { if (SetField(ref _isSweeping, value)) RaiseCommands(); } }

    private string _statusText = "未启动";
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }

    /* ===================== 配置选择 ===================== */
    private bool _modeIsPrbs;
    public bool ModeIsPrbs { get => _modeIsPrbs; set { if (SetField(ref _modeIsPrbs, value)) { if (value) { StressMode = false; ModeIsFile = false; } OnPropertyChanged(nameof(ModeText)); RaiseCommands(); } } }

    // 双向压力测试模式（与其他模式互斥）。
    private bool _stressMode;
    public bool StressMode { get => _stressMode; set { if (SetField(ref _stressMode, value)) { if (value) { ModeIsPrbs = false; ModeIsFile = false; } OnPropertyChanged(nameof(ModeText)); RaiseCommands(); } } }

    // 文件发送模拟模式（与其他模式互斥）。
    private bool _modeIsFile;
    public bool ModeIsFile { get => _modeIsFile; set { if (SetField(ref _modeIsFile, value)) { if (value) { ModeIsPrbs = false; StressMode = false; } OnPropertyChanged(nameof(ModeText)); RaiseCommands(); } } }

    public string ModeText => _modeIsFile ? "文件发送(双向)" : (_stressMode ? "压力测试(双向)" : (_modeIsPrbs ? "PRBS 性能测试" : "文本回显"));

    public int[] SampleRates { get; } = { 44100, 48000, 96000, 192000 };
    private int _selectedSampleRate = 44100;
    public int SelectedSampleRate { get => _selectedSampleRate; set => SetField(ref _selectedSampleRate, value); }

    public int[] QamOrders { get; } = { 4, 16, 64, 256 };
    private int _selectedQam = 16;
    public int SelectedQamOrder { get => _selectedQam; set => SetField(ref _selectedQam, value); }

    public ChannelPreset[] Presets { get; } = (ChannelPreset[])Enum.GetValues(typeof(ChannelPreset));
    private ChannelPreset _selectedPreset = ChannelPreset.Clean;
    public ChannelPreset SelectedPreset { get => _selectedPreset; set => SetField(ref _selectedPreset, value); }

    public FadingType[] FadingTypes { get; } = (FadingType[])Enum.GetValues(typeof(FadingType));
    public int[] OversampleFactors { get; } = { 1, 2, 4 };

    /* ===================== 信道参数（直接映射到 ChannelConfig） ===================== */
    public bool ChannelEnabled { get => _channel.Enabled; set { _channel.Enabled = value; OnPropertyChanged(); } }
    public bool AwgnEnabled { get => _channel.AwgnEnabled; set { _channel.AwgnEnabled = value; OnPropertyChanged(); } }
    public double SnrDb { get => _channel.SnrDb; set { _channel.SnrDb = value; OnPropertyChanged(); } }
    public bool MultipathEnabled { get => _channel.MultipathEnabled; set { _channel.MultipathEnabled = value; OnPropertyChanged(); } }
    public bool FadingEnabled { get => _channel.FadingEnabled; set { _channel.FadingEnabled = value; OnPropertyChanged(); } }
    public FadingType SelectedFadingType { get => _channel.Fading; set { _channel.Fading = value; OnPropertyChanged(); } }
    public double DopplerHz { get => _channel.DopplerHz; set { _channel.DopplerHz = value; OnPropertyChanged(); } }
    public double RicianKdB { get => _channel.RicianKdB; set { _channel.RicianKdB = value; OnPropertyChanged(); } }
    public bool PhaseNoiseEnabled { get => _channel.PhaseNoiseEnabled; set { _channel.PhaseNoiseEnabled = value; OnPropertyChanged(); } }
    public double PhaseNoiseStdDeg { get => _channel.PhaseNoiseStdDeg; set { _channel.PhaseNoiseStdDeg = value; OnPropertyChanged(); } }
    public bool JitterEnabled { get => _channel.JitterEnabled; set { _channel.JitterEnabled = value; OnPropertyChanged(); } }
    public double JitterPpm { get => _channel.JitterPpm; set { _channel.JitterPpm = value; OnPropertyChanged(); } }
    public bool DistortionEnabled { get => _channel.DistortionEnabled; set { _channel.DistortionEnabled = value; OnPropertyChanged(); } }
    public double GainDb { get => _channel.GainDb; set { _channel.GainDb = value; OnPropertyChanged(); } }
    public double SaturationLevel { get => _channel.SaturationLevel; set { _channel.SaturationLevel = value; OnPropertyChanged(); } }
    public double DcOffset { get => _channel.DcOffset; set { _channel.DcOffset = value; OnPropertyChanged(); } }
    public bool AgcEnabled { get => _channel.AgcEnabled; set { _channel.AgcEnabled = value; OnPropertyChanged(); } }
    public double AgcTarget { get => _channel.AgcTarget; set { _channel.AgcTarget = value; OnPropertyChanged(); } }
    public int SelectedOversample { get => _channel.OversampleFactor; set { _channel.OversampleFactor = value; OnPropertyChanged(); } }

    /* ===================== 扫描参数 ===================== */
    private double _sweepStart = 4, _sweepStop = 30, _sweepStep = 2, _sweepDwell = 4;
    public double SweepStartDb { get => _sweepStart; set => SetField(ref _sweepStart, value); }
    public double SweepStopDb { get => _sweepStop; set => SetField(ref _sweepStop, value); }
    public double SweepStepDb { get => _sweepStep; set => SetField(ref _sweepStep, value); }
    public double SweepDwellSec { get => _sweepDwell; set => SetField(ref _sweepDwell, value); }

    /* ===================== 文件传输显示 ===================== */
    private string _u2lTxText = "—"; public string U2LTxText { get => _u2lTxText; private set => SetField(ref _u2lTxText, value); }
    private double _u2lTxPercent; public double U2LTxPercent { get => _u2lTxPercent; private set => SetField(ref _u2lTxPercent, value); }
    private string _u2lRxText = "—"; public string U2LRxText { get => _u2lRxText; private set => SetField(ref _u2lRxText, value); }
    private double _u2lRxPercent; public double U2LRxPercent { get => _u2lRxPercent; private set => SetField(ref _u2lRxPercent, value); }
    private string _l2uTxText = "—"; public string L2UTxText { get => _l2uTxText; private set => SetField(ref _l2uTxText, value); }
    private double _l2uTxPercent; public double L2UTxPercent { get => _l2uTxPercent; private set => SetField(ref _l2uTxPercent, value); }
    private string _l2uRxText = "—"; public string L2URxText { get => _l2uRxText; private set => SetField(ref _l2uRxText, value); }
    private double _l2uRxPercent; public double L2URxPercent { get => _l2uRxPercent; private set => SetField(ref _l2uRxPercent, value); }

    /* ===================== 波形访问（供 code-behind 绘图） ===================== */
    public float[] GetWaveform(bool downlink) => _sim?.Channel.GetWaveform(downlink) ?? Array.Empty<float>();

    /* ===================== 编排 ===================== */
    private void Start()
    {
        if (IsRunning) return;
        StatusText = "启动中...";
        var mode = ModeIsFile ? RoleMode.File : (StressMode ? RoleMode.Stress : (ModeIsPrbs ? RoleMode.Prbs : RoleMode.Text));
        _channel.SampleRate = SelectedSampleRate;

        var cfg = AtcpConfig.Default();
        cfg.SampleRate = SelectedSampleRate;
        cfg.QamOrder = SelectedQamOrder;

        try
        {
            _sim = new LoopbackSimulator(_channel, mode, cfg) { Logger = EnqueueLog };
            _sim.Start();
            IsRunning = true;
            StatusText = "运行中";
        }
        catch (Exception ex)
        {
            EnqueueLog($"[启动] 失败: {ex.Message}");
            try { _sim?.Stop(); } catch { }
            _sim = null;
            IsRunning = false;
            StatusText = "启动失败";
        }
    }

    private void Stop()
    {
        if (_stopping) return;
        _stopping = true;
        StatusText = "停止中...";
        _sweepCts?.Cancel();
        var sim = _sim;
        Task.Run(() =>
        {
            try { sim?.Stop(); } catch { }
            UI(() => { _sim = null; IsRunning = false; StatusText = "已停止"; _stopping = false; ResetFileTexts(); });
        });
    }

    private void ApplyPreset()
    {
        _channel.ApplyPreset(SelectedPreset);
        RaiseChannelProps();
        EnqueueLog($"[信道] 已应用预设: {SelectedPreset}");
    }

    /* ===================== 文件发送 ===================== */
    private void PickAndSend(bool upper)
    {
        var sim = _sim;
        if (sim == null || !sim.Ready) { EnqueueLog("[文件] 仿真未就绪，请先启动。"); return; }
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = upper ? "选择要从上位机发送的文件" : "选择要从下位机发送的文件" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            byte[] bytes = File.ReadAllBytes(dlg.FileName);
            string name = Path.GetFileName(dlg.FileName);
            if (bytes.Length > 4 * 1024 * 1024)
                EnqueueLog($"[文件] 注意: 文件较大({bytes.Length / 1024}KB)，受链路速率所限传输可能较慢。");
            var eng = upper ? (RoleEngine?)sim.Upper : sim.Lower;
            if (eng == null) { EnqueueLog("[文件] 引擎未就绪。"); return; }
            eng.SendFile(bytes, name);
            EnqueueLog($"[文件] {(upper ? "上位机→下位机" : "下位机→上位机")} 已排队发送: {name} ({bytes.Length} 字节)");
        }
        catch (Exception ex) { EnqueueLog($"[文件] 读取失败: {ex.Message}"); }
    }

    private void ResetFileTexts()
    {
        U2LTxText = U2LRxText = L2UTxText = L2URxText = "—";
        U2LTxPercent = U2LRxPercent = L2UTxPercent = L2URxPercent = 0;
    }

    /* ===================== SNR 扫描 ===================== */
    private void RunSweep()
    {
        if (!IsRunning || !(ModeIsPrbs || StressMode) || IsSweeping) return;
        _sweepCts = new CancellationTokenSource();
        var ct = _sweepCts.Token;
        IsSweeping = true;
        UI(() => SweepResults.Clear());
        EnqueueLog($"[扫描] 开始: {SweepStartDb}→{SweepStopDb} dB 步长 {SweepStepDb} 驻留 {SweepDwellSec}s");

        Task.Run(() =>
        {
            try
            {
                double start = SweepStartDb, stop = SweepStopDb, step = Math.Max(0.5, SweepStepDb);
                int dwellMs = Math.Max(1, (int)(SweepDwellSec * 1000));

                for (double snr = start; snr <= stop + 1e-6 && !ct.IsCancellationRequested; snr += step)
                {
                    UI(() => { AwgnEnabled = true; SnrDb = Math.Round(snr, 2); });

                    var d0 = _sim?.Lower?.GetSnapshot();
                    long r0 = d0?.Stats.RetransmitCount ?? 0, g0 = d0?.Prbs.SeqGaps ?? 0;
                    long be0 = d0?.Prbs.BitErrors ?? 0, bc0 = d0?.Prbs.BitsChecked ?? 0;

                    int waited = 0;
                    while (waited < dwellMs && !ct.IsCancellationRequested) { Thread.Sleep(100); waited += 100; }

                    var d1 = _sim?.Lower?.GetSnapshot();
                    long dbe = (d1?.Prbs.BitErrors ?? 0) - be0, dbc = (d1?.Prbs.BitsChecked ?? 0) - bc0;
                    double ber = dbc > 0 ? (double)dbe / dbc : 0.0;
                    var row = new SweepRow(
                        Math.Round(snr, 1), Math.Round(d1?.Stats.SnrDb ?? 0.0, 1),
                        Math.Round((d1?.GoodputBps ?? 0.0) / 1000.0, 2),
                        (d1?.Stats.RetransmitCount ?? 0) - r0, (d1?.Prbs.SeqGaps ?? 0) - g0, ber);
                    UI(() => { SweepResults.Add(row); ExportCsvCommand.RaiseCanExecuteChanged(); });
                }
                EnqueueLog("[扫描] 完成。");
            }
            catch (Exception ex) { EnqueueLog($"[扫描] 异常: {ex.Message}"); }
            finally { UI(() => IsSweeping = false); }
        }, ct);
    }

    private void ExportCsv()
    {
        try
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "CSV 文件|*.csv",
                FileName = $"atcp_snr_sweep_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };
            if (dlg.ShowDialog() != true) return;

            using var sw = new StreamWriter(dlg.FileName, false, System.Text.Encoding.UTF8);
            sw.WriteLine("AppliedSNR_dB,LibSNR_dB,Goodput_kbps,Retransmits,SeqGaps,DeliveredBER");
            foreach (var r in SweepResults)
                sw.WriteLine($"{r.AppliedSnrDb},{r.LibSnrDb},{r.GoodputKbps},{r.Retransmits},{r.SeqGaps},{r.DeliveredBer:E3}");
            EnqueueLog($"[导出] 已保存 {SweepResults.Count} 行到 {dlg.FileName}");
        }
        catch (Exception ex) { EnqueueLog($"[导出] 失败: {ex.Message}"); }
    }

    /* ===================== 刷新（UI 线程调用） ===================== */
    public void Refresh()
    {
        while (_logQueue.TryDequeue(out var line))
        {
            LogLines.Add(line);
            if (LogLines.Count > 400) LogLines.RemoveAt(0);
        }

        if (!IsRunning) return;

        var sim = _sim;
        if (sim == null) return;

        // 运行期错误检测（隔离副本 + 单线程编排应稳定；异常时清洁停止）
        if (!_stopping && sim.Error != null)
        {
            EnqueueLog($"[控制中心] 仿真异常: {sim.Error}。已停止会话。");
            StatusText = "运行异常";
            Stop();
            return;
        }

        var upSnap = sim.Upper?.GetSnapshot() ?? default;
        var lowSnap = sim.Lower?.GetSnapshot() ?? default;
        var mid = sim.Channel.GetSnapshot();
        Metrics.Update(upSnap, lowSnap, mid);

        Push(_upGoodput, upSnap.GoodputBps / 1000.0);
        Push(_upSnr, upSnap.Stats.SnrDb);
        Push(_lowGoodput, lowSnap.GoodputBps / 1000.0);
        Push(_lowSnr, lowSnap.Stats.SnrDb);

        // 文件传输进度（双向）
        if (ModeIsFile && sim.Ready)
        {
            var uf = sim.Upper?.GetFileSnapshot() ?? default;
            var lf = sim.Lower?.GetFileSnapshot() ?? default;
            // 上→下：上位机发送(uf.Tx) + 下位机接收(lf.Rx)
            (U2LTxText, U2LTxPercent) = FmtTx(uf.TxActive, uf.TxName, uf.TxSent, uf.TxTotal);
            (U2LRxText, U2LRxPercent) = FmtRx(lf.RxName, lf.RxReceived, lf.RxTotal, lf.RxComplete, lf.RxVerified, lf.RxSavedPath);
            // 下→上：下位机发送(lf.Tx) + 上位机接收(uf.Rx)
            (L2UTxText, L2UTxPercent) = FmtTx(lf.TxActive, lf.TxName, lf.TxSent, lf.TxTotal);
            (L2URxText, L2URxPercent) = FmtRx(uf.RxName, uf.RxReceived, uf.RxTotal, uf.RxComplete, uf.RxVerified, uf.RxSavedPath);
        }
    }

    private static (string, double) FmtTx(bool active, string name, long sent, long total)
    {
        if (total <= 0) return (active ? "准备中…" : "—", 0);
        double pct = Math.Min(100.0, sent * 100.0 / total);
        string tail = sent >= total ? "已发送✓" : "发送中";
        return ($"{name}: {FmtBytes(sent)}/{FmtBytes(total)} ({pct:F0}%) {tail}", pct);
    }

    private static (string, double) FmtRx(string name, long recv, long total, bool complete, bool verified, string saved)
    {
        if (total <= 0 && !complete) return ("—", 0);
        double pct = total > 0 ? Math.Min(100.0, recv * 100.0 / total) : 0;
        if (complete)
        {
            string vr = verified ? "完整性一致 ✓" : "完整性不一致 ✗";
            string sp = string.IsNullOrEmpty(saved) ? "" : $" → {Path.GetFileName(saved)}";
            return ($"{name}: {FmtBytes(total)} 接收完成，{vr}{sp}", 100);
        }
        return ($"{name}: {FmtBytes(recv)}/{FmtBytes(total)} ({pct:F0}%) 接收中", pct);
    }

    private static string FmtBytes(long n)
        => n >= 1024 * 1024 ? $"{n / (1024.0 * 1024.0):F2} MB" : (n >= 1024 ? $"{n / 1024.0:F1} KB" : $"{n} B");

    private static void Push(List<double> list, double v)
    {
        list.Add(v);
        if (list.Count > HistCap) list.RemoveAt(0);
    }

    /* ===================== 辅助 ===================== */
    private void EnqueueLog(string msg) => _logQueue.Enqueue($"{DateTime.Now:HH:mm:ss} {msg}");

    private void RaiseCommands()
    {
        StartCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        RunSweepCommand.RaiseCanExecuteChanged();
        StopSweepCommand.RaiseCanExecuteChanged();
        ExportCsvCommand.RaiseCanExecuteChanged();
        SendUpperFileCommand.RaiseCanExecuteChanged();
        SendLowerFileCommand.RaiseCanExecuteChanged();
    }

    private void RaiseChannelProps()
    {
        foreach (var n in new[]
        {
            nameof(ChannelEnabled), nameof(AwgnEnabled), nameof(SnrDb), nameof(MultipathEnabled),
            nameof(FadingEnabled), nameof(SelectedFadingType), nameof(DopplerHz), nameof(RicianKdB),
            nameof(PhaseNoiseEnabled), nameof(PhaseNoiseStdDeg), nameof(JitterEnabled), nameof(JitterPpm),
            nameof(DistortionEnabled), nameof(GainDb), nameof(SaturationLevel), nameof(DcOffset),
            nameof(AgcEnabled), nameof(AgcTarget), nameof(SelectedOversample),
        }) OnPropertyChanged(n);
    }

    private static void UI(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) a();
        else d.Invoke(a);
    }

    public void Shutdown()
    {
        _sweepCts?.Cancel();
        try { _sim?.Stop(); } catch { }
        _sim = null;
    }
}
