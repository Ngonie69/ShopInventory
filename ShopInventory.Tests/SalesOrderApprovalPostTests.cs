using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Idempotency;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The approve call records the approval and returns; the post to SAP follows behind it, made by
/// <see cref="SalesOrderService.PostRequestedApprovalAsync"/> through the approval the call used to
/// run in front of the approver.
/// </summary>
/// <remarks>
/// The posting lock is Postgres's, which SQLite cannot give, so the service here takes a stand-in
/// lock (<see cref="SalesOrderService.PostingLockOverride"/>). SAP is a fake that records what it is
/// asked and answers the way the test sets it up.
/// </remarks>
public sealed class SalesOrderApprovalPostTests : IDisposable
{
    private static readonly Guid Approver = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherApprover = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Rep = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly FakeSap _sap = new();
    private readonly List<string> _locksTaken = [];

    public SalesOrderApprovalPostTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new SqliteApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(_connection)
                .Options);
        _context.Database.EnsureCreated();

        _context.Users.AddRange(
            new User { Id = Approver, Username = "approver", FirstName = "Ann", LastName = "Approver", PasswordHash = "x", Role = "Admin" },
            new User { Id = OtherApprover, Username = "second", FirstName = "Sam", LastName = "Second", PasswordHash = "x", Role = "Admin" },
            new User { Id = Rep, Username = "rep7", FirstName = "Rita", LastName = "Rep", PasswordHash = "x", Role = "Sales" });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ── The approve call ───────────────────────────────────────────────

    [Theory]
    [InlineData(SalesOrderStatus.Pending)]
    [InlineData(SalesOrderStatus.Draft)]
    public async Task Approving_queues_the_post_and_answers_without_SAP(SalesOrderStatus status)
    {
        var orderId = await AddOrderAsync(status);

        var order = await CreateService(sapUnused: true).RequestApprovalAsync(orderId, Approver);

        Assert.True(order.IsPostingToSap);
        Assert.Equal(status, order.Status);
        Assert.Null(order.SAPDocNum);

        var stored = await StoredAsync(orderId);
        Assert.NotNull(stored.SapPostRequestedAt);
        Assert.Equal(Approver, stored.SapPostRequestedByUserId);
        Assert.Equal(status, stored.Status);
        Assert.Null(stored.ApprovedByUserId);
        Assert.Empty(_locksTaken);
    }

    /// <summary>
    /// A second click, or a second approver, gets the order as it stands: one request, the first
    /// approver's, at the first time.
    /// </summary>
    [Fact]
    public async Task Approving_a_queued_order_again_leaves_the_first_request()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        var service = CreateService(sapUnused: true);

        var first = await service.RequestApprovalAsync(orderId, Approver);
        var second = await CreateService(sapUnused: true).RequestApprovalAsync(orderId, OtherApprover);

        Assert.True(second.IsPostingToSap);
        Assert.Equal(first.SapPostRequestedAt, second.SapPostRequestedAt);

        var stored = await StoredAsync(orderId);
        Assert.Equal(Approver, stored.SapPostRequestedByUserId);
        Assert.Equal(first.SapPostRequestedAt, stored.SapPostRequestedAt);
    }

    [Fact]
    public async Task Approving_an_order_already_in_SAP_returns_it_as_it_is()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Approved, sapDocNum: 91825, sapDocEntry: 252205);

        var order = await CreateService(sapUnused: true).RequestApprovalAsync(orderId, Approver);

        Assert.False(order.IsPostingToSap);
        Assert.Equal(91825, order.SAPDocNum);
        Assert.Null((await StoredAsync(orderId)).SapPostRequestedAt);
    }

    /// <summary>
    /// The approval repairs an Approved order SAP never got, so the request takes it too. The context
    /// will not save one now, so it is planted as older data would have left it.
    /// </summary>
    [Fact]
    public async Task An_approved_order_with_no_SAP_document_can_be_queued()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        await _context.SalesOrders
            .Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(set => set.SetProperty(o => o.Status, SalesOrderStatus.Approved));

        var order = await CreateService(sapUnused: true).RequestApprovalAsync(orderId, Approver);

        Assert.True(order.IsPostingToSap);
    }

    [Theory]
    [InlineData(SalesOrderStatus.Rejected)]
    [InlineData(SalesOrderStatus.Cancelled)]
    [InlineData(SalesOrderStatus.OnHold)]
    [InlineData(SalesOrderStatus.Fulfilled)]
    public async Task An_order_out_of_approval_is_refused_and_not_queued(SalesOrderStatus status)
    {
        var orderId = await AddOrderAsync(status);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService(sapUnused: true).RequestApprovalAsync(orderId, Approver));

        Assert.Equal("Only draft or pending orders can be approved", refusal.Message);
        Assert.Null((await StoredAsync(orderId)).SapPostRequestedAt);
    }

    [Fact]
    public async Task Queued_posts_are_listed_oldest_approval_first()
    {
        var newer = await AddOrderAsync(SalesOrderStatus.Pending, orderNumber: "SO-20261210-0002");
        var older = await AddOrderAsync(SalesOrderStatus.Pending, orderNumber: "SO-20261210-0001");
        await AddOrderAsync(SalesOrderStatus.Pending, orderNumber: "SO-20261210-0003");
        await SetRequestAsync(newer, new DateTime(2026, 12, 10, 6, 0, 5, DateTimeKind.Utc), Approver);
        await SetRequestAsync(older, new DateTime(2026, 12, 10, 6, 0, 1, DateTimeKind.Utc), OtherApprover);

        var queued = await CreateService(sapUnused: true).GetRequestedSapPostsAsync(10);

        Assert.Equal([older, newer], queued.Select(request => request.OrderId));
        Assert.Equal(OtherApprover, queued[0].RequestedByUserId);
        Assert.Equal("SO-20261210-0001", queued[0].OrderNumber);
    }

    // ── The post behind it ─────────────────────────────────────────────

    [Fact]
    public async Task A_queued_approval_is_posted_in_the_approvers_name_and_cleared()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        var request = await QueueAsync(orderId, Approver);

        var result = await CreateService().PostRequestedApprovalAsync(orderId, request);

        Assert.Equal(SalesOrderApprovalPostOutcome.Posted, result.Outcome);
        Assert.Equal(Approver, result.ApproverUserId);
        Assert.Equal(91825, result.Order?.SAPDocNum);
        Assert.False(result.Order?.IsPostingToSap);
        Assert.Equal(1, _sap.Creates);

        var stored = await StoredAsync(orderId);
        Assert.Equal(SalesOrderStatus.Approved, stored.Status);
        Assert.Equal(91825, stored.SAPDocNum);
        Assert.Equal(252205, stored.SAPDocEntry);
        Assert.True(stored.IsSynced);
        Assert.Equal(Approver, stored.ApprovedByUserId);
        Assert.Contains("Approved by Ann Approver", stored.Comments);
        Assert.Null(stored.SapPostRequestedAt);
        Assert.Null(stored.SapPostRequestedByUserId);
        Assert.Equal(["SO-20261210-0001"], _locksTaken);
    }

    /// <summary>
    /// As when the approval ran in front of the approver: the order goes back to where it was, with
    /// SAP's reason on it, and nothing says Approved. The request is cleared, so it is not retried
    /// against a refusal that will not change by itself.
    /// </summary>
    [Fact]
    public async Task A_refused_post_returns_the_order_with_the_reason_and_clears_the_request()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        var request = await QueueAsync(orderId, Approver);
        _sap.CreateFailure = new Exception("Failed to create sales order: BadRequest - Customer CUST001 is inactive");

        var result = await CreateService().PostRequestedApprovalAsync(orderId, request);

        Assert.Equal(SalesOrderApprovalPostOutcome.Refused, result.Outcome);
        Assert.Equal(Approver, result.ApproverUserId);
        Assert.Same(_sap.CreateFailure, result.Failure);
        Assert.Equal(SalesOrderStatus.Pending, result.Order?.Status);
        Assert.False(result.Order?.IsPostingToSap);

        var stored = await StoredAsync(orderId);
        Assert.Equal(SalesOrderStatus.Pending, stored.Status);
        Assert.Null(stored.SAPDocNum);
        Assert.Null(stored.ApprovedByUserId);
        Assert.Null(stored.ApprovedDate);
        Assert.Contains("inactive", stored.SyncError);
        Assert.DoesNotContain("Approved by", stored.Comments ?? string.Empty);
        Assert.Null(stored.SapPostRequestedAt);
    }

    [Fact]
    public async Task A_credit_refusal_is_reported_as_a_refusal()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        var request = await QueueAsync(orderId, Approver);

        var result = await CreateService(overCreditLimit: true).PostRequestedApprovalAsync(orderId, request);

        Assert.Equal(SalesOrderApprovalPostOutcome.Refused, result.Outcome);
        Assert.IsType<CreditLimitExceededException>(result.Failure);
        Assert.Equal(0, _sap.Creates);
        Assert.Null((await StoredAsync(orderId)).SapPostRequestedAt);
    }

    /// <summary>
    /// Two nodes can each pick the request up. The one that finds it already served, or replaced
    /// by a later approval, does nothing: no post, and no second set of notifications.
    /// </summary>
    [Fact]
    public async Task A_request_that_was_already_served_is_left_alone()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        var request = await QueueAsync(orderId, Approver);
        await SetRequestAsync(orderId, request.AddSeconds(30), OtherApprover);

        var result = await CreateService(sapUnused: true).PostRequestedApprovalAsync(orderId, request);

        Assert.Equal(SalesOrderApprovalPostOutcome.Superseded, result.Outcome);
        Assert.Null(result.Order);
        Assert.Equal(request.AddSeconds(30), (await StoredAsync(orderId)).SapPostRequestedAt);
    }

    [Fact]
    public async Task A_request_cleared_while_waiting_for_the_lock_is_left_alone()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        var request = await QueueAsync(orderId, Approver);

        // The other node finishes with the order while this one waits for its lock.
        var service = CreateService(sapUnused: true, onLock: () => SetRequestAsync(orderId, null, null));
        var result = await service.PostRequestedApprovalAsync(orderId, request);

        Assert.Equal(SalesOrderApprovalPostOutcome.Superseded, result.Outcome);
        Assert.Equal(0, _sap.Creates);
    }

    /// <summary>
    /// The node stopping is not SAP refusing: the request stays for the next pass, which finds the
    /// order in SAP through the duplicate guards if the create had already gone.
    /// </summary>
    [Fact]
    public async Task A_post_cancelled_by_the_node_stopping_keeps_its_request()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        var request = await QueueAsync(orderId, Approver);
        using var stopping = new CancellationTokenSource();
        _sap.OnPricing = stopping.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService().PostRequestedApprovalAsync(orderId, request, stopping.Token));

        var stored = await StoredAsync(orderId);
        Assert.Equal(request, stored.SapPostRequestedAt);
        Assert.Equal(Approver, stored.SapPostRequestedByUserId);
        Assert.Equal(0, _sap.Creates);
    }

    [Fact]
    public async Task An_order_rejected_before_its_post_is_refused_and_cleared()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Rejected);
        var request = new DateTime(2026, 12, 10, 6, 0, 0, DateTimeKind.Utc);
        await SetRequestAsync(orderId, request, Approver);

        var result = await CreateService(sapUnused: true).PostRequestedApprovalAsync(orderId, request);

        Assert.Equal(SalesOrderApprovalPostOutcome.Refused, result.Outcome);
        Assert.Equal(SalesOrderStatus.Rejected, (await StoredAsync(orderId)).Status);
        Assert.Null((await StoredAsync(orderId)).SapPostRequestedAt);
    }

    /// <summary>
    /// An order whose last post SAP could not confirm is held from reposting for five minutes from
    /// when that was recorded. Approving it again must not restart the hold, or it never ends: every
    /// re-approval would find itself inside a hold it had just begun.
    /// </summary>
    [Fact]
    public async Task Approving_an_unconfirmed_order_again_posts_it_once_its_hold_has_passed()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        await _context.SalesOrders
            .Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(o => o.SyncError, "The SAP posting result is uncertain for sales order SO-20261210-0001. The app could not confirm whether SAP accepted the create request.")
                .SetProperty(o => o.UpdatedAt, DateTime.UtcNow.AddMinutes(-10)));
        var request = await QueueAsync(orderId, Approver);

        var result = await CreateService().PostRequestedApprovalAsync(orderId, request);

        Assert.Equal(SalesOrderApprovalPostOutcome.Posted, result.Outcome);
        Assert.Equal(1, _sap.Creates);
        Assert.Equal(91825, (await StoredAsync(orderId)).SAPDocNum);
    }

    // ── Changes refused while the post is owed ─────────────────────────

    [Theory]
    [InlineData(SalesOrderStatus.Rejected)]
    [InlineData(SalesOrderStatus.Cancelled)]
    [InlineData(SalesOrderStatus.OnHold)]
    public async Task A_queued_order_cannot_change_status(SalesOrderStatus status)
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        await QueueAsync(orderId, Approver);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService(sapUnused: true).UpdateStatusAsync(orderId, status, OtherApprover));

        Assert.Contains("being posted to SAP", refusal.Message);
        Assert.Equal(SalesOrderStatus.Pending, (await StoredAsync(orderId)).Status);
    }

    /// <summary>The post reads the order when it runs, so an edit now would send SAP what nobody approved.</summary>
    [Fact]
    public async Task A_queued_order_cannot_be_edited()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        await QueueAsync(orderId, Approver);
        var edit = new CreateSalesOrderRequest
        {
            CardCode = "CUST001",
            CardName = "Corner Shop",
            Currency = "USD",
            Lines =
            {
                new CreateSalesOrderLineRequest { ItemCode = "ITM049", Quantity = 40, UnitPrice = 60m, UoMCode = "EA", WarehouseCode = "01" }
            }
        };

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().UpdateAsync(orderId, edit));

        Assert.Contains("being posted to SAP", refusal.Message);
        Assert.Equal(4, (await _context.SalesOrderLines.AsNoTracking().SingleAsync(line => line.SalesOrderId == orderId)).Quantity);
    }

    [Fact]
    public async Task A_queued_order_cannot_be_deleted()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        await QueueAsync(orderId, Approver);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService(sapUnused: true).DeleteAsync(orderId));

        Assert.Contains("being posted to SAP", refusal.Message);
        Assert.True(await _context.SalesOrders.AnyAsync(o => o.Id == orderId));
    }

    [Fact]
    public async Task An_order_whose_post_has_settled_can_change_status_again()
    {
        var orderId = await AddOrderAsync(SalesOrderStatus.Pending);
        var request = await QueueAsync(orderId, Approver);
        _sap.CreateFailure = new Exception("Failed to create sales order: BadRequest - Item ITM049 is inactive");
        await CreateService().PostRequestedApprovalAsync(orderId, request);

        var rejected = await CreateService(sapUnused: true).UpdateStatusAsync(orderId, SalesOrderStatus.Rejected, OtherApprover);

        Assert.Equal(SalesOrderStatus.Rejected, rejected.Status);
    }

    // ── An order converted from a quotation ────────────────────────────

    /// <summary>
    /// The customer accepted the quoted price. Approval used to re-price every line from today's
    /// list, so a converted order reached SAP at a price nobody quoted.
    /// </summary>
    [Fact]
    public async Task An_order_from_a_quotation_keeps_the_quoted_price_and_its_link()
    {
        var orderId = await AddQuotedOrderAsync(withUnquotedLine: false);

        var order = await CreateService().ApproveAsync(orderId, Approver);

        Assert.Equal(91825, order.SAPDocNum);
        Assert.Equal(0, _sap.PricingCalls);

        var posted = Assert.Single(_sap.PostedLines);
        Assert.Equal(55m, posted.UnitPrice);
        Assert.Equal(SalesOrderLineEntity.SapQuotationObjectType, posted.BaseType);
        Assert.Equal(5000, posted.BaseEntry);
        Assert.Equal(3, posted.BaseLine);
    }

    [Fact]
    public async Task Only_the_lines_not_from_the_quotation_are_repriced()
    {
        var orderId = await AddQuotedOrderAsync(withUnquotedLine: true);

        await CreateService().ApproveAsync(orderId, Approver);

        Assert.Equal(1, _sap.PricingCalls);
        var quoted = Assert.Single(_sap.PostedLines, line => line.IsCopiedFromQuotation);
        var added = Assert.Single(_sap.PostedLines, line => !line.IsCopiedFromQuotation);
        Assert.Equal(55m, quoted.UnitPrice);
        Assert.Equal(60m, added.UnitPrice);
        Assert.Null(added.BaseEntry);
    }

    private async Task<int> AddQuotedOrderAsync(bool withUnquotedLine)
    {
        var order = new SalesOrderEntity
        {
            OrderNumber = "SO-20261211-0001",
            OrderDate = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc),
            CardCode = "CUST001",
            CardName = "Corner Shop",
            Currency = "USD",
            Status = SalesOrderStatus.Draft,
            Source = SalesOrderSource.Web,
            CreatedByUserId = Rep,
            SubTotal = 220m,
            DocTotal = 220m,
            Lines =
            {
                new SalesOrderLineEntity
                {
                    LineNum = 0,
                    ItemCode = "ITM049",
                    ItemDescription = "Halloumi 250g",
                    Quantity = 4,
                    UnitPrice = 55m,
                    LineTotal = 220m,
                    UoMCode = "EA",
                    WarehouseCode = "01",
                    BaseType = SalesOrderLineEntity.SapQuotationObjectType,
                    BaseEntry = 5000,
                    BaseLine = 3
                }
            }
        };

        if (withUnquotedLine)
        {
            order.Lines.Add(new SalesOrderLineEntity
            {
                LineNum = 1,
                ItemCode = "ITM049",
                ItemDescription = "Halloumi 250g",
                Quantity = 1,
                UnitPrice = 50m,
                LineTotal = 50m,
                UoMCode = "EA",
                WarehouseCode = "01"
            });
        }

        _context.SalesOrders.Add(order);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return order.Id;
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private async Task<DateTime> QueueAsync(int orderId, Guid approver)
    {
        await CreateService(sapUnused: true).RequestApprovalAsync(orderId, approver);
        return (await StoredAsync(orderId)).SapPostRequestedAt!.Value;
    }

    private async Task SetRequestAsync(int orderId, DateTime? requestedAt, Guid? approver)
    {
        await _context.SalesOrders
            .Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(o => o.SapPostRequestedAt, requestedAt)
                .SetProperty(o => o.SapPostRequestedByUserId, approver));
    }

    private async Task<SalesOrderEntity> StoredAsync(int orderId)
    {
        _context.ChangeTracker.Clear();
        return await _context.SalesOrders.AsNoTracking().SingleAsync(o => o.Id == orderId);
    }

    private async Task<int> AddOrderAsync(
        SalesOrderStatus status,
        string orderNumber = "SO-20261210-0001",
        int? sapDocNum = null,
        int? sapDocEntry = null)
    {
        var order = new SalesOrderEntity
        {
            OrderNumber = orderNumber,
            OrderDate = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc),
            CardCode = "CUST001",
            CardName = "Corner Shop",
            Currency = "USD",
            Status = status,
            Source = SalesOrderSource.Web,
            CreatedByUserId = Rep,
            SAPDocNum = sapDocNum,
            SAPDocEntry = sapDocEntry,
            IsSynced = sapDocNum.HasValue,
            SubTotal = 240m,
            DocTotal = 240m,
            Lines =
            {
                new SalesOrderLineEntity
                {
                    LineNum = 0,
                    ItemCode = "ITM049",
                    ItemDescription = "Halloumi 250g",
                    Quantity = 4,
                    UnitPrice = 60m,
                    LineTotal = 240m,
                    UoMCode = "EA",
                    WarehouseCode = "01"
                }
            }
        };

        _context.SalesOrders.Add(order);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return order.Id;
    }

    private SalesOrderService CreateService(
        bool sapUnused = false,
        bool overCreditLimit = false,
        Func<Task>? onLock = null)
    {
        var creditLimitService = StubProxy.For<ICreditLimitService>((method, _) =>
            method.Name == nameof(ICreditLimitService.CheckSalesOrderAsync)
                ? Task.FromResult(overCreditLimit
                    ? new CreditLimitCheckResult
                    {
                        IsWithinLimit = false,
                        Message = "CUST001 is 140.00 over its credit limit.",
                        CreditAccountCardCode = "CUST001",
                        CreditLimit = 100m,
                        Exposure = 340m
                    }
                    : CreditLimitCheckResult.Allowed())
                : throw new InvalidOperationException($"Unexpected call to {method.Name}"));

        var priceCatalog = StubProxy.For<ILocalPriceCatalogService>((method, _) =>
            throw new InvalidOperationException($"Unexpected call to {method.Name}"));

        return new SalesOrderService(
            _context,
            sapUnused ? StubProxy.Unused<ISAPServiceLayerClient>() : _sap.Client,
            NullLogger<SalesOrderService>.Instance,
            new NoOpNotificationService(),
            StubProxy.Unused<IBusinessPartnerService>(),
            priceCatalog,
            new AcquiringIdempotencyStore().Store,
            creditLimitService,
            Options.Create(new TaxSettings { VatRate = 0m }))
        {
            PostFailureRecheckFirstDelay = TimeSpan.FromMilliseconds(1),
            PostingLockOverride = async (orderNumber, _) =>
            {
                _locksTaken.Add(orderNumber);
                if (onLock is not null)
                {
                    await onLock();
                }

                return new NoLock();
            }
        };
    }

    private sealed class NoLock : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>SAP as the approval sees it: prices, no existing document, and the create.</summary>
    private sealed class FakeSap
    {
        public int Creates { get; private set; }
        public int PricingCalls { get; private set; }
        public List<SalesOrderLineEntity> PostedLines { get; } = [];
        public Exception? CreateFailure { get; set; }
        public Action? OnPricing { get; set; }

        public ISAPServiceLayerClient Client => StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(ISAPServiceLayerClient.GetItemPricesForCustomerAsync):
                    PricingCalls++;
                    OnPricing?.Invoke();
                    ((CancellationToken)args![2]!).ThrowIfCancellationRequested();
                    return Task.FromResult(new List<ItemPriceByListDto>
                    {
                        new() { ItemCode = "ITM049", Price = 60m, PriceListNum = 15 }
                    });
                case nameof(ISAPServiceLayerClient.GetSpecialPricesForBPWithStatusAsync):
                    return Task.FromResult(new SpecialPriceLookupResult(
                        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase),
                        true));
                case nameof(ISAPServiceLayerClient.GetItemsByCodesAsync):
                    return EmptyResult(method);
                case nameof(ISAPServiceLayerClient.GetSalesOrderByOrderNumberAsync):
                    return Task.FromResult<SAPSalesOrder?>(null);
                case nameof(ISAPServiceLayerClient.GetSalesOrdersByOrderNumbersAsync):
                    return Task.FromResult<IReadOnlyDictionary<string, SAPSalesOrder>>(
                        new Dictionary<string, SAPSalesOrder>());
                case nameof(ISAPServiceLayerClient.CreateSalesOrderAsync):
                    Creates++;
                    PostedLines.AddRange(((SalesOrderEntity)args![0]!).Lines);
                    if (CreateFailure is not null)
                    {
                        return Task.FromException<SAPSalesOrder>(CreateFailure);
                    }

                    return Task.FromResult(new SAPSalesOrder { DocEntry = 252205, DocNum = 91825, DocCurrency = "USD", DocTotal = 240m });
                case nameof(ISAPServiceLayerClient.GetSalesOrderByDocEntryAsync):
                    return Task.FromResult<SAPSalesOrder?>(
                        new SAPSalesOrder { DocEntry = 252205, DocNum = 91825, DocCurrency = "USD", DocTotal = 240m });
                default:
                    throw new InvalidOperationException($"ISAPServiceLayerClient.{method.Name} was not expected.");
            }
        });

        private static object EmptyResult(MethodInfo method)
        {
            var resultType = method.ReturnType.GetGenericArguments()[0];
            var empty = resultType.IsInterface
                ? Activator.CreateInstance(typeof(List<>).MakeGenericType(resultType.GetGenericArguments()[0]))
                : Activator.CreateInstance(resultType);
            return typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(resultType)
                .Invoke(null, [empty])!;
        }
    }

    /// <summary>The posting marker store: always acquires, and records nothing.</summary>
    private sealed class AcquiringIdempotencyStore
    {
        public IIdempotencyRequestStore Store => StubProxy.For<IIdempotencyRequestStore>((method, _) =>
        {
            switch (method.Name)
            {
                case nameof(IIdempotencyRequestStore.TryAcquireAsync):
                    var responseType = method.GetGenericArguments()[0];
                    var resultType = typeof(IdempotencyAcquireResult<>).MakeGenericType(responseType);
                    var acquired = Activator.CreateInstance(
                        resultType,
                        IdempotencyAcquireOutcome.Acquired,
                        (long?)7,
                        null,
                        (DateTime?)DateTime.UtcNow,
                        null);
                    return typeof(Task).GetMethod(nameof(Task.FromResult))!
                        .MakeGenericMethod(resultType)
                        .Invoke(null, [acquired]);
                case nameof(IIdempotencyRequestStore.CompleteAsync):
                case nameof(IIdempotencyRequestStore.ReleaseAsync):
                    return Task.CompletedTask;
                default:
                    throw new InvalidOperationException($"IIdempotencyRequestStore.{method.Name} was not expected.");
            }
        });
    }

    /// <summary>See MobileOrderCreditHoldTests: SQLite has no store-generated row version.</summary>
    private sealed class SqliteApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<SalesOrderEntity>()
                .Property(order => order.RowVersion)
                .IsConcurrencyToken(false)
                .HasDefaultValue(new byte[] { 1 });
        }
    }
}
