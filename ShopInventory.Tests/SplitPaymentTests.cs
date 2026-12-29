using System.Text.Json;
using FluentValidation.TestHelper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Idempotency;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.CreateDesktopSale;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSales;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesAnalysis;
using ShopInventory.Features.DesktopIntegration.Queries.GetSalePaymentOptions;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// A shop till sale paid with several tenders — part cash, part EcoCash: what a till may send, what the
/// fiscal platform is told, how SAP settles it, and how the reports count it.
/// </summary>
/// <remarks>
/// The handler's own path (switch, tolerance, storage, declaration) is pinned end to end in
/// <c>CounterSapStockCheckTests.SplitPayments.cs</c>, which has the stock and SAP harness it needs.
/// </remarks>
public sealed class SplitPaymentTests : IDisposable
{
    private static readonly DateTime Day = new(2026, 12, 9);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly Guid _adminId = Guid.NewGuid();

    public SplitPaymentTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _context.Users.Add(new User
        {
            Id = _adminId,
            Username = "admin",
            PasswordHash = "x",
            Role = ApplicationRoles.Admin,
            IsActive = true,
        });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ---- What a till may send ---------------------------------------------------------------------

    [Fact]
    public void A_well_formed_split_sale_passes()
    {
        Validate(SplitRequest()).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void Split_is_only_accepted_as_a_header_tender_with_payments()
    {
        var request = SplitRequest();
        request.Payments = null;

        var result = Validate(request);

        result.ShouldHaveValidationErrorFor("Request.Payments")
            .WithErrorMessage("Payment method \"Split\" is only accepted with a payments list saying how the sale was paid");
        result.ShouldNotHaveValidationErrorFor("Request.PaymentMethod");
    }

    [Fact]
    public void Payments_need_the_split_header_and_no_header_reference()
    {
        var request = SplitRequest();
        request.PaymentMethod = TenderTypes.Cash;
        request.PaymentReference = "MP1";

        var result = Validate(request);

        result.ShouldHaveValidationErrorFor("Request.PaymentMethod");
        result.ShouldHaveValidationErrorFor("Request.PaymentReference");
    }

    [Fact]
    public void One_payment_is_refused_and_so_are_more_than_twenty()
    {
        var one = SplitRequest();
        one.Payments = [Payment(TenderTypes.Cash, null, 9.41m)];
        one.AmountPaid = 9.41m;
        Validate(one).ShouldHaveValidationErrorFor("Request.Payments");

        var many = SplitRequest();
        many.Payments = Enumerable.Range(0, 21).Select(_ => Payment(TenderTypes.Cash, null, 1m)).ToList();
        many.AmountPaid = 21m;
        Validate(many).ShouldHaveValidationErrorFor("Request.Payments")
            .WithErrorMessage("A sale can be paid in at most 20 payments");

        var twenty = SplitRequest();
        twenty.Payments = Enumerable.Range(0, 20).Select(_ => Payment(TenderTypes.Cash, null, 1m)).ToList();
        twenty.AmountPaid = 20m;
        Validate(twenty).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void Each_wallet_payment_needs_its_own_reference()
    {
        var request = SplitRequest();
        request.Payments![1].PaymentReference = " ";

        Validate(request).ShouldHaveValidationErrorFor("Request.Payments[1].PaymentReference");
    }

    [Theory]
    [InlineData(SalePayments.Split)]
    [InlineData("Voucher")]
    [InlineData(null)]
    public void Each_payment_must_be_a_till_tender(string? tender)
    {
        var request = SplitRequest();
        request.Payments![0].PaymentMethod = tender;

        Validate(request).ShouldHaveValidationErrorFor("Request.Payments[0].PaymentMethod");
    }

    [Fact]
    public void Only_cash_may_be_tendered_above_its_amount()
    {
        var request = SplitRequest();
        request.Payments![1].Tendered = 5m;
        request.AmountPaid = 15m;

        Validate(request).ShouldHaveValidationErrorFor("Request.Payments[1].Tendered")
            .WithErrorMessage("Only a cash payment can be tendered more than its amount; leave tendered out on any other");
    }

    [Fact]
    public void A_payment_cannot_be_tendered_less_than_it_pays_nor_pay_nothing()
    {
        var request = SplitRequest();
        request.Payments![0].Tendered = 4m;
        request.Payments[1].Amount = 0m;
        request.AmountPaid = 4m;

        var result = Validate(request);

        result.ShouldHaveValidationErrorFor("Request.Payments[0].Tendered");
        result.ShouldHaveValidationErrorFor("Request.Payments[1].Amount");
    }

    [Fact]
    public void Amount_paid_is_what_the_payments_handed_over()
    {
        var request = SplitRequest();
        request.AmountPaid = 9.41m;

        Validate(request).ShouldHaveValidationErrorFor("Request.AmountPaid");
    }

    [Fact]
    public void A_vending_sale_cannot_be_split()
    {
        var request = SplitRequest();
        request.SourceSystem = SaleSourceSystems.Vending;

        Validate(request).ShouldHaveValidationErrorFor("Request.Payments")
            .WithErrorMessage("Vending sales are paid in cash only, so they cannot be split across payments");
    }

    [Fact]
    public void A_sale_paid_one_way_validates_as_it_always_did()
    {
        var request = SplitRequest();
        request.PaymentMethod = TenderTypes.Ecocash;
        request.PaymentReference = "MP1";
        request.Payments = null;
        request.AmountPaid = 9.41m;

        Validate(request).ShouldNotHaveAnyValidationErrors();
    }

    // ---- The idempotency hash ---------------------------------------------------------------------

    /// <summary>
    /// The replay guard compares a request's hash with the one stored on the sale. A sale made before
    /// split payments must still match its own retry afterwards, so an absent list must not change the JSON.
    /// </summary>
    [Fact]
    public void A_sale_without_payments_hashes_as_it_did_before_the_field_existed()
    {
        var request = SplitRequest();
        request.PaymentMethod = TenderTypes.Cash;
        request.Payments = null;

        var json = JsonSerializer.Serialize(request, IdempotencyRequestHash.SerializerOptions);
        Assert.DoesNotContain("payments", json, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("\"payments\":[{\"paymentMethod\":\"Cash\"",
            JsonSerializer.Serialize(SplitRequest(), IdempotencyRequestHash.SerializerOptions));
    }

    // ---- The tolerance --------------------------------------------------------------------------

    [Fact]
    public void Without_a_cash_payment_the_largest_takes_up_the_difference()
    {
        var rows = CreateDesktopSaleHandler.ResolvePayments(
            [Payment(TenderTypes.Swipe, "S1", 6m), Payment(TenderTypes.Ecocash, "MP1", 3.43m)],
            9.41m, "KEF-1", NullLogger.Instance);

        Assert.False(rows.IsError);
        Assert.Equal([5.98m, 3.43m], rows.Value!.Select(row => row.Amount));
    }

    [Theory]
    [InlineData(9.36)]
    [InlineData(9.46)]
    public void Five_cents_either_way_is_put_right_and_six_is_refused(double paidByTill)
    {
        var paid = (decimal)paidByTill;
        Assert.False(CreateDesktopSaleHandler.ResolvePayments(
            [Payment(TenderTypes.Cash, null, paid - 4m), Payment(TenderTypes.Ecocash, "MP1", 4m)],
            9.41m, "KEF-1", NullLogger.Instance).IsError);

        var further = CreateDesktopSaleHandler.ResolvePayments(
            [Payment(TenderTypes.Cash, null, paid - 4m + (paid < 9.41m ? -0.01m : 0.01m)), Payment(TenderTypes.Ecocash, "MP1", 4m)],
            9.41m, "KEF-1", NullLogger.Instance);
        Assert.Equal("DesktopSales.PaymentsDoNotAddUp", further.FirstError.Code);
    }

    // ---- What the fiscal platform is told ----------------------------------------------------------

    [Fact]
    public async Task A_split_receipt_declares_each_money_type_with_its_amount()
    {
        var submitted = await SubmitAsync(
            [new FiscalPayment(MoneyType.Cash, 5m), new FiscalPayment(MoneyType.MobileWallet, 4.41m)]);

        Assert.Equal(MoneyType.Cash, submitted.PaymentType);
        Assert.Equal(9.41m, submitted.PaymentAmount);
        Assert.Equal(
            [(MoneyType.Cash, 5m), (MoneyType.MobileWallet, 4.41m)],
            submitted.Payments!.Select(p => (p.PaymentType, p.Amount)));

        var json = JsonSerializer.Serialize(submitted, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"payments\":[{\"paymentType\":0,\"amount\":5},{\"paymentType\":2,\"amount\":4.41}]", json);
    }

    [Fact]
    public async Task Ecocash_and_InnBucks_are_one_wallet_payment_and_the_largest_leads()
    {
        var submitted = await SubmitAsync(
        [
            new FiscalPayment(MoneyType.Cash, 1m),
            new FiscalPayment(MoneyType.MobileWallet, 4m),
            new FiscalPayment(MoneyType.MobileWallet, 4.41m)
        ]);

        Assert.Equal(MoneyType.MobileWallet, submitted.PaymentType);
        Assert.Equal([(MoneyType.Cash, 1m), (MoneyType.MobileWallet, 8.41m)], submitted.Payments!.Select(p => (p.PaymentType, p.Amount)));
    }

    [Fact]
    public async Task A_receipt_paid_one_way_sends_no_payments_list()
    {
        var submitted = await SubmitAsync(FiscalPayment.OneWay(MoneyType.Card));

        Assert.Equal(MoneyType.Card, submitted.PaymentType);
        Assert.Null(submitted.Payments);
        Assert.DoesNotContain("payments", JsonSerializer.Serialize(submitted, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task Payments_that_are_not_the_receipts_total_sign_nothing()
    {
        var client = new CapturingFiscalClient();
        var result = await Service(client).FiscalizePreSapInvoiceAsync(
            Invoice(), "KEF-SPLIT-1",
            payments: [new FiscalPayment(MoneyType.Cash, 5m), new FiscalPayment(MoneyType.MobileWallet, 4m)]);

        Assert.False(result.Success);
        Assert.Equal(FiscalizationService.PaymentsMismatchErrorCode, result.ErrorCode);
        Assert.Null(client.Submitted);
    }

    /// <summary>A handset's signed receipt is handed over exactly as before: the list is left out.</summary>
    [Fact]
    public void A_signed_van_receipt_carries_no_payments()
    {
        var json = JsonSerializer.Serialize(
            new IngestSignedReceiptApiRequest { PaymentType = MoneyType.Cash },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.DoesNotContain("payments", json);
    }

    [Fact]
    public void A_split_sale_read_without_its_payments_is_not_declared()
    {
        var sale = SplitSale("KEF-1", (TenderTypes.Cash, null, 5m), (TenderTypes.Ecocash, "MP1", 4.41m));
        sale.Payments.Clear();

        Assert.Throws<InvalidOperationException>(() => DesktopSaleFiscaliser.Payments(sale));
    }

    // ---- How SAP settles it -----------------------------------------------------------------------

    [Fact]
    public void Cash_goes_to_the_cash_sum_and_EcoCash_to_transfer()
    {
        var sale = SplitSale("KEF-1", (TenderTypes.Cash, null, 20m), (TenderTypes.Ecocash, "MP1", 14.50m));
        sale.AmountPaid = 40m;

        var split = DailyIncomingPaymentBuilder.SplitSale(sale);

        Assert.True(split.IsMapped);
        Assert.Equal(new TenderSplit(20m, 14.50m, 0m), split.Split);
    }

    [Fact]
    public void One_unmappable_payment_leaves_the_sale_unsettled_and_says_which()
    {
        var sale = SplitSale("KEF-1", (TenderTypes.Cash, null, 20m), ("Voucher", null, 14.50m));

        var split = DailyIncomingPaymentBuilder.SplitSale(sale);

        Assert.False(split.IsMapped);
        Assert.Contains("Payment 2 of 2 (Voucher 14.50)", split.Reason);
        Assert.Contains("'Voucher' does not map", split.Reason);
    }

    [Fact]
    public void A_credited_split_sale_is_reduced_in_proportion_to_its_payments()
    {
        var capped = DailyIncomingPaymentBuilder.CapTo(new TenderSplit(20m, 10m, 0m), 15m);

        Assert.Equal(new TenderSplit(10m, 5m, 0m), capped);
        Assert.Equal(new TenderSplit(0m, 15m, 0m), DailyIncomingPaymentBuilder.CapTo(new TenderSplit(0m, 20m, 0m), 15m));
    }

    [Fact]
    public void The_invoice_remarks_name_each_payment_with_its_amount()
    {
        var sale = SplitSale("KEF-1", (TenderTypes.Cash, null, 20m), (TenderTypes.Ecocash, "MP2611", 14.50m));

        var remarks = DesktopSaleInvoiceRemarks.Build(sale, DesktopSaleRemarkNames.None);

        Assert.Contains("Paid Cash 20.00 + Ecocash 14.50 (MP2611)", remarks);
    }

    // ---- How the reports count it -----------------------------------------------------------------

    [Fact]
    public void A_credit_on_a_split_sale_is_shared_by_what_each_tender_paid()
    {
        var credited = new CreditedSale(1, "USD", Day, Day, "KEFSHOP", "BP", SaleSourceSystems.ShopTill, null,
            SalePayments.Split, null, null, 30m, 6m, ["CN1"], [])
        {
            Payments = [new SalePayment(TenderTypes.Cash, null, 20m), new SalePayment(TenderTypes.Ecocash, "MP1", 10m)]
        };

        Assert.Equal(
            [(TenderTypes.Cash, 4m, true), (TenderTypes.Ecocash, 2m, false)],
            credited.CreditByTender());
    }

    [Fact]
    public async Task A_split_sale_counts_once_in_the_total_and_under_each_of_its_tenders()
    {
        await SeedAsync();

        var usd = (await AnalyseAsync()).Currencies.Single(c => c.Currency == "USD");

        Assert.Equal(3, usd.SalesCount);
        Assert.Equal(64.50m, usd.TotalAmount);
        Assert.Equal((2, 30m), Tender(usd, TenderTypes.Cash));
        Assert.Equal((2, 34.50m), Tender(usd, TenderTypes.Ecocash));
        Assert.DoesNotContain(usd.ByPaymentMethod, row => row.PaymentMethod == SalePayments.Split);
        Assert.Equal(64.50m, usd.ByPaymentMethod.Sum(row => row.TotalAmount));
        Assert.Equal(usd.VatAmount, usd.ByPaymentMethod.Sum(row => row.VatAmount));
        Assert.Equal(3, usd.ByDay.Single().SalesCount);
        Assert.Equal(3, usd.ByHour.Sum(hour => hour.SalesCount));
    }

    [Fact]
    public async Task Filtered_to_one_tender_a_split_sale_brings_only_that_tenders_money()
    {
        await SeedAsync();

        var usd = (await AnalyseAsync(TenderTypes.Ecocash)).Currencies.Single(c => c.Currency == "USD");

        Assert.Equal(2, usd.SalesCount);
        Assert.Equal(34.50m, usd.TotalAmount);
    }

    [Fact]
    public async Task The_sales_list_matches_a_tender_on_any_payment_and_shows_every_payment()
    {
        await SeedAsync();

        var ecocash = await ListAsync([TenderTypes.Ecocash]);
        Assert.Equal(["KEF-ECO", "KEF-SPLIT"], ecocash.Sales.Select(s => s.ExternalReferenceId).Order());

        var split = ecocash.Sales.Single(s => s.ExternalReferenceId == "KEF-SPLIT");
        Assert.Equal(SalePayments.Split, split.PaymentMethod);
        Assert.Equal(
            [new DesktopSalePaymentDto(TenderTypes.Cash, null, 20m, 25m), new DesktopSalePaymentDto(TenderTypes.Ecocash, "MP2611", 14.50m, null)],
            split.Payments);

        var single = ecocash.Sales.Single(s => s.ExternalReferenceId == "KEF-ECO");
        Assert.Equal([new DesktopSalePaymentDto(TenderTypes.Ecocash, "MP1", 20m, null)], single.Payments);

        var facets = (await ListAsync(null)).Facets!.PaymentMethod;
        Assert.Equal(
            [("Cash", 2), ("Ecocash", 2)],
            facets.Select(f => (f.Value, f.Count)).OrderBy(f => f.Value));
    }

    [Fact]
    public async Task The_page_reads_a_split_sales_payments_through_its_own_copy()
    {
        await SeedAsync();

        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var mirrored = JsonSerializer.Deserialize<ShopInventory.Web.Services.DesktopSalesListResponse>(
            JsonSerializer.Serialize(await ListAsync([TenderTypes.Cash]), web), web)!;

        var split = mirrored.Sales.Single(s => s.ExternalReferenceId == "KEF-SPLIT");
        Assert.True(split.IsSplitPayment);
        Assert.Equal([("Cash", 20m, (decimal?)25m), ("Ecocash", 14.50m, null)],
            split.Payments.Select(p => (p.PaymentMethod!, p.Amount, p.Tendered)));
    }

    // ---- What a till is told it may send -----------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_payment_options_follow_the_switch(bool enabled)
    {
        var options = await new GetSalePaymentOptionsHandler(
                Options.Create(new DesktopSalesSettings { SplitPaymentsEnabled = enabled }))
            .Handle(new GetSalePaymentOptionsQuery(), CancellationToken.None);

        Assert.Equal(
            "{\"splitPayments\":" + (enabled ? "true" : "false") + ",\"maxPayments\":20,\"tenders\":[\"Cash\",\"Swipe\",\"Ecocash\",\"Innbucks\"]}",
            JsonSerializer.Serialize(options.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public void Split_payments_ship_switched_off()
    {
        Assert.False(ShippedConfiguration().GetSection(DesktopSalesSettings.SectionName).Get<DesktopSalesSettings>()!.SplitPaymentsEnabled);
    }

    // ---- Harness ----------------------------------------------------------------------------------

    private static TestValidationResult<CreateDesktopSaleCommand> Validate(CreateDesktopSaleRequest request) =>
        new CreateDesktopSaleValidator().TestValidate(new CreateDesktopSaleCommand(request, Guid.NewGuid()));

    private static CreateDesktopSaleRequest SplitRequest() => new()
    {
        SourceSystem = SaleSourceSystems.ShopTill,
        PaymentMethod = SalePayments.Split,
        Payments = [Payment(TenderTypes.Cash, null, 5m, 10m), Payment(TenderTypes.Ecocash, "MP1", 4.41m)],
        AmountPaid = 14.41m,
        Lines = [new() { ItemCode = "ICA004", Quantity = 1, UnitPrice = 8.15m }]
    };

    private static CreateDesktopSalePaymentRequest Payment(string? tender, string? reference, decimal amount, decimal? tendered = null) =>
        new() { PaymentMethod = tender, PaymentReference = reference, Amount = amount, Tendered = tendered };

    private static DesktopSaleEntity SplitSale(string reference, params (string Tender, string? Reference, decimal Amount)[] payments) => new()
    {
        ExternalReferenceId = reference,
        SourceSystem = SaleSourceSystems.ShopTill,
        CardCode = "BP",
        WarehouseCode = "KEFSHOP",
        DocDate = Day,
        CreatedAt = Day.AddHours(8),
        PaymentMethod = SalePayments.Split,
        TotalAmount = payments.Sum(p => p.Amount),
        AmountPaid = payments.Sum(p => p.Amount),
        Payments = payments
            .Select((p, index) => new DesktopSalePaymentEntity { LineNum = index + 1, Tender = p.Tender, Reference = p.Reference, Amount = p.Amount })
            .ToList()
    };

    private DesktopSaleEntity Stored(string reference, string? tender, string? paymentReference, decimal total, decimal paid) => new()
    {
        ExternalReferenceId = reference,
        SourceSystem = SaleSourceSystems.ShopTill,
        CardCode = "BP",
        CardName = "Farm",
        WarehouseCode = "KEFSHOP",
        DocDate = Day,
        CreatedAt = DateTime.SpecifyKind(Day.AddHours(8), DateTimeKind.Utc),
        Currency = "USD",
        TotalAmount = total,
        VatAmount = Math.Round(total * 0.13m, 2),
        AmountPaid = paid,
        PaymentMethod = tender,
        PaymentReference = paymentReference,
        CreatedBy = _adminId.ToString(),
    };

    /// <summary>A cash sale, an EcoCash sale, and a sale paid 20.00 cash (25.00 handed over) and 14.50 EcoCash.</summary>
    private async Task SeedAsync()
    {
        var split = Stored("KEF-SPLIT", SalePayments.Split, null, 34.50m, 39.50m);
        split.Payments =
        [
            new DesktopSalePaymentEntity { LineNum = 1, Tender = TenderTypes.Cash, Amount = 20m, Tendered = 25m },
            new DesktopSalePaymentEntity { LineNum = 2, Tender = TenderTypes.Ecocash, Reference = "MP2611", Amount = 14.50m },
        ];

        _context.DesktopSales.AddRange(
            Stored("KEF-CASH", TenderTypes.Cash, null, 10m, 10m),
            Stored("KEF-ECO", TenderTypes.Ecocash, "MP1", 20m, 20m),
            split);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task<DesktopSalesAnalysisResult> AnalyseAsync(string? tender = null)
    {
        var result = await new GetDesktopSalesAnalysisHandler(_context, new RecordingAuditService())
            .Handle(new GetDesktopSalesAnalysisQuery(_adminId, Day, Day, PaymentMethod: tender), CancellationToken.None);
        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private async Task<DesktopSalesListResult> ListAsync(IReadOnlyList<string>? tenders)
    {
        var result = await new GetDesktopSalesHandler(
                _context,
                new RecordingAuditService(),
                Options.Create(new DesktopSalePostingSettings()),
                Options.Create(new VanSalesPostingSettings()))
            .Handle(new GetDesktopSalesQuery(_adminId, FromDate: Day, ToDate: Day, PaymentMethods: tenders, IncludeFacets: true), CancellationToken.None);
        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    [Fact]
    public async Task The_sales_list_gives_every_SAP_payment_that_settled_a_split_sale()
    {
        await SeedAsync();
        var sales = await _context.DesktopSales.ToListAsync();
        var split = sales.Single(sale => sale.PaymentMethod == SalePayments.Split);
        split.PaymentSapDocNum = 9002;
        sales.Single(sale => sale.PaymentMethod == TenderTypes.Cash).PaymentSapDocNum = 9001;
        _context.DailyIncomingPayments.AddRange(
            Settling(split, TenderTypes.Cash, 9001, DailyIncomingPaymentStatus.Posted),
            Settling(split, TenderTypes.Ecocash, 9002, DailyIncomingPaymentStatus.Posted),
            // Handed back: its lines are on the payment that posted.
            Settling(split, TenderTypes.Innbucks, null, DailyIncomingPaymentStatus.Released));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var listed = (await ListAsync(null)).Sales;

        Assert.Equal([9001, 9002], listed.Single(sale => sale.PaymentMethod == SalePayments.Split).PaymentSapDocNums);
        Assert.Equal([9001], listed.Single(sale => sale.PaymentMethod == TenderTypes.Cash).PaymentSapDocNums);
        Assert.Empty(listed.Single(sale => sale.PaymentMethod == TenderTypes.Ecocash).PaymentSapDocNums);
    }

    private static DailyIncomingPaymentEntity Settling(
        DesktopSaleEntity sale, string method, int? docNum, DailyIncomingPaymentStatus status) => new()
        {
            CardCode = sale.CardCode,
            PaymentDate = Day,
            Method = method,
            Reference = DailyIncomingPaymentBuilder.ReferenceFor(Day, sale.CardCode, method),
            Status = status,
            SapDocNum = docNum,
            Lines = [new DailyIncomingPaymentLineEntity { DesktopSaleId = sale.Id, InvoiceDocEntry = 1 }]
        };

    private static (int Count, decimal Total) Tender(DesktopSalesCurrencyAnalysis usd, string tender)
    {
        var row = usd.ByPaymentMethod.Single(row => row.PaymentMethod == tender);
        return (row.SalesCount, row.TotalAmount);
    }

    private static InvoiceDto Invoice() => new()
    {
        DocDate = "2026-12-09",
        DocCurrency = "USD",
        DocTotal = 9.41m,
        Lines =
        [
            new InvoiceLineDto
            {
                LineNum = 1, ItemCode = "ICA004", ItemDescription = "Cheese", Quantity = 1m,
                UnitPrice = 8.15m, GrossPrice = 9.41m, LineTotal = 8.15m
            }
        ]
    };

    private static async Task<SubmitReceiptApiRequest> SubmitAsync(IReadOnlyList<FiscalPayment>? payments)
    {
        var client = new CapturingFiscalClient();
        await Service(client).FiscalizePreSapInvoiceAsync(Invoice(), "KEF-SPLIT-1", payments: payments);
        Assert.NotNull(client.Submitted);
        return client.Submitted;
    }

    private static FiscalizationService Service(CapturingFiscalClient client)
    {
        var configuration = ShippedConfiguration();
        var fiscal = configuration.GetSection(FiscalisationSettings.SectionName).Get<FiscalisationSettings>()!;
        fiscal.Enabled = true;
        return new FiscalizationService(
            client.Proxy,
            StubProxy.For<IFiscalDeviceConfigCache>((_, _) => Task.FromResult<FiscalConfigApiResponse?>(null)),
            Options.Create(fiscal),
            Options.Create(configuration.GetSection(TaxSettings.SectionName).Get<TaxSettings>()!),
            NullLogger<FiscalizationService>.Instance);
    }

    private static IConfiguration ShippedConfiguration()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ShopInventory", "appsettings.json")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory.FullName, "ShopInventory", "appsettings.json"))
            .Build();
    }

    private sealed class CapturingFiscalClient
    {
        public SubmitReceiptApiRequest? Submitted { get; private set; }

        public IFiscalisationApiClient Proxy => StubProxy.For<IFiscalisationApiClient>((method, args) => method.Name switch
        {
            nameof(IFiscalisationApiClient.SubmitReceiptAsync) => Capture((SubmitReceiptApiRequest)args![0]!),
            _ => throw new InvalidOperationException($"IFiscalisationApiClient.{method.Name} was not expected.")
        });

        private Task<SubmitReceiptApiResponse> Capture(SubmitReceiptApiRequest request)
        {
            Submitted = request;
            return Task.FromResult(new SubmitReceiptApiResponse());
        }
    }
}
