using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Security;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.UserManagement.Commands.DeleteUser;

public sealed class DeleteUserHandler(
    ApplicationDbContext context,
    IHttpContextAccessor httpContextAccessor,
    ICallerAccountReader callerAccounts,
    IUserManagementService userManagementService,
    IAuditService auditService
) : IRequestHandler<DeleteUserCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(
        DeleteUserCommand command,
        CancellationToken cancellationToken)
    {
        var caller = await callerAccounts.ReadAsync(httpContextAccessor.HttpContext?.User, cancellationToken);
        if (caller.IsError)
        {
            return caller.Errors;
        }

        if (await AccountEditLimits.CheckTargetAsync(context, caller.Value, command.Id, cancellationToken) is { } refusal)
        {
            return refusal;
        }

        var result = await userManagementService.DeleteUserAsync(command.Id);
        if (!result.IsSuccess)
        {
            return Errors.UserManagement.NotFound(command.Id);
        }

        try { await auditService.LogAsync(AuditActions.DeleteUser, "User", command.Id.ToString(), $"User {command.Id} deleted", true); } catch { }

        return Result.Success;
    }
}
