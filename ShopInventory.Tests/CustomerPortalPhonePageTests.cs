using System.Net;
using System.Net.Http.Json;
using System.Reflection;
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
/// What the customer portal does on a phone that it does not do on a desktop: the home page chooses which open
/// invoices it lists, each row opens its invoice by a link, and the period fields fold once a list is up.
/// </summary>
public sealed class CustomerPortalPhonePageTests
{
    // ── Home: which of the open invoices are listed ─────────────────────────

    /// <summary>A desktop has no buttons to change the list, so what it opens with is all it ever shows.</summary>
    [Fact]
    public async Task The_home_page_opens_on_the_first_five_open_invoices()
    {
        await using var page = await OpenHomeAsync(Open(101, -9), Open(102, -8), Open(103, -7), Open(104, -6), Open(105, -5), Open(106, 40));

        Assert.Equal([101, 102, 103, 104, 105], Listed(page.Html));
        Assert.Contains("Showing 5 of 6. See all invoices", page.Html);
        Assert.Contains("/customer-portal/invoices?show=open", page.Html);
    }

    /// <summary>Review is pressed because something is overdue, and that need not be among the first five.</summary>
    [Fact]
    public async Task Review_lists_every_overdue_invoice_longest_first()
    {
        await using var page = await OpenHomeAsync(
            Open(101, -9), Open(102, 3), Open(103, 0), Open(104, -6), Open(105, -5), Open(106, 40), Open(107, 12));

        var html = await ShowAsync(page, "Overdue");

        Assert.Equal([106, 107, 102], Listed(html));
        Assert.Contains("/customer-portal/invoices?show=overdue", html);
        Assert.DoesNotContain("Showing 5 of", html);
    }

    /// <summary>An invoice that falls due today is not late yet.</summary>
    [Fact]
    public async Task Not_yet_due_lists_the_rest()
    {
        await using var page = await OpenHomeAsync(Open(101, -9), Open(102, 3), Open(103, 0));

        var html = await ShowAsync(page, "NotDue");

        Assert.Equal([101, 103], Listed(html));
        Assert.Contains("/customer-portal/invoices?show=notdue", html);
    }

    [Theory]
    [InlineData("Overdue", -4, "Nothing is overdue")]
    [InlineData("NotDue", 4, "Every open invoice is overdue")]
    public async Task An_empty_list_says_which_list_is_empty(string list, int daysOver, string says)
    {
        await using var page = await OpenHomeAsync(Open(101, daysOver));

        var html = await ShowAsync(page, list);

        Assert.Contains(says, html);
        Assert.DoesNotContain("No open invoices", html);
    }

    [Fact]
    public async Task A_customer_who_owes_nothing_is_offered_no_lists()
    {
        await using var page = await OpenHomeAsync();

        Assert.Contains("No open invoices", page.Html);
        Assert.DoesNotContain("cpd-chip", page.Html);
        Assert.DoesNotContain("See all invoices", page.Html);
    }

    // ── Invoices: opened from a link on the home page ───────────────────────

    /// <summary>The page reads SAP, so without a link that names a list it waits to be told which period.</summary>
    [Fact]
    public async Task Invoices_reads_nothing_until_a_period_is_chosen()
    {
        var reads = new Reads(Open(201, 5));
        await using var page = await OpenInvoicesAsync("", reads);

        Assert.Equal(0, reads.Lists);
        Assert.DoesNotContain("cpi-card-num", page.Html);
    }

    [Theory]
    [InlineData("?show=overdue", new[] { 201 })]
    [InlineData("?show=notdue", new[] { 202, 203 })]
    [InlineData("?show=open", new[] { 201, 202, 203 })]
    [InlineData("?show=anything-else", new[] { 201, 202, 203 })]
    public async Task A_link_that_names_a_list_opens_it(string query, int[] numbers)
    {
        var reads = new Reads(Open(201, 5), Open(202, -5), Open(203, 0));
        await using var page = await OpenInvoicesAsync(query, reads);

        Assert.Equal(1, reads.Lists);
        Assert.Equal(numbers, Cards(page.Html).Order());
        Assert.False((bool)page.Get("showInvoiceModal")!);
    }

    [Fact]
    public async Task A_link_that_names_an_invoice_opens_that_invoice()
    {
        var reads = new Reads(Open(201, 5), Open(202, -5));
        await using var page = await OpenInvoicesAsync("?invoice=202", reads);

        Assert.True((bool)page.Get("showInvoiceModal")!);
        Assert.Equal(202, ((CustomerInvoiceSummary)page.Get("selectedInvoiceSummary")!).DocNum);
        Assert.Equal([EntryOf(202)], reads.Opened);
    }

    /// <summary>
    /// The number comes from the address bar, so it can be anyone's. It is only looked up in the customer's own open
    /// invoices, and nothing is asked of SAP for one that is not there.
    /// </summary>
    [Fact]
    public async Task A_link_that_names_someone_elses_invoice_opens_nothing()
    {
        var reads = new Reads(Open(201, 5));
        await using var page = await OpenInvoicesAsync("?invoice=999", reads);

        Assert.False((bool)page.Get("showInvoiceModal")!);
        Assert.Empty(reads.Opened);
        Assert.Contains("Invoice 999 is not among your open invoices.", page.Html);
        Assert.Equal([201], Cards(page.Html));
    }

    // ── The period folds once its list is up ────────────────────────────────

    [Fact]
    public async Task The_period_folds_when_its_list_loads_and_opens_until_the_next_load()
    {
        await using var page = await Host<CustomerPayments>.OpenAsync("Customer", services => AddPortal(services, new Reads()));
        Assert.DoesNotContain("is-folded", page.Html);
        Assert.DoesNotContain("cpd-fold", page.Html);

        page.Set("fromDate", (DateTime?)new DateTime(2026, 10, 1));
        page.Set("toDate", (DateTime?)new DateTime(2026, 12, 30));
        var html = await page.PressAsync("LoadPayments");
        Assert.Contains("cpd-panel is-folded", html);
        Assert.Contains("Oct 01, 2026", html[html.IndexOf("cpd-fold-what", StringComparison.Ordinal)..][..60]);

        page.Set("editPeriod", true);
        html = await page.DrawAsync();
        Assert.DoesNotContain("is-folded", html);
        Assert.DoesNotContain("cpd-fold", html);

        Assert.Contains("cpd-panel is-folded", await page.PressAsync("LoadPayments"));
    }

    // ── The figures behind the home page's lists ────────────────────────────

    /// <summary>The buttons count what the figures above them count, from the one read the page already made.</summary>
    [Fact]
    public async Task The_dashboard_hands_over_every_open_invoice_it_counted()
    {
        var today = IAuditService.ToCAT(DateTime.UtcNow).Date;
        var asked = 0;
        var invoices = Enumerable.Range(1, 8).Select(n => new InvoiceDto
        {
            DocEntry = n,
            DocNum = 300 + n,
            CardCode = Code,
            DocDate = today.AddDays(-n).ToString("yyyy-MM-dd"),
            DocDueDate = today.AddDays(3 - n).ToString("yyyy-MM-dd"),
            DocTotal = 10 * n
        }).ToList();
        var service = new CustomerStatementService(
            new HttpClient(new Answers(new IncomingPaymentDateResponse())) { BaseAddress = new Uri("http://localhost/") },
            StubProxy.For<IBusinessPartnerService>((_, _) => Task.FromResult<BusinessPartnerDto?>(new BusinessPartnerDto { CardCode = Code, CardName = "Shop" })),
            StubProxy.For<IInvoiceService>((method, _) =>
            {
                Assert.Equal(nameof(IInvoiceService.GetOpenInvoicesByCustomersAsync), method.Name);
                asked++;
                return Task.FromResult<InvoiceDateResponse?>(new InvoiceDateResponse { Invoices = invoices });
            }),
            StubProxy.For<ICustomerLinkedAccountService>((_, _) => Task.FromResult("Single")),
            StubProxy.Unused<ISalesOrderService>(),
            StubProxy.Unused<ICreditNoteService>(),
            NullLogger<CustomerStatementService>.Instance);

        var summary = await service.GetDashboardSummaryAsync(Code);

        Assert.Equal(1, asked);
        Assert.Equal(8, summary.OpenInvoicesCount);
        Assert.Equal(8, summary.OpenInvoices.Count);
        Assert.Equal(summary.RecentInvoices, summary.OpenInvoices.Take(5));
        Assert.Equal(summary.OverdueInvoicesCount, summary.OpenInvoices.Count(i => i.DaysOverdue > 0));
        Assert.Equal([("USD", summary.OpenInvoices.Sum(i => i.Balance))], summary.TotalOutstanding);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private const string Code = "CUS001";

    private static int EntryOf(int number) => number + 5000;

    private static CustomerInvoiceSummary Open(int number, int daysOver) => new()
    {
        DocEntry = EntryOf(number),
        DocNum = number,
        CardCode = Code,
        DocDate = DateTime.Today.AddDays(-daysOver - 14),
        DueDate = DateTime.Today.AddDays(-daysOver),
        DocTotal = 50,
        Balance = 50,
        DaysOverdue = daysOver
    };

    /// <summary>The invoices the home page's rows link to, in the order they are listed.</summary>
    private static int[] Listed(string html) => Numbers(html, "/customer-portal/invoices?invoice=");

    /// <summary>The invoices on the invoices page's phone cards.</summary>
    private static int[] Cards(string html) => Numbers(html, "<span class=\"cpi-card-num\">");

    private static int[] Numbers(string html, string after) => html.Split(after)[1..]
        .Select(rest => int.Parse(string.Concat(rest.TakeWhile(char.IsAsciiDigit)))).ToArray();

    private static Task<string> ShowAsync(Host<CustomerDashboard> page, string list)
    {
        var lists = typeof(CustomerDashboard).GetNestedType("InvoiceList", BindingFlags.NonPublic)!;
        return page.PressAsync("ShowInvoices", Enum.Parse(lists, list));
    }

    private static Task<Host<CustomerDashboard>> OpenHomeAsync(params CustomerInvoiceSummary[] open) =>
        Host<CustomerDashboard>.OpenAsync("Customer", services => AddPortal(services, new Reads(open)));

    private static Task<Host<CustomerInvoices>> OpenInvoicesAsync(string query, Reads reads) =>
        Host<CustomerInvoices>.OpenAsync("Customer", services =>
        {
            AddPortal(services, reads);
            services.AddSingleton<NavigationManager>(new At("http://localhost/customer-portal/invoices" + query));
            services.AddSupplyValueFromQueryProvider();
        });

    private static void AddPortal(IServiceCollection services, Reads reads)
    {
        var customer = new CustomerInfo { CardCode = Code, CardName = "Shop" };
        services.AddSingleton(StubProxy.For<ICustomerPortalSessionService>((method, _) => method.Name switch
        {
            nameof(ICustomerPortalSessionService.GetCurrentSessionAsync) =>
                Task.FromResult<CustomerPortalSession?>(new CustomerPortalSession(customer, [], [Code])),
            nameof(ICustomerPortalSessionService.CanAccessCardCode) => true,
            _ => null
        }));
        services.AddSingleton(StubProxy.For<ICustomerStatementService>((method, _) =>
        {
            switch (method.Name)
            {
                case nameof(ICustomerStatementService.GetDashboardSummaryAsync):
                    return Task.FromResult(new CustomerDashboardSummary
                    {
                        Customer = customer,
                        OpenInvoicesCount = reads.Open.Count,
                        OverdueInvoicesCount = reads.Open.Count(i => i.DaysOverdue > 0),
                        OverdueAmount = PortalMoney.Totals(reads.Open.Where(i => i.DaysOverdue > 0), i => i.Balance),
                        RecentInvoices = reads.Open.Take(5).ToList(),
                        OpenInvoices = reads.Open
                    });
                case nameof(ICustomerStatementService.GetOpenInvoicesAsync):
                    reads.Lists++;
                    return Task.FromResult(reads.Open);
                case nameof(ICustomerStatementService.GetPaymentHistoryAsync):
                    return Task.FromResult(new List<CustomerPaymentSummary>());
                default:
                    return null;
            }
        }));
        services.AddSingleton(StubProxy.For<IInvoiceService>((method, args) =>
        {
            if (method.Name != nameof(IInvoiceService.GetInvoiceByDocEntryAsync)) return null;
            reads.Opened.Add((int)args![0]!);
            return Task.FromResult<InvoiceDto?>(new InvoiceDto { DocEntry = (int)args[0]! });
        }));
        services.AddSingleton(new HttpClient(new Answers(new DocumentAttachmentListResponse())) { BaseAddress = new Uri("http://localhost/") });
    }

    /// <summary>The customer's open invoices, and what the page asked for.</summary>
    private sealed class Reads(params CustomerInvoiceSummary[] open)
    {
        public List<CustomerInvoiceSummary> Open { get; } = [.. open];
        public int Lists { get; set; }
        public List<int> Opened { get; } = [];
    }

    private sealed class At : NavigationManager
    {
        public At(string address) => Initialize("http://localhost/", address);
    }

    private sealed class Answers(object body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType()) });
    }
}
