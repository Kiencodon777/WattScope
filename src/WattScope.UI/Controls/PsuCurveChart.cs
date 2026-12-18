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
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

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

        var bgBrush = new SolidColorBrush(dark ? Color.FromArgb(90, 11, 15, 20) : Color.FromArgb(140, 248, 250, 252));
        var gridPen = new Pen(new SolidColorBrush(dark ? Color.FromArgb(36, 255, 255, 255) : Color.FromArgb(38, 15, 23, 42)), 1);
        var labelBrush = new SolidColorBrush(dark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(71, 85, 105));
        var lineColor = dark ? Color.FromRgb(20, 184, 166) : Color.FromRgb(13, 148, 136);
        var dotColor = dark ? Color.FromRgb(16, 185, 129) : Color.FromRgb(5, 150, 105);

        double padLeft = 48;
        double padRight = 18;
        double padTop = 16;
        double padBottom = 28;
        var rect = new Rect(padLeft, padTop, Math.Max(10, w - padLeft - padRight), Math.Max(10, h - padTop - padBottom));
        dc.DrawRoundedRectangle(bgBrush, null, new Rect(0, 0, w, h), 10, 10);

        double MapX(double load) => rect.Left + Math.Clamp(load / 1.20, 0.0, 1.0) * rect.Width;
        double MapY(double eff) => rect.Bottom - Math.Clamp((eff - 0.40) / 0.60, 0.0, 1.0) * rect.Height;

        foreach (double eff in new[] { 0.50, 0.65, 0.80, 0.90, 1.00 })
        {
            double y = MapY(eff);
            dc.DrawLine(gridPen, new Point(rect.Left, y), new Point(rect.Right, y));
            var t = CreateText($"{eff * 100:F0}%", 10.5, labelBrush, dpi);
            dc.DrawText(t, new Point(Math.Max(2, rect.Left - t.Width - 6), y - t.Height / 2));
        }

        foreach (double load in new[] { 0.10, 0.20, 0.50, 0.80, 1.00, 1.20 })
        {
            double x = MapX(load);
            dc.DrawLine(gridPen, new Point(x, rect.Top), new Point(x, rect.Bottom));
            var t = CreateText($"{load * 100:F0}%", 10.5, labelBrush, dpi);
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
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(lineColor), 2.5), geo);

            foreach (var p in pts)
            {
                dc.DrawEllipse(new SolidColorBrush(lineColor), null, new Point(MapX(p.LoadFraction), MapY(p.Efficiency)), 3.2, 3.2);
            }
        }

        if (CurrentLoadFraction > 0 && CurrentEfficiency > 0)
        {
            var opPt = new Point(MapX(CurrentLoadFraction), MapY(CurrentEfficiency));
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(70, dotColor.R, dotColor.G, dotColor.B)), null, opPt, 10, 10);
            dc.DrawEllipse(new SolidColorBrush(dotColor), new Pen(Brushes.White, 1.5), opPt, 5, 5);
            var lbl = CreateText($"{CurrentLoadFraction * 100:F1}% load · {CurrentEfficiency * 100:F1}% η", 10.5, labelBrush, dpi);
            double lx = opPt.X + 12 + lbl.Width > rect.Right ? opPt.X - lbl.Width - 10 : opPt.X + 10;
            dc.DrawText(lbl, new Point(lx, Math.Max(rect.Top + 2, opPt.Y - 16)));
        }
    }

    private static FormattedText CreateText(string text, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, dpi);
}
