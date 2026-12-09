using System.Globalization;
using ClosedXML.Excel;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

namespace ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;

/// <summary>
/// The tracker as a workbook, attached to the email and downloadable from the page: every figure the email
/// summarises, one row per outlet per day, and every vendor.
/// </summary>
/// <remarks>
/// Values, not formulas, so it reads the same in any spreadsheet and on a phone. Each sheet's header row is
/// frozen and filtered.
/// </remarks>
internal static class SalesTrackerWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const string Money = "#,##0.00;[Red]-#,##0.00";
    private const string Whole = "#,##0;[Red]-#,##0";
    private const string Percent = "0.0\"%\"";
    private const string Units = "#,##0.##";
    private const string DateFormat = "ddd d mmm yyyy";

    private static readonly XLColor HeaderFill = XLColor.FromHtml("#1D5F8A");
    private static readonly XLColor TotalFill = XLColor.FromHtml("#E8EEF2");
    private static readonly XLColor ClosedFill = XLColor.FromHtml("#F2F2F0");

    public static string FileName(SalesTrackerReport tracker) =>
        tracker.IsFinal
            ? $"sales-report-{tracker.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture)}.xlsx"
            : $"sales-tracker-{tracker.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.xlsx";

    public static byte[] Build(SalesTrackerReport tracker)
    {
        using var workbook = new XLWorkbook();
        workbook.Style.Font.FontName = "Calibri";
        workbook.Style.Font.FontSize = 11;

        Summary(workbook, tracker);
        Daily(workbook, tracker);
        DayByDay(workbook, tracker);
        Productivity(workbook, tracker);
        Vendors(workbook, tracker);
        ProductLines(workbook, tracker);
        Targets(workbook, tracker);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void Summary(XLWorkbook workbook, SalesTrackerReport tracker)
    {
        var sheet = workbook.Worksheets.Add("Summary");
        var title = tracker.IsFinal
            ? $"{tracker.Month.ToString("MMMM yyyy", CultureInfo.InvariantCulture)}: final"
            : $"{tracker.AsOf.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture)}: day {tracker.AsOf.Day} of {tracker.DaysInMonth}";
        sheet.Cell(1, 1).Value = $"Sales tracker — shops and vending — {title}";
        sheet.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(14);
        sheet.Cell(2, 1).Value = "US dollars with VAT, as the tills rang the sales up, before credit notes. Van sales are not included.";
        sheet.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#44525C");

        var columns = new (string Heading, string? Format)[]
        {
            ("Line", null), ("Outlet", null), ("Code", null), ("Share of target", Percent), ("Target before VAT", Money),
            ("Target with VAT", Money), ("Target days", null), ("Daily target", Money),
            ($"Target {Day(tracker)}", Money), ($"Sales {Day(tracker)}", Money), ("Variance", Money), ("Achieved", Percent),
            ("Target to date", Money), ("Sales to date", Money), ("Variance to date", Money), ("Achieved to date", Percent),
            ("Of the month", Percent), ("Still to sell", Money), ("Needed per trading day", Money), ("Month at this pace", Money),
            ("Trading days gone", null), ("Trading days in month", null)
        };

        var rows = new List<(object?[] Cells, bool IsTotal)>();
        foreach (var (outlets, total) in new[]
                 {
                     (tracker.Shops, tracker.ShopsTotal),
                     (tracker.Vending, tracker.VendingTotal),
                     (new List<SalesTrackerOutlet>(), tracker.GrandTotal)
                 })
        {
            rows.AddRange(outlets.Select(outlet => (SummaryCells(outlet), false)));
            rows.Add((SummaryCells(total), true));
        }

        Table(sheet, 4, columns, rows);
    }

    private static object?[] SummaryCells(SalesTrackerOutlet outlet) =>
    [
        Business(outlet.Business), outlet.Label, outlet.Code, outlet.ContributionPercent, outlet.TargetExclVat,
        outlet.TargetInclVat, outlet.TargetDays, outlet.DailyTarget,
        outlet.Day.Target, outlet.Day.Actual, outlet.Day.Variance, outlet.Day.AchievedPercent,
        outlet.MonthToDate.Target, outlet.MonthToDate.Actual, outlet.MonthToDate.Variance, outlet.MonthToDate.AchievedPercent,
        outlet.MonthAchievedPercent, outlet.RemainingTarget, outlet.RequiredPerTradingDay, outlet.ProjectedMonth,
        outlet.TradingDaysElapsed, outlet.TradingDaysInMonth
    ];

    private static void Daily(XLWorkbook workbook, SalesTrackerReport tracker)
    {
        var sheet = workbook.Worksheets.Add("Daily");
        var columns = new (string Heading, string? Format)[]
        {
            ("Date", DateFormat), ("Line", null), ("Outlet", null), ("Trading day", null), ("Target", Money), ("Sales", Money),
            ("Variance", Money), ("Target to date", Money), ("Sales to date", Money), ("Variance to date", Money), ("Achieved to date", Percent)
        };

        var outlets = tracker.Shops.Concat(tracker.Vending)
            .Select(outlet => (Outlet: outlet, IsTotal: false))
            .Concat(new[] { tracker.ShopsTotal, tracker.VendingTotal, tracker.GrandTotal }.Select(total => (Outlet: total, IsTotal: true)))
            .ToList();

        var rows = outlets
            .SelectMany(pair => pair.Outlet.Days.Select(day => (Cells: new object?[]
            {
                day.Date, Business(pair.Outlet.Business), pair.Outlet.Label,
                pair.IsTotal ? null : (pair.Outlet.HasTarget ? (day.IsTradingDay ? "Yes" : "No") : null),
                day.Target, day.Actual, day.Target is { } target ? day.Actual - target : null,
                day.CumulativeTarget, day.CumulativeActual, day.CumulativeVariance, day.CumulativePercent
            }, pair.IsTotal)))
            .ToList();

        Table(sheet, 1, columns, rows);
    }

    private static void DayByDay(XLWorkbook workbook, SalesTrackerReport tracker)
    {
        var sheet = workbook.Worksheets.Add("Day by day");
        var outlets = tracker.Shops.Concat(tracker.Vending).ToList();
        var columns = new List<(string Heading, string? Format)> { ("Date", DateFormat) };
        columns.AddRange(outlets.Select(outlet => (outlet.Label, (string?)Money)));
        columns.AddRange(
        [
            ("Shops", Money), ("Vending", Money), ("All", Money), ("All to date", Money), ("Target to date", Money), ("Achieved to date", Percent)
        ]);
        columns.AddRange(outlets.Select(outlet => ($"{outlet.Label} achieved to date", (string?)Percent)));

        var rows = new List<(object?[] Cells, bool IsTotal)>();
        for (var index = 0; index < tracker.GrandTotal.Days.Count; index++)
        {
            var total = tracker.GrandTotal.Days[index];
            var cells = new List<object?> { total.Date };
            cells.AddRange(outlets.Select(outlet => (object?)outlet.Days[index].Actual));
            cells.AddRange(
            [
                tracker.ShopsTotal.Days[index].Actual, tracker.VendingTotal.Days[index].Actual, total.Actual,
                total.CumulativeActual, total.CumulativeTarget, total.CumulativePercent
            ]);
            cells.AddRange(outlets.Select(outlet => (object?)outlet.Days[index].CumulativePercent));
            rows.Add((cells.ToArray(), false));
        }

        Table(sheet, 1, columns.ToArray(), rows);

        // A day an outlet does not trade, shaded, as in the email.
        for (var index = 0; index < tracker.GrandTotal.Days.Count; index++)
        {
            for (var column = 0; column < outlets.Count; column++)
            {
                if (outlets[column].HasTarget && !outlets[column].Days[index].IsTradingDay)
                {
                    sheet.Cell(index + 2, column + 2).Style.Fill.BackgroundColor = ClosedFill;
                }
            }
        }
    }

    private static void Productivity(XLWorkbook workbook, SalesTrackerReport tracker)
    {
        var sheet = workbook.Worksheets.Add("Vending productivity");
        var columns = new (string Heading, string? Format)[]
        {
            ("Centre", null), ("Code", null), ("Vendors on file", null), ($"Vendors paid in {Day(tracker)}", null), ($"Sales {Day(tracker)}", Money),
            ("Average each", Money), ("Needed each", Money), ("Vendor-days to date", null), ("Days traded", null),
            ("Average vendors a day", "0.0"), ("Sales to date", Money), ("Average vendor-day", Money),
            ("Target vendor-day", Money), ("Needed vendor-day from here", Money)
        };

        var rows = tracker.Productivity
            .Select(row => (Cells: new object?[]
            {
                row.Label, row.Code, row.ActiveVendors, row.VendorsOnDay, row.DaySales, row.AveragePerVendorOnDay, row.RequiredPerVendorOnDay,
                row.VendorDaysToDate, row.DaysTradedToDate, row.AverageVendorsPerDay, row.MonthToDate, row.AveragePerVendorDay,
                row.TargetPerVendorDay, row.RequiredPerVendorDay
            }, IsTotal: row.Code.Length == 0))
            .ToList();

        Table(sheet, 1, columns, rows);
    }

    private static void Vendors(XLWorkbook workbook, SalesTrackerReport tracker)
    {
        var sheet = workbook.Worksheets.Add("Vendors");
        var columns = new (string Heading, string? Format)[]
        {
            ("Centre", null), ("Vendor code", null), ("Vendor", null), ("Days paid in", null), ("Sales to date", Money),
            ("Average day", Money), ($"Sales {Day(tracker)}", Money)
        };

        var rows = tracker.Productivity
            .Where(row => row.Code.Length > 0)
            .SelectMany(row => row.Vendors.Select(vendor => (Cells: new object?[]
            {
                row.Label, vendor.Code, vendor.Name, vendor.DaysTraded, vendor.MonthToDate, vendor.AveragePerDay, vendor.DaySales
            }, IsTotal: false)))
            .ToList();

        Table(sheet, 1, columns, rows);
    }

    private static void ProductLines(XLWorkbook workbook, SalesTrackerReport tracker)
    {
        var lines = tracker.ProductLines;
        var sheet = workbook.Worksheets.Add("Shamiso");
        var columns = new List<(string Heading, string? Format)> { ("Line", null), ("Outlet", null) };
        foreach (var product in lines.Products)
        {
            columns.Add(($"{product.Name} {Day(tracker)}", Units));
            columns.Add(($"{product.Name} to date", Units));
            columns.Add(($"{product.Name} value to date before VAT", Money));
        }

        columns.AddRange([("All units " + Day(tracker), Units), ("All units to date", Units), ("Value to date before VAT", Money)]);

        var rows = lines.Outlets.Append(lines.Total)
            .Select(outlet =>
            {
                var cells = new List<object?> { Business(outlet.Business), outlet.Label };
                foreach (var cell in outlet.Cells)
                {
                    cells.AddRange([cell.DayUnits, cell.MonthUnits, cell.MonthValueExclVat]);
                }

                cells.AddRange([outlet.DayUnits, outlet.MonthUnits, outlet.MonthValueExclVat]);
                return (Cells: cells.ToArray(), IsTotal: outlet.Code.Length == 0);
            })
            .ToList();

        Table(sheet, 1, columns.ToArray(), rows);
    }

    private static void Targets(XLWorkbook workbook, SalesTrackerReport tracker)
    {
        var sheet = workbook.Worksheets.Add("Targets");
        var columns = new (string Heading, string? Format)[]
        {
            ("Line", null), ("Outlet", null), ("Code", null), ("Contribution", Percent), ("Target excl. VAT", Money),
            ("Target incl. VAT", Money), ("Target days", null), ("Daily target incl. VAT", Money)
        };

        var rows = new List<(object?[] Cells, bool IsTotal)>();
        foreach (var (outlets, total) in new[] { (tracker.Shops, tracker.ShopsTotal), (tracker.Vending, tracker.VendingTotal) })
        {
            rows.AddRange(outlets.Where(outlet => outlet.HasTarget).Select(outlet => (TargetCells(outlet), false)));
            rows.Add((TargetCells(total), true));
        }

        rows.Add((TargetCells(tracker.GrandTotal), true));
        Table(sheet, 1, columns, rows);
    }

    private static object?[] TargetCells(SalesTrackerOutlet outlet) =>
    [
        Business(outlet.Business), outlet.Label, outlet.Code, outlet.ContributionPercent, outlet.TargetExclVat,
        outlet.TargetInclVat, outlet.TargetDays, outlet.DailyTarget
    ];

    // ── Helpers ────────────────────────────────────────────────────────────────────────────

    private static void Table(IXLWorksheet sheet, int headerRow, (string Heading, string? Format)[] columns, List<(object?[] Cells, bool IsTotal)> rows)
    {
        for (var column = 0; column < columns.Length; column++)
        {
            sheet.Cell(headerRow, column + 1).Value = columns[column].Heading;
        }

        var header = sheet.Range(headerRow, 1, headerRow, columns.Length);
        header.Style.Font.SetBold().Font.SetFontColor(XLColor.White).Fill.SetBackgroundColor(HeaderFill);
        header.Style.Alignment.WrapText = true;
        header.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;

        var row = headerRow;
        foreach (var (cells, isTotal) in rows)
        {
            row++;
            for (var column = 0; column < columns.Length && column < cells.Length; column++)
            {
                var cell = sheet.Cell(row, column + 1);
                cell.Value = cells[column] switch
                {
                    null => Blank.Value,
                    DateTime date => date,
                    decimal number => number,
                    int number => number,
                    string text => text,
                    var other => other.ToString()
                };

                if (columns[column].Format is { } format)
                {
                    cell.Style.NumberFormat.Format = format;
                }
            }

            if (isTotal)
            {
                var total = sheet.Range(row, 1, row, columns.Length);
                total.Style.Font.Bold = true;
                total.Style.Fill.BackgroundColor = TotalFill;
            }
        }

        if (row > headerRow)
        {
            sheet.Range(headerRow, 1, row, columns.Length).SetAutoFilter();
        }

        sheet.SheetView.FreezeRows(headerRow);
        sheet.Columns(1, columns.Length).Width = 14;
        sheet.Column(1).Width = 18;
        if (columns.Length > 1 && columns[1].Format is null)
        {
            sheet.Column(2).Width = 30;
        }

        sheet.Row(headerRow).Height = 45;
    }

    private static string Business(string business) => business switch
    {
        "shops" => "Shops",
        "vending" => "Vending",
        _ => "All"
    };

    private static string Day(SalesTrackerReport tracker) => tracker.AsOf.ToString("d MMM", CultureInfo.InvariantCulture);
}
