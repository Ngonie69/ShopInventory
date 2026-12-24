using ClosedXML.Excel;
using ErrorOr;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Features.RouteCustomers;

/// <summary>
/// Reads the office's "Customer Database per Route" workbook: a sheet per truck, a column of outlet
/// names under each weekday heading, and the calling order in the SEQ column beside it.
/// </summary>
/// <remarks>
/// <para>
/// The workbook is kept by hand and is not a template, so this reads it the way a person does rather
/// than by fixed cell positions. A weekday heading in the first few rows starts a column; the names
/// below it, down to the first long gap, are that day's calls. The SEQ number is
/// whatever number sits in the next column on the same row — one sheet has no SEQ heading at all.
/// </para>
/// <para>
/// Nothing here decides which shop a name means. That needs the van's customer list, which only the
/// API holds; this only turns cells into outlets. And nothing is dropped without saying so: a column
/// with no weekday, a weekday heading used twice on one sheet, and names stranded below a gap are each
/// reported in <see cref="RouteScheduleSheetModel.Skipped"/> for the page to show.
/// </para>
/// <para>
/// Rows with no SEQ number are kept. Most are area headings ("Zengeza 3", "Unit F") that will match no
/// shop, but some are shops somebody forgot to number, and only the match can tell them apart.
/// </para>
/// <para>
/// The upcountry workbooks (a file per truck, a sheet per trip) are laid out more ways, all read here. One
/// heading may stand for two days ("TUESDAY &amp; WEDNESDAY"). The heading may be over the outlet id, the
/// contact's title or a "✅active" mark, with the names in the column to either side: "Outlet Name" says
/// which where it is written. The number may come after the contact's name and phone, or not at all, when
/// the mark, the contact's title or the place in the list stands in for it. A second list may be set to the
/// right of a day's own, with marks of its own.
/// </para>
/// <para>
/// A shop marked 🚫 is one the office does not call on, the opposite of its "✅active". It is left out and
/// said to be.
/// </para>
/// </remarks>
public static class RouteScheduleWorkbook
{
    /// <summary>How many rows from the top a weekday heading is looked for in.</summary>
    public const int HeaderSearchRows = 5;

    /// <summary>A run of this many blank rows ends a day's list. Single blank lines inside a list are common.</summary>
    public const int GapRows = 5;

    private static readonly Dictionary<string, DayOfWeek> Weekdays = new(StringComparer.Ordinal)
    {
        ["monday"] = DayOfWeek.Monday,
        ["tuesday"] = DayOfWeek.Tuesday,
        ["wednesday"] = DayOfWeek.Wednesday,
        ["thursday"] = DayOfWeek.Thursday,
        ["friday"] = DayOfWeek.Friday,
        ["saturday"] = DayOfWeek.Saturday,
        ["sunday"] = DayOfWeek.Sunday,
    };

    /// <summary>The words of the summary block some sheets keep at the foot of a column.</summary>
    private static readonly HashSet<string> SummaryWords = new(StringComparer.Ordinal)
    {
        "total", "comments", "started", "current", "decline",
    };

    /// <summary>
    /// The summary words that end a list when met inside it. Not <c>total</c>: a Total service station
    /// is a shop, and sits in the CZA Tuesday list with a SEQ number of its own. The summary block's
    /// own "Total" line always comes after a gap, which ends the list first.
    /// </summary>
    private static readonly HashSet<string> EndWords = new(StringComparer.Ordinal)
    {
        "comments", "started", "current", "decline",
    };

    /// <summary>Column headings and the contact's title, which are not names of outlets.</summary>
    private static readonly HashSet<string> LabelWords = new(StringComparer.Ordinal)
    {
        "outletid", "outletname", "title", "tittle", "contactname", "contactnumber", "seq", "owner", "buyer", "manager",
    };

    /// <summary>The contact's title. Beside a name it makes it a shop: an area heading has no contact.</summary>
    private static readonly HashSet<string> ContactTitles = new(StringComparer.Ordinal) { "owner", "buyer", "manager" };

    private const string NotCalledOn = "🚫";

    /// <summary>How far right of a name its number may be: past the title, the contact's name, the phone and a blank.</summary>
    private const int SequenceSearchColumns = 5;

    /// <summary>The highest number that is a place in a list. A phone number is far above it.</summary>
    private const int MaximumSequence = 999;

    public static ErrorOr<RouteScheduleWorkbookModel> Read(Stream content)
    {
        XLWorkbook workbook;
        try
        {
            workbook = new XLWorkbook(content);
        }
        catch (Exception)
        {
            return Errors.RouteSchedule.FileUnreadable;
        }

        using (workbook)
        {
            var result = new RouteScheduleWorkbookModel();

            foreach (var sheet in workbook.Worksheets)
            {
                if (ReadSheet(sheet) is { } read)
                {
                    result.Sheets.Add(read);
                }
            }

            return result.Sheets.Any(sheet => sheet.Outlets.Count > 0)
                ? result
                : Errors.RouteSchedule.NoWeekdays;
        }
    }

    private static RouteScheduleSheetModel? ReadSheet(IXLWorksheet sheet)
    {
        var lastRow = sheet.LastRowUsed()?.RowNumber() ?? 0;
        var lastColumn = sheet.LastColumnUsed()?.ColumnNumber() ?? 0;

        if (lastRow == 0)
        {
            return null;
        }

        var read = new RouteScheduleSheetModel { Name = sheet.Name.Trim() };
        var headerRows = Math.Min(lastRow, HeaderSearchRows);
        var seen = new HashSet<DayOfWeek>();
        var weekdayColumns = new HashSet<int>();
        var headings = new List<(int Row, int Column, IReadOnlyList<DayOfWeek> Days)>();

        for (var row = 1; row <= headerRows; row++)
        {
            for (var column = 1; column <= lastColumn; column++)
            {
                if (WeekdaysOf(sheet.Cell(row, column).GetString()) is { Count: > 0 } days)
                {
                    headings.Add((row, column, days));
                }
            }
        }

        foreach (var (row, headingColumn, days) in headings)
        {
            var column = NameColumn(sheet, row, headingColumn, headerRows, lastRow, headings.Select(other => other.Column).ToHashSet());

            weekdayColumns.Add(headingColumn);
            weekdayColumns.Add(column);

            var unread = days.Where(day => !seen.Add(day)).ToList();
            foreach (var day in unread)
            {
                read.Skipped.Add(
                    $"Column {ColumnLetter(column)} is a second {Title(day)} heading{FirstNameNote(sheet, row, column, lastRow)}. " +
                    "Only the first one was read; give this column its own weekday heading to include it.");
            }

            var toRead = days.Except(unread).ToList();
            if (toRead.Count > 0)
            {
                var nextHeading = headings.Where(other => other.Column > headingColumn).Select(other => other.Column).DefaultIfEmpty(lastColumn + 1).Min();
                ReadDays(sheet, read, toRead, row, column, nextHeading, lastRow);
            }
        }

        if (weekdayColumns.Count == 0)
        {
            read.Skipped.Add("No weekday heading was found in the first rows of this sheet, so nothing on it was read.");
            return read;
        }

        // A SEQ heading names the column of numbers beside a list of outlets. One whose outlet column
        // has no weekday heading is a list of calls on no stated day.
        for (var row = 1; row <= headerRows; row++)
        {
            for (var column = 2; column <= lastColumn; column++)
            {
                if (Key(sheet.Cell(row, column).GetString()) != "seq" || weekdayColumns.Contains(column - 1))
                {
                    continue;
                }

                var names = NamesBelow(sheet, row + 1, column - 1, lastRow);
                if (names.Count > 0)
                {
                    read.Skipped.Add(
                        $"Column {ColumnLetter(column - 1)} has {names.Count} names (first: “{names[0]}”) but no weekday heading. " +
                        "Put the day above it to include it.");
                }
            }
        }

        return read;
    }

    private static void ReadDays(
        IXLWorksheet sheet,
        RouteScheduleSheetModel read,
        IReadOnlyList<DayOfWeek> days,
        int headerRow,
        int column,
        int nextHeading,
        int lastRow)
    {
        var found = new List<(int Row, int Column, string Name, int? Sequence, bool Marked)>();
        var notCalledOn = new List<string>();
        var blankRun = 0;
        var row = headerRow + 1;

        for (; row <= lastRow; row++)
        {
            var text = sheet.Cell(row, column).GetFormattedString().Trim();

            if (!IsName(text))
            {
                if (++blankRun >= GapRows)
                {
                    break;
                }

                continue;
            }

            if (EndWords.Contains(Key(text)))
            {
                break;
            }

            blankRun = 0;

            var before = column > 1 ? sheet.Cell(row, column - 1).GetString() : string.Empty;
            if (before.Trim() == NotCalledOn)
            {
                notCalledOn.Add(text);
                continue;
            }

            var isShop = IsMark(before) || ContactTitles.Contains(Key(sheet.Cell(row, column + 1).GetString()));
            found.Add((row, column, text, SequenceBeside(sheet, row, column, nextHeading), isShop));
        }

        // A list set to the right of the day's own, told by its marks and still short of the next day.
        for (var aside = column + 1; aside + 1 < nextHeading; aside++)
        {
            for (var asideRow = headerRow + 1; asideRow <= lastRow; asideRow++)
            {
                var text = sheet.Cell(asideRow, aside + 1).GetFormattedString().Trim();
                if (IsMark(sheet.Cell(asideRow, aside).GetString()) && IsName(text))
                {
                    found.Add((asideRow, aside + 1, text, SequenceBeside(sheet, asideRow, aside + 1, nextHeading), true));
                }
            }
        }

        // Nothing numbered: the place in the list stands in, among the marked rows where any are marked.
        if (found.All(outlet => outlet.Sequence is null))
        {
            var anyMarked = found.Any(outlet => outlet.Marked);
            var place = 0;
            found = found
                .Select(outlet => !anyMarked || outlet.Marked ? outlet with { Sequence = ++place } : outlet)
                .ToList();
        }

        foreach (var day in days)
        {
            read.Outlets.AddRange(found.Select(outlet => new RouteScheduleOutletModel
            {
                Ref = $"{read.Name}!{ColumnLetter(outlet.Column)}{outlet.Row}",
                Name = outlet.Name,
                Day = day,
                Sequence = outlet.Sequence,
            }));
        }

        if (notCalledOn.Count > 0)
        {
            read.Skipped.Add(
                $"{notCalledOn.Count} {(notCalledOn.Count == 1 ? "shop" : "shops")} marked {NotCalledOn} in the {string.Join(" and ", days.Select(Title))} column: " +
                $"{string.Join(", ", notCalledOn)}. Take the mark off to include them.");
        }

        var stranded = NamesBelow(sheet, row + 1, column, lastRow);
        if (stranded.Count > 0)
        {
            read.Skipped.Add(
                $"{stranded.Count} names further down the {string.Join(" and ", days.Select(Title))} column, after a gap (first: “{stranded[0]}”), were not read. " +
                "Move them up into the list if they are calls on that day.");
        }
    }

    /// <summary>
    /// The column a weekday's outlets are in: the one headed "Outlet Name", else the heading's own, else the
    /// next when the heading's own holds the marks or no names. Never a column another weekday heads.
    /// </summary>
    private static int NameColumn(IXLWorksheet sheet, int headingRow, int heading, int headerRows, int lastRow, HashSet<int> headed)
    {
        int[] nearby = [heading, heading + 1, heading - 1];
        var labelled = nearby.FirstOrDefault(column =>
            column >= 1
            && (column == heading || !headed.Contains(column))
            && Enumerable.Range(headingRow + 1, headerRows).Any(row => Key(sheet.Cell(row, column).GetString()) == "outletname"));

        if (labelled > 0)
        {
            return labelled;
        }

        var holdsMarks = Enumerable.Range(headingRow + 1, lastRow - headingRow)
            .Select(row => sheet.Cell(row, heading).GetString())
            .Any(text => IsMark(text) || text.Trim() == NotCalledOn);

        return !headed.Contains(heading + 1)
               && (holdsMarks || NamesBelow(sheet, headingRow + 1, heading, lastRow).Count == 0)
               && NamesBelow(sheet, headingRow + 1, heading + 1, lastRow).Count > 0
            ? heading + 1
            : heading;
    }

    /// <summary>The names in a column from a row down, leaving out the summary block.</summary>
    private static List<string> NamesBelow(IXLWorksheet sheet, int fromRow, int column, int lastRow)
    {
        var names = new List<string>();

        for (var row = fromRow; row <= lastRow; row++)
        {
            var text = sheet.Cell(row, column).GetFormattedString().Trim();
            if (IsName(text) && !SummaryWords.Contains(Key(text)))
            {
                names.Add(text);
            }
        }

        return names;
    }

    private static string FirstNameNote(IXLWorksheet sheet, int headerRow, int column, int lastRow)
    {
        var names = NamesBelow(sheet, headerRow + 1, column, lastRow);
        return names.Count == 0 ? " with nothing under it" : $" with {names.Count} names under it (first: “{names[0]}”)";
    }

    /// <summary>A cell holds a name when it has a letter in it and is no label or mark. Numbers, dates and status icons do not.</summary>
    private static bool IsName(string text) => text.Any(char.IsLetter) && !LabelWords.Contains(Key(text)) && !IsMark(text);

    /// <summary>The "✅active" the office puts beside a customer it has checked.</summary>
    private static bool IsMark(string text) => Key(text) == "active";

    private static int? SequenceBeside(IXLWorksheet sheet, int row, int column, int nextHeading)
    {
        // Straight beside the name whatever it is, as the town sheets have it; further on only a small number.
        if (SequenceAt(sheet.Cell(row, column + 1)) is { } beside)
        {
            return beside;
        }

        for (var candidate = column + 2; candidate <= column + SequenceSearchColumns && candidate < nextHeading; candidate++)
        {
            if (SequenceAt(sheet.Cell(row, candidate)) is { } number and <= MaximumSequence)
            {
                return number;
            }
        }

        return null;
    }

    private static int? SequenceAt(IXLCell cell)
    {
        if (cell.DataType == XLDataType.Number)
        {
            var value = cell.GetDouble();
            return value >= 0 && value <= int.MaxValue && value == Math.Floor(value) ? (int)value : null;
        }

        return int.TryParse(cell.GetFormattedString().Trim(), out var parsed) && parsed >= 0 ? parsed : null;
    }

    /// <summary>The day a heading names, or each of the days ("TUESDAY &amp; WEDNESDAY"). Empty for anything else.</summary>
    private static IReadOnlyList<DayOfWeek> WeekdaysOf(string text)
    {
        var days = new List<DayOfWeek>();

        foreach (var word in text.Split([' ', '&', '/', ',', '+', '-', '\u00A0'], StringSplitOptions.RemoveEmptyEntries).Select(Key))
        {
            if (Weekdays.TryGetValue(word, out var day))
            {
                days.Add(day);
            }
            else if (word.Length > 0 && word != "and")
            {
                return [];
            }
        }

        return days.Distinct().ToList();
    }

    private static string Key(string text) =>
        new(text.Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());

    private static string Title(DayOfWeek day) => day.ToString();

    private static string ColumnLetter(int column) => XLHelper.GetColumnLetterFromNumber(column);
}
