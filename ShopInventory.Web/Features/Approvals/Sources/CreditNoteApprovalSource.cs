using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.CreditNoteApprovals;
using ShopInventory.Web.Features.CreditNoteApprovals.Commands.AddApprovedCreditNote;
using ShopInventory.Web.Features.CreditNoteApprovals.Commands.DecideCreditNoteApproval;
using ShopInventory.Web.Features.CreditNoteApprovals.Queries.GetCreditNoteApproval;
using ShopInventory.Web.Features.CreditNoteApprovals.Queries.GetCreditNoteApprovals;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>A/R credit memos SAP holds for approval, through the commands of <c>/credit-notes/approvals</c>.</summary>
public sealed class CreditNoteApprovalSource(IMediator mediator) : IApprovedDraftSource
{
    private const int PageSize = 100;

    /// <summary>
    /// SAP pages the queue newest first and the inbox shows it oldest first, so the queue is walked to its
    /// end, up to this many pages.
    /// </summary>
    private const int MaxPages = 3;

    public ApprovalSourceKind Kind => ApprovalSourceKind.CreditNotes;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var items = new List<ApprovalItem>();
        int? cursor = null;
        for (var page = 1; page <= MaxPages; page++)
        {
            var read = await mediator.Send(
                new GetCreditNoteApprovalsQuery(lane == ApprovalLane.Approved ? "approved" : "pending", 1, PageSize, cursor),
                cancellationToken);
            if (read.IsError)
            {
                return read.Errors;
            }

            items.AddRange(read.Value.Items
                .Where(request => lane == ApprovalLane.Approved ? request.CanAdd : request.CanDecide)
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
        var read = await mediator.Send(new GetCreditNoteApprovalQuery(int.Parse(item.Key)), cancellationToken);
        return read.IsError ? read.Errors : ToDetail(read.Value);
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new DecideCreditNoteApprovalCommand(
                int.Parse(item.Key), decision.Approve ? "Approved" : "NotApproved", decision.Reason, decision.ClientRequestId),
            cancellationToken);
        return result.IsError
            ? result.Errors
            : new ApprovalOutcome(result.Value.Message, decision.Approve && !result.Value.CanAdd);
    }

    public async Task<ErrorOr<ApprovalOutcome>> AddAsync(ApprovalItem item, string clientRequestId, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new AddApprovedCreditNoteCommand(int.Parse(item.Key), clientRequestId), cancellationToken);
        return result.IsError
            ? result.Errors
            : new ApprovalOutcome(result.Value.Message, result.Value.Fiscalisation is { Attempted: true, Success: false });
    }

    internal static ApprovalItem ToItem(CreditNoteApprovalListItemDto request) => new()
    {
        Source = ApprovalSourceKind.CreditNotes,
        Category = ApprovalCategory.CreditNotes,
        Key = request.Code.ToString(),
        Kind = "Credit note",
        Reference = $"request {request.Code}",
        Name = ApprovalText.Clean(request.CardName) ?? ApprovalText.Or(request.CardCode, "Unknown customer"),
        Figure = ApprovalText.Money(request.DocTotal, request.DocCurrency),
        Reason = ApprovalText.Clean(request.Comments) ?? ApprovalText.Clean(request.Remarks),
        RaisedBy = ApprovalText.Clean(request.OriginatorName) ?? ApprovalText.Clean(request.OriginatorUserCode),
        RaisedOn = request.CreatedDate,
        CheckFirst = request.AlreadyCredited is not null || !request.CanApprove && request.CanDecide
    };

    internal static ApprovalDetail ToDetail(CreditNoteApprovalDetailDto detail)
    {
        var request = detail.Request;
        var warnings = new List<ApprovalWarning>();
        if (request.AlreadyCredited is { } credited)
        {
            warnings.Add(new ApprovalWarning(
                $"Already credited by credit note {credited.DocNum}",
                "Approving this would credit the invoice twice. Turn it down."));
        }

        if (detail.InvoiceRoom is { Exceeds: true } room)
        {
            warnings.Add(new ApprovalWarning($"More than invoice {room.InvoiceDocNum} has left to credit", room.Summary));
        }

        var unusual = CreditNoteReturnWarehouse.Unusual(detail.Lines);
        if (unusual.Count > 0)
        {
            warnings.Add(new ApprovalWarning(
                $"Unusual warehouse: {string.Join(", ", unusual)}",
                $"Credit notes normally return stock to {CreditNoteReturnWarehouse.Expected}. Turn it down and ask for the draft to be corrected if that is wrong."));
        }

        var facts = new List<ApprovalFact>
        {
            new("Customer", ApprovalText.Or(request.CardCode, "Not given")),
            new("Customer reference", ApprovalText.Or(request.NumAtCard, "None")),
            new("Credit warehouse", ApprovalText.Or(string.Join(", ", CreditNoteReturnWarehouse.Used(detail.Lines)), "Not given")),
            new("Left to credit on invoice", detail.InvoiceRoom is { } left
                ? ApprovalText.Money(left.Left, left.Currency)
                : ApprovalText.Or(detail.InvoiceRoomMessage, "Not known")),
            new("Attachments", detail.AttachmentsUnavailable
                ? "Could not be read"
                : detail.Attachments.Count == 0 ? "None" : ApprovalText.Count(detail.Attachments.Count, "file", "files"))
        };

        var path = new List<ApprovalStep>
        {
            new(ApprovalText.Clean(request.OriginatorName) ?? ApprovalText.Or(request.OriginatorUserCode, "Not recorded"), "raised it in SAP")
        };
        path.AddRange(detail.Decisions
            .Where(line => !string.Equals(line.Status, "Pending", StringComparison.OrdinalIgnoreCase) && line.Status.Length > 0)
            .Select(line => new ApprovalStep(
                ApprovalText.Clean(line.UserName) ?? ApprovalText.Or(line.UserCode, "Approver"),
                SapDecision(line.Status, line.DecidedDate))));
        if (string.Equals(request.Status, "Pending", StringComparison.OrdinalIgnoreCase))
        {
            path.Add(new ApprovalStep(
                ApprovalText.Or(detail.Stage?.Name ?? request.StageName, "Approver"),
                detail.Stage?.ApproversRequired is > 1 and int needed ? $"needs {needed} approvals" : "needs one approval",
                Waiting: true));
        }

        return new ApprovalDetail
        {
            Reason = ApprovalText.Clean(request.Comments) ?? ApprovalText.Clean(request.Remarks),
            Warnings = warnings,
            Facts = facts,
            Lines = detail.Lines
                .Select(line => new ApprovalLine(
                    ApprovalText.Item(line.ItemCode, line.ItemDescription),
                    ApprovalText.Quantity(line.Quantity),
                    ApprovalText.Money(line.LineTotal + line.VatSum, null)))
                .ToList(),
            LastColumn = "Total incl. VAT",
            Path = path,
            CanApprove = request.CanApprove,
            CanTurnDown = request.CanDecide,
            CanAdd = request.CanAdd,
            BlockedNote = request.CanAdd || request.CanApprove ? null : request.StatusNote,
            ApproveLabel = $"Approve {ApprovalText.Money(request.DocTotal, request.DocCurrency)}",
            ApproveNote = "Approving records your decision in SAP. The credit note is added in a separate step.",
            AddLabel = "Add credit note",
            AddNote = "Adding posts the credit note in SAP and sends it for fiscalisation. This cannot be undone."
        };
    }

    internal static string SapDecision(string status, DateTime? on)
    {
        var word = status.ToLowerInvariant() switch
        {
            "approved" => "approved",
            "notapproved" or "rejected" => "turned it down",
            _ => status
        };
        return on is DateTime day ? $"{word}, {ApprovalText.Day(day)}" : word;
    }
}
