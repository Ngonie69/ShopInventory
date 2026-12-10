using System.Globalization;
using ClosedXML.Excel;
using ShopInventory.Common.Sales;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;
using ShopInventory.Services;

namespace ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;

/// <summary>
/// The tracker as a workbook, attached to the email and downloadable from the page: every figure the email
/// summarises, one row per outlet per day, and every vendor.
/// </summary>
/// <remarks>
/// <para>
/// In the email's colours, laid out as the van daily report's workbook is: a title bar and a line on what
/// the sheet holds, column groups over the headings, shops and vending under bands of their own with their
/// totals, thin rules rather than gridlines, and each achieved percentage coloured as the email colours it.
/// The Summary opens with the email's headline figures as tiles. Every sheet prints landscape, one page wide;
/// the Charts sheet upright on one page.
/// </para>
/// <para>
/// The Charts sheet carries Excel's own charts, which ClosedXML cannot draw: <see cref="WorkbookCharts"/>
/// writes them into the file once it is saved. Top products ranks every product sold, for each outlet and
/// for shops and vending as a whole.
/// </para>
/// <para>
/// Values, not formulas, so it reads the same in any spreadsheet and on a phone. The two long sheets, Daily
/// and Vendors, are plain tables with filters on their headings.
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

    // The charts' own: vending beside the shops' blue, and the bars behind a share.
    private static readonly XLColor Second = XLColor.FromHtml("#8DB8D6");
    private static readonly XLColor ShareBar = XLColor.FromHtml("#C9DCEB");

    private const string ChartsSheet = "Charts";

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
        var charts = Charts(workbook, tracker, labels);
        Daily(workbook, tracker, labels);
        DayByDay(workbook, tracker, labels);
        Productivity(workbook, tracker, labels);
        Vendors(workbook, tracker, labels);
        ProductLines(workbook, tracker, labels);
        TopProducts(workbook, tracker, labels);
        Targets(workbook, tracker, labels);

        workbook.Worksheet(1).SetTabActive();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return WorkbookCharts.Add(stream.ToArray(), ChartsSheet, charts,
            new WorkbookChartStyle(Font, Hex(Ink), Hex(Muted), Hex(Rule), Hex(StrongRule)));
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

    // ── Charts ─────────────────────────────────────────────────────────────────────────────

    /// <summary>A chart's series before its figures are written out: its name, values and colour.</summary>
    private sealed record Plot(
        string Name, IReadOnlyList<decimal?> Values, XLColor Color, bool Dashed = false, IReadOnlyList<XLColor>? Points = null, bool Marks = false);

    /// <summary>
    /// The tracker drawn, two charts across: the month's running total against target and each day's sales;
    /// each outlet's achievement and the vendors' average day; the shops' and vending's top products. A chart
    /// with nothing to draw is left out and the rest close up. The figures go in hidden columns at the
    /// sheet's right for the charts to read; the charts go in once the workbook is saved.
    /// </summary>
    private static List<WorkbookChart> Charts(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        // A–F a chart, G a gutter, H–M a chart.
        const int lastCol = 13;
        const int chartRows = 18;
        const int firstRow = 4;

        var sheet = NewSheet(workbook, ChartsSheet);
        for (var column = 1; column <= lastCol; column++)
        {
            sheet.Column(column).Width = column == 7 ? 2 : 11;
        }

        TitleBar(sheet, lastCol, $"CHARTS · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, $"The other sheets' figures drawn, by day of {labels.MonthOnly}. Dollar sales with VAT, but for the top products, which are "
            + "before VAT as the Top products sheet lists them."
            + (tracker.HasTargets
                ? " The dashed line and the black marks are the target; achieved is green at 100% or more, amber from 90% and red below."
                : $" No targets are set for {labels.Month}, so the sales stand alone."));
        sheet.Row(3).Height = 6;

        var data = new ChartData(sheet, firstColumn: lastCol + 3);
        var charts = new List<WorkbookChart>();

        void Draw(string title, WorkbookChartKind kind, IReadOnlyList<string> categories, List<Plot> series, List<Plot> lines, string axis, string? label)
        {
            if (categories.Count == 0 || series.Count + lines.Count == 0)
            {
                return;
            }

            var plots = series.Concat(lines).ToList();
            var (categoriesRef, refs) = data.Write(categories, plots);
            var written = plots
                .Select((plot, index) => new WorkbookChartSeries(
                    plot.Name, refs[index].NameRef, refs[index].ValuesRef, plot.Values, Hex(plot.Color), plot.Dashed, plot.Points?.Select(Hex).ToList(), plot.Marks))
                .ToList();

            var slot = charts.Count;
            var column = slot % 2 == 0 ? 0 : 7;
            var row = firstRow - 1 + slot / 2 * (chartRows + 1);
            charts.Add(new WorkbookChart(
                title, kind, categoriesRef, categories, written.Take(series.Count).ToList(), written.Skip(series.Count).ToList(),
                axis, label, Legend: plots.Count > 1, new WorkbookChartAnchor(column, row, column + 6, row + chartRows)));
        }

        var days = tracker.GrandTotal.Days;
        // The day of the month alone: the sheet's title names the month, and a month's 31 dates fit across a chart.
        var dayNames = days.Select(day => day.Date.Day.ToString(Invariant)).ToList();

        var running = new List<Plot> { new("Sales to date", days.Select(day => (decimal?)day.CumulativeActual).ToList(), Accent) };
        if (tracker.HasTargets)
        {
            running.Add(new Plot("Target to date", days.Select(day => day.CumulativeTarget).ToList(), Muted, Dashed: true));
        }

        Draw(tracker.HasTargets ? "Sales to date against target, every outlet" : "Sales to date, every outlet",
            WorkbookChartKind.Line, dayNames, running, [], TileMoney, null);

        Draw("Sales each day, shops and vending", WorkbookChartKind.StackedColumn, dayNames,
            [
                new Plot("Shops", tracker.ShopsTotal.Days.Select(day => (decimal?)day.Actual).ToList(), Accent),
                new Plot("Vending", tracker.VendingTotal.Days.Select(day => (decimal?)day.Actual).ToList(), Second)
            ],
            tracker.HasTargets ? [new Plot("Day's target", days.Select(day => day.Target).ToList(), Ink, Marks: true)] : [],
            TileMoney, null);

        var targeted = tracker.Shops.Concat(tracker.Vending).Where(outlet => outlet.HasTarget).Append(tracker.GrandTotal).ToList();
        if (tracker.HasTargets)
        {
            var achieved = targeted.Select(outlet => outlet.MonthToDate.AchievedPercent).ToList();
            Draw(tracker.IsFinal ? "Achieved over the month, by outlet" : "Achieved to date, by outlet", WorkbookChartKind.Bar,
                targeted.Select(outlet => outlet.Business == SalesTrackerBuilder.TotalBusiness ? "All outlets" : outlet.Label).ToList(),
                [new Plot("Achieved", achieved, Accent, Points: achieved.Select(percent => percent is { } value ? Tone(value) : Faint).ToList())],
                [], "0\"%\"", Percent);
        }

        var vendors = tracker.Productivity;
        var perVendor = new List<Plot> { new("Average vendor-day", vendors.Select(centre => centre.AveragePerVendorDay).ToList(), Accent) };
        if (vendors.Any(centre => centre.TargetPerVendorDay is not null))
        {
            perVendor.Add(new Plot("Target vendor-day", vendors.Select(centre => centre.TargetPerVendorDay).ToList(), StrongRule));
        }

        Draw(perVendor.Count > 1 ? "A vendor's average day against target" : "A vendor's average day", WorkbookChartKind.Column,
            vendors.Select(centre => centre.Label).ToList(), perVendor, [], TileMoney, TileMoney);

        foreach (var (business, name) in new[] { (SaleBusinesses.Shops, "the shops"), (SaleBusinesses.Vending, "vending") })
        {
            var ranking = tracker.TopProducts.Rankings.FirstOrDefault(candidate => candidate.Business == business && candidate.Code.Length == 0);
            if (ranking is not { Products.Count: > 0 })
            {
                continue;
            }

            var count = ranking.Products.Count;
            Draw($"{(count == 1 ? "Top product" : $"Top {count} products")}, {name} · before VAT", WorkbookChartKind.Bar,
                ranking.Products.Select(product => Shorten(product.Name, 34)).ToList(),
                [new Plot("Sales to date", ranking.Products.Select(product => (decimal?)product.MonthValueExclVat).ToList(), Accent)],
                [], TileMoney, TileMoney);
        }

        // Even rows for the charts to sit on, and a narrow gutter under each pair.
        var pairs = (charts.Count + 1) / 2;
        for (var pair = 0; pair < pairs; pair++)
        {
            var top = firstRow + pair * (chartRows + 1);
            sheet.Rows(top, top + chartRows - 1).Height = 16;
            sheet.Row(top + chartRows).Height = 10;
        }

        if (charts.Count == 0)
        {
            Footnote(sheet, firstRow, lastCol, "Nothing to draw yet: no sales this month.");
        }

        if (data.LastColumn >= data.FirstColumn)
        {
            sheet.Columns(data.FirstColumn, data.LastColumn).Hide();
        }

        sheet.PageSetup.PageOrientation = XLPageOrientation.Portrait;
        sheet.PageSetup.PaperSize = XLPaperSize.A4Paper;
        sheet.PageSetup.FitToPages(1, 1);
        sheet.PageSetup.CenterHorizontally = true;
        sheet.PageSetup.Margins.Left = 0.4;
        sheet.PageSetup.Margins.Right = 0.4;
        sheet.PageSetup.Margins.Top = 0.5;
        sheet.PageSetup.Margins.Bottom = 0.5;
        sheet.PageSetup.PrintAreas.Add(1, 1, Math.Max(firstRow, firstRow + pairs * (chartRows + 1) - 1), lastCol);
        return charts;
    }

    /// <summary>A chart's figures in the hidden columns: its categories down one column, each series down the next.</summary>
    private sealed class ChartData(IXLWorksheet sheet, int firstColumn)
    {
        private const int HeaderRow = 4;
        private readonly int _first = firstColumn;
        private int _next = firstColumn;

        public int FirstColumn => _first;

        public int LastColumn => _next - 1;

        public (string CategoriesRef, List<(string NameRef, string ValuesRef)> Series) Write(IReadOnlyList<string> categories, List<Plot> plots)
        {
            var column = _next;
            sheet.Cell(HeaderRow, column).Value = "Category";
            for (var index = 0; index < categories.Count; index++)
            {
                sheet.Cell(HeaderRow + 1 + index, column).Value = categories[index];
            }

            var refs = new List<(string, string)>();
            for (var series = 0; series < plots.Count; series++)
            {
                var at = column + 1 + series;
                sheet.Cell(HeaderRow, at).Value = plots[series].Name;
                for (var index = 0; index < categories.Count; index++)
                {
                    if (index < plots[series].Values.Count && plots[series].Values[index] is { } value)
                    {
                        sheet.Cell(HeaderRow + 1 + index, at).Value = value;
                    }
                }

                refs.Add((Ref(HeaderRow, at, HeaderRow, at), Ref(HeaderRow + 1, at, HeaderRow + categories.Count, at)));
            }

            _next = column + plots.Count + 2;
            return (Ref(HeaderRow + 1, column, HeaderRow + categories.Count, column), refs);
        }

        private string Ref(int fromRow, int fromColumn, int toRow, int toColumn)
        {
            var from = sheet.Cell(fromRow, fromColumn).Address.ToStringFixed();
            return fromRow == toRow && fromColumn == toColumn
                ? $"'{sheet.Name}'!{from}"
                : $"'{sheet.Name}'!{from}:{sheet.Cell(toRow, toColumn).Address.ToStringFixed()}";
        }
    }

    // ── Daily ──────────────────────────────────────────────────────────────────────────────

    private static void Daily(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        const int lastCol = 11;
        const int headerRow = 4;

        var sheet = NewSheet(workbook, "Daily");
        Widths(sheet, 12, 10, 28, 8, 11, 11, 11, 13, 13, 13, 10);
        TitleBar(sheet, lastCol, $"EVERY OUTLET, EVERY DAY · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, "One row per outlet per day, then the shops, vending and all-outlet totals. Filter on the headings. "
            + "A shaded row is a day the outlet does not trade, which carries no target.");
        sheet.Row(3).Height = 6;

        Headings(sheet, headerRow, leftThrough: 4, groupStarts: [5, 8],
            "Date", "Business", "Outlet", "Trades", "Target", "Sales", "Variance", "Target to date", "Sales to date", "Variance to date", "Achieved to date");
        sheet.Row(headerRow).Height = 28;

        var outlets = tracker.Shops.Concat(tracker.Vending)
            .Select(outlet => (Outlet: outlet, IsTotal: false))
            .Concat(new[] { tracker.ShopsTotal, tracker.VendingTotal, tracker.GrandTotal }.Select(total => (Outlet: total, IsTotal: true)));

        var row = headerRow;
        foreach (var (outlet, isTotal) in outlets)
        {
            var first = true;
            foreach (var day in outlet.Days)
            {
                row++;
                var closed = !isTotal && outlet.HasTarget && !day.IsTradingDay;
                Row(sheet, row, lastCol, leftThrough: 4, isTotal ? Band.Total : Band.None);
                if (first)
                {
                    sheet.Range(row, 1, row, lastCol).Style.Border.TopBorder = XLBorderStyleValues.Thin;
                    sheet.Range(row, 1, row, lastCol).Style.Border.TopBorderColor = StrongRule;
                    first = false;
                }

                var date = sheet.Cell(row, 1);
                date.Value = day.Date;
                date.Style.NumberFormat.Format = DayFormat;
                sheet.Cell(row, 2).Value = Business(outlet.Business);
                sheet.Cell(row, 3).Value = outlet.Label;
                if (!isTotal && outlet.HasTarget)
                {
                    sheet.Cell(row, 4).Value = day.IsTradingDay ? "Yes" : "No";
                }

                Put(sheet.Cell(row, 5), day.Target, MoneyOrDash);
                Put(sheet.Cell(row, 6), day.Actual, Money);
                if (!closed || day.Actual != 0m)
                {
                    PutVariance(sheet.Cell(row, 7), day.Target is { } target ? day.Actual - target : null);
                }
                else
                {
                    sheet.Cell(row, 7).Value = "–";
                }
                Put(sheet.Cell(row, 8), day.CumulativeTarget, Money);
                Put(sheet.Cell(row, 9), day.CumulativeActual, Money);
                PutVariance(sheet.Cell(row, 10), day.CumulativeVariance);
                PutAchieved(sheet.Cell(row, 11), day.CumulativePercent);

                if (closed)
                {
                    var range = sheet.Range(row, 1, row, lastCol);
                    range.Style.Fill.BackgroundColor = ClosedFill;
                    range.Style.Font.FontColor = Muted;
                }
            }
        }

        if (row > headerRow)
        {
            sheet.Range(headerRow, 1, row, lastCol).SetAutoFilter();
        }

        sheet.SheetView.FreezeRows(headerRow);
        Print(sheet, headerRow, headerRow);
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

        Groups(sheet, groupRow, lastCol, (2, businessCol + 2, "Sales on the day"), (toDateCol, toDateCol + 2, "All outlets to date"),
            (percentCol, lastCol, "Achieved to date"));
        var headings = new List<string> { "Date" };
        headings.AddRange(outlets.Select(SalesTrackerEmailBody.Short));
        headings.AddRange(["Shops", "Vending", "All", "Sales", "Target", "Achieved"]);
        headings.AddRange(outlets.Select(SalesTrackerEmailBody.Short));
        Headings(sheet, headerRow, leftThrough: 1, groupStarts: [2, businessCol, toDateCol, percentCol], [.. headings]);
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

        GroupRules(sheet, Enumerable.Range(headerRow + 1, row - headerRow), businessCol, toDateCol, percentCol);
        sheet.SheetView.Freeze(headerRow, 1);
        Print(sheet, groupRow, headerRow);
    }

    // ── Vending productivity ───────────────────────────────────────────────────────────────

    private static void Productivity(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        const int lastCol = 14;
        const int groupRow = 4;
        const int headerRow = 5;

        var sheet = NewSheet(workbook, "Vending productivity");
        Widths(sheet, 28, 9, 9, 9, 12, 11, 11, 11, 9, 10, 12, 11, 11, 11);
        TitleBar(sheet, lastCol, $"VENDING PRODUCTIVITY · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, "What each vendor who paid in sold on average, against what each needs to sell for the centre to make its target. "
            + "A vendor-day is one vendor paying in on one day. Needed each is the day's target over the vendors who paid in; target vendor-day is the "
            + "daily target over the average vendors a day; needed from here is what is still to sell each trading day, over the average vendors a day.");
        sheet.Row(3).Height = 6;

        Groups(sheet, groupRow, lastCol, (3, 4, "Vendors"), (5, 7, labels.DayShort), (8, 14, "Month to date"));
        Headings(sheet, headerRow, leftThrough: 2, groupStarts: [3, 5, 8],
            "Centre", "Code", "On file", "Paid in", "Sales", "Average each", "Needed each",
            "Vendor-days", "Days traded", "Vendors a day", "Sales", "Average vendor-day", "Target vendor-day", "Needed from here");
        sheet.Row(headerRow).Height = 28;

        var row = headerRow;
        foreach (var centre in tracker.Productivity)
        {
            row++;
            var isTotal = centre.Code.Length == 0;
            Row(sheet, row, lastCol, leftThrough: 2, isTotal ? Band.Grand : Band.None);
            Label(sheet.Cell(row, 1), centre.Label, isTotal ? Band.Grand : Band.None);
            Faded(sheet.Cell(row, 2), centre.Code);
            Put(sheet.Cell(row, 3), centre.ActiveVendors);
            Put(sheet.Cell(row, 4), centre.VendorsOnDay);
            Put(sheet.Cell(row, 5), centre.DaySales, Money);
            PutAgainst(sheet.Cell(row, 6), centre.AveragePerVendorOnDay, centre.RequiredPerVendorOnDay);
            Put(sheet.Cell(row, 7), centre.RequiredPerVendorOnDay, Money);
            Put(sheet.Cell(row, 8), centre.VendorDaysToDate);
            Put(sheet.Cell(row, 9), centre.DaysTradedToDate);
            Put(sheet.Cell(row, 10), centre.AverageVendorsPerDay, OneDecimal);
            Put(sheet.Cell(row, 11), centre.MonthToDate, Money);
            PutAgainst(sheet.Cell(row, 12), centre.AveragePerVendorDay, centre.TargetPerVendorDay);
            Put(sheet.Cell(row, 13), centre.TargetPerVendorDay, Money);
            Put(sheet.Cell(row, 14), tracker.IsFinal ? null : centre.RequiredPerVendorDay, Money);
        }

        if (row == headerRow)
        {
            Footnote(sheet, row + 2, lastCol, "No vending centre has a target or sold this month.");
        }
        else
        {
            GroupRules(sheet, Enumerable.Range(headerRow + 1, row - headerRow), 3, 5, 8);
            Footnote(sheet, row + 2, lastCol, "An average is green when it is at least what is needed, amber from 90% of it and red below.");
        }

        Print(sheet, groupRow, headerRow);
    }

    // ── Vendors ────────────────────────────────────────────────────────────────────────────

    private static void Vendors(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        const int lastCol = 7;
        const int headerRow = 4;

        var sheet = NewSheet(workbook, "Vendors");
        Widths(sheet, 28, 11, 30, 12, 13, 13, 15);
        TitleBar(sheet, lastCol, $"VENDORS · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, "Every vendor who paid in this month, by centre, best month first. Filter on the headings.");
        sheet.Row(3).Height = 6;

        Headings(sheet, headerRow, leftThrough: 3, groupStarts: [],
            "Centre", "Code", "Vendor", "Days paid in", "Sales to date", "Average day", $"Sales {labels.DayShort}");
        sheet.Row(headerRow).Height = 28;

        var row = headerRow;
        foreach (var centre in tracker.Productivity.Where(centre => centre.Code.Length > 0))
        {
            var first = true;
            foreach (var vendor in centre.Vendors)
            {
                row++;
                Row(sheet, row, lastCol, leftThrough: 3, Band.None);
                if (first)
                {
                    sheet.Range(row, 1, row, lastCol).Style.Border.TopBorder = XLBorderStyleValues.Thin;
                    sheet.Range(row, 1, row, lastCol).Style.Border.TopBorderColor = StrongRule;
                    first = false;
                }

                sheet.Cell(row, 1).Value = centre.Label;
                Faded(sheet.Cell(row, 2), vendor.Code);
                sheet.Cell(row, 3).Value = vendor.Name;
                Put(sheet.Cell(row, 4), vendor.DaysTraded);
                Put(sheet.Cell(row, 5), vendor.MonthToDate, Money);
                Put(sheet.Cell(row, 6), vendor.AveragePerDay, Money);
                Put(sheet.Cell(row, 7), vendor.DaySales, MoneyOrDash);
                if (vendor.DaySales == 0m)
                {
                    sheet.Cell(row, 7).Style.Font.FontColor = Faint;
                }
            }
        }

        if (row == headerRow)
        {
            Footnote(sheet, row + 2, lastCol, "No vendor paid in this month.");
        }
        else
        {
            sheet.Range(headerRow, 1, row, lastCol).SetAutoFilter();
        }

        sheet.SheetView.FreezeRows(headerRow);
        Print(sheet, headerRow, headerRow);
    }

    // ── The new Shamiso flavours ───────────────────────────────────────────────────────────

    private static void ProductLines(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        var lines = tracker.ProductLines;
        var count = lines.Products.Count;
        var lastCol = 1 + (count + 1) * 3;
        const int groupRow = 4;
        const int headerRow = 5;

        var sheet = NewSheet(workbook, "Shamiso");
        sheet.Column(1).Width = 28;
        for (var group = 0; group <= count; group++)
        {
            sheet.Column(2 + group * 3).Width = 9;
            sheet.Column(3 + group * 3).Width = 9;
            sheet.Column(4 + group * 3).Width = 11;
        }

        var (prefix, names) = SalesTrackerEmailBody.ShortNames(lines.Products.Select(product => product.Name).ToList());
        TitleBar(sheet, lastCol, $"{lines.Name.ToUpperInvariant()} · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, $"Units{(prefix.Length > 0 ? $" of {prefix}" : string.Empty)} sold at every shop and vending centre"
            + (tracker.IsFinal ? " on the month's last day and over the month" : $" on {labels.DayShort} and over the month so far")
            + ". Value is dollar sales to date before VAT.");
        sheet.Row(3).Height = 6;

        var groups = names.Select((name, index) => (2 + index * 3, 4 + index * 3, name)).ToList();
        groups.Add((2 + count * 3, lastCol, count == 1 ? "All" : "All flavours"));
        Groups(sheet, groupRow, lastCol, [.. groups]);

        var headings = new List<string> { "Outlet" };
        for (var group = 0; group <= count; group++)
        {
            headings.AddRange([labels.DayShort, "To date", "Value"]);
        }

        var starts = groups.Select(group => group.Item1).ToArray();
        Headings(sheet, headerRow, leftThrough: 1, groupStarts: starts, [.. headings]);

        var row = headerRow + 1;
        var figures = new List<int>();
        foreach (var (title, business) in new[] { ("Shops", SaleBusinesses.Shops), ("Vending", SaleBusinesses.Vending) })
        {
            var outlets = lines.Outlets.Where(outlet => outlet.Business == business).ToList();
            if (outlets.Count == 0)
            {
                continue;
            }

            Section(sheet, row++, lastCol, title);
            foreach (var outlet in outlets)
            {
                figures.Add(row);
                ProductRow(sheet, row++, lastCol, outlet, Band.None);
            }

            Spacer(sheet, row++);
        }

        // Any outlet of neither business still counts in the total, so it is listed too.
        foreach (var outlet in lines.Outlets.Where(outlet => outlet.Business is not (SaleBusinesses.Shops or SaleBusinesses.Vending)))
        {
            figures.Add(row);
            ProductRow(sheet, row++, lastCol, outlet, Band.None);
        }

        figures.Add(row);
        ProductRow(sheet, row, lastCol, lines.Total, Band.Grand);
        GroupRules(sheet, figures, starts);
        Print(sheet, groupRow, headerRow);
    }

    private static void ProductRow(IXLWorksheet sheet, int row, int lastCol, SalesTrackerProductOutlet outlet, Band band)
    {
        Row(sheet, row, lastCol, leftThrough: 1, band);
        Label(sheet.Cell(row, 1), outlet.Label, band);
        for (var index = 0; index < outlet.Cells.Count; index++)
        {
            var cell = outlet.Cells[index];
            PutUnits(sheet.Cell(row, 2 + index * 3), cell.DayUnits);
            PutUnits(sheet.Cell(row, 3 + index * 3), cell.MonthUnits);
            Put(sheet.Cell(row, 4 + index * 3), cell.MonthValueExclVat, MoneyOrDash);
            if (cell.MonthValueExclVat == 0m)
            {
                sheet.Cell(row, 4 + index * 3).Style.Font.FontColor = Faint;
            }
        }

        var all = 2 + outlet.Cells.Count * 3;
        PutUnits(sheet.Cell(row, all), outlet.DayUnits);
        PutUnits(sheet.Cell(row, all + 1), outlet.MonthUnits);
        Put(sheet.Cell(row, all + 2), outlet.MonthValueExclVat, MoneyOrDash);
        if (outlet.MonthValueExclVat == 0m)
        {
            sheet.Cell(row, all + 2).Style.Font.FontColor = Faint;
        }
    }

    // ── Top products ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The best sellers by dollar sales before VAT: every shop together and then each shop, every vending
    /// centre together and then each centre. Each list ends with the rest of the products and the total.
    /// </summary>
    private static void TopProducts(XLWorkbook workbook, SalesTrackerReport tracker, Labels labels)
    {
        // A rank · B code · C product · D–E the day · F–H the month.
        const int lastCol = 8;
        const int groupRow = 4;
        const int headerRow = 5;
        var top = tracker.TopProducts;

        var sheet = NewSheet(workbook, "Top products");
        Widths(sheet, 6, 11, 44, 10, 12, 11, 13, 10);
        TitleBar(sheet, lastCol, $"TOP PRODUCTS · {labels.Period.ToUpperInvariant()}", labels.Stamp);
        Note(sheet, 2, lastCol, $"The {top.Size} best sellers by dollar sales before VAT over the month{(tracker.IsFinal ? string.Empty : " so far")}: "
            + "every shop together, then each shop; every vending centre together, then each centre. Share is a product's part of the sales "
            + "in its list. Units count every sale, whatever its currency. Before VAT, so these come to less than the takings on the Summary.");
        sheet.Row(3).Height = 6;

        Groups(sheet, groupRow, lastCol, (4, 5, labels.DayShort), (6, lastCol, tracker.IsFinal ? "The month" : "Month to date"));
        Headings(sheet, headerRow, leftThrough: 3, groupStarts: [4, 6], "#", "Code", "Product", "Units", "Sales", "Units", "Sales", "Share");

        var row = headerRow + 1;
        var figures = new List<int>();
        foreach (var (title, business) in new[] { ("Shops", SaleBusinesses.Shops), ("Vending", SaleBusinesses.Vending) })
        {
            Section(sheet, row++, lastCol, title);
            Spacer(sheet, row++);
            foreach (var ranking in top.Rankings.Where(ranking => ranking.Business == business))
            {
                row = RankingBlock(sheet, row, lastCol, ranking, figures);
            }
        }

        GroupRules(sheet, figures, 4, 6);
        sheet.SheetView.FreezeRows(headerRow);
        Print(sheet, groupRow, headerRow);
    }

    /// <summary>One list: its outlet's name, the best sellers, the rest, and the total. Returns the row after it.</summary>
    private static int RankingBlock(IXLWorksheet sheet, int row, int lastCol, SalesTrackerProductRanking ranking, List<int> figures)
    {
        var head = sheet.Range(row, 1, row, lastCol);
        head.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        head.Style.Border.BottomBorderColor = StrongRule;
        head.Style.Alignment.Vertical = XLAlignmentVerticalValues.Bottom;
        sheet.Row(row).Height = 20;
        var title = sheet.Cell(row, 1).CreateRichText();
        title.AddText(ranking.Label).SetBold().SetFontSize(10.5).SetFontColor(Ink);
        var together = ranking.Business == SaleBusinesses.Vending ? "every centre together" : "every shop together";
        title.AddText($"   {(ranking.Code.Length > 0 ? ranking.Code : together)}").SetFontSize(9).SetFontColor(Faint);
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
            PutFaintZero(sheet.Cell(row, 5), product.DayValueExclVat);
            PutUnits(sheet.Cell(row, 6), product.MonthUnits);
            PutFaintZero(sheet.Cell(row, 7), product.MonthValueExclVat);
            Put(sheet.Cell(row, 8), product.SharePercent, Percent);
            row++;
        }

        // A bar behind each share, so the list reads at a glance.
        sheet.Range(first, 8, row - 1, 8).AddConditionalFormat().DataBar(ShareBar).Minimum(XLCFContentType.Number, 0).HighestValue();

        var others = ranking.ProductCount - ranking.Products.Count;
        if (others > 0)
        {
            figures.Add(row);
            Row(sheet, row, lastCol, leftThrough: 3, Band.None);
            sheet.Range(row, 1, row, lastCol).Style.Font.FontColor = Muted;
            var rest = sheet.Cell(row, 3);
            rest.Value = others == 1 ? "1 other product" : $"{others.ToString("N0", Invariant)} other products";
            rest.Style.Font.Italic = true;
            var monthValue = ranking.MonthValueExclVat - ranking.Products.Sum(product => product.MonthValueExclVat);
            PutUnits(sheet.Cell(row, 4), ranking.DayUnits - ranking.Products.Sum(product => product.DayUnits));
            PutFaintZero(sheet.Cell(row, 5), ranking.DayValueExclVat - ranking.Products.Sum(product => product.DayValueExclVat));
            PutUnits(sheet.Cell(row, 6), ranking.MonthUnits - ranking.Products.Sum(product => product.MonthUnits));
            PutFaintZero(sheet.Cell(row, 7), monthValue);
            Put(sheet.Cell(row, 8), SalesTrackerBuilder.Percent(monthValue, ranking.MonthValueExclVat), Percent);
            row++;
        }

        figures.Add(row);
        Row(sheet, row, lastCol, leftThrough: 3, Band.Total);
        sheet.Cell(row, 3).Value = ranking.ProductCount == 1 ? "1 product" : $"All {ranking.ProductCount.ToString("N0", Invariant)} products";
        PutUnits(sheet.Cell(row, 4), ranking.DayUnits);
        PutFaintZero(sheet.Cell(row, 5), ranking.DayValueExclVat);
        PutUnits(sheet.Cell(row, 6), ranking.MonthUnits);
        Put(sheet.Cell(row, 7), ranking.MonthValueExclVat, Money);
        Put(sheet.Cell(row, 8), ranking.MonthValueExclVat > 0m ? 100m : null, Percent);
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
        Print(sheet, headerRow, headerRow);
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

    private static string Hex(XLColor color) => $"{color.Color.R:X2}{color.Color.G:X2}{color.Color.B:X2}";

    /// <summary>A name cut to fit a chart's axis.</summary>
    private static string Shorten(string text, int length) => text.Length <= length ? text : $"{text[..(length - 1)].TrimEnd()}…";

    private static string Usd(decimal amount) => $"${amount.ToString("N0", Invariant)}";

    private static string Business(string business) => business switch
    {
        SaleBusinesses.Shops => "Shops",
        SaleBusinesses.Vending => "Vending",
        _ => "All"
    };
}
