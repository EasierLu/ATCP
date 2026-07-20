using System.Windows;
using System.Windows.Media;

namespace SimControlCenter;

/// <summary>一条绘制序列。</summary>
public sealed class PlotSeries
{
    public IReadOnlyList<double> Data { get; init; } = Array.Empty<double>();
    public Brush Stroke { get; init; } = Brushes.LimeGreen;
    public double Thickness { get; init; } = 1.5;
}

/// <summary>
/// 轻量级实时绘图控件（无第三方依赖）。支持多条折线、自动/固定 Y 轴、网格与标题。
/// 用于时间序列（吞吐/SNR）、波形与频谱显示。
/// </summary>
public sealed class TracePlot : FrameworkElement
{
    private IReadOnlyList<PlotSeries> _series = Array.Empty<PlotSeries>();

    /// <summary>固定 Y 下限（null = 自动）。</summary>
    public double? YMin { get; set; }
    /// <summary>固定 Y 上限（null = 自动）。</summary>
    public double? YMax { get; set; }
    public bool ShowGrid { get; set; } = true;
    public string Title { get; set; } = string.Empty;
    public string Unit { get; set; } = string.Empty;
    public Brush Fill { get; set; } = new SolidColorBrush(Color.FromRgb(0x1a, 0x1d, 0x23));
    public Brush GridBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x33, 0x38, 0x40));
    public Brush AxisTextBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x9a, 0xa2, 0xac));

    public TracePlot()
    {
        Fill.Freeze();
        GridBrush.Freeze();
        AxisTextBrush.Freeze();
    }

    /// <summary>设置绘制序列并触发重绘。</summary>
    public void SetSeries(params PlotSeries[] series)
    {
        _series = series;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        var bg = new Rect(0, 0, w, h);
        dc.DrawRectangle(Fill, null, bg);

        // 计算 Y 范围
        double yMin = YMin ?? double.PositiveInfinity;
        double yMax = YMax ?? double.NegativeInfinity;
        if (YMin == null || YMax == null)
        {
            foreach (var s in _series)
                foreach (var v in s.Data)
                {
                    if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                    if (YMin == null && v < yMin) yMin = v;
                    if (YMax == null && v > yMax) yMax = v;
                }
        }
        if (double.IsInfinity(yMin) || double.IsInfinity(yMax) || yMin >= yMax)
        {
            // 无有效数据 → 用默认范围
            if (double.IsInfinity(yMin)) yMin = 0;
            if (double.IsInfinity(yMax) || yMax <= yMin) yMax = yMin + 1;
        }
        double range = yMax - yMin;
        if (range < 1e-9) { range = 1; yMax = yMin + 1; }

        var pen = new Pen(GridBrush, 0.5);
        pen.Freeze();

        // 水平网格
        if (ShowGrid)
        {
            const int lines = 4;
            for (int i = 0; i <= lines; i++)
            {
                double y = h * i / lines;
                dc.DrawLine(pen, new Point(0, y), new Point(w, y));
            }
        }

        // 绘制序列
        foreach (var s in _series)
        {
            int n = s.Data.Count;
            if (n < 2) continue;
            var sp = new Pen(s.Stroke, s.Thickness);
            sp.Freeze();

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                for (int i = 0; i < n; i++)
                {
                    double v = s.Data[i];
                    if (double.IsNaN(v) || double.IsInfinity(v)) v = yMin;
                    double x = w * i / (n - 1);
                    double y = h - (v - yMin) / range * h;
                    if (i == 0) ctx.BeginFigure(new Point(x, y), false, false);
                    else ctx.LineTo(new Point(x, y), true, false);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, sp, geo);
        }

        // 文本：标题 + Y 范围
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        DrawText(dc, Title, 4, 2, dpi);
        DrawText(dc, $"{yMax:0.##}{Unit}", w - 60, 2, dpi);
        DrawText(dc, $"{yMin:0.##}{Unit}", w - 60, h - 16, dpi);
    }

    private void DrawText(DrawingContext dc, string text, double x, double y, double dpi)
    {
        if (string.IsNullOrEmpty(text)) return;
        var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, new Typeface("Consolas"), 11, AxisTextBrush, dpi);
        dc.DrawText(ft, new Point(x, y));
    }
}
