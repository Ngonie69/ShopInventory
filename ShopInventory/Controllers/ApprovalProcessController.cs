using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Common.Security;
using ShopInventory.DTOs;
using ShopInventory.Features.InventoryTransfers.Commands.CloseTransferRequest;
using ShopInventory.Features.InventoryTransfers.Commands.ConvertTransferRequest;
using ShopInventory.Features.InventoryTransfers.Commands.DecidePendingTransfer;
using ShopInventory.Features.InventoryTransfers.Queries.PreviewTransferApproval;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Controllers;

// Deciding a transfer takes the transfer approvers, the roles /inventory-transfers admits — the same
// list InventoryTransferController's pending decisions use. Stage set-up is Admin only.
[Route("api/approval-process")]
[Authorize(Policy = "ApiAccess")]
public sealed class ApprovalProcessController(
    IInventoryTransferApprovalService approvalService,
    IMediator mediator,
    ICallerAccountReader callerAccounts) : ApiControllerBase
{
    /// <summary>
    /// List the approval stage definitions
    /// </summary>
    [HttpGet("stages")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetStages(CancellationToken cancellationToken)
        => Ok(await approvalService.GetStagesAsync(cancellationToken));

    /// <summary>
    /// Create an approval stage definition, or update an existing one
    /// </summary>
    [HttpPost("stages")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> SaveStage([FromBody] ApprovalStageDefinitionDto stage, CancellationToken cancellationToken)
    {
        var result = await approvalService.SaveStageAsync(stage, cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Delete an approval stage definition
    /// </summary>
    [HttpDelete("stages/{id:guid}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteStage(Guid id, CancellationToken cancellationToken)
    {
        var result = await approvalService.DeleteStageAsync(id, cancellationToken);
        return result.Match(_ => NoContent(), errors => Problem(errors));
    }

    /// <summary>
    /// List the approval templates
    /// </summary>
    [HttpGet("templates")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetTemplates(CancellationToken cancellationToken)
        => Ok(await approvalService.GetTemplatesAsync(cancellationToken));

    /// <summary>
    /// Create an approval template, or update an existing one
    /// </summary>
    [HttpPost("templates")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> SaveTemplate([FromBody] ApprovalTemplateDefinitionDto template, CancellationToken cancellationToken)
    {
        var result = await approvalService.SaveTemplateAsync(template, cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Delete an approval template
    /// </summary>
    [HttpDelete("templates/{id:guid}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteTemplate(Guid id, CancellationToken cancellationToken)
    {
        var result = await approvalService.DeleteTemplateAsync(id, cancellationToken);
        return result.Match(_ => NoContent(), errors => Problem(errors));
    }

    /// <summary>
    /// Preview who a direct transfer with these warehouses would wait on before it is submitted
    /// </summary>
    /// <remarks>
    /// Repeat <c>from</c> and <c>to</c> for each warehouse: <c>?from=DISPCH&amp;from=DISPYOG&amp;to=KEFSHOP</c>.
    /// Opens no approval. A stage listing warehouses without an authorizer can only be decided by an
    /// administrator there.
    /// </remarks>
    [HttpGet("transfers/route-preview")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    public async Task<IActionResult> PreviewTransferRoute(
        [FromQuery(Name = "from")] string[] from,
        [FromQuery(Name = "to")] string[] to,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null) return Unauthorized();

        var result = await mediator.Send(new PreviewTransferApprovalQuery(from, to, userId.Value), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// Decide a transfer request
    /// </summary>
    /// <remarks>
    /// The dispatch, production and distribution officers are here as owners of a receiving warehouse.
    /// The approval engine lets anyone decide only the stages that name their role — out of the box,
    /// for these three, the receiving-owner stage for their own warehouses — and posting the transfer
    /// still refuses them, as it refuses anyone who could not convert the request.
    /// </remarks>
    [HttpPost("transfer-requests/{docEntry:int}/decision")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock,DispatchOfficer,ProductionOfficer,DistributionOfficer")]
    public async Task<IActionResult> SubmitDecision(
        int docEntry,
        [FromBody] SubmitApprovalDecisionDto request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null) return Unauthorized();

        if (string.Equals(request.Decision, ApprovalDecisionValues.Approved, StringComparison.OrdinalIgnoreCase))
        {
            var result = await mediator.Send(
                new ConvertTransferRequestCommand(
                    docEntry, userId.Value, request.StageId, request.Remarks, request.GenerateDocument, await CallerAuditName.ResolveAsync(callerAccounts, User, cancellationToken)),
                cancellationToken);
            return result.Match(value => Ok(value), errors => Problem(errors));
        }

        if (string.Equals(request.Decision, ApprovalDecisionValues.NotApproved, StringComparison.OrdinalIgnoreCase))
        {
            var result = await mediator.Send(
                new CloseTransferRequestCommand(docEntry, userId.Value, request.StageId, request.Remarks), cancellationToken);
            return result.Match(value => Ok(value), errors => Problem(errors));
        }

        return BadRequest(new { message = "Decision must be Approved or NotApproved." });
    }

    /// <summary>
    /// Records a decision on a direct inventory transfer being held for approval.
    /// The final approval posts the transfer to SAP.
    /// </summary>
    [HttpPost("transfers/{pendingTransferId:guid}/decision")]
    [Authorize(Roles = "Admin,StockController,WashBay,DepotController,ShopStock")]
    public async Task<IActionResult> SubmitTransferDecision(
        Guid pendingTransferId,
        [FromBody] SubmitPendingTransferDecisionDto request,
        CancellationToken cancellationToken)
    {
        var userId = UserClaimReader.GetUserId(User);
        if (userId is null) return Unauthorized();

        var result = await mediator.Send(
            new DecidePendingTransferCommand(pendingTransferId, userId.Value, request.Decision, request.StageId, request.Remarks, request.LinesVersion),
            cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }
}
