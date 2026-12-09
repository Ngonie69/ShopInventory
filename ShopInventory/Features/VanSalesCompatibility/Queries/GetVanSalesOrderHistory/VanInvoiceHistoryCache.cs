using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using ShopInventory.Common;
using ShopInventory.Models;

namespace ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory;

/// <summary>
/// Holds each van's invoice window after the first read, and on every later read asks SAP only for
/// the invoices added since.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why.</b> The handset's invoice history was the slowest route this API served. Between 6 Nov and
/// 6 Dec 2026 IIS logged 15,550 calls averaging 9.4 s, and two in three took more than 5 s: 40 hours of
/// reps waiting. Every call read the whole window from SAP again, up to 500 invoices with their lines,
/// a hundred at a time, one page after another, though almost nothing in that window had changed since
/// the van's last call.
/// </para>
/// <para>
/// <b>Why a top-up is enough.</b> Nothing the history shows of a posted invoice changes in SAP: number,
/// dates, customer, currency, totals and lines are fixed once it is added. Credits and fiscal receipts
/// change, but the handler reads those from this database on every call, not from here. What does
/// change is that new invoices arrive, a backdated one included, and SAP gives each the next DocEntry.
/// So "the invoices in this window with a DocEntry above the highest one held" is exactly what is
/// missing. That read is one small page, usually empty.
/// </para>
/// <para>
/// <b>What <see cref="FullReadLifetime"/> bounds.</b> Two things a top-up cannot see. A header edited
/// by hand in SAP after posting (customer reference, due date) shows its old value until the window is
/// next read whole. And the top-up assumes invoices become visible in DocEntry order. SAP takes the
/// number inside the transaction that adds the document, so that should hold; if it ever did not, an
/// invoice could be skipped until the next full read brings it back.
/// </para>
/// <para>
/// <b>Read whole behind the call, not in front of it.</b> Once its full read is
/// <see cref="FullReadLifetime"/> old, a window is still answered from memory and a top-up, and is read
/// whole again in the background for the calls after it. Reps open their history every 45 to 100
/// minutes, so most calls used to arrive after the hour and wait for the whole window: on 9 Dec 2026,
/// 42 of the 62 calls slower than a second re-read a window this process already held, 9 to 30 s each
/// at about 60 ms an invoice. Now the rep waits for the top-up. A hand edit in SAP reaches the handset
/// one call later than it did. Past <see cref="StaleServeLimit"/> the call reads the window whole
/// itself, as every call past the hour used to.
/// </para>
/// <para>
/// <b>Joined and detached.</b> Calls for one window run one at a time, and a call that arrives while
/// one is running waits for it instead of starting another. The read runs on its own time budget
/// rather than the caller's token, as <see cref="SingleFlight"/> does everywhere. In the two weeks of
/// API logs read, 114 of these calls were given up by the caller, and the full read each walked away
/// from was thrown away, so its retry started again from nothing. Now the read finishes, is kept, and
/// the retry is a top-up.
/// </para>
/// <para>
/// The read behind runs apart from the calls, at most one per window, so a top-up can overlap it. That
/// is safe for the same reason a top-up is enough. The re-read window's watermark is the highest
/// DocEntry the re-read saw, so an invoice that arrived after it started is above it and the next
/// top-up brings it in. A window is never replaced by one whose full read is older, so a top-up that
/// finishes after the re-read does not put the old window back.
/// </para>
/// <para>
/// A window that reaches the ceiling on a call's full read is never kept. Its oldest invoices were never
/// read, and a top-up cannot fill them in, so it is read whole every time, as before. A read behind
/// that reaches the ceiling leaves the held window alone: that window was read whole under the ceiling
/// and has been topped up since, so it is complete, and the re-read is not.
/// </para>
/// <para>
/// Held invoices are shared by every call that reads them. They are never changed after SAP returns
/// them, and nothing downstream may change them either.
/// </para>
/// </remarks>
public sealed class VanInvoiceHistoryCache(
    IMemoryCache memoryCache,
    TimeProvider timeProvider,
    ILogger<VanInvoiceHistoryCache> logger)
{
    /// <summary>How old a window's full read may be before it is read whole again, behind the call.</summary>
    /// <remarks>
    /// The route took about 500 calls a working day across the fleet, so a van's window is usually
    /// asked for again within an hour or two. An hour keeps a hand edit in SAP within about one call of
    /// the hour that follows it.
    /// </remarks>
    internal static readonly TimeSpan FullReadLifetime = TimeSpan.FromMinutes(60);

    /// <summary>
    /// How old a window's full read may be and still answer a call from memory while it is read whole
    /// again behind the call.
    /// </summary>
    /// <remarks>
    /// A read behind takes seconds, so a window normally outlives the hour by a single call. This bounds
    /// the rest: a read behind that SAP keeps refusing, or a van nobody asked about all afternoon. Past
    /// it the caller waits for the full read.
    /// </remarks>
    internal static readonly TimeSpan StaleServeLimit = TimeSpan.FromHours(4);

    /// <summary>The most invoices one top-up asks for.</summary>
    /// <remarks>
    /// One page of SAP's lines paging. A top-up that fills it means more arrived than a van raises in a
    /// day, so the window is read whole again rather than paged through here.
    /// </remarks>
    internal const int TopUpCeiling = 100;

    /// <summary>The budget for a full read, which may take five pages of SAP's lines paging.</summary>
    internal static readonly TimeSpan FullReadBudget = TimeSpan.FromMinutes(2);

    /// <summary>The budget for a top-up, one page at most.</summary>
    internal static readonly TimeSpan TopUpBudget = TimeSpan.FromSeconds(60);

    private readonly SingleFlight _reads = new();
    private readonly ConcurrentDictionary<string, Lazy<Task>> _readsBehind = new(StringComparer.Ordinal);
    private readonly Lock _keepGate = new();

    /// <summary>
    /// The invoices <paramref name="cardCode"/> holds between <paramref name="fromDate"/> and
    /// <paramref name="toDate"/>, newest first.
    /// </summary>
    /// <param name="cardCode">The business partner, exactly as SAP is asked for it.</param>
    /// <param name="fromDate">The window's first document date.</param>
    /// <param name="toDate">The window's last document date.</param>
    /// <param name="ceiling">The most invoices a window may list.</param>
    /// <param name="read">
    /// How to ask SAP for the window, or for what it gained after a DocEntry. It may be called after the
    /// call that gave it has ended, by the read behind.
    /// </param>
    /// <param name="cancellationToken">Stops this caller waiting. The read itself carries on.</param>
    public Task<VanInvoiceWindow> ReadAsync(
        string cardCode,
        DateTime fromDate,
        DateTime toDate,
        int ceiling,
        VanInvoiceWindowRead read,
        CancellationToken cancellationToken)
    {
        var key = KeyFor(cardCode, fromDate, toDate);
        return _reads.JoinAsync(key, () => RefreshAsync(key, ceiling, read), cancellationToken);
    }

    internal static string KeyFor(string cardCode, DateTime fromDate, DateTime toDate) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"van-invoice-history|{cardCode}|{fromDate:yyyy-MM-dd}|{toDate:yyyy-MM-dd}");

    /// <summary>The read behind running for <paramref name="key"/>, or a finished task when none is. For tests.</summary>
    internal Task ReadBehindOf(string key) =>
        _readsBehind.TryGetValue(key, out var flight) ? flight.Value : Task.CompletedTask;

    private async Task<VanInvoiceWindow> RefreshAsync(string key, int ceiling, VanInvoiceWindowRead read)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        if (memoryCache.TryGetValue(key, out HeldWindow? held)
            && held is not null
            && now - held.ReadInFullAtUtc < StaleServeLimit)
        {
            using var topUpBudget = new CancellationTokenSource(TopUpBudget);
            var added = await read(held.Watermark, TopUpCeiling, topUpBudget.Token);

            if (added.Count < TopUpCeiling)
            {
                var toppedUp = held.With(added);

                // What is held now: this window, or a newer full read that landed while the top-up was out.
                var kept = Keep(key, toppedUp, now);
                var readWholeBehind = now - kept.ReadInFullAtUtc >= FullReadLifetime;
                if (readWholeBehind)
                {
                    ReadWholeBehind(key, ceiling, read);
                }

                return toppedUp.Answer(ceiling, readInFull: false, added.Count, readWholeBehind);
            }

            logger.LogInformation(
                "{Added} or more invoices arrived in {HistoryKey} since it was last read, so it is read whole again",
                added.Count,
                key);
        }

        using var budget = new CancellationTokenSource(FullReadBudget);
        var invoices = await read(null, ceiling, budget.Token);
        var window = HeldWindow.From(invoices, now);

        if (invoices.Count < ceiling)
        {
            Keep(key, window, now);
        }
        else
        {
            lock (_keepGate)
            {
                memoryCache.Remove(key);
            }
        }

        return window.Answer(ceiling, readInFull: true, addedSinceLastRead: 0, readWholeBehind: false);
    }

    /// <summary>Starts reading <paramref name="key"/> whole in the background, unless that is already running.</summary>
    private void ReadWholeBehind(string key, int ceiling, VanInvoiceWindowRead read)
    {
        Lazy<Task> flight = null!;
        flight = new Lazy<Task>(() => Task.Run(async () =>
        {
            try
            {
                await ReadWholeAsync(key, ceiling, read);
            }
            finally
            {
                // Only this flight: a later one under the same key must not be dropped by this one ending.
                _readsBehind.TryRemove(new KeyValuePair<string, Lazy<Task>>(key, flight));
            }
        }));

        _ = _readsBehind.GetOrAdd(key, flight).Value;
    }

    /// <summary>The read behind itself. It never throws: a failure leaves the held window to be topped up.</summary>
    private async Task ReadWholeAsync(string key, int ceiling, VanInvoiceWindowRead read)
    {
        // Stamped with when the read began, so whatever arrived while it ran counts as after it.
        var startedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
        var started = Stopwatch.GetTimestamp();

        try
        {
            using var budget = new CancellationTokenSource(FullReadBudget);
            var invoices = await read(null, ceiling, budget.Token);

            if (invoices.Count >= ceiling)
            {
                logger.LogWarning(
                    "Reading {HistoryKey} whole behind the call reached the {Ceiling} invoice ceiling, so the held window, topped up since its last full read, is kept instead",
                    key,
                    ceiling);
                return;
            }

            Keep(key, HeldWindow.From(invoices, startedAtUtc), timeProvider.GetUtcNow().UtcDateTime);

            logger.LogInformation(
                "Read {HistoryKey} whole behind the call: {InvoiceCount} invoices in {ElapsedMs:F0} ms",
                key,
                invoices.Count,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Could not read {HistoryKey} whole behind the call after {ElapsedMs:F0} ms; the held window stays and the next call tries again",
                key,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>
    /// Holds <paramref name="window"/> unless a newer full read of the same window is already held, and
    /// returns whichever is held afterwards.
    /// </summary>
    private HeldWindow Keep(string key, HeldWindow window, DateTime now)
    {
        lock (_keepGate)
        {
            if (memoryCache.TryGetValue(key, out HeldWindow? current)
                && current is not null
                && current.ReadInFullAtUtc > window.ReadInFullAtUtc)
            {
                return current;
            }

            // Relative to the cache's own clock: the age check above uses this class's clock, and the
            // expiry here only has to let go of the memory around the time that check would refuse it.
            var remaining = window.ReadInFullAtUtc + StaleServeLimit - now;
            if (remaining <= TimeSpan.Zero)
            {
                memoryCache.Remove(key);
                return window;
            }

            memoryCache.Set(key, window, remaining);
            return window;
        }
    }

    /// <summary>
    /// A window as last read: its invoices newest first, the highest DocEntry among them, and when the
    /// whole window was last read.
    /// </summary>
    private sealed record HeldWindow(IReadOnlyList<Invoice> Invoices, int Watermark, DateTime ReadInFullAtUtc)
    {
        public static HeldWindow From(IReadOnlyCollection<Invoice> invoices, DateTime readInFullAtUtc) =>
            new(NewestFirst(invoices), HighestDocEntry(invoices, 0), readInFullAtUtc);

        public HeldWindow With(IReadOnlyCollection<Invoice> added)
        {
            if (added.Count == 0)
            {
                return this;
            }

            // The top-up's copy wins a DocEntry both hold. It is the newer read of the same document.
            var byDocEntry = Invoices.ToDictionary(invoice => invoice.DocEntry);
            foreach (var invoice in added)
            {
                byDocEntry[invoice.DocEntry] = invoice;
            }

            return this with
            {
                Invoices = NewestFirst(byDocEntry.Values),
                Watermark = HighestDocEntry(added, Watermark)
            };
        }

        public VanInvoiceWindow Answer(int ceiling, bool readInFull, int addedSinceLastRead, bool readWholeBehind) =>
            new(
                Invoices.Take(ceiling).ToList(),
                readInFull,
                addedSinceLastRead,
                // A full read that fills the ceiling may have left invoices behind it. A topped-up one
                // is only held when its full read did not, so it is short only once it outgrows it.
                HitCeiling: readInFull ? Invoices.Count >= ceiling : Invoices.Count > ceiling,
                readWholeBehind);

        private static IReadOnlyList<Invoice> NewestFirst(IEnumerable<Invoice> invoices) =>
            invoices
                .DistinctBy(invoice => invoice.DocEntry)
                .OrderByDescending(invoice => invoice.DocEntry)
                .ToList();

        private static int HighestDocEntry(IEnumerable<Invoice> invoices, int floor) =>
            Math.Max(floor, invoices.Select(invoice => invoice.DocEntry).DefaultIfEmpty(floor).Max());
    }
}
