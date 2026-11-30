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
[Authorize(Policy = "ApiAccess", Roles = "Admin,Cashier,Manager,ApiUser,CartVendor")]
// A manager and a cashier read a sale's credits and raise none, so each write names CreditWriteRoles: an
// action's Roles gate ANDs with the class's. Retrying or marking a stalled credit is
// DesktopCreditNoteListController's; that is chasing one, not raising one.
public sealed class DesktopCreditNotesController(DesktopCreditNoteService service,
    ILogger<DesktopCreditNotesController> logger) : ControllerBase
{
    /// <summary>
    /// Who may raise or continue a credit against a till, vending or van sale: the readers above without
    /// Manager and Cashier. The cashier reads those sales and credits none of them (2026-11-30). The Web's
    /// <c>UserRoles.DesktopSaleCreditRoles</c> is this list without the integration key;
    /// <c>CashierDesktopSaleCreditAccessTests</c> pins the two.
    /// </summary>
    public const string CreditWriteRoles = "Admin,ApiUser,CartVendor";

    [HttpGet]
    public Task<IActionResult> List(string reference, CancellationToken ct) =>
        Run(id => service.ListAsync(id, reference, ct));

    [HttpGet("prepare")]
    public Task<IActionResult> Prepare(string reference, CancellationToken ct) =>
        Run(id => service.PrepareAsync(id, reference, ct));

    [HttpPost]
    [Authorize(Roles = CreditWriteRoles)]
    public Task<IActionResult> Create(string reference, CreateDesktopCreditRequest request, CancellationToken ct) =>
        Run(id => service.CreateAsync(id, reference, request, ct));

    [HttpPost("{id:guid}/reconcile")]
    [Authorize(Roles = CreditWriteRoles)]
    public Task<IActionResult> Reconcile(string reference, Guid id, CancellationToken ct) =>
        Run(caller => service.ReconcileAsync(caller, reference, id, ct));

    [HttpPost("{id:guid}/continue")]
    [Authorize(Roles = CreditWriteRoles)]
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
