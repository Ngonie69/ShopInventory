using Microsoft.Extensions.Caching.Memory;
using ShopInventory.DTOs;
using ShopInventory.Services;

namespace ShopInventory.Features.VanSalesCompatibility;

/// <summary>
/// SAP business partners as the van handset's screens read them: the van account a rep's route runs
/// under, and the customers of a rep who has none. A partner read here is kept for
/// <see cref="VanSalesPartners.Lifetime"/>.
/// </summary>
/// <remarks>
/// <para>
/// Signing in, refreshing the token, the customer list, a check-in at a shop and starting the day all
/// list the rep's shops. Each listing read the van account from SAP, and a sign-in or a refresh read it
/// a second time for the route's name. That came to about 900 reads a working day of a handful of
/// partners whose currency, price list and branch change a few times a year. Each read waited on
/// Service Layer's 6 s stalls, which set the p95 of check-in, the customer list and refresh in
/// November and December 2026.
/// </para>
/// <para>
/// A change made in SAP reaches the handset within <see cref="VanSalesPartners.Lifetime"/>. A partner
/// SAP has no record of, and a read that fails, are not kept, so the next screen asks again.
/// </para>
/// </remarks>
public interface IVanSalesPartners
{
    /// <summary>
    /// The partner with this code, trimmed, or null when SAP has none. A failed read throws, as
    /// <see cref="ISAPServiceLayerClient.GetBusinessPartnerByCodeAsync"/> does.
    /// </summary>
    Task<BusinessPartnerDto?> GetAsync(string cardCode, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class VanSalesPartners(ISAPServiceLayerClient sap, IMemoryCache cache) : IVanSalesPartners
{
    /// <summary>How long a partner read from SAP is reused.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    public async Task<BusinessPartnerDto?> GetAsync(string cardCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cardCode);

        // SAP's card codes are case-sensitive, so the key is too.
        var code = cardCode.Trim();
        var key = $"vansales:partner:{code}";

        if (cache.TryGetValue(key, out BusinessPartnerDto? kept) && kept is not null)
        {
            return kept;
        }

        var partner = await sap.GetBusinessPartnerByCodeAsync(code, cancellationToken);
        if (partner is not null)
        {
            cache.Set(key, partner, Lifetime);
        }

        return partner;
    }
}
