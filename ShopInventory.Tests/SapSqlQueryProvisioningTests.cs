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
/// <see cref="SAPServiceLayerClient"/> keeps its session in statics, so these must not run beside
/// each other or beside anything else that drives the client.
/// </summary>
[CollectionDefinition("SapServiceLayerClient", DisableParallelization = true)]
public sealed class SapServiceLayerClientCollection;

/// <summary>
/// Covers the existence probe in <c>EnsureSqlQueryAsync</c>. Every SQL-backed call used to pay a
/// <c>GET SQLQueries('code')</c> before its execute, which on the common single-page query doubled
/// the SAP round-trips. Skipping it has to stay safe when the statement behind a fixed code
/// changes, and has to give way when SAP stops behaving as though the query is what we recorded.
/// </summary>
[Collection("SapServiceLayerClient")]
public class SapSqlQueryProvisioningTests
{
    private const string Sql = "SELECT \"DocEntry\" FROM ORDR";
    private const string OtherSql = "SELECT \"DocEntry\", \"DocNum\" FROM ORDR";

    [Fact]
    public async Task Repeat_call_with_the_same_statement_does_not_probe_again()
    {
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql);
        await client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql);

        Assert.Equal(1, sap.ProbeCount);
        Assert.Equal(1, sap.CreateCount);
        Assert.Equal(2, sap.ExecuteCount);
    }

    [Fact]
    public async Task Changing_the_statement_behind_a_fixed_code_probes_and_repairs_it()
    {
        // SHOP_-prefixed codes are fixed, not content-addressed, so a release that edits the SQL
        // reuses the code. Trusting the memo on the code alone would run the old statement.
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql);
        await client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", OtherSql);

        Assert.Equal(2, sap.ProbeCount);
        Assert.Equal(1, sap.PatchCount);
        Assert.Equal(OtherSql, sap.StoredSql["SHOP_TEST"]);
    }

    [Fact]
    public async Task A_failed_execution_makes_the_next_call_probe_again()
    {
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql);
        Assert.Equal(1, sap.ProbeCount);

        sap.FailNextExecute = true;
        await Assert.ThrowsAnyAsync<Exception>(
            () => client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql));

        await client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql);

        Assert.Equal(2, sap.ProbeCount);
    }

    /// <summary>
    /// The execute leg was the one SAP call in this client that sent without the transient retry.
    /// One reset handshake two minutes into the sales order vs invoice report's four-minute budget
    /// therefore ended the whole report as a 400, on 2026-08-07, with plenty of budget left to ask
    /// again.
    /// </summary>
    [Fact]
    public async Task A_dropped_connection_during_execution_is_retried()
    {
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql);

        sap.DropNextExecuteConnections = 1;
        var rows = await client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql);

        Assert.Empty(rows);
        Assert.Equal(0, sap.DropNextExecuteConnections);
        Assert.Equal(2, sap.ExecuteCount);
    }

    /// <summary>
    /// The same gap sat on the other two ways this client runs a stored query. Neither answers a
    /// report directly, so both failed quietly: a dropped handshake dropped a whole warehouse out
    /// of the low-stock alerts (QCLAB, QADH and PROYG 2 on 2026-08-07) and would have emptied the
    /// exchange rates.
    /// </summary>
    [Fact]
    public async Task A_dropped_connection_while_reading_stock_is_retried()
    {
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.GetStockQuantitiesInWarehouseAsync("CORMACH");

        sap.DropNextExecuteConnections = 1;
        var stock = await client.GetStockQuantitiesInWarehouseAsync("CORMACH");

        Assert.Empty(stock);
        Assert.Equal(0, sap.DropNextExecuteConnections);
        Assert.Equal(2, sap.ExecuteCount);
    }

    [Fact]
    public async Task A_dropped_connection_while_reading_exchange_rates_is_retried()
    {
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.GetExchangeRatesAsync();

        sap.DropNextExecuteConnections = 1;
        var rates = await client.GetExchangeRatesAsync();

        Assert.Empty(rates);
        Assert.Equal(0, sap.DropNextExecuteConnections);
        Assert.Equal(2, sap.ExecuteCount);
    }

    [Fact]
    public async Task The_ZiG_rate_is_asked_for_by_SAPs_mixed_case_code()
    {
        // ORTT holds "ZiG" and HANA compares it case-sensitively: the old 'ZIG' matched no row.
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.GetExchangeRateAsync("ZIG", new DateTime(2026, 11, 2));

        var sql = sap.StoredSql["SHOP_EXCH_RATE_ZIG"];
        Assert.Contains("T0.\"Currency\" = 'ZiG'", sql);
        Assert.DoesNotContain("'ZIG'", sql);
        Assert.Contains("T0.\"RateDate\" <= '2026-11-02'", sql);
    }

    [Fact]
    public async Task The_latest_rates_are_todays_not_the_furthest_keyed_ahead()
    {
        // SAP keys rates ahead: on 2 Nov 2026 production's latest ZiG row was 30 Nov.
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.GetExchangeRatesAsync();

        var today = ExchangeRateMonitorDates.TodayCat(DateTime.UtcNow).ToString("yyyy-MM-dd");
        Assert.Contains($"T1.\"RateDate\" <= '{today}'", sap.StoredSql["SHOP_EXCH_RATES"]);
    }

    [Fact]
    public async Task SAPs_rate_function_is_read_as_production_answers_it()
    {
        var client = CreateClient(new FakeServiceLayer());

        var keyed = await client.GetCurrencyRateAsync("ZiG", new DateTime(2026, 11, 30));
        var notKeyed = await client.GetCurrencyRateAsync("ZiG", new DateTime(2026, 12, 1));

        Assert.True(keyed.IsKeyed);
        Assert.Equal(30m, keyed.Rate);
        Assert.False(notKeyed.IsKeyed);
        Assert.Equal("Update the exchange rate", notKeyed.NotKeyedMessage);
    }

    [Fact]
    public async Task A_rate_read_that_meets_sap_s_database_down_is_an_outage_not_a_refusal()
    {
        // SAP's envelope on a 500 used to make this "SAP refused the rate", which no retry would clear.
        var client = CreateClient(new FakeServiceLayer { RateDatabaseDown = true });

        var failure = await Assert.ThrowsAsync<SapBackendUnreachableException>(
            () => client.GetCurrencyRateAsync("ZiG", new DateTime(2026, 11, 30)));

        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        Assert.Contains("Couldn't connect to server", failure.Message);
        Assert.True(SapFailureClassifier.IsTransient(failure));
    }

    [Fact]
    public async Task SAPs_currency_settings_are_read_as_USD_quoted_indirectly()
    {
        var settings = await CreateClient(new FakeServiceLayer()).GetCurrencyRateSettingsAsync();

        Assert.Equal("USD", settings.LocalCurrency);
        Assert.True(settings.IndirectQuotation);
        Assert.Equal(30m, settings.ForeignPerLocal(30m));
    }

    [Fact]
    public async Task Price_list_factors_are_read_with_their_base_list_and_currency()
    {
        var lists = await CreateClient(new FakeServiceLayer()).GetPriceListFactorsAsync();

        Assert.Equal(3, lists.Count);
        var list29 = Assert.Single(lists, l => l.PriceListNo == 29);
        Assert.True(list29.IsDerived);
        Assert.Equal(28, list29.BasePriceList);
        Assert.Equal(36m, list29.Factor);
        Assert.Equal("ZiG", list29.Currency);
        Assert.True(list29.Active);
        Assert.False(Assert.Single(lists, l => l.PriceListNo == 28).IsDerived);
        Assert.Equal(13.5m, Assert.Single(lists, l => l.PriceListNo == 31).Factor);
    }

    [Fact]
    public async Task A_rejected_statement_is_not_retried()
    {
        // Retrying is for the transport losing a request, not for SAP answering that it will not
        // run this statement: the second answer would be the same one, three seconds later.
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql);

        sap.FailNextExecute = true;
        await Assert.ThrowsAnyAsync<Exception>(
            () => client.ExecuteRawSqlQueryAsync("SHOP_TEST", "Test query", Sql));

        Assert.Equal(2, sap.ExecuteCount);
    }

    /// <summary>
    /// The race. A first create takes tens of seconds against the real OUQR, so callers arriving
    /// together each used to probe, find nothing, POST, meet "entry already exists" and PATCH.
    /// </summary>
    [Fact]
    public async Task Callers_that_arrive_together_share_one_probe_and_one_create()
    {
        var sap = new FakeServiceLayer { CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var client = CreateClient(sap);

        var callers = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => client.ExecuteRawSqlQueryAsync("SHOP_RACE", "Race query", Sql)))
            .ToList();
        await sap.FirstCreateArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        sap.CreateGate.SetResult();
        await Task.WhenAll(callers);

        Assert.Equal(1, sap.ProbeCount);
        Assert.Equal(1, sap.CreateCount);
        Assert.Equal(0, sap.PatchCount);
        Assert.Equal(10, sap.ExecuteCount);
    }

    /// <summary>
    /// A caller that gives up while the create is in flight must not cut it off for the others, nor
    /// leave SAP half way through committing an object nobody then records.
    /// </summary>
    [Fact]
    public async Task A_caller_that_gives_up_does_not_cut_the_shared_create_short()
    {
        var sap = new FakeServiceLayer { CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var client = CreateClient(sap);
        using var impatient = new CancellationTokenSource();

        var leaving = Task.Run(() => client.ExecuteRawSqlQueryAsync("SHOP_RACE_2", "Race query", Sql, impatient.Token));
        await sap.FirstCreateArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var staying = Task.Run(() => client.ExecuteRawSqlQueryAsync("SHOP_RACE_2", "Race query", Sql));
        await Task.Delay(200);

        impatient.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);

        sap.CreateGate.SetResult();
        await staying;

        Assert.Equal(1, sap.CreateCount);
        Assert.Equal(0, sap.PatchCount);
        Assert.True(sap.StoredSql.ContainsKey("SHOP_RACE_2"));
    }

    [Fact]
    public async Task Distinct_statements_are_each_verified_once()
    {
        var sap = new FakeServiceLayer();
        var client = CreateClient(sap);

        await client.ExecuteScopedRawSqlQueryAsync("RPT", "Report", Sql);
        await client.ExecuteScopedRawSqlQueryAsync("RPT", "Report", OtherSql);
        await client.ExecuteScopedRawSqlQueryAsync("RPT", "Report", Sql);
        await client.ExecuteScopedRawSqlQueryAsync("RPT", "Report", OtherSql);

        // Content-addressed codes differ, so the two statements never contend for one entry.
        Assert.Equal(2, sap.ProbeCount);
        Assert.Equal(2, sap.CreateCount);
        Assert.Equal(0, sap.PatchCount);
        Assert.Equal(4, sap.ExecuteCount);
    }

    private static SAPServiceLayerClient CreateClient(FakeServiceLayer sap)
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
            new StubItemUomMappingStore());
    }

    /// <summary>
    /// Stands in for the Service Layer's SQLQueries endpoint, storing statements by code the way
    /// SAP does so the probe / create / patch decisions are exercised for real.
    /// </summary>
    private sealed class FakeServiceLayer : HttpMessageHandler
    {
        private int _probeCount;
        private int _createCount;
        private int _patchCount;
        private int _executeCount;

        public System.Collections.Concurrent.ConcurrentDictionary<string, string> StoredSql { get; } = new(StringComparer.Ordinal);
        public int ProbeCount => _probeCount;
        public int CreateCount => _createCount;
        public int PatchCount => _patchCount;
        public int ExecuteCount => _executeCount;
        public bool FailNextExecute { get; set; }

        /// <summary>Answers the rate function the way SAP does when it cannot reach HANA.</summary>
        public bool RateDatabaseDown { get; init; }

        /// <summary>Holds every create until released, as a slow POST against a bloated OUQR does.</summary>
        public TaskCompletionSource? CreateGate { get; init; }

        /// <summary>Completes when the first create reaches SAP.</summary>
        public TaskCompletionSource FirstCreateArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// How many further execute requests are answered by dropping the connection instead of a
        /// response, standing in for the TLS handshake SAP resets under load.
        /// </summary>
        public int DropNextExecuteConnections { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;

            if (path.EndsWith("/Login", StringComparison.Ordinal))
            {
                return Json("{\"SessionId\":\"test-session\"}");
            }

            if (path.EndsWith("/SQLQueries", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref _createCount);
                FirstCreateArrived.TrySetResult();
                if (CreateGate is not null)
                {
                    await CreateGate.Task.WaitAsync(cancellationToken);
                }

                var payload = JsonDocument.Parse(await ReadBodyAsync(request, cancellationToken));
                StoredSql[payload.RootElement.GetProperty("SqlCode").GetString()!] =
                    payload.RootElement.GetProperty("SqlText").GetString()!;
                return Json("{}", HttpStatusCode.Created);
            }

            if (ReplayRateCall(path, await ReadBodyAsync(request, cancellationToken)) is { } replayed)
            {
                return replayed;
            }

            var code = ExtractCode(path);

            if (path.EndsWith("/List", StringComparison.Ordinal))
            {
                if (DropNextExecuteConnections > 0)
                {
                    DropNextExecuteConnections--;
                    throw new HttpRequestException(
                        "The SSL connection could not be established, see inner exception.",
                        new IOException("An existing connection was forcibly closed by the remote host."));
                }

                Interlocked.Increment(ref _executeCount);
                if (FailNextExecute)
                {
                    FailNextExecute = false;

                    // Deliberately not a 5xx: this stands for a statement SAP will keep rejecting,
                    // which the execute path must surface rather than retry.
                    return Json("{\"error\":{\"message\":\"boom\"}}", HttpStatusCode.BadRequest);
                }

                return Json("{\"value\":[]}");
            }

            if (request.Method == HttpMethod.Patch)
            {
                Interlocked.Increment(ref _patchCount);
                var payload = JsonDocument.Parse(await ReadBodyAsync(request, cancellationToken));
                StoredSql[code] = payload.RootElement.GetProperty("SqlText").GetString()!;
                return Json("{}", HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Get && query.Contains("SqlText", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _probeCount);
                return StoredSql.TryGetValue(code, out var stored)
                    ? Json(JsonSerializer.Serialize(new { SqlText = stored }))
                    : Json("{}", HttpStatusCode.NotFound);
            }

            return Json("{}", HttpStatusCode.NotFound);
        }

        /// <summary>
        /// Production's answers, as captured from KEFALOS_USD_NEW2 on 2026-11-02: ZiG keyed at 30
        /// through 30 Nov and refused with -4006 from 1 Dec; local currency USD, quoted indirectly.
        /// </summary>
        private HttpResponseMessage? ReplayRateCall(string path, string body)
        {
            if (path.EndsWith("/SBOBobService_GetCurrencyRate", StringComparison.Ordinal))
            {
                if (RateDatabaseDown)
                {
                    return Json("""
                        {
                           "error" : {
                              "code" : 7,
                              "message" : {
                                 "lang" : "en-us",
                                 "value" : "Failed to connect to kfldb port 40020 after 0 ms: Couldn't connect to server"
                              }
                           }
                        }

                        """, HttpStatusCode.InternalServerError);
                }

                var date = JsonDocument.Parse(body).RootElement.GetProperty("Date").GetString()!;
                return string.CompareOrdinal(date, "2026-11-30") <= 0
                    ? Json("30.0")
                    : Json("""
                        {
                           "error" : {
                              "code" : -4006,
                              "message" : {
                                 "lang" : "en-us",
                                 "value" : "Update the exchange rate"
                              }
                           }
                        }

                        """, HttpStatusCode.BadRequest);
            }

            if (path.EndsWith("/CompanyService_GetAdminInfo", StringComparison.Ordinal))
            {
                return Json("{\"ManagingDirector\":null,\"LocalCurrency\":\"USD\",\"SystemCurrency\":\"USD\",\"DirectIndirectRate\":\"tNO\",\"RateAccuracy\":6,\"MultiCurrencyCheck\":\"cc_Block\"}");
            }

            if (path.EndsWith("/PriceLists", StringComparison.Ordinal))
            {
                return Json("{\"value\":[" +
                    "{\"PriceListNo\":28,\"PriceListName\":\"Factory ZiG Pricelist\",\"BasePriceList\":28,\"Factor\":1.0,\"DefaultPrimeCurrency\":\"ZiG\",\"Active\":\"tYES\"}," +
                    "{\"PriceListNo\":29,\"PriceListName\":\"Factory ZiG Pricelist 2024\",\"BasePriceList\":28,\"Factor\":36.0,\"DefaultPrimeCurrency\":\"ZiG\",\"Active\":\"tYES\"}," +
                    "{\"PriceListNo\":31,\"PriceListName\":\"Ok Zim Zig Factor reinvoice\",\"BasePriceList\":30,\"Factor\":13.5,\"DefaultPrimeCurrency\":\"ZiG\",\"Active\":\"tYES\"}" +
                    "]}");
            }

            return null;
        }

        /// <summary>Pulls <c>CODE</c> out of a <c>SQLQueries('CODE')</c> or <c>…/List</c> path.</summary>
        private static string ExtractCode(string path)
        {
            var open = path.IndexOf('\'');
            var close = path.IndexOf('\'', open + 1);
            return open < 0 || close < 0 ? string.Empty : path[(open + 1)..close];
        }

        private static async Task<string> ReadBodyAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);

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
