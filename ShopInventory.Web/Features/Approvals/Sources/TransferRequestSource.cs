using System.Globalization;
using ErrorOr;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Features.InventoryTransfers;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>
/// Open SAP transfer requests at an approval stage this person decides. Approving here records the approval;
/// turning the request into a transfer stays on the Transfers page.
/// </summary>
public sealed class TransferRequestSource(IInventoryTransferService transfers, IApprovalProcessService approvals) : IApprovalSource
{
    /// <summary>SAP answers one page of the newest open requests; walking further took longer than a page may.</summary>
    private const int PageSize = 100;

    public ApprovalSourceKind Kind => ApprovalSourceKind.TransferRequests;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var (response, error) = await transfers.GetTransferRequestsAsync(1, PageSize, "open", includeLines: false);
        if (response is null)
        {
            return Errors.Approval.LoadFailed(error ?? "The transfer requests could not be read from SAP.");
        }

        var person = PersonOf(caller);
        return new ApprovalQueue(
            (response.TransferRequests ?? []).Where(request => StageFor(request, person) is not null).Select(ToItem).ToList(),
            response.HasMore);
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var request = await transfers.GetTransferRequestByDocEntryAsync(int.Parse(item.Key));
        return request is null
            ? Errors.Approval.LoadFailed("This transfer request could not be read from SAP.")
            : ToDetail(request, StageFor(request, PersonOf(caller)));
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(decision.Token, out var stageId))
        {
            return Errors.Approval.NoLongerWaiting($"Transfer request {item.Reference}");
        }

        var (success, message, _) = await approvals.SubmitDecisionAsync(
            int.Parse(item.Key), stageId, decision.Approve ? "Approved" : "NotApproved", decision.Reason);
        return success ? new ApprovalOutcome(message) : Errors.Approval.DecisionFailed(message);
    }

    private static TransferRequestDecisionRules.Person PersonOf(ApprovalCaller caller) => new(caller.UserId, caller.Role, caller.Warehouses);

    internal static ApprovalStageProgressModel? StageFor(InventoryTransferRequestDto request, TransferRequestDecisionRules.Person person) =>
        request.ApprovalStages.FirstOrDefault(stage => TransferRequestDecisionRules.CanDecideStage(request, stage, person));

    internal static ApprovalItem ToItem(InventoryTransferRequestDto request) => new()
    {
        Source = ApprovalSourceKind.TransferRequests,
        Category = ApprovalCategory.Transfers,
        Key = request.DocEntry.ToString(),
        Kind = "Transfer request",
        Reference = request.DocNum.ToString(),
        Name = ApprovalText.Route(request.FromWarehouse, request.ToWarehouse),
        Reason = ApprovalText.Clean(request.Comments),
        RaisedBy = ApprovalText.Clean(request.RequesterName),
        RaisedOn = DateTime.TryParse(request.DocDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var raised) ? raised.Date : null
    };

    internal static ApprovalDetail ToDetail(InventoryTransferRequestDto request, ApprovalStageProgressModel? stage) => new()
    {
        Reason = ApprovalText.Clean(request.Comments),
        Facts =
        [
            new("From", ApprovalText.Or(request.FromWarehouse, "Not given")),
            new("To", ApprovalText.Or(request.ToWarehouse, "Not given")),
            new("Needed by", DateTime.TryParse(request.DueDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var due) ? ApprovalText.Day(due) : "Not given"),
            new("Your stage", ApprovalText.Or(stage?.StageName, "None"))
        ],
        Lines = (request.Lines ?? [])
            .Select(line => new ApprovalLine(ApprovalText.Item(line.ItemCode, line.ItemDescription), ApprovalText.Quantity(line.Quantity)))
            .ToList(),
        Path = ApprovalText.Path(request.RequesterName, request.ApprovalStages),
        CanApprove = stage is not null,
        CanTurnDown = stage is not null,
        BlockedNote = stage is null ? "This request is no longer waiting on you." : null,
        ApproveNote = "Approving records your approval. No stock moves until the request is converted on Transfers.",
        Token = stage?.StageId.ToString()
    };
}
