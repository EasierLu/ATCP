using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SimCommon;

namespace SimControlCenter;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly DispatcherTimer _timer;

    // 颜色
    private static readonly Brush ClrGreen = new SolidColorBrush(Color.FromRgb(0x46, 0xC7, 0x6E));
    private static readonly Brush ClrBlue = new SolidColorBrush(Color.FromRgb(0x4E, 0x9B, 0xF5));
    private static readonly Brush ClrOrange = new SolidColorBrush(Color.FromRgb(0xF5, 0xA6, 0x23));
    private static readonly Brush ClrCyan = new SolidColorBrush(Color.FromRgb(0x39, 0xC5, 0xCF));

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        ConfigurePlots();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += OnTick;
        _timer.Start();

        Closed += (_, _) => { _timer.Stop(); _vm.Shutdown(); };
    }

    private void ConfigurePlots()
    {
        UpperGoodputPlot.Title = "Goodput"; UpperGoodputPlot.Unit = "k"; UpperGoodputPlot.YMin = 0;
        UpperSnrPlot.Title = "SNR"; UpperSnrPlot.Unit = "dB";
        LowerGoodputPlot.Title = "Goodput"; LowerGoodputPlot.Unit = "k"; LowerGoodputPlot.YMin = 0;
        LowerSnrPlot.Title = "SNR"; LowerSnrPlot.Unit = "dB";

        DlWavePlot.Title = "波形"; DlWavePlot.YMin = -1.0; DlWavePlot.YMax = 1.0;
        UlWavePlot.Title = "波形"; UlWavePlot.YMin = -1.0; UlWavePlot.YMax = 1.0;
        DlSpectrumPlot.Title = "幅度谱"; DlSpectrumPlot.Unit = "dB";

        UlWaterfall.Title = "上行 L→U (9003)";
        DlWaterfall.Title = "下行 U→L (9001)";

        SweepPlot.Title = "Goodput"; SweepPlot.Unit = "k"; SweepPlot.YMin = 0;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _vm.Refresh();

        // 时间序列
        UpperGoodputPlot.SetSeries(new PlotSeries { Data = _vm.UpperGoodputHist.ToArray(), Stroke = ClrGreen });
        UpperSnrPlot.SetSeries(new PlotSeries { Data = _vm.UpperSnrHist.ToArray(), Stroke = ClrOrange });
        LowerGoodputPlot.SetSeries(new PlotSeries { Data = _vm.LowerGoodputHist.ToArray(), Stroke = ClrGreen });
        LowerSnrPlot.SetSeries(new PlotSeries { Data = _vm.LowerSnrHist.ToArray(), Stroke = ClrOrange });

        // 波形 + 频谱（取最近样本）
        var dl = _vm.GetWaveform(true);
        var ul = _vm.GetWaveform(false);
        DlWavePlot.SetSeries(new PlotSeries { Data = TakeLast(dl, 1024), Stroke = ClrBlue, Thickness = 1.0 });
        UlWavePlot.SetSeries(new PlotSeries { Data = TakeLast(ul, 1024), Stroke = ClrCyan, Thickness = 1.0 });
        DlSpectrumPlot.SetSeries(new PlotSeries { Data = Spectrum(dl), Stroke = ClrBlue, Thickness = 1.0 });

        // 实时频谱瓀布图（常驻，左上行/右下行）
        UlWaterfall.PushSpectrum(Spectrum(ul));
        DlWaterfall.PushSpectrum(Spectrum(dl));

        // 扫描曲线
        if (_vm.SweepResults.Count > 0)
            SweepPlot.SetSeries(new PlotSeries { Data = _vm.SweepResults.Select(r => r.GoodputKbps).ToArray(), Stroke = ClrGreen, Thickness = 2.0 });

        // 日志自动滚动
        if (LogList.Items.Count > 0)
            LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
    }

    private static double[] TakeLast(float[] data, int count)
    {
        int n = Math.Min(count, data.Length);
        var outp = new double[n];
        int start = data.Length - n;
        for (int i = 0; i < n; i++) outp[i] = data[start + i];
        return outp;
    }

    private static double[] Spectrum(float[] data)
    {
        int size = Fft.FloorPow2(Math.Min(1024, data.Length));
        if (size < 8) return Array.Empty<double>();
        return Fft.MagnitudeDb(data, data.Length - size, size);
    }
}
