using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SimControlCenter;

public partial class MonitorView : UserControl
{
    public MonitorView() => InitializeComponent();

    private void LayoutChanged(object sender, SizeChangedEventArgs e) =>
        TrendArea.Height = Math.Clamp(e.NewSize.Height - 266, 110, 172);

    internal void Clear()
    {
        Freeze.IsChecked = false;
        Goodput.Coordinates = Snr.Coordinates = null;
        Goodput.SetSeries();
        Snr.SetSeries();
    }

    internal void Refresh(MainViewModel vm)
    {
        if (Freeze.IsChecked == true) return;
        var dl = (Brush)FindResource("Blue");
        var ul = (Brush)FindResource("Teal");
        Goodput.Coordinates = Snr.Coordinates = vm.SampleTimes.ToArray();
        Goodput.YMin = 0;
        Goodput.SetSeries(new PlotSeries { Data = vm.LowerGoodputHist.ToArray(), Stroke = dl, Name = "下行" },
                          new PlotSeries { Data = vm.UpperGoodputHist.ToArray(), Stroke = ul, Name = "上行", Dashed = true });
        Snr.SetSeries(new PlotSeries { Data = vm.LowerSnrHist.ToArray(), Stroke = dl, Name = "下行" },
                      new PlotSeries { Data = vm.UpperSnrHist.ToArray(), Stroke = ul, Name = "上行", Dashed = true });
    }
}
