using System.Windows.Controls;
using System.Windows;
using System.Windows.Media;
using SimCommon;

namespace SimControlCenter;

public partial class ChannelView : UserControl
{
    public ChannelView() => InitializeComponent();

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
        Draw(vm.GetWaveform(true), DlWave, DlSpectrum, DlWaterfall, (Brush)FindResource("Blue"));
        Draw(vm.GetWaveform(false), UlWave, UlSpectrum, UlWaterfall, (Brush)FindResource("Teal"));
    }

    private static void Draw(float[] samples, TracePlot wave, TracePlot spectrum, WaterfallPlot waterfall, Brush color)
    {
        int n = Fft.FloorPow2(Math.Min(1024, samples.Length));
        if (n < 8) return;
        var values = new double[n];
        for (int i = 0; i < n; i++) values[i] = samples[samples.Length - n + i];
        var db = Fft.MagnitudeDb(samples, samples.Length - n, n);
        wave.SetSeries(new PlotSeries { Data = values, Stroke = color, Thickness = 1 });
        spectrum.YMin = -100;
        spectrum.YMax = 0;
        spectrum.SetSeries(new PlotSeries { Data = db, Stroke = color, Thickness = 1 });
        waterfall.PushSpectrum(db);
    }
}
