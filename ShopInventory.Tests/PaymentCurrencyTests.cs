using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Common;
using ShopInventory.Web.Components.Dashboard;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;

namespace ShopInventory.Tests;

/// <summary>
/// The money on the payments page and in the cashier dashboard's two lists. Customers pay in dollars and in ZiG; the
/// page used to add the two together, and a dollar amount could be printed as ZiG.
/// </summary>
public sealed class PaymentCurrencyTests : IDisposable
{
    /// <summary>A ZiG payment whose means SAP stated in dollars, so the API sent its ZiG total beside them.</summary>
    private static IncomingPaymentDto ZigStatedInDollars(int docEntry = 3) => new()
    {
        DocEntry = docEntry, DocNum = docEntry, DocDate = "2026-12-31", CardCode = "ZIG001", CardName = "Mbare Stores", DocCurrency = "ZiG",
        TransferSum = 92.40m, DocTotal = 92.40m, DocTotalInDocumentCurrency = 2772m,
        PaymentInvoices = [new() { LineNum = 0, DocEntry = 71, SumApplied = 92.40m, SumAppliedFC = 2772m, InvoiceType = "it_Invoice" }]
    };

    private static IncomingPaymentDto Cash(int docEntry, decimal amount, string? currency, decimal? inOwnCurrency = null) => new()
    {
        DocEntry = docEntry, DocNum = docEntry, DocDate = "2026-12-31", CardCode = $"C{docEntry}", CardName = $"Customer {docEntry}",
        DocCurrency = currency, CashSum = amount, DocTotal = amount, DocTotalInDocumentCurrency = inOwnCurrency
    };

    private static IncomingPaymentDto[] Mixed() =>
        [Cash(1, 30_000m, "ZiG", 30_000m), Cash(2, 1200m, "USD"), ZigStatedInDollars(), Cash(4, 34.50m, null), Cash(5, 500m, "ZWG", 500m)];

    // ── /payments ───────────────────────────────────────────────────────────

    [Fact]
    public async Task The_total_is_a_line_for_each_currency_dollars_first()
    {
        await using var page = await OpenPaymentsAsync(Mixed());

        Assert.Equal(["USD 1,234.50", "ZiG 33,272.00"], Texts(page.Html, "pyx-stat-value is-money"));
    }

    [Fact]
    public async Task Nothing_loaded_is_no_dollars()
    {
        await using var page = await OpenPaymentsAsync();

        Assert.Equal(["USD 0.00"], Texts(page.Html, "pyx-stat-value is-money"));
    }

    [Fact]
    public async Task Each_row_says_the_currency_of_its_total_and_of_what_was_tendered()
    {
        await using var page = await OpenPaymentsAsync(Mixed());

        Assert.Equal(
            ["ZiG 30,000.00", "USD 1,200.00", "ZiG 2,772.00", "USD 34.50", "ZiG 500.00"],
            Texts(page.Html, "pyx-num nmb-figure"));
        Assert.Equal(
            ["ZiG 30,000.00", "USD 1,200.00", "USD 92.40", "USD 34.50", "ZiG 500.00"],
            Texts(page.Html, "pyx-tender"));
    }

    [Fact]
    public async Task A_payment_is_found_by_the_total_the_row_shows()
    {
        await using var page = await OpenPaymentsAsync(Mixed());
        page.Set("_searchString", "2,772");

        Assert.Equal(["ZiG 2,772.00"], Texts(await page.DrawAsync(), "pyx-num nmb-figure"));
    }

    [Fact]
    public async Task The_details_say_the_currency_of_every_amount()
    {
        await using var page = await OpenPaymentsAsync(Mixed());

        var drawer = Drawer(await page.PressAsync("ViewPayment", ZigStatedInDollars()));

        Assert.Equal(["ZiG 2,772.00"], Texts(drawer, "nmb-lead-total"));
        Assert.Equal(["ZiG 2,772.00"], Texts(drawer, "pyx-total-value"));
        Assert.Equal(["USD 0.00", "USD 92.40", "USD 0.00", "USD 0.00"], Texts(drawer, "pyx-split-value"));
        Assert.Equal(["ZiG 2,772.00"], Texts(drawer, "pyx-num nmb-figure"));
    }

    [Fact]
    public async Task The_details_of_a_payment_with_no_currency_are_in_dollars()
    {
        await using var page = await OpenPaymentsAsync(Mixed());
        var payment = Cash(4, 34.50m, " ");
        payment.PaymentInvoices = [new() { DocEntry = 9, SumApplied = 34.50m }];

        var drawer = Drawer(await page.PressAsync("ViewPayment", payment));

        Assert.Equal(["USD 34.50"], Texts(drawer, "pyx-total-value"));
        Assert.Equal(["USD 34.50", "USD 0.00", "USD 0.00", "USD 0.00"], Texts(drawer, "pyx-split-value"));
        Assert.Equal(["USD 34.50"], Texts(drawer, "pyx-num nmb-figure"));
        Assert.Contains("USD", Texts(drawer, "pyx-dd"));
    }

    /// <summary>SAP always gives what an invoice was paid in dollars, and in ZiG only on some reads.</summary>
    [Fact]
    public void An_applied_amount_with_no_ZiG_figure_is_the_dollar_one()
    {
        var payment = Cash(1, 2772m, "ZiG", 2772m);

        Assert.Equal("USD 92.40", PaymentMoney.AppliedText(payment, new() { SumApplied = 92.40m }));
        Assert.Equal("ZiG 2,772.00", PaymentMoney.AppliedText(payment, new() { SumApplied = 92.40m, SumAppliedFC = 2772m }));
        Assert.Equal("USD 92.40", PaymentMoney.AppliedText(Cash(2, 92.40m, "USD"), new() { SumApplied = 92.40m, SumAppliedFC = 2772m }));
    }

    // ── The cashier's recent invoices and payments ──────────────────────────

    [Fact]
    public async Task Recent_payments_say_the_currency_of_their_total()
    {
        var html = await ListAsync(ActivityTable.ActivityKind.Payments, nameof(ActivityTable.Payments), Mixed());

        Assert.Equal(
            ["ZiG 30,000.00", "USD 1,200.00", "ZiG 2,772.00", "USD 34.50", "ZiG 500.00"],
            Texts(html, "dsh-money nmb-figure"));
    }

    /// <summary>The list read states a ZiG invoice in dollars, and says nothing about it: see InvoiceReadCurrencyTests.</summary>
    [Fact]
    public async Task Recent_invoices_say_the_currency_of_their_amounts_and_not_the_invoices_own()
    {
        var html = await ListAsync(ActivityTable.ActivityKind.Invoices, nameof(ActivityTable.Invoices), new InvoiceDto[]
        {
            new() { DocNum = 1, DocCurrency = "ZiG", DocTotal = 92.40m },
            new() { DocNum = 2, DocCurrency = "USD", DocTotal = 50m },
            new() { DocNum = 3, DocTotal = 7m },
            new() { DocNum = 4, DocCurrency = "ZiG", AmountsCurrency = "ZiG", DocTotal = 2772m }
        });

        Assert.Equal(["USD 92.40", "USD 50.00", "USD 7.00", "ZiG 2,772.00"], Texts(html, "dsh-money nmb-figure"));
    }

    // ── The cached payments both of them read ───────────────────────────────

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"payment-currency-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_path); } catch (IOException) { }
    }

    [Fact]
    public async Task The_cache_keeps_the_total_in_the_payments_own_currency()
    {
        var cache = await CacheAsync(ZigStatedInDollars(), Cash(2, 1200m, "USD"));
        Assert.True(await cache.SyncPaymentsAsync());

        var read = (await cache.GetCachedPaymentsAsync(1, 20))!.Payments!;

        Assert.Equal(["ZiG 2,772.00", "USD 1,200.00"], read.Select(PaymentMoney.TotalText));
        Assert.Equal([2772m, null], read.Select(payment => payment.DocTotalInDocumentCurrency));
        Assert.Equal("USD 92.40", PaymentMoney.MeansText(read[0], read[0].TransferSum));
    }

    /// <summary>
    /// A row cached before the column existed reads as it did, and gets its total from the next refresh, which reads
    /// only the newest page.
    /// </summary>
    [Fact]
    public async Task A_row_cached_before_the_column_existed_still_reads_and_is_filled_by_the_next_refresh()
    {
        var cache = await CacheAsync(ZigStatedInDollars(), Cash(2, 1200m, "USD"));
        await using (var context = new WebAppDbContext(Options))
        {
            context.CachedIncomingPayments.AddRange(Before(3, "ZiG", 92.40m), Before(2, "USD", 1200m), Before(1, null, 10m));
            context.CacheSyncInfo.AddRange(Synced("IncomingPayments"), Synced(CacheRefresh.WatermarkKey("IncomingPayments")));
            await context.SaveChangesAsync();
        }

        Assert.Equal(["ZiG 92.40", "USD 1,200.00", "USD 10.00"], await TotalsAsync());

        Assert.True(await cache.SyncPaymentsAsync());

        Assert.Equal(["ZiG 2,772.00", "USD 1,200.00", "USD 10.00"], await TotalsAsync());

        async Task<IEnumerable<string>> TotalsAsync() =>
            (await cache.GetCachedPaymentsAsync(1, 20))!.Payments!.Select(PaymentMoney.TotalText).ToList();

        static CachedIncomingPayment Before(int docEntry, string? currency, decimal total) => new()
        {
            DocEntry = docEntry, DocNum = docEntry, DocDate = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            DocCurrency = currency, TransferSum = total, DocTotal = total
        };

        static CacheSyncInfo Synced(string key) => new() { CacheKey = key, ItemCount = 3, LastSyncedAt = DateTime.UtcNow, SyncSuccessful = true };
    }

    // ── Hosting ─────────────────────────────────────────────────────────────

    private DbContextOptions<WebAppDbContext> Options => new DbContextOptionsBuilder<WebAppDbContext>()
        .UseSqlite($"Data Source={_path};Pooling=False;Default Timeout=30")
        .Options;

    private async Task<IncomingPaymentCacheService> CacheAsync(params IncomingPaymentDto[] api)
    {
        await using var context = new WebAppDbContext(Options);
        await context.Database.EnsureCreatedAsync();
        return new(
            new Contexts(Options),
            new HttpClient(new Api(api)) { BaseAddress = new Uri("http://localhost/") },
            NullLogger<IncomingPaymentCacheService>.Instance);
    }

    private sealed class Contexts(DbContextOptions<WebAppDbContext> options) : IDbContextFactory<WebAppDbContext>
    {
        public WebAppDbContext CreateDbContext() => new(options);
    }

    private sealed class Api(IncomingPaymentDto[] payments) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new IncomingPaymentListResponse { Page = 1, PageSize = 100, Count = payments.Length, Payments = [.. payments] })
            });
    }

    private static Task<Host<Payments>> OpenPaymentsAsync(params IncomingPaymentDto[] payments) =>
        Host<Payments>.OpenAsync("Cashier", services =>
        {
            services.AddSingleton<PageLifetime>();
            services.AddSingleton(StubProxy.For<IPaymentService>((method, _) => method.Name == nameof(IPaymentService.GetPaymentsAsync)
                ? Task.FromResult<IncomingPaymentListResponse?>(new() { Payments = [.. payments] })
                : null));
            services.AddSingleton(StubProxy.For<IAppSettingsProvider>((method, _) => method.Name == "get_PageSize" ? 20 : null));
            services.AddSingleton(StubProxy.For<IAuditService>((_, _) => Task.CompletedTask));
        });

    private static async Task<string> ListAsync(ActivityTable.ActivityKind kind, string rowsName, object rows)
    {
        await using var list = await Host<ActivityTable>.OpenAsync("Cashier", _ => { }, new()
        {
            [nameof(ActivityTable.Title)] = "Recent",
            [nameof(ActivityTable.ViewAllHref)] = "/all",
            [nameof(ActivityTable.Kind)] = kind,
            [rowsName] = rows
        });
        return list.Html;
    }

    private static string Drawer(string html) => html[html.IndexOf("<aside", StringComparison.Ordinal)..];

    private static List<string> Texts(string html, string classes) =>
        Regex.Matches(html, $"<(\\w+) class=\"{classes}\"[^>]*>(.*?)</\\1>", RegexOptions.Singleline)
            .Select(match => Regex.Replace(match.Groups[2].Value, "<[^>]+>", string.Empty).Trim())
            .ToList();
}
