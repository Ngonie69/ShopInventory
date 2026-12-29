namespace ShopInventory.Web.Common;

/// <summary>A period the van statements page offers at a press.</summary>
/// <param name="Label">What the button says.</param>
/// <param name="From">The first day, inclusive.</param>
/// <param name="To">The last day, inclusive.</param>
public sealed record VanStatementPeriod(string Label, DateTime From, DateTime To)
{
    /// <summary>The offered periods, the one the page opens on first.</summary>
    /// <remarks>
    /// Whole calendar months, because that is what a van's account is checked by. Nothing longer than
    /// three of them: a van is invoiced for every sale it makes, and the API gives SAP thirty seconds to
    /// return a statement's lines.
    /// </remarks>
    /// <param name="today">Today in Harare.</param>
    public static IReadOnlyList<VanStatementPeriod> QuickRanges(DateTime today)
    {
        var monthStart = new DateTime(today.Year, today.Month, 1);

        return
        [
            new("This month", monthStart, today.Date),
            new("Last month", monthStart.AddMonths(-1), monthStart.AddDays(-1)),
            new("Last 3 months", monthStart.AddMonths(-2), today.Date)
        ];
    }
}
