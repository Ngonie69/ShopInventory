using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.Http;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Security;
using ShopInventory.Data;

namespace ShopInventory.Features.ExceptionCenter.Commands.AcknowledgeExceptionCenterItem;

/// <remarks>
/// "Seen by" is the person's account name (<see cref="CallerAuditName"/>), not the request's name: the
/// Web's integration key rides ahead of the user's token, so that name is the key's.
/// </remarks>
public sealed class AcknowledgeExceptionCenterItemHandler(
    ApplicationDbContext context,
    IHttpContextAccessor httpContextAccessor,
    ICallerAccountReader callerAccounts,
    ILogger<AcknowledgeExceptionCenterItemHandler> logger
) : IRequestHandler<AcknowledgeExceptionCenterItemCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(
        AcknowledgeExceptionCenterItemCommand command,
        CancellationToken cancellationToken)
    {
        var source = ExceptionCenterSources.Normalize(command.Source);
        if (!await ExceptionCenterItemLookup.ExistsAsync(context, source, command.ItemKey, cancellationToken))
        {
            return Errors.ExceptionCenter.ItemNotFound(command.Source, command.ItemKey);
        }

        var state = await ExceptionCenterItemLookup.GetOrCreateStateAsync(
            context, source, command.ItemKey, cancellationToken);

        var principal = httpContextAccessor.HttpContext?.User;
        var userId = UserClaimReader.GetUserId(principal);
        var username = await CallerAuditName.ResolveAsync(callerAccounts, principal, cancellationToken);
        state.IsAcknowledged = true;
        state.AcknowledgedAtUtc = DateTime.UtcNow;
        state.AcknowledgedByUserId = userId;
        state.AcknowledgedByUsername = username;
        state.UpdatedAtUtc = DateTime.UtcNow;

        await context.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Acknowledged exception center item {Source}:{ItemKey} by {Username}", source, command.ItemKey, username);
        return Result.Success;
    }
}