using ErrorOr;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Common.Sales;

/// <summary>
/// Which sales a caller may read.
/// </summary>
/// <param name="WarehouseCode">
/// The one warehouse the caller is confined to, or null when they may read every shop's takings.
/// </param>
/// <param name="PartnerCode">
/// The one business partner the caller is confined to, or null when they are not. Only
/// <see cref="DesktopSalesReadScopeResolver.ResolveForPartnerReads(User?)"/> and its overloads set it, and only the reads that
/// call that resolver apply it — see <see cref="NarrowPartner"/>.
/// </param>
public sealed record DesktopSalesReadScope(string? WarehouseCode, string? PartnerCode = null)
{
    /// <summary>Reads across every shop.</summary>
    public static readonly DesktopSalesReadScope Unrestricted = new((string?)null);

    /// <summary>
    /// The other selling accounts of the shop <see cref="PartnerCode"/> belongs to, which the caller may
    /// read as well: the shop's ZiG account when <see cref="PartnerCode"/> is its US dollar one, and the
    /// other way round. Empty when the partner is not a shop's account, or there is no partner.
    /// </summary>
    /// <remarks>
    /// A shop's ZiG till sales are rung up in the shop's own warehouse but invoiced to its ZiG account
    /// (see <see cref="SellingAccountAssignments.ZigCardCode"/>), so a scope of the one account a stock
    /// user was given would show half of that shop's takings from the day it started selling in ZiG.
    /// Only the partner-read resolver fills this (<see cref="DesktopSalesReadScopeResolver.ResolveForPartnerReadsAsync"/>
    /// reads the shops for it), from the shop rows, so it never reaches past the accounts that one shop sells as.
    /// </remarks>
    public IReadOnlyList<string> PairedPartnerCodes { get; init; } = [];

    /// <summary>
    /// Every business partner a partner-confined caller may read, <see cref="PartnerCode"/> first; empty
    /// when no partner confines the caller.
    /// </summary>
    public IReadOnlyList<string> PartnerCodes =>
        PartnerCode is null ? [] : [PartnerCode, .. PairedPartnerCodes];

    /// <summary>Neither a warehouse nor a partner confines the caller.</summary>
    public bool IsUnrestricted => WarehouseCode is null && PartnerCode is null;

    /// <summary>
    /// The business partner one read runs under, given the one the caller asked for.
    /// </summary>
    /// <remarks>
    /// The partner counterpart of <see cref="Narrow"/>, on the same rule: a partner-confined caller naming
    /// a partner outside <see cref="PartnerCodes"/> is refused, and one naming none is narrowed to
    /// <see cref="PartnerCode"/>. For everyone else the parameter stays a filter, so null means every
    /// partner.
    ///
    /// One partner, so an unnamed ask reads the account on the user and not its shop's other account.
    /// A read that should show both — a shop's US dollar and ZiG takings together — uses
    /// <see cref="NarrowPartners"/>.
    /// </remarks>
    public ErrorOr<string?> NarrowPartner(string? requestedPartner)
    {
        var narrowed = NarrowPartners(requestedPartner);
        if (narrowed.IsError)
        {
            return narrowed.Errors;
        }

        if (PartnerCode is null)
        {
            return narrowed.Value.FirstOrDefault();
        }

        // Named: the one partner NarrowPartners matched. Unnamed: the account on the user.
        return string.IsNullOrWhiteSpace(requestedPartner) ? PartnerCode : narrowed.Value[0];
    }

    /// <summary>
    /// The business partners one read may touch, given the one the caller asked for.
    /// </summary>
    /// <remarks>
    /// The many-partner form of <see cref="NarrowPartner"/>, on the shape of <see cref="NarrowMany"/>: an
    /// empty answer is no confinement at all, and is only ever given to a caller no partner confines. A
    /// partner-confined caller naming none gets every partner in <see cref="PartnerCodes"/>, one naming
    /// one of those gets that one (in its stored spelling, so an equality on the column still matches),
    /// and one naming any other is refused.
    /// </remarks>
    public ErrorOr<List<string>> NarrowPartners(string? requestedPartner)
    {
        var requested = string.IsNullOrWhiteSpace(requestedPartner) ? null : requestedPartner.Trim();

        if (PartnerCode is null)
        {
            return requested is null ? new List<string>() : new List<string> { requested };
        }

        var allowed = PartnerCodes;
        if (requested is null)
        {
            return allowed.ToList();
        }

        var match = allowed.FirstOrDefault(code => string.Equals(code, requested, StringComparison.OrdinalIgnoreCase));
        return match is null
            ? Errors.Errors.DesktopSales.SalesPartnerOutsideScope(requested, allowed)
            : new List<string> { match };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Written out because the compiler's would compare <see cref="PairedPartnerCodes"/> by reference, so
    /// two scopes over the same accounts would read as different.
    /// </remarks>
    public bool Equals(DesktopSalesReadScope? other) =>
        other is not null &&
        string.Equals(WarehouseCode, other.WarehouseCode, StringComparison.Ordinal) &&
        string.Equals(PartnerCode, other.PartnerCode, StringComparison.Ordinal) &&
        PairedPartnerCodes.SequenceEqual(other.PairedPartnerCodes, StringComparer.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(WarehouseCode, StringComparer.Ordinal);
        hash.Add(PartnerCode, StringComparer.Ordinal);
        foreach (var code in PairedPartnerCodes)
        {
            hash.Add(code, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// The scope one read runs under, given the warehouse the caller asked for.
    /// </summary>
    /// <remarks>
    /// Refused rather than narrowed when a confined caller names another warehouse: a page headed with
    /// one warehouse and filled with another's takings is worse than an error, and silently rewriting
    /// the request would hide a client bug — or a probe — that somebody should see. A confined caller
    /// who names none is narrowed to their own shop, never widened to every shop. For anyone entitled to
    /// the whole set the parameter stays a filter.
    ///
    /// Shared by every read of till takings so that the list and the analysis cannot come to disagree
    /// about whose money a caller may see.
    /// </remarks>
    public ErrorOr<DesktopSalesReadScope> Narrow(string? requestedWarehouse)
    {
        var requested = string.IsNullOrWhiteSpace(requestedWarehouse) ? null : requestedWarehouse.Trim();

        // No warehouse confines the caller: the parameter is a filter. A partner confinement rides along.
        if (WarehouseCode is null)
        {
            return requested is null ? this : this with { WarehouseCode = requested };
        }

        if (requested is not null && !string.Equals(requested, WarehouseCode, StringComparison.OrdinalIgnoreCase))
        {
            return Errors.Errors.DesktopSales.SalesReadOutsideScope(requested, WarehouseCode!);
        }

        return this;
    }

    /// <summary>
    /// The warehouses one read may actually touch, given the set the caller asked for.
    /// </summary>
    /// <remarks>
    /// The many-warehouse form of <see cref="Narrow"/>, for a console whose warehouse control is a row of
    /// chips rather than one picker. It refuses on exactly the same rule — a confined caller naming any
    /// warehouse that is not theirs is an error, not a set to quietly intersect — because silently
    /// dropping the warehouses they may not read would answer a five-shop question with one shop's
    /// takings and say nothing about the four it left out.
    ///
    /// An empty ask is every warehouse in scope: null for an unrestricted caller, and the confined
    /// caller's own for anyone else. Returning their own warehouse rather than null is what keeps the
    /// scope on the query when the console names nothing.
    /// </remarks>
    public ErrorOr<List<string>> NarrowMany(IReadOnlyList<string>? requestedWarehouses)
    {
        var requested = (requestedWarehouses ?? [])
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // No warehouse confines the caller, so the set is a filter (a partner confinement is applied
        // apart, by NarrowPartner).
        if (WarehouseCode is null)
        {
            return requested;
        }

        var outside = requested.FirstOrDefault(
            code => !string.Equals(code, WarehouseCode, StringComparison.OrdinalIgnoreCase));

        if (outside is not null)
        {
            return Errors.Errors.DesktopSales.SalesReadOutsideScope(outside, WarehouseCode!);
        }

        // Their own warehouse whether they named it or not, so an unnamed ask is still scoped.
        return new List<string> { WarehouseCode! };
    }
}

/// <summary>
/// Resolves what a caller is allowed to read, as the counterpart to
/// <see cref="SellingAccountResolver"/>.
///
/// <c>GET /api/DesktopIntegration/sales</c> took its warehouse straight off the query string and
/// checked it against nobody. The only guard was the class-level "ApiAccess" policy, which admits
/// every staff role — so a merchandiser, a driver or a van rep could read any shop's takings, with
/// every money column, by editing one parameter. The warehouse is decided here now, from the account,
/// and a request naming a different one is refused rather than quietly rescoped.
/// </summary>
public static class DesktopSalesReadScopeResolver
{
    /// <summary>
    /// Roles that read every shop's takings even when they are assigned to one.
    /// </summary>
    /// <remarks>
    /// An administrator assigned to a counter is still an administrator, and an integration account
    /// feeds the consoles rather than working a till.
    /// </remarks>
    private static readonly string[] AlwaysUnrestrictedRoles =
    [
        ApplicationRoles.Admin,
        ApplicationRoles.ApiUser
    ];

    /// <summary>
    /// Roles that read across every shop when they are not assigned to one.
    /// </summary>
    /// <remarks>
    /// Deliberately much narrower than the "ApiAccess" role list this endpoint used to rely on. The
    /// three consumers are the two web pages — <c>/desktop-sales</c> is Admin and Cashier,
    /// <c>/desktop-transactions</c> is Admin — and the till itself, which is shop-scoped. No handset
    /// role reads this at all; a cart vendor reads it confined to its one warehouse, further down.
    ///
    /// Cashier is here and also shop-scopable, which is the case that matters: the accounts working
    /// tills today hold this role, and pointing one at a shop is what confines it.
    /// </remarks>
    private static readonly string[] UnrestrictedWithoutShopRoles =
    [
        ApplicationRoles.Cashier,
        ApplicationRoles.Manager
    ];

    /// <summary>
    /// Reads the caller's scope off the account, or refuses.
    /// </summary>
    /// <remarks>
    /// Keyed on the assigned shop rather than on the role, so that an existing till account still
    /// holding <see cref="ApplicationRoles.Cashier"/> is scoped the moment it is pointed at a shop —
    /// which is what the backfill does. Were this keyed on <see cref="ApplicationRoles.TillOperator"/>
    /// alone, every backfilled till would keep reading every shop's money until somebody remembered to
    /// change its role too.
    ///
    /// Administrators and integration accounts are unrestricted even when they carry a shop, because
    /// an administrator assigned to a counter is still an administrator.
    ///
    /// Callers must have loaded <see cref="User.Shop"/>; a <see cref="User.ShopId"/> set with no shop
    /// attached is a fault in the query rather than a reason to widen the scope.
    /// </remarks>
    public static ErrorOr<DesktopSalesReadScope> Resolve(User? user)
    {
        if (user is null || !user.IsActive)
        {
            return Errors.Errors.DesktopSales.Unauthenticated;
        }

        if (AlwaysUnrestrictedRoles.Contains(user.Role, StringComparer.OrdinalIgnoreCase))
        {
            return DesktopSalesReadScope.Unrestricted;
        }

        if (user.ShopId is not null)
        {
            if (user.Shop is null)
            {
                throw new InvalidOperationException(
                    $"User {user.Id} has ShopId {user.ShopId} but Shop was not loaded. " +
                    "Include(u => u.Shop) before resolving a desktop sales read scope.");
            }

            var warehouseCode = user.Shop.WarehouseCode?.Trim();

            // A shop with no warehouse cannot scope anything. Widening to unrestricted here would turn
            // a misconfigured shop into a way to read every other shop's takings.
            return string.IsNullOrWhiteSpace(warehouseCode)
                ? Errors.Errors.DesktopSales.ShopMisconfigured(
                    string.IsNullOrWhiteSpace(user.Shop.Name) ? user.Shop.Code : user.Shop.Name,
                    "warehouse")
                : new DesktopSalesReadScope(warehouseCode);
        }

        if (UnrestrictedWithoutShopRoles.Contains(user.Role, StringComparer.OrdinalIgnoreCase))
        {
            return DesktopSalesReadScope.Unrestricted;
        }

        // A cart vendor has no shop — the admin handlers refuse it one — but it does sell out of exactly
        // one warehouse, and it is confined to that warehouse's takings the way a till is to its shop's.
        // Without this its dashboard, stock ledger and sales-and-stock screens all stopped at a 403: the
        // stock ledger cannot explain a balance without the sales that moved it. The warehouse comes from
        // the same resolver the sale is made on, and an account with none or several is refused rather
        // than widened.
        if (string.Equals(user.Role, ApplicationRoles.CartVendor, StringComparison.OrdinalIgnoreCase))
        {
            var warehouseCode = SellingAccountResolver.ResolveAssignedWarehouse(user);
            return warehouseCode.IsError
                ? warehouseCode.Errors
                : new DesktopSalesReadScope(warehouseCode.Value);
        }

        return Errors.Errors.DesktopSales.SalesReadNotPermitted;
    }

    /// <summary>
    /// <see cref="Resolve"/>, plus the one extra reader the sales list and the analysis admit: a
    /// <see cref="ApplicationRoles.ShopStock"/> account, confined to the business partner on its account.
    /// </summary>
    /// <remarks>
    /// A separate entry point rather than a branch inside <see cref="Resolve"/>, because a partner scope
    /// carries no warehouse — so to any reader that does not know to call
    /// <see cref="DesktopSalesReadScope.NarrowPartner"/> it would look like every shop's takings. Only the
    /// reads that apply the partner call this one; everywhere else a stock user is still refused.
    ///
    /// The partner is <see cref="User.SalesBusinessPartnerCode"/>, never the selling
    /// <see cref="User.AssignedBusinessPartnerCode"/>. An account with none set reads nothing, and is told
    /// why.
    ///
    /// This form carries the one partner and none of its shop's other accounts, so a stock user given a
    /// shop's US dollar account reads none of that shop's ZiG sales through it. Reads that should show a
    /// shop's takings whole call <see cref="ResolveForPartnerReadsAsync"/>.
    /// </remarks>
    public static ErrorOr<DesktopSalesReadScope> ResolveForPartnerReads(User? user) =>
        ResolveForPartnerReads(user, []);

    /// <summary>
    /// <see cref="ResolveForPartnerReads(User?)"/>, with the partner paired to the other accounts of any
    /// shop that sells as it.
    /// </summary>
    /// <remarks>
    /// A shop sells as two business partners — its US dollar account and, from 2026-12-21, its ZiG one —
    /// and both carry the same shop's takings out of the same warehouse. A stock user is given one of the
    /// two on their account (user management suggests the US dollar one), and that is the shop's sales
    /// they were meant to see, so the other is read with it.
    ///
    /// Nothing else widens: the pairing is taken only from shop rows on which the user's partner is one
    /// of the two accounts, only the accounts on those rows are added, and it is one step — the accounts
    /// added are not paired in their turn. A partner that is no shop's account (a customer) pairs with
    /// nothing, and the scope is exactly what <see cref="ResolveForPartnerReads(User?)"/> gives.
    /// </remarks>
    public static ErrorOr<DesktopSalesReadScope> ResolveForPartnerReads(User? user, IEnumerable<ShopEntity> shops)
    {
        if (user is { IsActive: true } &&
            string.Equals(user.Role, ApplicationRoles.ShopStock, StringComparison.OrdinalIgnoreCase))
        {
            var partner = user.SalesBusinessPartnerCode?.Trim();
            if (string.IsNullOrWhiteSpace(partner))
            {
                return Errors.Errors.DesktopSales.SalesPartnerNotAssigned;
            }

            return new DesktopSalesReadScope(null, partner) { PairedPartnerCodes = PairedAccounts(partner, shops) };
        }

        return Resolve(user);
    }

    /// <summary>
    /// <see cref="ResolveForPartnerReads(User?, IEnumerable{ShopEntity})"/>, reading the shops that sell as
    /// the caller's partner. Only a stock user with a partner costs a query.
    /// </summary>
    public static async Task<ErrorOr<DesktopSalesReadScope>> ResolveForPartnerReadsAsync(
        ApplicationDbContext db, User? user, CancellationToken cancellationToken)
    {
        var partner = user is { IsActive: true } &&
                      string.Equals(user.Role, ApplicationRoles.ShopStock, StringComparison.OrdinalIgnoreCase)
            ? user.SalesBusinessPartnerCode?.Trim()
            : null;

        List<ShopEntity> shops = string.IsNullOrWhiteSpace(partner)
            ? []
            : await db.Shops
                .AsNoTracking()
                .Where(shop => shop.BusinessPartnerCode == partner || shop.ZigBusinessPartnerCode == partner)
                .ToListAsync(cancellationToken);

        return ResolveForPartnerReads(user, shops);
    }

    /// <summary>
    /// The other accounts of every shop that sells as <paramref name="partner"/>, without the partner itself.
    /// </summary>
    private static List<string> PairedAccounts(string partner, IEnumerable<ShopEntity> shops) =>
        shops
            .Where(shop => IsSame(shop.BusinessPartnerCode, partner) || IsSame(shop.ZigBusinessPartnerCode, partner))
            .SelectMany(shop => new[] { shop.BusinessPartnerCode, shop.ZigBusinessPartnerCode })
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!.Trim())
            .Where(code => !IsSame(code, partner))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool IsSame(string? code, string partner) =>
        string.Equals(code?.Trim(), partner, StringComparison.OrdinalIgnoreCase);
}
