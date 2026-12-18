using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using WattScope.Core.Constants;
using WattScope.Core.Models;

namespace WattScope.UI.Controls;

public sealed class InteractivePowerChart : FrameworkElement
{
    public static readonly DependencyProperty BucketsProperty =
        DependencyProperty.Register(
            nameof(Buckets),
            typeof(IReadOnlyList<RollupBucket>),
            typeof(InteractivePowerChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty GapsProperty =
        DependencyProperty.Register(
            nameof(Gaps),
            typeof(IReadOnlyList<EnergyGapRecord>),
            typeof(InteractivePowerChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowMinMaxBandProperty =
        DependencyProperty.Register(
            nameof(ShowMinMaxBand),
            typeof(bool),
            typeof(InteractivePowerChart),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsDarkThemeProperty =
        DependencyProperty.Register(
            nameof(IsDarkTheme),
            typeof(bool),
            typeof(InteractivePowerChart),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly TimeZoneInfo VnTz = EvnReferenceSeeds.GetVietnamTimeZone();

    private double _viewStart = 0.0;
    private double _viewEnd = 1.0;
    private bool _isPanning;
    private Point _panAnchor;
    private double _panStartView;
    private double _panEndView;
    private Point? _hoverPoint;

    public IReadOnlyList<RollupBucket>? Buckets
    {
        get => (IReadOnlyList<RollupBucket>?)GetValue(BucketsProperty);
        set => SetValue(BucketsProperty, value);
    }

    public IReadOnlyList<EnergyGapRecord>? Gaps
    {
        get => (IReadOnlyList<EnergyGapRecord>?)GetValue(GapsProperty);
        set => SetValue(GapsProperty, value);
    }

    public bool ShowMinMaxBand
    {
        get => (bool)GetValue(ShowMinMaxBandProperty);
        set => SetValue(ShowMinMaxBandProperty, value);
    }

    public bool IsDarkTheme
    {
        get => (bool)GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    public InteractivePowerChart()
    {
        ClipToBounds = true;
        Cursor = Cursors.Cross;
        Focusable = true;
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is InteractivePowerChart chart)
        {
            if (chart._viewEnd - chart._viewStart >= 0.999)
            {
                chart._viewStart = 0.0;
                chart._viewEnd = 1.0;
            }
            chart.InvalidateVisual();
        }
    }

    public void ResetZoom()
    {
        _viewStart = 0.0;
        _viewEnd = 1.0;
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (ActualWidth <= 60)
        {
            return;
        }

        double plotLeft = 54;
        double plotWidth = Math.Max(10, ActualWidth - plotLeft - 16);
        double relX = Math.Clamp((e.GetPosition(this).X - plotLeft) / plotWidth, 0.0, 1.0);
        double currentSpan = _viewEnd - _viewStart;
        double anchor = _viewStart + relX * currentSpan;

        double zoomFactor = e.Delta > 0 ? 0.78 : 1.28;
        double nextSpan = Math.Clamp(currentSpan * zoomFactor, 0.03, 1.0);

        double nextStart = anchor - relX * nextSpan;
        double nextEnd = nextStart + nextSpan;

        if (nextStart < 0.0)
        {
            nextStart = 0.0;
            nextEnd = nextSpan;
        }
        if (nextEnd > 1.0)
        {
            nextEnd = 1.0;
            nextStart = Math.Max(0.0, 1.0 - nextSpan);
        }

        _viewStart = nextStart;
        _viewEnd = nextEnd;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount == 2)
        {
            ResetZoom();
            e.Handled = true;
            return;
        }

        _isPanning = true;
        _panAnchor = e.GetPosition(this);
        _panStartView = _viewStart;
        _panEndView = _viewEnd;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        _hoverPoint = pos;

        if (_isPanning && ActualWidth > 60)
        {
            double plotWidth = Math.Max(10, ActualWidth - 70);
            double span = _panEndView - _panStartView;
            double deltaNorm = ((_panAnchor.X - pos.X) / plotWidth) * span;
            double nextStart = _panStartView + deltaNorm;
            double nextEnd = _panEndView + deltaNorm;

            if (nextStart < 0.0)
            {
                nextStart = 0.0;
                nextEnd = span;
            }
            if (nextEnd > 1.0)
            {
                nextEnd = 1.0;
                nextStart = Math.Max(0.0, 1.0 - span);
            }

            _viewStart = nextStart;
            _viewEnd = nextEnd;
        }

        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isPanning)
        {
            _isPanning = false;
            ReleaseMouseCapture();
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverPoint = null;
        if (_isPanning)
        {
            _isPanning = false;
            ReleaseMouseCapture();
        }
        InvalidateVisual();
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
        var lineColor = dark ? Color.FromRgb(16, 185, 129) : Color.FromRgb(5, 150, 105);
        var bandColor = dark ? Color.FromArgb(48, 20, 184, 166) : Color.FromArgb(45, 13, 148, 136);
        var gapBrush = new SolidColorBrush(dark ? Color.FromArgb(55, 245, 158, 11) : Color.FromArgb(45, 217, 119, 6));
        var gapPen = new Pen(new SolidColorBrush(Color.FromArgb(140, 245, 158, 11)), 1) { DashStyle = DashStyles.Dash };

        double padLeft = 54;
        double padRight = 16;
        double padTop = 16;
        double padBottom = 28;
        var plotRect = new Rect(padLeft, padTop, Math.Max(10, w - padLeft - padRight), Math.Max(10, h - padTop - padBottom));

        dc.DrawRoundedRectangle(bgBrush, null, new Rect(0, 0, w, h), 10, 10);

        var buckets = Buckets;
        if (buckets is null || buckets.Count == 0)
        {
            var emptyText = CreateText("Waiting for telemetry samples...", 12.5, labelBrush, dpi);
            dc.DrawText(emptyText, new Point(plotRect.Left + (plotRect.Width - emptyText.Width) / 2, plotRect.Top + (plotRect.Height - emptyText.Height) / 2));
            return;
        }

        long minMs = buckets[0].BucketStartUtc.ToUnixTimeMilliseconds();
        long maxMs = buckets[^1].BucketStartUtc.ToUnixTimeMilliseconds();
        if (maxMs <= minMs)
        {
            maxMs = minMs + 1000;
        }

        long fullSpan = maxMs - minMs;
        long visStartMs = minMs + (long)(_viewStart * fullSpan);
        long visEndMs = minMs + (long)(_viewEnd * fullSpan);
        if (visEndMs <= visStartMs)
        {
            visEndMs = visStartMs + 1000;
        }

        var visible = buckets
            .Where(b =>
            {
                long ts = b.BucketStartUtc.ToUnixTimeMilliseconds();
                return ts >= visStartMs && ts <= visEndMs;
            })
            .ToList();

        if (visible.Count == 0)
        {
            visible = [.. buckets.Take(1)];
        }

        double maxWatts = Math.Max(20.0, visible.Max(b => Math.Max(b.MaxWatts, b.AvgWatts)) * 1.15);
        double niceMax = Math.Ceiling(maxWatts / 25.0) * 25.0;

        // Horizontal Y-axis grid lines
        const int yTicks = 4;
        for (int i = 0; i <= yTicks; i++)
        {
            double frac = (double)i / yTicks;
            double y = plotRect.Bottom - frac * plotRect.Height;
            dc.DrawLine(gridPen, new Point(plotRect.Left, y), new Point(plotRect.Right, y));
            double valW = frac * niceMax;
            var txt = CreateText($"{valW:F0} W", 10.5, labelBrush, dpi);
            dc.DrawText(txt, new Point(Math.Max(2, plotRect.Left - txt.Width - 6), y - txt.Height / 2));
        }

        double MapX(long tsMs) =>
            plotRect.Left + ((double)(tsMs - visStartMs) / (visEndMs - visStartMs)) * plotRect.Width;

        double MapY(double watts) =>
            plotRect.Bottom - Math.Clamp(watts / niceMax, 0.0, 1.0) * plotRect.Height;

        // Shaded EnergyGapRecord bands
        if (Gaps is { Count: > 0 })
        {
            foreach (var gap in Gaps)
            {
                long gs = gap.StartUtc.ToUnixTimeMilliseconds();
                long ge = gap.EndUtc.ToUnixTimeMilliseconds();
                if (ge < visStartMs || gs > visEndMs)
                {
                    continue;
                }

                double x1 = Math.Clamp(MapX(gs), plotRect.Left, plotRect.Right);
                double x2 = Math.Clamp(MapX(ge), plotRect.Left, plotRect.Right);
                double gw = Math.Max(3.0, x2 - x1);
                dc.DrawRectangle(gapBrush, null, new Rect(x1, plotRect.Top, gw, plotRect.Height));
                dc.DrawLine(gapPen, new Point(x1, plotRect.Top), new Point(x1, plotRect.Bottom));
            }
        }

        // Min-Max band + Area fill + Average polyline
        if (visible.Count >= 2)
        {
            if (ShowMinMaxBand)
            {
                var bandGeo = new StreamGeometry();
                using (var ctx = bandGeo.Open())
                {
                    ctx.BeginFigure(new Point(MapX(visible[0].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(visible[0].MaxWatts)), true, true);
                    for (int i = 1; i < visible.Count; i++)
                    {
                        ctx.LineTo(new Point(MapX(visible[i].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(visible[i].MaxWatts)), true, false);
                    }
                    for (int i = visible.Count - 1; i >= 0; i--)
                    {
                        ctx.LineTo(new Point(MapX(visible[i].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(visible[i].MinWatts)), true, false);
                    }
                }
                bandGeo.Freeze();
                dc.DrawGeometry(new SolidColorBrush(bandColor), null, bandGeo);
            }

            var areaGeo = new StreamGeometry();
            var lineGeo = new StreamGeometry();
            using (var aCtx = areaGeo.Open())
            using (var lCtx = lineGeo.Open())
            {
                var firstPt = new Point(MapX(visible[0].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(visible[0].AvgWatts));
                aCtx.BeginFigure(new Point(firstPt.X, plotRect.Bottom), true, true);
                aCtx.LineTo(firstPt, true, false);
                lCtx.BeginFigure(firstPt, false, false);

                for (int i = 1; i < visible.Count; i++)
                {
                    var pt = new Point(MapX(visible[i].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(visible[i].AvgWatts));
                    aCtx.LineTo(pt, true, false);
                    lCtx.LineTo(pt, true, false);
                }

                var lastPt = new Point(MapX(visible[^1].BucketStartUtc.ToUnixTimeMilliseconds()), plotRect.Bottom);
                aCtx.LineTo(lastPt, true, false);
            }
            areaGeo.Freeze();
            lineGeo.Freeze();

            var areaBrush = new LinearGradientBrush(
                Color.FromArgb(80, lineColor.R, lineColor.G, lineColor.B),
                Color.FromArgb(4, lineColor.R, lineColor.G, lineColor.B),
                new Point(0, 0),
                new Point(0, 1));
            dc.DrawGeometry(areaBrush, null, areaGeo);
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(lineColor), 2.0), lineGeo);
        }
        else
        {
            var pt = new Point(MapX(visible[0].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(visible[0].AvgWatts));
            dc.DrawEllipse(new SolidColorBrush(lineColor), null, pt, 4, 4);
        }

        // X-axis time labels (Asia/Ho_Chi_Minh)
        const int xTicks = 5;
        var spanSpan = TimeSpan.FromMilliseconds(visEndMs - visStartMs);
        string fmt = spanSpan.TotalDays >= 2 ? "MM-dd HH:mm" : "HH:mm:ss";
        for (int i = 0; i <= xTicks; i++)
        {
            double frac = (double)i / xTicks;
            long ts = visStartMs + (long)(frac * (visEndMs - visStartMs));
            double x = plotRect.Left + frac * plotRect.Width;
            var localDt = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(ts), VnTz);
            var txt = CreateText(localDt.ToString(fmt, CultureInfo.InvariantCulture), 10.5, labelBrush, dpi);
            double tx = Math.Clamp(x - txt.Width / 2, plotRect.Left, Math.Max(plotRect.Left, plotRect.Right - txt.Width));
            dc.DrawText(txt, new Point(tx, plotRect.Bottom + 6));
        }

        // Hover crosshair + tooltip
        if (_hoverPoint is Point hp && plotRect.Contains(hp))
        {
            double rel = (hp.X - plotRect.Left) / plotRect.Width;
            long targetMs = visStartMs + (long)(rel * (visEndMs - visStartMs));

            RollupBucket? nearest = null;
            long bestDiff = long.MaxValue;
            foreach (var b in visible)
            {
                long diff = Math.Abs(b.BucketStartUtc.ToUnixTimeMilliseconds() - targetMs);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    nearest = b;
                }
            }

            if (nearest is not null)
            {
                double nx = MapX(nearest.BucketStartUtc.ToUnixTimeMilliseconds());
                double ny = MapY(nearest.AvgWatts);

                var crossPen = new Pen(new SolidColorBrush(Color.FromArgb(140, 20, 184, 166)), 1) { DashStyle = DashStyles.Dot };
                dc.DrawLine(crossPen, new Point(nx, plotRect.Top), new Point(nx, plotRect.Bottom));
                dc.DrawEllipse(new SolidColorBrush(lineColor), new Pen(Brushes.White, 1.5), new Point(nx, ny), 4.5, 4.5);

                var localDt = TimeZoneInfo.ConvertTime(nearest.BucketStartUtc, VnTz);
                string tooltipStr = $"{localDt:yyyy-MM-dd HH:mm:ss} (+07)\n" +
                                    $"Avg: {nearest.AvgWatts:F1} W  (Min {nearest.MinWatts:F1} / Max {nearest.MaxWatts:F1})\n" +
                                    $"Energy: {nearest.EnergyWh:F3} Wh  |  Cost: {nearest.CostVnd:N0} VNĐ";

                var activeGap = Gaps?.FirstOrDefault(g =>
                    targetMs >= g.StartUtc.ToUnixTimeMilliseconds() &&
                    targetMs <= g.EndUtc.ToUnixTimeMilliseconds());
                if (activeGap is not null)
                {
                    tooltipStr += $"\nGap: {activeGap.Reason} ({(activeGap.EndUtc - activeGap.StartUtc).TotalMinutes:F1} min)";
                }

                var tipFg = new SolidColorBrush(dark ? Color.FromRgb(243, 244, 246) : Color.FromRgb(15, 23, 42));
                var tipBg = new SolidColorBrush(dark ? Color.FromArgb(235, 19, 26, 34) : Color.FromArgb(245, 255, 255, 255));
                var tipBorder = new Pen(new SolidColorBrush(lineColor), 1);

                var tipText = CreateText(tooltipStr, 11, tipFg, dpi);
                double boxW = tipText.Width + 16;
                double boxH = tipText.Height + 12;
                double boxX = nx + 12 + boxW > plotRect.Right ? nx - boxW - 12 : nx + 12;
                double boxY = Math.Clamp(hp.Y - boxH / 2, plotRect.Top + 4, Math.Max(plotRect.Top + 4, plotRect.Bottom - boxH - 4));

                dc.DrawRoundedRectangle(tipBg, tipBorder, new Rect(boxX, boxY, boxW, boxH), 8, 8);
                dc.DrawText(tipText, new Point(boxX + 8, boxY + 6));
            }
        }
    }

    private static FormattedText CreateText(string text, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, dpi);
}
