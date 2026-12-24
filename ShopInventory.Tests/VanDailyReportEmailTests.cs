using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace ShopInventory.Tests;

/// <summary>
/// The daily report email: which day it carries, the figures management asked for (time out, CCR, PCR, time in,
/// customers planned, visited and new, sales against the daily and the cumulative target, km), and what the
/// email and the schedule editor say.
/// December 2026 starts on a Tuesday; Monday 7 December is the day most of these carry.
/// </summary>
public sealed class VanDailyReportEmailTests
{
    private static readonly DateTime Monday7Dec = new(2026, 12, 7);

    [Theory]
    [InlineData("Days", "2026-12-08T07:00:00", "2026-12-07")] // Tuesday: Monday
    [InlineData("Days", "2026-12-07T07:00:00", "2026-12-05")] // Monday: Saturday, not Sunday
    [InlineData("Days", "2026-12-06T07:00:00", "2026-12-05")] // Sunday: Saturday
    [InlineData("Days", "2026-12-01T07:00:00", "2026-11-30")] // the 1st: the last day of the month before
    [InlineData("Days", "2026-11-02T07:00:00", "2026-10-31")] // Monday the 2nd: Sunday the 1st is Saturday the 31st
    [InlineData("Monthly", "2026-12-02T08:00:00", "2026-11-30")]
    [InlineData("Monthly", "2027-01-01T07:00:00", "2026-12-31")]
    public void It_carries_yesterday_and_reads_a_Sunday_as_the_Saturday_before(string frequency, string sendLocal, string expectedDay)
    {
        Assert.Equal(
            DateTime.Parse(expectedDay),
            VanManagementReportEmailCalendar.DayReported(Enum.Parse<VanManagementReportEmailFrequency>(frequency), DateTime.Parse(sendLocal)));
    }

    [Fact]
    public void A_truck_has_its_day_against_its_daily_target_and_its_month_to_that_day_against_the_target_to_date()
    {
        var report = VanDailyTargetsBuilder.Build(December(), Monday7Dec);
        var east = report.Trucks.Single(truck => truck.Name == "East");

        Assert.True(east.Reported);
        Assert.Equal(new DateTime(2026, 12, 7, 6, 40, 0), east.CheckOut);
        Assert.Equal(new DateTime(2026, 12, 7, 17, 55, 0), east.CheckIn);
        Assert.Equal(0.75, east.CallComplianceRate);
        Assert.Equal(0.8, east.ProductiveCallRate);
        Assert.Equal(1200m, east.Sales);
        Assert.Equal(1000m, east.DailyTarget);
        Assert.Equal(1.2, east.DailyTargetMet!.Value, 6);
        Assert.Equal(142, east.Kilometres);

        // Five working days to the 7th (1–4 and 7) owe $1,000 each; Saturday's $300 counts as sales, not target.
        // Tuesday the 8th's early sales are left out: the email carries the 7th.
        Assert.Equal(5000m, east.TargetToDate);
        Assert.Equal(5100m, east.SalesToDate);
        Assert.Equal(1.02, east.TargetToDateMet!.Value, 6);
        Assert.Equal(-100m, east.BehindTargetToDate);
        Assert.Equal(23000m, east.MonthTarget);
        Assert.Equal(5, report.WorkingDaysToDay);
    }

    [Fact]
    public void A_silent_truck_still_owes_the_day_and_one_closed_late_has_no_time_in()
    {
        var report = VanDailyTargetsBuilder.Build(December(), Monday7Dec);
        var west = report.Trucks.Single(truck => truck.Name == "West <&>");
        var north = report.Trucks.Single(truck => truck.Name == "North");

        Assert.False(west.Reported);
        Assert.Equal(800m, west.DailyTarget);
        Assert.Equal(0d, west.DailyTargetMet);
        Assert.Equal(4000m, west.TargetToDate);
        Assert.Equal(2800m, west.SalesToDate);

        Assert.True(north.ClosedLate);
        Assert.Null(north.CheckIn);
        Assert.Equal(new DateTime(2026, 12, 7, 7, 10, 0), north.CheckOut);
        Assert.True(north.MileageNeedsReview);
        Assert.Null(north.Kilometres);
        Assert.Null(north.DailyTarget);

        // Best day's sales first; the truck that reported nothing last.
        Assert.Equal(["East", "North", "West <&>"], report.Trucks.Select(truck => truck.Name));
        Assert.Equal(2, report.TrucksReporting);
    }

    [Fact]
    public void The_fleet_adds_the_trucks_up_and_measures_its_rates_over_all_their_calls()
    {
        var fleet = VanDailyTargetsBuilder.Build(December(), Monday7Dec).Fleet;

        Assert.Equal(1800m, fleet.Sales);
        Assert.Equal(1800m, fleet.DailyTarget);
        Assert.Equal(1d, fleet.DailyTargetMet);
        Assert.Equal(9000m, fleet.TargetToDate);
        Assert.Equal(8500m, fleet.SalesToDate);
        Assert.Equal(500m, fleet.BehindTargetToDate);
        Assert.Equal(41400m, fleet.MonthTarget);
        Assert.Equal(142, fleet.Kilometres);
        Assert.Equal(20d / 30, fleet.CallComplianceRate!.Value, 6);
        Assert.Equal(24d / 33, fleet.ProductiveCallRate!.Value, 6);
    }

    [Fact]
    public void Customers_visited_and_added_are_the_days_own_per_truck_never_overlap_and_are_added_up_for_the_fleet()
    {
        var report = VanDailyTargetsBuilder.Build(December(), Monday7Dec);
        var east = report.Trucks.Single(truck => truck.Name == "East");
        var north = report.Trucks.Single(truck => truck.Name == "North");
        var west = report.Trucks.Single(truck => truck.Name == "West <&>");

        // Friday's 4 and Tuesday's 5 new customers are not Monday's. East checked into 25 shops, one of them a
        // customer it added that day, which is counted as new and not as visited.
        Assert.Equal((24, 2), (east.CustomersVisited, east.NewCustomers));
        Assert.Equal((8, 1), (north.CustomersVisited, north.NewCustomers));
        Assert.Equal((0, 0), (west.CustomersVisited, west.NewCustomers));
        Assert.Equal((32, 3), (report.Fleet.CustomersVisited, report.Fleet.NewCustomers));

        Assert.Equal("32 customers visited · 3 new customers added", VanManagementReportEmailService.CustomersLine(report.Fleet));
        Assert.Equal("1 customer visited · no new customers added",
            VanManagementReportEmailService.CustomersLine(report.Fleet with { CustomersVisited = 1, NewCustomers = 0 }));
    }

    [Fact]
    public void Each_truck_has_the_days_planned_customers_the_CCR_is_measured_against()
    {
        var report = VanDailyTargetsBuilder.Build(December(), Monday7Dec);
        var east = report.Trucks.Single(truck => truck.Name == "East");
        var north = report.Trucks.Single(truck => truck.Name == "North");
        var west = report.Trucks.Single(truck => truck.Name == "West <&>");

        Assert.Equal(20, east.PlannedCustomers);
        Assert.Equal(10, north.PlannedCustomers);
        Assert.Null(west.PlannedCustomers);
        Assert.Equal(30, report.Fleet.PlannedCustomers);

        // The CCR is the planned customers visited over the planned customers.
        Assert.Equal(15d / 20, east.CallComplianceRate);
        Assert.Equal(20d / 30, report.Fleet.CallComplianceRate!.Value, 6);
    }

    /// <summary>
    /// With no round for the day the truck report counts the whole customer list. That is not the day's
    /// customers, so neither it nor the rate against it is shown, and the fleet leaves the truck out of both.
    /// </summary>
    [Fact]
    public void A_truck_with_no_round_for_the_day_shows_no_planned_customers_and_not_its_whole_list()
    {
        var truck = December();
        OnWholeList(truck, "North", 320);
        var report = VanDailyTargetsBuilder.Build(truck, Monday7Dec);
        var north = report.Trucks.Single(line => line.Name == "North");

        Assert.Null(north.PlannedCustomers);
        Assert.Null(north.CallComplianceRate);
        Assert.Equal(0.5, north.ProductiveCallRate);
        Assert.Equal(8, north.CustomersVisited);
        Assert.Equal(20, report.Fleet.PlannedCustomers);
        Assert.Equal(15d / 20, report.Fleet.CallComplianceRate);

        var body = VanManagementReportEmailService.DailyBody(report, DailySchedule(), [], link: string.Empty);
        AssertInOrder(RowOf(body, "North"), ">07:10<", ">—<", ">50.0%<", ">closed late<", ">8<", ">1<", ">$600<");
        Assert.DoesNotContain(">320<", body);

        using (var workbook = new XLWorkbook(new MemoryStream(new ReportExportService().ExportVanDailyReportToExcel(report, truck))))
        {
            var ws = workbook.Worksheet("Daily Report");
            Assert.Equal("North", ws.Cell("A15").GetString());
            Assert.Equal("—", ws.Cell("C15").GetString());
            Assert.Equal("—", ws.Cell("F15").GetString());
            Assert.Equal(20d, ws.Cell("F17").CachedValue.GetNumber()); // the column added up
        }

        // No truck with a round: the fleet has no plan and no CCR either.
        OnWholeList(truck, "East", 120);
        report = VanDailyTargetsBuilder.Build(truck, Monday7Dec);
        Assert.Null(report.Fleet.PlannedCustomers);
        Assert.Null(report.Fleet.CallComplianceRate);

        using var none = new XLWorkbook(new MemoryStream(new ReportExportService().ExportVanDailyReportToExcel(report, truck)));
        Assert.Equal("—", none.Worksheet("Daily Report").Cell("F17").GetString());
        Assert.Equal("CCR", none.Worksheet("Daily Report").Cell("I6").GetString());
        Assert.Equal("—", none.Worksheet("Daily Report").Cell("I5").CachedValue.GetText());
    }

    [Fact]
    public void The_email_has_managements_columns_in_their_order_and_encodes_what_people_typed()
    {
        var report = VanDailyTargetsBuilder.Build(December(), Monday7Dec);
        var schedule = DailySchedule();
        schedule.Name = "Directors <daily>";

        var body = VanManagementReportEmailService.DailyBody(
            report, schedule, ["Names could not be read."],
            "https://sis.example.com/van-sales/reports/management?from=2026-12-01&to=2026-12-31&view=daily&day=2026-12-07");

        Assert.Contains("Van sales daily report · Monday 7 December 2026", body);
        Assert.Contains("2 of 3 trucks reported · 142 km driven · 32 customers visited · 3 new customers added", body);
        Assert.Contains("amounts in US$ before VAT", body);

        // Two header rows: the groups over the columns, then the day's columns under the first group.
        var header = body[body.IndexOf("<thead>", StringComparison.Ordinal)..body.IndexOf("</thead>", StringComparison.Ordinal)];
        var rows = header.Split("</tr>");
        AssertInOrder(rows[0], ">Truck<", ">Mon 7 Dec<", ">Customers<", ">Sales vs daily target<", ">Cumulative sales vs target<", ">Km<");
        AssertInOrder(rows[1], ">Time out<", ">CCR<", ">PCR<", ">Time in<", ">Planned<", ">Visited<", ">New<", ">Sales<", ">Target<", ">Met<");
        Assert.DoesNotContain(">Seen<", body);
        Assert.DoesNotContain(">Route<", body);

        // Each truck's customers after its time in; a truck that did not go out has a dash for each.
        AssertInOrder(RowOf(body, "East"), ">17:55<", ">20<", ">24<", ">2<", ">$1,200<");
        AssertInOrder(RowOf(body, "North"), ">closed late<", ">10<", ">8<", ">1<", ">$600<");
        var west = RowOf(body, "West &lt;&amp;&gt;");
        AssertInOrder(west, ">not reported<", ">—<", ">$0<");
        Assert.Equal(4, west.Split(">—<").Length - 1); // Planned, Visited, New and Km
        AssertInOrder(RowOf(body, "All trucks"), ">72.7%<", ">30<", ">32<", ">3<", ">$1,800<");
        Assert.Contains("CCR is the customers visited that day as a percentage of the customers planned", body);

        Assert.Contains("06:40", body);
        Assert.Contains("17:55", body);
        Assert.Contains("75.0%", body);
        Assert.Contains("80.0%", body);
        Assert.Contains("$1,200", body);
        Assert.Contains("$5,000", body);
        Assert.Contains("102.0%", body);
        Assert.Contains("not reported", body);
        Assert.Contains("closed late", body);
        Assert.Contains("check odometer", body);
        Assert.Contains("Behind target to date", body);
        Assert.Contains("$500", body);
        Assert.Contains("over the 5 working days from 1 to 7 December", body);
        Assert.Contains("standard 15.5% rate", body);

        Assert.Contains("West &lt;&amp;&gt;", body);
        Assert.DoesNotContain("West <&>", body);
        Assert.Contains("Directors &lt;daily&gt;", body);
        Assert.Contains("Names could not be read.", body);
        Assert.Contains("view=daily&amp;day=2026-12-07", body);
        Assert.Contains("Mon–Sat at 07:00 CAT", body);
        Assert.DoesNotContain("workbook", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_Saturday_has_no_daily_target_and_a_truck_that_stayed_in_did_not_go_out()
    {
        var report = VanDailyTargetsBuilder.Build(December(), new DateTime(2026, 12, 5));

        Assert.False(report.IsWorkingDay);
        Assert.Null(report.Fleet.DailyTarget);
        Assert.Equal(4000m + 3200m, report.Fleet.TargetToDate);

        var body = VanManagementReportEmailService.DailyBody(report, DailySchedule(), [], link: string.Empty);

        Assert.Contains("Daily target &#183; none on Saturdays", body);
        Assert.Contains("did not go out", body);
        Assert.DoesNotContain("not reported", body);
    }

    [Fact]
    public void The_subject_names_the_day()
    {
        var report = VanDailyTargetsBuilder.Build(December(), Monday7Dec);

        Assert.Equal("Van sales daily report – Mon 7 Dec 2026", VanManagementReportEmailService.DailySubject(report));
    }

    // ── The workbook ───────────────────────────────────────────────────────

    [Fact]
    public void The_workbook_is_valid_and_is_named_for_the_day()
    {
        var truck = December();
        var report = VanDailyTargetsBuilder.Build(truck, Monday7Dec);
        var bytes = new ReportExportService().ExportVanDailyReportToExcel(report, truck);

        Assert.Equal("VanSalesDailyReport_20261207.xlsx", VanManagementReportEmailService.DailyWorkbookName(report));

        using var document = SpreadsheetDocument.Open(new MemoryStream(bytes), false);
        var errors = new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(error => $"{error.Path?.XPath}: {error.Description}")));

        var sheets = document.WorkbookPart!.Workbook.Descendants<S.Sheet>().ToList();
        Assert.Equal(["Daily Report", "Month to Date", "Raw Data", "Chart Data"], sheets.Select(sheet => sheet.Name!.Value));
        Assert.Equal(S.SheetStateValues.Hidden, sheets[^1].State!.Value);

        // The fleet chart is a native chart on Month to Date.
        var month = (WorksheetPart)document.WorkbookPart.GetPartById(sheets[1].Id!.Value!);
        Assert.Single(month.DrawingsPart!.ChartParts);

        // Met's colours are rules Excel reads, written without a leading "=".
        var daily = (WorksheetPart)document.WorkbookPart.GetPartById(sheets[0].Id!.Value!);
        var rules = daily.Worksheet.Descendants<S.ConditionalFormattingRule>().ToList();
        Assert.Equal(16, rules.Count);
        Assert.All(rules, rule => Assert.StartsWith("AND(ISNUMBER(", rule.GetFirstChild<S.Formula>()!.Text));
    }

    [Fact]
    public void The_daily_sheet_has_the_emails_figures_with_Met_and_the_fleet_as_formulas_already_worked_out()
    {
        var truck = December();
        var report = VanDailyTargetsBuilder.Build(truck, Monday7Dec);
        using var workbook = new XLWorkbook(new MemoryStream(new ReportExportService().ExportVanDailyReportToExcel(report, truck)));
        var ws = workbook.Worksheet("Daily Report");

        // Group headings over the columns, as in the email, and the columns under them with no filter over them.
        Assert.Equal("Mon 7 Dec", ws.Cell("B12").GetString());
        Assert.Equal("Customers", ws.Cell("F12").GetString());
        Assert.Equal("Sales vs daily target", ws.Cell("I12").GetString());
        Assert.Equal("Cumulative sales vs target", ws.Cell("L12").GetString());
        Assert.Equal(
            ["Truck", "Time out", "CCR", "PCR", "Time in", "Planned", "Visited", "New", "Sales", "Target", "Met", "Sales", "Target", "Met", "Km", "Check"],
            Enumerable.Range(1, 16).Select(col => ws.Cell(13, col).GetString()));
        Assert.False(ws.AutoFilter.IsEnabled, "the filter arrows are back over the column headings");
        Assert.Contains("142 km driven · 32 customers visited · 3 new customers added", ws.Cell("A2").GetString());

        // East: the email's figures, as numbers; Met is a formula with its answer saved for previews.
        Assert.Equal("East", ws.Cell("A14").GetString());
        Assert.Equal("06:40", ws.Cell("B14").GetFormattedString());
        Assert.Equal(0.75, ws.Cell("C14").GetDouble(), 6);
        Assert.Equal(20d, ws.Cell("F14").GetDouble());
        Assert.Equal(24d, ws.Cell("G14").GetDouble());
        Assert.Equal(2d, ws.Cell("H14").GetDouble());
        Assert.Equal(1200d, ws.Cell("I14").GetDouble());
        Assert.Equal(1000d, ws.Cell("J14").GetDouble());
        Assert.Equal("IF(ISNUMBER(J14),IF(J14<>0,I14/J14,\"—\"),\"—\")", ws.Cell("K14").FormulaA1);
        Assert.Equal(1.2, ws.Cell("K14").CachedValue.GetNumber(), 6);
        Assert.Equal(5100d, ws.Cell("L14").GetDouble());
        Assert.Equal(5000d, ws.Cell("M14").GetDouble());
        Assert.Equal(1.02, ws.Cell("N14").CachedValue.GetNumber(), 6);
        Assert.Equal(142d, ws.Cell("O14").GetDouble());

        // North closed the day late, has no target and an odometer to check; West did not report.
        Assert.Equal("closed late", ws.Cell("E15").GetString());
        Assert.Equal(10d, ws.Cell("F15").GetDouble());
        Assert.Equal(8d, ws.Cell("G15").GetDouble());
        Assert.Equal(1d, ws.Cell("H15").GetDouble());
        Assert.True(ws.Cell("J15").IsEmpty());
        Assert.Equal("—", ws.Cell("K15").CachedValue.GetText());
        Assert.Equal("check odometer", ws.Cell("P15").GetString());
        Assert.Equal("West <&>", ws.Cell("A16").GetString());
        Assert.Equal("not reported", ws.Cell("B16").GetString());
        Assert.Equal("—", ws.Cell("F16").GetString());
        Assert.Equal("—", ws.Cell("G16").GetString());
        Assert.Equal("—", ws.Cell("H16").GetString());
        Assert.Equal(0d, ws.Cell("K16").CachedValue.GetNumber());

        // All trucks: sums down the table, the fleet's own rates.
        Assert.Equal("All trucks", ws.Cell("A17").GetString());
        Assert.Equal(30d, ws.Cell("F17").CachedValue.GetNumber());
        Assert.Equal(32d, ws.Cell("G17").CachedValue.GetNumber());
        Assert.Equal(3d, ws.Cell("H17").CachedValue.GetNumber());
        Assert.Equal(1800d, ws.Cell("I17").CachedValue.GetNumber());
        Assert.Equal(1800d, ws.Cell("J17").CachedValue.GetNumber());
        Assert.Equal(1d, ws.Cell("K17").CachedValue.GetNumber(), 6);
        Assert.Equal(8500d, ws.Cell("L17").CachedValue.GetNumber());
        Assert.Equal(9000d, ws.Cell("M17").CachedValue.GetNumber());
        Assert.Equal(142d, ws.Cell("O17").CachedValue.GetNumber());
        Assert.Equal(20d / 30, ws.Cell("C17").GetDouble(), 6);

        // The tiles read that row; the month's target is the report's own.
        Assert.Equal(1800d, ws.Cell("A5").CachedValue.GetNumber());
        Assert.Equal("DAILY TARGET MET", ws.Cell("F6").GetString());
        Assert.Equal(1d, ws.Cell("F5").CachedValue.GetNumber(), 6);
        Assert.Equal("BEHIND TARGET TO DATE", ws.Cell("I10").GetString());
        Assert.Equal(500d, ws.Cell("I9").CachedValue.GetNumber());
        Assert.Equal(41400d, ws.Cell("M9").GetDouble());
        Assert.Contains(ws.Range("A20:A26").Cells(), cell => cell.GetString().Contains("over the 5 working days from 1 to 7 December"));
        Assert.Contains(ws.Range("A20:A26").Cells(), cell => cell.GetString().StartsWith("Customers: Planned is the customers due a visit that day"));
        Assert.Contains(ws.Range("A20:A26").Cells(), cell => cell.GetString().StartsWith("CCR is the customers visited that day as a percentage of the customers planned"));
    }

    [Fact]
    public void Month_to_date_has_each_truck_day_by_day_and_nothing_after_the_day_carried()
    {
        var truck = December();
        var report = VanDailyTargetsBuilder.Build(truck, Monday7Dec);
        using var workbook = new XLWorkbook(new MemoryStream(new ReportExportService().ExportVanDailyReportToExcel(report, truck)));
        var ws = workbook.Worksheet("Month to Date");

        // Tuesday the 8th's early sales are in neither sheet.
        Assert.Equal(
            ["Truck", "Daily target", "Tue 1", "Wed 2", "Thu 3", "Fri 4", "Sat 5", "Mon 7", "Sales", "Target", "Met", "Behind"],
            Enumerable.Range(1, 12).Select(col => ws.Cell(5, col).GetString()));

        Assert.Equal("East", ws.Cell("A6").GetString());
        Assert.Equal(1000d, ws.Cell("B6").GetDouble());
        Assert.Equal(900d, ws.Cell("C6").GetDouble());
        Assert.Equal(300d, ws.Cell("G6").GetDouble());
        Assert.Equal(1200d, ws.Cell("H6").GetDouble());
        Assert.Equal(5100d, ws.Cell("I6").CachedValue.GetNumber());
        Assert.Equal(-100d, ws.Cell("L6").CachedValue.GetNumber());

        // West stayed in on Saturday (no target, a dash) and did not report on Monday (a working day).
        Assert.Equal("West <&>", ws.Cell("A8").GetString());
        Assert.Equal("—", ws.Cell("G8").GetString());
        Assert.Equal("no report", ws.Cell("H8").GetString());

        Assert.Equal("All trucks", ws.Cell("A9").GetString());
        Assert.Equal(8500d, ws.Cell("I9").CachedValue.GetNumber());
        Assert.Equal(1800d, ws.Cell("H9").CachedValue.GetNumber());
        Assert.Equal("Fleet daily target", ws.Cell("A10").GetString());
        Assert.Equal(1800d, ws.Cell("H10").GetDouble());
        Assert.Equal("—", ws.Cell("G10").GetString());
        Assert.Equal(1d, ws.Cell("H11").CachedValue.GetNumber(), 6);

        var raw = workbook.Worksheet("Raw Data");
        var dates = raw.Column(1).CellsUsed().Where(cell => cell.DataType == XLDataType.DateTime).Select(cell => cell.GetDateTime().Date).ToList();
        Assert.NotEmpty(dates);
        Assert.All(dates, date => Assert.True(date <= Monday7Dec, $"{date:d MMM} is after the day carried"));
    }

    [Fact]
    public void Raw_data_shades_the_days_that_added_customers_and_names_each_one_as_new()
    {
        var truck = December();
        var report = VanDailyTargetsBuilder.Build(truck, Monday7Dec);
        using var workbook = new XLWorkbook(new MemoryStream(new ReportExportService().ExportVanDailyReportToExcel(report, truck)));
        var raw = workbook.Worksheet("Raw Data");
        var green = XLColor.FromHtml("#E3F1E4").Color.ToArgb();
        static int Fill(IXLCell cell) => cell.Style.Fill.BackgroundColor.Color.ToArgb();

        var title = raw.RowsUsed().Single(row => row.Cell(1).GetString().StartsWith("NEW CUSTOMERS ADDED", StringComparison.Ordinal));
        var headings = raw.RowsUsed().First(row => row.Cell(1).GetString() == "Date");
        var newColumn = headings.CellsUsed().Single(cell => cell.GetString() == "New Customers").Address.ColumnNumber;

        IXLCell NewOn(string truckName, int date) => raw.RowsUsed()
            .Where(row => row.RowNumber() < title.RowNumber() && row.Cell(1).DataType == XLDataType.DateTime)
            .Single(row => row.Cell(1).GetDateTime().Date == new DateTime(2026, 12, date) && row.Cell(2).GetString() == truckName)
            .Cell(newColumn);

        // East's Friday and Monday added customers and are shaded; its Thursday added none and is not.
        Assert.Equal(4d, NewOn("East", 4).GetDouble());
        Assert.Equal(green, Fill(NewOn("East", 4)));
        Assert.Equal(2d, NewOn("East", 7).GetDouble());
        Assert.Equal(green, Fill(NewOn("East", 7)));
        Assert.NotEqual(green, Fill(NewOn("East", 3)));

        // Under the days, each customer by name, shaded and tagged NEW; Tuesday's is after the day carried.
        Assert.EndsWith("01 Dec to 07 Dec 2026  ·  4", title.Cell(1).GetString());
        Assert.Equal(
            ["Date", "Truck", "Code", "Customer Code", "Customer", "Added By", "Added At", "New"],
            Enumerable.Range(1, 8).Select(col => raw.Cell(title.RowNumber() + 1, col).GetString()));

        var listed = Enumerable.Range(title.RowNumber() + 2, 4).Select(row => raw.Row(row)).ToList();
        Assert.Equal(["Early Shop", "Tuck <Shop>", "Corner Store", "Mai Rudo"], listed.Select(row => row.Cell(5).GetString()));
        Assert.Equal(["East", "East", "East", "North"], listed.Select(row => row.Cell(2).GetString()));
        Assert.Equal("10:05", listed[1].Cell(7).GetFormattedString());
        Assert.Equal("Tendai Moyo", listed[1].Cell(6).GetString());
        Assert.All(listed, row =>
        {
            Assert.Equal("NEW", row.Cell(8).GetString());
            Assert.True(row.Cell(8).Style.Font.Bold);
            Assert.All(Enumerable.Range(1, 8), col => Assert.Equal(green, Fill(row.Cell(col))));
        });
        Assert.True(raw.Row(title.RowNumber() + 6).IsEmpty());
        Assert.DoesNotContain(raw.CellsUsed(), cell => cell.GetString() == "Too Late Shop");
    }

    [Fact]
    public void Raw_data_says_so_when_no_customer_was_added()
    {
        var truck = December();
        truck.NewCustomers = [];
        var report = VanDailyTargetsBuilder.Build(truck, Monday7Dec);
        using var workbook = new XLWorkbook(new MemoryStream(new ReportExportService().ExportVanDailyReportToExcel(report, truck)));
        var raw = workbook.Worksheet("Raw Data");

        var title = raw.RowsUsed().Single(row => row.Cell(1).GetString().StartsWith("NEW CUSTOMERS ADDED", StringComparison.Ordinal));
        Assert.EndsWith("·  0", title.Cell(1).GetString());
        Assert.Equal("No rep added a customer in these days.", raw.Cell(title.RowNumber() + 1, 1).GetString());
    }

    [Fact]
    public void No_sheet_of_the_daily_workbook_has_a_filter_but_the_truck_reports_own_days_still_do()
    {
        var truck = December();
        var report = VanDailyTargetsBuilder.Build(truck, Monday7Dec);
        var export = new ReportExportService();
        using var daily = new XLWorkbook(new MemoryStream(export.ExportVanDailyReportToExcel(report, truck)));
        using var truckReport = new XLWorkbook(new MemoryStream(export.ExportVanDailyTruckReportToExcel(truck)));

        Assert.All(daily.Worksheets, sheet => Assert.False(sheet.AutoFilter.IsEnabled, $"{sheet.Name} has a filter over its headings"));

        // Raw Data totals every row; the Daily Truck Report's Days sheet, built by the same code, keeps its filter.
        Assert.Contains(daily.Worksheet("Raw Data").Column(1).CellsUsed(), cell => cell.GetString() == "TOTAL");
        Assert.True(truckReport.Worksheet("Days").AutoFilter.IsEnabled);
    }

    [Fact]
    public void The_printed_company_and_page_lines_clear_the_title_bar_and_name_the_sheet_as_it_is_called_now()
    {
        var truck = December();
        var report = VanDailyTargetsBuilder.Build(truck, Monday7Dec);
        var export = new ReportExportService();
        using var daily = new XLWorkbook(new MemoryStream(export.ExportVanDailyReportToExcel(report, truck)));
        using var truckReport = new XLWorkbook(new MemoryStream(export.ExportVanDailyTruckReportToExcel(truck)));

        // Raw Data and both Daily Truck Report sheets are laid out by TsFinalize, the rest by the daily report's own.
        var sheets = new[] { daily.Worksheet("Daily Report"), daily.Worksheet("Month to Date"), daily.Worksheet("Raw Data") }
            .Concat(truckReport.Worksheets);

        Assert.All(sheets, sheet =>
        {
            var margins = sheet.PageSetup.Margins;
            Assert.True(margins.Top - margins.Header >= 0.35, $"{sheet.Name}: the header line ends past a {margins.Top}\" top margin");
            Assert.True(margins.Bottom - margins.Footer >= 0.35, $"{sheet.Name}: the footer line starts above a {margins.Bottom}\" bottom margin");
            // Excel's sheet-name field: Raw Data was "Days" when its header was written.
            Assert.Equal("&A", sheet.PageSetup.Header.Right.GetText(XLHFOccurrence.OddPages));
        });
    }

    [Fact]
    public void The_email_says_a_workbook_is_attached_only_when_one_is()
    {
        var report = VanDailyTargetsBuilder.Build(December(), Monday7Dec);

        var with = VanManagementReportEmailService.DailyBody(report, DailySchedule(), [], link: string.Empty, workbook: "VanSalesDailyReport_20261207.xlsx");
        var without = VanManagementReportEmailService.DailyBody(report, DailySchedule(), [], link: string.Empty);

        Assert.Contains("The same figures are in the attached workbook, VanSalesDailyReport_20261207.xlsx", with);
        Assert.DoesNotContain("workbook", without, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_schedule_saved_before_the_choice_sends_the_management_report()
    {
        var existing = new VanManagementReportEmailSchedule();

        Assert.Equal(nameof(VanManagementReportEmailReport.Management), existing.Report);
        Assert.Equal(VanManagementReportEmailReport.Management, VanManagementReportEmailCalendar.ParseReport(null));
        Assert.Equal("Management report · month to date", VanManagementReportEmailText.Tag(existing));

        existing.Frequency = nameof(VanManagementReportEmailFrequency.Monthly);
        Assert.Equal("Management report · month closed", VanManagementReportEmailText.Tag(existing));
    }

    [Fact]
    public void A_new_schedule_is_the_daily_report_and_says_which_day_it_will_carry()
    {
        var form = VanManagementReportEmailForm.New(groupId: "3");
        form.Name = "Directors – daily";
        form.To = "md@example.com";

        Assert.True(form.IsDaily);
        Assert.Equal(
            "Mon–Sat at 07:00 CAT. The next email goes tomorrow 07:00 and carries Sat 5 Dec, with December to that day.",
            form.Hint(new DateTime(2026, 12, 6, 13, 0, 0)));

        var (schedule, problem) = form.Build();
        Assert.Null(problem);
        Assert.Equal(nameof(VanManagementReportEmailReport.DailyTargets), schedule!.Report);
        Assert.Equal("Daily report", VanManagementReportEmailText.Tag(schedule));

        // Turned into the month-end management report, it keeps the product group it was given.
        form.Report = nameof(VanManagementReportEmailReport.Management);
        form.Frequency = nameof(VanManagementReportEmailFrequency.Monthly);
        form.DayOfMonth = "1";
        var monthly = form.Build().Schedule!;
        Assert.Equal(nameof(VanManagementReportEmailReport.Management), monthly.Report);
        Assert.Equal(3, monthly.ProductGroupId);
        Assert.Equal(
            "The 1st of each month at 07:00 CAT. The next email goes 1 Jan 2027 07:00 and carries December 2026, the month closed.",
            form.Hint(new DateTime(2026, 12, 6, 13, 0, 0)));

        Assert.Equal(nameof(VanManagementReportEmailReport.Management), VanManagementReportEmailForm.From(monthly).Report);
    }

    /// <summary>Monday as the API sends it for a truck with no round: every check-in against its whole customer list.</summary>
    private static void OnWholeList(VanDailyTruckReportResponse truck, string name, int customers)
    {
        var day = truck.Days.Single(row => row.RouteName == name && row.TradingDate == Monday7Dec);
        day.PlanBasis = "List";
        day.PlannedCustomers = customers;
        day.PlannedCallsMade = day.CustomersVisited;
    }

    /// <summary>The table row whose first cell is <paramref name="name"/>, as the email writes it.</summary>
    private static string RowOf(string body, string name)
    {
        var start = body.IndexOf($">{name}</td>", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no row for {name}");
        return body[start..body.IndexOf("</tr>", start, StringComparison.Ordinal)];
    }

    private static void AssertInOrder(string html, params string[] parts)
    {
        var positions = parts.Select(part => html.IndexOf(part, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
    }

    private static VanManagementReportEmailSchedule DailySchedule() => new()
    {
        Name = "Directors",
        Report = nameof(VanManagementReportEmailReport.DailyTargets),
        Frequency = nameof(VanManagementReportEmailFrequency.Days),
        DaysOfWeek = VanManagementReportEmailCalendar.MondayToSaturday,
        SendMinuteOfDay = 7 * 60,
        ToRecipients = "md@example.com"
    };

    /// <summary>
    /// December 2026 to Tuesday the 8th, before VAT, as the API lists it: a live truck has a row on every
    /// working day so far, with that day's target, whether or not it went out.
    /// <list type="bullet">
    /// <item>East ($1,000 a day) sold $900 each day of the 1st–4th, $300 on Saturday, $1,200 on Monday and $500 so far on Tuesday.</item>
    /// <item>West ($800 a day) sold $700 each day of the 1st–4th and stayed in on Saturday and Monday.</item>
    /// <item>North (no target) went out on Monday only, sold $600, closed the day on Tuesday and has no closing odometer.</item>
    /// <item>On Monday East checked into 25 shops and added 2 customers, North 8 and 1. East also added 4 on Friday the 4th and 5 so far on Tuesday.</item>
    /// </list>
    /// </summary>
    private static VanDailyTruckReportResponse December()
    {
        var days = new List<VanDailyTruckDay>();

        VanDailyTruckDay Day(int routeId, string name, int date, decimal sales, decimal? target, bool activity = true)
        {
            var tradingDate = new DateTime(2026, 12, date);
            var working = tradingDate.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            var row = new VanDailyTruckDay
            {
                RouteId = routeId,
                RouteCode = $"R{routeId}",
                RouteName = name,
                TradingDate = tradingDate,
                IsWorkingDay = working,
                IsComplete = date < 8,
                HasDayRecord = activity,
                HasActivity = activity,
                Sales = sales,
                Cash = sales,
                DailySalesTarget = working ? target : null
            };
            days.Add(row);
            return row;
        }

        foreach (var date in new[] { 1, 2, 3, 4 })
        {
            Day(1, "East", date, 900m, 1000m).NewCustomers = date == 4 ? 4 : 0;
            Day(2, "West <&>", date, 700m, 800m);
        }

        Day(1, "East", 5, 300m, 1000m);

        var eastMonday = Day(1, "East", 7, 1200m, 1000m);
        eastMonday.TimeOut = new DateTime(2026, 12, 7, 6, 40, 0);
        eastMonday.TimeIn = new DateTime(2026, 12, 7, 17, 55, 0);
        eastMonday.StartingMileage = 52_000;
        eastMonday.ClosingMileage = 52_142;
        eastMonday.Kilometres = 142;
        eastMonday.PlannedCustomers = 20;
        eastMonday.PlannedCallsMade = 15;
        eastMonday.CustomersVisited = 25;
        eastMonday.CallsMade = 25;
        eastMonday.ProductiveCalls = 20;
        eastMonday.NewCustomers = 2;
        eastMonday.NewCustomersVisited = 1;

        Day(2, "West <&>", 7, 0m, 800m, activity: false);

        var northMonday = Day(3, "North", 7, 600m, null);
        northMonday.TimeOut = new DateTime(2026, 12, 7, 7, 10, 0);
        northMonday.TimeIn = new DateTime(2026, 12, 8, 9, 0, 0);
        northMonday.ReturnedLate = true;
        northMonday.StartingMileage = 31_000;
        northMonday.PlannedCustomers = 10;
        northMonday.PlannedCallsMade = 5;
        northMonday.CustomersVisited = 8;
        northMonday.CallsMade = 8;
        northMonday.ProductiveCalls = 4;
        northMonday.NewCustomers = 1;

        var eastTuesday = Day(1, "East", 8, 500m, 1000m);
        eastTuesday.CustomersVisited = 9;
        eastTuesday.NewCustomers = 5;
        Day(2, "West <&>", 8, 0m, 800m, activity: false);

        VanDailyTruckNewCustomer Added(int routeId, string truckName, int date, string code, string name, int hour, int minute) => new()
        {
            RouteId = routeId,
            RouteCode = $"R{routeId}",
            RouteName = truckName,
            TradingDate = new DateTime(2026, 12, date),
            Code = code,
            Name = name,
            AddedBy = "Tendai Moyo",
            AddedAt = new DateTime(2026, 12, date, hour, minute, 0)
        };

        VanDailyTruckSummary Summary(int? id, string name, decimal? daily, decimal? month) => new()
        {
            RouteId = id,
            RouteCode = id is null ? "ALL" : $"R{id}",
            RouteName = name,
            DailySalesTarget = daily,
            PeriodTarget = month,
            Sales = days.Where(day => id is null || day.RouteId == id).Sum(day => day.Sales)
        };

        return new VanDailyTruckReportResponse
        {
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 31),
            WorkingDays = 23,
            WorkingDaysElapsed = 6,
            Trucks = [Summary(1, "East", 1000m, 23000m), Summary(2, "West <&>", 800m, 18400m), Summary(3, "North", null, null)],
            Days = days,
            Total = Summary(null, "All trucks", 1800m, 41400m),
            AmountsBeforeVat = true,
            TargetVatRate = 0.155m,
            // As the API orders them: by day, truck and time. Not every one the counts count, which no test needs.
            NewCustomers =
            [
                Added(1, "East", 4, "C-1", "Early Shop", 9, 0),
                Added(1, "East", 7, "C-2", "Tuck <Shop>", 10, 5),
                Added(1, "East", 7, "C-3", "Corner Store", 14, 30),
                Added(3, "North", 7, "C-4", "Mai Rudo", 9, 0),
                Added(1, "East", 8, "C-5", "Too Late Shop", 8, 0)
            ]
        };
    }
}
