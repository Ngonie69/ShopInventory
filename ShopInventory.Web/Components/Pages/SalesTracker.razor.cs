using System.Globalization;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using ShopInventory.Web.Features.SalesTracker;
using ShopInventory.Web.Features.SalesTracker.Commands.SaveCounterMonthTargets;
using ShopInventory.Web.Features.SalesTracker.Commands.SendSalesTrackerEmail;
using ShopInventory.Web.Features.SalesTracker.Commands.UpdateSalesTrackerEmailSchedule;
using ShopInventory.Web.Features.SalesTracker.Queries.GetCounterMonthTargets;
using ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTrackerEmailSchedule;
using ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTrackerPreview;
using ShopInventory.Web.Features.SalesTracker.Queries.GetSalesTrackerWorkbook;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>
/// The shop and vending sales tracker: the email as it goes out, each outlet's monthly target, and who
/// gets the daily and month-end emails. Three tabs, each read the first time it is opened.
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
            case TrackerTab when previewHtml is null && !previewLoading:
                await LoadPreviewAsync();
                break;
        }
    }

    // — The tracker ———————————————————————————————————————————————————————————————————————————————

    private string cadence = SalesTrackerApi.Daily;
    private DateTime? day = Yesterday;
    private string? previewHtml;
    private string? previewError;
    private bool previewLoading;
    private bool downloading;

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

        await LoadPreviewAsync();
    }

    private async Task OnDayChangedAsync(DateTime? next)
    {
        day = next ?? Yesterday;
        await LoadPreviewAsync();
    }

    private async Task StepAsync(int step)
    {
        var shown = day ?? Yesterday;
        day = IsMonthly ? new DateTime(shown.Year, shown.Month, 1).AddMonths(step).AddMonths(1).AddDays(-1) : shown.AddDays(step);
        await LoadPreviewAsync();
    }

    /// <summary>A daily view steps as far as today, the day so far, as the 17:30 email sends it.</summary>
    private bool CanStepForward => IsMonthly
        ? new DateTime(AsOf.Year, AsOf.Month, 1) < ThisMonth
        : (day ?? Yesterday) < TodayCat;

    private async Task LoadPreviewAsync()
    {
        if (day is { } chosen && chosen.Date > TodayCat && !IsMonthly)
        {
            previewHtml = null;
            previewError = "That day has not started yet. Pick today or earlier.";
            return;
        }

        previewLoading = true;
        previewError = null;

        try
        {
            var result = await Mediator.Send(new GetSalesTrackerPreviewQuery(cadence, AsOf));
            if (result.IsError)
            {
                previewHtml = null;
                previewError = result.FirstError.Description;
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

    // — Targets ———————————————————————————————————————————————————————————————————————————————————

    private DateTime targetMonth;
    private CounterMonthTargets? targets;
    private List<TargetRow> targetRows = [];
    private bool targetsLoading;
    private bool targetsSaving;
    private string? targetsError;
    private string? targetsStatus;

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
    }

    private bool TargetsDirty => targetRows.Any(row => row.IsChanged);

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
                    RowsOf(row.Business).ToList().IndexOf(row) + 1))
                .ToList();

            var result = await Mediator.Send(new SaveCounterMonthTargetsCommand(targetMonth, inputs));
            if (result.IsError)
            {
                targetsError = $"{targetMonth.ToString("MMMM yyyy", Invariant)} was not saved. {result.FirstError.Description}";
                return;
            }

            ShowTargets(result.Value);
            targetsStatus = $"{targetMonth.ToString("MMMM yyyy", Invariant)} saved: {Count(changed, "outlet")} changed"
                + (cleared > 0 ? $", {cleared} cleared" : string.Empty)
                + ". The tracker and its emails read the new targets from now on.";

            // The preview was built on the old targets.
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
    }

    private List<string> RecipientList => recipientsText
        .Split(['\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private bool ScheduleDirty => schedule is not null
        && (dailyOn != schedule.DailyEnabled
            || monthlyOn != schedule.MonthlyEnabled
            || !RecipientList.SequenceEqual(schedule.Recipients, StringComparer.OrdinalIgnoreCase));

    private async Task SaveScheduleAsync()
    {
        scheduleSaving = true;
        emailError = null;
        emailStatus = null;

        try
        {
            var result = await Mediator.Send(new UpdateSalesTrackerEmailScheduleCommand(dailyOn, monthlyOn, RecipientList));
            if (result.IsError)
            {
                emailError = $"The email settings were not saved. {result.FirstError.Description}";
                return;
            }

            ShowSchedule(result.Value);
            emailStatus = (dailyOn, monthlyOn) switch
            {
                (false, false) => "Saved. Both emails are off.",
                (true, true) => $"Saved. The daily tracker and the month-end report go to {Count(schedule!.Recipients.Count, "recipient")}.",
                (true, false) => $"Saved. The daily tracker goes to {Count(schedule!.Recipients.Count, "recipient")}; the month-end report is off.",
                _ => $"Saved. The month-end report goes to {Count(schedule!.Recipients.Count, "recipient")}; the daily tracker is off."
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
            emailError = "Save the recipients first: a send now goes to the saved list.";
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
        public string? UpdatedByName { get; private set; }
        public DateTime? UpdatedAtUtc { get; private set; }

        public decimal? Incl { get; set; }
        public decimal? Excl { get; set; }
        public int? Days { get; set; }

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
            Days = row.TargetDays
        };

        /// <summary>For an outlet copied in from another month: nothing of it is saved in this one.</summary>
        public void ClearSaved()
        {
            IsSaved = false;
            SavedIncl = SavedExcl = null;
            SavedDays = null;
            UpdatedByName = null;
            UpdatedAtUtc = null;
        }

        private static decimal? Normalise(decimal? value) => value is > 0 or < 0 ? decimal.Round(value.Value, 2) : null;

        public bool IsChanged =>
            Normalise(Incl) != Normalise(SavedIncl)
            || (Incl is > 0 && (Normalise(Excl) != Normalise(SavedExcl) || Days != SavedDays));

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

        private static decimal? Parse(string? text) =>
            decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
