using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>The spans <see cref="PodDateFilter"/> offers. One that is a number is that many days, today being the last.</summary>
internal static class PodDateSpan
{
    public const string Any = "";
    public const string Chosen = "range";

    public static readonly NocturneSelectOption<string>[] Options =
    [
        new(Any, "Any date") { IsUnset = true, RuleAfter = true },
        new("1", "Today"),
        new("7", "Last 7 days"),
        new("30", "Last 30 days"),
        new(Chosen, "Choose dates…")
    ];

    public static bool Includes(string span, DateTime? from, DateTime? to, DateTime day)
    {
        if (span == Chosen)
        {
            return (from is null || day.Date >= from.Value.Date) && (to is null || day.Date <= to.Value.Date);
        }

        if (!int.TryParse(span, out var days))
        {
            return true;
        }

        var today = IAuditService.ToCAT(DateTime.UtcNow).Date;
        return day.Date <= today && day.Date > today.AddDays(-days);
    }
}
