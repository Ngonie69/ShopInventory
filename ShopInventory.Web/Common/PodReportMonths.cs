using System.Globalization;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Common;

/// <summary>One calendar month of a POD report.</summary>
/// <param name="Label">What the month is called, for example "Jan 2026".</param>
/// <param name="Items">Its invoices, by invoice date.</param>
public sealed record PodReportMonth(string Label, IReadOnlyList<PodUploadStatusItem> Items)
{
    public int UploadedCount => Items.Count(item => item.HasPod);

    public int MissingCount => Items.Count(item => !item.HasPod);
}

/// <summary>Splits a year's POD report into its calendar months.</summary>
public static class PodReportMonths
{
    /// <summary>
    /// The invoices dated outside the period. The emailed report carries an earlier invoice when a credit
    /// note was raised against it within the period, so without this the months would not add up to the
    /// report's own total.
    /// </summary>
    public const string OutsidePeriodLabel = "Outside period";

    /// <summary>
    /// Whether the report covers a year, or a year so far: 1 January to a later month of the same year.
    /// </summary>
    public static bool CoversYear(PodUploadStatusReport report) =>
        TryParseDate(report.FromDate, out var from)
        && TryParseDate(report.ToDate, out var to)
        && from is { Month: 1, Day: 1 }
        && to.Year == from.Year
        && to.Month > 1;

    /// <summary>
    /// Every month of the period in order, a month with no invoices included, then the invoices dated
    /// outside it when there are any.
    /// </summary>
    public static IReadOnlyList<PodReportMonth> Split(PodUploadStatusReport report)
    {
        if (!TryParseDate(report.FromDate, out var from) || !TryParseDate(report.ToDate, out var to))
            return [];

        var byMonth = report.Items.ToLookup(item =>
            TryParseDate(item.DocDate, out var date) && date >= from && date <= to
                ? new DateTime(date.Year, date.Month, 1)
                : (DateTime?)null);

        var months = new List<PodReportMonth>();
        for (var month = new DateTime(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
        {
            months.Add(new PodReportMonth(
                month.ToString("MMM yyyy", CultureInfo.InvariantCulture),
                byMonth[month].ToList()));
        }

        var outside = byMonth[null].ToList();
        if (outside.Count > 0)
            months.Add(new PodReportMonth(OutsidePeriodLabel, outside));

        return months;
    }

    private static bool TryParseDate(string? value, out DateTime date)
    {
        var parsed = DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        date = date.Date;
        return parsed;
    }
}
