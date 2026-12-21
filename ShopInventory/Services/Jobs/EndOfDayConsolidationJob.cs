using System.Text;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Quartz;
using ShopInventory.Configuration;
using ShopInventory.Features.DesktopIntegration.Commands.ConsolidateDailySales;
using ShopInventory.Features.DesktopIntegration.Queries.GenerateEndOfDayReport;

namespace ShopInventory.Services;

/// <summary>
/// Runs end-of-day consolidation and emails the report. Exposed as a scoped service so it can be
/// invoked both by <see cref="EndOfDayConsolidationJob"/> (on the Quartz cron schedule) and
/// on demand from DesktopIntegrationController's "run now" endpoint.
/// </summary>
public class EndOfDayConsolidationService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<EndOfDayConsolidationService> _logger;
    private readonly DailyStockSettings _settings;

    public EndOfDayConsolidationService(
        IServiceProvider serviceProvider,
        IOptions<DailyStockSettings> settings,
        ILogger<EndOfDayConsolidationService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _settings = settings.Value;
    }

    public async Task RunConsolidationAndReportAsync(CancellationToken ct)
    {
        var today = DateTime.UtcNow.Date;
        _logger.LogInformation("Starting end-of-day consolidation for {Date}", today);

        using var scope = _serviceProvider.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        // Step 1: Consolidate sales
        var consolidationResult = await mediator.Send(
            new ConsolidateDailySalesCommand(today), ct);

        if (consolidationResult.IsError)
        {
            _logger.LogWarning("Consolidation returned errors: {Errors}",
                string.Join(", ", consolidationResult.Errors.Select(e => e.Description)));
        }
        else
        {
            var result = consolidationResult.Value;
            _logger.LogInformation(
                "Consolidation complete: {Total} sales processed, {Success} posted, {Failed} failed",
                result.TotalSalesProcessed, result.SuccessfulPostings, result.FailedPostings);
        }

        // Step 2: Generate report
        var reportResult = await mediator.Send(
            new GenerateEndOfDayReportQuery(today), ct);

        if (reportResult.IsError)
        {
            _logger.LogWarning("Report generation failed: {Errors}",
                string.Join(", ", reportResult.Errors.Select(e => e.Description)));
            return;
        }

        // Step 3: Email report
        await SendReportEmailAsync(scope.ServiceProvider, reportResult.Value, ct);
    }

    private async Task SendReportEmailAsync(
        IServiceProvider services, EndOfDayReportDto report, CancellationToken ct)
    {
        if (_settings.ReportRecipients.Count == 0)
        {
            _logger.LogWarning("No report recipients configured — skipping email");
            return;
        }

        var emailService = services.GetRequiredService<IEmailService>();
        var subject = $"End of Day Sales Report — {report.ReportDate:dd MMM yyyy}";
        var body = BuildReportHtml(report);

        foreach (var recipient in _settings.ReportRecipients)
        {
            try
            {
                await emailService.SendEmailAsync(recipient, subject, body, cancellationToken: ct);
                _logger.LogInformation("End-of-day report sent to {Recipient}", recipient);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send end-of-day report to {Recipient}", recipient);
            }
        }
    }

    internal static string BuildReportHtml(EndOfDayReportDto report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<html><body style='font-family: Arial, sans-serif;'>");
        sb.AppendLine($"<h2>End of Day Sales Report — {report.ReportDate:dd MMM yyyy}</h2>");
        sb.AppendLine($"<p>Generated: {report.GeneratedAt.AddHours(2):dd MMM yyyy HH:mm} CAT</p>");

        // Summary
        sb.AppendLine("<h3>Summary</h3>");
        sb.AppendLine("<table border='1' cellpadding='8' cellspacing='0' style='border-collapse: collapse;'>");
        sb.AppendLine("<tr><td><strong>Total Sales</strong></td><td>{0}</td></tr>".Replace("{0}", report.TotalSalesCount.ToString()));

        // The money a currency at a time: the tills sell in ZiG as well as USD, and one sum across the
        // two is no amount of anything. Each row is named with its currency even on a dollars-only day,
        // so a ZiG figure can never be read as dollars.
        foreach (var total in report.CurrencyTotals)
        {
            var currency = CurrencyLabel(total.Currency);
            var ofSales = report.CurrencyTotals.Count > 1 ? $" on {total.SalesCount} sale(s)" : "";
            sb.AppendLine($"<tr><td><strong>Total Amount {currency}</strong></td><td>{total.TotalSalesAmount:N2}{ofSales}</td></tr>");
            sb.AppendLine($"<tr><td><strong>Total VAT {currency}</strong></td><td>{total.TotalVatAmount:N2}</td></tr>");
            sb.AppendLine($"<tr><td><strong>Total Paid {currency}</strong></td><td>{total.TotalAmountPaid:N2}</td></tr>");

            // Stated only when something was credited: a day with no credits has nothing to correct.
            if (total.TotalCreditedAmount > 0)
            {
                sb.AppendLine($"<tr><td><strong>Credited {currency}</strong></td><td>{total.TotalCreditedAmount:N2} on {total.CreditedSalesCount} sale(s)</td></tr>");
                sb.AppendLine($"<tr><td><strong>Net of credits {currency}</strong></td><td>{total.TotalNetOfCredits:N2}</td></tr>");
            }

            // SAP's booked profit on what has been posted; a consolidated invoice posted a moment ago has
            // not been costed yet, so the line says how much of the currency's sales it covers.
            if (report.Margin is { Available: true })
            {
                sb.AppendLine($"<tr><td><strong>Gross profit {currency}</strong></td><td>{GrossProfitText(total.GrossProfit, total.MarginPercent)}"
                    + (total.GrossProfit is not null && total.CostedSalesCount < total.SalesCount
                        ? $" on {total.CostedSalesCount} of {total.SalesCount} sales"
                        : "")
                    + "</td></tr>");
            }
        }

        sb.AppendLine("<tr><td><strong>Posted Invoices</strong></td><td>{0}</td></tr>".Replace("{0}", report.PostedInvoiceCount.ToString()));
        sb.AppendLine("<tr><td><strong>Unposted Invoices</strong></td><td style='color: {1};'>{0}</td></tr>"
            .Replace("{0}", report.UnpostedInvoiceCount.ToString())
            .Replace("{1}", report.UnpostedInvoiceCount > 0 ? "red" : "green"));
        sb.AppendLine("</table>");

        // BP Summaries
        sb.AppendLine("<h3>Business Partner Summary</h3>");
        sb.AppendLine("<table border='1' cellpadding='8' cellspacing='0' style='border-collapse: collapse;'>");
        var costed = report.Margin is { Available: true };
        sb.AppendLine("<tr style='background: #f0f0f0;'><th>Customer</th><th>Sales</th><th>Currency</th><th>Amount</th><th>Credited</th><th>Net of credits</th>"
            + (costed ? "<th>Gross profit</th>" : "")
            + "<th>Paid</th><th>SAP Invoice</th><th>Payment</th></tr>");

        foreach (var bp in report.BusinessPartnerSummaries)
        {
            var invoiceInfo = bp.ConsolidatedInvoice?.SapDocNum?.ToString() ?? "<em>Not posted</em>";
            var paymentInfo = bp.IncomingPayment?.SapDocNum?.ToString() ?? "-";

            sb.AppendLine($"<tr><td>{bp.CardCode} — {bp.CardName}</td><td>{bp.SalesCount}</td><td>{CurrencyLabel(bp.Currency)}</td>"
                + $"<td>{bp.TotalAmount:N2}</td><td>{Credited(bp.CreditedAmount)}</td><td>{bp.NetOfCredits:N2}</td>"
                + (costed ? $"<td>{GrossProfitText(bp.GrossProfit, bp.MarginPercent)}</td>" : "")
                + $"<td>{bp.TotalPaid:N2}</td>"
                + $"<td>{invoiceInfo}</td><td>{paymentInfo}</td></tr>");
        }
        sb.AppendLine("</table>");

        // Unposted sales (highlighted)
        if (report.UnpostedSales.Count > 0)
        {
            sb.AppendLine("<h3 style='color: red;'>⚠ Unposted Sales</h3>");
            sb.AppendLine("<table border='1' cellpadding='8' cellspacing='0' style='border-collapse: collapse;'>");
            sb.AppendLine("<tr style='background: #ffe0e0;'><th>Reference</th><th>Customer</th><th>Currency</th><th>Amount</th><th>Fiscal Receipt</th><th>Status</th><th>Reason</th></tr>");

            foreach (var sale in report.UnpostedSales)
            {
                sb.AppendLine($"<tr><td>{sale.ExternalReferenceId}</td><td>{sale.CardCode} — {sale.CardName}</td>"
                    + $"<td>{CurrencyLabel(sale.Currency)}</td><td>{sale.Amount:N2}</td><td>{sale.FiscalReceiptNumber ?? "-"}</td>"
                    + $"<td>{sale.ConsolidationStatus}</td><td>{sale.Reason}</td></tr>");
            }
            sb.AppendLine("</table>");
        }

        // Individual sales detail per BP
        sb.AppendLine("<h3>Detailed Sales by Business Partner</h3>");
        foreach (var bp in report.BusinessPartnerSummaries)
        {
            // The currency in the heading: every amount in the table below is in it.
            sb.AppendLine($"<h4>{bp.CardCode} — {bp.CardName} ({CurrencyLabel(bp.Currency)})</h4>");
            sb.AppendLine("<table border='1' cellpadding='6' cellspacing='0' style='border-collapse: collapse; font-size: 0.9em;'>");
            sb.AppendLine("<tr style='background: #f8f8f8;'><th>Reference</th><th>Amount</th><th>VAT</th>"
                + (costed ? "<th>Gross profit</th>" : "")
                + "<th>Credited</th><th>Credit notes</th><th>Fiscal Receipt</th><th>Payment</th><th>Time</th></tr>");

            foreach (var sale in bp.IndividualSales)
            {
                sb.AppendLine($"<tr><td>{sale.ExternalReferenceId}</td><td>{sale.Amount:N2}</td>"
                    + $"<td>{sale.VatAmount:N2}</td>"
                    + (costed ? $"<td>{GrossProfitText(sale.GrossProfit, sale.MarginPercent)}</td>" : "")
                    + $"<td>{Credited(sale.CreditedAmount)}</td>"
                    + $"<td>{(sale.CreditNoteNumbers.Count == 0 ? "-" : string.Join(", ", sale.CreditNoteNumbers))}</td>"
                    + $"<td>{sale.FiscalReceiptNumber ?? "-"}</td>"
                    + $"<td>{PaymentText(sale)}</td>"
                    + $"<td>{sale.CreatedAt.AddHours(2):HH:mm}</td></tr>");
            }
            sb.AppendLine("</table>");
        }

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    /// <summary>
    /// SAP's booked gross profit as the email writes it: "12.34 (24.1%)", a loss in red with a minus, and
    /// "not in SAP yet" for sales with nothing costed.
    /// </summary>
    private static string GrossProfitText(decimal? grossProfit, decimal? marginPercent)
    {
        if (grossProfit is not { } profit)
        {
            return "<em>not in SAP yet</em>";
        }

        var text = profit.ToString("N2") + (marginPercent is { } margin ? $" ({margin:0.0}%)" : "");
        return profit < 0 ? $"<span style='color: #b42318;'>{text} loss</span>" : text;
    }

    /// <summary>
    /// A currency as the email writes it: "ZiG" for the till's ZiG, however it was keyed; anything else as
    /// given, and "-" for none.
    /// </summary>
    private static string CurrencyLabel(string? currency) =>
        string.IsNullOrWhiteSpace(currency)
            ? "-"
            : currency.Trim().ToUpperInvariant() is "ZIG" or "ZWG" ? "ZiG" : currency.Trim();

    /// <summary>A credited amount, or a dash where nothing was: a column of zeros hides the one that is not.</summary>
    private static string Credited(decimal amount) => amount > 0 ? amount.ToString("N2") : "-";

    /// <summary>
    /// How a sale was paid: "Cash: 20.00", what was handed over; or each payment of a split sale with its
    /// amount, "Cash 20.00 + Ecocash 14.50".
    /// </summary>
    private static string PaymentText(IndividualSaleDto sale) =>
        sale.Payments.Count > 1
            ? string.Join(" + ", sale.Payments.Select(payment => $"{payment.PaymentMethod} {payment.Amount:N2}"))
            : $"{sale.PaymentMethod}: {sale.AmountPaid:N2}";
}

/// <summary>
/// Quartz job that triggers <see cref="EndOfDayConsolidationService"/> on the configured CAT cron
/// schedule (DailyStock:EndOfDayTimeCAT, gated by DailyStock:EnableAutoConsolidation).
/// </summary>
[DisallowConcurrentExecution]
public sealed class EndOfDayConsolidationJob : IJob
{
    private readonly EndOfDayConsolidationService _consolidationService;

    public EndOfDayConsolidationJob(EndOfDayConsolidationService consolidationService)
    {
        _consolidationService = consolidationService;
    }

    public Task Execute(IJobExecutionContext context)
    {
        return _consolidationService.RunConsolidationAndReportAsync(context.CancellationToken);
    }
}
