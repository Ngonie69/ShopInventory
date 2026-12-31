using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Fiscalization;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.SyncFiscalTransaction;
using ShopInventory.Features.Invoices.Queries.GetInvoiceByDocNum;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The read the POD page looks an invoice up with: in US dollars, as SAP keeps it, unless the caller asks for the
/// invoice's own currency. Fiscalisation uses the same read and must keep getting dollars.
/// </summary>
/// <remarks>The ZiG invoice here is ZiG 2,772.00 at a rate of 30, USD 92.40, half of it paid.</remarks>
public sealed class InvoiceByNumberCurrencyTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public InvoiceByNumberCurrencyTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    /// <summary>The fiscal record made on the way is in dollars, so the amounts must change only after it.</summary>
    [Fact]
    public async Task It_comes_in_ZiG_when_asked_and_its_fiscal_record_stays_in_dollars()
    {
        var recorded = new List<SyncFiscalTransactionRequest>();

        var read = await ReadAsync(new GetInvoiceByDocNumQuery(780001, InDocumentCurrency: true), recorded);

        Assert.Equal(("ZiG", 2772m, 372m, 1386m), (read.AmountsCurrency, read.DocTotal, read.VatSum, read.PaidToDate));
        Assert.Equal(2400m, Assert.Single(read.Lines!).LineTotal);
        Assert.Equal(92.40m, Assert.Single(recorded).DocTotal);
    }

    [Fact]
    public async Task It_is_in_dollars_for_everyone_else()
    {
        var read = await ReadAsync(new GetInvoiceByDocNumQuery(780001), []);

        Assert.Equal((null, 92.40m, 12.40m, 46.20m), (read.AmountsCurrency, read.DocTotal, read.VatSum, read.PaidToDate));
    }

    /// <summary>A failed read falls back to the invoice's header, read without its ZiG total: dollars, and said to be.</summary>
    [Fact]
    public async Task The_header_alone_stays_in_dollars()
    {
        var read = await ReadAsync(new GetInvoiceByDocNumQuery(780001, InDocumentCurrency: true), [], fullReadFails: true);

        Assert.Equal((null, "ZiG", 92.40m), (read.AmountsCurrency, read.DocCurrency, read.DocTotal));
    }

    /// <summary>The POD page asks for ZiG, and nothing else that looks an invoice up by number does.</summary>
    [Theory]
    [InlineData(true, "/api/invoice/by-docnum/780001?inDocumentCurrency=true")]
    [InlineData(false, "/api/invoice/by-docnum/780001")]
    public async Task The_web_asks_for_the_invoices_own_currency_only_when_told_to(bool inDocumentCurrency, string expected)
    {
        var api = new Asked();
        var service = new Web.Services.InvoiceService(
            new HttpClient(api) { BaseAddress = new Uri("http://api.test/") },
            NullLogger<Web.Services.InvoiceService>.Instance);

        Assert.Null(await service.GetInvoiceByDocNumAsync(780001, inDocumentCurrency));

        Assert.Equal(expected, api.For);
    }

    private sealed class Asked : HttpMessageHandler
    {
        public string? For { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            For = request.RequestUri!.PathAndQuery;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    private async Task<InvoiceDto> ReadAsync(
        GetInvoiceByDocNumQuery query, List<SyncFiscalTransactionRequest> recorded, bool fullReadFails = false)
    {
        var handler = new GetInvoiceByDocNumHandler(
            _context,
            StubProxy.For<ISAPServiceLayerClient>((method, _) => method.Name switch
            {
                nameof(ISAPServiceLayerClient.GetInvoiceByDocNumAsync) => fullReadFails
                    ? throw new InvalidOperationException("A line could not be read.")
                    : Task.FromResult<Invoice?>(Zig(withLines: true)),
                nameof(ISAPServiceLayerClient.GetInvoicesByDocNumsAsync) =>
                    Task.FromResult(new List<Invoice> { Zig(withLines: false) }),
                _ => throw new InvalidOperationException($"{method.Name} was not expected.")
            }),
            StubProxy.For<IFiscalReceiptReader>((_, _) => Task.FromResult<FiscalReceiptSnapshot?>(
                new FiscalReceiptSnapshot(false, null, null, null, null, null, null, DateTime.UtcNow, null))),
            StubProxy.For<ISender>((_, args) =>
            {
                var command = (SyncFiscalTransactionCommand)args![0]!;
                recorded.Add(command.Request);
                return new SyncFiscalTransactionHandler(_context, NullLogger<SyncFiscalTransactionHandler>.Instance)
                    .Handle(command, CancellationToken.None);
            }),
            StubProxy.Unused<IAuditService>(),
            StubProxy.Unused<IDocumentService>(),
            Options.Create(new SAPSettings { Enabled = true }),
            Options.Create(new FiscalisationSettings { Enabled = true }),
            NullLogger<GetInvoiceByDocNumHandler>.Instance);

        var result = await handler.Handle(query, default);

        Assert.False(result.IsError);
        return result.Value;
    }

    private static Invoice Zig(bool withLines) => new()
    {
        DocEntry = 1,
        DocNum = 780001,
        CardCode = "SHOPZ",
        DocCurrency = "ZiG",
        DocTotal = 92.40m,
        DocTotalFc = withLines ? 2772m : default,
        VatSum = 12.40m,
        PaidToDate = 46.20m,
        DocumentLines = withLines
            ? [new InvoiceLine
            {
                ItemCode = "MOZ-1KG", Quantity = 12m, UnitPrice = 200m, GrossPrice = 231m, PriceAfterVAT = 231m,
                LineTotal = 80m, RowTotalFC = 2400m, GrossTotal = 92.40m, GrossTotalFC = 2772m
            }]
            : null
    };
}
