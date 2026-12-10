using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>
/// Follows an approved sales order through its post to SAP, which the API now makes behind the
/// approve call, so the page that approved it can say how it went.
/// </summary>
/// <remarks>
/// The approve call answers in well under a second with the order still at its status and
/// <see cref="SalesOrderDto.IsPostingToSap"/> set; the post itself usually lands within a few
/// seconds. This reads the local copy of the order, which is cheap, until the post has settled.
/// </remarks>
public static class SalesOrderSapPostWatch
{
    /// <summary>How often the order is read while its post is under way.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a page keeps watching. A post still running after this is left to the list and the
    /// approver's notifications; SAP's longest adds on 9 Dec 2026 took 17 s.
    /// </summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The order once its post has settled, either way; null when it is still posting after
    /// <paramref name="giveUpAfter"/> or the watch was cancelled. A failed read is retried, not
    /// reported, since the next one usually works.
    /// </summary>
    public static async Task<SalesOrderDto?> WaitForSapPostAsync(
        ISalesOrderService salesOrderService,
        int orderId,
        CancellationToken cancellationToken,
        TimeSpan? pollInterval = null,
        TimeSpan? giveUpAfter = null)
    {
        var interval = pollInterval ?? PollInterval;
        var deadline = DateTime.UtcNow + (giveUpAfter ?? GiveUpAfter);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            SalesOrderDto? order;
            try
            {
                order = await salesOrderService.GetLocalSalesOrderByIdAsync(orderId);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                order = null;
            }

            if (order is { IsPostingToSap: false })
            {
                return order;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>How the API's sync error begins when SAP could not be asked whether it took the order.</summary>
    private const string UncertainSyncErrorPrefix = "The SAP posting result is uncertain";

    /// <summary>What to tell the approver once the order's post has settled.</summary>
    public static (string Message, bool Posted) Describe(SalesOrderDto order)
    {
        if (order.IsSynced || order.SAPDocNum.HasValue)
        {
            return (order.SAPDocNum.HasValue
                ? $"Order {order.OrderNumber} posted to SAP as Doc #{order.SAPDocNum}."
                : $"Order {order.OrderNumber} posted to SAP.", true);
        }

        // The API's wording when SAP could not be asked whether it took the order: it may be there.
        if (order.SyncError?.StartsWith(UncertainSyncErrorPrefix, StringComparison.Ordinal) == true)
        {
            return ($"SAP did not confirm whether it took order {order.OrderNumber}. Approving it again in a few minutes looks for it in SAP first.", false);
        }

        return (string.IsNullOrWhiteSpace(order.SyncError)
            ? $"Order {order.OrderNumber} was not posted to SAP and is waiting for approval again."
            : $"Order {order.OrderNumber} was not posted to SAP: {order.SyncError}", false);
    }
}
