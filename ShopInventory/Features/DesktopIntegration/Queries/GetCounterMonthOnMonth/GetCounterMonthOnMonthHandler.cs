using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Features.Vending;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetCounterMonthOnMonth;

/// <summary>
/// Reads two months of shop and vending sales for the month-on-month report.
/// </summary>
/// <remarks>
/// Counters only (<see cref="SaleBusinesses.AtCounters"/>): the vans have their own reports. The figures
/// are grouped in the database, as the sales analysis does, and credits are taken off through
/// <see cref="CreditedSales"/> so a credited sale counts here as it does there. Item values are line totals,
/// which are before VAT; tender values are sale totals, which include it. ZiG sales are grouped by SAP's rate
/// on the day they are reported on (<see cref="SapDayRates"/>), so the caller states them in USD as SAP books them.
/// </remarks>
public sealed class GetCounterMonthOnMonthHandler(
    ApplicationDbContext db, SapDayRates dayRates, IAuditService auditService)
    : IRequestHandler<GetCounterMonthOnMonthQuery, ErrorOr<CounterMonthOnMonthResult>>
{
    private const string Usd = "USD";

    public async Task<ErrorOr<CounterMonthOnMonthResult>> Handle(
        GetCounterMonthOnMonthQuery request, CancellationToken cancellationToken)
    {
        var outcome = await ReadAsync(request, cancellationToken);

        await auditService.LogAsync(
            AuditActions.ViewDesktopSales,
            nameof(DesktopSaleEntity),
            "(caller scope)",
            outcome.IsError
                ? "Refused a month-on-month report."
                : $"Month-on-month report {outcome.Value.PreviousMonth:yyyy-MM} vs {outcome.Value.CurrentMonth:yyyy-MM}.",
            !outcome.IsError,
            outcome.IsError ? outcome.FirstError.Description : null);

        return outcome;
    }

    private async Task<ErrorOr<CounterMonthOnMonthResult>> ReadAsync(
        GetCounterMonthOnMonthQuery request, CancellationToken cancellationToken)
    {
        var caller = await db.Users
            .AsNoTracking()
            .Include(user => user.Shop)
            .FirstOrDefaultAsync(user => user.Id == request.CallerUserId, cancellationToken);

        var scope = DesktopSalesReadScopeResolver.Resolve(caller);
        if (scope.IsError)
        {
            return scope.Errors;
        }

        var readScope = scope.Value.Narrow(null);
        if (readScope.IsError)
        {
            return readScope.Errors;
        }

        var warehouse = readScope.Value.WarehouseCode;

        IQueryable<DesktopSaleEntity> Counters()
        {
            var sales = db.DesktopSales.AsNoTracking().AtCounters();
            return warehouse is null ? sales : sales.Where(s => s.WarehouseCode == warehouse);
        }

        var previous = FirstOfMonth(request.PreviousMonth);
        var current = FirstOfMonth(request.CurrentMonth);

        var tenders = new List<CounterTenderRow>();
        var items = new List<CounterItemRow>();
        var days = new Dictionary<(DateTime Month, string Business, string Warehouse), int>();

        var rates = await RatesAsync(Counters(), [previous, current], cancellationToken);
        var perUsd = rates.ToDictionary(r => (r.Currency, r.Day), r => r.PerUsd);
        decimal? PerUsd(string currency, DateTime? day) =>
            day is { } d ? perUsd.GetValueOrDefault((currency, d.Date)) : null;

        foreach (var month in new[] { previous, current })
        {
            var from = month;
            var to = month.AddMonths(1);
            var sales = Counters().Where(s => (s.PostingDate ?? s.DocDate) >= from && (s.PostingDate ?? s.DocDate) < to);

            var credited = await CreditedSales.InAsync(db, sales, cancellationToken);
            // A credit on a split sale is shared across its tenders in proportion to what each paid, and the
            // sale is counted under each of them, as its takings are.
            var creditedByTender = credited
                .SelectMany(c => c.CreditByTender(), (c, share) => (Business: SaleBusinesses.Of(c.SourceSystem), Warehouse: c.WarehouseCode ?? "",
                    Currency: CurrencyKey(c.Currency), share.Tender, PerUsd: PerUsd(CurrencyKey(c.Currency), c.DocDate), share.Amount))
                .GroupBy(c => (c.Business, c.Warehouse, c.Currency, c.Tender, c.PerUsd))
                .ToDictionary(g => g.Key, g => (Sales: g.Count(), Amount: g.Sum(c => c.Amount)));
            var creditedByItem = credited
                .SelectMany(c => c.Lines, (c, line) => (Business: SaleBusinesses.Of(c.SourceSystem), Warehouse: c.WarehouseCode ?? "",
                    Currency: CurrencyKey(c.Currency), ItemCode: line.ItemCode.Trim().ToUpperInvariant(), PerUsd: PerUsd(CurrencyKey(c.Currency), c.DocDate), line.Quantity, line.Value))
                .GroupBy(x => (x.Business, x.Warehouse, x.Currency, x.ItemCode, x.PerUsd))
                .ToDictionary(g => g.Key, g => (Quantity: g.Sum(x => x.Quantity), Value: g.Sum(x => x.Value)));

            // Only a currency with a rate is split by day; the dollars stay one group for the month.
            var tenderCells = (await sales
                    .WithOneTender()
                    .GroupBy(s => new
                    {
                        s.SourceSystem,
                        s.WarehouseCode,
                        s.Currency,
                        s.PaymentMethod,
                        Day = s.Currency == Usd ? null : (DateTime?)(s.PostingDate ?? s.DocDate)
                    })
                    .Select(g => new
                    {
                        g.Key.SourceSystem,
                        g.Key.WarehouseCode,
                        g.Key.Currency,
                        g.Key.PaymentMethod,
                        g.Key.Day,
                        Sales = g.Count(),
                        Gross = g.Sum(s => s.TotalAmount),
                        Vat = g.Sum(s => s.VatAmount)
                    })
                    .ToListAsync(cancellationToken))
                .Select(c => (SourceSystem: (string?)c.SourceSystem, WarehouseCode: (string?)c.WarehouseCode, Currency: (string?)c.Currency, c.Day, Tender: TenderTypes.ReportingName(c.PaymentMethod), c.Sales, c.Gross, c.Vat))
                // A sale paid several ways under each tender it was paid in, with that tender's money.
                .Concat(await SplitTenderCellsAsync(sales, cancellationToken))
                // Legacy spellings and sources fold together only after grouping, as the analysis does.
                .GroupBy(c => (Business: SaleBusinesses.Of(c.SourceSystem), Warehouse: c.WarehouseCode ?? "",
                    Currency: CurrencyKey(c.Currency), c.Tender, PerUsd: PerUsd(CurrencyKey(c.Currency), c.Day)))
                .ToList();

            foreach (var cell in tenderCells)
            {
                creditedByTender.TryGetValue(cell.Key, out var back);
                tenders.Add(new CounterTenderRow(
                    month, cell.Key.Business, cell.Key.Warehouse, cell.Key.Currency, cell.Key.Tender,
                    cell.Sum(c => c.Sales), cell.Sum(c => c.Gross), cell.Sum(c => c.Vat), back.Sales, back.Amount,
                    cell.Key.PerUsd));
            }

            var itemCells = (await sales
                    .SelectMany(s => s.Lines, (s, line) => new
                    {
                        s.SourceSystem,
                        s.WarehouseCode,
                        s.Currency,
                        Day = s.Currency == Usd ? null : (DateTime?)(s.PostingDate ?? s.DocDate),
                        line.ItemCode,
                        line.ItemDescription,
                        line.Quantity,
                        line.LineTotal
                    })
                    .GroupBy(x => new { x.SourceSystem, x.WarehouseCode, x.Currency, x.Day, x.ItemCode })
                    .Select(g => new
                    {
                        g.Key.SourceSystem,
                        g.Key.WarehouseCode,
                        g.Key.Currency,
                        g.Key.Day,
                        g.Key.ItemCode,
                        ItemName = g.Max(x => x.ItemDescription),
                        Quantity = g.Sum(x => x.Quantity),
                        NetValue = g.Sum(x => x.LineTotal)
                    })
                    .ToListAsync(cancellationToken))
                .GroupBy(c => (Business: SaleBusinesses.Of(c.SourceSystem), Warehouse: c.WarehouseCode ?? "",
                    Currency: CurrencyKey(c.Currency), ItemCode: c.ItemCode.Trim().ToUpperInvariant(),
                    PerUsd: PerUsd(CurrencyKey(c.Currency), c.Day)))
                .ToList();

            foreach (var cell in itemCells)
            {
                creditedByItem.TryGetValue(cell.Key, out var back);
                var sold = cell.Sum(c => c.Quantity);
                var value = cell.Sum(c => c.NetValue);
                items.Add(new CounterItemRow(
                    month, cell.Key.Business, cell.Key.Warehouse, cell.Key.Currency, cell.Key.ItemCode,
                    cell.Select(c => c.ItemName).Where(n => !string.IsNullOrWhiteSpace(n)).Max(StringComparer.Ordinal),
                    sold - back.Quantity, value - back.Value, back.Quantity, back.Value, cell.Key.PerUsd));
            }

            var dayCells = await sales
                .GroupBy(s => new { s.SourceSystem, s.WarehouseCode })
                .Select(g => new { g.Key.SourceSystem, g.Key.WarehouseCode, Days = g.Select(s => s.PostingDate ?? s.DocDate).Distinct().Count() })
                .ToListAsync(cancellationToken);

            // A place that sells under two sources (a legacy row, say) traded on the busier source's days at
            // least; taking the larger count avoids adding the same day twice.
            foreach (var cell in dayCells)
            {
                var key = (month, SaleBusinesses.Of(cell.SourceSystem), cell.WarehouseCode ?? "");
                days[key] = Math.Max(days.GetValueOrDefault(key), cell.Days);
            }
        }

        var firstSales = (await Counters()
                .GroupBy(s => new { s.SourceSystem, s.WarehouseCode })
                .Select(g => new { g.Key.SourceSystem, g.Key.WarehouseCode, First = g.Min(s => s.PostingDate ?? s.DocDate) })
                .ToListAsync(cancellationToken))
            .GroupBy(c => (Business: SaleBusinesses.Of(c.SourceSystem), Warehouse: c.WarehouseCode ?? ""))
            .ToDictionary(g => g.Key, g => g.Min(c => c.First));

        var shopNames = (await db.Shops
                .AsNoTracking()
                .OrderByDescending(s => s.IsActive)
                .ThenBy(s => s.Id)
                .Select(s => new { s.WarehouseCode, s.Name })
                .ToListAsync(cancellationToken))
            .GroupBy(s => s.WarehouseCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);

        // A vending point by its depot's business partner (KEFBYC → COR008 "Cortina Bulawayo Vending"):
        // that is what the business calls it, and the warehouse is only where its stock sits.
        var depots = await VendingDepots.PartnerByWarehouseAsync(db, cancellationToken);
        var depotNames = await VendingDepots.PartnerNamesAsync(db, depots.Values, cancellationToken);
        string? DepotName(string warehouse) =>
            depots.TryGetValue(warehouse, out var depot) ? depotNames.GetValueOrDefault(depot, depot) : null;

        var places = tenders
            .Select(t => (t.Business, t.WarehouseCode))
            .Concat(items.Select(i => (i.Business, i.WarehouseCode)))
            .Distinct()
            .Select(p => new CounterPlaceRow(
                p.Business,
                p.WarehouseCode,
                p.Business == SaleBusinesses.Shops ? shopNames.GetValueOrDefault(p.WarehouseCode) : DepotName(p.WarehouseCode),
                firstSales.TryGetValue((p.Business, p.WarehouseCode), out var first) ? first.Date : null,
                days.GetValueOrDefault((previous, p.Business, p.WarehouseCode)),
                days.GetValueOrDefault((current, p.Business, p.WarehouseCode))))
            .OrderBy(p => p.Business == SaleBusinesses.Shops ? 0 : 1)
            .ThenBy(p => p.WarehouseCode, StringComparer.Ordinal)
            .ToList();

        return new CounterMonthOnMonthResult(previous, current, places, tenders, items, rates);
    }

    /// <summary>SAP's rate on each day the months have sales in a currency it could have one for.</summary>
    private async Task<List<CounterDayRate>> RatesAsync(
        IQueryable<DesktopSaleEntity> counters, DateTime[] months, CancellationToken cancellationToken)
    {
        var sold = new HashSet<(string Currency, DateOnly Day)>();
        foreach (var from in months)
        {
            var to = from.AddMonths(1);
            var cells = await counters
                .Where(s => s.Currency != Usd && (s.PostingDate ?? s.DocDate) >= from && (s.PostingDate ?? s.DocDate) < to)
                .Select(s => new { s.Currency, Day = s.PostingDate ?? s.DocDate })
                .Distinct()
                .ToListAsync(cancellationToken);
            sold.UnionWith(cells
                .Select(c => (Currency: CurrencyKey(c.Currency), Day: DateOnly.FromDateTime(c.Day)))
                .Where(c => c.Currency is not (Usd or GetManagementSalesReport.ManagementSalesRollup.NotRecorded)));
        }

        var perUsd = await dayRates.PerUsdAsync(sold, cancellationToken);

        return sold
            .OrderBy(c => c.Currency, StringComparer.Ordinal)
            .ThenBy(c => c.Day)
            .Select(c => new CounterDayRate(
                c.Currency, c.Day.ToDateTime(TimeOnly.MinValue), perUsd.TryGetValue(c, out var rate) ? rate : null))
            .ToList();
    }

    private static DateTime FirstOfMonth(DateTime date) => new(date.Year, date.Month, 1, 0, 0, 0, DateTimeKind.Unspecified);

    /// <summary>
    /// The split sales among <paramref name="sales"/> as one cell per tender each: one sale, that tender's
    /// amount and its share of the VAT. A split sale is counted under every tender that paid part of it.
    /// </summary>
    private static async Task<List<(string? SourceSystem, string? WarehouseCode, string? Currency, DateTime? Day, string Tender, int Sales, decimal Gross, decimal Vat)>> SplitTenderCellsAsync(
        IQueryable<DesktopSaleEntity> sales, CancellationToken cancellationToken)
    {
        var split = await sales
            .WithSeveralTenders()
            .Select(s => new { s.Id, s.SourceSystem, s.WarehouseCode, s.Currency, Day = s.PostingDate ?? s.DocDate, s.PaymentMethod, s.TotalAmount, s.VatAmount })
            .ToListAsync(cancellationToken);

        if (split.Count == 0)
        {
            return [];
        }

        var payments = await SalePayments.ForSalesAsync(sales, cancellationToken);

        return split
            .SelectMany(s => SalePayments
                .ByTender(SalePayments.Of(s.PaymentMethod, null, s.TotalAmount, payments.GetValueOrDefault(s.Id)), s.VatAmount)
                .Select(share => ((string?)s.SourceSystem, (string?)s.WarehouseCode, (string?)s.Currency, (DateTime?)s.Day, share.Tender, 1, share.Amount, share.VatAmount)))
            .ToList();
    }

    /// <summary>One key per currency, ZWG and ZiG alike; see <see cref="GetManagementSalesReport.ManagementSalesRollup.CurrencyKey"/>.</summary>
    private static string CurrencyKey(string? currency) => GetManagementSalesReport.ManagementSalesRollup.CurrencyKey(currency);
}
