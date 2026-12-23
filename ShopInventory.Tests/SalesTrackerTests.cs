using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using ErrorOr;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.SalesTracker;
using ShopInventory.Features.SalesTracker.Commands.SaveCounterMonthTargets;
using ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;
using ShopInventory.Features.SalesTracker.Commands.UpdateSalesTrackerEmailSchedule;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTrackerEmailSchedule;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The shop and vending sales tracker: December 2026's targets as management's sheet states them, each
/// outlet's day and running total, vendor productivity, the Shamiso flavours, and the two emails.
/// </summary>
public sealed class SalesTrackerTests : IDisposable
{
    private static readonly DateTime December = new(2026, 12, 1);

    // Tuesday 8 December 2026; the 6th is a Sunday.
    private static readonly DateTime Tuesday = new(2026, 12, 8);

    // Wednesday 9 December 2026, 07:45 CAT.
    private static readonly DateTimeOffset WednesdayMorning = new(2026, 12, 9, 5, 45, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly ManualClock _clock = new();
    private readonly RecordingEmail _email = new();
    private int _reference;

    public SalesTrackerTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _clock.Advance(WednesdayMorning - _clock.GetUtcNow());
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ── The calendar ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_26_day_outlet_in_December_2026_trades_Monday_to_Saturday_without_Christmas_Day()
    {
        var days = SalesTrackerCalendar.TradingDays(December, 26);

        Assert.Equal(26, days.Count);
        Assert.DoesNotContain(days, day => day.DayOfWeek == DayOfWeek.Sunday);
        Assert.DoesNotContain(new DateTime(2026, 12, 25), days);
        Assert.Contains(new DateTime(2026, 12, 26), days);
        Assert.Equal(31, SalesTrackerCalendar.TradingDays(December, 31).Count);
    }

    // ── Management's sheet ─────────────────────────────────────────────────────────────────

    [Fact]
    public void The_targets_read_back_as_management_states_them()
    {
        var tracker = SalesTrackerBuilder.Build(Tuesday, Facts(), DateTime.UtcNow);

        Assert.Equal(
            [("KEFSHOP", 58.72m, 4825.55m), ("CORMACH2", 20.05m, 1381.76m), ("KEFGRS", 16.16m, 1328.40m), ("KEFBYS", 5.07m, 416.84m)],
            tracker.Shops.Select(outlet => (outlet.Code, outlet.ContributionPercent!.Value, outlet.DailyTarget!.Value)));
        Assert.Equal(
            [("COR008", 41.32m, 3309.68m), ("COR006", 31.08m, 2489.47m), ("MAC006", 27.61m, 2211.33m)],
            tracker.Vending.Select(outlet => (outlet.Code, outlet.ContributionPercent!.Value, outlet.DailyTarget!.Value)));

        Assert.Equal(213_675.00m, tracker.ShopsTotal.TargetInclVat);
        Assert.Equal(185_000.00m, tracker.ShopsTotal.TargetExclVat);
        Assert.Equal(6_892.74m, tracker.ShopsTotal.DailyTarget);
        Assert.Equal(248_325.00m, tracker.VendingTotal.TargetInclVat);
        Assert.Equal(8_010.48m, tracker.VendingTotal.DailyTarget);
        Assert.Equal(462_000.00m, tracker.GrandTotal.TargetInclVat);
        Assert.Equal(400_000.00m, tracker.GrandTotal.TargetExclVat);
        Assert.Equal(14_903.23m, tracker.GrandTotal.DailyTarget);
        Assert.Equal(46.25m, tracker.ShopsTotal.ContributionPercent);
        Assert.Equal(53.75m, tracker.VendingTotal.ContributionPercent);
    }

    [Fact]
    public void A_26_day_shop_owes_nothing_on_a_Sunday_and_its_whole_target_by_the_month_end()
    {
        var factory = SalesTrackerBuilder.Build(new DateTime(2026, 12, 31), Facts(), DateTime.UtcNow).Shops[0];

        var sunday = factory.Days.Single(day => day.Date == new DateTime(2026, 12, 6));
        Assert.False(sunday.IsTradingDay);
        Assert.Equal(0m, sunday.Target);
        Assert.Equal(0m, factory.Days.Single(day => day.Date == new DateTime(2026, 12, 25)).Target);
        Assert.Equal(4825.55m, factory.Days[0].Target);
        Assert.Equal(125_464.21m, factory.Days[^1].CumulativeTarget);
        Assert.Equal(125_464.21m, factory.Days.Sum(day => day.Target));
        Assert.Equal(26, factory.TradingDaysInMonth);
    }

    [Fact]
    public void The_day_and_the_month_to_date_are_measured_against_the_trading_days_so_far()
    {
        // The factory shop sold $5,000 a day on the 1st to the 8th, Sunday the 6th included.
        var takings = Enumerable.Range(1, 8)
            .Select(day => Shop(new DateTime(2026, 12, day), "KEFSHOP", 5000m))
            .ToList();

        var factory = SalesTrackerBuilder.Build(Tuesday, Facts(takings), DateTime.UtcNow).Shops[0];

        // Seven trading days by the 8th: the 1st to the 5th, the 7th and the 8th.
        Assert.Equal(7, factory.TradingDaysElapsed);
        Assert.Equal(19, factory.TradingDaysRemaining);
        Assert.Equal(4825.55m, factory.Day.Target);
        Assert.Equal(5000m, factory.Day.Actual);
        Assert.Equal(103.6m, factory.Day.AchievedPercent);

        var owed = decimal.Round(125_464.21m * 7 / 26, 2);
        Assert.Equal(owed, factory.MonthToDate.Target);
        Assert.Equal(40_000m, factory.MonthToDate.Actual);
        Assert.Equal(40_000m - owed, factory.MonthToDate.Variance);
        Assert.Equal(decimal.Round((125_464.21m - 40_000m) / 19, 2), factory.RequiredPerTradingDay);
        Assert.Equal(decimal.Round(40_000m / 7 * 26, 2), factory.ProjectedMonth);
        Assert.Equal(31.9m, factory.MonthAchievedPercent);

        var sunday = factory.Days.Single(day => day.Date == new DateTime(2026, 12, 6));
        Assert.Equal(5000m, sunday.Actual);
        Assert.Equal(30_000m, sunday.CumulativeActual);
    }

    [Fact]
    public void An_outlet_without_a_target_is_listed_and_counted_and_other_currencies_are_left_out()
    {
        var takings = new List<SalesTrackerTakingsFact>
        {
            Shop(Tuesday, "KEFSHOP", 1000m),
            Shop(Tuesday, "NEWSHOP", 250m),
            Shop(Tuesday, "KEFSHOP", 9999m, currency: "ZWG"),
            Vending(Tuesday, "COR011", "VMX001", 75m)
        };

        var tracker = SalesTrackerBuilder.Build(Tuesday, Facts(takings, shopNames: new() { ["NEWSHOP"] = "New Shop" }), DateTime.UtcNow);

        var newShop = Assert.Single(tracker.Shops, outlet => outlet.Code == "NEWSHOP");
        Assert.False(newShop.HasTarget);
        Assert.Equal("New Shop", newShop.Label);
        Assert.Null(newShop.Day.Target);
        Assert.Equal(1250m, tracker.ShopsTotal.Day.Actual);
        Assert.Equal(1325m, tracker.GrandTotal.MonthToDate.Actual);
        Assert.Equal("COR011", tracker.Vending[^1].Code);
        Assert.Equal([new SalesTrackerCurrencyAmount("Kefalos Factory Shop", "ZIG", 9999m)], tracker.OtherCurrencies);
    }

    [Fact]
    public void ZiG_however_the_till_spelt_it_is_one_amount_beside_the_dollars()
    {
        var takings = new List<SalesTrackerTakingsFact>
        {
            Shop(Tuesday, "KEFSHOP", 1000m),
            Shop(Tuesday, "KEFSHOP", 2500m, currency: "ZWG"),
            Shop(Tuesday, "KEFSHOP", 4000m, currency: "ZiG"),
            Shop(Tuesday, "KEFSHOP", 30m, currency: "ZWL")
        };

        var tracker = SalesTrackerBuilder.Build(Tuesday, Facts(takings), DateTime.UtcNow);

        Assert.Equal(1000m, tracker.ShopsTotal.Day.Actual);
        // ZWL is the old Zimbabwe dollar, not ZiG, and keeps its own line.
        Assert.Equal(
            [
                new SalesTrackerCurrencyAmount("Kefalos Factory Shop", "ZIG", 6500m),
                new SalesTrackerCurrencyAmount("Kefalos Factory Shop", "ZWL", 30m)
            ],
            tracker.OtherCurrencies);
    }

    // ── Vending productivity ───────────────────────────────────────────────────────────────

    [Fact]
    public void Vendor_productivity_is_each_vendor_who_sold_against_what_each_needs()
    {
        var takings = new List<SalesTrackerTakingsFact>
        {
            // Monday: two Bulawayo vendors. Tuesday: three, one of them paying in twice.
            Vending(Tuesday.AddDays(-1), "COR008", "VMB001", 300m),
            Vending(Tuesday.AddDays(-1), "COR008", "VMB002", 100m),
            Vending(Tuesday, "COR008", "VMB001", 200m),
            Vending(Tuesday, "COR008", "VMB001", 100m),
            Vending(Tuesday, "COR008", "VMB002", 150m),
            Vending(Tuesday, "COR008", "VMB003", 150m)
        };

        var tracker = SalesTrackerBuilder.Build(
            Tuesday,
            Facts(takings, activeVendors: new() { ["COR008"] = 12 }, vendorNames: new() { ["VMB001"] = "Tendai Moyo", ["VMB009"] = "Rudo Ncube" }),
            DateTime.UtcNow);

        var bulawayo = tracker.Productivity[0];
        Assert.Equal("COR008", bulawayo.Code);
        Assert.Equal(12, bulawayo.ActiveVendors);
        Assert.Equal(3, bulawayo.VendorsOnDay);
        Assert.Equal(600m, bulawayo.DaySales);
        Assert.Equal(200m, bulawayo.AveragePerVendorOnDay);
        Assert.Equal(decimal.Round(3309.68m / 3, 2), bulawayo.RequiredPerVendorOnDay);
        Assert.Equal(5, bulawayo.VendorDaysToDate);
        Assert.Equal(2, bulawayo.DaysTradedToDate);
        Assert.Equal(2.5m, bulawayo.AverageVendorsPerDay);
        Assert.Equal(200m, bulawayo.AveragePerVendorDay);
        Assert.Equal(decimal.Round(3309.68m / 2.5m, 2), bulawayo.TargetPerVendorDay);

        var best = bulawayo.Vendors[0];
        Assert.Equal(("VMB001", "Tendai Moyo", 2, 600m, 300m, 300m), (best.Code, best.Name, best.DaysTraded, best.MonthToDate, best.AveragePerDay, best.DaySales));

        // Invoices count every sale: VMB001 rang two up on Tuesday.
        Assert.Equal(4, bulawayo.InvoicesOnDay);
        Assert.Equal(6, bulawayo.InvoicesToDate);
        Assert.Equal(DecemberTargets[4].TargetInclVat / tracker.Vending.Where(outlet => outlet.HasTarget).Sum(outlet => outlet.TargetInclVat!.Value) * 100m,
            bulawayo.ContributionPercent!.Value, 2);

        // Five of the eight days so far, rounded down.
        Assert.Equal(5, bulawayo.VendorTargetDays);

        // Only vendors who sold are listed: VMB009 is on file with a name but has not sold, and may have left.
        Assert.Equal(["VMB001", "VMB002", "VMB003"], bulawayo.Vendors.Select(vendor => vendor.Code));

        // Each day: its vendors, invoices and average, and the average to the end of it.
        Assert.Equal(8, bulawayo.Days.Count);
        var monday = bulawayo.Days[^2];
        Assert.Equal((2, 2, 400m, 200m, 2, 400m, 200m),
            (monday.Vendors, monday.Invoices, monday.Sales, monday.AveragePerVendor, monday.VendorDaysToDate, monday.SalesToDate, monday.AverageToDate));
        var tuesday = bulawayo.Days[^1];
        Assert.Equal((3, 4, 600m, 200m, 5, 1000m, 200m),
            (tuesday.Vendors, tuesday.Invoices, tuesday.Sales, tuesday.AveragePerVendor, tuesday.VendorDaysToDate, tuesday.SalesToDate, tuesday.AverageToDate));
        Assert.Null(bulawayo.Days[0].AveragePerVendor);

        var all = tracker.Productivity[^1];
        Assert.Equal(SalesTrackerBuilder.AllVendingLabel, all.Label);
        Assert.Equal(3, all.VendorsOnDay);
        Assert.Equal(5, all.VendorDaysToDate);
        Assert.Equal(6, all.InvoicesToDate);
        Assert.Equal(5, all.Days[^1].VendorDaysToDate);
    }

    [Fact]
    public void With_the_vendors_counted_every_vendor_has_the_same_share_of_the_target()
    {
        // Takapiwa's December split: 168 vendors share $248,324.99, $1,478.12 each.
        var targets = DecemberTargets.Where(target => target.Business == SaleBusinesses.Shops)
            .Concat(
            [
                new SalesTrackerTargetFact(SaleBusinesses.Vending, "COR008", "Cortina Bulawayo Vending", 70_386.90m, 81_296.87m, 31, 1, 55),
                new SalesTrackerTargetFact(SaleBusinesses.Vending, "COR006", "Cortina Graniteside Vending", 83_184.53m, 96_078.12m, 31, 2, 65),
                new SalesTrackerTargetFact(SaleBusinesses.Vending, "MAC006", "Cortina Machipisa Vending", 61_428.57m, 70_950.00m, 31, 3, 48)
            ])
            .ToList();
        var takings = new List<SalesTrackerTakingsFact> { Vending(Tuesday, "COR008", "VMB001", 300m) };

        var tracker = SalesTrackerBuilder.Build(Tuesday, Facts(takings) with { Targets = targets }, DateTime.UtcNow);

        var bulawayo = tracker.Productivity[0];
        Assert.Equal(55, bulawayo.VendorCount);
        Assert.Equal(1478.12m, bulawayo.TargetPerVendorMonth);
        // A vendor works five of every seven of December's 31 days: 22.14 days.
        Assert.Equal(decimal.Round(81_296.87m / 55m / (31m * 5m / 7m), 2), bulawayo.TargetPerVendorDay);
        Assert.Equal(decimal.Round(bulawayo.TargetPerVendorDay!.Value * 5, 2), bulawayo.VendorTargetToDate);
        Assert.Equal(66.75m, bulawayo.TargetPerVendorDay);
        Assert.Equal(1478.12m, tracker.Productivity[1].TargetPerVendorMonth);

        var all = tracker.Productivity[^1];
        Assert.Equal(168, all.VendorCount);
        Assert.Equal(1478.12m, all.TargetPerVendorMonth);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(7, 5)]
    [InlineData(10, 7)]
    [InlineData(14, 10)]
    [InlineData(31, 22)]
    public void A_vendor_should_have_sold_on_five_of_every_seven_days_so_far(int day, int expected) =>
        Assert.Equal(expected, SalesTrackerBuilder.VendorTargetDays(new DateTime(2026, 12, day)));

    // ── The Shamiso flavours ───────────────────────────────────────────────────────────────

    [Fact]
    public void The_Shamiso_flavours_are_counted_per_outlet_on_the_day_and_to_date()
    {
        var lines = new List<SalesTrackerLineFact>
        {
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "ICS024", "USD", 3m, 18.75m),
            new(Tuesday.AddDays(-1), SaleBusinesses.Shops, "KEFSHOP", "ICS024", "USD", 2m, 12.50m),
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "ICS027", "ZWG", 1m, 150m),
            new(Tuesday, SaleBusinesses.Vending, "COR006", "ICS025", "USD", 4m, 25m)
        };

        var shamiso = SalesTrackerBuilder.Build(Tuesday, Facts(lines: lines), DateTime.UtcNow).ProductLines;

        Assert.Equal(["ICS024", "ICS025", "ICS026", "ICS027"], shamiso.Products.Select(product => product.ItemCode));
        var factory = shamiso.Outlets.Single(outlet => outlet.Code == "KEFSHOP");
        Assert.Equal((3m, 5m, 31.25m), (factory.Cells[0].DayUnits, factory.Cells[0].MonthUnits, factory.Cells[0].MonthValueExclVat));
        Assert.Equal((1m, 1m, 0m), (factory.Cells[3].DayUnits, factory.Cells[3].MonthUnits, factory.Cells[3].MonthValueExclVat));
        Assert.Equal((4m, 6m), (factory.DayUnits, factory.MonthUnits));
        Assert.Equal(10m, shamiso.Total.MonthUnits);
        Assert.Equal(56.25m, shamiso.Total.MonthValueExclVat);

        // The shops alone, and no target set.
        Assert.Equal((4m, 6m), (shamiso.ShopsTotal.DayUnits, shamiso.ShopsTotal.MonthUnits));
        Assert.Null(shamiso.MonthUnitsTarget);
        Assert.Equal(8, shamiso.Days.Count);
        Assert.Equal((null, 4m, null, 6m), (shamiso.Days[^1].Target, shamiso.Days[^1].Units, shamiso.Days[^1].CumulativeTarget, shamiso.Days[^1].CumulativeUnits));
    }

    [Fact]
    public void The_Shamiso_units_targets_are_each_shops_and_flavours_spread_evenly_over_the_month()
    {
        var lines = new List<SalesTrackerLineFact>
        {
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "ICS024", "USD", 30m, 187.50m),
            new(Tuesday, SaleBusinesses.Shops, "KEFBYS", "ICS025", "USD", 5m, 31.25m),
            new(Tuesday, SaleBusinesses.Vending, "COR006", "ICS025", "USD", 40m, 250m)
        };
        List<SalesTrackerUnitsTargetFact> targets =
        [
            new("KEFSHOP", "ICS024", 320m), new("KEFSHOP", "ICS025", 130m),
            new("KEFBYS", "ICS025", 40m),
            // Not a followed product, so not a Shamiso target.
            new("KEFSHOP", "CHE011", 999m)
        ];

        var shamiso = SalesTrackerBuilder.Build(Tuesday, Facts(lines: lines) with { UnitsTargets = targets }, DateTime.UtcNow).ProductLines;

        var factory = shamiso.Outlets.Single(outlet => outlet.Code == "KEFSHOP");
        // 320 over 31 days is 82.6 by the 8th; 130 is 33.5, which rounds away to 34.
        Assert.Equal((320m, 83m), (factory.Cells[0].MonthTarget!.Value, factory.Cells[0].TargetToDate!.Value));
        Assert.Equal((130m, 34m), (factory.Cells[1].MonthTarget!.Value, factory.Cells[1].TargetToDate!.Value));
        Assert.Null(factory.Cells[2].MonthTarget);
        Assert.Equal((450m, 117m), (factory.MonthTarget!.Value, factory.TargetToDate!.Value));
        Assert.Null(shamiso.Outlets.Single(outlet => outlet.Code == "COR006").MonthTarget);

        Assert.Equal(490m, shamiso.MonthUnitsTarget);
        Assert.Equal((170m, 35m), (shamiso.ShopsTotal.Cells[1].MonthTarget!.Value, shamiso.ShopsTotal.MonthUnits));
        // The day's target is the shops' and flavours' to-date targets added, less the day before's.
        Assert.Equal(new[] { 83m, 34m, 10m }.Sum(), shamiso.Days[^1].CumulativeTarget);
        Assert.Equal(15m, shamiso.Days[0].CumulativeTarget);
        Assert.Equal(35m, shamiso.Days[^1].Units);

        var monthEnd = SalesTrackerBuilder.Build(new DateTime(2026, 12, 31), Facts(lines: lines) with { UnitsTargets = targets }, DateTime.UtcNow).ProductLines;
        Assert.Equal(490m, monthEnd.Days[^1].CumulativeTarget);
        Assert.Equal(490m, monthEnd.Days.Sum(day => day.Target!.Value));
    }

    // ── Top products ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_top_products_are_the_best_sellers_by_units_that_sell_80_percent_of_them()
    {
        var lines = new List<SalesTrackerLineFact>
        {
            // Factory shop, 100 units in all: 50, 20, 15 reach 85, so three products make the 80%.
            new(Tuesday.AddDays(-1), SaleBusinesses.Shops, "KEFSHOP", "ITM01", "USD", 48m, 100m),
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "ITM01", "USD", 2m, 5m),
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "ITM02", "ZWG", 20m, 900m),
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "ITM03", "USD", 15m, 2000m),
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "ITM04", "USD", 10m, 10m),
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "ITM05", "USD", 5m, 5m),
            new(Tuesday, SaleBusinesses.Shops, "KEFGRS", "ITM05", "USD", 100m, 400m),
            new(Tuesday, SaleBusinesses.Vending, "COR006", "ICS025", "USD", 4m, 25m)
        };
        var names = new Dictionary<string, string> { ["ITM01"] = "Gouda 1kg", ["ITM05"] = "Feta 400g" };

        var top = SalesTrackerBuilder.Build(Tuesday, Facts(lines: lines) with { ItemNames = names }, DateTime.UtcNow).TopProducts;

        Assert.Equal(80m, top.CoveragePercent);
        Assert.Equal(
            ["All shops", "Kefalos Factory Shop", "Cortina Machipisa Shop", "Kefalos Graniteside Shop", "Kefalos Bulawayo Shop",
                "All vending", "Cortina Bulawayo Vending", "Cortina Graniteside Vending", "Cortina Machipisa Vending"],
            top.Rankings.Select(ranking => ranking.Label));

        var factory = top.Rankings.Single(ranking => ranking.Code == "KEFSHOP");
        Assert.Equal(5, factory.ProductCount);
        Assert.Equal(["ITM01", "ITM02", "ITM03"], factory.Products.Select(product => product.ItemCode));
        var best = factory.Products[0];
        Assert.Equal((1, "Gouda 1kg", 2m, 50m, 105m, 50m, 50m),
            (best.Rank, best.Name, best.DayUnits, best.MonthUnits, best.MonthValueExclVat, best.SharePercent, best.CumulativeSharePercent));
        // Units in any currency count; the money is dollars only.
        Assert.Equal((20m, 0m, 70m), (factory.Products[1].MonthUnits, factory.Products[1].MonthValueExclVat, factory.Products[1].CumulativeSharePercent));
        Assert.Equal(85m, factory.Products[2].CumulativeSharePercent);
        Assert.Equal(100m, factory.MonthUnits);

        // All shops: Feta's 105 units of 200 are more than half, and Gouda's 50 take it past 80%.
        var shops = top.Rankings[0];
        Assert.Equal(["ITM05", "ITM01", "ITM02"], shops.Products.Select(product => product.ItemCode));
        Assert.Equal("Feta 400g", shops.Products[0].Name);
        Assert.Empty(top.Rankings.Single(ranking => ranking.Code == "KEFBYS").Products);
        Assert.Equal("ICS025", Assert.Single(top.Rankings.Single(ranking => ranking.Label == "All vending").Products).ItemCode);
    }

    [Fact]
    public void The_workbook_has_the_directors_sheets_and_no_charts()
    {
        var takings = new List<SalesTrackerTakingsFact>
        {
            Shop(Tuesday.AddDays(-1), "KEFSHOP", 3000m),
            Shop(Tuesday, "KEFSHOP", 4000m),
            Vending(Tuesday, "COR008", "VMB001", 900m)
        };
        var lines = new List<SalesTrackerLineFact>
        {
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "CHE011", "USD", 4m, 40m),
            new(Tuesday, SaleBusinesses.Shops, "KEFSHOP", "ICS024", "USD", 1m, 6.25m),
            new(Tuesday, SaleBusinesses.Vending, "COR008", "ICS024", "USD", 2m, 12.5m)
        };
        var facts = Facts(takings, lines) with
        {
            UnitsTargets = [new("KEFSHOP", "ICS024", 310m)]
        };
        var tracker = SalesTrackerBuilder.Build(Tuesday, facts, DateTime.UtcNow);
        var content = SalesTrackerWorkbook.Build(tracker);

        using (var document = SpreadsheetDocument.Open(new MemoryStream(content), false))
        {
            Assert.All(document.WorkbookPart!.WorksheetParts, part => Assert.Null(part.DrawingsPart));
        }

        using var workbook = new XLWorkbook(new MemoryStream(content));
        Assert.Equal(["Summary", "Day by day", "Vendor Productivity", "Vendors", "Shamiso", "Top products", "Targets"],
            workbook.Worksheets.Select(sheet => sheet.Name));

        string Text(IXLWorksheet sheet) => string.Join("|", sheet.CellsUsed().Select(cell => cell.GetFormattedString()));

        var productivity = Text(workbook.Worksheet("Vendor Productivity"));
        Assert.Contains("Invoices", productivity);
        Assert.DoesNotContain("Paid in", productivity);
        Assert.Contains("Vendor's month", productivity);
        Assert.Contains("Cortina Bulawayo Vending", productivity);

        // Each centre on its own, each vendor who sold with their days missed: five target days by the 8th, one sold.
        var vendors = workbook.Worksheet("Vendors");
        Assert.Contains("CORTINA BULAWAYO VENDING · COR008", Text(vendors));
        var seller = vendors.Column(1).CellsUsed().Single(cell => cell.GetString() == "VMB001").WorksheetRow();
        Assert.Equal((5, 1, 4), (seller.Cell(3).GetValue<int>(), seller.Cell(4).GetValue<int>(), seller.Cell(5).GetValue<int>()));
        Assert.Equal(["Code", "Vendor", "Target days", "Days sold", "Days missed", "Tue 8 Dec", "Target to date", "To date", "Average a day"],
            vendors.Row(5).Cells(1, 9).Select(cell => cell.GetString()));

        // Shamiso: the shops only, units only, and the target against sold — 10 units a day.
        var shamiso = Text(workbook.Worksheet("Shamiso"));
        Assert.DoesNotContain("Value", shamiso);
        Assert.DoesNotContain("Vending", shamiso);
        Assert.Contains("TARGET AGAINST SOLD", shamiso);
        Assert.Contains("|80|", shamiso);
        Assert.Contains("SHAMISO NEW FLAVOURS · UNITS FOR DECEMBER 2026", Text(workbook.Worksheet("Targets")));

        var products = Text(workbook.Worksheet("Top products"));
        Assert.Contains("sell 80% of the units", products);
    }

    [Fact]
    public void The_short_flavour_names_drop_the_words_they_share()
    {
        var (prefix, names) = SalesTrackerEmailBody.ShortNames(["5 Litre Shamiso Vanilla", "5 Litre Shamiso Blueberry", "5 litre Shamiso Banana"]);

        Assert.Equal("5 Litre Shamiso", prefix);
        Assert.Equal(["Vanilla", "Blueberry", "Banana"], names);
    }

    // ── Read from the database ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_handler_reads_shop_and_vending_tills_and_leaves_the_vans_out()
    {
        SeedTargets();
        _context.Shops.Add(new ShopEntity { Code = "KEF", Name = "Factory shop", BusinessPartnerCode = "CIS006", WarehouseCode = "KEFSHOP", IsActive = true });
        _context.Products.Add(new ProductEntity { ItemCode = "CHE011", ItemName = "Cheddar 1kg" });
        _context.RouteCustomers.AddRange(
            new RouteCustomerEntity { AssignedBusinessPartnerCode = "COR008", Code = "VMB001", Name = "Tendai", Surname = "Moyo", IsActive = true },
            new RouteCustomerEntity { AssignedBusinessPartnerCode = "COR008", Code = "VMB002", Name = "Rudo", IsActive = true },
            new RouteCustomerEntity { AssignedBusinessPartnerCode = "COR008", Code = "VMB009", Name = "Gone", IsActive = false });
        _context.ReportProductGroups.Add(new ReportProductGroupEntity
        {
            Name = "Shamiso new flavours",
            IsActive = true,
            Members =
            [
                new ReportProductGroupMemberEntity { Kind = ReportProductGroupMemberKind.Item, Code = "ICS024", Name = "5 Litre Shamiso Vanilla" },
                new ReportProductGroupMemberEntity { Kind = ReportProductGroupMemberKind.Item, Code = "ICS028", Name = "5 Litre Shamiso Mango" }
            ]
        });

        AddSale(Tuesday, SaleSourceSystems.ShopTill, "KEFSHOP", "CIS006", 1200m, lines: [("ics024", 4m, 25m), ("CHE011", 1m, 10m)]);
        AddSale(Tuesday.AddHours(15), SaleSourceSystems.ShopTill, "KEFSHOP", "CIS006", 300m, lines: [("ICS028", 1m, 6.25m)]);
        AddSale(Tuesday, SaleSourceSystems.ShopTill, "KEFSHOP", "CIS006", 5000m, currency: "ZWG");
        AddSale(Tuesday, SaleSourceSystems.Vending, "KEFBYC", "COR008", 400m, vendor: ("VMB001", "Tendai"));
        AddSale(Tuesday, SaleSourceSystems.Vending, "KEFBYC", "cor008 ", 100m, vendor: ("VMB002", "Rudo"));
        AddSale(Tuesday, SaleSourceSystems.VanSales, "VAN001", "VAN001", 7777m);
        AddSale(Tuesday.AddDays(1), SaleSourceSystems.ShopTill, "KEFSHOP", "CIS006", 8888m);
        await _context.SaveChangesAsync();

        var tracker = (await new GetSalesTrackerHandler(_context, _clock).Handle(new GetSalesTrackerQuery(Tuesday), CancellationToken.None)).Value;

        var factory = tracker.Shops[0];
        Assert.Equal(("KEFSHOP", 1500m), (factory.Code, factory.Day.Actual));
        var bulawayo = tracker.Vending.Single(outlet => outlet.Code == "COR008");
        Assert.Equal(500m, bulawayo.Day.Actual);
        Assert.Equal(2000m, tracker.GrandTotal.MonthToDate.Actual);
        Assert.Equal([new SalesTrackerCurrencyAmount("Kefalos Factory Shop", "ZIG", 5000m)], tracker.OtherCurrencies);

        var productivity = tracker.Productivity.Single(row => row.Code == "COR008");
        Assert.Equal((2, 2, 250m), (productivity.ActiveVendors, productivity.VendorsOnDay, productivity.AveragePerVendorOnDay!.Value));
        Assert.Equal("Tendai Moyo", productivity.Vendors[0].Name);

        Assert.Equal(["ICS024", "ICS028"], tracker.ProductLines.Products.Select(product => product.ItemCode));
        var shamiso = tracker.ProductLines.Outlets.Single(outlet => outlet.Code == "KEFSHOP");
        Assert.Equal([4m, 1m], shamiso.Cells.Select(cell => cell.MonthUnits));

        // Every product sold, not just the flavours, named from the item master.
        var shops = tracker.TopProducts.Rankings[0];
        Assert.Equal(SalesTrackerBuilder.AllShopsLabel, shops.Label);
        // Six units in all: ICS024's four and, of the two one-unit products, the better paid Cheddar's one pass 80%.
        Assert.Equal([("ICS024", 25m), ("CHE011", 10m)], shops.Products.Select(product => (product.ItemCode, product.MonthValueExclVat)));
        Assert.Equal(3, shops.ProductCount);
        Assert.Equal("Cheddar 1kg", shops.Products[1].Name);
    }

    /// <summary>
    /// A vending till keyed in Tuesday's settlement on Wednesday and chose Tuesday as its SAP posting day.
    /// SAP has it on Tuesday, so the tracker does too, and Wednesday does not count it a second time.
    /// </summary>
    [Fact]
    public async Task A_sale_backdated_at_the_till_counts_on_its_posting_day()
    {
        SeedTargets();
        _context.RouteCustomers.Add(new RouteCustomerEntity { AssignedBusinessPartnerCode = "MAC006", Code = "VMM001", Name = "Farai", IsActive = true });
        AddSale(Tuesday, SaleSourceSystems.Vending, "CORMACH", "MAC006", 100m, vendor: ("VMM001", "Farai"));
        AddSale(Tuesday.AddDays(1), SaleSourceSystems.Vending, "CORMACH", "MAC006", 54.24m, vendor: ("VMM001", "Farai"),
            lines: [("ICS024", 2m, 47.17m)], postingDate: Tuesday);
        await _context.SaveChangesAsync();

        var handler = new GetSalesTrackerHandler(_context, _clock);
        var tuesday = (await handler.Handle(new GetSalesTrackerQuery(Tuesday), CancellationToken.None)).Value;
        var wednesday = (await handler.Handle(new GetSalesTrackerQuery(Tuesday.AddDays(1)), CancellationToken.None)).Value;

        var machipisa = tuesday.Vending.Single(outlet => outlet.Code == "MAC006");
        Assert.Equal(154.24m, machipisa.Day.Actual);
        Assert.Equal(2m, tuesday.ProductLines.Outlets.Single(outlet => outlet.Code == "MAC006").Cells[0].DayUnits);

        var nextDay = wednesday.Vending.Single(outlet => outlet.Code == "MAC006");
        Assert.Equal(0m, nextDay.Day.Actual);
        Assert.Equal(154.24m, nextDay.MonthToDate.Actual);
    }

    // ── Targets ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Saving_a_month_replaces_its_targets_and_works_the_figure_before_VAT_when_left_out()
    {
        SeedTargets();
        await _context.SaveChangesAsync();

        var saved = await new SaveCounterMonthTargetsHandler(_context, new RecordingAuditService(), Options.Create(new TaxSettings()), NullLogger<SaveCounterMonthTargetsHandler>.Instance)
            .Handle(new SaveCounterMonthTargetsCommand(December,
            [
                new(SaleBusinesses.Shops, "kefshop", "Kefalos Factory Shop", null, 115_500m, 26, 1),
                new(SaleBusinesses.Vending, "COR008", "Cortina Bulawayo Vending", 88_831.23m, 102_600.07m, null, 1)
            ], null), CancellationToken.None);

        Assert.False(saved.IsError);
        var rows = await _context.CounterMonthTargets.OrderBy(row => row.Business).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(("KEFSHOP", 100_000m, 115_500m, 26), (rows[0].OutletCode, rows[0].TargetExclVat, rows[0].TargetInclVat, rows[0].TargetDays));
        Assert.Equal(31, rows[1].TargetDays);
        Assert.Contains(saved.Value.Outlets, row => row.Code == "KEFSHOP" && row.IsSaved);
    }

    [Fact]
    public async Task A_target_with_more_days_than_the_month_is_refused()
    {
        var result = await new SaveCounterMonthTargetsHandler(_context, new RecordingAuditService(), Options.Create(new TaxSettings()), NullLogger<SaveCounterMonthTargetsHandler>.Instance)
            .Handle(new SaveCounterMonthTargetsCommand(new DateTime(2027, 2, 1),
                [new(SaleBusinesses.Shops, "KEFSHOP", "Factory", null, 1000m, 30, 1)], null), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("SalesTracker.TargetDaysOutOfRange", result.FirstError.Code);
    }

    [Fact]
    public async Task The_Shamiso_units_targets_and_vendor_counts_are_saved_with_the_month()
    {
        var handler = new SaveCounterMonthTargetsHandler(_context, new RecordingAuditService(), Options.Create(new TaxSettings()), NullLogger<SaveCounterMonthTargetsHandler>.Instance);
        List<CounterMonthTargetInput> outlets =
        [
            new(SaleBusinesses.Shops, "KEFSHOP", "Factory", null, 1000m, null, 1, Vendors: 9),
            new(SaleBusinesses.Vending, "COR008", "Bulawayo", null, 81_296.87m, null, 1, Vendors: 55)
        ];

        var set = await handler.Handle(
            new SaveCounterMonthTargetsCommand(December, outlets, null, [new("kefshop", "ics024", 320m), new("KEFSHOP", "ICS025", 130m)]),
            CancellationToken.None);
        Assert.False(set.IsError);
        Assert.Equal(["ICS024", "ICS025"], set.Value.ProductLine.Targets.Select(target => target.ItemCode));
        Assert.Equal(GetSalesTrackerHandler.ProductLinesGroupName, set.Value.ProductLine.Name);
        // A shop has no vendors to count.
        Assert.Null(set.Value.Outlets.Single(row => row.Code == "KEFSHOP").Vendors);
        Assert.Equal(55, set.Value.Outlets.Single(row => row.Code == "COR008").Vendors);

        _context.ChangeTracker.Clear();
        var tracker = (await new GetSalesTrackerHandler(_context, _clock).Handle(new GetSalesTrackerQuery(Tuesday), CancellationToken.None)).Value;
        Assert.Equal(450m, tracker.ProductLines.MonthUnitsTarget);
        Assert.Equal(55, tracker.Productivity.Single(centre => centre.Code == "COR008").VendorCount);

        // Left out, the units targets stay; an empty list clears them.
        var kept = await handler.Handle(new SaveCounterMonthTargetsCommand(December, outlets, null), CancellationToken.None);
        Assert.Equal(2, kept.Value.ProductLine.Targets.Count);
        var refused = await handler.Handle(new SaveCounterMonthTargetsCommand(December, outlets, null, [new("KEFSHOP", "ICS024", -5m)]), CancellationToken.None);
        Assert.Equal("SalesTracker.UnitsTargetOutOfRange", refused.FirstError.Code);
        var cleared = await handler.Handle(new SaveCounterMonthTargetsCommand(December, outlets, null, []), CancellationToken.None);
        Assert.Empty(cleared.Value.ProductLine.Targets);
        Assert.Equal(0, await _context.ProductLineMonthTargets.CountAsync());
    }

    // ── The emails ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_daily_email_goes_once_at_17_30_for_today_so_far_with_the_workbook()
    {
        var wednesday = Tuesday.AddDays(1);
        SeedTargets();
        AddSale(Tuesday, SaleSourceSystems.ShopTill, "KEFSHOP", "CIS006", 1500m);
        AddSale(wednesday, SaleSourceSystems.ShopTill, "KEFSHOP", "CIS006", 4000m);
        await _context.SaveChangesAsync();
        await SaveScheduleAsync(daily: true, monthly: true, "md@example.com", "finance@example.com");

        // Wednesday 9 December 2026, 17:30 CAT.
        _clock.Advance(new DateTimeOffset(2026, 12, 9, 15, 30, 0, TimeSpan.Zero) - _clock.GetUtcNow());
        var first = await SendAsync(SalesTrackerEmailCadence.Daily);
        var second = await SendAsync(SalesTrackerEmailCadence.Daily);

        Assert.Equal(wednesday, first.Value.AsOf);
        Assert.Equal(["md@example.com", "finance@example.com"], first.Value.SentTo);
        Assert.True(second.Value.Skipped);
        Assert.Equal(2, _email.Sent.Count);

        var (_, subject, body, attachments) = _email.Sent[0];
        Assert.StartsWith("Daily sales tracker: Wed 9 Dec 2026", subject);
        Assert.Contains("Wednesday 9 December 2026, to 17:30 · day 9 of 31", body);
        Assert.Contains("Kefalos Factory Shop", body);
        Assert.Contains("$4,000.00", body);
        Assert.Contains("$5,500.00", body);
        Assert.Contains("Vendor productivity", body);
        Assert.Contains("Shamiso new flavours", body);

        var (content, fileName, _) = Assert.Single(attachments);
        Assert.Equal("sales-tracker-2026-12-09.xlsx", fileName);
        using var workbook = new XLWorkbook(new MemoryStream(content));
        Assert.Equal(
            ["Summary", "Day by day", "Vendor Productivity", "Vendors", "Shamiso", "Top products", "Targets"],
            workbook.Worksheets.Select(sheet => sheet.Name));
        Assert.Contains("the products that sell 80% of the units at every outlet", body);
    }

    [Theory]
    [InlineData(SalesTrackerEmailCadence.Daily, null)]
    [InlineData(SalesTrackerEmailCadence.Daily, SaleSourceSystems.ShopTill)]
    [InlineData(SalesTrackerEmailCadence.Monthly, null)]
    [InlineData(SalesTrackerEmailCadence.Monthly, SaleSourceSystems.ShopTill)]
    public async Task A_month_with_no_targets_still_goes_out_with_its_workbook_sales_or_none(string cadence, string? source)
    {
        // January 2027 before anyone has set its targets: on the 1st with the shops shut, and once it is over.
        var newYearsDay = new DateTime(2027, 1, 1);
        if (source is not null)
        {
            AddSale(newYearsDay, source, "KEFSHOP", "CIS006", 1000m);
            await _context.SaveChangesAsync();
        }

        await SaveScheduleAsync(daily: true, monthly: true, "md@example.com");
        var sendAt = cadence == SalesTrackerEmailCadence.Daily
            ? new DateTimeOffset(2027, 1, 1, 15, 30, 0, TimeSpan.Zero)
            : new DateTimeOffset(2027, 2, 1, 5, 45, 0, TimeSpan.Zero);
        _clock.Advance(sendAt - _clock.GetUtcNow());

        var result = await SendAsync(cadence);

        Assert.False(result.IsError);
        Assert.Equal(["md@example.com"], result.Value.SentTo);
        var (_, _, body, attachments) = Assert.Single(_email.Sent);
        Assert.Contains("No targets are set for January 2027", body);

        using var workbook = new XLWorkbook(new MemoryStream(Assert.Single(attachments).content));
        Assert.Equal(7, workbook.Worksheets.Count);
        var groups = workbook.Worksheet("Day by day").Row(4).CellsUsed().Select(cell => cell.GetString()).ToList();
        Assert.Equal(
            source is null ? ["Sales on the day", "All outlets to date"] : ["Sales on the day", "All outlets to date", "Achieved to date"],
            groups);
    }

    [Fact]
    public void The_monthly_report_goes_after_the_month_and_the_daily_goes_for_today_only()
    {
        var both = new SalesTrackerEmailSchedule(true, true, ["md@example.com"], [], [], null, null, null, null);
        var firstOfJanuary = new DateTime(2027, 1, 1);
        var newYearsEve = new DateTime(2026, 12, 31);

        Assert.Equal(newYearsEve, SalesTrackerEmailCadence.AsOf(SalesTrackerEmailCadence.Monthly, null, firstOfJanuary));
        Assert.Null(SendSalesTrackerEmailHandler.WhyNot(SalesTrackerEmailCadence.Monthly, both, firstOfJanuary, newYearsEve));

        // The daily is today's: a day gone is not sent late, and the month's last day still goes out at
        // 17:30 with the monthly report on, since the final report the next morning has the whole day.
        Assert.Equal(newYearsEve, SalesTrackerEmailCadence.AsOf(SalesTrackerEmailCadence.Daily, null, newYearsEve));
        Assert.Null(SendSalesTrackerEmailHandler.WhyNot(SalesTrackerEmailCadence.Daily, both, newYearsEve, newYearsEve));
        Assert.Equal("a daily email only goes out for today",
            SendSalesTrackerEmailHandler.WhyNot(SalesTrackerEmailCadence.Daily, both, firstOfJanuary, newYearsEve));

        // Mid-month the monthly cadence would be the month so far, which is never sent on schedule.
        var midMonth = SalesTrackerEmailCadence.AsOf(SalesTrackerEmailCadence.Monthly, Tuesday, Tuesday.AddDays(1));
        Assert.Equal(Tuesday, midMonth);
        Assert.Equal("the month is not over", SendSalesTrackerEmailHandler.WhyNot(SalesTrackerEmailCadence.Monthly, both, Tuesday.AddDays(1), midMonth));
    }

    [Fact]
    public async Task The_final_monthly_report_is_titled_and_named_for_the_month()
    {
        SeedTargets();
        AddSale(new DateTime(2026, 12, 31), SaleSourceSystems.ShopTill, "KEFSHOP", "CIS006", 1000m);
        await _context.SaveChangesAsync();
        _clock.Advance(new DateTimeOffset(2027, 1, 1, 5, 45, 0, TimeSpan.Zero) - _clock.GetUtcNow());
        await SaveScheduleAsync(daily: true, monthly: true, "md@example.com");

        var monthly = await SendAsync(SalesTrackerEmailCadence.Monthly);

        Assert.False(monthly.Value.Skipped);
        var (_, subject, body, attachments) = Assert.Single(_email.Sent);
        Assert.StartsWith("Monthly sales report: December 2026", subject);
        Assert.Contains("final, all 31 days", body);
        Assert.Equal("sales-report-2026-12.xlsx", attachments[0].fileName);
    }

    [Fact]
    public void The_daily_tracker_fires_at_17_30_and_the_monthly_report_at_07_45_CAT()
    {
        Assert.Equal(SalesTrackerEmailCadence.Daily, SalesTrackerEmailJob.CadenceFor($"{SalesTrackerEmailJob.DailyTriggerName}-trigger"));
        Assert.Equal(SalesTrackerEmailCadence.Monthly, SalesTrackerEmailJob.CadenceFor($"{SalesTrackerEmailJob.JobName}-trigger"));

        // From Wednesday 9 December 2026, 12:00 CAT.
        var noon = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 15, 30, 0, TimeSpan.Zero), NextFire(SalesTrackerEmailJob.DailySchedule, noon));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 5, 45, 0, TimeSpan.Zero), NextFire(SalesTrackerEmailJob.MonthlySchedule, noon));

        static DateTimeOffset? NextFire(string cron, DateTimeOffset after) =>
            new Quartz.CronExpression(cron) { TimeZone = QuartzConfiguration.CatTimeZone }.GetNextValidTimeAfter(after);
    }

    [Fact]
    public async Task Switching_an_email_on_needs_someone_to_send_it_to()
    {
        var refused = await new UpdateSalesTrackerEmailScheduleHandler(_context, new RecordingAuditService(), NullLogger<UpdateSalesTrackerEmailScheduleHandler>.Instance)
            .Handle(new UpdateSalesTrackerEmailScheduleCommand("admin", true, false, []), CancellationToken.None);
        var bad = await new UpdateSalesTrackerEmailScheduleHandler(_context, new RecordingAuditService(), NullLogger<UpdateSalesTrackerEmailScheduleHandler>.Instance)
            .Handle(new UpdateSalesTrackerEmailScheduleCommand("admin", true, false, ["not an address"]), CancellationToken.None);

        Assert.Equal("SalesTracker.NoRecipients", refused.FirstError.Code);
        Assert.Equal("SalesTracker.InvalidAddress", bad.FirstError.Code);
    }

    [Fact]
    public async Task With_someone_copied_in_one_email_goes_to_everyone_and_a_refused_address_is_named()
    {
        SeedTargets();
        await _context.SaveChangesAsync();
        await SaveCopiesAsync(["md@example.com", "finance@example.com"], ["cc@example.com"], ["bcc@example.com"]);
        _email.Refuses.Add("cc@example.com");

        var result = await SendAsync(SalesTrackerEmailCadence.Daily);

        Assert.Empty(_email.Sent);
        var (to, cc, bcc, attachments) = Assert.Single(_email.Shared);
        Assert.Equal(["md@example.com", "finance@example.com"], to);
        Assert.Equal(["cc@example.com"], cc);
        Assert.Equal(["bcc@example.com"], bcc);
        Assert.Equal(1, attachments);
        Assert.Equal(["md@example.com", "finance@example.com", "bcc@example.com"], result.Value.SentTo);
        Assert.Equal(["cc@example.com"], result.Value.Failed);
        Assert.True((await SendAsync(SalesTrackerEmailCadence.Daily)).Value.Skipped);
    }

    [Fact]
    public async Task A_hand_send_to_named_people_copies_nobody_in()
    {
        SeedTargets();
        await _context.SaveChangesAsync();
        await SaveCopiesAsync(["md@example.com"], ["cc@example.com"], []);

        var result = await new SendSalesTrackerEmailHandler(_context, Mediator(), _email, new RecordingAuditService(), NullLogger<SendSalesTrackerEmailHandler>.Instance, _clock)
            .Handle(new SendSalesTrackerEmailCommand(SalesTrackerEmailCadence.Daily, Scheduled: false, Recipients: ["me@example.com"]), CancellationToken.None);

        Assert.Equal(["me@example.com"], result.Value.SentTo);
        Assert.Empty(_email.Shared);
    }

    [Fact]
    public async Task An_address_is_kept_once_and_CC_and_BCC_stay_when_left_out()
    {
        var saved = await SaveCopiesAsync(["md@example.com"], ["MD@example.com", "cc@example.com"], ["cc@example.com", "bcc@example.com"]);
        Assert.Equal(["cc@example.com"], saved.Value.Cc);
        Assert.Equal(["bcc@example.com"], saved.Value.Bcc);

        var kept = await SaveCopiesAsync(["md@example.com"], null, null);
        Assert.Equal(["cc@example.com"], kept.Value.Cc);
        Assert.Equal(["bcc@example.com"], kept.Value.Bcc);

        var cleared = await SaveCopiesAsync(["md@example.com"], [], []);
        Assert.Empty(cleared.Value.Cc);
        Assert.Empty(cleared.Value.Bcc);
    }

    [Fact]
    public async Task CC_and_BCC_are_checked_as_the_recipients_are()
    {
        Assert.Equal("SalesTracker.InvalidAddress", (await SaveCopiesAsync(["md@example.com"], ["not an address"], [])).FirstError.Code);
        Assert.Equal("SalesTracker.InvalidAddress", (await SaveCopiesAsync(["md@example.com"], [], ["not an address"])).FirstError.Code);
        Assert.Equal("SalesTracker.NoRecipients", (await SaveCopiesAsync([], ["cc@example.com"], [])).FirstError.Code);
        Assert.Equal("SalesTracker.TooManyRecipients",
            (await SaveCopiesAsync(["md@example.com"], Enumerable.Range(1, 25).Select(n => $"cc{n}@example.com").ToList(), [])).FirstError.Code);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────

    private static readonly SalesTrackerTargetFact[] DecemberTargets =
    [
        new(SaleBusinesses.Shops, "KEFSHOP", "Kefalos Factory Shop", 108_627.02m, 125_464.21m, 26, 1),
        new(SaleBusinesses.Shops, "CORMACH2", "Cortina Machipisa Shop", 37_086.16m, 42_834.51m, 31, 2),
        new(SaleBusinesses.Shops, "KEFGRS", "Kefalos Graniteside Shop", 29_903.33m, 34_538.35m, 26, 3),
        new(SaleBusinesses.Shops, "KEFBYS", "Kefalos Bulawayo Shop", 9_383.49m, 10_837.93m, 26, 4),
        new(SaleBusinesses.Vending, "COR008", "Cortina Bulawayo Vending", 88_831.23m, 102_600.07m, 31, 1),
        new(SaleBusinesses.Vending, "COR006", "Cortina Graniteside Vending", 66_817.07m, 77_173.71m, 31, 2),
        new(SaleBusinesses.Vending, "MAC006", "Cortina Machipisa Vending", 59_351.70m, 68_551.22m, 31, 3)
    ];

    private static SalesTrackerFacts Facts(
        List<SalesTrackerTakingsFact>? takings = null,
        List<SalesTrackerLineFact>? lines = null,
        Dictionary<string, string>? shopNames = null,
        Dictionary<string, int>? activeVendors = null,
        Dictionary<string, string>? vendorNames = null) =>
        new(
            DecemberTargets,
            takings ?? [],
            lines ?? [],
            GetSalesTrackerHandler.ProductLinesGroupName,
            GetSalesTrackerHandler.DefaultProducts,
            shopNames ?? new Dictionary<string, string>(),
            new Dictionary<string, string>(),
            activeVendors ?? new Dictionary<string, int>(),
            vendorNames ?? new Dictionary<string, string>());

    private static SalesTrackerTakingsFact Shop(DateTime day, string warehouse, decimal total, string currency = "USD") =>
        new(day, SaleBusinesses.Shops, warehouse, null, null, currency, total);

    private static SalesTrackerTakingsFact Vending(DateTime day, string partner, string vendor, decimal total) =>
        new(day, SaleBusinesses.Vending, partner, vendor, null, "USD", total);

    private void SeedTargets() =>
        _context.CounterMonthTargets.AddRange(DecemberTargets.Select(target => new CounterMonthTargetEntity
        {
            Month = December,
            Business = target.Business,
            OutletCode = target.Code,
            Label = target.Label,
            TargetExclVat = target.TargetExclVat,
            TargetInclVat = target.TargetInclVat,
            TargetDays = target.TargetDays,
            SortOrder = target.SortOrder
        }));

    private void AddSale(
        DateTime day, string source, string warehouse, string cardCode, decimal total, string currency = "USD",
        (string Code, string Name)? vendor = null, (string ItemCode, decimal Quantity, decimal Net)[]? lines = null,
        DateTime? postingDate = null) =>
        _context.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = $"TRK-{++_reference}",
            SourceSystem = source,
            CardCode = cardCode,
            CardName = cardCode,
            WarehouseCode = warehouse,
            DocDate = day,
            PostingDate = postingDate,
            TotalAmount = total,
            VatAmount = 0m,
            AmountPaid = total,
            Currency = currency,
            PaymentMethod = "Cash",
            RouteCustomerCode = vendor?.Code,
            RouteCustomerName = vendor?.Name,
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success,
            Lines = (lines ?? [])
                .Select((line, index) => new DesktopSaleLineEntity
                {
                    LineNum = index + 1,
                    ItemCode = line.ItemCode,
                    Quantity = line.Quantity,
                    UnitPrice = line.Net / line.Quantity,
                    LineTotal = line.Net,
                    WarehouseCode = warehouse
                })
                .ToList()
        });

    private async Task SaveScheduleAsync(bool daily, bool monthly, params string[] recipients)
    {
        var result = await new UpdateSalesTrackerEmailScheduleHandler(_context, new RecordingAuditService(), NullLogger<UpdateSalesTrackerEmailScheduleHandler>.Instance)
            .Handle(new UpdateSalesTrackerEmailScheduleCommand("admin", daily, monthly, recipients.ToList()), CancellationToken.None);
        Assert.False(result.IsError);
    }

    private Task<ErrorOr<SalesTrackerEmailSchedule>> SaveCopiesAsync(List<string> recipients, List<string>? cc, List<string>? bcc) =>
        new UpdateSalesTrackerEmailScheduleHandler(_context, new RecordingAuditService(), NullLogger<UpdateSalesTrackerEmailScheduleHandler>.Instance)
            .Handle(new UpdateSalesTrackerEmailScheduleCommand("admin", true, false, recipients, cc, bcc), CancellationToken.None);

    private Task<ErrorOr<SalesTrackerEmailResult>> SendAsync(string cadence) =>
        new SendSalesTrackerEmailHandler(_context, Mediator(), _email, new RecordingAuditService(), NullLogger<SendSalesTrackerEmailHandler>.Instance, _clock)
            .Handle(new SendSalesTrackerEmailCommand(cadence, Scheduled: true), CancellationToken.None);

    private IMediator Mediator() =>
        StubProxy.For<IMediator>((method, args) => method.Name != nameof(IMediator.Send) ? null : args?[0] switch
        {
            GetSalesTrackerQuery query => new GetSalesTrackerHandler(_context, _clock).Handle(query, CancellationToken.None),
            _ => null
        });

    private sealed class RecordingEmail : IEmailService
    {
        public List<(string To, string Subject, string Body, List<(byte[] content, string fileName, string mimeType)> Attachments)> Sent { get; } = [];

        public Task<bool> SendEmailAsync(
            string toEmail, string subject, string body,
            List<(byte[] content, string fileName, string mimeType)>? attachments = null,
            string[]? ccEmails = null, CancellationToken cancellationToken = default)
        {
            Sent.Add((toEmail, subject, body, attachments ?? []));
            return Task.FromResult(true);
        }

        public List<(string[] To, string[] Cc, string[] Bcc, int Attachments)> Shared { get; } = [];

        /// <summary>Addresses the server refuses on a shared email.</summary>
        public HashSet<string> Refuses { get; } = [];

        public Task<IReadOnlyList<string>> SendSharedEmailAsync(
            IReadOnlyList<string> to, IReadOnlyList<string> cc, IReadOnlyList<string> bcc, string subject, string body,
            List<(byte[] content, string fileName, string mimeType)>? attachments = null, CancellationToken cancellationToken = default)
        {
            Shared.Add(([.. to], [.. cc], [.. bcc], attachments?.Count ?? 0));
            return Task.FromResult<IReadOnlyList<string>>(to.Concat(cc).Concat(bcc).Where(Refuses.Contains).ToList());
        }

        public Task<DTOs.EmailSentResponseDto> SendEmailAsync(DTOs.SendEmailRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DTOs.EmailSentResponseDto> SendEmailFromTemplateAsync(string templateName, Dictionary<string, string> parameters, List<string> to, string subject, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task QueueEmailAsync(DTOs.SendEmailRequest request, string? category = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DTOs.EmailSentResponseDto> TestEmailConfigurationAsync(string toEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
