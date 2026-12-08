using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using Xunit;
using InteractivePageRenderer = ShopInventory.Tests.CreditNoteApprovalAddPageTests.InteractivePageRenderer;

namespace ShopInventory.Tests;

/// <summary>
/// /warehouse-stock rendered for real against a stock cache holding three DIS and CM warehouses and
/// a shop. The shop must never be read: a sales rep sees the dispatch and CM warehouses only.
/// </summary>
public sealed class WarehouseStockPageTests
{
    private static readonly Dictionary<string, ProductDto[]> Stock = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DISPCH"] =
        [
            Row("CHD1K", "Cheddar 1kg", 412, 96),
            Row("MOZ", "Mozzarella", 48, 60),
            Row("GDA1K", "Gouda 1kg", 80, 80),
            Row("ZERO", "Not stocked", 0, 0)
        ],
        ["DISPYOG"] = [Row("YOG500", "Yoghurt 500ml", 380, 120)],
        ["CMFS"] = [Row("CHD1K", "Cheddar 1kg", 38, 0), Row("FET400", "Feta 400g", 0, 6)],
        ["KEFSHOP"] = [Row("CHD1K", "Cheddar 1kg", 999, 0)]
    };

    [Fact]
    public async Task Opens_on_every_dis_and_cm_warehouse_and_never_reads_the_shop()
    {
        await using var page = await StockPage.OpenAsync();
        var html = await page.HtmlAsync();

        Assert.Equal(["DISPCH", "DISPYOG", "CMFS"], page.StockReads.Distinct().ToList());
        Assert.Contains("Items across DIS &amp; CM", html);
        Assert.DoesNotContain("KEFSHOP", html);

        // An item at zero everywhere is not listed.
        Assert.Equal(["Cheddar 1kg", "Feta 400g", "Gouda 1kg", "Mozzarella", "Yoghurt 500ml"], ItemNames(html));

        // Cheddar across both of its warehouses: 450 on hand, with 96 committed shown beside it.
        var cheddar = RowHtml(html, "Cheddar 1kg");
        Assert.Matches(@"wst-onhand\s*"">450<", cheddar);
        Assert.Contains(">96<", cheddar);
        Assert.Contains("In stock", cheddar);
        Assert.Matches(@"DISPCH <b class="""">412</b>", cheddar);
        Assert.Matches(@"CMFS <b class="""">38</b>", cheddar);

        // Feta has orders against it and none on hand anywhere.
        var feta = RowHtml(html, "Feta 400g");
        Assert.Matches(@"wst-onhand wst-zero"">0<", feta);
        Assert.Contains("Out of stock", feta);
        Assert.Contains("None on hand", feta);
    }

    [Fact]
    public async Task The_chips_and_cards_count_by_on_hand_whatever_is_committed()
    {
        await using var page = await StockPage.OpenAsync();
        var html = await page.HtmlAsync();

        // Mozzarella (48 on hand, 60 committed) and Gouda (80 and 80) are in stock.
        Assert.Equal(5, ChipCount(html, "All"));
        Assert.Equal(4, ChipCount(html, "In stock"));
        Assert.Equal(1, ChipCount(html, "Out of stock"));
        Assert.DoesNotContain("Free to sell", html);
        Assert.DoesNotContain("Oversold", html);

        Assert.Contains("1 out of stock", CardHtml(html, "All DIS &amp; CM"));
        Assert.Contains("all in stock", CardHtml(html, "DISPCH"));
        Assert.Contains("1 out of stock", CardHtml(html, "CMFS"));

        await page.SetFieldAsync("view", "out");
        Assert.Equal(["Feta 400g"], ItemNames(await page.HtmlAsync()));
    }

    [Fact]
    public async Task Picking_a_warehouse_shows_its_figures_and_where_else_has_some_on_hand()
    {
        await using var page = await StockPage.OpenAsync();

        await page.InvokeAsync("PickWarehouse", "DISPCH");
        var html = await page.HtmlAsync();

        Assert.Contains("Items in DISPCH", html);
        Assert.Contains("Also on hand in", html);
        Assert.Equal(["Cheddar 1kg", "Gouda 1kg", "Mozzarella"], ItemNames(html));
        Assert.EndsWith("warehouse=DISPCH", page.Navigation.Uri);

        var cheddar = RowHtml(html, "Cheddar 1kg");
        Assert.Matches(@"wst-onhand\s*"">412<", cheddar);
        Assert.Matches(@"CMFS <b class="""">38</b>", cheddar);

        var mozzarella = RowHtml(html, "Mozzarella");
        Assert.Matches(@"wst-onhand\s*"">48<", mozzarella);
        Assert.Contains(">60<", mozzarella);
        Assert.Contains("In stock", mozzarella);
        Assert.Contains("Nowhere else", mozzarella);
    }

    [Fact]
    public async Task Picking_an_item_reads_its_batches_where_it_is_on_hand_soonest_expiry_first()
    {
        await using var page = await StockPage.OpenAsync();

        await page.InvokeAsync("SelectAsync", "CHD1K");
        var html = await page.HtmlAsync();

        Assert.Equal(["CHD1K@CMFS", "CHD1K@DISPCH"], page.BatchReads.Order().ToList());
        Assert.Contains("On hand across DIS &amp; CM", html);
        Assert.Contains("<strong class=\"\">450</strong>", html);
        Assert.Contains("SAP shows 96 committed to open sales orders", html);
        Assert.Contains("In stock · 96 committed", html);
        Assert.Contains("In stock · nothing committed", html);
        Assert.Contains("None on hand or committed in DISPYOG.", html);

        var batchNumbers = Regex.Matches(html, @"<td class=""wst-batch-no"">([^<]+)</td>").Select(match => match.Groups[1].Value);
        Assert.Equal(["CH-261030", "CH-261114", "CH-261128"], batchNumbers);
    }

    [Fact]
    public async Task An_item_with_nothing_on_hand_asks_sap_for_no_batches()
    {
        await using var page = await StockPage.OpenAsync();

        await page.InvokeAsync("SelectAsync", "FET400");
        var html = await page.HtmlAsync();

        Assert.Empty(page.BatchReads);
        Assert.Contains("SAP holds no batches with stock for this item in these warehouses.", html);
    }

    [Fact]
    public async Task A_warehouse_whose_last_read_failed_keeps_its_figures_and_says_how_old_they_are()
    {
        // CMFS's last sync failed: its rows are from the day before, when SAP last answered.
        await using var page = await StockPage.OpenAsync(failedSyncs: ["CMFS"]);
        var html = await page.HtmlAsync();

        Assert.Contains("Feta 400g", ItemNames(html));
        Assert.Contains("SAP could not be read for CMFS on the last try", html);
        Assert.Contains("wst-live-dot is-stale", html);
        Assert.Contains("SAP stock as at 7 Dec, 16:10", html);
    }

    [Fact]
    public async Task Figures_every_warehouse_read_cleanly_carry_no_warning()
    {
        await using var page = await StockPage.OpenAsync();
        var html = await page.HtmlAsync();

        Assert.DoesNotContain("could not be read", html);
        Assert.DoesNotContain("is-stale", html);
    }

    [Theory]
    [InlineData("2026-12-08T08:40:00Z", "2026-12-08T12:00:00Z", "10:40")]
    [InlineData("2026-12-07T14:10:00Z", "2026-12-08T12:00:00Z", "7 Dec, 16:10")]
    // 22:30 UTC on the 7th is 00:30 CAT on the 8th: today, in Harare.
    [InlineData("2026-12-07T22:30:00Z", "2026-12-08T08:00:00Z", "00:30")]
    public void The_read_time_carries_its_date_when_it_is_not_today(string atUtc, string nowUtc, string expected)
    {
        static DateTime Utc(string value) =>
            DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);

        Assert.Equal(expected, WarehouseStock.ReadAtLabel(Utc(atUtc), Utc(nowUtc)));
    }

    [Fact]
    public void Only_admin_and_the_sales_rep_open_the_page()
    {
        var authorize = typeof(WarehouseStock).GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>();
        Assert.Equal(UserRoles.WarehouseStockRoles, authorize?.Roles);
        Assert.Equal("Admin,SalesRep", UserRoles.WarehouseStockRoles);
    }

    private static List<string> ItemNames(string html) =>
        Regex.Matches(html, @"<span class=""wst-item-name"">([^<]+)</span>")
            .Select(match => match.Groups[1].Value)
            .ToList();

    private static string RowHtml(string html, string itemName)
    {
        var match = Regex.Match(html, $@"<tr[^>]*>(?:(?!</tr>)[\s\S])*?{Regex.Escape(itemName)}[\s\S]*?</tr>");
        Assert.True(match.Success, $"No row for {itemName}.");
        // The renderer writes a figure's minus sign (U+2212) as an entity.
        return System.Net.WebUtility.HtmlDecode(match.Value);
    }

    private static string CardHtml(string html, string title)
    {
        var match = Regex.Match(html, $@"<button[^>]*class=""wst-card[^""]*""[^>]*>\s*<span class=""wst-card-code"">{Regex.Escape(title)}</span>[\s\S]*?</button>");
        Assert.True(match.Success, $"No \"{title}\" card was rendered.");
        return match.Value;
    }

    private static int ChipCount(string html, string label)
    {
        var match = Regex.Match(html, $@"<button[^>]*class=""wst-chip[^""]*""[^>]*>\s*{Regex.Escape(label)} <span class=""wst-chip-n"">(\d+)</span>");
        Assert.True(match.Success, $"No \"{label}\" chip was rendered.");
        return int.Parse(match.Groups[1].Value);
    }

    private static ProductDto Row(string code, string name, decimal onHand, decimal committed) =>
        new() { ItemCode = code, ItemName = name, UoM = "Each", QuantityInStock = onHand, QuantityCommitted = committed };

    private static BatchDto Batch(string number, decimal quantity, string expiry) =>
        new() { BatchNumber = number, Quantity = quantity, ExpiryDate = expiry };

    private sealed class StockPage : IAsyncDisposable
    {
        private readonly ServiceProvider provider;
        private readonly InteractivePageRenderer renderer;
        private readonly HtmlRootComponent output;
        private readonly WarehouseStock page;

        public ConcurrentQueue<string> StockReads { get; }
        public ConcurrentQueue<string> BatchReads { get; }
        public RecordingNavigationManager Navigation { get; }

        private StockPage(ServiceProvider provider, InteractivePageRenderer renderer, HtmlRootComponent output,
            WarehouseStock page, ConcurrentQueue<string> stockReads, ConcurrentQueue<string> batchReads, RecordingNavigationManager navigation)
        {
            this.provider = provider;
            this.renderer = renderer;
            this.output = output;
            this.page = page;
            StockReads = stockReads;
            BatchReads = batchReads;
            Navigation = navigation;
        }

        public static async Task<StockPage> OpenAsync(string[]? failedSyncs = null)
        {
            var failed = new HashSet<string>(failedSyncs ?? [], StringComparer.OrdinalIgnoreCase);
            var readAt = new DateTime(2026, 12, 8, 8, 40, 0, DateTimeKind.Utc);
            var readBeforeFailing = new DateTime(2026, 12, 7, 14, 10, 0, DateTimeKind.Utc);

            var stockReads = new ConcurrentQueue<string>();
            var batchReads = new ConcurrentQueue<string>();
            var navigation = new RecordingNavigationManager();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthorizationCore();
            services.AddScoped<PageLifetime>();
            services.AddSingleton<NavigationManager>(navigation);
            // Static rendering never runs OnAfterRenderAsync, so the scroll to the detail panel
            // makes no JS call here; the browser run covers it.
            services.AddSingleton(StubProxy.Unused<IJSRuntime>());
            services.AddSingleton(StubProxy.For<IMasterDataCacheService>((method, _) =>
                method.Name == nameof(IMasterDataCacheService.GetWarehousesAsync)
                    ? Task.FromResult(new List<WarehouseDto>
                    {
                        new() { WarehouseCode = "CMFS", WarehouseName = "CM Factory Shop", IsActive = true },
                        new() { WarehouseCode = "DISPCH", WarehouseName = "Dispatch Cheese", IsActive = true },
                        new() { WarehouseCode = "DISPYOG", WarehouseName = "Dispatch Yoghurt", IsActive = true },
                        new() { WarehouseCode = "KEFSHOP", WarehouseName = "Kefalos Shop", IsActive = true }
                    })
                    : throw new InvalidOperationException($"IMasterDataCacheService.{method.Name} was not expected.")));
            services.AddSingleton(StubProxy.For<IWarehouseStockCacheService>((method, args) => method.Name switch
            {
                nameof(IWarehouseStockCacheService.GetAllCachedStockAsync) => Read((string)args![0]!),
                nameof(IWarehouseStockCacheService.GetSyncStatusAsync) => Task.FromResult<CacheSyncInfo?>(new CacheSyncInfo
                {
                    CacheKey = $"WarehouseStock_{args![0]}",
                    // A failed sync records the attempt's time, later than the rows it left.
                    LastSyncedAt = failed.Contains((string)args[0]!) ? readAt.AddMinutes(5) : readAt,
                    SyncSuccessful = !failed.Contains((string)args[0]!)
                }),
                nameof(IWarehouseStockCacheService.GetStockReadAtAsync) => Task.FromResult<DateTime?>(
                    failed.Contains((string)args![0]!) ? readBeforeFailing : readAt),
                "add_SyncCompleted" or "remove_SyncCompleted" => null,
                _ => throw new InvalidOperationException($"IWarehouseStockCacheService.{method.Name} was not expected.")
            }));
            services.AddSingleton(StubProxy.For<IProductService>((method, args) =>
            {
                if (method.Name != nameof(IProductService.GetProductBatchesAsync))
                    throw new InvalidOperationException($"IProductService.{method.Name} was not expected.");

                var (item, warehouse) = ((string)args![0]!, (string)args[1]!);
                batchReads.Enqueue($"{item}@{warehouse}");
                List<BatchDto> batches = (item, warehouse) switch
                {
                    ("CHD1K", "DISPCH") => [Batch("CH-261128", 192, "2027-02-28"), Batch("CH-261114", 220, "2027-02-14")],
                    ("CHD1K", "CMFS") => [Batch("CH-261030", 38, "2027-01-30")],
                    _ => []
                };
                return Task.FromResult<ProductBatchesResponse?>(new ProductBatchesResponse
                {
                    ItemCode = item,
                    WarehouseCode = warehouse,
                    Batches = batches
                });
            }));

            Task<WarehouseProductsResponse?> Read(string code)
            {
                stockReads.Enqueue(code);
                if (code.Equals("KEFSHOP", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The shop was read: the page must only read DIS and CM warehouses.");
                return Task.FromResult<WarehouseProductsResponse?>(new WarehouseProductsResponse
                {
                    WarehouseCode = code,
                    Products = [.. Stock[code]]
                });
            }

            var provider = services.BuildServiceProvider();
            var renderer = new InteractivePageRenderer(provider);

            WarehouseStock? page = null;
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "SalesRep")], "Test"));
            RenderFragment content = builder =>
            {
                builder.OpenComponent<WarehouseStock>(0);
                builder.AddComponentReferenceCapture(1, instance => page = (WarehouseStock)instance);
                builder.CloseComponent();
            };

            var output = await renderer.Dispatcher.InvokeAsync(() =>
                renderer.BeginRenderingComponent(
                    typeof(CascadingValue<Task<AuthenticationState>>),
                    ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        [nameof(CascadingValue<Task<AuthenticationState>>.Value)] = Task.FromResult(new AuthenticationState(user)),
                        [nameof(CascadingValue<Task<AuthenticationState>>.IsFixed)] = true,
                        [nameof(CascadingValue<Task<AuthenticationState>>.ChildContent)] = content
                    })));
            await output.QuiescenceTask;

            Assert.NotNull(page);
            return new StockPage(provider, renderer, output, page!, stockReads, batchReads, navigation);
        }

        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(output.ToHtmlString);

        /// <summary>Runs a handler the way a click does: await it, then re-render.</summary>
        public Task InvokeAsync(string name, params object?[] args) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            var method = typeof(WarehouseStock).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"WarehouseStock.{name} no longer exists.");
            if (method.Invoke(page, args) is Task task) await task;
            Rerender();
        });

        public Task SetFieldAsync(string name, object value) => renderer.Dispatcher.InvokeAsync(() =>
        {
            var field = typeof(WarehouseStock).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"WarehouseStock.{name} no longer exists.");
            field.SetValue(page, value);
            Rerender();
        });

        private void Rerender() =>
            typeof(ComponentBase)
                .GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(page, null);

        public async ValueTask DisposeAsync()
        {
            // Through the interface: Renderer's own member trips BL0006.
            await ((IAsyncDisposable)renderer).DisposeAsync();
            await provider.DisposeAsync();
        }
    }

    internal sealed class RecordingNavigationManager : NavigationManager
    {
        public RecordingNavigationManager() => Initialize("https://shop.test/", "https://shop.test/warehouse-stock");

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).ToString();
    }
}
