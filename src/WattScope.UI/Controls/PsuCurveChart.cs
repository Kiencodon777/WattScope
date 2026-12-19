using System.Globalization;
using System.Windows;
using System.Windows.Media;
using WattScope.Core.Models;

namespace WattScope.UI.Controls;

public sealed class PsuCurveChart : FrameworkElement
{
    public static readonly DependencyProperty CurvePointsProperty =
        DependencyProperty.Register(
            nameof(CurvePoints),
            typeof(IReadOnlyList<PsuCurvePoint>),
            typeof(PsuCurveChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurrentLoadFractionProperty =
        DependencyProperty.Register(
            nameof(CurrentLoadFraction),
            typeof(double),
            typeof(PsuCurveChart),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurrentEfficiencyProperty =
        DependencyProperty.Register(
            nameof(CurrentEfficiency),
            typeof(double),
            typeof(PsuCurveChart),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsDarkThemeProperty =
        DependencyProperty.Register(
            nameof(IsDarkTheme),
            typeof(bool),
            typeof(PsuCurveChart),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnThemeChanged));

    private static readonly Typeface ChartTypeface = new("Segoe UI Variable Text, Segoe UI");
    private CurvePalette? _cachedPalette;
    private bool _cachedDark;

    public IReadOnlyList<PsuCurvePoint>? CurvePoints
    {
        get => (IReadOnlyList<PsuCurvePoint>?)GetValue(CurvePointsProperty);
        set => SetValue(CurvePointsProperty, value);
    }

    public double CurrentLoadFraction
    {
        get => (double)GetValue(CurrentLoadFractionProperty);
        set => SetValue(CurrentLoadFractionProperty, value);
    }

    public double CurrentEfficiency
    {
        get => (double)GetValue(CurrentEfficiencyProperty);
        set => SetValue(CurrentEfficiencyProperty, value);
    }

    public bool IsDarkTheme
    {
        get => (bool)GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    private static void OnThemeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PsuCurveChart chart)
        {
            chart._cachedPalette = null;
            chart.InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 80 || h < 80)
        {
            return;
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        bool dark = IsDarkTheme;
        if (_cachedPalette is null || _cachedDark != dark)
        {
            _cachedDark = dark;
            _cachedPalette = CurvePalette.Create(dark);
        }
        var pal = _cachedPalette;

        double padLeft = 48;
        double padRight = 18;
        double padTop = 16;
        double padBottom = 28;
        var rect = new Rect(padLeft, padTop, Math.Max(10, w - padLeft - padRight), Math.Max(10, h - padTop - padBottom));
        dc.DrawRoundedRectangle(pal.BackgroundBrush, null, new Rect(0, 0, w, h), 10, 10);

        double MapX(double load) => rect.Left + Math.Clamp(load / 1.20, 0.0, 1.0) * rect.Width;
        double MapY(double eff) => rect.Bottom - Math.Clamp((eff - 0.40) / 0.60, 0.0, 1.0) * rect.Height;

        foreach (double eff in new[] { 0.50, 0.65, 0.80, 0.90, 1.00 })
        {
            double y = MapY(eff);
            dc.DrawLine(pal.GridPen, new Point(rect.Left, y), new Point(rect.Right, y));
            var t = CreateText($"{eff * 100:F0}%", 10.5, pal.LabelBrush, dpi);
            dc.DrawText(t, new Point(Math.Max(2, rect.Left - t.Width - 6), y - t.Height / 2));
        }

        foreach (double load in new[] { 0.10, 0.20, 0.50, 0.80, 1.00, 1.20 })
        {
            double x = MapX(load);
            dc.DrawLine(pal.GridPen, new Point(x, rect.Top), new Point(x, rect.Bottom));
            var t = CreateText($"{load * 100:F0}%", 10.5, pal.LabelBrush, dpi);
            dc.DrawText(t, new Point(x - t.Width / 2, rect.Bottom + 6));
        }

        var pts = CurvePoints;
        if (pts is { Count: >= 2 })
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(MapX(pts[0].LoadFraction), MapY(pts[0].Efficiency)), false, false);
                for (int i = 1; i < pts.Count; i++)
                {
                    ctx.LineTo(new Point(MapX(pts[i].LoadFraction), MapY(pts[i].Efficiency)), true, false);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, pal.LinePen, geo);

            foreach (var p in pts)
            {
                dc.DrawEllipse(pal.LineBrush, null, new Point(MapX(p.LoadFraction), MapY(p.Efficiency)), 3.2, 3.2);
            }
        }

        if (CurrentLoadFraction > 0 && CurrentEfficiency > 0)
        {
            var opPt = new Point(MapX(CurrentLoadFraction), MapY(CurrentEfficiency));
            dc.DrawEllipse(pal.GlowBrush, null, opPt, 10, 10);
            dc.DrawEllipse(pal.DotBrush, pal.DotRingPen, opPt, 5, 5);
            var lbl = CreateText($"{CurrentLoadFraction * 100:F1}% · {CurrentEfficiency * 100:F1}%", 10.5, pal.LabelBrush, dpi);
            double lx = opPt.X + 12 + lbl.Width > rect.Right ? opPt.X - lbl.Width - 10 : opPt.X + 10;
            dc.DrawText(lbl, new Point(lx, Math.Max(rect.Top + 2, opPt.Y - 16)));
        }
    }

    private static FormattedText CreateText(string text, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, ChartTypeface, size, brush, dpi);

    private sealed class CurvePalette
    {
        public required Brush BackgroundBrush { get; init; }
        public required Pen GridPen { get; init; }
        public required Brush LabelBrush { get; init; }
        public required Brush LineBrush { get; init; }
        public required Pen LinePen { get; init; }
        public required Brush DotBrush { get; init; }
        public required Brush GlowBrush { get; init; }
        public required Pen DotRingPen { get; init; }

        public static CurvePalette Create(bool dark)
        {
            var lineColor = dark ? Color.FromRgb(96, 165, 250) : Color.FromRgb(37, 99, 235);
            var dotColor = dark ? Color.FromRgb(94, 230, 176) : Color.FromRgb(5, 150, 105);

            return new CurvePalette
            {
                BackgroundBrush = FreezeBrush(dark ? Color.FromArgb(140, 11, 16, 24) : Color.FromArgb(185, 255, 255, 255)),
                GridPen = FreezePen(dark ? Color.FromArgb(55, 38, 51, 66) : Color.FromArgb(95, 203, 213, 225), 1.0),
                LabelBrush = FreezeBrush(dark ? Color.FromRgb(148, 163, 184) : Color.FromRgb(71, 85, 105)),
                LineBrush = FreezeBrush(lineColor),
                LinePen = FreezePen(lineColor, 2.4),
                DotBrush = FreezeBrush(dotColor),
                GlowBrush = FreezeBrush(Color.FromArgb(72, dotColor.R, dotColor.G, dotColor.B)),
                DotRingPen = FreezePen(dark ? Color.FromRgb(241, 245, 249) : Color.FromRgb(255, 255, 255), 1.5)
            };
        }

        private static SolidColorBrush FreezeBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static Pen FreezePen(Color c, double thickness)
        {
            var p = new Pen(FreezeBrush(c), thickness);
            p.Freeze();
            return p;
        }
    }
}
