using System.Net;
using System.Text;
using System.Text.Json;
using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Caching;
using ShopInventory.Common.Fiscalization;
using ShopInventory.Common.Idempotency;
using ShopInventory.Configuration;
using ShopInventory.Controllers;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.CreditNotes.Commands.CreateCreditNoteFromInvoice;
using ShopInventory.Features.CreditNotes.Queries.GetCreditNoteReasons;
using ShopInventory.Features.Invoices.Commands.CancelInvoice;
using ShopInventory.Hubs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// Crediting and cancelling an invoice raised in ZiG, from the request to what SAP and the fiscal platform are sent.
/// </summary>
/// <remarks>
/// The invoice is ZiG 2,772.00 at a rate of 30, US$92.40, and SAP's <c>DocTotal</c> says 92.40. The ceiling on a
/// credit compared ZiG prices with that figure, so a ZiG invoice could not be cancelled, nor credited past a
/// thirtieth of its value. A credit note goes to SAP and then to ZIMRA and neither can be undone, so the tests
/// read what leaves this app: the JSON the Service Layer is posted and the request the platform is sent.
/// </remarks>
[Collection("SapServiceLayerClient")]
public sealed class ZigInvoiceCreditTests : IDisposable
{
    private const int DocEntry = 2457905;
    private static readonly Guid Cashier = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly ServiceLayer _sap = new();

    /// <summary>What the fiscal platform was sent, one entry for each credit note.</summary>
    private readonly List<SapFiscaliseReceiptApiRequest> _fiscalised = [];

    /// <summary>What the tills were pushed.</summary>
    private readonly List<JsonElement> _tillMessages = [];

    private readonly List<CreateNotificationRequest> _notifications = [];

    public ZigInvoiceCreditTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _context.Users.Add(new User { Id = Cashier, Username = "cashier", PasswordHash = "x", Role = "Cashier" });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ---- Cancelling in full ------------------------------------------------------------------------

    [Theory]
    [InlineData("ZiG")]
    [InlineData("ZWG")]
    public async Task A_ZiG_invoice_can_be_cancelled_in_full(string currency)
    {
        _sap.Invoice = ZigInvoice(currency);

        var result = await CancelAsync();

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.Equal((2400m, currency), (result.Value.CreditedAmount, result.Value.Currency));

        // SAP: a ZiG document, every line at the invoice's own ZiG price and based on the invoice line, which is
        // where SAP takes the VAT group from.
        var posted = Assert.Single(_sap.PostedCreditNotes);
        Assert.Equal("ZiG", posted.GetProperty("DocCurrency").GetString());
        Assert.Equal([(0, 10m, 200m), (1, 4m, 100m)], PostedLines(posted));
        Assert.All(posted.GetProperty("DocumentLines").EnumerateArray(), line =>
        {
            Assert.Equal((DocEntry, 13), (line.GetProperty("BaseEntry").GetInt32(), line.GetProperty("BaseType").GetInt32()));
            Assert.False(line.TryGetProperty("VatGroup", out _));
        });

        var stored = await _context.CreditNotes.AsNoTracking().SingleAsync();
        Assert.Equal((2400m, currency), (stored.DocTotal, stored.Currency));
    }

    [Fact]
    public async Task The_fiscal_platform_is_named_the_ZiG_memo_and_sent_no_amount()
    {
        _sap.Invoice = ZigInvoice();

        await CancelAsync();

        // It reads the lines, their VAT groups and the ZiG total from SAP itself. A dollar figure sent from here
        // would be one more thing that could be filed under a ZiG label.
        var sent = Assert.Single(_fiscalised);
        Assert.Equal((SapDocumentType.CreditNote, ServiceLayer.MemoDocEntry), (sent.SapDocument!.DocumentType, sent.SapDocument.DocEntry));
        Assert.Equal(ReceiptType.CreditNote, sent.Receipt!.ReceiptType);
        Assert.Empty(sent.Receipt.Lines);
        Assert.Equal(0m, sent.Receipt.PaymentAmount);
    }

    [Fact]
    public async Task The_till_and_the_bell_are_told_the_ZiG_total()
    {
        _sap.Invoice = ZigInvoice();

        await CancelAsync();

        var till = Assert.Single(_tillMessages);
        Assert.Equal(("ZiG", 2772m), (till.GetProperty("Currency").GetString(), till.GetProperty("DocTotal").GetDecimal()));

        var bell = Assert.Single(_notifications, note => note.WebhookEvent == WebhookEventTypes.InvoiceCancelled);
        Assert.Contains("totaling ZiG 2,772.00 was cancelled", bell.Message);
        Assert.Equal(("ZiG", "2772"), (bell.Data!["currency"], bell.Data["docTotal"]));
    }

    [Fact]
    public void A_ZiG_invoice_SAP_gave_only_a_dollar_total_for_is_announced_in_dollars()
    {
        var invoice = ZigInvoice();
        invoice.DocTotalFc = 0m;

        var bell = InvoiceCancellationNotificationFactory.Create(
            invoice, new CreditNoteDto { CreditNoteNumber = "CN-1" }, new CreditNoteReasonOption("Error", "Raised in error"), null);

        Assert.Contains("totaling USD 92.40 was cancelled", bell.Message);
        Assert.Equal(("USD", "92.40"), (bell.Data!["currency"], bell.Data["docTotal"]));
    }

    // ---- Crediting part of it ----------------------------------------------------------------------

    [Fact]
    public async Task Part_of_a_ZiG_invoice_can_be_credited_past_its_dollar_figure()
    {
        _sap.Invoice = ZigInvoice();

        var result = await CreditAsync((Line: 0, Quantity: 3m, UnitPrice: 200m));

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.Equal((600m, "ZiG"), (result.Value.DocTotal, result.Value.Currency));
        Assert.Equal([(0, 3m, 200m)], PostedLines(Assert.Single(_sap.PostedCreditNotes)));
    }

    [Fact]
    public async Task A_credit_past_the_ZiG_total_is_refused_in_ZiG()
    {
        _sap.Invoice = ZigInvoice();

        var result = await CreditAsync((Line: 0, Quantity: 10m, UnitPrice: 277.21m));

        AssertRefused(result, "Requested credit amount 2,772.10 ZiG exceeds the 2,772.00 ZiG total of invoice #842500.");
    }

    // ---- What cannot be compared in ZiG is refused, never guessed ----------------------------------

    [Fact]
    public async Task A_ZiG_invoice_SAP_gives_no_ZiG_total_for_is_refused()
    {
        _sap.Invoice = ZigInvoice();
        _sap.Invoice.DocTotalFc = 0m;

        // Within the dollar figure too: 50 may be ZiG 50 or US$50, and nothing here says which.
        var result = await CreditAsync((Line: 1, Quantity: 1m, UnitPrice: 50m));

        AssertRefused(result, "SAP gave no ZiG total for invoice #842500");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public async Task A_line_SAP_holds_at_a_dollar_price_on_a_ZiG_invoice_is_refused(int discountPercent)
    {
        // 6.67 is dollars, and SAP reads the price it is sent on this line in dollars or ZiG by a rule this app
        // has never seen it apply. The wrong one is thirty times too much or too little, in SAP and at ZIMRA.
        _sap.Invoice = ZigInvoice();
        PriceInDollars(_sap.Invoice.DocumentLines![0], discountPercent);

        const string because = "MOZ-1KG on invoice #842500 is not priced in ZiG";
        AssertRefused(await CancelAsync(), because);
        AssertRefused(await CreditAsync((Line: 0, Quantity: 1m, UnitPrice: 200.10m)), because);
    }

    [Fact]
    public async Task A_dollar_priced_line_does_not_stop_the_ZiG_lines_beside_it()
    {
        _sap.Invoice = ZigInvoice();
        PriceInDollars(_sap.Invoice.DocumentLines![0]);

        var result = await CreditAsync((Line: 1, Quantity: 4m, UnitPrice: 100m));

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.Equal([(1, 4m, 100m)], PostedLines(Assert.Single(_sap.PostedCreditNotes)));
    }

    [Fact]
    public async Task A_line_given_away_free_does_not_stop_a_ZiG_invoice_being_cancelled()
    {
        _sap.Invoice = ZigInvoice();
        var free = _sap.Invoice.DocumentLines![1];
        (free.DiscountPercent, free.LineTotal, free.RowTotalFC, free.GrossTotal, free.GrossTotalFC) = (100m, 0m, 0m, 0m, 0m);

        var result = await CancelAsync();

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.Equal(2000m, result.Value.CreditedAmount);
    }

    // ---- Dollar invoices are as they were ----------------------------------------------------------

    [Theory]
    [InlineData("USD")]
    [InlineData(null)]
    public async Task A_dollar_invoice_is_cancelled_as_before(string? currency)
    {
        _sap.Invoice = UsdInvoice(currency);

        var result = await CancelAsync();

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        var posted = Assert.Single(_sap.PostedCreditNotes);
        Assert.False(posted.TryGetProperty("DocCurrency", out _));
        Assert.Equal([(0, 10m, 6.67m), (1, 4m, 3.33m)], PostedLines(posted));

        var till = Assert.Single(_tillMessages);
        Assert.Equal((currency, 92.40m), (till.GetProperty("Currency").GetString(), till.GetProperty("DocTotal").GetDecimal()));
        var bell = Assert.Single(_notifications, note => note.WebhookEvent == WebhookEventTypes.InvoiceCancelled);
        Assert.Contains($"totaling {(currency is null ? "" : "USD ")}92.40 was cancelled", bell.Message);
        Assert.Equal((currency ?? "", "92.40"), (bell.Data!["currency"], bell.Data["docTotal"]));
    }

    [Fact]
    public async Task A_credit_past_a_dollar_invoices_total_is_refused_as_before()
    {
        _sap.Invoice = UsdInvoice();

        var result = await CreditAsync((Line: 0, Quantity: 10m, UnitPrice: 9.25m));

        AssertRefused(result, "Requested credit amount 92.50 USD exceeds the 92.40 USD total of invoice #842500.");
    }

    // ---- Harness -----------------------------------------------------------------------------------

    private void AssertRefused<T>(ErrorOr<T> result, string because)
    {
        Assert.True(result.IsError);
        Assert.Contains(because, result.FirstError.Description);
        Assert.Empty(_sap.PostedCreditNotes);
        Assert.Empty(_fiscalised);
        Assert.Empty(_tillMessages);
    }

    private static List<(int BaseLine, decimal Quantity, decimal UnitPrice)> PostedLines(JsonElement posted) =>
        posted.GetProperty("DocumentLines").EnumerateArray()
            .Select(line => (
                line.GetProperty("BaseLine").GetInt32(),
                line.GetProperty("Quantity").GetDecimal(),
                line.GetProperty("UnitPrice").GetDecimal()))
            .ToList();

    private static Invoice ZigInvoice(string currency = "ZiG") => new()
    {
        DocEntry = DocEntry,
        DocNum = 842500,
        DocDate = "2026-12-29",
        CardCode = "COR013",
        CardName = "Cortina Kefalos Shop ZWG POS",
        DocCurrency = currency,
        DocTotal = 92.40m,
        DocTotalFc = 2772m,
        VatSum = 12.40m,
        VatSumFc = 372m,
        DocumentLines =
        [
            new InvoiceLine
            {
                LineNum = 0, ItemCode = "MOZ-1KG", Quantity = 10m, WarehouseCode = "CORTINA", VatGroup = "O8",
                UnitPrice = 200m, LineTotal = 66.67m, RowTotalFC = 2000m, GrossTotal = 77m, GrossTotalFC = 2310m,
                RemainingOpenQuantity = 10m, LineStatus = "bost_Open"
            },
            new InvoiceLine
            {
                LineNum = 1, ItemCode = "FET-500", Quantity = 4m, WarehouseCode = "CORTINA", VatGroup = "O8",
                UnitPrice = 100m, LineTotal = 13.33m, RowTotalFC = 400m, GrossTotal = 15.40m, GrossTotalFC = 462m,
                RemainingOpenQuantity = 4m, LineStatus = "bost_Open"
            }
        ]
    };

    /// <summary>The line at US$6.67, SAP's totals on it following the price.</summary>
    private static void PriceInDollars(InvoiceLine line, decimal discountPercent = 0m)
    {
        var charged = 1m - discountPercent / 100m;
        (line.UnitPrice, line.DiscountPercent) = (6.67m, discountPercent);
        (line.LineTotal, line.RowTotalFC) = (66.70m * charged, 2001m * charged);
    }

    /// <summary>The same sale in dollars. SAP sends every foreign figure as zero on a local-currency document.</summary>
    private static Invoice UsdInvoice(string? currency = "USD")
    {
        var invoice = ZigInvoice();
        (invoice.DocCurrency, invoice.DocTotalFc, invoice.VatSumFc) = (currency, 0m, 0m);
        foreach (var line in invoice.DocumentLines!)
        {
            (line.RowTotalFC, line.GrossTotalFC, line.VatGroup) = (0m, 0m, "O01");
        }

        (invoice.DocumentLines[0].UnitPrice, invoice.DocumentLines[1].UnitPrice) = (6.67m, 3.33m);
        return invoice;
    }

    private Task<ErrorOr<CancelInvoiceResult>> CancelAsync()
    {
        var sender = StubProxy.For<ISender>((_, args) => args![0] switch
        {
            GetCreditNoteReasonsQuery => Task.FromResult<ErrorOr<GetCreditNoteReasonsResult>>(
                new GetCreditNoteReasonsResult([new CreditNoteReasonOption("Error", "Raised in error")])),
            CreateCreditNoteFromInvoiceCommand credit => CreditHandler().Handle(credit, CancellationToken.None),
            var other => throw new InvalidOperationException($"{other?.GetType().Name} was not expected to be sent.")
        });

        return new CancelInvoiceHandler(
                _sap.Client, _context, sender, HubContext(), Notifications(), new RecordingAuditService(),
                NullLogger<CancelInvoiceHandler>.Instance)
            .Handle(new CancelInvoiceCommand(DocEntry, "Error", null, Cashier, null), CancellationToken.None);
    }

    private Task<ErrorOr<CreditNoteDto>> CreditAsync(params (int Line, decimal Quantity, decimal UnitPrice)[] lines) =>
        CreditHandler().Handle(
            new CreateCreditNoteFromInvoiceCommand(
                DocEntry,
                new CreateCreditNoteFromInvoiceApiRequest
                {
                    Reason = "Damaged",
                    Lines = lines
                        .Select(line => new CreditNoteLineApiRequest
                        {
                            ItemCode = _sap.Invoice.DocumentLines![line.Line].ItemCode,
                            Quantity = line.Quantity,
                            UnitPrice = line.UnitPrice,
                            OriginalInvoiceLineId = line.Line
                        })
                        .ToList()
                },
                Cashier),
            CancellationToken.None);

    private CreateCreditNoteFromInvoiceHandler CreditHandler() => new(
        new CreditNoteService(
            _context,
            _sap.Client,
            Fiscalisation(),
            StubProxy.For<ICreditNoteProjectionSyncService>((_, _) => Task.CompletedTask),
            StubProxy.For<IStockLedger>((_, _) => Task.CompletedTask),
            Options.Create(new FiscalisationSettings()),
            NullLogger<CreditNoteService>.Instance),
        new RecordingAuditService(),
        StubProxy.Unused<ISender>(),
        StubProxy.For<IFiscalReceiptReader>((_, _) => Task.FromResult<FiscalReceiptSnapshot?>(null)),
        StubProxy.Unused<IIdempotencyRequestStore>(),
        Notifications(),
        Options.Create(new SecuritySettings()),
        NullLogger<CreateCreditNoteFromInvoiceHandler>.Instance);

    /// <summary>The real fiscalisation service, in front of a platform that accepts everything.</summary>
    private FiscalizationService Fiscalisation() => new(
        StubProxy.For<IFiscalisationApiClient>((method, args) =>
        {
            Assert.Equal(nameof(IFiscalisationApiClient.SubmitSapReceiptAsync), method.Name);
            _fiscalised.Add((SapFiscaliseReceiptApiRequest)args![0]!);
            return Task.FromResult(new SubmitReceiptApiResponse { Success = true });
        }),
        StubProxy.For<IFiscalDeviceConfigCache>((_, _) => Task.FromResult<FiscalConfigApiResponse?>(null)),
        Options.Create(new FiscalisationSettings { Enabled = true }),
        Options.Create(new TaxSettings()),
        NullLogger<FiscalizationService>.Instance);

    private INotificationService Notifications() => StubProxy.For<INotificationService>((_, args) =>
    {
        _notifications.Add((CreateNotificationRequest)args![0]!);
        return Task.FromResult(new NotificationDto());
    });

    private IHubContext<NotificationHub> HubContext()
    {
        var tills = StubProxy.For<IClientProxy>((_, args) =>
        {
            Assert.Equal("InvoiceCancelled", args![0]);
            _tillMessages.Add(JsonSerializer.SerializeToElement(((object?[])args[1]!)[0]));
            return Task.CompletedTask;
        });
        var clients = StubProxy.For<IHubClients>((method, _) =>
            method.Name == nameof(IHubClients.Groups)
                ? tills
                : throw new InvalidOperationException($"IHubClients.{method.Name} was not expected."));

        return StubProxy.For<IHubContext<NotificationHub>>((_, _) => clients);
    }

    /// <summary>A Service Layer holding one invoice, which remembers the credit notes it is posted.</summary>
    private sealed class ServiceLayer : HttpMessageHandler
    {
        public const int MemoDocEntry = 91501;

        public ServiceLayer()
        {
            var http = new HttpClient(this) { BaseAddress = new Uri("https://sap.invalid/b1s/v1/") };
            var services = new ServiceCollection().BuildServiceProvider();

            Client = new SAPServiceLayerClient(
                http,
                StubProxy.For<IHttpClientFactory>((_, _) => http),
                Options.Create(new SAPSettings { ServiceLayerUrl = "https://sap.invalid/b1s/v1/" }),
                new StubHostEnvironment(),
                NullLogger<SAPServiceLayerClient>.Instance,
                new MemoryCache(new MemoryCacheOptions()),
                new CacheSyncStateRecorder(
                    services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CacheSyncStateRecorder>.Instance),
                StubProxy.Unused<ISapItemUomMappingStore>());
        }

        public SAPServiceLayerClient Client { get; }

        public Invoice Invoice { get; set; } = null!;

        public List<JsonElement> PostedCreditNotes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (path.EndsWith("/Login", StringComparison.Ordinal))
            {
                return Json("""{"SessionId":"test-session"}""");
            }

            if (path.EndsWith($"/Invoices({DocEntry})", StringComparison.Ordinal))
            {
                return Json(JsonSerializer.Serialize(Invoice));
            }

            if (path.EndsWith("/CreditNotes", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                PostedCreditNotes.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement);
                return Json(
                    $$"""{"DocEntry":{{MemoDocEntry}},"DocNum":65999,"DocDate":"2026-12-31","CardCode":"COR013","DocumentLines":[]}""",
                    HttpStatusCode.Created);
            }

            throw new InvalidOperationException($"Unexpected SAP request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "ShopInventory.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
