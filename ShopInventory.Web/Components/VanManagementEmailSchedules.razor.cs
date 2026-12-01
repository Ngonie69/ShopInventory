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

    /// <summary>The schedule being edited, as its fields; null with the editor shut.</summary>
    private VanManagementReportEmailForm? form;
    private bool triedSave;
    private string? saveError;

    /// <summary>
    /// What stops the editor saving, shown once Save has been pressed and then kept current as the fields
    /// change, so a corrected address clears its own complaint.
    /// </summary>
    private string? editError => saveError ?? (triedSave ? form?.Build().Problem : null);

    private static DateTime NowLocal => PodScheduleTime.NowLocal();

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

    private void StartNew() => OpenEditor(VanManagementReportEmailForm.New(CurrentGroupId));

    private void StartEdit(VanManagementReportEmailSchedule schedule) => OpenEditor(VanManagementReportEmailForm.From(schedule));

    private void OpenEditor(VanManagementReportEmailForm next)
    {
        form = next;
        triedSave = false;
        saveError = null;
        status = null;
        confirmDeleteId = null;
    }

    private void CancelEdit()
    {
        form = null;
        triedSave = false;
        saveError = null;
    }

    private async Task SaveAsync()
    {
        if (form is null)
        {
            return;
        }

        triedSave = true;
        saveError = null;
        var (draft, _) = form.Build();
        if (draft is null)
        {
            return;
        }

        isSaving = true;

        try
        {
            var saved = await Schedules.SaveScheduleAsync(draft, await UserNameAsync());
            status = $"“{saved.Name}” saved. {NextSentence(saved)}";
            form = null;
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
            if (form?.Id == schedule.Id)
            {
                form = null;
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
            var result = await Sender.SendAsync(schedule, NowLocal, await UserNameAsync());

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

    private static string NextSentence(VanManagementReportEmailSchedule schedule) =>
        VanManagementReportEmailCalendar.NextDueLocal(schedule, NowLocal) is { } next
            ? $"The next email goes {VanManagementReportEmailText.Moment(PodScheduleTime.ToUtc(next), NowLocal)}."
            : string.Empty;

    private static string NextLabel(VanManagementReportEmailSchedule schedule) =>
        VanManagementReportEmailText.Next(schedule, NowLocal);

    private static string Moment(DateTime utc) => VanManagementReportEmailText.Moment(utc, NowLocal);

    private static string FailureLabel(VanManagementReportEmailSchedule schedule) =>
        VanManagementReportEmailText.Failure(schedule, NowLocal);

    private string GroupName(int? groupId)
    {
        if (groupId is not { } id)
        {
            return "No product group";
        }

        return Groups.FirstOrDefault(group => group.Id == id)?.Name
               ?? "Its product group was deleted or switched off";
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

            if (form is not null && !times.Contains(form.Time) && form.TryReadTime(out _))
            {
                times.Add(form.Time);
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
