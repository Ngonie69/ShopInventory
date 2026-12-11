using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Sales;
using ShopInventory.Data;

namespace ShopInventory.Features.VendingCashUps;

/// <summary>What one cashier's till sales came to on one day at one warehouse, in one currency and tender.</summary>
/// <remarks>
/// <para><c>Source</c>: The kind of till the sales came off, one of <see cref="VendingCashUpSources"/>.</para>
/// </remarks>
public sealed record VendingCashierDaySales(
    Guid CashierUserId,
    string WarehouseCode,
    DateTime BusinessDate,
    string Currency,
    string Tender,
    decimal Amount,
    int Sales,
    string Source = VendingCashUpSources.Vending);

/// <summary>
/// Reads the expected side of a cash-up from the till sales.
/// </summary>
/// <remarks>
/// <para>
/// A sale belongs to the account that rang it up (<c>CreatedBy</c>, the till's signed-in user), the
/// warehouse it drew on, and its <c>DocDate</c> — the same day the Vending sales page files it under, so
/// a cash-up's expected figure is the sum of the invoices that page lists for that cashier and day.
/// </para>
/// <para>
/// Only the sales of the kinds asked for are read: <c>KefalosVending</c> for a vending count,
/// <c>KefalosShopTill</c> for a shop till's (see <see cref="VendingCashUpSources"/>). Vending is the
/// default, so a caller that names no kind reads exactly what it always did.
/// </para>
/// <para>
/// The amount is <c>TotalAmount</c>, the invoice gross including VAT, because that is what the customer
/// handed over. A vending line total is before VAT (see <c>CreateDesktopSaleHandler</c>), so summing
/// lines here would make every honest drawer look short by exactly the VAT.
/// </para>
/// <para>
/// A sale paid several ways (<see cref="SalePayments.Split"/>) is read by its payments instead: the
/// cash part counts toward the drawer and each card or wallet part toward its own tender, each for
/// what it paid toward the sale with no change in it. The parts add up to <c>TotalAmount</c>, so the
/// day's total is the same either way; a split sale counts as a sale under each tender it was paid
/// with, as it does in the sales reports.
/// </para>
/// <para>
/// Credit notes are not taken off. A till credit note is raised against a sale, not paid out of the
/// drawer, so nothing says the cashier handed cash back.
/// </para>
/// </remarks>
public static class VendingCashUpExpectations
{
    public static async Task<List<VendingCashierDaySales>> LoadAsync(
        ApplicationDbContext context,
        DateTime fromDate,
        DateTime toDate,
        Guid? cashierUserId,
        string? warehouseCode,
        IReadOnlyCollection<string>? sources,
        CancellationToken cancellationToken)
    {
        var from = fromDate.Date;
        var toExclusive = toDate.Date.AddDays(1);
        var saleSources = (sources is { Count: > 0 } ? sources : [VendingCashUpSources.Vending])
            .Select(source => (string?)VendingCashUpSources.SaleSource(source))
            .Distinct()
            .ToList();

        var query = context.DesktopSales
            .AsNoTracking()
            .Where(sale => saleSources.Contains(sale.SourceSystem)
                && sale.DocDate >= from
                && sale.DocDate < toExclusive
                && sale.CreatedBy != null);

        if (cashierUserId is { } cashier)
        {
            var createdBy = cashier.ToString();
            query = query.Where(sale => sale.CreatedBy == createdBy);
        }

        if (!string.IsNullOrWhiteSpace(warehouseCode))
        {
            var warehouse = warehouseCode.Trim();
            query = query.Where(sale => sale.WarehouseCode == warehouse);
        }

        var grouped = await query
            .WithOneTender()
            .GroupBy(sale => new
            {
                sale.SourceSystem,
                sale.CreatedBy,
                sale.WarehouseCode,
                sale.DocDate,
                sale.Currency,
                sale.PaymentMethod
            })
            .Select(group => new
            {
                group.Key.SourceSystem,
                group.Key.CreatedBy,
                group.Key.WarehouseCode,
                group.Key.DocDate,
                group.Key.Currency,
                group.Key.PaymentMethod,
                Amount = group.Sum(sale => sale.TotalAmount),
                Sales = group.Count()
            })
            .ToListAsync(cancellationToken);

        // A split sale's parts, each under its own tender. One query whatever the number of sales.
        var parts = await query
            .WithSeveralTenders()
            .SelectMany(sale => sale.Payments, (sale, payment) => new
            {
                sale.Id,
                sale.SourceSystem,
                sale.CreatedBy,
                sale.WarehouseCode,
                sale.DocDate,
                sale.Currency,
                PaymentMethod = (string?)payment.Tender,
                payment.Amount
            })
            .ToListAsync(cancellationToken);

        grouped.AddRange(parts
            .GroupBy(part => new
            {
                part.SourceSystem,
                part.CreatedBy,
                part.WarehouseCode,
                part.DocDate,
                part.Currency,
                part.PaymentMethod
            })
            .Select(group => new
            {
                group.Key.SourceSystem,
                group.Key.CreatedBy,
                group.Key.WarehouseCode,
                group.Key.DocDate,
                group.Key.Currency,
                group.Key.PaymentMethod,
                Amount = group.Sum(part => part.Amount),
                Sales = group.Select(part => part.Id).Distinct().Count()
            }));

        // Normalised here rather than in SQL: the casing of a tender and the spelling of ZiG vary by
        // till build, and each variant has to fold onto one line before it is compared with a count.
        return grouped
            .Where(row => Guid.TryParse(row.CreatedBy, out _))
            .GroupBy(row => new
            {
                Source = VendingCashUpSources.ForSale(row.SourceSystem) ?? VendingCashUpSources.Vending,
                Cashier = Guid.Parse(row.CreatedBy!),
                Warehouse = row.WarehouseCode.Trim().ToUpperInvariant(),
                Date = row.DocDate.Date,
                Currency = VendingCashUpMath.NormalizeCurrency(row.Currency),
                Tender = VendingCashUpMath.ReconciledTender(row.PaymentMethod)
            })
            .Select(group => new VendingCashierDaySales(
                group.Key.Cashier,
                group.Key.Warehouse,
                group.Key.Date,
                group.Key.Currency,
                group.Key.Tender,
                VendingCashUpMath.Round(group.Sum(row => row.Amount)),
                group.Sum(row => row.Sales),
                group.Key.Source))
            .ToList();
    }
}
