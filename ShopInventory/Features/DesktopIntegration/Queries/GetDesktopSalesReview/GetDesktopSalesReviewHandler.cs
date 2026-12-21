using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesAnalysis;
using ShopInventory.Features.DesktopIntegration.Queries.GetManagementSalesReport;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using static ShopInventory.Features.DesktopIntegration.Queries.GetManagementSalesReport.ManagementSalesRollup;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesReview;

/// <summary>
/// Builds the business review: the till analysis and the management report for the same period, read
/// together, plus the per-shop breakdowns neither carries, turned into findings.
/// </summary>
/// <remarks>
/// <para>
/// The two reports are asked for through the mediator rather than restated, so a figure in the review is
/// the figure those pages show — same scope, same sources, same margin — and both still audit the read.
/// Each is a handful of grouped queries; the review adds four more of its own.
/// </para>
/// <para>
/// What the review adds is the view across shops that neither page takes: each shop's hours, days,
/// change and short tender, when it first traded, what its items sold for against the other shops, and
/// which of its sales were far outside its usual. The findings are then written by
/// <see cref="DesktopSalesReviewFindings"/> from those figures alone.
/// </para>
/// <para>
/// What was credited back comes with the two reports: every sold figure here is what was rung up, and
/// the credited amount and what is left stand beside it. The review's own reads take credits only for
/// the sales it lists one by one, the large ones.
/// </para>
/// <para>
/// All of it is done once per line of business — shops, then vending — with the window confined to that
/// business, so no figure, average or finding mixes a counter's trade with a vendor's settlements. The
/// vans are not reviewed here, by either of the routes their sales arrive by: they are reported under van
/// sales.
/// </para>
/// </remarks>
public sealed class GetDesktopSalesReviewHandler(ApplicationDbContext db, IMediator mediator)
    : IRequestHandler<GetDesktopSalesReviewQuery, ErrorOr<DesktopSalesReview>>
{
    /// <summary>How many of the best sellers the review lists.</summary>
    public const int TopItemCount = 25;

    /// <summary>A counter sale this many times its shop's average is a trade-size purchase.</summary>
    public const decimal LargeSaleFactor = 5m;

    /// <summary>The most large sales the review lists per currency.</summary>
    public const int LargeSaleLimit = 10;

    /// <summary>How many of each currency's largest sales are read before they are set against their shop's average.</summary>
    private const int LargeSaleCandidates = LargeSaleLimit * 10;

    /// <summary>Items whose realised price at one shop is at least this far above another's are listed.</summary>
    public const decimal PriceSpreadPercent = DesktopSalesReviewFindings.PriceSpreadPercent;

    /// <summary>A shop must sell at least this many units of an item for its price to be compared.</summary>
    public const decimal PriceSpreadMinQuantity = 5m;

    /// <summary>How far back the first-sale search looks. Before any till existed.</summary>
    private static readonly DateTime Epoch = new(2020, 1, 1);

    public async Task<ErrorOr<DesktopSalesReview>> Handle(
        GetDesktopSalesReviewQuery request, CancellationToken cancellationToken)
    {
        var resolved = await WindowAsync(
            db, request.CallerUserId, request.FromDate, request.ToDate, request.WarehouseCode, null, null, cancellationToken);
        if (resolved.IsError)
        {
            return resolved.Errors;
        }

        var window = resolved.Value;
        var walkInPartners = await WalkInPartnersAsync(cancellationToken);

        var businesses = new List<DesktopSalesReviewBusiness>();
        foreach (var business in await BusinessesAsync(window, cancellationToken))
        {
            var section = await BusinessAsync(request.CallerUserId, window with { Business = business }, walkInPartners, cancellationToken);
            if (section.IsError)
            {
                return section.Errors;
            }

            businesses.Add(section.Value);
        }

        return new DesktopSalesReview(
            window.From,
            window.To,
            window.PreviousFrom,
            window.PreviousTo,
            window.WarehouseCode,
            DateTime.UtcNow,
            businesses);
    }

    /// <summary>
    /// One line of business, reviewed on its own: the two reports asked for it alone, and the review's
    /// own reads confined to it by the window.
    /// </summary>
    private async Task<ErrorOr<DesktopSalesReviewBusiness>> BusinessAsync(
        Guid callerUserId,
        Window window,
        IReadOnlyDictionary<string, HashSet<string>> walkInPartners,
        CancellationToken cancellationToken)
    {
        var analysis = await mediator.Send(
            new GetDesktopSalesAnalysisQuery(callerUserId, window.From, window.To, window.WarehouseCode, Business: window.Business),
            cancellationToken);
        if (analysis.IsError)
        {
            return analysis.Errors;
        }

        var management = await mediator.Send(
            new GetManagementSalesReportQuery(callerUserId, window.From, window.To, window.WarehouseCode, Business: window.Business),
            cancellationToken);
        if (management.IsError)
        {
            return management.Errors;
        }

        var sales = Sales(db, window, window.From, window.To);
        var cells = await CellsAsync(sales, cancellationToken);
        var hours = await ShopHoursAsync(sales, cancellationToken);
        var firstSales = await FirstSalesAsync(window, cancellationToken);
        List<LargeCandidate> largest = window.Business == SaleBusinesses.Vending ? [] : await LargestSalesAsync(sales, cancellationToken);
        var credits = largest.Count == 0
            ? new Dictionary<int, CreditedSale>()
            : (await CreditedSales.InAsync(db, sales.Where(s => largest.Select(c => c.Id).Contains(s.Id)), cancellationToken))
                .ToDictionary(sale => sale.SaleId);

        var currencies = InCurrencyOrder(
                analysis.Value.Currencies.Select(section => Section(
                    section,
                    management.Value.Currencies.FirstOrDefault(m => m.Currency == section.Currency),
                    cells.Where(c => c.Currency == section.Currency).ToList(),
                    hours.Where(h => h.Currency == section.Currency).ToList(),
                    largest.Where(s => s.Currency == section.Currency).ToList(),
                    credits,
                    walkInPartners,
                    firstSales,
                    window)),
                section => section.Currency)
            .ToList();

        var business = new DesktopSalesReviewBusiness(
            window.Business!,
            SaleBusinesses.Label(window.Business!),
            [],
            currencies,
            management.Value.Health,
            management.Value.Margin);

        return business with
        {
            Findings = DesktopSalesReviewFindings.Write(business, management.Value)
        };
    }

    // ── Reading ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The lines of business that sold in the period or the one before it, in review order, so a business
    /// that stopped is still reviewed against what it did.
    /// </summary>
    private async Task<List<string>> BusinessesAsync(Window window, CancellationToken cancellationToken)
    {
        var sources = await Sales(db, window, window.PreviousFrom, window.To)
            .Select(s => s.SourceSystem)
            .Distinct()
            .ToListAsync(cancellationToken);

        var present = sources.Select(SaleBusinesses.Of).ToHashSet();
        return SaleBusinesses.Counters.Where(present.Contains).ToList();
    }

    /// <remarks>
    /// A sale paid several ways is a cell per tender, each with that tender's amount and share of the VAT,
    /// and counted once, on its largest: a shop's cash is then the cash it took, and its sales the sales it
    /// made. Its payments add up to its total, so it is never short.
    /// </remarks>
    private static async Task<List<Cell>> CellsAsync(IQueryable<DesktopSaleEntity> sales, CancellationToken cancellationToken) =>
        (await sales
            .WithOneTender()
            .GroupBy(s => new { s.Currency, s.WarehouseCode, DocDate = s.PostingDate ?? s.DocDate, s.SourceSystem, s.PaymentMethod, s.CreatedBy })
            .Select(g => new
            {
                g.Key.Currency,
                g.Key.WarehouseCode,
                g.Key.DocDate,
                g.Key.SourceSystem,
                g.Key.PaymentMethod,
                g.Key.CreatedBy,
                SalesCount = g.Count(),
                TotalAmount = g.Sum(s => s.TotalAmount),
                VatAmount = g.Sum(s => s.VatAmount),
                // Per sale: a sale taken for less than its total. One with no tender recorded is not short.
                ShortTendered = g.Sum(s => s.AmountPaid > 0 && s.AmountPaid < s.TotalAmount ? s.TotalAmount - s.AmountPaid : 0m),
            })
            .ToListAsync(cancellationToken))
        .Select(c => new Cell(
            CurrencyKey(c.Currency),
            c.WarehouseCode ?? string.Empty,
            c.DocDate.Date,
            c.SourceSystem ?? string.Empty,
            TenderTypes.ReportingName(c.PaymentMethod),
            c.CreatedBy ?? string.Empty,
            c.SalesCount,
            c.TotalAmount,
            c.VatAmount,
            c.ShortTendered))
        .Concat(await SplitCellsAsync(sales, cancellationToken))
        .ToList();

    private static async Task<List<Cell>> SplitCellsAsync(IQueryable<DesktopSaleEntity> sales, CancellationToken cancellationToken)
    {
        var split = await sales
            .WithSeveralTenders()
            .Select(s => new
            {
                s.Id,
                s.Currency,
                s.WarehouseCode,
                DocDate = s.PostingDate ?? s.DocDate,
                s.SourceSystem,
                s.CreatedBy,
                s.PaymentMethod,
                s.TotalAmount,
                s.VatAmount
            })
            .ToListAsync(cancellationToken);

        if (split.Count == 0)
        {
            return [];
        }

        var payments = await SalePayments.ForSalesAsync(sales, cancellationToken);

        return split
            .SelectMany(s => SalePayments
                .ByTender(SalePayments.Of(s.PaymentMethod, null, s.TotalAmount, payments.GetValueOrDefault(s.Id)), s.VatAmount)
                .Select(share => new Cell(
                    CurrencyKey(s.Currency),
                    s.WarehouseCode ?? string.Empty,
                    s.DocDate.Date,
                    s.SourceSystem ?? string.Empty,
                    share.Tender,
                    s.CreatedBy ?? string.Empty,
                    share.CountsSale ? 1 : 0,
                    share.Amount,
                    share.VatAmount,
                    0m)))
            .ToList();
    }

    private static async Task<List<HourCell>> ShopHoursAsync(IQueryable<DesktopSaleEntity> sales, CancellationToken cancellationToken) =>
        (await sales
            .GroupBy(s => new { s.Currency, s.WarehouseCode, s.SourceSystem, s.CreatedAt.Hour })
            .Select(g => new
            {
                g.Key.Currency,
                g.Key.WarehouseCode,
                g.Key.SourceSystem,
                g.Key.Hour,
                SalesCount = g.Count(),
                TotalAmount = g.Sum(s => s.TotalAmount),
            })
            .ToListAsync(cancellationToken))
        .Select(h => new HourCell(
            CurrencyKey(h.Currency), h.WarehouseCode ?? string.Empty, h.SourceSystem ?? string.Empty, CatHour(h.Hour), h.SalesCount, h.TotalAmount))
        .ToList();

    /// <summary>
    /// The first day each warehouse ever recorded a sale, up to the period's end, under the same scope.
    /// </summary>
    /// <remarks>
    /// So a shop that started trading mid-period is compared on the days it traded, and a first period
    /// is called one rather than read as a collapse from nothing.
    /// </remarks>
    private async Task<Dictionary<string, DateTime>> FirstSalesAsync(Window window, CancellationToken cancellationToken) =>
        (await Sales(db, window, Epoch, window.To)
            .GroupBy(s => s.WarehouseCode)
            .Select(g => new { WarehouseCode = g.Key, First = g.Min(s => s.PostingDate ?? s.DocDate) })
            .ToListAsync(cancellationToken))
        .GroupBy(f => f.WarehouseCode ?? string.Empty, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.Min(f => f.First).Date, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The largest sales of the period, before they are measured against their shop's average.
    /// </summary>
    /// <remarks>
    /// Not asked for vending: a settlement is a vendor's whole round paid in at once and is meant to be
    /// large. A generous slice is read so that a big shop's ordinary sales cannot crowd a small shop's
    /// outlier off the list before the comparison is made.
    /// </remarks>
    private static async Task<List<LargeCandidate>> LargestSalesAsync(
        IQueryable<DesktopSaleEntity> sales, CancellationToken cancellationToken)
    {
        var candidates = await LargestCandidatesAsync(sales, cancellationToken);

        // A sale paid several ways is labelled with its tenders, "Cash + Ecocash".
        var splitIds = candidates.Where(c => SalePayments.IsSplit(c.PaymentMethod)).Select(c => c.Id).ToList();
        if (splitIds.Count == 0)
        {
            return candidates;
        }

        var payments = await SalePayments.ForSalesAsync(sales.Where(s => splitIds.Contains(s.Id)), cancellationToken);
        return candidates
            .Select(c => payments.TryGetValue(c.Id, out var paid) ? c with { PaymentMethod = SalePayments.Describe(paid) } : c)
            .ToList();
    }

    /// <remarks>
    /// Ranked inside each currency. One ranking of every sale by its total put ZiG sales — around
    /// twenty-five ZiG to the dollar — above every dollar sale, so a ZiG day filled the slice and left
    /// the dollar section with no large sales at all. The ranking is run per spelling the database holds
    /// ("ZWG" and "ZiG" are both ZiG) and folded onto each currency's key here, which still keeps a
    /// currency's largest: they are among the largest of whichever spelling each was stored under.
    /// </remarks>
    private static async Task<List<LargeCandidate>> LargestCandidatesAsync(
        IQueryable<DesktopSaleEntity> sales, CancellationToken cancellationToken)
    {
        var spellings = await sales.Select(s => s.Currency).Distinct().ToListAsync(cancellationToken);

        var candidates = new List<LargeCandidate>();
        foreach (var spelling in spellings)
        {
            candidates.AddRange((await sales
                    .Where(s => s.Currency == spelling)
                    .OrderByDescending(s => s.TotalAmount)
                    .ThenBy(s => s.Id)
                    .Take(LargeSaleCandidates)
                    .Select(s => new
                    {
                        s.Id,
                        s.Currency,
                        DocDate = s.PostingDate ?? s.DocDate,
                        s.WarehouseCode,
                        s.PaymentMethod,
                        s.CardCode,
                        s.TotalAmount,
                        Quantity = s.Lines.Sum(line => line.Quantity),
                    })
                    .ToListAsync(cancellationToken))
                .Select(s => new LargeCandidate(
                    s.Id,
                    CurrencyKey(s.Currency),
                    s.DocDate.Date,
                    s.WarehouseCode ?? string.Empty,
                    TenderTypes.ReportingName(s.PaymentMethod),
                    string.IsNullOrWhiteSpace(s.CardCode) ? null : s.CardCode.Trim(),
                    s.TotalAmount,
                    s.Quantity)));
        }

        return candidates
            .GroupBy(c => c.Currency, StringComparer.Ordinal)
            .SelectMany(currency => currency
                .OrderByDescending(c => c.TotalAmount)
                .ThenBy(c => c.Id)
                .Take(LargeSaleCandidates))
            .ToList();
    }

    /// <summary>
    /// The business partner each shop's walk-in sales are booked to, by warehouse.
    /// </summary>
    /// <remarks>
    /// A till sale always carries a card code — the shop's own partner when nobody was named. A sale on
    /// any other code was made to a known customer, which is what a large sale is measured against. A
    /// shop's ZiG account is its walk-in partner for ZiG sales, so it counts as one too.
    /// </remarks>
    private async Task<Dictionary<string, HashSet<string>>> WalkInPartnersAsync(CancellationToken cancellationToken) =>
        (await db.Shops.AsNoTracking()
            .Where(shop => shop.WarehouseCode != null && shop.BusinessPartnerCode != null)
            .Select(shop => new { shop.WarehouseCode, shop.BusinessPartnerCode, shop.ZigBusinessPartnerCode })
            .ToListAsync(cancellationToken))
        .GroupBy(shop => shop.WarehouseCode!.Trim(), StringComparer.OrdinalIgnoreCase)
        .ToDictionary(
            g => g.Key,
            g => g.SelectMany(shop => new[] { shop.BusinessPartnerCode, shop.ZigBusinessPartnerCode })
                .Where(code => !string.IsNullOrWhiteSpace(code))
                .Select(code => code!.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

    // ── Building ───────────────────────────────────────────────────────────────────────────────────

    private static DesktopSalesReviewCurrency Section(
        DesktopSalesCurrencyAnalysis analysis,
        ManagementCurrencySection? management,
        List<Cell> cells,
        List<HourCell> hours,
        List<LargeCandidate> largest,
        IReadOnlyDictionary<int, CreditedSale> credits,
        IReadOnlyDictionary<string, HashSet<string>> walkInPartners,
        IReadOnlyDictionary<string, DateTime> firstSales,
        Window window)
    {
        var currency = analysis.Currency;
        var matrix = management?.ItemDepotMatrix ?? [];
        var depots = (management?.ByDepot ?? [])
            .ToDictionary(row => row.Key, StringComparer.OrdinalIgnoreCase);

        var shops = cells
            .GroupBy(c => c.WarehouseCode, StringComparer.OrdinalIgnoreCase)
            .Select(group => Shop(group.Key, group.ToList(), matrix, depots.GetValueOrDefault(group.Key), firstSales, window, analysis.TotalAmount))
            .OrderByDescending(shop => shop.TotalAmount)
            .ThenBy(shop => shop.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var byHour = hours
            .GroupBy(h => h.Hour)
            .OrderBy(g => g.Key)
            .Select(g => new DesktopSalesReviewHourRow(g.Key, g.Sum(h => h.SalesCount), g.Sum(h => h.TotalAmount)))
            .ToList();

        var shopHours = hours
            .GroupBy(h => new { h.WarehouseCode, h.Hour })
            .Select(g => new DesktopSalesReviewShopHourCell(g.Key.WarehouseCode, g.Key.Hour, g.Sum(h => h.SalesCount), g.Sum(h => h.TotalAmount)))
            .OrderBy(c => c.WarehouseCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Hour)
            .ToList();

        var shopDays = cells
            .GroupBy(c => new { c.WarehouseCode, c.DocDate })
            .Select(g => new DesktopSalesReviewShopDayCell(g.Key.WarehouseCode, g.Key.DocDate, g.Sum(c => c.SalesCount), g.Sum(c => c.TotalAmount)))
            .OrderBy(c => c.WarehouseCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Date)
            .ToList();

        var items = management?.ByItem ?? [];
        var lineValue = items.Sum(i => i.NetAmount);
        var topItems = TopItems(items, lineValue);

        var summary = management?.Summary;
        var headline = new DesktopSalesReviewHeadline(
            analysis.SalesCount,
            analysis.TotalAmount,
            analysis.NetAmount,
            analysis.VatAmount,
            analysis.AverageSale,
            analysis.QuantitySold,
            analysis.DistinctItems,
            analysis.DaysTraded,
            cells.Sum(c => c.ShortTendered),
            analysis.PreviousSalesCount,
            analysis.PreviousTotalAmount,
            Average(analysis.PreviousTotalAmount, analysis.PreviousSalesCount),
            Change(analysis.TotalAmount, analysis.PreviousTotalAmount),
            analysis.PreviousSalesCount == 0 ? null : Round((analysis.SalesCount - analysis.PreviousSalesCount) * PreciseAverage(analysis.PreviousTotalAmount, analysis.PreviousSalesCount)),
            analysis.PreviousSalesCount == 0 ? null : Round(analysis.SalesCount * (PreciseAverage(analysis.TotalAmount, analysis.SalesCount) - PreciseAverage(analysis.PreviousTotalAmount, analysis.PreviousSalesCount))),
            Percent(analysis.VatAmount, analysis.NetAmount, 2),
            summary?.GrossProfit,
            summary?.MarginPercent,
            summary?.CostedNetAmount ?? 0m)
        {
            CreditedAmount = analysis.CreditedAmount,
            CreditedSalesCount = analysis.CreditedSalesCount,
            FullyCreditedSalesCount = analysis.FullyCreditedSalesCount
        };

        return new DesktopSalesReviewCurrency(
            currency,
            headline,
            analysis.ByDay,
            byHour,
            analysis.ByPaymentMethod,
            management?.ByChannel ?? [],
            shops,
            shopHours,
            shopDays,
            topItems,
            items.Count,
            lineValue - topItems.Sum(i => i.NetAmount),
            PriceSpreads(items, matrix, shops),
            LargeSales(largest, shops, credits, walkInPartners))
        {
            ByPartner = management?.ByPartner ?? []
        };
    }

    private static DesktopSalesReviewShopRow Shop(
        string warehouse,
        List<Cell> cells,
        List<ManagementItemDepotCell> matrix,
        ManagementBreakdownRow? depot,
        IReadOnlyDictionary<string, DateTime> firstSales,
        Window window,
        decimal currencyTotal)
    {
        var count = cells.Sum(c => c.SalesCount);
        var total = cells.Sum(c => c.TotalAmount);
        var vat = cells.Sum(c => c.VatAmount);
        var net = total - vat;
        var daysTraded = cells.Select(c => c.DocDate).Distinct().Count();
        var cash = cells.Where(c => c.PaymentMethod == TenderTypes.ReportingName(TenderTypes.Cash)).Sum(c => c.TotalAmount);
        var items = matrix.Where(m => string.Equals(m.WarehouseCode, warehouse, StringComparison.OrdinalIgnoreCase)).ToList();
        var quantity = items.Sum(m => m.Quantity);
        var first = firstSales.TryGetValue(warehouse, out var date) ? date : (DateTime?)null;

        var channel = cells
            .GroupBy(c => c.SourceSystem)
            .OrderByDescending(g => g.Sum(c => c.SalesCount))
            .Select(g => SourceLabel(g.Key))
            .FirstOrDefault() ?? NotRecorded;

        return new DesktopSalesReviewShopRow(
            warehouse,
            depot?.Label ?? (warehouse.Length == 0 ? NotRecorded : warehouse),
            depot?.Hint,
            channel,
            cells.Select(c => c.CreatedBy).Where(id => id.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            first,
            first is { } started && started >= window.From && started <= window.To,
            daysTraded,
            count,
            total,
            net,
            vat,
            quantity,
            items.Count,
            Share(total, currencyTotal),
            Average(total, count),
            daysTraded == 0 ? 0 : Round(total / daysTraded),
            count == 0 ? 0 : Math.Round(quantity / count, 1, MidpointRounding.AwayFromZero),
            PerUnit(items.Sum(m => m.NetAmount), quantity),
            cells.Sum(c => c.ShortTendered),
            cash,
            Percent(total - cash, total, 1),
            Percent(vat, net, 2),
            depot?.PreviousTotalAmount ?? 0m,
            depot?.ChangePercent,
            depot?.GrossProfit,
            depot?.MarginPercent)
        {
            CreditedAmount = depot?.CreditedAmount ?? 0m
        };
    }

    private static List<DesktopSalesReviewItemRow> TopItems(List<ManagementItemRow> items, decimal lineValue)
    {
        var cumulative = 0m;
        return items
            .OrderByDescending(i => i.NetAmount)
            .ThenBy(i => i.ItemCode, StringComparer.OrdinalIgnoreCase)
            .Take(TopItemCount)
            .Select(i =>
            {
                cumulative += i.NetAmount;
                var cumulativeShare = Percent(cumulative, lineValue, 1);
                return new DesktopSalesReviewItemRow(
                    i.ItemCode,
                    i.ItemDescription,
                    i.Quantity,
                    i.NetAmount,
                    i.SalesCount,
                    i.ShareOfNetPercent,
                    cumulativeShare,
                    cumulativeShare <= 80m ? "A" : cumulativeShare <= 95m ? "B" : "C",
                    i.UnitsPerSale,
                    i.AverageUnitPrice,
                    i.DiscountAmount,
                    i.ChangePercent,
                    i.GrossProfit,
                    i.MarginPercent)
                {
                    CreditedQuantity = i.CreditedQuantity,
                    CreditedNetAmount = i.CreditedNetAmount
                };
            })
            .ToList();
    }

    /// <summary>
    /// Items that sold for noticeably different prices at different shops, biggest money first.
    /// </summary>
    /// <remarks>
    /// The realised price — value over quantity — at each shop that sold enough of it to say, compared
    /// only with shops of the same channel: a vendor buys at a trade price by design, and setting that
    /// against a counter's retail price would bury the differences that are questions. A blended price
    /// can also hide a mix of full-price and discounted lines, which is why the review asks rather than
    /// calling it an error.
    /// </remarks>
    private static List<DesktopSalesReviewPriceSpread> PriceSpreads(
        List<ManagementItemRow> items, List<ManagementItemDepotCell> matrix, List<DesktopSalesReviewShopRow> shops)
    {
        var descriptions = items.ToDictionary(i => i.ItemCode, i => i.ItemDescription, StringComparer.OrdinalIgnoreCase);
        var channels = shops.ToDictionary(s => s.WarehouseCode, s => s.Channel, StringComparer.OrdinalIgnoreCase);

        return matrix
            .Where(m => m.Quantity >= PriceSpreadMinQuantity && m.NetAmount > 0 && m.WarehouseCode.Length > 0)
            .GroupBy(m => (Item: m.ItemCode.ToUpperInvariant(), Channel: channels.GetValueOrDefault(m.WarehouseCode, NotRecorded)))
            .Where(g => g.Count() >= 2)
            .Select(g =>
            {
                var priced = g.Select(m => (m.WarehouseCode, m.Quantity, Price: m.NetAmount / m.Quantity)).ToList();
                var low = priced.MinBy(p => p.Price);
                var high = priced.MaxBy(p => p.Price);
                var spread = Math.Round((high.Price - low.Price) / low.Price * 100m, 1, MidpointRounding.AwayFromZero);
                var itemCode = g.First().ItemCode;
                return new DesktopSalesReviewPriceSpread(
                    itemCode,
                    descriptions.GetValueOrDefault(itemCode),
                    priced.Count,
                    low.WarehouseCode,
                    Math.Round(low.Price, 4, MidpointRounding.AwayFromZero),
                    low.Quantity,
                    high.WarehouseCode,
                    Math.Round(high.Price, 4, MidpointRounding.AwayFromZero),
                    spread,
                    Round((high.Price - low.Price) * low.Quantity));
            })
            .Where(s => s.SpreadPercent >= PriceSpreadPercent)
            .OrderByDescending(s => s.UpliftAtHighPrice)
            .ThenBy(s => s.ItemCode, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<DesktopSalesReviewLargeSale> LargeSales(
        List<LargeCandidate> candidates,
        List<DesktopSalesReviewShopRow> shops,
        IReadOnlyDictionary<int, CreditedSale> credits,
        IReadOnlyDictionary<string, HashSet<string>> walkInPartners)
    {
        var averages = shops.ToDictionary(s => s.WarehouseCode, s => s.AverageSale, StringComparer.OrdinalIgnoreCase);

        return candidates
            .Select(c => (Sale: c, Average: averages.GetValueOrDefault(c.WarehouseCode)))
            .Where(x => x.Average > 0 && x.Sale.TotalAmount >= x.Average * LargeSaleFactor)
            .OrderByDescending(x => x.Sale.TotalAmount / x.Average)
            .Take(LargeSaleLimit)
            .Select(x => new DesktopSalesReviewLargeSale(
                x.Sale.Id,
                x.Sale.DocDate,
                x.Sale.WarehouseCode,
                x.Sale.PaymentMethod,
                x.Sale.CardCode is { } code && !(walkInPartners.GetValueOrDefault(x.Sale.WarehouseCode)?.Contains(code) ?? false)
                    ? code
                    : null,
                x.Sale.TotalAmount,
                x.Sale.Quantity,
                Math.Round(x.Sale.TotalAmount / x.Average, 1, MidpointRounding.AwayFromZero))
            {
                CreditedAmount = credits.GetValueOrDefault(x.Sale.Id)?.CreditedAmount ?? 0m,
                CreditNoteNumbers = credits.GetValueOrDefault(x.Sale.Id)?.CreditNoteNumbers ?? []
            })
            .ToList();
    }

    // ── Arithmetic ─────────────────────────────────────────────────────────────────────────────────

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static decimal PreciseAverage(decimal total, int count) => count == 0 ? 0 : total / count;

    private static decimal Percent(decimal part, decimal whole, int decimals) =>
        whole == 0 ? 0 : Math.Round(part / whole * 100m, decimals, MidpointRounding.AwayFromZero);

    /// <summary>The hour on the counter's clock for a UTC hour, through the named zone.</summary>
    private static int CatHour(int utcHour) =>
        AuditService.ToCAT(new DateTime(2026, 1, 1, utcHour, 0, 0, DateTimeKind.Utc)).Hour;

    private sealed record Cell(
        string Currency,
        string WarehouseCode,
        DateTime DocDate,
        string SourceSystem,
        string PaymentMethod,
        string CreatedBy,
        int SalesCount,
        decimal TotalAmount,
        decimal VatAmount,
        decimal ShortTendered);

    private sealed record HourCell(string Currency, string WarehouseCode, string SourceSystem, int Hour, int SalesCount, decimal TotalAmount);

    private sealed record LargeCandidate(
        int Id, string Currency, DateTime DocDate, string WarehouseCode, string PaymentMethod, string? CardCode, decimal TotalAmount, decimal Quantity);
}
