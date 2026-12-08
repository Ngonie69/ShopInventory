using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory;
using ShopInventory.Models;

namespace ShopInventory.Tests;

/// <summary>
/// The van's invoice window is read whole from SAP once, then only topped up with what SAP added
/// since, and read whole again when that is no longer safe.
/// </summary>
/// <remarks>
/// The handset asked for the same seven days hundreds of times a day, and every call read all of
/// them from SAP, lines and all, a hundred at a time. These pin what makes the cheaper read a true
/// one: what it asks SAP for, when it falls back to the whole window, and that a read nobody waited
/// for is still kept.
/// </remarks>
public sealed class VanInvoiceHistoryCacheTests : IDisposable
{
    private const string Van = "C-VAN-014";
    private const int Ceiling = 500;
    private const int TopUpCeiling = VanInvoiceHistoryCache.TopUpCeiling;

    private static readonly DateTime From = new(2026, 8, 17);
    private static readonly DateTime To = new(2026, 8, 23);

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly ManualClock _clock = new();
    private readonly FakeSap _sap = new();
    private readonly VanInvoiceHistoryCache _cache;

    public VanInvoiceHistoryCacheTests()
    {
        _cache = new VanInvoiceHistoryCache(_memory, _clock, NullLogger<VanInvoiceHistoryCache>.Instance);
    }

    public void Dispose() => _memory.Dispose();

    [Fact]
    public async Task A_later_read_asks_SAP_only_for_what_was_added_after_the_newest_held()
    {
        _sap.Holds.AddRange([Invoice(9001), Invoice(9003)]);

        var first = await Read();
        _sap.Holds.Add(Invoice(9004));
        var second = await Read();

        Assert.Equal(new (int?, int)[] { (null, Ceiling), (9003, TopUpCeiling) }, _sap.Asked);
        Assert.True(first.ReadInFull);
        Assert.False(second.ReadInFull);
        Assert.Equal(1, second.AddedSinceLastRead);
        Assert.Equal([9004, 9003, 9001], DocEntries(second));
    }

    [Fact]
    public async Task Reads_that_arrive_together_share_one_SAP_read()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sap.Gate = token => release.Task.WaitAsync(token);
        _sap.Holds.Add(Invoice(9001));

        var readers = Enumerable.Range(0, 5).Select(_ => Read()).ToList();
        release.SetResult();
        var windows = await Task.WhenAll(readers);

        Assert.Single(_sap.Asked);
        Assert.All(windows, window => Assert.Equal([9001], DocEntries(window)));
    }

    /// <summary>
    /// A rep who gives up on a slow history and taps again is not sent back to the start.
    /// </summary>
    /// <remarks>
    /// The API logs held 114 of these calls given up by the handset. Each full read it walked away
    /// from was cancelled with it and thrown away, so the retry read the whole window again and was
    /// as slow as the one abandoned. Here the read runs on its own budget: the retry joins it, and
    /// the read after that is a top-up.
    /// </remarks>
    [Fact]
    public async Task A_read_its_caller_gave_up_on_is_finished_and_kept()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sap.Gate = token => release.Task.WaitAsync(token);
        _sap.Holds.Add(Invoice(9001));
        using var givingUp = new CancellationTokenSource();

        var abandoned = Read(givingUp.Token);
        givingUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        var retry = Read();
        release.SetResult();
        var retried = await retry;
        Assert.Equal([9001], DocEntries(retried));

        var later = await Read();
        Assert.False(later.ReadInFull);
        Assert.Equal(new int?[] { null, 9001 }, _sap.AskedAfter);
    }

    /// <summary>
    /// A top-up never sees a header edited by hand in SAP, so the window is read whole again once
    /// its full read is <see cref="VanInvoiceHistoryCache.FullReadLifetime"/> old, however often it
    /// was topped up in between.
    /// </summary>
    [Fact]
    public async Task A_window_is_read_whole_again_once_its_full_read_is_an_hour_old()
    {
        _sap.Holds.Add(Invoice(9001));

        await Read();
        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime - TimeSpan.FromMinutes(1));
        var toppedUp = await Read();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var whole = await Read();

        Assert.False(toppedUp.ReadInFull);
        Assert.True(whole.ReadInFull);
        Assert.Equal(new int?[] { null, 9001, null }, _sap.AskedAfter);
    }

    /// <summary>
    /// A full read that comes back with as many invoices as were asked for may have left older ones
    /// behind it, and a top-up only ever looks forward, so that window is never held.
    /// </summary>
    [Fact]
    public async Task A_window_that_fills_the_ceiling_is_read_whole_every_time()
    {
        _sap.Holds.AddRange([Invoice(9001), Invoice(9002), Invoice(9003)]);

        var first = await Read(ceiling: 3);
        var second = await Read(ceiling: 3);

        Assert.All([first, second], window =>
        {
            Assert.True(window.ReadInFull);
            Assert.True(window.HitCeiling);
        });
        Assert.Equal(new int?[] { null, null }, _sap.AskedAfter);
    }

    [Fact]
    public async Task A_topped_up_window_that_outgrows_the_ceiling_lists_the_newest_and_says_so()
    {
        _sap.Holds.AddRange([Invoice(9001), Invoice(9002)]);
        await Read(ceiling: 3);

        _sap.Holds.AddRange([Invoice(9003), Invoice(9004)]);
        var window = await Read(ceiling: 3);

        Assert.False(window.ReadInFull);
        Assert.True(window.HitCeiling);
        Assert.Equal([9004, 9003, 9002], DocEntries(window));
    }

    /// <summary>
    /// A top-up that fills its page cannot say whether more arrived behind it, so the window is read
    /// whole rather than paged through a hundred at a time from here.
    /// </summary>
    [Fact]
    public async Task A_top_up_that_fills_its_page_reads_the_window_whole_again()
    {
        _sap.Holds.Add(Invoice(9001));
        await Read();

        _sap.Holds.AddRange(Enumerable.Range(9002, TopUpCeiling).Select(Invoice));
        var window = await Read();

        Assert.True(window.ReadInFull);
        Assert.Equal(TopUpCeiling + 1, window.Invoices.Count);
        Assert.Equal(new int?[] { null, 9001, null }, _sap.AskedAfter);
    }

    [Fact]
    public async Task A_failed_read_is_not_kept_and_the_next_read_starts_again()
    {
        _sap.Holds.Add(Invoice(9001));
        _sap.FailNext = new HttpRequestException("SAP Service Layer did not answer");

        await Assert.ThrowsAsync<HttpRequestException>(() => Read());
        var window = await Read();

        Assert.True(window.ReadInFull);
        Assert.Equal([9001], DocEntries(window));
        Assert.Equal(new int?[] { null, null }, _sap.AskedAfter);
    }

    [Fact]
    public async Task A_failed_top_up_leaves_the_held_window_to_be_topped_up_again()
    {
        _sap.Holds.Add(Invoice(9001));
        await Read();

        _sap.Holds.Add(Invoice(9002));
        _sap.FailNext = new HttpRequestException("SAP Service Layer did not answer");
        await Assert.ThrowsAsync<HttpRequestException>(() => Read());
        var window = await Read();

        Assert.False(window.ReadInFull);
        Assert.Equal([9002, 9001], DocEntries(window));
        Assert.Equal(new int?[] { null, 9001, 9001 }, _sap.AskedAfter);
    }

    [Fact]
    public async Task Each_van_and_each_span_of_days_is_held_apart()
    {
        _sap.Holds.Add(Invoice(9001));

        await Read();
        await Read(to: To.AddDays(1));
        await Read(cardCode: "C-VAN-015");

        Assert.Equal(new int?[] { null, null, null }, _sap.AskedAfter);
    }

    private Task<VanInvoiceWindow> Read(
        CancellationToken cancellationToken = default,
        int ceiling = Ceiling,
        string cardCode = Van,
        DateTime? to = null) =>
        _cache.ReadAsync(cardCode, From, to ?? To, ceiling, _sap.Read, cancellationToken);

    private static Invoice Invoice(int docEntry) => new()
    {
        DocEntry = docEntry,
        DocNum = docEntry - 5000,
        CardCode = Van,
        DocDate = "2026-08-20",
        DocCurrency = "USD"
    };

    private static int[] DocEntries(VanInvoiceWindow window) =>
        window.Invoices.Select(invoice => invoice.DocEntry).ToArray();

    /// <summary>
    /// SAP's invoice read as the cache sees it: newest first, after a DocEntry when one is given, and
    /// no more than asked for.
    /// </summary>
    private sealed class FakeSap
    {
        private readonly object _sync = new();
        private readonly List<(int? After, int Top)> _asked = [];

        public List<Invoice> Holds { get; } = [];

        /// <summary>Awaited before answering, on the token the read was given.</summary>
        public Func<CancellationToken, Task>? Gate { get; set; }

        /// <summary>Thrown by the next read instead of answering.</summary>
        public Exception? FailNext { get; set; }

        public IReadOnlyList<(int? After, int Top)> Asked
        {
            get { lock (_sync) { return _asked.ToList(); } }
        }

        public IEnumerable<int?> AskedAfter => Asked.Select(asked => asked.After);

        public async Task<List<Invoice>> Read(int? afterDocEntry, int top, CancellationToken cancellationToken)
        {
            lock (_sync) { _asked.Add((afterDocEntry, top)); }

            if (Gate is { } gate)
            {
                await gate(cancellationToken);
            }

            if (FailNext is { } failure)
            {
                FailNext = null;
                throw failure;
            }

            return Holds
                .Where(invoice => afterDocEntry is null || invoice.DocEntry > afterDocEntry)
                .OrderByDescending(invoice => invoice.DocEntry)
                .Take(top)
                .ToList();
        }
    }
}
