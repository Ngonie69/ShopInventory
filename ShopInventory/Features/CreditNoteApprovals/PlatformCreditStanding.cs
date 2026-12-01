using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Features.CreditNoteApprovals;

/// <summary>
/// What the fiscal platform holds against an invoice's receipt: the figure its credit-note preflight checks
/// RCPT035 against, which a credit memo has to fit inside to be fiscalised at all.
/// </summary>
/// <remarks>
/// SAP's credit memos are not the whole count. For an invoice REVMax filed before the platform, ZIMRA also holds
/// the credits REVMax filed itself, some of which no SAP credit memo shows; the console's Legacy originals page
/// lists them. Only the platform knows those, so it is asked.
/// </remarks>
public interface IPlatformCreditStanding
{
    /// <summary>
    /// The standing of the invoice filed as <paramref name="invoiceNo"/>, or null when this app does not
    /// fiscalise through the platform, so there is nothing to ask. Throws when the platform cannot be asked.
    /// </summary>
    Task<PlatformCreditStanding?> ReadAsync(string invoiceNo, CancellationToken cancellationToken);
}

/// <param name="Origin">Console (the platform filed it), Legacy (a registered REVMax invoice), NotFound, or Ambiguous.</param>
/// <param name="Currency">The receipt's currency, which every amount here is in.</param>
/// <param name="TotalCredited">What the preflight counts as already credited against the receipt.</param>
/// <param name="Credits">The same credits one by one, to tell which SAP credit memos they already include.</param>
/// <param name="Detail">Why nothing was found, for NotFound and Ambiguous.</param>
public sealed record PlatformCreditStanding(
    string Origin,
    string? Currency,
    decimal OriginalTotal,
    decimal TotalCredited,
    IReadOnlyList<PlatformCredit> Credits,
    string? Detail)
{
    public const string ConsoleOrigin = "Console";
    public const string LegacyOrigin = "Legacy";

    /// <summary>Whether the platform holds the original, so its figure is the one ZIMRA will be asked about.</summary>
    public bool Found => Origin is ConsoleOrigin or LegacyOrigin;

    public bool IsLegacy => Origin == LegacyOrigin;
}

/// <param name="DocumentNo">The credit's number as filed with ZIMRA: a SAP DocNum, <c>3180-62075</c> from REVMax, <c>CN-797356</c>.</param>
/// <param name="SapDocNum">The SAP credit memo it was filed for, when its number is one.</param>
public sealed record PlatformCredit(string DocumentNo, int? SapDocNum, decimal Amount, bool FiledByRevMax);

/// <summary>Asks the platform's <c>GET /api/receipts/credit-standing</c>.</summary>
internal sealed class PlatformCreditStandingReader(
    IFiscalisationApiClient client,
    IOptions<FiscalisationSettings> settings) : IPlatformCreditStanding
{
    public async Task<PlatformCreditStanding?> ReadAsync(string invoiceNo, CancellationToken cancellationToken)
    {
        var current = settings.Value;
        if (!current.Enabled || !current.UsesPlatform || string.IsNullOrWhiteSpace(invoiceNo))
        {
            return null;
        }

        var response = await client.GetCreditStandingAsync(invoiceNo, cancellationToken);

        return new PlatformCreditStanding(
            response.Origin,
            string.IsNullOrWhiteSpace(response.Currency) ? null : response.Currency.Trim(),
            Math.Abs(response.OriginalTotal),
            Math.Abs(response.TotalCredited),
            response.Credits
                .Select(credit => new PlatformCredit(credit.DocumentNo, credit.SapDocNum, Math.Abs(credit.Amount), credit.FiledByRevMax))
                .ToList(),
            response.Detail);
    }
}
