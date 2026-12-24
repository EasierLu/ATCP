using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using SimCommon;

namespace SimControlCenter;

/// <summary>SNR 扫描结果行。</summary>
public sealed record SweepRow(
    double TargetSnrDb, double LibSnrDb, double GoodputKbps,
    long Retransmits, long SeqGaps, double DeliveredBer, int QamOrder, long ElapsedMs, bool SampleClock, int SampleRate, int Carriers, int LowerPpm, int PayloadBytes, double PayloadKbps,
    int AdcBits, int AdcGain, long ClippedSamples)
{
    public string BerText => double.IsFinite(DeliveredBer) ? DeliveredBer.ToString("E2") : "—";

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
            ms > 0 ? Math.Round((d1.PrbsPayloadReceived - d0.PrbsPayloadReceived) * 8.0 / ms, 2) : double.NaN,
            sim.Channel.Channel.AdcBits, sim.Channel.Channel.AdcGain, clipped);
    }
}

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _sweepCts;
    private string _start = "12", _stop = "40", _step = "4", _dwell = "4";
    private string _sweepStatus = "尚未扫描";
    private double _sweepPercent;
    private readonly record struct SweepPlan(double Start, double Step, double Seconds, int Points);
    public ObservableCollection<SweepRow> SweepResults { get; } = new();
    public bool IsSweeping => _sweepCts != null;
    public string SweepStartDb { get => _start; set { if (SetField(ref _start, value)) SweepChanged(); } }
    public string SweepStopDb { get => _stop; set { if (SetField(ref _stop, value)) SweepChanged(); } }
    public string SweepStepDb { get => _step; set { if (SetField(ref _step, value)) SweepChanged(); } }
    public string SweepDwellSec { get => _dwell; set { if (SetField(ref _dwell, value)) SweepChanged(); } }
    public string SweepStatus { get => _sweepStatus; private set => SetField(ref _sweepStatus, value); }
    public double SweepPercent { get => _sweepPercent; private set => SetField(ref _sweepPercent, value); }
    public bool SweepValid => ReadPlan(out _) == "";
    public string SweepHint
    {
        get
        {
            var error = ReadPlan(out var plan);
            if (error != "") return error;
            if (Blackout) return "请先恢复线路。";
            if (HasActiveTransfers) return "文件传输结束后可开始扫描。";
            if (IsSweeping) return "扫描期间暂停手动收发和信道调整，结束后恢复原设置。";
            return $"{plan.Points} 个测点  ·  驻留共 {plan.Points * plan.Seconds:0.##} 秒  ·  " +
                (TrafficMode == RoleMode.Stress ? "使用双向压测，记录下行结果" : "自动使用下行 PRBS") +
                "，结束后恢复原设置。";
        }
    }

    private void SweepChanged()
    {
        OnPropertyChanged(nameof(SweepHint));
        OnPropertyChanged(nameof(SweepValid));
        OnPropertyChanged(nameof(IsSweeping));
        RunSweepCommand.RaiseCanExecuteChanged();
    }

    private string ReadPlan(out SweepPlan plan)
    {
        static bool Read(string s, out double n) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out n) && double.IsFinite(n);
        plan = default;
        if (!Read(SweepStartDb, out var start) || !Read(SweepStopDb, out var stop) ||
            start < 0 || stop > 60 || start > stop)
            return "起止 SNR 应在 0 到 60 dB 内，终点不能小于起点。";
        if (!Read(SweepStepDb, out var step) || step < 0.01 || step > 60)
            return "步长应在 0.01 到 60 dB 之间。";
        if (!Read(SweepDwellSec, out var dwell) || dwell <= 0 || dwell * 1000 > int.MaxValue)
            return "请输入有效的正数驻留时间，单位为秒。";
        plan = new(start, step, dwell, 1 + (int)Math.Floor((stop - start) / step + 1e-8));
        return "";
    }

    private async void RunSweep()
    {
        if (!RunSweepCommand.CanExecute(null) || ReadPlan(out var plan) != "" || !EnsureRunning()) return;
        var sim = _sim!;
        var old = (TrafficMode, ChannelEnabled, AwgnEnabled, SnrDb);
        using var cancel = new CancellationTokenSource();
        _sweepCts = cancel;
        var ct = cancel.Token;
        SweepPercent = 0;
        SweepStatus = "等待双端连接和首帧 PRBS…";
        SweepChanged();
        NotifyAvailability();
        try
        {
            long initial = sim.Lower?.GetSnapshot().Prbs.FramesReceived ?? 0;
            if (!PrbsActive) TrafficMode = RoleMode.Prbs;
            long deadline = Environment.TickCount64 + 20000;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (sim.Error != null) throw new InvalidOperationException(sim.Error);
                if (sim.Ready && sim.Upper?.GetSnapshot().State == AtcpState.Connected &&
                    sim.Lower?.GetSnapshot() is { State: AtcpState.Connected } snapshot &&
                    snapshot.Prbs.FramesReceived > initial) break;
                if (Environment.TickCount64 > deadline)
                    throw new TimeoutException("未收到 PRBS，请检查信道损伤和调制参数。");
                await Task.Delay(25, ct);
            }

            var upper = sim.Upper!;
            var lower = sim.Lower!;
            SweepResults.Clear();
            ExportCsvCommand.RaiseCanExecuteChanged();
            ChannelEnabled = AwgnEnabled = true;
            Inform($"开始 SNR 扫描，共 {plan.Points} 档，每档 {plan.Seconds} 秒。");
            for (int i = 0; i < plan.Points; i++)
            {
                ct.ThrowIfCancellationRequested();
                double target = Math.Round(plan.Start + i * plan.Step, 2);
                SnrDb = target;
                SweepStatus = $"测点 {i + 1} / {plan.Points}   ·   {target:0.##} dB";
                long clips = sim.Channel.GetSnapshot().DlClippedSamples;
                var d0 = lower.GetSnapshot();
                var u0 = upper.GetSnapshot();
                RoleSnapshot d1;
                double fraction;
                do
                {
                    await Task.Delay(25, ct);
                    if (!sim.Ready || _sim != sim) throw new OperationCanceledException();
                    d1 = lower.GetSnapshot();
                    fraction = (d1.TimeMs - d0.TimeMs) / (plan.Seconds * 1000);
                    SweepPercent = 100.0 * (i + Math.Min(1, fraction)) / plan.Points;
                } while (fraction < 1);
                ct.ThrowIfCancellationRequested();
                SweepResults.Add(SweepRow.Measure(target, u0, d0, upper.GetSnapshot(), d1, sim,
                    sim.Channel.GetSnapshot().DlClippedSamples - clips));
                ExportCsvCommand.RaiseCanExecuteChanged();
            }
            SweepStatus = $"扫描完成  ·  {SweepResults.Count} 个测点";
            Inform(SweepStatus);
        }
        catch (OperationCanceledException)
        {
            SweepStatus = $"扫描已取消  ·  保留 {SweepResults.Count} 个完整测点";
            Inform(SweepStatus);
        }
        catch (Exception ex)
        {
            SweepStatus = $"扫描失败，{ex.Message}";
            Inform(SweepStatus, true);
        }
        finally
        {
            (TrafficMode, ChannelEnabled, AwgnEnabled, SnrDb) = old;
            _sweepCts = null;
            SweepChanged();
            NotifyAvailability();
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

            WriteCsv(dlg.FileName);
            Inform($"已保存 {SweepResults.Count} 行到 {dlg.FileName}");
        }
        catch (Exception ex) { Inform($"导出失败，{ex.Message}", true); }
    }

    internal void WriteCsv(string path)
    {
        using var sw = new StreamWriter(path, false, System.Text.Encoding.UTF8);
        sw.WriteLine("TargetSNR_dB,LibSNR_dB,Goodput_kbps,Retransmits,SeqGaps,DeliveredBER,LastQAM,Elapsed_ms,SampleClock,SampleRate_Hz,Carriers,Lower_ppm,PrbsPayload_bytes,PrbsPayload_kbps,ADC_bits,ADC_gain,DlClipped_samples");
        foreach (var r in SweepResults)
            sw.WriteLine(FormattableString.Invariant($"{r.TargetSnrDb},{r.LibSnrDb},{r.GoodputKbps},{r.Retransmits},{r.SeqGaps},{r.DeliveredBer:E3},{r.QamOrder},{r.ElapsedMs},{r.SampleClock},{r.SampleRate},{r.Carriers},{r.LowerPpm},{r.PayloadBytes},{r.PayloadKbps},{r.AdcBits},{r.AdcGain},{r.ClippedSamples}"));
    }
}
