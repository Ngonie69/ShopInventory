using ErrorOr;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.FiscalPrintForms;
using ShopInventory.Features.VanSalesDocuments;
using ShopInventory.Features.VanSalesDocuments.Commands.CloseUnsignedVanSale;
using ShopInventory.Features.VanSalesDocuments.Queries.GetVanSalesInvoices;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// An online van sale the device never signed can be closed as not a sale, and then nothing signs it.
/// </summary>
/// <remarks>
/// On 2026-12-16 a VAN004 rep sent the same basket twice (INV48190 and INV48202) while every fiscal device was
/// blocked. Both rows were left unsigned. Any resend of either van order would sign it, so the one the customer
/// did not take had to be closed for good, by an administrator, with the reason on the record.
/// </remarks>
public sealed class CloseUnsignedVanSaleTests : IDisposable
{
    private static readonly Guid Admin = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid Cashier = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly DateTime Day = new(2026, 12, 16);
    private static readonly DateTime SoldAtUtc = new(2026, 12, 16, 13, 52, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public CloseUnsignedVanSaleTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        _context.Users.AddRange(
            new User { Id = Admin, Username = "ngoni", PasswordHash = "x", Role = "Admin", IsActive = true },
            new User { Id = Cashier, Username = "till1", PasswordHash = "x", Role = "Cashier", IsActive = true });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task An_unsigned_sale_whose_hold_lapsed_is_closed_and_leaves_the_list()
    {
        Seed("VAN004-INV-1", ReservationStatus.Expired, DesktopSaleFiscalizationStatus.Pending);
        Assert.Single((await ListAsync()).Rows);

        var result = await CloseAsync("VAN004-INV-1", "Sold again as INV48202");

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.False(result.Value.ReleasedStock);

        var sale = Sale("VAN004-INV-1");
        Assert.NotNull(sale.ClosedAsNotSaleAtUtc);
        Assert.Equal("ngoni", sale.ClosedAsNotSaleBy);
        Assert.Equal("Sold again as INV48202", sale.ClosedAsNotSaleReason);
        Assert.Equal(DesktopSaleFiscalizationStatus.Failed, sale.FiscalizationStatus);
        Assert.Contains("Closed as not a sale by ngoni", sale.FiscalError);
        Assert.Contains("Sold again as INV48202", sale.FiscalError);

        Assert.Empty((await ListAsync()).Rows);
    }

    [Fact]
    public async Task A_refused_sale_still_holding_stock_is_closed_and_its_stock_released()
    {
        Seed("VAN004-INV-2", ReservationStatus.Pending, DesktopSaleFiscalizationStatus.Failed);

        var result = await CloseAsync("VAN004-INV-2", "Goods never left the van");

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.True(result.Value.ReleasedStock);

        var reservation = _context.StockReservations.AsNoTracking().Single(r => r.ExternalReferenceId == "VAN004-INV-2");
        Assert.Equal(ReservationStatus.Cancelled, reservation.Status);
        Assert.StartsWith("Closed as not a sale:", reservation.CancellationReason);
    }

    [Fact]
    public async Task Only_an_administrator_may_close_a_sale()
    {
        Seed("VAN004-INV-3", ReservationStatus.Expired, DesktopSaleFiscalizationStatus.Pending);

        var result = await CloseAsync("VAN004-INV-3", "Sold again", caller: Cashier);

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Forbidden, result.FirstError.Type);
        Assert.Null(Sale("VAN004-INV-3").ClosedAsNotSaleAtUtc);
    }

    [Fact]
    public async Task A_reason_is_required()
    {
        Seed("VAN004-INV-4", ReservationStatus.Expired, DesktopSaleFiscalizationStatus.Pending);

        var result = await CloseAsync("VAN004-INV-4", "  no ");

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Validation, result.FirstError.Type);
    }

    [Theory]
    [InlineData("signed")]
    [InlineData("unresolved")]
    [InlineData("in SAP")]
    [InlineData("still signing")]
    [InlineData("queued")]
    public async Task A_sale_that_is_or_may_become_a_sale_is_not_closed(string state)
    {
        var reservationStatus = state == "still signing" ? ReservationStatus.Pending : ReservationStatus.Expired;
        var status = state switch
        {
            "signed" => DesktopSaleFiscalizationStatus.Success,
            "unresolved" => DesktopSaleFiscalizationStatus.Failed,
            _ => DesktopSaleFiscalizationStatus.Pending
        };

        var reservation = Seed("VAN004-INV-5", reservationStatus, status);
        var sale = _context.DesktopSales.Single(s => s.ExternalReferenceId == "VAN004-INV-5");
        sale.FiscalizationRequiresReconciliation = state == "unresolved";
        sale.FiscalReceiptNumber = state == "signed" ? "31923" : null;
        sale.SapDocNum = state == "in SAP" ? 790001 : null;

        if (state == "queued")
        {
            _context.InvoiceQueue.Add(new InvoiceQueueEntity
            {
                ReservationId = reservation.ReservationId,
                ExternalReference = "VAN004-INV-5",
                CustomerCode = "VAN004",
                InvoicePayload = "{}",
                Status = InvoiceQueueStatus.RequiresReview,
                SourceSystem = SaleSourceSystems.VanSales
            });
        }

        await _context.SaveChangesAsync();

        var result = await CloseAsync("VAN004-INV-5", "Sold again as INV48202");

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Conflict, result.FirstError.Type);
        Assert.Null(Sale("VAN004-INV-5").ClosedAsNotSaleAtUtc);
    }

    /// <summary>
    /// The point of closing: the handset resending the van order must not get the sale signed. The device
    /// is wired to fail the test if it is asked anything at all.
    /// </summary>
    [Fact]
    public async Task A_resend_of_a_closed_sale_is_refused_before_the_device_is_asked()
    {
        var reservation = Seed("VAN004-INV-6", ReservationStatus.Expired, DesktopSaleFiscalizationStatus.Pending);
        Assert.False((await CloseAsync("VAN004-INV-6", "Sold again as INV48202")).IsError);
        _context.ChangeTracker.Clear();

        var outcome = await Poster().FiscaliseThenPostAsync(
            new VanSaleFiscalFirstRequest(
                reservation.ReservationId,
                DocDate: "2026-12-16",
                DocDueDate: "2026-12-16",
                NumAtCard: null,
                Comments: null,
                AmountPaid: 67.52m,
                MayAlreadyBeFiscalised: true),
            CancellationToken.None);

        Assert.Equal(VanSaleFiscalFirstStatus.NotPostable, outcome.Status);
        Assert.Contains("closed as not a sale", outcome.Error);
        Assert.Equal(DesktopSaleFiscalizationStatus.Failed, Sale("VAN004-INV-6").FiscalizationStatus);
    }

    [Fact]
    public void A_receipt_wins_over_a_closure()
    {
        var closedAt = DateTime.UtcNow;

        Assert.True(UnsignedVanSaleClosure.IsClosed(closedAt, DesktopSaleFiscalizationStatus.Failed));
        Assert.False(UnsignedVanSaleClosure.IsClosed(closedAt, DesktopSaleFiscalizationStatus.Success));
        Assert.False(UnsignedVanSaleClosure.IsClosed(null, DesktopSaleFiscalizationStatus.Pending));
    }

    // --- helpers ---

    private Task<ErrorOr<CloseUnsignedVanSaleResult>> CloseAsync(string reference, string reason, Guid? caller = null) =>
        new CloseUnsignedVanSaleHandler(
                _context,
                StubProxy.For<IAuditService>((_, _) => Task.CompletedTask),
                NullLogger<CloseUnsignedVanSaleHandler>.Instance)
            .Handle(new CloseUnsignedVanSaleCommand(caller ?? Admin, reference, reason), CancellationToken.None);

    private async Task<VanSalesInvoicesResult> ListAsync()
    {
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await new GetVanSalesInvoicesHandler(_context, Options.Create(new TaxSettings())).Handle(
            new GetVanSalesInvoicesQuery(Day, Day), CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private DesktopSaleEntity Sale(string reference)
    {
        _context.ChangeTracker.Clear();
        return _context.DesktopSales.AsNoTracking().Single(s => s.ExternalReferenceId == reference);
    }

    private StockReservationEntity Seed(string reference, string reservationStatus, DesktopSaleFiscalizationStatus status)
    {
        var reservation = new StockReservationEntity
        {
            ExternalReferenceId = reference,
            SourceSystem = SaleSourceSystems.VanSales,
            CardCode = "VAN004",
            CardName = "Van 4",
            RouteCustomerCode = "TRYAGAIN1",
            RouteCustomerName = "Try Again 1",
            Currency = "USD",
            PaymentMethod = "Cash",
            TotalValue = 58.44m,
            Status = reservationStatus,
            CreatedAt = SoldAtUtc,
            ExpiresAt = SoldAtUtc.AddHours(1),
            CreatedBy = Admin.ToString(),
            Lines =
            [
                new StockReservationLineEntity
                {
                    LineNum = 0, ItemCode = "VHU002", OriginalQuantity = 50, ReservedQuantity = 50,
                    UnitPrice = 1m, LineTotal = 50m, WarehouseCode = "VAN004", TaxCode = "S1"
                }
            ]
        };

        _context.StockReservations.Add(reservation);
        _context.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = reference,
            SourceSystem = SaleSourceSystems.VanSalesOnline,
            CardCode = "VAN004",
            RouteCustomerCode = "TRYAGAIN1",
            RouteCustomerName = "Try Again 1",
            WarehouseCode = "VAN004",
            Currency = "USD",
            DocDate = Day,
            TotalAmount = 67.52m,
            VatAmount = 9.08m,
            ConsolidationStatus = DesktopSaleConsolidationStatus.Consolidated,
            FiscalizationStatus = status,
            CreatedAt = SoldAtUtc
        });
        _context.SaveChanges();
        return reservation;
    }

    private VanSaleFiscalFirstPoster Poster()
    {
        var fiscalisation = StubProxy.For<IFiscalizationService>((method, _) =>
            throw new InvalidOperationException($"The fiscal device must not be asked about a closed sale ({method.Name})."));

        var tax = Options.Create(new TaxSettings { VatRate = 0.155m });

        return new VanSaleFiscalFirstPoster(
            _context,
            StubProxy.Unused<IStockReservationService>(),
            new DesktopSaleFiscaliser(
                fiscalisation,
                StubProxy.Unused<INotificationService>(),
                tax,
                NoFiscalPrintFormChoices.Instance,
                NullLogger<DesktopSaleFiscaliser>.Instance),
            DesktopCreditPosters.Idle(_context),
            tax,
            NullLogger<VanSaleFiscalFirstPoster>.Instance);
    }
}
