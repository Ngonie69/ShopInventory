using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Mappings;
using ShopInventory.Models;

namespace ShopInventory.Common.Sales;

/// <summary>
/// SAP invoices as the shop till reads them: every amount in the invoice's own currency, with what has been
/// credited back on it. The van history sends a ZiG invoice's ZiG amounts from here too, beside its dollars.
/// </summary>
/// <remarks>
/// <para>
/// SAP's <c>DocTotal</c>, <c>VatSum</c>, <c>PaidToDate</c> and line totals are US dollars on every invoice,
/// and <see cref="MappingExtensions.ToDto(Invoice)"/> copies them as they are for its many other callers.
/// The till sells in ZiG too, holds no exchange rate and cannot convert, so a ZiG invoice has to reach it in
/// ZiG. <see cref="InvoiceDto.AmountsCurrency"/> is the promise that it did.
/// </para>
/// <para>
/// It is all or nothing. An invoice with any amount â€” a credit's included â€” that cannot be stated in its own
/// currency is left exactly as SAP's dollar figures give it, without the promise. A dollar invoice is never
/// touched.
/// </para>
/// </remarks>
public static class TillInvoices
{
    public static async Task<List<InvoiceDto>> ReadAsync(
        ApplicationDbContext db, IReadOnlyCollection<Invoice> invoices, CancellationToken ct)
    {
        var rows = invoices
            .Select(invoice => (Invoice: invoice, Stated: InDocumentCurrency(invoice)))
            .ToList();

        var statedCredits = await SaleCredits.ForInvoicesInDocumentCurrencyAsync(
            db,
            rows.Where(row => row.Stated is not null).Select(row => (row.Invoice.DocEntry, row.Invoice.DocCurrency)),
            ct);

        var dtos = new List<InvoiceDto>(rows.Count);
        var inDollars = new List<InvoiceDto>();

        foreach (var (invoice, stated) in rows)
        {
            var credit = statedCredits.GetValueOrDefault(invoice.DocEntry, SaleCredit.None);

            if (stated is not null && credit.IsInDocumentCurrency)
            {
                SaleCredits.ApplyTo(stated, credit);
                dtos.Add(stated);
                continue;
            }

            var dto = invoice.ToDto();
            inDollars.Add(dto);
            dtos.Add(dto);
        }

        var dollarCredits = await SaleCredits.ForInvoicesAsync(db, inDollars.Select(dto => dto.DocEntry), ct);
        foreach (var dto in inDollars)
        {
            SaleCredits.ApplyTo(dto, dollarCredits.GetValueOrDefault(dto.DocEntry));
        }

        return dtos;
    }

    private static InvoiceDto? InDocumentCurrency(Invoice invoice)
    {
        var dto = invoice.ToDto();
        return TryStateInDocumentCurrency(invoice, dto) ? dto : null;
    }

    /// <summary>
    /// Puts every amount on <paramref name="dto"/>, which was mapped from <paramref name="invoice"/>, in the
    /// invoice's own currency and sets <see cref="InvoiceDto.AmountsCurrency"/>. False, and the DTO as it was,
    /// for a dollar invoice, which needs none of this, and for a foreign one SAP sent no <c>DocTotalFc</c> for
    /// or an amount of which cannot be stated. Credits are not looked at.
    /// </summary>
    public static bool TryStateInDocumentCurrency(Invoice invoice, InvoiceDto dto)
    {
        if (CurrencyTaxCodes.IsUsd(invoice.DocCurrency) || !SapDocumentAmounts.IsForeignCurrency(invoice))
            return false;

        if (SapDocumentAmounts.DocTotal(invoice) is not { } total
            || SapDocumentAmounts.VatSum(invoice) is not { } vat
            || (invoice.PaidToDateFC ?? SapDocumentAmounts.ToDocumentCurrency(invoice, invoice.PaidToDate)) is not { } paid)
            return false;

        var lines = new List<(InvoiceLineDto Shown, decimal Net, decimal Gross, decimal Unit, decimal GrossUnit, decimal AfterVat)>();
        foreach (var (line, shown) in (invoice.DocumentLines ?? []).Zip(dto.Lines ?? []))
        {
            if (SapDocumentAmounts.LineTotal(invoice, line) is not { } net
                || GrossTotal(invoice, line) is not { } gross
                || Price(invoice, line.UnitPrice, line.Quantity, net, line.LineTotal) is not { } unitPrice
                || Price(invoice, line.GrossPrice, line.Quantity, gross, line.GrossTotal) is not { } grossPrice
                || Price(invoice, line.PriceAfterVAT, line.Quantity, gross, line.GrossTotal) is not { } priceAfterVat)
                return false;

            lines.Add((shown, net, gross, unitPrice, grossPrice, priceAfterVat));
        }

        foreach (var (shown, net, gross, unitPrice, grossPrice, priceAfterVat) in lines)
        {
            shown.LineTotal = net;
            shown.GrossTotal = gross;
            shown.UnitPrice = unitPrice;
            shown.GrossPrice = grossPrice;
            shown.PriceAfterVat = priceAfterVat;
        }

        dto.DocTotal = total;
        dto.VatSum = vat;
        dto.PaidToDate = paid;
        dto.AmountsCurrency = invoice.DocCurrency!.Trim();
        return true;
    }

    private static decimal? GrossTotal(Invoice invoice, InvoiceLine line) =>
        line.GrossTotalFC is { } foreign && foreign != 0m
            ? foreign
            : SapDocumentAmounts.ToDocumentCurrency(invoice, line.GrossTotal);

    /// <summary>
    /// A unit price in the invoice's currency. Unlike its totals, SAP has one figure per price and keeps it in
    /// the currency the line was priced in, which is the invoice's unless somebody priced the line otherwise.
    /// </summary>
    /// <remarks>
    /// The line's own totals say which: times the quantity, a price comes near the foreign total or near the
    /// dollar one. ZiG order 86228 is the first kind — 30 at 133.80, a <c>RowTotalFC</c> of 4,014.00 against a
    /// <c>LineTotal</c> of 133.80. One that comes nearer the dollar total is in dollars and is converted, so
    /// that the promise on the invoice holds whatever the line was priced in.
    /// </remarks>
    private static decimal? Price(
        Invoice invoice, decimal price, decimal quantity, decimal foreignTotal, decimal dollarTotal)
    {
        var extended = price * quantity;
        return Math.Abs(extended - foreignTotal) <= Math.Abs(extended - dollarTotal)
            ? price
            : SapDocumentAmounts.ToDocumentCurrency(invoice, price);
    }
}
