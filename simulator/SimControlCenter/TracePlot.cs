using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SimControlCenter;

public sealed class PlotSeries
{
    public string Name { get; init; } = "";
    public IReadOnlyList<double> Data { get; init; } = [];
    public Brush Stroke { get; init; } = Brushes.SteelBlue;
    public double Thickness { get; init; } = 1.8;
    public bool Dashed { get; init; }
}

/// <summary>无第三方依赖的折线图。支持测点、均匀采样和实际时间戳。鼠标读数复用已绘制的图层。</summary>
public sealed class TracePlot : FrameworkElement
{
    private static readonly Typeface Font = new("Segoe UI, Microsoft YaHei UI");
    private static readonly Brush BackgroundBrush = Frozen(246, 249, 253);
    private static readonly Brush LabelBrush = Frozen(78, 100, 124);
    private static readonly Brush CaptionBrush = Frozen(35, 59, 83);
    private static readonly Pen GridPen = new(Frozen(215, 226, 237), .8);
    private static readonly Pen CursorPen = new(Frozen(114, 137, 162), 1);
    private static readonly Pen OutlinePen = new(Brushes.White, 1.2);

    private PlotSeries[] _series = [];
    private DrawingGroup? _drawing;
    private Rect _plot;
    private double _lo, _hi, _dpi;
    private double _mouseX = double.NaN;
    public double? YMin { get; set; }
    public double? YMax { get; set; }
    public bool Symmetric { get; set; }
    public bool MarkPoints { get; set; }
    public string Title { get; set; } = "";
    public string Unit { get; set; } = "";
    public string XUnit { get; set; } = "";
    public string EmptyText { get; set; } = "等待采样";
    public double XStep { get; set; } = 1;
    public double[]? Coordinates { get; set; }
    private int Count => _series.Length == 0 ? 0 : _series[0].Data.Count;
    private double X(int index) => Coordinates == null ? index * XStep : Coordinates[index];
    private double WidthX => Count < 2 ? 0 : X(Count - 1) - X(0);
    private double MapX(int index) => WidthX <= 0 ? _plot.Left + _plot.Width / 2
        : _plot.Left + (X(index) - X(0)) / WidthX * _plot.Width;
    private double MapY(double value) => _plot.Bottom - (value - _lo) / (_hi - _lo) * _plot.Height;

    public TracePlot()
    {
        ClipToBounds = true;
        Cursor = Cursors.Cross;
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public void SetSeries(params PlotSeries[] series)
    {
        _series = series;
        _drawing = null;
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _drawing = null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 110 || ActualHeight < 60) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_drawing == null || _dpi != dpi)
        {
            _dpi = dpi;
            _drawing = new DrawingGroup();
            using var frame = _drawing.Open();
            DrawFrame(frame);
        }
        dc.DrawDrawing(_drawing);
        if (Count > 0 && double.IsFinite(_mouseX)) DrawCursor(dc);
    }

    private void DrawFrame(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        _plot = new Rect(42, 26, w - 58, h - 48);
        dc.DrawRoundedRectangle(BackgroundBrush, null, new Rect(RenderSize), 6, 6);
        Label(dc, Title, 10, 5, CaptionBrush, 12);
        if (Count == 0)
        {
            Label(dc, EmptyText, w / 2, h / 2 - 3, LabelBrush, 12, 0.5);
            return;
        }

        double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
        foreach (var s in _series)
        {
            foreach (double value in s.Data)
            {
                if (!double.IsFinite(value)) continue;
                lo = Math.Min(lo, value);
                hi = Math.Max(hi, value);
            }
        }
        if (!double.IsFinite(lo)) { lo = 0; hi = 1; }
        if (Symmetric)
        {
            hi = Math.Max(.01, Math.Max(Math.Abs(lo), Math.Abs(hi)));
            lo = -hi;
        }
        double pad = Math.Max((hi - lo) * .08, Symmetric ? .001 : .5);
        _lo = YMin ?? lo - pad;
        _hi = YMax ?? hi + pad;
        if (_hi <= _lo) _hi = _lo + 1;
        int rows = h >= 128 ? 4 : h >= 94 ? 2 : 1;
        for (int i = 0; i <= rows; i++)
        {
            double value = _lo + (_hi - _lo) * i / rows;
            double y = MapY(value);
            dc.DrawLine(GridPen, new Point(_plot.Left, y), new Point(_plot.Right, y));
            Label(dc, value.ToString(Symmetric ? "0.###" : "0.#"), _plot.Left - 6, y - 7, LabelBrush, 11, 1);
        }
        int cols = Math.Min(Count - 1, w < 370 ? 2 : w < 700 ? 4 : 6);
        for (int i = 0; i <= cols; i++)
        {
            int index = cols == 0 ? 0 : (int)Math.Round((Count - 1.0) * i / cols);
            double x = MapX(index);
            dc.DrawLine(GridPen, new Point(x, _plot.Top), new Point(x, _plot.Bottom));
            double align = cols == 0 ? .5 : i == 0 ? 0 : i == cols ? 1 : .5;
            Label(dc, $"{X(index):0.##} {XUnit}", x, _plot.Bottom + 3, LabelBrush, 11, align);
        }

        dc.PushClip(new RectangleGeometry(new Rect(_plot.Left - 4, _plot.Top - 4, _plot.Width + 8, _plot.Height + 8)));
        foreach (var s in _series)
        {
            var pen = new Pen(s.Stroke, s.Thickness) { LineJoin = PenLineJoin.Round };
            if (s.Dashed) pen.DashStyle = new DashStyle([4, 3], 0);
            var line = new StreamGeometry();
            using (var geometry = line.Open())
            {
                bool nextStart = true;
                for (int i = 0; i < s.Data.Count; i++)
                {
                    double v = s.Data[i];
                    if (!double.IsFinite(v)) { nextStart = true; continue; }
                    var p = new Point(MapX(i), MapY(Math.Clamp(v, _lo, _hi)));
                    if (nextStart) geometry.BeginFigure(p, false, false);
                    else geometry.LineTo(p, true, false);
                    nextStart = false;
                }
            }
            line.Freeze();
            dc.DrawGeometry(null, pen, line);
            if (Count == 1 || (MarkPoints && Count < w / 12))
            {
                for (int i = 0; i < s.Data.Count; i++)
                    if (double.IsFinite(s.Data[i]))
                        dc.DrawEllipse(s.Stroke, OutlinePen, new Point(MapX(i), MapY(s.Data[i])), 3.2, 3.2);
            }
        }
        dc.Pop();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mouseX = e.GetPosition(this).X;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _mouseX = double.NaN;
        InvalidateVisual();
    }

    private void DrawCursor(DrawingContext dc)
    {
        int left = 0, right = Count - 1;
        while (left < right)
        {
            int mid = (left + right) / 2;
            if (MapX(mid) < _mouseX) left = mid + 1;
            else right = mid;
        }
        int i = left > 0 && _mouseX - MapX(left - 1) < MapX(left) - _mouseX ? left - 1 : left;
        double x = MapX(i);
        dc.DrawLine(CursorPen, new Point(x, _plot.Top), new Point(x, _plot.Bottom));
        double width = _series.Length == 1 ? 106 : 152;
        double boxX = x + width + 13 <= ActualWidth ? x + 9 : x - width - 9;
        var box = new Rect(Math.Clamp(boxX, 3, Math.Max(3, ActualWidth - width - 3)), 4, width, 25 + 17 * _series.Length);
        dc.DrawRoundedRectangle(Brushes.White, GridPen, box, 5, 5);
        Label(dc, $"{X(i):0.###} {XUnit}", box.Left + 8, 9, CaptionBrush, 11);
        int row = 0;
        foreach (var s in _series)
        {
            if (i >= s.Data.Count || !double.IsFinite(s.Data[i])) continue;
            var point = new Point(x, MapY(Math.Clamp(s.Data[i], _lo, _hi)));
            dc.DrawEllipse(s.Stroke, OutlinePen, point, 3.5, 3.5);
            Label(dc, $"{s.Name} {s.Data[i]:0.###} {Unit}", box.Left + 8, 26 + 17 * row++, s.Stroke, 11);
        }
    }

    private void Label(DrawingContext dc, string text, double x, double y, Brush brush, double size, double align = 0)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Font, size, brush, _dpi);
        dc.DrawText(ft, new Point(x - align * ft.Width, y));
    }
}
