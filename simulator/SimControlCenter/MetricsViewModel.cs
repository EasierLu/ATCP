using SimCommon;

namespace SimControlCenter;

/// <summary>
/// 实时指标视图模型：持有三个引擎的快照，暴露格式化只读属性供 GUI 绑定。
/// 每个刷新周期整体更新（RaiseAll），避免大量单属性通知样板。
/// </summary>
public sealed class MetricsViewModel : ObservableObject
{
    private RoleSnapshot _up;
    private RoleSnapshot _low;
    private MiddlewareSnapshot _mid;

    public void Update(RoleSnapshot up, RoleSnapshot low, MiddlewareSnapshot mid)
    {
        _up = up; _low = low; _mid = mid;
        RaiseAll();
    }

    private static string FmtDb(double db) =>
        double.IsPositiveInfinity(db) ? "∞ (无噪声)" :
        double.IsNegativeInfinity(db) ? "—" : $"{db:F1} dB";

    private static double Dbfs(double rms) => 20.0 * Math.Log10(rms + 1e-9);
    private static double DbfsToPercent(double db) => Math.Clamp((db + 60.0) / 60.0 * 100.0, 0, 100);

    private static string Modulation(RoleSnapshot s)
    {
        var d = s.Diagnostics;
        int profile = s.Stats.QamOrderCurrent;
        string order = profile == 0 ? "—" : $"{profile}-QAM";
        if (d.LastDataOrder > 0 && d.LastDataOrder != profile)
            order = $"档位 {profile} · 实发 {d.LastDataOrder}-QAM";
        if (d.ProtocolVersion == 0)
            return d.LastError == 0 ? order : $"{(AtcpStatus)d.LastError}" +
                (d.PeerProtocolVersion > 0 ? $" · 对端 v{d.PeerProtocolVersion}" : "");
        return $"{order} · v{d.ProtocolVersion} · 聚合 ≤{d.MaxCodewords} · 可发 {d.TxCredit}";
    }

    private static string DecodeStats(AtcpDiagnostics d)
        => $"失败  同步 {d.SyncFailures} / 数据 {d.DataFailures} / 控制 {d.ControlFailures} · 时钟 {d.ClockOffsetPpm:F1} ppm";
    public string UpperDecodeText => DecodeStats(_up.Diagnostics);
    public string LowerDecodeText => DecodeStats(_low.Diagnostics);

    /* ===================== 上位机 ===================== */
    public string UpperState => _up.State.ToString();
    public bool UpperConnected => _up.State == AtcpState.Connected;
    public int UpperLinkQuality => _up.LinkQuality;
    public string UpperSnrText => $"{_up.Stats.SnrDb:F1} dB (EMA {_up.Stats.SnrEma:F1})";
    public string UpperGoodputText => $"{_up.GoodputBps / 1000.0:F2} kbps";
    public string UpperThroughputText => $"{_up.Stats.ThroughputBps / 1000.0:F2} kbps";
    public string UpperRttText => $"{_up.Stats.RttMsAvg:F0} ms";
    public string UpperFramesText => $"发 {_up.Stats.FramesSent} / 收 {_up.Stats.FramesReceived}";
    public string UpperRetransText => $"{_up.Stats.RetransmitCount} (丢ACK {_up.Stats.AckMissCount})";
    public string UpperQamText => Modulation(_up);
    public string UpperAppText => $"发 {_up.AppSent} / 收 {_up.AppReceived}";
    public double UpperSignalPercent => DbfsToPercent(Dbfs(_up.RxRms));
    public string UpperSignalText => $"{Dbfs(_up.RxRms):F1} dBFS (RMS {_up.RxRms:F3})";
    public string UpperBerText => _up.PrbsMode && _up.Prbs.BitsChecked > 0
        ? $"{_up.Prbs.DeliveredBer:E2} (PRBS 接收 L→U)"
        : "暂无校验数据";
    public string UpperPrbsText => _up.PrbsMode
        ? $"发送 {_up.Prbs.FramesSent} / 收帧 {_up.Prbs.FramesReceived} 缺口 {_up.Prbs.SeqGaps} 重复或迟到 {_up.Prbs.RepeatedOrLate} 误比特 {_up.Prbs.BitErrors}/{_up.Prbs.BitsChecked}"
        : "";

    /* ===================== 下位机 ===================== */
    public string LowerState => _low.State.ToString();
    public bool LowerConnected => _low.State == AtcpState.Connected;
    public int LowerLinkQuality => _low.LinkQuality;
    public string LowerSnrText => $"{_low.Stats.SnrDb:F1} dB (EMA {_low.Stats.SnrEma:F1})";
    public string LowerGoodputText => $"{_low.GoodputBps / 1000.0:F2} kbps";
    public string LowerThroughputText => $"{_low.Stats.ThroughputBps / 1000.0:F2} kbps";
    public string LowerRttText => $"{_low.Stats.RttMsAvg:F0} ms";
    public string LowerFramesText => $"发 {_low.Stats.FramesSent} / 收 {_low.Stats.FramesReceived}";
    public string LowerRetransText => $"{_low.Stats.RetransmitCount} (丢ACK {_low.Stats.AckMissCount})";
    public string LowerQamText => Modulation(_low);
    public string LowerAppText => $"发 {_low.AppSent} / 收 {_low.AppReceived}";
    public double LowerSignalPercent => DbfsToPercent(Dbfs(_low.RxRms));
    public string LowerSignalText => $"{Dbfs(_low.RxRms):F1} dBFS (RMS {_low.RxRms:F3})";
    public string LowerBerText => _low.PrbsMode && _low.Prbs.BitsChecked > 0
        ? $"{_low.Prbs.DeliveredBer:E2} (PRBS 接收 U→L)"
        : "暂无校验数据";
    public string LowerPrbsText => _low.PrbsMode
        ? $"发送 {_low.Prbs.FramesSent} / 收帧 {_low.Prbs.FramesReceived} 缺口 {_low.Prbs.SeqGaps} 重复或迟到 {_low.Prbs.RepeatedOrLate} 误比特 {_low.Prbs.BitErrors}/{_low.Prbs.BitsChecked}"
        : "";

    /* ===================== 中间件 / 信道 ===================== */
    public string MidDlThroughputText => $"{_mid.DownlinkBps / 1000.0:F1} kbps";
    public string MidUlThroughputText => $"{_mid.UplinkBps / 1000.0:F1} kbps";
    public string MidDlSnrText => FmtDb(_mid.DlAppliedSnrDb);
    public string MidUlSnrText => FmtDb(_mid.UlAppliedSnrDb);
    public string MidDlPowerText => $"信号 {_mid.DlSignalDb:F1} dB / 噪声 {NoiseDb(_mid.DlNoiseDb)}";
    public string MidUlPowerText => $"信号 {_mid.UlSignalDb:F1} dB / 噪声 {NoiseDb(_mid.UlNoiseDb)}";
    public string AdcClipText => $"削波采样数  下行 {_mid.DlClippedSamples} / 上行 {_mid.UlClippedSamples}";
    public string MidAgcText => $"下行 {_mid.DlAgcGain:F2} / 上行 {_mid.UlAgcGain:F2}";
    public string MidBytesText => $"下行 {_mid.DownlinkBytes / 1024} KB / 上行 {_mid.UplinkBytes / 1024} KB · FIFO 丢失 {_mid.DlDroppedSamples + _mid.UlDroppedSamples} 采样 · 最大间隔 {_mid.MaxTickGapMs} ms";

    private static string NoiseDb(double db) =>
        double.IsNegativeInfinity(db) ? "—" : $"{db:F1} dB";
}
