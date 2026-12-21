using System.Globalization;
using ShopInventory.Features.DesktopIntegration.Queries.GetManagementSalesReport;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSales;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.DesktopIntegration.Queries.GenerateEndOfDayReport;

/// <summary>
/// The day's cash reconciliation: what was sold, what was taken, and which of it has reached SAP.
/// </summary>
/// <remarks>
/// Every figure on it is a sum over <c>DesktopSales</c>, so the set of rows it reads <i>is</i> the report.
/// It reads the counters' sales — shop tills, vending and the legacy desktop app — and deliberately
/// leaves out both sources a van handset writes. See the filter below.
/// <para>
/// A sale the office has credited back is still a sale of the day: it stays in every count and total at
/// what it was rung up for, and what was credited is stated beside it, with the net. A credit is taken
/// off the day of the sale it reverses, whenever it was raised — see <see cref="CreditedSales"/>.
/// </para>
/// </remarks>
public sealed class GenerateEndOfDayReportHandler(
    ApplicationDbContext context,
    IAuditService auditService,
    ISaleInvoiceCostReader? costReader = null,
    ILogger<GenerateEndOfDayReportHandler>? logger = null
) : IRequestHandler<GenerateEndOfDayReportQuery, ErrorOr<EndOfDayReportDto>>
{
    /// <summary>
    /// Builds the report, and records that the day's takings were read.
    /// </summary>
    /// <remarks>
    /// The other desktop read the blanket filter leaves to its handler. It is a whole-business
    /// reconciliation rather than one shop's, which is why the endpoint carries a role gate — and why
    /// reading it is worth a row.
    /// </remarks>
    public async Task<ErrorOr<EndOfDayReportDto>> Handle(
        GenerateEndOfDayReportQuery query,
        CancellationToken cancellationToken)
    {
        var reportDate = query.ReportDate?.Date ?? DateTime.UtcNow.Date;

        var outcome = await BuildAsync(reportDate, cancellationToken);

        await auditService.LogAsync(
            AuditActions.ViewDesktopEndOfDayReport,
            nameof(DesktopSaleEntity),
            reportDate.ToString("yyyy-MM-dd"),
            outcome.IsError
                ? $"Refused the end-of-day report for {reportDate:yyyy-MM-dd}."
                : $"Read the end-of-day report for {reportDate:yyyy-MM-dd}: "
                    + $"{outcome.Value.TotalSalesCount} sale(s), {AuditMoney(outcome.Value)}.",
            !outcome.IsError,
            outcome.IsError ? outcome.FirstError.Description : null);

        return outcome;
    }

    /// <summary>
    /// The day's takings for the audit row, a currency at a time: "USD 100.00 incl. 13.42 VAT; ZIG 3000.00
    /// incl. 402.60 VAT". One sum across currencies would be no amount of anything.
    /// </summary>
    internal static string AuditMoney(EndOfDayReportDto report) =>
        string.Join("; ", report.CurrencyTotals.Select(total =>
            string.Create(CultureInfo.InvariantCulture,
                $"{total.Currency} {total.TotalSalesAmount:0.00} incl. {total.TotalVatAmount:0.00} VAT")));

    private async Task<ErrorOr<EndOfDayReportDto>> BuildAsync(
        DateTime reportDate,
        CancellationToken cancellationToken)
    {

        // Stated rather than assumed, because this handler had no source filter at all and so silently
        // absorbed a new source the day one was added.
        //
        // An online van sale's row on this table is not a sale — it is a carrier for the ZIMRA receipt the
        // handset signed, written under its own source precisely so that nothing counting money reads it.
        // The sale itself is already here twice over: as the confirmed StockReservation the van reports
        // count, and as the SAP invoice that reservation posted inside the request. Counting the carrier
        // as well adds a sale that was never in this report, inflates TotalSalesAmount and TotalVatAmount
        // by money already counted elsewhere, and lists the row under UnpostedSales' opposite — a
        // Consolidated row for an invoice this report played no part in posting.
        //
        // The money is the sharper half. See SaleSourceSystems.VanSalesOnline for the general rule.
        //
        // A van's offline upload is a real sale, and is left out for a different reason: this is the
        // counters' day, the one /desktop-sales heads its list with, and that list no longer carries the
        // vans. Their day is read whole, online sales included, from the van sales pages.
        var daySales = context.DesktopSales
            .AsNoTracking()
            .Where(s => s.DocDate == reportDate)
            .AtCounters();

        var allSales = await daySales
            .Include(s => s.Consolidation)
            .Include(s => s.Payments)
            .OrderBy(s => s.CardCode)
            .ThenBy(s => s.CreatedAt)
            .ToListAsync(cancellationToken);

        if (allSales.Count == 0)
            return Errors.DesktopSales.ReportNotFound(reportDate);

        var consolidations = await context.SaleConsolidations
            .AsNoTracking()
            .Where(c => c.ConsolidationDate == reportDate)
            .ToDictionaryAsync(c => c.CardCode, cancellationToken);

        var credits = (await CreditedSales.InAsync(context, daySales, cancellationToken))
            .ToDictionary(credit => credit.SaleId);

        // SAP's booked gross profit on the day's posted sales: each by its own invoice, and a business
        // partner's consolidated day by that invoice. An invoice posted moments ago is not copied yet.
        ManagementSalesRollup.MarginBook margin = ManagementSalesRollup.MarginBook.Empty;
        ManagementMarginStatus marginStatus = new(false, "Gross profit is unavailable: this server has no SAP cost reader.");
        if (costReader is not null)
        {
            (margin, marginStatus) = await ManagementSalesRollup.MarginAsync(
                daySales, null, costReader,
                (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                cancellationToken,
                Queries.GetDesktopSalesAnalysis.GetDesktopSalesAnalysisHandler.MarginDeadline);
        }

        // A consolidated invoice's cost is the whole partner's day, so its sales count as costed with it.
        (ManagementSalesRollup.SalesMargin? Margin, int Sales) CostOf(IEnumerable<DesktopSaleEntity> sales)
        {
            var list = sales.ToList();
            var invoices = list.Select(s => s.SapDocEntry)
                .Concat(list.Where(s => s.SapDocEntry == null).Select(s => s.Consolidation?.SapDocEntry))
                .ToList();
            var costed = margin.ForInvoices(invoices);
            var costedSales = list.Count(s =>
                (s.SapDocEntry is { } own && margin.ForInvoices([own]) is not null)
                || (s.SapDocEntry == null && s.Consolidation?.SapDocEntry is { } day && margin.ForInvoices([day]) is not null));
            return (costed, costedSales);
        }

        // The tills sell in ZiG as well as USD, and a till spells ZiG as it was sent. Every sum of money
        // below is taken inside one currency, keyed the way the management reports key it.
        static string CurrencyOf(DesktopSaleEntity sale) => ManagementSalesRollup.CurrencyKey(sale.Currency);

        // The top-level sums are every currency added together. They stay for older readers and say so
        // on the DTO; nothing should show them as money.
        var report = new EndOfDayReportDto
        {
            ReportDate = reportDate,
            GeneratedAt = DateTime.UtcNow,
            TotalSalesCount = allSales.Count,
            TotalSalesAmount = allSales.Sum(s => s.TotalAmount),
            TotalVatAmount = allSales.Sum(s => s.VatAmount),
            TotalAmountPaid = allSales.Sum(s => s.AmountPaid),
            TotalCreditedAmount = credits.Values.Sum(credit => credit.CreditedAmount),
            CreditedSalesCount = credits.Count,
            FullyCreditedSalesCount = credits.Values.Count(credit => credit.IsFullyCredited),
            Margin = marginStatus
        };

        var (dayMargin, dayCosted) = CostOf(allSales);
        report.GrossProfit = dayMargin?.GrossProfit;
        report.CostedNetAmount = dayMargin?.Revenue;
        report.CostedSalesCount = dayCosted;

        // The day's money, one currency at a time. A sale's gross profit is its own invoice's, so a
        // currency's is only its own sales' invoices. A consolidated invoice is raised per customer in
        // the currency of that customer's sales, so it falls in one currency too.
        report.CurrencyTotals = ManagementSalesRollup.InCurrencyOrder(
                allSales.GroupBy(CurrencyOf).Select(group =>
                {
                    var sales = group.ToList();
                    var credited = sales
                        .Select(s => credits.GetValueOrDefault(s.Id))
                        .OfType<CreditedSale>()
                        .ToList();
                    var (currencyMargin, currencyCosted) = CostOf(sales);

                    return new EndOfDayCurrencyTotalDto
                    {
                        Currency = group.Key,
                        SalesCount = sales.Count,
                        TotalSalesAmount = sales.Sum(s => s.TotalAmount),
                        TotalVatAmount = sales.Sum(s => s.VatAmount),
                        TotalAmountPaid = sales.Sum(s => s.AmountPaid),
                        TotalCreditedAmount = credited.Sum(credit => credit.CreditedAmount),
                        CreditedSalesCount = credited.Count,
                        FullyCreditedSalesCount = credited.Count(credit => credit.IsFullyCredited),
                        GrossProfit = currencyMargin?.GrossProfit,
                        CostedNetAmount = currencyMargin?.Revenue,
                        CostedSalesCount = currencyCosted
                    };
                }),
                total => total.Currency)
            .ToList();

        // One row per customer and currency. A ZiG till sale goes to the shop's ZiG account, so a
        // customer is nearly always in one currency; one that is not gets a row for each rather than a
        // row that adds the two together.
        var groups = allSales.GroupBy(s => (s.CardCode, Currency: CurrencyOf(s)));

        foreach (var group in groups)
        {
            var cardCode = group.Key.CardCode;
            var sales = group.ToList();
            consolidations.TryGetValue(cardCode, out var consolidation);

            var bpSummary = new BPSummaryDto
            {
                CardCode = cardCode,
                CardName = sales.First().CardName,
                Currency = group.Key.Currency,
                SalesCount = sales.Count,
                TotalAmount = sales.Sum(s => s.TotalAmount),
                TotalVat = sales.Sum(s => s.VatAmount),
                TotalPaid = sales.Sum(s => s.AmountPaid),
                CreditedAmount = sales.Sum(s => credits.GetValueOrDefault(s.Id)?.CreditedAmount ?? 0m),
                IndividualSales = sales.Select(s => new IndividualSaleDto
                {
                    GrossProfit = margin.ForInvoices([s.SapDocEntry])?.GrossProfit,
                    CostedNetAmount = margin.ForInvoices([s.SapDocEntry])?.Revenue,
                    CostedSalesCount = margin.ForInvoices([s.SapDocEntry]) is null ? 0 : 1,
                    SaleId = s.Id,
                    ExternalReferenceId = s.ExternalReferenceId,
                    Currency = group.Key.Currency,
                    Amount = s.TotalAmount,
                    VatAmount = s.VatAmount,
                    FiscalReceiptNumber = s.FiscalReceiptNumber,
                    FiscalizationStatus = s.FiscalizationStatus.ToString(),
                    PaymentMethod = s.PaymentMethod,
                    AmountPaid = s.AmountPaid,
                    Payments = SalePayments.Of(s)
                        .Select(p => new DesktopSalePaymentDto(p.Tender, p.Reference, p.Amount, p.Tendered))
                        .ToList(),
                    CreatedAt = s.CreatedAt,
                    CreditedAmount = credits.GetValueOrDefault(s.Id)?.CreditedAmount ?? 0m,
                    CreditNoteNumbers = credits.GetValueOrDefault(s.Id)?.CreditNoteNumbers.ToList() ?? []
                }).ToList()
            };

            if (consolidation != null)
            {
                bpSummary.ConsolidatedInvoice = new ConsolidatedInvoiceDto
                {
                    SapDocEntry = consolidation.SapDocEntry,
                    SapDocNum = consolidation.SapDocNum,
                    PostedAt = consolidation.PostedAt,
                    Status = consolidation.Status.ToString()
                };

                if (consolidation.PaymentSapDocNum.HasValue)
                {
                    bpSummary.IncomingPayment = new ConsolidatedPaymentDto
                    {
                        SapDocNum = consolidation.PaymentSapDocNum,
                        SapDocEntry = consolidation.PaymentSapDocEntry,
                        Amount = sales.Sum(s => s.AmountPaid),
                        Status = consolidation.PaymentStatus
                    };
                }
            }

            var (partnerMargin, partnerCosted) = CostOf(sales);
            bpSummary.GrossProfit = partnerMargin?.GrossProfit;
            bpSummary.CostedNetAmount = partnerMargin?.Revenue;
            bpSummary.CostedSalesCount = partnerCosted;

            report.BusinessPartnerSummaries.Add(bpSummary);
        }

        // Identify unposted sales
        var unposted = allSales
            .Where(s => s.ConsolidationStatus != DesktopSaleConsolidationStatus.Consolidated)
            .ToList();

        report.UnpostedSales = unposted.Select(s =>
        {
            var reason = s.ConsolidationStatus switch
            {
                DesktopSaleConsolidationStatus.Pending => "Not yet consolidated",
                DesktopSaleConsolidationStatus.Failed => s.Consolidation?.LastError ?? "SAP posting failed",
                DesktopSaleConsolidationStatus.Excluded => "Excluded from consolidation",
                _ => "Unknown"
            };

            return new UnpostedSaleDto
            {
                SaleId = s.Id,
                ExternalReferenceId = s.ExternalReferenceId,
                CardCode = s.CardCode,
                CardName = s.CardName,
                Currency = CurrencyOf(s),
                Amount = s.TotalAmount,
                FiscalReceiptNumber = s.FiscalReceiptNumber,
                ConsolidationStatus = s.ConsolidationStatus.ToString(),
                Reason = reason
            };
        }).ToList();

        // Customers, not rows: a customer split across two currencies still has one consolidated invoice.
        report.PostedInvoiceCount = report.BusinessPartnerSummaries
            .Where(bp => bp.ConsolidatedInvoice?.SapDocNum != null)
            .Select(bp => bp.CardCode)
            .Distinct(StringComparer.Ordinal)
            .Count();
        report.UnpostedInvoiceCount = report.UnpostedSales.Count;

        return report;
    }
}
