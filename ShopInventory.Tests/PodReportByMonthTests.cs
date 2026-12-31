using System.Globalization;
using ClosedXML.Excel;
using ShopInventory.Web.Common;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Covers the full-year POD report: its figures by month, and the list of missing PODs for each month.
/// </summary>
public sealed class PodReportByMonthTests
{
    private static readonly string[] MonthNames =
        CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames[..12];

    [Theory]
    [InlineData("2026-01-01", "2026-12-31", true)]
    [InlineData("2026-01-01", "2026-02-01", true)]
    [InlineData("2027-01-01", "2027-01-04", false)]
    [InlineData("2026-07-01", "2026-12-31", false)]
    [InlineData("2025-01-01", "2026-12-31", false)]
    [InlineData("", "", false)]
    public void A_year_runs_from_first_january_to_a_later_month(string from, string to, bool expected)
    {
        Assert.Equal(expected, PodReportMonths.CoversYear(new PodUploadStatusReport { FromDate = from, ToDate = to }));
    }

    [Fact]
    public void Every_invoice_lands_in_one_month_and_quiet_months_still_show()
    {
        var months = PodReportMonths.Split(YearReport());

        Assert.Equal(
            MonthNames.Select(name => $"{name} 2026").Append(PodReportMonths.OutsidePeriodLabel),
            months.Select(month => month.Label));
        Assert.Equal([101, 102, 103], months[0].Items.Select(item => item.DocNum));
        Assert.Equal((1, 2), (months[0].UploadedCount, months[0].MissingCount));
        Assert.Empty(months[1].Items);
        Assert.Equal([1201], months[11].Items.Select(item => item.DocNum));
        Assert.Equal([99], months[12].Items.Select(item => item.DocNum));
        Assert.Equal(YearReport().Items.Count, months.Sum(month => month.Items.Count));
    }

    [Fact]
    public void The_year_workbook_opens_with_the_months_and_lists_each_months_missing_pods()
    {
        using var workbook = Export(YearReport(), breakDownByMonth: true);

        Assert.Equal(
            new[] { "By Month" }
                .Concat(MonthNames.Select(name => $"Missing {name} 2026"))
                .Append("Missing Outside period")
                .Concat(["Product Invoices", "Crate Invoices", "Pending PODs", "Uploads By User", "Uploaded PODs"]),
            workbook.Worksheets.Select(sheet => sheet.Name));

        var summary = workbook.Worksheet("By Month");
        var january = FindRow(summary, "Jan 2026");
        Assert.Equal(["3", "1", "2"], Texts(summary, january, 2, 3, 4));
        Assert.Equal(1 / 3d, summary.Cell(january, 5).GetDouble(), 6);
        // The ZiG invoice's 900.00 is in dollars, as SAP states it, so the two are one sum.
        Assert.Equal(["1", "1", "USD 1,000.00"], Texts(summary, january, 6, 7, 8));

        // A month with no invoices has no completion to state.
        Assert.Equal(["0", "0", "0", "-"], Texts(summary, FindRow(summary, "Feb 2026"), 2, 3, 4, 5));
        Assert.Equal(["7", "3", "4"], Texts(summary, FindRow(summary, "TOTAL"), 2, 3, 4));

        var missing = workbook.Worksheet("Missing Jan 2026");
        var header = FindRow(missing, "Invoice #");
        Assert.Equal(["Raised In", "TOTAL (USD)"], Texts(missing, header, 7, 13));
        Assert.Equal(["102", "USD", "Product POD"], Texts(missing, header + 1, 1, 7, 8));
        Assert.Equal(["103", "ZiG", "Crate POD"], Texts(missing, header + 2, 1, 7, 8));
        Assert.Equal("TOTAL", missing.Cell(header + 3, 1).GetString());
        Assert.Equal(1000, missing.Cell(header + 3, 13).GetDouble());

        var noInvoices = workbook.Worksheet("Missing Feb 2026");
        Assert.Equal("No invoices in this month.", noInvoices.Cell(FindRow(noInvoices, "Invoice #") + 1, 1).GetString());
        var allUploaded = workbook.Worksheet("Missing Mar 2026");
        Assert.Equal(
            "Every invoice in this month has its POD.",
            allUploaded.Cell(FindRow(allUploaded, "Invoice #") + 1, 1).GetString());
    }

    /// <summary>Between them the month sheets list exactly what the whole period's pending sheet does.</summary>
    [Fact]
    public void The_month_sheets_together_hold_every_pending_invoice()
    {
        using var workbook = Export(YearReport(), breakDownByMonth: true);

        var byMonth = workbook.Worksheets
            .Where(sheet => sheet.Name.StartsWith("Missing ", StringComparison.Ordinal))
            .SelectMany(InvoiceNumbers);

        Assert.Equal(InvoiceNumbers(workbook.Worksheet("Pending PODs")).Order(), byMonth.Order());
    }

    [Fact]
    public void Other_exports_keep_their_sheets()
    {
        using var workbook = Export(YearReport(), breakDownByMonth: false);

        Assert.Equal(
            ["Product Invoices", "Crate Invoices", "Pending PODs", "Uploads By User", "Uploaded PODs"],
            workbook.Worksheets.Select(sheet => sheet.Name));
    }

    [Theory]
    [InlineData(PodReportEmailFrequency.Yearly, "2026-12-31", true)]
    [InlineData(PodReportEmailFrequency.YearToDateDaily, "2026-11-11", true)]
    [InlineData(PodReportEmailFrequency.YearToDateDaily, "2026-01-15", false)]
    [InlineData(PodReportEmailFrequency.Quarterly, "2026-03-31", false)]
    [InlineData(PodReportEmailFrequency.HalfYearly, "2026-06-30", false)]
    public void Only_the_year_emails_are_broken_down_by_month(
        PodReportEmailFrequency frequency, string to, bool expected)
    {
        var report = new PodUploadStatusReport { FromDate = "2026-01-01", ToDate = to };

        Assert.Equal(expected, PodReportEmailService.BreaksDownByMonth(frequency, report));
    }

    [Fact]
    public void The_year_email_states_each_month()
    {
        string Body(bool breakDownByMonth) => PodReportEmailService.BuildEmailBody(
            YearReport(), "Full Year", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), "Tester", breakDownByMonth);

        var body = Body(breakDownByMonth: true);
        Assert.Contains("Breakdown by Month", body);
        Assert.All(MonthNames, name => Assert.Contains($">{name} 2026<", body));
        Assert.Contains(">All months<", body);

        Assert.DoesNotContain("Breakdown by Month", Body(breakDownByMonth: false));
    }

    private static PodUploadStatusReport YearReport()
    {
        var report = new PodUploadStatusReport
        {
            FromDate = "2026-01-01",
            ToDate = "2026-12-31",
            CreditNoteDataComplete = true,
            Items =
            [
                Item(101, "2026-01-01", hasPod: true),
                Item(102, "2026-01-15"),
                Item(103, "2026-01-31", isCrate: true, total: 900m, currency: "ZWG"),
                Item(301, "2026-03-10", hasPod: true),
                Item(701, "2026-07-20"),
                Item(1201, "2026-12-31", hasPod: true),
                // Carried in by a credit note raised in 2026 against a 2025 invoice.
                Item(99, "2025-12-30")
            ]
        };
        report.TotalInvoices = report.Items.Count;
        report.UploadedCount = report.Items.Count(item => item.HasPod);
        report.PendingCount = report.Items.Count(item => !item.HasPod);
        return report;
    }

    // CreatedLocation is required: ApplyPodReportingScope drops an invoice without one.
    private static PodUploadStatusItem Item(
        int docNum, string docDate, bool hasPod = false, bool isCrate = false,
        decimal total = 100m, string currency = "USD") => new()
        {
            DocEntry = docNum,
            DocNum = docNum,
            DocDate = docDate,
            CardCode = "SPA059 USD",
            CardName = "SPAR Athienitis",
            DocTotal = total,
            DocCurrency = currency,
            CreatedLocation = "Cheeseman",
            IsCrateInvoice = isCrate,
            HasPod = hasPod,
            HasProductPod = hasPod && !isCrate,
            HasCratePod = hasPod && isCrate,
            PodCount = hasPod ? 1 : 0,
            PodUploadedBy = hasPod ? "operator" : null,
            PodUploadedAt = hasPod ? new DateTime(2026, 12, 31, 9, 30, 0, DateTimeKind.Utc) : null
        };

    private static XLWorkbook Export(PodUploadStatusReport report, bool breakDownByMonth) =>
        new(new MemoryStream(new ReportExportService().ExportPodUploadStatusToExcel(
            report, DeliveryRouteDirectory.Build([]), breakDownByMonth)));

    private static string[] Texts(IXLWorksheet sheet, int row, params int[] columns) =>
        columns.Select(column => sheet.Cell(row, column).GetString()).ToArray();

    private static List<string> InvoiceNumbers(IXLWorksheet sheet)
    {
        var numbers = new List<string>();
        for (var row = FindRow(sheet, "Invoice #") + 1; sheet.Cell(row, 1).GetString() != "TOTAL"; row++)
        {
            if (int.TryParse(sheet.Cell(row, 1).GetString(), out _))
                numbers.Add(sheet.Cell(row, 1).GetString());
        }

        return numbers;
    }

    private static int FindRow(IXLWorksheet sheet, string firstCell) =>
        Enumerable.Range(1, sheet.LastRowUsed()!.RowNumber())
            .First(row => sheet.Cell(row, 1).GetString() == firstCell);
}
