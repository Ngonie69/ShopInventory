using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Common;
using ShopInventory.Web.Components.Pages.CustomerPortal;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;

namespace ShopInventory.Tests;

/// <summary>
/// What the customer portal's home page says a customer owes. Everything unpaid counts, however old it is; only
/// the payments received and the month's billing are figures for a period. Dollars and ZiG are never added
/// together, here or on the invoices and payments pages.
/// </summary>
public sealed class CustomerDashboardTotalsTests
{
    /// <summary>
    /// The page used to pass the open invoices through the 31 days it reads payments for, so the ones owed the
    /// longest were the ones it left out.
    /// </summary>
    [Fact]
    public async Task An_unpaid_invoice_60_days_old_is_owed_and_overdue()
    {
        var summary = await SummaryAsync([Unpaid(1, daysOld: 60, 700m), Unpaid(2, daysOld: 3, 50m)]);

        Assert.Equal(2, summary.OpenInvoicesCount);
        Assert.Equal([("USD", 750m)], summary.TotalOutstanding);
        Assert.Equal(1, summary.OverdueInvoicesCount);
        Assert.Equal([("USD", 700m)], summary.OverdueAmount);
        Assert.Equal(60 - Terms, summary.OldestOverdueDays);
        Assert.Equal([1, 2], summary.OpenInvoices.Select(i => i.DocNum));
        Assert.Equal([1, 2], summary.RecentInvoices.Select(i => i.DocNum));
    }

    [Fact]
    public async Task Aging_adds_up_to_everything_outstanding()
    {
        var summary = await SummaryAsync(
            [Unpaid(1, daysOld: 200, 400m), Unpaid(2, daysOld: 60, 700m), Unpaid(3, daysOld: 40, 30m), Unpaid(4, daysOld: 3, 50m)]);

        var aging = Assert.Single(summary.Aging).Owed;
        Assert.Equal(50m, aging.Current);
        Assert.Equal(30m, aging.Days1To30);
        Assert.Equal(700m, aging.Days31To60);
        Assert.Equal(400m, aging.Over90Days);
        Assert.Equal([("USD", aging.Total)], summary.TotalOutstanding);
    }

    /// <summary>An old invoice is still owed, but it was not billed this month.</summary>
    [Fact]
    public async Task The_months_billing_leaves_out_invoices_from_before_it()
    {
        var today = IAuditService.ToCAT(DateTime.UtcNow).Date;
        var summary = await SummaryAsync([Unpaid(1, daysOld: 60, 700m), Unpaid(2, daysOld: 0, 50m)]);

        Assert.Equal(today.ToString("MMM yyyy"), summary.BilledMonth);
        Assert.Equal([("USD", 50m)], summary.Billed);
    }

    [Fact]
    public async Task Payments_received_are_still_the_last_31_days()
    {
        var asked = new List<string>();
        var summary = await SummaryAsync(
            [Unpaid(1, daysOld: 60, 700m)],
            [Paid(1, daysAgo: 40, 500m), Paid(2, daysAgo: 5, 20m)],
            asked);

        Assert.Equal([("USD", 20m)], summary.PaymentsReceived);
        Assert.Equal([2], summary.RecentPayments.Select(p => p.DocNum));
        var from = IAuditService.ToCAT(DateTime.UtcNow).AddDays(-31);
        Assert.Contains($"fromDate={from:yyyy-MM-dd}", Assert.Single(asked));
    }

    // ── A customer with a USD account and a ZiG one ─────────────────────────

    [Fact]
    public async Task Dollars_and_ZiG_are_totalled_apart()
    {
        var summary = await TwoCurrencySummaryAsync();

        Assert.Equal([("USD", 1240m), ("ZIG", 229_672.44m)], summary.TotalOutstanding);
        Assert.Equal([("USD", 1200m), ("ZIG", 229_172.44m)], summary.OverdueAmount);
        Assert.Equal([("USD", 40m), ("ZIG", 500m)], summary.Billed);
        Assert.Equal([("USD", 300m), ("ZIG", 5000m)], summary.PaymentsReceived);
        Assert.Equal((5000m, "ZiG"), (summary.LastPaymentAmount, summary.LastPaymentCurrency));

        Assert.Equal([("USD", 1240m), ("ZIG", 229_672.44m)], summary.Aging.Select(a => (a.Currency, a.Owed.Total)));
        Assert.Equal([1200m, 229_172.44m], summary.Aging.Select(a => a.Owed.Days31To60));

        Assert.Equal([("USD", 1240m)], summary.AccountBreakdown.Single(a => a.CardCode == Code).TotalOutstanding);
        Assert.Equal([("ZIG", 229_672.44m)], summary.AccountBreakdown.Single(a => a.CardCode == ZigCode).TotalOutstanding);
    }

    /// <summary>
    /// SAP's plain totals are dollars on every invoice, and that is what an API not yet updated sends. They are
    /// then dollars owed, not a small amount of ZiG.
    /// </summary>
    [Fact]
    public async Task A_ZiG_invoice_whose_amounts_came_in_dollars_is_counted_in_dollars()
    {
        var invoice = Unpaid(1, daysOld: 3, 7639.08m);
        invoice.DocCurrency = "ZiG";

        var summary = await SummaryAsync([invoice, Unpaid(2, daysOld: 3, 100m)]);

        Assert.Equal([("USD", 7739.08m)], summary.TotalOutstanding);
    }

    [Fact]
    public async Task The_home_page_gives_each_currency_a_line()
    {
        var summary = await TwoCurrencySummaryAsync();
        await using var page = await Host<CustomerDashboard>.OpenAsync("Customer", services => AddPortal(services, summary));

        Assert.Equal(["$1,240.00", "ZiG 229,672.44"], Figure(page.Html, "Total outstanding"));
        Assert.Equal(["$1,200.00", "ZiG 229,172.44"], Figure(page.Html, "Overdue amount"));
        Assert.Equal(["ZiG 5,000.00"], Figure(page.Html, "Last payment"));
        Assert.Contains("$1,200.00 and ZiG\u00A0229,172.44", page.Html);
        Assert.Equal(2, page.Html.Split("class=\"cpd-aging-bar\"").Length - 1);
        // The balance is SAP's, in dollars whatever the account trades in.
        Assert.Equal(["$9,000.00"], Figure(page.Html, "Account balance"));
        Assert.Contains(", in US dollars", page.Html);
        Assert.DoesNotContain("$229,", page.Html);
        Assert.DoesNotContain("230,912.44", page.Html);
    }

    [Fact]
    public async Task A_customer_with_one_currency_sees_one_figure()
    {
        var summary = await SummaryAsync([Unpaid(1, daysOld: 60, 700m)]);
        await using var page = await Host<CustomerDashboard>.OpenAsync("Customer", services => AddPortal(services, summary));

        Assert.Equal(["$700.00"], Figure(page.Html, "Total outstanding"));
        Assert.DoesNotContain("cpd-money", page.Html);
        Assert.DoesNotContain("in US dollars", page.Html);
        Assert.Single(page.Html.Split("class=\"cpd-aging-bar\"")[1..]);
    }

    [Fact]
    public async Task The_invoices_page_gives_each_currency_a_line()
    {
        var summary = await TwoCurrencySummaryAsync();
        await using var page = await Host<CustomerInvoices>.OpenAsync("Customer", services =>
        {
            AddPortal(services, summary);
            services.AddSupplyValueFromQueryProvider();
        });
        var html = await page.PressAsync("ChoosePreset", "all");

        Assert.Equal(["$1,240.00", "ZiG 229,672.44"], Figure(html, "Outstanding"));
        Assert.Equal(["$1,200.00", "ZiG 229,172.44"], Figure(html, "Overdue"));
        Assert.Equal(2, html.Split("class=\"cpd-aging-bar\"").Length - 1);
        // One total row, a line for each currency in it.
        Assert.Equal(["$1,240.00", "ZiG 229,672.44"], Amounts(html.Split("<tfoot>")[1].Split("</td>")[1]));
        Assert.DoesNotContain("$229,", html);
        Assert.DoesNotContain("230,912.44", html);
    }

    [Fact]
    public async Task The_payments_page_gives_each_currency_a_line()
    {
        var summary = await TwoCurrencySummaryAsync();
        await using var page = await Host<CustomerPayments>.OpenAsync("Customer", services => AddPortal(services, summary));
        page.Set("fromDate", DateTime.Today.AddDays(-31));
        page.Set("toDate", DateTime.Today);
        var html = await page.PressAsync("LoadPayments");

        Assert.Equal(["$300.00", "ZiG 5,000.00"], Figure(html, "Received"));
        Assert.Equal(["$150.00", "ZiG 5,000.00"], Figure(html, "Average payment"));
        Assert.Contains("Largest $200.00 and ZiG\u00A05,000.00", html);
        Assert.Equal(["ZiG 5,000.00"], Figure(html, "Latest payment"));
        Assert.DoesNotContain("$5,", html);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private const string ZigCode = "CUS001Z";

    /// <summary>USD 1,240.00 and ZiG 229,672.44 owed; USD 300.00 and ZiG 5,000.00 paid.</summary>
    private static Task<CustomerDashboardSummary> TwoCurrencySummaryAsync()
    {
        InvoiceDto Zig(InvoiceDto invoice)
        {
            (invoice.CardCode, invoice.DocCurrency, invoice.AmountsCurrency) = (ZigCode, "ZiG", "ZiG");
            return invoice;
        }

        // As a payment comes when SAP states its means in dollars: the API says what that is in ZiG.
        var paidInZig = Paid(3, daysAgo: 1, 166.67m);
        (paidInZig.CardCode, paidInZig.DocCurrency, paidInZig.DocTotalInDocumentCurrency) = (ZigCode, "ZiG", 5000m);

        return SummaryAsync(
            [
                Unpaid(1, daysOld: 60, 1200m), Unpaid(2, daysOld: 0, 40m),
                Zig(Unpaid(3, daysOld: 60, 229_172.44m)), Zig(Unpaid(4, daysOld: 0, 500m))
            ],
            [Paid(1, daysAgo: 5, 100m), Paid(2, daysAgo: 4, 200m), paidInZig],
            linked:
            [
                new() { CardCode = Code, CardName = "Shop", AccountType = "Main", Currency = "USD" },
                new() { CardCode = ZigCode, CardName = "Shop ZiG", AccountType = "Main", Currency = "ZiG" }
            ]);
    }

    /// <summary>The amounts a labelled figure states, one for each line of it.</summary>
    private static string[] Figure(string html, string label)
    {
        var after = html.Split($"<span class=\"cpd-kpi-label\">{label}</span>")[1];
        return Amounts(after.Split("cpd-kpi-sub")[0]);
    }

    private static string[] Amounts(string html) =>
        Regex.Matches(html, @"(\$|ZiG )[\d,]+\.\d\d").Select(match => match.Value).ToArray();

    private static void AddPortal(IServiceCollection services, CustomerDashboardSummary summary)
    {
        services.AddSingleton(StubProxy.For<ICustomerPortalSessionService>((method, _) => method.Name switch
        {
            nameof(ICustomerPortalSessionService.GetCurrentSessionAsync) => Task.FromResult<CustomerPortalSession?>(
                new CustomerPortalSession(summary.Customer, summary.Customer.LinkedAccounts, [Code, ZigCode])),
            nameof(ICustomerPortalSessionService.CanAccessCardCode) => true,
            _ => null
        }));
        services.AddSingleton(StubProxy.For<ICustomerStatementService>((method, _) => method.Name switch
        {
            nameof(ICustomerStatementService.GetDashboardSummaryAsync) => Task.FromResult(summary),
            nameof(ICustomerStatementService.GetOpenInvoicesAsync) => Task.FromResult(summary.OpenInvoices),
            nameof(ICustomerStatementService.GetPaymentHistoryAsync) => Task.FromResult(summary.RecentPayments),
            _ => null
        }));
        services.AddSingleton(StubProxy.Unused<IInvoiceService>());
        services.AddSingleton(new HttpClient());
    }

    private const string Code = "CUS001";

    /// <summary>Days from an invoice's date to its due date.</summary>
    private const int Terms = 14;

    private static InvoiceDto Unpaid(int number, int daysOld, decimal amount) => new()
    {
        DocEntry = number + 5000,
        DocNum = number,
        CardCode = Code,
        DocDate = IAuditService.ToCAT(DateTime.UtcNow).AddDays(-daysOld).ToString("yyyy-MM-dd"),
        DocDueDate = DateTime.Today.AddDays(Terms - daysOld).ToString("yyyy-MM-dd"),
        DocStatus = "O",
        DocCurrency = "USD",
        DocTotal = amount
    };

    private static IncomingPaymentDto Paid(int number, int daysAgo, decimal amount) => new()
    {
        DocEntry = number + 9000,
        DocNum = number,
        CardCode = Code,
        DocDate = IAuditService.ToCAT(DateTime.UtcNow).AddDays(-daysAgo).ToString("yyyy-MM-dd"),
        DocCurrency = "USD",
        CashSum = amount,
        DocTotal = amount
    };

    private static Task<CustomerDashboardSummary> SummaryAsync(
        List<InvoiceDto> invoices, List<IncomingPaymentDto>? payments = null, List<string>? paymentReads = null,
        List<LinkedAccountInfo>? linked = null)
    {
        var service = new CustomerStatementService(
            new HttpClient(new Payments(payments ?? [], paymentReads ?? [])) { BaseAddress = new Uri("http://localhost/") },
            StubProxy.For<IBusinessPartnerService>((_, _) =>
                Task.FromResult<BusinessPartnerDto?>(new BusinessPartnerDto { CardCode = Code, CardName = "Shop", Balance = 4500m })),
            StubProxy.For<IInvoiceService>((_, _) =>
                Task.FromResult<InvoiceDateResponse?>(new InvoiceDateResponse { Invoices = invoices })),
            StubProxy.For<ICustomerLinkedAccountService>((method, _) =>
                method.Name == nameof(ICustomerLinkedAccountService.GetAccountStructureAsync)
                    ? Task.FromResult(linked is null ? "Single" : "Multi")
                    : Task.FromResult(linked ?? [])),
            StubProxy.Unused<ISalesOrderService>(),
            StubProxy.Unused<ICreditNoteService>(),
            NullLogger<CustomerStatementService>.Instance);

        return service.GetDashboardSummaryAsync(Code);
    }

    /// <summary>Answers the payment read with all of the account's, as if the dates it was asked for made no difference.</summary>
    private sealed class Payments(List<IncomingPaymentDto> payments, List<string> asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            asked.Add(request.RequestUri!.Query);
            var account = request.RequestUri.Segments[^1];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new IncomingPaymentDateResponse { Payments = payments.Where(p => p.CardCode == account).ToList() })
            });
        }
    }
}
