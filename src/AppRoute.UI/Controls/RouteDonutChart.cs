using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AppRoute.UI.Controls;

public sealed record RouteDonutSlice(
    string Label,
    System.Windows.Media.Color Color,
    double Value,
    string FormattedTotal,
    string PercentText);

public sealed class RouteDonutChart : FrameworkElement
{
    public static readonly DependencyProperty SlicesProperty =
        DependencyProperty.Register(
            nameof(Slices),
            typeof(IReadOnlyList<RouteDonutSlice>),
            typeof(RouteDonutChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CenterTitleProperty =
        DependencyProperty.Register(
            nameof(CenterTitle),
            typeof(string),
            typeof(RouteDonutChart),
            new FrameworkPropertyMetadata("0 B", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CenterSubtitleProperty =
        DependencyProperty.Register(
            nameof(CenterSubtitle),
            typeof(string),
            typeof(RouteDonutChart),
            new FrameworkPropertyMetadata("Today", FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Typeface TitleTypeface = new(new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface SubTypeface = new(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private int hoveredSliceIndex = -1;
    private readonly List<(double StartDeg, double EndDeg, int Index)> sliceArcs = [];

    public IReadOnlyList<RouteDonutSlice>? Slices
    {
        get => (IReadOnlyList<RouteDonutSlice>?)GetValue(SlicesProperty);
        set => SetValue(SlicesProperty, value);
    }

    public string CenterTitle
    {
        get => (string)GetValue(CenterTitleProperty);
        set => SetValue(CenterTitleProperty, value);
    }

    public string CenterSubtitle
    {
        get => (string)GetValue(CenterSubtitleProperty);
        set => SetValue(CenterSubtitleProperty, value);
    }

    public RouteDonutChart()
    {
        ClipToBounds = false;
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
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size < 40 || sliceArcs.Count == 0)
        {
            SetHovered(-1);
            return;
        }

        var cx = ActualWidth / 2;
        var cy = ActualHeight / 2;
        var pos = e.GetPosition(this);
        var dx = pos.X - cx;
        var dy = pos.Y - cy;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        var outerR = size / 2 - 4;
        var innerR = outerR - Math.Max(12, size * 0.14);

        if (dist < innerR - 6 || dist > outerR + 6)
        {
            SetHovered(-1);
            return;
        }

        // 0 deg at 12 o'clock, increasing clockwise
        var angleDeg = (Math.Atan2(dy, dx) * 180.0 / Math.PI + 90.0 + 360.0) % 360.0;
        var found = -1;
        foreach (var arc in sliceArcs)
        {
            if (angleDeg >= arc.StartDeg && angleDeg <= arc.EndDeg)
            {
                found = arc.Index;
                break;
            }
        }
        SetHovered(found);
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        SetHovered(-1);
    }

    private void SetHovered(int idx)
    {
        if (hoveredSliceIndex != idx)
        {
            hoveredSliceIndex = idx;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        var size = Math.Min(width, height);
        if (size < 40) return;

        dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, width, height));

        var isDark = ThemeManager.IsDarkEffective;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var center = new System.Windows.Point(width / 2, height / 2);
        var thickness = Math.Clamp(size * 0.135, 11, 18);
        var radius = size / 2 - thickness / 2 - 6;

        // Track ring
        var trackColor = isDark ? System.Windows.Media.Color.FromRgb(30, 38, 52) : System.Windows.Media.Color.FromRgb(226, 232, 240);
        var trackPen = new System.Windows.Media.Pen(new SolidColorBrush(trackColor), thickness);
        trackPen.Freeze();
        dc.DrawEllipse(null, trackPen, center, radius, radius);

        sliceArcs.Clear();
        var slices = Slices;
        var total = 0.0;
        var nonZeroCount = 0;
        if (slices is not null)
        {
            foreach (var s in slices)
            {
                if (s.Value > 0)
                {
                    total += s.Value;
                    nonZeroCount++;
                }
            }
        }

        if (slices is not null && total > 0)
        {
            var gapDeg = nonZeroCount > 1 ? 2.6 : 0.0;
            var currentDeg = 0.0;

            for (var i = 0; i < slices.Count; i++)
            {
                var s = slices[i];
                if (s.Value <= 0) continue;

                var sweep = (s.Value / total) * 360.0;
                var startDeg = currentDeg + gapDeg / 2.0;
                var endDeg = currentDeg + sweep - gapDeg / 2.0;
                if (endDeg <= startDeg)
                {
                    endDeg = startDeg + Math.Max(1.0, sweep);
                }

                sliceArcs.Add((currentDeg, currentDeg + sweep, i));
                currentDeg += sweep;

                var isHovered = hoveredSliceIndex == i;
                var segPen = new System.Windows.Media.Pen(new SolidColorBrush(s.Color), isHovered ? thickness + 3.2 : thickness)
                {
                    StartLineCap = PenLineCap.Flat,
                    EndLineCap = PenLineCap.Flat
                };
                segPen.Freeze();

                if (sweep >= 359.5 && nonZeroCount == 1)
                {
                    dc.DrawEllipse(null, segPen, center, radius, radius);
                }
                else
                {
                    var arcGeo = BuildArcGeometry(center, radius, startDeg, endDeg);
                    dc.DrawGeometry(null, segPen, arcGeo);
                }
            }
        }

        // Center text
        var titleBrush = new SolidColorBrush(isDark ? System.Windows.Media.Color.FromRgb(230, 237, 243) : System.Windows.Media.Color.FromRgb(15, 23, 42));
        titleBrush.Freeze();
        var subBrush = new SolidColorBrush(isDark ? System.Windows.Media.Color.FromRgb(139, 148, 158) : System.Windows.Media.Color.FromRgb(71, 85, 105));
        subBrush.Freeze();

        var displayTitle = CenterTitle ?? "0 B";
        var displaySub = CenterSubtitle ?? string.Empty;
        if (hoveredSliceIndex >= 0 && slices is not null && hoveredSliceIndex < slices.Count)
        {
            var hs = slices[hoveredSliceIndex];
            displayTitle = hs.FormattedTotal;
            displaySub = $"{hs.Label} · {hs.PercentText}";
        }

        var maxCenterW = Math.Max(36, (radius - thickness / 2) * 1.75);
        var titleFt = new FormattedText(displayTitle, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight, TitleTypeface, 14, titleBrush, dpi)
        {
            MaxTextWidth = maxCenterW,
            Trimming = TextTrimming.CharacterEllipsis,
            MaxLineCount = 1
        };
        var subFt = new FormattedText(displaySub, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight, SubTypeface, 10.5, subBrush, dpi)
        {
            MaxTextWidth = maxCenterW,
            Trimming = TextTrimming.CharacterEllipsis,
            MaxLineCount = 1
        };

        var totalH = titleFt.Height + 2 + subFt.Height;
        dc.DrawText(titleFt, new System.Windows.Point(center.X - titleFt.Width / 2, center.Y - totalH / 2));
        dc.DrawText(subFt, new System.Windows.Point(center.X - subFt.Width / 2, center.Y - totalH / 2 + titleFt.Height + 2));
    }

    private static StreamGeometry BuildArcGeometry(System.Windows.Point center, double radius, double startDeg, double endDeg)
    {
        var startRad = (startDeg - 90.0) * Math.PI / 180.0;
        var endRad = (endDeg - 90.0) * Math.PI / 180.0;
        var p0 = new System.Windows.Point(center.X + radius * Math.Cos(startRad), center.Y + radius * Math.Sin(startRad));
        var p1 = new System.Windows.Point(center.X + radius * Math.Cos(endRad), center.Y + radius * Math.Sin(endRad));
        var isLargeArc = (endDeg - startDeg) > 180.0;

        var geo = new StreamGeometry();
        using var ctx = geo.Open();
        ctx.BeginFigure(p0, isFilled: false, isClosed: false);
        ctx.ArcTo(p1, new System.Windows.Size(radius, radius), 0, isLargeArc, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        geo.Freeze();
        return geo;
    }
}
