using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Caching;
using ShopInventory.Configuration;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Covers the full special price read behind the special price sync.
/// </summary>
/// <remarks>
/// It used to read all 11,206 SpecialPrices records on KEFALOS_TEST_3 to keep 9. It now asks SAP for
/// the rows whose header window covers today, plus — through <c>$crossjoin</c>, because SAP refuses
/// <c>any()</c> — the records with a period row in force. The danger is a record whose header has
/// expired but whose period row is current: the header filter cannot see it, and losing it charges
/// the customer list price.
/// </remarks>
[Collection("SapServiceLayerClient")]
public class SpecialPriceSyncReadTests
{
    private static readonly object HeaderCurrent = Record("C001", "YOG001", 2.50, validFrom: null, validTo: null);

    // Header ended in 2021; its period row has been open-ended since 2020, so SAP still charges 1.75.
    private static readonly object PeriodOnly = Record(
        "C002 USD", "YOG002", 9.99, validFrom: "2020-01-01T00:00:00Z", validTo: "2021-12-31T00:00:00Z",
        areas: [new { DateFrom = "2020-01-01", Dateto = (string?)null, SpecialPrice = 1.75 }]);

    [Fact]
    public async Task A_price_current_only_through_its_period_row_is_kept()
    {
        var sap = new FakeSpecialPrices(headerRows: [HeaderCurrent], periodKeys: [("C002 USD", "YOG002")], all: [HeaderCurrent, PeriodOnly]);

        var prices = await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.Equal(2, prices.Count);
        var period = Assert.Single(prices, price => price.CardCode == "C002 USD");
        Assert.Equal(1.75m, period.Price);
        Assert.Contains(sap.Queries, query => query.Kind == "key");
    }

    [Fact]
    public async Task Every_special_price_is_never_read_when_the_filters_work()
    {
        var sap = new FakeSpecialPrices(headerRows: [HeaderCurrent], periodKeys: [("C002 USD", "YOG002")], all: [HeaderCurrent, PeriodOnly]);

        await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.DoesNotContain(sap.Queries, query => query.Kind == "all");
    }

    [Fact]
    public async Task A_period_record_the_header_read_already_returned_is_not_read_again()
    {
        var sap = new FakeSpecialPrices(headerRows: [HeaderCurrent], periodKeys: [("C001", "YOG001")], all: [HeaderCurrent]);

        var prices = await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.Single(prices);
        Assert.DoesNotContain(sap.Queries, query => query.Kind == "key");
    }

    [Fact]
    public async Task A_refused_period_query_falls_back_to_reading_everything()
    {
        var sap = new FakeSpecialPrices(headerRows: [HeaderCurrent], periodKeys: [], all: [HeaderCurrent, PeriodOnly])
        {
            RefuseCrossJoin = true
        };

        var prices = await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.Equal(2, prices.Count);
        Assert.Contains(sap.Queries, query => query.Kind == "all");
    }

    [Fact]
    public async Task A_short_page_resumes_at_the_rows_read()
    {
        var rows = Enumerable.Range(1, 8)
            .Select(index => Record($"C{index:000}", "YOG001", 1.0 + index, validFrom: null, validTo: null))
            .ToArray();
        var sap = new FakeSpecialPrices(headerRows: rows, periodKeys: [], all: rows) { FirstHeaderPageRows = 5 };

        var prices = await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.Equal(8, prices.Count);
        Assert.Equal(["$skip=0", "$skip=5"], sap.Queries.Where(query => query.Kind == "header").Select(query => SkipOf(query.Url)));
    }

    /// <summary>
    /// On 9 December 2026 the header read was 8,624 rows, 87 pages read one after another at about 0.6 s
    /// each: nearly all of the 50 s the Sync special prices button took.
    /// </summary>
    [Fact]
    public async Task The_header_pages_are_read_four_at_a_time_and_handed_over_in_order()
    {
        var rows = Rows(950);
        var sap = new FakeSpecialPrices(headerRows: rows, periodKeys: [], all: rows) { HeaderPageTime = TimeSpan.FromMilliseconds(40) };

        var prices = await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.Equal(Enumerable.Range(1, 950).Select(CardOf), prices.Select(price => price.CardCode));
        Assert.Equal(SAPServiceLayerClient.SpecialPricePagesInFlight, sap.MostHeaderPagesInFlight);
        Assert.Equal(
            Enumerable.Range(0, 10).Select(window => $"$top=100&$skip={window * 100}"),
            HeaderPages(sap).Order(StringComparer.Ordinal).OrderBy(page => page.Length));
        Assert.Single(sap.Queries, query => query.Kind == "count");
    }

    /// <summary>
    /// The same rows reach the parser in the same order, so the same prices are kept: an expired one
    /// dropped, and of a key SAP sent twice the later row's price.
    /// </summary>
    [Fact]
    public async Task Pages_read_at_once_keep_what_pages_read_one_after_another_keep()
    {
        var random = new Random(11);
        var rows = Enumerable.Range(1, 1234)
            .Select(index => random.Next(10) switch
            {
                0 => Record(CardOf(index), "YOG001", 3.0, validFrom: "2020-01-01T00:00:00Z", validTo: "2021-12-31T00:00:00Z"),
                1 => Record(CardOf(index - 1), "YOG001", 7.0 + index, validFrom: null, validTo: null),
                _ => Record(CardOf(index), $"YOG{index % 7:000}", 1.0 + index, validFrom: null, validTo: null)
            })
            .ToArray();
        var atOnce = new FakeSpecialPrices(headerRows: rows, periodKeys: [], all: rows);
        var oneAfterAnother = new FakeSpecialPrices(headerRows: rows, periodKeys: [], all: rows) { RefuseCount = true };

        var read = await CreateClient(atOnce).GetAllSpecialPricesAsync();
        var readInTurn = await CreateClient(oneAfterAnother).GetAllSpecialPricesAsync();

        Assert.Equal(
            readInTurn.Select(price => (price.CardCode, price.ItemCode, price.Price, price.ValidFrom, price.ValidTo)),
            read.Select(price => (price.CardCode, price.ItemCode, price.Price, price.ValidFrom, price.ValidTo)));
        Assert.True(read.Count > 900, $"Only {read.Count} prices were kept.");
        Assert.Contains(HeaderPages(atOnce), page => page.EndsWith("$skip=1200", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_cut_short_inside_a_window_is_finished_at_the_rows_received()
    {
        var rows = Rows(350);
        var sap = new FakeSpecialPrices(headerRows: rows, periodKeys: [], all: rows) { ShortHeaderPages = { [100] = 40 } };

        var prices = await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.Equal(Enumerable.Range(1, 350).Select(CardOf), prices.Select(price => price.CardCode));
        Assert.Contains("$top=100&$skip=100", HeaderPages(sap));
        Assert.Contains("$top=60&$skip=140", HeaderPages(sap));
    }

    [Fact]
    public async Task Rows_added_after_the_count_are_read_on_from_the_last_window()
    {
        var rows = Rows(230);
        var sap = new FakeSpecialPrices(headerRows: rows, periodKeys: [], all: rows) { HeaderCount = 200 };

        var prices = await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.Equal(230, prices.Count);
        Assert.Equal(["$top=100&$skip=0", "$top=100&$skip=100", "$top=100&$skip=200"], HeaderPages(sap).Order(StringComparer.Ordinal).OrderBy(page => page.Length));
    }

    [Fact]
    public async Task A_count_above_the_rows_leaves_the_windows_past_them_empty()
    {
        var rows = Rows(230);
        var sap = new FakeSpecialPrices(headerRows: rows, periodKeys: [], all: rows) { HeaderCount = 500 };

        var prices = await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.Equal(230, prices.Count);
        Assert.Equal(5, HeaderPages(sap).Count);
    }

    [Fact]
    public async Task Rows_SAP_will_not_count_are_read_one_page_after_another()
    {
        var rows = Rows(250);
        var sap = new FakeSpecialPrices(headerRows: rows, periodKeys: [], all: rows)
        {
            RefuseCount = true,
            HeaderPageTime = TimeSpan.FromMilliseconds(20)
        };

        var prices = await CreateClient(sap).GetAllSpecialPricesAsync();

        Assert.Equal(250, prices.Count);
        Assert.Equal(["$top=100&$skip=0", "$top=100&$skip=100", "$top=100&$skip=200"], HeaderPages(sap));
        Assert.Equal(1, sap.MostHeaderPagesInFlight);
    }

    [Fact]
    public async Task A_refused_header_page_fails_the_read()
    {
        var rows = Rows(450);
        var sap = new RefusingPage(new FakeSpecialPrices(headerRows: rows, periodKeys: [], all: rows), refusedSkip: 300);

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateClient(sap).GetAllSpecialPricesAsync());
    }

    [Fact]
    public void The_header_filter_reaches_a_day_either_side_of_today()
    {
        var filter = SAPServiceLayerClient.BuildCurrentSpecialPriceHeaderFilter(new DateTime(2026, 10, 2));

        Assert.Equal(
            "(ValidFrom eq null or ValidFrom le '2026-10-03') and (ValidTo eq null or ValidTo ge '2026-10-01')",
            filter);
    }

    [Fact]
    public void The_period_query_joins_each_period_row_to_its_own_record()
    {
        var query = Uri.UnescapeDataString(
            SAPServiceLayerClient.BuildCurrentSpecialPricePeriodCrossJoin(new DateTime(2026, 10, 2)));

        Assert.StartsWith("$crossjoin(SpecialPrices,SpecialPrices/SpecialPriceDataAreas)?", query, StringComparison.Ordinal);
        Assert.Contains("SpecialPrices/CardCode eq SpecialPrices/SpecialPriceDataAreas/BPCode", query, StringComparison.Ordinal);
        Assert.Contains("SpecialPrices/ItemCode eq SpecialPrices/SpecialPriceDataAreas/ItemNo", query, StringComparison.Ordinal);
        Assert.Contains("(SpecialPrices/SpecialPriceDataAreas/DateFrom eq null or SpecialPrices/SpecialPriceDataAreas/DateFrom le '2026-10-03')", query, StringComparison.Ordinal);
        Assert.Contains("(SpecialPrices/SpecialPriceDataAreas/Dateto eq null or SpecialPrices/SpecialPriceDataAreas/Dateto ge '2026-10-01')", query, StringComparison.Ordinal);
        Assert.DoesNotContain("any(", query, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_filters_stay_short_and_cover_every_key()
    {
        var keys = Enumerable.Range(1, 200).Select(index => ($"CARD{index:000} USD", $"ITEM{index:000}")).ToList();

        var filters = SAPServiceLayerClient.BuildSpecialPriceKeyFilters(keys);

        Assert.True(filters.Count > 1);
        Assert.All(filters, filter => Assert.True(filter.Length <= 1200, $"{filter.Length} characters"));
        Assert.Equal(200, filters.Sum(filter => Regex.Matches(filter, "CardCode eq ").Count));
    }

    [Fact]
    public void Key_filters_escape_quotes_instead_of_refusing_them()
    {
        var filter = Assert.Single(SAPServiceLayerClient.BuildSpecialPriceKeyFilters([("O'BRIEN", "YOG001")]));

        Assert.Equal("(CardCode eq 'O''BRIEN' and ItemCode eq 'YOG001')", filter);
    }

    private static object Record(
        string cardCode,
        string itemCode,
        double price,
        string? validFrom,
        string? validTo,
        object[]? areas = null) =>
        new
        {
            ItemCode = itemCode,
            CardCode = cardCode,
            Price = price,
            Valid = "tYES",
            ValidFrom = validFrom,
            ValidTo = validTo,
            SpecialPriceDataAreas = areas ?? []
        };

    private static string CardOf(int index) => $"C{index:0000}";

    private static object[] Rows(int count) =>
        Enumerable.Range(1, count)
            .Select(index => Record(CardOf(index), "YOG001", 1.0 + index, validFrom: null, validTo: null))
            .ToArray();

    /// <summary>The <c>$top</c> and <c>$skip</c> of every header page asked for, in the order asked.</summary>
    private static List<string> HeaderPages(FakeSpecialPrices sap) =>
        sap.Queries
            .Where(query => query.Kind == "header")
            .Select(query => query.Url[query.Url.IndexOf("$top=", StringComparison.Ordinal)..])
            .ToList();

    private static string SkipOf(string url) =>
        url[url.IndexOf("$skip=", StringComparison.Ordinal)..];

    private static SAPServiceLayerClient CreateClient(HttpMessageHandler sap)
    {
        var httpClient = new HttpClient(sap)
        {
            BaseAddress = new Uri("https://sap.invalid/b1s/v1/")
        };

        var services = new ServiceCollection().BuildServiceProvider();

        return new SAPServiceLayerClient(
            httpClient,
            new SingleClientFactory(httpClient),
            Options.Create(new SAPSettings { ServiceLayerUrl = "https://sap.invalid/b1s/v1/" }),
            new StubHostEnvironment(),
            NullLogger<SAPServiceLayerClient>.Instance,
            new MemoryCache(new MemoryCacheOptions()),
            new CacheSyncStateRecorder(
                services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<CacheSyncStateRecorder>.Instance),
            StubProxy.Unused<ISapItemUomMappingStore>());
    }

    /// <summary>
    /// Answers each of the four reads with canned rows: the header-window read, the period crossjoin,
    /// a read by key, and the unfiltered read. It does not evaluate the filters — the live comparison
    /// against KEFALOS_TEST_3 is what proves SAP applies them as intended.
    /// </summary>
    private sealed class FakeSpecialPrices(object[] headerRows, (string CardCode, string ItemCode)[] periodKeys, object[] all)
        : HttpMessageHandler
    {
        public bool RefuseCrossJoin { get; init; }

        public int? FirstHeaderPageRows { get; init; }

        /// <summary>Header pages SAP cuts short, by the offset asked for, with a continuation link.</summary>
        public Dictionary<int, int> ShortHeaderPages { get; init; } = [];

        /// <summary>What SAP answers the header count with; the header rows held, when not set.</summary>
        public int? HeaderCount { get; init; }

        public bool RefuseCount { get; init; }

        /// <summary>How long each header page takes, so pages read at once overlap.</summary>
        public TimeSpan HeaderPageTime { get; init; }

        public int MostHeaderPagesInFlight { get; private set; }

        private int _headerPagesInFlight;

        public List<(string Kind, string Url)> Queries { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var target = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);

            if (target.EndsWith("/Login", StringComparison.Ordinal))
                return Json("{\"SessionId\":\"test-session\"}");

            if (target.Contains("SpecialPrices/$count", StringComparison.Ordinal))
            {
                lock (Queries)
                    Queries.Add(("count", target));

                return RefuseCount
                    ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"code\":-1,\"message\":{\"value\":\"Refused\"}}}") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent((HeaderCount ?? headerRows.Length).ToString()) };
            }

            var skip = int.Parse(Regex.Match(target, @"\$skip=(\d+)").Groups[1].Value);
            var top = int.Parse(Regex.Match(target, @"\$top=(\d+)").Groups[1].Value);

            if (target.Contains("$crossjoin(", StringComparison.Ordinal))
            {
                lock (Queries)
                    Queries.Add(("crossjoin", target));
                if (RefuseCrossJoin)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"error\":{\"code\":201,\"message\":{\"value\":\"Query string error\"}}}")
                    };
                }

                var rows = periodKeys.Skip(skip).Select(key => new
                {
                    SpecialPrices = new { key.CardCode, key.ItemCode },
                    SpecialPricesSpecialPriceDataAreas = new { DateFrom = "2020-01-01", Dateto = (string?)null }
                });
                return Json(JsonSerializer.Serialize(new { value = rows }));
            }

            if (target.Contains("ValidFrom eq null", StringComparison.Ordinal))
            {
                lock (Queries)
                {
                    Queries.Add(("header", target));
                    MostHeaderPagesInFlight = Math.Max(MostHeaderPagesInFlight, ++_headerPagesInFlight);
                }

                try
                {
                    if (HeaderPageTime > TimeSpan.Zero)
                        await Task.Delay(HeaderPageTime, cancellationToken);

                    var take = skip == 0 && FirstHeaderPageRows is { } first ? first
                        : ShortHeaderPages.TryGetValue(skip, out var cut) ? cut
                        : top;
                    var page = headerRows.Skip(skip).Take(Math.Min(take, top)).ToArray();
                    return Json(Page(page, more: skip + page.Length < headerRows.Length));
                }
                finally
                {
                    lock (Queries)
                        _headerPagesInFlight--;
                }
            }

            if (target.Contains("$filter=", StringComparison.Ordinal))
            {
                lock (Queries)
                    Queries.Add(("key", target));
                var requested = Regex.Matches(target, @"CardCode eq '((?:[^']|'')*)' and ItemCode eq '((?:[^']|'')*)'")
                    .Select(match => (match.Groups[1].Value.Replace("''", "'"), match.Groups[2].Value.Replace("''", "'")))
                    .ToHashSet();
                var matches = all.Where(row => requested.Contains(KeyOf(row))).Skip(skip).ToArray();
                return Json(Page(matches, more: false));
            }

            lock (Queries)
                Queries.Add(("all", target));
            return Json(Page(all.Skip(skip).ToArray(), more: false));
        }

        private static (string, string) KeyOf(object row)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(row));
            return (doc.RootElement.GetProperty("CardCode").GetString()!, doc.RootElement.GetProperty("ItemCode").GetString()!);
        }

        private static string Page(object[] rows, bool more) =>
            more
                ? JsonSerializer.Serialize(new { value = rows, odataNextLink = "SpecialPrices?$skip=next" })
                    .Replace("\"odataNextLink\"", "\"odata.nextLink\"", StringComparison.Ordinal)
                : JsonSerializer.Serialize(new { value = rows });

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }

    /// <summary>Answers as <paramref name="inner"/> does, but refuses the header page at one offset.</summary>
    private sealed class RefusingPage(FakeSpecialPrices inner, int refusedSkip) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var target = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            return target.Contains("ValidFrom eq null", StringComparison.Ordinal)
                   && !target.Contains("$count", StringComparison.Ordinal)
                   && target.EndsWith($"$skip={refusedSkip}", StringComparison.Ordinal)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"code\":-1,\"message\":{\"value\":\"Refused\"}}}")
                })
                : base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "ShopInventory.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
