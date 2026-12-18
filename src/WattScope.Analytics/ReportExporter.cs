using System.Globalization;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.Analytics;

public sealed class ReportExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public async Task ExportAsync(
        ExportRequest request,
        PeriodAnalyticsReport report,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(report);
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = Path.GetFullPath(request.OutputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        switch (request.Format)
        {
            case ExportFormat.Csv:
                await ExportCsvAsync(fullPath, request, report, cancellationToken).ConfigureAwait(false);
                break;
            case ExportFormat.Json:
                await ExportJsonAsync(fullPath, request, report, cancellationToken).ConfigureAwait(false);
                break;
            case ExportFormat.ExcelXlsx:
                ExportExcel(fullPath, request, report);
                break;
            case ExportFormat.Pdf:
                ExportPdf(fullPath, request, report);
                break;
            default:
                throw new NotSupportedException($"Unsupported export format '{request.Format}'.");
        }
    }

    private static async Task ExportCsvAsync(
        string path,
        ExportRequest request,
        PeriodAnalyticsReport report,
        CancellationToken cancellationToken)
    {
        var isVi = !request.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        var tz = EvnReferenceSeeds.GetVietnamTimeZone();
        var sb = new StringBuilder();

        sb.AppendLine(isVi
            ? "ThoiGian(Asia/Ho_Chi_Minh),CongSuatTB(W),CongSuatMin(W),CongSuatMax(W),DienNang(Wh),TienDien(VND),PhienBanBieuGia,SoMau"
            : "Timestamp(Asia/Ho_Chi_Minh),AvgWatts(W),MinWatts(W),MaxWatts(W),Energy(Wh),Cost(VND),TariffVersionId,SampleCount");

        foreach (var b in report.Timeline.Buckets)
        {
            var localTs = TimeZoneInfo.ConvertTime(b.BucketStartUtc, tz).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            sb.Append(CsvEscape(localTs)).Append(',')
              .Append(b.AvgWatts.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(b.MinWatts.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(b.MaxWatts.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(b.EnergyWh.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(b.CostVnd.ToString("F0", CultureInfo.InvariantCulture)).Append(',')
              .Append(CsvEscape(b.TariffVersionId)).Append(',')
              .Append(b.SampleCount.ToString(CultureInfo.InvariantCulture))
              .AppendLine();
        }

        if (request.IncludeApps && report.TopApps.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(isVi
                ? "UngDung,PID,CPU(%),GPU(%),Disk(B/s),RAM(MB),CongSuatPhanBo(W),DienNang(Wh)"
                : "ProcessName,PID,CpuPercent,GpuPercent,DiskBytesPerSec,MemoryMb,AttributedWatts,EnergyWh");

            foreach (var app in report.TopApps)
            {
                sb.Append(CsvEscape(app.ProcessName)).Append(',')
                  .Append(app.Pid.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(app.CpuPercent.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
                  .Append(app.GpuPercent.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
                  .Append(app.DiskBytesPerSec.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
                  .Append(app.MemoryMb.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
                  .Append(app.AttributedWatts.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
                  .Append(app.EnergyWh.ToString("F4", CultureInfo.InvariantCulture))
                  .AppendLine();
            }
        }

        // UTF-8 with BOM so Excel opens Vietnamese headers cleanly
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await File.WriteAllTextAsync(path, sb.ToString(), utf8Bom, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExportJsonAsync(
        string path,
        ExportRequest request,
        PeriodAnalyticsReport report,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            GeneratedUtc = DateTimeOffset.UtcNow,
            Language = request.Language,
            FromUtc = report.FromUtc,
            ToUtc = report.ToUtc,
            CycleStartDate = report.CycleStartDate,
            CycleEndDate = report.CycleEndDate,
            Summary = new
            {
                report.Timeline.TotalEnergyKwh,
                report.Timeline.AvgWatts,
                report.Timeline.PeakWatts,
                TotalGapSeconds = report.TotalGapDuration.TotalSeconds,
                Billing = request.IncludeBilling ? report.Billing : null
            },
            TariffSchedule = request.Schedule,
            TimelineBuckets = report.Timeline.Buckets,
            Gaps = report.Timeline.Gaps,
            TopApps = request.IncludeApps ? report.TopApps : Array.Empty<AppEnergySample>()
        };

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    private static void ExportExcel(string path, ExportRequest request, PeriodAnalyticsReport report)
    {
        var isVi = !request.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        var tz = EvnReferenceSeeds.GetVietnamTimeZone();

        using var wb = new XLWorkbook();

        // Sheet 1: Summary & Billing
        var summaryWs = wb.Worksheets.Add(isVi ? "Tổng quan" : "Summary");
        summaryWs.Cell(1, 1).Value = isVi ? "Báo cáo Điện năng WattScope" : "WattScope Energy Report";
        summaryWs.Cell(1, 1).Style.Font.Bold = true;
        summaryWs.Cell(1, 1).Style.Font.FontSize = 14;

        var rows = new (string Label, object Value)[]
        {
            (isVi ? "Từ ngày (UTC)" : "From (UTC)", report.FromUtc.ToString("O")),
            (isVi ? "Đến ngày (UTC)" : "To (UTC)", report.ToUtc.ToString("O")),
            (isVi ? "Kỳ hóa đơn" : "Billing Cycle", $"{report.CycleStartDate:yyyy-MM-dd} -> {report.CycleEndDate:yyyy-MM-dd}"),
            (isVi ? "Tổng điện năng (kWh)" : "Total Energy (kWh)", Math.Round(report.Timeline.TotalEnergyKwh, 4)),
            (isVi ? "Công suất trung bình (W)" : "Average Power (W)", Math.Round(report.Timeline.AvgWatts, 2)),
            (isVi ? "Công suất đỉnh (W)" : "Peak Power (W)", Math.Round(report.Timeline.PeakWatts, 2)),
            (isVi ? "Tiền điện trước VAT (VNĐ)" : "Cost Ex-VAT (VNĐ)", report.Billing.TotalCostExVatVnd),
            (isVi ? "Thuế VAT (VNĐ)" : "VAT (VNĐ)", report.Billing.VatVnd),
            (isVi ? "Tổng tiền điện (VNĐ)" : "Total Cost Inc-VAT (VNĐ)", report.Billing.TotalCostIncVatVnd),
            (isVi ? "Phiên bản biểu giá" : "Tariff Version", report.Billing.TariffVersionId),
            (isVi ? "Khoảng thiếu dữ liệu (giây)" : "Gap Duration (s)", Math.Round(report.TotalGapDuration.TotalSeconds, 1))
        };

        for (var i = 0; i < rows.Length; i++)
        {
            summaryWs.Cell(i + 3, 1).Value = rows[i].Label;
            summaryWs.Cell(i + 3, 1).Style.Font.Bold = true;
            summaryWs.Cell(i + 3, 2).Value = XLCellValue.FromObject(rows[i].Value);
        }

        if (request.IncludeBilling && report.Billing.TierBreakdown.Count > 0)
        {
            var rStart = rows.Length + 5;
            summaryWs.Cell(rStart, 1).Value = isVi ? "Chi tiết bậc thang EVN" : "EVN Tier Breakdown";
            summaryWs.Cell(rStart, 1).Style.Font.Bold = true;
            var hdrRow = rStart + 1;
            summaryWs.Cell(hdrRow, 1).Value = isVi ? "Bậc" : "Tier";
            summaryWs.Cell(hdrRow, 2).Value = isVi ? "Từ (kWh)" : "From (kWh)";
            summaryWs.Cell(hdrRow, 3).Value = isVi ? "Đến (kWh)" : "To (kWh)";
            summaryWs.Cell(hdrRow, 4).Value = isVi ? "Sản lượng (kWh)" : "Energy (kWh)";
            summaryWs.Cell(hdrRow, 5).Value = isVi ? "Đơn giá (đ/kWh)" : "Rate (VNĐ/kWh)";
            summaryWs.Cell(hdrRow, 6).Value = isVi ? "Thành tiền (VNĐ)" : "Cost Ex-VAT (VNĐ)";
            summaryWs.Range(hdrRow, 1, hdrRow, 6).Style.Font.Bold = true;

            for (var i = 0; i < report.Billing.TierBreakdown.Count; i++)
            {
                var t = report.Billing.TierBreakdown[i];
                var r = hdrRow + 1 + i;
                summaryWs.Cell(r, 1).Value = t.TierNumber;
                summaryWs.Cell(r, 2).Value = t.FromKwhInclusive;
                summaryWs.Cell(r, 3).Value = t.ToKwhExclusive?.ToString(CultureInfo.InvariantCulture) ?? "∞";
                summaryWs.Cell(r, 4).Value = t.KwhInTier;
                summaryWs.Cell(r, 5).Value = t.UnitPriceExVatVnd;
                summaryWs.Cell(r, 6).Value = t.CostExVatVnd;
            }
        }
        summaryWs.Columns().AdjustToContents();

        // Sheet 2: Timeline
        var tlWs = wb.Worksheets.Add(isVi ? "Lịch sử công suất" : "Timeline");
        var tlHeaders = isVi
            ? new[] { "Thời gian (+07:00)", "TB (W)", "Min (W)", "Max (W)", "Điện năng (Wh)", "Tiền điện (VNĐ)", "Biểu giá", "Số mẫu" }
            : new[] { "Timestamp (+07:00)", "Avg (W)", "Min (W)", "Max (W)", "Energy (Wh)", "Cost (VNĐ)", "Tariff", "Samples" };
        for (var c = 0; c < tlHeaders.Length; c++)
        {
            tlWs.Cell(1, c + 1).Value = tlHeaders[c];
            tlWs.Cell(1, c + 1).Style.Font.Bold = true;
        }

        for (var i = 0; i < report.Timeline.Buckets.Count; i++)
        {
            var b = report.Timeline.Buckets[i];
            var r = i + 2;
            tlWs.Cell(r, 1).Value = TimeZoneInfo.ConvertTime(b.BucketStartUtc, tz).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            tlWs.Cell(r, 2).Value = b.AvgWatts;
            tlWs.Cell(r, 3).Value = b.MinWatts;
            tlWs.Cell(r, 4).Value = b.MaxWatts;
            tlWs.Cell(r, 5).Value = b.EnergyWh;
            tlWs.Cell(r, 6).Value = b.CostVnd;
            tlWs.Cell(r, 7).Value = b.TariffVersionId;
            tlWs.Cell(r, 8).Value = b.SampleCount;
        }
        tlWs.Columns().AdjustToContents();

        // Sheet 3: Top Apps
        if (request.IncludeApps)
        {
            var appWs = wb.Worksheets.Add(isVi ? "Ứng dụng" : "Applications");
            var appHeaders = isVi
                ? new[] { "Tiến trình", "CPU (%)", "GPU (%)", "Disk (B/s)", "RAM (MB)", "Công suất TB (W)", "Điện năng (Wh)" }
                : new[] { "Process", "CPU (%)", "GPU (%)", "Disk (B/s)", "RAM (MB)", "Avg Power (W)", "Energy (Wh)" };
            for (var c = 0; c < appHeaders.Length; c++)
            {
                appWs.Cell(1, c + 1).Value = appHeaders[c];
                appWs.Cell(1, c + 1).Style.Font.Bold = true;
            }

            for (var i = 0; i < report.TopApps.Count; i++)
            {
                var a = report.TopApps[i];
                var r = i + 2;
                appWs.Cell(r, 1).Value = a.ProcessName;
                appWs.Cell(r, 2).Value = a.CpuPercent;
                appWs.Cell(r, 3).Value = a.GpuPercent;
                appWs.Cell(r, 4).Value = a.DiskBytesPerSec;
                appWs.Cell(r, 5).Value = a.MemoryMb;
                appWs.Cell(r, 6).Value = a.AttributedWatts;
                appWs.Cell(r, 7).Value = a.EnergyWh;
            }
            appWs.Columns().AdjustToContents();
        }

        wb.SaveAs(path);
    }

    private static void ExportPdf(string path, ExportRequest request, PeriodAnalyticsReport report)
    {
        WindowsFontResolver.EnsureRegistered();
        var isVi = !request.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        var tz = EvnReferenceSeeds.GetVietnamTimeZone();

        using var doc = new PdfDocument();
        doc.Info.Title = isVi ? "Báo cáo Điện năng WattScope" : "WattScope Energy Report";
        doc.Info.Author = "WattScope – PC Energy Monitor";

        var titleFont = new XFont("Segoe UI", 16, XFontStyleEx.Bold);
        var sectionFont = new XFont("Segoe UI", 12, XFontStyleEx.Bold);
        var bodyFont = new XFont("Segoe UI", 9.5, XFontStyleEx.Regular);
        var boldBodyFont = new XFont("Segoe UI", 9.5, XFontStyleEx.Bold);
        var smallFont = new XFont("Segoe UI", 8.5, XFontStyleEx.Regular);

        var page = doc.AddPage();
        var gfx = XGraphics.FromPdfPage(page);
        double margin = 40;
        double y = margin;
        double maxY = page.Height.Point - margin;

        void EnsureSpace(double neededHeight)
        {
            if (y + neededHeight > maxY)
            {
                gfx.Dispose();
                page = doc.AddPage();
                gfx = XGraphics.FromPdfPage(page);
                y = margin;
            }
        }

        void DrawLine(string text, XFont font, XBrush? brush = null, double extraGap = 4)
        {
            EnsureSpace(font.Size + extraGap + 4);
            gfx.DrawString(text, font, brush ?? XBrushes.Black, new XRect(margin, y, page.Width.Point - 2 * margin, font.Size + 4), XStringFormats.TopLeft);
            y += font.Size + extraGap + 2;
        }

        DrawLine(isVi ? "WattScope – Báo Cáo Tiêu Thụ Điện Năng & Chi Phí EVN" : "WattScope – PC Energy & EVN Cost Report", titleFont, XBrushes.DarkSlateGray, 6);
        DrawLine(
            isVi
                ? $"Khoảng thời gian: {TimeZoneInfo.ConvertTime(report.FromUtc, tz):yyyy-MM-dd HH:mm} → {TimeZoneInfo.ConvertTime(report.ToUtc, tz):yyyy-MM-dd HH:mm} (Asia/Ho_Chi_Minh)"
                : $"Period: {TimeZoneInfo.ConvertTime(report.FromUtc, tz):yyyy-MM-dd HH:mm} → {TimeZoneInfo.ConvertTime(report.ToUtc, tz):yyyy-MM-dd HH:mm} (Asia/Ho_Chi_Minh)",
            smallFont,
            XBrushes.DimGray,
            8);

        if (request.Schedule is not null && !request.Schedule.VerifiedFromOfficialWeb)
        {
            DrawLine(
                isVi
                    ? "Lưu ý: Biểu giá EVN đang dùng bản tham chiếu nội bộ (Chưa xác minh web — NOT VERIFIED)."
                    : "Note: Using embedded EVN reference tariff seed (Live web verification pending / NOT VERIFIED).",
                smallFont,
                XBrushes.DarkOrange,
                8);
        }

        // Summary Block
        DrawLine(isVi ? "1. Tóm tắt tổng hợp" : "1. Summary", sectionFont, XBrushes.Teal, 4);
        DrawLine($"{(isVi ? "Tổng điện năng PC" : "Total PC Energy")}: {report.Timeline.TotalEnergyKwh:F4} kWh", bodyFont);
        DrawLine($"{(isVi ? "Công suất trung bình / đỉnh" : "Average / Peak Power")}: {report.Timeline.AvgWatts:F1} W / {report.Timeline.PeakWatts:F1} W", bodyFont);
        DrawLine($"{(isVi ? "Tiền điện trước VAT" : "Cost Ex-VAT")}: {report.Billing.TotalCostExVatVnd:N0} VNĐ", bodyFont);
        DrawLine($"{(isVi ? "Thuế VAT" : "VAT")}: {report.Billing.VatVnd:N0} VNĐ", bodyFont);
        DrawLine($"{(isVi ? "Tổng thanh toán (gồm VAT)" : "Total Cost (Inc-VAT)")}: {report.Billing.TotalCostIncVatVnd:N0} VNĐ", boldBodyFont, XBrushes.Black, 8);

        if (request.IncludeBilling && report.Billing.TierBreakdown.Count > 0)
        {
            DrawLine(isVi ? "2. Phân bổ bậc thang EVN" : "2. EVN Tier Breakdown", sectionFont, XBrushes.Teal, 4);
            foreach (var t in report.Billing.TierBreakdown)
            {
                var toLabel = t.ToKwhExclusive?.ToString("N0", CultureInfo.InvariantCulture) ?? "∞";
                DrawLine(
                    isVi
                        ? $"Bậc {t.TierNumber} ({t.FromKwhInclusive:N0}–{toLabel} kWh): {t.KwhInTier:F3} kWh × {t.UnitPriceExVatVnd:N0} đ = {t.CostExVatVnd:N0} VNĐ"
                        : $"Tier {t.TierNumber} ({t.FromKwhInclusive:N0}–{toLabel} kWh): {t.KwhInTier:F3} kWh × {t.UnitPriceExVatVnd:N0} đ = {t.CostExVatVnd:N0} VNĐ",
                    bodyFont);
            }
            y += 6;
        }

        if (request.IncludeApps && report.TopApps.Count > 0)
        {
            DrawLine(isVi ? "3. Top ứng dụng tiêu thụ điện năng" : "3. Top Energy Applications", sectionFont, XBrushes.Teal, 4);
            foreach (var app in report.TopApps.Take(15))
            {
                DrawLine(
                    $"{app.ProcessName} — {app.AttributedWatts:F1} W | {app.EnergyWh:F2} Wh (CPU {app.CpuPercent:F1}%, GPU {app.GpuPercent:F1}%, RAM {app.MemoryMb:F0} MB)",
                    bodyFont);
            }
            y += 6;
        }

        if (report.Timeline.Buckets.Count > 0)
        {
            DrawLine(isVi ? "4. Dữ liệu chuỗi thời gian (mẫu đại diện)" : "4. Timeline Samples", sectionFont, XBrushes.Teal, 4);
            var step = Math.Max(1, report.Timeline.Buckets.Count / 60);
            for (var i = 0; i < report.Timeline.Buckets.Count; i += step)
            {
                var b = report.Timeline.Buckets[i];
                var ts = TimeZoneInfo.ConvertTime(b.BucketStartUtc, tz).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                DrawLine($"{ts} | {b.AvgWatts:F1} W (min {b.MinWatts:F1}, max {b.MaxWatts:F1}) | {b.EnergyWh:F3} Wh | {b.CostVnd:N0} VNĐ", smallFont);
            }
        }

        gfx.Dispose();
        doc.Save(path);
    }

    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return value;
    }
}
