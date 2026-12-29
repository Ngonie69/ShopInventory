using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.DesktopIntegration.Queries.GetCounterMonthOnMonth;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The data behind the Shop &amp; Vending month-on-month report: two months by place, tender and item.
/// </summary>
public sealed class CounterMonthOnMonthTests : IDisposable
{
    private static readonly DateTime September = new(2026, 9, 1);
    private static readonly DateTime October = new(2026, 10, 1);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly Guid _adminId = Guid.NewGuid();
    private readonly int _farmId;

    public CounterMonthOnMonthTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        var farm = new ShopEntity { Code = "FARM", Name = "Kefalos Factory Shop", BusinessPartnerCode = "CIS006", WarehouseCode = "KEFSHOP", IsActive = true };
        var machipisa = new ShopEntity { Code = "MACH", Name = "Machipisa shop", BusinessPartnerCode = "MAC009", WarehouseCode = "CORMACH2", IsActive = true };
        _context.Shops.AddRange(farm, machipisa);
        _context.SaveChanges();
        _farmId = farm.Id;

        _context.Users.Add(new User { Id = _adminId, Username = "admin", PasswordHash = "x", Role = ApplicationRoles.Admin, IsActive = true });

        _context.DesktopSales.AddRange(
            // Factory shop: opened on 9 September, then a full October.
            Sale("S1", "KEFSHOP", new DateTime(2026, 9, 9), "Cash", 23m, ("ICS024", 2, 20m)),
            Sale("S2", "KEFSHOP", new DateTime(2026, 9, 20), "swipe", 11.5m, ("COK007", 10, 10m)),
            Sale("S3", "KEFSHOP", new DateTime(2026, 10, 2), "cash", 46m, ("ICS024", 4, 40m)),
            Sale("S4", "KEFSHOP", new DateTime(2026, 10, 2), "Cash", 11.5m, ("COK007", 5, 5m), ("ics025", 1, 5m)),
            Sale("S5", "KEFSHOP", new DateTime(2026, 10, 3), "Swipe", 34.5m, ("ICS003", 3, 30m)),
            // Machipisa shop: October only.
            Sale("S6", "CORMACH2", new DateTime(2026, 10, 5), "Ecocash", 5.75m, ("COK007", 5, 5m)),
            // Vending: cash, its own business.
            Sale("V1", "KEFBYC", new DateTime(2026, 9, 17), "Cash", 115m, ("ICS003", 10, 100m), source: SaleSourceSystems.Vending),
            Sale("V2", "KEFBYC", new DateTime(2026, 10, 17), "Cash", 230m, ("ICS003", 20, 200m), source: SaleSourceSystems.Vending),
            // A van sale is reported under van sales, never here.
            Sale("VAN1", "VAN010", new DateTime(2026, 10, 10), "Cash", 999m, ("ICS003", 99, 999m), source: SaleSourceSystems.VanSales),
            // August is outside both months.
            Sale("A1", "KEFSHOP", new DateTime(2026, 8, 30), "Cash", 50m, ("ICS024", 5, 50m)));
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private static DesktopSaleEntity Sale(
        string reference, string warehouse, DateTime day, string tender, decimal total,
        params (string Code, decimal Quantity, decimal Net)[] lines) =>
        Sale(reference, warehouse, day, tender, total, lines, SaleSourceSystems.ShopTill);

    private static DesktopSaleEntity Sale(
        string reference, string warehouse, DateTime day, string tender, decimal total,
        (string Code, decimal Quantity, decimal Net) line, string source) =>
        Sale(reference, warehouse, day, tender, total, [line], source);

    private static DesktopSaleEntity Sale(
        string reference, string warehouse, DateTime day, string tender, decimal total,
        (string Code, decimal Quantity, decimal Net)[] lines, string source) => new()
        {
            ExternalReferenceId = reference,
            SourceSystem = source,
            CardCode = "CASH",
            WarehouseCode = warehouse,
            DocDate = day,
            TotalAmount = total,
            VatAmount = Math.Round(total - lines.Sum(l => l.Net), 2),
            AmountPaid = total,
            Currency = "USD",
            PaymentMethod = tender,
            CreatedAt = DateTime.SpecifyKind(day.AddHours(8), DateTimeKind.Utc),
            Lines = lines.Select((l, i) => new DesktopSaleLineEntity
            {
                LineNum = i + 1,
                ItemCode = l.Code,
                ItemDescription = l.Code,
                Quantity = l.Quantity,
                UnitPrice = l.Net / l.Quantity,
                LineTotal = l.Net,
                WarehouseCode = warehouse
            }).ToList()
        };

    private static DesktopSaleEntity InZig(DesktopSaleEntity sale, string currency = "ZWG")
    {
        sale.Currency = currency;
        return sale;
    }

    /// <summary>What the rate monitor recorded: SAP's rate for each day of a run.</summary>
    private void RecordRate(decimal rate, DateOnly from, DateOnly to, DateTime? supersededAt = null)
    {
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            _context.ExchangeRateObservations.Add(new ExchangeRateObservationEntity
            {
                Currency = "ZiG",
                RateDate = day,
                Rate = rate,
                IndirectQuotation = true,
                LocalCurrency = "USD",
                FirstSeenAtUtc = DateTime.UtcNow,
                LastSeenAtUtc = DateTime.UtcNow,
                SupersededAtUtc = supersededAt
            });
        }

        _context.SaveChanges();
    }

    /// <summary>A SAP that answers the rate for a day, and notes the days it was asked for.</summary>
    private static ISAPServiceLayerClient Sap(Func<DateOnly, decimal?> rateFor, List<DateOnly> asked)
    {
        return StubProxy.For<ISAPServiceLayerClient>((method, args) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetCurrencyRateSettingsAsync) =>
                Task.FromResult(new SapCurrencyRateSettings("USD", "USD", IndirectQuotation: true)),
            nameof(ISAPServiceLayerClient.GetCurrencyRateAsync) => Answer((string)args![0]!, DateOnly.FromDateTime((DateTime)args[1]!)),
            _ => throw new InvalidOperationException($"{method.Name} was not expected.")
        });

        Task<SapCurrencyRateLookup> Answer(string currency, DateOnly day)
        {
            Assert.Equal("ZiG", currency);
            asked.Add(day);
            return Task.FromResult(rateFor(day) is { } rate
                ? SapCurrencyRateLookup.Found(rate)
                : SapCurrencyRateLookup.NotKeyed("Update the exchange rate"));
        }
    }

    /// <param name="caller">Who reads the report; the admin when not given.</param>
    /// <param name="sap">SAP, or null for a server with SAP switched off, where asking it fails the test.</param>
    private async Task<CounterMonthOnMonthResult> Read(Guid? caller = null, ISAPServiceLayerClient? sap = null)
    {
        var rates = new SapDayRates(
            _context,
            sap ?? StubProxy.Unused<ISAPServiceLayerClient>(),
            Options.Create(new SAPSettings { Enabled = sap is not null }),
            NullLogger<SapDayRates>.Instance);
        var result = await new GetCounterMonthOnMonthHandler(_context, rates, new RecordingAuditService())
            .Handle(new GetCounterMonthOnMonthQuery(caller ?? _adminId, new DateTime(2026, 9, 14), new DateTime(2026, 10, 31)), default);
        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    [Fact]
    public async Task Months_are_read_from_their_first_day_whatever_day_was_passed()
    {
        var result = await Read();

        Assert.Equal(September, result.PreviousMonth);
        Assert.Equal(October, result.CurrentMonth);
    }

    [Fact]
    public async Task Every_shop_and_vending_point_is_a_place_but_no_van_is()
    {
        var places = (await Read()).Places;

        Assert.Equal(
            new[] { ("shops", "CORMACH2"), ("shops", "KEFSHOP"), ("vending", "KEFBYC") },
            places.Select(p => (p.Business, p.WarehouseCode)));
        Assert.Equal("Kefalos Factory Shop", places.Single(p => p.WarehouseCode == "KEFSHOP").ShopName);
        Assert.Null(places.Single(p => p.WarehouseCode == "KEFBYC").ShopName);
    }

    [Fact]
    public async Task A_vending_point_is_named_by_its_depots_business_partner_not_its_warehouse()
    {
        _context.Users.Add(new User
        {
            Username = "byo-cart",
            PasswordHash = "x",
            Role = ApplicationRoles.CartVendor,
            IsActive = true,
            AssignedBusinessPartnerCode = "COR008",
            AssignedWarehouseCodes = "[\"KEFBYC\"]"
        });
        var named = Sale("VEND-NAME", "KEFBYC", new DateTime(2026, 10, 20), "Cash", 5m, ("YOG145", 1m, 4.35m), SaleSourceSystems.Vending);
        named.CardCode = "COR008";
        named.CardName = "Cortina Bulawayo Vending";
        _context.DesktopSales.Add(named);
        await _context.SaveChangesAsync();

        var depot = (await Read()).Places.Single(p => p.WarehouseCode == "KEFBYC");

        Assert.Equal("vending", depot.Business);
        Assert.Equal("Cortina Bulawayo Vending", depot.ShopName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("COR006")]
    public async Task A_vending_point_takes_its_SAP_name_when_its_sales_carry_none(string? nameOnSale)
    {
        _context.Users.Add(new User
        {
            Username = "granite-cart",
            PasswordHash = "x",
            Role = ApplicationRoles.CartVendor,
            IsActive = true,
            AssignedBusinessPartnerCode = "COR006",
            AssignedWarehouseCodes = "[\"KEFBYC\"]"
        });
        var sale = Sale("VEND-COR006", "KEFBYC", new DateTime(2026, 10, 20), "Cash", 5m, ("YOG145", 1m, 4.35m), SaleSourceSystems.Vending);
        sale.CardCode = "COR006";
        sale.CardName = nameOnSale;
        _context.DesktopSales.Add(sale);
        _context.BusinessPartnerPriceProfiles.Add(new BusinessPartnerPriceProfileEntity
        {
            CardCode = "COR006",
            CardName = "Cortina Graniteside Vending",
            PriceListNum = 1,
            SyncedFromSAP = true
        });
        await _context.SaveChangesAsync();

        var depot = (await Read()).Places.Single(p => p.WarehouseCode == "KEFBYC");

        Assert.Equal("Cortina Graniteside Vending", depot.ShopName);
    }

    [Fact]
    public async Task SAPs_current_name_wins_over_an_older_name_on_a_sale()
    {
        _context.Users.Add(new User
        {
            Username = "byo-cart",
            PasswordHash = "x",
            Role = ApplicationRoles.CartVendor,
            IsActive = true,
            AssignedBusinessPartnerCode = "COR008",
            AssignedWarehouseCodes = "[\"KEFBYC\"]"
        });
        var sale = Sale("VEND-OLD", "KEFBYC", new DateTime(2026, 10, 20), "Cash", 5m, ("YOG145", 1m, 4.35m), SaleSourceSystems.Vending);
        sale.CardCode = "COR008";
        sale.CardName = "Bulawayo Cart";
        _context.DesktopSales.Add(sale);
        _context.BusinessPartnerPriceProfiles.Add(new BusinessPartnerPriceProfileEntity
        {
            CardCode = "COR008",
            CardName = "Cortina Bulawayo Vending",
            PriceListNum = 1,
            SyncedFromSAP = true
        });
        await _context.SaveChangesAsync();

        var depot = (await Read()).Places.Single(p => p.WarehouseCode == "KEFBYC");

        Assert.Equal("Cortina Bulawayo Vending", depot.ShopName);
    }

    [Fact]
    public async Task A_place_states_its_trading_days_and_the_first_day_it_ever_sold()
    {
        var farm = (await Read()).Places.Single(p => p.WarehouseCode == "KEFSHOP");

        Assert.Equal(2, farm.PreviousTradingDays);
        Assert.Equal(2, farm.CurrentTradingDays);
        // The August sale is outside both months but is still the first day the shop sold.
        Assert.Equal(new DateTime(2026, 8, 30), farm.FirstSaleDate);
    }

    [Fact]
    public async Task Tenders_fold_their_stored_spellings_and_stay_in_their_month()
    {
        var tenders = (await Read()).Tenders.Where(t => t.WarehouseCode == "KEFSHOP").ToList();

        var octoberCash = tenders.Single(t => t.Month == October && t.Tender == TenderTypes.Cash);
        Assert.Equal(2, octoberCash.Sales);
        Assert.Equal(57.5m, octoberCash.Gross);
        Assert.Equal(7.5m, octoberCash.Vat);

        Assert.Equal(11.5m, tenders.Single(t => t.Month == September && t.Tender == TenderTypes.Swipe).Gross);
        Assert.Equal(34.5m, tenders.Single(t => t.Month == October && t.Tender == TenderTypes.Swipe).Gross);
        Assert.DoesNotContain(tenders, t => t.Tender is "cash" or "swipe");
    }

    [Fact]
    public async Task Items_are_per_month_place_and_upper_cased_code_before_vat()
    {
        var items = (await Read()).Items;

        var octoberVanilla = items.Single(i => i.Month == October && i.WarehouseCode == "KEFSHOP" && i.ItemCode == "ICS024");
        Assert.Equal(4m, octoberVanilla.Quantity);
        Assert.Equal(40m, octoberVanilla.NetValue);
        Assert.Contains(items, i => i.ItemCode == "ICS025");
        Assert.Equal(300m, items.Where(i => i.Business == SaleBusinesses.Vending).Sum(i => i.NetValue));
        Assert.DoesNotContain(items, i => i.WarehouseCode == "VAN010");
        Assert.DoesNotContain(items, i => i.Quantity == 5m && i.ItemCode == "ICS024"); // August
    }

    [Fact]
    public async Task ZiG_sent_as_ZWG_and_as_ZiG_is_one_currency_beside_the_dollars()
    {
        // The factory shop's till sells ZiG from 21 December; its builds spell it "ZWG" or "ZiG".
        _context.DesktopSales.AddRange(
            InZig(Sale("Z1", "KEFSHOP", new DateTime(2026, 10, 6), "Cash", 575m, ("ICS024", 2, 500m)), "ZWG"),
            InZig(Sale("Z2", "KEFSHOP", new DateTime(2026, 10, 7), "cash", 287.5m, ("ics024", 1, 250m)), "ZiG"),
            InZig(Sale("Z3", "KEFSHOP", new DateTime(2026, 10, 7), "Ecocash", 115m, ("COK007", 10, 100m)), "zig"));
        await _context.SaveChangesAsync();

        var result = await Read();
        var october = result.Tenders.Where(t => t.Month == October && t.WarehouseCode == "KEFSHOP").ToList();

        Assert.Equal(["USD", "ZIG"], october.Select(t => t.Currency).Distinct().Order());
        var zigCash = october.Single(t => t.Currency == "ZIG" && t.Tender == TenderTypes.Cash);
        Assert.Equal((2, 862.5m), (zigCash.Sales, zigCash.Gross));
        Assert.Equal(115m, october.Single(t => t.Currency == "ZIG" && t.Tender == TenderTypes.Ecocash).Gross);
        // The dollars are untouched by the ZiG day.
        Assert.Equal(57.5m, october.Single(t => t.Currency == "USD" && t.Tender == TenderTypes.Cash).Gross);

        var zigVanilla = result.Items.Single(i => i.Month == October && i.Currency == "ZIG" && i.ItemCode == "ICS024");
        Assert.Equal((3m, 750m), (zigVanilla.Quantity, zigVanilla.NetValue));
    }

    [Fact]
    public async Task ZiG_is_priced_at_the_rate_SAP_holds_for_the_day_of_the_sale()
    {
        RecordRate(30m, new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 9));
        RecordRate(25m, new DateOnly(2026, 10, 10), new DateOnly(2026, 10, 31));
        // A value SAP no longer holds for the day is not its rate.
        RecordRate(99m, new DateOnly(2026, 10, 6), new DateOnly(2026, 10, 6), supersededAt: DateTime.UtcNow);

        var postedLater = InZig(Sale("Z3", "KEFSHOP", new DateTime(2026, 10, 9), "Cash", 50m, ("ICS024", 1, 40m)));
        postedLater.PostingDate = new DateTime(2026, 10, 12);
        _context.DesktopSales.AddRange(
            InZig(Sale("Z1", "KEFSHOP", new DateTime(2026, 10, 6), "Cash", 300m, ("ICS024", 2, 260m))),
            InZig(Sale("Z2", "KEFSHOP", new DateTime(2026, 10, 7), "Cash", 600m, ("ICS024", 4, 520m)), "ZiG"),
            postedLater);
        await _context.SaveChangesAsync();
        var saleId = await _context.DesktopSales.Where(s => s.ExternalReferenceId == "Z1").Select(s => s.Id).SingleAsync();
        await SaleCreditSeed.TillCreditAsync(_context, saleId, 150m, lines: (ReceiptLine: 1, Quantity: 1m, UnitPrice: 130m));

        var result = await Read();

        // One row per rate: the two days at 30 together, and the sale posted on the 12th at the 12th's 25.
        var zigCash = result.Tenders.Where(t => t.Currency == "ZIG").OrderByDescending(t => t.PerUsd).ToList();
        Assert.Equal([(30m, 2, 900m, 150m), (25m, 1, 50m, 0m)], zigCash.Select(t => (t.PerUsd!.Value, t.Sales, t.Gross, t.CreditedAmount)));
        var zigItems = result.Items.Where(i => i.Currency == "ZIG").OrderByDescending(i => i.PerUsd).ToList();
        Assert.Equal([(30m, 5m, 650m), (25m, 1m, 40m)], zigItems.Select(i => (i.PerUsd!.Value, i.Quantity, i.NetValue)));

        Assert.Equal(
            [("ZIG", new DateTime(2026, 10, 6), 30m), ("ZIG", new DateTime(2026, 10, 7), 30m), ("ZIG", new DateTime(2026, 10, 12), 25m)],
            result.Rates.Select(r => (r.Currency, r.Day, r.PerUsd!.Value)));
        // Dollars need no rate and stay one row for the month.
        Assert.All(result.Tenders.Where(t => t.Currency == "USD"), t => Assert.Null(t.PerUsd));
        Assert.Single(result.Tenders, t => t.Month == October && t.WarehouseCode == "KEFSHOP" && t.Currency == "USD" && t.Tender == TenderTypes.Cash);
    }

    [Fact]
    public async Task SAP_is_asked_only_for_the_days_the_monitor_did_not_record()
    {
        RecordRate(30m, new DateOnly(2026, 10, 6), new DateOnly(2026, 10, 6));
        _context.DesktopSales.AddRange(
            InZig(Sale("Z1", "KEFSHOP", new DateTime(2026, 10, 6), "Cash", 300m, ("ICS024", 2, 260m))),
            InZig(Sale("Z2", "KEFSHOP", new DateTime(2026, 10, 7), "Cash", 280m, ("ICS024", 2, 240m))),
            InZig(Sale("Z3", "KEFSHOP", new DateTime(2026, 10, 8), "Cash", 100m, ("ICS024", 1, 90m))));
        await _context.SaveChangesAsync();
        var asked = new List<DateOnly>();

        var result = await Read(sap: Sap(day => day.Day == 7 ? 28m : null, asked));

        Assert.Equal([new DateOnly(2026, 10, 7), new DateOnly(2026, 10, 8)], asked.Order());
        Assert.Equal([30m, 28m, null], result.Rates.Select(r => r.PerUsd));
        Assert.Equal(100m, result.Tenders.Single(t => t.Currency == "ZIG" && t.PerUsd is null).Gross);
    }

    [Fact]
    public async Task A_report_with_no_ZiG_never_asks_SAP_and_one_with_SAP_down_is_still_read()
    {
        var down = StubProxy.For<ISAPServiceLayerClient>((_, _) => throw new HttpRequestException("SAP is down."));
        Assert.Empty((await Read(sap: StubProxy.Unused<ISAPServiceLayerClient>())).Rates);

        _context.DesktopSales.Add(InZig(Sale("Z1", "KEFSHOP", new DateTime(2026, 10, 6), "Cash", 300m, ("ICS024", 2, 260m))));
        await _context.SaveChangesAsync();
        var result = await Read(sap: down);

        Assert.Null(Assert.Single(result.Rates).PerUsd);
        Assert.Equal(300m, result.Tenders.Single(t => t.Currency == "ZIG").Gross);
    }

    [Fact]
    public async Task A_credit_comes_off_the_item_and_is_stated_on_its_tender()
    {
        var saleId = await _context.DesktopSales.Where(s => s.ExternalReferenceId == "S3").Select(s => s.Id).SingleAsync();
        await SaleCreditSeed.TillCreditAsync(_context, saleId, 11.5m, lines: (ReceiptLine: 1, Quantity: 1m, UnitPrice: 10m));

        var result = await Read();

        var vanilla = result.Items.Single(i => i.Month == October && i.WarehouseCode == "KEFSHOP" && i.ItemCode == "ICS024");
        Assert.Equal(1m, vanilla.CreditedQuantity);
        Assert.Equal(3m, vanilla.Quantity);
        Assert.Equal(40m - vanilla.CreditedNetValue, vanilla.NetValue);
        Assert.True(vanilla.CreditedNetValue > 0);

        var cash = result.Tenders.Single(t => t.Month == October && t.WarehouseCode == "KEFSHOP" && t.Tender == TenderTypes.Cash);
        Assert.Equal(1, cash.CreditedSales);
        Assert.Equal(11.5m, cash.CreditedAmount);
        Assert.Equal(57.5m, cash.Gross); // what was sold stands; the credit is beside it
    }

    [Fact]
    public async Task A_cashier_tied_to_a_shop_reads_only_that_shop()
    {
        var cashierId = Guid.NewGuid();
        _context.Users.Add(new User { Id = cashierId, Username = "rudo", PasswordHash = "x", Role = ApplicationRoles.Cashier, IsActive = true, ShopId = _farmId });
        await _context.SaveChangesAsync();

        var result = await Read(cashierId);

        Assert.All(result.Places, p => Assert.Equal("KEFSHOP", p.WarehouseCode));
        Assert.All(result.Items, i => Assert.Equal("KEFSHOP", i.WarehouseCode));
    }

    [Fact]
    public void The_same_month_twice_is_refused()
    {
        var result = new GetCounterMonthOnMonthValidator().Validate(
            new GetCounterMonthOnMonthQuery(Guid.NewGuid(), new DateTime(2026, 10, 1), new DateTime(2026, 10, 20)));

        Assert.False(result.IsValid);
    }
}
