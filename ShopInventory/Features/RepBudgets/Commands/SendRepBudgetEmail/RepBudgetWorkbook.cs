using System.Globalization;
using ClosedXML.Excel;
using ShopInventory.Features.RepBudgets.Queries.GetRepBudgetReport;

namespace ShopInventory.Features.RepBudgets.Commands.SendRepBudgetEmail;

/// <summary>
/// The budget report as a workbook: a summary sheet of every rep and chain, then one sheet per chain laid
/// out as its budget workbook is — store, last month's actual, the month's budget, actual to date, budget to
/// date, and the variances.
/// </summary>
public static class RepBudgetWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const string MoneyFormat = "#,##0.00;[Red]-#,##0.00";
    private const string PercentFormat = "0.0\"%\"";

    public static string FileName(RepBudgetReport report) =>
        $"Rep budgets {report.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.xlsx";

    public static byte[] Build(RepBudgetReport report)
    {
        using var workbook = new XLWorkbook();
        Summary(workbook, report);

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Summary" };
        foreach (var chain in report.Reps.SelectMany(rep => rep.Chains))
        {
            ChainSheet(workbook, report, chain, SheetName(chain.Name, used));
        }

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void Summary(XLWorkbook workbook, RepBudgetReport report)
    {
        var sheet = workbook.Worksheets.Add("Summary");
        sheet.Cell(1, 1).Value = $"{report.Month.ToString("MMMM yyyy", CultureInfo.InvariantCulture)} budget to {report.AsOf.ToString("d/M", CultureInfo.InvariantCulture)}";
        sheet.Cell(1, 1).Style.Font.Bold = true;
        sheet.Cell(1, 1).Style.Font.FontSize = 14;
        sheet.Cell(2, 1).Value = $"Day {report.DaysElapsed} of {report.DaysInMonth} · SAP invoices less credit notes, before VAT";

        var row = 4;
        Headings(sheet, row, "Rep / chain", report);
        foreach (var rep in report.Reps)
        {
            row++;
            Figures(sheet, row, rep.Name, rep.Total, bold: true);
            foreach (var chain in rep.Chains)
            {
                row++;
                Figures(sheet, row, "    " + chain.Name, chain.Total, bold: false);
            }
        }

        row++;
        Figures(sheet, row, "Total", report.Total, bold: true);
        Finish(sheet, row);
    }

    private static void ChainSheet(XLWorkbook workbook, RepBudgetReport report, RepBudgetChainRow chain, string name)
    {
        var sheet = workbook.Worksheets.Add(name);
        sheet.Cell(1, 1).Value = $"{report.Month.ToString("MMMM", CultureInfo.InvariantCulture)} Budget";
        sheet.Cell(1, 1).Style.Font.Bold = true;
        sheet.Cell(1, 1).Style.Font.FontSize = 14;

        var row = 3;
        Headings(sheet, row, chain.Name, report);
        sheet.Cell(row, 14).Value = "SAP customer";
        foreach (var store in chain.Stores)
        {
            row++;
            Figures(sheet, row, store.Label, store.Figures, bold: false);
            sheet.Cell(row, 14).Value = store.CardCode ?? "not matched";
        }

        row++;
        Figures(sheet, row, "Total", chain.Total, bold: true);
        Finish(sheet, row);
    }

    private static void Headings(IXLWorksheet sheet, int row, string first, RepBudgetReport report)
    {
        var month = report.Month.ToString("MMM", CultureInfo.InvariantCulture);
        var previous = report.PreviousMonth.ToString("MMM", CultureInfo.InvariantCulture);
        var to = report.AsOf.ToString("d/M", CultureInfo.InvariantCulture);
        string[] headings =
        [
            first, $"{previous} Actual", $"{month} Budget", $"{month} Actual to {to}", "Cum Budget", "Var to Cum Budget",
            "% to Date", "Var to Budget", "% of Budget", "Needed / Day", "Projected Month", $"Sales on {to}", "Credit Notes"
        ];

        for (var column = 0; column < headings.Length; column++)
        {
            var cell = sheet.Cell(row, column + 1);
            cell.Value = headings[column];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#e8eef2");
            cell.Style.Alignment.WrapText = true;
        }
    }

    private static void Figures(IXLWorksheet sheet, int row, string label, RepBudgetFigures figures, bool bold)
    {
        sheet.Cell(row, 1).Value = label;
        Money(sheet.Cell(row, 2), figures.LastMonthActual);
        Money(sheet.Cell(row, 3), figures.Budget);
        Money(sheet.Cell(row, 4), figures.ActualToDate);
        Money(sheet.Cell(row, 5), figures.BudgetToDate);
        Money(sheet.Cell(row, 6), figures.VarianceToDate);
        PercentCell(sheet.Cell(row, 7), figures.PercentToDate);
        Money(sheet.Cell(row, 8), figures.VarianceToBudget);
        PercentCell(sheet.Cell(row, 9), figures.PercentOfBudget);
        Money(sheet.Cell(row, 10), figures.RequiredPerDay);
        Money(sheet.Cell(row, 11), figures.ProjectedMonth);
        Money(sheet.Cell(row, 12), figures.ActualOnDay);
        Money(sheet.Cell(row, 13), figures.CreditedToDate);

        if (bold)
        {
            sheet.Range(row, 1, row, 13).Style.Font.Bold = true;
            sheet.Range(row, 1, row, 13).Style.Border.TopBorder = XLBorderStyleValues.Thin;
        }
    }

    private static void Money(IXLCell cell, decimal? value)
    {
        if (value is { } amount)
        {
            cell.Value = amount;
            cell.Style.NumberFormat.Format = MoneyFormat;
        }
    }

    private static void PercentCell(IXLCell cell, decimal? value)
    {
        if (value is { } percent)
        {
            cell.Value = percent;
            cell.Style.NumberFormat.Format = PercentFormat;
        }
    }

    private static void Finish(IXLWorksheet sheet, int lastRow)
    {
        sheet.Column(1).Width = 38;
        for (var column = 2; column <= 14; column++)
        {
            sheet.Column(column).Width = 14;
        }

        sheet.SheetView.FreezeRows(lastRow > 4 ? 4 : 3);
        sheet.SheetView.FreezeColumns(1);
    }

    /// <summary>A sheet name Excel accepts: no <c>: \ / ? * [ ]</c>, at most 31 characters, and not one already used.</summary>
    internal static string SheetName(string name, HashSet<string> used)
    {
        var clean = System.Text.RegularExpressions.Regex.Replace(
            new string(name.Select(c => ":\\/?*[]".Contains(c) ? ' ' : c).ToArray()), @"\s+", " ").Trim();
        if (clean.Length == 0)
        {
            clean = "Chain";
        }

        clean = clean.Length > 31 ? clean[..31].Trim() : clean;
        var candidate = clean;
        for (var suffix = 2; !used.Add(candidate); suffix++)
        {
            var tail = $" ({suffix})";
            candidate = (clean.Length + tail.Length > 31 ? clean[..(31 - tail.Length)] : clean) + tail;
        }

        return candidate;
    }
}
