using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Mobile;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.VanSalesCompatibility;

namespace ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesCustomers;

public sealed class GetVanSalesCustomersHandler(
    ApplicationDbContext db,
    IVanSalesPartners partners,
    ILogger<GetVanSalesCustomersHandler> logger
) : IRequestHandler<GetVanSalesCustomersQuery, ErrorOr<List<VanSalesShopDto>>>
{
    public async Task<ErrorOr<List<VanSalesShopDto>>> Handle(
        GetVanSalesCustomersQuery query,
        CancellationToken cancellationToken)
    {
        var user = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == query.UserId, cancellationToken);

        if (user is null)
        {
            return Error.NotFound("VanSalesCompatibility.UserNotFound", "User was not found.");
        }

        if (!user.IsActive)
        {
            return Error.Unauthorized("VanSalesCompatibility.UserInactive", "User is not active.");
        }

        if (VanSalesRouteCustomerScope.UsesLocalRouteCustomers(user))
        {
            var routeCustomers = await VanSalesRouteCustomerScope.GetAssignedRouteCustomersAsync(
                db,
                user,
                cancellationToken);
            var assignedBusinessPartnerCode = user.AssignedBusinessPartnerCode?.Trim();
            var partner = !string.IsNullOrWhiteSpace(assignedBusinessPartnerCode)
                ? await TryGetPartnerAsync(assignedBusinessPartnerCode, cancellationToken)
                : null;

            var accountPricesItself = await VanSalesRouteCustomerScope.AccountPricesItselfAsync(
                db, assignedBusinessPartnerCode, cancellationToken);

            return routeCustomers
                .Select(routeCustomer => VanSalesCompatibilityMapper.MapShop(user, routeCustomer, partner, accountPricesItself))
                .ToList();
        }

        var customerCodes = await MobileAssignedCustomerScope.GetEffectiveCustomerCodesAsync(
            db,
            user,
            logger,
            cancellationToken);

        var normalizedCodes = customerCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var shops = new List<VanSalesShopDto>(normalizedCodes.Count);
        foreach (var customerCode in normalizedCodes)
        {
            var partner = await TryGetPartnerAsync(customerCode, cancellationToken);
            shops.Add(VanSalesCompatibilityMapper.MapShop(user, customerCode, partner));
        }

        return shops;
    }

    /// <summary>
    /// A shop is still listed when its partner cannot be read, with its code for a name and no
    /// currency or price list, so a rep can sign in and check in whatever SAP is doing.
    /// </summary>
    private async Task<BusinessPartnerDto?> TryGetPartnerAsync(string cardCode, CancellationToken cancellationToken)
    {
        try
        {
            return await partners.GetAsync(cardCode, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error retrieving business partner by code {CardCode}", cardCode);
            return null;
        }
    }
}