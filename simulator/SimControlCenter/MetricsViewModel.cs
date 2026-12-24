using SimCommon;

namespace SimControlCenter;

/// <summary>PC 的接收数据对应上行，MCU 的接收数据对应下行。</summary>
public sealed class MetricsViewModel : ObservableObject
{
    private MiddlewareSnapshot _mid;
    public EndpointMetrics Upper { get; } = new(true);
    public EndpointMetrics Lower { get; } = new(false);
    public bool UpperConnected => Upper.Connected;
    public bool LowerConnected => Lower.Connected;
    public string DownloadRate => Lower.Rate;
    public string UploadRate => Upper.Rate;
    public string SessionText => UpperConnected && LowerConnected && Upper.SessionId == Lower.SessionId
        ? $"v{Upper.Version}  /  {Upper.SessionId:X8}" : "";

    public void Update(RoleSnapshot upper, RoleSnapshot lower, MiddlewareSnapshot channel)
    {
        Upper.Update(upper);
        Lower.Update(lower);
        _mid = channel;
        RaiseAll();
    }

    private static string Snr(double db, long bytes) => bytes == 0 ? "—" :
        double.IsFinite(db) ? $"{db:F1} dB" : "无噪声";
    public string DownlinkInfo => $"施加 SNR {Snr(_mid.DlAppliedSnrDb, _mid.DownlinkBytes)}  ·  采样流量 {_mid.DownlinkBps / 1000:F1} kbps";
    public string UplinkInfo => $"施加 SNR {Snr(_mid.UlAppliedSnrDb, _mid.UplinkBytes)}  ·  采样流量 {_mid.UplinkBps / 1000:F1} kbps";
    public string AdcClipText => $"削波采样  ·  下行 {_mid.DlClippedSamples} / 上行 {_mid.UlClippedSamples}";
    public string AgcText => $"AGC 增益  ·  下行 {_mid.DlAgcGain:F2} / 上行 {_mid.UlAgcGain:F2}";
    public string ChannelStats => $"FIFO 丢样  {_mid.DlDroppedSamples + _mid.UlDroppedSamples}    ·    写入背压  {_mid.BackpressureWrites} 次    ·    最大调度间隔  {_mid.MaxTickGapMs} ms";
}

public sealed class EndpointMetrics(bool upper) : ObservableObject
{
    private RoleSnapshot _snapshot;
    private AtcpStats Stats => _snapshot.Stats;
    private AtcpDiagnostics Diag => _snapshot.Diagnostics;
    private PrbsSnapshot Prbs => _snapshot.Prbs;
    public bool Present => _snapshot.Role != 0;
    public string Title => upper ? "PC  ·  上位机" : "MCU  ·  下位机";
    public bool IsUpper => upper;
    public string Direction => upper ? "上行接收" : "下行接收";
    public bool Connected => _snapshot.State == AtcpState.Connected;
    public uint SessionId => Diag.SessionId;
    public int Version => Diag.ProtocolVersion;
    public string State => _snapshot.State switch
    {
        AtcpState.Connected => "已连接",
        AtcpState.Connecting => "握手中",
        AtcpState.Reconnecting => "重连中",
        AtcpState.Disconnected => "已断开",
        _ => "未连接"
    };
    public string Rate => Connected ? $"{_snapshot.GoodputBps / 1000:F2} kbps" : "— kbps";
    public string Rtt => Connected && Stats.RttMsAvg > 0 ? $"{Stats.RttMsAvg:F0} ms" : "—";
    public string Snr => Connected ? $"{Stats.SnrDb:F1} dB" : "—";
    public string SnrAverage => Connected ? $"平滑 SNR {Stats.SnrEma:F1} dB" : "等待链路数据";
    public int Quality => Connected ? _snapshot.LinkQuality : 0;
    public string QualityText => Connected ? $"链路质量   {Quality} / 100" : "链路质量   —";
    public double SignalPercent => _snapshot.RxRms > 0
        ? Math.Clamp((20 * Math.Log10(_snapshot.RxRms) + 60) / 60 * 100, 0, 100) : 0;
    public string Signal => _snapshot.RxRms > 0 ? $"接收电平   {20 * Math.Log10(_snapshot.RxRms):F1} dBFS" : "接收电平   —";
    public string Throughput => Connected ? $"{Stats.ThroughputBps / 1000:F2} kbps" : "—";
    public string Data => Present ? $"{TransferViewModel.FormatBytes(_snapshot.ReceivedBytes)}  ·  发 {_snapshot.AppSent} / 收 {_snapshot.AppReceived} 条" : "—";
    public string Frames => Present ? $"发 {Stats.FramesSent} / 收 {Stats.FramesReceived}  ·  重传 {Stats.RetransmitCount}  ·  丢 ACK {Stats.AckMissCount}" : "—";
    public string Modulation => !Connected ? "—" : $"{Stats.QamOrderCurrent}-QAM  ·  实发 " +
        (Diag.LastDataOrder > 0 ? $"{Diag.LastDataOrder} 阶" : "—") + $"  ·  聚合 ≤ {Diag.MaxCodewords}  ·  可发 {Diag.TxCredit}";
    public string Decode => Present ? $"同步 {Diag.SyncFailures}  ·  数据 {Diag.DataFailures}  ·  控制 {Diag.ControlFailures}  ·  握手 {Diag.HandshakeFailures}" : "—";
    public string Timing => Present ? $"时钟 {Diag.ClockOffsetPpm:F1} ppm  ·  重连 {Stats.ReconnectCount} 次" : "—";
    public string Diagnostics => !Present ? "—" : Diag.LastError != 0 ? $"{(AtcpStatus)Diag.LastError}" :
        $"实例 {TransferViewModel.FormatBytes((long)Diag.InstanceBytes)}  ·  捎带 ACK {Diag.PiggybackAcks}  ·  换档 {Diag.RateChanges}";
    public string PrbsStats => Prbs.FramesSent + Prbs.FramesReceived == 0 ? "暂无测试流量" :
        $"发 {Prbs.FramesSent} / 收 {Prbs.FramesReceived}  ·  缺口 {Prbs.SeqGaps}  ·  重复或迟到 {Prbs.RepeatedOrLate}";
    public string Ber => Prbs.BitsChecked > 0 ? $"{Prbs.DeliveredBer:E2}  ·  {Prbs.BitErrors} / {Prbs.BitsChecked} bit" : "暂无校验数据";

    internal void Update(RoleSnapshot snapshot)
    {
        _snapshot = snapshot;
        RaiseAll();
    }
}
