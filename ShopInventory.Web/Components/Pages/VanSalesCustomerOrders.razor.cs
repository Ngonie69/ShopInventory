using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>
/// The back office's view of orders van sales customers placed themselves.
/// </summary>
/// <remarks>
/// Behaviour lives here rather than in the markup, per the repo's Blazor rules: the page renders,
/// this decides. The three things it decides are what to load, what "record delivery" sends, and
/// what to say when the API refuses.
/// </remarks>
public partial class VanSalesCustomerOrders
{
    private VanSalesRouteLoadModel load = new();
    private bool isBusy;

    /// <summary>
    /// Defaults to tomorrow, which is the day being loaded for.
    /// </summary>
    /// <remarks>
    /// The depot looks at this screen the afternoon before a run, so today's orders are already on
    /// a van. Opening on today would show a list nobody can act on.
    /// </remarks>
    private DateTime? visitDate = DateTime.Today.AddDays(1);

    private string? businessPartnerCode;
    private string? status;

    [CascadingParameter] private Task<AuthenticationState> AuthenticationStateTask { get; set; } = default!;

    /// <summary>
    /// Whether this person records deliveries and converts orders. A manager reads the orders and
    /// does neither; the API refuses a manager <c>vansales.customer_orders.fulfil</c>.
    /// </summary>
    private bool canFulfil;

    private bool filtersOpen;

    private int ActiveFilterCount =>
        (string.IsNullOrWhiteSpace(businessPartnerCode) ? 0 : 1) + (string.IsNullOrEmpty(status) ? 0 : 1);

    private Task ClearFiltersAsync()
    {
        businessPartnerCode = null;
        status = null;
        return ReloadAsync();
    }

    protected override async Task OnInitializedAsync()
    {
        canFulfil = UserRoles.IsInAnyRole((await AuthenticationStateTask).User, UserRoles.VanCustomerOrderFulfilRoles);
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        using var pageReads = PageReads.Bind(PageLifetime);
        isBusy = true;

        try
        {
            var parsedStatus = Enum.TryParse<VanSalesOrderStatusModel>(status, out var value)
                ? value
                : (VanSalesOrderStatusModel?)null;

            load = await VanSalesOrderService.GetRouteLoadAsync(
                businessPartnerCode,
                routeCode: null,
                visitDate,
                parsedStatus);

            // Seeded with the ordered quantity, because delivering everything is the common case.
            // A form starting at zero invites a hurried submit that records the whole round as
            // undelivered.
            foreach (var line in load.Orders.SelectMany(o => o.Lines))
            {
                line.DeliveredInput = line.QuantityOrdered;
            }
        }
        finally
        {
            isBusy = false;
        }
    }

    private async Task RecordDeliveryAsync(VanSalesOrderModel order)
    {
        isBusy = true;

        try
        {
            var request = new RecordVanSalesDeliveryModel
            {
                Lines = order.Lines
                    .Select(l => new RecordVanSalesDeliveryLineModel
                    {
                        LineNumber = l.LineNumber,
                        QuantityFulfilled = l.DeliveredInput
                    })
                    .ToList()
            };

            var updated = await VanSalesOrderService.RecordDeliveryAsync(order.Id, request);

            Snackbar.Add(
                $"Recorded delivery for {updated.OrderNumber}: {StatusLabel(updated.Status).ToLowerInvariant()}.",
                MudBlazor.Severity.Success);

            await ReloadAsync();
        }
        catch (Exception ex)
        {
            // The API's own sentence — "more was delivered than ordered for FRM001" — rather than a
            // generic failure. It names what to change.
            Snackbar.Add(ex.Message, MudBlazor.Severity.Error);
        }
        finally
        {
            isBusy = false;
        }
    }

    private async Task ConvertAsync(VanSalesOrderModel order)
    {
        isBusy = true;

        try
        {
            var result = await VanSalesOrderService.ConvertAsync(order.Id);

            Snackbar.Add(
                $"{result.VanSalesOrderNumber} converted to sales order {result.SalesOrderNumber}.",
                MudBlazor.Severity.Success);

            await ReloadAsync();
        }
        catch (Exception ex)
        {
            Snackbar.Add(ex.Message, MudBlazor.Severity.Error);
        }
        finally
        {
            isBusy = false;
        }
    }

    /// <summary>
    /// The four statuses an operator can filter to, plus the resting "Open only".
    /// </summary>
    /// <remarks>
    /// Built from the two helpers below rather than spelled out, so a status added to the model
    /// cannot arrive in the filter with a label the list already uses or a tone the badge does not.
    /// "Open only" is the empty value every filter in this app uses for its resting state, which is
    /// why it needs no IsUnset flag — NocturneSelect reads an empty string as unset already.
    /// </remarks>
    private static readonly NocturneSelectOption<string>[] StatusFilterOptions =
    [
        new(string.Empty, "Open only", "neutral") { RuleAfter = true },
        Option(VanSalesOrderStatusModel.Fulfilled),
        Option(VanSalesOrderStatusModel.PartiallyFulfilled),
        Option(VanSalesOrderStatusModel.Cancelled),
        Option(VanSalesOrderStatusModel.Expired)
    ];

    private static NocturneSelectOption<string> Option(VanSalesOrderStatusModel status) =>
        new(status.ToString(), StatusLabel(status), StatusFamily(status));

    /// <summary>
    /// The status in an operator's words.
    /// </summary>
    /// <remarks>
    /// "Part delivered" rather than "PartiallyFulfilled": this is the row someone will be asked
    /// about by a shop, and the label should read the way the conversation will.
    /// </remarks>
    internal static string StatusLabel(VanSalesOrderStatusModel status) => status switch
    {
        VanSalesOrderStatusModel.Accepted => "Awaiting delivery",
        VanSalesOrderStatusModel.Fulfilled => "Delivered",
        VanSalesOrderStatusModel.PartiallyFulfilled => "Part delivered",
        VanSalesOrderStatusModel.Cancelled => "Cancelled",
        VanSalesOrderStatusModel.Expired => "Not delivered",
        _ => status.ToString()
    };

    /// <summary>
    /// The same status as a Nocturne family, feeding both the filter's swatch and the badge on
    /// each order. One helper, because two switches over the same statuses drift apart the first
    /// time one is added.
    /// </summary>
    /// <remarks>
    /// Only three of the five say anything. "Awaiting delivery" is neutral because it is an order
    /// doing exactly what it should — nothing has happened to it yet, and a colour here would
    /// compete with the rows that have earned one. Delivered is good. Part delivered and Cancelled
    /// share warn: both are orders that did not go the way they were placed and are worth an eye.
    /// Bad is kept for the one nobody chose — an order that expired undelivered.
    ///
    /// These have been revised twice, which is why <c>VanSalesOrderToneTests</c> now pins them:
    /// the mapping is a judgement, and a judgement nobody can see is one that quietly rots. The
    /// badge cannot be exercised locally either — the development database holds no orders.
    /// </remarks>
    internal static string StatusFamily(VanSalesOrderStatusModel status) => status switch
    {
        VanSalesOrderStatusModel.Accepted => "neutral",
        VanSalesOrderStatusModel.Fulfilled => "good",
        VanSalesOrderStatusModel.PartiallyFulfilled => "warn",
        VanSalesOrderStatusModel.Cancelled => "warn",
        VanSalesOrderStatusModel.Expired => "bad",
        _ => "neutral"
    };
}
