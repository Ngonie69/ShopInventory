using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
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
/// How a warehouse's batch quantities are read for a catalogue page.
/// </summary>
/// <remarks>
/// The per-code path buckets item codes by three-character prefix and issues one stored query per
/// family. That is right when the caller has a handful of codes and needs them live, and wrong when
/// the caller is walking a whole catalogue a page at a time: a van's 465 codes span 39 families, so
/// paging it cost dozens of round trips that between them fetched the same warehouse over and over,
/// while a rep watched a spinner and gave up. These tests hold the two properties that fix depends
/// on — that the display path reads the warehouse once, and that the paths authorising a stock
/// movement still do not.
/// </remarks>
[Collection("SapServiceLayerClient")]
public class WarehouseBatchSnapshotTests
{
    private const string Warehouse = "MSA";

    /// <summary>Codes drawn from three families, as a real page of this catalogue is.</summary>
    private static readonly string[] PageCodes = ["CHE011", "CHE042", "NRI049", "PIC003"];

    [Fact]
    public async Task A_snapshot_read_asks_the_warehouse_once_however_many_families_the_page_spans()
    {
        var sap = new RecordingServiceLayer();
        var client = CreateClient(sap);

        await client.GetBatchNumbersForItemsInWarehouseAsync(
            PageCodes, Warehouse, allowCachedSnapshot: true);

        Assert.Single(sap.ExecutedBatchQueries);
        Assert.DoesNotContain(sap.CreatedStatements, statement => statement.Contains("LIKE", StringComparison.Ordinal));
    }

    /// <summary>
    /// The point of the change. Walking the catalogue is many calls over the same warehouse, and
    /// they have to cost one read between them, not one each.
    /// </summary>
    [Fact]
    public async Task Paging_a_catalogue_costs_one_warehouse_read_not_one_per_page()
    {
        var sap = new RecordingServiceLayer();
        var client = CreateClient(sap);

        foreach (var page in new[] { new[] { "CHE011", "CHE042" }, ["NRI049"], new[] { "PIC003" } })
        {
            await client.GetBatchNumbersForItemsInWarehouseAsync(page, Warehouse, allowCachedSnapshot: true);
        }

        Assert.Single(sap.ExecutedBatchQueries);
    }

    /// <summary>
    /// Fewer reads must not mean a different answer: the snapshot covers the whole warehouse, so the
    /// surplus is filtered out here rather than left for the caller to trip over.
    /// </summary>
    [Fact]
    public async Task A_snapshot_read_returns_only_the_codes_that_were_asked_for()
    {
        var sap = new RecordingServiceLayer();
        var client = CreateClient(sap);

        var batches = await client.GetBatchNumbersForItemsInWarehouseAsync(
            ["CHE011"], Warehouse, allowCachedSnapshot: true);

        Assert.Equal(["CHE011"], batches.Select(batch => batch.ItemCode).Distinct());
        Assert.All(batches, batch => Assert.Equal(Warehouse, batch.Warehouse));
    }

    /// <summary>
    /// A code the warehouse is not carrying comes back with nothing, not with someone else's batches.
    /// </summary>
    [Fact]
    public async Task A_code_the_warehouse_does_not_carry_comes_back_empty()
    {
        var sap = new RecordingServiceLayer();
        var client = CreateClient(sap);

        Assert.Empty(await client.GetBatchNumbersForItemsInWarehouseAsync(
            ["ZZZ999"], Warehouse, allowCachedSnapshot: true));
    }

    /// <summary>
    /// The guard that keeps this a display-path optimisation. A validation or allocation read must
    /// still go to SAP for the codes it named, or a two-minute-old quantity authorises a line the
    /// warehouse cannot fill.
    /// </summary>
    [Fact]
    public async Task A_movement_path_still_reads_live_and_by_code()
    {
        var sap = new RecordingServiceLayer();
        var client = CreateClient(sap);

        var batches = await client.GetBatchNumbersForItemsInWarehouseAsync(PageCodes, Warehouse);

        // One read per family — CHE, NRI, PIC — all through the one prefix-filtered statement, and
        // between them each code's batches exactly once.
        Assert.Equal(3, sap.ExecutedBatchQueries.Count);
        var statement = Assert.Single(sap.CreatedStatements);
        Assert.Contains("LIKE :prefix", statement, StringComparison.Ordinal);
        Assert.Equal(PageCodes, batches.Select(batch => batch.ItemCode));
    }

    /// <summary>A live read after a snapshot read is still a live read; the cache does not leak across.</summary>
    [Fact]
    public async Task A_snapshot_read_does_not_satisfy_a_later_live_read()
    {
        var sap = new RecordingServiceLayer();
        var client = CreateClient(sap);

        await client.GetBatchNumbersForItemsInWarehouseAsync(["CHE011"], Warehouse, allowCachedSnapshot: true);
        sap.ExecutedBatchQueries.Clear();

        await client.GetBatchNumbersForItemsInWarehouseAsync(["CHE011"], Warehouse);

        Assert.Single(sap.ExecutedBatchQueries);
    }

    [Fact]
    public async Task Asking_about_no_codes_reads_nothing_at_all()
    {
        var sap = new RecordingServiceLayer();
        var client = CreateClient(sap);

        Assert.Empty(await client.GetBatchNumbersForItemsInWarehouseAsync([], Warehouse, allowCachedSnapshot: true));
        Assert.Empty(sap.ExecutedBatchQueries);
    }

    // ── A missing query object is a fault, not an empty warehouse ───────────

    /// <summary>
    /// A query with no rows answers 200 with an empty array, and the paged read ends on the absence of
    /// a nextLink — so a 404 is never how "no batches" or "no more batches" arrives. It means the query
    /// object is gone. Reporting it as an empty warehouse is invisible downstream: the item falls back
    /// to a company-wide quantity that has nothing to do with this warehouse, and drops off the page.
    /// </summary>
    [Fact]
    public async Task A_missing_batch_query_is_an_error_rather_than_an_empty_warehouse()
    {
        var sap = new RecordingServiceLayer { BatchQueryMissing = true };
        var client = CreateClient(sap);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetBatchNumbersForItemsInWarehouseAsync(PageCodes, Warehouse, allowCachedSnapshot: true));
    }

    [Fact]
    public async Task A_missing_batch_query_is_an_error_on_the_live_path_too()
    {
        var sap = new RecordingServiceLayer { BatchQueryMissing = true };
        var client = CreateClient(sap);

        // The live path runs a bound statement, which reports any failed read this way. Its callers
        // catch every exception, so only "it is an error" matters, not which type.
        var error = await Assert.ThrowsAsync<SapReadFailedException>(
            () => client.GetBatchNumbersForItemsInWarehouseAsync(PageCodes, Warehouse));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
    }

    /// <summary>
    /// The subtler half. Losing the query partway through a paged read used to return the pages already
    /// in hand as though they were the whole warehouse — a truncation that understates stock for every
    /// item past the cut, and says nothing.
    /// </summary>
    [Fact]
    public async Task A_query_that_disappears_mid_read_never_returns_a_truncated_warehouse()
    {
        var sap = new RecordingServiceLayer { BatchQueryMissingAfterFirstPage = true };
        var client = CreateClient(sap);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetBatchNumbersForItemsInWarehouseAsync(PageCodes, Warehouse, allowCachedSnapshot: true));
    }

    /// <summary>
    /// A failed read must not be remembered as an answer — otherwise one 404 empties the warehouse for
    /// as long as the snapshot is held.
    /// </summary>
    [Fact]
    public async Task A_failed_snapshot_read_is_not_cached()
    {
        var sap = new RecordingServiceLayer { BatchQueryMissing = true };
        var client = CreateClient(sap);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetBatchNumbersForItemsInWarehouseAsync(["CHE011"], Warehouse, allowCachedSnapshot: true));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetBatchNumbersForItemsInWarehouseAsync(["CHE011"], Warehouse, allowCachedSnapshot: true));

        Assert.Equal(2, sap.ExecutedBatchQueries.Count);
    }

    // ── One read per warehouse at a time, and none without a deadline ───────

    /// <summary>
    /// The moment the two-minute snapshot expires, every catalogue view open on that warehouse finds
    /// it missing at once. Each used to start its own whole-warehouse read, the kind that hangs.
    /// </summary>
    [Fact]
    public async Task Catalogue_views_that_find_the_snapshot_missing_together_share_one_sap_read()
    {
        var sap = new RecordingServiceLayer { ListGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var client = CreateClient(sap);

        var views = Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => client.GetBatchNumbersForItemsInWarehouseAsync(
                PageCodes, "SFX-SNAP", allowCachedSnapshot: true)))
            .ToList();
        await sap.FirstListArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        sap.ListGate.SetResult();
        var results = await Task.WhenAll(views);

        Assert.Single(sap.ExecutedBatchQueries);
        Assert.All(results, batches => Assert.Equal(PageCodes, batches.Select(batch => batch.ItemCode)));
    }

    [Fact]
    public async Task Catalogue_pages_that_find_the_item_codes_missing_together_share_one_sap_read()
    {
        var sap = new RecordingServiceLayer { ListGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var client = CreateClient(sap);

        var pages = Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => client.GetPagedItemsInWarehouseAsync("SFX-CODES", 1, 50)))
            .ToList();
        await sap.FirstListArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        sap.ListGate.SetResult();
        await Task.WhenAll(pages);

        Assert.Single(sap.ExecutedBatchQueries);
    }

    public static TheoryData<string> WholeWarehouseReads =>
        ["batch snapshot", "batches by family", "item codes", "stock quantities"];

    /// <summary>
    /// A read SAP takes and never answers gives its slot back at the stock budget, as every other
    /// stock read already did, rather than holding it for the five-minute client timeout.
    /// </summary>
    [Theory]
    [MemberData(nameof(WholeWarehouseReads))]
    public async Task A_whole_warehouse_read_that_sap_never_answers_gives_up_at_the_stock_budget(string read)
    {
        var sap = new RecordingServiceLayer { HangLists = true };
        var client = CreateClient(sap, stockBudgetSeconds: 5);
        var warehouse = "SFX-HANG-" + read.Replace(' ', '-').ToUpperInvariant();

        Func<Task> call = read switch
        {
            "batch snapshot" => () => client.GetBatchNumbersForItemsInWarehouseAsync(PageCodes, warehouse, allowCachedSnapshot: true),
            "batches by family" => () => client.GetBatchNumbersForItemsInWarehouseAsync(PageCodes, warehouse),
            "item codes" => () => client.GetPagedItemsInWarehouseAsync(warehouse, 1, 50),
            _ => () => client.GetPagedStockQuantitiesInWarehouseAsync(warehouse, 1, 50)
        };

        var clock = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<TimeoutException>(call);

        Assert.Contains("5-second budget", error.Message, StringComparison.Ordinal);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(20));
    }

    private static SAPServiceLayerClient CreateClient(RecordingServiceLayer sap, int stockBudgetSeconds = 60)
    {
        var httpClient = new HttpClient(sap)
        {
            BaseAddress = new Uri("https://sap.invalid/b1s/v1/")
        };

        var services = new ServiceCollection().BuildServiceProvider();

        return new SAPServiceLayerClient(
            httpClient,
            new SingleClientFactory(httpClient),
            Options.Create(new SAPSettings
            {
                ServiceLayerUrl = "https://sap.invalid/b1s/v1/",
                Enabled = true,
                StockSqlRequestTimeoutSeconds = stockBudgetSeconds
            }),
            new StubHostEnvironment(),
            NullLogger<SAPServiceLayerClient>.Instance,
            new MemoryCache(new MemoryCacheOptions()),
            new CacheSyncStateRecorder(
                services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<CacheSyncStateRecorder>.Instance),
            new StubItemUomMappingStore());
    }

    /// <summary>
    /// Serves one batch row per stocked code, and records every stored-query execution so a test can
    /// count round trips. A prefix-filtered statement is answered with only the family it names, so
    /// the live path and the snapshot path return the same rows by different routes.
    /// </summary>
    private sealed class RecordingServiceLayer : HttpMessageHandler
    {
        private static readonly string[] Stocked = ["CHE011", "CHE042", "NRI049", "PIC003"];

        public List<string> CreatedCodes { get; } = [];

        public List<string> CreatedStatements { get; } = [];

        public List<string> ExecutedBatchQueries { get; } = [];

        /// <summary>SAP no longer holds the batch query object, from the very first read.</summary>
        public bool BatchQueryMissing { get; init; }

        /// <summary>
        /// The query object goes missing partway through a paged read: the first page comes back with
        /// rows and a nextLink, and the page it points at is gone.
        /// </summary>
        public bool BatchQueryMissingAfterFirstPage { get; init; }

        /// <summary>Holds every List read until released, so concurrent callers pile up behind it.</summary>
        public TaskCompletionSource? ListGate { get; init; }

        /// <summary>Completes when the first List read reaches SAP.</summary>
        public TaskCompletionSource FirstListArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>SAP takes every List read and never answers it.</summary>
        public bool HangLists { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;

            if (path.EndsWith("/Login", StringComparison.Ordinal))
            {
                return Json("{\"SessionId\":\"test-session\"}");
            }

            if (path.EndsWith("/SQLQueries", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var created = JsonDocument.Parse(body).RootElement;
                lock (CreatedCodes)
                {
                    CreatedCodes.Add(created.GetProperty("SqlCode").GetString()!);
                    CreatedStatements.Add(created.GetProperty("SqlText").GetString()!);
                }

                return Json("{}", HttpStatusCode.Created);
            }

            if (path.Contains("/Items", StringComparison.Ordinal))
            {
                return Json("{\"value\":[]}");
            }

            if (path.EndsWith("/List", StringComparison.Ordinal))
            {
                FirstListArrived.TrySetResult();

                if (HangLists)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                if (ListGate is not null)
                {
                    await ListGate.Task.WaitAsync(cancellationToken);
                }

                var queryCode = ExtractQueryCode(path);
                var isFirstPage = uri.Query.Contains("$skip=0", StringComparison.Ordinal) ||
                                  !uri.Query.Contains("$skip=", StringComparison.Ordinal);

                if (BatchQueryMissing)
                {
                    lock (ExecutedBatchQueries) ExecutedBatchQueries.Add(queryCode);
                    return Json("{}", HttpStatusCode.NotFound);
                }

                if (isFirstPage)
                {
                    lock (ExecutedBatchQueries) ExecutedBatchQueries.Add(queryCode);

                    var rows = Rows(StatementFor(queryCode), Uri.UnescapeDataString(uri.Query));

                    return BatchQueryMissingAfterFirstPage
                        ? Json($"{{\"value\":{rows},\"odata.nextLink\":\"SQLQueries('{queryCode}')/List?$skip=500\"}}")
                        : Json($"{{\"value\":{rows}}}");
                }

                if (BatchQueryMissingAfterFirstPage)
                {
                    return Json("{}", HttpStatusCode.NotFound);
                }

                return Json("{\"value\":[]}");
            }

            // The existence probe. Nothing is stored, so every statement is created once.
            return Json("{}", HttpStatusCode.NotFound);
        }

        /// <summary>The statement stored under a code, so a List read can honour its prefix filter.</summary>
        private string StatementFor(string queryCode)
        {
            lock (CreatedCodes)
            {
                var index = CreatedCodes.LastIndexOf(queryCode);
                return index < 0 ? string.Empty : CreatedStatements[index];
            }
        }

        /// <summary>
        /// One row per stocked code the read selects — all of them, or one family, whether the family
        /// is written into the statement or bound as <c>prefix</c> on the read.
        /// </summary>
        private static string Rows(string statement, string query)
        {
            var codes = Stocked.AsEnumerable();

            var prefix = LikePattern(statement, "LIKE '") ?? LikePattern(query, "prefix='");
            if (prefix is not null)
            {
                codes = codes.Where(code => code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            }

            return "[" + string.Join(",", codes.Select(code =>
                $$"""{"ItemCode":"{{code}}","ItemName":"{{code}} name","BatchNum":"B-{{code}}","InStock":12.0,"WhsCode":"MSA"}""")) + "]";
        }

        /// <summary>The text between <paramref name="marker"/> and the next <c>%</c>, or null.</summary>
        private static string? LikePattern(string text, string marker)
        {
            var start = text.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
            {
                return null;
            }

            var pattern = text[(start + marker.Length)..];
            return pattern[..pattern.IndexOf('%')];
        }

        private static string ExtractQueryCode(string path)
        {
            var open = path.IndexOf('\'');
            var close = path.LastIndexOf('\'');
            return open >= 0 && close > open ? path[(open + 1)..close] : path;
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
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

    private sealed class StubItemUomMappingStore : ISapItemUomMappingStore
    {
        public Task<IReadOnlyDictionary<SapItemUomKey, (string? UoMCode, int UoMEntry)>> GetAsync(
            IReadOnlyCollection<SapItemUomKey> keys,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<SapItemUomKey, (string? UoMCode, int UoMEntry)>>(
                new Dictionary<SapItemUomKey, (string? UoMCode, int UoMEntry)>());

        public Task SaveAsync(
            IReadOnlyCollection<(SapItemUomKey Key, string? UoMCode, int UoMEntry)> mappings,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
