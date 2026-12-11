using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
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

    private QuotationService Service() =>
        new(_context, MobileSalesOrderListTests.UnreachableSapClient.Create(), NullLogger<QuotationService>.Instance);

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
