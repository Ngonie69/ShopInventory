using System.Globalization;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using ShopInventory.Web.Data;
using ShopInventory.Web.Features.ReportProductGroups;
using ShopInventory.Web.Features.ReportProductGroups.Queries.GetReportProductGroups;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components;

public partial class VanManagementReportEmailSettings
{
    [Inject] private IVanManagementReportEmailScheduleService Schedules { get; set; } = default!;
    [Inject] private IVanManagementReportEmailService Sender { get; set; } = default!;
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ILogger<VanManagementReportEmailSettings> Logger { get; set; } = default!;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private List<VanManagementReportEmailSchedule> schedules = [];
    private IReadOnlyList<ReportProductGroupDto> groups = [];
    private bool isLoading = true;
    private bool isSaving;
    private bool busy;
    private string? message;
    private bool messageSuccess;
    private readonly HashSet<int> sendingIds = [];
    private int? confirmDeleteId;

    private VanManagementReportEmailForm? form;
    private bool triedSave;
    private string? saveError;

    /// <summary>
    /// What stops the dialog saving, shown once Save has been pressed and then kept current as the fields
    /// change, so a corrected address clears its own complaint.
    /// </summary>
    private string? EditError => saveError ?? (triedSave ? form?.Build().Problem : null);

    private static DateTime NowLocal => PodScheduleTime.NowLocal();

    protected override async Task OnInitializedAsync()
    {
        await LoadGroupsAsync();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        isLoading = true;

        try
        {
            schedules = await Schedules.GetSchedulesAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The van management report email schedules could not be read");
            Say($"The schedules could not be read: {ex.Message}", success: false);
        }
        finally
        {
            isLoading = false;
        }
    }

    /// <summary>The active product groups, as the report offers them. Without them a schedule counts none.</summary>
    private async Task LoadGroupsAsync()
    {
        try
        {
            var result = await Mediator.Send(new GetReportProductGroupsQuery(IncludeInactive: false));
            groups = result.IsError
                ? []
                : result.Value.Where(group => group.IsActive).OrderBy(group => group.SortOrder).ThenBy(group => group.Name).ToList();

            if (result.IsError)
            {
                Say($"The product groups could not be read, so none can be chosen: {result.FirstError.Description}", success: false);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The report product groups could not be read for the management report email schedules");
            groups = [];
        }
    }

    private void OpenNew() =>
        OpenEditor(VanManagementReportEmailForm.New(
            VanManagementReportInputs.DefaultGroup(groups)?.Id.ToString(Invariant)));

    private void OpenEdit(VanManagementReportEmailSchedule schedule) =>
        OpenEditor(VanManagementReportEmailForm.From(schedule));

    private void OpenEditor(VanManagementReportEmailForm next)
    {
        form = next;
        triedSave = false;
        saveError = null;
        confirmDeleteId = null;
    }

    private void CloseEditor()
    {
        if (isSaving)
        {
            return;
        }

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
            form = null;
            Say($"“{saved.Name}” saved. {NextSentence(saved)}", success: true);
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
        busy = true;

        try
        {
            await Schedules.SetEnabledAsync(schedule.Id, enabled, await UserNameAsync());
            Say(enabled
                ? $"“{schedule.Name}” resumed. {NextSentence(schedule)}"
                : $"“{schedule.Name}” paused. It sends nothing until it is resumed; Send now still works.", success: true);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The van management report email schedule #{Id} could not be paused or resumed", schedule.Id);
            Say($"“{schedule.Name}” could not be {(enabled ? "resumed" : "paused")}: {ex.Message}", success: false);
            await LoadAsync();
        }
        finally
        {
            busy = false;
        }
    }

    private async Task DeleteAsync(VanManagementReportEmailSchedule schedule)
    {
        confirmDeleteId = null;
        busy = true;

        try
        {
            await Schedules.DeleteScheduleAsync(schedule.Id, await UserNameAsync());
            Say($"“{schedule.Name}” deleted.", success: true);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The van management report email schedule #{Id} could not be deleted", schedule.Id);
            Say($"“{schedule.Name}” could not be deleted: {ex.Message}", success: false);
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>Sends what the schedule would send now, to its people, and counts as its send if it goes.</summary>
    private async Task SendNowAsync(VanManagementReportEmailSchedule schedule)
    {
        if (!sendingIds.Add(schedule.Id))
        {
            return;
        }

        message = null;

        try
        {
            var result = await Sender.SendAsync(schedule, NowLocal, await UserNameAsync());

            if (result.Success)
            {
                await Schedules.MarkSentAsync(schedule.Id, DateTime.UtcNow, result.Month);
                Say($"“{schedule.Name}”: {result.Message}", success: true);
                await LoadAsync();
            }
            else
            {
                Say($"“{schedule.Name}” was not sent. {result.Message}", success: false);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Send now failed for van management report email schedule #{Id}", schedule.Id);
            Say($"“{schedule.Name}” was not sent: {ex.Message}", success: false);
        }
        finally
        {
            sendingIds.Remove(schedule.Id);
        }
    }

    private void Say(string text, bool success)
    {
        message = text;
        messageSuccess = success;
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

    // — What the cards say, in the POD cards' own formats ————————————————————————————————————

    private int RecipientCount => schedules.Sum(schedule =>
        EmailRecipientParser.Parse(schedule.ToRecipients).Count + EmailRecipientParser.Parse(schedule.CcRecipients).Count);

    /// <summary>The soonest any active schedule sends, as the stat strip shows it.</summary>
    private string NextEmail
    {
        get
        {
            var now = NowLocal;
            var next = schedules
                .Where(schedule => schedule.Enabled)
                .Select(schedule => VanManagementReportEmailCalendar.NextDueLocal(schedule, now))
                .Where(due => due is not null)
                .Min();

            return next is { } due ? due.ToString("dd MMM HH:mm", Invariant) : "—";
        }
    }

    private static string NextSend(VanManagementReportEmailSchedule schedule)
    {
        if (!schedule.Enabled)
        {
            return "Paused";
        }

        return VanManagementReportEmailCalendar.NextDueLocal(schedule, NowLocal) is { } next
            ? $"{next.ToString("dd MMM yyyy HH:mm", Invariant)} {PodScheduleTime.ZoneAbbreviation}"
            : "Never — no days chosen";
    }

    private static string LastSent(VanManagementReportEmailSchedule schedule) =>
        schedule.LastSentUtc is { } sent
            ? PodScheduleTime.ToLocal(sent).ToString("dd MMM yyyy HH:mm", Invariant)
              + (schedule.LastSentMonth is { } month ? $" · {month.ToString("MMMM yyyy", Invariant)}" : string.Empty)
            : "Never";

    private static string NextSentence(VanManagementReportEmailSchedule schedule) =>
        VanManagementReportEmailCalendar.NextDueLocal(schedule, NowLocal) is { } next
            ? $"The next email goes {VanManagementReportEmailText.Moment(PodScheduleTime.ToUtc(next), NowLocal)}."
            : string.Empty;

    private string GroupName(int? groupId)
    {
        if (groupId is not { } id)
        {
            return "No product group";
        }

        return groups.FirstOrDefault(group => group.Id == id)?.Name
               ?? "Its product group was deleted or switched off";
    }
}
