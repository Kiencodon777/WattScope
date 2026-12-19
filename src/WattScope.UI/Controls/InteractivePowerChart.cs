using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using WattScope.Core.Constants;
using WattScope.Core.Formatting;
using WattScope.Core.Models;

namespace WattScope.UI.Controls;

public enum ChartMetric
{
    Watts = 0,
    Kwh = 1,
    Vnd = 2
}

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
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnThemeOrMetricChanged));

    public static readonly DependencyProperty MetricProperty =
        DependencyProperty.Register(
            nameof(Metric),
            typeof(ChartMetric),
            typeof(InteractivePowerChart),
            new FrameworkPropertyMetadata(ChartMetric.Watts, FrameworkPropertyMetadataOptions.AffectsRender, OnThemeOrMetricChanged));

    public static readonly DependencyProperty LanguageCodeProperty =
        DependencyProperty.Register(
            nameof(LanguageCode),
            typeof(string),
            typeof(InteractivePowerChart),
            new FrameworkPropertyMetadata("vi-VN", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectedBucketProperty =
        DependencyProperty.Register(
            nameof(SelectedBucket),
            typeof(RollupBucket),
            typeof(InteractivePowerChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly TimeZoneInfo VnTz = EvnReferenceSeeds.GetVietnamTimeZone();
    private static readonly Typeface ChartTypeface = new("Segoe UI Variable Text, Segoe UI");

    private double _viewStart = 0.0;
    private double _viewEnd = 1.0;
    private bool _isPanning;
    private Point _panAnchor;
    private double _panStartView;
    private double _panEndView;
    private bool _dragMoved;
    private Point? _hoverPoint;

    private ThemePalette? _cachedPalette;
    private bool _cachedDark;
    private ChartMetric _cachedMetric;

    public event EventHandler<RollupBucket>? BucketClicked;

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

    public ChartMetric Metric
    {
        get => (ChartMetric)GetValue(MetricProperty);
        set => SetValue(MetricProperty, value);
    }

    public string LanguageCode
    {
        get => (string)GetValue(LanguageCodeProperty);
        set => SetValue(LanguageCodeProperty, value);
    }

    public RollupBucket? SelectedBucket
    {
        get => (RollupBucket?)GetValue(SelectedBucketProperty);
        set => SetValue(SelectedBucketProperty, value);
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

    private static void OnThemeOrMetricChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is InteractivePowerChart chart)
        {
            chart._cachedPalette = null;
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
        if (ActualWidth <= 80)
        {
            return;
        }

        double plotLeft = 64;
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
        _dragMoved = false;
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

        if (_isPanning && ActualWidth > 80)
        {
            if (Math.Abs(pos.X - _panAnchor.X) > 4.0)
            {
                _dragMoved = true;
            }

            double plotWidth = Math.Max(10, ActualWidth - 80);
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

            if (!_dragMoved)
            {
                var pos = e.GetPosition(this);
                var clicked = FindNearestVisibleBucket(pos);
                if (clicked is not null)
                {
                    SelectedBucket = clicked;
                    BucketClicked?.Invoke(this, clicked);
                }
            }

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

    private RollupBucket? FindNearestVisibleBucket(Point pos)
    {
        var buckets = Buckets;
        if (buckets is null || buckets.Count == 0 || ActualWidth <= 80)
        {
            return null;
        }

        double padLeft = 64;
        double padRight = 16;
        double plotW = Math.Max(10, ActualWidth - padLeft - padRight);
        if (pos.X < padLeft || pos.X > padLeft + plotW)
        {
            return null;
        }

        long minMs = buckets[0].BucketStartUtc.ToUnixTimeMilliseconds();
        long maxMs = buckets[^1].BucketStartUtc.ToUnixTimeMilliseconds();
        if (maxMs <= minMs)
        {
            maxMs = minMs + 1000;
        }

        long fullSpan = maxMs - minMs;
        long visStartMs = minMs + (long)(_viewStart * fullSpan);
        long visEndMs = Math.Max(visStartMs + 1000, minMs + (long)(_viewEnd * fullSpan));

        double rel = (pos.X - padLeft) / plotW;
        long targetMs = visStartMs + (long)(rel * (visEndMs - visStartMs));

        RollupBucket? nearest = null;
        long bestDiff = long.MaxValue;
        foreach (var b in buckets)
        {
            long ts = b.BucketStartUtc.ToUnixTimeMilliseconds();
            if (ts < visStartMs || ts > visEndMs)
            {
                continue;
            }
            long diff = Math.Abs(ts - targetMs);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                nearest = b;
            }
        }
        return nearest;
    }

    /// <summary>
    /// Computes contiguous non-gap segment index ranges across <paramref name="visible"/> buckets.
    /// Breaks whenever an <see cref="EnergyGapRecord"/> overlaps or consecutive timestamp delta exceeds
    /// <c>max(15s, 3 * expectedInterval)</c>.
    /// </summary>
    public static IReadOnlyList<(int StartIndex, int EndIndex)> ComputeContiguousSegments(
        IReadOnlyList<RollupBucket> visible,
        IReadOnlyList<EnergyGapRecord>? gaps,
        out long gapThresholdMs,
        out List<(long StartMs, long EndMs)> detectedTimeBreaks)
    {
        detectedTimeBreaks = [];
        if (visible.Count == 0)
        {
            gapThresholdMs = 15_000L;
            return [];
        }

        var deltas = new List<long>(Math.Max(1, visible.Count - 1));
        for (int i = 1; i < visible.Count; i++)
        {
            long d = visible[i].BucketStartUtc.ToUnixTimeMilliseconds() - visible[i - 1].BucketStartUtc.ToUnixTimeMilliseconds();
            if (d > 0)
            {
                deltas.Add(d);
            }
        }

        long expectedIntervalMs = 60_000L;
        if (deltas.Count > 0)
        {
            deltas.Sort();
            expectedIntervalMs = Math.Clamp(deltas[deltas.Count / 2], 1_000L, 86_400_000L);
        }

        gapThresholdMs = Math.Max(15_000L, expectedIntervalMs * 3L);

        var gapRanges = gaps is { Count: > 0 }
            ? gaps.Select(g => (Start: g.StartUtc.ToUnixTimeMilliseconds(), End: g.EndUtc.ToUnixTimeMilliseconds())).ToList()
            : [];

        var segments = new List<(int, int)>();
        int segStart = 0;

        for (int i = 1; i < visible.Count; i++)
        {
            long prevTs = visible[i - 1].BucketStartUtc.ToUnixTimeMilliseconds();
            long currTs = visible[i].BucketStartUtc.ToUnixTimeMilliseconds();
            long delta = currTs - prevTs;

            bool exceedsTime = delta > gapThresholdMs;
            bool overlapsRecordedGap = false;
            for (int g = 0; g < gapRanges.Count; g++)
            {
                var (gs, ge) = gapRanges[g];
                // Break whenever any recorded EnergyGapRecord overlaps the interior (prevTs, currTs) span
                if (gs < currTs && ge > prevTs)
                {
                    overlapsRecordedGap = true;
                    break;
                }
            }

            if (exceedsTime || overlapsRecordedGap)
            {
                segments.Add((segStart, i - 1));
                segStart = i;
                if (exceedsTime && !overlapsRecordedGap)
                {
                    detectedTimeBreaks.Add((prevTs, currTs));
                }
            }
        }

        segments.Add((segStart, visible.Count - 1));
        return segments;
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

        var palette = GetOrCreatePalette();
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string lang = string.IsNullOrWhiteSpace(LanguageCode) ? "vi-VN" : LanguageCode;
        bool vi = WattScopeFormatter.IsVietnamese(lang);

        double padLeft = 68;
        double padRight = 16;
        double padTop = 18;
        double padBottom = 30;
        var plotRect = new Rect(padLeft, padTop, Math.Max(10, w - padLeft - padRight), Math.Max(10, h - padTop - padBottom));

        dc.DrawRoundedRectangle(palette.BackgroundBrush, null, new Rect(0, 0, w, h), 10, 10);

        var buckets = Buckets;
        if (buckets is null || buckets.Count == 0)
        {
            string emptyMsg = vi ? "Đang chờ dữ liệu đo..." : "Waiting for telemetry samples...";
            var emptyText = CreateText(emptyMsg, 12.5, palette.LabelBrush, dpi, lang);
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
        long visEndMs = Math.Max(visStartMs + 1000, minMs + (long)(_viewEnd * fullSpan));

        var visible = new List<RollupBucket>(buckets.Count);
        for (int i = 0; i < buckets.Count; i++)
        {
            long ts = buckets[i].BucketStartUtc.ToUnixTimeMilliseconds();
            if (ts >= visStartMs && ts <= visEndMs)
            {
                visible.Add(buckets[i]);
            }
        }

        if (visible.Count == 0)
        {
            visible.Add(buckets[0]);
        }

        double rawMax = 0.0;
        for (int i = 0; i < visible.Count; i++)
        {
            double val = GetMetricValue(visible[i]);
            if (Metric == ChartMetric.Watts)
            {
                val = Math.Max(val, visible[i].MaxWatts);
            }
            if (val > rawMax)
            {
                rawMax = val;
            }
        }

        double niceMax = ComputeNiceMax(rawMax, Metric);

        // Y-axis ticks & horizontal gridlines
        const int yTicks = 4;
        for (int i = 0; i <= yTicks; i++)
        {
            double frac = (double)i / yTicks;
            double y = plotRect.Bottom - frac * plotRect.Height;
            dc.DrawLine(palette.GridPen, new Point(plotRect.Left, y), new Point(plotRect.Right, y));
            string tickLabel = FormatAxisMetricValue(frac * niceMax, lang);
            var txt = CreateText(tickLabel, 10.5, palette.LabelBrush, dpi, lang);
            dc.DrawText(txt, new Point(Math.Max(2, plotRect.Left - txt.Width - 6), y - txt.Height / 2));
        }

        double MapX(long tsMs) =>
            plotRect.Left + ((double)(tsMs - visStartMs) / (visEndMs - visStartMs)) * plotRect.Width;

        double MapY(double value) =>
            plotRect.Bottom - Math.Clamp(value / niceMax, 0.0, 1.0) * plotRect.Height;

        var segments = ComputeContiguousSegments(visible, Gaps, out _, out var detectedTimeBreaks);

        // Render neutral shaded gap bands for explicit Gaps AND implicit large time breaks
        string gapBandText = vi ? "Nghỉ / Tắt máy / Thiếu dữ liệu" : "Idle / Off / Missing data";
        var allGapBands = new List<(long StartMs, long EndMs)>();
        if (Gaps is { Count: > 0 })
        {
            foreach (var g in Gaps)
            {
                allGapBands.Add((g.StartUtc.ToUnixTimeMilliseconds(), g.EndUtc.ToUnixTimeMilliseconds()));
            }
        }
        allGapBands.AddRange(detectedTimeBreaks);

        foreach (var (gs, ge) in allGapBands)
        {
            if (ge < visStartMs || gs > visEndMs)
            {
                continue;
            }

            double x1 = Math.Clamp(MapX(gs), plotRect.Left, plotRect.Right);
            double x2 = Math.Clamp(MapX(ge), plotRect.Left, plotRect.Right);
            double gw = Math.Max(4.0, x2 - x1);
            var bandRect = new Rect(x1, plotRect.Top, gw, plotRect.Height);
            dc.DrawRectangle(palette.GapBrush, null, bandRect);
            dc.DrawLine(palette.GapPen, new Point(x1, plotRect.Top), new Point(x1, plotRect.Bottom));
            if (x2 > x1 + 2)
            {
                dc.DrawLine(palette.GapPen, new Point(x2, plotRect.Top), new Point(x2, plotRect.Bottom));
            }

            if (gw >= 120)
            {
                var lbl = CreateText(gapBandText, 10, palette.GapLabelBrush, dpi, lang);
                if (lbl.Width < gw - 8)
                {
                    dc.DrawText(lbl, new Point(x1 + (gw - lbl.Width) / 2, plotRect.Top + 6));
                }
            }
        }

        // Render each contiguous segment separately — NEVER connect across gaps
        if (Metric == ChartMetric.Watts && ShowMinMaxBand)
        {
            var bandGeo = new StreamGeometry();
            using (var ctx = bandGeo.Open())
            {
                foreach (var (startIdx, endIdx) in segments)
                {
                    if (endIdx - startIdx < 1)
                    {
                        continue;
                    }
                    ctx.BeginFigure(new Point(MapX(visible[startIdx].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(visible[startIdx].MaxWatts)), true, true);
                    for (int i = startIdx + 1; i <= endIdx; i++)
                    {
                        ctx.LineTo(new Point(MapX(visible[i].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(visible[i].MaxWatts)), true, false);
                    }
                    for (int i = endIdx; i >= startIdx; i--)
                    {
                        ctx.LineTo(new Point(MapX(visible[i].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(visible[i].MinWatts)), true, false);
                    }
                }
            }
            bandGeo.Freeze();
            dc.DrawGeometry(palette.MinMaxBandBrush, null, bandGeo);
        }

        var areaGeo = new StreamGeometry();
        var lineGeo = new StreamGeometry();
        using (var aCtx = areaGeo.Open())
        using (var lCtx = lineGeo.Open())
        {
            foreach (var (startIdx, endIdx) in segments)
            {
                if (endIdx - startIdx < 1)
                {
                    continue;
                }

                var firstPt = new Point(MapX(visible[startIdx].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(GetMetricValue(visible[startIdx])));
                aCtx.BeginFigure(new Point(firstPt.X, plotRect.Bottom), true, true);
                aCtx.LineTo(firstPt, true, false);
                lCtx.BeginFigure(firstPt, false, false);

                for (int i = startIdx + 1; i <= endIdx; i++)
                {
                    var pt = new Point(MapX(visible[i].BucketStartUtc.ToUnixTimeMilliseconds()), MapY(GetMetricValue(visible[i])));
                    aCtx.LineTo(pt, true, false);
                    lCtx.LineTo(pt, true, false);
                }

                var lastX = MapX(visible[endIdx].BucketStartUtc.ToUnixTimeMilliseconds());
                aCtx.LineTo(new Point(lastX, plotRect.Bottom), true, false);
            }
        }
        areaGeo.Freeze();
        lineGeo.Freeze();

        dc.DrawGeometry(palette.AreaBrush, null, areaGeo);
        dc.DrawGeometry(null, palette.LinePen, lineGeo);

        // Draw dots for isolated single-bucket segments or small discrete day counts
        bool drawPoints = visible.Count <= 45;
        foreach (var (startIdx, endIdx) in segments)
        {
            if (startIdx == endIdx || drawPoints)
            {
                for (int i = startIdx; i <= endIdx; i++)
                {
                    var b = visible[i];
                    var pt = new Point(MapX(b.BucketStartUtc.ToUnixTimeMilliseconds()), MapY(GetMetricValue(b)));
                    bool isSel = SelectedBucket is not null && SelectedBucket.BucketStartUtc == b.BucketStartUtc;
                    dc.DrawEllipse(
                        isSel ? palette.SelectedPointBrush : palette.LineBrush,
                        isSel ? palette.SelectedRingPen : null,
                        pt,
                        isSel ? 5.5 : 3.2,
                        isSel ? 5.5 : 3.2);
                }
            }
        }

        // X-axis time labels (Asia/Ho_Chi_Minh)
        const int xTicks = 5;
        var spanSpan = TimeSpan.FromMilliseconds(visEndMs - visStartMs);
        string fmt = spanSpan.TotalDays >= 2 ? (vi ? "dd/MM" : "MM/dd") : "HH:mm";
        for (int i = 0; i <= xTicks; i++)
        {
            double frac = (double)i / xTicks;
            long ts = visStartMs + (long)(frac * (visEndMs - visStartMs));
            double x = plotRect.Left + frac * plotRect.Width;
            var localDt = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(ts), VnTz);
            var txt = CreateText(localDt.ToString(fmt, WattScopeFormatter.ResolveCulture(lang)), 10.5, palette.LabelBrush, dpi, lang);
            double tx = Math.Clamp(x - txt.Width / 2, plotRect.Left, Math.Max(plotRect.Left, plotRect.Right - txt.Width));
            dc.DrawText(txt, new Point(tx, plotRect.Bottom + 6));
        }

        // Hover crosshair + localized tooltip
        if (_hoverPoint is Point hp && plotRect.Contains(hp))
        {
            double rel = (hp.X - plotRect.Left) / plotRect.Width;
            long targetMs = visStartMs + (long)(rel * (visEndMs - visStartMs));

            RollupBucket? nearest = null;
            long bestDiff = long.MaxValue;
            for (int i = 0; i < visible.Count; i++)
            {
                long diff = Math.Abs(visible[i].BucketStartUtc.ToUnixTimeMilliseconds() - targetMs);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    nearest = visible[i];
                }
            }

            if (nearest is not null)
            {
                double nx = MapX(nearest.BucketStartUtc.ToUnixTimeMilliseconds());
                double ny = MapY(GetMetricValue(nearest));

                dc.DrawLine(palette.CrosshairPen, new Point(nx, plotRect.Top), new Point(nx, plotRect.Bottom));
                dc.DrawEllipse(palette.LineBrush, palette.SelectedRingPen, new Point(nx, ny), 4.5, 4.5);

                string timeHeader = WattScopeFormatter.FormatDateTime(nearest.BucketStartUtc, lang);
                string powerLine = WattScopeFormatter.FormatWatts(nearest.AvgWatts, lang);
                string energyLine = WattScopeFormatter.FormatKwh(nearest.EnergyWh / 1000.0, lang);
                string costLine = WattScopeFormatter.FormatVnd(nearest.CostVnd, lang);

                string tooltipStr = vi
                    ? $"{timeHeader}\nCông suất: {powerLine} (Min {nearest.MinWatts:N0} / Max {nearest.MaxWatts:N0} W)\nĐiện năng: {energyLine} · Chi phí: {costLine}"
                    : $"{timeHeader}\nPower: {powerLine} (Min {nearest.MinWatts:N0} / Max {nearest.MaxWatts:N0} W)\nEnergy: {energyLine} · Cost: {costLine}";

                var activeGap = Gaps?.FirstOrDefault(g =>
                    targetMs >= g.StartUtc.ToUnixTimeMilliseconds() &&
                    targetMs <= g.EndUtc.ToUnixTimeMilliseconds());
                if (activeGap is not null)
                {
                    tooltipStr += vi
                        ? $"\nKhoảng nghỉ: {(activeGap.EndUtc - activeGap.StartUtc).TotalMinutes:N1} phút"
                        : $"\nGap: {(activeGap.EndUtc - activeGap.StartUtc).TotalMinutes:N1} min";
                }

                var tipText = CreateText(tooltipStr, 11.5, palette.TooltipForegroundBrush, dpi, lang);
                double boxW = tipText.Width + 18;
                double boxH = tipText.Height + 14;
                double boxX = nx + 12 + boxW > plotRect.Right ? Math.Max(plotRect.Left, nx - boxW - 12) : nx + 12;
                double boxY = Math.Clamp(hp.Y - boxH / 2, plotRect.Top + 4, Math.Max(plotRect.Top + 4, plotRect.Bottom - boxH - 4));

                dc.DrawRoundedRectangle(palette.TooltipBackgroundBrush, palette.TooltipBorderPen, new Rect(boxX, boxY, boxW, boxH), 8, 8);
                dc.DrawText(tipText, new Point(boxX + 9, boxY + 7));
            }
        }
    }

    private double GetMetricValue(RollupBucket b) => Metric switch
    {
        ChartMetric.Kwh => Math.Max(0.0, b.EnergyWh / 1000.0),
        ChartMetric.Vnd => Math.Max(0.0, (double)b.CostVnd),
        _ => Math.Max(0.0, b.AvgWatts)
    };

    private string FormatAxisMetricValue(double value, string lang) => Metric switch
    {
        ChartMetric.Kwh => WattScopeFormatter.FormatKwh(value, lang),
        ChartMetric.Vnd => WattScopeFormatter.FormatVnd(value, lang),
        _ => $"{value.ToString("N0", WattScopeFormatter.ResolveCulture(lang))} W"
    };

    private static double ComputeNiceMax(double rawMax, ChartMetric metric) => metric switch
    {
        ChartMetric.Kwh => Math.Max(0.1, Math.Ceiling(rawMax * 1.15 * 10.0) / 10.0),
        ChartMetric.Vnd => Math.Max(1000.0, Math.Ceiling((rawMax * 1.15) / 1000.0) * 1000.0),
        _ => Math.Ceiling(Math.Max(20.0, rawMax * 1.15) / 25.0) * 25.0
    };

    private ThemePalette GetOrCreatePalette()
    {
        bool dark = IsDarkTheme;
        var metric = Metric;
        if (_cachedPalette is not null && _cachedDark == dark && _cachedMetric == metric)
        {
            return _cachedPalette;
        }

        _cachedDark = dark;
        _cachedMetric = metric;
        _cachedPalette = ThemePalette.Create(dark, metric);
        return _cachedPalette;
    }

    private static FormattedText CreateText(string text, double size, Brush brush, double dpi, string lang) =>
        new(text, WattScopeFormatter.ResolveCulture(lang), FlowDirection.LeftToRight, ChartTypeface, size, brush, dpi);

    private sealed class ThemePalette
    {
        public required Brush BackgroundBrush { get; init; }
        public required Pen GridPen { get; init; }
        public required Brush LabelBrush { get; init; }
        public required Brush GapBrush { get; init; }
        public required Pen GapPen { get; init; }
        public required Brush GapLabelBrush { get; init; }
        public required Brush MinMaxBandBrush { get; init; }
        public required Brush AreaBrush { get; init; }
        public required Brush LineBrush { get; init; }
        public required Pen LinePen { get; init; }
        public required Pen CrosshairPen { get; init; }
        public required Brush SelectedPointBrush { get; init; }
        public required Pen SelectedRingPen { get; init; }
        public required Brush TooltipForegroundBrush { get; init; }
        public required Brush TooltipBackgroundBrush { get; init; }
        public required Pen TooltipBorderPen { get; init; }

        public static ThemePalette Create(bool dark, ChartMetric metric)
        {
            var lineColor = metric switch
            {
                ChartMetric.Kwh => dark ? Color.FromRgb(96, 165, 250) : Color.FromRgb(37, 99, 235),
                ChartMetric.Vnd => dark ? Color.FromRgb(167, 139, 250) : Color.FromRgb(124, 58, 237),
                _ => dark ? Color.FromRgb(94, 230, 176) : Color.FromRgb(5, 150, 105)
            };

            return new ThemePalette
            {
                BackgroundBrush = FreezeBrush(dark ? Color.FromArgb(140, 11, 16, 24) : Color.FromArgb(185, 255, 255, 255)),
                GridPen = FreezePen(dark ? Color.FromArgb(55, 38, 51, 66) : Color.FromArgb(95, 203, 213, 225), 1.0),
                LabelBrush = FreezeBrush(dark ? Color.FromRgb(148, 163, 184) : Color.FromRgb(71, 85, 105)),
                GapBrush = FreezeBrush(dark ? Color.FromArgb(95, 30, 41, 59) : Color.FromArgb(140, 226, 232, 240)),
                GapPen = FreezePen(dark ? Color.FromArgb(150, 100, 116, 139) : Color.FromArgb(170, 148, 163, 184), 1.0, DashStyles.Dash),
                GapLabelBrush = FreezeBrush(dark ? Color.FromRgb(148, 163, 184) : Color.FromRgb(71, 85, 105)),
                MinMaxBandBrush = FreezeBrush(Color.FromArgb(dark ? (byte)36 : (byte)32, lineColor.R, lineColor.G, lineColor.B)),
                AreaBrush = FreezeGradient(Color.FromArgb(72, lineColor.R, lineColor.G, lineColor.B), Color.FromArgb(4, lineColor.R, lineColor.G, lineColor.B)),
                LineBrush = FreezeBrush(lineColor),
                LinePen = FreezePen(lineColor, 2.2),
                CrosshairPen = FreezePen(Color.FromArgb(150, lineColor.R, lineColor.G, lineColor.B), 1.0, DashStyles.Dot),
                SelectedPointBrush = FreezeBrush(dark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(217, 119, 6)),
                SelectedRingPen = FreezePen(dark ? Color.FromRgb(241, 245, 249) : Color.FromRgb(255, 255, 255), 1.5),
                TooltipForegroundBrush = FreezeBrush(dark ? Color.FromRgb(241, 245, 249) : Color.FromRgb(15, 23, 42)),
                TooltipBackgroundBrush = FreezeBrush(dark ? Color.FromArgb(245, 24, 34, 48) : Color.FromArgb(250, 255, 255, 255)),
                TooltipBorderPen = FreezePen(lineColor, 1.2)
            };
        }

        private static SolidColorBrush FreezeBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static LinearGradientBrush FreezeGradient(Color top, Color bottom)
        {
            var b = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0, 1));
            b.Freeze();
            return b;
        }

        private static Pen FreezePen(Color c, double thickness, DashStyle? dash = null)
        {
            var p = new Pen(FreezeBrush(c), thickness);
            if (dash is not null)
            {
                p.DashStyle = dash;
            }
            p.Freeze();
            return p;
        }
    }
}
