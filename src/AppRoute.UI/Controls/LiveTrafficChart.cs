using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace AppRoute.UI.Controls;

public sealed record TrafficChartSeries(
    string Key,
    string Label,
    System.Windows.Media.Color Color,
    double[] Values,
    string CurrentSpeedText,
    bool IsDashed = false);

public sealed class LiveTrafficChart : FrameworkElement
{
    public static readonly DependencyProperty SeriesProperty =
        DependencyProperty.Register(
            nameof(Series),
            typeof(IReadOnlyList<TrafficChartSeries>),
            typeof(LiveTrafficChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EmptyTextProperty =
        DependencyProperty.Register(
            nameof(EmptyText),
            typeof(string),
            typeof(LiveTrafficChart),
            new FrameworkPropertyMetadata("Waiting for traffic...", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty NowLabelProperty =
        DependencyProperty.Register(
            nameof(NowLabel),
            typeof(string),
            typeof(LiveTrafficChart),
            new FrameworkPropertyMetadata("Now", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MidTimeLabelProperty =
        DependencyProperty.Register(
            nameof(MidTimeLabel),
            typeof(string),
            typeof(LiveTrafficChart),
            new FrameworkPropertyMetadata("-1m", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StartTimeLabelProperty =
        DependencyProperty.Register(
            nameof(StartTimeLabel),
            typeof(string),
            typeof(LiveTrafficChart),
            new FrameworkPropertyMetadata("-2m", FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Typeface MonoTypeface = new(new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiTypeface = new(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private int hoverIndex = -1;
    private double lastPlotLeft;
    private double lastPlotWidth;
    private int lastPointCount;

    public IReadOnlyList<TrafficChartSeries>? Series
    {
        get => (IReadOnlyList<TrafficChartSeries>?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public string EmptyText
    {
        get => (string)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    public string NowLabel
    {
        get => (string)GetValue(NowLabelProperty);
        set => SetValue(NowLabelProperty, value);
    }

    public string MidTimeLabel
    {
        get => (string)GetValue(MidTimeLabelProperty);
        set => SetValue(MidTimeLabelProperty, value);
    }

    public string StartTimeLabel
    {
        get => (string)GetValue(StartTimeLabelProperty);
        set => SetValue(StartTimeLabelProperty, value);
    }

    public LiveTrafficChart()
    {
        SnapsToDevicePixels = false;
        UseLayoutRounding = false;
        ClipToBounds = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged += OnThemeChanged;
        InvalidateVisual();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(bool _)
    {
        Dispatcher.BeginInvoke(InvalidateVisual);
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (lastPointCount < 2 || lastPlotWidth <= 10)
        {
            if (hoverIndex != -1)
            {
                hoverIndex = -1;
                InvalidateVisual();
            }
            return;
        }

        var pos = e.GetPosition(this);
        var rel = (pos.X - lastPlotLeft) / lastPlotWidth;
        if (rel < -0.02 || rel > 1.02)
        {
            if (hoverIndex != -1)
            {
                hoverIndex = -1;
                InvalidateVisual();
            }
            return;
        }

        var idx = (int)Math.Round(Math.Clamp(rel, 0, 1) * (lastPointCount - 1));
        if (idx != hoverIndex)
        {
            hoverIndex = idx;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoverIndex != -1)
        {
            hoverIndex = -1;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 40 || height < 40)
            return;

        // Transparent hit-test surface so hover works anywhere over the chart.
        dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, width, height));

        var isDark = ThemeManager.IsDarkEffective;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        const double leftPad = 62;
        const double rightPad = 14;
        const double topPad = 14;
        const double bottomPad = 24;

        var plotLeft = leftPad;
        var plotTop = topPad;
        var plotWidth = Math.Max(20, width - leftPad - rightPad);
        var plotHeight = Math.Max(20, height - topPad - bottomPad);
        var plotBottom = plotTop + plotHeight;

        lastPlotLeft = plotLeft;
        lastPlotWidth = plotWidth;

        var gridColor = isDark ? System.Windows.Media.Color.FromArgb(46, 148, 163, 184) : System.Windows.Media.Color.FromArgb(72, 148, 163, 184);
        var axisColor = isDark ? System.Windows.Media.Color.FromRgb(116, 134, 158) : System.Windows.Media.Color.FromRgb(100, 116, 139);
        var baselineColor = isDark ? System.Windows.Media.Color.FromArgb(80, 148, 163, 184) : System.Windows.Media.Color.FromArgb(120, 148, 163, 184);

        var gridPen = new System.Windows.Media.Pen(new SolidColorBrush(gridColor), 1.0)
        {
            DashStyle = new DashStyle([3, 4], 0)
        };
        gridPen.Freeze();
        var basePen = new System.Windows.Media.Pen(new SolidColorBrush(baselineColor), 1.0);
        basePen.Freeze();
        var axisBrush = new SolidColorBrush(axisColor);
        axisBrush.Freeze();

        var seriesList = Series;
        var pointCount = 0;
        double peakVal = 0;
        if (seriesList is not null)
        {
            foreach (var s in seriesList)
            {
                if (s.Values is null || s.Values.Length == 0) continue;
                pointCount = Math.Max(pointCount, s.Values.Length);
                foreach (var v in s.Values)
                {
                    if (v > peakVal) peakVal = v;
                }
            }
        }

        lastPointCount = pointCount;
        var maxY = ComputeNiceCeiling(peakVal);

        // Horizontal gridlines & Y-axis labels
        const int gridSteps = 3;
        for (var i = 0; i <= gridSteps; i++)
        {
            var fraction = (double)i / gridSteps;
            var y = plotBottom - fraction * plotHeight;
            var yVal = maxY * fraction;
            dc.DrawLine(i == 0 ? basePen : gridPen, new System.Windows.Point(plotLeft, y), new System.Windows.Point(plotLeft + plotWidth, y));

            var labelText = i == 0 ? "0" : FormatSpeedCompact(yVal);
            var ft = CreateText(labelText, MonoTypeface, 10, axisBrush, dpi);
            dc.DrawText(ft, new System.Windows.Point(Math.Max(0, plotLeft - ft.Width - 8), y - ft.Height / 2));
        }

        // X-axis time markers
        DrawAxisText(dc, StartTimeLabel, plotLeft, plotBottom + 6, axisBrush, dpi, align: 0);
        DrawAxisText(dc, MidTimeLabel, plotLeft + plotWidth / 2, plotBottom + 6, axisBrush, dpi, align: 1);
        DrawAxisText(dc, NowLabel, plotLeft + plotWidth, plotBottom + 6, axisBrush, dpi, align: 2);

        if (seriesList is null || seriesList.Count == 0 || pointCount < 2)
        {
            var emptyFt = CreateText(EmptyText, UiTypeface, 12, axisBrush, dpi);
            dc.DrawText(emptyFt, new System.Windows.Point(plotLeft + (plotWidth - emptyFt.Width) / 2, plotTop + (plotHeight - emptyFt.Height) / 2));
            return;
        }

        // Draw series (back-to-front so primary series sits cleanly on top)
        for (var si = seriesList.Count - 1; si >= 0; si--)
        {
            var s = seriesList[si];
            if (s.Values is null || s.Values.Length < 2) continue;

            var pts = BuildPoints(s.Values, plotLeft, plotTop, plotWidth, plotHeight, maxY);
            if (pts.Length < 2) continue;

            // Area fill
            var fillGeo = BuildAreaGeometry(pts, plotBottom);
            var fillBrush = new LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0, 0),
                EndPoint = new System.Windows.Point(0, 1)
            };
            fillBrush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(isDark ? (byte)64 : (byte)46, s.Color.R, s.Color.G, s.Color.B), 0.0));
            fillBrush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(4, s.Color.R, s.Color.G, s.Color.B), 1.0));
            fillBrush.Freeze();
            dc.DrawGeometry(fillBrush, null, fillGeo);

            // Crisp line stroke
            var lineGeo = BuildLineGeometry(pts);
            var strokeBrush = new SolidColorBrush(s.Color);
            strokeBrush.Freeze();
            var linePen = new System.Windows.Media.Pen(strokeBrush, s.IsDashed ? 1.6 : 2.1)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            if (s.IsDashed)
                linePen.DashStyle = new DashStyle([5, 3], 0);
            linePen.Freeze();
            dc.DrawGeometry(null, linePen, lineGeo);
        }

        // Subtle live indicator dot on the right-most point of the primary series when not hovering
        if (hoverIndex < 0 && seriesList.Count > 0 && seriesList[0].Values is { Length: >= 2 } primaryVals)
        {
            var lastVal = primaryVals[^1];
            if (lastVal > 0)
            {
                var dotY = plotBottom - Math.Clamp(lastVal / maxY, 0, 1) * plotHeight;
                var dotX = plotLeft + plotWidth;
                var glowBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(70, seriesList[0].Color.R, seriesList[0].Color.G, seriesList[0].Color.B));
                glowBrush.Freeze();
                var dotBrush = new SolidColorBrush(seriesList[0].Color);
                dotBrush.Freeze();
                dc.DrawEllipse(glowBrush, null, new System.Windows.Point(dotX, dotY), 6, 6);
                dc.DrawEllipse(dotBrush, null, new System.Windows.Point(dotX, dotY), 3, 3);
            }
        }

        // Interactive hover crosshair + floating tooltip
        if (hoverIndex >= 0 && hoverIndex < pointCount)
        {
            var hx = plotLeft + (double)hoverIndex / (pointCount - 1) * plotWidth;
            var crossBrush = new SolidColorBrush(isDark ? System.Windows.Media.Color.FromArgb(140, 226, 232, 240) : System.Windows.Media.Color.FromArgb(150, 51, 65, 85));
            crossBrush.Freeze();
            var crossPen = new System.Windows.Media.Pen(crossBrush, 1.0)
            {
                DashStyle = new DashStyle([3, 3], 0)
            };
            crossPen.Freeze();
            dc.DrawLine(crossPen, new System.Windows.Point(hx, plotTop), new System.Windows.Point(hx, plotBottom));

            var haloStroke = new System.Windows.Media.Pen(new SolidColorBrush(isDark ? System.Windows.Media.Color.FromRgb(18, 22, 31) : Colors.White), 2.0);
            haloStroke.Freeze();

            foreach (var s in seriesList)
            {
                if (s.Values is null || hoverIndex >= s.Values.Length) continue;
                var val = s.Values[hoverIndex];
                var hy = plotBottom - Math.Clamp(val / maxY, 0, 1) * plotHeight;
                var dotBrush = new SolidColorBrush(s.Color);
                dotBrush.Freeze();
                dc.DrawEllipse(dotBrush, haloStroke, new System.Windows.Point(hx, hy), 4.0, 4.0);
            }

            DrawHoverTooltip(dc, seriesList, hoverIndex, pointCount, hx, plotLeft, plotTop, plotWidth, plotHeight, isDark, dpi);
        }
    }

    private void DrawHoverTooltip(
        DrawingContext dc,
        IReadOnlyList<TrafficChartSeries> seriesList,
        int index,
        int pointCount,
        double hx,
        double plotLeft,
        double plotTop,
        double plotWidth,
        double plotHeight,
        bool isDark,
        double dpi)
    {
        var secsAgo = (pointCount - 1 - index) * 2;
        var headerText = secsAgo <= 0 ? NowLabel : $"-{secsAgo}s";

        var cardBg = new SolidColorBrush(isDark ? System.Windows.Media.Color.FromArgb(242, 16, 21, 31) : System.Windows.Media.Color.FromArgb(248, 255, 255, 255));
        cardBg.Freeze();
        var cardBorder = new System.Windows.Media.Pen(new SolidColorBrush(isDark ? System.Windows.Media.Color.FromRgb(45, 58, 79) : System.Windows.Media.Color.FromRgb(203, 213, 225)), 1.0);
        cardBorder.Freeze();
        var headerBrush = new SolidColorBrush(isDark ? System.Windows.Media.Color.FromRgb(148, 163, 184) : System.Windows.Media.Color.FromRgb(71, 85, 105));
        headerBrush.Freeze();
        var textBrush = new SolidColorBrush(isDark ? System.Windows.Media.Color.FromRgb(230, 237, 243) : System.Windows.Media.Color.FromRgb(15, 23, 42));
        textBrush.Freeze();

        var headerFt = CreateText(headerText, MonoTypeface, 10, headerBrush, dpi);
        var rows = new List<(System.Windows.Media.Color Color, FormattedText Label, FormattedText Value)>();
        var maxLabelW = 0.0;
        var maxValueW = 0.0;

        foreach (var s in seriesList)
        {
            if (s.Values is null || index >= s.Values.Length) continue;
            var val = s.Values[index];
            var lFt = CreateText(s.Label, UiTypeface, 11, textBrush, dpi);
            var vFt = CreateText(FormatSpeedCompact(val), MonoTypeface, 11, textBrush, dpi);
            maxLabelW = Math.Max(maxLabelW, lFt.Width);
            maxValueW = Math.Max(maxValueW, vFt.Width);
            rows.Add((s.Color, lFt, vFt));
        }

        if (rows.Count == 0) return;

        const double padX = 10;
        const double padY = 8;
        const double rowH = 18;
        var cardW = Math.Max(headerFt.Width + padX * 2, padX + 12 + maxLabelW + 14 + maxValueW + padX);
        var cardH = padY + headerFt.Height + 6 + rows.Count * rowH + padY - 2;

        var boxX = hx + 12;
        if (boxX + cardW > plotLeft + plotWidth)
            boxX = Math.Max(plotLeft + 4, hx - cardW - 12);
        var boxY = plotTop + 4;
        if (boxY + cardH > plotTop + plotHeight)
            boxY = Math.Max(plotTop, plotTop + plotHeight - cardH);

        dc.DrawRoundedRectangle(cardBg, cardBorder, new Rect(boxX, boxY, cardW, cardH), 7, 7);
        dc.DrawText(headerFt, new System.Windows.Point(boxX + padX, boxY + padY));

        var curY = boxY + padY + headerFt.Height + 6;
        foreach (var row in rows)
        {
            var dotBrush = new SolidColorBrush(row.Color);
            dotBrush.Freeze();
            dc.DrawEllipse(dotBrush, null, new System.Windows.Point(boxX + padX + 3.5, curY + rowH / 2 - 1), 3.5, 3.5);
            dc.DrawText(row.Label, new System.Windows.Point(boxX + padX + 12, curY + (rowH - row.Label.Height) / 2 - 1));
            dc.DrawText(row.Value, new System.Windows.Point(boxX + cardW - padX - row.Value.Width, curY + (rowH - row.Value.Height) / 2 - 1));
            curY += rowH;
        }
    }

    private static System.Windows.Point[] BuildPoints(double[] values, double left, double top, double width, double height, double maxY)
    {
        var count = values.Length;
        var pts = new System.Windows.Point[count];
        var bottom = top + height;
        var stepX = width / Math.Max(1, count - 1);
        for (var i = 0; i < count; i++)
        {
            var ratio = maxY > 0 ? Math.Clamp(values[i] / maxY, 0.0, 1.0) : 0.0;
            pts[i] = new System.Windows.Point(left + i * stepX, bottom - ratio * height);
        }
        return pts;
    }

    private static StreamGeometry BuildLineGeometry(System.Windows.Point[] pts)
    {
        var geo = new StreamGeometry();
        using var ctx = geo.Open();
        ctx.BeginFigure(pts[0], isFilled: false, isClosed: false);
        AppendSmoothSegments(ctx, pts);
        geo.Freeze();
        return geo;
    }

    private static StreamGeometry BuildAreaGeometry(System.Windows.Point[] pts, double bottomY)
    {
        var geo = new StreamGeometry();
        using var ctx = geo.Open();
        ctx.BeginFigure(new System.Windows.Point(pts[0].X, bottomY), isFilled: true, isClosed: true);
        ctx.LineTo(pts[0], isStroked: false, isSmoothJoin: false);
        AppendSmoothSegments(ctx, pts);
        ctx.LineTo(new System.Windows.Point(pts[^1].X, bottomY), isStroked: false, isSmoothJoin: false);
        geo.Freeze();
        return geo;
    }

    private static void AppendSmoothSegments(StreamGeometryContext ctx, System.Windows.Point[] pts)
    {
        // Monotone-clamped horizontal Hermite smoothing so curves look silky smooth and never overshoot below 0.
        for (var i = 0; i < pts.Length - 1; i++)
        {
            var p0 = pts[i];
            var p1 = pts[i + 1];
            var dx = (p1.X - p0.X) * 0.42;
            var cp1 = new System.Windows.Point(p0.X + dx, p0.Y);
            var cp2 = new System.Windows.Point(p1.X - dx, p1.Y);
            ctx.BezierTo(cp1, cp2, p1, isStroked: true, isSmoothJoin: true);
        }
    }

    private static double ComputeNiceCeiling(double peakBytesPerSec)
    {
        const double kb = 1024.0;
        const double mb = 1024.0 * 1024.0;
        double[] steps =
        [
            12 * kb, 30 * kb, 60 * kb, 150 * kb, 300 * kb, 600 * kb,
            1.5 * mb, 3 * mb, 6 * mb, 15 * mb, 30 * mb, 60 * mb, 150 * mb, 300 * mb
        ];
        var target = Math.Max(peakBytesPerSec * 1.18, 12 * kb);
        foreach (var step in steps)
        {
            if (target <= step) return step;
        }
        return Math.Ceiling(target / (100 * mb)) * (100 * mb);
    }

    public static string FormatSpeedCompact(double bytesPerSec)
    {
        if (bytesPerSec < 1024)
            return $"{bytesPerSec:0} B/s";
        if (bytesPerSec < 1024 * 1024)
            return $"{bytesPerSec / 1024.0:0.#} KB/s";
        if (bytesPerSec < 1024.0 * 1024.0 * 1024.0)
            return $"{bytesPerSec / (1024.0 * 1024.0):0.##} MB/s";
        return $"{bytesPerSec / (1024.0 * 1024.0 * 1024.0):0.##} GB/s";
    }

    private static FormattedText CreateText(string text, Typeface typeface, double size, System.Windows.Media.Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight, typeface, size, brush, dpi);

    private static void DrawAxisText(DrawingContext dc, string text, double x, double y, System.Windows.Media.Brush brush, double dpi, int align)
    {
        var ft = CreateText(text, MonoTypeface, 10, brush, dpi);
        var drawX = align switch
        {
            1 => x - ft.Width / 2,
            2 => x - ft.Width,
            _ => x
        };
        dc.DrawText(ft, new System.Windows.Point(drawX, y));
    }
}
