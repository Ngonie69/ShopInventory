using ErrorOr;
using MediatR;

namespace ShopInventory.Features.VanSalesDocuments.Commands.SignAndPostVanSale;

/// <summary>
/// Sign an online van sale the handset left unsigned, and post its invoice to SAP, from the office.
/// </summary>
/// <param name="CallerUserId">The account doing it, whose own role must be Admin.</param>
/// <param name="Reference">The van order the sale was sent under.</param>
public sealed record SignAndPostVanSaleCommand(Guid CallerUserId, string Reference)
    : IRequest<ErrorOr<SignAndPostVanSaleResult>>;

/// <summary>What became of the sale.</summary>
/// <param name="Reference">The van order.</param>
/// <param name="SaleNumber">The number the handset showed the rep, e.g. INV48192.</param>
/// <param name="Outcome">
/// <see cref="SignAndPostVanSaleOutcomes.Posted"/>: signed and in SAP.
/// <see cref="SignAndPostVanSaleOutcomes.Signed"/>: signed, and SAP did not take the invoice yet; the invoice
/// queue posts it.
/// </param>
/// <param name="FiscalReceiptNumber">The receipt the device signed, or the one it already held.</param>
/// <param name="SapDocNum">The SAP invoice, once posted.</param>
/// <param name="Message">One sentence saying what happened, for the person who pressed the button.</param>
public sealed record SignAndPostVanSaleResult(
    string Reference,
    string SaleNumber,
    string Outcome,
    string? FiscalReceiptNumber,
    int? SapDocNum,
    string Message);

/// <summary>The values of <see cref="SignAndPostVanSaleResult.Outcome"/>.</summary>
public static class SignAndPostVanSaleOutcomes
{
    public const string Posted = "Posted";
    public const string Signed = "Signed";
}
