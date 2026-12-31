using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using ShopInventory.Web.Common;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;

namespace ShopInventory.Tests;

/// <summary>
/// The day's payments on the admin, cashier and manager dashboards. Customers pay in dollars and in ZiG, and the pages
/// used to add the two together and print the sum as "USD".
/// </summary>
[Collection(nameof(SharedFigures))]
public sealed class PaymentTotalsByCurrencyTests : IDisposable
{
    public PaymentTotalsByCurrencyTests() => SharedFigures.ResetForTests();

    public void Dispose() => SharedFigures.ResetForTests();

    // ── The figure the three pages share ────────────────────────────────────

    [Fact]
    public async Task A_day_is_totalled_in_each_currency_dollars_first()
    {
        var (count, totals) = await ReadDayAsync(Pay(30_000m, "ZiG"), Pay(1000m, "USD"), Pay(500m, "ZiG"), Pay(250m, "USD"));

        Assert.Equal(4, count);
        Assert.Equal([("USD", 1250m), ("ZIG", 30_500m)], totals);
    }

    [Fact]
    public async Task Every_spelling_of_ZiG_is_one_currency_and_a_blank_one_is_dollars()
    {
        var (_, totals) = await ReadDayAsync(
            Pay(1m, "ZiG"), Pay(2m, "ZIG"), Pay(4m, "ZWG"), Pay(10m, null), Pay(20m, " "), Pay(40m, "##"), Pay(80m, "USD"));

        Assert.Equal([("USD", 150m), ("ZIG", 7m)], totals);
    }

    /// <summary>The API sends this when SAP turns out to have stated a ZiG payment's means in dollars.</summary>
    [Fact]
    public async Task A_payment_counts_for_its_amount_in_its_own_currency()
    {
        var (_, totals) = await ReadDayAsync(Pay(37m, "ZiG", inOwnCurrency: 1000m), Pay(500m, "ZiG"), Pay(20m, "USD"));

        Assert.Equal([("USD", 20m), ("ZIG", 1500m)], totals);
    }

    [Fact]
    public async Task Twenty_dashboards_opening_at_once_read_the_payments_once()
    {
        var calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var payments = StubProxy.For<IPaymentService>((_, _) => ReadAsync());

        var views = Enumerable.Range(0, 20)
            .Select(_ => DashboardFigures.GetPaymentDayTotalsAsync(payments, DateTime.Today))
            .ToList();
        gate.SetResult();
        var figures = await Task.WhenAll(views);

        Assert.Equal(1, calls);
        Assert.All(figures, figure => Assert.Equal([("USD", 5m), ("ZIG", 9m)], figure.Totals));

        async Task<IncomingPaymentDateResponse?> ReadAsync()
        {
            Interlocked.Increment(ref calls);
            await gate.Task;
            return new() { Payments = [Pay(9m, "ZiG"), Pay(5m, "USD")] };
        }
    }

    [Fact]
    public async Task A_day_with_no_payments_reads_as_no_dollars()
    {
        var (count, totals) = await ReadDayAsync();

        Assert.Equal(0, count);
        Assert.Equal(["USD 0.00"], DashboardFigures.MoneyLines(totals));
    }

    // ── What each page prints ───────────────────────────────────────────────

    public static TheoryData<string> Pages => [nameof(AdminDashboard), nameof(CashierDashboard), nameof(ManagerDashboard)];

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task Each_currency_has_a_line_of_its_own(string page)
    {
        var html = await OpenAsync(page, Pay(30_500m, "ZiG"), Pay(1200m, "USD"), Pay(34.5m, null));

        Assert.Equal(["USD 1,234.50", "ZiG 30,500.00"], PaymentLines(html));
        // 1,234.50 + 30,500 is no amount of anything.
        Assert.DoesNotContain("31,734.50", html);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task A_day_with_one_currency_has_one_line(string page)
    {
        Assert.Equal(["USD 1,200.00"], PaymentLines(await OpenAsync(page, Pay(1000m, "USD"), Pay(200m, "USD"))));

        SharedFigures.ResetForTests();
        Assert.Equal(["ZiG 500.00"], PaymentLines(await OpenAsync(page, Pay(500m, "ZiG"))));

        SharedFigures.ResetForTests();
        Assert.Equal(["USD 0.00"], PaymentLines(await OpenAsync(page)));
    }

    /// <summary>SAP states every invoice's total in dollars, a ZiG one's included, so that figure is one amount.</summary>
    [Theory]
    [MemberData(nameof(Pages))]
    public async Task The_invoices_beside_them_are_still_one_amount_in_dollars(string page)
    {
        var html = await OpenAsync(page, Pay(500m, "ZiG"));

        Assert.Equal(["USD 137.00"], MoneyLines(Card(html, "Invoices(?: raised)?")));
    }

    // ── The pages ───────────────────────────────────────────────────────────

    private static IncomingPaymentDto Pay(decimal docTotal, string? currency, decimal? inOwnCurrency = null) => new()
    {
        DocCurrency = currency, DocTotal = docTotal, DocTotalInDocumentCurrency = inOwnCurrency
    };

    private static Task<(int Count, IReadOnlyList<(string Currency, decimal Total)> Totals)> ReadDayAsync(params IncomingPaymentDto[] payments) =>
        DashboardFigures.GetPaymentDayTotalsAsync(Payments(payments), DateTime.Today);

    private static IPaymentService Payments(IncomingPaymentDto[] payments) => StubProxy.For<IPaymentService>((method, args) =>
        method.Name == nameof(IPaymentService.GetPaymentsByDateAsync)
            ? Task.FromResult<IncomingPaymentDateResponse?>(new() { Payments = (DateTime)args![0]! == DateTime.Today ? [.. payments] : [] })
            : Silence(method));

    private static Task<string> OpenAsync(string page, params IncomingPaymentDto[] payments) => page switch
    {
        nameof(AdminDashboard) => OpenAsync<AdminDashboard>("Admin", payments),
        nameof(CashierDashboard) => OpenAsync<CashierDashboard>("Cashier", payments),
        _ => OpenAsync<ManagerDashboard>("Manager", payments)
    };

    private static async Task<string> OpenAsync<TPage>(string role, IncomingPaymentDto[] payments) where TPage : IComponent
    {
        await using var page = await Host<TPage>.OpenAsync(role, services =>
        {
            services.AddSingleton<PageLifetime>();
            services.AddSingleton(Payments(payments));
            services.AddSingleton(StubProxy.For<IInvoiceService>((method, _) => method.Name == nameof(IInvoiceService.GetInvoicesByDateRangeAsync)
                ? Task.FromResult<InvoiceDateResponse?>(new() { TotalCount = 2, Invoices = [new() { DocTotal = 100m }, new() { DocTotal = 37m, DocCurrency = "ZiG" }] })
                : Silence(method)));
            services.AddSingleton(Silent<ISalesOrderService>());
            services.AddSingleton(Silent<ICreditNoteService>());
            services.AddSingleton(Silent<IAuditService>());
            services.AddSingleton(Silent<ISystemHealthService>());
            services.AddSingleton(Silent<IExceptionCenterService>());
            services.AddSingleton(Silent<IInventoryTransferService>());
            services.AddSingleton(Silent<IUserManagementService>());
            services.AddSingleton(Silent<IPurchaseOrderService>());
            services.AddSingleton(Silent<IPurchaseRequestService>());
            services.AddSingleton(Silent<IGoodsReceiptPurchaseOrderService>());
            services.AddSingleton(Silent<IPurchaseInvoiceService>());
        });
        return page.Html;
    }

    /// <summary>A service that answers every read with nothing, as one that is down does.</summary>
    private static T Silent<T>() where T : class => StubProxy.For<T>((method, _) => Silence(method));

    private static object Silence(MethodInfo method)
    {
        if (!method.ReturnType.IsGenericType) return Task.CompletedTask;

        var answer = method.ReturnType.GetGenericArguments()[0];
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(answer)
            .Invoke(null, [answer.IsValueType ? Activator.CreateInstance(answer) : null])!;
    }

    private static List<string> PaymentLines(string html) => MoneyLines(Card(html, "Payments(?: received)?"));

    /// <summary>The card headed with this, on either kind of page.</summary>
    private static string Card(string html, string label) =>
        Assert.Single(
            Regex.Matches(html, "<article class=\"dsh-stat.*?</article>|<a class=\"opd-fig\".*?</a>", RegexOptions.Singleline)
                .Select(match => match.Value),
            card => Regex.IsMatch(card, $"<span(?: class=\"opd-fig-label\")?>{label}</span>"));

    private static List<string> MoneyLines(string card) =>
        card.Contains("opd-fig-money")
            ? Texts(card, "opd-fig-money")
            : card.Contains("opd-fig-amount")
                ? Texts(card, "opd-fig-amount").Select(line => Regex.Replace(line, " (?:received|total)$", string.Empty)).ToList()
                : Regex.Matches(card, "<strong>((?:USD|ZiG) [^<]*)</strong>").Select(match => match.Groups[1].Value).ToList();

    private static List<string> Texts(string html, string classes) =>
        Regex.Matches(html, $"<(\\w+) class=\"{classes}\"[^>]*>(.*?)</\\1>", RegexOptions.Singleline)
            .Select(match => Regex.Replace(match.Groups[2].Value, "<[^>]+>", string.Empty).Trim())
            .ToList();
}
