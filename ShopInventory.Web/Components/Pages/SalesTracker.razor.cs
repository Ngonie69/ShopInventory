using System.Globalization;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using ShopInventory.Web.Features.SalesTracker;
using ShopInventory.Web.Features.SalesTracker.Commands.SaveCounterMonthTargets;
using ShopInventory.Web.Features.SalesTracker.Commands.SendSalesTrackerEmail;
using ShopInventory.Web.Features.SalesTracker.Commands.UpdateSalesTrackerEmailSchedule;
using ShopInventory.Web.Features.SalesTracker.Queries.GetCounterMonthTargets;
using ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTracker;
using ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTrackerEmailSchedule;
using ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTrackerPreview;
using ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTrackerWorkbook;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>
/// The shop and vending sales tracker: its figures drawn on the page with the email as it goes out a click
/// away, each outlet's monthly target, and who gets the daily and month-end emails. Three tabs, each read
/// the first time it is opened.
/// </summary>
public partial class SalesTracker
{
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "tab")] private string? TabQuery { get; set; }
    [SupplyParameterFromQuery(Name = "month")] private string? MonthQuery { get; set; }

    private const string TrackerTab = "tracker";
    private const string TargetsTab = "targets";
    private const string EmailsTab = "emails";

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    private string tab = TrackerTab;

    private static DateTime TodayCat => VanReportPeriod.TodayCat;
    private static DateTime Yesterday => TodayCat.AddDays(-1);
    private static DateTime ThisMonth => new(TodayCat.Year, TodayCat.Month, 1);

    protected override async Task OnInitializedAsync()
    {
        tab = TabQuery?.Trim().ToLowerInvariant() is TargetsTab or EmailsTab ? TabQuery.Trim().ToLowerInvariant() : TrackerTab;
        targetMonth = DateTime.TryParseExact(MonthQuery, "yyyy-MM", Invariant, DateTimeStyles.None, out var named)
            ? named
            : ThisMonth;

        await LoadTabAsync();
    }

    private async Task OpenAsync(string next)
    {
        if (tab == next)
        {
            return;
        }

        tab = next;
        Navigation.NavigateTo(
            Navigation.GetUriWithQueryParameter("tab", next == TrackerTab ? null : next),
            forceLoad: false,
            replace: true);
        await LoadTabAsync();
    }

    /// <summary>Reads the open tab the first time it is shown; after that it keeps what it read.</summary>
    private async Task LoadTabAsync()
    {
        switch (tab)
        {
            case TargetsTab when targets is null && !targetsLoading:
                await LoadTargetsAsync();
                break;
            case EmailsTab when schedule is null && !scheduleLoading:
                await LoadScheduleAsync();
                break;
            case TrackerTab when report is null && !reportLoading:
                await LoadTrackerAsync();
                break;
        }
    }

    // — The tracker ———————————————————————————————————————————————————————————————————————————————

    private string cadence = SalesTrackerApi.Daily;
    private DateTime? day = Yesterday;

    // The figures, drawn on the page; and the email as it goes out, read only when asked for.
    private SalesTrackerReport? report;
    private SalesTrackerChart? chart;
    private bool reportLoading;
    private string? previewHtml;
    private bool previewLoading;
    private bool emailOpen;
    private string? previewError;
    private bool downloading;

    private bool Busy => reportLoading || previewLoading;

    /// <summary>The day the tracker shown runs to; a month-end view of the running month stops at yesterday.</summary>
    private DateTime AsOf => SalesTrackerApi.AsOf(cadence, day ?? Yesterday, TodayCat);

    private bool IsMonthly => cadence == SalesTrackerApi.Monthly;

    private async Task SetCadenceAsync(string next)
    {
        if (cadence == next)
        {
            return;
        }

        cadence = next;

        // Month end opens on the last month that has ended, as the email on the 1st does.
        if (next == SalesTrackerApi.Monthly && day is { } shown && shown.Year == TodayCat.Year && shown.Month == TodayCat.Month)
        {
            day = ThisMonth.AddDays(-1);
        }

        await LoadTrackerAsync();
    }

    private async Task OnDayChangedAsync(DateTime? next)
    {
        day = next ?? Yesterday;
        await LoadTrackerAsync();
    }

    private async Task StepAsync(int step)
    {
        var shown = day ?? Yesterday;
        day = IsMonthly ? new DateTime(shown.Year, shown.Month, 1).AddMonths(step).AddMonths(1).AddDays(-1) : shown.AddDays(step);
        await LoadTrackerAsync();
    }

    /// <summary>Today so far, as the 17:30 email sends it.</summary>
    private async Task ShowTodayAsync()
    {
        day = TodayCat;
        await LoadTrackerAsync();
    }

    /// <summary>A daily view steps as far as today, the day so far, as the 17:30 email sends it.</summary>
    private bool CanStepForward => IsMonthly
        ? new DateTime(AsOf.Year, AsOf.Month, 1) < ThisMonth
        : (day ?? Yesterday) < TodayCat;

    /// <summary>
    /// Reads the figures for the day or month chosen, and the email too while it is open. The figures already
    /// shown stay on the page, dimmed, until the new ones arrive, so stepping through days does not blank it.
    /// </summary>
    private async Task LoadTrackerAsync()
    {
        previewHtml = null;

        if (day is { } chosen && chosen.Date > TodayCat && !IsMonthly)
        {
            report = null;
            chart = null;
            previewError = "That day has not started yet. Pick today or earlier.";
            return;
        }

        reportLoading = true;
        previewError = null;

        try
        {
            var result = await Mediator.Send(new GetSalesTrackerQuery(AsOf));
            if (result.IsError)
            {
                // Never one day's figures under another day's name.
                report = null;
                chart = null;
                previewError = result.FirstError.Description;
                return;
            }

            report = result.Value;
            chart = SalesTrackerView.Chart(report);
        }
        finally
        {
            reportLoading = false;
        }

        if (emailOpen)
        {
            await LoadPreviewAsync();
        }
    }

    private async Task ToggleEmailAsync()
    {
        emailOpen = !emailOpen;
        if (emailOpen && previewHtml is null)
        {
            await LoadPreviewAsync();
        }
    }

    private async Task LoadPreviewAsync()
    {
        previewLoading = true;

        try
        {
            var result = await Mediator.Send(new GetSalesTrackerPreviewQuery(cadence, AsOf));
            if (result.IsError)
            {
                previewHtml = null;
                previewError = $"The email could not be built: {result.FirstError.Description}";
                return;
            }

            previewHtml = result.Value;
        }
        finally
        {
            previewLoading = false;
        }
    }

    /// <summary>The email in a page of its own, so the app's styles cannot reach it and it reads as it will in a mailbox.</summary>
    private string PreviewDocument =>
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{margin:0;padding:24px 16px;background:#ffffff;}</style></head><body>"
        + previewHtml
        + "</body></html>";

    private async Task DownloadAsync()
    {
        downloading = true;
        previewError = null;

        try
        {
            var asOf = AsOf;
            var result = await Mediator.Send(new GetSalesTrackerWorkbookQuery(asOf));
            if (result.IsError)
            {
                previewError = result.FirstError.Description;
                return;
            }

            var final = asOf == new DateTime(asOf.Year, asOf.Month, 1).AddMonths(1).AddDays(-1);
            var fileName = final
                ? $"sales-report-{asOf.ToString("yyyy-MM", Invariant)}.xlsx"
                : $"sales-tracker-{asOf.ToString("yyyy-MM-dd", Invariant)}.xlsx";
            await JS.InvokeVoidAsync("downloadFile", fileName, Convert.ToBase64String(result.Value));
        }
        finally
        {
            downloading = false;
        }
    }

    private string ShownLabel => IsMonthly
        ? AsOf == new DateTime(AsOf.Year, AsOf.Month, 1).AddMonths(1).AddDays(-1)
            ? $"{AsOf.ToString("MMMM yyyy", Invariant)}, final"
            : $"{AsOf.ToString("MMMM yyyy", Invariant)} to {AsOf.ToString("d MMM", Invariant)}"
        : AsOf.ToString("dddd d MMMM yyyy", Invariant);

    /// <summary>Where the month stands in days: how far in, how many left, or that the figures are final.</summary>
    private string? ShownDetail => report is null ? null
        : report.IsFinal ? $"All {report.DaysInMonth} days"
        : report.AsOf.Date == TodayCat
            ? $"Day {report.AsOf.Day} of {report.DaysInMonth} · today so far"
            : $"Day {report.AsOf.Day} of {report.DaysInMonth} · {Count(report.DaysInMonth - report.AsOf.Day, "day")} to go";

    /// <summary>The day the figures run to, as a card or a column heading names it.</summary>
    private string DayHeading(SalesTrackerReport tracker) =>
        tracker.AsOf.Date == TodayCat ? "Today so far" : tracker.AsOf.ToString("ddd d MMM", Invariant);

    private string MonthName(SalesTrackerReport tracker) => tracker.Month.ToString("MMMM", Invariant);

    /// <summary>What the group has sold a day on average this month.</summary>
    private static decimal? AveragePerDay(SalesTrackerOutlet outlet) =>
        outlet.TradingDaysElapsed > 0 ? decimal.Round(outlet.MonthToDate.Actual / outlet.TradingDaysElapsed, 2) : null;

    /// <summary>How much more (or less) each day from here needs than the days so far have averaged, as a percentage.</summary>
    private static decimal? Uplift(SalesTrackerOutlet outlet) =>
        outlet.RequiredPerTradingDay is { } needed && AveragePerDay(outlet) is > 0 and var average
            ? (needed / average - 1m) * 100m
            : null;

    /// <summary>Where the outlet should be by now as a share of its month: its target to date over the month's.</summary>
    private static decimal? Expected(SalesTrackerOutlet outlet) =>
        outlet.MonthToDate.Target is { } due && outlet.TargetInclVat is > 0 ? due / outlet.TargetInclVat.Value * 100m : null;

    /// <summary>
    /// The line under an outlet's name: its code and the days its target is spread over; under a business's
    /// total, the month's target.
    /// </summary>
    private static string OutletNote(SalesTrackerOutlet outlet, string? total) =>
        total is not null
            ? outlet.TargetInclVat is { } month ? $"{Money(month)} for the month" : "no target"
            : $"{outlet.Code} · " + (outlet.HasTarget ? $"{outlet.TargetDays} days" : "no target");

    /// <summary>A business's heading: how many outlets, and how far the business has come.</summary>
    private static string GroupNote(SalesTrackerReport tracker, int count, string noun, SalesTrackerOutlet subtotal)
    {
        var counted = Count(count, noun);
        if (!subtotal.HasTarget)
        {
            return counted;
        }

        return tracker.IsFinal
            ? $"{counted} · {Pct(subtotal.MonthAchievedPercent)} of target"
            : $"{counted} · {Pct(subtotal.MonthToDate.AchievedPercent)} of target to date · {Pct(subtotal.MonthAchievedPercent)} of the month";
    }

    /// <summary>A chart column's tooltip.</summary>
    private static string ColumnTitle(SalesTrackerChartDay column)
    {
        var date = column.Date.ToString("ddd d MMM", Invariant);
        return column.IsAhead ? $"{date}: still to come"
            : column.Target is > 0 ? $"{date}: {Money(column.Actual)} of the day's {Money(column.Target)} target"
            : $"{date}: {Money(column.Actual)}";
    }

    /// <summary>The day's achievement, "closed" on a day the outlet does not trade.</summary>
    private static string DayPercent(SalesTrackerOutlet outlet) =>
        outlet.Day.AchievedPercent is { } value ? Pct(value)
        : outlet.HasTarget && outlet.Day.Target == 0m ? "closed"
        : "—";

    /// <summary>Per trading day in the month just ended: its sales over the days it traded.</summary>
    private static decimal? PerTradingDay(SalesTrackerOutlet outlet) =>
        outlet.TradingDaysElapsed > 0 ? outlet.MonthToDate.Actual / outlet.TradingDaysElapsed : null;

    /// <summary>The best average days of the month, from vendors who sold on three days or more, as the email lists them.</summary>
    private static List<(string Centre, SalesTrackerVendor Vendor)> BestVendors(SalesTrackerReport tracker) =>
        tracker.Productivity
            .Where(row => row.Code.Length > 0)
            .SelectMany(row => row.Vendors.Where(vendor => vendor.DaysTraded >= 3).Select(vendor => (Centre: row.Label, Vendor: vendor)))
            .OrderByDescending(pair => pair.Vendor.AveragePerDay)
            .Take(5)
            .ToList();

    /// <summary>Each followed product, all outlets together, with its bar scaled to the best seller's month.</summary>
    private static List<(string Name, string Code, decimal Day, decimal Month, string Width)> Flavours(SalesTrackerReport tracker, out string prefix)
    {
        var lines = tracker.ProductLines;
        var (shared, names) = SalesTrackerView.ShortNames(lines.Products.Select(product => product.Name).ToList());
        prefix = shared;

        var rows = lines.Products
            .Select((product, index) =>
            {
                var cell = lines.Total.Cells.FirstOrDefault(cell => cell.ItemCode == product.ItemCode);
                return (Name: names[index], Code: product.ItemCode, Day: cell?.DayUnits ?? 0m, Month: cell?.MonthUnits ?? 0m);
            })
            .ToList();

        var top = rows.Count == 0 ? 0m : rows.Max(row => row.Month);
        return rows
            .Select(row => (row.Name, row.Code, row.Day, row.Month, SalesTrackerView.Width(top > 0m ? row.Month / top * 100m : 0m)))
            .ToList();
    }

    // — Targets ———————————————————————————————————————————————————————————————————————————————————

    private DateTime targetMonth;
    private CounterMonthTargets? targets;
    private List<TargetRow> targetRows = [];
    private bool targetsLoading;
    private bool targetsSaving;
    private string? targetsError;
    private string? targetsStatus;

    // The Shamiso units targets by shop and product: as saved, and as in their boxes.
    private Dictionary<(string Shop, string Item), decimal> savedUnits = [];
    private Dictionary<(string Shop, string Item), decimal> unitTargets = [];

    private async Task LoadTargetsAsync()
    {
        targetsLoading = true;
        targetsError = null;

        try
        {
            var result = await Mediator.Send(new GetCounterMonthTargetsQuery(targetMonth));
            if (result.IsError)
            {
                // Never last month's figures under this month's name.
                targets = null;
                targetRows = [];
                targetsError = $"The targets could not be read: {result.FirstError.Description}";
                return;
            }

            ShowTargets(result.Value);
        }
        finally
        {
            targetsLoading = false;
        }
    }

    private void ShowTargets(CounterMonthTargets value)
    {
        targets = value;
        targetMonth = value.Month.Date;
        targetRows = value.Outlets.Select(TargetRow.From).ToList();
        savedUnits = value.ProductLine.Targets
            .GroupBy(target => (target.OutletCode, target.ItemCode))
            .ToDictionary(group => group.Key, group => group.First().Units);
        unitTargets = new Dictionary<(string Shop, string Item), decimal>(savedUnits);
    }

    private bool UnitsChanged =>
        unitTargets.Count != savedUnits.Count
        || unitTargets.Any(pair => !savedUnits.TryGetValue(pair.Key, out var saved) || saved != pair.Value);

    private bool TargetsDirty => targetRows.Any(row => row.IsChanged) || UnitsChanged;

    private decimal? UnitsAt(string shop, string item) => unitTargets.TryGetValue((shop, item), out var units) ? units : null;

    private void ReadUnits(string shop, string item, string? text)
    {
        if (decimal.TryParse(text, NumberStyles.Number, Invariant, out var units) && units > 0)
        {
            unitTargets[(shop, item)] = decimal.Round(units, 2);
        }
        else
        {
            unitTargets.Remove((shop, item));
        }
    }

    private decimal? UnitsOfShop(string shop) => Total(unitTargets.Where(pair => pair.Key.Shop == shop).Select(pair => pair.Value));

    private decimal? UnitsOfItem(string item) => Total(unitTargets.Where(pair => pair.Key.Item == item).Select(pair => pair.Value));

    private static decimal? Total(IEnumerable<decimal> values)
    {
        var list = values.ToList();
        return list.Count == 0 ? null : list.Sum();
    }

    /// <summary>
    /// Shares the vending total out over the centres by their vendors, so every vendor has the same target:
    /// with VAT and, where given, before it. The last centre takes the cents the shares leave.
    /// </summary>
    private void ShareVendingByVendors()
    {
        var centres = RowsOf("vending").Where(row => row.Incl is > 0 && row.Vendors is > 0).ToList();
        var vendors = centres.Sum(row => row.Vendors!.Value);
        if (centres.Count == 0 || vendors == 0)
        {
            targetsError = "Give each vending centre with a target its vendors first.";
            return;
        }

        var incl = centres.Sum(row => row.Incl!.Value);
        decimal? excl = centres.All(row => ExclOf(row) is not null) ? centres.Sum(row => ExclOf(row)!.Value) : null;
        var counted = 0;
        decimal inclSoFar = 0m, exclSoFar = 0m;
        foreach (var row in centres)
        {
            counted += row.Vendors!.Value;
            var nextIncl = decimal.Round(incl * counted / vendors, 2);
            row.ReadIncl((nextIncl - inclSoFar).ToString(Invariant));
            inclSoFar = nextIncl;
            if (excl is { } before)
            {
                var nextExcl = decimal.Round(before * counted / vendors, 2);
                row.ReadExcl((nextExcl - exclSoFar).ToString(Invariant));
                exclSoFar = nextExcl;
            }
        }

        targetsError = null;
        targetsStatus = $"Shared {Money(incl)} over {vendors.ToString("N0", Invariant)} vendors: {Money(decimal.Round(incl / vendors, 2))} each. "
            + $"Check it, then save {targetMonth.ToString("MMMM", Invariant)}.";
    }

    /// <summary>A vendor's month at a centre: its target over its vendors.</summary>
    private static decimal? PerVendor(TargetRow row) => row.Incl is > 0 && row.Vendors is > 0 ? decimal.Round(row.Incl.Value / row.Vendors.Value, 2) : null;

    private Task MoveMonthAsync(int months) => GoToMonthAsync(targetMonth.AddMonths(months));

    private async Task GoToMonthAsync(DateTime next)
    {
        if (TargetsDirty)
        {
            targetsError = $"Save or undo {targetMonth.ToString("MMMM", Invariant)}'s changes before moving to another month.";
            return;
        }

        targetsStatus = null;
        targetMonth = next;
        Navigation.NavigateTo(
            Navigation.GetUriWithQueryParameter("month", targetMonth.ToString("yyyy-MM", Invariant)),
            forceLoad: false,
            replace: true);
        await LoadTargetsAsync();
    }

    private IEnumerable<TargetRow> RowsOf(string business) => targetRows.Where(row => row.Business == business);

    private static decimal? SumIncl(IEnumerable<TargetRow> rows)
    {
        decimal? total = null;
        foreach (var row in rows)
        {
            if (row.Incl is > 0)
            {
                total = (total ?? 0m) + row.Incl.Value;
            }
        }

        return total;
    }

    private decimal? SumExcl(IEnumerable<TargetRow> rows)
    {
        decimal? total = null;
        foreach (var row in rows)
        {
            if (ExclOf(row) is { } amount)
            {
                total = (total ?? 0m) + amount;
            }
        }

        return total;
    }

    /// <summary>The before-VAT figure as it would save: the box, else worked out from the with-VAT one.</summary>
    private decimal? ExclOf(TargetRow row) =>
        row.Incl is not > 0 ? null
        : row.Excl is > 0 ? row.Excl
        : targets is null ? null
        : decimal.Round(row.Incl.Value / (1 + targets.VatRate), 2);

    private int DaysOf(TargetRow row) => row.Days ?? targets?.DaysInMonth ?? 30;

    private decimal? PerDay(TargetRow row) => row.Incl is > 0 ? row.Incl / DaysOf(row) : null;

    /// <summary>The outlet's share of its business's target, as management's sheet shows it.</summary>
    private decimal? Share(TargetRow row) =>
        row.Incl is > 0 && SumIncl(RowsOf(row.Business)) is > 0 and var total ? row.Incl / total * 100m : null;

    /// <summary>A business's daily target: each outlet's own, added, as the tracker adds them.</summary>
    private decimal? PerDayOf(IEnumerable<TargetRow> rows)
    {
        decimal? total = null;
        foreach (var row in rows)
        {
            if (PerDay(row) is { } amount)
            {
                total = (total ?? 0m) + amount;
            }
        }

        return total;
    }

    private async Task SaveTargetsAsync()
    {
        if (targets is null || !TargetsDirty)
        {
            return;
        }

        foreach (var row in targetRows)
        {
            if (row.Incl is < 0)
            {
                targetsError = $"{row.Label}: a target cannot be negative. Leave it blank for no target.";
                return;
            }

            if (row.Incl is > 0 && ExclOf(row) > row.Incl)
            {
                targetsError = $"{row.Label}: the before-VAT target is more than the target with VAT.";
                return;
            }

            if (row.Days is { } days && (days < 1 || days > targets.DaysInMonth))
            {
                targetsError = $"{row.Label}: the days must be between 1 and {targets.DaysInMonth}.";
                return;
            }
        }

        var set = targetRows.Where(row => row.Incl is > 0).ToList();
        var cleared = targetRows.Count(row => row.IsSaved && row.Incl is not > 0);
        var changed = targetRows.Count(row => row.IsChanged);
        var unitsChanged = UnitsChanged;

        targetsSaving = true;
        targetsError = null;
        targetsStatus = null;

        try
        {
            var inputs = set
                .Select(row => new CounterMonthTargetInput(
                    row.Business,
                    row.Code,
                    row.Label,
                    row.Excl is > 0 ? row.Excl : null,
                    decimal.Round(row.Incl!.Value, 2),
                    row.Days,
                    RowsOf(row.Business).ToList().IndexOf(row) + 1,
                    row.Business == "vending" ? row.Vendors : null))
                .ToList();
            var unitInputs = unitTargets.Select(pair => new ProductLineUnitsInput(pair.Key.Shop, pair.Key.Item, pair.Value)).ToList();

            var result = await Mediator.Send(new SaveCounterMonthTargetsCommand(targetMonth, inputs, unitInputs));
            if (result.IsError)
            {
                targetsError = $"{targetMonth.ToString("MMMM yyyy", Invariant)} was not saved. {result.FirstError.Description}";
                return;
            }

            ShowTargets(result.Value);
            targetsStatus = $"{targetMonth.ToString("MMMM yyyy", Invariant)} saved: {Count(changed, "outlet")} changed"
                + (cleared > 0 ? $", {cleared} cleared" : string.Empty)
                + (unitsChanged ? $", the {result.Value.ProductLine.Name} units targets saved" : string.Empty)
                + ". The tracker and its emails read the new targets from now on.";

            // The tracker and its email were worked out on the old targets.
            report = null;
            chart = null;
            previewHtml = null;
        }
        finally
        {
            targetsSaving = false;
        }
    }

    /// <summary>Puts last month's targets into this month's boxes, to be checked and saved.</summary>
    private async Task CopyPreviousAsync()
    {
        var previous = targetMonth.AddMonths(-1);
        var previousName = previous.ToString("MMMM", Invariant);
        targetsError = null;
        targetsStatus = null;

        var result = await Mediator.Send(new GetCounterMonthTargetsQuery(previous));
        if (result.IsError)
        {
            targetsError = $"{previousName}'s targets could not be read: {result.FirstError.Description}";
            return;
        }

        var earlier = result.Value;
        var copied = 0;
        foreach (var target in earlier.ProductLine.Targets)
        {
            unitTargets[(target.OutletCode, target.ItemCode)] = target.Units;
        }

        foreach (var source in earlier.Outlets.Where(outlet => outlet.IsSaved && outlet.TargetInclVat is > 0))
        {
            var row = targetRows.FirstOrDefault(row => row.Business == source.Business && row.Code == source.Code);
            if (row is null)
            {
                row = TargetRow.From(source);
                row.ClearSaved();
                targetRows.Add(row);
            }

            row.Incl = source.TargetInclVat;
            row.Excl = source.TargetExclVat;
            row.Vendors = source.Vendors;
            row.ExclTouched = false;

            // A month spread over all its days stays spread over all of this one's.
            row.Days = source.TargetDays is { } days && days < earlier.DaysInMonth ? days : null;
            copied++;
        }

        targetsStatus = copied == 0
            ? $"{previousName} has no targets to copy."
            : $"Copied {Count(copied, "outlet")}' targets from {previousName}. Check them, then save {targetMonth.ToString("MMMM", Invariant)}.";
    }

    private void UndoTargets()
    {
        if (targets is not null)
        {
            ShowTargets(targets);
        }

        targetsError = null;
        targetsStatus = null;
    }

    // — Emails ————————————————————————————————————————————————————————————————————————————————————

    private SalesTrackerEmailSchedule? schedule;
    private bool scheduleLoading;
    private bool scheduleSaving;
    private bool dailyOn;
    private bool monthlyOn;
    private string recipientsText = string.Empty;
    private string ccText = string.Empty;
    private string bccText = string.Empty;
    private string? sending;
    private string? emailError;
    private string? emailStatus;

    private async Task LoadScheduleAsync()
    {
        scheduleLoading = true;
        emailError = null;

        try
        {
            var result = await Mediator.Send(new GetSalesTrackerEmailScheduleQuery());
            if (result.IsError)
            {
                emailError = $"The email settings could not be read: {result.FirstError.Description}";
                return;
            }

            ShowSchedule(result.Value);
        }
        finally
        {
            scheduleLoading = false;
        }
    }

    private void ShowSchedule(SalesTrackerEmailSchedule value)
    {
        schedule = value;
        dailyOn = value.DailyEnabled;
        monthlyOn = value.MonthlyEnabled;
        recipientsText = string.Join(Environment.NewLine, value.Recipients);
        ccText = string.Join(Environment.NewLine, value.Cc);
        bccText = string.Join(Environment.NewLine, value.Bcc);
    }

    private List<string> RecipientList => Addresses(recipientsText);

    private List<string> CcList => Addresses(ccText);

    private List<string> BccList => Addresses(bccText);

    private static List<string> Addresses(string text) => text
        .Split(['\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private bool ScheduleDirty => schedule is not null
        && (dailyOn != schedule.DailyEnabled
            || monthlyOn != schedule.MonthlyEnabled
            || !RecipientList.SequenceEqual(schedule.Recipients, StringComparer.OrdinalIgnoreCase)
            || !CcList.SequenceEqual(schedule.Cc, StringComparer.OrdinalIgnoreCase)
            || !BccList.SequenceEqual(schedule.Bcc, StringComparer.OrdinalIgnoreCase));

    /// <summary>"5 recipients", and how many are copied in when anyone is.</summary>
    private static string Audience(SalesTrackerEmailSchedule saved) =>
        Count(saved.Recipients.Count, "recipient")
            + (saved.Cc.Count == 0 ? string.Empty : $", {saved.Cc.Count} on CC")
            + (saved.Bcc.Count == 0 ? string.Empty : $", {saved.Bcc.Count} on BCC");

    private async Task SaveScheduleAsync()
    {
        scheduleSaving = true;
        emailError = null;
        emailStatus = null;

        try
        {
            var result = await Mediator.Send(new UpdateSalesTrackerEmailScheduleCommand(dailyOn, monthlyOn, RecipientList, CcList, BccList));
            if (result.IsError)
            {
                emailError = $"The email settings were not saved. {result.FirstError.Description}";
                return;
            }

            ShowSchedule(result.Value);
            emailStatus = (dailyOn, monthlyOn) switch
            {
                (false, false) => "Saved. Both emails are off.",
                (true, true) => $"Saved. The daily tracker and the month-end report go to {Audience(schedule!)}.",
                (true, false) => $"Saved. The daily tracker goes to {Audience(schedule!)}; the month-end report is off.",
                _ => $"Saved. The month-end report goes to {Audience(schedule!)}; the daily tracker is off."
            };
        }
        finally
        {
            scheduleSaving = false;
        }
    }

    private async Task SendNowAsync(string kind)
    {
        if (ScheduleDirty)
        {
            emailError = "Save the changes first: a send now goes to the saved addresses.";
            return;
        }

        sending = kind;
        emailError = null;
        emailStatus = null;

        try
        {
            var result = await Mediator.Send(new SendSalesTrackerEmailCommand(kind, null));
            if (result.IsError)
            {
                emailError = result.FirstError.Description;
                return;
            }

            var sent = result.Value;
            var what = kind == SalesTrackerApi.Monthly
                ? $"The {sent.AsOf.ToString("MMMM", Invariant)} report"
                : $"The tracker for {sent.AsOf.ToString("ddd d MMM", Invariant)}";

            if (sent.Skipped)
            {
                emailError = $"{what} was not sent. {sent.SkipReason}";
            }
            else if (sent.Failed.Count > 0)
            {
                emailError = $"{what} went to {Count(sent.SentTo.Count, "recipient")} but not to {string.Join(", ", sent.Failed)}.";
            }
            else
            {
                emailStatus = $"{what} went to {string.Join(", ", sent.SentTo)}.";
            }
        }
        finally
        {
            sending = null;
        }
    }

    // — Formatting ————————————————————————————————————————————————————————————————————————————————

    private static string Money(decimal? amount) => amount is { } value ? value.ToString("$#,##0.00", Us) : "—";

    private static string Whole(decimal? amount) => amount is { } value ? value.ToString("$#,##0", Us) : "—";

    private static string Percent(decimal? value) => value is { } share ? share.ToString("0.00", Invariant) + "%" : "—";

    /// <summary>A percentage to one place, as the email prints it.</summary>
    private static string Pct(decimal? value) => value is { } share ? share.ToString("0.0", Invariant) + "%" : "—";

    /// <summary>Money with its sign spelt out: a shortfall reads −$1.00, never ($1.00).</summary>
    private static string Signed(decimal? amount) =>
        amount is { } value ? (value < 0m ? "−" : "+") + Math.Abs(value).ToString("$#,##0.00", Us) : "—";

    private static string Units(decimal units) => units.ToString("#,##0.##", Invariant);

    private static string Height(decimal? percent) => (percent ?? 0m).ToString("0.##", Invariant) + "%";

    private static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? string.Empty : "s")}";

    private static string Stamp(DateTime? utc) =>
        utc is { } value ? PodScheduleTime.ToLocal(value).ToString("d MMM HH:mm", Invariant) : string.Empty;

    /// <summary>One outlet's month as the page edits it: what is saved, and what is in the boxes.</summary>
    private sealed class TargetRow
    {
        public string Business { get; init; } = string.Empty;
        public string Code { get; init; } = string.Empty;
        public string Label { get; init; } = string.Empty;
        public string? Hint { get; init; }
        public bool IsSaved { get; private set; }
        public decimal? SavedIncl { get; private set; }
        public decimal? SavedExcl { get; private set; }
        public int? SavedDays { get; private set; }
        public int? SavedVendors { get; private set; }
        public string? UpdatedByName { get; private set; }
        public DateTime? UpdatedAtUtc { get; private set; }

        public decimal? Incl { get; set; }
        public decimal? Excl { get; set; }
        public int? Days { get; set; }
        public int? Vendors { get; set; }

        /// <summary>
        /// Whether the before-VAT box was typed into since the page read it. Until it is, changing the with-VAT
        /// target empties it, so the before-VAT figure is worked out afresh rather than left behind from the
        /// old target.
        /// </summary>
        public bool ExclTouched { get; set; }

        public static TargetRow From(CounterMonthTargetRow row) => new()
        {
            Business = row.Business,
            Code = row.Code,
            Label = row.Label,
            Hint = row.Hint,
            IsSaved = row.IsSaved,
            SavedIncl = row.TargetInclVat,
            SavedExcl = row.TargetExclVat,
            SavedDays = row.TargetDays,
            UpdatedByName = row.UpdatedByName,
            UpdatedAtUtc = row.UpdatedAtUtc,
            Incl = row.TargetInclVat,
            Excl = row.TargetExclVat,
            Days = row.TargetDays,
            SavedVendors = row.Vendors,
            Vendors = row.Vendors
        };

        /// <summary>For an outlet copied in from another month: nothing of it is saved in this one.</summary>
        public void ClearSaved()
        {
            IsSaved = false;
            SavedIncl = SavedExcl = null;
            SavedDays = null;
            SavedVendors = null;
            UpdatedByName = null;
            UpdatedAtUtc = null;
        }

        private static decimal? Normalise(decimal? value) => value is > 0 or < 0 ? decimal.Round(value.Value, 2) : null;

        public bool IsChanged =>
            Normalise(Incl) != Normalise(SavedIncl)
            || (Incl is > 0 && (Normalise(Excl) != Normalise(SavedExcl) || Days != SavedDays || Vendors != SavedVendors));

        public void ReadIncl(string? text)
        {
            Incl = Parse(text);
            if (!ExclTouched)
            {
                // Back to the saved target, back to its own before-VAT figure, which may not be the rate's.
                Excl = Normalise(Incl) == Normalise(SavedIncl) ? SavedExcl : null;
            }
        }

        public void ReadExcl(string? text)
        {
            Excl = Parse(text);
            ExclTouched = Excl is not null;
        }

        public void ReadDays(string? text) =>
            Days = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) ? days : null;

        public void ReadVendors(string? text) =>
            Vendors = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var vendors) && vendors > 0 ? vendors : null;

        private static decimal? Parse(string? text) =>
            decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
