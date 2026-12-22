using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.SapTransferApprovals.Commands.AddApprovedSapTransfer;
using ShopInventory.Web.Features.SapTransferApprovals.Commands.DecideSapTransferApproval;
using ShopInventory.Web.Features.SapTransferApprovals.Queries.GetSapTransferApproval;
using ShopInventory.Web.Features.SapTransferApprovals.Queries.GetSapTransferApprovals;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>Transfer drafts SAP holds, through the commands of <c>/inventory-transfers/sap-approvals</c>.</summary>
/// <remarks>
/// The wash bay and a shop's stock user read every warehouse's drafts there, so the rows are thinned here to
/// the ones the API says this person may decide or add.
/// </remarks>
public sealed class HeldTransferSource(IMediator mediator) : IApprovedDraftSource
{
    private const int PageSize = 100;
    private const int MaxPages = 3;

    public ApprovalSourceKind Kind => ApprovalSourceKind.HeldTransfers;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var filter = new SapTransferQueueFilter { AwaitingApproval = lane == ApprovalLane.Waiting };
        var items = new List<ApprovalItem>();
        int? cursor = null;
        for (var page = 1; page <= MaxPages; page++)
        {
            var read = await mediator.Send(new GetSapTransferApprovalsQuery(1, PageSize, cursor, filter), cancellationToken);
            if (read.IsError)
            {
                return read.Errors;
            }

            items.AddRange(read.Value.Items
                .Where(draft => lane == ApprovalLane.Approved ? draft.CanAdd : draft.DecidableRequestCode is not null)
                .Select(ToItem));
            cursor = read.Value.NextCursor;
            if (cursor is null)
            {
                break;
            }
        }

        return new ApprovalQueue(items, cursor is not null);
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var read = await mediator.Send(new GetSapTransferApprovalQuery(int.Parse(item.Key)), cancellationToken);
        return read.IsError ? read.Errors : ToDetail(read.Value);
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        if (!int.TryParse(decision.Token, out var code))
        {
            return Common.Errors.Errors.Approval.NoLongerWaiting($"Draft {item.Key}");
        }

        var result = await mediator.Send(
            new DecideSapTransferApprovalCommand(
                code, decision.Approve ? SapTransferDecisions.Approved : SapTransferDecisions.NotApproved, decision.Reason, decision.ClientRequestId),
            cancellationToken);
        return result.IsError
            ? result.Errors
            : new ApprovalOutcome(result.Value.Message, decision.Approve && !result.Value.CanAdd);
    }

    public async Task<ErrorOr<ApprovalOutcome>> AddAsync(ApprovalItem item, string clientRequestId, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new AddApprovedSapTransferCommand(int.Parse(item.Key), clientRequestId), cancellationToken);
        return result.IsError
            ? result.Errors
            : new ApprovalOutcome(result.Value.Message, result.Value.RequestsLeftOpen.Count > 0);
    }

    internal static ApprovalItem ToItem(SapTransferApprovalListItemDto draft) => new()
    {
        Source = ApprovalSourceKind.HeldTransfers,
        Category = ApprovalCategory.Transfers,
        Key = draft.DraftEntry.ToString(),
        Kind = draft.IsRequest ? "SAP-held transfer request" : "SAP-held transfer",
        Reference = $"draft {draft.DraftNum}",
        Name = ApprovalText.Route(draft.FromWarehouse, draft.ToWarehouse),
        Reason = ApprovalText.Clean(draft.Comments) ?? ApprovalText.Clean(draft.RequestRemarks),
        RaisedBy = ApprovalText.Clean(draft.OriginatorName) ?? ApprovalText.Clean(draft.OriginatorUserCode),
        RaisedOn = draft.RequestedDate ?? draft.CreatedDate
    };

    internal static ApprovalDetail ToDetail(SapTransferApprovalDetailDto detail)
    {
        var draft = detail.Draft;
        var noun = draft.IsRequest ? "transfer request" : "transfer";
        var decidable = detail.Approvals.FirstOrDefault(request => request.CanDecide);
        var missing = detail.Lines.Where(line => line.SelectionMissing).ToList();

        var warnings = new List<ApprovalWarning>();
        if (missing.Count > 0)
        {
            warnings.Add(new ApprovalWarning(
                $"{ApprovalText.Count(missing.Count, "line has", "lines have")} no complete batch or serial pick",
                $"SAP will refuse to add the transfer until {(missing.Count == 1 ? "it is" : "they are")} picked in SAP: {string.Join(", ", missing.Select(line => ApprovalText.Item(line.ItemCode, line.ItemDescription)))}."));
        }
        else if (detail.SelectionUnchecked)
        {
            warnings.Add(new ApprovalWarning("Batch picks could not be checked", "SAP checks them when the transfer is added."));
        }

        var path = new List<ApprovalStep>
        {
            new(ApprovalText.Clean(draft.OriginatorName) ?? ApprovalText.Or(draft.OriginatorUserCode, "Not recorded"), "raised it in SAP")
        };
        foreach (var request in detail.Approvals.OrderBy(request => request.Code))
        {
            path.AddRange(request.Decisions
                .Where(line => !string.Equals(line.Status, "Pending", StringComparison.OrdinalIgnoreCase) && line.Status.Length > 0)
                .Select(line => new ApprovalStep(
                    ApprovalText.Clean(line.UserName) ?? ApprovalText.Or(line.UserCode, "Approver"),
                    CreditNoteApprovalSource.SapDecision(line.Status, line.DecidedDate))));
            if (string.Equals(request.Status, "Pending", StringComparison.OrdinalIgnoreCase))
            {
                path.Add(new ApprovalStep(ApprovalText.Or(request.StageName, "Approver"), $"waiting, request {request.Code}", Waiting: true));
            }
        }

        return new ApprovalDetail
        {
            Reason = ApprovalText.Clean(draft.Comments) ?? ApprovalText.Clean(draft.RequestRemarks),
            Warnings = warnings,
            Facts =
            [
                new("From", ApprovalText.Or(draft.FromWarehouse, "Not given")),
                new("To", ApprovalText.Or(draft.ToWarehouse, "Not given")),
                new("Total quantity", ApprovalText.Units(detail.Lines.Sum(line => line.Quantity))),
                new("Attachment", draft.HasAttachment ? "Yes" : "None")
            ],
            Lines = detail.Lines
                .Select(line => new ApprovalLine(
                    ApprovalText.Item(line.ItemCode, line.ItemDescription),
                    ApprovalText.Quantity(line.Quantity),
                    draft.IsRequest ? null
                        : line.SelectionMissing ? "Not complete"
                        : line.Batches.Count > 0 ? string.Join(", ", line.Batches.Select(batch => batch.BatchNumber))
                        : line.SerialCount > 0 ? ApprovalText.Count(line.SerialCount, "serial", "serials")
                        : "–"))
                .ToList(),
            LastColumn = draft.IsRequest ? null : "Batch picked",
            Path = path,
            CanApprove = decidable is not null,
            CanTurnDown = decidable is not null,
            CanAdd = draft.CanAdd,
            BlockedNote = decidable is not null || draft.CanAdd
                ? null
                : detail.Approvals.Select(request => request.DecideNote).FirstOrDefault(note => !string.IsNullOrWhiteSpace(note)) ?? draft.StatusNote,
            ApproveNote = $"Approving records your decision in SAP. The {noun} is added in a separate step.",
            AddLabel = $"Add {noun}",
            AddNote = draft.IsRequest
                ? "Adding creates the transfer request in SAP. No stock moves yet."
                : "Adding moves the stock in SAP. This cannot be undone.",
            Token = decidable?.Code.ToString()
        };
    }
}
