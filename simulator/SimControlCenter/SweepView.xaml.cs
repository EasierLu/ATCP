using System.Windows.Controls;
using System.Windows.Media;

namespace SimControlCenter;

public partial class SweepView : UserControl
{
    public SweepView() => InitializeComponent();

    private SweepRow? _last;
    internal void Refresh(MainViewModel vm)
    {
        var last = vm.SweepResults.LastOrDefault();
        if (ReferenceEquals(last, _last)) return;
        _last = last;
        SweepPlot.YMin = 0;
        SweepPlot.SetSeries(
            new PlotSeries { Data = vm.SweepResults.Select(r => r.GoodputKbps).ToArray(), Stroke = (Brush)FindResource("Blue") },
            new PlotSeries { Data = vm.SweepResults.Select(r => r.PayloadKbps).ToArray(), Stroke = (Brush)FindResource("Teal") });
        if (last != null) Results.ScrollIntoView(last);
    }
}
