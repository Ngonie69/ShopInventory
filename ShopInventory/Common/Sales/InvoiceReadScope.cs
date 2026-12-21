using ErrorOr;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Security;
using ShopInventory.Data;
using ShopInventory.Models;
using AppErrors = ShopInventory.Common.Errors.Errors;

namespace ShopInventory.Common.Sales;

/// <summary>
/// Whose SAP invoices a caller may read through the desktop routes.
/// </summary>
/// <param name="PartnerCodes">
/// The business partners the caller sells as, or null when they may read any customer's invoices.
/// </param>
/// <remarks>
/// The till's invoice history asks for the partners its sign-in named: the shop's dollar account and its
/// ZiG one, or the account's own (<see cref="Auth.UserInfoMapper"/>). The same codes are read here off the
/// account, so a till gets everything it asks for and nothing else. The office roles read any customer's,
/// as they do on <c>InvoiceController</c>.
/// </remarks>
public sealed record InvoiceReadScope(IReadOnlyList<string>? PartnerCodes)
{
    public static readonly InvoiceReadScope Unrestricted = new((IReadOnlyList<string>?)null);

    /// <summary>Roles that read any customer's invoices even when the account is on a shop.</summary>
    private static readonly string[] AlwaysUnrestrictedRoles = [ApplicationRoles.Admin, ApplicationRoles.ApiUser];

    /// <summary>
    /// Roles that read any customer's invoices when the account is not on a shop: the ones
    /// <c>InvoiceController</c> admits. A cashier's account on a shop is a till.
    /// </summary>
    private static readonly string[] OfficeRoles =
        [ApplicationRoles.Cashier, ApplicationRoles.StockController, ApplicationRoles.Manager];

    public bool Allows(string? cardCode) =>
        PartnerCodes is null ||
        PartnerCodes.Contains(cardCode?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase);

    public static async Task<ErrorOr<InvoiceReadScope>> ResolveAsync(
        ApplicationDbContext db, CallerAccount caller, CancellationToken cancellationToken)
    {
        if (caller.IsServiceCaller)
        {
            return Unrestricted;
        }

        var user = await db.Users
            .AsNoTracking()
            .Include(account => account.Shop)
            .FirstOrDefaultAsync(account => account.Id == caller.UserId, cancellationToken);

        return Resolve(user);
    }

    /// <summary>Callers must have loaded <see cref="User.Shop"/>.</summary>
    internal static ErrorOr<InvoiceReadScope> Resolve(User? user)
    {
        if (user is null || !user.IsActive)
        {
            return AppErrors.DesktopSales.Unauthenticated;
        }

        string[] roles = [user.Role, .. user.GetAdditionalRoles()];
        if (HoldsAny(roles, AlwaysUnrestrictedRoles))
        {
            return Unrestricted;
        }

        if (user.ShopId is null && HoldsAny(roles, OfficeRoles))
        {
            return Unrestricted;
        }

        string?[] codes = user.ShopId is null
            ? [user.AssignedBusinessPartnerCode]
            : [user.Shop?.BusinessPartnerCode, user.Shop?.ZigBusinessPartnerCode];

        var partners = codes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return partners.Count == 0
            ? AppErrors.DesktopSales.SalesReadNotPermitted
            : new InvoiceReadScope(partners);
    }

    private static bool HoldsAny(string[] held, string[] wanted) =>
        held.Any(role => wanted.Contains(role?.Trim(), StringComparer.OrdinalIgnoreCase));
}
