using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Authentication;
using ShopInventory.Common.Security;
using ShopInventory.DTOs;
using ShopInventory.Features.StockWriteOffs.Commands.RequestStockWriteOff;
using ShopInventory.Features.StockWriteOffs.Queries.GetStockWriteOffReasons;
using ShopInventory.Features.StockWriteOffs.Queries.GetTillStockWriteOffs;
using ShopInventory.Models;

namespace ShopInventory.Controllers;

/// <summary>
/// The till's side of stock write-offs: wastage and damage seen at a shop counter, reported for the
/// office to post to SAP or reject on <c>/api/stock-write-offs</c>.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here moves stock. A report is saved as <c>Requested</c> and waits; the goods issue is raised
/// only when somebody holding <c>stock.writeoffs.post</c> posts it by id. That is also why the till
/// holds <c>stock.writeoffs.request</c> and neither <c>stock.writeoffs.view</c> nor <c>.post</c>: it
/// reads its own shop's reports here, and nothing else.
/// </para>
/// <para>
/// Every action is confined to the caller's shop warehouse (<c>User.ShopId</c> → <c>Shop.WarehouseCode</c>).
/// An account with no shop is refused with a 403 that says so, whatever its role.
/// </para>
/// </remarks>
[Route("api/DesktopIntegration/write-offs")]
[Authorize(Policy = "ApiAccess", Roles = "TillOperator,Cashier")]
[RequirePermission(Permission.RequestStockWriteOffs)]
[Produces("application/json")]
public sealed class StockWriteOffTillController(IMediator mediator) : ApiControllerBase
{
    /// <summary>
    /// The reasons a write-off may be given, and whether SAP itself will record the one chosen — the
    /// same answer as <c>GET /api/stock-write-offs/reasons</c>.
    /// </summary>
    [HttpGet("reasons")]
    [ProducesResponseType(typeof(StockWriteOffReasonsResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReasons(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetStockWriteOffReasonsQuery(), cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>
    /// Report wasted or damaged stock for the office to write off. 201 with the request recorded; 200
    /// with <c>alreadyRequested</c> true when the same account resends the same <c>clientRequestId</c>.
    /// </summary>
    /// <remarks>
    /// The warehouse is the till's shop's. <c>warehouseCode</c> may be left out; naming any other is a
    /// 403. SAP need not be answering: nothing is sent to it until the office posts.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType(typeof(StockWriteOffRequestResultDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(StockWriteOffRequestResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RequestWriteOff(
        [FromBody] RequestStockWriteOffDto request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
        {
            return Unauthorized();
        }

        // As on the office's create: the header stands in for a body that left the id out. The
        // middleware leaves this route to the handler, so the header is honoured here or nowhere.
        if (string.IsNullOrWhiteSpace(request.ClientRequestId)
            && Request.Headers.TryGetValue("Idempotency-Key", out var idempotencyValues))
        {
            request.ClientRequestId = idempotencyValues.FirstOrDefault();
        }

        var result = await mediator.Send(new RequestStockWriteOffCommand(request, userId.Value), cancellationToken);
        return result.Match(
            value => value.AlreadyRequested
                ? Ok(value)
                : StatusCode(StatusCodes.Status201Created, value),
            Problem);
    }

    /// <summary>
    /// The write-offs this shop's tills reported in the last <c>days</c> days (1 to 90, default 30),
    /// newest first, with their lines and what the office decided.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(TillStockWriteOffListDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetMine(
        [FromQuery] int days = 30,
        CancellationToken cancellationToken = default)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null)
        {
            return Unauthorized();
        }

        var result = await mediator.Send(new GetTillStockWriteOffsQuery(userId.Value, days), cancellationToken);
        return result.Match(Ok, Problem);
    }
}
