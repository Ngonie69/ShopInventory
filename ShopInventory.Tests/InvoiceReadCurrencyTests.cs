using System.Text.Json;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Fiscalization;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.SyncFiscalTransaction;
using ShopInventory.Features.Invoices.Queries.GetInvoiceByDocEntry;
using ShopInventory.Features.Invoices.Queries.GetOpenInvoicesByCustomers;
using ShopInventory.Features.Invoices.Queries.GetPagedInvoices;
using ShopInventory.Mappings;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The two reads the customer portal shows a customer's invoices from: in US dollars, as SAP keeps them, unless
/// the caller asks for the invoice's own currency. And the paged list, which is always in dollars.
/// </summary>
/// <remarks>The ZiG invoice here is ZiG 2,772.00 at a rate of 30, US$92.40, half of it paid.</remarks>
public sealed class InvoiceReadCurrencyTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public InvoiceReadCurrencyTests()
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

    [Fact]
    public async Task Open_invoices_come_in_their_own_currency_when_asked()
    {
        var read = await ReadOpenAsync(inDocumentCurrency: true, Zig(1), Usd(2));

        Assert.Equal(("ZiG", 2772m, 1386m), (read[0].AmountsCurrency, read[0].DocTotal, read[0].PaidToDate));
        Assert.Equal((null, 50m, 0m), (read[1].AmountsCurrency, read[1].DocTotal, read[1].PaidToDate));
    }

    [Fact]
    public async Task Open_invoices_are_in_dollars_for_everyone_else()
    {
        var read = Assert.Single(await ReadOpenAsync(inDocumentCurrency: false, Zig(1)));

        Assert.Equal((null, 92.40m, 46.20m), (read.AmountsCurrency, read.DocTotal, read.PaidToDate));
    }

    /// <summary>Said as dollars, not left as a ZiG invoice with dollar amounts.</summary>
    [Fact]
    public async Task A_ZiG_invoice_SAP_sends_no_ZiG_total_for_stays_in_dollars()
    {
        var invoice = Zig(1);
        invoice.DocTotalFc = 0m;

        var read = Assert.Single(await ReadOpenAsync(inDocumentCurrency: true, invoice));

        Assert.Equal((null, 92.40m, 46.20m), (read.AmountsCurrency, read.DocTotal, read.PaidToDate));
    }

    /// <summary>
    /// Opening an invoice can record its fiscal status, with its total. That record is in dollars, so the
    /// amounts must not have been changed before it was made.
    /// </summary>
    [Fact]
    public async Task One_invoice_comes_in_ZiG_and_its_fiscal_record_stays_in_dollars()
    {
        var recorded = new List<SyncFiscalTransactionRequest>();

        var read = await ReadOneAsync(new GetInvoiceByDocEntryQuery(1, InDocumentCurrency: true), recorded);

        Assert.Equal(("ZiG", 2772m, 372m), (read.AmountsCurrency, read.DocTotal, read.VatSum));
        var line = Assert.Single(read.Lines!);
        Assert.Equal((2400m, 231m), (line.LineTotal, line.GrossPrice));
        Assert.Equal(92.40m, Assert.Single(recorded).DocTotal);
    }

    [Fact]
    public async Task One_invoice_is_in_dollars_unless_asked()
    {
        var read = await ReadOneAsync(new GetInvoiceByDocEntryQuery(1), []);

        Assert.Equal((null, 92.40m, 12.40m), (read.AmountsCurrency, read.DocTotal, read.VatSum));
    }

    /// <summary>
    /// The invoice list, which the staff pages and the cashier dashboard read, always states dollars and says so
    /// only by leaving <see cref="InvoiceDto.AmountsCurrency"/> out.
    /// </summary>
    [Fact]
    public async Task The_paged_list_is_in_dollars_and_still_calls_the_invoice_ZiG()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var handler = new GetPagedInvoicesHandler(
            _context,
            StubProxy.For<ISAPServiceLayerClient>((method, _) => method.Name switch
            {
                nameof(ISAPServiceLayerClient.GetPagedInvoicesByOffsetAsync) => Task.FromResult(new List<Invoice> { Zig(1) }),
                nameof(ISAPServiceLayerClient.GetInvoicesCountAsync) => Task.FromResult(1),
                _ => null
            }),
            StubProxy.Unused<IInvoiceFiscalStatusBackfillQueue>(),
            cache,
            Options.Create(new SAPSettings { Enabled = true }),
            Options.Create(new FiscalisationSettings { Enabled = false }),
            NullLogger<GetPagedInvoicesHandler>.Instance);

        var result = await handler.Handle(new GetPagedInvoicesQuery(1, 10, null, null, null, null), default);

        var read = Assert.Single(result.Value.Invoices!);
        Assert.Equal((null, "ZiG", 92.40m), (read.AmountsCurrency, read.DocCurrency, read.DocTotal));
    }

    // ---- Payments -----------------------------------------------------------------------------------

    /// <summary>SAP has no total on a payment, so what it settled says which currency its means are in.</summary>
    [Theory]
    [InlineData(2772, 0)]
    [InlineData(92.40, 0)]
    [InlineData(92.40, 2772)]
    public void A_ZiG_payment_is_stated_in_ZiG_whichever_currency_SAP_sent(decimal cash, decimal cashFc)
    {
        var dto = new IncomingPayment
        {
            DocCurrency = "ZiG",
            CashSum = cash,
            CashSumFC = cashFc,
            PaymentInvoices = [new PaymentInvoice { SumApplied = 92.40m, SumAppliedFC = 2772m }]
        }.ToDto();

        Assert.Equal(2772m, dto.DocTotalInDocumentCurrency);
        Assert.Equal(cash, dto.DocTotal);
    }

    [Fact]
    public void A_ZiG_payment_on_account_is_taken_as_ZiG() =>
        Assert.Equal(500m, SapPaymentAmounts.TotalInDocumentCurrency(new IncomingPayment { DocCurrency = "ZiG", TransferSum = 500m }));

    [Fact]
    public void A_dollar_payment_is_sent_as_it_always_was()
    {
        var json = JsonSerializer.Serialize(new IncomingPayment { DocCurrency = "USD", CashSum = 20m }.ToDto());

        Assert.DoesNotContain("InDocumentCurrency", json);
    }

    // ---- Harness ------------------------------------------------------------------------------------

    private static Invoice Zig(int number) => new()
    {
        DocEntry = number,
        DocNum = 780000 + number,
        CardCode = "SHOPZ",
        DocCurrency = "ZiG",
        DocTotal = 92.40m,
        DocTotalFc = 2772m,
        VatSum = 12.40m,
        PaidToDate = 46.20m,
        DocumentLines =
        [
            new InvoiceLine
            {
                ItemCode = "MOZ-1KG", Quantity = 12m, UnitPrice = 200m, GrossPrice = 231m, PriceAfterVAT = 231m,
                LineTotal = 80m, RowTotalFC = 2400m, GrossTotal = 92.40m, GrossTotalFC = 2772m
            }
        ]
    };

    /// <summary>SAP sends every foreign figure as zero on a dollar document.</summary>
    private static Invoice Usd(int number) => new()
    {
        DocEntry = number, DocNum = 780000 + number, CardCode = "SHOPU", DocCurrency = "USD", DocTotal = 50m, DocTotalFc = 0m
    };

    private static async Task<List<InvoiceDto>> ReadOpenAsync(bool inDocumentCurrency, params Invoice[] invoices)
    {
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, _) =>
        {
            Assert.Equal(nameof(ISAPServiceLayerClient.GetOpenInvoicesByCustomersAsync), method.Name);
            return Task.FromResult(invoices.ToList());
        });

        var result = await new GetOpenInvoicesByCustomersHandler(
                sap, Options.Create(new SAPSettings { Enabled = true }), NullLogger<GetOpenInvoicesByCustomersHandler>.Instance)
            .Handle(new GetOpenInvoicesByCustomersQuery(["SHOPZ", "SHOPU"], inDocumentCurrency), default);

        Assert.False(result.IsError);
        return result.Value.Invoices!;
    }

    private async Task<InvoiceDto> ReadOneAsync(GetInvoiceByDocEntryQuery query, List<SyncFiscalTransactionRequest> recorded)
    {
        var handler = new GetInvoiceByDocEntryHandler(
            _context,
            StubProxy.For<ISAPServiceLayerClient>((method, _) =>
            {
                Assert.Equal(nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync), method.Name);
                return Task.FromResult<Invoice?>(Zig(query.DocEntry));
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
            Options.Create(new SAPSettings { Enabled = true }),
            Options.Create(new FiscalisationSettings { Enabled = true }),
            NullLogger<GetInvoiceByDocEntryHandler>.Instance);

        var result = await handler.Handle(query, default);

        Assert.False(result.IsError);
        return result.Value;
    }
}
