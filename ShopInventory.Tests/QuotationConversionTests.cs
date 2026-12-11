using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
using ShopInventory.Features.Quotations.Commands.ConvertSapQuotationToSalesOrder;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Converting a quotation from the SAP view of the quotations page.
/// </summary>
/// <remarks>
/// 2026-12-11: QT-20261211-0002 was posted to SAP as DocEntry 5000. The SAP view keys its rows by
/// DocEntry, and its convert button sent 5000 to the route that looks up the local Id, so eleven
/// clicks in eight minutes each came back "Quotation with ID 5000 not found". The SAP route resolves
/// DocEntry to the local quotation and never tries one key against the other.
/// </remarks>
public sealed class QuotationConversionTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public QuotationConversionTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new SqliteApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task A_quotation_posted_to_SAP_converts_by_its_DocEntry()
    {
        var rep = await AddUserAsync();
        var quotation = await AddQuotationAsync("QT-20261211-0002", sapDocEntry: 5000);

        var order = await Service().ConvertSapQuotationToSalesOrderAsync(5000, rep.Id);

        Assert.NotNull(order);
        Assert.Equal("BUD001", order!.CardCode);

        await _context.Entry(quotation).ReloadAsync();
        Assert.Equal(QuotationStatus.Converted, quotation.Status);
        Assert.Equal(order.Id, quotation.SalesOrderId);
    }

    /// <summary>
    /// The hazard a lookup of "Id or DocEntry" would carry: a local Id equal to another quotation's
    /// DocEntry converts the wrong one.
    /// </summary>
    [Fact]
    public async Task A_DocEntry_never_matches_another_quotations_local_Id()
    {
        var rep = await AddUserAsync();
        var bystander = await AddQuotationAsync("QT-20261211-0001", sapDocEntry: 4997);
        var target = await AddQuotationAsync("QT-20261211-0002", sapDocEntry: bystander.Id);

        await Service().ConvertSapQuotationToSalesOrderAsync(bystander.Id, rep.Id);

        await _context.Entry(bystander).ReloadAsync();
        await _context.Entry(target).ReloadAsync();
        Assert.Equal(QuotationStatus.Approved, bystander.Status);
        Assert.Equal(QuotationStatus.Converted, target.Status);
    }

    [Fact]
    public async Task A_quotation_created_directly_in_SAP_is_refused_with_a_reason()
    {
        var rep = await AddUserAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Service().ConvertSapQuotationToSalesOrderAsync(1234, rep.Id));

        Assert.Contains("created directly in SAP", refused.Message);
    }

    /// <summary>
    /// SAP leaves the quotation open after a ShopInventory conversion, so the SAP view still shows
    /// the button. The second click is told why, not that the status is wrong.
    /// </summary>
    [Fact]
    public async Task A_second_conversion_says_it_was_already_converted()
    {
        var rep = await AddUserAsync();
        await AddQuotationAsync("QT-20261211-0002", sapDocEntry: 5000);
        await Service().ConvertSapQuotationToSalesOrderAsync(5000, rep.Id);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Service().ConvertSapQuotationToSalesOrderAsync(5000, rep.Id));

        Assert.Contains("already been converted", refused.Message);
    }

    [Fact]
    public async Task The_local_route_still_converts_by_local_Id()
    {
        var rep = await AddUserAsync();
        var quotation = await AddQuotationAsync("QT-20261211-0002", sapDocEntry: 5000);

        var order = await Service().ConvertToSalesOrderAsync(quotation.Id, rep.Id);

        Assert.NotNull(order);
        await _context.Entry(quotation).ReloadAsync();
        Assert.Equal(QuotationStatus.Converted, quotation.Status);
    }

    // ── The link to the SAP quotation ──────────────────────────────────

    /// <summary>
    /// The link is what lets SAP close the quotation once it is ordered. Without it the quotation stays
    /// open in SAP and the SAP view keeps offering to convert it.
    /// </summary>
    [Fact]
    public async Task Each_line_is_based_on_the_SAP_quotation_line()
    {
        var rep = await AddUserAsync();
        await AddQuotationAsync("QT-20261211-0002", sapDocEntry: 5000);

        var order = await Service(OpenSapQuotation()).ConvertSapQuotationToSalesOrderAsync(5000, rep.Id);

        var line = Assert.Single(await LinesOfAsync(order!.Id));
        Assert.Equal(SalesOrderLineEntity.SapQuotationObjectType, line.BaseType);
        Assert.Equal(5000, line.BaseEntry);
        Assert.Equal(0, line.BaseLine);
        Assert.Equal(50m, line.UnitPrice);
    }

    /// <summary>
    /// Repricing can change a quotation here after SAP has it. SAP refuses a based line that asks for
    /// more than its base, so the line goes unbased and the order still posts.
    /// </summary>
    [Fact]
    public async Task A_line_that_no_longer_matches_SAP_is_ordered_without_a_link()
    {
        var rep = await AddUserAsync();
        await AddQuotationAsync("QT-20261211-0002", sapDocEntry: 5000);
        var sap = OpenSapQuotation();
        sap.DocumentLines![0].Quantity = 1;

        var order = await Service(sap).ConvertSapQuotationToSalesOrderAsync(5000, rep.Id);

        var line = Assert.Single(await LinesOfAsync(order!.Id));
        Assert.Null(line.BaseType);
        Assert.Null(line.BaseEntry);
        Assert.Null(line.BaseLine);
    }

    [Theory]
    [InlineData("bost_Close", "tNO", "closed in SAP")]
    [InlineData("bost_Open", "tYES", "cancelled in SAP")]
    public async Task A_quotation_SAP_has_closed_or_cancelled_is_refused(string status, string cancelled, string reason)
    {
        var rep = await AddUserAsync();
        var quotation = await AddQuotationAsync("QT-20261211-0002", sapDocEntry: 5000);
        var sap = OpenSapQuotation();
        sap.DocumentStatus = status;
        sap.Cancelled = cancelled;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Service(sap).ConvertSapQuotationToSalesOrderAsync(5000, rep.Id));

        Assert.Contains(reason, refused.Message);
        await _context.Entry(quotation).ReloadAsync();
        Assert.Equal(QuotationStatus.Approved, quotation.Status);
        Assert.Empty(_context.SalesOrders);
    }

    /// <summary>SAP being unreachable for the check is no reason to refuse an agreed quotation.</summary>
    [Fact]
    public async Task When_SAP_cannot_be_read_the_order_is_made_without_a_link()
    {
        var rep = await AddUserAsync();
        await AddQuotationAsync("QT-20261211-0002", sapDocEntry: 5000);
        var unreachable = StubProxy.For<ISAPServiceLayerClient>((_, _) =>
            Task.FromException<SAPQuotation?>(new HttpRequestException("SAP is down")));

        var order = await new QuotationService(_context, unreachable, NullLogger<QuotationService>.Instance)
            .ConvertSapQuotationToSalesOrderAsync(5000, rep.Id);

        Assert.NotNull(order);
        Assert.Null(Assert.Single(await LinesOfAsync(order!.Id)).BaseEntry);
    }

    // ── Posting the order ──────────────────────────────────────────────

    [Fact]
    public async Task The_converted_order_is_posted_to_SAP_in_the_reps_name()
    {
        var rep = await AddUserAsync();
        await AddQuotationAsync("QT-20261211-0002", sapDocEntry: 5000);
        Guid? approvedBy = null;
        var salesOrders = StubProxy.For<ISalesOrderService>((method, args) =>
        {
            Assert.Equal(nameof(ISalesOrderService.ApproveAsync), method.Name);
            approvedBy = (Guid)args![1]!;
            return Task.FromResult(new DTOs.SalesOrderDto { Id = (int)args[0]!, OrderNumber = "SO-20261211-0001", SAPDocNum = 91900 });
        });

        var result = await new ConvertSapQuotationToSalesOrderHandler(
                Service(), salesOrders, NullLogger<ConvertSapQuotationToSalesOrderHandler>.Instance)
            .Handle(new ConvertSapQuotationToSalesOrderCommand(5000, rep.Id), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(91900, result.Value.SAPDocNum);
        Assert.Equal(rep.Id, approvedBy);
    }

    /// <summary>
    /// The conversion has happened by the time SAP is asked, so a refusal is reported on the order,
    /// which waits as a draft, rather than as a failed conversion the rep would try again.
    /// </summary>
    [Fact]
    public async Task A_SAP_refusal_leaves_a_draft_with_the_reason()
    {
        var rep = await AddUserAsync();
        var quotation = await AddQuotationAsync("QT-20261211-0002", sapDocEntry: 5000);
        var salesOrders = StubProxy.For<ISalesOrderService>((_, _) =>
            Task.FromException<DTOs.SalesOrderDto>(new InvalidOperationException("BUD001 is 140.00 over its credit limit.")));

        var result = await new ConvertSapQuotationToSalesOrderHandler(
                Service(), salesOrders, NullLogger<ConvertSapQuotationToSalesOrderHandler>.Instance)
            .Handle(new ConvertSapQuotationToSalesOrderCommand(5000, rep.Id), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Null(result.Value.SAPDocNum);
        Assert.Contains("credit limit", result.Value.SyncError);
        await _context.Entry(quotation).ReloadAsync();
        Assert.Equal(QuotationStatus.Converted, quotation.Status);
    }

    private async Task<List<SalesOrderLineEntity>> LinesOfAsync(int salesOrderId)
    {
        _context.ChangeTracker.Clear();
        return await _context.Set<SalesOrderLineEntity>()
            .Where(line => line.SalesOrderId == salesOrderId)
            .ToListAsync();
    }

    private static SAPQuotation OpenSapQuotation() => new()
    {
        DocEntry = 5000,
        DocNum = 1971,
        CardCode = "BUD001",
        DocumentStatus = "bost_Open",
        Cancelled = "tNO",
        DocumentLines = [new SAPQuotationLine { LineNum = 0, ItemCode = "YOG017", Quantity = 2 }]
    };

    private QuotationService Service(SAPQuotation? sapQuotation = null)
    {
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, _) =>
            method.Name == nameof(ISAPServiceLayerClient.GetQuotationByDocEntryAsync)
                ? Task.FromResult(sapQuotation ?? OpenSapQuotation())
                : throw new InvalidOperationException($"ISAPServiceLayerClient.{method.Name} was not expected."));

        return new QuotationService(_context, sap, NullLogger<QuotationService>.Instance);
    }

    private async Task<QuotationEntity> AddQuotationAsync(string number, int sapDocEntry)
    {
        var quotation = new QuotationEntity
        {
            QuotationNumber = number,
            SAPDocEntry = sapDocEntry,
            CardCode = "BUD001",
            CardName = "Test customer",
            Status = QuotationStatus.Approved,
            ValidUntil = DateTime.UtcNow.AddDays(14),
            DocTotal = 100m
        };
        quotation.Lines.Add(new QuotationLineEntity
        {
            LineNum = 0,
            ItemCode = "YOG017",
            ItemDescription = "Yoghurt",
            Quantity = 2,
            UnitPrice = 50m,
            LineTotal = 100m
        });

        _context.Quotations.Add(quotation);
        await _context.SaveChangesAsync();
        return quotation;
    }

    private async Task<User> AddUserAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = $"rep-{suffix}",
            Email = $"rep-{suffix}@example.test",
            PasswordHash = "x",
            Role = ApplicationRoles.SalesRep,
            IsActive = true
        };
        _context.Users.Add(user);
        await _context.SaveChangesAsync();
        return user;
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
