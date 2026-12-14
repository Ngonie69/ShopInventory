using System.Globalization;
using ClosedXML.Excel;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>
/// The van sales daily report as the workbook its email carries: Daily Report (the email's figures as a
/// sheet), Month to Date (each truck's sales day by day from the first of the month) and Raw Data (every
/// truck-day to the day reported, the management workbook's own sheet).
/// </summary>
/// <remarks>
/// <para>
/// In the email's colours rather than the other workbooks' navy, so the attachment reads as the email it
/// came with. Sales, targets and kilometres are numbers; each Met and the fleet's sums are formulas over
/// them, so a target corrected in the sheet moves its percentage, and conditional formatting moves its
/// colour. <see cref="WorkbookToBytes"/> works the formulas out before saving, so a preview that never
/// calculates still shows them.
/// </para>
/// <para>
/// Nothing after the day carried is in it, as in the email: a send in the morning must not count that
/// morning's first sales.
/// </para>
/// </remarks>
public partial class ReportExportService
{
    private const string VdDailySheet = "Daily Report";
    private const string VdMonthSheet = "Month to Date";
    private const string VdRawSheet = "Raw Data";

    private const string VdMoney = "$#,##0;[Red]($#,##0)";
    // What is still to sell; a truck past its target to date is shown as how far ahead, not as a negative.
    private const string VdBehind = "$#,##0;$#,##0\" ahead\"";
    private const string VdClock = "hh:mm";
    private const string VdDash = "—";

    // The daily email's palette.
    private static readonly XLColor VdNavy = XLColor.FromHtml("#263B56");
    private static readonly XLColor VdSubNavy = XLColor.FromHtml("#34506F");
    private static readonly XLColor VdRule = XLColor.FromHtml("#3E5675");
    private static readonly XLColor VdTotalBg = XLColor.FromHtml("#E8EEF5");
    private static readonly XLColor VdStripe = XLColor.FromHtml("#F5F7FA");
    private static readonly XLColor VdLine = XLColor.FromHtml("#E4E7EB");
    private static readonly XLColor VdTileLine = XLColor.FromHtml("#D9E2EC");
    private static readonly XLColor VdCaptionInk = XLColor.FromHtml("#486581");
    private static readonly XLColor VdValue = XLColor.FromHtml("#102A43");
    private static readonly XLColor VdLabel = XLColor.FromHtml("#627D98");
    private static readonly XLColor VdMuted = XLColor.FromHtml("#52606D");
    private static readonly XLColor VdInk = XLColor.FromHtml("#1F2933");

    // The email's achievement tones (AchievedColour), its orange a shade darker so small text on white reads.
    private static readonly XLColor VdGreen = XLColor.FromHtml("#2E7D32");
    private static readonly XLColor VdBlue = XLColor.FromHtml("#1565C0");
    private static readonly XLColor VdOrange = XLColor.FromHtml("#C24A00");
    private static readonly XLColor VdRed = XLColor.FromHtml("#C62828");
    private static readonly XLColor VdAheadFill = XLColor.FromHtml("#E3F1E4");
    private static readonly XLColor VdAheadInk = XLColor.FromHtml("#1B5E20");
    private static readonly XLColor VdShortFill = XLColor.FromHtml("#FDEBDC");
    private static readonly XLColor VdShortInk = XLColor.FromHtml("#A33D00");

    private static readonly CultureInfo VdUs = CultureInfo.GetCultureInfo("en-US");

    public byte[] ExportVanDailyReportToExcel(VanDailyTargetsReport report, VanDailyTruckReportResponse truck)
    {
        var now = DateTime.UtcNow.AddHours(2); // CAT
        var day = report.Day.Date;
        var days = truck.Days
            .Where(row => row.TradingDate.Date >= report.Month && row.TradingDate.Date <= day)
            .ToList();

        byte[] bytes;
        List<MgmtPlacement> placements;
        Dictionary<MgmtPlacement, (int Column, long OffsetEmu)> anchors;

        using (var workbook = NewWorkbook("Van Sales Daily Report"))
        {
            var data = workbook.Worksheets.Add(MgmtChartDataSheet);
            var charts = new MgmtCharts(data);

            BuildVdDailySheet(workbook, report, now);
            BuildVdMonthSheet(workbook, report, truck, days, charts, now);

            // Without the filter the Daily Truck Report's own Days sheet has: management asked for the daily
            // report's filters, which sat over the column headings, to go. With the new customers named
            // under the days, which management asked to see marked as new.
            var raw = VdRawData(truck, days, day);
            BuildVanDailyTruckDaysSheet(workbook, raw, now, filter: false, newCustomers: raw.NewCustomers);
            workbook.Worksheet("Days").Name = VdRawSheet;

            // The figures the chart reads sit last and out of sight, as in the management workbook.
            data.Position = workbook.Worksheets.Count;
            data.Columns().AdjustToContents();
            data.TabSelected = false;
            data.Hide();
            workbook.Worksheet(1).SetTabActive();
            workbook.Worksheet(1).TabSelected = true;

            placements = charts.Placements;
            anchors = placements.ToDictionary(placement => placement, placement => MgmtColumnAt(workbook.Worksheet(placement.Sheet), placement.Left));

            bytes = WorkbookToBytes(workbook);
        }

        return AddMgmtCharts(bytes, placements, anchors);
    }

    // — Daily Report ——————————————————————————————————————————————————————————————————————————————

    private static void BuildVdDailySheet(XLWorkbook workbook, VanDailyTargetsReport report, DateTime now)
    {
        // A Truck · B–E the day (Time out, CCR, PCR, Time in) · F–I Customers (Route, Planned, Visited, New) ·
        // J–L Sales vs daily target · M–O Cumulative sales vs target · P Km · Q Check.
        const int lastCol = 17;
        const int groupRow = 12;
        const int headerRow = 13;
        const int firstRow = 14;

        var ws = workbook.Worksheets.Add(VdDailySheet);
        VdApplyDefaults(ws);

        var fleet = report.Fleet;
        var dayLong = report.Day.ToString("dddd d MMMM yyyy", VdUs);
        var dayShort = report.Day.ToString("ddd d MMM", VdUs);
        var monthName = report.Month.ToString("MMMM", VdUs);
        int lastRow = firstRow + report.Trucks.Count - 1;
        int totalRow = lastRow + 1;

        VdTitleBar(ws, $"VAN SALES DAILY REPORT · {dayLong.ToUpperInvariant()}  |  US$ BEFORE VAT", lastCol, now);

        var summary = report.TrucksReporting == 0
            ? $"No truck reported on {dayLong}."
            : $"{report.TrucksReporting:N0} of {report.Trucks.Count:N0} trucks reported" +
              (fleet.Kilometres is { } driven ? $" · {driven:N0} km driven" : string.Empty) +
              $" · {VanManagementReportEmailService.CustomersLine(fleet)}";
        VdNote(ws, 2, lastCol, $"{summary} · every amount in US$ before VAT", italic: true);
        ws.Row(3).Height = 6;

        // The tiles read the All trucks row, so a figure corrected in the table moves them too.
        VdCaption(ws, 4, lastCol, dayLong.ToUpperInvariant());
        VdTiles(ws, 5,
            (cell => VdRef(cell, $"J{totalRow}", VdMoney), "Sales"),
            (cell => VdRefOrDash(cell, fleet.DailyTarget.HasValue, $"K{totalRow}", VdMoney),
                report.IsWorkingDay ? "Daily target" : "Daily target · none on Saturdays"),
            (cell => VdRef(cell, $"L{totalRow}", FormatPercent), "Daily target met"),
            (cell => VdRef(cell, $"C{totalRow}", FormatPercent), "CCR"),
            (cell => VdRef(cell, $"D{totalRow}", FormatPercent), "PCR"));
        ws.Row(7).Height = 8;

        var behind = fleet.BehindTargetToDate;
        VdCaption(ws, 8, lastCol, $"{monthName} to {dayShort} · cumulative".ToUpperInvariant());
        VdTiles(ws, 9,
            (cell => VdRef(cell, $"M{totalRow}", VdMoney), "Sales to date"),
            (cell => VdRefOrDash(cell, fleet.TargetToDate.HasValue, $"N{totalRow}", VdMoney), "Target to date"),
            (cell => VdRef(cell, $"O{totalRow}", FormatPercent), "Target to date met"),
            (cell =>
            {
                if (behind.HasValue)
                {
                    cell.FormulaA1 = $"ABS(N{totalRow}-M{totalRow})";
                    cell.Style.NumberFormat.Format = VdMoney;
                }
                else
                {
                    cell.Value = VdDash;
                }
            }, behind is < 0 ? "Ahead of target to date" : "Behind target to date"),
            (cell =>
            {
                if (fleet.MonthTarget is { } target)
                {
                    cell.Value = target;
                    cell.Style.NumberFormat.Format = VdMoney;
                }
                else
                {
                    cell.Value = VdDash;
                }
            }, $"{monthName} target"));
        ws.Row(11).Height = 10;

        // Two heading rows, as in the email: the groups, then the columns. Nothing is merged down, so the
        // table still sorts. No filter on it: in these narrow columns its arrows sat over the captions, and
        // management asked for them gone.
        var groups = ws.Range(groupRow, 1, groupRow, lastCol);
        groups.Style.Fill.BackgroundColor = VdNavy;
        groups.Style.Font.FontColor = XLColor.White;
        groups.Style.Font.Bold = true;
        ws.Row(groupRow).Height = 18;
        VdGroup(ws, groupRow, 2, 5, dayShort);
        VdGroup(ws, groupRow, 6, 9, "Customers");
        VdGroup(ws, groupRow, 10, 12, "Sales vs daily target");
        VdGroup(ws, groupRow, 13, 15, "Cumulative sales vs target");
        ws.Cell(groupRow, 16).Style.Border.LeftBorder = XLBorderStyleValues.Thin;
        ws.Cell(groupRow, 16).Style.Border.LeftBorderColor = VdRule;

        VdHeaders(ws, headerRow,
            ["Truck", "Time out", "CCR", "PCR", "Time in", "Route", "Planned", "Visited", "New", "Sales", "Target", "Met", "Sales", "Target", "Met", "Km", "Check"],
            leftAligned: [1, 17]);
        foreach (var col in new[] { 2, 6, 10, 13, 16 })
        {
            ws.Cell(headerRow, col).Style.Border.LeftBorder = XLBorderStyleValues.Thin;
            ws.Cell(headerRow, col).Style.Border.LeftBorderColor = VdRule;
        }

        int row = firstRow;
        foreach (var (line, index) in report.Trucks.Select((line, index) => (line, index)))
        {
            VdRow(ws, row, lastCol, index % 2 == 1);
            ws.Cell(row, 1).Value = line.Name;

            if (line.Reported)
            {
                VdClockCell(ws.Cell(row, 2), line.CheckOut);
                VdRate(ws.Cell(row, 3), line.CallComplianceRate);
                VdRate(ws.Cell(row, 4), line.ProductiveCallRate);
                VdCheckIn(ws.Cell(row, 5), line);
            }
            else
            {
                // A working day owes a report; a Saturday a truck did not go out on is only a quiet day.
                // Left-aligned in Out with the next three empty, so it reads across them unmerged.
                var why = ws.Cell(row, 2);
                why.Value = report.IsWorkingDay ? "not reported" : "did not go out";
                why.Style.Font.Italic = true;
                why.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                ws.Range(row, 1, row, lastCol).Style.Font.FontColor = VdMuted;
            }

            // As the email: the route's list whatever the day, a dash for a truck that did not go out, unless a
            // customer was visited or added all the same.
            VdCount(ws.Cell(row, 6), line.RouteCustomers);
            VdCount(ws.Cell(row, 7), line.PlannedCustomers);
            VdCount(ws.Cell(row, 8), line.Reported || line.CustomersVisited > 0 ? line.CustomersVisited : null);
            VdCount(ws.Cell(row, 9), line.Reported || line.NewCustomers > 0 ? line.NewCustomers : null);
            VdMoneyCell(ws.Cell(row, 10), line.Sales);
            VdMoneyCell(ws.Cell(row, 11), line.DailyTarget);
            VdMet(ws.Cell(row, 12), $"J{row}", $"K{row}");
            VdMoneyCell(ws.Cell(row, 13), line.SalesToDate);
            VdMoneyCell(ws.Cell(row, 14), line.TargetToDate);
            VdMet(ws.Cell(row, 15), $"M{row}", $"N{row}");
            VdCount(ws.Cell(row, 16), line.Kilometres);

            if (line.MileageNeedsReview)
            {
                ws.Cell(row, 17).Value = "check odometer";
                ws.Cell(row, 17).Style.Font.FontColor = VdOrange;
            }

            row++;
        }

        // All trucks: sums down the table, but the fleet's own rates, which are over all its calls and cannot
        // be added up from the trucks'.
        var total = ws.Range(totalRow, 1, totalRow, lastCol);
        total.Style.Fill.BackgroundColor = VdTotalBg;
        total.Style.Font.Bold = true;
        total.Style.Font.FontColor = VdInk;
        total.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        total.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(totalRow).Height = 20;
        ws.Cell(totalRow, 1).Value = "All trucks";
        ws.Cell(totalRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        VdRate(ws.Cell(totalRow, 3), fleet.CallComplianceRate);
        VdRate(ws.Cell(totalRow, 4), fleet.ProductiveCallRate);
        if (fleet.RouteCustomers.HasValue)
        {
            VdSum(ws.Cell(totalRow, 6), "F", firstRow, lastRow, fleet.RouteCustomers, FormatCount);
        }
        else
        {
            ws.Cell(totalRow, 6).Value = VdDash;
        }

        // The fleet's own plan, as its CCR is: a truck measured on its whole list is left out of it where
        // others had a round, so it is not always the column added up.
        VdCount(ws.Cell(totalRow, 7), fleet.PlannedCustomers);
        VdSum(ws.Cell(totalRow, 8), "H", firstRow, lastRow, (int?)fleet.CustomersVisited, FormatCount);
        VdSum(ws.Cell(totalRow, 9), "I", firstRow, lastRow, (int?)fleet.NewCustomers, FormatCount);
        VdSum(ws.Cell(totalRow, 10), "J", firstRow, lastRow, fleet.Sales, VdMoney);
        VdSum(ws.Cell(totalRow, 11), "K", firstRow, lastRow, fleet.DailyTarget, VdMoney);
        VdMet(ws.Cell(totalRow, 12), $"J{totalRow}", $"K{totalRow}");
        VdSum(ws.Cell(totalRow, 13), "M", firstRow, lastRow, fleet.SalesToDate, VdMoney);
        VdSum(ws.Cell(totalRow, 14), "N", firstRow, lastRow, fleet.TargetToDate, VdMoney);
        VdMet(ws.Cell(totalRow, 15), $"M{totalRow}", $"N{totalRow}");

        if (fleet.Kilometres.HasValue)
        {
            VdSum(ws.Cell(totalRow, 16), "P", firstRow, lastRow, fleet.Kilometres, FormatCount);
        }
        else
        {
            ws.Cell(totalRow, 16).Value = VdDash;
        }

        // The two Met columns, and the two Met tiles (each the third, which starts in column F).
        VdMetTones(ws.Range(firstRow, 12, totalRow, 12));
        VdMetTones(ws.Range(firstRow, 15, totalRow, 15));
        VdMetTones(ws.Range(5, 6, 5, 6));
        VdMetTones(ws.Range(9, 6, 9, 6));

        row = totalRow + 2;
        VdCaption(ws, row++, lastCol, "HOW TO READ IT");
        foreach (var note in VdNotes(report))
        {
            VdNote(ws, row++, lastCol, note, italic: false);
        }

        double[] widths = [28, 10, 9, 9, 12, 9, 9, 9, 9, 12, 12, 10, 13, 13, 10, 9, 17];
        VdFinalize(ws, widths, freezeRows: headerRow, freezeCols: 1);
    }

    private static IEnumerable<string> VdNotes(VanDailyTargetsReport report)
    {
        var span = report.Day.Day == 1
            ? $"on {report.Day.ToString("d MMMM", VdUs)}"
            : $"from 1 to {report.Day.ToString("d MMMM", VdUs)}";
        var plural = report.WorkingDaysToDay == 1 ? string.Empty : "s";

        yield return "Time out is when the truck's first Start Day was tapped and Time in its last End Day, CAT; a day closed on a later date has no time in.";
        yield return "Customers: Route is every active customer on the truck's list. Planned is the customers planned for the day: the truck's round for that weekday, " +
                     "or its whole list where it has no round. Visited is the existing customers the truck checked into on the handset, and New is the customers " +
                     "its reps added that day, so no customer is in both. All trucks adds the trucks up, so a shop two trucks called on counts twice.";
        yield return "CCR is the customers visited that day as a percentage of the customers planned; a customer visited who was not on the day's plan is still in " +
                     "Visited but not in the CCR, so the CCR cannot pass 100%. PCR is the calls that ended in a sale over the calls made. " +
                     "A new customer is in neither rate on the day it is added, and counts in both from its next round.";
        yield return "The daily target is each truck's target for a Monday to Friday, and Saturdays have none; the target to date is those targets added up over the " +
                     $"{report.WorkingDaysToDay:N0} working day{plural} {span}. Km is the closing odometer less the opening one.";
        yield return "All amounts are US dollars before VAT: sales are each invoice less its own VAT, and targets, which are entered with VAT, are taken back at the standard " +
                     $"{VanManagementReport.RateText(report.TargetVatRate)} rate.";
        yield return "Met is sales over target: green at 100% and over, blue from 50%, orange from 35%, red below that. Month to Date has each truck day by day; Raw Data has every truck-day.";
    }

    // — Month to Date —————————————————————————————————————————————————————————————————————————————

    private static void BuildVdMonthSheet(
        XLWorkbook workbook,
        VanDailyTargetsReport report,
        VanDailyTruckReportResponse truck,
        IReadOnlyList<VanDailyTruckDay> days,
        MgmtCharts charts,
        DateTime now)
    {
        const int groupRow = 4;
        const int headerRow = 5;
        const int firstRow = 6;
        const int firstDateCol = 3;

        var ws = workbook.Worksheets.Add(VdMonthSheet);
        VdApplyDefaults(ws);

        var dates = days.Select(row => row.TradingDate.Date).Append(report.Day.Date).Distinct().Order().ToList();
        int lastDateCol = firstDateCol + dates.Count - 1;
        int salesCol = lastDateCol + 1, targetCol = salesCol + 1, metCol = salesCol + 2, behindCol = salesCol + 3;
        int lastCol = behindCol;
        int lastRow = firstRow + report.Trucks.Count - 1;
        int totalRow = lastRow + 1, fleetTargetRow = totalRow + 1, fleetMetRow = totalRow + 2;
        var dayShort = report.Day.ToString("ddd d MMM", VdUs);
        string Col(int col) => ToExcelColumnName(col);

        VdTitleBar(ws, $"{report.Month.ToString("MMMM yyyy", VdUs).ToUpperInvariant()} TO {dayShort.ToUpperInvariant()} · VAN SALES BY TRUCK AND DAY  |  US$ BEFORE VAT", lastCol, now);
        VdNote(ws, 2, lastCol,
            "Each day's van sales against the truck's own target for that day: green at or over it, orange under half of it. Saturdays are worked but carry no target.",
            italic: true);
        ws.Row(3).Height = 6;

        var groups = ws.Range(groupRow, 1, groupRow, lastCol);
        groups.Style.Fill.BackgroundColor = VdNavy;
        groups.Style.Font.FontColor = XLColor.White;
        groups.Style.Font.Bold = true;
        ws.Row(groupRow).Height = 18;
        VdGroup(ws, groupRow, firstDateCol, lastDateCol, "Sales by day");
        VdGroup(ws, groupRow, salesCol, lastCol, "Month to date");

        string[] headers =
        [
            "Truck", "Daily target",
            .. dates.Select(date => date.ToString("ddd d", VdUs)),
            "Sales", "Target", "Met", "Behind"
        ];
        VdHeaders(ws, headerRow, headers, leftAligned: [1]);
        ws.Cell(headerRow, firstDateCol).Style.Border.LeftBorder = XLBorderStyleValues.Thin;
        ws.Cell(headerRow, firstDateCol).Style.Border.LeftBorderColor = VdRule;
        ws.Cell(headerRow, salesCol).Style.Border.LeftBorder = XLBorderStyleValues.Thin;
        ws.Cell(headerRow, salesCol).Style.Border.LeftBorderColor = VdRule;

        // The day reported stands out in its heading and its column.
        int dayCol = firstDateCol + dates.IndexOf(report.Day.Date);
        ws.Cell(headerRow, dayCol).Style.Fill.BackgroundColor = VdCaptionInk;

        var targets = truck.Trucks.Where(summary => summary.RouteId.HasValue)
            .GroupBy(summary => summary.RouteId!.Value)
            .ToDictionary(group => group.Key, group => group.First().DailySalesTarget);

        int row = firstRow;
        foreach (var (line, index) in report.Trucks.Select((line, index) => (line, index)))
        {
            VdRow(ws, row, lastCol, index % 2 == 1);
            ws.Cell(row, 1).Value = line.Name;
            VdMoneyCell(ws.Cell(row, 2), line.RouteId is { } id && targets.TryGetValue(id, out var daily) ? daily : null);

            for (int i = 0; i < dates.Count; i++)
            {
                var date = dates[i];
                var cell = ws.Cell(row, firstDateCol + i);
                var rows = days.Where(day => day.RouteId == line.RouteId && day.TradingDate.Date == date).ToList();
                VdDayCell(cell, rows, date);

                if (date == report.Day.Date)
                {
                    cell.Style.Font.Bold = true;
                }
            }

            ws.Cell(row, salesCol).FormulaA1 = $"SUM({Col(firstDateCol)}{row}:{Col(lastDateCol)}{row})";
            ws.Cell(row, salesCol).Style.NumberFormat.Format = VdMoney;
            VdMoneyCell(ws.Cell(row, targetCol), line.TargetToDate);
            VdMet(ws.Cell(row, metCol), $"{Col(salesCol)}{row}", $"{Col(targetCol)}{row}");
            VdBehindCell(ws.Cell(row, behindCol), $"{Col(salesCol)}{row}", $"{Col(targetCol)}{row}");
            row++;
        }

        var total = ws.Range(totalRow, 1, totalRow, lastCol);
        total.Style.Fill.BackgroundColor = VdTotalBg;
        total.Style.Font.Bold = true;
        total.Style.Font.FontColor = VdInk;
        ws.Row(totalRow).Height = 20;
        ws.Cell(totalRow, 1).Value = "All trucks";

        for (int col = 2; col <= targetCol; col++)
        {
            var cell = ws.Cell(totalRow, col);
            if (report.Trucks.Count > 0)
            {
                cell.FormulaA1 = $"SUM({Col(col)}{firstRow}:{Col(col)}{lastRow})";
            }
            else
            {
                cell.Value = 0;
            }

            cell.Style.NumberFormat.Format = VdMoney;
        }

        VdMet(ws.Cell(totalRow, metCol), $"{Col(salesCol)}{totalRow}", $"{Col(targetCol)}{totalRow}");
        VdBehindCell(ws.Cell(totalRow, behindCol), $"{Col(salesCol)}{totalRow}", $"{Col(targetCol)}{totalRow}");

        // The fleet's target and how much of it each day met, under the days.
        ws.Cell(fleetTargetRow, 1).Value = "Fleet daily target";
        ws.Cell(fleetMetRow, 1).Value = "Fleet target met";
        var fleetTargets = dates.Select(date => days.Where(day => day.TradingDate.Date == date && day.DailySalesTarget.HasValue)
            .Select(day => day.DailySalesTarget!.Value).DefaultIfEmpty().Sum()).ToList();

        for (int i = 0; i < dates.Count; i++)
        {
            int col = firstDateCol + i;
            VdMoneyCell(ws.Cell(fleetTargetRow, col), fleetTargets[i] > 0 ? fleetTargets[i] : null);
            if (fleetTargets[i] <= 0)
            {
                ws.Cell(fleetTargetRow, col).Value = VdDash;
            }

            VdMet(ws.Cell(fleetMetRow, col), $"{Col(col)}{totalRow}", $"{Col(col)}{fleetTargetRow}");
        }

        var fleetRows = ws.Range(fleetTargetRow, 1, fleetMetRow, lastCol);
        fleetRows.Style.Font.FontColor = VdMuted;
        fleetRows.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        ws.Range(fleetTargetRow, 1, fleetMetRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        ws.Range(fleetMetRow, 1, fleetMetRow, lastCol).Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        ws.Range(fleetMetRow, 1, fleetMetRow, lastCol).Style.Border.BottomBorderColor = VdTileLine;

        VdMetTones(ws.Range(firstRow, metCol, totalRow, metCol));
        VdMetTones(ws.Range(fleetMetRow, firstDateCol, fleetMetRow, lastDateCol));

        // No filter, as on Daily Report: its arrows sat over the day captions.

        // The fleet day by day as a native chart, read from the hidden Chart Data sheet.
        row = fleetMetRow + 2;
        VdCaption(ws, row, lastCol, "FLEET BY DAY · SALES AGAINST THE DAILY TARGET");
        row += 2;
        var block = charts.Block("Fleet day by day", ["Day", "Van sales", "Fleet daily target"], dates.Select((date, i) => (date, i)), item =>
        {
            var onDay = days.Where(day => day.TradingDate.Date == item.date).ToList();
            return [item.date.ToString("ddd d", VdUs), onDay.Any(day => day.HasActivity) ? onDay.Sum(day => day.Sales) : null, fleetTargets[item.i] > 0 ? fleetTargets[item.i] : null];
        });
        charts.Place(VdMonthSheet, row, 0, new MgmtChartSpec(
            "Fleet van sales, day by day, against the daily target", block,
            [new MgmtSeries(2, MgmtSoftBlueHex), new MgmtSeries(3, MgmtOrangeHex, Line: true, Dashed: true)],
            MgmtChartType.Column), width: MgmtChartWidth * 2 + MgmtChartGap);

        double[] widths = [28, 12, .. dates.Select(_ => 10d), 12, 12, 9, 13];
        VdFinalize(ws, widths, freezeRows: headerRow, freezeCols: 1);
    }

    /// <summary>
    /// A truck's sales on a day, shaded against its own target that day. A working day it did not report on
    /// says so; a Saturday, or a day it has no row for, is a dash.
    /// </summary>
    private static void VdDayCell(IXLCell cell, IReadOnlyList<VanDailyTruckDay> rows, DateTime date)
    {
        if (!rows.Any(row => row.HasActivity))
        {
            var working = date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            cell.Value = working && rows.Count > 0 ? "no report" : VdDash;
            cell.Style.Font.FontColor = VdMuted;
            cell.Style.Font.Italic = working && rows.Count > 0;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
            return;
        }

        var sales = rows.Sum(row => row.Sales);
        cell.Value = sales;
        cell.Style.NumberFormat.Format = VdMoney;

        var target = rows.Where(row => row.DailySalesTarget.HasValue).Select(row => row.DailySalesTarget!.Value).DefaultIfEmpty().Sum();
        if (target <= 0)
        {
            return;
        }

        if (sales >= target)
        {
            cell.Style.Fill.BackgroundColor = VdAheadFill;
            cell.Style.Font.FontColor = VdAheadInk;
        }
        else if (sales < target / 2)
        {
            cell.Style.Fill.BackgroundColor = VdShortFill;
            cell.Style.Font.FontColor = VdShortInk;
        }
    }

    // — Raw Data ——————————————————————————————————————————————————————————————————————————————————

    /// <summary>The month's truck report cut at the day carried, for the management workbook's Days sheet.</summary>
    private static VanDailyTruckReportResponse VdRawData(VanDailyTruckReportResponse truck, List<VanDailyTruckDay> days, DateTime day) => new()
    {
        FromDate = truck.FromDate,
        ToDate = day,
        GeneratedAtUtc = truck.GeneratedAtUtc,
        WorkingDays = truck.WorkingDays,
        WorkingDaysElapsed = truck.WorkingDaysElapsed,
        Trucks = truck.Trucks,
        Days = days,
        Total = truck.Total,
        Exceptions = truck.Exceptions,
        SalesOutsideRoutes = truck.SalesOutsideRoutes,
        Margin = truck.Margin,
        AmountsBeforeVat = truck.AmountsBeforeVat,
        TargetVatRate = truck.TargetVatRate,
        // Cut as the days are: the month of the day carried, up to that day.
        NewCustomers = truck.NewCustomers
            .Where(customer => customer.TradingDate.Date >= new DateTime(day.Year, day.Month, 1) && customer.TradingDate.Date <= day)
            .ToList()
    };

    // — Sheet pieces ——————————————————————————————————————————————————————————————————————————————

    private static void VdApplyDefaults(IXLWorksheet ws)
    {
        ws.Style.Font.FontName = ReportFont;
        ws.Style.Font.FontSize = 10;
        ws.Style.Font.FontColor = VdInk;
        ws.ShowGridLines = false;
        ws.TabColor = VdNavy;
    }

    private static void VdTitleBar(IXLWorksheet ws, string title, int lastCol, DateTime now)
    {
        ws.Row(1).Height = 30;
        var bar = ws.Range(1, 1, 1, lastCol);
        bar.Style.Fill.BackgroundColor = VdNavy;
        bar.Style.Font.FontColor = XLColor.White;
        bar.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        bar.Style.Border.BottomBorder = XLBorderStyleValues.Medium;
        bar.Style.Border.BottomBorderColor = VdSubNavy;

        ws.Cell(1, 1).Value = $" {title}";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 13;

        ws.Cell(1, lastCol).Value = now.ToString("dd MMM yyyy  HH:mm", VdUs);
        ws.Cell(1, lastCol).Style.Font.FontSize = 9;
        ws.Cell(1, lastCol).Style.Font.FontColor = XLColor.FromHtml("#C7D3E0");
        ws.Cell(1, lastCol).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
    }

    /// <summary>A line of text across the sheet, merged and wrapped, tall enough for what it says.</summary>
    private static void VdNote(IXLWorksheet ws, int row, int lastCol, string text, bool italic)
    {
        var range = ws.Range(row, 1, row, lastCol);
        range.Merge();
        var cell = ws.Cell(row, 1);
        cell.Value = text;
        cell.Style.Font.FontSize = 9;
        cell.Style.Font.Italic = italic;
        cell.Style.Font.FontColor = VdMuted;
        cell.Style.Alignment.WrapText = true;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(row).Height = Math.Max(15, 13 * (int)Math.Ceiling(text.Length / 190d));
    }

    private static void VdCaption(IXLWorksheet ws, int row, int lastCol, string text)
    {
        var range = ws.Range(row, 1, row, lastCol);
        range.Merge();
        range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        range.Style.Border.BottomBorderColor = VdTileLine;
        var cell = ws.Cell(row, 1);
        cell.Value = text;
        cell.Style.Font.Bold = true;
        cell.Style.Font.FontSize = 9;
        cell.Style.Font.FontColor = VdCaptionInk;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Bottom;
        ws.Row(row).Height = 18;
    }

    /// <summary>
    /// Five tiles across the Daily Report's seventeen columns, as the email's five: a figure over its label,
    /// each tile a merged block (A, B–E, F–I, J–M, N–Q).
    /// </summary>
    private static void VdTiles(IXLWorksheet ws, int row, params (Action<IXLCell> Write, string Label)[] tiles)
    {
        (int From, int To)[] spans = [(1, 1), (2, 5), (6, 9), (10, 13), (14, 17)];
        ws.Row(row).Height = 28;
        ws.Row(row + 1).Height = 16;

        for (int i = 0; i < tiles.Length && i < spans.Length; i++)
        {
            var (from, to) = spans[i];
            var value = ws.Range(row, from, row, to);
            var label = ws.Range(row + 1, from, row + 1, to);
            value.Merge();
            label.Merge();

            var box = ws.Range(row, from, row + 1, to);
            box.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            box.Style.Border.OutsideBorderColor = VdTileLine;

            var cell = ws.Cell(row, from);
            tiles[i].Write(cell);
            cell.Style.Font.FontSize = 15;
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = VdValue;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Bottom;
            cell.Style.Alignment.Indent = 1;

            var text = ws.Cell(row + 1, from);
            text.Value = tiles[i].Label.ToUpperInvariant();
            text.Style.Font.FontSize = 8;
            text.Style.Font.FontColor = VdLabel;
            text.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            text.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
            text.Style.Alignment.Indent = 1;
        }
    }

    private static void VdRef(IXLCell cell, string address, string format)
    {
        cell.FormulaA1 = address;
        cell.Style.NumberFormat.Format = format;
    }

    private static void VdRefOrDash(IXLCell cell, bool has, string address, string format)
    {
        if (has)
        {
            VdRef(cell, address, format);
        }
        else
        {
            cell.Value = VdDash;
        }
    }

    private static void VdGroup(IXLWorksheet ws, int row, int from, int to, string text)
    {
        var range = ws.Range(row, from, row, to);
        range.Merge();
        range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        range.Style.Border.LeftBorder = XLBorderStyleValues.Thin;
        range.Style.Border.LeftBorderColor = VdRule;
        ws.Cell(row, from).Value = text;
    }

    private static void VdHeaders(IXLWorksheet ws, int row, IReadOnlyList<string> headers, int[] leftAligned)
    {
        var range = ws.Range(row, 1, row, headers.Count);
        range.Style.Fill.BackgroundColor = VdSubNavy;
        range.Style.Font.FontColor = XLColor.White;
        range.Style.Font.Bold = true;
        range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(row).Height = 20;

        for (int i = 0; i < headers.Count; i++)
        {
            ws.Cell(row, i + 1).Value = headers[i];
            if (leftAligned.Contains(i + 1))
            {
                ws.Cell(row, i + 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            }
        }
    }

    private static void VdRow(IXLWorksheet ws, int row, int lastCol, bool stripe)
    {
        var range = ws.Range(row, 1, row, lastCol);
        range.Style.Fill.BackgroundColor = stripe ? VdStripe : XLColor.White;
        range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        range.Style.Border.BottomBorderColor = VdLine;
        range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Cell(row, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        ws.Row(row).Height = 18;
    }

    private static void VdClockCell(IXLCell cell, DateTime? time)
    {
        if (time is { } value)
        {
            cell.Value = value.TimeOfDay;
            cell.Style.NumberFormat.Format = VdClock;
        }
        else
        {
            cell.Value = VdDash;
        }
    }

    /// <summary>As the email's In: closed late, the time back, nothing for a truck that never went out, else not closed.</summary>
    private static void VdCheckIn(IXLCell cell, VanDailyTargetsLine line)
    {
        if (line.ClosedLate)
        {
            cell.Value = "closed late";
            cell.Style.Font.FontColor = VdOrange;
        }
        else if (line.CheckIn.HasValue)
        {
            VdClockCell(cell, line.CheckIn);
        }
        else if (line.CheckOut is null)
        {
            cell.Value = VdDash;
        }
        else
        {
            cell.Value = "not closed";
            cell.Style.Font.FontColor = VdOrange;
        }
    }

    private static void VdRate(IXLCell cell, double? rate)
    {
        if (rate is { } value)
        {
            cell.Value = value;
            cell.Style.NumberFormat.Format = FormatPercent;
        }
        else
        {
            cell.Value = VdDash;
        }
    }

    /// <summary>A blank is "no target": an empty cell, never a nought, so the Met beside it reads a dash.</summary>
    private static void VdMoneyCell(IXLCell cell, decimal? amount)
    {
        if (amount is { } value)
        {
            cell.Value = value;
            cell.Style.NumberFormat.Format = VdMoney;
        }
    }

    private static void VdCount(IXLCell cell, int? count)
    {
        if (count is { } value)
        {
            cell.Value = value;
            cell.Style.NumberFormat.Format = FormatCount;
        }
        else
        {
            cell.Value = VdDash;
        }
    }

    /// <summary>
    /// Sales over target as a formula; a dash where there is no target, as in the email. ISNUMBER rather than
    /// N(): written with N(), every Met in this book was saved with a dash as its worked-out value, which is
    /// what a preview that does not calculate shows.
    /// </summary>
    private static void VdMet(IXLCell cell, string sales, string target)
    {
        cell.FormulaA1 = $"IF(ISNUMBER({target}),IF({target}<>0,{sales}/{target},\"{VdDash}\"),\"{VdDash}\")";
        cell.Style.NumberFormat.Format = FormatPercent;
        cell.Style.Font.Bold = true;
        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
    }

    private static void VdBehindCell(IXLCell cell, string sales, string target)
    {
        cell.FormulaA1 = $"IF(ISNUMBER({target}),IF({target}<>0,{target}-{sales},\"{VdDash}\"),\"{VdDash}\")";
        cell.Style.NumberFormat.Format = VdBehind;
        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
    }

    /// <summary>A sum down the table, or the figure itself where there is nothing to sum; empty where the fleet has none.</summary>
    private static void VdSum(IXLCell cell, string column, int firstRow, int lastRow, decimal? figure, string format)
    {
        if (figure is null)
        {
            return;
        }

        if (lastRow >= firstRow)
        {
            cell.FormulaA1 = $"SUM({column}{firstRow}:{column}{lastRow})";
        }
        else
        {
            cell.Value = figure.Value;
        }

        cell.Style.NumberFormat.Format = format;
    }

    private static void VdSum(IXLCell cell, string column, int firstRow, int lastRow, int? figure, string format) =>
        VdSum(cell, column, firstRow, lastRow, (decimal?)figure, format);

    /// <summary>
    /// The email's achievement tones as conditional formatting, so a Met that a corrected target moves changes
    /// colour with it: green at 100%, blue from 50%, orange from 35%, red below. A dash is left as it is.
    /// </summary>
    private static void VdMetTones(IXLRange range)
    {
        var first = range.FirstCell().Address.ToStringRelative();

        range.AddConditionalFormat().WhenIsTrue($"AND(ISNUMBER({first}),{first}>=1)").Font.SetFontColor(VdGreen);
        range.AddConditionalFormat().WhenIsTrue($"AND(ISNUMBER({first}),{first}>=0.5,{first}<1)").Font.SetFontColor(VdBlue);
        range.AddConditionalFormat().WhenIsTrue($"AND(ISNUMBER({first}),{first}>=0.35,{first}<0.5)").Font.SetFontColor(VdOrange);
        range.AddConditionalFormat().WhenIsTrue($"AND(ISNUMBER({first}),{first}<0.35)").Font.SetFontColor(VdRed);
    }

    /// <summary>Fixed widths, since merged titles and notes would stretch fitted ones; frozen headings; landscape, one page wide.</summary>
    private static void VdFinalize(IXLWorksheet ws, IReadOnlyList<double> widths, int freezeRows, int freezeCols)
    {
        for (int i = 0; i < widths.Count; i++)
        {
            ws.Column(i + 1).Width = widths[i];
        }

        ws.SheetView.Freeze(freezeRows, freezeCols);
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.FitToPages(1, 0);
        TsPrintMargins(ws);
        ApplyPrintHeaderFooter(ws);
    }
}
