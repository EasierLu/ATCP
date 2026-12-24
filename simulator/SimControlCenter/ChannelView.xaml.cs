using System.Windows.Controls;
using System.Windows;
using System.Windows.Media;
using SimCommon;

namespace SimControlCenter;

public partial class ChannelView : UserControl
{
    private const int Points = 1024;
    private readonly float[] _samples = new float[Points];
    private readonly double[] _dlWave = new double[Points], _ulWave = new double[Points];
    private readonly Fft.Spectrum _dlFft = new(Points), _ulFft = new(Points);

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

    private void PresetClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Button { Tag: string tag } &&
            Enum.TryParse(tag, out ChannelPreset preset)) vm.ApplyPreset(preset);
    }

    internal void Clear()
    {
        DlWaterfall.Clear();
        UlWaterfall.Clear();
        DlWave.SetSeries();
        UlWave.SetSeries();
        DlSpectrum.SetSeries();
        UlSpectrum.SetSeries();
    }

    internal void Refresh(MainViewModel vm)
    {
        DlNyquist.Text = UlNyquist.Text = $"{vm.ActiveRate / 2000.0:0.##} kHz";
        if (Freeze.IsChecked == true || !vm.IsRunning) return;
        Draw(vm, true, DlWave, DlSpectrum, DlWaterfall, (Brush)FindResource("Blue"));
        Draw(vm, false, UlWave, UlSpectrum, UlWaterfall, (Brush)FindResource("Teal"));
    }

    private void Draw(MainViewModel vm, bool downlink, TracePlot wave, TracePlot spectrum, WaterfallPlot waterfall, Brush color)
    {
        vm.CopyWaveform(downlink, _samples);
        var values = downlink ? _dlWave : _ulWave;
        for (int i = 0; i < Points; i++) values[i] = _samples[i];
        var db = (downlink ? _dlFft : _ulFft).Analyze(_samples);
        wave.XStep = 1000.0 / vm.ActiveRate;
        spectrum.XStep = vm.ActiveRate / (1000.0 * Points);
        wave.SetSeries(new PlotSeries { Data = values, Stroke = color, Thickness = 1 });
        spectrum.SetSeries(new PlotSeries { Data = db, Stroke = color, Thickness = 1 });
        waterfall.PushSpectrum(db);
    }
}
