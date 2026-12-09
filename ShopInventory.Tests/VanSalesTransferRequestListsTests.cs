using ErrorOr;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.CreateTransferRequest;
using ShopInventory.Features.InventoryTransfers.Queries.GetTransferRequestsByWarehouse;
using ShopInventory.Features.VanSalesCompatibility;
using ShopInventory.Features.VanSalesCompatibility.Commands.CreateVanSalesTransferRequest;
using ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesTransferRequests;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Tests;

/// <summary>
/// A van's stock-request list, kept for a minute.
/// </summary>
/// <remarks>
/// SAP builds the list a request at a time with its lines, so the biggest van's took 13 s, and more
/// than half the opens came within a minute of the same van's last one. The list is reused for that
/// minute; what each request's status is still comes from the audit log on every open, and a request
/// the van raises must be on its next open.
/// </remarks>
public sealed class VanSalesTransferRequestListsTests : IDisposable
{
    private static readonly Guid Van = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private readonly ManualClock _clock = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly VanSalesTransferRequestLists _lists;
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public VanSalesTransferRequestListsTests()
    {
        _lists = new VanSalesTransferRequestLists(_cache, _clock);

        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_connection)
            .Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
        _cache.Dispose();
    }

    // ── The list ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_second_open_within_the_minute_does_not_wait_on_SAP()
    {
        var sap = new CountingSap(ListFor("VAN010", 1, 2));

        var first = await _lists.GetAsync("VAN010", sap.Read, CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(59));
        var second = await _lists.GetAsync("VAN010", sap.Read, CancellationToken.None);

        Assert.Equal(1, sap.Reads);
        Assert.Same(first.Value, second.Value);
    }

    [Fact]
    public async Task After_a_minute_SAP_is_read_again()
    {
        var sap = new CountingSap(ListFor("VAN010", 1));

        await _lists.GetAsync("VAN010", sap.Read, CancellationToken.None);
        _clock.Advance(VanSalesTransferRequestLists.Lifetime);
        await _lists.GetAsync("VAN010", sap.Read, CancellationToken.None);

        Assert.Equal(2, sap.Reads);
    }

    [Fact]
    public async Task Each_van_has_a_list_of_its_own()
    {
        var van10 = new CountingSap(ListFor("VAN010", 1));
        var van11 = new CountingSap(ListFor("VAN011", 2));

        await _lists.GetAsync("VAN010", van10.Read, CancellationToken.None);
        var other = await _lists.GetAsync("VAN011", van11.Read, CancellationToken.None);

        Assert.Equal(1, van11.Reads);
        Assert.Equal("VAN011", other.Value.Warehouse);
    }

    /// <summary>
    /// SAP timing out is not an empty list. Kept, it would tell the van it had no requests for a minute.
    /// </summary>
    [Fact]
    public async Task A_failed_read_is_not_kept()
    {
        var reads = 0;
        Task<ErrorOr<TransferRequestListResponseDto>> FailsOnce(CancellationToken _) =>
            Task.FromResult<ErrorOr<TransferRequestListResponseDto>>(++reads == 1
                ? Error.Failure("SAP.Timeout", "SAP did not answer.")
                : ListFor("VAN010", 1));

        var failed = await _lists.GetAsync("VAN010", FailsOnce, CancellationToken.None);
        var retried = await _lists.GetAsync("VAN010", FailsOnce, CancellationToken.None);

        Assert.True(failed.IsError);
        Assert.False(retried.IsError);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Forgetting_a_van_makes_its_next_open_read_SAP()
    {
        var sap = new CountingSap(ListFor("VAN010", 1));

        await _lists.GetAsync("VAN010", sap.Read, CancellationToken.None);
        _lists.Forget("VAN010");
        await _lists.GetAsync("VAN010", sap.Read, CancellationToken.None);

        Assert.Equal(2, sap.Reads);
    }

    [Fact]
    public async Task Forgetting_one_van_leaves_the_others_kept()
    {
        var van10 = new CountingSap(ListFor("VAN010", 1));
        var van11 = new CountingSap(ListFor("VAN011", 2));
        await _lists.GetAsync("VAN010", van10.Read, CancellationToken.None);
        await _lists.GetAsync("VAN011", van11.Read, CancellationToken.None);

        _lists.Forget("VAN010");
        await _lists.GetAsync("VAN011", van11.Read, CancellationToken.None);

        Assert.Equal(1, van11.Reads);
    }

    /// <summary>
    /// The race the forgetting exists for: SAP is part-way through the van's list when the van raises a
    /// request. That list was begun before the request existed, so keeping it would hide the request for
    /// a minute. The open that asked still gets it; the next open reads again.
    /// </summary>
    [Fact]
    public async Task A_read_under_way_when_the_van_raises_a_request_is_not_kept()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        async Task<ErrorOr<TransferRequestListResponseDto>> SlowRead(CancellationToken _)
        {
            if (++reads == 1)
                await release.Task;
            return ListFor("VAN010", reads);
        }

        var underWay = _lists.GetAsync("VAN010", SlowRead, CancellationToken.None);
        _lists.Forget("VAN010");
        release.SetResult();
        var answered = await underWay;

        var next = await _lists.GetAsync("VAN010", SlowRead, CancellationToken.None);

        Assert.False(answered.IsError);
        Assert.Equal(2, reads);
        Assert.Equal(2, next.Value.TransferRequests!.Single().DocEntry);
    }

    // ── The van's screen ─────────────────────────────────────────────────────

    [Fact]
    public async Task A_van_that_opens_its_list_twice_waits_on_SAP_once()
    {
        await AddVanAsync();
        var sent = new List<object>();
        var handler = ListHandler(Mediator(sent, ListFor("VAN010", 1, 2)));

        var first = await handler.Handle(new GetVanSalesTransferRequestsQuery(Van), CancellationToken.None);
        var second = await handler.Handle(new GetVanSalesTransferRequestsQuery(Van), CancellationToken.None);

        Assert.False(second.IsError, second.IsError ? second.FirstError.Description : null);
        Assert.Single(sent.OfType<GetTransferRequestsByWarehouseQuery>());
        Assert.Equal(first.Value.Select(order => order.DocEntry), second.Value.Select(order => order.DocEntry));
    }

    /// <summary>
    /// Only SAP's list is kept. A request converted here between two opens must show as converted on the
    /// second, not a minute later: the van would otherwise wait for stock that is already on its way.
    /// </summary>
    [Fact]
    public async Task A_request_converted_between_two_opens_shows_converted_on_the_second()
    {
        await AddVanAsync();
        var handler = ListHandler(Mediator([], ListFor("VAN010", 1, 2)));

        var before = await handler.Handle(new GetVanSalesTransferRequestsQuery(Van), CancellationToken.None);

        _context.AuditLogs.Add(new AuditLog
        {
            Username = "depot",
            UserRole = "Admin",
            Action = AuditActions.ConvertTransferRequest,
            EntityType = "TransferRequest",
            EntityId = "1",
            Timestamp = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();

        var after = await handler.Handle(new GetVanSalesTransferRequestsQuery(Van), CancellationToken.None);

        Assert.Equal(0, before.Value.Single(order => order.DocEntry == 1).Status);
        Assert.Equal(2, after.Value.Single(order => order.DocEntry == 1).Status);
        Assert.Equal(0, after.Value.Single(order => order.DocEntry == 2).Status);
    }

    [Fact]
    public async Task A_stock_request_the_van_raises_is_on_its_next_open()
    {
        await AddVanAsync();
        var sent = new List<object>();
        var mediator = Mediator(sent, ListFor("VAN010", 1));
        var list = ListHandler(mediator);
        var raise = new CreateVanSalesTransferRequestHandler(_context, mediator, _lists);

        await list.Handle(new GetVanSalesTransferRequestsQuery(Van), CancellationToken.None);
        var raised = await raise.Handle(
            new CreateVanSalesTransferRequestCommand(
                new VanSalesTransferRequest
                {
                    Branch = 1,
                    DocDate = "2026/12/09",
                    Items = [new VanSalesTransferRequestItem { Code = "CHE001", Quantity = 6 }]
                },
                Van),
            CancellationToken.None);
        await list.Handle(new GetVanSalesTransferRequestsQuery(Van), CancellationToken.None);

        Assert.False(raised.IsError, raised.IsError ? raised.FirstError.Description : null);
        Assert.Equal(2, sent.OfType<GetTransferRequestsByWarehouseQuery>().Count());
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────

    private GetVanSalesTransferRequestsHandler ListHandler(IMediator mediator) => new(_context, mediator, _lists);

    private async Task AddVanAsync()
    {
        _context.Users.Add(new User
        {
            Id = Van,
            Username = "van010",
            Email = "van010@example.com",
            PasswordHash = "x",
            Role = "Sales",
            IsActive = true,
            AssignedWarehouseCode = "VAN010",
            AssignedBusinessPartnerCode = "VAN010",
            AssignedCostCentreCode = "CC010",
            SupplyingWarehouseCode = "KEFGRC"
        });
        await _context.SaveChangesAsync();
    }

    private static TransferRequestListResponseDto ListFor(string warehouse, params int[] docEntries) => new()
    {
        Warehouse = warehouse,
        Count = docEntries.Length,
        TransferRequests = docEntries
            .Select(docEntry => new InventoryTransferRequestDto
            {
                DocEntry = docEntry,
                DocNum = 1000 + docEntry,
                DocDate = "2026-12-08",
                FromWarehouse = "KEFGRC",
                ToWarehouse = warehouse,
                DocumentStatus = "bost_Open"
            })
            .ToList()
    };

    /// <summary>Answers the van's list with <paramref name="list"/> and a raised request with an empty one.</summary>
    private static IMediator Mediator(List<object> sent, TransferRequestListResponseDto list) =>
        StubProxy.For<IMediator>((method, args) =>
        {
            if (method.Name != nameof(IMediator.Send))
                throw new InvalidOperationException($"Unexpected call to {method.Name}");

            var request = args![0]!;
            sent.Add(request);

            return request switch
            {
                GetTransferRequestsByWarehouseQuery => (object)Task.FromResult<ErrorOr<TransferRequestListResponseDto>>(list),
                CreateTransferRequestCommand => Task.FromResult<ErrorOr<InventoryTransferRequestDto>>(
                    new InventoryTransferRequestDto { DocEntry = 99, DocNum = 1099 }),
                _ => throw new InvalidOperationException($"No answer for {request.GetType().Name}")
            };
        });

    private sealed class CountingSap(TransferRequestListResponseDto list)
    {
        public int Reads { get; private set; }

        public Task<ErrorOr<TransferRequestListResponseDto>> Read(CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<ErrorOr<TransferRequestListResponseDto>>(list);
        }
    }
}
