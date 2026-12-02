using System.Globalization;
using Microsoft.AspNetCore.Components;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

public partial class VanSalesTargets
{
    [Inject] private IVanSalesReportService VanSalesReportService { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "month")] private string? MonthQuery { get; set; }

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    private DateTime month;
    private VanMonthTargets? targets;
    private List<Row> rows = [];
    private bool isLoading = true;
    private bool isSaving;
    private string? error;
    private string? status;

    private static DateTime ThisMonth => new(VanReportPeriod.TodayCat.Year, VanReportPeriod.TodayCat.Month, 1);

    /// <summary>Opens on the month a link names (<c>?month=2026-12</c>), else this one.</summary>
    protected override async Task OnInitializedAsync()
    {
        month = DateTime.TryParseExact(MonthQuery, "yyyy-MM", Invariant, DateTimeStyles.None, out var named)
            ? named
            : ThisMonth;

        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        isLoading = true;
        error = null;

        try
        {
            var result = await VanSalesReportService.GetMonthTargetsAsync(month);
            if (result.Value is { } value)
            {
                Show(value);
            }
            else
            {
                // Never last month's figures under this month's name.
                targets = null;
                rows = [];
                error = $"The targets could not be read: {result.Error}";
            }
        }
        finally
        {
            isLoading = false;
        }
    }

    private void Show(VanMonthTargets value)
    {
        targets = value;
        month = value.Month.Date;
        rows = value.Routes.Select(Row.From).ToList();
    }

    private Task MoveAsync(int months) => GoToAsync(month.AddMonths(months));

    private async Task GoToAsync(DateTime next)
    {
        if (IsDirty)
        {
            error = $"Save or undo {month.ToString("MMMM", Invariant)}'s changes before moving to another month.";
            return;
        }

        status = null;
        month = next;
        Navigation.NavigateTo(
            Navigation.GetUriWithQueryParameter("month", month.ToString("yyyy-MM", Invariant)),
            forceLoad: false,
            replace: true);
        await LoadAsync();
    }

    private bool IsDirty => rows.Any(row => row.IsChanged);

    /// <summary>What the live trucks would owe with the page as it stands, saved or not.</summary>
    private decimal? DraftTotal => SumOrNull(rows.Where(row => row.IsLive).Select(row => row.Effective));

    private async Task SaveAsync()
    {
        var changed = rows.Where(row => row.IsChanged).ToList();
        if (changed.Count == 0)
        {
            return;
        }

        if (changed.FirstOrDefault(row => row.Draft is < 0) is { } negative)
        {
            error = $"{negative.Name}: a target cannot be negative. Leave it blank to clear it.";
            return;
        }

        isSaving = true;
        error = null;
        status = null;

        try
        {
            var (saved, refusal) = await VanSalesReportService.SaveMonthTargetsAsync(
                month,
                changed.Select(row => new VanRouteMonthTargetInput(row.RouteId, row.Draft is > 0 ? row.Draft : null)).ToList());

            if (saved is null)
            {
                error = $"{month.ToString("MMMM yyyy", Invariant)} was not saved. {refusal}";
                return;
            }

            Show(saved);
            status = $"{month.ToString("MMMM yyyy", Invariant)} saved: {changed.Count} truck{(changed.Count == 1 ? string.Empty : "s")} changed. " +
                     "The reports read the new targets from now on.";
        }
        finally
        {
            isSaving = false;
        }
    }

    /// <summary>Puts last month's own targets into this month's boxes, to be checked and saved.</summary>
    private async Task CopyPreviousAsync()
    {
        var previous = month.AddMonths(-1);
        var previousName = previous.ToString("MMMM", Invariant);
        error = null;
        status = null;

        var result = await VanSalesReportService.GetMonthTargetsAsync(previous);
        if (result.Value is not { } earlier)
        {
            error = $"{previousName}'s targets could not be read: {result.Error}";
            return;
        }

        var copied = 0;
        foreach (var row in rows)
        {
            if (earlier.Routes.FirstOrDefault(route => route.RouteId == row.RouteId)?.MonthTarget is { } target)
            {
                row.Draft = target;
                copied++;
            }
        }

        status = copied == 0
            ? $"{previousName} has no targets of its own to copy; its trucks were held to their daily targets."
            : $"Copied {copied} truck{(copied == 1 ? string.Empty : "s")}' targets from {previousName}. Check them, then save {month.ToString("MMMM", Invariant)}.";
    }

    /// <summary>Writes each blank truck's daily-target month into its box, as a starting point to change.</summary>
    private void FillFromDaily()
    {
        error = null;
        var filled = 0;

        foreach (var row in rows.Where(row => row.IsLive && row.Draft is null && row.FromDailyTarget is not null))
        {
            row.Draft = row.FromDailyTarget;
            filled++;
        }

        status = filled == 0
            ? "Every live truck already has a figure."
            : $"Filled {filled} truck{(filled == 1 ? string.Empty : "s")} from their daily targets. Change any, then save {month.ToString("MMMM", Invariant)}.";
    }

    private void Undo()
    {
        foreach (var row in rows)
        {
            row.Draft = row.Saved;
        }

        error = null;
        status = null;
    }

    // — Formatting ————————————————————————————————————————————————————————————————————————————

    private static string Money(decimal? amount) => amount is { } value ? value.ToString("$#,##0", Us) : "—";

    private static decimal? BeforeVat(decimal? withVat) => VanManagementReport.BeforeVat(withVat);

    private static string Stamp(DateTime? utc) =>
        utc is { } value ? PodScheduleTime.ToLocal(value).ToString("d MMM HH:mm", Invariant) : string.Empty;

    private static decimal? SumOrNull(IEnumerable<decimal?> values)
    {
        decimal? total = null;
        foreach (var value in values)
        {
            if (value is { } amount)
            {
                total = (total ?? 0m) + amount;
            }
        }

        return total;
    }

    /// <summary>One truck's month as the page edits it: what is saved, and what is in the box.</summary>
    private sealed class Row
    {
        public int RouteId { get; init; }
        public string Code { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string? Territory { get; init; }
        public bool IsLive { get; init; }
        public decimal? DailySalesTarget { get; init; }
        public decimal? FromDailyTarget { get; init; }
        public decimal? Saved { get; init; }
        public string? UpdatedByName { get; init; }
        public DateTime? UpdatedAtUtc { get; init; }

        /// <summary>What is in the box; null for blank.</summary>
        public decimal? Draft { get; set; }

        public static Row From(VanRouteMonthTarget route) => new()
        {
            RouteId = route.RouteId,
            Code = route.Code,
            Name = route.Name,
            Territory = route.Territory,
            IsLive = route.IsLive,
            DailySalesTarget = route.DailySalesTarget,
            FromDailyTarget = route.FromDailyTarget,
            Saved = route.MonthTarget,
            Draft = route.MonthTarget,
            UpdatedByName = route.UpdatedByName,
            UpdatedAtUtc = route.UpdatedAtUtc
        };

        /// <summary>Zero is a cleared target, the same as blank.</summary>
        private static decimal? Normalise(decimal? value) => value is > 0 or < 0 ? decimal.Round(value.Value, 2) : null;

        public bool IsChanged => Normalise(Draft) != Normalise(Saved);

        /// <summary>What the reports would hold the truck to: the box, else the daily target's month.</summary>
        public decimal? Effective => Draft is > 0 ? Draft : FromDailyTarget;

        public void Read(string? text) =>
            Draft = decimal.TryParse(text, NumberStyles.Number, Invariant, out var value) ? value : null;
    }
}
