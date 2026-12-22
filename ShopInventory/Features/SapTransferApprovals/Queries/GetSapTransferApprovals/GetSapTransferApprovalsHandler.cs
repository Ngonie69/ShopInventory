using ErrorOr;
using MediatR;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Features.CreditNoteApprovals;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.SapTransferApprovals.Queries.GetSapTransferApprovals;

/// <summary>
/// Reads the approved, still-open transfer and transfer request drafts from SAP, joins the approval
/// requests behind them in one batched read, and names the people, templates and stages through the
/// cached lookups.
/// </summary>
/// <remarks>
/// The queue is read from the draft side: the draft is what says a transfer is approved and still
/// waiting, and it carries the warehouses, so a scoped caller's queue is filtered and counted in
/// SAP rather than thinned out of a page here. A label that fails to read costs the row its name, not
/// the list its answer.
/// </remarks>
public sealed class GetSapTransferApprovalsHandler(
    ISAPServiceLayerClient sap,
    ISapApprovalLookups lookups,
    ISapTransferApprovalAccess access,
    ICreditNoteApprovalStageScope stageScope,
    IUserManagementService userManagement,
    IOptions<SAPSettings> sapSettings,
    ILogger<GetSapTransferApprovalsHandler> logger)
    : IRequestHandler<GetSapTransferApprovalsQuery, ErrorOr<SapTransferApprovalListResponseDto>>
{
    /// <summary>
    /// How many distinct labels are read at once. Half of <c>SAP:MaxConcurrentRequests</c> (6), which
    /// is the whole application's budget, as for the credit memo queue.
    /// </summary>
    private const int LookupConcurrency = 3;

    public async Task<ErrorOr<SapTransferApprovalListResponseDto>> Handle(
        GetSapTransferApprovalsQuery query,
        CancellationToken cancellationToken)
    {
        if (!sapSettings.Value.Enabled)
        {
            return Errors.SapTransferApproval.SapDisabled;
        }

        var caller = await access.ResolveAsync(query.CallerUserId, cancellationToken);
        if (caller.IsError)
        {
            return caller.Errors;
        }

        // A depot controller's queue is its source warehouses, which the read takes on its own. The wash bay
        // and a shop stock user read every draft; each row says whether it is theirs to add.
        var filter = query.EffectiveFilter;

        // The kind switch shows both totals. The page's own read counts the kind it reads (both kinds
        // when it reads both), so one more count of a single kind gives the other by difference.
        var otherKind = filter.Kind == SapHeldDraftKind.Request ? SapHeldDraftKind.Transfer : SapHeldDraftKind.Request;
        var otherCountTask = CountOrNullAsync(caller.Value.SourceWarehouses, filter with { Kind = otherKind }, cancellationToken);

        // Who may decide is asked only for the queue that has something to decide.
        var decide = filter.AwaitingApproval
            ? await DecisionContextAsync(query.CallerUserId, cancellationToken)
            : null;

        List<SAPStockTransferDraft> drafts;
        int total;
        List<SAPApprovalRequest> requests;
        try
        {
            (drafts, total) = await sap.GetApprovedStockTransferDraftsAsync(
                query.Page,
                query.PageSize,
                query.BeforeDocEntry,
                caller.Value.SourceWarehouses,
                filter,
                cancellationToken);

            requests = drafts.Count == 0
                ? []
                : await sap.GetStockTransferApprovalRequestsAsync(
                    drafts.Select(draft => draft.DocEntry).ToList(), withLines: decide is not null, cancellationToken);
        }
        catch (SapRequestRejectedException rejected)
        {
            return Errors.SapTransferApproval.SapRejected(rejected.SapMessage);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Could not read the approved stock transfer drafts from SAP");
            return Errors.SapTransferApproval.SapUnavailable(exception.Message);
        }

        var (transferCount, requestCount) = KindCounts(filter.Kind, total, await otherCountTask);

        var requestsByDraft = requests
            .Where(request => request.DraftEntry is > 0)
            .GroupBy(request => request.DraftEntry!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyCollection<SAPApprovalRequest>)group.ToList());

        var primaries = drafts
            .Select(draft => SapTransferApprovalProjection.Primary(requestsByDraft.GetValueOrDefault(draft.DocEntry) ?? []))
            .OfType<SAPApprovalRequest>()
            .ToList();

        using var slots = new SemaphoreSlim(LookupConcurrency, LookupConcurrency);
        var originatorsTask = ResolveAsync(
            primaries.Select(request => request.OriginatorID), slots,
            (id, token) => lookups.GetUserAsync(id, token), id => $"SAP user {id}", cancellationToken);
        var templatesTask = ResolveAsync(
            primaries.Select(request => request.ApprovalTemplatesID), slots,
            (code, token) => lookups.GetTemplateAsync(code, token), code => $"approval template {code}", cancellationToken);
        var stagesTask = ResolveAsync(
            (decide is null ? primaries : requests).Select(request => request.CurrentStage), slots,
            (code, token) => lookups.GetStageAsync(code, token), code => $"approval stage {code}", cancellationToken);

        await Task.WhenAll(originatorsTask, templatesTask, stagesTask);
        var originators = await originatorsTask;
        var templates = await templatesTask;
        var stages = await stagesTask;

        var items = new List<SapTransferApprovalListItemDto>(drafts.Count);
        foreach (var draft in drafts)
        {
            var held = requestsByDraft.GetValueOrDefault(draft.DocEntry) ?? [];
            var primary = SapTransferApprovalProjection.Primary(held);
            var item = SapTransferApprovalProjection.ToListItem(
                draft,
                held,
                Labelled(originators, primary?.OriginatorID),
                Labelled(templates, primary?.ApprovalTemplatesID),
                Labelled(stages, primary?.CurrentStage),
                caller.Value);

            // The drawer's rule, asked of the row: theirs by warehouse, at one of their stages, and not
            // decided already by the user this app decides as.
            if (decide is not null && caller.Value.AdmitsDraft(draft))
            {
                item.DecidableRequestCode = held
                    .Where(request => SapTransferDecisionRules.Evaluate(
                        request, Labelled(stages, request.CurrentStage), decide.Approver, lookups.ServiceApproverUserCode, decide.Scope).CanDecide)
                    .OrderByDescending(request => request.Code)
                    .Select(request => (int?)request.Code)
                    .FirstOrDefault();
            }

            items.Add(item);
        }

        return new SapTransferApprovalListResponseDto
        {
            Items = items,
            TotalCount = total,
            TransferCount = transferCount,
            RequestCount = requestCount,
            Page = query.Page,
            PageSize = query.PageSize,
            Warehouse = string.IsNullOrWhiteSpace(query.Warehouse) ? null : query.Warehouse.Trim(),
            ScopedWarehouses = caller.Value.SourceWarehouses?.ToList(),

            // Ordered DocEntry desc, so the last row is the lowest and the next page starts below it.
            NextCursor = drafts.Count < query.PageSize ? null : drafts[^1].DocEntry
        };
    }

    /// <summary>
    /// Both kinds' totals from the page's own count and the count of one other kind. Reading both kinds,
    /// the other count is the requests', and the transfers are the rest; the two reads are a moment apart,
    /// so an add between them is not allowed to make that negative.
    /// </summary>
    internal static (int? Transfers, int? Requests) KindCounts(SapHeldDraftKind? kind, int total, int? other) => kind switch
    {
        SapHeldDraftKind.Transfer => (total, other),
        SapHeldDraftKind.Request => (other, total),
        _ => (other is int requests ? Math.Max(0, total - requests) : null, other)
    };

    /// <summary>
    /// What marking the rows the caller may decide needs: the permission, their stages, and the SAP user
    /// the app decides as. Null when they may decide none; the rows then say so by naming no request.
    /// </summary>
    private async Task<DecisionContext?> DecisionContextAsync(Guid? callerUserId, CancellationToken cancellationToken)
    {
        if (callerUserId is Guid userId && !await userManagement.HasPermissionAsync(userId, Permission.ApproveSapTransfers))
        {
            return null;
        }

        var scope = await stageScope.ResolveAsync(callerUserId, cancellationToken);
        if (scope.IsError)
        {
            return null;
        }

        try
        {
            return new DecisionContext(scope.Value, await lookups.GetServiceApproverAsync(cancellationToken));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not read SAP user {UserCode}, whom the app decides as", lookups.ServiceApproverUserCode);
            return new DecisionContext(scope.Value, null);
        }
    }

    private sealed record DecisionContext(CreditNoteApprovalStageFilter Scope, SAPUser? Approver);

    /// <summary>A count for the kind switch; a failure costs the switch its number, not the page its rows.</summary>
    private async Task<int?> CountOrNullAsync(
        IReadOnlyCollection<string>? scope,
        SapTransferDraftFilter filter,
        CancellationToken cancellationToken)
    {
        try
        {
            return await sap.CountApprovedStockTransferDraftsAsync(scope, filter, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not count the approved {Kind} drafts; the kind switch shows no number for them", filter.Kind);
            return null;
        }
    }

    private async Task<Dictionary<int, T>> ResolveAsync<T>(
        IEnumerable<int?> codes,
        SemaphoreSlim slots,
        Func<int, CancellationToken, Task<T?>> lookup,
        Func<int, string> describe,
        CancellationToken cancellationToken)
        where T : class
    {
        var distinct = codes.OfType<int>().Distinct().ToList();
        var resolved = new Dictionary<int, T>(distinct.Count);
        if (distinct.Count == 0)
        {
            return resolved;
        }

        var gate = new Lock();
        await Task.WhenAll(distinct.Select(async code =>
        {
            T? value;
            await slots.WaitAsync(cancellationToken);
            try
            {
                value = await lookup(code, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not read {What} from SAP; the held transfers list shows the code instead", describe(code));
                value = null;
            }
            finally
            {
                slots.Release();
            }

            if (value is null)
            {
                return;
            }

            lock (gate)
            {
                resolved[code] = value;
            }
        }));

        return resolved;
    }

    private static T? Labelled<T>(Dictionary<int, T> resolved, int? code) where T : class =>
        code is int value && resolved.TryGetValue(value, out var found) ? found : null;
}
