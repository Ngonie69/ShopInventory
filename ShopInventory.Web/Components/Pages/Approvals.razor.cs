using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using ShopInventory.Web.Features.Approvals;
using ShopInventory.Web.Features.Approvals.Commands.AddApproved;
using ShopInventory.Web.Features.Approvals.Commands.DecideApproval;
using ShopInventory.Web.Features.Approvals.Queries.GetApprovalDetail;
using ShopInventory.Web.Features.Approvals.Queries.GetApprovalQueue;
using ShopInventory.Web.Features.Approvals.Queries.GetMyDecisionsToday;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>
/// Every request waiting on the signed-in person, from every source they decide, in one list.
/// </summary>
/// <remarks>
/// Each source is read on its own and shown as it lands: SAP is slow and sometimes absent, and what this app
/// holds itself should not wait for it. SAP's reads go two at a time, because the whole application shares a
/// handful of connections to it.
/// </remarks>
public partial class Approvals : IDisposable
{
    /// <summary>As on Credit Note Approvals: three days is late.</summary>
    private const int LateDays = 3;

    private const int SapReadsAtOnce = 2;

    private enum InboxTab { Waiting, Approved, Decided }

    /// <summary>What the footer is asking before it acts.</summary>
    private enum FooterAsk { None, TurnDown, Approve, Add }

    private sealed record RowGroup(string Label, bool Late, List<ApprovalItem> Items);

    private sealed class SourceState
    {
        public bool Loading { get; set; } = true;
        public ApprovalQueue Queue { get; set; } = ApprovalQueue.Empty;
        public string? Error { get; set; }
    }

    [Inject] private IMediator Mediator { get; set; } = default!;

    [CascadingParameter] private Task<AuthenticationState>? AuthState { get; set; }

    private readonly CancellationTokenSource disposed = new();

    /// <summary>Taken once: a source that has been disposed no longer hands out its token.</summary>
    private readonly CancellationToken stopped;

    private readonly SemaphoreSlim sapReads = new(SapReadsAtOnce, SapReadsAtOnce);
    private readonly Dictionary<(ApprovalSourceKind Kind, ApprovalLane Lane), SourceState> states = [];

    private ApprovalCaller? caller;
    private IReadOnlyList<ApprovalSourceInfo> sources = [];

    private InboxTab tab = InboxTab.Waiting;
    private ApprovalCategory? category;
    private string? search;
    private DateTime? readAt;
    private bool isRefreshing = true;

    private IReadOnlyList<DecisionToday>? decided;
    private string? decidedError;

    private string? selectedId;

    /// <summary>On a phone, whether the request has the screen rather than the list.</summary>
    private bool isOpen;

    private ApprovalDetail? detail;
    private string? detailError;
    private bool isDetailLoading;
    private int detailVersion;

    private FooterAsk ask;
    private string? reason;
    private bool reasonMissing;
    private string? actionError;
    private bool isBusy;

    private string? notice;
    private bool noticeNeedsAttention;

    private ElementReference paneHeading;
    private ElementReference reasonBox;
    private bool focusHeading;
    private bool focusReason;

    public Approvals() => stopped = disposed.Token;

    private static DateTime Today => IAuditService.ToCAT(DateTime.UtcNow).Date;

    private ApprovalLane Lane => tab == InboxTab.Approved ? ApprovalLane.Approved : ApprovalLane.Waiting;

    private bool HasApprovedLane => sources.Any(source => source.HasApprovedLane);

    private bool IsReading => isRefreshing || states.Values.Any(state => state.Loading);

    private IEnumerable<ApprovalSourceInfo> LaneSources(ApprovalLane lane) =>
        sources.Where(source => lane == ApprovalLane.Waiting || source.HasApprovedLane);

    private SourceState? State(ApprovalSourceInfo source, ApprovalLane lane) => states.GetValueOrDefault((source.Kind, lane));

    private List<ApprovalSourceInfo> LoadingSources => LaneSources(Lane).Where(source => State(source, Lane)?.Loading ?? true).ToList();

    private bool IsLaneLoading => isRefreshing && sources.Count == 0 || LoadingSources.Count > 0;

    private List<ApprovalSourceInfo> FailedSources => LaneSources(Lane).Where(source => State(source, Lane)?.Error is not null).ToList();

    private List<ApprovalSourceInfo> TruncatedSources => LaneSources(Lane).Where(source => State(source, Lane)?.Queue.Truncated == true).ToList();

    private List<ApprovalCategory> Categories => LaneSources(Lane).Select(source => source.Category).Distinct().Order().ToList();

    private List<ApprovalItem> LaneItems => ItemsIn(Lane);

    private List<ApprovalItem> ItemsIn(ApprovalLane lane) =>
        LaneSources(lane)
            .SelectMany(source => State(source, lane)?.Queue.Items ?? [])
            .OrderBy(item => item.RaisedOn ?? DateTime.MaxValue)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToList();

    private List<ApprovalItem> ShownItems =>
        LaneItems.Where(item => (category is null || item.Category == category) && Matches(item)).ToList();

    private ApprovalItem? Selected => selectedId is null ? null : LaneItems.FirstOrDefault(item => item.Id == selectedId);

    private List<RowGroup> Groups
    {
        get
        {
            var items = ShownItems;
            var dated = items.Where(item => item.DaysWaiting(Today) is not null).ToLookup(item => item.DaysWaiting(Today) >= LateDays);
            var verb = tab == InboxTab.Approved ? "Raised" : "Waiting";
            var late = tab == InboxTab.Approved ? "Raised 3 days ago or more" : "Waiting 3 days or more";
            List<RowGroup> groups =
            [
                new(late, tab == InboxTab.Waiting, dated[true].ToList()),
                new($"{verb} less than 3 days{(tab == InboxTab.Approved ? " ago" : "")}", false, dated[false].ToList()),
                new("No date given", false, items.Where(item => item.DaysWaiting(Today) is null).ToList())
            ];
            return groups.Where(group => group.Items.Count > 0).ToList();
        }
    }

    private string ConfirmLabel => (ask, isBusy) switch
    {
        (FooterAsk.Add, true) => "Adding…",
        (FooterAsk.Add, false) => detail?.AddLabel ?? "Add",
        (_, true) => "Approving…",
        _ => detail?.ApproveLabel ?? "Approve"
    };

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            if (AuthState is not null)
            {
                caller = new ApprovalCaller((await AuthState).User);
                sources = ApprovalSources.For(caller);
            }

            await RefreshAsync();
            return;
        }

        if (focusReason)
        {
            focusReason = false;
            await FocusAsync(reasonBox);
        }
        else if (focusHeading && Selected is not null)
        {
            focusHeading = false;
            await FocusAsync(paneHeading);
        }
    }

    private async Task RefreshAsync()
    {
        if (caller is null)
        {
            isRefreshing = false;
            StateHasChanged();
            return;
        }

        isRefreshing = true;
        actionError = null;
        states.Clear();
        ClearRequest();
        StateHasChanged();

        // Waiting before approved, so the queue the page opens on is first in line for SAP.
        await Task.WhenAll(
            LaneSources(ApprovalLane.Waiting).Select(source => LoadSourceAsync(source, ApprovalLane.Waiting))
                .Concat(LaneSources(ApprovalLane.Approved).Select(source => LoadSourceAsync(source, ApprovalLane.Approved)))
                .Append(LoadDecidedAsync())
                .ToList());

        if (stopped.IsCancellationRequested)
        {
            return;
        }

        isRefreshing = false;
        readAt = IAuditService.ToCAT(DateTime.UtcNow);
        await SelectFirstAsync();
        StateHasChanged();
    }

    private async Task RetryFailedAsync()
    {
        var lane = Lane;
        await Task.WhenAll(FailedSources.Select(source => LoadSourceAsync(source, lane)).ToList());
        await SelectFirstAsync();
    }

    private async Task LoadSourceAsync(ApprovalSourceInfo source, ApprovalLane lane)
    {
        var state = new SourceState();
        states[(source.Kind, lane)] = state;
        try
        {
            if (source.ReadsSap)
            {
                await sapReads.WaitAsync(stopped);
            }

            try
            {
                var read = await Mediator.Send(new GetApprovalQueueQuery(source.Kind, lane, caller!), stopped);
                state.Queue = read.IsError ? ApprovalQueue.Empty : read.Value;
                state.Error = read.IsError ? read.FirstError.Description : null;
            }
            finally
            {
                if (source.ReadsSap)
                {
                    sapReads.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        state.Loading = false;
        await InvokeAsync(StateHasChanged);
    }

    private async Task LoadDecidedAsync()
    {
        try
        {
            var read = await Mediator.Send(new GetMyDecisionsTodayQuery(caller!), stopped);
            decided = read.IsError ? null : read.Value;
            decidedError = read.IsError ? read.FirstError.Description : null;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ShowTabAsync(InboxTab next)
    {
        if (isBusy || tab == next)
        {
            return;
        }

        tab = next;
        category = null;
        notice = null;
        ClearRequest();
        await SelectFirstAsync();
    }

    private async Task PickCategoryAsync(ApprovalCategory? choice)
    {
        if (isBusy)
        {
            return;
        }

        category = choice;
        ClearRequest();
        await SelectFirstAsync();
    }

    private async Task ClearFiltersAsync()
    {
        search = null;
        await PickCategoryAsync(null);
    }

    /// <summary>
    /// Shows the oldest request beside the list. Not while anything is still being read: an older one may yet
    /// arrive above it, and what somebody is about to approve must not change under their hand.
    /// </summary>
    private async Task SelectFirstAsync()
    {
        if (tab != InboxTab.Decided && Selected is null && LoadingSources.Count == 0 && ShownItems.FirstOrDefault() is { } first)
        {
            await SelectAsync(first);
        }
    }

    private async Task OpenAsync(ApprovalItem item)
    {
        if (isBusy)
        {
            return;
        }

        isOpen = true;
        notice = null;
        focusHeading = true;
        if (item.Id != selectedId || detail is null)
        {
            await SelectAsync(item);
        }
    }

    private void CloseRequest()
    {
        isOpen = false;
        CancelAsk();
    }

    private async Task SelectAsync(ApprovalItem item)
    {
        ClearDetail();
        selectedId = item.Id;
        await LoadDetailAsync(item);
    }

    private Task ReloadDetailAsync() => Selected is { } item ? LoadDetailAsync(item) : Task.CompletedTask;

    private async Task LoadDetailAsync(ApprovalItem item)
    {
        var version = ++detailVersion;
        isDetailLoading = true;
        detail = null;
        detailError = null;
        StateHasChanged();
        try
        {
            var read = await Mediator.Send(new GetApprovalDetailQuery(item, caller!), stopped);
            if (version != detailVersion)
            {
                return;
            }

            detail = read.IsError ? null : read.Value;
            detailError = read.IsError ? read.FirstError.Description : null;
            isDetailLoading = false;
            StateHasChanged();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StartTurnDown()
    {
        StartAsk(FooterAsk.TurnDown);
        focusReason = true;
    }

    private void StartAsk(FooterAsk question)
    {
        ask = question;
        reason = null;
        reasonMissing = false;
        actionError = null;
    }

    private void CancelAsk() => StartAsk(FooterAsk.None);

    private Task ApproveAsync()
    {
        if (detail is { ConfirmApprove: true })
        {
            StartAsk(FooterAsk.Approve);
            return Task.CompletedTask;
        }

        return DecideAsync(approve: true);
    }

    private Task ConfirmAskAsync() => ask == FooterAsk.Add ? AddAsync() : DecideAsync(approve: true);

    private Task TurnDownAsync()
    {
        reasonMissing = string.IsNullOrWhiteSpace(reason);
        if (reasonMissing)
        {
            focusReason = true;
            return Task.CompletedTask;
        }

        return DecideAsync(approve: false);
    }

    private async Task DecideAsync(bool approve)
    {
        if (isBusy || Selected is not { } item || detail is not { } read || !(approve ? read.CanApprove : read.CanTurnDown))
        {
            return;
        }

        var decision = new ApprovalDecision(approve, approve ? null : reason?.Trim(), read.Token, Guid.NewGuid().ToString("N"));
        await ActAsync(item, () => Mediator.Send(new DecideApprovalCommand(item, decision, caller!)));

        // An approved draft now waits in SAP to be added; read that queue again rather than guess at it.
        if (approve && Info(item) is { HasApprovedLane: true } source && !stopped.IsCancellationRequested)
        {
            await LoadSourceAsync(source, ApprovalLane.Approved);
        }
    }

    private async Task AddAsync()
    {
        if (isBusy || Selected is not { } item || detail is not { CanAdd: true })
        {
            return;
        }

        await ActAsync(item, () => Mediator.Send(new AddApprovedCommand(item, Guid.NewGuid().ToString("N"), caller!)));
    }

    /// <summary>
    /// Runs a decision or an add. Done, the request leaves the list and the next one takes its place; refused, it
    /// stays with what the server said beside it, read again because what it said may be that it has changed.
    /// </summary>
    /// <remarks>Not cancelled with the page: what was pressed is carried through and audited either way.</remarks>
    private async Task ActAsync(ApprovalItem item, Func<Task<ErrorOr.ErrorOr<ApprovalOutcome>>> act)
    {
        isBusy = true;
        actionError = null;
        notice = null;
        StateHasChanged();

        ErrorOr.ErrorOr<ApprovalOutcome> outcome;
        try
        {
            outcome = await act();
        }
        finally
        {
            isBusy = false;
        }

        if (outcome.IsError)
        {
            ask = FooterAsk.None;
            await LoadDetailAsync(item);
            actionError = outcome.FirstError.Description;
            return;
        }

        var shown = ShownItems;
        var place = shown.FindIndex(row => row.Id == item.Id);
        var next = shown.ElementAtOrDefault(place + 1) ?? (place > 0 ? shown[place - 1] : null);

        var state = states[(item.Source, Lane)];
        state.Queue = state.Queue with { Items = state.Queue.Items.Where(row => row.Id != item.Id).ToList() };
        notice = string.IsNullOrWhiteSpace(outcome.Value.Message) ? $"{item.Kind} {item.Reference} decided." : outcome.Value.Message;
        noticeNeedsAttention = outcome.Value.NeedsAttention;

        await LoadDecidedAsync();
        if (next is null)
        {
            ClearRequest();
            return;
        }

        focusHeading = true;
        await SelectAsync(next);
    }

    private void ClearRequest()
    {
        ClearDetail();
        selectedId = null;
        isOpen = false;
    }

    private void ClearDetail()
    {
        detailVersion++;
        detail = null;
        detailError = null;
        isDetailLoading = false;
        CancelAsk();
    }

    private string LaneCount(ApprovalLane lane) => CountText(LaneSources(lane), lane);

    private string CategoryCount(ApprovalCategory choice) =>
        CountText(LaneSources(Lane).Where(source => source.Category == choice), Lane);

    private string CountText(IEnumerable<ApprovalSourceInfo> of, ApprovalLane lane)
    {
        var read = of.Select(source => State(source, lane)).ToList();
        if (read.Count == 0 || read.All(state => state is null or { Loading: true } or { Error: not null }))
        {
            return "–";
        }

        // Not everything was read, so the number is a floor and says so; a bare "0" would read as nothing waiting.
        var partial = read.Any(state => state is null or { Loading: true } or { Error: not null } or { Queue.Truncated: true });
        var count = read.Sum(state => state?.Queue.Items.Count ?? 0);
        return partial ? count == 0 ? "–" : $"{count}+" : count.ToString();
    }

    private bool Matches(ApprovalItem item)
    {
        var text = search?.Trim();
        return string.IsNullOrEmpty(text)
            || new[] { item.Name, item.Reference, item.Kind, item.RaisedBy, item.Reason, item.Figure }
                .Any(field => field?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);
    }

    private static ApprovalSourceInfo Info(ApprovalItem item) => ApprovalSources.Info(item.Source);

    private static string AgeText(ApprovalItem item) => item.DaysWaiting(Today) switch
    {
        null => string.Empty,
        0 => "Today",
        1 => "1 day",
        int days => $"{days} days"
    };

    private static string RaisedText(ApprovalItem item)
    {
        var by = item.RaisedBy is null ? "Raised" : $"Raised by {item.RaisedBy}";
        return item.RaisedOn is not DateTime on
            ? by
            : item.RaisedTimeKnown ? $"{by}, {on:d MMM yyyy} at {on:HH:mm}" : $"{by}, {on:d MMM yyyy}";
    }

    private static string JoinNames(IEnumerable<string> names)
    {
        var list = names.Distinct().ToList();
        return list.Count <= 1 ? list.FirstOrDefault() ?? string.Empty : $"{string.Join(", ", list.Take(list.Count - 1))} and {list[^1]}";
    }

    private static string FirstUpper(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string BoolText(bool value) => value ? "true" : "false";

    private static async Task FocusAsync(ElementReference element)
    {
        try
        {
            await element.FocusAsync();
        }
        catch (Exception)
        {
            // The element went away between the render and the call; there is nothing to focus.
        }
    }

    public void Dispose()
    {
        disposed.Cancel();
        disposed.Dispose();
    }
}
