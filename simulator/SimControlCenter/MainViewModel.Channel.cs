using SimCommon;

namespace SimControlCenter;

public sealed partial class MainViewModel
{
    // 原生创建参数作为一份草稿编辑。运行时修改不会误报当前连接的配置。
    private sealed record Profile(int Rate = 44100, int Carriers = 199, int Qam = 16,
        bool Adaptive = true, bool SampleClock = false, int Ppm = 0)
    {
        public string Description => $"{Rate / 1000.0:0.##} kHz  ·  {Carriers} 载波  ·  " +
            (Adaptive ? $"自适应 {Qam} 阶起" : $"固定 {Qam}-QAM") + "  ·  " +
            (SampleClock ? $"连续采样 {Ppm:+0;-0;0} ppm" : "快速回环");
    }

    private Profile _activeProfile = new();
    private Profile SelectedProfile => new(SelectedSampleRate, SelectedCarriers, SelectedQamOrder,
        AdaptiveRate, SampleClock, SampleClock ? ClockOffsetPpm : 0);
    private int _selectedSampleRate = 44100, _carriers = 199, _clockOffset, _selectedQam = 16;
    private bool _adaptiveRate = true, _sampleClock;
    public int[] SampleRates { get; } = [44100, 48000, 96000, 192000];
    public int[] QamOrders { get; } = [4, 16, 64, 256, 512, 1024, 2048, 4096];
    public int[] CarrierCounts { get; } = [199, 204, 227];
    public int[] ClockOffsets { get; } = [-200, -100, -50, 0, 50, 100, 200];
    public int SelectedSampleRate { get => _selectedSampleRate; set { if (SetField(ref _selectedSampleRate, value)) ProfileChanged(); } }
    public int SelectedCarriers { get => _carriers; set { if (SetField(ref _carriers, value)) ProfileChanged(); } }
    public int SelectedQamOrder { get => _selectedQam; set { if (SetField(ref _selectedQam, value)) ProfileChanged(); } }
    public bool AdaptiveRate { get => _adaptiveRate; set { if (SetField(ref _adaptiveRate, value)) ProfileChanged(); } }
    public bool SampleClock { get => _sampleClock; set { if (SetField(ref _sampleClock, value)) ProfileChanged(); } }
    public int ClockOffsetPpm { get => _clockOffset; set { if (SetField(ref _clockOffset, value)) ProfileChanged(); } }
    public bool PendingProfile => IsRunning && _activeProfile != SelectedProfile;
    public string ProfileSummary => (IsRunning ? _activeProfile : SelectedProfile).Description;
    public string ProfilePreview => SelectedProfile.Description;
    public string ClockLabel => (IsRunning ? _activeProfile : SelectedProfile).SampleClock ? "连续采样" : "快速回环";
    public int ActiveRate => (IsRunning ? _activeProfile : SelectedProfile).Rate;
    public string ProfileTip => !IsRunning ? "启动时自动使用下方参数。" : !PendingProfile ? "当前参数已生效。" :
        HasActiveTransfers ? "文件传输结束后可应用更改并重连。" : IsSweeping ? "扫描结束后可应用更改并重连。" :
        "参数已修改。应用时将重新连接两端，当前会话统计会重置。";

    private void LoadProfile(Profile p)
    {
        SelectedSampleRate = p.Rate;
        SelectedCarriers = p.Carriers;
        SelectedQamOrder = p.Qam;
        AdaptiveRate = p.Adaptive;
        SampleClock = p.SampleClock;
        ClockOffsetPpm = p.Ppm;
    }

    private void ProfileChanged()
    {
        foreach (string property in new[] { nameof(PendingProfile), nameof(ProfilePreview),
            nameof(ProfileSummary), nameof(ClockLabel), nameof(ProfileTip), nameof(ActiveRate), nameof(SweepHint) })
            OnPropertyChanged(property);
        ApplyProfileCommand.RaiseCanExecuteChanged();
        RevertProfileCommand.RaiseCanExecuteChanged();
    }

    public Option<FadingType>[] FadingTypes { get; } =
        [new(FadingType.Rayleigh, "瑞利衰落"), new(FadingType.Rician, "莱斯衰落")];
    public string ChannelSummary => !ChannelEnabled ? "信道直通" :
        !AwgnEnabled || SnrDb >= 60 ? "无附加噪声" : $"目标 SNR  {SnrDb:0.#} dB";
    public string TapText => string.Join("  ·  ", _channel.Taps.Select(t => $"{t.DelaySamples} 点 × {t.GainLinear:0.##}"));
    public int[] AdcBitOptions { get; } = { 0, 8, 10, 12, 16, 24 };
    public int[] AdcGainOptions { get; } = { 1, 2, 4, 8, 16 };
    public int AdcBits { get => _channel.AdcBits; set { _channel.AdcBits = value; OnPropertyChanged(); } }
    public int AdcGain { get => _channel.AdcGain; set { _channel.AdcGain = value; OnPropertyChanged(); } }
    public int[] OversampleFactors { get; } = { 1, 2, 4 };

    /* ===================== 信道参数（直接映射到 ChannelConfig） ===================== */
    public bool ChannelEnabled { get => _channel.Enabled; set { _channel.Enabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(ChannelSummary)); } }
    public bool AwgnEnabled { get => _channel.AwgnEnabled; set { _channel.AwgnEnabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(ChannelSummary)); } }
    public double SnrDb { get => _channel.SnrDb; set { _channel.SnrDb = value; OnPropertyChanged(); OnPropertyChanged(nameof(ChannelSummary)); } }
    public bool MultipathEnabled
    {
        get => _channel.MultipathEnabled;
        set
        {
            if (value && _channel.Taps.Length < 2)
            {
                _channel.Taps = [new(0, 1), new(3, 0.35), new(7, 0.15)];
                OnPropertyChanged(nameof(TapText));
            }
            _channel.MultipathEnabled = value;
            OnPropertyChanged();
        }
    }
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


    internal void ApplyPreset(ChannelPreset preset)
    {
        if (!CanControlChannel) return;
        _channel.ApplyPreset(preset);
        foreach (var property in new[]
        {
            nameof(ChannelEnabled), nameof(AwgnEnabled), nameof(SnrDb), nameof(MultipathEnabled),
            nameof(FadingEnabled), nameof(SelectedFadingType), nameof(DopplerHz), nameof(RicianKdB),
            nameof(PhaseNoiseEnabled), nameof(PhaseNoiseStdDeg), nameof(JitterEnabled), nameof(JitterPpm),
            nameof(DistortionEnabled), nameof(GainDb), nameof(SaturationLevel), nameof(DcOffset),
            nameof(TapText), nameof(ChannelSummary)
        }) OnPropertyChanged(property);
        string name = preset switch
        {
            ChannelPreset.Clean => "清晰信道", ChannelPreset.MildIndoor => "室内多径",
            ChannelPreset.UrbanMultipath => "城市衰落", _ => "强干扰"
        };
        Inform($"已应用{name}  ·  {ChannelSummary}");
    }
}
