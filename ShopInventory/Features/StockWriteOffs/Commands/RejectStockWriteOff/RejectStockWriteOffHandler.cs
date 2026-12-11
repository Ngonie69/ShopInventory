using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.StockWriteOffs.Commands.RejectStockWriteOff;

/// <summary>
/// Turns a till request (or a failed post) down, recording who decided and why.
/// </summary>
/// <remarks>
/// One conditional update, so a reject cannot land on a write-off somebody is posting at that moment:
/// a post claims the write-off as <see cref="StockWriteOffStatuses.Posting"/> before it reaches SAP, and
/// that is not a state a reject may start from. The loser of the two is a 409 either way.
/// </remarks>
public sealed class RejectStockWriteOffHandler(
    ApplicationDbContext context,
    IAuditService auditService,
    ILogger<RejectStockWriteOffHandler> logger)
    : IRequestHandler<RejectStockWriteOffCommand, ErrorOr<StockWriteOffResultDto>>
{
    public async Task<ErrorOr<StockWriteOffResultDto>> Handle(
        RejectStockWriteOffCommand command,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var remarks = command.Remarks!.Trim();
        var userId = command.UserId;

        var userName = await StockWriteOffActor.ResolveNameAsync(context, userId, cancellationToken);
        if (userName is null)
            return Errors.StockWriteOff.UserNotFound;

        var updated = await context.StockWriteOffs
            .Where(row => row.Id == command.WriteOffId
                && (row.Status == StockWriteOffStatuses.Requested
                    || row.Status == StockWriteOffStatuses.PostFailed))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, StockWriteOffStatuses.Rejected)
                .SetProperty(row => row.DecidedByUserId, userId)
                .SetProperty(row => row.DecidedByName, userName)
                .SetProperty(row => row.DecidedAtUtc, now)
                .SetProperty(row => row.DecisionRemarks, remarks),
                cancellationToken);

        var detail = await StockWriteOffIntake.ReadDetailAsync(context, command.WriteOffId, cancellationToken);

        if (detail is null)
            return Errors.StockWriteOff.NotFound(command.WriteOffId);

        if (updated == 0)
            return Errors.StockWriteOff.NotRejectable(detail.Status);

        logger.LogInformation("Stock write-off {WriteOffId} rejected by {UserId}", command.WriteOffId, userId);

        try
        {
            await auditService.LogAsync(
                AuditActions.RejectStockWriteOff, "StockWriteOff", command.WriteOffId.ToString(),
                $"Write-off #{command.WriteOffId} raised by {detail.RaisedByName} ({detail.WarehouseCode}) rejected: {remarks}",
                true);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not audit the rejection of stock write-off {WriteOffId}", command.WriteOffId);
        }

        return new StockWriteOffResultDto
        {
            Message = $"Write-off #{command.WriteOffId} rejected. Nothing was written off.",
            WriteOff = detail
        };
    }
}
