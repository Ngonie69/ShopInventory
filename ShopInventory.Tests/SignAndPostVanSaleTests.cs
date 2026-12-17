using ErrorOr;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Stock;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.FiscalPrintForms;
using ShopInventory.Features.VanSalesDocuments;
using ShopInventory.Features.VanSalesDocuments.Commands.SignAndPostVanSale;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// An administrator can sign and post an online van sale the handset left unsigned, the way the handset's
/// resend would, after checking the van still has the goods.
/// </summary>
/// <remarks>
/// On 2026-12-16 INV48192 and INV48202 were left Pending with no receipt and no queue entry when a refused
/// notification broke their save. Nothing on the server could sign them, and their holds lapsed an hour later.
/// </remarks>
public sealed class SignAndPostVanSaleTests : IDisposable
{
    private const string VanOrder = "VAN008-INV-20261216-9AC08A";
    private static readonly Guid Admin = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid Cashier = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly DateTime Day = new(2026, 12, 16);
    private static readonly DateTime SoldAtUtc = new(2026, 12, 16, 13, 52, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    private readonly TaxSettings _tax = new()
    {
        VatRate = 0.155m,
        RatesByTaxCode = new(StringComparer.OrdinalIgnoreCase) { ["S1"] = 0.155m }
    };

    /// <summary>What reached the van's stock check, the device, SAP and the queue, in order.</summary>
    private readonly List<string> _calls = [];

    private readonly List<ConfirmReservationRequest> _confirms = [];
    private readonly List<(CreateStockReservationRequest Request, VanSaleFiscalFirstOutcome Outcome)> _queued = [];

    private Func<FiscalizationResult?> _existingReceipt = () => null;
    private Func<FiscalizationResult> _sign = Signed;
    private Func<ConfirmReservationResponseDto> _confirm = Posted;
    private Func<(bool, List<StockReservationErrorDto>)> _stock = () => (true, []);

    public SignAndPostVanSaleTests()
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
    public async Task A_sale_whose_hold_lapsed_is_checked_against_the_van_then_signed_and_posted()
    {
        Seed(ReservationStatus.Expired);

        var result = await SignAsync();

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.Equal(SignAndPostVanSaleOutcomes.Posted, result.Value.Outcome);
        Assert.Equal("32100", result.Value.FiscalReceiptNumber);
        Assert.Equal(838400, result.Value.SapDocNum);
        Assert.Contains("receipt 32100", result.Value.Message);
        Assert.Contains("invoice 838400", result.Value.Message);

        // The stock first, then the device asked before it signs, then SAP.
        Assert.Equal(["stock", "lookup", "sign", "post"], _calls);

        var sale = Sale();
        Assert.Equal(DesktopSaleFiscalizationStatus.Success, sale.FiscalizationStatus);
        Assert.Equal("32100", sale.FiscalReceiptNumber);
        Assert.Equal(838400, sale.SapDocNum);

        // Dated the day the goods left, not the day the office caught up with it.
        Assert.Equal("2026-12-16", Assert.Single(_confirms).DocDate);
        Assert.False(_confirms[0].Fiscalize);
        Assert.Empty(_queued);
    }

    [Fact]
    public async Task A_receipt_the_device_already_holds_is_adopted_rather_than_signed_again()
    {
        Seed(ReservationStatus.Expired);
        _existingReceipt = () => new FiscalizationResult
        {
            Success = true, ReceiptGlobalNo = "32050", DeviceSerial = "DEV-46669", FiscalDayNo = "301"
        };

        var result = await SignAsync();

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.Equal("32050", result.Value.FiscalReceiptNumber);
        Assert.DoesNotContain("sign", _calls);
        Assert.Equal("32050", Sale().FiscalReceiptNumber);
    }

    [Fact]
    public async Task Nothing_is_signed_when_the_van_no_longer_holds_the_goods()
    {
        Seed(ReservationStatus.Expired);
        _stock = () => (false, [new StockReservationErrorDto { Message = "VHU002: 12 on the van, 50 asked for" }]);

        var result = await SignAsync();

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Conflict, result.FirstError.Type);
        Assert.Contains("no longer holds the goods", result.FirstError.Description);
        Assert.Contains("VHU002", result.FirstError.Description);

        Assert.Equal(["stock"], _calls);
        Assert.Equal(DesktopSaleFiscalizationStatus.Pending, Sale().FiscalizationStatus);
        Assert.Equal(ReservationStatus.Expired, Reservation().Status);
    }

    [Fact]
    public async Task A_refusal_from_the_device_releases_the_stock_it_took_back()
    {
        Seed(ReservationStatus.Expired);
        _sign = () => new FiscalizationResult { Success = false, Message = "Device 46669 is blocked" };

        var result = await SignAsync();

        Assert.True(result.IsError);
        Assert.Contains("Device 46669 is blocked", result.FirstError.Description);
        Assert.DoesNotContain("post", _calls);

        Assert.Equal(DesktopSaleFiscalizationStatus.Failed, Sale().FiscalizationStatus);
        var reservation = Reservation();
        Assert.Equal(ReservationStatus.Expired, reservation.Status);
        Assert.StartsWith(UnsignedHold.ReleasedPrefix, reservation.CancellationReason);
        Assert.Empty(_queued);
    }

    [Fact]
    public async Task A_signed_sale_SAP_refuses_is_handed_to_the_invoice_queue()
    {
        Seed(ReservationStatus.Expired);
        _confirm = () => new ConfirmReservationResponseDto { Success = false, Message = "Service Layer timed out" };

        var result = await SignAsync();

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.Equal(SignAndPostVanSaleOutcomes.Signed, result.Value.Outcome);
        Assert.Null(result.Value.SapDocNum);
        Assert.Contains("invoice queue will post it", result.Value.Message);

        var (request, outcome) = Assert.Single(_queued);
        Assert.Equal(VanSaleFiscalFirstStatus.AwaitingSap, outcome.Status);
        Assert.Equal(VanOrder, request.GetExternalReference());
        Assert.Equal("VAN008", request.CardCode);
        var line = Assert.Single(request.Lines);
        Assert.Equal("VHU002", line.ItemCode);
        Assert.Equal(50, line.Quantity);

        // Holding the stock while it waits for SAP: the goods left on a receipt.
        Assert.Equal(ReservationStatus.Pending, Reservation().Status);
    }

    [Fact]
    public async Task Only_an_administrator_may_sign_a_sale_from_the_office()
    {
        Seed(ReservationStatus.Expired);

        var result = await SignAsync(Cashier);

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Forbidden, result.FirstError.Type);
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData("signed")]
    [InlineData("unresolved")]
    [InlineData("in SAP")]
    [InlineData("queued")]
    [InlineData("closed")]
    [InlineData("still signing")]
    [InlineData("cancelled")]
    public async Task A_sale_something_else_has_or_may_have_signed_is_refused_before_anything_is_asked(string state)
    {
        var reservationStatus = state switch
        {
            "still signing" => ReservationStatus.Pending,
            "cancelled" => ReservationStatus.Cancelled,
            _ => ReservationStatus.Expired
        };

        var reservation = Seed(reservationStatus);
        var sale = _context.DesktopSales.Single(s => s.ExternalReferenceId == VanOrder);
        sale.FiscalizationStatus = state == "signed" ? DesktopSaleFiscalizationStatus.Success : sale.FiscalizationStatus;
        sale.FiscalReceiptNumber = state == "signed" ? "31923" : null;
        sale.FiscalizationRequiresReconciliation = state == "unresolved";
        sale.SapDocNum = state == "in SAP" ? 790001 : null;
        sale.ClosedAsNotSaleAtUtc = state == "closed" ? DateTime.UtcNow : null;

        if (state == "queued")
        {
            _context.InvoiceQueue.Add(new InvoiceQueueEntity
            {
                ReservationId = reservation.ReservationId,
                ExternalReference = VanOrder,
                CustomerCode = "VAN008",
                InvoicePayload = "{}",
                Status = InvoiceQueueStatus.RequiresReview,
                SourceSystem = SaleSourceSystems.VanSales
            });
        }

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await SignAsync();

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Conflict, result.FirstError.Type);
        Assert.Empty(_calls);
    }

    /// <summary>INV48192 as it stood on 17 December: Pending, no receipt, no queue entry, hold lapsed.</summary>
    [Fact]
    public void The_drawer_offers_it_for_a_sale_left_as_INV48192_was()
    {
        Assert.Null(UnsignedVanSaleSigning.Refusal(
            SaleSourceSystems.VanSalesOnline,
            DesktopSaleFiscalizationStatus.Pending,
            requiresReconciliation: false,
            receiptNumber: null,
            sapDocNum: null,
            closedAtUtc: null,
            ReservationStatus.Expired,
            queueStatus: null));

        Assert.NotNull(UnsignedVanSaleSigning.Refusal(
            SaleSourceSystems.VanSales,
            DesktopSaleFiscalizationStatus.Pending,
            requiresReconciliation: false,
            receiptNumber: null,
            sapDocNum: null,
            closedAtUtc: null,
            ReservationStatus.Expired,
            queueStatus: null));
    }

    // --- helpers ---

    private async Task<ErrorOr<SignAndPostVanSaleResult>> SignAsync(Guid? caller = null)
    {
        var reservations = StubProxy.For<IStockReservationService>((method, args) => method.Name switch
        {
            nameof(IStockReservationService.ValidateStockAvailabilityAsync) => Record("stock", Task.FromResult(_stock())),
            nameof(IStockReservationService.ConfirmReservationAsync) =>
                Record("post", Task.FromResult(ConfirmWith((ConfirmReservationRequest)args![0]!))),
            _ => throw new InvalidOperationException($"IStockReservationService.{method.Name} was not expected.")
        });

        var fiscalisation = StubProxy.For<IFiscalizationService>((method, _) => method.Name switch
        {
            nameof(IFiscalizationService.FindPreSapReceiptAsync) => Record("lookup", Task.FromResult(_existingReceipt())),
            nameof(IFiscalizationService.FiscalizePreSapInvoiceAsync) => Record("sign", Task.FromResult(_sign())),
            _ => throw new InvalidOperationException($"IFiscalizationService.{method.Name} was not expected.")
        });

        var notifications = StubProxy.For<INotificationService>((method, _) => method.Name switch
        {
            nameof(INotificationService.CreateNotificationAsync) => Task.FromResult(0),
            _ => throw new InvalidOperationException($"INotificationService.{method.Name} was not expected.")
        });

        var queue = StubProxy.For<IInvoiceQueueService>((method, args) => method.Name switch
        {
            nameof(IInvoiceQueueService.EnqueueSignedVanSaleAsync) => Task.FromResult<InvoiceQueueResultDto?>(
                QueueWith((CreateStockReservationRequest)args![0]!, (VanSaleFiscalFirstOutcome)args[3]!)),
            _ => throw new InvalidOperationException($"IInvoiceQueueService.{method.Name} was not expected.")
        });

        var tax = Options.Create(_tax);
        var poster = new VanSaleFiscalFirstPoster(
            _context,
            reservations,
            new DesktopSaleFiscaliser(
                fiscalisation, notifications, tax, NoFiscalPrintFormChoices.Instance, NullLogger<DesktopSaleFiscaliser>.Instance),
            DesktopCreditPosters.Idle(_context),
            tax,
            NullLogger<VanSaleFiscalFirstPoster>.Instance);

        var result = await new SignAndPostVanSaleHandler(
                _context,
                reservations,
                poster,
                queue,
                StubProxy.For<IAuditService>((_, _) => Task.CompletedTask),
                NullLogger<SignAndPostVanSaleHandler>.Instance)
            .Handle(new SignAndPostVanSaleCommand(caller ?? Admin, VanOrder), CancellationToken.None);

        _context.ChangeTracker.Clear();
        return result;
    }

    private T Record<T>(string call, T value)
    {
        _calls.Add(call);
        return value;
    }

    private ConfirmReservationResponseDto ConfirmWith(ConfirmReservationRequest request)
    {
        _confirms.Add(request);
        return _confirm();
    }

    private InvoiceQueueResultDto QueueWith(CreateStockReservationRequest request, VanSaleFiscalFirstOutcome outcome)
    {
        _calls.Add("queue");
        _queued.Add((request, outcome));
        return new InvoiceQueueResultDto { Success = true, QueueId = 1, ExternalReference = VanOrder };
    }

    private static FiscalizationResult Signed() => new()
    {
        Success = true,
        ReceiptGlobalNo = "32100",
        DeviceSerial = "DEV-46669",
        QRCode = "qr",
        VerificationCode = "vc",
        FiscalDayNo = "301"
    };

    private static ConfirmReservationResponseDto Posted() => new()
    {
        Success = true,
        SAPDocEntry = 912345,
        SAPDocNum = 838400
    };

    private DesktopSaleEntity Sale() =>
        _context.DesktopSales.AsNoTracking().Single(s => s.ExternalReferenceId == VanOrder);

    private StockReservationEntity Reservation() =>
        _context.StockReservations.AsNoTracking().Single(r => r.ExternalReferenceId == VanOrder);

    private StockReservationEntity Seed(string reservationStatus)
    {
        var reservation = new StockReservationEntity
        {
            ExternalReferenceId = VanOrder,
            SourceSystem = SaleSourceSystems.VanSales,
            CardCode = "VAN008",
            CardName = "Van 8",
            RouteCustomerCode = "MUNHURUKA",
            RouteCustomerName = "Munhuruka",
            Currency = "USD",
            PaymentMethod = TenderTypes.Cash,
            TotalValue = 114.97m,
            Status = reservationStatus,
            CreatedAt = SoldAtUtc,
            ExpiresAt = SoldAtUtc.AddHours(1),
            CreatedBy = Admin.ToString(),
            Lines =
            [
                new StockReservationLineEntity
                {
                    LineNum = 0, ItemCode = "VHU002", ItemDescription = "Yoghurt 150ml",
                    OriginalQuantity = 50, ReservedQuantity = 50, UnitPrice = 2.2994m, LineTotal = 114.97m,
                    WarehouseCode = "VAN008", TaxCode = "S1"
                }
            ]
        };

        _context.StockReservations.Add(reservation);
        _context.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = VanOrder,
            SourceSystem = SaleSourceSystems.VanSalesOnline,
            CardCode = "VAN008",
            CardName = "Munhuruka",
            RouteCustomerCode = "MUNHURUKA",
            RouteCustomerName = "Munhuruka",
            WarehouseCode = "VAN008",
            Currency = "USD",
            PaymentMethod = TenderTypes.Cash,
            DocDate = Day,
            TotalAmount = 132.79m,
            VatAmount = 17.82m,
            AmountPaid = 132.79m,
            ConsolidationStatus = DesktopSaleConsolidationStatus.Consolidated,
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Pending,
            CreatedAt = SoldAtUtc,
            Lines =
            [
                new DesktopSaleLineEntity
                {
                    LineNum = 0, ItemCode = "VHU002", ItemDescription = "Yoghurt 150ml", Quantity = 50,
                    UnitPrice = 2.2994m, LineTotal = 114.97m, WarehouseCode = "VAN008", TaxCode = "S1",
                    TaxPercent = 15.5m
                }
            ]
        });
        _context.SaveChanges();
        return reservation;
    }
}
