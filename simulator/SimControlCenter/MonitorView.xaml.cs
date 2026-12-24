using System.Windows.Controls;
using System.Windows.Media;

namespace SimControlCenter;

public partial class MonitorView : UserControl
{
    public MonitorView() => InitializeComponent();

    internal void Refresh(MainViewModel vm)
    {
        if (Freeze.IsChecked == true) return;
        var dl = (Brush)FindResource("Blue");
        var ul = (Brush)FindResource("Teal");
        Goodput.YMin = 0;
        Goodput.SetSeries(new PlotSeries { Data = vm.LowerGoodputHist.ToArray(), Stroke = dl },
                          new PlotSeries { Data = vm.UpperGoodputHist.ToArray(), Stroke = ul });
        Snr.SetSeries(new PlotSeries { Data = vm.LowerSnrHist.ToArray(), Stroke = dl },
                      new PlotSeries { Data = vm.UpperSnrHist.ToArray(), Stroke = ul });
    }
}
