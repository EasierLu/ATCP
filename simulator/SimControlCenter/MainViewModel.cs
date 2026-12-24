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
    double TargetSnrDb, double LibSnrDb, double GoodputKbps,
    long Retransmits, long SeqGaps, double DeliveredBer, int QamOrder, long ElapsedMs, bool SampleClock, int SampleRate, int Carriers, int LowerPpm, int PayloadBytes, double PayloadKbps,
    int AdcBits, int AdcGain, long ClippedSamples)
{
    internal static SweepRow Measure(double target, RoleSnapshot u0, RoleSnapshot d0,
        RoleSnapshot u1, RoleSnapshot d1, LoopbackSimulator sim, long clipped)
    {
        long ms = d1.TimeMs - d0.TimeMs;
        long bits = d1.Prbs.BitsChecked - d0.Prbs.BitsChecked;
        long errors = d1.Prbs.BitErrors - d0.Prbs.BitErrors;
        int order = u1.Diagnostics.LastDataOrder;
        return new SweepRow(Math.Round(target, 2), Math.Round(d1.Stats.SnrDb, 1),
            ms > 0 ? Math.Round((d1.ReceivedBytes - d0.ReceivedBytes) * 8.0 / ms, 2) : double.NaN,
            unchecked(u1.Stats.RetransmitCount - u0.Stats.RetransmitCount),
            d1.Prbs.SeqGaps - d0.Prbs.SeqGaps, bits > 0 ? (double)errors / bits : double.NaN,
            order > 0 ? order : u1.Stats.QamOrderCurrent, ms, sim.SampleClockStepMs > 0,
            sim.SampleRate, sim.CarrierCount, sim.ClockOffsetPpm, sim.PrbsPayloadBytes,
            ms > 0 ? Math.Round((double)bits / ms, 2) : double.NaN,
            sim.Channel.Channel.AdcBits, sim.Channel.Channel.AdcGain, clipped);
    }
}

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
    public bool IsRunning { get => _isRunning; private set { if (SetField(ref _isRunning, value)) { OnPropertyChanged(nameof(NotRunning)); OnPropertyChanged(nameof(CanSetClockOffset)); RaiseCommands(); } } }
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

    public int[] PrbsSizes { get; } = { 56, 64, 256, 512, 2040, 8184 };
    private int _prbsPayload = 64;
    public int PrbsPayloadBytes { get => _prbsPayload; set => SetField(ref _prbsPayload, value); }

    public int[] QamOrders { get; } = { 4, 16, 64, 256, 512, 1024, 2048, 4096 };
    private bool _adaptiveRate = true, _sampleClock;
    public bool AdaptiveRate { get => _adaptiveRate; set => SetField(ref _adaptiveRate, value); }
    public bool SampleClock
    {
        get => _sampleClock;
        set { if (SetField(ref _sampleClock, value)) OnPropertyChanged(nameof(CanSetClockOffset)); }
    }
    public bool CanSetClockOffset => SampleClock && NotRunning;
    public int[] CarrierCounts { get; } = { 199, 204, 227 };
    private int _carriers = 199;
    public int SelectedCarriers { get => _carriers; set => SetField(ref _carriers, value); }
    public int[] ClockOffsets { get; } = { -200, -100, -50, 0, 50, 100, 200 };
    private int _clockOffset;
    public int ClockOffsetPpm { get => _clockOffset; set => SetField(ref _clockOffset, value); }
    private int _selectedQam = 16;
    public int SelectedQamOrder { get => _selectedQam; set => SetField(ref _selectedQam, value); }

    public ChannelPreset[] Presets { get; } = (ChannelPreset[])Enum.GetValues(typeof(ChannelPreset));
    private ChannelPreset _selectedPreset = ChannelPreset.Clean;
    public ChannelPreset SelectedPreset { get => _selectedPreset; set => SetField(ref _selectedPreset, value); }

    public FadingType[] FadingTypes { get; } = (FadingType[])Enum.GetValues(typeof(FadingType));
    public int[] AdcBitOptions { get; } = { 0, 8, 10, 12, 16, 24 };
    public int[] AdcGainOptions { get; } = { 1, 2, 4, 8, 16 };
    public int AdcBits { get => _channel.AdcBits; set { _channel.AdcBits = value; OnPropertyChanged(); } }
    public int AdcGain { get => _channel.AdcGain; set { _channel.AdcGain = value; OnPropertyChanged(); } }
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
        cfg.MaxQamOrder = Math.Max(cfg.MaxQamOrder, cfg.QamOrder);
        cfg.AdaptiveModulation = AdaptiveRate ? 1 : 0;
        cfg.SubHigh = cfg.SubLow + SelectedCarriers - 1;
        _upGoodput.Clear();
        _lowGoodput.Clear();
        _upSnr.Clear();
        _lowSnr.Clear();

        try
        {
            _sim = new LoopbackSimulator(_channel, mode, cfg, prbsPayload: PrbsPayloadBytes)
            {
                Logger = EnqueueLog, SampleClockStepMs = SampleClock ? 10 : 0,
                ClockOffsetPpm = SampleClock ? ClockOffsetPpm : 0
            };
            EnqueueLog(SampleClock ? $"[时基] 每轮 10 ms 连续采样，下位机时钟偏差 {ClockOffsetPpm} ppm"
                                    : "[时基] 不限速逻辑回环，吞吐按程序运行时间计");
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
            var eng = upper ? (RoleEngine?)sim.Upper : sim.Lower;
            if (eng == null) { EnqueueLog("[文件] 引擎未就绪。"); return; }
            string name = Path.GetFileName(dlg.FileName);
            var result = eng.TrySendFile(dlg.FileName);
            EnqueueLog(result switch
            {
                FileQueueResult.Queued => $"[文件] {(upper ? "上位机→下位机" : "下位机→上位机")} 已排队发送 {name}",
                FileQueueResult.Full => $"[文件] 队列已满，最多等待 {RoleEngine.FileQueueLimit} 个文件。{name} 未入队",
                FileQueueResult.TooLarge => $"[文件] {name} 超出 AFT1 的 4 GiB − 1 字节限制",
                _ => $"[文件] {name} 未入队 ({result})"
            });
        }
        catch (Exception ex) { EnqueueLog($"[文件] 读取失败: {ex.Message}"); }
    }

    private void ResetFileTexts()
    {
        U2LTxText = U2LRxText = L2UTxText = L2URxText = "—";
        U2LTxPercent = U2LRxPercent = L2UTxPercent = L2URxPercent = 0;
    }

    /* ===================== SNR 扫描 ===================== */
    private async void RunSweep()
    {
        if (!IsRunning || !(ModeIsPrbs || StressMode) || IsSweeping || _stopping) return;
        var sim = _sim;
        if (sim?.Upper is not { } upper || sim.Lower is not { } lower || !sim.Ready)
        {
            EnqueueLog("[扫描] 仿真尚未就绪。");
            return;
        }
        double start = SweepStartDb, stop = SweepStopDb, step = SweepStepDb;
        double dwell = SweepDwellSec;
        if (!(start >= 0 && stop <= 60 && start <= stop && step >= 0.01 && double.IsFinite(step) &&
              dwell > 0 && dwell * 1000 <= int.MaxValue))
        {
            EnqueueLog("[扫描] SNR 需在 0 到 60 dB 内递增，步长至少 0.01 dB，驻留时间须为正数。");
            return;
        }
        using var cancel = new CancellationTokenSource();
        _sweepCts = cancel;
        IsSweeping = true;
        SweepResults.Clear();
        ExportCsvCommand.RaiseCanExecuteChanged();
        EnqueueLog($"[扫描] 开始 {start} 到 {stop} dB，步长 {step} dB，每档 {dwell}s");
        try
        {
            var ct = cancel.Token;
            ChannelEnabled = AwgnEnabled = true;
            for (double snr = start; snr <= stop + 1e-6; snr += step)
            {
                ct.ThrowIfCancellationRequested();
                SnrDb = Math.Round(snr, 2);
                long clips = sim.Channel.GetSnapshot().DlClippedSamples;
                var d0 = lower.GetSnapshot();
                var u0 = upper.GetSnapshot();
                RoleSnapshot d1;
                do
                {
                    await Task.Delay(25, ct);
                    if (!sim.Ready || _sim != sim) throw new OperationCanceledException();
                    d1 = lower.GetSnapshot();
                } while (d1.TimeMs - d0.TimeMs < dwell * 1000);

                // 按整个驻留窗口求下行速率。重传取发送端，交付和误码取接收端。
                SweepResults.Add(SweepRow.Measure(snr, u0, d0, upper.GetSnapshot(), d1, sim,
                    sim.Channel.GetSnapshot().DlClippedSamples - clips));
                ExportCsvCommand.RaiseCanExecuteChanged();
            }
            EnqueueLog("[扫描] 完成。");
        }
        catch (OperationCanceledException) { EnqueueLog("[扫描] 已停止。"); }
        catch (Exception ex) { EnqueueLog($"[扫描] 异常 {ex.Message}"); }
        finally
        {
            _sweepCts = null;
            IsSweeping = false;
        }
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
            sw.WriteLine("TargetSNR_dB,LibSNR_dB,Goodput_kbps,Retransmits,SeqGaps,DeliveredBER,LastQAM,Elapsed_ms,SampleClock,SampleRate_Hz,Carriers,Lower_ppm,PrbsPayload_bytes,PrbsPayload_kbps,ADC_bits,ADC_gain,DlClipped_samples");
            foreach (var r in SweepResults)
                sw.WriteLine(FormattableString.Invariant($"{r.TargetSnrDb},{r.LibSnrDb},{r.GoodputKbps},{r.Retransmits},{r.SeqGaps},{r.DeliveredBer:E3},{r.QamOrder},{r.ElapsedMs},{r.SampleClock},{r.SampleRate},{r.Carriers},{r.LowerPpm},{r.PayloadBytes},{r.PayloadKbps},{r.AdcBits},{r.AdcGain},{r.ClippedSamples}"));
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
            if (uf.Hashing) U2LTxText = $"计算摘要 {uf.TxName}";
            if (uf.Queued > 0) U2LTxText += $" · 待发 {uf.Queued}";
            (U2LRxText, U2LRxPercent) = FmtRx(lf.RxName, lf.RxReceived, lf.RxTotal, lf.RxComplete, lf.RxVerified, lf.RxSavedPath);
            // 下→上：下位机发送(lf.Tx) + 上位机接收(uf.Rx)
            (L2UTxText, L2UTxPercent) = FmtTx(lf.TxActive, lf.TxName, lf.TxSent, lf.TxTotal);
            if (lf.Hashing) L2UTxText = $"计算摘要 {lf.TxName}";
            if (lf.Queued > 0) L2UTxText += $" · 待发 {lf.Queued}";
            (L2URxText, L2URxPercent) = FmtRx(uf.RxName, uf.RxReceived, uf.RxTotal, uf.RxComplete, uf.RxVerified, uf.RxSavedPath);
        }
    }

    private static (string, double) FmtTx(bool active, string name, long sent, long total)
    {
        if (total <= 0) return active ? ("准备中…", 0) :
            string.IsNullOrEmpty(name) ? ("—", 0) : ($"{name} 空文件已提交", 100);
        double pct = Math.Min(100.0, sent * 100.0 / total);
        string tail = sent >= total ? "已提交到本地发送队列" : "发送中";
        return ($"{name}: {FmtBytes(sent)}/{FmtBytes(total)} ({pct:F0}%) {tail}", pct);
    }

    private static (string, double) FmtRx(string name, long recv, long total, bool complete, bool verified, string saved)
    {
        if (total <= 0 && !complete) return ("—", 0);
        double pct = total > 0 ? Math.Min(100.0, recv * 100.0 / total) : 0;
        if (complete)
        {
            string vr = verified ? "完整性一致 ✓" : "完整性不一致 ✗";
            string sp = string.IsNullOrEmpty(saved) ? (verified ? "，保存失败" : "") : $" → {Path.GetFileName(saved)}";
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
