using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.Http;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Security;
using ShopInventory.Data;

namespace ShopInventory.Features.ExceptionCenter.Commands.AssignExceptionCenterItem;

/// <remarks>
/// Assigns the item to the caller, named from their account (<see cref="CallerAuditName"/>). The
/// request's own name is the Web's integration key, which put every assignment under "MainIntegration"
/// and left the Web's "Mine" filter empty. A request with no person behind it is refused.
/// </remarks>
public sealed class AssignExceptionCenterItemHandler(
    ApplicationDbContext context,
    IHttpContextAccessor httpContextAccessor,
    ICallerAccountReader callerAccounts,
    ILogger<AssignExceptionCenterItemHandler> logger
) : IRequestHandler<AssignExceptionCenterItemCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(
        AssignExceptionCenterItemCommand command,
        CancellationToken cancellationToken)
    {
        var source = ExceptionCenterSources.Normalize(command.Source);
        if (!await ExceptionCenterItemLookup.ExistsAsync(context, source, command.ItemKey, cancellationToken))
        {
            return Errors.ExceptionCenter.ItemNotFound(command.Source, command.ItemKey);
        }

        var principal = httpContextAccessor.HttpContext?.User;
        var userId = UserClaimReader.GetUserId(principal);
        var username = await CallerAuditName.ResolveAsync(callerAccounts, principal, cancellationToken);
        if (userId is null || username is CallerAuditName.ServiceCaller or CallerAuditName.Unknown)
        {
            return Errors.ExceptionCenter.UpdateFailed("Assign", "Could not resolve the current user for assignment.");
        }

        var state = await ExceptionCenterItemLookup.GetOrCreateStateAsync(
            context, source, command.ItemKey, cancellationToken);

        state.AssignedToUserId = userId;
        state.AssignedToUsername = username;
        state.AssignedAtUtc = DateTime.UtcNow;
        state.UpdatedAtUtc = DateTime.UtcNow;

        await context.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Assigned exception center item {Source}:{ItemKey} to {Username}", source, command.ItemKey, username);
        return Result.Success;
    }
}