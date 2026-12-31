using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;

namespace ShopInventory.Tests;

/// <summary>
/// The money on the sales rep's home dashboard. An order's total is in the order's own currency, and the page used to
/// add dollars and ZiG together and print the sum with a dollar sign.
/// </summary>
public sealed class SalesRepDashboardCurrencyTests
{
    [Fact]
    public async Task Each_currency_has_its_own_order_value()
    {
        var html = await ReadAsync(Mixed());

        Assert.Equal(["USD 1.5k", "ZiG 229.7k"], OrderValues(html));
        // 1,500 + 229,672 is no amount of anything, and nothing here is only a "$".
        Assert.DoesNotContain("231.2k", html);
        Assert.DoesNotContain("$", html);
    }

    [Fact]
    public async Task Both_spellings_of_ZiG_are_one_currency_and_a_blank_one_is_dollars()
    {
        var html = await ReadAsync(
            [Order(1, 0, 100m, "ZiG"), Order(2, 0, 200m, "ZWG"), Order(3, 0, 300m, "ZIG"), Order(4, 0, 40m, null), Order(5, 0, 2m, " ")]);

        Assert.Equal(["USD 42", "ZiG 600"], OrderValues(html));
    }

    [Fact]
    public async Task Each_currency_is_compared_with_its_own_previous_window()
    {
        var html = await ReadAsync(
            Mixed(),
            [Order(90, 20, 1000m, "USD"), Order(91, 20, 459_344.88m, "ZiG")]);

        var figure = Figure(html);
        Assert.Equal(["USD 1.5k", "+50.0%", "ZiG 229.7k", "-50.0%"], Texts(figure, "srd-kpi-value|srd-trend [^\"]*"));
        Assert.Contains("vs previous 14d", figure);
        // The chart's heading carries the change of the currency it draws.
        Assert.Equal(["USD 1.5k", "+50.0%"], Texts(Card(html, "Order value"), "srd-chart-total-value|srd-trend [^\"]*"));
    }

    [Fact]
    public async Task A_currency_new_to_this_window_has_no_change_and_the_page_says_why()
    {
        var html = await ReadAsync(Mixed(), [Order(90, 20, 1000m, "USD")]);

        Assert.Equal(["USD 1.5k", "+50.0%", "ZiG 229.7k"], Texts(Figure(html), "srd-kpi-value|srd-trend [^\"]*"));
        Assert.Contains("vs previous 14d, which had no ZiG", html);
    }

    [Fact]
    public async Task A_currency_that_stopped_trading_stays_on_the_page_at_nothing()
    {
        var html = await ReadAsync([Order(1, 0, 1000m, "USD")], [Order(90, 20, 1000m, "USD"), Order(91, 20, 500m, "ZiG")]);

        Assert.Equal(["USD 1k", "0%", "ZiG 0", "-100.0%"], Texts(Figure(html), "srd-kpi-value|srd-trend [^\"]*"));
        Assert.DoesNotContain("The bars leave out", html);
    }

    /// <summary>It used to say there were no orders then, which nobody had established.</summary>
    [Fact]
    public async Task A_window_that_was_not_read_in_full_is_not_compared()
    {
        var html = await ReadAsync(Mixed(), [Order(90, 20, 1000m, "USD")], previousTotal: 900);

        Assert.DoesNotContain("srd-trend", Figure(html));
        Assert.Contains("Not compared with the previous 14 days", html);
        Assert.DoesNotContain("No orders in the previous", html);
    }

    [Fact]
    public async Task The_chart_draws_the_dollars_and_says_what_it_leaves_out()
    {
        var html = await ReadAsync(Mixed());
        var chart = Card(html, "Order value");

        Assert.Contains("Daily total in USD, last 14 days", chart);
        Assert.Contains("The bars leave out ZiG. Pick a day to see its ZiG orders too.", chart);
        // The axis fits the best dollar day, 1,000, and not the ZiG one.
        Assert.Equal(["USD 1.5k", "USD 1k", "USD 500"], Texts(chart, "srd-ytick [^\"]*"));

        var heights = Regex.Matches(chart, "style=\"height:([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(14, heights.Count);
        // Today sold 500 in dollars and 500 in ZiG, yesterday 1,000 in dollars, the day before ZiG alone.
        Assert.Equal(["0%", "66.7%", "33.3%"], heights[^3..]);

        var days = Regex.Matches(chart, "class=\"srd-barcol\"[^>]*aria-label=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.EndsWith("USD 0 and ZiG 229,172, 1 order", days[^3]);
        Assert.EndsWith("USD 1,000, 1 order", days[^2]);
        Assert.EndsWith("USD 500 and ZiG 500, 2 orders", days[^1]);
        Assert.Contains("<span class=\"srd-tip-value\">ZiG 229,172</span>", chart);
    }

    [Fact]
    public async Task A_rep_who_sells_only_in_ZiG_gets_a_ZiG_chart()
    {
        var html = await ReadAsync([Order(1, 0, 150_000m, "ZiG")]);
        var chart = Card(html, "Order value");

        Assert.Equal(["ZiG 150k"], OrderValues(html));
        Assert.Contains("Daily total in ZiG, last 14 days", chart);
        Assert.Equal(["ZiG 150k"], Texts(chart, "srd-chart-total-value"));
        Assert.Equal(["ZiG 200k", "ZiG 133k", "ZiG 66.7k"], Texts(chart, "srd-ytick [^\"]*"));
        Assert.DoesNotContain("The bars leave out", chart);
        Assert.DoesNotContain("USD", html);
    }

    [Fact]
    public async Task Customers_are_ranked_within_their_own_currency()
    {
        var html = await ReadAsync(Mixed());
        var card = Card(html, "Top customers");

        Assert.Equal(
            ["In USD", "Bon Marche", "USD 1k", "Spar", "USD 500", "In ZiG", "TM Borrowdale", "ZiG 229.2k", "Spar", "ZiG 500"],
            Texts(card, "srd-tops-currency|srd-top-name|srd-top-value"));
        // Each leads its own list, and its share is of its own currency.
        Assert.Contains("Bon Marche: USD 1,000, 1 order · 66.7% of the window's USD", card);
        Assert.Contains("TM Borrowdale: ZiG 229,172, 1 order · 99.8% of the window's ZiG", card);
        Assert.Equal(["100%", "50%", "100%", "0.2%"], Regex.Matches(card, "style=\"width:([^\"]+)\"").Select(m => m.Groups[1].Value));
    }

    [Fact]
    public async Task Recent_orders_state_their_own_currency()
    {
        var html = await ReadAsync(Mixed());

        Assert.Equal(
            ["ZiG 500", "USD 500", "USD 1,000", "ZiG 229,172"],
            Texts(Card(html, "Recent orders"), "srd-order-value").Skip(1));
    }

    [Fact]
    public async Task A_rep_with_one_currency_sees_one_figure_and_one_ranking()
    {
        var html = await ReadAsync([Order(1, 0, 1500m, "USD")], [Order(90, 20, 1000m, "USD")]);

        Assert.Equal(["USD 1.5k", "+50.0%"], Texts(Figure(html), "srd-kpi-value|srd-trend [^\"]*"));
        Assert.DoesNotContain("is-currency", html);
        Assert.DoesNotContain("srd-tops-currency", html);
        Assert.DoesNotContain("The bars leave out", html);
        Assert.Contains("1 order · 100% of the window<", html);
    }

    [Fact]
    public async Task A_window_with_no_orders_reads_as_no_dollars()
    {
        var html = await ReadAsync([]);

        Assert.Equal(["USD 0"], OrderValues(html));
        Assert.Contains("No orders in the previous 14 days", html);
        Assert.Contains("No orders to rank yet.", html);
    }

    // ── The page ────────────────────────────────────────────────────────────

    /// <summary>USD 1,500 in two orders, and ZiG 229,672.44 in two, one of them SAP order 86228's amount.</summary>
    private static List<SalesOrderDto> Mixed() =>
    [
        Order(1, 2, 229_172.44m, "ZiG", "TM Borrowdale"),
        Order(2, 1, 1000m, "USD", "Bon Marche"),
        Order(3, 0, 500m, null, "Spar"),
        Order(4, 0, 500m, "ZIG", "Spar")
    ];

    private static SalesOrderDto Order(int id, int daysAgo, decimal total, string? currency, string customer = "Spar") => new()
    {
        Id = id,
        SAPDocNum = 86000 + id,
        OrderNumber = $"SAP-{86000 + id}",
        OrderDate = DateTime.Today.AddDays(-daysAgo),
        CardCode = $"C{customer}",
        CardName = customer,
        Currency = currency,
        DocTotal = total,
        Status = SalesOrderStatus.Approved,
        IsSynced = true
    };

    private static async Task<string> ReadAsync(
        List<SalesOrderDto> orders, List<SalesOrderDto>? previous = null, int? previousTotal = null)
    {
        var salesOrders = StubProxy.For<ISalesOrderService>((method, args) =>
        {
            Assert.Equal(nameof(ISalesOrderService.GetSalesOrdersAsync), method.Name);
            // The mobile queue names a status and no dates; the two windows are told apart by the day they end.
            var (status, to) = ((SalesOrderStatus?)args![2], (DateTime?)args[5]);
            var asked = status is not null ? [] : to == DateTime.Today ? orders : previous ?? [];
            var total = status is null && to != DateTime.Today ? previousTotal ?? asked.Count : asked.Count;
            return Task.FromResult<SalesOrderListResponse?>(new() { Orders = asked, TotalCount = total });
        });

        await using var page = await Host<SalesRepDashboard>.OpenAsync("SalesRep", services =>
        {
            services.AddSingleton<PageLifetime>();
            services.AddSingleton(salesOrders);
            services.AddSingleton(StubProxy.For<IPodService>((_, _) => Task.FromResult<PodUploadStatusReport?>(new())));
            services.AddSingleton(StubProxy.For<ITimesheetService>((_, _) => Task.FromResult<TimesheetListResponse?>(new())));
        });

        // The page loads after its first render, which this renderer never reports.
        return await page.PressAsync("LoadAsync");
    }

    /// <summary>The tile headed "Order value 14d".</summary>
    private static string Figure(string html) =>
        html.Split("<div class=\"srd-kpi\">").Single(tile => tile.Contains("Order value 14d")).Split("</section>")[0];

    private static List<string> OrderValues(string html) => Texts(Figure(html), "srd-kpi-value");

    private static string Card(string html, string label)
    {
        var start = html.IndexOf($"<section class=\"srd-card\" aria-label=\"{label}\">", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The page has no \"{label}\" card.");
        return html[start..html.IndexOf("</section>", start, StringComparison.Ordinal)];
    }

    /// <summary>What the elements with one of these classes read, in page order, icons left out.</summary>
    private static List<string> Texts(string html, string classes) =>
        Regex.Matches(html, $"<(\\w+) class=\"(?:{classes})\"[^>]*>(.*?)</\\1>", RegexOptions.Singleline)
            .Select(match => Regex.Replace(match.Groups[2].Value, "<[^>]+>", string.Empty).Trim())
            .ToList();
}
