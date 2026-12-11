using System.Text.Json;
using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Idempotency;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Stock;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.CreateDesktopSale;
using ShopInventory.Hubs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// A till sale is checked against SAP's own batch stock before it is taken and fiscalised.
/// </summary>
/// <remarks>
/// The first test is the sale that made this exist. KEF-FAC-20260915-8F904ECE7543 at KEFSHOP sold 22 of
/// an item. The ledger said there were enough; SAP held 21 in batches. The sale was fiscalised in the
/// request, and only the posting job, afterwards, found SAP short — six times, with the ZIMRA receipt
/// already printed. The ledger is deliberately generous in these tests: every refusal here is SAP's.
/// </remarks>
public sealed partial class CounterSapStockCheckTests : IDisposable
{
    private const string Shop = "KEFSHOP";
    private const string Cheese = "ICA004";

    /// <summary>A second batch-managed item, for sales whose batches can be read together.</summary>
    private const string Feta = "ICA005";

    private const string Container = "CON020";
    private const string Lid = "CON021";

    private static readonly Guid TillUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    private readonly DailyStockSettings _settings = new()
    {
        MonitoredWarehouses = [Shop],
        ReconcileWarehouses = [Shop]
    };

    /// <summary>SAP's batches of <see cref="Cheese"/> at the shop.</summary>
    private readonly List<(string Batch, decimal Quantity)> _sapBatches = [];

    /// <summary>
    /// SAP's issuable quantity of <see cref="Container"/>, which is not batch-managed. Null means SAP
    /// does not carry it in this warehouse at all.
    /// </summary>
    private decimal? _sapContainerStock;

    private Func<CancellationToken, Task<List<BatchNumber>>>? _batchRead;
    private Func<CancellationToken, Task<List<StockQuantityDto>>>? _stockRead;
    private Exception? _itemReadFailure;
    private int _batchReads;
    private int _stockReads;

    /// <summary>
    /// SAP's answer to reading several items' batches at once. Unset, it answers null, as the client
    /// does before its query is set up, so each line reads its own.
    /// </summary>
    private Func<IReadOnlyCollection<string>, CancellationToken, Task<List<BatchNumber>?>>? _itemSetRead;
    private int _itemSetReads;
    private readonly List<string> _itemSetAsked = [];

    /// <summary>The posting date the next <see cref="SellAsync"/> asks for; null asks for none.</summary>
    private string? _postingDate;

    /// <summary>The clock the trading cut-off reads. Real unless a test is about the cut-off.</summary>
    private TimeProvider _clock = TimeProvider.System;

    /// <summary>The clock the skip window after a timeout reads; tests move it on by hand.</summary>
    private readonly MovableClock _backoffClock = new(new DateTimeOffset(2026, 11, 4, 13, 0, 0, TimeSpan.Zero));

    /// <summary>One per test, as there is one per API process: it has to outlive a single sale.</summary>
    private readonly CounterSapCheckBackoff _backoff;

    public CounterSapStockCheckTests()
    {
        _backoff = new CounterSapCheckBackoff(_backoffClock);
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        _context = new SnapshotSqliteContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(_connection)
                .Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ---------------------------------------------------------------
    // The check
    // ---------------------------------------------------------------

    [Fact]
    public async Task The_sale_SAP_could_not_supply_is_refused_before_it_is_taken()
    {
        _sapBatches.Add(("B1", 21m));

        var result = await CheckAsync(Line(Cheese, 22m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SapStockShort", result.FirstError.Code);
        Assert.Contains("ICA004: 22 on this sale, only 21 left in SAP at KEFSHOP", result.FirstError.Description);
        Assert.Contains("nothing was sold", result.FirstError.Description);
    }

    /// <summary>
    /// A Validation error answers 400. The till shows the server's reason only for a 400 or 422 — a 409
    /// reaches the cashier as "it may or may not have been created", which is exactly wrong here.
    /// </summary>
    [Fact]
    public async Task A_refusal_is_a_400_so_the_till_shows_the_cashier_why()
    {
        _sapBatches.Add(("B1", 21m));

        var short_ = await CheckAsync(Line(Cheese, 22m));

        Assert.Equal(ErrorType.Validation, short_.FirstError.Type);
    }

    [Fact]
    public async Task A_sale_SAP_can_supply_passes()
    {
        _sapBatches.Add(("B1", 15m));
        _sapBatches.Add(("B2", 10m));

        var result = await CheckAsync(Line(Cheese, 22m));

        Assert.False(result.IsError);
    }

    [Fact]
    public async Task Two_lines_of_the_same_item_are_one_demand_on_SAP()
    {
        _sapBatches.Add(("B1", 21m));

        var result = await CheckAsync(Line(Cheese, 10m), Line(Cheese, 12m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SapStockShort", result.FirstError.Code);
    }

    /// <summary>
    /// Five sold a minute ago and not posted yet. SAP still shows them, and that sale's post will take
    /// them before this one's does, so this sale can have 16, not 21.
    /// </summary>
    [Fact]
    public async Task Stock_already_sold_and_not_yet_in_SAP_is_set_aside()
    {
        _sapBatches.Add(("B1", 21m));
        await SeedSaleAsync(Cheese, 5m, DesktopSaleConsolidationStatus.Pending);

        var refused = await CheckAsync(Line(Cheese, 17m));
        var allowed = await CheckAsync(Line(Cheese, 16m));

        Assert.True(refused.IsError);
        Assert.Contains("once the 5 already sold but not yet in SAP are taken off", refused.FirstError.Description);
        Assert.False(allowed.IsError);
    }

    /// <summary>A refused sale still holds its units until someone resolves it — the one in the incident did.</summary>
    [Fact]
    public async Task A_sale_SAP_keeps_refusing_is_still_set_aside()
    {
        _sapBatches.Add(("B1", 21m));
        await SeedSaleAsync(Cheese, 22m, DesktopSaleConsolidationStatus.Failed);

        var result = await CheckAsync(Line(Cheese, 1m));

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task A_sale_SAP_already_has_is_not_counted_twice()
    {
        _sapBatches.Add(("B1", 21m));
        await SeedSaleAsync(Cheese, 5m, DesktopSaleConsolidationStatus.Consolidated);

        var result = await CheckAsync(Line(Cheese, 21m));

        Assert.False(result.IsError);
    }

    /// <summary>
    /// Only SAP saying it holds too little refuses a sale. For its first day an unreadable SAP refused
    /// too, and shops turned customers away with "SAP did not answer within 15 seconds" while SAP held
    /// the stock.
    /// </summary>
    [Fact]
    public async Task A_failed_SAP_read_sells_unchecked()
    {
        _batchRead = _ => Task.FromException<List<BatchNumber>>(new HttpRequestException("SAP is down"));

        var result = await CheckAsync(Line(Cheese, 1m));

        Assert.False(result.IsError);
        Assert.True(_batchReads > 0);
    }

    [Fact]
    public async Task A_failed_non_batch_read_sells_unchecked()
    {
        _stockRead = _ => Task.FromException<List<StockQuantityDto>>(new HttpRequestException("SAP is down"));

        var result = await CheckAsync(Line(Container, 1m));

        Assert.False(result.IsError);
        Assert.True(_stockReads > 0);
    }

    [Fact]
    public async Task An_item_SAP_cannot_describe_sells_unchecked()
    {
        _itemReadFailure = new HttpRequestException("SAP is down");

        var result = await CheckAsync(Line(Cheese, 1m));

        Assert.False(result.IsError);
    }

    /// <summary>
    /// A line SAP could not be read for does not hide one SAP answered for: the short line still refuses,
    /// and the reason names only it.
    /// </summary>
    [Fact]
    public async Task A_short_line_still_refuses_beside_an_unreadable_one()
    {
        _sapContainerStock = 100m;
        _batchRead = _ => Task.FromException<List<BatchNumber>>(new HttpRequestException("SAP is down"));
        await SeedSaleAsync(Container, 100m, DesktopSaleConsolidationStatus.Pending);

        var result = await CheckAsync(Line(Cheese, 1m), Line(Container, 1m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SapStockShort", result.FirstError.Code);
        Assert.Contains("CON020", result.FirstError.Description);
        Assert.DoesNotContain("ICA004", result.FirstError.Description);
    }

    /// <summary>
    /// The SQLQueries stock reads are known to hang for minutes. A cashier cannot wait for that, and the
    /// sale holds inventory locks while it waits, so the sale goes ahead unchecked once the budget is spent.
    /// </summary>
    [Fact]
    public async Task A_read_that_does_not_answer_in_time_sells_unchecked()
    {
        _settings.CounterSapCheckSeconds = 1;
        _batchRead = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };

        var started = DateTime.UtcNow;
        var result = await CheckAsync(Line(Cheese, 1m));

        Assert.False(result.IsError);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    // ---------------------------------------------------------------
    // After a timeout, the warehouse stops asking for a while
    // ---------------------------------------------------------------

    /// <summary>
    /// The factory shop on 2026-11-04: SAP's stock reads hung through the afternoon, and 11 of its 21
    /// sales between 15:00 and 16:00 each waited the full 15 seconds before selling unchecked anyway.
    /// The second sale here would have waited the same; it does not ask.
    /// </summary>
    [Fact]
    public async Task After_a_timeout_the_next_sale_at_the_shop_sells_without_waiting_for_SAP()
    {
        await TimeOutOnceAsync();
        var readsAfterTimeout = _batchReads;

        var started = DateTime.UtcNow;
        var result = await CheckAsync(Line(Cheese, 1m));

        Assert.False(result.IsError);
        Assert.Equal(readsAfterTimeout, _batchReads);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// The skip is a wait saved, not a refusal: during it SAP is not asked at all, so even a sale SAP
    /// would have refused goes through, and is logged as unchecked. That is the trade the setting makes.
    /// </summary>
    [Fact]
    public async Task During_the_skip_a_sale_SAP_would_have_refused_still_sells()
    {
        await TimeOutOnceAsync();
        _batchRead = null;
        _sapBatches.Add(("B1", 21m));

        var result = await CheckAsync(Line(Cheese, 22m));

        Assert.False(result.IsError);
    }

    [Fact]
    public async Task Once_the_window_has_passed_SAP_is_asked_again_and_can_refuse()
    {
        await TimeOutOnceAsync();
        _batchRead = null;
        _sapBatches.Add(("B1", 21m));

        _backoffClock.Now += TimeSpan.FromSeconds(_settings.CounterSapBackoffSeconds + 1);
        var readsBefore = _batchReads;
        var result = await CheckAsync(Line(Cheese, 22m));

        Assert.True(_batchReads > readsBefore);
        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SapStockShort", result.FirstError.Code);
    }

    [Fact]
    public async Task Another_warehouse_still_asks_SAP()
    {
        await TimeOutOnceAsync();
        _batchRead = null;
        var readsBefore = _batchReads;

        var otherShop = new CreateDesktopSaleLineRequest
        {
            ItemCode = Cheese,
            Quantity = 1m,
            UnitPrice = 8.15m,
            WarehouseCode = "KEFGRS"
        };
        await Check().CheckAsync([otherShop], "KEFGRS", "KEF-GRC-TEST", CancellationToken.None);

        Assert.True(_batchReads > readsBefore);
    }

    [Fact]
    public async Task With_the_window_set_to_zero_every_sale_asks_SAP()
    {
        _settings.CounterSapBackoffSeconds = 0;
        await TimeOutOnceAsync();
        _batchRead = null;
        var readsBefore = _batchReads;

        await CheckAsync(Line(Cheese, 1m));

        Assert.True(_batchReads > readsBefore);
    }

    /// <summary>
    /// A read that fails at once costs the cashier nothing to wait for, so it is no reason to stop
    /// asking. Only running out of time is.
    /// </summary>
    [Fact]
    public async Task A_read_that_fails_at_once_does_not_start_a_skip()
    {
        _batchRead = _ => Task.FromException<List<BatchNumber>>(new HttpRequestException("SAP is down"));
        await CheckAsync(Line(Cheese, 1m));

        _batchRead = null;
        var readsBefore = _batchReads;
        await CheckAsync(Line(Cheese, 1m));

        Assert.True(_batchReads > readsBefore);
    }

    /// <summary>
    /// A check that was already waiting when another timed out, and then got its answer, shows SAP is
    /// reading again. The window ends there rather than running its full length.
    /// </summary>
    [Fact]
    public void An_answer_from_SAP_ends_the_window_early()
    {
        _backoff.TimedOut(Shop, TimeSpan.FromMinutes(2));
        Assert.NotNull(_backoff.SkippingUntil(Shop));

        _backoff.Answered(Shop);

        Assert.Null(_backoff.SkippingUntil(Shop));
    }

    [Fact]
    public void The_window_is_per_warehouse_whatever_the_case()
    {
        _backoff.TimedOut("kefshop", TimeSpan.FromMinutes(2));

        Assert.NotNull(_backoff.SkippingUntil("KEFSHOP"));
        Assert.Null(_backoff.SkippingUntil("KEFGRS"));
    }

    /// <summary>A one-second budget and a read that never answers, so one sale times out.</summary>
    private async Task TimeOutOnceAsync()
    {
        _settings.CounterSapCheckSeconds = 1;
        _batchRead = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };

        var result = await CheckAsync(Line(Cheese, 1m));
        Assert.False(result.IsError);
    }

    /// <summary>
    /// The gap this check was shipped with. A non-batch line was not read from SAP at all, on the
    /// post's reasoning that SAP needs no selection for one — so a till could sell fifty of an item
    /// SAP held none of, fiscalise it, and only find out at posting. SAP refuses a non-batch line
    /// that goes below zero exactly as it refuses a batch one.
    /// </summary>
    [Fact]
    public async Task A_non_batch_item_SAP_is_short_of_is_refused()
    {
        _sapContainerStock = 6m;
        _batchRead = _ => throw new InvalidOperationException("A non-batch line must not read batches.");

        var result = await CheckAsync(Line(Container, 50m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SapStockShort", result.FirstError.Code);
        Assert.Contains("nothing was sold", result.FirstError.Description);
        Assert.Equal(0, _batchReads);
    }

    [Fact]
    public async Task A_non_batch_item_SAP_can_supply_passes()
    {
        _sapContainerStock = 50m;

        var result = await CheckAsync(Line(Container, 50m));

        Assert.False(result.IsError);
    }

    /// <summary>
    /// The batch side's rule, applied to a non-batch line: a sale still waiting to post will take
    /// these units before this one does, so they are not available twice.
    /// </summary>
    [Fact]
    public async Task A_non_batch_item_already_sold_and_not_yet_in_SAP_is_set_aside()
    {
        _sapContainerStock = 10m;
        await SeedSaleAsync(Container, 4m, DesktopSaleConsolidationStatus.Pending);

        var refused = await CheckAsync(Line(Container, 7m));
        var allowed = await CheckAsync(Line(Container, 6m));

        Assert.True(refused.IsError);
        Assert.Contains("once the 4 already sold but not yet in SAP are taken off", refused.FirstError.Description);
        Assert.False(allowed.IsError);
    }

    /// <summary>An item SAP does not carry in this warehouse is not a licence to sell it.</summary>
    [Fact]
    public async Task A_non_batch_item_SAP_does_not_carry_is_refused()
    {
        _sapContainerStock = null;

        var result = await CheckAsync(Line(Container, 1m));

        Assert.True(result.IsError);
    }

    /// <summary>
    /// A basket costs one stock read per warehouse, not one per item. The check runs inside
    /// CounterSapCheckSeconds with a customer waiting, and the query returns a whole item-code family
    /// either way, so reading per line spent round trips on rows SAP had already sent.
    /// </summary>
    [Fact]
    public async Task A_basket_reads_SAP_stock_once_for_every_line()
    {
        _sapContainerStock = 100m;

        var result = await CheckAsync(Line(Container, 1m), Line(Lid, 1m));

        Assert.False(result.IsError);
        Assert.Equal(1, _stockReads);
    }

    /// <summary>
    /// The batch read used to consult the local <c>ProductBatches</c> table first and ask SAP only
    /// when it found nothing there — with no staleness test, despite a comment claiming one. Nothing
    /// writes that table, so SAP was read in practice; one stray row would have been enough to stop
    /// it, and this check exists precisely to be the thing that asks SAP. A local row must not answer
    /// for it.
    /// </summary>
    [Fact]
    public async Task A_local_batch_row_does_not_answer_for_SAP()
    {
        await SeedLocalBatchAsync(Cheese, "LOCAL-STALE", 500m);
        _sapBatches.Add(("B1", 3m));

        var result = await CheckAsync(Line(Cheese, 10m));

        Assert.True(_batchReads > 0);
        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SapStockShort", result.FirstError.Code);
    }

    [Fact]
    public async Task With_the_check_switched_off_SAP_is_not_asked()
    {
        _settings.CheckSapStockAtCounter = false;
        _itemReadFailure = new InvalidOperationException("SAP must not be asked.");

        var result = await CheckAsync(Line(Cheese, 22m));

        Assert.False(result.IsError);
    }

    /// <summary>
    /// The posting job's wording is read by SapFailureClassifier, so a post, which passes no claims,
    /// must say exactly what it always said.
    /// </summary>
    [Fact]
    public async Task The_posting_message_is_unchanged_when_nothing_is_set_aside()
    {
        _sapBatches.Add(("B1", 21m));

        var result = await Allocator().ValidateAndAllocateBatchesAsync(
            CounterSapStockCheck.BuildRequest([Line(Cheese, 22m)], Shop),
            checkNonBatchStock: false);

        Assert.Equal(
            "Insufficient remaining batch stock for line 1. Need 22.0000, available 21.0000 after other invoice lines",
            Assert.Single(result.ValidationErrors).Message);
    }

    // ---------------------------------------------------------------
    // A sale's batches in one read
    // ---------------------------------------------------------------

    /// <summary>
    /// Each batch line used to read SAP on its own, one after another, with the customer waiting. Any
    /// SAP read can take about six seconds instead of tens of milliseconds, so every read a sale makes is
    /// another chance of that wait.
    /// </summary>
    [Fact]
    public async Task A_sale_of_several_batch_items_reads_their_batches_in_one_call()
    {
        HoldInSap((Cheese, "B1", 10m), (Feta, "F1", 10m));
        _sapContainerStock = 50m;

        var result = await CheckAsync(Line(Cheese, 5m), Line(Feta, 3m), Line(Container, 1m));

        Assert.False(result.IsError);
        Assert.Equal(1, _itemSetReads);
        Assert.Equal(0, _batchReads);
        // Only the batch-managed items: the container's stock comes from the stock read.
        Assert.Equal([Cheese, Feta], _itemSetAsked.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_one_read_refuses_a_sale_SAP_cannot_supply_as_the_line_reads_did()
    {
        HoldInSap((Cheese, "B1", 10m), (Feta, "F1", 2m));

        var result = await CheckAsync(Line(Cheese, 5m), Line(Feta, 3m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SapStockShort", result.FirstError.Code);
        Assert.Contains("ICA005: 3 on this sale, only 2 left in SAP at KEFSHOP", result.FirstError.Description);
        Assert.DoesNotContain("ICA004", result.FirstError.Description);
    }

    /// <summary>
    /// SAP returns no rows for an item with no stocked batches in the warehouse, whether it is asked
    /// about alone or with others. Either way that is none left, not an unreadable item.
    /// </summary>
    [Fact]
    public async Task An_item_the_one_read_found_no_batches_for_has_none_left()
    {
        HoldInSap((Cheese, "B1", 10m));

        var result = await CheckAsync(Line(Cheese, 5m), Line(Feta, 1m));

        Assert.True(result.IsError);
        Assert.Contains("ICA005: 1 on this sale, only 0 left in SAP at KEFSHOP", result.FirstError.Description);
        Assert.Equal(0, _batchReads);
    }

    /// <summary>
    /// The query behind the one read is set up in SAP in the background the first time, and the first
    /// set-up ever takes 30 to 40 seconds. A sale does not wait for it.
    /// </summary>
    [Fact]
    public async Task Until_the_one_read_is_set_up_each_line_reads_its_own()
    {
        _sapBatches.Add(("B1", 10m));

        var result = await CheckAsync(Line(Cheese, 5m), Line(Feta, 3m));

        Assert.False(result.IsError);
        Assert.Equal(1, _itemSetReads);
        Assert.Equal(2, _batchReads);
    }

    [Fact]
    public async Task A_failed_one_read_leaves_each_line_to_read_its_own()
    {
        _sapBatches.Add(("B1", 10m));
        _itemSetRead = (_, _) => Task.FromException<List<BatchNumber>?>(
            new InvalidOperationException("Could not read the batches of 2 items in warehouse KEFSHOP."));

        var result = await CheckAsync(Line(Cheese, 5m), Line(Feta, 3m));

        Assert.False(result.IsError);
        Assert.Equal(2, _batchReads);
    }

    [Fact]
    public async Task A_sale_with_one_batch_item_reads_it_on_its_own()
    {
        _sapBatches.Add(("B1", 10m));
        _sapContainerStock = 50m;

        var result = await CheckAsync(Line(Cheese, 5m), Line(Container, 2m));

        Assert.False(result.IsError);
        Assert.Equal(0, _itemSetReads);
        Assert.Equal(1, _batchReads);
    }

    [Fact]
    public async Task A_one_read_that_does_not_answer_in_time_sells_unchecked()
    {
        _settings.CounterSapCheckSeconds = 1;
        _itemSetRead = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };

        var started = DateTime.UtcNow;
        var result = await CheckAsync(Line(Cheese, 5m), Line(Feta, 3m));

        Assert.False(result.IsError);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        // Running out of time ends the check; the lines do not go on to read one by one.
        Assert.Equal(0, _batchReads);
    }

    /// <summary>SAP answers the one read with these batches, each under its own item.</summary>
    private void HoldInSap(params (string ItemCode, string Batch, decimal Quantity)[] batches) =>
        _itemSetRead = (codes, _) => Task.FromResult<List<BatchNumber>?>(batches
            .Where(batch => codes.Contains(batch.ItemCode))
            .Select((batch, index) => new BatchNumber
            {
                ItemCode = batch.ItemCode,
                BatchNum = batch.Batch,
                Quantity = batch.Quantity,
                Warehouse = Shop,
                ExpiryDate = new DateTime(2026, 10, 1).AddDays(index).ToString("yyyy-MM-dd")
            })
            .ToList());

    // ---------------------------------------------------------------
    // Through the real handler
    // ---------------------------------------------------------------

    /// <summary>
    /// The incident, end to end: the ledger has 30 and would allow it, SAP has 21. No sale row is
    /// written, nothing is taken off the ledger, and nothing reaches the fiscaliser — the handler is
    /// built without one, so a sale that got that far would throw instead of refusing.
    /// </summary>
    [Fact]
    public async Task The_handler_refuses_before_the_ledger_or_the_receipt()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 22m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SapStockShort", result.FirstError.Code);
        Assert.Equal(0, await _context.DesktopSales.CountAsync());
        Assert.Equal(30m, await LedgerAsync(Cheese));
    }

    [Fact]
    public async Task The_handler_still_sells_what_SAP_can_supply()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 21m));

        Assert.False(result.IsError);
        Assert.Equal(1, await _context.DesktopSales.CountAsync());
        Assert.Equal(9m, await LedgerAsync(Cheese));
    }

    // ---------------------------------------------------------------
    // Trading cut-off (the admin's switch, end to end)
    // ---------------------------------------------------------------

    /// <summary>
    /// After the shops' cut-off a new till sale is refused before stock is touched or a receipt signed:
    /// no sale row, the ledger as it was, and a 400 so the till shows the cashier why.
    /// </summary>
    [Fact]
    public async Task A_till_sale_after_the_shops_cut_off_is_refused_before_anything_is_taken()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        await CutOffAsync(SaleBusinesses.Shops);
        _clock = new FixedClock(new DateTimeOffset(2026, 11, 3, 15, 5, 0, TimeSpan.Zero)); // 17:05 CAT

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.True(result.IsError);
        Assert.Equal("TradingCutoff.Closed", result.FirstError.Code);
        Assert.Equal(ErrorType.Validation, result.FirstError.Type);
        Assert.Contains("Trading closed at 17:00 today for shops", result.FirstError.Description);
        Assert.Equal(0, await _context.DesktopSales.CountAsync());
        Assert.Equal(30m, await LedgerAsync(Cheese));
    }

    [Fact]
    public async Task A_till_sale_before_the_cut_off_still_sells()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        await CutOffAsync(SaleBusinesses.Shops);
        _clock = new FixedClock(new DateTimeOffset(2026, 11, 3, 14, 55, 0, TimeSpan.Zero)); // 16:55 CAT

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError);
        Assert.Equal(1, await _context.DesktopSales.CountAsync());
    }

    /// <summary>The channel is the sale's, not the account's: vending closing leaves the shops trading.</summary>
    [Fact]
    public async Task Closing_vending_leaves_a_shop_till_trading()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        await CutOffAsync(SaleBusinesses.Vending);
        _clock = new FixedClock(new DateTimeOffset(2026, 11, 3, 16, 0, 0, TimeSpan.Zero)); // 18:00 CAT

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError);
    }

    /// <summary>An account exempted from its channel's cut-off keeps trading after it.</summary>
    [Fact]
    public async Task An_exempt_account_sells_after_its_channel_has_closed()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        await CutOffAsync(SaleBusinesses.Shops);
        await ShopInventory.Features.TradingCutoff.TradingCutoffKeys.StageAsync(
            _context,
            ShopInventory.Features.TradingCutoff.TradingCutoffKeys.AccountKey(TillUserId),
            "json",
            ShopInventory.Features.TradingCutoff.TradingCutoffKeys.SerializeAccount(
                new(ShopInventory.Features.TradingCutoff.TradingCutoffAccountMode.Exempt, null)),
            "test",
            CancellationToken.None);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        _clock = new FixedClock(new DateTimeOffset(2026, 11, 3, 15, 30, 0, TimeSpan.Zero)); // 17:30 CAT

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError);
    }

    private async Task CutOffAsync(string channel)
    {
        await ShopInventory.Features.TradingCutoff.TradingCutoffKeys.StageAsync(
            _context,
            ShopInventory.Features.TradingCutoff.TradingCutoffKeys.ChannelKey(channel),
            "json",
            ShopInventory.Features.TradingCutoff.TradingCutoffKeys.SerializeChannel(
                new(true, new TimeOnly(17, 0))),
            "test",
            CancellationToken.None);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MovableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---------------------------------------------------------------
    // Posting date (the admin's switch, end to end)
    // ---------------------------------------------------------------

    [Fact]
    public async Task An_earlier_posting_date_is_stored_apart_from_the_trading_day_when_allowed()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        await AllowCustomPostingDatesAsync(true);
        // Three days back, not one. The trading day is still the UTC date, so from 00:00 to 02:00
        // CAT it is CAT's yesterday, and a one-day-back posting date fell on it (CI, 2026-09-30 00:04).
        var earlier = AuditService.ToCAT(DateTime.UtcNow).Date.AddDays(-3);
        _postingDate = earlier.ToString("yyyy-MM-dd");

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError);
        var sale = await _context.DesktopSales.Include(s => s.Lines).SingleAsync();
        Assert.Equal(earlier, sale.PostingDate);
        // The trading day, and so the fiscal receipt's date, is not moved.
        Assert.NotEqual(earlier, sale.DocDate);

        var invoice = DesktopSaleInvoiceRequestBuilder.Build(sale);
        Assert.Equal(_postingDate, invoice.DocDate);
        Assert.Equal(_postingDate, invoice.DocDueDate);
    }

    [Fact]
    public async Task An_earlier_posting_date_is_refused_before_anything_is_taken_when_switched_off()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        await AllowCustomPostingDatesAsync(false);
        _postingDate = AuditService.ToCAT(DateTime.UtcNow).Date.AddDays(-3).ToString("yyyy-MM-dd");

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.PostingDateNotAllowed", result.FirstError.Code);
        Assert.Equal(ErrorType.Validation, result.FirstError.Type);
        Assert.Equal(0, await _context.DesktopSales.CountAsync());
        Assert.Equal(30m, await LedgerAsync(Cheese));
    }

    /// <summary>
    /// The switch narrowed to other business partners: this till sells as CIS006, so it is refused, and told
    /// it is its partner that is not covered rather than that the switch is off.
    /// </summary>
    [Fact]
    public async Task An_earlier_posting_date_is_refused_for_a_partner_the_switch_does_not_cover()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        await AllowCustomPostingDatesAsync(true, "CIS007", "CIS010");
        _postingDate = AuditService.ToCAT(DateTime.UtcNow).Date.AddDays(-3).ToString("yyyy-MM-dd");

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.PostingDateNotAllowed", result.FirstError.Code);
        Assert.Equal(ErrorType.Validation, result.FirstError.Type);
        Assert.Contains("not switched on for CIS006", result.FirstError.Description);
        Assert.Equal(0, await _context.DesktopSales.CountAsync());
        Assert.Equal(30m, await LedgerAsync(Cheese));
    }

    [Fact]
    public async Task An_earlier_posting_date_is_used_for_a_partner_the_switch_covers()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        // Stored as an admin might have typed it; the account's code is matched trimmed and in any case.
        await AllowCustomPostingDatesAsync(true, "CIS007", "cis006");
        var earlier = AuditService.ToCAT(DateTime.UtcNow).Date.AddDays(-3);
        _postingDate = earlier.ToString("yyyy-MM-dd");

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError);
        Assert.Equal(earlier, (await _context.DesktopSales.SingleAsync()).PostingDate);
    }

    [Fact]
    public async Task Todays_date_posts_as_an_ordinary_sale_with_the_switch_off()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        _postingDate = AuditService.ToCAT(DateTime.UtcNow).Date.ToString("yyyy-MM-dd");

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError);
        Assert.Null((await _context.DesktopSales.SingleAsync()).PostingDate);
    }

    private async Task AllowCustomPostingDatesAsync(bool allow, params string[] onlyFor)
    {
        _context.SystemConfigs.Add(new SystemConfigEntity
        {
            Key = "DesktopSales.AllowCustomPostingDate",
            Value = allow ? "true" : "false",
            ValueType = "bool",
            Category = "DesktopSales",
            UpdatedAt = DateTime.UtcNow
        });
        if (onlyFor.Length > 0)
        {
            _context.SystemConfigs.Add(new SystemConfigEntity
            {
                Key = "DesktopSales.AllowCustomPostingDate.BusinessPartners",
                Value = JsonSerializer.Serialize(onlyFor),
                ValueType = "json",
                Category = "DesktopSales",
                UpdatedAt = DateTime.UtcNow
            });
        }
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    /// <summary>
    /// A till or vending sale may not be created with fiscalisation switched off.
    /// </summary>
    /// <remarks>
    /// <c>fiscalize: false</c> used to be honoured: the sale was written <c>Skipped</c>, and a Skipped
    /// sale posted to SAP exactly as a fiscalised one did — so one flag in a request body put an A/R
    /// invoice in the ledger for goods ZIMRA was never told about, with nothing to show for it but the
    /// words "Not fiscalised" in the Remarks of a document nobody re-reads.
    /// </remarks>
    [Theory]
    [InlineData(SaleSourceSystems.ShopTill)]
    [InlineData(SaleSourceSystems.Vending)]
    public async Task A_sale_that_asks_not_to_be_fiscalised_is_refused(string source)
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));

        var result = await SellAsync(fiscalize: false, source: source, lines: Line(Cheese, 21m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.FiscalisationRequired", result.FirstError.Code);

        // A 400, not a 409: the till shows the server's reason only for a 400, and reads anything else
        // as "the sale may or may not have been created". Here it certainly was not.
        Assert.Equal(ErrorType.Validation, result.FirstError.Type);
        Assert.Equal(0, await _context.DesktopSales.CountAsync());

        // And nothing was promised against the ledger on the way to the refusal.
        Assert.Equal(30m, await LedgerAsync(Cheese));
    }

    /// <summary>
    /// The legacy desktop source is deliberately left alone: it is consolidated at 18:00 rather than
    /// posted per sale, and its callers predate the flag.
    /// </summary>
    [Fact]
    public async Task The_legacy_desktop_source_may_still_ask_not_to_be_fiscalised()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));

        var result = await SellAsync(
            fiscalize: false, source: SaleSourceSystems.LegacyDesktop, lines: Line(Cheese, 21m));

        Assert.False(result.IsError);
        Assert.Equal(1, await _context.DesktopSales.CountAsync());
    }

    /// <summary>
    /// The ledger's own refusal, with SAP holding plenty. It was a 409, which the till shows as "may or
    /// may not have been created" and never as a stock refusal.
    /// </summary>
    [Fact]
    public async Task The_ledger_refusal_is_a_400_too()
    {
        await SeedLedgerAsync(Cheese, 5m);
        _sapBatches.Add(("B1", 50m));

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 6m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.StockLedgerRefused", result.FirstError.Code);
        Assert.Equal(ErrorType.Validation, result.FirstError.Type);
        Assert.Contains("ICA004 in KEFSHOP: 6 requested, 5 left to promise today", result.FirstError.Description);
        Assert.Equal(0, await _context.DesktopSales.CountAsync());
    }

    /// <summary>
    /// What reaches the till on the wire: a 400 whose <c>errors</c> dictionary carries the reason, which
    /// is the entry the till puts in front of the cashier.
    /// </summary>
    [Theory]
    [InlineData("DesktopSales.StockLedgerRefused")]
    [InlineData("DesktopSales.SapStockShort")]
    public void Every_stock_refusal_answers_400_with_its_reason(string code)
    {
        const string reason = "ICA004 in KEFSHOP: 22 requested, 21 left";
        var error = code switch
        {
            "DesktopSales.StockLedgerRefused" => ShopInventory.Common.Errors.Errors.DesktopSales.StockLedgerRefused(reason),
            _ => ShopInventory.Common.Errors.Errors.DesktopSales.SapStockShort(reason)
        };

        var controller = new RefusingController
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
                {
                    Request = { Path = "/api/DesktopIntegration/sales" }
                }
            }
        };

        var response = Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(controller.Refuse([error]));
        var body = Assert.IsType<Microsoft.AspNetCore.Mvc.ValidationProblemDetails>(response.Value);

        Assert.Equal(400, response.StatusCode);
        Assert.Equal(reason, Assert.Single(body.Errors[code]));
    }

    private sealed class RefusingController : ShopInventory.Controllers.ApiControllerBase
    {
        public Microsoft.AspNetCore.Mvc.IActionResult Refuse(List<Error> errors) => Problem(errors);
    }

    /// <summary>
    /// SAP unreadable, ledger willing: the sale is taken, and the ledger still gates it.
    /// </summary>
    [Fact]
    public async Task The_handler_sells_when_SAP_cannot_be_read()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _batchRead = _ => Task.FromException<List<BatchNumber>>(new HttpRequestException("SAP is down"));

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError);
        Assert.Equal(1, await _context.DesktopSales.CountAsync());
        Assert.Equal(29m, await LedgerAsync(Cheese));
    }

    // ---------------------------------------------------------------

    private static CreateDesktopSaleLineRequest Line(string itemCode, decimal quantity) => new()
    {
        ItemCode = itemCode,
        Quantity = quantity,
        UnitPrice = 8.15m,
        WarehouseCode = Shop
    };

    private async Task<ErrorOr<Success>> CheckAsync(params CreateDesktopSaleLineRequest[] lines)
    {
        var result = await Check().CheckAsync(lines, Shop, "KEF-FAC-TEST", CancellationToken.None);
        _context.ChangeTracker.Clear();
        return result;
    }

    private CounterSapStockCheck Check() => new(
        _context,
        Allocator(),
        Ledger(),
        Options.Create(_settings),
        _backoff,
        NullLogger<CounterSapStockCheck>.Instance);

    private StockLedger Ledger() => new(_context, Options.Create(_settings), NullLogger<StockLedger>.Instance);

    private BatchInventoryValidationService Allocator() => new(
        _context,
        SapClient(),
        StubProxy.Unused<IInventoryLockService>(),
        Options.Create(new SAPSettings()),
        NullLogger<BatchInventoryValidationService>.Instance);

    private ISAPServiceLayerClient SapClient() =>
        StubProxy.For<ISAPServiceLayerClient>((method, args) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetItemByCodeAsync) => _itemReadFailure is not null
                ? Task.FromException<Item?>(_itemReadFailure)
                : Task.FromResult<Item?>(new Item
                {
                    ItemCode = (string)args![0]!,
                    ManageBatchNumbers = (string)args[0]! is Container or Lid ? "tNO" : "tYES",
                    ManageSerialNumbers = "tNO"
                }),

            nameof(ISAPServiceLayerClient.GetBatchNumbersForItemInWarehouseAsync) =>
                ReadBatches((CancellationToken)args![2]!),

            nameof(ISAPServiceLayerClient.TryGetBatchNumbersForItemSetAsync) =>
                ReadItemSetBatches((IReadOnlyCollection<string>)args![0]!, (CancellationToken)args[2]!),

            nameof(ISAPServiceLayerClient.GetStockQuantitiesForItemsInWarehouseAsync) =>
                ReadStock((IEnumerable<string>)args![1]!, (CancellationToken)args[2]!),

            _ => throw new InvalidOperationException($"Unexpected SAP call: {method.Name}")
        });

    /// <summary>
    /// What SAP holds of the non-batch items asked about. Batch-managed items are deliberately absent:
    /// their quantity comes from the batch read, and a row here would be a second source for it.
    /// </summary>
    private Task<List<StockQuantityDto>> ReadStock(IEnumerable<string> itemCodes, CancellationToken token)
    {
        _stockReads++;

        if (_stockRead is not null)
        {
            return _stockRead(token);
        }

        var wanted = itemCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Task.FromResult(_sapContainerStock is { } held
            ? wanted
                .Where(itemCode => itemCode is Container or Lid)
                .Select(itemCode => new StockQuantityDto
                {
                    ItemCode = itemCode,
                    ItemName = itemCode,
                    WarehouseCode = Shop,
                    InStock = held,
                    Committed = 0m
                })
                .ToList()
            : []);
    }

    private Task<List<BatchNumber>?> ReadItemSetBatches(IReadOnlyCollection<string> itemCodes, CancellationToken token)
    {
        _itemSetReads++;
        _itemSetAsked.AddRange(itemCodes);

        return _itemSetRead?.Invoke(itemCodes, token) ?? Task.FromResult<List<BatchNumber>?>(null);
    }

    private Task<List<BatchNumber>> ReadBatches(CancellationToken token)
    {
        _batchReads++;

        return _batchRead?.Invoke(token) ?? Task.FromResult(_sapBatches
            .Select((batch, index) => new BatchNumber
            {
                ItemCode = Cheese,
                BatchNum = batch.Batch,
                Quantity = batch.Quantity,
                Warehouse = Shop,
                ExpiryDate = new DateTime(2026, 10, 1).AddDays(index).ToString("yyyy-MM-dd")
            })
            .ToList());
    }

    private async Task<ErrorOr<CreateDesktopSaleResult>> SellAsync(
        bool fiscalize,
        string? source = null,
        params CreateDesktopSaleLineRequest[] lines)
    {
        if (!await _context.Users.AnyAsync(user => user.Id == TillUserId))
        {
            _context.Users.Add(new User
            {
                Id = TillUserId,
                Username = "kefshop-till",
                PasswordHash = "not-used-here",
                Role = "Cashier",
                IsActive = true,
                AssignedBusinessPartnerCode = "CIS006",
                AssignedWarehouseCodes = JsonSerializer.Serialize(new[] { Shop })
            });
            await _context.SaveChangesAsync();
        }

        var handler = new CreateDesktopSaleHandler(
            _context,
            // Reached only by a sale that is not refused, and these tests are about the stock check
            // rather than the device, so it signs whatever it is given. It used to be null!, because
            // every sale here was sent with Fiscalize = false — which the handler now refuses outright
            // for a till sale, so there was no longer any way to reach the end of a successful sell.
            _fiscaliser ?? Fiscaliser(),
            Locks(),
            Ledger(),
            Check(),
            Hub(),
            StubProxy.Unused<IIdempotencyRequestStore>(),
            Options.Create(new TaxSettings()),
            StubProxy.For<IAuditService>((_, _) => Task.CompletedTask),
            new ShopInventory.Features.TradingCutoff.TradingCutoffGate(_context, _clock, NullLogger<ShopInventory.Features.TradingCutoff.TradingCutoffGate>.Instance),
            Options.Create(_desktopSales),
            NullLogger<CreateDesktopSaleHandler>.Instance);

        var request = new CreateDesktopSaleRequest
        {
            SourceSystem = source ?? SaleSourceSystems.ShopTill,
            Fiscalize = fiscalize,
            PaymentMethod = TenderTypes.Cash,
            DocCurrency = "USD",
            PostingDate = _postingDate,
            Lines = lines.ToList()
        };
        _shape?.Invoke(request);

        var result = await handler.Handle(new CreateDesktopSaleCommand(request, TillUserId), CancellationToken.None);
        _context.ChangeTracker.Clear();
        return result;
    }

    /// <summary>
    /// A device that signs everything it is handed.
    /// </summary>
    /// <remarks>
    /// These tests are about what the counter's SAP stock check allows through, not about
    /// fiscalisation, so the device is given no opinion — but it has to exist, because a till sale can
    /// no longer be created with fiscalisation switched off.
    /// </remarks>
    private static DesktopSaleFiscaliser Fiscaliser() => new(
        StubProxy.For<IFiscalizationService>((method, _) => method.Name switch
        {
            nameof(IFiscalizationService.FindPreSapReceiptAsync) =>
                (object)Task.FromResult<FiscalizationResult?>(null),
            nameof(IFiscalizationService.FiscalizePreSapInvoiceAsync) =>
                Task.FromResult(new FiscalizationResult
                {
                    Success = true,
                    ReceiptGlobalNo = "1",
                    DeviceSerial = "DEV-1",
                    QRCode = "qr",
                    VerificationCode = "vc",
                    FiscalDayNo = "1"
                }),
            _ => throw new InvalidOperationException($"IFiscalizationService.{method.Name} was not expected.")
        }),
        StubProxy.For<INotificationService>((method, _) => method.Name switch
        {
            nameof(INotificationService.CreateNotificationAsync) => Task.FromResult(0),
            _ => throw new InvalidOperationException($"INotificationService.{method.Name} was not expected.")
        }),
        Options.Create(new TaxSettings()),
        NoFiscalPrintFormChoices.Instance, NullLogger<DesktopSaleFiscaliser>.Instance);

    private static IInventoryLockService Locks() =>
        StubProxy.For<IInventoryLockService>((method, _) => method.Name switch
        {
            nameof(IInventoryLockService.TryAcquireMultipleLocksAsync) =>
                Task.FromResult(new MultiLockResult { AllAcquired = true, LockTokens = ["token"] }),
            nameof(IInventoryLockService.ReleaseMultipleLocksAsync) => Task.CompletedTask,
            _ => throw new InvalidOperationException($"Unexpected lock call: {method.Name}")
        });

    private static IHubContext<NotificationHub> Hub()
    {
        var client = StubProxy.For<IClientProxy>((_, _) => Task.CompletedTask);
        var clients = StubProxy.For<IHubClients>((_, _) => client);
        return StubProxy.For<IHubContext<NotificationHub>>((_, _) => clients);
    }

    private async Task SeedSaleAsync(string itemCode, decimal quantity, DesktopSaleConsolidationStatus status)
    {
        var sale = new DesktopSaleEntity
        {
            ExternalReferenceId = $"TILL-{Guid.NewGuid():N}",
            SourceSystem = SaleSourceSystems.ShopTill,
            CardCode = "CIS006",
            WarehouseCode = Shop,
            ConsolidationStatus = status,
            CreatedAt = DateTime.UtcNow,
            DocDate = DateTime.UtcNow.Date
        };

        _context.DesktopSales.Add(sale);
        await _context.SaveChangesAsync();

        _context.DesktopSaleLines.Add(new DesktopSaleLineEntity
        {
            SaleId = sale.Id,
            LineNum = 1,
            ItemCode = itemCode,
            WarehouseCode = Shop,
            Quantity = quantity
        });

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    /// <summary>A row in the local batch table the batch read must ignore.</summary>
    private async Task SeedLocalBatchAsync(string itemCode, string batchNumber, decimal quantity)
    {
        var product = new ProductEntity { ItemCode = itemCode, ItemName = itemCode, ManageBatchNumbers = true };
        _context.Products.Add(product);
        await _context.SaveChangesAsync();

        _context.ProductBatches.Add(new ProductBatchEntity
        {
            ProductId = product.Id,
            BatchNumber = batchNumber,
            Quantity = quantity,
            WarehouseCode = Shop,
            IsActive = true
        });

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task SeedLedgerAsync(string itemCode, decimal quantity)
    {
        var snapshot = new DailyStockSnapshotEntity
        {
            SnapshotDate = StockLedgerDay.Today(_settings.StockFetchTimeCAT),
            WarehouseCode = Shop,
            Status = StockSnapshotStatus.Complete
        };
        _context.DailyStockSnapshots.Add(snapshot);
        await _context.SaveChangesAsync();

        _context.DailyStockSnapshotItems.Add(new DailyStockSnapshotItemEntity
        {
            SnapshotId = snapshot.Id,
            ItemCode = itemCode,
            WarehouseCode = Shop,
            BatchNumber = "B1",
            // See SnapshotSqliteContext for why the concurrency token is set by hand here.
            Version = 1
        }.Opened(quantity));

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task<decimal> LedgerAsync(string itemCode) =>
        await _context.DailyStockSnapshotItems
            .AsNoTracking()
            .Where(row => row.WarehouseCode == Shop && row.ItemCode == itemCode)
            .SumAsync(row => row.AvailableQuantity);
}
