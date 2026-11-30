using System.Globalization;
using CsvHelper;
using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Reports;
using Microsoft.Extensions.Options;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace LineGuard.Infrastructure.Reports;

public sealed class CsvShiftReportExporter : IShiftReportExporter
{
    public ReportFormat Format => ReportFormat.Csv;
    public string ContentType => "text/csv";
    public string FileExtension => "csv";

    public byte[] Export(ShiftReportDto r)
    {
        using var ms = new MemoryStream();
        using (var writer = new StreamWriter(ms, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
        using (var csv = new CsvWriter(writer, CultureInfo.InvariantCulture))
        {
            void Row(params object?[] cells)
            {
                foreach (var c in cells) csv.WriteField(Sanitize(c));
                csv.NextRecord();
            }

            Row("Section", "Key", "Value");
            Row("Summary", "Plant", r.PlantName);
            Row("Summary", "Date", r.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Row("Summary", "Shift", (int)r.Shift);
            Row("Summary", "WindowStartUtc", r.WindowStartUtc.ToString("O"));
            Row("Summary", "WindowEndUtc", r.WindowEndUtc.ToString("O"));
            Row("Summary", "GeneratedAtUtc", r.GeneratedAtUtc.ToString("O"));
            Row("Summary", "TotalBatches", r.TotalBatches);
            Row("Summary", "TotalActualWeightKg", r.TotalActualWeightKg);
            Row("Summary", "Pass", r.PassCount);
            Row("Summary", "Hold", r.HoldCount);
            Row("Summary", "Reject", r.RejectCount);
            Row("Summary", "PendingQc", r.PendingQcCount);
            Row("Summary", "RejectPct", r.RejectPct);
            csv.NextRecord();

            Row("OEE", "Machine", "PlannedSec", "DowntimeSec", "RunSec", "TotalOutput", "GoodOutput", "Availability", "Performance", "Quality", "OEE");
            foreach (var o in r.Oee)
                Row("OEE", o.MachineCode, o.PlannedProductionTimeSec, o.DowntimeSec, o.RunTimeSec, o.TotalOutput, o.GoodOutput, o.Availability, o.Performance, o.Quality, o.Oee);
            csv.NextRecord();

            Row("Batches", "LotId", "OrderNumber", "Machine", "Product", "TargetKg", "ActualKg", "VariancePct", "WeighingResult", "Status", "WeighedAtUtc");
            foreach (var b in r.Batches)
                Row("Batches", b.BatchCode, b.OrderNumber, b.MachineCode, b.ProductCode, b.TargetWeightKg, b.ActualWeightKg, b.VariancePct, b.WeighingResult, b.Status, b.WeighedAtUtc?.ToString("O"));
            csv.NextRecord();

            Row("DowntimePareto", "Reason", "Count", "TotalSec");
            foreach (var p in r.DowntimePareto)
                Row("DowntimePareto", p.Reason?.ToString() ?? "UNRESOLVED", p.Count, p.TotalSec);
            csv.NextRecord();

            Row("CriticalAlerts", "Machine", "Metric", "Value", "Threshold", "CreatedAtUtc", "AcknowledgedAtUtc");
            foreach (var a in r.CriticalAlerts)
                Row("CriticalAlerts", a.MachineCode, a.MetricName, a.RecordedValue, a.ThresholdValue, a.CreatedAtUtc.ToString("O"), a.AcknowledgedAtUtc?.ToString("O"));
        }
        return ms.ToArray();
    }

    /// <summary>Neutralises CSV/formula injection when the file is opened in a spreadsheet.</summary>
    private static string Sanitize(object? value)
    {
        var s = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        return s.Length > 0 && "=+-@\t\r".Contains(s[0]) && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
            ? "'" + s
            : s;
    }
}

public sealed class PdfShiftReportExporter(IOptions<PlantOptions> plant) : IShiftReportExporter
{
    public ReportFormat Format => ReportFormat.Pdf;
    public string ContentType => "application/pdf";
    public string FileExtension => "pdf";

    public byte[] Export(ShiftReportDto r)
    {
        var zone = plant.Value.TimeZone;
        string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        static string Pct(double v) => (v * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

        return Document.Create(container => container.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(28);
            page.DefaultTextStyle(t => t.FontSize(9));

            page.Header().Column(col =>
            {
                col.Item().Row(row =>
                {
                    row.RelativeItem().Column(c =>
                    {
                        c.Item().Text(r.PlantName).FontSize(16).Bold();
                        if (!string.IsNullOrWhiteSpace(plant.Value.Address)) c.Item().Text(plant.Value.Address).FontColor(Colors.Grey.Darken1);
                        c.Item().Text("LineGuard MES — Shift Production Report").FontSize(11).SemiBold();
                    });
                    row.ConstantItem(180).AlignRight().Column(c =>
                    {
                        c.Item().Text($"Date: {r.Date:yyyy-MM-dd}");
                        c.Item().Text($"Shift: {(int)r.Shift} ({Local(r.WindowStartUtc)} – {Local(r.WindowEndUtc)})");
                        c.Item().Text($"Printed: {Local(r.GeneratedAtUtc)} ({zone.Id})");
                    });
                });
                col.Item().PaddingTop(4).LineHorizontal(1);
            });

            page.Content().PaddingVertical(8).Column(col =>
            {
                col.Spacing(10);

                col.Item().Text("Summary").FontSize(12).Bold();
                col.Item().Table(t =>
                {
                    t.ColumnsDefinition(c => { for (var i = 0; i < 7; i++) c.RelativeColumn(); });
                    foreach (var h in new[] { "Batches", "Actual weight (kg)", "PASS", "HOLD", "REJECT", "Pending QC", "Reject %" })
                        t.Cell().Element(HeaderCell).Text(h).Bold();
                    foreach (var v in new[]
                             {
                                 r.TotalBatches.ToString(CultureInfo.InvariantCulture), r.TotalActualWeightKg.ToString("0.000", CultureInfo.InvariantCulture),
                                 r.PassCount.ToString(CultureInfo.InvariantCulture), r.HoldCount.ToString(CultureInfo.InvariantCulture),
                                 r.RejectCount.ToString(CultureInfo.InvariantCulture), r.PendingQcCount.ToString(CultureInfo.InvariantCulture),
                                 r.RejectPct.ToString("0.00", CultureInfo.InvariantCulture) + "%",
                             })
                        t.Cell().Element(BodyCell).Text(v);
                });

                col.Item().Text("OEE per machine").FontSize(12).Bold();
                col.Item().Table(t =>
                {
                    t.ColumnsDefinition(c => { c.RelativeColumn(2); for (var i = 0; i < 6; i++) c.RelativeColumn(); });
                    foreach (var h in new[] { "Machine", "Downtime (min)", "Output", "Availability", "Performance", "Quality", "OEE" })
                        t.Cell().Element(HeaderCell).Text(h).Bold();
                    foreach (var o in r.Oee)
                    {
                        t.Cell().Element(BodyCell).Text(o.MachineCode);
                        t.Cell().Element(BodyCell).Text((o.DowntimeSec / 60).ToString("0.0", CultureInfo.InvariantCulture));
                        t.Cell().Element(BodyCell).Text($"{o.GoodOutput}/{o.TotalOutput}");
                        t.Cell().Element(BodyCell).Text(Pct(o.Availability));
                        t.Cell().Element(BodyCell).Text(Pct(o.Performance));
                        t.Cell().Element(BodyCell).Text(Pct(o.Quality));
                        t.Cell().Element(BodyCell).Text(Pct(o.Oee)).Bold();
                    }
                });

                col.Item().Text("Downtime Pareto").FontSize(12).Bold();
                col.Item().Table(t =>
                {
                    t.ColumnsDefinition(c => { c.RelativeColumn(3); c.RelativeColumn(); c.RelativeColumn(); });
                    foreach (var h in new[] { "Root cause", "Events", "Total (min)" }) t.Cell().Element(HeaderCell).Text(h).Bold();
                    foreach (var p in r.DowntimePareto)
                    {
                        t.Cell().Element(BodyCell).Text(p.Reason?.ToString() ?? "UNRESOLVED");
                        t.Cell().Element(BodyCell).Text(p.Count.ToString(CultureInfo.InvariantCulture));
                        t.Cell().Element(BodyCell).Text((p.TotalSec / 60).ToString("0.0", CultureInfo.InvariantCulture));
                    }
                });

                col.Item().Text("Critical alarms").FontSize(12).Bold();
                if (r.CriticalAlerts.Count == 0) col.Item().Text("No critical alarms in this shift.").Italic();
                else
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(c => { for (var i = 0; i < 5; i++) c.RelativeColumn(); });
                        foreach (var h in new[] { "Time", "Machine", "Metric", "Value / limit", "Acknowledged" })
                            t.Cell().Element(HeaderCell).Text(h).Bold();
                        foreach (var a in r.CriticalAlerts)
                        {
                            t.Cell().Element(BodyCell).Text(Local(a.CreatedAtUtc));
                            t.Cell().Element(BodyCell).Text(a.MachineCode);
                            t.Cell().Element(BodyCell).Text(a.MetricName);
                            t.Cell().Element(BodyCell).Text($"{a.RecordedValue:0.##} / {a.ThresholdValue:0.##}");
                            t.Cell().Element(BodyCell).Text(a.AcknowledgedAtUtc is { } ack ? Local(ack) : "NO");
                        }
                    });

                col.Item().Text("Batches").FontSize(12).Bold();
                col.Item().Table(t =>
                {
                    t.ColumnsDefinition(c => { c.RelativeColumn(3); c.RelativeColumn(); c.RelativeColumn(2); c.RelativeColumn(); c.RelativeColumn(); c.RelativeColumn(); c.RelativeColumn(); });
                    foreach (var h in new[] { "Lot ID", "Machine", "Product", "Target kg", "Actual kg", "Var %", "Status" })
                        t.Cell().Element(HeaderCell).Text(h).Bold();
                    foreach (var b in r.Batches)
                    {
                        t.Cell().Element(BodyCell).Text(b.BatchCode ?? b.OrderNumber);
                        t.Cell().Element(BodyCell).Text(b.MachineCode);
                        t.Cell().Element(BodyCell).Text(b.ProductCode);
                        t.Cell().Element(BodyCell).Text(b.TargetWeightKg.ToString("0.000", CultureInfo.InvariantCulture));
                        t.Cell().Element(BodyCell).Text(b.ActualWeightKg?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-");
                        t.Cell().Element(BodyCell).Text(b.VariancePct?.ToString("0.00", CultureInfo.InvariantCulture) ?? "-");
                        t.Cell().Element(BodyCell).Text(b.Status.ToString());
                    }
                });
            });

            page.Footer().AlignCenter().Text(t =>
            {
                t.Span("Electronic record generated by LineGuard MES. Page ");
                t.CurrentPageNumber();
                t.Span(" / ");
                t.TotalPages();
            });
        })).GeneratePdf();

        static IContainer HeaderCell(IContainer c) => c.Background(Colors.Grey.Lighten3).Border(0.5f).BorderColor(Colors.Grey.Medium).Padding(3);
        static IContainer BodyCell(IContainer c) => c.Border(0.5f).BorderColor(Colors.Grey.Lighten1).Padding(3);
    }
}
