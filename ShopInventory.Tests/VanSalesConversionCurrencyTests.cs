using ErrorOr;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Idempotency;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.ConvertSalesOrderToInvoice;
using ShopInventory.Features.TradingCutoff;
using ShopInventory.Features.VanSalesCompatibility.Commands.ConvertVanSalesSalesOrderToInvoice;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The currency a sales order is invoiced in when a van converts it.
/// </summary>
/// <remarks>
/// <para>The handset says USD on every conversion and sends the order's own unit prices, whatever the order
/// is in. An order keyed in ZiG at 120.00 was reserved, signed with ZIMRA and queued for SAP at USD 120.00,
/// and only a credit note undoes a signed receipt.</para>
///
/// <para>Driven from the van's own handler through the real conversion, so what is held here is the route the
/// handset calls and not one half of it.</para>
/// </remarks>
public sealed class VanSalesConversionCurrencyTests : IDisposable
{
    private static readonly Guid Rep = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private const string VanBusinessPartner = "C-VAN-006";
    private const string VanOrder = "VAN006-INV-20261218-C0FFEE";
    private const int OrderId = 7004;
    private const string MismatchCode = "DesktopIntegration.ConversionCurrencyMismatch";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<ApplicationDbContext> _options;
    private readonly SqliteApplicationDbContext _context;
    private readonly List<CreateStockReservationRequest> _reserved = [];
    private int _signed;

    public VanSalesConversionCurrencyTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _context = new SqliteApplicationDbContext(_options);
        _context.Database.EnsureCreated();

        _context.Users.Add(new User
        {
            Id = Rep,
            Username = "van-rep",
            PasswordHash = "not-a-real-hash",
            Role = ApplicationRoles.Sales,
            IsActive = true,
            AssignedBusinessPartnerCode = VanBusinessPartner,
            AssignedWarehouseCodes = """["VAN006"]""",
            AssignedCostCentreCode = "CC006"
        });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ── The van ─────────────────────────────────────────────────────────────

    // Every spelling an order is stored under: the office's form, SAP's own code, and the ISO one.
    [Theory]
    [InlineData("ZIG")]
    [InlineData("ZiG")]
    [InlineData("ZWG")]
    public async Task A_ZiG_order_is_not_invoiced_in_the_dollars_the_handset_claims(string orderCurrency)
    {
        GivenOrder(orderCurrency, unitPrice: 120m);

        var result = await WhenTheVanConverts(VanRequest("USD", ("CHE011", 120d)));

        Assert.True(result.IsError, "a ZiG order was invoiced in USD");
        Assert.Equal(MismatchCode, result.FirstError.Code);
        await AssertNothingHappenedAsync();
    }

    [Fact]
    public async Task A_handset_that_names_no_currency_is_read_as_dollars_and_refused_the_same()
    {
        GivenOrder("ZIG", unitPrice: 120m);

        var result = await WhenTheVanConverts(VanRequest(string.Empty, ("CHE011", 120d)));

        Assert.True(result.IsError);
        Assert.Equal(MismatchCode, result.FirstError.Code);
        await AssertNothingHappenedAsync();
    }

    /// <summary>
    /// A line the rep added carries the van's dollar catalogue price. Labelling the whole invoice with the
    /// order's currency would have sold it for ZiG 4.50.
    /// </summary>
    [Fact]
    public async Task A_dollar_line_added_to_a_ZiG_order_is_not_mixed_in()
    {
        GivenOrder("ZIG", unitPrice: 120m);

        var result = await WhenTheVanConverts(VanRequest("USD", ("CHE011", 120d), ("MILK01", 4.5d)));

        Assert.True(result.IsError);
        Assert.Equal(MismatchCode, result.FirstError.Code);
        await AssertNothingHappenedAsync();
    }

    /// <summary>
    /// The handset sorts an answer by its wording (KefalosVanSales <c>ConversionOutcome</c>). This one must
    /// read as a plain refusal: not as an invoice that exists, which records the order as converted and takes
    /// the goods off the van, and not as a reply that was lost.
    /// </summary>
    [Fact]
    public async Task The_refusal_names_both_currencies_and_reads_as_a_refusal_on_the_handset()
    {
        GivenOrder("ZIG", unitPrice: 120m);

        var result = await WhenTheVanConverts(VanRequest("USD", ("CHE011", 120d)));

        Assert.True(result.IsError);
        var message = result.FirstError.Description;
        Assert.Contains("SO-7004", message);
        Assert.Contains("ZiG", message);
        Assert.Contains("USD", message);
        Assert.Contains("office", message);

        string[] phrasesTheHandsetReadsAsSomethingElse =
        [
            "already", "duplicate", "current status: fulfilled", "did not confirm whether",
            "fiscal device could not be reached", "could not be fiscalised",
            "timeout", "timed out", "connection", "not found"
        ];
        Assert.All(
            phrasesTheHandsetReadsAsSomethingElse,
            phrase => Assert.DoesNotContain(phrase, message, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A refusal leaves the order free: no claim outlives it to block a conversion that is right.</summary>
    [Fact]
    public async Task A_refused_order_can_still_be_converted_in_its_own_currency()
    {
        GivenOrder("ZIG", unitPrice: 120m);
        Assert.True((await WhenTheVanConverts(VanRequest("USD", ("CHE011", 120d)))).IsError);

        // A handset that knows the order is in ZiG and says so, under the reference it minted next.
        var request = VanRequest("ZiG", ("CHE011", 120d));
        request.VanOrder = "VAN006-INV-20261218-BEEF00";
        var result = await WhenTheVanConverts(request);

        Assert.False(result.IsError, Describe(result));
        Assert.Equal(1, _signed);
        var reserved = Assert.Single(_reserved);
        Assert.Equal("ZiG", reserved.Currency);
        Assert.Equal(120m, Assert.Single(reserved.Lines).UnitPrice);
    }

    [Fact]
    public async Task A_dollar_order_is_not_invoiced_in_ZiG_either()
    {
        GivenOrder("USD", unitPrice: 4.5m);

        var result = await WhenTheVanConverts(VanRequest("ZiG", ("CHE011", 4.5d)));

        Assert.True(result.IsError);
        Assert.Equal(MismatchCode, result.FirstError.Code);
        await AssertNothingHappenedAsync();
    }

    /// <summary>
    /// The receipt exists, so a resend after a lost reply is answered with it. Refused, it would send the rep
    /// to have the office invoice an order that is invoiced.
    /// </summary>
    [Fact]
    public async Task A_resend_of_a_conversion_already_signed_is_answered_with_its_receipt()
    {
        GivenOrder("USD", unitPrice: 120m);
        var first = await WhenTheVanConverts(VanRequest("USD", ("CHE011", 120d)));
        Assert.False(first.IsError, Describe(first));

        await _context.IdempotencyRequests.ExecuteDeleteAsync();
        await _context.SalesOrders.ExecuteUpdateAsync(set => set.SetProperty(order => order.Currency, "ZiG"));

        var resent = await WhenTheVanConverts(VanRequest("USD", ("CHE011", 120d)));

        Assert.False(resent.IsError, Describe(resent));
        Assert.Equal("vc-server", resent.Value.VerificationCode);
        Assert.Equal(1, _signed);
    }

    // An order with no currency is listed to the handset as USD, and converts as it always has.
    [Theory]
    [InlineData("USD", "USD", "USD")]
    [InlineData("usd ", "USD", "USD")]
    [InlineData("USD", "", "USD")]
    [InlineData(null, "USD", "USD")]
    [InlineData("", "USD", "USD")]
    public async Task A_dollar_order_converts_as_it_always_has(string? orderCurrency, string sent, string invoiced)
    {
        GivenOrder(orderCurrency, unitPrice: 4.5m);

        // A changed price and an added line: the rep's lines are what is invoiced.
        var result = await WhenTheVanConverts(VanRequest(sent, ("CHE011", 4.25d), ("MILK01", 1.1d)));

        Assert.False(result.IsError, Describe(result));
        Assert.Equal("vc-server", result.Value.VerificationCode);
        Assert.Equal(1, _signed);

        var reserved = Assert.Single(_reserved);
        Assert.Equal(invoiced, reserved.Currency);
        Assert.Equal([4.25m, 1.1m], reserved.Lines.Select(line => line.UnitPrice));

        var sale = await _context.DesktopSales.AsNoTracking().SingleAsync();
        Assert.Equal(invoiced, sale.Currency);
        var queued = await _context.InvoiceQueue.AsNoTracking().SingleAsync();
        Assert.Equal(InvoiceQueueStatus.Fiscalized, queued.Status);
        Assert.Equal(invoiced, queued.Currency);
    }

    // ── The desktop and till route, which is left as it was ─────────────────

    [Theory]
    [InlineData("ZIG", null, "ZIG")]
    [InlineData("ZIG", "ZiG", "ZiG")]
    [InlineData("ZIG", "USD", "USD")]
    [InlineData("USD", null, "USD")]
    [InlineData("USD", "USD", "USD")]
    public async Task The_desktop_route_queues_in_the_callers_currency_or_else_the_orders(
        string orderCurrency, string? sent, string queuedIn)
    {
        GivenOrder(orderCurrency, unitPrice: 120m);

        // What DesktopIntegrationController sends: the request, the user, and nothing more.
        var result = await Conversion().Handle(
            new ConvertSalesOrderToInvoiceCommand(
                new ConvertSalesOrderToInvoiceRequest
                {
                    SalesOrderId = OrderId,
                    ExternalReferenceId = "TILL-1",
                    DocCurrency = sent
                },
                "till-1"),
            CancellationToken.None);

        Assert.False(result.IsError, Describe(result));
        var reserved = Assert.Single(_reserved);
        Assert.Equal(queuedIn, reserved.Currency);
        Assert.Equal(120m, Assert.Single(reserved.Lines).UnitPrice);

        var queued = await _context.InvoiceQueue.AsNoTracking().SingleAsync();
        Assert.Equal(InvoiceQueueStatus.Pending, queued.Status);
        Assert.Equal(0, _signed);
    }

    // ── Given, when, then ───────────────────────────────────────────────────

    private void GivenOrder(string? currency, decimal unitPrice)
    {
        _context.SalesOrders.Add(new SalesOrderEntity
        {
            Id = OrderId,
            OrderNumber = $"SO-{OrderId}",
            SAPDocEntry = OrderId,
            SAPDocNum = OrderId,
            CardCode = VanBusinessPartner,
            CardName = "Shop on the route",
            OrderDate = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            Source = SalesOrderSource.Web,
            Status = SalesOrderStatus.Approved,
            Currency = currency,
            WarehouseCode = "VAN006",
            RowVersion = BitConverter.GetBytes(1L),
            Lines =
            [
                new SalesOrderLineEntity
                {
                    ItemCode = "CHE011",
                    ItemDescription = "Cheese 1kg",
                    Quantity = 2m,
                    UnitPrice = unitPrice,
                    WarehouseCode = "VAN006"
                }
            ]
        });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    /// <summary>A conversion as the handset's <c>BuildOrderAsync</c> sends it.</summary>
    private static VanSalesOrderRequest VanRequest(string currency, params (string Code, double Price)[] lines) => new()
    {
        SalesOrderId = OrderId,
        SalesOrder = OrderId.ToString(),
        VanOrder = VanOrder,
        Currency = currency,
        PaymentMethod = "Cash",
        Items = lines
            .Select(line => new VanSalesOrderItemRequest { Code = line.Code, Description = line.Code, Price = line.Price, Quantity = 2 })
            .ToList()
    };

    private Task<ErrorOr<VanSalesConvertSalesOrderToInvoiceResponse>> WhenTheVanConverts(VanSalesOrderRequest request)
    {
        var mediator = StubProxy.For<IMediator>((_, args) =>
            Conversion().Handle((ConvertSalesOrderToInvoiceCommand)args![0]!, CancellationToken.None));

        return new ConvertVanSalesSalesOrderToInvoiceHandler(
                _context,
                mediator,
                new TradingCutoffGate(_context, TimeProvider.System, NullLogger<TradingCutoffGate>.Instance),
                NullLogger<ConvertVanSalesSalesOrderToInvoiceHandler>.Instance)
            .Handle(new ConvertVanSalesSalesOrderToInvoiceCommand(request, Rep), CancellationToken.None);
    }

    /// <summary>Nothing held, nothing signed, nothing queued, and the order as it was.</summary>
    private async Task AssertNothingHappenedAsync()
    {
        Assert.Empty(_reserved);
        Assert.Equal(0, _signed);
        Assert.Empty(await _context.StockReservations.AsNoTracking().ToListAsync());
        Assert.Empty(await _context.DesktopSales.AsNoTracking().ToListAsync());
        Assert.Empty(await _context.InvoiceQueue.AsNoTracking().ToListAsync());
        Assert.Equal(SalesOrderStatus.Approved, (await _context.SalesOrders.AsNoTracking().SingleAsync()).Status);
    }

    private static string Describe<T>(ErrorOr<T> result) =>
        result.IsError ? string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Description}")) : "ok";

    private ConvertSalesOrderToInvoiceHandler Conversion()
    {
        var reservations = StubProxy.For<IStockReservationService>((method, args) => method.Name switch
        {
            nameof(IStockReservationService.CreateReservationAsync) =>
                Task.FromResult(Reserve((CreateStockReservationRequest)args![0]!)),
            _ => throw new InvalidOperationException($"IStockReservationService.{method.Name} was not expected.")
        });

        return new ConvertSalesOrderToInvoiceHandler(
            StubProxy.For<ISalesOrderService>((method, args) => method.Name switch
            {
                nameof(ISalesOrderService.GetByIdFromLocalAsync) => ReadOrderAsync((int)args![0]!),
                nameof(ISalesOrderService.MarkAsFulfilledAsync) => FulfilAsync((int)args![0]!),
                _ => throw new InvalidOperationException($"ISalesOrderService.{method.Name} is not used by the conversion.")
            }),
            reservations,
            new InvoiceQueueService(_context, StubProxy.Unused<IStockLedger>(), NullLogger<InvoiceQueueService>.Instance),
            new IdempotencyRequestStore(
                new SingleDbContextScopeFactory(_options),
                Options.Create(new SecuritySettings())),
            NullLogger<ConvertSalesOrderToInvoiceHandler>.Instance,
            _context,
            new VanSaleFiscalFirstPoster(
                _context,
                reservations,
                new DesktopSaleFiscaliser(
                    FiscalDevice(),
                    StubProxy.For<INotificationService>((_, _) => Task.FromResult(0)),
                    Options.Create(new TaxSettings()),
                    NoFiscalPrintFormChoices.Instance,
                    NullLogger<DesktopSaleFiscaliser>.Instance),
                DesktopCreditPosters.Idle(_context),
                Options.Create(new TaxSettings()),
                NullLogger<VanSaleFiscalFirstPoster>.Instance));
    }

    private IFiscalizationService FiscalDevice() => StubProxy.For<IFiscalizationService>((method, _) =>
    {
        switch (method.Name)
        {
            case nameof(IFiscalizationService.FindPreSapReceiptAsync):
                return Task.FromResult<FiscalizationResult?>(null);

            case nameof(IFiscalizationService.FiscalizePreSapInvoiceAsync):
                _signed++;
                return Task.FromResult(new FiscalizationResult
                {
                    Success = true,
                    ReceiptGlobalNo = "900",
                    DeviceSerial = "SN-PLATFORM-1",
                    VerificationCode = "vc-server",
                    QRCode = "qr-server",
                    FiscalDayNo = "44"
                });

            default:
                throw new InvalidOperationException($"IFiscalizationService.{method.Name} was not expected.");
        }
    });

    private async Task<SalesOrderDto?> ReadOrderAsync(int id)
    {
        var order = await _context.SalesOrders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id);

        return order is null
            ? null
            : new SalesOrderDto
            {
                Id = order.Id,
                OrderNumber = order.OrderNumber,
                CardCode = order.CardCode,
                CardName = order.CardName,
                Status = order.Status,
                Currency = order.Currency,
                WarehouseCode = order.WarehouseCode,
                Lines = order.Lines
                    .Select(line => new SalesOrderLineDto
                    {
                        ItemCode = line.ItemCode,
                        ItemDescription = line.ItemDescription,
                        Quantity = line.Quantity,
                        UnitPrice = line.UnitPrice,
                        WarehouseCode = line.WarehouseCode
                    })
                    .ToList()
            };
    }

    private async Task<SalesOrderDto> FulfilAsync(int id)
    {
        await _context.SalesOrders
            .Where(order => order.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(order => order.Status, SalesOrderStatus.Fulfilled));
        return (await ReadOrderAsync(id))!;
    }

    private StockReservationResponseDto Reserve(CreateStockReservationRequest request)
    {
        _reserved.Add(request);

        var reservation = new StockReservationEntity
        {
            ExternalReferenceId = request.ExternalReferenceId!,
            SourceSystem = request.SourceSystem!,
            DocumentType = request.DocumentType,
            CardCode = request.CardCode,
            CardName = request.CardName,
            Currency = request.Currency,
            PaymentMethod = request.PaymentMethod,
            Status = ReservationStatus.Pending,
            ExpiresAt = DateTime.UtcNow.AddMinutes(request.ReservationDurationMinutes),
            Lines = request.Lines.Select(line => new StockReservationLineEntity
            {
                LineNum = line.LineNum,
                ItemCode = line.ItemCode,
                ItemDescription = line.ItemDescription,
                OriginalQuantity = line.Quantity,
                ReservedQuantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                LineTotal = line.UnitPrice * line.Quantity,
                WarehouseCode = line.WarehouseCode,
                CostCentreCode = line.CostCentreCode
            }).ToList()
        };
        _context.StockReservations.Add(reservation);
        _context.SaveChanges();

        return new StockReservationResponseDto
        {
            Success = true,
            Reservation = new StockReservationDto { ReservationId = reservation.ReservationId, Status = reservation.Status }
        };
    }

    /// <summary>
    /// <see cref="SalesOrderEntity.RowVersion"/> is Npgsql's store-generated <c>xmin</c>, which SQLite has no
    /// equivalent of.
    /// </summary>
    private sealed class SqliteApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<SalesOrderEntity>()
                .Property(order => order.RowVersion)
                .ValueGeneratedNever()
                .IsConcurrencyToken(false);
        }
    }
}
