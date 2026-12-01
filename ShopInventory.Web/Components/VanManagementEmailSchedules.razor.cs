using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using ShopInventory.Web.Data;
using ShopInventory.Web.Features.ReportProductGroups;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components;

public partial class VanManagementEmailSchedules
{
    [Inject] private IVanManagementReportEmailScheduleService Schedules { get; set; } = default!;
    [Inject] private IVanManagementReportEmailService Sender { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ILogger<VanManagementEmailSchedules> Logger { get; set; } = default!;

    /// <summary>The page's product groups, active ones only, to choose the one counted.</summary>
    [Parameter] public IReadOnlyList<ReportProductGroupDto> Groups { get; set; } = [];

    /// <summary>The group the page is counting, by id, which a new schedule starts on; empty for none.</summary>
    [Parameter] public string? CurrentGroupId { get; set; }

    [Parameter] public EventCallback OnClose { get; set; }

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private List<VanManagementReportEmailSchedule> schedules = [];
    private bool isLoading = true;
    private bool isSaving;
    private string? error;
    private string? status;
    private readonly HashSet<int> sendingIds = [];
    private int? confirmDeleteId;

    // The editor's fields, apart from the schedule they came from so Cancel leaves it untouched.
    private VanManagementReportEmailSchedule? editing;
    private string editName = string.Empty;
    private string editFrequency = nameof(VanManagementReportEmailFrequency.Days);
    private int editDays = VanManagementReportEmailCalendar.MondayToSaturday;
    private string editDayOfMonth = "1";
    private string editTime = "07:00";
    private string editGroup = string.Empty;
    private string editTo = string.Empty;
    private string editCc = string.Empty;
    private bool triedSave;
    private string? saveError;

    /// <summary>
    /// What stops the editor saving, shown once Save has been pressed and then kept current as the fields
    /// change, so a corrected address clears its own complaint.
    /// </summary>
    private string? editError => saveError ?? (triedSave ? Draft().Problem : null);

    protected override async Task OnInitializedAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        isLoading = true;

        try
        {
            schedules = await Schedules.GetSchedulesAsync();
            error = null;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The van management report email schedules could not be read");
            error = $"The schedules could not be read: {ex.Message}";
        }
        finally
        {
            isLoading = false;
        }
    }

    private bool IsMonthly =>
        VanManagementReportEmailCalendar.ParseFrequency(editFrequency) == VanManagementReportEmailFrequency.Monthly;

    private void StartNew()
    {
        editing = new VanManagementReportEmailSchedule();
        editName = string.Empty;
        editFrequency = nameof(VanManagementReportEmailFrequency.Days);
        editDays = VanManagementReportEmailCalendar.MondayToSaturday;
        editDayOfMonth = "1";
        editTime = "07:00";
        editGroup = CurrentGroupId ?? string.Empty;
        editTo = string.Empty;
        editCc = string.Empty;
        triedSave = false;
        saveError = null;
        status = null;
        confirmDeleteId = null;
    }

    private void StartEdit(VanManagementReportEmailSchedule schedule)
    {
        editing = schedule;
        editName = schedule.Name;
        editFrequency = VanManagementReportEmailCalendar.ParseFrequency(schedule.Frequency).ToString();
        editDays = schedule.DaysOfWeek;
        editDayOfMonth = VanManagementReportEmailCalendar.DayOfMonthOf(schedule).ToString(Invariant);
        editTime = PodScheduleTime.FormatTime(schedule.SendMinuteOfDay);
        editGroup = schedule.ProductGroupId?.ToString(Invariant) ?? string.Empty;
        editTo = string.Join(", ", EmailRecipientParser.Parse(schedule.ToRecipients));
        editCc = string.Join(", ", EmailRecipientParser.Parse(schedule.CcRecipients));
        triedSave = false;
        saveError = null;
        status = null;
        confirmDeleteId = null;
    }

    private void CancelEdit()
    {
        editing = null;
        triedSave = false;
        saveError = null;
    }

    private void ToggleDay(DayOfWeek day) => editDays ^= VanManagementReportEmailCalendar.Bit(day);

    /// <summary>The schedule the editor's fields describe, or why they do not describe one.</summary>
    private (VanManagementReportEmailSchedule? Schedule, string? Problem) Draft()
    {
        var name = editName.Trim();
        if (name.Length == 0)
        {
            return (null, "Give it a name, so the office can tell it from the others.");
        }

        var monthly = IsMonthly;
        if (!monthly && (editDays & VanManagementReportEmailCalendar.EveryDay) == 0)
        {
            return (null, "Choose at least one day for it to send on.");
        }

        if (!TimeSpan.TryParseExact(editTime, @"hh\:mm", Invariant, out var time))
        {
            return (null, "Choose the time it sends.");
        }

        var (to, badTo) = Recipients(editTo);
        if (badTo.Count > 0)
        {
            return (null, $"Not an email address: {string.Join(", ", badTo)}.");
        }

        if (to.Count == 0)
        {
            return (null, "Add at least one person to send it to.");
        }

        var (cc, badCc) = Recipients(editCc);
        if (badCc.Count > 0)
        {
            return (null, $"Not an email address in Cc: {string.Join(", ", badCc)}.");
        }

        return (new VanManagementReportEmailSchedule
        {
            Id = editing?.Id ?? 0,
            Name = name,
            Enabled = editing?.Enabled ?? true,
            Frequency = editFrequency,
            DaysOfWeek = monthly ? editing?.DaysOfWeek ?? VanManagementReportEmailCalendar.MondayToSaturday : editDays,
            DayOfMonth = monthly ? int.Parse(editDayOfMonth, Invariant) : null,
            SendMinuteOfDay = PodScheduleTime.FromTimeOfDay(time),
            ProductGroupId = int.TryParse(editGroup, NumberStyles.Integer, Invariant, out var group) ? group : null,
            ToRecipients = string.Join(", ", to),
            CcRecipients = string.Join(", ", cc)
        }, null);
    }

    /// <summary>
    /// The addresses in a list, and the pieces of it that are not addresses. Sending drops what it cannot
    /// read without a word, which is right then and wrong when someone has just mistyped one.
    /// </summary>
    internal static (List<string> Valid, List<string> Invalid) Recipients(string? value) =>
        EmailRecipientParser.Validate(value);

    /// <summary>What the editor's schedule will do, said back before it is saved.</summary>
    private string EditorHint
    {
        get
        {
            var (draft, _) = Draft();
            var probe = draft ?? new VanManagementReportEmailSchedule
            {
                Frequency = editFrequency,
                DaysOfWeek = editDays,
                DayOfMonth = int.TryParse(editDayOfMonth, NumberStyles.Integer, Invariant, out var day) ? day : 1,
                SendMinuteOfDay = TimeSpan.TryParseExact(editTime, @"hh\:mm", Invariant, out var time) ? PodScheduleTime.FromTimeOfDay(time) : 7 * 60
            };

            if (VanManagementReportEmailCalendar.NextDueLocal(probe, PodScheduleTime.NowLocal()) is not { } next)
            {
                return "Choose a day for it to send on.";
            }

            var month = VanManagementReportEmailCalendar.MonthReported(VanManagementReportEmailCalendar.ParseFrequency(probe.Frequency), next);
            var monthName = month.ToString("MMMM yyyy", Invariant);
            var carries = month.AddMonths(1) <= next.Date
                ? $"{monthName}, the month closed"
                : $"{monthName} to date";

            return $"{VanManagementReportEmailCalendar.Describe(probe)}. The next email goes {Moment(PodScheduleTime.ToUtc(next))} and carries {carries}.";
        }
    }

    private async Task SaveAsync()
    {
        triedSave = true;
        saveError = null;
        var (draft, _) = Draft();
        if (draft is null)
        {
            return;
        }

        isSaving = true;

        try
        {
            var saved = await Schedules.SaveScheduleAsync(draft, await UserNameAsync());
            status = $"“{saved.Name}” saved. {NextSentence(saved)}";
            editing = null;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The van management report email schedule could not be saved");
            saveError = $"It could not be saved: {ex.Message}";
        }
        finally
        {
            isSaving = false;
        }
    }

    private async Task SetEnabledAsync(VanManagementReportEmailSchedule schedule, bool enabled)
    {
        isSaving = true;
        error = null;

        try
        {
            await Schedules.SetEnabledAsync(schedule.Id, enabled, await UserNameAsync());
            status = enabled
                ? $"“{schedule.Name}” resumed. {NextSentence(schedule)}"
                : $"“{schedule.Name}” paused. It sends nothing until it is resumed; Send now still works.";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The van management report email schedule #{Id} could not be paused or resumed", schedule.Id);
            error = $"“{schedule.Name}” could not be {(enabled ? "resumed" : "paused")}: {ex.Message}";
        }
        finally
        {
            isSaving = false;
        }
    }

    private async Task DeleteAsync(VanManagementReportEmailSchedule schedule)
    {
        confirmDeleteId = null;
        isSaving = true;
        error = null;

        try
        {
            await Schedules.DeleteScheduleAsync(schedule.Id, await UserNameAsync());
            status = $"“{schedule.Name}” deleted.";
            if (editing?.Id == schedule.Id)
            {
                editing = null;
            }

            await LoadAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The van management report email schedule #{Id} could not be deleted", schedule.Id);
            error = $"“{schedule.Name}” could not be deleted: {ex.Message}";
        }
        finally
        {
            isSaving = false;
        }
    }

    /// <summary>Sends what the schedule would send now, to its people, and counts as its send if it goes.</summary>
    private async Task SendNowAsync(VanManagementReportEmailSchedule schedule)
    {
        if (!sendingIds.Add(schedule.Id))
        {
            return;
        }

        error = null;
        status = null;

        try
        {
            var result = await Sender.SendAsync(schedule, PodScheduleTime.NowLocal(), await UserNameAsync());

            if (result.Success)
            {
                await Schedules.MarkSentAsync(schedule.Id, DateTime.UtcNow, result.Month);
                status = $"“{schedule.Name}”: {result.Message}";
                await LoadAsync();
            }
            else
            {
                error = $"“{schedule.Name}” was not sent. {result.Message}";
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Send now failed for van management report email schedule #{Id}", schedule.Id);
            error = $"“{schedule.Name}” was not sent: {ex.Message}";
        }
        finally
        {
            sendingIds.Remove(schedule.Id);
        }
    }

    private async Task<string> UserNameAsync()
    {
        try
        {
            var state = await AuthState.GetAuthenticationStateAsync();
            return state.User.Identity?.Name ?? "Unknown";
        }
        catch
        {
            return "Unknown";
        }
    }

    // — What the list says ——————————————————————————————————————————————————————————————————

    private string NextSentence(VanManagementReportEmailSchedule schedule) =>
        VanManagementReportEmailCalendar.NextDueLocal(schedule, PodScheduleTime.NowLocal()) is { } next
            ? $"The next email goes {Moment(PodScheduleTime.ToUtc(next))}."
            : string.Empty;

    private string NextLabel(VanManagementReportEmailSchedule schedule)
    {
        if (!schedule.Enabled)
        {
            return "Paused";
        }

        return VanManagementReportEmailCalendar.NextDueLocal(schedule, PodScheduleTime.NowLocal()) is { } next
            ? Moment(PodScheduleTime.ToUtc(next))
            : "Never: no days chosen";
    }

    private string GroupName(int? groupId)
    {
        if (groupId is not { } id)
        {
            return "No product group";
        }

        return Groups.FirstOrDefault(group => group.Id == id)?.Name
               ?? "Its product group was deleted or switched off";
    }

    private static string FailureLabel(VanManagementReportEmailSchedule schedule)
    {
        var when = schedule.LastAttemptUtc is { } attempted ? Moment(attempted) : "recently";
        return schedule.FailedAttempts >= VanManagementReportEmailCalendar.MaxAttempts
            ? $"Not sent {when} after {schedule.FailedAttempts} tries; it will try again at its next time"
            : $"Not sent {when} (try {schedule.FailedAttempts} of {VanManagementReportEmailCalendar.MaxAttempts}; it tries again in {VanManagementReportEmailCalendar.RetryAfter.TotalMinutes:0} minutes)";
    }

    /// <summary>A UTC instant as the office reads it: "today 07:00", "Wed 2 Dec 07:00".</summary>
    private static string Moment(DateTime utc)
    {
        var local = PodScheduleTime.ToLocal(utc);
        var today = PodScheduleTime.NowLocal().Date;

        if (local.Date == today)
        {
            return $"today {local:HH:mm}";
        }

        if (local.Date == today.AddDays(1))
        {
            return $"tomorrow {local:HH:mm}";
        }

        if (local.Date == today.AddDays(-1))
        {
            return $"yesterday {local:HH:mm}";
        }

        return local.ToString(local.Year == today.Year ? "ddd d MMM HH:mm" : "d MMM yyyy HH:mm", Invariant);
    }

    // — The editor's choices ————————————————————————————————————————————————————————————————

    private static readonly List<NocturneSelectOption<string>> FrequencyOptions =
    [
        new(nameof(VanManagementReportEmailFrequency.Days), "On chosen days"),
        new(nameof(VanManagementReportEmailFrequency.Monthly), "Once a month")
    ];

    private static readonly List<NocturneSelectOption<string>> DayOfMonthOptions =
        Enumerable.Range(1, VanManagementReportEmailCalendar.LatestDayOfMonth)
            .Select(day => new NocturneSelectOption<string>(day.ToString(Invariant), $"The {VanManagementReportEmailCalendar.Ordinal(day)}"))
            .ToList();

    /// <summary>Every half hour. A time saved on another minute is offered too, so editing does not move it.</summary>
    private List<NocturneSelectOption<string>> TimeOptions
    {
        get
        {
            var times = Enumerable.Range(0, 48)
                .Select(slot => PodScheduleTime.FormatTime(slot * 30))
                .ToList();

            if (!times.Contains(editTime) && TimeSpan.TryParseExact(editTime, @"hh\:mm", Invariant, out _))
            {
                times.Add(editTime);
                times.Sort(StringComparer.Ordinal);
            }

            return times.Select(time => new NocturneSelectOption<string>(time, time)).ToList();
        }
    }

    private List<NocturneSelectOption<string>> GroupOptions =>
        Groups
            .Select(group => new NocturneSelectOption<string>(group.Id.ToString(Invariant), group.Name))
            .Prepend(new NocturneSelectOption<string>(string.Empty, "No product group") { RuleAfter = true })
            .ToList();
}
