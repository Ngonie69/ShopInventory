using ErrorOr;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesAnalysis;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesReview;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesReviewPdf;
using ShopInventory.Features.DesktopIntegration.Queries.GetManagementSalesReport;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Tests;

/// <summary>
/// Pins the desktop sales business review: that shops and vending are reviewed apart, that its per-shop
/// figures add back to the analysis the till page shows, and that each finding is written when — and only
/// when — the figures call for it.
/// </summary>
/// <remarks>
/// The analysis and the management report are run for real behind a stub mediator, so what is tested is
/// the review as it is composed in production, on SQLite so every grouping has to translate.
/// </remarks>
public sealed class DesktopSalesReviewTests : IDisposable
{
    // A four-day period, 14–17 Sep, and the four days before it.
    private static readonly DateTime From = new(2026, 9, 14);
    private static readonly DateTime To = new(2026, 9, 17);

    private const string FactoryShop = "KEFSHOP";
    private const string SmallShop = "KEFGRS";
    private const string VendingCentre = "KEFBYC";

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly Guid _adminId = Guid.NewGuid();
    private readonly Guid _factoryCashierId = Guid.NewGuid();
    private readonly Guid _smallCashierId = Guid.NewGuid();
    private readonly Guid _confinedId = Guid.NewGuid();
    private int _reference;

    public DesktopSalesReviewTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        var factory = new ShopEntity { Code = "FACTORY", Name = "Kefalos Factory Shop", BusinessPartnerCode = "KEFSHOP-BP", WarehouseCode = FactoryShop, IsActive = true };
        var small = new ShopEntity { Code = "GRANITE", Name = "Kefalos Graniteside Shop", BusinessPartnerCode = "KEFGRS-BP", WarehouseCode = SmallShop, IsActive = true };
        _context.Shops.AddRange(factory, small);
        _context.SaveChanges();

        _context.Users.AddRange(
            new User { Id = _adminId, Username = "admin", PasswordHash = "x", Role = ApplicationRoles.Admin, IsActive = true },
            new User { Id = _factoryCashierId, Username = "factory", PasswordHash = "x", Role = ApplicationRoles.Cashier, IsActive = true },
            new User { Id = _smallCashierId, Username = "granite", PasswordHash = "x", Role = ApplicationRoles.Cashier, IsActive = true },
            new User { Id = _confinedId, Username = "granite-till", PasswordHash = "x", Role = ApplicationRoles.Cashier, IsActive = true, ShopId = small.Id });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ---- The figures ------------------------------------------------------------------------------

    [Fact]
    public async Task Shop_rows_add_back_to_the_analysis_headline()
    {
        SeedWeek();

        var usd = Dollars(await RunAsync());

        Assert.Equal(usd.Headline.TotalAmount, usd.ByShop.Sum(s => s.TotalAmount));
        Assert.Equal(usd.Headline.SalesCount, usd.ByShop.Sum(s => s.SalesCount));
        Assert.Equal(usd.Headline.TotalAmount, usd.ShopDays.Sum(d => d.TotalAmount));
        Assert.Equal(usd.Headline.SalesCount, usd.ByHour.Sum(h => h.SalesCount));
        Assert.Equal(usd.Headline.QuantitySold, usd.ByShop.Sum(s => s.QuantitySold));
        Assert.Equal(usd.Headline.ShortTendered, usd.ByShop.Sum(s => s.ShortTendered));
    }

    [Fact]
    public async Task Shops_and_vending_are_reviewed_apart_and_never_added_together()
    {
        SeedWeek();

        var review = await RunAsync();

        Assert.Equal([SaleBusinesses.Shops, SaleBusinesses.Vending], review.Businesses.Select(b => b.Business));

        var shops = Dollars(review, SaleBusinesses.Shops);
        var vending = Dollars(review, SaleBusinesses.Vending);
        Assert.Equal([SmallShop, FactoryShop], shops.ByShop.Select(s => s.WarehouseCode).Order());
        Assert.Equal([VendingCentre], vending.ByShop.Select(s => s.WarehouseCode));
        Assert.Equal(5, vending.Headline.SalesCount);
        Assert.Equal(215m, vending.Headline.TotalAmount);
        Assert.DoesNotContain(shops.TopItems, item => item.Quantity >= 600);

        // Every sale is in exactly one business: together they are the whole of the analysis.
        var whole = await new GetDesktopSalesAnalysisHandler(_context, new RecordingAuditService())
            .Handle(new GetDesktopSalesAnalysisQuery(_adminId, From, To), CancellationToken.None);
        var all = whole.Value.Currencies.Single(c => c.Currency == "USD");
        Assert.Equal(all.TotalAmount, shops.Headline.TotalAmount + vending.Headline.TotalAmount);
        Assert.Equal(all.SalesCount, shops.Headline.SalesCount + vending.Headline.SalesCount);

        // Each business's health counts its own sales only.
        Assert.Equal(5, review.Businesses.Single(b => b.Business == SaleBusinesses.Vending).Health.SalesCount);
    }

    [Fact]
    public async Task A_business_with_no_sales_in_either_period_is_left_out()
    {
        Add(Sale(10m, From, FactoryShop));

        var review = await RunAsync();

        Assert.Equal([SaleBusinesses.Shops], review.Businesses.Select(b => b.Business));
    }

    [Fact]
    public async Task Van_sales_are_not_reviewed_by_either_route_they_arrive_by()
    {
        Add(Sale(10m, From, FactoryShop));
        Add(Sale(500m, From, "VAN001", source: SaleSourceSystems.VanSales));
        Add(Sale(900m, From, "VAN001", source: SaleSourceSystems.VanSalesOnline));
        Add(Sale(300m, From.AddDays(-2), "VAN002", source: SaleSourceSystems.VanSales));

        var review = await RunAsync();

        // No section for the vans, and nothing of theirs inside the shops' one.
        Assert.Equal([SaleBusinesses.Shops], review.Businesses.Select(b => b.Business));
        var shops = Dollars(review);
        Assert.Equal(10m, shops.Headline.TotalAmount);
        Assert.Equal([FactoryShop], shops.ByShop.Select(s => s.WarehouseCode));
        Assert.Equal(1, review.Businesses.Single().Health.SalesCount);
    }

    [Fact]
    public async Task A_shop_whose_first_sale_is_inside_the_period_is_marked_as_started()
    {
        SeedWeek();

        var review = await RunAsync();

        var vending = Dollars(review, SaleBusinesses.Vending).ByShop.Single(s => s.WarehouseCode == VendingCentre);
        Assert.True(vending.StartedInPeriod);
        Assert.Equal(To, vending.FirstSaleDate);
        Assert.Equal(1, vending.DaysTraded);
        Assert.Equal(vending.TotalAmount, vending.PerTradingDay);

        // Traded in the previous period, so its total covers the whole of this one.
        Assert.False(Dollars(review).ByShop.Single(s => s.WarehouseCode == SmallShop).StartedInPeriod);
    }

    [Fact]
    public async Task Traffic_and_ticket_add_up_to_the_change_in_takings()
    {
        SeedWeek();

        var headline = Dollars(await RunAsync()).Headline;

        Assert.NotNull(headline.TrafficEffect);
        Assert.NotNull(headline.TicketEffect);
        Assert.Equal(
            headline.TotalAmount - headline.PreviousTotalAmount,
            headline.TrafficEffect!.Value + headline.TicketEffect!.Value,
            precision: 1);
    }

    [Fact]
    public async Task Short_tender_counts_only_a_recorded_tender_that_fell_short()
    {
        Add(Sale(10.00m, From, FactoryShop, paid: 9.80m));
        Add(Sale(10.00m, From, FactoryShop, paid: 0m));       // no tender recorded: not short
        Add(Sale(10.00m, From, FactoryShop, paid: 20.00m));   // overpaid, with change: not short

        var usd = Dollars(await RunAsync());

        Assert.Equal(0.20m, usd.Headline.ShortTendered);
        Assert.Equal(0.20m, usd.ByShop.Single().ShortTendered);
    }

    [Fact]
    public async Task An_item_priced_differently_between_shops_is_listed_with_the_money_at_stake()
    {
        Add(Sale(62.70m, From, FactoryShop, lines: [("TUB5L", 10, 62.70m)]));
        Add(Sale(76.20m, From, SmallShop, lines: [("TUB5L", 10, 76.20m)]));

        var usd = Dollars(await RunAsync());
        var spread = Assert.Single(usd.PriceSpreads);

        Assert.Equal("TUB5L", spread.ItemCode);
        Assert.Equal(FactoryShop, spread.LowWarehouseCode);
        Assert.Equal(6.27m, spread.LowUnitPrice);
        Assert.Equal(7.62m, spread.HighUnitPrice);
        Assert.Equal(21.5m, spread.SpreadPercent);
        Assert.Equal(13.50m, spread.UpliftAtHighPrice);
    }

    [Fact]
    public async Task A_vendor_trade_price_is_not_set_against_a_counter_retail_price()
    {
        Add(Sale(36m, From, VendingCentre, source: SaleSourceSystems.Vending, lines: [("CONE", 100, 36m)]));
        Add(Sale(100m, From, FactoryShop, lines: [("CONE", 100, 100m)]));

        var review = await RunAsync();
        Assert.All(review.Businesses.SelectMany(b => b.Currencies), section => Assert.Empty(section.PriceSpreads));
    }

    [Fact]
    public async Task A_trade_size_sale_is_listed_and_a_named_customer_is_told_apart_from_a_walk_in()
    {
        for (var i = 0; i < 20; i++)
        {
            Add(Sale(10m, From, SmallShop));
        }

        Add(Sale(411.48m, From, SmallShop));
        Add(Sale(400m, To, SmallShop, cardCode: "TRADE001"));

        var usd = Dollars(await RunAsync());

        Assert.Equal(2, usd.LargeSales.Count);
        Assert.Null(usd.LargeSales.Single(s => s.TotalAmount == 411.48m).CustomerCode);
        Assert.Equal("TRADE001", usd.LargeSales.Single(s => s.TotalAmount == 400m).CustomerCode);
    }

    [Fact]
    public async Task ZiG_sales_do_not_crowd_the_dollar_large_sales_out_and_are_one_section()
    {
        // A dollar day with one trade-size sale.
        for (var i = 0; i < 20; i++)
        {
            Add(Sale(10m, From, SmallShop));
        }

        Add(Sale(400m, To, SmallShop, cardCode: "TRADE001"));

        // The same till's ZiG day, sent as "ZWG" by one build and "ZiG" by another: more ordinary ZiG
        // sales than the slice of largest sales holds, every one of them a bigger number than any
        // dollar sale, and one ZiG trade-size sale.
        DesktopSaleEntity InZig(decimal total, string currency)
        {
            var sale = Sale(total, From, SmallShop, cardCode: "COR014");
            sale.Currency = currency;
            return sale;
        }

        for (var i = 0; i < GetDesktopSalesReviewHandler.LargeSaleLimit * 11; i++)
        {
            Add(InZig(1000m, i % 2 == 0 ? "ZWG" : "ZiG"));
        }

        Add(InZig(20000m, "ZiG"));

        var review = await RunAsync();
        var shops = review.Businesses.Single(b => b.Business == SaleBusinesses.Shops);

        Assert.Equal(["USD", "ZIG"], shops.Currencies.Select(c => c.Currency));

        var usd = Dollars(review);
        var trade = Assert.Single(usd.LargeSales);
        Assert.Equal((400m, "TRADE001"), (trade.TotalAmount, trade.CustomerCode));

        var zig = shops.Currencies.Single(c => c.Currency == "ZIG");
        Assert.Equal(GetDesktopSalesReviewHandler.LargeSaleLimit * 11 + 1, zig.Headline.SalesCount);
        Assert.Equal(20000m, Assert.Single(zig.LargeSales).TotalAmount);
    }

    [Fact]
    public async Task The_best_sellers_carry_a_cumulative_share_and_a_Pareto_class()
    {
        Add(Sale(90m, From, FactoryShop, lines: [("A", 1, 90m)]));
        Add(Sale(6m, From, FactoryShop, lines: [("B", 1, 6m)]));
        Add(Sale(4m, From, FactoryShop, lines: [("C", 1, 4m)]));

        var items = Dollars(await RunAsync()).TopItems;

        Assert.Equal(["A", "B", "C"], items.Select(i => i.ItemCode));
        Assert.Equal([90m, 96m, 100m], items.Select(i => i.CumulativeSharePercent));
        Assert.Equal(["B", "C", "C"], items.Select(i => i.AbcClass));
    }

    [Fact]
    public async Task A_confined_caller_cannot_review_another_shop()
    {
        SeedWeek();

        var result = await HandleAsync(new GetDesktopSalesReviewQuery(_confinedId, From, To, FactoryShop));

        Assert.True(result.IsError);
    }

    // ---- The findings -----------------------------------------------------------------------------

    [Fact]
    public async Task The_week_writes_the_findings_its_figures_call_for()
    {
        SeedWeek();

        var review = await RunAsync();
        var shops = Findings(review, SaleBusinesses.Shops);
        var codes = shops.Select(f => f.Code).ToList();

        Assert.Contains("takings-change", codes);
        Assert.Contains("cash-heavy", codes);
        Assert.Contains("price-spread", codes);
        // Short tender stays a figure, never a finding: the week has some, and it writes nothing.
        Assert.True(Dollars(review).Headline.ShortTendered > 0);
        Assert.DoesNotContain("short-tender", codes);
        Assert.DoesNotContain("shops-started", codes);
        Assert.DoesNotContain("high-change", codes);
        Assert.DoesNotContain("no-comparison", codes);
        Assert.DoesNotContain("missing-reference", codes);

        // Most urgent first.
        var ranks = shops.Select(f => DesktopSalesReviewSeverity.Rank(f.Severity)).ToList();
        Assert.Equal(ranks.OrderBy(r => r), ranks);

        // The vending centre's first round is the vending business's news, not the shops'.
        var vending = Findings(review, SaleBusinesses.Vending);
        var started = vending.Single(f => f.Code == "shops-started");
        Assert.Contains(VendingCentre, started.Title + started.Detail);
        Assert.Contains(vending, f => f.Code == "no-comparison");
    }

    [Fact]
    public async Task A_first_period_says_there_is_nothing_to_compare_with()
    {
        Add(Sale(10m, From, FactoryShop));

        var codes = Findings(await RunAsync()).Select(f => f.Code).ToList();

        Assert.Contains("no-comparison", codes);
        Assert.DoesNotContain("takings-change", codes);
    }

    [Fact]
    public async Task A_mobile_money_sale_without_a_reference_is_an_action()
    {
        var sale = Sale(5m, From, FactoryShop);
        sale.PaymentMethod = TenderTypes.Ecocash;
        sale.PaymentReference = null;
        Add(sale);

        var finding = Assert.Single(Findings(await RunAsync()), f => f.Code == "missing-reference");

        Assert.Equal(DesktopSalesReviewSeverity.Action, finding.Severity);
    }

    [Fact]
    public async Task A_failed_fiscalisation_leads_the_findings()
    {
        SeedWeek();
        var sale = Sale(25m, To, FactoryShop);
        sale.FiscalizationStatus = DesktopSaleFiscalizationStatus.Failed;
        Add(sale);

        var first = Findings(await RunAsync())[0];

        Assert.Equal("fiscal-failed", first.Code);
        Assert.Equal(DesktopSalesReviewSeverity.Action, first.Severity);
    }

    // ---- What was credited back -------------------------------------------------------------------
    //
    // The review read every sale at what it was rung up for, credited back or not. It still does — every
    // finding about trade is about what was sold — and states what was credited and what is left.

    /// <summary>
    /// The week, with two credits: two of the ten tubs on the factory's first-day sale (12.54), and a
    /// 400.00 walk-in sale at Graniteside credited back in full the same day it was rung up.
    /// </summary>
    private async Task<int> SeedWeekWithCredits()
    {
        SeedWeek();

        var tubs = Sale(62.70m, From, FactoryShop, lines: [("TUB5L", 10, 62.70m)]);
        var mistake = Sale(400m, To, SmallShop);
        Add(tubs);
        Add(mistake);
        await SaleCreditSeed.TillCreditAsync(_context, tubs.Id, 12.54m, lines: (ReceiptLine: 1, Quantity: 2m, UnitPrice: 6.27m));
        await SaleCreditSeed.TillCreditAsync(_context, mistake.Id, 400m);
        return mistake.Id;
    }

    [Fact]
    public async Task The_review_states_what_was_credited_beside_what_was_sold()
    {
        await SeedWeekWithCredits();

        var shops = Dollars(await RunAsync());
        var headline = shops.Headline;

        Assert.Equal(986.28m, headline.TotalAmount);
        Assert.Equal((412.54m, 573.74m, 2, 1), (
            headline.CreditedAmount, headline.NetOfCredits, headline.CreditedSalesCount, headline.FullyCreditedSalesCount));

        Assert.Equal(12.54m, shops.ByShop.Single(s => s.WarehouseCode == FactoryShop).CreditedAmount);
        Assert.Equal(400m, shops.ByShop.Single(s => s.WarehouseCode == SmallShop).CreditedAmount);
        Assert.Equal(headline.CreditedAmount, shops.ByShop.Sum(s => s.CreditedAmount));

        var tub = shops.TopItems.Single(i => i.ItemCode == "TUB5L");
        Assert.Equal((2m, 12.54m), (tub.CreditedQuantity, tub.CreditedNetAmount));
        Assert.Equal(tub.Quantity - 2m, tub.QuantityAfterCredits);

        // The analysis' rows come through as they are, credits and all.
        Assert.Equal(headline.CreditedAmount, shops.ByDay.Sum(d => d.CreditedAmount));

        // Vending was not credited, and says nothing about it.
        var vending = Dollars(await RunAsync(), SaleBusinesses.Vending);
        Assert.Equal(0m, vending.Headline.CreditedAmount);
        Assert.DoesNotContain(Findings(await RunAsync(), SaleBusinesses.Vending), f => f.Code == "credits");
    }

    [Fact]
    public async Task A_credited_period_is_a_finding_and_a_reversed_sale_is_not_a_trade_sale()
    {
        var mistake = await SeedWeekWithCredits();

        var review = await RunAsync();
        var credits = Findings(review).Single(f => f.Code == "credits");

        // 412.54 is over 5% of the shops' takings: worth a look, not only a note.
        Assert.Equal(DesktopSalesReviewSeverity.Review, credits.Severity);
        Assert.Contains("USD 412.54", credits.Title);
        Assert.Contains("USD 573.74", credits.Detail);

        // The 400.00 sale is still listed as the large sale it was rung up as, with its credit on it —
        // but it was reversed, so nobody is asked to open an account for its buyer.
        var listed = Dollars(review).LargeSales.Single(s => s.SaleId == mistake);
        Assert.Equal((400m, 400m, 0m, true), (listed.TotalAmount, listed.CreditedAmount, listed.NetOfCredits, listed.IsFullyCredited));
        Assert.Equal([$"CN{mistake}"], listed.CreditNoteNumbers);
        Assert.DoesNotContain(Findings(review), f => f.Code == "large-sales");
    }

    [Fact]
    public async Task The_pdf_and_the_email_state_the_credits()
    {
        var mistake = await SeedWeekWithCredits();
        var review = await RunAsync();

        var text = PdfText(DesktopSalesReviewPdfRenderer.Render(review, "Weekly review", new DateTime(2026, 9, 18, 7, 0, 0)));
        Assert.Contains("NET OF CREDITS", text);
        Assert.Contains("CREDITED BACK", text);
        Assert.Contains("412.54", text);
        Assert.Contains("573.74", text);
        Assert.Contains($"CN{mistake}", text);

        var email = ShopInventory.Features.DesktopIntegration.Commands.SendDesktopSalesReviewEmail.DesktopSalesReviewEmailBody
            .Build(review, "Weekly review", new DateTime(2026, 9, 18, 7, 0, 0));
        Assert.Contains("USD 412.54 credited back, net USD 573.74", email);
    }

    [Fact]
    public async Task The_pdf_states_each_best_sellers_gross_profit()
    {
        SeedWeek();
        var review = await RunAsync();
        var costed = review with
        {
            Businesses = review.Businesses.Select(business => business with
            {
                Currencies = business.Currencies.Select(currency => currency with
                {
                    TopItems = currency.TopItems
                        .Select((item, index) => index == 0
                            ? item with { GrossProfit = -12.34m, MarginPercent = -3.5m }
                            : item with { GrossProfit = 4321.5m, MarginPercent = 27.25m })
                        .ToList()
                }).ToList()
            }).ToList()
        };

        var text = PdfText(DesktopSalesReviewPdfRenderer.Render(costed, "Weekly review", new DateTime(2026, 9, 18, 7, 0, 0)));

        Assert.Contains("GP", text);
        Assert.Contains("-12.34", text);
        Assert.Contains("-3.5%", text);
        Assert.Contains("4,321.50", text);
        Assert.Contains("27.3%", text);

        var outPath = Environment.GetEnvironmentVariable("DESKTOP_SALES_REVIEW_GP_PDF_OUT");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            await File.WriteAllBytesAsync(outPath, DesktopSalesReviewPdfRenderer.Render(costed, "Weekly review", new DateTime(2026, 9, 18, 7, 0, 0)));
        }
    }

    /// <summary>The page reads the review through classes written by hand; every credited figure arrives.</summary>
    [Fact]
    public async Task The_credited_figures_reach_the_page_through_its_own_copy_of_the_review()
    {
        var mistake = await SeedWeekWithCredits();

        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var read = System.Text.Json.JsonSerializer.Deserialize<ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesReview.DesktopSalesReview>(
            System.Text.Json.JsonSerializer.Serialize(await RunAsync(), web), web)!;
        var shops = read.Businesses.Single(b => b.Business == SaleBusinesses.Shops).Currencies.Single();

        Assert.Equal((412.54m, 573.74m, 2, 1), (
            shops.Headline.CreditedAmount, shops.Headline.NetOfCredits, shops.Headline.CreditedSalesCount, shops.Headline.FullyCreditedSalesCount));
        Assert.Equal(400m, shops.ByShop.Single(s => s.WarehouseCode == SmallShop).CreditedAmount);
        Assert.Equal((2m, 12.54m), (
            shops.TopItems.Single(i => i.ItemCode == "TUB5L").CreditedQuantity, shops.TopItems.Single(i => i.ItemCode == "TUB5L").CreditedNetAmount));

        var large = shops.LargeSales.Single(s => s.SaleId == mistake);
        Assert.True(large.IsFullyCredited);
        Assert.Equal([$"CN{mistake}"], large.CreditNoteNumbers);
    }

    // ---- The document -----------------------------------------------------------------------------

    [Fact]
    public async Task The_pdf_carries_the_findings_and_every_shop()
    {
        SeedWeek();
        var review = await RunAsync();

        var document = new GetDesktopSalesReviewPdfHandler(StubProxy.For<IMediator>((_, args) =>
                args?[0] is GetDesktopSalesReviewQuery ? Task.FromResult<ErrorOr<DesktopSalesReview>>(review) : null))
            .Handle(new GetDesktopSalesReviewPdfQuery(_adminId, From, To, Title: "Weekly review"), CancellationToken.None);

        var pdf = (await document).Value;
        Assert.Equal("Shop_Vending_Sales_Review_20260914_20260917.pdf", pdf.FileName);

        var text = PdfText(pdf.Content);
        Assert.Contains("Weekly review", text);
        Assert.Contains("Kefalos Factory Shop", text);
        Assert.Contains(VendingCentre, text);
        Assert.Contains("SHOPS", text);
        Assert.Contains("VENDING", text);
        foreach (var finding in review.Businesses.SelectMany(b => b.Findings))
        {
            // Titles may wrap, so the first few words are enough to find each one.
            Assert.Contains(string.Join(' ', finding.Title.Replace("→", "to").Replace("−", "-").Split(' ').Take(3)), text);
        }

        // Opt-in, for looking at the real rendered document and for feeding the page a real review.
        var outPath = Environment.GetEnvironmentVariable("DESKTOP_SALES_REVIEW_PDF_OUT");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            await File.WriteAllBytesAsync(outPath, pdf.Content);
            await File.WriteAllTextAsync(
                Path.ChangeExtension(outPath, ".json"),
                System.Text.Json.JsonSerializer.Serialize(review, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        }
    }

    private static string PdfText(byte[] content)
    {
        using var reader = new iText.Kernel.Pdf.PdfReader(new MemoryStream(content));
        using var pdf = new iText.Kernel.Pdf.PdfDocument(reader);
        return string.Join(' ', Enumerable.Range(1, pdf.GetNumberOfPages())
            .Select(page => iText.Kernel.Pdf.Canvas.Parser.PdfTextExtractor.GetTextFromPage(pdf.GetPage(page))))
            .ReplaceLineEndings(" ");
    }

    // ---- Seeding ----------------------------------------------------------------------------------

    /// <summary>
    /// The shape of the real rollout week: a factory shop selling tubs, a small till selling snacks
    /// with big notes, and a vending centre that pays in its rounds on the last day only.
    /// </summary>
    private void SeedWeek()
    {
        // Previous period: the two tills.
        Add(Sale(300m, From.AddDays(-3), FactoryShop, lines: [("TUB5L", 48, 300m)]));
        Add(Sale(40m, From.AddDays(-2), SmallShop, paid: 50m, lines: [("CONE", 40, 40m)]));

        // This period.
        foreach (var day in Enumerable.Range(0, 4).Select(d => From.AddDays(d)))
        {
            Add(Sale(62.70m, day, FactoryShop, lines: [("TUB5L", 10, 62.70m)]));
            Add(Sale(20m, day, FactoryShop, paid: 20m, method: TenderTypes.Swipe, lines: [("CONE", 20, 20m)]));

            for (var i = 0; i < 6; i++)
            {
                Add(Sale(7.62m, day, SmallShop, paid: 10m, lines: [("TUB5L", 1, 7.62m)]));
            }
        }

        Add(Sale(9.90m, To, SmallShop, paid: 9.50m, lines: [("CONE", 10, 9.90m)]));

        for (var i = 0; i < 5; i++)
        {
            Add(Sale(43m, To, VendingCentre, source: SaleSourceSystems.Vending, lines: [("CONE", 120, 43m)], hour: 10));
        }
    }

    private void Add(DesktopSaleEntity sale)
    {
        _context.DesktopSales.Add(sale);
        _context.SaveChanges();
    }

    private DesktopSaleEntity Sale(
        decimal total,
        DateTime day,
        string warehouse,
        decimal? paid = null,
        string method = TenderTypes.Cash,
        string source = SaleSourceSystems.ShopTill,
        string? cardCode = null,
        (string Code, int Quantity, decimal Net)[]? lines = null,
        int hour = 12) => new()
        {
            ExternalReferenceId = $"REF-{++_reference}",
            SourceSystem = source,
            CardCode = cardCode ?? $"{warehouse}-BP",
            WarehouseCode = warehouse,
            DocDate = day,
            TotalAmount = total,
            VatAmount = Math.Round(total * 0.155m / 1.155m, 2),
            AmountPaid = paid ?? total,
            Currency = "USD",
            PaymentMethod = method,
            PaymentReference = "REF",
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success,
            CreatedBy = (warehouse == SmallShop ? _smallCashierId : _factoryCashierId).ToString(),

            // 10:00 UTC is 12:00 CAT.
            CreatedAt = DateTime.SpecifyKind(day.AddHours(hour - 2), DateTimeKind.Utc),
            Lines = (lines ?? [("MISC", 1, Math.Round(total / 1.155m, 2))])
                .Select((line, index) => new DesktopSaleLineEntity
                {
                    LineNum = index + 1,
                    ItemCode = line.Code,
                    ItemDescription = line.Code,
                    Quantity = line.Quantity,
                    UnitPrice = Math.Round(line.Net / line.Quantity, 4),
                    LineTotal = line.Net,
                    WarehouseCode = warehouse,
                })
                .ToList(),
        };

    // ---- Running ----------------------------------------------------------------------------------

    private async Task<DesktopSalesReview> RunAsync()
    {
        var result = await HandleAsync(new GetDesktopSalesReviewQuery(_adminId, From, To));
        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private async Task<ErrorOr<DesktopSalesReview>> HandleAsync(GetDesktopSalesReviewQuery query)
    {
        _context.ChangeTracker.Clear();
        return await new GetDesktopSalesReviewHandler(_context, Mediator()).Handle(query, CancellationToken.None);
    }

    /// <summary>The two reports the review reads, run for real.</summary>
    private IMediator Mediator() =>
        StubProxy.For<IMediator>((method, args) => args?[0] switch
        {
            GetDesktopSalesAnalysisQuery analysis when method.Name == nameof(IMediator.Send) =>
                new GetDesktopSalesAnalysisHandler(_context, new RecordingAuditService())
                    .Handle(analysis, CancellationToken.None),
            GetManagementSalesReportQuery management when method.Name == nameof(IMediator.Send) =>
                new GetManagementSalesReportHandler(
                        _context, new RecordingAuditService(), new NoCost(), NullLogger<GetManagementSalesReportHandler>.Instance)
                    .Handle(management, CancellationToken.None),
            _ => throw new InvalidOperationException($"Unexpected mediator call: {method.Name}")
        });

    private static DesktopSalesReviewCurrency Dollars(DesktopSalesReview review, string business = SaleBusinesses.Shops) =>
        review.Businesses.Single(b => b.Business == business).Currencies.Single(c => c.Currency == "USD");

    private static List<DesktopSalesReviewFinding> Findings(DesktopSalesReview review, string business = SaleBusinesses.Shops) =>
        review.Businesses.Single(b => b.Business == business).Findings;

    private sealed class NoCost : ISaleInvoiceCostReader
    {
        public Task<IReadOnlyList<SaleInvoiceLineCost>> ReadAsync(
            IReadOnlyCollection<string> warehouseCodes, IReadOnlyCollection<int> docEntries, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SaleInvoiceLineCost>>([]);
    }
}
