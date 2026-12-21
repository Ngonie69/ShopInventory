using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Security;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopCreditNotes;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSales;
using ShopInventory.Features.DesktopIntegration.Queries.GetInvoice;
using ShopInventory.Features.DesktopIntegration.Queries.GetInvoicesByCustomer;
using ShopInventory.Features.VanSalesCompatibility;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The till is sent a ZiG document in ZiG, credits included, and is told so; a dollar one as it always was.
/// </summary>
/// <remarks>
/// SAP's plain totals are US dollars on every document, and the till has no exchange rate. The invoice here is
/// ZiG 2,772.00 at a rate of 30, US$92.40. Its memo was booked at 32, so SAP holds ZiG 462.00 and US$14.44 for
/// it: converting the dollars at the invoice's rate would give 433.20, which is not what was given back.
/// </remarks>
public sealed class TillInvoiceCurrencyTests : IDisposable
{
    private const int DocEntry = 2001;
    private static readonly DateTime Day = new(2026, 12, 18);
    private static readonly DateTime DuringDayUtc = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public TillInvoiceCurrencyTests()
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

    // ---- The two invoice routes ---------------------------------------------------------------------

    [Fact]
    public async Task One_ZiG_invoice_is_sent_with_every_amount_in_ZiG()
    {
        var dto = await ReadOne(ZigInvoice());

        Assert.Equal("ZiG", dto.AmountsCurrency);
        Assert.Equal(2772m, dto.DocTotal);
        Assert.Equal(372m, dto.VatSum);
        Assert.Equal(1386m, dto.PaidToDate);
        Assert.Equal(0m, dto.CreditedAmount);

        var line = dto.Lines![0];
        Assert.Equal(2000m, line.LineTotal);
        Assert.Equal(2310m, line.GrossTotal);
        Assert.Equal(200m, line.UnitPrice);
        Assert.Equal(231m, line.GrossPrice);
        Assert.Equal(231m, line.PriceAfterVat);
        Assert.Equal(400m, dto.Lines[1].LineTotal);

        Assert.Contains("\"amountsCurrency\":\"ZiG\"", JsonSerializer.Serialize(dto, Web));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_customer_list_sends_a_ZiG_invoice_in_ZiG(bool dated)
    {
        // The list's $select carries DocTotalFc and neither foreign tax nor foreign paid, and no lines.
        var dto = Assert.Single(await ReadList(dated, AsListed(ZigInvoice())));

        Assert.Equal("ZiG", dto.AmountsCurrency);
        Assert.Equal(2772m, dto.DocTotal);
        Assert.Equal(372m, dto.VatSum);
        Assert.Equal(1386m, dto.PaidToDate);
        Assert.Null(dto.Lines);
    }

    [Fact]
    public async Task A_line_priced_in_dollars_on_a_ZiG_invoice_is_sent_at_its_ZiG_price()
    {
        var invoice = ZigInvoice();
        var line = invoice.DocumentLines![0];
        (line.UnitPrice, line.GrossPrice, line.PriceAfterVAT) = (6.67m, 7.70m, 7.70m);

        var dto = await ReadOne(invoice);

        Assert.Equal("ZiG", dto.AmountsCurrency);
        Assert.Equal(200.10m, dto.Lines![0].UnitPrice);
        Assert.Equal(231m, dto.Lines[0].GrossPrice);
        Assert.Equal(231m, dto.Lines[0].PriceAfterVat);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_ZiG_invoice_SAP_sent_no_ZiG_total_for_stays_in_dollars_and_makes_no_promise(bool single)
    {
        await SeedMemo(lineTotalFc: 400m, vatFc: 62m);
        var invoice = ZigInvoice();
        invoice.DocTotalFc = 0m;

        var dto = single ? await ReadOne(invoice) : Assert.Single(await ReadList(true, AsListed(invoice)));

        Assert.Null(dto.AmountsCurrency);
        Assert.Equal("ZiG", dto.DocCurrency);
        Assert.Equal(92.40m, dto.DocTotal);
        Assert.Equal(14.44m, dto.CreditedAmount);
        Assert.DoesNotContain("amountsCurrency", JsonSerializer.Serialize(dto, Web));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dollar_invoice_is_sent_exactly_as_it_was(bool single)
    {
        var sale = await SeedSale("USD", total: 92.40m, vat: 12.40m, 66.67m, 13.33m);
        await SeedTillCredit(sale, "USD", 3.85m, receiptLine: 2, unitPrice: 3.85m);
        await SeedMemo(currency: "USD", lineTotalFc: null, vatFc: null);

        var dto = single ? await ReadOne(UsdInvoice()) : Assert.Single(await ReadList(true, UsdInvoice()));

        Assert.Null(dto.AmountsCurrency);
        Assert.DoesNotContain("amountsCurrency", JsonSerializer.Serialize(dto, Web));
        Assert.Equal((92.40m, 12.40m, 46.20m), (dto.DocTotal, dto.VatSum, dto.PaidToDate));
        Assert.Equal(18.29m, dto.CreditedAmount);
        Assert.Equal(["55294", $"CN{sale.Id}"], dto.CreditNoteNumbers);

        var line = dto.Lines![0];
        Assert.Equal((6.67m, 7.70m, 7.70m), (line.UnitPrice, line.GrossPrice, line.PriceAfterVat));
        Assert.Equal((66.67m, 77m), (line.LineTotal, line.GrossTotal));
        AssertCredited(1.875m, 14.44m, line);
        AssertCredited(1m, 3.85m, dto.Lines[1]);
    }

    [Fact]
    public async Task A_mixed_list_keeps_its_order_and_converts_only_the_ZiG_invoice()
    {
        var dollars = UsdInvoice();
        dollars.DocEntry = 3001;

        var list = await ReadList(true, dollars, AsListed(ZigInvoice()));

        Assert.Equal([3001, DocEntry], list.Select(dto => dto.DocEntry));
        Assert.Equal([null, "ZiG"], list.Select(dto => dto.AmountsCurrency));
        Assert.Equal([92.40m, 2772m], list.Select(dto => dto.DocTotal));
    }

    // ---- Credits on a ZiG invoice -------------------------------------------------------------------

    [Theory]
    [InlineData(true, false, 115.50)]
    [InlineData(false, true, 462.00)]
    [InlineData(true, true, 577.50)]
    public async Task A_ZiG_invoices_credits_are_in_ZiG_whichever_place_holds_them(
        bool tillCredit, bool memo, decimal credited)
    {
        await SeedZigCredits(tillCredit, memo);

        var one = await ReadOne(ZigInvoice());
        var listed = Assert.Single(await ReadList(true, AsListed(ZigInvoice())));

        Assert.Equal("ZiG", one.AmountsCurrency);
        Assert.Equal(credited, one.CreditedAmount);
        Assert.Equal("ZiG", listed.AmountsCurrency);
        Assert.Equal(credited, listed.CreditedAmount);
        AssertCredited(memo ? 2m : 0m, memo ? 462m : 0m, one.Lines![0]);
        AssertCredited(tillCredit ? 1m : 0m, tillCredit ? 115.50m : 0m, one.Lines[1]);
    }

    [Theory]
    [InlineData("ZiG")]
    [InlineData("USD")]
    public async Task A_ZiG_invoice_with_a_memo_that_has_no_ZiG_figure_makes_no_promise(string memoCurrency)
    {
        // "ZiG": stored before the projection kept the ZiG figures. "USD": a memo with none to keep.
        await SeedMemo(currency: memoCurrency, lineTotalFc: null, vatFc: null);

        var dto = await ReadOne(ZigInvoice());

        Assert.Null(dto.AmountsCurrency);
        Assert.Equal(92.40m, dto.DocTotal);
        Assert.Equal(14.44m, dto.CreditedAmount);
        Assert.Equal(66.67m, dto.Lines![0].LineTotal);
    }

    [Fact]
    public async Task A_ZiG_invoice_with_a_till_credit_in_dollars_makes_no_promise()
    {
        var sale = await SeedSale("USD", total: 92.40m, vat: 12.40m, 66.67m, 13.33m);
        await SeedTillCredit(sale, "USD", 3.85m, receiptLine: 2, unitPrice: 3.85m);

        Assert.Null((await ReadOne(ZigInvoice())).AmountsCurrency);
    }

    // ---- Credits on a ZiG sale ----------------------------------------------------------------------

    [Theory]
    [InlineData(true, false, 115.50)]
    [InlineData(false, true, 462.00)]
    [InlineData(true, true, 577.50)]
    public async Task The_sale_list_says_what_was_credited_on_a_ZiG_sale_in_ZiG(
        bool tillCredit, bool memo, decimal credited)
    {
        await SeedZigCredits(tillCredit, memo);

        var row = Assert.Single(await ReadSaleList());

        Assert.Equal(2772m, row.TotalAmount);
        Assert.Equal(credited, row.CreditedAmount);
        var lines = row.Lines.ToDictionary(line => line.ItemCode);
        Assert.Equal(
            (memo ? 2m : 0m, memo ? 462m : 0m),
            (lines["MOZ-1KG"].CreditedQuantity, lines["MOZ-1KG"].CreditedAmount));
        Assert.Equal(
            (tillCredit ? 1m : 0m, tillCredit ? 115.50m : 0m),
            (lines["FET-500"].CreditedQuantity, lines["FET-500"].CreditedAmount));
    }

    [Fact]
    public async Task A_ZiG_till_credit_SAP_has_taken_is_counted_once_in_ZiG()
    {
        var sale = await SeedSale("ZWG", total: 2772m, vat: 372m, 2000m, 400m);
        await SeedTillCredit(sale, "ZWG", 462m, receiptLine: 1, unitPrice: 231m, quantity: 2m, sapDocEntry: 900);
        await SeedMemo(lineTotalFc: 400m, vatFc: 62m);

        Assert.Equal(462m, Assert.Single(await ReadSaleList()).CreditedAmount);
        Assert.Equal(462m, (await ReadOne(ZigInvoice())).CreditedAmount);
    }

    [Theory]
    [InlineData(true, 462.00)]
    [InlineData(false, 0.00)]
    public async Task A_memo_with_no_ZiG_figure_yet_never_takes_its_dollars_off_a_ZiG_sale(
        bool raisedByTillCredit, decimal credited)
    {
        var sale = await SeedSale("ZiG", total: 2772m, vat: 372m, 2000m, 400m);
        if (raisedByTillCredit)
        {
            await SeedTillCredit(sale, "ZiG", 462m, receiptLine: 1, unitPrice: 231m, quantity: 2m, sapDocEntry: 900);
        }

        await SeedMemo(lineTotalFc: null, vatFc: null);

        var row = Assert.Single(await ReadSaleList());

        Assert.Equal(credited, row.CreditedAmount);
        Assert.Equal(["55294"], row.CreditNoteNumbers);
    }

    [Fact]
    public async Task A_dollar_sales_memo_counts_as_it_did_whatever_currency_the_row_or_the_memo_names()
    {
        // ZWG is the Currency column's default, so an old dollar sale can say it. The memo knows.
        var sale = await SeedSale("ZWG", total: 92.40m, vat: 12.40m, 66.67m, 13.33m);
        await SeedMemo(currency: "USD", lineTotalFc: null, vatFc: null);
        Assert.Equal(14.44m, (await Credits(sale)).Amount);

        // And nothing but dollars is ever taken off a sale recorded in dollars.
        await _context.DesktopSales.ExecuteUpdateAsync(set => set.SetProperty(row => row.Currency, "USD"));
        await _context.SapCreditNoteSnapshots.ExecuteUpdateAsync(set => set.SetProperty(memo => memo.DocCurrency, "ZiG"));
        await _context.SapCreditNoteLineSnapshots.ExecuteUpdateAsync(set => set
            .SetProperty(line => line.LineTotalFc, 400m)
            .SetProperty(line => line.VatSumFc, 62m));
        Assert.Equal(14.44m, (await Credits(sale)).Amount);
    }

    // ---- The van handset ----------------------------------------------------------------------------

    [Fact]
    public async Task The_van_history_still_lists_the_invoice_and_its_memo_in_dollars()
    {
        await SeedMemo(lineTotalFc: 400m, vatFc: 62m);

        var credits = await SaleCredits.ForInvoicesInDollarsAsync(_context, [ZigInvoice()], CancellationToken.None);
        var row = VanSalesCompatibilityMapper.MapLegacyInvoice(ZigInvoice(), null, null, credits[DocEntry]);

        Assert.Equal((92.40, 14.44), (row.Gross, row.Credited));
        Assert.Equal((1.875, 14.44), (row.OrderItems[0].CreditedQuantity, row.OrderItems[0].CreditedAmount));
    }

    // ---- Harness ------------------------------------------------------------------------------------

    private static void AssertCredited(decimal quantity, decimal amount, InvoiceLineDto line)
    {
        Assert.Equal(quantity, line.CreditedQuantity);
        Assert.Equal(amount, line.CreditedAmount);
    }

    private static Invoice ZigInvoice() => new()
    {
        DocEntry = DocEntry,
        DocNum = 780001,
        DocDate = "2026-12-18",
        CardCode = "COR013",
        DocCurrency = "ZiG",
        DocTotal = 92.40m,
        DocTotalFc = 2772m,
        VatSum = 12.40m,
        VatSumFc = 372m,
        PaidToDate = 46.20m,
        PaidToDateFC = 1386m,
        DocumentLines =
        [
            new InvoiceLine
            {
                LineNum = 0, ItemCode = "MOZ-1KG", Quantity = 10m,
                UnitPrice = 200m, GrossPrice = 231m, PriceAfterVAT = 231m,
                LineTotal = 66.67m, RowTotalFC = 2000m, GrossTotal = 77m, GrossTotalFC = 2310m
            },
            new InvoiceLine
            {
                LineNum = 1, ItemCode = "FET-500", Quantity = 4m,
                UnitPrice = 100m, GrossPrice = 115.50m, PriceAfterVAT = 115.50m,
                LineTotal = 13.33m, RowTotalFC = 400m, GrossTotal = 15.40m, GrossTotalFC = 462m
            }
        ]
    };

    /// <summary>The same sale in dollars. SAP sends every foreign figure as zero on a local-currency document.</summary>
    private static Invoice UsdInvoice()
    {
        var invoice = ZigInvoice();
        (invoice.DocCurrency, invoice.DocTotalFc, invoice.VatSumFc, invoice.PaidToDateFC) = ("USD", 0m, 0m, 0m);
        foreach (var line in invoice.DocumentLines!)
        {
            (line.RowTotalFC, line.GrossTotalFC) = (0m, 0m);
        }

        var (first, second) = (invoice.DocumentLines[0], invoice.DocumentLines[1]);
        (first.UnitPrice, first.GrossPrice, first.PriceAfterVAT) = (6.67m, 7.70m, 7.70m);
        (second.UnitPrice, second.GrossPrice, second.PriceAfterVAT) = (3.33m, 3.85m, 3.85m);
        return invoice;
    }

    /// <summary>An invoice as the list's <c>$select</c> brings it back: no lines, no foreign tax or paid.</summary>
    private static Invoice AsListed(Invoice invoice)
    {
        (invoice.VatSumFc, invoice.PaidToDateFC, invoice.DocumentLines) = (null, null, null);
        return invoice;
    }

    private async Task<InvoiceDto> ReadOne(Invoice invoice)
    {
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, _) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync) => Task.FromResult<Invoice?>(invoice),
            _ => throw new InvalidOperationException($"{method.Name} was not expected to be called.")
        });

        var result = await new GetInvoiceHandler(sap, Options.Create(new SAPSettings { Enabled = true }), _context)
            .Handle(new GetInvoiceQuery(invoice.DocEntry, CallerAccount.ServiceCaller), CancellationToken.None);

        Assert.False(result.IsError);
        return result.Value;
    }

    private async Task<List<InvoiceDto>> ReadList(bool dated, params Invoice[] invoices)
    {
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, _) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetInvoicesByCustomerAsync) => Task.FromResult(invoices.ToList()),
            _ => throw new InvalidOperationException($"{method.Name} was not expected to be called.")
        });

        var result = await new GetInvoicesByCustomerHandler(
                sap, Options.Create(new SAPSettings { Enabled = true }), _context)
            .Handle(
                new GetInvoicesByCustomerQuery("COR013", CallerAccount.ServiceCaller, dated ? Day : null, dated ? Day : null),
                CancellationToken.None);

        Assert.False(result.IsError);
        return result.Value;
    }

    private async Task<IReadOnlyList<DesktopSaleListItemDto>> ReadSaleList()
    {
        var console = Guid.NewGuid();
        _context.Users.Add(new User
        {
            Id = console,
            Username = $"console-{console:N}",
            PasswordHash = "x",
            Role = ApplicationRoles.Cashier,
            IsActive = true,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await new GetDesktopSalesHandler(
                _context,
                new RecordingAuditService(),
                Options.Create(new DesktopSalePostingSettings()),
                Options.Create(new VanSalesPostingSettings()))
            .Handle(new GetDesktopSalesQuery(console), CancellationToken.None);

        Assert.False(result.IsError);
        return result.Value.Sales;
    }

    private async Task<SaleCredit> Credits(DesktopSaleEntity sale) =>
        (await SaleCredits.ForSalesAsync(_context, [(sale.Id, DocEntry)], CancellationToken.None))[sale.Id];

    private async Task SeedZigCredits(bool tillCredit, bool memo)
    {
        // The sale and its credit spell it ZWG where SAP says ZiG, as they do in production.
        var sale = await SeedSale("ZWG", total: 2772m, vat: 372m, 2000m, 400m);
        if (tillCredit)
        {
            await SeedTillCredit(sale, "ZWG", 115.50m, receiptLine: 2, unitPrice: 115.50m);
        }

        if (memo)
        {
            await SeedMemo(lineTotalFc: 400m, vatFc: 62m);
        }
    }

    private async Task<DesktopSaleEntity> SeedSale(
        string currency, decimal total, decimal vat, decimal mozzarella, decimal feta)
    {
        var sale = new DesktopSaleEntity
        {
            ExternalReferenceId = "TILL-1",
            SourceSystem = "KefalosShopTill",
            CardCode = "COR013",
            WarehouseCode = "KEFGRS",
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
                    UnitPrice = mozzarella / 10m, LineTotal = mozzarella, WarehouseCode = "KEFGRS"
                },
                new DesktopSaleLineEntity
                {
                    LineNum = 1, ItemCode = "FET-500", ItemDescription = "Feta", Quantity = 4m,
                    UnitPrice = feta / 4m, LineTotal = feta, WarehouseCode = "KEFGRS"
                }
            ]
        };
        _context.DesktopSales.Add(sale);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return sale;
    }

    private async Task SeedTillCredit(
        DesktopSaleEntity sale, string currency, decimal amount, int receiptLine, decimal unitPrice,
        decimal quantity = 1m, int? sapDocEntry = null)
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
                        "TILL-1", currency, amount, 0, 0, 0, null,
                        [new DesktopCreditLine(receiptLine, "Line", quantity, unitPrice, 1, 15.5m, null, null)]),
                    [new DesktopCreditQuantity(receiptLine, quantity)],
                    null!,
                    amount),
                DesktopCreditNoteService.Json),
            CreatedAtUtc = DuringDayUtc,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    /// <summary>Memo 55294 against the invoice's first line, US$12.50 and US$1.94 of VAT.</summary>
    private async Task SeedMemo(decimal? lineTotalFc, decimal? vatFc, string currency = "ZiG")
    {
        _context.SapCreditNoteSnapshots.Add(new SapCreditNoteSnapshotEntity
        {
            SapDocEntry = 900,
            SapDocNum = 55294,
            DocDate = Day,
            CardCode = "COR013",
            DocCurrency = currency,
            DocTotal = 14.44m,
            VatSum = 1.94m,
            LastSeenInSapAtUtc = DuringDayUtc,
            SyncedAtUtc = DuringDayUtc,
            Lines =
            [
                new SapCreditNoteLineSnapshotEntity
                {
                    LineNum = 0, ItemCode = "MOZ-1KG", BaseType = VanSaleCreditNotes.InvoiceBaseType,
                    BaseEntry = DocEntry, BaseLine = 0,
                    LineTotal = 12.50m, VatSum = 1.94m, LineTotalFc = lineTotalFc, VatSumFc = vatFc
                }
            ]
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }
}
