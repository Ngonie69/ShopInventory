using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using ShopInventory.Common.Security;
using ShopInventory.Features.DesktopCreditNotes;

namespace ShopInventory.Controllers;

/// <summary>
/// A shop till asks the office for a credit against one of its sales, and the office approves or
/// declines it.
/// </summary>
/// <remarks>
/// <para>
/// A till cannot credit a sale itself: a cashier lost that on 2026-11-30, and a till operator never had
/// it (<see cref="DesktopCreditNotesController"/>). What it can do is ask. The request is saved and
/// reserved exactly as a credit is, waits as <c>PendingApproval</c> with nothing sent to the device, and
/// an administrator either approves it — it is then issued like any other credit — or declines it with a
/// reason, which releases its lines and tells the till.
/// </para>
/// <para>
/// Its own controller rather than more actions on the two credit controllers, so the asking and the
/// deciding sit together and neither widens a gate the existing writes share. Every action names its
/// roles; the class only requires the staff policy. A literal rather than a constant on each, because
/// scripts/inventory_role_gates.py reads these gates as text. TillCreditRequestAccessTests pins them.
/// </para>
/// </remarks>
[ApiController]
[Route("api/DesktopIntegration")]
[Authorize(Policy = "ApiAccess")]
public sealed class DesktopCreditRequestsController(DesktopCreditNoteService service,
    ILogger<DesktopCreditRequestsController> logger) : ControllerBase
{
    /// <summary>
    /// Asks for a credit against one of this till's sales. Saved as <c>PendingApproval</c>; nothing is
    /// filed until the office approves it. The same key and body again answer with the saved request.
    /// </summary>
    [HttpPost("sales/{reference}/credit-notes/requests")]
    [Authorize(Roles = "TillOperator,Cashier")]
    public Task<IActionResult> RequestCredit(string reference, RequestDesktopCreditRequest request, CancellationToken ct) =>
        Run(caller => service.RequestAsync(caller, reference, request, ct));

    /// <summary>Approves a till's request, which issues it at once. Administrators only, as every credit write is.</summary>
    [HttpPost("credit-notes/{id:guid}/approve")]
    [Authorize(Roles = "Admin")]
    public Task<IActionResult> Approve(Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] DesktopCreditDecisionRequest? request, CancellationToken ct) =>
        Run(caller => service.ApproveAsync(caller, id, request?.Note, ct));

    /// <summary>Declines a till's request with a reason, which releases its lines and tells the till.</summary>
    [HttpPost("credit-notes/{id:guid}/decline")]
    [Authorize(Roles = "Admin")]
    public Task<IActionResult> Decline(Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] DesktopCreditDecisionRequest? request, CancellationToken ct) =>
        Run(caller => service.DeclineAsync(caller, id, request?.Note, ct));

    private async Task<IActionResult> Run<T>(Func<Guid, Task<T>> action)
    {
        var id = UserClaimReader.GetUserId(User);
        if (!id.HasValue) return Unauthorized();
        try { return Ok(await action(id.Value)); }
        catch (UnauthorizedAccessException ex) { return Problem(statusCode: 403, detail: ex.Message); }
        catch (InvalidOperationException ex) { return Problem(statusCode: 409, detail: ex.Message); }
        catch (Exception ex)
        {
            logger.LogError(ex, "Desktop credit request operation did not complete");
            return Problem(statusCode: 503, detail: "The credit request status could not be confirmed. Reload the saved notes before trying again.");
        }
    }
}
