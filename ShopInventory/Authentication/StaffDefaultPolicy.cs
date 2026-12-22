using Microsoft.AspNetCore.Authorization;
using ShopInventory.Models;

namespace ShopInventory.Authentication;

/// <summary>
/// The policy a bare <c>[Authorize]</c> means on this API: a signed-in member of staff.
/// </summary>
/// <remarks>
/// Van sales customers have tokens of their own (<see cref="ApiJwtBearer"/>), which the staff scheme
/// refuses. Until those were split, a customer's passed JWT validation like any staff token, and the
/// framework's default policy asks only that the caller be authenticated: that let one through every bare
/// <c>[Authorize]</c> action, including the staff password change. Here the default also refuses any caller
/// carrying the customer role or the customer claims, so a bare <c>[Authorize]</c> stays staff-only whatever
/// scheme authenticated the caller.
/// </remarks>
public static class StaffDefaultPolicy
{
    public static AuthorizationPolicy Build() =>
        new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .RequireAssertion(context => !IsVanSalesCustomer(context.User))
            .Build();

    public static IServiceCollection AddStaffDefaultAuthorizationPolicy(this IServiceCollection services)
    {
        services.Configure<AuthorizationOptions>(options => options.DefaultPolicy = Build());
        return services;
    }

    private static bool IsVanSalesCustomer(System.Security.Claims.ClaimsPrincipal user) =>
        user.IsInRole(ApplicationRoles.VanSalesCustomer)
        || user.HasClaim(claim => claim.Type is VanSalesCustomerClaims.AccountId or VanSalesCustomerClaims.CustomerCode);
}
