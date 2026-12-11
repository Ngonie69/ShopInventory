using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Common.Security;
using ShopInventory.Features.VendingCashUps;
using ShopInventory.Features.VendingCashUps.Commands.SaveTillCashUp;
using ShopInventory.Features.VendingCashUps.Commands.SaveVendingCashUp;
using ShopInventory.Features.VendingCashUps.Queries.GetTillCashUpSheet;

namespace ShopInventory.Controllers;

/// <summary>
/// A till cashes up its own day: the signed-in account's drawer at the warehouse it sells from, held
/// against its own sales, for the office to approve on <c>api/vending/cash-ups</c>.
/// </summary>
/// <remarks>
/// <para>
/// The cashier and the warehouse are never taken from the request. They are the signed-in account and
/// the warehouse its sales draw on (its shop's, or a cart vendor's one assigned warehouse), so a till
/// cannot open or key another drawer by naming it. A shop till's day is counted against its
/// <c>KefalosShopTill</c> sales, a cart vendor's against its <c>KefalosVending</c> sales.
/// </para>
/// <para>
/// The answer to both calls is the office's own sheet (<see cref="VendingCashUpSheetDto"/>), so the till
/// and the reconciliation page show the same figures. Approving and querying stay with the office.
/// </para>
/// </remarks>
[Route("api/DesktopIntegration/cash-up")]
[Authorize(Policy = "ApiAccess")]
// Till accounts only: a shop till signs in as TillOperator, or as a Cashier pointed at a shop on older
// accounts; a vending till as CartVendor. An office Cashier with no shop passes this gate and is refused
// by the handler for having no drawer. A literal, because scripts/inventory_role_gates.py reads gates as text.
[Authorize(Roles = "TillOperator,Cashier,CartVendor")]
public class TillCashUpController(ISender mediator) : ApiControllerBase
{
    /// <summary>
    /// The till's own day: expected cash and tenders from its sales, and its count when one is saved.
    /// <c>date</c> (yyyy-MM-dd) defaults to today in CAT and may not be in the future.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(VendingCashUpSheetDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetSheet(
        [FromQuery] DateTime? date,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new GetTillCashUpSheetQuery(UserClaimReader.GetUserId(User), date),
            cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>
    /// Keys or re-keys the till's own count. <c>expectedRevision</c> is the sheet's revision (0 for a day
    /// not yet counted); a count changed since is refused with 409, and an approved count cannot change.
    /// A body <c>cashierUserId</c> or <c>warehouseCode</c> that is not the till's own is refused with 403.
    /// </summary>
    [HttpPut]
    [ProducesResponseType(typeof(VendingCashUpSheetDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Save(
        [FromBody] SaveTillCashUpRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new SaveTillCashUpCommand(
                UserClaimReader.GetUserId(User),
                request.BusinessDate,
                request.ExpectedRevision,
                request.Currencies ?? [],
                request.Tenders ?? [],
                request.VarianceReason,
                request.Note,
                request.CashierUserId,
                request.WarehouseCode),
            cancellationToken);
        return result.Match(Ok, Problem);
    }
}

/// <summary>
/// A till's count. <see cref="CashierUserId"/> and <see cref="WarehouseCode"/> are optional and, when
/// given, must be the till's own.
/// </summary>
public record SaveTillCashUpRequest(
    DateTime? BusinessDate,
    int ExpectedRevision,
    List<SaveVendingCashUpCurrency>? Currencies,
    List<SaveVendingCashUpTender>? Tenders,
    string? VarianceReason,
    string? Note,
    Guid? CashierUserId = null,
    string? WarehouseCode = null);
