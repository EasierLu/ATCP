/*
 * RoleTelemetry.cs - 角色遥测 DTO 与文件 IPC
 *
 * 用于将上位机/下位机（作为独立子进程运行，规避 ATCP 库“单实例/单进程”限制）
 * 的运行指标以 JSON 文件形式回报给 GUI 控制中心。
 *
 * 说明：ATCP 库在单进程内运行两个实例会因共享全局/堆状态而崩溃，故上/下位机
 *       各自独立进程运行；GUI 进程仅内嵌无 ATCP 依赖的中间件（信道模型）。
 */

using System.Text.Json;

namespace SimCommon;

/// <summary>可 JSON 序列化的角色遥测快照（跨进程传输）。</summary>
public sealed class RoleTelemetryDto
{
    public string Role { get; set; } = "?";
    public string State { get; set; } = "Idle";
    public int LinkQuality { get; set; }

    public float SnrDb { get; set; }
    public float SnrEma { get; set; }
    public float ThroughputBps { get; set; }
    public float RttMsAvg { get; set; }
    public float Ber { get; set; }
    public uint FramesSent { get; set; }
    public uint FramesReceived { get; set; }
    public uint RetransmitCount { get; set; }
    public uint AckMissCount { get; set; }
    public int QamOrderCurrent { get; set; }

    public long AppSent { get; set; }
    public long AppReceived { get; set; }
    public double TxRms { get; set; }
    public double RxRms { get; set; }
    public double GoodputBps { get; set; }

    public bool PrbsMode { get; set; }
    public long PrbsFramesSent { get; set; }
    public long PrbsFramesReceived { get; set; }
    public long PrbsSeqGaps { get; set; }
    public long PrbsBitsChecked { get; set; }
    public long PrbsBitErrors { get; set; }
    public double PrbsDeliveredBer { get; set; }

    public static RoleTelemetryDto From(RoleSnapshot s) => new()
    {
        Role = s.Role.ToString(),
        State = s.State.ToString(),
        LinkQuality = s.LinkQuality,
        SnrDb = F(s.Stats.SnrDb),
        SnrEma = F(s.Stats.SnrEma),
        ThroughputBps = F(s.Stats.ThroughputBps),
        RttMsAvg = F(s.Stats.RttMsAvg),
        Ber = F(s.Stats.Ber),
        FramesSent = s.Stats.FramesSent,
        FramesReceived = s.Stats.FramesReceived,
        RetransmitCount = s.Stats.RetransmitCount,
        AckMissCount = s.Stats.AckMissCount,
        QamOrderCurrent = s.Stats.QamOrderCurrent,
        AppSent = s.AppSent,
        AppReceived = s.AppReceived,
        TxRms = D(s.TxRms),
        RxRms = D(s.RxRms),
        GoodputBps = D(s.GoodputBps),
        PrbsMode = s.PrbsMode,
        PrbsFramesSent = s.Prbs.FramesSent,
        PrbsFramesReceived = s.Prbs.FramesReceived,
        PrbsSeqGaps = s.Prbs.SeqGaps,
        PrbsBitsChecked = s.Prbs.BitsChecked,
        PrbsBitErrors = s.Prbs.BitErrors,
        PrbsDeliveredBer = D(s.Prbs.DeliveredBer),
    };

    // 衛生化：非有限值（NaN/Inf，如初始无信号时 SnrDb=-Inf）会使 System.Text.Json 抛异常，归零。
    private static float F(float v) => float.IsFinite(v) ? v : 0f;
    private static double D(double v) => double.IsFinite(v) ? v : 0.0;

    /// <summary>还原为 RoleSnapshot（GUI 侧复用 MetricsViewModel）。</summary>
    public RoleSnapshot ToSnapshot()
    {
        var state = Enum.TryParse<AtcpState>(State, out var st) ? st : AtcpState.Idle;
        var stats = new AtcpStats
        {
            Ber = Ber, SnrDb = SnrDb, SnrEma = SnrEma, ThroughputBps = ThroughputBps, RttMsAvg = RttMsAvg,
            FramesSent = FramesSent, FramesReceived = FramesReceived,
            RetransmitCount = RetransmitCount, AckMissCount = AckMissCount,
            QamOrderCurrent = QamOrderCurrent, LinkQualityScore = LinkQuality,
        };
        var prbs = new PrbsSnapshot(PrbsFramesSent, PrbsFramesReceived, PrbsSeqGaps,
            PrbsBitsChecked, PrbsBitErrors, 0, PrbsDeliveredBer);
        char role = string.IsNullOrEmpty(Role) ? '?' : Role[0];
        return new RoleSnapshot(role, state, LinkQuality, stats,
            AppSent, AppReceived, TxRms, RxRms, GoodputBps, PrbsMode, prbs);
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>原子地写入遥测文件（先写临时文件再改名，避免读到半截）。</summary>
    public void WriteToFile(string path)
    {
        try
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* 忽略瞬时 IO 错误 */ }
    }

    /// <summary>读取并解析遥测文件（失败返回 null）。</summary>
    public static RoleTelemetryDto? TryReadFromFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<RoleTelemetryDto>(json, JsonOpts);
        }
        catch { return null; }
    }
}
