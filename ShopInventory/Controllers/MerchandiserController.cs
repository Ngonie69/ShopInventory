using MediatR;
using ShopInventory.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Authentication;
using ShopInventory.DTOs;
using ShopInventory.Features.Merchandiser.Commands.AssignProducts;
using ShopInventory.Features.Merchandiser.Commands.AssignProductsGlobal;
using ShopInventory.Features.Merchandiser.Commands.BackfillMobileOrderTax;
using ShopInventory.Features.Merchandiser.Commands.BackfillProductDetails;
using ShopInventory.Features.Merchandiser.Commands.RemoveProducts;
using ShopInventory.Features.Merchandiser.Commands.RemoveProductsGlobal;
using ShopInventory.Features.Merchandiser.Commands.SubmitMobileOrder;
using ShopInventory.Features.Merchandiser.Commands.UpdateProductStatus;
using ShopInventory.Features.Merchandiser.Commands.UpdateProductStatusGlobal;
using ShopInventory.Features.Merchandiser.Queries.GetActiveProducts;
using ShopInventory.Features.Merchandiser.Queries.GetActiveProductsByUser;
using ShopInventory.Features.Merchandiser.Queries.GetCustomerProducts;
using ShopInventory.Features.Merchandiser.Queries.GetGlobalProducts;
using ShopInventory.Features.Merchandiser.Queries.GetMerchandiserProducts;
using ShopInventory.Features.Merchandiser.Queries.GetMerchandisers;
using ShopInventory.Features.Merchandiser.Queries.GetMobileOrderByClientRequestId;
using ShopInventory.Features.Merchandiser.Queries.GetMobileOrderById;
using ShopInventory.Features.Merchandiser.Queries.GetMobileOrders;
using ShopInventory.Features.Merchandiser.Queries.GetProductCategories;
using ShopInventory.Features.Merchandiser.Queries.GetSapSalesItems;
using ShopInventory.Models.Entities;
using System.Security.Claims;
using ShopInventory.Common.Security;
using ShopInventory.Middleware;

namespace ShopInventory.Controllers;

// Assigning and removing merchandiser products is set-up: Admin only, as /merchandiser-products is.
// Under "ApiAccess" alone any staff login could change which products every merchandiser may order.
[Route("api/[controller]")]
[Authorize(Policy = "ApiAccess")]
[Produces("application/json")]
public class MerchandiserController(IMediator mediator, ICallerAccountReader callerAccounts) : ApiControllerBase
{
    /// <summary>
    /// List the merchandisers
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetMerchandisers(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetMerchandisersQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One merchandiser's products
    /// </summary>
    [HttpGet("{userId:guid}/products")]
    public async Task<IActionResult> GetMerchandiserProducts(Guid userId, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetMerchandiserProductsQuery(userId), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The globally assigned products
    /// </summary>
    [HttpGet("products")]
    public async Task<IActionResult> GetGlobalProducts(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetGlobalProductsQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// SAP items eligible to be assigned
    /// </summary>
    [HttpGet("sap-sales-items")]
    public async Task<IActionResult> GetSapSalesItems(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetSapSalesItemsQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Assign products globally
    /// </summary>
    [HttpPost("products")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> AssignProductsGlobal([FromBody] AssignMerchandiserProductsRequest request, CancellationToken cancellationToken)
    {
        var username = await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken);
        var result = await mediator.Send(new AssignProductsGlobalCommand(request, username), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Assign products to one merchandiser
    /// </summary>
    [HttpPost("{userId:guid}/products")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> AssignProducts(Guid userId, [FromBody] AssignMerchandiserProductsRequest request, CancellationToken cancellationToken)
    {
        var username = await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken);
        var result = await mediator.Send(new AssignProductsCommand(userId, request, username), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Unassign products from every merchandiser
    /// </summary>
    [HttpDelete("products")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RemoveProductsGlobal([FromBody] AssignMerchandiserProductsRequest request, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new RemoveProductsGlobalCommand(request), cancellationToken);
        return result.Match(_ => NoContent(), errors => Problem(errors));
    }

    /// <summary>
    /// Activate or retire globally
    /// </summary>
    [HttpPut("products/status")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateProductStatusGlobal([FromBody] UpdateMerchandiserProductStatusRequest request, CancellationToken cancellationToken)
    {
        var username = await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken);
        var result = await mediator.Send(new UpdateProductStatusGlobalCommand(request, username), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Activate or retire for one merchandiser
    /// </summary>
    [HttpPut("{userId:guid}/products/status")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateProductStatus(Guid userId, [FromBody] UpdateMerchandiserProductStatusRequest request, CancellationToken cancellationToken)
    {
        var username = await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken);
        var result = await mediator.Send(new UpdateProductStatusCommand(userId, request, username), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Unassign from one merchandiser
    /// </summary>
    [HttpDelete("{userId:guid}/products")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RemoveProducts(Guid userId, [FromBody] AssignMerchandiserProductsRequest request, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new RemoveProductsCommand(userId, request), cancellationToken);
        return result.Match(_ => NoContent(), errors => Problem(errors));
    }

    /// <summary>
    /// Product categories
    /// </summary>
    [HttpGet("mobile/categories")]
    public async Task<IActionResult> GetProductCategories(CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var userId))
            return Forbid();

        var result = await mediator.Send(new GetProductCategoriesQuery(userId), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The mobile catalogue a merchandiser may sell from
    /// </summary>
    [HttpGet("mobile/active-products")]
    public async Task<IActionResult> GetActiveProductsForMobile(
        [FromQuery] string? search = null,
        [FromQuery] string? category = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 0,
        CancellationToken cancellationToken = default)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var userId))
            return Forbid();

        var result = await mediator.Send(new GetActiveProductsQuery(userId, search, category, page, pageSize), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One merchandiser's catalogue
    /// </summary>
    [HttpGet("{userId:guid}/active-products")]
    public async Task<IActionResult> GetActiveProductsForMerchandiser(
        Guid userId,
        [FromQuery] string? search = null,
        [FromQuery] string? category = null,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetActiveProductsByUserQuery(userId, search, category), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// What may be sold to one customer
    /// </summary>
    [HttpGet("mobile/customer/{cardCode}/products")]
    public async Task<IActionResult> GetActiveProductsForCustomer(
        string cardCode,
        [FromQuery] string? search = null,
        [FromQuery] string? category = null,
        CancellationToken cancellationToken = default)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var userId))
            return Forbid();

        var result = await mediator.Send(new GetCustomerProductsQuery(userId, cardCode, search, category), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Capture an order
    /// </summary>
    [HttpPost("mobile/order")]
    [MaxRequestBodySize(5 * 1024 * 1024)]
    [RequirePermission(Permission.CreateSalesOrders)]
    public async Task<IActionResult> SubmitMobileOrder([FromBody] MerchandiserOrderRequest request, CancellationToken cancellationToken)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var userId))
            return Forbid();

        if (string.IsNullOrWhiteSpace(request.ClientRequestId) && Request.Headers.TryGetValue("Idempotency-Key", out var idempotencyValues))
        {
            request.ClientRequestId = idempotencyValues.FirstOrDefault();
        }

        var result = await mediator.Send(new SubmitMobileOrderCommand(request, userId), cancellationToken);
        return result.Match(value => CreatedAtAction(nameof(GetMobileOrders), null, value), errors => Problem(errors));
    }

    /// <summary>
    /// Captured orders
    /// </summary>
    [HttpGet("mobile/orders")]
    public async Task<IActionResult> GetMobileOrders(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] SalesOrderStatus? status = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? search = null,
        [FromQuery] string? cardCode = null,
        CancellationToken cancellationToken = default)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var userId))
            return Forbid();

        var result = await mediator.Send(
            new GetMobileOrdersQuery(userId, page, pageSize, status, fromDate, toDate, search, cardCode),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Resolves the order a device's idempotency key already produced, so a draft whose submit
    /// timed out or was replayed by the idempotency middleware can be reconciled instead of keyed
    /// again. A 404 means no order exists for that key and the draft is still safe to send.
    /// </summary>
    [HttpGet("mobile/orders/by-client-request/{clientRequestId}")]
    public async Task<IActionResult> GetMobileOrderByClientRequestId(string clientRequestId, CancellationToken cancellationToken = default)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var userId))
            return Forbid();

        var result = await mediator.Send(new GetMobileOrderByClientRequestIdQuery(userId, clientRequestId), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One order
    /// </summary>
    [HttpGet("mobile/orders/{id:int}")]
    public async Task<IActionResult> GetMobileOrderById(int id, CancellationToken cancellationToken = default)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var userId))
            return Forbid();

        var result = await mediator.Send(new GetMobileOrderByIdQuery(userId, id), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One-off repair of stored product details
    /// </summary>
    [HttpPost("backfill-product-details")]
    [SapBackgroundWork]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> BackfillProductDetails(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new BackfillProductDetailsCommand(), cancellationToken);
        return result.Match(value => Ok(new { updated = value }), errors => Problem(errors));
    }

    /// <summary>
    /// One-off repair of stored order tax
    /// </summary>
    [HttpPost("backfill-mobile-order-tax")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> BackfillMobileOrderTax(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new BackfillMobileOrderTaxCommand(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }
}
