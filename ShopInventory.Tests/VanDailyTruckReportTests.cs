using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.VanSalesReports.Commands.SaveRoute;
using ShopInventory.Features.VanSalesReports.Commands.SaveVanTruckDayEntry;
using ShopInventory.Features.VanSalesReports.Queries;
using ShopInventory.Features.VanSalesReports.Queries.GetRoutes;
using ShopInventory.Features.VanSalesReports.Queries.GetVanDailyTruckReport;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using Xunit;

namespace ShopInventory.Tests;

/// <summary>
/// The daily truck report, and the two things it needed that the system had nowhere to put: the area a
/// round worked, and the office's own figures for a truck's day.
/// </summary>
/// <remarks>
/// The report replaces a workbook the office typed by hand. Reconciled against production for the week
/// of 1 October 2026 the workbook's sales were right and three other things were not: the system read
/// 13.4% under it because online sales are stored before tax, and fuel, account sales and targets were
/// in the workbook and nowhere else. Every odometer reading is kilometres.
/// </remarks>
public sealed class VanDailyTruckReportTests : IDisposable
{
    private static readonly Guid Rep = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Mate = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Loose = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private const string VanAccount = "VAN009";

    // Thursday 1 October 2026 to Wednesday 7 October: five working days and a weekend.
    private static readonly DateTime Thursday = new(2026, 10, 1);
    private static readonly DateTime Friday = new(2026, 10, 2);
    private static readonly DateTime Saturday = new(2026, 10, 3);
    private static readonly DateTime Monday = new(2026, 10, 5);
    private static readonly DateTime Wednesday = new(2026, 10, 7);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly RouteEntity _west1;
    private readonly RouteEntity _upc1;

    public VanDailyTruckReportTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);

        _context.Database.EnsureCreated();

        _west1 = new RouteEntity
        {
            Code = "WEST1",
            Name = "West 1 Truck",
            Territory = "Harare",
            DailySalesTarget = 2500m
        };
        _upc1 = new RouteEntity { Code = "UPC1", Name = "Upc 1", Territory = "UPC", DailySalesTarget = 3000m };

        _context.Routes.AddRange(_west1, _upc1);
        _context.SaveChanges();

        _context.RouteStops.AddRange(
            Stop(_west1, "Glenorah", DayOfWeek.Thursday, sequence: 2),
            Stop(_west1, "Glen Norah B", DayOfWeek.Thursday, sequence: 1),
            Stop(_west1, "Budiriro", DayOfWeek.Thursday, sequence: 1, alternateSet: 1),
            Stop(_west1, "Glenview", DayOfWeek.Friday, sequence: 1),
            // An upcountry trip keeps a cycle week and no weekday, so no date places it.
            new RouteStopEntity { RouteId = _upc1.Id, Name = "Masvingo", WeekNumber = 1, Sequence = 1 });

        _context.Users.AddRange(
            User(Rep, "west1.one", VanAccount, _west1.Id),
            User(Mate, "west1.two", VanAccount, _west1.Id),
            User(Loose, "no.route", "VAN099", null));

        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    // --- The odometer ---

    [Fact]
    public void Two_readings_are_the_kilometres_between_them()
    {
        Assert.Equal(37, OdometerDistance.Kilometres(332644, 332681));
    }

    [Fact]
    public void A_reading_that_ran_backwards_is_no_distance_at_all()
    {
        Assert.Null(OdometerDistance.Kilometres(332681, 332644));
        Assert.Null(OdometerDistance.Kilometres(332644, null));
    }

    /// <summary>
    /// West 1 was one of three trucks whose readings were once converted from miles. Every reading is
    /// kilometres now, so its 332644 to 332681 is 37 km, not 60.
    /// </summary>
    /// <summary>The office names a truck by the SAP business partner it sells on, so each route carries it.</summary>
    [Fact]
    public async Task Each_truck_carries_the_van_account_its_reps_sell_on()
    {
        var report = await ReportAsync();

        Assert.Equal(VanAccount, report.Trucks.Single(truck => truck.RouteId == _west1.Id).BusinessPartnerCode);
        Assert.Null(report.Trucks.Single(truck => truck.RouteId == _upc1.Id).BusinessPartnerCode);
        Assert.Null(report.Total.BusinessPartnerCode);
    }

    [Fact]
    public async Task Every_reading_is_kilometres_and_nothing_converts()
    {
        AddDay(Rep, Thursday, start: 332644, close: 332681);
        await _context.SaveChangesAsync();

        var day = Day(await ReportAsync(), _west1, Thursday);

        Assert.Equal(332644, day.StartingMileage);
        Assert.Equal(37, day.Kilometres);
    }

    /// <summary>Both reps may read the odometer. Adding their readings would double the trip.</summary>
    [Fact]
    public async Task Two_reps_reading_one_odometer_is_one_trip()
    {
        AddDay(Rep, Thursday, start: 1000, close: 1100);
        AddDay(Mate, Thursday, start: 1000, close: 1090);
        await _context.SaveChangesAsync();

        Assert.Equal(100, Day(await ReportAsync(), _west1, Thursday).Kilometres);
    }

    // --- The area ---

    [Fact]
    public void A_weekday_plan_names_the_standard_stops_in_schedule_order()
    {
        var stops = _context.RouteStops.Where(stop => stop.RouteId == _west1.Id).AsEnumerable().Select(AsPlan).ToList();

        Assert.Equal("Glen Norah B, Glenorah", RouteDayPlan.AreaFor(stops, DayOfWeek.Thursday));
        Assert.Null(RouteDayPlan.AreaFor(stops, DayOfWeek.Monday));
    }

    [Fact]
    public void An_upcountry_trip_has_no_plan_a_date_can_place()
    {
        var stops = _context.RouteStops.Where(stop => stop.RouteId == _upc1.Id).AsEnumerable().Select(AsPlan).ToList();

        Assert.All(
            Enum.GetValues<DayOfWeek>(),
            day => Assert.Null(RouteDayPlan.AreaFor(stops, day)));
    }

    [Fact]
    public async Task The_office_then_the_day_then_the_plan_says_where_a_truck_worked()
    {
        AddDay(Rep, Friday, area: "Glenview and Highfield");
        _context.VanTruckDayEntries.Add(new VanTruckDayEntryEntity
        {
            RouteId = _west1.Id,
            TradingDate = Monday,
            AreaName = "Budiriro"
        });
        await _context.SaveChangesAsync();

        var report = await ReportAsync();

        Assert.Equal(("Glen Norah B, Glenorah", "Plan"), Area(Day(report, _west1, Thursday)));
        Assert.Equal(("Glenview and Highfield", "Day"), Area(Day(report, _west1, Friday)));
        Assert.Equal(("Budiriro", "Office"), Area(Day(report, _west1, Monday)));
    }

    // --- The rows ---

    /// <summary>A truck that reported nothing is the finding. Leaving its days out would hide it.</summary>
    [Fact]
    public async Task A_live_route_owes_a_row_for_every_working_day_and_none_for_a_weekend()
    {
        var report = await ReportAsync();
        var west1 = report.Days.Where(day => day.RouteId == _west1.Id).ToList();

        Assert.Equal(5, report.WorkingDays);
        Assert.Equal(5, west1.Count);
        Assert.DoesNotContain(west1, day => day.TradingDate == Saturday);
        Assert.All(west1, day => Assert.True(day.NotReported));
        Assert.Equal(10, report.Exceptions.NotReported);
    }

    [Fact]
    public async Task A_weekend_the_truck_traded_on_is_listed_and_owes_no_target()
    {
        AddSale(Rep, Saturday, "SHOP1", 100m);
        await _context.SaveChangesAsync();

        var saturday = Day(await ReportAsync(), _west1, Saturday);

        Assert.False(saturday.IsWorkingDay);
        Assert.Null(saturday.DailySalesTarget);
        Assert.False(saturday.BelowTarget);
        Assert.Equal(115.50m, saturday.Sales);
    }

    [Fact]
    public async Task Two_reps_on_one_truck_are_one_row()
    {
        AddDay(Rep, Thursday, planned: 40);
        AddDay(Mate, Thursday, planned: 40);
        AddVisit(Rep, Thursday, "SHOP1");
        AddVisit(Mate, Thursday, "SHOP2");
        AddVisit(Mate, Thursday, "SHOP3");
        AddSale(Rep, Thursday, "SHOP1", 100m, paymentMethod: "Cash");
        AddSale(Mate, Thursday, "SHOP4", 200m, paymentMethod: "Ecocash");
        await _context.SaveChangesAsync();

        var day = Day(await ReportAsync(), _west1, Thursday);

        // 300 before tax is 346.50 with it.
        Assert.Equal(346.50m, day.Sales);
        Assert.Equal(115.50m, day.Cash);
        Assert.Equal(231m, day.Ecocash);
        Assert.Equal(2, day.SalesCount);

        // One list of 40, three shops checked into, two that bought, one of them never checked into.
        Assert.Equal(40, day.PlannedCustomers);
        Assert.Equal(3, day.CustomersVisited);
        Assert.Equal(2, day.ProductiveCalls);
        Assert.Equal(4, day.CallsMade);
        Assert.Equal(0.075, day.CallComplianceRate!.Value, 3);
        Assert.Equal(0.5, day.ProductiveCallRate!.Value, 3);
        Assert.Equal(173.25m, day.AverageOrderValue);
        Assert.True(day.BelowTarget);
    }

    [Fact]
    public async Task A_day_closed_the_next_morning_says_so()
    {
        AddDay(Rep, Thursday, returnedAtUtc: new DateTime(2026, 10, 2, 6, 30, 0, DateTimeKind.Utc));
        await _context.SaveChangesAsync();

        var report = await ReportAsync();

        Assert.True(Day(report, _west1, Thursday).ReturnedLate);
        Assert.Equal(1, report.Exceptions.ReturnedLate);
    }

    [Fact]
    public async Task Distance_with_no_sales_is_picked_out()
    {
        AddDay(Rep, Friday, start: 1000, close: 1200);
        await _context.SaveChangesAsync();

        var report = await ReportAsync();

        Assert.True(Day(report, _west1, Friday).DistanceWithoutSales);
        Assert.Equal(1, report.Exceptions.DistanceWithoutSales);
    }

    [Fact]
    public async Task A_day_left_with_one_odometer_reading_is_picked_out()
    {
        AddDay(Rep, Thursday, start: 1000, close: null);
        await _context.SaveChangesAsync();

        var report = await ReportAsync();

        Assert.True(Day(report, _west1, Thursday).MileageNeedsReview);
        Assert.Equal(1, report.Exceptions.MileageNeedsReview);
    }

    /// <summary>A truck out today has read its odometer once. It has not closed, and that is not a fault.</summary>
    [Fact]
    public async Task A_truck_still_out_today_is_not_asked_for_its_closing_reading()
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;
        AddDay(Rep, today, start: 1000, close: null);
        await _context.SaveChangesAsync();

        var result = await Handler().Handle(new GetVanDailyTruckReportQuery(today, today), CancellationToken.None);

        Assert.False(result.IsError);
        var day = Day(result.Value, _west1, today);
        Assert.False(day.IsComplete);
        Assert.Equal(1000, day.StartingMileage);
        Assert.False(day.MileageNeedsReview);
        Assert.Equal(0, result.Value.Exceptions.MileageNeedsReview);
    }

    /// <summary>The rows are routes. Takings by a login on no route are in none of them, and are stated.</summary>
    [Fact]
    public async Task Takings_by_a_login_on_no_route_are_stated_not_dropped()
    {
        AddSale(Loose, Thursday, "ELSEWHERE", 100m);
        await _context.SaveChangesAsync();

        var report = await ReportAsync();

        Assert.Equal(115.50m, report.SalesOutsideRoutes);
        Assert.Equal(0m, report.Total.Sales);
    }

    /// <summary>
    /// Takings in another currency are in none of the dollar figures. The day carries them with the
    /// currency they are in, so the page can show them beside the dollars rather than a bare number.
    /// </summary>
    [Fact]
    public async Task Takings_in_another_currency_are_kept_apart_and_say_what_they_are_in()
    {
        AddSale(Rep, Thursday, "SHOP1", 100m);
        AddSale(Rep, Thursday, "SHOP2", 1000m, currency: "ZWG");
        await _context.SaveChangesAsync();

        var report = await ReportAsync();
        var day = Day(report, _west1, Thursday);

        Assert.Equal(115.50m, day.Sales);
        Assert.Equal(1, day.SalesCount);
        Assert.Equal(1155.00m, day.OtherCurrencySales);
        Assert.Equal("ZWG", day.OtherCurrencyCodes);
        Assert.Null(Day(report, _west1, Friday).OtherCurrencyCodes);
    }

    /// <summary>
    /// The management report counts before VAT. A sale is taken back by its own VAT, and so is every figure
    /// built from it; a target and account sales, typed with VAT as one figure, at the standard rate; and
    /// the cash declared at End Day, which has its VAT in it, is not given at all. Nothing else moves.
    /// </summary>
    [Fact]
    public async Task Before_vat_every_amount_is_without_it()
    {
        AddDay(Rep, Thursday, declaredCash: 115.50m);
        AddSale(Rep, Thursday, "SHOP1", 100m);
        AddSale(Rep, Thursday, "SHOP2", 1000m, currency: "ZWG");
        AddSale(Rep, Friday, "SHOP3", 40m, paymentMethod: "Ecocash");
        AddSale(Loose, Thursday, "ELSEWHERE", 100m);
        _context.VanTruckDayEntries.Add(new VanTruckDayEntryEntity { RouteId = _west1.Id, TradingDate = Monday, AccountSales = 388m });
        await _context.SaveChangesAsync();

        var withVat = await ReportAsync();
        var report = await ReportAsync(beforeVat: true);

        Assert.False(withVat.AmountsBeforeVat);
        Assert.Null(withVat.TargetVatRate);
        Assert.True(report.AmountsBeforeVat);
        Assert.Equal(0.155m, report.TargetVatRate);

        var thursday = Day(report, _west1, Thursday);
        Assert.Equal((100m, 100m, 1000m), (thursday.Sales, thursday.Cash, thursday.OtherCurrencySales));
        Assert.Equal(115.50m, Day(withVat, _west1, Thursday).Sales);

        // 2,500 a day with VAT is 2,164.50 before it.
        Assert.Equal(2164.50m, thursday.DailySalesTarget);
        Assert.Null(thursday.DeclaredTotal);
        Assert.Equal(115.50m, Day(withVat, _west1, Thursday).DeclaredTotal);

        Assert.Equal(40m, Day(report, _west1, Friday).Ecocash);
        Assert.Equal(335.93m, Day(report, _west1, Monday).AccountSales);
        Assert.Equal(100m, report.SalesOutsideRoutes);
        Assert.Equal(100m, report.SalesOutsideRoutesByTender.Cash);

        var west1 = report.Trucks.Single(truck => truck.RouteId == _west1.Id);
        Assert.Equal((140m, 40m, 335.93m), (west1.Sales, west1.Ecocash, west1.AccountSales));
        Assert.Equal((2164.50m, 10822.51m), (west1.DailySalesTarget, west1.PeriodTarget));
        Assert.Equal(10682.51m, west1.BalanceToTarget);

        // The fleet's target is its live trucks' before VAT, added up: 10,822.51 and 12,987.01.
        Assert.Equal(23809.52m, report.Total.PeriodTarget);
        Assert.Equal(140m, report.Total.Sales);

        Assert.Equal(
            withVat.Days.Select(day => (day.RouteId, day.TradingDate, day.SalesCount, day.HasActivity, day.NotReported)),
            report.Days.Select(day => (day.RouteId, day.TradingDate, day.SalesCount, day.HasActivity, day.NotReported)));
    }

    // --- The period ---

    [Fact]
    public async Task A_periods_target_is_the_daily_target_times_its_working_days()
    {
        AddSale(Rep, Thursday, "SHOP1", 1000m);
        _context.VanTruckDayEntries.Add(new VanTruckDayEntryEntity
        {
            RouteId = _west1.Id,
            TradingDate = Monday,
            FuelLitres = 50m,
            AccountSales = 388m
        });
        AddDay(Rep, Monday, start: 1000, close: 1100);
        await _context.SaveChangesAsync();

        var report = await ReportAsync();
        var west1 = report.Trucks.Single(truck => truck.RouteId == _west1.Id);

        Assert.Equal(12500m, west1.PeriodTarget);
        Assert.Equal(1155m, west1.Sales);
        Assert.Equal(11345m, west1.BalanceToTarget);
        Assert.Equal(0.0924, west1.TargetAchieved!.Value, 4);
        Assert.Equal(388m, west1.AccountSales);
        Assert.Equal(2, west1.DaysReported);

        // 100 km on 50 litres.
        Assert.Equal(100, west1.Kilometres);
        Assert.Equal(2m, west1.KilometresPerLitre);

        // The fleet's target is every live route's: 2,500 and 3,000 a day over five days.
        Assert.Equal(27500m, report.Total.PeriodTarget);
        Assert.Equal(1155m, report.Total.Sales);
    }

    [Fact]
    public async Task A_period_that_ends_before_it_starts_is_refused()
    {
        var result = await Handler().Handle(
            new GetVanDailyTruckReportQuery(Wednesday, Thursday), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("VanTruckDays.InvalidRange", result.FirstError.Code);
    }

    [Fact]
    public async Task A_period_longer_than_a_quarter_is_refused()
    {
        var result = await Handler().Handle(
            new GetVanDailyTruckReportQuery(Thursday, Thursday.AddDays(GetVanDailyTruckReportHandler.MaximumDays)),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("VanTruckDays.RangeTooWide", result.FirstError.Code);
    }

    // --- The office's entry ---

    [Fact]
    public async Task The_office_enters_a_day_once_and_corrects_it_in_place()
    {
        var first = await SaveEntryAsync(Thursday, area: " Glenorah ", fuel: 30m, account: 388m);
        var second = await SaveEntryAsync(Thursday, area: "Glenorah", fuel: 35m, account: 388m);

        Assert.False(first.IsError);
        Assert.Equal("Glenorah", first.Value.AreaName);
        Assert.Equal(35m, second.Value.FuelLitres);
        Assert.Equal(35m, Assert.Single(_context.VanTruckDayEntries.AsNoTracking().ToList()).FuelLitres);
    }

    [Fact]
    public async Task Saving_a_day_blank_removes_its_entry()
    {
        await SaveEntryAsync(Thursday, fuel: 30m);

        var cleared = await SaveEntryAsync(Thursday);

        Assert.False(cleared.Value.HasEntry);
        Assert.Empty(_context.VanTruckDayEntries.AsNoTracking().ToList());
    }

    [Theory]
    [InlineData(-1.0, null, "VanTruckDays.FuelOutOfRange")]
    [InlineData(2001.0, null, "VanTruckDays.FuelOutOfRange")]
    [InlineData(null, -0.01, "VanTruckDays.AccountSalesNegative")]
    public async Task A_figure_that_cannot_be_right_is_refused(double? fuel, double? account, string code)
    {
        var result = await SaveEntryAsync(Thursday, fuel: (decimal?)fuel, account: (decimal?)account);

        Assert.True(result.IsError);
        Assert.Equal(code, result.FirstError.Code);
    }

    [Fact]
    public async Task A_day_that_has_not_happened_is_refused()
    {
        var tomorrow = AuditService.ToCAT(DateTime.UtcNow).Date.AddDays(1);

        var result = await SaveEntryAsync(tomorrow, fuel: 30m);

        Assert.Equal("VanTruckDays.DayInFuture", result.FirstError.Code);
    }

    [Fact]
    public async Task A_route_that_is_gone_is_refused()
    {
        var result = await new SaveVanTruckDayEntryHandler(
                _context, new NoOpAuditService(), NullLogger<SaveVanTruckDayEntryHandler>.Instance)
            .Handle(new SaveVanTruckDayEntryCommand(9999, Thursday, null, 30m, null, null, null), CancellationToken.None);

        Assert.Equal("VanTruckDays.RouteNotFound", result.FirstError.Code);
    }

    // --- The route ---

    [Fact]
    public async Task A_route_keeps_its_target()
    {
        var saved = await SaveRouteAsync(_upc1, dailySalesTarget: 3200m);

        Assert.False(saved.IsError);
        Assert.Equal(3200m, saved.Value.DailySalesTarget);

        var listed = (await new GetRoutesHandler(_context).Handle(new GetRoutesQuery(), CancellationToken.None)).Value;
        Assert.Equal(3200m, listed.Single(route => route.Id == _upc1.Id).DailySalesTarget);
    }

    [Fact]
    public async Task A_target_of_nothing_is_no_target()
    {
        var saved = await SaveRouteAsync(_west1, dailySalesTarget: 0m);

        Assert.Null(saved.Value.DailySalesTarget);
    }

    [Fact]
    public async Task A_negative_target_is_refused()
    {
        var result = await SaveRouteAsync(_west1, dailySalesTarget: -1m);

        Assert.True(result.IsError);
        Assert.Equal("Routes.DailySalesTargetNegative", result.FirstError.Code);
    }

    // --- Gross profit ---

    /// <summary>
    /// A truck-day carries SAP's booked profit on its posted dollar sales, and says when only some of
    /// them are in SAP; the truck's period and the fleet add those days up.
    /// </summary>
    [Fact]
    public async Task A_truck_day_carries_the_profit_of_its_posted_sales()
    {
        AddDay(Rep, Thursday);
        AddSale(Rep, Thursday, "Glenorah", 20m, sapDocEntry: 901);
        AddSale(Rep, Thursday, "Glen Norah B", 30m);
        await _context.SaveChangesAsync();

        var costs = new FixedCosts([new ShopInventory.Common.Sales.SaleInvoiceLineCost(901, "CHE011", "VAN009", 1m, 20m, 5m)]);
        var result = await new GetVanDailyTruckReportHandler(_context, Options.Create(new TaxSettings()), costs)
            .Handle(new GetVanDailyTruckReportQuery(Thursday, Wednesday), CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.True(result.Value.Margin!.Available);

        var day = Day(result.Value, _west1, Thursday);
        Assert.Equal((5m, 20m, 1, 2, 25.0m), (day.GrossProfit, day.CostedNetAmount, day.CostedSalesCount, day.SalesCount, day.MarginPercent));
        Assert.Null(Day(result.Value, _west1, Friday).GrossProfit);

        Assert.Equal(5m, result.Value.Trucks.Single(truck => truck.RouteId == _west1.Id).GrossProfit);
        Assert.Equal((5m, 1), (result.Value.Total.GrossProfit, result.Value.Total.CostedSalesCount));

        // Opt-in, for driving the real page with this result: GP_FIXTURE_DIR names a folder to write it to.
        if (Environment.GetEnvironmentVariable("GP_FIXTURE_DIR") is { Length: > 0 } fixtureDir)
        {
            await File.WriteAllTextAsync(Path.Combine(fixtureDir, "truck-report.json"),
                System.Text.Json.JsonSerializer.Serialize(result.Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        }
    }

    private sealed class FixedCosts(List<ShopInventory.Common.Sales.SaleInvoiceLineCost> lines)
        : ShopInventory.Common.Sales.ISaleInvoiceCostReader
    {
        public Task<IReadOnlyList<ShopInventory.Common.Sales.SaleInvoiceLineCost>> ReadAsync(
            IReadOnlyCollection<string> warehouseCodes, IReadOnlyCollection<int> docEntries, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ShopInventory.Common.Sales.SaleInvoiceLineCost>>(
                lines.Where(line => docEntries.Contains(line.DocEntry)).ToList());
    }

    // --- Helpers ---

    // --- New customers ---

    /// <summary>
    /// The daily report's Raw Data names the customers each day's count counts, so the list and the count
    /// must credit a customer to the same truck and day, and leave out the same ones.
    /// </summary>
    [Fact]
    public async Task Each_new_customer_is_named_on_the_truck_and_day_its_count_is_on()
    {
        var rep = await _context.Users.SingleAsync(user => user.Id == Rep);
        rep.FirstName = "Tendai";
        rep.LastName = "Moyo";

        _context.RouteCustomers.AddRange(
            NewShop("C-102", "Chipo", Mate, Thursday.AddHours(11), surname: "Dube"),
            // 07:15 CAT, added before the one above though listed after it in the table.
            NewShop("C-101", "Mai Rudo Tuck Shop", Rep, Thursday.AddHours(5).AddMinutes(15)),
            // A login on no route has no truck to count it on, so it is in neither.
            NewShop("C-900", "Loose Shop", Loose, Friday.AddHours(9)));
        await _context.SaveChangesAsync();

        var report = await ReportAsync();

        Assert.Equal(2, Day(report, _west1, Thursday).NewCustomers);
        Assert.Equal(0, Day(report, _west1, Friday).NewCustomers);
        Assert.Collection(
            report.NewCustomers,
            first =>
            {
                Assert.Equal((_west1.Id, "WEST1", "West 1 Truck", Thursday), (first.RouteId, first.RouteCode, first.RouteName, first.TradingDate));
                Assert.Equal(("C-101", "Mai Rudo Tuck Shop", "Tendai Moyo"), (first.Code, first.Name, first.AddedBy));
                Assert.Equal(Thursday.AddHours(7).AddMinutes(15), first.AddedAt);
            },
            // A person's surname follows their name; a rep with no full name is named by their login.
            second => Assert.Equal(("C-102", "Chipo Dube", "west1.two"), (second.Code, second.Name, second.AddedBy)));
    }

    /// <summary>
    /// The daily report shows customers visited and new customers side by side, and management asked that no
    /// customer be in both: a new shop the truck also checked into is counted, so the report can take it off.
    /// </summary>
    [Fact]
    public async Task A_new_customer_the_truck_also_checked_into_is_counted_so_it_can_be_kept_out_of_visited()
    {
        _context.RouteCustomers.AddRange(
            NewShop("C-101", "Mai Rudo Tuck Shop", Rep, Thursday.AddHours(5)),
            NewShop("C-102", "Chipo", Mate, Thursday.AddHours(6)));
        AddVisit(Rep, Thursday, "C-001");
        // Checked into by the other rep on the truck, in another case: still the same shop on the same truck.
        AddVisit(Mate, Thursday, "c-101");
        await _context.SaveChangesAsync();

        var thursday = Day(await ReportAsync(), _west1, Thursday);

        Assert.Equal((2, 2, 1), (thursday.CustomersVisited, thursday.NewCustomers, thursday.NewCustomersVisited));
    }

    /// <summary>
    /// Management's rule: a customer signed up today was not a planned call and its first sale is the sign-up,
    /// so it is in neither the CCR nor the PCR that day, checked into, sold to, or both. Visited still sees it.
    /// </summary>
    [Fact]
    public async Task A_customer_added_today_is_in_neither_rate_that_day()
    {
        _context.RouteCustomers.Add(NewShop("C-101", "Mai Rudo Tuck Shop", Rep, Thursday.AddHours(5)));
        AddDay(Rep, Thursday, planned: 40);
        AddVisit(Rep, Thursday, "C-001");
        AddVisit(Mate, Thursday, "c-101");
        AddSale(Rep, Thursday, "C-101", 100m);
        await _context.SaveChangesAsync();

        var thursday = Day(await ReportAsync(), _west1, Thursday);

        Assert.Equal((2, 1), (thursday.CustomersVisited, thursday.NewCustomersVisited));
        // C-001 alone: one call made, none bought; one planned call made of 40 on the list.
        Assert.Equal((0, 1), (thursday.ProductiveCalls, thursday.CallsMade));
        Assert.Equal((40, 1), (thursday.PlannedCustomers, thursday.PlannedCallsMade));
    }

    /// <summary>
    /// From the day after, it is an ordinary customer: the next round in the area it was first called in holds
    /// it, and calling on it counts towards both rates.
    /// </summary>
    [Fact]
    public async Task A_customer_added_today_is_on_its_next_round_and_counts_in_both_rates()
    {
        var nextThursday = Thursday.AddDays(7);

        _context.RouteCustomers.Add(NewShop("C-101", "Mai Rudo Tuck Shop", Rep, Thursday.AddHours(5)));
        AddDay(Rep, Thursday);
        AddVisit(Rep, Thursday, "C-001");
        AddVisit(Rep, Thursday, "C-101");
        AddDay(Rep, nextThursday);
        AddVisit(Rep, nextThursday, "C-101");
        AddSale(Rep, nextThursday, "C-101", 100m);
        await _context.SaveChangesAsync();

        var day = Day(await ReportAsync(to: nextThursday), _west1, nextThursday);

        Assert.Equal("Round", day.PlanBasis);
        Assert.Equal((2, 1), (day.PlannedCustomers, day.PlannedCallsMade));
        Assert.Equal((1, 1), (day.ProductiveCalls, day.CallsMade));
        Assert.Equal(0, day.NewCustomers);
    }

    /// <summary>
    /// A shop the office scheduled for today's weekday is on today's round, unless a rep added it today: then
    /// it is a sign-up, not a planned call missed.
    /// </summary>
    [Fact]
    public async Task A_customer_added_today_is_off_the_round_its_visit_day_put_it_on()
    {
        var added = NewShop("C-101", "Mai Rudo Tuck Shop", Rep, Thursday.AddHours(5));
        var scheduled = new RouteCustomerEntity { AssignedBusinessPartnerCode = VanAccount, Code = "C-001", Name = "Old" };
        _context.RouteCustomers.AddRange(added, scheduled);
        await _context.SaveChangesAsync();

        _context.RouteCustomerVisitDays.AddRange(
            new RouteCustomerVisitDayEntity { RouteCustomerId = added.Id, DayOfWeek = DayOfWeek.Thursday },
            new RouteCustomerVisitDayEntity { RouteCustomerId = scheduled.Id, DayOfWeek = DayOfWeek.Thursday });
        AddDay(Rep, Thursday);
        AddVisit(Rep, Thursday, "C-001");
        await _context.SaveChangesAsync();

        var thursday = Day(await ReportAsync(), _west1, Thursday);

        Assert.Equal("Round", thursday.PlanBasis);
        Assert.Equal((1, 1), (thursday.PlannedCustomers, thursday.PlannedCallsMade));
    }

    /// <summary>"Where do I see the total number of customers for that route": every active one on the truck's van account.</summary>
    [Fact]
    public async Task Each_truck_carries_how_many_active_customers_its_list_holds()
    {
        _context.RouteCustomers.AddRange(
            new RouteCustomerEntity { AssignedBusinessPartnerCode = VanAccount, Code = "C-001", Name = "One" },
            new RouteCustomerEntity { AssignedBusinessPartnerCode = $" {VanAccount.ToLowerInvariant()} ", Code = "C-002", Name = "Two" },
            new RouteCustomerEntity { AssignedBusinessPartnerCode = VanAccount, Code = "C-003", Name = "Gone", IsActive = false },
            new RouteCustomerEntity { AssignedBusinessPartnerCode = "VAN099", Code = "C-900", Name = "Another truck's" });
        await _context.SaveChangesAsync();

        var report = await ReportAsync();

        Assert.Equal(2, report.Trucks.Single(truck => truck.RouteId == _west1.Id).CustomerCount);
        Assert.Null(report.Trucks.Single(truck => truck.RouteId == _upc1.Id).CustomerCount); // no van account
        Assert.Equal(2, report.Total.CustomerCount);
    }

    private static RouteCustomerEntity NewShop(string code, string name, Guid addedBy, DateTime addedAtUtc, string? surname = null) => new()
    {
        AssignedBusinessPartnerCode = VanAccount,
        Code = code,
        Name = name,
        Surname = surname,
        CreatedByUserId = addedBy,
        CreatedAt = DateTime.SpecifyKind(addedAtUtc, DateTimeKind.Utc)
    };

    private GetVanDailyTruckReportHandler Handler() => new(_context, Options.Create(new TaxSettings()));

    private async Task<VanDailyTruckReportResult> ReportAsync(bool beforeVat = false, DateTime? to = null)
    {
        var result = await Handler().Handle(
            new GetVanDailyTruckReportQuery(Thursday, to ?? Wednesday, beforeVat), CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private static VanDailyTruckDayDto Day(VanDailyTruckReportResult report, RouteEntity route, DateTime day) =>
        report.Days.Single(row => row.RouteId == route.Id && row.TradingDate == day);

    private static (string?, string?) Area(VanDailyTruckDayDto day) => (day.AreaName, day.AreaSource);

    private static RouteDayPlan.Stop AsPlan(RouteStopEntity stop) =>
        new(stop.RouteId, stop.Name, stop.DayOfWeek, stop.WeekNumber, stop.AlternateSet, stop.Sequence);

    private Task<ErrorOr.ErrorOr<VanTruckDayEntryDto>> SaveEntryAsync(
        DateTime day,
        string? area = null,
        decimal? fuel = null,
        decimal? account = null) =>
        new SaveVanTruckDayEntryHandler(_context, new NoOpAuditService(), NullLogger<SaveVanTruckDayEntryHandler>.Instance)
            .Handle(new SaveVanTruckDayEntryCommand(_west1.Id, day, area, fuel, account, null, Rep), CancellationToken.None);

    private Task<ErrorOr.ErrorOr<RouteDto>> SaveRouteAsync(RouteEntity route, decimal? dailySalesTarget) =>
        new SaveRouteHandler(_context, new NoOpAuditService(), NullLogger<SaveRouteHandler>.Instance)
            .Handle(
                new SaveRouteCommand(
                    route.Id, route.Code, route.Name, route.Territory, null, null, null, null, true, Rep,
                    dailySalesTarget),
                CancellationToken.None);

    private static RouteStopEntity Stop(RouteEntity route, string name, DayOfWeek day, int sequence, int alternateSet = 0) =>
        new() { RouteId = route.Id, Name = name, DayOfWeek = day, Sequence = sequence, AlternateSet = alternateSet };

    private static User User(Guid id, string username, string account, int? routeId) => new()
    {
        Id = id,
        Username = username,
        Email = $"{username}@example.com",
        PasswordHash = "x",
        Role = "Sales",
        IsActive = true,
        AssignedBusinessPartnerCode = account,
        RouteId = routeId
    };

    private void AddDay(
        Guid rep,
        DateTime day,
        int? start = null,
        int? close = null,
        int planned = 0,
        string? area = null,
        DateTime? returnedAtUtc = null,
        decimal? declaredCash = null)
    {
        _context.VanRouteDays.Add(new VanRouteDayEntity
        {
            DeclaredCash = declaredCash,
            UserId = rep,
            Username = "rep",
            TradingDate = day,
            RouteId = _west1.Id,
            RouteCode = _west1.Code,
            RouteName = _west1.Name,
            DepartedAt = DateTime.SpecifyKind(day.AddHours(5).AddMinutes(30), DateTimeKind.Utc),
            ReturnedAt = returnedAtUtc ?? (close.HasValue ? DateTime.SpecifyKind(day.AddHours(13), DateTimeKind.Utc) : null),
            StartingMileage = start,
            ClosingMileage = close,
            PlannedCustomerCount = planned,
            AreaName = area
        });
    }

    private void AddVisit(Guid rep, DateTime day, string shop)
    {
        _context.TimesheetEntries.Add(new TimesheetEntryEntity
        {
            UserId = rep,
            Username = "rep",
            Channel = TimesheetChannel.VanSales,
            CustomerCode = shop,
            CustomerName = shop,
            CheckInTime = DateTime.SpecifyKind(day.AddHours(7), DateTimeKind.Utc),
            // Checked out again: a rep has one open call at a time, and the table says so.
            CheckOutTime = DateTime.SpecifyKind(day.AddHours(7).AddMinutes(10), DateTimeKind.Utc)
        });
    }

    /// <summary>An online sale as it is stored: before tax, on a reservation.</summary>
    private void AddSale(Guid rep, DateTime day, string shop, decimal net, string? paymentMethod = "Cash", int? sapDocEntry = null, string currency = "USD")
    {
        var at = DateTime.SpecifyKind(day.AddHours(8), DateTimeKind.Utc);

        _context.StockReservations.Add(new StockReservationEntity
        {
            ReservationId = Guid.NewGuid().ToString(),
            ExternalReferenceId = Guid.NewGuid().ToString(),
            SourceSystem = "KefalosVanSales",
            DocumentType = ReservationDocumentType.Invoice,
            CardCode = VanAccount,
            CardName = "Van 009",
            RouteCustomerCode = shop,
            RouteCustomerName = shop,
            TotalValue = net,
            Currency = currency,
            PaymentMethod = paymentMethod,
            Status = ReservationStatus.Confirmed,
            CreatedAt = at,
            ExpiresAt = at.AddHours(1),
            ConfirmedAt = at,
            SAPDocEntry = sapDocEntry,
            CreatedBy = rep.ToString(),
            Lines =
            [
                new StockReservationLineEntity
                {
                    LineNum = 0,
                    ItemCode = "CHE011",
                    ItemDescription = "Cheddar 1kg",
                    OriginalQuantity = 1m,
                    ReservedQuantity = 1m,
                    UoMCode = "EA",
                    WarehouseCode = "VAN009",
                    UnitPrice = net,
                    LineTotal = net
                }
            ]
        });
    }

    /// <summary>The audit trail is not what these tests are about, and it must not fail them.</summary>
    private sealed class NoOpAuditService : IAuditService
    {
        public Task LogAsync(string action, string username, string userRole,
            string? entityType = null, string? entityId = null, string? details = null,
            string? endpoint = null, bool isSuccess = true, string? errorMessage = null) =>
            Task.CompletedTask;

        public Task LogAsync(string action, string? entityType = null, string? entityId = null) =>
            Task.CompletedTask;

        public Task LogAsync(string action, string? entityType, string? entityId, string? details,
            bool isSuccess, string? errorMessage = null) =>
            Task.CompletedTask;
    }
}
