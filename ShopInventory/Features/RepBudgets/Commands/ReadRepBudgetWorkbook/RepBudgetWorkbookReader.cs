using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using ErrorOr;
using ShopInventory.Common.Errors;
using ShopInventory.Features.RepBudgets.Commands.SaveRepBudgetChain;

namespace ShopInventory.Features.RepBudgets.Commands.ReadRepBudgetWorkbook;

/// <summary>One store row of a budget workbook.</summary>
/// <param name="SheetRow">The row number in the sheet, for pointing at it.</param>
/// <param name="Budget">The month's budget; none when the cell is empty or not a number.</param>
/// <param name="SheetActual">The month's actual as the workbook has it, when it has the column: a check against SAP's.</param>
public sealed record RepBudgetWorkbookLine(int SheetRow, string Label, decimal? Budget, decimal? SheetActual);

/// <summary>What a budget workbook says for one month.</summary>
/// <param name="ChainName">The heading over the store names: "Spar", "TM / Pick n Pay".</param>
public sealed record RepBudgetWorkbookSheet(
    string SheetName,
    string ChainName,
    string BudgetHeading,
    string? ActualHeading,
    List<RepBudgetWorkbookLine> Lines);

/// <summary>
/// Reads a month's store budgets out of a budget workbook laid out as the key-account ones are: a heading row
/// with the store names' column first and a "Dec Budget" column, a row per store, and a "Total" row.
/// </summary>
/// <remarks>
/// <para>
/// The heading is looked for in the first <see cref="HeadingRows"/> rows of each visible sheet, so an older
/// month's sheet left hidden in the workbook (as Spar's October one is) is passed over. A month's budget
/// heading is its name, or the first three letters of it, then "Bud": "Dec Budget", "December Bud", "Sept
/// Budget". "Cum Budget" is not one.
/// </para>
/// <para>
/// A budget worked out by a formula is read as the workbook last worked it out, never re-evaluated: what the
/// workbook shows is what is imported.
/// </para>
/// </remarks>
public static class RepBudgetWorkbookReader
{
    public const int HeadingRows = 20;

    public static ErrorOr<RepBudgetWorkbookSheet> Read(Stream content, DateTime month)
    {
        XLWorkbook workbook;
        try
        {
            workbook = new XLWorkbook(content);
        }
        catch (Exception)
        {
            return Errors.RepBudgets.WorkbookUnreadable;
        }

        using (workbook)
        {
            var budgetHeading = Heading(month, "bud");
            var actualHeading = Heading(month, "act");
            foreach (var sheet in workbook.Worksheets.Where(sheet => sheet.Visibility == XLWorksheetVisibility.Visible))
            {
                if (ReadSheet(sheet, budgetHeading, actualHeading) is { } found)
                {
                    return found;
                }
            }
        }

        return Errors.RepBudgets.WorkbookNoBudgetColumn(month.ToString("MMM", CultureInfo.InvariantCulture));
    }

    private static RepBudgetWorkbookSheet? ReadSheet(IXLWorksheet sheet, Regex budgetHeading, Regex actualHeading)
    {
        var used = sheet.RangeUsed();
        if (used is null)
        {
            return null;
        }

        var lastRow = used.LastRow().RowNumber();
        var lastColumn = used.LastColumn().ColumnNumber();
        for (var row = 1; row <= Math.Min(HeadingRows, lastRow); row++)
        {
            var budgetColumn = Enumerable.Range(1, lastColumn)
                .FirstOrDefault(column => budgetHeading.IsMatch(Text(sheet.Cell(row, column))));
            if (budgetColumn == 0)
            {
                continue;
            }

            var labelColumn = Enumerable.Range(1, budgetColumn - 1)
                .FirstOrDefault(column => Text(sheet.Cell(row, column)).Length > 0);
            if (labelColumn == 0)
            {
                continue;
            }

            var actualColumn = Enumerable.Range(budgetColumn + 1, Math.Max(0, lastColumn - budgetColumn))
                .FirstOrDefault(column => actualHeading.IsMatch(Text(sheet.Cell(row, column))));

            var lines = new List<RepBudgetWorkbookLine>();
            for (var line = row + 1; line <= lastRow; line++)
            {
                var label = Text(sheet.Cell(line, labelColumn));
                if (label.Length == 0)
                {
                    continue;
                }

                if (label.StartsWith("total", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                lines.Add(new RepBudgetWorkbookLine(
                    line,
                    label,
                    Number(sheet.Cell(line, budgetColumn)),
                    actualColumn == 0 ? null : Number(sheet.Cell(line, actualColumn))));
            }

            return new RepBudgetWorkbookSheet(
                sheet.Name,
                Text(sheet.Cell(row, labelColumn)),
                Text(sheet.Cell(row, budgetColumn)),
                actualColumn == 0 ? null : Text(sheet.Cell(row, actualColumn)),
                lines);
        }

        return null;
    }

    /// <summary>"Dec Budget", "December Bud.", "Sept Budget" — the month's name or its first three letters, then the word.</summary>
    private static Regex Heading(DateTime month, string word)
    {
        var abbreviation = month.ToString("MMM", CultureInfo.InvariantCulture)[..3];
        return new Regex($@"^{abbreviation}[a-z]*\.?\s+{word}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static XLCellValue Value(IXLCell cell) => cell.HasFormula ? cell.CachedValue : cell.Value;

    private static string Text(IXLCell cell)
    {
        var value = Value(cell);
        return value.IsText ? SaveRepBudgetChainHandler.Tidy(value.GetText()) : string.Empty;
    }

    private static decimal? Number(IXLCell cell)
    {
        var value = Value(cell);
        if (value.IsNumber)
        {
            return Math.Round((decimal)value.GetNumber(), 2, MidpointRounding.AwayFromZero);
        }

        return value.IsText && decimal.TryParse(value.GetText().Replace(",", string.Empty), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Round(parsed, 2, MidpointRounding.AwayFromZero)
            : null;
    }
}
