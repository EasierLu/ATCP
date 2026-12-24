using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SimControlCenter;

/// <summary>
/// 实时频谱瀑布图（频谱图）。每次 PushSpectrum 将一帧幅度谱 (dB) 作为新的顶行，
/// 向下滚动形成瀑布。X 轴 = 频率 (DC→Nyquist)，Y 轴 = 时间（上新下旧），
/// 颜色 = 幅度 (dB)。基于 WriteableBitmap + 行滚动实现，无第三方依赖。
/// </summary>
public sealed class WaterfallPlot : FrameworkElement
{
    private WriteableBitmap? _bmp;
    private int[] _pixels = Array.Empty<int>();
    private int _w, _h;

    private const int BmpW = 256;   // 频率分辨率（列数）
    private const int BmpH = 80;    // 每次显示刷新采集一行

    /// <summary>颜色映射下限 (dB)，低于此值显示为地板色（暗）。</summary>
    public double DbFloor { get; set; } = -90.0;
    /// <summary>颜色映射上限 (dB)，高于此值显示为峰值色（红）。</summary>
    public double DbCeil { get; set; } = -30.0;
    public string Title { get; set; } = string.Empty;
    public Brush AxisTextBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x23, 0x3B, 0x53));

    public WaterfallPlot()
    {
        AxisTextBrush.Freeze();
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
    }

    public void Clear()
    {
        _bmp = null;
        _pixels = [];
        InvalidateVisual();
    }

    private void EnsureBitmap()
    {
        if (_bmp != null) return;
        _w = BmpW; _h = BmpH;
        _pixels = new int[_w * _h];
        Array.Fill(_pixels, ColorBgra(Colormap(0)));
        _bmp = new WriteableBitmap(_w, _h, 96, 96, PixelFormats.Bgra32, null);
        _bmp.WritePixels(new Int32Rect(0, 0, _w, _h), _pixels, _w * 4, 0);
    }

    /// <summary>推入一帧幅度谱 (dB)：作为新的顶行，其余行向下滚动一格。</summary>
    public void PushSpectrum(double[] db)
    {
        EnsureBitmap();
        if (db == null || db.Length == 0) return;

        // 下移一行：row i → row i+1（Array.Copy 正确处理重叠，等价 memmove）
        Array.Copy(_pixels, 0, _pixels, _w, (_h - 1) * _w);

        // 顶行 = 新频谱（把 db 的 bins 重采样到 _w 列，区间取最大值以突出峰值）
        double span = DbCeil - DbFloor;
        if (span < 1e-6) span = 1e-6;
        for (int x = 0; x < _w; x++)
        {
            int b0 = (int)((long)x * db.Length / _w);
            int b1 = (int)((long)(x + 1) * db.Length / _w);
            if (b1 <= b0) b1 = b0 + 1;
            if (b1 > db.Length) b1 = db.Length;

            double v = double.NegativeInfinity;
            for (int b = b0; b < b1; b++) if (db[b] > v) v = db[b];

            double t = (v - DbFloor) / span;
            _pixels[x] = ColorBgra(Colormap(t));
        }

        _bmp!.WritePixels(new Int32Rect(0, 0, _w, _h), _pixels, _w * 4, 0);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 1 || h <= 23) return;
        EnsureBitmap();
        // 标题位于图像外，不遮挡最靠上的最新频谱。
        var area = new Rect(0, 23, w, h - 23);
        dc.PushClip(new RectangleGeometry(area, 5, 5));
        dc.DrawImage(_bmp, area);
        dc.Pop();

        if (!string.IsNullOrEmpty(Title))
        {
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var ft = new FormattedText(Title, System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI, Microsoft YaHei UI"), 12, AxisTextBrush, dpi);
            dc.DrawText(ft, new Point(4, 1));
        }
    }

    private static int ColorBgra((byte r, byte g, byte b) c)
        => unchecked((int)(0xFF000000u | ((uint)c.r << 16) | ((uint)c.g << 8) | c.b));

    // 图例和像素采用同一组色标。
    private static readonly (double p, byte r, byte g, byte b)[] Stops =
    {
        (0.0,  17,  40,  63),
        (0.2,  32,  63, 135),
        (0.4,  38, 128, 202),
        (0.6,  30, 198, 177),
        (0.8, 239, 215, 102),
        (1.0, 255, 108,  68),
    };

    public static LinearGradientBrush Legend { get; } = BuildLegend();

    private static LinearGradientBrush BuildLegend()
    {
        var brush = new LinearGradientBrush { EndPoint = new Point(1, 0) };
        foreach (var stop in Stops) brush.GradientStops.Add(new GradientStop(Color.FromRgb(stop.r, stop.g, stop.b), stop.p));
        brush.Freeze();
        return brush;
    }

    private static (byte r, byte g, byte b) Colormap(double t)
    {
        if (double.IsNaN(t)) t = 0;
        t = Math.Clamp(t, 0.0, 1.0);
        for (int i = 1; i < Stops.Length; i++)
        {
            if (t <= Stops[i].p)
            {
                var a = Stops[i - 1];
                var b = Stops[i];
                double f = (t - a.p) / (b.p - a.p);
                return ((byte)(a.r + (b.r - a.r) * f),
                        (byte)(a.g + (b.g - a.g) * f),
                        (byte)(a.b + (b.b - a.b) * f));
            }
        }
        var last = Stops[^1];
        return (last.r, last.g, last.b);
    }
}
