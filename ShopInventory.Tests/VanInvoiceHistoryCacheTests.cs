using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory;
using ShopInventory.Models;

namespace ShopInventory.Tests;

/// <summary>
/// The van's invoice window is read whole from SAP once, then only topped up with what SAP added
/// since, and read whole again when that is no longer safe: behind the call past the hour, in front of
/// it past the stale limit.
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
        _sap.Gate = (_, token) => release.Task.WaitAsync(token);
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
        _sap.Gate = (_, token) => release.Task.WaitAsync(token);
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

    [Fact]
    public async Task Inside_the_hour_a_window_is_only_topped_up()
    {
        _sap.Holds.Add(Invoice(9001));

        await Read();
        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime - TimeSpan.FromMinutes(1));
        var window = await Read();
        await ReadBehind();

        Assert.False(window.ReadInFull);
        Assert.False(window.ReadWholeBehind);
        Assert.Equal(new int?[] { null, 9001 }, _sap.AskedAfter);
    }

    /// <summary>
    /// A top-up never sees a header edited by hand in SAP, so a window is read whole again once its
    /// full read is <see cref="VanInvoiceHistoryCache.FullReadLifetime"/> old. The call that finds it so
    /// is answered from the top-up, and the whole read runs behind it for the calls after.
    /// </summary>
    /// <remarks>
    /// Reps open their history every 45 to 100 minutes, so on 9 Dec 2026 most calls arrived past the
    /// hour and waited 9 to 30 s for the whole window to be read in front of them.
    /// </remarks>
    [Fact]
    public async Task Past_the_hour_the_call_is_topped_up_and_the_window_is_read_whole_behind_it()
    {
        _sap.Holds.Add(Invoice(9001));
        await Read();

        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime);
        _sap.Holds.Add(Invoice(9002));
        var answered = await Read();
        await ReadBehind();

        Assert.False(answered.ReadInFull);
        Assert.True(answered.ReadWholeBehind);
        Assert.Equal(1, answered.AddedSinceLastRead);
        Assert.Equal([9002, 9001], DocEntries(answered));
        Assert.Equal(new int?[] { null, 9001, null }, _sap.AskedAfter);

        // The read behind is now the held window, and a fresh one: the next call only tops it up.
        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime - TimeSpan.FromMinutes(1));
        var next = await Read();
        await ReadBehind();

        Assert.False(next.ReadWholeBehind);
        Assert.Equal(new int?[] { null, 9001, null, 9002 }, _sap.AskedAfter);
    }

    [Fact]
    public async Task A_hand_edit_in_SAP_reaches_the_call_after_the_read_behind()
    {
        _sap.Holds.Add(Invoice(9001, reference: "PO-1"));
        await Read();

        _sap.Holds[0] = Invoice(9001, reference: "PO-1 corrected");
        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime);
        var past = await Read();
        await ReadBehind();
        var next = await Read();

        Assert.Equal("PO-1", Assert.Single(past.Invoices).NumAtCard);
        Assert.Equal("PO-1 corrected", Assert.Single(next.Invoices).NumAtCard);
    }

    /// <summary>
    /// A window left unread past <see cref="VanInvoiceHistoryCache.StaleServeLimit"/> (nobody asked, or
    /// every read behind failed) is read whole in front of the call, as every call past the hour was.
    /// </summary>
    [Fact]
    public async Task Past_the_stale_limit_the_call_reads_the_window_whole_itself()
    {
        _sap.Holds.Add(Invoice(9001));
        await Read();

        _clock.Advance(VanInvoiceHistoryCache.StaleServeLimit - TimeSpan.FromMinutes(1));
        _sap.FailNextWhole = new HttpRequestException("SAP Service Layer did not answer");
        var stillServed = await Read();
        await ReadBehind();

        _clock.Advance(TimeSpan.FromMinutes(1));
        var whole = await Read();

        Assert.False(stillServed.ReadInFull);
        Assert.True(stillServed.ReadWholeBehind);
        Assert.True(whole.ReadInFull);
        Assert.False(whole.ReadWholeBehind);
        Assert.Equal(new int?[] { null, 9001, null, null }, _sap.AskedAfter);
    }

    [Fact]
    public async Task Calls_past_the_hour_start_one_read_behind_between_them()
    {
        _sap.Holds.Add(Invoice(9001));
        await Read();

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sap.Gate = (after, token) => after is null ? release.Task.WaitAsync(token) : Task.CompletedTask;
        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime);

        var answers = new List<VanInvoiceWindow>();
        for (var call = 0; call < 3; call++)
        {
            answers.Add(await Read());
        }

        release.SetResult();
        await ReadBehind();

        // The read behind is started on the thread pool, so only the counts are certain, not the order.
        Assert.All(answers, answer => Assert.True(answer.ReadWholeBehind));
        Assert.Equal(2, _sap.AskedAfter.Count(after => after is null));
        Assert.Equal(3, _sap.AskedAfter.Count(after => after == 9001));
    }

    [Fact]
    public async Task A_failed_read_behind_leaves_the_held_window_and_the_next_call_tries_again()
    {
        _sap.Holds.Add(Invoice(9001));
        await Read();

        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime);
        _sap.FailNextWhole = new HttpRequestException("SAP Service Layer did not answer");
        var answered = await Read();
        await ReadBehind();

        _sap.Holds.Add(Invoice(9002));
        var next = await Read();
        await ReadBehind();
        var after = await Read();

        Assert.Equal([9001], DocEntries(answered));
        Assert.False(next.ReadInFull);
        Assert.True(next.ReadWholeBehind);
        Assert.Equal([9002, 9001], DocEntries(next));
        Assert.False(after.ReadWholeBehind);
        Assert.Equal(new int?[] { null, 9001, null, 9001, null, 9002 }, _sap.AskedAfter);
    }

    /// <summary>
    /// The read behind and a call's top-up can overlap. The top-up that finishes last must not put the
    /// older window back over the newer full read, or the next call would read it whole all over again.
    /// </summary>
    [Fact]
    public async Task A_top_up_that_finishes_after_the_read_behind_does_not_put_the_older_window_back()
    {
        _sap.Holds.Add(Invoice(9001));
        await Read();

        var readBehindAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readBehind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var topUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var topUpsLetThrough = 1;
        _sap.Gate = (after, token) =>
        {
            if (after is null)
            {
                readBehindAsked.TrySetResult();
                return readBehind.Task.WaitAsync(token);
            }

            return Interlocked.Decrement(ref topUpsLetThrough) >= 0 ? Task.CompletedTask : topUp.Task.WaitAsync(token);
        };

        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime);
        var past = await Read();
        await readBehindAsked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _sap.Holds.Add(Invoice(9002));
        var overlapping = Read();

        readBehind.SetResult();
        await ReadBehind();
        topUp.SetResult();
        var overlapped = await overlapping;

        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime - TimeSpan.FromMinutes(1));
        var next = await Read();
        await ReadBehind();

        Assert.True(past.ReadWholeBehind);
        Assert.Equal([9002, 9001], DocEntries(overlapped));
        Assert.False(overlapped.ReadWholeBehind);
        Assert.False(next.ReadWholeBehind);
        Assert.Equal([9002, 9001], DocEntries(next));
        Assert.Equal(new int?[] { null, 9001, null, 9001, 9002 }, _sap.AskedAfter);
    }

    /// <summary>
    /// The held window was read whole under the ceiling and topped up since, so it holds every invoice;
    /// a read behind that stops at the ceiling holds fewer, and is not kept in its place.
    /// </summary>
    [Fact]
    public async Task A_read_behind_that_reaches_the_ceiling_leaves_the_held_window()
    {
        _sap.Holds.AddRange([Invoice(9001), Invoice(9002)]);
        await Read(ceiling: 3);

        _sap.Holds.AddRange([Invoice(9003), Invoice(9004)]);
        _clock.Advance(VanInvoiceHistoryCache.FullReadLifetime);
        var past = await Read(ceiling: 3);
        await ReadBehind();
        var next = await Read(ceiling: 3);
        await ReadBehind();

        Assert.All([past, next], window =>
        {
            Assert.False(window.ReadInFull);
            Assert.True(window.HitCeiling);
            Assert.True(window.ReadWholeBehind);
            Assert.Equal([9004, 9003, 9002], DocEntries(window));
        });
        Assert.Equal(new int?[] { null, 9002, null, 9004, null }, _sap.AskedAfter);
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

        _sap.Holds.AddRange(Enumerable.Range(9002, TopUpCeiling).Select(docEntry => Invoice(docEntry)));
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

    private Task ReadBehind() =>
        _cache.ReadBehindOf(VanInvoiceHistoryCache.KeyFor(Van, From, To)).WaitAsync(TimeSpan.FromSeconds(10));

    private static Invoice Invoice(int docEntry, string? reference = null) => new()
    {
        DocEntry = docEntry,
        DocNum = docEntry - 5000,
        CardCode = Van,
        DocDate = "2026-08-20",
        DocCurrency = "USD",
        NumAtCard = reference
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

        /// <summary>Awaited before answering, with the DocEntry asked after and the token the read was given.</summary>
        public Func<int?, CancellationToken, Task>? Gate { get; set; }

        /// <summary>Thrown by the next read instead of answering.</summary>
        public Exception? FailNext { get; set; }

        /// <summary>Thrown by the next read of the whole window instead of answering.</summary>
        public Exception? FailNextWhole { get; set; }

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
                await gate(afterDocEntry, cancellationToken);
            }

            if (FailNext is { } failure)
            {
                FailNext = null;
                throw failure;
            }

            if (afterDocEntry is null && FailNextWhole is { } wholeFailure)
            {
                FailNextWhole = null;
                throw wholeFailure;
            }

            List<Invoice> holds;
            lock (_sync) { holds = Holds.ToList(); }

            return holds
                .Where(invoice => afterDocEntry is null || invoice.DocEntry > afterDocEntry)
                .OrderByDescending(invoice => invoice.DocEntry)
                .Take(top)
                .ToList();
        }
    }
}
