using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.RouteCustomers.Queries.GetRouteCustomerProductMix;
using ShopInventory.Features.RouteCustomers.Queries.GetRouteCustomerSales;
using ShopInventory.Features.RouteCustomers.Queries.GetRouteCustomerSalesSummary;
using ShopInventory.Features.VanSalesCompatibility.Commands.IngestVanSalesOfflineSales;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// A van whose customers are captured on the road invoices its own SAP business partner, because the
/// individual shops are not business partners. That makes <c>CardCode</c> the same on every sale the van
/// makes, and until the route customer was recorded alongside it there was nothing to report per shop.
///
/// These cover the two halves of that: the write paths recording who bought, and the reports reading it
/// back — including the two answers that are easy to get wrong, which are a customer who has never bought
/// and a van that traded in two currencies.
/// </summary>
public sealed class RouteCustomerSalesReportTests : IDisposable
{
    private const string RouteCode = "VAN010";
    private static readonly Guid VanUser = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    private int _tuckShopId;
    private int _cornerStoreId;

    public RouteCustomerSalesReportTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new ApplicationDbContext(options);
        _context.Database.EnsureCreated();

        // Role and assigned business partner together are what put a van on the route-customer scope.
        _context.Users.Add(new User
        {
            Id = VanUser,
            Username = "van010",
            Email = "van010@example.com",
            PasswordHash = "x",
            Role = "Sales",
            IsActive = true,
            AssignedWarehouseCode = RouteCode,
            AssignedCostCentreCode = "CC010",
            AssignedBusinessPartnerCode = RouteCode
        });

        var tuckShop = new RouteCustomerEntity
        {
            AssignedBusinessPartnerCode = RouteCode,
            Code = "TUCK01",
            Name = "Tuck Shop",
            IsActive = true,
            CreatedAt = new DateTime(2026, 5, 26, 12, 51, 0, DateTimeKind.Utc)
        };

        var cornerStore = new RouteCustomerEntity
        {
            AssignedBusinessPartnerCode = RouteCode,
            Code = "CORNER1",
            Name = "Corner Store",
            IsActive = true,
            CreatedAt = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc)
        };

        _context.RouteCustomers.AddRange(tuckShop, cornerStore);
        _context.SaveChanges();

        _tuckShopId = tuckShop.Id;
        _cornerStoreId = cornerStore.Id;
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // --- The write path ---

    /// <summary>
    /// The whole feature rests on this. The handset names the shop, the invoice still posts against the
    /// van's business partner, and both survive on the row.
    /// </summary>
    [Fact]
    public async Task An_uploaded_sale_records_the_shop_and_still_posts_against_the_van()
    {
        await IngestAsync(BuildUpload("VAN010-INV-1", "TUCK01"));

        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(RouteCode, sale.CardCode);
        Assert.Equal(_tuckShopId, sale.RouteCustomerId);
        Assert.Equal("TUCK01", sale.RouteCustomerCode);
        Assert.Equal("Tuck Shop", sale.RouteCustomerName);
    }

    /// <summary>
    /// The route customer's own code used to be rejected outright — only the posting account was
    /// accepted — which stranded the takings of any handset that reported the shop it actually sold to.
    /// </summary>
    [Fact]
    public async Task A_sale_naming_the_route_customer_is_accepted_rather_than_rejected()
    {
        var response = await IngestAsync(BuildUpload("VAN010-INV-1", "TUCK01"));

        Assert.Equal(1, response.Accepted);
        Assert.Equal(0, response.Rejected);
    }

    /// <summary>
    /// An older handset reports the posting account instead, and the name it carries belongs to no shop
    /// on the route — so neither route in can answer. The money is still real and must be held, but
    /// nothing may be invented about which shop it came from.
    /// </summary>
    [Fact]
    public async Task A_sale_naming_the_posting_account_is_accepted_but_left_unattributed()
    {
        var upload = BuildUpload("VAN010-INV-1", RouteCode);
        upload.CustomerName = "Somebody";

        var response = await IngestAsync(upload);

        Assert.Equal(1, response.Accepted);

        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Null(sale.RouteCustomerId);
        Assert.Null(sale.RouteCustomerCode);

        // Not "Somebody". A name with no code reads to the report as a customer that was deleted, and no
        // customer was ever identified here.
        Assert.Null(sale.RouteCustomerName);
        Assert.Equal("Somebody", sale.CardName);
    }

    // --- The name fallback, for handsets that still send the posting account ---

    /// <summary>
    /// A handset on an older build reports the van's business partner in customer_code but still carries
    /// the shop's name. Without this the whole route's history arrives as one undivided figure.
    /// </summary>
    [Fact]
    public async Task A_sale_naming_the_posting_account_is_attributed_by_customer_name()
    {
        var upload = BuildUpload("VAN010-INV-1", RouteCode);
        upload.CustomerName = "Tuck Shop";

        await IngestAsync(upload);

        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(_tuckShopId, sale.RouteCustomerId);
        Assert.Equal("TUCK01", sale.RouteCustomerCode);

        // The posting account is untouched — the fallback decides who bought, never who is billed.
        Assert.Equal(RouteCode, sale.CardCode);
    }

    /// <summary>
    /// Two shops on one route answering to the same name. Choosing between them would be a coin toss
    /// recorded as fact, and a sale credited to the wrong shop is worse than one credited to none —
    /// nobody goes looking for a figure that is already there.
    /// </summary>
    [Fact]
    public async Task An_ambiguous_name_is_left_unattributed_rather_than_guessed()
    {
        _context.RouteCustomers.Add(new RouteCustomerEntity
        {
            AssignedBusinessPartnerCode = RouteCode,
            Code = "TUCK02",
            Name = "Tuck Shop",
            IsActive = true
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var upload = BuildUpload("VAN010-INV-1", RouteCode);
        upload.CustomerName = "Tuck Shop";

        var response = await IngestAsync(upload);

        Assert.Equal(1, response.Accepted);

        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Null(sale.RouteCustomerId);
        Assert.Null(sale.RouteCustomerCode);
    }

    /// <summary>
    /// The code wins when it names a shop. The name is a fallback for when the code cannot answer, never
    /// a second opinion that could overrule it.
    /// </summary>
    [Fact]
    public async Task The_code_decides_even_when_the_name_points_elsewhere()
    {
        var upload = BuildUpload("VAN010-INV-1", "TUCK01");
        upload.CustomerName = "Corner Store";

        await IngestAsync(upload);

        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(_tuckShopId, sale.RouteCustomerId);
    }

    /// <summary>
    /// The fallback never reaches outside the van's own route. A shop on another route is not a match
    /// even when the name is exact — that is the same rule the code path enforces.
    /// </summary>
    [Fact]
    public async Task A_name_matching_a_shop_on_another_route_is_not_used()
    {
        _context.RouteCustomers.Add(new RouteCustomerEntity
        {
            AssignedBusinessPartnerCode = "VAN011",
            Code = "OTHER1",
            Name = "Someone Elses Shop",
            IsActive = true
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var upload = BuildUpload("VAN010-INV-1", RouteCode);
        upload.CustomerName = "Someone Elses Shop";

        await IngestAsync(upload);

        Assert.Null((await _context.DesktopSales.SingleAsync()).RouteCustomerId);
    }

    /// <summary>A van still may not sell to a shop on somebody else's route.</summary>
    [Fact]
    public async Task A_sale_naming_a_shop_on_another_route_is_rejected()
    {
        _context.RouteCustomers.Add(new RouteCustomerEntity
        {
            AssignedBusinessPartnerCode = "VAN011",
            Code = "OTHER1",
            Name = "Someone Else's Shop",
            IsActive = true
        });
        await _context.SaveChangesAsync();

        var response = await IngestAsync(BuildUpload("VAN010-INV-1", "OTHER1"));

        Assert.Equal(1, response.Rejected);
        Assert.Contains("not assigned", response.Results.Single().Message);
    }

    // --- The drill-down ---

    [Fact]
    public async Task The_drill_down_returns_only_that_customers_sales()
    {
        await IngestAsync(
            BuildUpload("VAN010-INV-1", "TUCK01"),
            BuildUpload("VAN010-INV-2", "TUCK01", receiptGlobalNo: 502),
            BuildUpload("VAN010-INV-3", "CORNER1", receiptGlobalNo: 503));

        var detail = await DrillDownAsync(_tuckShopId);

        Assert.Equal(2, detail.SaleCount);
        Assert.All(detail.Sales, sale => Assert.StartsWith("VAN010-INV-", sale.Reference));
        Assert.DoesNotContain(detail.Sales, sale => sale.Reference == "VAN010-INV-3");
    }

    /// <summary>
    /// A van can take USD and ZWG on the same day. One combined figure over both is not a rounding
    /// error, it is a number that does not exist, so the totals stay split by currency.
    /// </summary>
    [Fact]
    public async Task Totals_are_reported_per_currency_and_never_added_together()
    {
        var inUsd = BuildUpload("VAN010-INV-1", "TUCK01");
        inUsd.Currency = "USD";
        inUsd.Total = 40m;

        var inZwg = BuildUpload("VAN010-INV-2", "TUCK01", receiptGlobalNo: 502);
        inZwg.Currency = "ZWG";
        inZwg.Total = 900m;

        await IngestAsync(inUsd, inZwg);

        var detail = await DrillDownAsync(_tuckShopId);

        Assert.Equal(2, detail.TotalsByCurrency.Count);
        Assert.Equal(900m, detail.TotalsByCurrency.Single(total => total.Currency == "ZWG").Gross);
        Assert.Equal(40m, detail.TotalsByCurrency.Single(total => total.Currency == "USD").Gross);
    }

    [Fact]
    public async Task The_drill_down_summarises_what_the_customer_buys()
    {
        await IngestAsync(
            BuildUpload("VAN010-INV-1", "TUCK01"),
            BuildUpload("VAN010-INV-2", "TUCK01", receiptGlobalNo: 502));

        var detail = await DrillDownAsync(_tuckShopId);

        var item = Assert.Single(detail.ProductMix);
        Assert.Equal("CHE011", item.ItemCode);
        Assert.Equal(4m, item.Quantity);
        Assert.Equal(2, item.LineCount);
    }

    /// <summary>Sales outside the window are not this window's takings.</summary>
    [Fact]
    public async Task The_drill_down_honours_the_date_window()
    {
        var older = BuildUpload("VAN010-INV-1", "TUCK01");
        older.SoldAt = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Unspecified);

        var newer = BuildUpload("VAN010-INV-2", "TUCK01", receiptGlobalNo: 502);
        newer.SoldAt = new DateTime(2026, 3, 20, 10, 0, 0, DateTimeKind.Unspecified);

        await IngestAsync(older, newer);

        var detail = await DrillDownAsync(
            _tuckShopId,
            from: new DateTime(2026, 3, 1),
            to: new DateTime(2026, 3, 31));

        Assert.Equal(1, detail.SaleCount);
        Assert.Equal("VAN010-INV-2", detail.Sales.Single().Reference);
    }

    /// <summary>
    /// A till that keys in yesterday's trading today and chooses yesterday as the SAP posting day has
    /// put the sale on yesterday in SAP. The vending outlet cards and the vendor's own page read it on
    /// that day too, and not on the day it was keyed in.
    /// </summary>
    [Fact]
    public async Task A_sale_backdated_at_the_till_is_reported_on_its_posting_day()
    {
        var keyedIn = new DateTime(2026, 12, 10);
        var postedFor = keyedIn.AddDays(-1);

        var sale = BuildUpload("VAN010-INV-1", "TUCK01");
        sale.SoldAt = keyedIn.AddHours(11);
        await IngestAsync(sale);
        await _context.DesktopSales.ExecuteUpdateAsync(set => set.SetProperty(row => row.PostingDate, (DateTime?)postedFor));

        var onPostingDay = (await SummaryAsync(from: postedFor, to: postedFor)).Routes.Single();
        var onDayKeyedIn = (await SummaryAsync(from: keyedIn, to: keyedIn)).Routes.Single();

        Assert.Equal(1, onPostingDay.SaleCount);
        Assert.Equal(100m, onPostingDay.TotalsByCurrency.Single().Gross);
        var tuckShop = onPostingDay.Customers.Single(customer => customer.Code == "TUCK01");
        Assert.Equal(1, tuckShop.LineCount);
        Assert.Equal(postedFor, tuckShop.LastSaleAt);
        Assert.Equal(0, onDayKeyedIn.SaleCount);

        var detail = await DrillDownAsync(_tuckShopId, from: postedFor, to: postedFor);
        Assert.Equal(postedFor, Assert.Single(detail.Sales).SoldAt);
        Assert.Equal(0, (await DrillDownAsync(_tuckShopId, from: keyedIn, to: keyedIn)).SaleCount);
    }

    // --- The route summary and dormancy ---

    /// <summary>
    /// A customer who has never bought has to appear, or the report can only ever describe the shops that
    /// are already working. They are the ones worth a visit.
    /// </summary>
    [Fact]
    public async Task A_customer_who_has_never_bought_is_reported_rather_than_omitted()
    {
        await IngestAsync(BuildUpload("VAN010-INV-1", "TUCK01"));

        var summary = await SummaryAsync();
        var route = Assert.Single(summary.Routes);

        Assert.Equal(2, route.CustomerCount);
        Assert.Equal(1, route.NeverBoughtCount);

        var cornerStore = route.Customers.Single(customer => customer.Code == "CORNER1");
        Assert.Equal(0, cornerStore.SaleCount);

        // Null, not a large number. Never bought and lapsed are different findings and need different
        // conversations.
        Assert.Null(cornerStore.DaysSinceLastSale);

        // And null because there is no sale anywhere in history, not because this window is empty — which
        // is the only thing that entitles the report to say "never".
        Assert.Null(cornerStore.LastSaleAt);
        Assert.Null(cornerStore.FirstSaleAt);
    }

    [Fact]
    public async Task A_customer_whose_last_sale_is_older_than_the_threshold_is_dormant()
    {
        var stale = BuildUpload("VAN010-INV-1", "TUCK01");
        stale.SoldAt = DateTime.UtcNow.Date.AddDays(-60);

        var fresh = BuildUpload("VAN010-INV-2", "CORNER1", receiptGlobalNo: 502);
        fresh.SoldAt = DateTime.UtcNow.Date.AddDays(-2);

        await IngestAsync(stale, fresh);

        var summary = await SummaryAsync(dormantDays: 30);
        var route = Assert.Single(summary.Routes);

        Assert.Equal(1, route.DormantCount);
        Assert.True(route.Customers.Single(customer => customer.Code == "TUCK01").DaysSinceLastSale > 30);
        Assert.True(route.Customers.Single(customer => customer.Code == "CORNER1").DaysSinceLastSale < 30);
    }

    /// <summary>
    /// The one this report used to get backwards, and the reason the last sale is read over all time.
    ///
    /// A shop whose last purchase is older than the window has nothing in any windowed aggregate, which
    /// looks exactly like a shop that has never bought — so it was counted and labelled as one. A 200-day
    /// lapse needs winning back; a shop that has never bought needs a first order. Reporting the first as
    /// the second sends the wrong person with the wrong errand, and hides the lapse completely.
    /// </summary>
    [Fact]
    public async Task A_sale_older_than_the_window_makes_the_customer_lapsed_and_not_never_bought()
    {
        var soldOn = DateTime.UtcNow.Date.AddDays(-200);

        var stale = BuildUpload("VAN010-INV-1", "TUCK01");
        stale.SoldAt = soldOn;
        await IngestAsync(stale);

        // The default window is the last 90 days, so this sale is well outside it.
        var summary = await SummaryAsync(dormantDays: 30);
        var route = Assert.Single(summary.Routes);
        var tuckShop = route.Customers.Single(customer => customer.Code == "TUCK01");

        // The window still owns the trading figures: nothing was bought inside these dates.
        Assert.Equal(0, tuckShop.SaleCount);
        Assert.Equal(0, tuckShop.LineCount);
        Assert.Empty(tuckShop.TotalsByCurrency);

        // The dates do not. This shop has bought, and the report can say when.
        Assert.Equal(soldOn, tuckShop.LastSaleAt);
        Assert.Equal(soldOn, tuckShop.FirstSaleAt);
        Assert.True(tuckShop.DaysSinceLastSale >= 200);

        // Lapsed, and counted apart from the shop next door that really has never bought.
        Assert.Equal(1, route.DormantCount);
        Assert.Equal(1, route.NeverBoughtCount);
        Assert.Null(route.Customers.Single(customer => customer.Code == "CORNER1").LastSaleAt);
    }

    /// <summary>
    /// A window narrower than the dormancy threshold used to produce the same false finding for a shop
    /// that is trading perfectly well: nothing in seven days read as never having bought. It is neither
    /// lapsed nor new — it is simply outside the dates being asked about.
    /// </summary>
    [Fact]
    public async Task A_recent_sale_outside_a_narrow_window_is_neither_lapsed_nor_never_bought()
    {
        var soldOn = DateTime.UtcNow.Date.AddDays(-10);

        var sale = BuildUpload("VAN010-INV-1", "TUCK01");
        sale.SoldAt = soldOn;
        await IngestAsync(sale);

        var summary = await SummaryAsync(
            dormantDays: 30,
            from: DateTime.UtcNow.Date.AddDays(-6),
            to: DateTime.UtcNow.Date);

        var route = Assert.Single(summary.Routes);
        var tuckShop = route.Customers.Single(customer => customer.Code == "TUCK01");

        Assert.Equal(0, tuckShop.SaleCount);
        Assert.Equal(soldOn, tuckShop.LastSaleAt);

        // One count each way, and this customer is in neither: only CORNER1 has never bought, and ten
        // days is not a lapse.
        Assert.Equal(1, route.NeverBoughtCount);
        Assert.Equal(0, route.DormantCount);
    }

    /// <summary>
    /// The all-time date has to read both tables, and the online one keeps time differently: a confirmed
    /// reservation is a UTC instant, not a trading day. CAT runs two hours ahead, so a sale made just
    /// after midnight is stored on the evening before — and dating it off the instant would file it a day
    /// early, which is the same error the window bounds exist to avoid.
    /// </summary>
    [Fact]
    public async Task An_online_sale_outside_the_window_dates_the_customer_on_its_trading_day()
    {
        // Late enough in the UTC evening that the CAT day has already rolled over.
        var createdAt = DateTime.SpecifyKind(
            DateTime.UtcNow.Date.AddDays(-150).AddHours(23).AddMinutes(30), DateTimeKind.Utc);

        AddOnlineSale("VAN010-ONL-1", _tuckShopId, 250m, ReservationStatus.Confirmed, createdAt);

        var summary = await SummaryAsync(dormantDays: 30);
        var route = Assert.Single(summary.Routes);
        var tuckShop = route.Customers.Single(customer => customer.Code == "TUCK01");

        Assert.Equal(0, tuckShop.SaleCount);

        // Stated through the same clock the sale was read with, because the day it belongs to is the CAT
        // day — reading .Date off the stored instant would be the day before.
        Assert.Equal(AuditService.ToCAT(createdAt).Date, tuckShop.LastSaleAt);
        Assert.Equal(1, route.DormantCount);
        Assert.Equal(1, route.NeverBoughtCount);
    }

    /// <summary>
    /// The activity workbook's month-by-month sheet. Each month is read as its own window, so an online
    /// sale made just after midnight CAT on the 1st — stored the evening before in UTC — counts in the
    /// month it was made in, not the one before.
    /// </summary>
    [Fact]
    public async Task The_history_counts_sales_per_calendar_month_on_the_CAT_trading_day()
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;
        var thisMonth = new DateTime(today.Year, today.Month, 1);
        var lastMonth = thisMonth.AddMonths(-1);
        var lastMonthStartsUtc = AuditService.FromCAT(lastMonth);

        var current = BuildUpload("VAN010-INV-1", "TUCK01");
        current.SoldAt = today;
        await IngestAsync(current);

        var firstOfLastMonth = BuildUpload("VAN010-INV-2", "TUCK01");
        firstOfLastMonth.SoldAt = lastMonth;
        await IngestAsync(firstOfLastMonth);

        // Half an hour either side of midnight CAT on the 1st of last month: the UTC date is the same for
        // both, the trading month is not.
        AddOnlineSale("VAN010-ONL-1", _tuckShopId, 40m, ReservationStatus.Confirmed,
            DateTime.SpecifyKind(lastMonthStartsUtc.AddMinutes(-30), DateTimeKind.Utc));
        AddOnlineSale("VAN010-ONL-2", _tuckShopId, 40m, ReservationStatus.Confirmed,
            DateTime.SpecifyKind(lastMonthStartsUtc.AddMinutes(30), DateTimeKind.Utc));

        var summary = await SummaryAsync(monthsOfHistory: 3);

        Assert.Equal([lastMonth.AddMonths(-1), lastMonth, thisMonth], summary.HistoryMonths);
        var customers = Assert.Single(summary.Routes).Customers;
        Assert.Equal([1, 2, 1], customers.Single(customer => customer.Code == "TUCK01").MonthlySaleCounts);
        Assert.Equal([0, 0, 0], customers.Single(customer => customer.Code == "CORNER1").MonthlySaleCounts);
    }

    [Fact]
    public async Task No_history_is_read_unless_one_is_asked_for()
    {
        await IngestAsync(BuildUpload("VAN010-INV-1", "TUCK01"));

        var summary = await SummaryAsync();

        Assert.Empty(summary.HistoryMonths);
        Assert.All(Assert.Single(summary.Routes).Customers, customer => Assert.Empty(customer.MonthlySaleCounts));
    }

    [Theory]
    [InlineData(-3, 0)]
    [InlineData(6, 6)]
    [InlineData(40, 12)]
    public void The_history_is_clamped_to_a_year(int asked, int expected)
    {
        var months = GetRouteCustomerSalesSummaryHandler.HistoryMonths(asked, new DateTime(2026, 3, 15));

        Assert.Equal(expected, months.Count);
        if (expected > 0)
        {
            Assert.Equal(new DateTime(2026, 3, 1), months[^1]);
            Assert.True(months.Zip(months.Skip(1)).All(pair => pair.First.AddMonths(1) == pair.Second));
        }
    }

    /// <summary>
    /// Deleting a route customer takes it off the vans by deactivating it, and this is the half of
    /// that the office cares about: the shop stays a customer of the route, keeps its own name, and
    /// its takings stay attributed to it rather than falling into an unnamed remainder.
    ///
    /// Deleted, not orphaned — <c>IsDeleted</c> is the reconstructed-from-snapshots row below, and
    /// telling a removed customer apart from one whose record is gone is the difference between a
    /// shop that can be put back and one that cannot.
    /// </summary>
    [Fact]
    public async Task A_customer_removed_from_the_vans_keeps_its_sales_in_the_route_trend()
    {
        await IngestAsync(BuildUpload("VAN010-INV-1", "TUCK01"));

        var tuckShop = await _context.RouteCustomers.SingleAsync(customer => customer.Id == _tuckShopId);
        tuckShop.IsActive = false;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var summary = await SummaryAsync();
        var removed = summary.Routes.Single().Customers.Single(customer => customer.Code == "TUCK01");

        Assert.False(removed.IsActive);
        Assert.False(removed.IsDeleted);
        Assert.Equal("Tuck Shop", removed.Name);
        Assert.Equal(1, removed.SaleCount);
        Assert.Equal(100m, removed.TotalsByCurrency.Single().Gross);

        // And the drill-down still answers, which a hard delete's 404 did not.
        Assert.Equal(1, (await DrillDownAsync(_tuckShopId)).SaleCount);
    }

    /// <summary>
    /// A route customer whose row is gone — which the delete no longer does, but historic data has.
    /// The link on its sales is nulled and only the snapshots remain. Those takings happened and
    /// still belong to the route, so they get a row of their own rather than disappearing out of
    /// the total.
    /// </summary>
    [Fact]
    public async Task Sales_whose_customer_was_deleted_still_appear_in_the_route_total()
    {
        await IngestAsync(BuildUpload("VAN010-INV-1", "TUCK01"));

        _context.RouteCustomers.Remove(await _context.RouteCustomers.SingleAsync(c => c.Id == _tuckShopId));
        await _context.SaveChangesAsync();

        var summary = await SummaryAsync();
        var route = Assert.Single(summary.Routes);

        var orphan = route.Customers.Single(customer => customer.IsDeleted);
        Assert.Equal("TUCK01", orphan.Code);
        Assert.Equal("Tuck Shop", orphan.Name);
        Assert.Equal(1, orphan.SaleCount);
        Assert.Equal(100m, route.TotalsByCurrency.Single().Gross);
    }

    [Fact]
    public async Task The_route_summary_counts_lines_and_sales_per_customer()
    {
        await IngestAsync(
            BuildUpload("VAN010-INV-1", "TUCK01"),
            BuildUpload("VAN010-INV-2", "TUCK01", receiptGlobalNo: 502));

        var summary = await SummaryAsync();
        var tuckShop = summary.Routes.Single().Customers.Single(customer => customer.Code == "TUCK01");

        Assert.Equal(2, tuckShop.SaleCount);
        Assert.Equal(2, tuckShop.LineCount);
        Assert.Equal(200m, tuckShop.TotalsByCurrency.Single().Gross);
    }

    // --- The online sale, which lives in a different table ---

    /// <summary>
    /// A van that had signal posts straight to SAP and leaves no DesktopSale behind — the confirmed
    /// stock reservation is its only local record. A drill-down that read only the offline table would
    /// under-report the customer without ever looking wrong.
    /// </summary>
    [Fact]
    public async Task An_online_sale_appears_alongside_the_uploaded_ones()
    {
        await IngestAsync(BuildUpload("VAN010-INV-1", "TUCK01"));
        AddOnlineSale("VAN010-ONL-1", _tuckShopId, 250m, ReservationStatus.Confirmed);

        var detail = await DrillDownAsync(_tuckShopId);

        Assert.Equal(2, detail.SaleCount);
        Assert.Contains(detail.Sales, sale => sale.Source == RouteCustomerSaleSource.OnlineInvoice);
        // 100 paid offline, and 250 before tax online, which is 288.75 as paid.
        Assert.Equal(388.75m, detail.TotalsByCurrency.Single().Gross);
    }

    /// <summary>
    /// A pending reservation is stock held for a sale that has not happened, and a cancelled one is a
    /// sale that never did. Counting either would invent takings the van never had.
    /// </summary>
    [Theory]
    [InlineData(ReservationStatus.Pending)]
    [InlineData(ReservationStatus.Cancelled)]
    [InlineData(ReservationStatus.Expired)]
    public async Task A_reservation_that_never_posted_is_not_counted_as_a_sale(string status)
    {
        AddOnlineSale("VAN010-ONL-1", _tuckShopId, 250m, status);

        var detail = await DrillDownAsync(_tuckShopId);

        Assert.Equal(0, detail.SaleCount);
        Assert.Empty(detail.TotalsByCurrency);
    }

    /// <summary>
    /// A sale made while SAP was down is signed on the handset and waits in the invoice queue, its
    /// reservation still Pending, until SAP comes back. It is a sale, and was missing from every report
    /// for as long as it waited.
    /// </summary>
    [Theory]
    [InlineData(InvoiceQueueStatus.Fiscalized)]
    [InlineData(InvoiceQueueStatus.RequiresReview)]
    public async Task A_sale_waiting_in_the_queue_for_SAP_is_counted(InvoiceQueueStatus queueStatus)
    {
        var reservationId = AddOnlineSale("VAN010-ONL-1", _tuckShopId, 250m, ReservationStatus.Pending);
        QueueForSap(reservationId, "VAN010-ONL-1", queueStatus);

        var detail = await DrillDownAsync(_tuckShopId);
        var sale = Assert.Single(detail.Sales);
        Assert.Equal("Waiting for SAP", sale.Status);
        Assert.Equal(288.75m, sale.Total);

        var summary = await SummaryAsync();
        var tuckShop = summary.Routes.Single().Customers.Single(customer => customer.Code == "TUCK01");
        Assert.Equal(1, tuckShop.SaleCount);
        Assert.Equal(1, tuckShop.LineCount);
        Assert.Equal(288.75m, tuckShop.TotalsByCurrency.Single().Gross);
    }

    /// <summary>A cancelled queue entry is a sale that never happened.</summary>
    [Fact]
    public async Task A_sale_whose_queue_entry_was_cancelled_is_not_counted()
    {
        var reservationId = AddOnlineSale("VAN010-ONL-1", _tuckShopId, 250m, ReservationStatus.Expired);
        QueueForSap(reservationId, "VAN010-ONL-1", InvoiceQueueStatus.Cancelled);

        var detail = await DrillDownAsync(_tuckShopId);

        Assert.Equal(0, detail.SaleCount);
    }

    [Fact]
    public async Task The_route_summary_includes_online_sales()
    {
        AddOnlineSale("VAN010-ONL-1", _tuckShopId, 250m, ReservationStatus.Confirmed);

        var summary = await SummaryAsync();
        var tuckShop = summary.Routes.Single().Customers.Single(customer => customer.Code == "TUCK01");

        Assert.Equal(1, tuckShop.SaleCount);
        Assert.Equal(1, tuckShop.LineCount);
        // Stored before tax, as SAP is given it; reported as paid, like the offline sales beside it.
        Assert.Equal(288.75m, tuckShop.TotalsByCurrency.Single().Gross);
        Assert.Equal(38.75m, tuckShop.TotalsByCurrency.Single().Vat);
    }

    /// <summary>
    /// A reservation holds its money before tax and its quantity twice: as sold, in the unit UoMCode
    /// names, and again in the inventory unit. The drill-down said "Tax inclusive, as paid" over the net
    /// figure and showed 2 cases as 48 beside "CS".
    /// </summary>
    [Fact]
    public async Task An_online_sale_is_shown_as_paid_in_the_unit_it_was_sold_in()
    {
        AddOnlineSale("VAN010-ONL-1", _tuckShopId, 250m, ReservationStatus.Confirmed,
            soldQuantity: 2m, inventoryQuantity: 48m, uomCode: "CS");

        var detail = await DrillDownAsync(_tuckShopId);

        var sale = Assert.Single(detail.Sales);
        Assert.Equal(288.75m, sale.Total);
        Assert.Equal(38.75m, sale.VatAmount);
        Assert.Equal(288.75m, sale.AmountPaid);

        var line = Assert.Single(sale.Lines);
        Assert.Equal(2m, line.Quantity);
        Assert.Equal("CS", line.UoMCode);
        Assert.Equal(144.38m, line.UnitPrice);
        Assert.Equal(288.75m, line.LineTotal);

        var mix = Assert.Single(detail.ProductMix);
        Assert.Equal(2m, mix.Quantity);
    }

    /// <summary>
    /// Where the handset's receipt for an online sale was signed, its total is the figure filed with
    /// ZIMRA and the one the customer paid, so it is the one shown.
    /// </summary>
    [Fact]
    public async Task An_online_sale_with_a_signed_receipt_shows_the_receipt_total()
    {
        AddOnlineSale("VAN010-ONL-1", _tuckShopId, 250m, ReservationStatus.Confirmed);
        _context.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = "VAN010-ONL-1",
            SourceSystem = SaleSourceSystems.VanSalesOnline,
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success,
            CardCode = RouteCode,
            Currency = "USD",
            DocDate = DateTime.UtcNow.Date,
            TotalAmount = 288.74m,
            VatAmount = 38.74m
        });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();

        var detail = await DrillDownAsync(_tuckShopId);

        var sale = Assert.Single(detail.Sales);
        Assert.Equal(288.74m, sale.Total);
        Assert.Equal(38.74m, sale.VatAmount);
    }

    [Fact]
    public async Task The_route_product_mix_reports_online_lines_as_paid_in_the_unit_sold()
    {
        AddOnlineSale("VAN010-ONL-1", _tuckShopId, 250m, ReservationStatus.Confirmed,
            soldQuantity: 2m, inventoryQuantity: 48m, uomCode: "CS");

        var result = await new GetRouteCustomerProductMixHandler(_context).Handle(
            new GetRouteCustomerProductMixQuery(RouteCode, null, null, null, 0),
            CancellationToken.None);

        Assert.False(result.IsError);
        var item = Assert.Single(result.Value.Items);
        Assert.Equal(2m, item.Quantity);
        Assert.Equal(288.75m, item.TotalsByCurrency.Single().Gross);
    }

    // --- Product mix across a route ---

    [Fact]
    public async Task The_product_mix_counts_how_many_customers_bought_each_item()
    {
        await IngestAsync(
            BuildUpload("VAN010-INV-1", "TUCK01"),
            BuildUpload("VAN010-INV-2", "CORNER1", receiptGlobalNo: 502));

        var result = await new GetRouteCustomerProductMixHandler(_context).Handle(
            new GetRouteCustomerProductMixQuery(RouteCode, null, null, null, 0),
            CancellationToken.None);

        Assert.False(result.IsError);
        var item = Assert.Single(result.Value.Items);
        Assert.Equal("CHE011", item.ItemCode);
        Assert.Equal(2, item.CustomerCount);
        Assert.Equal(4m, item.Quantity);
    }

    // --- Fixtures ---

    private async Task<VanSalesOfflineSaleBatchResponse> IngestAsync(params VanSalesOfflineSaleRequest[] sales)
    {
        var result = await new IngestVanSalesOfflineSalesHandler(
                _context,
                new NoOpAuditService(),
                Options.Create(new FiscalisationSettings()),
                NullLogger<IngestVanSalesOfflineSalesHandler>.Instance)
            .Handle(
                new IngestVanSalesOfflineSalesCommand(
                    new VanSalesOfflineSaleBatchRequest { Sales = [.. sales] }, VanUser),
                CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        _context.ChangeTracker.Clear();
        return result.Value;
    }

    private async Task<RouteCustomerSalesDetailDto> DrillDownAsync(int routeCustomerId, DateTime? from = null, DateTime? to = null)
    {
        var result = await new GetRouteCustomerSalesHandler(_context).Handle(
            new GetRouteCustomerSalesQuery(routeCustomerId, from, to),
            CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private async Task<RouteCustomerSalesSummaryDto> SummaryAsync(
        int? dormantDays = null,
        DateTime? from = null,
        DateTime? to = null,
        int monthsOfHistory = 0)
    {
        var result = await new GetRouteCustomerSalesSummaryHandler(_context).Handle(
            new GetRouteCustomerSalesSummaryQuery(RouteCode, from, to, dormantDays, true, MonthsOfHistory: monthsOfHistory),
            CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    /// <summary>
    /// A van sale made online: it posts to SAP immediately and the confirmed reservation is all that is
    /// left locally. CardCode is the van's business partner here too — the shop is only in the route
    /// customer columns.
    /// </summary>
    private string AddOnlineSale(
        string reference,
        int routeCustomerId,
        decimal total,
        string status,
        DateTime? createdAt = null,
        decimal soldQuantity = 5m,
        decimal? inventoryQuantity = null,
        string? uomCode = null)
    {
        var customer = _context.RouteCustomers.AsNoTracking().Single(entity => entity.Id == routeCustomerId);
        var soldAt = createdAt ?? DateTime.UtcNow.AddDays(-1);
        var reservationId = Guid.NewGuid().ToString();

        _context.StockReservations.Add(new StockReservationEntity
        {
            ReservationId = reservationId,
            ExternalReferenceId = reference,
            SourceSystem = "KefalosVanSales",
            DocumentType = ReservationDocumentType.Invoice,
            CardCode = RouteCode,
            RouteCustomerId = customer.Id,
            RouteCustomerCode = customer.Code,
            RouteCustomerName = customer.Name,
            Currency = "USD",
            TotalValue = total,
            Status = status,
            CreatedAt = soldAt,
            ExpiresAt = soldAt.AddHours(1),
            ConfirmedAt = status == ReservationStatus.Confirmed ? soldAt : null,
            SAPDocEntry = status == ReservationStatus.Confirmed ? 9001 : null,
            SAPDocNum = status == ReservationStatus.Confirmed ? 40128 : null,
            Lines =
            [
                new StockReservationLineEntity
                {
                    LineNum = 0,
                    ItemCode = "CHE011",
                    ItemDescription = "Cheddar 1kg",
                    ReservedQuantity = inventoryQuantity ?? soldQuantity,
                    OriginalQuantity = soldQuantity,
                    UoMCode = uomCode,
                    WarehouseCode = RouteCode,
                    UnitPrice = total / soldQuantity,
                    LineTotal = total
                }
            ]
        });

        _context.SaveChanges();
        _context.ChangeTracker.Clear();
        return reservationId;
    }

    /// <summary>The invoice queue holding a sale SAP was down for, as the handset's queued fallback leaves it.</summary>
    private void QueueForSap(string reservationId, string reference, InvoiceQueueStatus status)
    {
        _context.InvoiceQueue.Add(new InvoiceQueueEntity
        {
            ReservationId = reservationId,
            ExternalReference = reference,
            CustomerCode = RouteCode,
            InvoicePayload = "{}",
            SourceSystem = "KefalosVanSales",
            Status = status
        });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    private static VanSalesOfflineSaleRequest BuildUpload(
        string reference,
        string customerCode,
        int receiptGlobalNo = 501) => new()
    {
        VanOrder = reference,
        CustomerCode = customerCode,
        CustomerName = null,
        SoldAt = DateTime.UtcNow.Date.AddDays(-1),
        Currency = "USD",
        Total = 100m,
        VatAmount = 13.04m,
        AmountPaid = 100m,
        PaymentMethod = "Cash",
        FiscalDeviceId = "35410",
        FiscalDayNo = 19,
        ReceiptGlobalNo = receiptGlobalNo,
        ReceiptCounter = 4,
        ReceiptDate = DateTime.UtcNow.Date.AddDays(-1).AddHours(11),
        FiscalDayOpenedAt = DateTime.UtcNow.Date.AddDays(-1).AddHours(6),
        DeviceSignatureHash = "aGFzaC1vZi10aGUtcGF5bG9hZA==",
        DeviceSignatureValue = "c2lnbmF0dXJlLW92ZXItdGhlLXBheWxvYWQ=",
        Items =
        [
            new VanSalesOfflineSaleItemRequest
            {
                Code = "CHE011",
                Description = "Cheddar 1kg",
                Quantity = 2m,
                Price = 50m,
                TaxCode = "O8",
                TaxId = 517,
                TaxPercent = 15m
            }
        ]
    };

    /// <summary>
    /// These tests are about what the report reads back, not about the audit trail the ingest writes —
    /// <see cref="VanSalesOfflineIngestTests"/> owns that.
    /// </summary>
    private sealed class NoOpAuditService : IAuditService
    {
        public Task LogAsync(string action, string username, string userRole, string? entityType = null,
            string? entityId = null, string? details = null, string? endpoint = null,
            bool isSuccess = true, string? errorMessage = null) => Task.CompletedTask;

        public Task LogAsync(string action, string? entityType = null, string? entityId = null) => Task.CompletedTask;

        public Task LogAsync(string action, string? entityType, string? entityId, string? details,
            bool isSuccess, string? errorMessage = null) => Task.CompletedTask;
    }
}
