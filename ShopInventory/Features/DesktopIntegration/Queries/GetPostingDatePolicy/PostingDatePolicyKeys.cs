using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy;

/// <summary>
/// Where the posting-date switch lives in <c>SystemConfigs</c>, and how it is read and written.
/// </summary>
/// <remarks>
/// <c>SystemConfigs</c> for the reason the review schedule is there: an admin flips it from Web → Settings and
/// the next sale on every node honours it, with no deploy. Until someone saves it no row exists and the
/// switch is off — a till posts on the day it sells, which is what it always did.
///
/// <para>
/// The switch can be narrowed to some business partners: a till sells as its shop's partner, so listing a
/// partner lets that shop's tills choose and leaves every other till posting on the day it sells. No list,
/// which is how every switch saved before the list existed reads, means every partner.
/// </para>
/// </remarks>
internal static class PostingDatePolicyKeys
{
    public const string Category = "DesktopSales";
    public const string AllowCustomPostingDate = "DesktopSales.AllowCustomPostingDate";
    public const string ChangedBy = "DesktopSales.AllowCustomPostingDate.ChangedBy";
    public const string CoveredBusinessPartners = "DesktopSales.AllowCustomPostingDate.BusinessPartners";

    /// <summary>Reads the switch, who last saved it, and which partners it covers.</summary>
    public static async Task<PostingDateSwitch> ReadAsync(ApplicationDbContext db, CancellationToken cancellationToken)
    {
        var rows = await db.SystemConfigs
            .AsNoTracking()
            .Where(config => config.Key == AllowCustomPostingDate
                || config.Key == ChangedBy
                || config.Key == CoveredBusinessPartners)
            .Select(config => new { config.Key, config.Value, config.UpdatedAt })
            .ToListAsync(cancellationToken);

        var flag = rows.FirstOrDefault(row => row.Key == AllowCustomPostingDate);
        var on = bool.TryParse(flag?.Value, out var parsed) && parsed;
        var partners = ParsePartners(rows.FirstOrDefault(row => row.Key == CoveredBusinessPartners)?.Value);

        return new PostingDateSwitch(
            // A list that cannot be read is not taken to mean every partner: that would open the switch to
            // tills an admin had deliberately left out. Off is the state a till already copes with.
            on && partners is not null,
            partners ?? [],
            flag?.UpdatedAt,
            rows.FirstOrDefault(row => row.Key == ChangedBy)?.Value);
    }

    /// <summary>Whether a till selling as <paramref name="cardCode"/> may choose its posting date.</summary>
    public static async Task<bool> IsAllowedAsync(ApplicationDbContext db, string? cardCode, CancellationToken cancellationToken) =>
        (await ReadAsync(db, cancellationToken)).Allows(cardCode);

    /// <summary>
    /// The stored form of a partner list: trimmed, blanks and repeats dropped, in code order. Empty means
    /// every partner.
    /// </summary>
    public static IReadOnlyList<string> Normalise(IEnumerable<string?>? cardCodes) =>
        (cardCodes ?? [])
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static string Serialise(IReadOnlyList<string> cardCodes) => JsonSerializer.Serialize(cardCodes);

    /// <summary>The partner list, empty for every partner, or null when the stored value cannot be read.</summary>
    internal static IReadOnlyList<string>? ParsePartners(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        try
        {
            var codes = JsonSerializer.Deserialize<List<string?>>(value);
            return codes is null ? null : Normalise(codes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Stages a value; the caller saves.</summary>
    public static async Task StageAsync(
        ApplicationDbContext db, string key, string valueType, string? value, string description, CancellationToken cancellationToken)
    {
        var row = await db.SystemConfigs.FirstOrDefaultAsync(config => config.Key == key, cancellationToken);
        if (row is null)
        {
            row = new SystemConfigEntity
            {
                Key = key,
                ValueType = valueType,
                Category = Category,
                Description = description,
                IsEditable = true
            };
            db.SystemConfigs.Add(row);
        }

        row.Value = value;
        row.UpdatedAt = DateTime.UtcNow;
    }
}

/// <summary>The posting-date switch as saved.</summary>
/// <param name="On">Whether an admin has switched it on.</param>
/// <param name="BusinessPartnerCodes">The partners it covers. Empty means every partner.</param>
/// <param name="UpdatedAtUtc">When it was last saved; null if nobody ever has.</param>
/// <param name="UpdatedBy">Who saved it.</param>
internal sealed record PostingDateSwitch(
    bool On,
    IReadOnlyList<string> BusinessPartnerCodes,
    DateTime? UpdatedAtUtc,
    string? UpdatedBy)
{
    public bool CoversEveryBusinessPartner => BusinessPartnerCodes.Count == 0;

    /// <summary>
    /// Whether a till selling as <paramref name="cardCode"/> may choose its posting date. A caller with no
    /// partner — an admin reading the setting from the portal — is covered only when every partner is.
    /// </summary>
    public bool Allows(string? cardCode) =>
        On && (CoversEveryBusinessPartner || Covers(cardCode));

    public bool Covers(string? cardCode) =>
        !string.IsNullOrWhiteSpace(cardCode)
        && BusinessPartnerCodes.Contains(cardCode.Trim(), StringComparer.OrdinalIgnoreCase);
}
