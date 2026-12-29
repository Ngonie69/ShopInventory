using System.Security.Claims;
using ErrorOr;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Data;
using ShopInventory.Web.Features.Approvals;
using ShopInventory.Web.Features.Approvals.Commands.AddApproved;
using ShopInventory.Web.Features.Approvals.Commands.DecideApproval;
using ShopInventory.Web.Features.Approvals.Queries.GetApprovalQueue;
using ShopInventory.Web.Features.Approvals.Queries.GetMyDecisionsToday;
using ShopInventory.Web.Features.Approvals.Sources;
using ShopInventory.Web.Features.CreditNoteApprovals.Queries.GetCreditNoteApprovals;
using ShopInventory.Web.Features.SapTransferApprovals.Queries.GetSapTransferApprovals;
using ShopInventory.Web.Features.StockWriteOffs.Queries.GetStockWriteOffs;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>What /approvals reads, who it lets decide, and what it refuses to do on their behalf.</summary>
public sealed class ApprovalsInboxTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<WebAppDbContext> _options;
    private readonly List<object?[]> _audited = [];

    public ApprovalsInboxTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<WebAppDbContext>().UseSqlite(_connection).Options;
        using var context = new WebAppDbContext(_options);
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public void The_page_opens_for_exactly_the_roles_that_have_something_to_decide()
    {
        var decide = ApprovalSources.All.SelectMany(source => source.Roles.Split(',')).ToHashSet();

        Assert.Equal(decide.Order(), UserRoles.ApprovalsInboxRoles.Split(',').Order());
        Assert.DoesNotContain("Manager", decide);
    }

    [Fact]
    public void Every_kind_has_one_registered_source_and_the_right_ones_can_add()
    {
        var registered = new ServiceCollection().AddApprovalSources();

        Assert.Equal(Enum.GetValues<ApprovalSourceKind>().Order(), ApprovalSources.All.Select(info => info.Kind).Order());
        Assert.Equal(ApprovalSources.All.Count, registered.Select(service => service.ImplementationType).Distinct().Count());
        Assert.Equal(
            ApprovalSources.All.Count(info => info.HasApprovedLane),
            registered.Count(service => service.ImplementationType!.IsAssignableTo(typeof(IApprovedDraftSource))));
    }

    /// <summary>Portal access has no API behind it, so these handlers are the only check there is.</summary>
    [Fact]
    public async Task A_role_outside_a_sources_own_is_refused_before_the_source_is_touched()
    {
        foreach (var info in ApprovalSources.All)
        {
            var source = new FakeSource(info.Kind);
            var item = Item(info.Kind);
            var manager = Caller("Manager");

            var read = await new GetApprovalQueueHandler([source], NullLogger<GetApprovalQueueHandler>.Instance)
                .Handle(new GetApprovalQueueQuery(info.Kind, ApprovalLane.Waiting, manager), default);
            var decided = await Decide(source).Handle(new DecideApprovalCommand(item, Approve(), manager), default);
            var added = await new AddApprovedHandler([source], Audit(), NullLogger<AddApprovedHandler>.Instance)
                .Handle(new AddApprovedCommand(item, "id", manager), default);

            Assert.All([read.IsError, decided.IsError, added.IsError], Assert.True);
            Assert.Equal(0, source.Calls);
        }

        Assert.Empty(_audited);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("   ", false)]
    [InlineData("Not our stock", true)]
    public void Turning_down_needs_a_reason(string? reason, bool valid)
    {
        var command = new DecideApprovalCommand(Item(ApprovalSourceKind.Transfers), new ApprovalDecision(false, reason, null, "id"), Caller("Admin"));

        Assert.Equal(valid, new DecideApprovalValidator().Validate(command).IsValid);
        Assert.True(new DecideApprovalValidator().Validate(command with { Decision = Approve() }).IsValid);
    }

    [Fact]
    public async Task A_decision_is_audited_with_its_result()
    {
        var item = Item(ApprovalSourceKind.Transfers);
        await Decide(new FakeSource(item.Source)).Handle(
            new DecideApprovalCommand(item, new ApprovalDecision(false, "Not our stock", null, "id"), Caller("Admin")), default);
        await Decide(new FakeSource(item.Source) { Throws = true }).Handle(new DecideApprovalCommand(item, Approve(), Caller("Admin")), default);

        Assert.Equal(2, _audited.Count);
        Assert.Contains("Turned down: Somebody, 10.00 USD. Reason: Not our stock", _audited[0]);
        Assert.Contains(true, _audited[0]);
        Assert.Contains(false, _audited[1]);
    }

    [Fact]
    public async Task Decided_today_is_this_persons_own_and_only_since_midnight()
    {
        await using (var db = new WebAppDbContext(_options))
        {
            AuditLog Log(string user, DateTime at, bool success = true, string action = AuditActions.DecideOnApprovalsInbox) => new()
            {
                Username = user, UserRole = "Admin", Action = action, EntityType = "Transfer", EntityId = "PT-1", Details = $"{user} {success} {action}",
                Timestamp = at, IsSuccess = success
            };
            db.AuditLogs.AddRange(
                Log("tester", DateTime.UtcNow), Log("other", DateTime.UtcNow), Log("tester", DateTime.UtcNow.AddDays(-2)),
                Log("tester", DateTime.UtcNow, success: false), Log("tester", DateTime.UtcNow, action: AuditActions.Login));
            await db.SaveChangesAsync();
        }

        var result = await new GetMyDecisionsTodayHandler(new Factory(_options), NullLogger<GetMyDecisionsTodayHandler>.Instance)
            .Handle(new GetMyDecisionsTodayQuery(Caller("Admin")), default);

        Assert.Equal($"tester True {AuditActions.DecideOnApprovalsInbox}", Assert.Single(result.Value).Text);
    }

    [Fact]
    public async Task Portal_access_is_granted_or_suspended_once_and_a_wrong_email_is_flagged()
    {
        await using (var db = new WebAppDbContext(_options))
        {
            foreach (var code in new[] { "AAA001", "BBB001" })
            {
                db.Set<CustomerPortalUser>().Add(new CustomerPortalUser
                {
                    CardCode = code, CardName = code, Email = "asker@example.test", PasswordHash = "x", PasswordSalt = "x",
                    Status = CustomerPortalUser.PendingStatus, IsActive = false, CreatedAt = DateTime.UtcNow
                });
            }

            db.CachedBusinessPartners.Add(new CachedBusinessPartner { CardCode = "AAA001", CardName = "AAA001", Email = "other@example.test" });
            await db.SaveChangesAsync();
        }

        var source = new PortalAccessSource(new Factory(_options), NullLogger<PortalAccessSource>.Instance);
        var items = (await source.LoadAsync(ApprovalLane.Waiting, Caller("Admin"), default)).Value.Items;
        Assert.Equal(2, items.Count);
        var detail = (await source.LoadDetailAsync(items[0], Caller("Admin"), default)).Value;
        Assert.Contains("not the one in SAP", Assert.Single(detail.Warnings).Title);

        Assert.False((await source.DecideAsync(items[0], Approve(), default)).IsError);
        Assert.False((await source.DecideAsync(items[1], new ApprovalDecision(false, "Unknown", null, "id"), default)).IsError);
        Assert.True((await source.DecideAsync(items[1], Approve(), default)).IsError);

        await using var after = new WebAppDbContext(_options);
        var accounts = await after.Set<CustomerPortalUser>().OrderBy(account => account.CardCode).ToListAsync();
        Assert.True(accounts[0].IsActive);
        Assert.False(accounts[1].IsActive);
        Assert.Equal("Suspended", accounts[1].Status);
        Assert.Empty((await source.LoadAsync(ApprovalLane.Waiting, Caller("Admin"), default)).Value.Items);
    }

    /// <summary>The API sets any status from any other, so a stale inbox could cancel an order already sent.</summary>
    [Fact]
    public async Task An_order_approved_since_is_not_cancelled_by_a_stale_inbox()
    {
        var orders = StubProxy.For<IPurchaseOrderService>((method, _) => method.Name == nameof(IPurchaseOrderService.GetPurchaseOrderByIdAsync)
            ? Task.FromResult<PurchaseOrderDto?>(new PurchaseOrderDto { Id = 7, OrderNumber = "PO-7", Status = PurchaseOrderStatus.Approved })
            : throw new InvalidOperationException($"{method.Name} must not be called."));

        var result = await new PurchaseOrderApprovalSource(orders, Audit()).DecideAsync(
            Item(ApprovalSourceKind.PurchaseOrders), new ApprovalDecision(false, "Too dear", null, "id"), default);

        Assert.True(result.IsError);
        Assert.Contains("PO-7", result.FirstError.Description);
    }

    [Fact]
    public async Task Credit_notes_are_read_to_the_end_of_the_queue_and_only_the_decidable_are_listed()
    {
        var cursors = new List<int?>();
        var mediator = StubProxy.For<IMediator>((_, args) =>
        {
            var query = Assert.IsType<GetCreditNoteApprovalsQuery>(args![0]);
            cursors.Add(query.BeforeCode);
            return Task.FromResult<ErrorOr<CreditNoteApprovalListResponseDto>>(new CreditNoteApprovalListResponseDto
            {
                Items =
                [
                    new() { Code = 100 - cursors.Count, CardName = "Mine", CanDecide = true, CanApprove = true, DocTotal = 5m, DocCurrency = "USD" },
                    new() { Code = 50 - cursors.Count, CardName = "Somebody else's" }
                ],
                NextCursor = cursors.Count == 1 ? 99 : null
            });
        });

        var queue = (await new CreditNoteApprovalSource(mediator).LoadAsync(ApprovalLane.Waiting, Caller("Admin"), default)).Value;

        Assert.Equal([null, 99], cursors);
        Assert.False(queue.Truncated);
        Assert.Equal(["99", "98"], queue.Items.Select(item => item.Key));
    }

    [Fact]
    public async Task A_held_transfer_somebody_else_decides_is_not_listed()
    {
        var mediator = StubProxy.For<IMediator>((_, args) =>
        {
            Assert.True(Assert.IsType<GetSapTransferApprovalsQuery>(args![0]).Filter!.AwaitingApproval);
            return Task.FromResult<ErrorOr<SapTransferApprovalListResponseDto>>(new SapTransferApprovalListResponseDto
            {
                Items = [new() { DraftEntry = 1, DecidableRequestCode = 9 }, new() { DraftEntry = 2 }]
            });
        });

        var queue = (await new HeldTransferSource(mediator).LoadAsync(ApprovalLane.Waiting, Caller("WashBay"), default)).Value;

        Assert.Equal("1", Assert.Single(queue.Items).Key);
    }

    [Theory]
    [InlineData("Requested", true, true)]
    [InlineData("PostFailed", true, true)]
    [InlineData("PostFailed", false, false)]
    [InlineData("Posted", true, false)]
    public async Task A_till_write_off_waits_until_sap_has_taken_it(string status, bool fromTill, bool waits)
    {
        var mediator = StubProxy.For<IMediator>((_, args) => Task.FromResult<ErrorOr<StockWriteOffListResponse>>(new StockWriteOffListResponse
        {
            Items = Assert.IsType<GetStockWriteOffsQuery>(args![0]).Status == status
                ? [new() { Id = 3, WarehouseCode = "SHOP01", Status = status, Source = fromTill ? "Till" : "Web" }]
                : []
        }));

        var queue = (await new WriteOffApprovalSource(mediator).LoadAsync(ApprovalLane.Waiting, Caller("Admin"), default)).Value;
        var detail = WriteOffApprovalSource.ToDetail(new StockWriteOffDetail { Id = 3, WarehouseCode = "SHOP01", Status = status, Source = fromTill ? "Till" : "Web" });

        Assert.Equal(waits ? 1 : 0, queue.Items.Count);
        Assert.Equal(waits, detail.CanApprove);
        Assert.Equal(waits, detail.CanTurnDown);
    }

    /// <summary>Confirming broken stock is counting it, which the inbox cannot do.</summary>
    [Fact]
    public async Task Broken_stock_can_be_turned_down_here_but_never_approved()
    {
        var detail = BreakageApprovalSource.ToDetail(new MarketBreakageDetailDto { Status = MarketBreakageStatus.Pending, VanWarehouseCode = "VAN1" });
        Assert.True(detail.CanTurnDown);
        Assert.False(detail.CanApprove);

        var result = await new BreakageApprovalSource(StubProxy.Unused<IMediator>()).DecideAsync(Item(ApprovalSourceKind.Breakages), Approve(), default);
        Assert.True(result.IsError);
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    public void A_cash_up_is_approved_only_by_somebody_else_and_only_when_it_adds_up(bool own, bool changed, bool needsReason, bool canApprove)
    {
        var detail = CashUpApprovalSource.ToDetail(new VendingCashUpSheetModel
        {
            CashUpId = 4, Status = VendingCashUpStatus.Submitted, Revision = 3, WarehouseCode = "W1",
            SavedByCaller = own, SalesChangedSinceCount = changed, NeedsReason = needsReason
        });

        Assert.Equal(canApprove, detail.CanApprove);
        Assert.True(detail.CanTurnDown);
        Assert.Equal("3", detail.Token);
    }

    [Fact]
    public void A_cash_ups_key_survives_the_round_trip_and_its_variance_reads_plainly()
    {
        var key = new CashUpApprovalSource.CashUpKey(4, Guid.NewGuid(), "PROYG 2", new DateTime(2026, 12, 21));

        Assert.Equal(key, CashUpApprovalSource.CashUpKey.Parse(key.ToString()));
        Assert.Equal("6.00 USD short", CashUpApprovalSource.Variances([("USD", -6m), ("ZiG", 0m)]));
        Assert.Equal("Balanced", CashUpApprovalSource.Variances([("USD", 0m)]));
        Assert.Equal("Not counted", CashUpApprovalSource.Variances([("USD", null)]));
    }

    /// <summary>The requester may change a transfer while it waits, so the API is told which lines were read.</summary>
    [Fact]
    public async Task A_transfer_decision_names_the_lines_that_were_shown()
    {
        object?[]? sent = null;
        var source = new PendingTransferSource(StubProxy.For<IInventoryTransferService>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IInventoryTransferService.GetPendingTransferAsync):
                    return Task.FromResult<PendingInventoryTransferDto?>(new() { LinesVersion = "9F2C41D07A3BE655" });
                case nameof(IInventoryTransferService.CheckPendingTransferStockAsync):
                    return Task.FromResult<PendingTransferStockCheck?>(null);
                default:
                    Assert.Equal(nameof(IInventoryTransferService.DecidePendingTransferAsync), method.Name);
                    sent = args;
                    return Task.FromResult<(bool, string, InventoryTransferDto?)>((true, "Approved.", null));
            }
        }));
        var item = Item(ApprovalSourceKind.Transfers) with { Key = Guid.NewGuid().ToString() };

        var detail = await source.LoadDetailAsync(item, Caller("StockController"), default);
        await source.DecideAsync(item, Approve() with { Token = detail.Value.Token }, default);

        Assert.Equal("9F2C41D07A3BE655", sent!.Last());
    }

    [Fact]
    public void A_request_change_shows_the_due_date_and_comments_it_would_set()
    {
        var both = TransferRequestChangeSource.ToDetail(new()
        {
            ProposedDueDate = new DateOnly(2027, 1, 20), ProposedComments = "Needed for Friday"
        });
        var cleared = TransferRequestChangeSource.ToDetail(new() { ProposedComments = "" });
        var neither = TransferRequestChangeSource.ToDetail(new());

        Assert.Contains(both.Facts, fact => fact.ToString().Contains("Changed to 20 Jan 2027"));
        Assert.Contains(both.Facts, fact => fact.ToString().Contains("Needed for Friday"));
        Assert.Contains(cleared.Facts, fact => fact.ToString().Contains("Cleared"));
        Assert.Equal(3, neither.Facts.Count);
    }

    private DecideApprovalHandler Decide(IApprovalSource source) => new([source], Audit(), NullLogger<DecideApprovalHandler>.Instance);

    private IAuditService Audit() => StubProxy.For<IAuditService>((method, args) =>
    {
        Assert.Equal(nameof(IAuditService.LogAsync), method.Name);
        _audited.Add(args!);
        return Task.CompletedTask;
    });

    private static ApprovalDecision Approve() => new(true, null, null, "id");

    private static ApprovalCaller Caller(string role) => new(new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.Name, "tester")], "Test")));

    private static ApprovalItem Item(ApprovalSourceKind kind) => new()
    {
        Source = kind, Category = ApprovalSources.Info(kind).Category, Key = "7", Kind = "Request", Reference = "7", Name = "Somebody", Figure = "10.00 USD"
    };

    private sealed class FakeSource(ApprovalSourceKind kind) : IApprovedDraftSource
    {
        public int Calls { get; private set; }
        public bool Throws { get; init; }
        public ApprovalSourceKind Kind => kind;

        public Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<ErrorOr<ApprovalQueue>>(ApprovalQueue.Empty);
        }

        public Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<ErrorOr<ApprovalDetail>>(new ApprovalDetail());
        }

        public Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken) => Done();

        public Task<ErrorOr<ApprovalOutcome>> AddAsync(ApprovalItem item, string clientRequestId, CancellationToken cancellationToken) => Done();

        private Task<ErrorOr<ApprovalOutcome>> Done()
        {
            Calls++;
            return Throws ? throw new HttpRequestException("gone") : Task.FromResult<ErrorOr<ApprovalOutcome>>(new ApprovalOutcome("Done."));
        }
    }

    private sealed class Factory(DbContextOptions<WebAppDbContext> options) : IDbContextFactory<WebAppDbContext>
    {
        public WebAppDbContext CreateDbContext() => new(options);
    }
}
