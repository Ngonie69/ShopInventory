using ErrorOr;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>Changes proposed to a transfer request, held until somebody approves them.</summary>
public sealed class TransferRequestChangeSource(IInventoryTransferService transfers) : IApprovalSource
{
    private const int PageSize = 100;

    public ApprovalSourceKind Kind => ApprovalSourceKind.TransferRequestChanges;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var response = await transfers.GetPendingRequestEditsAsync(PendingRequestEditStatuses.AwaitingApproval, pageSize: PageSize);
        return response is null
            ? Errors.Approval.LoadFailed("The changes to transfer requests could not be read.")
            : new ApprovalQueue(
                response.Items.Where(change => change.CanCurrentUserDecide).Select(ToItem).ToList(),
                response.Items.Count >= PageSize);
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        // There is no read of one change by its id; the request's own waiting change is the same record.
        var parts = item.Key.Split('|');
        var response = await transfers.GetPendingRequestEditsAsync(PendingRequestEditStatuses.AwaitingApproval, int.Parse(parts[1]));
        if (response is null)
        {
            return Errors.Approval.LoadFailed("This change could not be read.");
        }

        var change = response.Items.FirstOrDefault(edit => edit.Id == Guid.Parse(parts[0]));
        return change is null ? Errors.Approval.NoLongerWaiting("This change") : ToDetail(change);
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        var (success, message) = await transfers.DecidePendingRequestEditAsync(
            Guid.Parse(item.Key.Split('|')[0]), decision.Approve ? "Approved" : "NotApproved", remarks: decision.Reason);
        return success ? new ApprovalOutcome(message) : Errors.Approval.DecisionFailed(message);
    }

    internal static ApprovalItem ToItem(PendingTransferRequestEditDto change) => new()
    {
        Source = ApprovalSourceKind.TransferRequestChanges,
        Category = ApprovalCategory.Transfers,
        Key = $"{change.Id}|{change.RequestDocEntry}",
        Kind = "Transfer request change",
        Reference = $"request {change.RequestDocNum}",
        Name = ApprovalText.Route(change.FromWarehouse, change.ToWarehouse),
        Figure = ApprovalText.Units(change.ProposedLines.Sum(line => line.Quantity)),
        Reason = ApprovalText.Clean(change.Reason),
        RaisedBy = ApprovalText.Clean(change.CreatedByName),
        RaisedOn = ApprovalText.Cat(change.CreatedAtUtc),
        RaisedTimeKnown = true
    };

    internal static ApprovalDetail ToDetail(PendingTransferRequestEditDto change)
    {
        var before = change.OriginalLines
            .Where(line => line.LineNum is not null)
            .GroupBy(line => line.LineNum!.Value)
            .ToDictionary(group => group.Key, group => group.First());
        var kept = change.ProposedLines.Where(line => line.LineNum is not null).Select(line => line.LineNum!.Value).ToHashSet();

        var lines = change.ProposedLines
            .Select(line => new ApprovalLine(
                ApprovalText.Item(line.ItemCode, line.ItemDescription),
                ApprovalText.Quantity(line.Quantity),
                line.LineNum is int number && before.TryGetValue(number, out var was) ? ApprovalText.Quantity(was.Quantity) : "New line"))
            .Concat(change.OriginalLines
                .Where(line => line.LineNum is int number && !kept.Contains(number))
                .Select(line => new ApprovalLine(ApprovalText.Item(line.ItemCode, line.ItemDescription), "Removed", ApprovalText.Quantity(line.Quantity))))
            .ToList();

        var facts = new List<ApprovalFact>
        {
            new("From", Moved(change.FromWarehouse, change.ProposedFromWarehouse)),
            new("To", Moved(change.ToWarehouse, change.ProposedToWarehouse)),
            new("Transfer request", change.RequestDocNum.ToString())
        };
        if (change.ProposedDueDate is { } dueDate)
            facts.Add(new("Due date", $"Changed to {dueDate:d MMM yyyy}"));
        if (change.ProposedComments is { } comments)
            facts.Add(new("Comments", comments.Length == 0 ? "Cleared" : $"Changed to \"{comments}\""));

        return new ApprovalDetail
        {
            Reason = ApprovalText.Clean(change.Reason),
            Facts = facts,
            Lines = lines,
            LastColumn = "Was",
            Path = ApprovalText.Path(change.CreatedByName, change.ApprovalStages),
            CanApprove = change.CanCurrentUserDecide,
            CanTurnDown = change.CanCurrentUserDecide,
            BlockedNote = change.CanCurrentUserDecide ? null : "This change is waiting on somebody else.",
            ApproveNote = "Once every stage has approved, the request is changed in SAP."
        };
    }

    private static string Moved(string? from, string? to) =>
        string.IsNullOrWhiteSpace(to) || string.Equals(from, to, StringComparison.OrdinalIgnoreCase)
            ? ApprovalText.Or(from, "Not given")
            : $"{ApprovalText.Or(from, "?")}, changed to {to}";
}
