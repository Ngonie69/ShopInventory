using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Authentication;
using ShopInventory.Models;
using ShopInventory.DTOs;
using ShopInventory.Features.Prices.Queries.GetCachedPrices;
using ShopInventory.Features.Prices.Queries.GetAllPrices;
using ShopInventory.Features.Prices.Queries.GetGroupedPrices;
using ShopInventory.Features.Prices.Queries.GetPriceByItemCode;
using ShopInventory.Features.Prices.Queries.GetPricesByCurrency;
using ShopInventory.Features.Prices.Queries.GetPriceLists;
using ShopInventory.Features.Prices.Queries.GetPricesByPriceList;
using ShopInventory.Features.Prices.Queries.GetItemPriceFromList;
using ShopInventory.Features.Prices.Queries.GetPricesByBusinessPartner;
using ShopInventory.Features.Prices.Commands.SyncPriceCatalog;
using ShopInventory.Features.Prices.Commands.SyncSpecialPrices;
using ShopInventory.Features.Prices.Commands.SyncItemPricesForPriceList;
using ShopInventory.Middleware;

namespace ShopInventory.Controllers;

// The sync triggers take sync.manage (Admin and the API keys): they re-read SAP's whole catalogue and
// are offered only on Settings → Data Sync, which is Admin only. Reads stay on "ApiAccess".
[Route("api/[controller]")]
[Authorize(Policy = "ApiAccess")]
public class PriceController(IMediator mediator) : ApiControllerBase
{
    /// <summary>
    /// Get cached prices (as of the last catalogue sync from Settings → Data Sync)
    /// </summary>
    [HttpGet("cached")]
    [RequirePermission(Permission.ViewProducts, Permission.CreateSalesOrders)]
    public async Task<IActionResult> GetCachedPrices(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetCachedPricesQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Get all prices directly from SAP
    /// </summary>
    [HttpGet]
    [RequirePermission(Permission.ViewProducts, Permission.CreateSalesOrders)]
    public async Task<IActionResult> GetAllPrices(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetAllPricesQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Prices grouped by item
    /// </summary>
    [HttpGet("grouped")]
    [RequirePermission(Permission.ViewProducts, Permission.CreateSalesOrders)]
    public async Task<IActionResult> GetGroupedPrices(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetGroupedPricesQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Prices for one item
    /// </summary>
    [HttpGet("{itemCode}")]
    [RequirePermission(Permission.ViewProducts, Permission.CreateSalesOrders)]
    public async Task<IActionResult> GetPriceByItemCode(string itemCode, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetPriceByItemCodeQuery(itemCode), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Prices in one currency
    /// </summary>
    [HttpGet("currency/{currency}")]
    [RequirePermission(Permission.ViewProducts, Permission.CreateSalesOrders)]
    public async Task<IActionResult> GetPricesByCurrency(string currency, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetPricesByCurrencyQuery(currency), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The price lists
    /// </summary>
    [HttpGet("pricelists")]
    [RequirePermission(Permission.ViewProducts, Permission.CreateSalesOrders)]
    public async Task<IActionResult> GetPriceLists([FromQuery] bool? forceRefresh = null, CancellationToken cancellationToken = default)
    {
        if (forceRefresh == true)
        {
            return BadRequest(new
            {
                Message = "Price lists are served from the local database. Use POST api/price/sync to refresh local price data from SAP."
            });
        }

        var result = await mediator.Send(new GetPriceListsQuery(false), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Sync the price lists
    /// </summary>
    [HttpPost("pricelists/sync")]
    [RequirePermission(Permission.ManageSync)]
    [SapBackgroundWork]
    public async Task<IActionResult> SyncPriceLists(CancellationToken cancellationToken)
    {
        using var syncTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var result = await mediator.Send(new SyncPriceCatalogCommand(), syncTimeout.Token);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Force a price sync from SAP
    /// </summary>
    [HttpPost("sync")]
    [RequirePermission(Permission.ManageSync)]
    [SapBackgroundWork]
    public async Task<IActionResult> SyncPriceCatalog(CancellationToken cancellationToken)
    {
        using var syncTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var result = await mediator.Send(new SyncPriceCatalogCommand(), syncTimeout.Token);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Sync the special prices from SAP
    /// </summary>
    /// <remarks>
    /// Apart from the catalogue sync above, which leaves special prices alone: there are far fewer of
    /// them, so they can be refreshed without walking every price list.
    /// </remarks>
    [HttpPost("special-prices/sync")]
    [RequirePermission(Permission.ManageSync)]
    [SapBackgroundWork]
    public async Task<IActionResult> SyncSpecialPrices(CancellationToken cancellationToken = default)
    {
        using var syncTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var result = await mediator.Send(new SyncSpecialPricesCommand(), syncTimeout.Token);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Items on one price list
    /// </summary>
    [HttpGet("pricelists/{priceListNum:int}/items")]
    [RequirePermission(Permission.ViewProducts, Permission.CreateSalesOrders)]
    public async Task<IActionResult> GetPricesByPriceList(
        int priceListNum,
        [FromQuery] bool? forceRefresh = null,
        CancellationToken cancellationToken = default)
    {
        if (forceRefresh == true)
        {
            return BadRequest(new
            {
                Message = $"Prices are served from the local database. Use POST api/price/pricelists/{priceListNum}/sync or POST api/price/sync to refresh from SAP."
            });
        }

        var result = await mediator.Send(new GetPricesByPriceListQuery(priceListNum, false), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Sync one price list
    /// </summary>
    [HttpPost("pricelists/{priceListNum:int}/sync")]
    [RequirePermission(Permission.ManageSync)]
    public async Task<IActionResult> SyncItemPricesForPriceList(int priceListNum, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new SyncItemPricesForPriceListCommand(priceListNum), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One item's price on one list
    /// </summary>
    [HttpGet("pricelists/{priceListNum:int}/items/{itemCode}")]
    [RequirePermission(Permission.ViewProducts, Permission.CreateSalesOrders)]
    public async Task<IActionResult> GetItemPriceFromList(int priceListNum, string itemCode, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetItemPriceFromListQuery(priceListNum, itemCode), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Customer-specific pricing
    /// </summary>
    [HttpGet("businesspartner/{cardCode}")]
    [RequirePermission(Permission.ViewProducts, Permission.CreateSalesOrders)]
    public async Task<IActionResult> GetPricesByBusinessPartner(
        string cardCode,
        [FromQuery] bool? forceRefresh = null,
        [FromQuery] string[]? itemCodes = null,
        [FromQuery] bool useLivePricing = true,
        CancellationToken cancellationToken = default)
    {
        if (forceRefresh == true)
        {
            return BadRequest(new
            {
                Message = "Force refresh is not supported on this GET endpoint. Refresh the underlying price list through the explicit sync endpoint."
            });
        }

        var requestedItemCodes = itemCodes?
            .SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var result = await mediator.Send(
            new GetPricesByBusinessPartnerQuery(cardCode, false, requestedItemCodes, useLivePricing),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }
}
