/*
 * ChannelConfig.cs - 信道损伤模型配置
 *
 * 描述内存信道对双向基带采样施加的物理层损伤参数。
 * 所有字段可由 GUI 实时调整；ChannelModel 在每个数据块开始时读取（允许良性竞争）。
 * 多径抽头以 volatile 引用整体替换，保证读取原子性。
 */

namespace SimCommon;

/// <summary>衰落类型。</summary>
public enum FadingType
{
    None = 0,
    Rayleigh = 1,   // 无直射径（瑞利）
    Rician = 2,     // 有直射径（莱斯）
}

/// <summary>多径抽头：以原始采样为单位的时延 + 线性增益。</summary>
public readonly record struct MultipathTap(int DelaySamples, double GainLinear);

/// <summary>常用信道场景预设。</summary>
public enum ChannelPreset
{
    Clean = 0,        // 理想信道
    MildIndoor = 1,   // 轻度室内多径
    UrbanMultipath = 2, // 城市多径 + 衰落
    Harsh = 3,        // 恶劣信道（强多径 + 低 SNR + 抖动）
}

/// <summary>
/// 信道损伤配置。可被 GUI 实时修改；模型按块读取快照语义。
/// </summary>
public sealed class ChannelConfig
{
    /* ===== 主开关 ===== */
    /// <summary>是否启用信道模型。false = 直通（仅拷贝）。</summary>
    public bool Enabled { get; set; } = true;

    /* ===== 加性高斯白噪声 (AWGN) ===== */
    public bool AwgnEnabled { get; set; } = true;
    /// <summary>目标信噪比 (dB)，作用于原始采样率。&gt;= 60 视为无噪声。</summary>
    public double SnrDb { get; set; } = 30.0;

    /// <summary>接收端有符号 PCM 量化位数，0 表示浮点直通。</summary>
    public int AdcBits { get; set; }

    /// <summary>量化前线性增益，只在启用 ADC 时生效。</summary>
    public int AdcGain { get; set; } = 1;

    /* ===== 幅度失真 / 增益 ===== */
    public bool DistortionEnabled { get; set; } = false;
    /// <summary>非线性前的线性增益 (dB)。</summary>
    public double GainDb { get; set; } = 0.0;
    /// <summary>tanh 软饱和电平（软削波）。&lt;=0 表示不削波。</summary>
    public double SaturationLevel { get; set; } = 1.0;
    /// <summary>直流偏置。</summary>
    public double DcOffset { get; set; } = 0.0;

    /* ===== 自动增益控制 (移植自 agc.c) ===== */
    public bool AgcEnabled { get; set; } = false;
    public double AgcTarget { get; set; } = 0.5;

    /* ===== 多径 / 频率选择性衰落 ===== */
    public bool MultipathEnabled { get; set; } = false;
    private volatile MultipathTap[] _taps = { new(0, 1.0) };
    /// <summary>多径抽头（整体替换以保证原子性）。</summary>
    public MultipathTap[] Taps
    {
        get => _taps;
        set => _taps = (value is { Length: > 0 }) ? value : new[] { new MultipathTap(0, 1.0) };
    }

    /* ===== 慢衰落包络 ===== */
    public bool FadingEnabled { get; set; } = false;
    public FadingType Fading { get; set; } = FadingType.Rayleigh;
    /// <summary>莱斯 K 因子 (dB)。</summary>
    public double RicianKdB { get; set; } = 6.0;
    /// <summary>多普勒频率 (Hz)，决定衰落变化快慢。</summary>
    public double DopplerHz { get; set; } = 5.0;

    /* ===== 相位噪声 ===== */
    public bool PhaseNoiseEnabled { get; set; } = false;
    /// <summary>相位噪声等效抖动标准差 (度)。</summary>
    public double PhaseNoiseStdDeg { get; set; } = 2.0;

    /* ===== 时钟抖动 / 采样频偏 ===== */
    public bool JitterEnabled { get; set; } = false;
    /// <summary>时钟抖动幅度 (ppm)，驱动分数延迟随机游走。</summary>
    public double JitterPpm { get; set; } = 50.0;

    /* ===== 过采样（高精度信道处理）===== */
    /// <summary>信道内部过采样因子 (1/2/4)。非声卡采样率，仅提高连续损伤的仿真精度。</summary>
    public int OversampleFactor { get; set; } = 1;

    /* ===== 时基 ===== */
    /// <summary>原始采样率 (Hz)，用于多普勒/抖动的时间换算。</summary>
    public int SampleRate { get; set; } = 44100;

    /// <summary>应用一个场景预设（同时设置多径抽头与相关开关）。</summary>
    public void ApplyPreset(ChannelPreset preset)
    {
        switch (preset)
        {
            case ChannelPreset.Clean:
                Enabled = true; AwgnEnabled = true; SnrDb = 40.0;
                MultipathEnabled = false; FadingEnabled = false;
                PhaseNoiseEnabled = false; JitterEnabled = false; DistortionEnabled = false;
                Taps = new[] { new MultipathTap(0, 1.0) };
                break;

            case ChannelPreset.MildIndoor:
                Enabled = true; AwgnEnabled = true; SnrDb = 28.0;
                MultipathEnabled = true;
                Taps = new[]
                {
                    new MultipathTap(0, 1.0),
                    new MultipathTap(3, 0.35),
                    new MultipathTap(7, 0.15),
                };
                FadingEnabled = false;
                PhaseNoiseEnabled = true; PhaseNoiseStdDeg = 1.0;
                JitterEnabled = false; DistortionEnabled = false;
                break;

            case ChannelPreset.UrbanMultipath:
                Enabled = true; AwgnEnabled = true; SnrDb = 20.0;
                MultipathEnabled = true;
                Taps = new[]
                {
                    new MultipathTap(0, 1.0),
                    new MultipathTap(4, 0.5),
                    new MultipathTap(9, 0.32),
                    new MultipathTap(17, 0.18),
                };
                FadingEnabled = true; Fading = FadingType.Rayleigh; DopplerHz = 8.0;
                PhaseNoiseEnabled = true; PhaseNoiseStdDeg = 2.0;
                JitterEnabled = true; JitterPpm = 40.0;
                DistortionEnabled = false;
                break;

            case ChannelPreset.Harsh:
                Enabled = true; AwgnEnabled = true; SnrDb = 12.0;
                MultipathEnabled = true;
                Taps = new[]
                {
                    new MultipathTap(0, 1.0),
                    new MultipathTap(5, 0.7),
                    new MultipathTap(11, 0.5),
                    new MultipathTap(23, 0.35),
                    new MultipathTap(37, 0.2),
                };
                FadingEnabled = true; Fading = FadingType.Rayleigh; DopplerHz = 20.0;
                PhaseNoiseEnabled = true; PhaseNoiseStdDeg = 4.0;
                JitterEnabled = true; JitterPpm = 120.0;
                DistortionEnabled = true; GainDb = 3.0; SaturationLevel = 0.9;
                break;
        }
    }
}
