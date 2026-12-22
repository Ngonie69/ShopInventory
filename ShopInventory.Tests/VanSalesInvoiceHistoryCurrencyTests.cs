using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopCreditNotes;
using ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The van handset is sent a ZiG invoice in US dollars and, beside that, in ZiG, its credits included in both.
/// </summary>
/// <remarks>
/// Handsets up to release 2.1.6 write "$" on every amount, add all the invoices into one takings figure and
/// print "TOTAL USD", so a ZiG figure in a field they read is taken for that many dollars. The ZiG amounts go
/// in <c>doc_</c> fields they ignore. The invoice here is ZiG 2,772.00 at
/// a rate of 30, US$92.40. A memo against it was booked at 32, so its dollars are SAP's own and not what the
/// invoice's rate would give.
/// </remarks>
public sealed class VanSalesInvoiceHistoryCurrencyTests : IDisposable
{
    private const int DocEntry = 2001;
    private const string Van = "C-VAN-014";
    private static readonly Guid Rep = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateTime Day = new(2026, 12, 18);
    private static readonly DateTime DuringDayUtc = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly VanInvoiceHistoryCache _cache;
    private readonly CapturingLogger<GetVanSalesOrderHistoryHandler> _log = new();

    public VanSalesInvoiceHistoryCurrencyTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _context.Users.Add(new User
        {
            Id = Rep,
            Username = "van-rep",
            PasswordHash = "x",
            Role = ApplicationRoles.Sales,
            IsActive = true,
            AssignedBusinessPartnerCode = Van
        });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
        _cache = new VanInvoiceHistoryCache(
            _memory, TimeProvider.System, NullLogger<VanInvoiceHistoryCache>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
        _memory.Dispose();
    }

    [Fact]
    public async Task A_ZiG_invoice_is_sent_in_dollars_and_says_so()
    {
        var row = await Read(ZigInvoice());

        Assert.Equal("USD", row.Currency);
        Assert.Equal((92.40, 80d, 0d), (row.Gross, row.Price, row.Credited));

        // The unit price was ZiG 200.00 beside a dollar line total. The handset shows four places of it.
        Assert.Equal((6.667, 66.67), (row.OrderItems[0].Price, row.OrderItems[0].PriceTotal));
        Assert.Equal((3.3325, 13.33), (row.OrderItems[1].Price, row.OrderItems[1].PriceTotal));
        Assert.Empty(_log.AtOrAbove(LogLevel.Warning));
    }

    [Fact]
    public async Task A_ZiG_invoice_carries_its_ZiG_amounts_beside_the_dollars()
    {
        var row = await Read(ZigInvoice());

        AssertZig(row, credited: 0, (0, 0), (0, 0));
        Assert.Equal((2772d, 2400d), (row.DocGross, row.DocPrice));
        Assert.Equal((200d, 2000d), (row.OrderItems[0].DocPrice, row.OrderItems[0].DocPriceTotal));
        Assert.Equal((100d, 400d), (row.OrderItems[1].DocPrice, row.OrderItems[1].DocPriceTotal));

        var json = JsonSerializer.Serialize(row);
        Assert.All(ZigFields, field => Assert.Contains($"\"{field}\":", json));
        Assert.Contains("\"currency\":\"USD\"", json);
        Assert.Contains("\"doc_currency\":\"ZiG\"", json);
    }

    [Fact]
    public async Task A_memo_whose_ZiG_figures_are_not_held_yet_leaves_the_invoice_in_dollars_only()
    {
        await SeedMemo("MOZ-1KG", baseLine: 0, net: 12.50m, vat: 1.94m, netFc: null, vatFc: null);

        var row = await Read(ZigInvoice());

        Assert.Equal((92.40, 14.44), (row.Gross, row.Credited));
        AssertNoZig(row);
    }

    [Fact]
    public async Task A_list_of_both_currencies_puts_ZiG_only_on_the_ZiG_invoice()
    {
        var dollars = UsdInvoice();
        (dollars.DocEntry, dollars.DocNum) = (2002, 780002);

        var rows = (await ReadAll(ZigInvoice(), dollars)).ToDictionary(row => row.DocNum);

        AssertZig(rows["780001"], credited: 0, (0, 0), (0, 0));
        AssertNoZig(rows["780002"]);
        Assert.Equal((92.40, 92.40), (rows["780001"].Gross, rows["780002"].Gross));
    }

    [Fact]
    public async Task A_line_given_away_on_a_ZiG_invoice_is_not_sent_at_its_ZiG_price()
    {
        var invoice = ZigInvoice();
        (invoice.DocumentLines![1].LineTotal, invoice.DocumentLines[1].RowTotalFC) = (0m, 0m);

        var line = (await Read(invoice)).OrderItems[1];

        Assert.Equal((0d, 0d), (line.Price, line.PriceTotal));
    }

    [Fact]
    public async Task A_credit_SAP_does_not_hold_yet_is_converted_at_the_invoices_rate()
    {
        var sale = await SeedSale("ZWG", 2772m, 372m);
        await SeedUnpostedCredit(sale);

        var row = await Read(ZigInvoice());

        Assert.Equal((92.40, 3.85), (row.Gross, row.Credited));
        Assert.Equal($"CN{sale.Id}", row.CreditNotes);
        AssertCredited(0, 0, row.OrderItems[0]);
        AssertCredited(1, 3.85, row.OrderItems[1]);
        AssertZig(row, credited: 115.50, (0, 0), (1, 115.50));
    }

    [Fact]
    public async Task The_same_credit_counts_once_at_SAPs_dollars_when_SAP_has_its_memo()
    {
        var sale = await SeedSale("ZWG", 2772m, 372m);
        await SeedUnpostedCredit(sale, sapDocEntry: 900);
        await SeedMemo("FET-500", baseLine: 1, net: 3.13m, vat: 0.48m, netFc: 100m, vatFc: 15.50m);

        var row = await Read(ZigInvoice());

        Assert.Equal((92.40, 3.61), (row.Gross, row.Credited));
        Assert.Equal("55294", row.CreditNotes);
        Assert.Equal(3.61, row.OrderItems[1].CreditedAmount);
        AssertZig(row, credited: 115.50, (0, 0), (1, 115.50));
    }

    [Fact]
    public async Task An_unposted_credit_and_a_memo_are_added_together_in_dollars()
    {
        var sale = await SeedSale("ZWG", 2772m, 372m);
        await SeedUnpostedCredit(sale);
        await SeedMozzarellaMemo();

        var row = await Read(ZigInvoice());

        Assert.Equal((92.40, 18.29), (row.Gross, row.Credited));
        Assert.Equal($"55294, CN{sale.Id}", row.CreditNotes);
        AssertCredited(1.875, 14.44, row.OrderItems[0]);
        AssertCredited(1, 3.85, row.OrderItems[1]);
        AssertZig(row, credited: 577.50, (2, 462), (1, 115.50));
    }

    [Fact]
    public async Task A_credit_for_the_whole_of_a_ZiG_invoice_comes_to_the_whole_of_its_dollar_total()
    {
        var sale = await SeedSale("ZiG", 2772m, 372m);
        await SeedUnpostedCredit(sale, amount: 2772m);

        var row = await Read(ZigInvoice());

        Assert.Equal(row.Gross, row.Credited);
        Assert.Equal(row.DocGross, row.DocCredited);
    }

    [Theory]
    [InlineData("ZWG", false)]
    [InlineData("ZAR", true)]
    public async Task A_credit_that_cannot_be_put_in_dollars_keeps_its_number_counts_nothing_and_is_logged(
        string currency, bool hasZigTotal)
    {
        var sale = await SeedSale(currency, 2772m, 372m);
        await SeedUnpostedCredit(sale, currency: currency);
        await SeedMozzarellaMemo();
        var invoice = ZigInvoice();
        if (!hasZigTotal)
        {
            invoice.DocTotalFc = 0m;
        }

        var row = await Read(invoice);

        // SAP's memo is in dollars already, so it still counts.
        Assert.Equal((92.40, 14.44), (row.Gross, row.Credited));
        Assert.Equal($"55294, CN{sale.Id}", row.CreditNotes);
        Assert.Equal((3.3325, 13.33), (row.OrderItems[1].Price, row.OrderItems[1].PriceTotal));
        AssertCredited(0, 0, row.OrderItems[1]);
        AssertNoZig(row);

        var warning = Assert.Single(_log.AtOrAbove(LogLevel.Warning)).Message;
        Assert.Contains("780001", warning);
        Assert.Contains($"CN{sale.Id}", warning);
        Assert.DoesNotContain("55294", warning);
    }

    /// <summary>ZWG is the currency column's default, so an old dollar sale's credit can say it.</summary>
    [Theory]
    [InlineData("USD")]
    [InlineData("ZWG")]
    public async Task A_dollar_invoice_is_sent_exactly_as_it_was(string recordedCurrency)
    {
        var sale = await SeedSale(recordedCurrency, 92.40m, 12.40m);
        await SeedUnpostedCredit(sale, currency: recordedCurrency, amount: 3.85m);
        await SeedMozzarellaMemo("USD");

        var row = await Read(UsdInvoice());

        Assert.Equal("USD", row.Currency);
        Assert.Equal((92.40, 80d, 18.29), (row.Gross, row.Price, row.Credited));
        Assert.Equal($"55294, CN{sale.Id}", row.CreditNotes);

        // SAP's unit price as it stands, not one worked out from the line total.
        Assert.Equal((6.67, 66.67), (row.OrderItems[0].Price, row.OrderItems[0].PriceTotal));
        AssertCredited(1.875, 14.44, row.OrderItems[0]);
        AssertCredited(1, 3.85, row.OrderItems[1]);
        AssertNoZig(row);
        Assert.Empty(_log.AtOrAbove(LogLevel.Warning));
    }

    [Fact]
    public async Task A_credit_raised_after_the_window_was_read_is_converted_from_the_held_invoice()
    {
        var sale = await SeedSale("ZWG", 2772m, 372m);
        Assert.Equal(0d, (await Read(ZigInvoice())).Credited);

        await SeedUnpostedCredit(sale);

        // SAP has nothing new to say, so this is the invoice held from the first read.
        Assert.Equal((92.40, 3.85), await ReadHeld());

        async Task<(double?, double)> ReadHeld()
        {
            var row = await Read();
            return (row.Gross, row.Credited);
        }
    }

    // ---- Harness ------------------------------------------------------------------------------------

    private static void AssertCredited(double quantity, double amount, VanSalesLegacyOrderItemDto line) =>
        Assert.Equal((quantity, amount), (line.CreditedQuantity, line.CreditedAmount));

    private static readonly string[] ZigFields =
    [
        "doc_currency", "doc_price", "doc_gross", "doc_credited", "doc_price_total", "doc_credited_quantity",
        "doc_credited_amount"
    ];

    private static void AssertZig(
        VanSalesLegacyOrderDto row,
        double credited,
        (double Quantity, double Amount) mozzarella,
        (double Quantity, double Amount) feta)
    {
        Assert.Equal("ZiG", row.DocCurrency);
        Assert.Equal((2772d, credited), (row.DocGross, row.DocCredited));
        Assert.Equal(mozzarella, (row.OrderItems[0].DocCreditedQuantity, row.OrderItems[0].DocCreditedAmount));
        Assert.Equal(feta, (row.OrderItems[1].DocCreditedQuantity, row.OrderItems[1].DocCreditedAmount));
    }

    /// <summary>Not one of the ZiG fields is in what the handset is sent, not even as a null.</summary>
    private static void AssertNoZig(VanSalesLegacyOrderDto row)
    {
        var json = JsonSerializer.Serialize(row);
        Assert.All(ZigFields, field => Assert.DoesNotContain($"\"{field}\"", json));
    }

    /// <summary>The one invoice in the history, with SAP answering <paramref name="invoices"/>.</summary>
    private async Task<VanSalesLegacyOrderDto> Read(params Invoice[] invoices) =>
        Assert.Single(await ReadAll(invoices));

    private async Task<List<VanSalesLegacyOrderDto>> ReadAll(params Invoice[] invoices)
    {
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, args) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetPagedInvoicesByOffsetAsync) =>
                Task.FromResult(invoices.Select(VanInvoiceLineStub.HeaderOf).ToList()),
            _ when VanInvoiceLineStub.Answer(method, args, invoices) is { } lines => lines,
            _ => throw new InvalidOperationException($"{method.Name} was not expected to be called.")
        });

        var result = await new GetVanSalesOrderHistoryHandler(_context, sap, _cache, _log).Handle(
            new GetVanSalesOrderHistoryQuery(
                Rep,
                new VanSalesOrderSearchRequest { Type = "INV", StartDate = "2026-12-12", EndDate = "2026-12-18" }),
            CancellationToken.None);

        Assert.False(result.IsError);
        return result.Value;
    }

    /// <summary>As the history's <c>$select</c> brings it back: no foreign tax or paid.</summary>
    private static Invoice ZigInvoice() => new()
    {
        DocEntry = DocEntry,
        DocNum = 780001,
        DocDate = "2026-12-18",
        DocDueDate = "2026-12-18",
        CardCode = Van,
        DocCurrency = "ZiG",
        DocTotal = 92.40m,
        DocTotalFc = 2772m,
        VatSum = 12.40m,
        DocumentLines =
        [
            new InvoiceLine
            {
                LineNum = 0, ItemCode = "MOZ-1KG", Quantity = 10m, UnitPrice = 200m, LineTotal = 66.67m, RowTotalFC = 2000m
            },
            new InvoiceLine
            {
                LineNum = 1, ItemCode = "FET-500", Quantity = 4m, UnitPrice = 100m, LineTotal = 13.33m, RowTotalFC = 400m
            }
        ]
    };

    private static Invoice UsdInvoice()
    {
        var invoice = ZigInvoice();
        (invoice.DocCurrency, invoice.DocTotalFc) = ("USD", 0m);
        (invoice.DocumentLines![0].UnitPrice, invoice.DocumentLines[0].RowTotalFC) = (6.67m, 0m);
        (invoice.DocumentLines[1].UnitPrice, invoice.DocumentLines[1].RowTotalFC) = (3.33m, 0m);
        return invoice;
    }

    private async Task<DesktopSaleEntity> SeedSale(string currency, decimal total, decimal vat)
    {
        var net = total - vat;
        var sale = new DesktopSaleEntity
        {
            ExternalReferenceId = "VAN-1",
            SourceSystem = SaleSourceSystems.VanSales,
            CardCode = Van,
            WarehouseCode = "VAN14",
            DocDate = Day,
            TotalAmount = total,
            VatAmount = vat,
            AmountPaid = total,
            Currency = currency,
            SapDocEntry = DocEntry,
            CreatedAt = DuringDayUtc,
            Lines =
            [
                new DesktopSaleLineEntity
                {
                    LineNum = 0, ItemCode = "MOZ-1KG", ItemDescription = "Mozzarella", Quantity = 10m,
                    UnitPrice = net / 12m, LineTotal = net * 10m / 12m, WarehouseCode = "VAN14"
                },
                new DesktopSaleLineEntity
                {
                    LineNum = 1, ItemCode = "FET-500", ItemDescription = "Feta", Quantity = 4m,
                    UnitPrice = net / 24m, LineTotal = net * 2m / 12m, WarehouseCode = "VAN14"
                }
            ]
        };
        _context.DesktopSales.Add(sale);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return sale;
    }

    /// <summary>One feta given back on the platform, and not in SAP unless it names a memo.</summary>
    private async Task SeedUnpostedCredit(
        DesktopSaleEntity sale, string currency = "ZWG", decimal amount = 115.50m, int? sapDocEntry = null)
    {
        _context.DesktopCreditNotes.Add(new DesktopCreditNoteEntity
        {
            Id = Guid.NewGuid(),
            SaleId = sale.Id,
            RequestKey = Guid.NewGuid().ToString("N"),
            Number = $"DCN-{Guid.NewGuid():N}",
            OriginalFiscalNumber = sale.ExternalReferenceId,
            Reason = "Damaged",
            Currency = currency,
            Amount = amount,
            Status = DesktopCreditStatuses.Fiscalised,
            SapStatus = sapDocEntry is null ? DesktopCreditSapStatuses.Deferred : DesktopCreditSapStatuses.Posted,
            SapDocEntry = sapDocEntry,
            PlanJson = JsonSerializer.Serialize(
                new DesktopCreditPlan(
                    new DesktopCreditSource(
                        sale.ExternalReferenceId, currency, amount, 0, 0, 0, null,
                        [new DesktopCreditLine(2, "Feta", 1m, amount, 1, 15.5m, null, null)]),
                    [new DesktopCreditQuantity(2, 1m)],
                    null!,
                    amount),
                DesktopCreditNoteService.Json),
            CreatedAtUtc = DuringDayUtc,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private Task SeedMozzarellaMemo(string currency = "ZiG") =>
        SeedMemo("MOZ-1KG", baseLine: 0, net: 12.50m, vat: 1.94m, netFc: 400m, vatFc: 62m, currency);

    private async Task SeedMemo(
        string itemCode, int baseLine, decimal net, decimal vat, decimal? netFc, decimal? vatFc, string currency = "ZiG")
    {
        var foreign = currency != "USD";
        _context.SapCreditNoteSnapshots.Add(new SapCreditNoteSnapshotEntity
        {
            SapDocEntry = 900,
            SapDocNum = 55294,
            DocDate = Day,
            CardCode = Van,
            DocCurrency = currency,
            DocTotal = net + vat,
            VatSum = vat,
            LastSeenInSapAtUtc = DuringDayUtc,
            SyncedAtUtc = DuringDayUtc,
            Lines =
            [
                new SapCreditNoteLineSnapshotEntity
                {
                    LineNum = 0, ItemCode = itemCode, BaseType = VanSaleCreditNotes.InvoiceBaseType,
                    BaseEntry = DocEntry, BaseLine = baseLine, LineTotal = net, VatSum = vat,
                    LineTotalFc = foreign ? netFc : null, VatSumFc = foreign ? vatFc : null
                }
            ]
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }
}
