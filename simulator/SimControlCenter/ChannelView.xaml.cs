using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SimCommon;

namespace SimControlCenter;

/// <summary>每次刷新每个方向只采样、计算一次 FFT。各视图保留自己的最后一帧以便独立冻结和读数。</summary>
internal sealed class SpectrumFrame
{
    internal const int Points = 1024;
    private readonly Fft.Spectrum _fft = new(Points);
    internal readonly float[] Samples = new float[Points];
    internal double[] Db { get; private set; } = [];

    internal void Capture(MainViewModel vm, bool downlink)
    {
        vm.CopyWaveform(downlink, Samples);
        Db = _fft.Analyze(Samples);
    }
}

public partial class ChannelView : UserControl
{
    private readonly double[] _dlWave = new double[SpectrumFrame.Points], _ulWave = new double[SpectrumFrame.Points];
    private readonly double[] _dlDb = new double[SpectrumFrame.Points / 2], _ulDb = new double[SpectrumFrame.Points / 2];
    internal bool Frozen => Freeze.IsChecked == true;

    public ChannelView()
    {
        InitializeComponent();
        DlWave.Symmetric = UlWave.Symmetric = true;
        DlWave.XUnit = UlWave.XUnit = "ms";
        DlSpectrum.XUnit = UlSpectrum.XUnit = "kHz";
        DlSpectrum.Unit = UlSpectrum.Unit = "dB";
        DlSpectrum.YMin = UlSpectrum.YMin = -100;
        DlSpectrum.YMax = UlSpectrum.YMax = 0;
    }

    internal void ShowControls(bool show) => Controls.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    // 窄窗下参数抽屉覆盖左侧图形，避免将两列频谱挤到无法读数。
    private void LayoutChanged(object sender, SizeChangedEventArgs e) =>
        Grid.SetColumnSpan(Controls, e.NewSize.Width < 820 ? 2 : 1);

    private void PresetClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Button { Tag: string tag } &&
            Enum.TryParse(tag, out ChannelPreset preset)) vm.ApplyPreset(preset);
    }

    internal void Clear()
    {
        Freeze.IsChecked = false;
        DlWaterfall.Clear();
        UlWaterfall.Clear();
        DlWave.SetSeries();
        UlWave.SetSeries();
        DlSpectrum.SetSeries();
        UlSpectrum.SetSeries();
    }

    internal void Refresh(int rate, SpectrumFrame dl, SpectrumFrame ul)
    {
        DlNyquist.Text = UlNyquist.Text = $"{rate / 2000.0:0.##} kHz";
        Draw(rate, dl, _dlWave, _dlDb, DlWave, DlSpectrum, DlWaterfall, (Brush)FindResource("Blue"));
        Draw(rate, ul, _ulWave, _ulDb, UlWave, UlSpectrum, UlWaterfall, (Brush)FindResource("Teal"));
    }

    private static void Draw(int rate, SpectrumFrame frame, double[] values, double[] db,
        TracePlot wave, TracePlot spectrum, WaterfallPlot waterfall, Brush color)
    {
        for (int i = 0; i < values.Length; i++) values[i] = frame.Samples[i];
        frame.Db.CopyTo(db, 0);
        wave.XStep = 1000.0 / rate;
        spectrum.XStep = rate / (1000.0 * SpectrumFrame.Points);
        wave.SetSeries(new PlotSeries { Data = values, Stroke = color, Thickness = 1 });
        spectrum.SetSeries(new PlotSeries { Data = db, Stroke = color, Thickness = 1 });
        waterfall.PushSpectrum(db);
    }
}
