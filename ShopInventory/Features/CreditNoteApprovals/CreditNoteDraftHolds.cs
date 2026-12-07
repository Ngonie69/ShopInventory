using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.CreditNoteApprovals;

/// <summary>
/// Another SAP approval request on the same draft: its code, whether it was rejected, and the stage it
/// waits at (or was rejected at). The stage name is null when SAP could not name it.
/// </summary>
public sealed record CreditNoteDraftHold(int Code, bool Rejected, int? StageCode, string? StageName);

/// <summary>
/// Why SAP keeps an approved request's draft Pending, so the page can say who it is waiting on.
/// </summary>
/// <remarks>
/// A credit memo that matches two approval templates gets one request per template, both on the same
/// draft, and SAP approves the draft only once every one of them is approved. Production, 2026-12-07:
/// three credit memos Rose raised on 06 Dec each went to "Factory Washbay" and to "CMFS". The wash bay
/// approved its three from this app; the drafts stayed Pending, waiting on CMFS. The page told the wash
/// bay to have them raised again, which would only have raised them twice.
/// </remarks>
internal static class CreditNoteDraftHolds
{
    private static readonly string[] WaitingOrRejected =
        [SapApprovalRequestStatuses.Pending, SapApprovalRequestStatuses.NotApproved];

    /// <summary>The request is approved but its open draft is not, so SAP will not add it.</summary>
    public static bool LeftBehind(SAPApprovalRequest request, SAPCreditNote? draft) =>
        string.Equals(request.Status, SapApprovalRequestStatuses.Approved, StringComparison.OrdinalIgnoreCase)
        && CreditNoteApprovalProjection.IsOpen(draft)
        && !string.IsNullOrWhiteSpace(draft!.AuthorizationStatus)
        && !string.Equals(draft.AuthorizationStatus, SapDocumentAuthorizationStatuses.Approved, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The pending and rejected requests on each of these drafts, keyed by draft, oldest first, with
    /// their stage names. Read across every stage: a stage-scoped caller still needs to know what its
    /// draft is waiting on. Null when SAP cannot say.
    /// </summary>
    public static async Task<IReadOnlyDictionary<int, IReadOnlyList<CreditNoteDraftHold>>?> TryReadAsync(
        ISAPServiceLayerClient sap,
        ISapApprovalLookups lookups,
        IReadOnlyCollection<int> draftEntries,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (draftEntries.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<CreditNoteDraftHold>>();
        }

        List<SAPApprovalRequest> requests;
        try
        {
            requests = await sap.GetCreditNoteApprovalRequestsForDraftsAsync(
                WaitingOrRejected, draftEntries, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not read the other approval requests on {Count} credit note draft(s); the page cannot say what they wait on", draftEntries.Count);
            return null;
        }

        // A few distinct stages at most, each a cached lookup. A stage SAP cannot name is shown by code.
        var stageNames = new Dictionary<int, string?>();
        foreach (var stageCode in requests.Select(request => request.CurrentStage).OfType<int>().Distinct())
        {
            try
            {
                stageNames[stageCode] = (await lookups.GetStageAsync(stageCode, cancellationToken))?.Name;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not read approval stage {StageCode} from SAP; the page shows its code instead", stageCode);
            }
        }

        return requests
            .Where(request => request.DraftEntry is > 0)
            .GroupBy(request => request.DraftEntry!.Value)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<CreditNoteDraftHold>)group
                    .DistinctBy(request => request.Code)
                    .OrderBy(request => request.Code)
                    .Select(request => new CreditNoteDraftHold(
                        request.Code,
                        string.Equals(request.Status, SapApprovalRequestStatuses.NotApproved, StringComparison.OrdinalIgnoreCase),
                        request.CurrentStage,
                        request.CurrentStage is int stage ? stageNames.GetValueOrDefault(stage) : null))
                    .ToList());
    }

    /// <summary>
    /// The holds on one draft from <see cref="TryReadAsync"/>: empty when SAP holds it under no other
    /// request, null when that could not be read.
    /// </summary>
    public static IReadOnlyCollection<CreditNoteDraftHold>? For(
        IReadOnlyDictionary<int, IReadOnlyList<CreditNoteDraftHold>>? holds,
        int? draftEntry) =>
        holds is null || draftEntry is not int entry
            ? null
            : holds.GetValueOrDefault(entry) ?? [];

    /// <summary>Why an approved request's draft cannot be added, in a sentence or two.</summary>
    /// <param name="draftState">The draft's own state, prefix stripped: <c>Pending</c>, <c>Rejected</c>.</param>
    /// <param name="others">The other requests on the draft; empty for none, null when unknown.</param>
    public static string Explain(string draftState, IReadOnlyCollection<CreditNoteDraftHold>? others)
    {
        var rejected = others?.Where(hold => hold.Rejected).ToList() ?? [];
        if (rejected.Count > 0)
        {
            return $"The draft was rejected under {Name(rejected)}, so SAP will not add it even though this request is approved.";
        }

        var waiting = others?.Where(hold => !hold.Rejected).ToList() ?? [];
        if (waiting.Count > 0)
        {
            var those = waiting.Count == 1 ? "that request is" : "those requests are";
            return $"SAP also holds this draft for {Name(waiting)}. The draft stays {draftState}, and cannot be added, until {those} approved too.";
        }

        return others is null
            ? $"SAP marked the request Approved but left the draft {draftState}, so it cannot be added. "
              + "Another approval request on the same draft may still be waiting: check the draft's approvals in SAP."
            : $"SAP marked the request Approved but left the draft {draftState}, and no other approval request holds it, "
              + "so it cannot be added. Ask the originator to raise it again in SAP.";
    }

    private static string Name(IReadOnlyList<CreditNoteDraftHold> holds)
    {
        var described = holds.Select(Describe).ToList();
        var joined = described.Count == 1
            ? described[0]
            : $"{string.Join(", ", described.Take(described.Count - 1))} and {described[^1]}";
        return (described.Count == 1 ? "approval request " : "approval requests ") + joined;
    }

    private static string Describe(CreditNoteDraftHold hold) =>
        !string.IsNullOrWhiteSpace(hold.StageName) ? $"{hold.Code} at stage '{hold.StageName}'"
        : hold.StageCode is int stageCode ? $"{hold.Code} at stage {stageCode}"
        : $"{hold.Code}";
}
