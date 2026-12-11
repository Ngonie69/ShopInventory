using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Common.Security;
using ShopInventory.Features.DesktopCreditNotes;

namespace ShopInventory.Controllers;

[ApiController]
[Route("api/DesktopIntegration/sales/{reference}/credit-notes")]
// CartVendor sells vending, and a return handed back at a cart is the commonest credit there is. Safe
// to admit because every method here goes through DesktopCreditNoteService.ReadSale, and
// DesktopSalesReadScope already confines a cart vendor to the one warehouse it sells out of — a code
// naming another depot's sale is refused there, not here.
[Authorize(Policy = "ApiAccess", Roles = "Admin,Cashier,Manager,ApiUser,CartVendor,TillOperator")]
// A manager and a cashier read a sale's credits and raise none, so each write repeats the list without
// them: an action's Roles gate ANDs with the class's. The cashier reads the till, vending and van sales
// and credits none of them (2026-11-30). The Web's UserRoles.DesktopSaleCreditRoles is the write list
// without the integration key; CashierDesktopSaleCreditAccessTests pins the two. A literal rather than a
// constant here, because scripts/inventory_role_gates.py reads these gates as text. Retrying or marking
// a stalled credit is DesktopCreditNoteListController's; that is chasing one, not raising one.
//
// A shop till (TillOperator, or a Cashier bound to a shop) reads a sale's credits and its form here,
// confined to its shop's warehouse by DesktopSalesReadScope, and raises none: it asks the office
// instead, through DesktopCreditRequestsController, and an administrator approves or declines.
// TillCreditRequestAccessTests pins that it reaches none of the writes below.
public sealed class DesktopCreditNotesController(DesktopCreditNoteService service,
    ILogger<DesktopCreditNotesController> logger) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> List(string reference, CancellationToken ct) =>
        Run(id => service.ListAsync(id, reference, ct));

    [HttpGet("prepare")]
    public Task<IActionResult> Prepare(string reference, CancellationToken ct) =>
        Run(id => service.PrepareAsync(id, reference, ct));

    [HttpPost]
    [Authorize(Roles = "Admin,ApiUser,CartVendor")]
    public Task<IActionResult> Create(string reference, CreateDesktopCreditRequest request, CancellationToken ct) =>
        Run(id => service.CreateAsync(id, reference, request, ct));

    [HttpPost("{id:guid}/reconcile")]
    [Authorize(Roles = "Admin,ApiUser,CartVendor")]
    public Task<IActionResult> Reconcile(string reference, Guid id, CancellationToken ct) =>
        Run(caller => service.ReconcileAsync(caller, reference, id, ct));

    [HttpPost("{id:guid}/continue")]
    [Authorize(Roles = "Admin,ApiUser,CartVendor")]
    public Task<IActionResult> Continue(string reference, Guid id, CancellationToken ct) =>
        Run(caller => service.ContinueAsync(caller, reference, id, ct));

    private async Task<IActionResult> Run<T>(Func<Guid, Task<T>> action)
    {
        var id = UserClaimReader.GetUserId(User);
        if (!id.HasValue) return Unauthorized();
        try { return Ok(await action(id.Value)); }
        catch (UnauthorizedAccessException ex) { return Problem(statusCode: 403, detail: ex.Message); }
        catch (InvalidOperationException ex) { return Problem(statusCode: 409, detail: ex.Message); }
        catch (Exception ex)
        {
            logger.LogError(ex, "Desktop credit-note operation did not complete");
            return Problem(statusCode: 503, detail: "The credit-note status could not be confirmed. Reload the saved notes before trying again.");
        }
    }
}
