using System.Security.Claims;
using ShopInventory.Web.Data;

namespace ShopInventory.Web.Features.Approvals;

/// <summary>
/// The signed-in person, read once from the circuit's principal. What it says only decides what is offered:
/// every source's API checks the account again.
/// </summary>
public sealed record ApprovalCaller(ClaimsPrincipal User)
{
    public Guid? UserId =>
        Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : null;

    public string? Role => User.FindFirst(ClaimTypes.Role)?.Value;

    public string? Username => User.Identity?.Name;

    public IReadOnlySet<string> Warehouses =>
        User.FindAll("warehouse")
            .Select(claim => claim.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public bool IsInAnyRole(string roles) => UserRoles.IsInAnyRole(User, roles);
}
