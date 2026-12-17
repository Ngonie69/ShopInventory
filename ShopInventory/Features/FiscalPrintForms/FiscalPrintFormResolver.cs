using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Features.FiscalPrintForms;

/// <summary>
/// Reads a partner's print form from <c>BusinessPartnerFiscalPrintForms</c>.
/// </summary>
/// <remarks>
/// A read that fails falls back to A4 rather than failing the sale: the print form only changes how the
/// receipt is laid out, and a sale that goes unfiscalised over it costs far more than one printed on the
/// wrong paper.
/// </remarks>
public sealed class FiscalPrintFormResolver(
    ApplicationDbContext db,
    ILogger<FiscalPrintFormResolver> logger) : IFiscalPrintFormResolver
{
    public async Task<ReceiptPrintForm> ResolveAsync(
        string? sourceSystem, string? cardCode, CancellationToken cancellationToken)
    {
        var code = cardCode?.Trim();

        if (!SaleSourceSystems.ChoosesFiscalPrintForm(sourceSystem) || string.IsNullOrEmpty(code))
        {
            return ReceiptPrintForm.InvoiceA4;
        }

        try
        {
            var chosen = await PrintFormOfAsync(code, cancellationToken);

            // A shop's ZiG account prints the way its dollar account does unless it was given a form
            // of its own. It is the same till and the same printer, and a ZiG sale coming out on A4 at a
            // counter set up for 48 mm receipts is the kind of thing nobody would think to configure.
            if (chosen is null)
            {
                var dollarAccount = await db.Shops
                    .AsNoTracking()
                    .Where(shop => shop.ZigBusinessPartnerCode == code)
                    .Select(shop => shop.BusinessPartnerCode)
                    .FirstOrDefaultAsync(cancellationToken);

                if (!string.IsNullOrWhiteSpace(dollarAccount))
                {
                    chosen = await PrintFormOfAsync(dollarAccount.Trim(), cancellationToken);
                }
            }

            return chosen ?? ReceiptPrintForm.InvoiceA4;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex, "Could not read the fiscal print form for {CardCode}; fiscalising as an A4 invoice", code);
            return ReceiptPrintForm.InvoiceA4;
        }
    }

    private Task<ReceiptPrintForm?> PrintFormOfAsync(string cardCode, CancellationToken cancellationToken) =>
        db.BusinessPartnerFiscalPrintForms
            .AsNoTracking()
            .Where(row => row.CardCode == cardCode)
            .Select(row => (ReceiptPrintForm?)row.PrintForm)
            .FirstOrDefaultAsync(cancellationToken);
}
