using System.Globalization;
using ClosedXML.Excel;
using ShopInventory.Common.Sales;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;
using ShopInventory.Services;

namespace ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;

/// <summary>
/// The tracker as a workbook, attached to the email and downloadable from the page: every figure the email
/// summarises, every outlet's day, each vending centre's vendors day by day, and every vendor's days.
/// </summary>
/// <remarks>
/// <para>
/// In the email's colours, laid out as the van daily report's workbook is: a title bar and a line on what
/// the sheet holds, column groups over the headings, shops and vending under bands of their own with their
/// totals, thin rules rather than gridlines, and each achieved percentage coloured as the email colours it.
/// The Summary opens with the email's headline figures as tiles. Every sheet prints landscape, one page wide.
/// </para>
/// <para>
/// Sheets: Summary, Day by day, Vendor Productivity (each centre and each of its days against its target
/// vendor-day), Vendors (each centre on its own, days sold against the five days a week a vendor works),
/// Shamiso (the shops' units against the month's units target), Top products (the few products that sell
/// four in five of the units) and Targets.
/// </para>
/// <para>
/// Values, not formulas, so it reads the same in any spreadsheet and on a phone.
/// </para>
/// </remarks>
internal static class SalesTrackerWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const string Font = "Aptos";

    // Amounts are US dollars with VAT unless a heading says otherwise.
    private const string Money = "#,##0.00;-#,##0.00";
    private const string MoneyOrDash = "#,##0.00;-#,##0.00;\"–\"";
    private const string Signed = "+#,##0.00;-#,##0.00;0.00";
    private const string SignedUnits = "+#,##0;-#,##0;0";
    private const string WholeOrDash = "#,##0;-#,##0;\"–\"";
    private const string TileMoney = "$#,##0";
    private const string TileSigned = "+$#,##0;-$#,##0;$0";
    private const string Percent = "0.0\"%\"";
    private const string Count = "#,##0";
    private const string CountOrDash = "#,##0;-#,##0;\"–\"";
    private const string Fraction = "#,##0.0#";
    private const string OneDecimal = "0.0";
    private const string DayFormat = "ddd d mmm";

    // The email's palette.
    private static readonly XLColor Accent = XLColor.FromHtml("#1D5F8A");
    private static readonly XLColor AccentDeep = XLColor.FromHtml("#164866");
    private static readonly XLColor HeaderRule = XLColor.FromHtml("#4F86AB");
    private static readonly XLColor StampInk = XLColor.FromHtml("#CFE0EC");
    private static readonly XLColor Ink = XLColor.FromHtml("#0F1A22");
    private static readonly XLColor Muted = XLColor.FromHtml("#44525C");
    private static readonly XLColor Faint = XLColor.FromHtml("#7A8790");
    private static readonly XLColor Rule = XLColor.FromHtml("#DDE4E8");
    private static readonly XLColor StrongRule = XLColor.FromHtml("#B4C2CC");
    private static readonly XLColor Tile = XLColor.FromHtml("#F3F6F8");
    private static readonly XLColor TotalFill = XLColor.FromHtml("#E8EEF2");
    private static readonly XLColor GrandFill = XLColor.FromHtml("#D5E3EE");
    private static readonly XLColor ClosedFill = XLColor.FromHtml("#ECECE7");
    private static readonly XLColor Up = XLColor.FromHtml("#1E7A3C");
    private static readonly XLColor Down = XLColor.FromHtml("#C03131");
    private static readonly XLColor Amber = XLColor.FromHtml("#B26F00");

    // The bars behind a top product's share.
    private static readonly XLColor ShareBar = XLColor.FromHtml("#C9DCEB");

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string FileName(SalesTrackerReport tracker) =>
        tracker.IsFinal
            ? $"sales-report-{tracker.Month.ToString("yyyy-MM", Invariant)}.xlsx"
            : $"sales-tracker-{tracker.AsOf.ToString("yyyy-MM-dd", Invariant)}.xlsx";

    public static byte[] Build(SalesTrackerReport tracker)
    {
        using var workbook = new XLWorkbook();
        workbook.Style.Font.FontName = Font;
        workbook.Style.Font.FontSize = 10;

        var labels = Labels.Of(tracker);
        Summary(workbook, tracker, labels);
        DayByDay(workbook, tracker, labels);
        Productivity(workbook, tracker, labels);
        Vendors(workbook, tracker, labels);
        ProductLines(workbook, tracker, labels);
        TopProducts(workbook, tracker, labels);
        Targets(workbook, tracker, labels);

        workbook.Worksheet(1).SetTabActive();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    /// <summary>How the sheets name the day, the month and the moment the figures were read.</summary>
    private sealed record Labels(string DayShort, string DayLong, string Month, string MonthOnly, string Period, string Stamp)
    {
        public static Labels Of(SalesTrackerReport tracker)
        {
            var month = tracker.Month.ToString("MMMM yyyy", Invariant);
            var dayShort = tracker.AsOf.ToString("ddd d MMM", Invariant);
            return new Labels(
                dayShort,
                tracker.AsOf.ToString("dddd d MMMM yyyy", Invariant),
                month,
                tracker.Month.ToString("MMMM", Invariant),
                tracker.IsFinal ? $"{month}, final" : $"{month} to {dayShort}",
                $"Generated {AuditService.ToCAT(tracker.GeneratedAtUtc).ToString("d MMM yyyy, HH:mm", Invariant)} CAT");
        }
    }

    // ── Summary ────────────────────────────────────────────────────────────────────────────

    private static void Summary(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        // A Outlet · B Code · C–E Month target · F–I the day · J–M Month to date · N–R The month.
        const int lastCol = 18;
        const int groupRow = 8;
        const int headerRow = 9;

        var sheet = NewSheet(workbook, "Summary");
        Widths(sheet, 30, 10, 13, 7, 11, 12, 12, 12, 10, 13, 13, 13, 10, 9, 10, 13, 12, 13);

        TitleBar(sheet, lastCol, tracker.IsFinal
            ? $"MONTHLY SALES REPORT · SHOPS AND VENDING · {labels.Month.ToUpperInvariant()} · FINAL"
            : $"SALES TRACKER · SHOPS AND VENDING · {labels.DayLong.ToUpperInvariant()}", labels.Stamp);

        Note(sheet, 2, lastCol,
            (tracker.IsFinal ? $"All {tracker.DaysInMonth} days" : $"Day {tracker.AsOf.Day} of {tracker.DaysInMonth}")
            + $" against {labels.Month}'s targets · US dollars with VAT, as the tills rang the sales up, before credit notes · van sales are not included."
            + (tracker.HasTargets ? string.Empty : $" No targets are set for {labels.Month}, so the sales stand alone: set them under Reports → Sales Tracker."));
        sheet.Row(3).Height = 6;

        Caption(sheet, 4, lastCol, tracker.IsFinal
            ? $"{labels.Month.ToUpperInvariant()} · THE WHOLE MONTH"
            : $"{labels.DayLong.ToUpperInvariant()} · AND THE MONTH SO FAR");
        HeadlineTiles(sheet, 5, tracker, labels);
        sheet.Row(7).Height = 12;

        Groups(sheet, groupRow, lastCol, (3, 5, "Month target"), (6, 9, labels.DayShort), (10, 13, "Month to date"), (14, 18, "The month"));
        Headings(sheet, headerRow, leftThrough: 2, groupStarts: [3, 6, 10, 14],
            "Outlet", "Code", "Target", "Days", "Per day", "Target", "Sales", "Variance", "Achieved",
            "Target", "Sales", "Variance", "Achieved", "Days gone", "Of target", "Still to sell", "Needed a day", "At this pace");

        var row = headerRow + 1;
        var figures = new List<int>();
        foreach (var (title, outlets, total) in new[] { ("Shops", tracker.Shops, tracker.ShopsTotal), ("Vending", tracker.Vending, tracker.VendingTotal) })
        {
            Section(sheet, row++, lastCol, title);
            foreach (var outlet in outlets)
            {
                figures.Add(row);
                SummaryRow(sheet, row++, lastCol, outlet, Band.None);
            }

            figures.Add(row);
            SummaryRow(sheet, row++, lastCol, total, Band.Total);
            Spacer(sheet, row++);
        }

        figures.Add(row);
        SummaryRow(sheet, row, lastCol, tracker.GrandTotal, Band.Grand);
        GroupRules(sheet, figures, 3, 6, 10, 14);

        row += 2;
        row = Footnote(sheet, row, lastCol,
            "Achieved is green at 100% or more, amber from 90% and red below. A day's target is the month's target spread over the days the outlet "
            + "trades: every day for an outlet on the month's full count, Monday to Saturday without Christmas Day and New Year's Day for one on fewer days. "
            + "\"closed\" is a day the outlet does not trade.");
        row = Footnote(sheet, row, lastCol,
            "Needed a day is what is still to sell over the trading days left. At this pace is where the month ends if the days left sell as the days gone did; "
            + "it is green when that beats the target.");
        if (tracker.OtherCurrencies.Count > 0)
        {
            Footnote(sheet, row, lastCol, "Not in the dollar figures — takings in other currencies this month: "
                + string.Join("; ", tracker.OtherCurrencies.Select(amount => $"{amount.Label} {amount.Currency} {amount.Amount.ToString("N2", Invariant)}")) + ".");
        }

        Print(sheet, groupRow, headerRow);
    }

    private static void HeadlineTiles(IXLWorksheet sheet, int row, SalesTrackerReport tracker, Labels labels)
    {
        var total = tracker.GrandTotal;
        if (tracker.IsFinal)
        {
            Tiles(sheet, row,
                (cell => Put(cell, total.MonthToDate.Actual, TileMoney), $"{labels.MonthOnly} sales", null),
                (cell => Put(cell, total.TargetInclVat, TileMoney), "Target", null),
                (cell => Put(cell, total.MonthAchievedPercent, Percent), "Achieved", total.MonthAchievedPercent),
                (cell => Put(cell, total.MonthToDate.Variance, TileSigned), "On target", null),
                (cell => Put(cell, tracker.ShopsTotal.MonthAchievedPercent, Percent), "Shops achieved", tracker.ShopsTotal.MonthAchievedPercent),
                (cell => Put(cell, tracker.VendingTotal.MonthAchievedPercent, Percent), "Vending achieved", tracker.VendingTotal.MonthAchievedPercent));
            return;
        }

        Tiles(sheet, row,
            (cell => Put(cell, total.Day.Actual, TileMoney), $"Sales {labels.DayShort}", null),
            (cell => Put(cell, total.Day.AchievedPercent, Percent),
                total.Day.Target is { } dayTarget ? $"of {Usd(dayTarget)} day target" : "no target set", total.Day.AchievedPercent),
            (cell => Put(cell, total.MonthToDate.Actual, TileMoney), "Sales to date", null),
            (cell => Put(cell, total.MonthToDate.AchievedPercent, Percent),
                total.MonthToDate.Target is { } toDate ? $"of {Usd(toDate)} target to date" : "no target set", total.MonthToDate.AchievedPercent),
            (cell => Put(cell, total.MonthAchievedPercent, Percent),
                total.TargetInclVat is { } target ? $"of {labels.MonthOnly}'s {Usd(target)}" : "no target set", null),
            (cell =>
            {
                if (total.RequiredPerTradingDay is { } needed)
                {
                    Put(cell, needed, TileMoney);
                }
                else
                {
                    cell.Value = total.HasTarget && total.RemainingTarget == 0m ? "Made" : "—";
                }
            }, "Needed a trading day", null));
    }

    private static void SummaryRow(IXLWorksheet sheet, int row, int lastCol, SalesTrackerOutlet outlet, Band band)
    {
        Row(sheet, row, lastCol, leftThrough: 2, band);
        Label(sheet.Cell(row, 1), outlet.Label, band);
        Faded(sheet.Cell(row, 2), outlet.Code);

        Put(sheet.Cell(row, 3), outlet.TargetInclVat, Money);
        Put(sheet.Cell(row, 4), outlet.TargetDays);
        Put(sheet.Cell(row, 5), outlet.DailyTarget, Money);

        Put(sheet.Cell(row, 6), outlet.Day.Target, MoneyOrDash);
        Put(sheet.Cell(row, 7), outlet.Day.Actual, Money);
        if (outlet.HasTarget && outlet.Day.Target == 0m)
        {
            // A day the outlet does not trade: no target to fall short of.
            if (outlet.Day.Actual != 0m)
            {
                PutVariance(sheet.Cell(row, 8), outlet.Day.Variance);
            }

            Faded(sheet.Cell(row, 9), "closed");
        }
        else
        {
            PutVariance(sheet.Cell(row, 8), outlet.Day.Variance);
            PutAchieved(sheet.Cell(row, 9), outlet.Day.AchievedPercent);
        }

        Put(sheet.Cell(row, 10), outlet.MonthToDate.Target, Money);
        Put(sheet.Cell(row, 11), outlet.MonthToDate.Actual, Money);
        PutVariance(sheet.Cell(row, 12), outlet.MonthToDate.Variance);
        PutAchieved(sheet.Cell(row, 13), outlet.MonthToDate.AchievedPercent);

        Put(sheet.Cell(row, 14), outlet.TradingDaysElapsed);
        Put(sheet.Cell(row, 15), outlet.MonthAchievedPercent, Percent);
        Put(sheet.Cell(row, 16), outlet.RemainingTarget, Money);
        if (outlet.RequiredPerTradingDay is { } needed)
        {
            Put(sheet.Cell(row, 17), needed, Money);
        }
        else if (outlet.HasTarget && outlet.RemainingTarget == 0m)
        {
            sheet.Cell(row, 17).Value = "made";
            sheet.Cell(row, 17).Style.Font.FontColor = Up;
        }

        Put(sheet.Cell(row, 18), outlet.ProjectedMonth, Money);
        if (outlet.ProjectedMonth is { } pace && outlet.TargetInclVat is > 0m and var target)
        {
            sheet.Cell(row, 18).Style.Font.FontColor = pace >= target ? Up : Down;
        }
    }

    // ── Day by day ─────────────────────────────────────────────────────────────────────────

    private static void DayByDay(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        var outlets = tracker.Shops.Concat(tracker.Vending).ToList();
        var count = outlets.Count;
        var businessCol = count + 2;           // Shops, Vending, All
        var toDateCol = count + 5;             // Sales, Target, Achieved
        var percentCol = count + 8;            // each outlet's achieved to date
        var lastCol = count * 2 + 7;
        const int groupRow = 4;
        const int headerRow = 5;

        var sheet = NewSheet(workbook, "Day by day");
        sheet.Column(1).Width = 12;
        sheet.Columns(2, businessCol + 2).Width = 11;
        sheet.Column(toDateCol).Width = 12;
        sheet.Column(toDateCol + 1).Width = 12;
        sheet.Column(toDateCol + 2).Width = 10;
        if (count > 0)
        {
            sheet.Columns(percentCol, lastCol).Width = 11;
        }

        TitleBar(sheet, lastCol, $"DAY BY DAY · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, "Each outlet's sales on each day in whole dollars, then all outlets' running total against target, then each outlet's sales "
            + "to date as a share of its target to date. A shaded cell is a day the outlet does not trade.");
        sheet.Row(3).Height = 6;

        // With no targets and nothing sold, as on a 1st the shops are shut, there are no outlets and so no
        // columns for what each has achieved: a group over none would run back over the one before it.
        List<(int From, int To, string Text)> groups = [(2, businessCol + 2, "Sales on the day"), (toDateCol, toDateCol + 2, "All outlets to date")];
        if (count > 0)
        {
            groups.Add((percentCol, lastCol, "Achieved to date"));
        }

        int[] groupStarts = [.. groups.Select(group => group.From)];
        Groups(sheet, groupRow, lastCol, [.. groups]);
        var headings = new List<string> { "Date" };
        headings.AddRange(outlets.Select(SalesTrackerEmailBody.Short));
        headings.AddRange(["Shops", "Vending", "All", "Sales", "Target", "Achieved"]);
        headings.AddRange(outlets.Select(SalesTrackerEmailBody.Short));
        Headings(sheet, headerRow, leftThrough: 1, groupStarts: [.. groupStarts, businessCol], [.. headings]);
        sheet.Row(headerRow).Height = 28;

        var row = headerRow;
        for (var index = 0; index < tracker.GrandTotal.Days.Count; index++)
        {
            row++;
            var total = tracker.GrandTotal.Days[index];
            Row(sheet, row, lastCol, leftThrough: 1, Band.None);
            var date = sheet.Cell(row, 1);
            date.Value = total.Date;
            date.Style.NumberFormat.Format = DayFormat;

            for (var column = 0; column < count; column++)
            {
                var day = outlets[column].Days[index];
                var cell = sheet.Cell(row, column + 2);
                Put(cell, day.Actual, WholeOrDash);
                if (outlets[column].HasTarget && !day.IsTradingDay)
                {
                    cell.Style.Fill.BackgroundColor = ClosedFill;
                    cell.Style.Font.FontColor = Faint;
                }

                PutAchieved(sheet.Cell(row, percentCol + column), day.CumulativePercent);
            }

            Put(sheet.Cell(row, businessCol), tracker.ShopsTotal.Days[index].Actual, WholeOrDash);
            Put(sheet.Cell(row, businessCol + 1), tracker.VendingTotal.Days[index].Actual, WholeOrDash);
            Put(sheet.Cell(row, businessCol + 2), total.Actual, WholeOrDash);
            sheet.Cell(row, businessCol + 2).Style.Font.Bold = true;
            Put(sheet.Cell(row, toDateCol), total.CumulativeActual, WholeOrDash);
            Put(sheet.Cell(row, toDateCol + 1), total.CumulativeTarget, WholeOrDash);
            PutAchieved(sheet.Cell(row, toDateCol + 2), total.CumulativePercent);
        }

        // The month so far, as the Summary has it.
        row++;
        Row(sheet, row, lastCol, leftThrough: 1, Band.Grand);
        sheet.Cell(row, 1).Value = tracker.IsFinal ? "Month" : "To date";
        for (var column = 0; column < count; column++)
        {
            Put(sheet.Cell(row, column + 2), outlets[column].MonthToDate.Actual, WholeOrDash);
            PutAchieved(sheet.Cell(row, percentCol + column), outlets[column].MonthToDate.AchievedPercent);
        }

        Put(sheet.Cell(row, businessCol), tracker.ShopsTotal.MonthToDate.Actual, WholeOrDash);
        Put(sheet.Cell(row, businessCol + 1), tracker.VendingTotal.MonthToDate.Actual, WholeOrDash);
        Put(sheet.Cell(row, businessCol + 2), tracker.GrandTotal.MonthToDate.Actual, WholeOrDash);
        Put(sheet.Cell(row, toDateCol), tracker.GrandTotal.MonthToDate.Actual, WholeOrDash);
        Put(sheet.Cell(row, toDateCol + 1), tracker.GrandTotal.MonthToDate.Target, WholeOrDash);
        PutAchieved(sheet.Cell(row, toDateCol + 2), tracker.GrandTotal.MonthToDate.AchievedPercent);

        GroupRules(sheet, Enumerable.Range(headerRow + 1, row - headerRow), [businessCol, .. groupStarts.Skip(1)]);
        sheet.SheetView.Freeze(headerRow, 1);
        Print(sheet, groupRow, headerRow);
    }

    // ── Vendor productivity ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Each centre's vendors against its target vendor-day: on the day and to date, then every day of the
    /// month so far for each centre, and for all vending, with its running average.
    /// </summary>
    private static void Productivity(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        // A Centre · B Code · C–E the centre and its target · F–I the day · J–O the month to date.
        const int lastCol = 15;
        const int groupRow = 4;
        const int headerRow = 5;

        var sheet = NewSheet(workbook, "Vendor Productivity");
        Widths(sheet, 28, 10, 10, 11, 12, 10, 10, 12, 12, 11, 10, 10, 13, 12, 12);
        TitleBar(sheet, lastCol, $"VENDOR PRODUCTIVITY · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        var all = tracker.Productivity.LastOrDefault(centre => centre.Code.Length == 0) ?? tracker.Productivity.FirstOrDefault();
        var workingDays = (tracker.DaysInMonth * SalesTrackerBuilder.VendorWorkingDaysPerWeek / 7m).ToString("0.#", Invariant);
        Note(sheet, 2, lastCol, "What each vendor sold on an average day, against the average day each vendor needs. "
            + "Vendors is how many vendors sold; invoices is the number of invoices done. A vendor-day is one vendor selling on one day. "
            + (all?.VendorCount is { } counted && all.TargetPerVendorMonth is { } each
                ? $"Every vendor has the same target: {labels.MonthOnly}'s vending target over the {counted.ToString("N0", Invariant)} vendors the centres have, "
                  + $"{Usd(each)} a month, so a centre's target is its vendors' added up. Target vendor-day is a vendor's month over the {workingDays} days "
                  + $"a vendor works in {labels.MonthOnly}, five of every seven."
                : "Target vendor-day is the centre's daily target over the vendors it averages a day; set each centre's vendors on the targets page "
                  + "to give every vendor the same target."));
        sheet.Row(3).Height = 6;

        var centres = tracker.Productivity;
        if (centres.Count == 0)
        {
            Footnote(sheet, headerRow, lastCol, "No vending centre has a target or sold this month.");
            Print(sheet, headerRow, headerRow);
            return;
        }

        Groups(sheet, groupRow, lastCol, (3, 5, "Vendors and target"), (6, 9, labels.DayShort), (10, 15, tracker.IsFinal ? "The month" : "Month to date"));
        Headings(sheet, headerRow, leftThrough: 2, groupStarts: [3, 6, 10],
            "Centre", "Code", "Vendors", "Vendor's month", "Target vendor-day", "Vendors", "Invoices", "Sales", "Average a vendor",
            "Vendor-days", "Invoices", "Vendors a day", "Sales", "Average vendor-day", "Needed from here");
        sheet.Row(headerRow).Height = 28;

        var row = headerRow;
        foreach (var centre in centres)
        {
            row++;
            var band = centre.Code.Length == 0 ? Band.Grand : Band.None;
            Row(sheet, row, lastCol, leftThrough: 2, band);
            Label(sheet.Cell(row, 1), centre.Label, band);
            Faded(sheet.Cell(row, 2), centre.Code);
            Put(sheet.Cell(row, 3), centre.VendorCount);
            Put(sheet.Cell(row, 4), centre.TargetPerVendorMonth, Money);
            Put(sheet.Cell(row, 5), centre.TargetPerVendorDay, Money);
            Put(sheet.Cell(row, 6), centre.VendorsOnDay);
            Put(sheet.Cell(row, 7), centre.InvoicesOnDay);
            Put(sheet.Cell(row, 8), centre.DaySales, Money);
            PutAgainst(sheet.Cell(row, 9), centre.AveragePerVendorOnDay, centre.TargetPerVendorDay);
            Put(sheet.Cell(row, 10), centre.VendorDaysToDate);
            Put(sheet.Cell(row, 11), centre.InvoicesToDate);
            Put(sheet.Cell(row, 12), centre.AverageVendorsPerDay, OneDecimal);
            Put(sheet.Cell(row, 13), centre.MonthToDate, Money);
            PutAgainst(sheet.Cell(row, 14), centre.AveragePerVendorDay, centre.TargetPerVendorDay);
            Put(sheet.Cell(row, 15), tracker.IsFinal ? null : centre.RequiredPerVendorDay, Money);
        }

        GroupRules(sheet, Enumerable.Range(headerRow + 1, row - headerRow), 3, 6, 10);
        row += 2;
        row = Footnote(sheet, row, lastCol,
            "An average is green when it is at least the target vendor-day, amber from 90% of it and red below. Needed from here is what each vendor "
            + "still needs to sell on each day worked to make the centre's target. Each centre's days follow: a vendor's average on each day, and to the end of it.");

        foreach (var centre in centres)
        {
            row = VendingDaysBlock(sheet, row + 1, centre, labels, tracker.IsFinal);
        }

        Print(sheet, groupRow, headerRow);
    }

    /// <summary>One centre's days: its name and target vendor-day, then each day against it. Returns the row after it.</summary>
    private static int VendingDaysBlock(IXLWorksheet sheet, int row, SalesTrackerVendingProductivity centre, Labels labels, bool isFinal)
    {
        const int lastCol = 11;
        var head = sheet.Range(row, 1, row, lastCol);
        head.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        head.Style.Border.BottomBorderColor = StrongRule;
        head.Style.Alignment.Vertical = XLAlignmentVerticalValues.Bottom;
        sheet.Row(row).Height = 22;
        var title = sheet.Cell(row, 1).CreateRichText();
        title.AddText(centre.Label).SetBold().SetFontSize(10.5).SetFontColor(Ink);
        title.AddText(centre.TargetPerVendorDay is { } target
                ? $"   {(centre.Code.Length > 0 ? $"{centre.Code} · " : "every centre together · ")}target {Usd(target)} a vendor-day"
                : $"   {(centre.Code.Length > 0 ? $"{centre.Code} · " : string.Empty)}no target set")
            .SetFontSize(9).SetFontColor(Faint);
        row++;

        Groups(sheet, row, lastCol, (2, 7, "On the day"), (8, 11, isFinal ? "The month" : "To date"));
        row++;
        Headings(sheet, row, leftThrough: 1, groupStarts: [2, 8],
            "Date", "Vendors", "Invoices", "Sales", "Average a vendor", "Target vendor-day", "Achieved",
            "Vendor-days", "Sales", "Average vendor-day", "Achieved");
        sheet.Row(row).Height = 28;

        var first = row + 1;
        foreach (var day in centre.Days)
        {
            row++;
            Row(sheet, row, lastCol, leftThrough: 1, Band.None);
            var date = sheet.Cell(row, 1);
            date.Value = day.Date;
            date.Style.NumberFormat.Format = DayFormat;
            date.Style.Alignment.Indent = 1;
            Put(sheet.Cell(row, 2), day.Vendors, CountOrDash);
            Put(sheet.Cell(row, 3), day.Invoices, CountOrDash);
            PutFaintZero(sheet.Cell(row, 4), day.Sales);
            Put(sheet.Cell(row, 5), day.AveragePerVendor, Money);
            Put(sheet.Cell(row, 6), centre.TargetPerVendorDay, Money);
            sheet.Cell(row, 6).Style.Font.FontColor = Faint;
            PutAchieved(sheet.Cell(row, 7), Against(day.AveragePerVendor, centre.TargetPerVendorDay));
            Put(sheet.Cell(row, 8), day.VendorDaysToDate, CountOrDash);
            Put(sheet.Cell(row, 9), day.SalesToDate, Money);
            Put(sheet.Cell(row, 10), day.AverageToDate, Money);
            PutAchieved(sheet.Cell(row, 11), Against(day.AverageToDate, centre.TargetPerVendorDay));
            if (day.Vendors == 0)
            {
                sheet.Range(row, 2, row, 7).Style.Font.FontColor = Faint;
            }
        }

        GroupRules(sheet, Enumerable.Range(first, row - first + 1), 8);
        sheet.Row(row + 1).Height = 10;
        return row + 2;
    }

    // ── Vendors ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every vendor, each centre on its own under its band: the days sold against the days the vendor should
    /// have sold by now, then the day's sales, the month's and the average day.
    /// </summary>
    private static void Vendors(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        // A Code · B Vendor · C–E days · F–I sales.
        const int lastCol = 9;
        const int groupRow = 4;
        const int headerRow = 5;

        var sheet = NewSheet(workbook, "Vendors");
        Widths(sheet, 12, 32, 11, 11, 11, 13, 13, 14, 13);
        TitleBar(sheet, lastCol, $"VENDORS · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        var centres = tracker.Productivity.Where(centre => centre.Code.Length > 0).ToList();
        var targetDays = centres.Count > 0 ? centres[0].VendorTargetDays : SalesTrackerBuilder.VendorTargetDays(tracker.AsOf);
        Note(sheet, 2, lastCol, $"Every vendor who sold this month, each centre on its own, best month first. A vendor works at least "
            + $"{SalesTrackerBuilder.VendorWorkingDaysPerWeek} days a week with two days off, so by {labels.DayShort} each should have sold on {targetDays} "
            + $"of the {tracker.AsOf.Day} days: five of every seven, rounded down. Days missed is how far short of that a vendor is; a vendor who started "
            + "after the 1st is counted from the 1st. Target to date is the target vendor-day over the target days; sales to date are green at it or above, "
            + "amber from 90% and red below.");
        sheet.Row(3).Height = 6;

        Groups(sheet, groupRow, lastCol, (3, 5, $"Days to {labels.DayShort}"), (6, 9, "Sales"));
        Headings(sheet, headerRow, leftThrough: 2, groupStarts: [3, 6],
            "Code", "Vendor", "Target days", "Days sold", "Days missed", labels.DayShort, "Target to date", tracker.IsFinal ? "The month" : "To date", "Average a day");
        sheet.Row(headerRow).Height = 28;

        var row = headerRow + 1;
        var figures = new List<int>();
        foreach (var centre in centres)
        {
            Section(sheet, row++, lastCol, $"{centre.Label} · {centre.Code}"
                + (centre.VendorTargetToDate is { } due ? $" · target {Usd(due)} a vendor to date" : string.Empty));
            if (centre.Vendors.Count == 0)
            {
                Row(sheet, row, lastCol, leftThrough: 2, Band.None);
                Faded(sheet.Cell(row++, 2), "No vendor has sold this month");
                Spacer(sheet, row++);
                continue;
            }

            foreach (var vendor in centre.Vendors)
            {
                figures.Add(row);
                Row(sheet, row, lastCol, leftThrough: 2, Band.None);
                var code = sheet.Cell(row, 1);
                Faded(code, vendor.Code);
                code.Style.Alignment.Indent = 1;
                sheet.Cell(row, 2).Value = vendor.Name;
                PutDays(sheet, row, targetDays, vendor.DaysTraded);
                PutFaintZero(sheet.Cell(row, 6), vendor.DaySales);
                Put(sheet.Cell(row, 7), centre.VendorTargetToDate, Money);
                sheet.Cell(row, 7).Style.Font.FontColor = Faint;
                PutFaintZero(sheet.Cell(row, 8), vendor.MonthToDate);
                if (centre.VendorTargetToDate is > 0m and var vendorDue)
                {
                    sheet.Cell(row, 8).Style.Font.FontColor = Tone(vendor.MonthToDate / vendorDue * 100m);
                }

                Put(sheet.Cell(row, 9), vendor.DaysTraded > 0 ? vendor.AveragePerDay : null, Money);
                row++;
            }

            figures.Add(row);
            Row(sheet, row, lastCol, leftThrough: 2, Band.Total);
            var count = centre.Vendors.Count;
            sheet.Cell(row, 2).Value = count == 1 ? "1 vendor" : $"{count.ToString("N0", Invariant)} vendors";
            var daysSold = centre.Vendors.Sum(vendor => vendor.DaysTraded);
            var missed = centre.Vendors.Sum(vendor => Math.Max(0, targetDays - vendor.DaysTraded));
            Put(sheet.Cell(row, 3), targetDays * count);
            Put(sheet.Cell(row, 4), daysSold);
            Put(sheet.Cell(row, 5), missed, CountOrDash);
            if (missed > 0)
            {
                sheet.Cell(row, 5).Style.Font.FontColor = Down;
            }

            var monthSales = centre.Vendors.Sum(vendor => vendor.MonthToDate);
            Put(sheet.Cell(row, 6), centre.Vendors.Sum(vendor => vendor.DaySales), Money);
            Put(sheet.Cell(row, 7), centre.VendorTargetToDate * count, Money);
            Put(sheet.Cell(row, 8), monthSales, Money);
            Put(sheet.Cell(row, 9), daysSold > 0 ? decimal.Round(monthSales / daysSold, 2) : null, Money);
            row++;
            Spacer(sheet, row++);
        }

        if (centres.Count == 0)
        {
            Footnote(sheet, row + 1, lastCol, "No vending centre has a target or sold this month.");
        }
        else
        {
            GroupRules(sheet, figures, 3, 6);
        }

        sheet.SheetView.FreezeRows(headerRow);
        Print(sheet, groupRow, headerRow);
    }

    /// <summary>A vendor's target days, days sold, and days missed in red, or a faint dash for none.</summary>
    private static void PutDays(IXLWorksheet sheet, int row, int targetDays, int daysSold)
    {
        Put(sheet.Cell(row, 3), targetDays);
        sheet.Cell(row, 3).Style.Font.FontColor = Faint;
        Put(sheet.Cell(row, 4), daysSold, CountOrDash);
        var missed = Math.Max(0, targetDays - daysSold);
        var cell = sheet.Cell(row, 5);
        Put(cell, missed, CountOrDash);
        cell.Style.Font.FontColor = missed > 0 ? Down : Faint;
        if (missed > 0)
        {
            cell.Style.Font.Bold = true;
        }
    }

    // ── The new Shamiso flavours ───────────────────────────────────────────────────────────

    /// <summary>
    /// The followed products at the shops: each shop's units of each flavour, on the day and to date, then
    /// every flavour at every shop together each day against the month's units target, and to date.
    /// </summary>
    private static void ProductLines(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        var lines = tracker.ProductLines;
        var count = lines.Products.Count;
        var tableCol = 1 + (count + 1) * 3 + 1;
        var lastCol = Math.Max(tableCol, 9);
        const int groupRow = 4;
        const int headerRow = 5;

        var sheet = NewSheet(workbook, "Shamiso");
        sheet.Column(1).Width = 28;
        sheet.Columns(2, lastCol).Width = 11;

        var (prefix, names) = SalesTrackerEmailBody.ShortNames(lines.Products.Select(product => product.Name).ToList());
        TitleBar(sheet, lastCol, $"{lines.Name.ToUpperInvariant()} · SHOPS · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, $"Units{(prefix.Length > 0 ? $" of {prefix}" : string.Empty)} sold at every shop"
            + (tracker.IsFinal ? " on the month's last day and over the month" : $" on {labels.DayShort} and over the month so far")
            + ", against each shop's target for each flavour spread evenly over the month's days; then every flavour at every shop together each day "
            + (lines.MonthUnitsTarget is { } target
                ? $"against {labels.MonthOnly}'s {target.ToString("#,##0.##", Invariant)} units. To date is green at its target or above, amber from 90% and red below."
                : "against its target, once one is set."));
        sheet.Row(3).Height = 6;

        var groups = names.Select((name, index) => (2 + index * 3, 4 + index * 3, name)).ToList();
        groups.Add((2 + count * 3, tableCol, count == 1 ? "All" : "All flavours"));
        Groups(sheet, groupRow, tableCol, [.. groups]);

        var headings = new List<string> { "Shop" };
        for (var group = 0; group <= count; group++)
        {
            headings.AddRange([labels.DayShort, tracker.IsFinal ? "Month" : "To date", "Target to date"]);
        }

        headings.Add("Achieved");

        var starts = groups.Select(group => group.Item1).ToArray();
        Headings(sheet, headerRow, leftThrough: 1, groupStarts: starts, [.. headings]);
        sheet.Row(headerRow).Height = 28;

        var row = headerRow + 1;
        var figures = new List<int>();
        foreach (var outlet in lines.Outlets.Where(outlet => outlet.Business == SaleBusinesses.Shops))
        {
            figures.Add(row);
            ProductRow(sheet, row++, tableCol, outlet, Band.None);
        }

        figures.Add(row);
        ProductRow(sheet, row, tableCol, lines.ShopsTotal, Band.Grand);
        GroupRules(sheet, figures, starts);

        // Every flavour at every shop together, each day against the target.
        row += 2;
        Caption(sheet, row++, lastCol, $"TARGET AGAINST SOLD · EVERY FLAVOUR AT EVERY SHOP · {labels.Period.ToUpperInvariant()}");
        sheet.Row(row - 1).Height = 22;
        Groups(sheet, row++, 9, (2, 5, "On the day"), (6, 9, tracker.IsFinal ? "The month" : "To date"));
        Headings(sheet, row, leftThrough: 1, groupStarts: [2, 6],
            "Date", "Target", "Sold", "Variance", "Achieved", "Target", "Sold", "Variance", "Achieved");
        var unitsHeader = row;

        var hasTarget = lines.MonthUnitsTarget is not null;
        foreach (var day in lines.Days)
        {
            row++;
            Row(sheet, row, 9, leftThrough: 1, Band.None);
            var date = sheet.Cell(row, 1);
            date.Value = day.Date;
            date.Style.NumberFormat.Format = DayFormat;
            date.Style.Alignment.Indent = 1;
            PutTargetUnits(sheet.Cell(row, 2), day.Target);
            PutUnits(sheet.Cell(row, 3), day.Units);
            PutUnitsVariance(sheet.Cell(row, 4), day.Target is { } dayTarget ? day.Units - dayTarget : null);
            PutAchieved(sheet.Cell(row, 5), day.Target is { } basis ? SalesTrackerBuilder.Percent(day.Units, basis) : null);
            PutTargetUnits(sheet.Cell(row, 6), day.CumulativeTarget);
            PutUnits(sheet.Cell(row, 7), day.CumulativeUnits);
            PutUnitsVariance(sheet.Cell(row, 8), day.CumulativeTarget is { } owed ? day.CumulativeUnits - owed : null);
            PutAchieved(sheet.Cell(row, 9), day.CumulativeTarget is { } toDate ? SalesTrackerBuilder.Percent(day.CumulativeUnits, toDate) : null);
        }

        GroupRules(sheet, Enumerable.Range(unitsHeader + 1, row - unitsHeader), 6);
        row += 2;
        Footnote(sheet, row, lastCol, hasTarget
            ? "Achieved is green at 100% or more, amber from 90% and red below. Units count every sale, whatever its currency; vending is left out."
            : $"No units target is set for {labels.Month}, so the units stand alone: set one under Reports → Sales Tracker → Targets. Vending is left out.");

        Print(sheet, groupRow, headerRow);
    }

    private static void ProductRow(IXLWorksheet sheet, int row, int lastCol, SalesTrackerProductOutlet outlet, Band band)
    {
        Row(sheet, row, lastCol, leftThrough: 1, band);
        Label(sheet.Cell(row, 1), outlet.Label, band);
        for (var index = 0; index < outlet.Cells.Count; index++)
        {
            var cell = outlet.Cells[index];
            PutUnitsAgainst(sheet, row, 2 + index * 3, cell.DayUnits, cell.MonthUnits, cell.TargetToDate);
        }

        var all = 2 + outlet.Cells.Count * 3;
        PutUnitsAgainst(sheet, row, all, outlet.DayUnits, outlet.MonthUnits, outlet.TargetToDate);
        PutAchieved(sheet.Cell(row, all + 3), outlet.TargetToDate is { } due ? SalesTrackerBuilder.Percent(outlet.MonthUnits, due) : null);
    }

    /// <summary>The day's units, the units to date coloured against the target to date, and the target to date.</summary>
    private static void PutUnitsAgainst(IXLWorksheet sheet, int row, int column, decimal dayUnits, decimal monthUnits, decimal? targetToDate)
    {
        PutUnits(sheet.Cell(row, column), dayUnits);
        PutUnits(sheet.Cell(row, column + 1), monthUnits);
        if (targetToDate is > 0m and var due)
        {
            sheet.Cell(row, column + 1).Style.Font.FontColor = Tone(monthUnits / due * 100m);
        }

        PutTargetUnits(sheet.Cell(row, column + 2), targetToDate);
    }

    private static void PutTargetUnits(IXLCell cell, decimal? units)
    {
        Put(cell, units, CountOrDash);
        cell.Style.Font.FontColor = Muted;
    }

    private static void PutUnitsVariance(IXLCell cell, decimal? value)
    {
        Put(cell, value, SignedUnits);
        if (value is { } variance && variance != 0m)
        {
            cell.Style.Font.FontColor = variance > 0m ? Up : Down;
        }
    }

    // ── Top products ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The few products that sell four in five of the units, best first: every shop together and then each
    /// shop, every vending centre together and then each centre. Each list ends with the rest and the total.
    /// </summary>
    private static void TopProducts(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        // A rank · B code · C product · D the day · E–G the month.
        const int lastCol = 7;
        const int groupRow = 4;
        const int headerRow = 5;
        var top = tracker.TopProducts;
        var cover = top.CoveragePercent.ToString("0.#", Invariant);

        var sheet = NewSheet(workbook, "Top products");
        Widths(sheet, 6, 11, 46, 11, 12, 10, 12);
        TitleBar(sheet, lastCol, $"TOP PRODUCTS BY UNITS · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, $"The products that sell {cover}% of the units over the month{(tracker.IsFinal ? string.Empty : " so far")}, best seller "
            + "first: every shop together, then each shop; every vending centre together, then each centre. Share is a product's part of the units "
            + "in its list; running is its share and every better seller's together. Units count every sale, whatever its currency.");
        sheet.Row(3).Height = 6;

        Groups(sheet, groupRow, lastCol, (4, 4, labels.DayShort), (5, lastCol, tracker.IsFinal ? "The month" : "Month to date"));
        Headings(sheet, headerRow, leftThrough: 3, groupStarts: [4, 5], "#", "Code", "Product", "Units", "Units", "Share", "Running");

        var row = headerRow + 1;
        var figures = new List<int>();
        foreach (var (title, business) in new[] { ("Shops", SaleBusinesses.Shops), ("Vending", SaleBusinesses.Vending) })
        {
            Section(sheet, row++, lastCol, title);
            Spacer(sheet, row++);
            foreach (var ranking in top.Rankings.Where(ranking => ranking.Business == business))
            {
                row = RankingBlock(sheet, row, lastCol, ranking, cover, figures);
            }
        }

        GroupRules(sheet, figures, 4, 5);
        sheet.SheetView.FreezeRows(headerRow);
        Print(sheet, groupRow, headerRow);
    }

    /// <summary>One list: its outlet's name, the best sellers, the rest, and the total. Returns the row after it.</summary>
    private static int RankingBlock(IXLWorksheet sheet, int row, int lastCol, SalesTrackerProductRanking ranking, string cover, List<int> figures)
    {
        var head = sheet.Range(row, 1, row, lastCol);
        head.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        head.Style.Border.BottomBorderColor = StrongRule;
        head.Style.Alignment.Vertical = XLAlignmentVerticalValues.Bottom;
        sheet.Row(row).Height = 20;
        var title = sheet.Cell(row, 1).CreateRichText();
        title.AddText(ranking.Label).SetBold().SetFontSize(10.5).SetFontColor(Ink);
        var together = ranking.Business == SaleBusinesses.Vending ? "every centre together" : "every shop together";
        var few = ranking.Products.Count > 0 && ranking.ProductCount > 0
            ? $" · {ranking.Products.Count.ToString("N0", Invariant)} of {ranking.ProductCount.ToString("N0", Invariant)} products "
              + $"({SalesTrackerBuilder.Percent(ranking.Products.Count, ranking.ProductCount)?.ToString("0", Invariant)}%) sell {cover}% of the units"
            : string.Empty;
        title.AddText($"   {(ranking.Code.Length > 0 ? ranking.Code : together)}{few}").SetFontSize(9).SetFontColor(Faint);
        row++;

        if (ranking.Products.Count == 0)
        {
            Row(sheet, row, lastCol, leftThrough: 3, Band.None);
            Faded(sheet.Cell(row, 3), "No product sales recorded");
            Spacer(sheet, row + 1);
            return row + 2;
        }

        var first = row;
        foreach (var product in ranking.Products)
        {
            figures.Add(row);
            Row(sheet, row, lastCol, leftThrough: 3, Band.None);
            var rank = sheet.Cell(row, 1);
            rank.Value = product.Rank;
            rank.Style.Font.FontColor = Faint;
            rank.Style.Alignment.Indent = 1;
            Faded(sheet.Cell(row, 2), product.ItemCode);
            sheet.Cell(row, 3).Value = product.Name;
            PutUnits(sheet.Cell(row, 4), product.DayUnits);
            PutUnits(sheet.Cell(row, 5), product.MonthUnits);
            Put(sheet.Cell(row, 6), product.SharePercent, Percent);
            Put(sheet.Cell(row, 7), product.CumulativeSharePercent, Percent);
            sheet.Cell(row, 7).Style.Font.FontColor = Muted;
            row++;
        }

        // A bar behind each share, so the list reads at a glance.
        sheet.Range(first, 6, row - 1, 6).AddConditionalFormat().DataBar(ShareBar).Minimum(XLCFContentType.Number, 0).HighestValue();

        var others = ranking.ProductCount - ranking.Products.Count;
        if (others > 0)
        {
            figures.Add(row);
            Row(sheet, row, lastCol, leftThrough: 3, Band.None);
            sheet.Range(row, 1, row, lastCol).Style.Font.FontColor = Muted;
            var rest = sheet.Cell(row, 3);
            rest.Value = others == 1 ? "1 other product" : $"{others.ToString("N0", Invariant)} other products";
            rest.Style.Font.Italic = true;
            var monthUnits = ranking.MonthUnits - ranking.Products.Sum(product => product.MonthUnits);
            PutUnits(sheet.Cell(row, 4), ranking.DayUnits - ranking.Products.Sum(product => product.DayUnits));
            PutUnits(sheet.Cell(row, 5), monthUnits);
            Put(sheet.Cell(row, 6), SalesTrackerBuilder.Percent(monthUnits, ranking.MonthUnits), Percent);
            row++;
        }

        figures.Add(row);
        Row(sheet, row, lastCol, leftThrough: 3, Band.Total);
        sheet.Cell(row, 3).Value = ranking.ProductCount == 1 ? "1 product" : $"All {ranking.ProductCount.ToString("N0", Invariant)} products";
        PutUnits(sheet.Cell(row, 4), ranking.DayUnits);
        PutUnits(sheet.Cell(row, 5), ranking.MonthUnits);
        Put(sheet.Cell(row, 6), ranking.MonthUnits > 0m ? 100m : null, Percent);
        Spacer(sheet, row + 1);
        return row + 2;
    }

    // ── Targets ────────────────────────────────────────────────────────────────────────────

    private static void Targets(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        const int lastCol = 7;
        const int headerRow = 4;

        var sheet = NewSheet(workbook, "Targets");
        Widths(sheet, 30, 10, 9, 14, 14, 12, 13);
        TitleBar(sheet, lastCol, $"TARGETS · {labels.Month.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, "The month's targets as management set them. Share is each outlet's part of its business's target, and each business's "
            + "part of the whole. A target over fewer days than the month trades Monday to Saturday, without Christmas Day and New Year's Day.");
        sheet.Row(3).Height = 6;

        Headings(sheet, headerRow, leftThrough: 2, groupStarts: [],
            "Outlet", "Code", "Share", "Before VAT", "With VAT", "Trading days", "Per day");
        sheet.Row(headerRow).Height = 28;

        if (!tracker.HasTargets)
        {
            Footnote(sheet, headerRow + 2, lastCol, $"No targets are set for {labels.Month}. Set them under Reports → Sales Tracker.");
            Print(sheet, headerRow, headerRow);
            return;
        }

        var row = headerRow + 1;
        foreach (var (title, outlets, total) in new[] { ("Shops", tracker.Shops, tracker.ShopsTotal), ("Vending", tracker.Vending, tracker.VendingTotal) })
        {
            Section(sheet, row++, lastCol, title);
            foreach (var outlet in outlets.Where(outlet => outlet.HasTarget))
            {
                TargetRow(sheet, row++, lastCol, outlet, Band.None);
            }

            TargetRow(sheet, row++, lastCol, total, Band.Total);
            Spacer(sheet, row++);
        }

        TargetRow(sheet, row, lastCol, tracker.GrandTotal, Band.Grand);
        row = VendorTargets(sheet, row + 2, lastCol, tracker);
        UnitsTargets(sheet, row, tracker, labels);
        Print(sheet, headerRow, headerRow);
    }

    /// <summary>Each vending centre's vendors and the even target each is given. Returns the row after it.</summary>
    private static int VendorTargets(IXLWorksheet sheet, int row, int lastCol, SalesTrackerReport tracker)
    {
        var centres = tracker.Productivity.Where(centre => centre.VendorCount is not null).ToList();
        if (centres.Count == 0)
        {
            return row;
        }

        Caption(sheet, row++, lastCol, "VENDORS · EVERY VENDOR THE SAME TARGET");
        Headings(sheet, row++, leftThrough: 2, groupStarts: [], "Centre", "Code", "Vendors", "Centre's month", "Vendor's month", "Days worked", "Vendor-day");
        var workingDays = tracker.DaysInMonth * SalesTrackerBuilder.VendorWorkingDaysPerWeek / 7m;
        foreach (var centre in centres)
        {
            var band = centre.Code.Length == 0 ? Band.Total : Band.None;
            Row(sheet, row, lastCol, leftThrough: 2, band);
            Label(sheet.Cell(row, 1), centre.Label, band);
            Faded(sheet.Cell(row, 2), centre.Code);
            Put(sheet.Cell(row, 3), centre.VendorCount);
            var outlet = centre.Code.Length == 0 ? tracker.VendingTotal : tracker.Vending.FirstOrDefault(candidate => candidate.Code == centre.Code);
            Put(sheet.Cell(row, 4), outlet?.TargetInclVat, Money);
            Put(sheet.Cell(row, 5), centre.TargetPerVendorMonth, Money);
            Put(sheet.Cell(row, 6), decimal.Round(workingDays, 1), OneDecimal);
            Put(sheet.Cell(row, 7), centre.TargetPerVendorDay, Money);
            row++;
        }

        return row + 1;
    }

    /// <summary>Each shop's units target for each followed product, as set for the month.</summary>
    private static void UnitsTargets(IXLWorksheet sheet, int row, SalesTrackerReport tracker, Labels labels)
    {
        var lines = tracker.ProductLines;
        if (lines.MonthUnitsTarget is null)
        {
            return;
        }

        var count = lines.Products.Count;
        var lastCol = Math.Max(count + 2, 7);
        var (_, names) = SalesTrackerEmailBody.ShortNames(lines.Products.Select(product => product.Name).ToList());
        Caption(sheet, row++, lastCol, $"{lines.Name.ToUpperInvariant()} · UNITS FOR {labels.Month.ToUpperInvariant()}");
        Headings(sheet, row++, leftThrough: 1, groupStarts: [], ["Shop", .. names, "All"]);
        foreach (var outlet in lines.Outlets.Where(outlet => outlet.Business == SaleBusinesses.Shops && outlet.MonthTarget is not null).Append(lines.ShopsTotal))
        {
            var band = outlet.Code.Length == 0 ? Band.Total : Band.None;
            Row(sheet, row, count + 2, leftThrough: 1, band);
            Label(sheet.Cell(row, 1), outlet.Label, band);
            for (var index = 0; index < count; index++)
            {
                Put(sheet.Cell(row, 2 + index), outlet.Cells[index].MonthTarget, CountOrDash);
            }

            Put(sheet.Cell(row, count + 2), outlet.MonthTarget, CountOrDash);
            row++;
        }
    }

    private static void TargetRow(IXLWorksheet sheet, int row, int lastCol, SalesTrackerOutlet outlet, Band band)
    {
        Row(sheet, row, lastCol, leftThrough: 2, band);
        Label(sheet.Cell(row, 1), outlet.Label, band);
        Faded(sheet.Cell(row, 2), outlet.Code);
        Put(sheet.Cell(row, 3), outlet.ContributionPercent, Percent);
        Put(sheet.Cell(row, 4), outlet.TargetExclVat, Money);
        Put(sheet.Cell(row, 5), outlet.TargetInclVat, Money);
        Put(sheet.Cell(row, 6), outlet.TargetDays);
        Put(sheet.Cell(row, 7), outlet.DailyTarget, Money);
    }

    // ── Sheet pieces ───────────────────────────────────────────────────────────────────────

    private enum Band
    {
        None,
        Total,
        Grand
    }

    private static IXLWorksheet NewSheet(XLWorkbook workbook, string name)
    {
        var sheet = workbook.Worksheets.Add(name);
        sheet.Style.Font.FontName = Font;
        sheet.Style.Font.FontSize = 10;
        sheet.Style.Font.FontColor = Ink;
        sheet.ShowGridLines = false;
        sheet.TabColor = Accent;
        return sheet;
    }

    private static void Widths(IXLWorksheet sheet, params double[] widths)
    {
        for (var column = 0; column < widths.Length; column++)
        {
            sheet.Column(column + 1).Width = widths[column];
        }
    }

    /// <summary>The sheet's name and period on a bar across it, and when the figures were read at its right.</summary>
    private static void TitleBar(IXLWorksheet sheet, int lastCol, string title, string stamp)
    {
        sheet.Row(1).Height = 30;
        var bar = sheet.Range(1, 1, 1, lastCol);
        bar.Style.Fill.BackgroundColor = Accent;
        bar.Style.Font.FontColor = XLColor.White;
        bar.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

        var cell = sheet.Cell(1, 1);
        cell.Value = title;
        cell.Style.Font.Bold = true;
        cell.Style.Font.FontSize = 13;
        cell.Style.Alignment.Indent = 1;

        var right = sheet.Cell(1, lastCol);
        right.Value = stamp;
        right.Style.Font.FontSize = 9;
        right.Style.Font.FontColor = StampInk;
        right.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
    }

    /// <summary>A line across the sheet under the title, merged and wrapped, tall enough for what it says.</summary>
    private static void Note(IXLWorksheet sheet, int row, int lastCol, string text)
    {
        var range = sheet.Range(row, 1, row, lastCol).Merge();
        range.Style.Alignment.WrapText = true;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        range.Style.Alignment.Indent = 1;
        var cell = sheet.Cell(row, 1);
        cell.Value = text;
        cell.Style.Font.FontSize = 9;
        cell.Style.Font.Italic = true;
        cell.Style.Font.FontColor = Muted;
        sheet.Row(row).Height = LinesFor(sheet, lastCol, text) * 12.5 + 6;
    }

    /// <summary>A note under a table, as <see cref="Note"/> but upright. Returns the row after it.</summary>
    private static int Footnote(IXLWorksheet sheet, int row, int lastCol, string text)
    {
        var range = sheet.Range(row, 1, row, lastCol).Merge();
        range.Style.Alignment.WrapText = true;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
        var cell = sheet.Cell(row, 1);
        cell.Value = text;
        cell.Style.Font.FontSize = 9;
        cell.Style.Font.FontColor = Muted;
        sheet.Row(row).Height = LinesFor(sheet, lastCol, text) * 12.5 + 3;
        return row + 1;
    }

    /// <summary>How many lines a 9-point line of text wraps to across the sheet's columns, with room to spare.</summary>
    private static int LinesFor(IXLWorksheet sheet, int lastCol, string text)
    {
        var width = Enumerable.Range(1, lastCol).Sum(column => sheet.Column(column).Width);
        return Math.Max(1, (int)Math.Ceiling(text.Length / Math.Max(20, width * 1.05)));
    }

    private static void Caption(IXLWorksheet sheet, int row, int lastCol, string text)
    {
        var range = sheet.Range(row, 1, row, lastCol);
        range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        range.Style.Border.BottomBorderColor = Rule;
        var cell = sheet.Cell(row, 1);
        cell.Value = text;
        cell.Style.Font.Bold = true;
        cell.Style.Font.FontSize = 9;
        cell.Style.Font.FontColor = Accent;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Bottom;
        sheet.Row(row).Height = 20;
    }

    /// <summary>
    /// Six headline tiles across the Summary, as the email's: a figure over its label, each a merged block
    /// (A–B, C–F, G–I, J–L, M–O, P–R) on the tile grey, white between them.
    /// </summary>
    private static void Tiles(IXLWorksheet sheet, int row, params (Action<IXLCell> Write, string Label, decimal? Tone)[] tiles)
    {
        (int From, int To)[] spans = [(1, 2), (3, 6), (7, 9), (10, 12), (13, 15), (16, 18)];
        sheet.Row(row).Height = 30;
        sheet.Row(row + 1).Height = 18;

        for (var index = 0; index < tiles.Length && index < spans.Length; index++)
        {
            var (from, to) = spans[index];
            sheet.Range(row, from, row, to).Merge();
            sheet.Range(row + 1, from, row + 1, to).Merge();

            var box = sheet.Range(row, from, row + 1, to);
            box.Style.Fill.BackgroundColor = Tile;
            box.Style.Border.OutsideBorder = XLBorderStyleValues.Thick;
            box.Style.Border.OutsideBorderColor = XLColor.White;

            var value = sheet.Cell(row, from);
            tiles[index].Write(value);
            value.Style.Font.FontSize = 16;
            value.Style.Font.Bold = true;
            value.Style.Font.FontColor = tiles[index].Tone is { } tone ? Tone(tone) : Ink;
            value.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            value.Style.Alignment.Vertical = XLAlignmentVerticalValues.Bottom;
            value.Style.Alignment.Indent = 1;

            var label = sheet.Cell(row + 1, from);
            label.Value = tiles[index].Label.ToUpperInvariant();
            label.Style.Font.FontSize = 8;
            label.Style.Font.FontColor = Faint;
            label.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            label.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
            label.Style.Alignment.Indent = 1;
        }
    }

    /// <summary>The column groups over the headings, on the deeper blue, each with a rule on its left.</summary>
    private static void Groups(IXLWorksheet sheet, int row, int lastCol, params (int From, int To, string Text)[] groups)
    {
        var band = sheet.Range(row, 1, row, lastCol);
        band.Style.Fill.BackgroundColor = AccentDeep;
        band.Style.Font.FontColor = XLColor.White;
        band.Style.Font.Bold = true;
        band.Style.Font.FontSize = 9;
        sheet.Row(row).Height = 18;

        foreach (var (from, to, text) in groups)
        {
            var range = sheet.Range(row, from, row, to).Merge();
            range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            range.Style.Border.LeftBorder = XLBorderStyleValues.Thin;
            range.Style.Border.LeftBorderColor = HeaderRule;
            sheet.Cell(row, from).Value = text;
        }
    }

    /// <summary>
    /// The column headings: white on the email's blue, numbers' headings to the right over their figures, and
    /// a rule on the left of each group.
    /// </summary>
    private static void Headings(IXLWorksheet sheet, int row, int leftThrough, int[] groupStarts, params string[] headings)
    {
        var range = sheet.Range(row, 1, row, headings.Length);
        range.Style.Fill.BackgroundColor = Accent;
        range.Style.Font.FontColor = XLColor.White;
        range.Style.Font.Bold = true;
        range.Style.Font.FontSize = 9;
        range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        range.Style.Alignment.WrapText = true;
        sheet.Row(row).Height = 20;

        for (var column = 1; column <= headings.Length; column++)
        {
            var cell = sheet.Cell(row, column);
            cell.Value = headings[column - 1];
            if (column <= leftThrough)
            {
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                cell.Style.Alignment.Indent = column == 1 ? 1 : 0;
            }

            if (groupStarts.Contains(column))
            {
                cell.Style.Border.LeftBorder = XLBorderStyleValues.Thin;
                cell.Style.Border.LeftBorderColor = HeaderRule;
            }
        }
    }

    /// <summary>A band naming the outlets under it: shops or vending.</summary>
    private static void Section(IXLWorksheet sheet, int row, int lastCol, string text)
    {
        var range = sheet.Range(row, 1, row, lastCol);
        range.Style.Fill.BackgroundColor = Tile;
        range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        range.Style.Border.BottomBorderColor = Rule;
        var cell = sheet.Cell(row, 1);
        cell.Value = text.ToUpperInvariant();
        cell.Style.Font.Bold = true;
        cell.Style.Font.FontSize = 9;
        cell.Style.Font.FontColor = Accent;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        cell.Style.Alignment.Indent = 1;
        sheet.Row(row).Height = 18;
    }

    private static void Spacer(IXLWorksheet sheet, int row) => sheet.Row(row).Height = 8;

    /// <summary>A row of figures: right-aligned, a thin rule under it, and a total's band when it is one.</summary>
    private static void Row(IXLWorksheet sheet, int row, int lastCol, int leftThrough, Band band)
    {
        var range = sheet.Range(row, 1, row, lastCol);
        range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        range.Style.Border.BottomBorderColor = Rule;
        sheet.Range(row, 1, row, leftThrough).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        sheet.Row(row).Height = 18;

        if (band == Band.None)
        {
            return;
        }

        range.Style.Font.Bold = true;
        range.Style.Fill.BackgroundColor = band == Band.Grand ? GrandFill : TotalFill;
        range.Style.Border.TopBorder = band == Band.Grand ? XLBorderStyleValues.Medium : XLBorderStyleValues.Thin;
        range.Style.Border.TopBorderColor = band == Band.Grand ? Accent : StrongRule;
        if (band == Band.Grand)
        {
            sheet.Row(row).Height = 20;
        }
    }

    /// <summary>An outlet's name, set in under its band; a total's flush left.</summary>
    private static void Label(IXLCell cell, string label, Band band)
    {
        cell.Value = label;
        cell.Style.Alignment.Indent = band == Band.None ? 1 : 0;
    }

    /// <summary>A faint rule down the table on the left of each group, so its figures read as one block.</summary>
    private static void GroupRules(IXLWorksheet sheet, IEnumerable<int> rows, params int[] columns)
    {
        foreach (var row in rows)
        {
            foreach (var column in columns)
            {
                var cell = sheet.Cell(row, column);
                cell.Style.Border.LeftBorder = XLBorderStyleValues.Thin;
                cell.Style.Border.LeftBorderColor = Rule;
            }
        }
    }

    private static void Print(IXLWorksheet sheet, int repeatFrom, int repeatTo)
    {
        sheet.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        sheet.PageSetup.PaperSize = XLPaperSize.A4Paper;
        sheet.PageSetup.FitToPages(1, 0);
        sheet.PageSetup.CenterHorizontally = true;
        sheet.PageSetup.Margins.Left = 0.4;
        sheet.PageSetup.Margins.Right = 0.4;
        sheet.PageSetup.Margins.Top = 0.5;
        sheet.PageSetup.Margins.Bottom = 0.5;
        sheet.PageSetup.SetRowsToRepeatAtTop(repeatFrom, repeatTo);
    }

    // ── Cells ──────────────────────────────────────────────────────────────────────────────

    /// <summary>A figure in its format; nothing for none.</summary>
    private static void Put(IXLCell cell, decimal? value, string format)
    {
        if (value is not { } number)
        {
            return;
        }

        cell.Value = number;
        cell.Style.NumberFormat.Format = format;
    }

    private static void Put(IXLCell cell, int? value, string format)
    {
        if (value is not { } number)
        {
            return;
        }

        cell.Value = number;
        cell.Style.NumberFormat.Format = format;
    }

    private static void Put(IXLCell cell, int? value)
    {
        if (value is not { } number)
        {
            return;
        }

        cell.Value = number;
        cell.Style.NumberFormat.Format = Count;
    }

    /// <summary>Over or under target, signed, green over and red under.</summary>
    private static void PutVariance(IXLCell cell, decimal? value)
    {
        Put(cell, value, Signed);
        if (value is { } variance && variance != 0m)
        {
            cell.Style.Font.FontColor = variance > 0m ? Up : Down;
        }
    }

    /// <summary>A percentage of target, coloured as the email colours it.</summary>
    private static void PutAchieved(IXLCell cell, decimal? value)
    {
        Put(cell, value, Percent);
        if (value is { } percent)
        {
            cell.Style.Font.FontColor = Tone(percent);
        }
    }

    /// <summary>An average, coloured by how it stands against what is needed.</summary>
    private static void PutAgainst(IXLCell cell, decimal? value, decimal? needed)
    {
        Put(cell, value, Money);
        if (value is { } shown && needed is > 0m and var basis)
        {
            cell.Style.Font.FontColor = Tone(shown / basis * 100m);
        }
    }

    /// <summary>Units: whole ones without a decimal point, a dash for none.</summary>
    private static void PutUnits(IXLCell cell, decimal units)
    {
        cell.Value = units;
        cell.Style.NumberFormat.Format = units == decimal.Truncate(units) ? CountOrDash : Fraction;
        if (units == 0m)
        {
            cell.Style.Font.FontColor = Faint;
        }
    }

    /// <summary>Money, with nothing sold shown as a faint dash.</summary>
    private static void PutFaintZero(IXLCell cell, decimal value)
    {
        Put(cell, value, MoneyOrDash);
        if (value == 0m)
        {
            cell.Style.Font.FontColor = Faint;
        }
    }

    private static void Faded(IXLCell cell, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        cell.Value = text;
        cell.Style.Font.FontColor = Faint;
        cell.Style.Font.FontSize = 9;
    }

    private static XLColor Tone(decimal percent) => percent switch
    {
        >= 100m => Up,
        >= 90m => Amber,
        _ => Down
    };

    /// <summary>An average as a percentage of its target; null when either is missing.</summary>
    private static decimal? Against(decimal? value, decimal? target) =>
        value is { } shown && target is > 0m and var basis ? SalesTrackerBuilder.Percent(shown, basis) : null;

    private static string Usd(decimal amount) => $"${amount.ToString("N0", Invariant)}";

    private static string Business(string business) => business switch
    {
        SaleBusinesses.Shops => "Shops",
        SaleBusinesses.Vending => "Vending",
        _ => "All"
    };
}
