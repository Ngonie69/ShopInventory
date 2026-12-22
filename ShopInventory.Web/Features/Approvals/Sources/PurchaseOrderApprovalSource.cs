using ErrorOr;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>Purchase orders submitted for approval. Turning one down cancels it, with the reason on the order.</summary>
public sealed class PurchaseOrderApprovalSource(IPurchaseOrderService orders, IAuditService auditService) : IApprovalSource
{
    private const int PageSize = 100;

    public ApprovalSourceKind Kind => ApprovalSourceKind.PurchaseOrders;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var response = await orders.GetPurchaseOrdersAsync(1, PageSize, PurchaseOrderStatus.Pending);
        return response is null
            ? Errors.Approval.LoadFailed("The purchase orders waiting for approval could not be read.")
            : new ApprovalQueue(
                (response.Orders ?? []).Where(order => order.Status == PurchaseOrderStatus.Pending).Select(ToItem).ToList(),
                response.TotalCount > PageSize);
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var order = await orders.GetPurchaseOrderByIdAsync(int.Parse(item.Key));
        return order is null ? Errors.Approval.LoadFailed("This purchase order could not be read.") : ToDetail(order);
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        var id = int.Parse(item.Key);

        // The status route takes any status from any other, so without this read a stale inbox could cancel an
        // order that has since been approved and sent.
        var current = await orders.GetPurchaseOrderByIdAsync(id);
        if (current is null)
        {
            return Errors.Approval.DecisionFailed("This purchase order could not be read, so nothing was decided. Try again.");
        }

        if (current.Status != PurchaseOrderStatus.Pending)
        {
            return Errors.Approval.NoLongerWaiting($"Purchase order {current.OrderNumber}");
        }

        try
        {
            var decided = decision.Approve
                ? await orders.ApproveAsync(id)
                : await orders.UpdateStatusAsync(id, PurchaseOrderStatus.Cancelled, decision.Reason);
            if (decided is null)
            {
                return Errors.Approval.DecisionFailed($"Purchase order {current.OrderNumber} could not be {(decision.Approve ? "approved" : "turned down")}. Try again.");
            }
        }
        catch (HttpRequestException refused)
        {
            return Errors.Approval.DecisionFailed(refused.Message);
        }

        if (decision.Approve)
        {
            await auditService.LogAsync(AuditActions.ApprovePurchaseOrder, "PurchaseOrder", item.Key);
        }

        return new ApprovalOutcome(decision.Approve
            ? $"Purchase order {current.OrderNumber} approved."
            : $"Purchase order {current.OrderNumber} turned down and cancelled.");
    }

    internal static ApprovalItem ToItem(PurchaseOrderDto order) => new()
    {
        Source = ApprovalSourceKind.PurchaseOrders,
        Category = ApprovalCategory.PurchaseOrders,
        Key = order.Id.ToString(),
        Kind = "Purchase order",
        Reference = order.OrderNumber,
        Name = ApprovalText.Clean(order.CardName) ?? order.CardCode,
        Figure = ApprovalText.Money(order.DocTotal, order.Currency),
        Reason = ApprovalText.Clean(order.Comments),
        RaisedBy = ApprovalText.Clean(order.CreatedByUserName) ?? ApprovalText.Clean(order.BuyerName),
        RaisedOn = ApprovalText.Cat(order.CreatedAt),
        RaisedTimeKnown = true
    };

    internal static ApprovalDetail ToDetail(PurchaseOrderDto order)
    {
        var waiting = order.Status == PurchaseOrderStatus.Pending;
        return new ApprovalDetail
        {
            Reason = ApprovalText.Clean(order.Comments),
            Facts =
            [
                new("Supplier", order.CardCode),
                new("Delivery date", order.DeliveryDate is DateTime due ? ApprovalText.Day(due) : "Not given"),
                new("Supplier reference", ApprovalText.Or(order.SupplierRefNo, "None")),
                new("Warehouse", ApprovalText.Or(order.WarehouseCode, "Not given"))
            ],
            Lines = order.Lines
                .Select(line => new ApprovalLine(
                    ApprovalText.Item(line.ItemCode, line.ItemDescription),
                    ApprovalText.Quantity(line.Quantity),
                    ApprovalText.Money(line.UnitPrice, null)))
                .ToList(),
            LastColumn = "Unit price",
            Path =
            [
                new(ApprovalText.Or(order.CreatedByUserName ?? order.BuyerName, "Not recorded"), "raised it"),
                new("Administrator", waiting ? "needs one approval" : order.StatusName.ToLowerInvariant(), waiting)
            ],
            CanApprove = waiting,
            CanTurnDown = waiting,
            BlockedNote = waiting ? null : "This order is no longer waiting for approval.",
            ApproveLabel = $"Approve {ApprovalText.Money(order.DocTotal, order.Currency)}",
            ApproveNote = "Turning it down cancels the order."
        };
    }
}
