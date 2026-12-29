using ErrorOr;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>Transfers raised in this app and held by its own approval process.</summary>
public sealed class PendingTransferSource(IInventoryTransferService transfers) : IApprovalSource
{
    private const int PageSize = 200;

    public ApprovalSourceKind Kind => ApprovalSourceKind.Transfers;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var response = await transfers.GetPendingTransfersAsync(PendingTransferStatuses.AwaitingApproval, pageSize: PageSize);
        if (response is null)
        {
            return Errors.Approval.LoadFailed("The transfers waiting for approval could not be read.");
        }

        return new ApprovalQueue(
            response.Items.Where(transfer => transfer.CanCurrentUserDecide).Select(ToItem).ToList(),
            response.TotalCount > response.Items.Count);
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var id = Guid.Parse(item.Key);
        var transfer = await transfers.GetPendingTransferAsync(id);
        if (transfer is null)
        {
            return Errors.Approval.LoadFailed("This transfer could not be read.");
        }

        // Advisory: a failed stock read leaves the column empty and the decision as it was.
        PendingTransferStockCheck? stock = null;
        try
        {
            stock = await transfers.CheckPendingTransferStockAsync(id, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            stock = null;
        }

        return ToDetail(transfer, stock);
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        var (success, message, _) = await transfers.DecidePendingTransferAsync(
            Guid.Parse(item.Key), decision.Approve ? "Approved" : "NotApproved", remarks: decision.Reason,
            linesVersion: decision.Token);
        return success ? new ApprovalOutcome(message) : Errors.Approval.DecisionFailed(message);
    }

    internal static ApprovalItem ToItem(PendingInventoryTransferDto transfer) => new()
    {
        Source = ApprovalSourceKind.Transfers,
        Category = ApprovalCategory.Transfers,
        Key = transfer.Id.ToString(),
        Kind = "Transfer",
        Reference = ApprovalText.Or(transfer.DraftNumber, "draft"),
        Name = ApprovalText.Route(transfer.FromWarehouse, transfer.ToWarehouse),
        Figure = ApprovalText.Units(transfer.TotalQuantity),
        Reason = ApprovalText.Clean(transfer.Comments),
        RaisedBy = ApprovalText.Clean(transfer.CreatedByName),
        RaisedOn = ApprovalText.Cat(transfer.CreatedAtUtc),
        RaisedTimeKnown = true
    };

    internal static ApprovalDetail ToDetail(PendingInventoryTransferDto transfer, PendingTransferStockCheck? stock)
    {
        var shortLines = stock?.Lines.Where(line => line.IsShort).ToList() ?? [];
        var available = stock?.Lines
            .GroupBy(line => line.LineNumber)
            .ToDictionary(group => group.Key, group => group.First().AvailableQuantity) ?? [];
        var waiting = transfer.Status == PendingTransferStatuses.AwaitingApproval;
        var canDecide = waiting && transfer.CanCurrentUserDecide;
        var last = transfer.ApprovalStages.Count(stage => stage.Status == "Pending") <= 1;

        return new ApprovalDetail
        {
            // The requester may still change the lines, so the decision names the ones shown here.
            Token = transfer.LinesVersion,
            Reason = ApprovalText.Clean(transfer.Comments),
            Warnings = shortLines.Count == 0
                ? []
                : [new ApprovalWarning(
                    $"Not enough stock in {ApprovalText.Or(transfer.FromWarehouse, "the source warehouse")} for {ApprovalText.Count(shortLines.Count, "line", "lines")}",
                    "SAP refuses a transfer it cannot fill. Open Transfers to change the quantities, or turn it down.")],
            Facts =
            [
                new("From", ApprovalText.Or(transfer.FromWarehouse, "Not given")),
                new("To", ApprovalText.Or(transfer.ToWarehouse, "Not given")),
                new("Lines", transfer.LineCount.ToString()),
                new("Approval process", ApprovalText.Or(transfer.ApprovalTemplateName, "Standard"))
            ],
            Lines = transfer.Lines
                .Select(line => new ApprovalLine(
                    ApprovalText.Item(line.ItemCode, line.ItemDescription),
                    ApprovalText.Quantity(line.Quantity),
                    stock is null ? null
                        : available.GetValueOrDefault(line.LineNum) is decimal left ? ApprovalText.Quantity(left) : "Not known"))
                .ToList(),
            LastColumn = stock is null ? null : "In stock",
            Path = ApprovalText.Path(transfer.CreatedByName, transfer.ApprovalStages),
            CanApprove = canDecide,
            CanTurnDown = canDecide,
            BlockedNote = canDecide ? null : waiting ? "This transfer is waiting on somebody else." : "This transfer is no longer waiting.",
            ApproveNote = last
                ? "This is the last approval, so approving posts the transfer to SAP."
                : "Another stage still has to approve after you."
        };
    }
}
