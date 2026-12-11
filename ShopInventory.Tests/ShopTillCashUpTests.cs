using System.Reflection;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Behaviors;
using ShopInventory.Common.Sales;
using ShopInventory.Controllers;
using ShopInventory.Data;
using ShopInventory.Features.VendingCashUps;
using ShopInventory.Features.VendingCashUps.Commands.ApproveVendingCashUp;
using ShopInventory.Features.VendingCashUps.Commands.SaveTillCashUp;
using ShopInventory.Features.VendingCashUps.Commands.SaveVendingCashUp;
using ShopInventory.Features.VendingCashUps.Queries.GetTillCashUpSheet;
using ShopInventory.Features.VendingCashUps.Queries.GetVendingCashUpSheet;
using ShopInventory.Features.VendingCashUps.Queries.GetVendingReconciliation;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using Xunit;

namespace ShopInventory.Tests;

/// <summary>
/// A shop till cashes up its own day, and the office approves it.
/// </summary>
/// <remarks>
/// The rules the user set on 2026-12-10: the till counts its own drawer at its own warehouse and nobody
/// else's, whatever the request names; a shop till's day is held against its <c>KefalosShopTill</c>
/// sales and a vending day against <c>KefalosVending</c> exactly as before; the office reconciliation
/// lists vending unless asked for shop tills; an Admin approves a shop count as a vending one.
/// </remarks>
public sealed class ShopTillCashUpTests : IDisposable
{
    private static readonly Guid ShopTill = Guid.Parse("50000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherShopTill = Guid.Parse("50000000-0000-0000-0000-000000000002");
    private static readonly Guid LegacyShopTill = Guid.Parse("50000000-0000-0000-0000-000000000003");
    private static readonly Guid Vendor = Guid.Parse("60000000-0000-0000-0000-000000000001");
    private static readonly Guid TwoWarehouseVendor = Guid.Parse("60000000-0000-0000-0000-000000000002");
    private static readonly Guid OfficeCashier = Guid.Parse("70000000-0000-0000-0000-000000000001");
    private static readonly Guid AdminOne = Guid.Parse("80000000-0000-0000-0000-000000000001");
    private static readonly Guid AdminTwo = Guid.Parse("80000000-0000-0000-0000-000000000002");

    private const string ShopWarehouse = "SHOP1WH";
    private const string OtherShopWarehouse = "SHOP2WH";
    private const string Depot = "DEPOT1";
    private static readonly DateTime Day = new(2026, 12, 8);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly ServiceProvider _services;
    private int _saleNumber;

    public ShopTillCashUpTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        var factoryShop = new ShopEntity { Code = "FARM", Name = "Kefalos Factory Shop", BusinessPartnerCode = "SHOPBP1", WarehouseCode = ShopWarehouse };
        var townShop = new ShopEntity { Code = "TOWN", Name = "Town Shop", BusinessPartnerCode = "SHOPBP2", WarehouseCode = OtherShopWarehouse };
        _context.Shops.AddRange(factoryShop, townShop);
        _context.SaveChanges();

        var twoWarehouses = User(TwoWarehouseVendor, "vendor.two", ApplicationRoles.CartVendor);
        twoWarehouses.SetWarehouseCodes([Depot, "DEPOT2"]);

        _context.Users.AddRange(
            User(ShopTill, "factory.till", ApplicationRoles.TillOperator, shopId: factoryShop.Id),
            User(OtherShopTill, "town.till", ApplicationRoles.TillOperator, shopId: townShop.Id),
            User(LegacyShopTill, "factory.till.old", ApplicationRoles.Cashier, shopId: factoryShop.Id),
            User(Vendor, "depot.till", ApplicationRoles.CartVendor, warehouse: Depot),
            twoWarehouses,
            User(OfficeCashier, "office.cashier", ApplicationRoles.Cashier),
            User(AdminOne, "admin.one", ApplicationRoles.Admin),
            User(AdminTwo, "admin.two", ApplicationRoles.Admin));
        _context.SaveChanges();
        _context.ChangeTracker.Clear();

        // The real pipeline, validation included, so a till's count is refused for what the office's is.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_context);
        services.AddSingleton<IAuditService>(new NoOpAuditService());
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(SaveVendingCashUpHandler).Assembly));
        services.AddValidatorsFromAssembly(typeof(SaveVendingCashUpHandler).Assembly);
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _context.Dispose();
        _connection.Dispose();
    }

    // ── The till opens its own day ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_shop_till_opens_its_own_day_at_its_shops_warehouse_against_its_shop_till_sales_only()
    {
        await AddSaleAsync(ShopTill, ShopWarehouse, 120m, "USD");
        await AddSaleAsync(ShopTill, ShopWarehouse, 30m, "USD", paymentMethod: "ecocash");
        await AddSaleAsync(ShopTill, ShopWarehouse, 200m, "ZWG");
        // None of these is this till's shop drawer: a vending sale under its account, its sale at another
        // warehouse, another till's sale at the same shop, and its sale the day before.
        await AddSaleAsync(ShopTill, ShopWarehouse, 999m, "USD", source: SaleSourceSystems.Vending);
        await AddSaleAsync(ShopTill, OtherShopWarehouse, 55m, "USD");
        await AddSaleAsync(LegacyShopTill, ShopWarehouse, 66m, "USD");
        await AddSaleAsync(ShopTill, ShopWarehouse, 77m, "USD", day: Day.AddDays(-1));

        var sheet = await TillSheetAsync(ShopTill, Day);

        AssertOk(sheet);
        Assert.Equal(ShopTill, sheet.Value.CashierUserId);
        Assert.Equal(ShopWarehouse, sheet.Value.WarehouseCode);
        Assert.Equal(VendingCashUpSources.Shop, sheet.Value.Source);
        Assert.Equal("Kefalos Factory Shop", sheet.Value.DepotName);
        Assert.Equal("SHOPBP1", sheet.Value.BusinessPartnerCode);
        Assert.Equal(VendingCashUpReconciliationStatus.NotCashedUp, sheet.Value.Status);
        Assert.Null(sheet.Value.CashUpId);
        Assert.Equal(0, sheet.Value.Revision);

        var usd = sheet.Value.Currencies.Single(currency => currency.Currency == "USD");
        Assert.Equal(120m, usd.ExpectedCash);
        Assert.Equal(1, usd.ExpectedCashSales);
        Assert.Null(usd.CountedCash);
        Assert.Null(usd.Variance);
        Assert.Equal(200m, sheet.Value.Currencies.Single(currency => currency.Currency == "ZIG").ExpectedCash);

        var ecocash = Assert.Single(sheet.Value.Tenders);
        Assert.Equal(TenderTypes.Ecocash, ecocash.Tender);
        Assert.Equal(30m, ecocash.Expected);
    }

    [Fact]
    public async Task The_till_opens_today_when_it_names_no_day_and_cannot_open_tomorrow()
    {
        var today = await TillSheetAsync(ShopTill, null);
        AssertOk(today);
        Assert.Equal(VendingCashUpSheets.TodayCat(), today.Value.BusinessDate);

        var tomorrow = await TillSheetAsync(ShopTill, VendingCashUpSheets.TodayCat().AddDays(1));
        Assert.Equal("VendingCashUp.DateInFuture", tomorrow.FirstError.Code);
    }

    [Fact]
    public async Task A_cart_vendor_opens_its_own_vending_day_as_the_office_sees_it()
    {
        await AddSaleAsync(Vendor, Depot, 100m, "USD", source: SaleSourceSystems.Vending);
        await AddSaleAsync(Vendor, Depot, 40m, "USD");

        var sheet = await TillSheetAsync(Vendor, Day);

        AssertOk(sheet);
        Assert.Equal(VendingCashUpSources.Vending, sheet.Value.Source);
        Assert.Equal(Depot, sheet.Value.WarehouseCode);
        Assert.Equal(100m, sheet.Value.Currencies.Single(currency => currency.Currency == "USD").ExpectedCash);

        var office = await new GetVendingCashUpSheetHandler(_context)
            .Handle(new GetVendingCashUpSheetQuery(Vendor, Depot, Day, AdminOne), CancellationToken.None);
        AssertOk(office);
        Assert.Equal(sheet.Value.Currencies.Select(currency => currency.ExpectedCash), office.Value.Currencies.Select(currency => currency.ExpectedCash));
    }

    [Fact]
    public async Task An_account_with_no_drawer_of_its_own_is_refused_as_forbidden()
    {
        var office = await TillSheetAsync(OfficeCashier, Day);
        Assert.Equal("VendingCashUp.NoTillWarehouse", office.FirstError.Code);
        Assert.Equal(ErrorType.Forbidden, office.FirstError.Type);

        var twoWarehouses = await TillSheetAsync(TwoWarehouseVendor, Day);
        Assert.Equal("VendingCashUp.NoTillWarehouse", twoWarehouses.FirstError.Code);
        Assert.Contains("2 warehouses", twoWarehouses.FirstError.Description);

        var anonymous = await Send(new GetTillCashUpSheetQuery(null, Day));
        Assert.Equal("VendingCashUp.SignedInUserRequired", anonymous.FirstError.Code);
    }

    // ── The till keys its own count ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_till_count_naming_another_cashier_or_warehouse_is_refused_and_nothing_is_saved()
    {
        await AddSaleAsync(ShopTill, ShopWarehouse, 120m, "USD");

        var otherCashier = await TillSaveAsync(ShopTill, 0, [Usd(counted: 120m)], cashier: OtherShopTill);
        Assert.Equal("VendingCashUp.NotYourDrawer", otherCashier.FirstError.Code);
        Assert.Equal(ErrorType.Forbidden, otherCashier.FirstError.Type);

        var otherWarehouse = await TillSaveAsync(ShopTill, 0, [Usd(counted: 120m)], warehouse: OtherShopWarehouse);
        Assert.Equal("VendingCashUp.NotYourDrawer", otherWarehouse.FirstError.Code);

        Assert.Empty(await _context.VendingCashUps.AsNoTracking().ToListAsync());

        // Naming its own, in any case, is the same as naming nothing.
        var own = await TillSaveAsync(ShopTill, 0, [Usd(counted: 120m)], cashier: ShopTill, warehouse: " shop1wh ");
        AssertOk(own);
        Assert.Equal(ShopWarehouse, own.Value.WarehouseCode);
    }

    [Fact]
    public async Task A_till_saves_its_own_count_against_its_shop_sales_and_an_Admin_approves_it()
    {
        await AddSaleAsync(ShopTill, ShopWarehouse, 120m, "USD");
        await AddSaleAsync(ShopTill, ShopWarehouse, 30m, "USD", paymentMethod: "swipe");
        await AddSaleAsync(ShopTill, ShopWarehouse, 500m, "USD", source: SaleSourceSystems.Vending);

        var saved = await TillSaveAsync(ShopTill, 0,
            [Usd(openingFloat: 20m, counted: 140m, banked: 120m)],
            [new SaveVendingCashUpTender("USD", "Swipe", 30m)]);

        AssertOk(saved);
        Assert.True(saved.Value.Balanced);
        Assert.Equal(VendingCashUpStatuses.Submitted, saved.Value.Status);
        Assert.Equal(VendingCashUpSources.Shop, saved.Value.Source);
        Assert.True(saved.Value.SavedByCaller);
        Assert.Equal("factory.till", saved.Value.CapturedByName);

        var row = await _context.VendingCashUps.AsNoTracking().SingleAsync();
        Assert.Equal(VendingCashUpSources.Shop, row.Source);
        Assert.Equal(ShopTill, row.CashierUserId);
        Assert.Equal(ShopWarehouse, row.WarehouseCode);
        Assert.Equal("SHOPBP1", row.BusinessPartnerCode);

        // The till holds no Admin role, so it cannot sign its own count off.
        var byTill = await ApproveAsync(ShopTill, saved.Value.CashUpId!.Value, saved.Value.Revision);
        Assert.Equal("VendingCashUp.ApproverMustBeAdmin", byTill.FirstError.Code);

        var approved = await ApproveAsync(AdminOne, saved.Value.CashUpId!.Value, saved.Value.Revision);
        AssertOk(approved);
        Assert.Equal(VendingCashUpStatuses.Approved, approved.Value.Status);
        Assert.Equal(VendingCashUpSources.Shop, approved.Value.Source);

        var recount = await TillSaveAsync(ShopTill, approved.Value.Revision, [Usd(openingFloat: 20m, counted: 100m)]);
        Assert.Equal("VendingCashUp.AlreadyApproved", recount.FirstError.Code);
        Assert.Equal(ErrorType.Conflict, recount.FirstError.Type);

        var reopened = await TillSheetAsync(ShopTill, Day);
        Assert.Equal(VendingCashUpStatuses.Approved, reopened.Value.Status);
        Assert.False(reopened.Value.SalesChangedSinceCount);
    }

    [Fact]
    public async Task A_till_count_against_an_old_revision_is_refused()
    {
        await AddSaleAsync(ShopTill, ShopWarehouse, 120m, "USD");

        AssertOk(await TillSaveAsync(ShopTill, 0, [Usd(counted: 110m)], varianceReason: "Short in change"));

        var stale = await TillSaveAsync(ShopTill, 0, [Usd(counted: 120m)]);
        Assert.Equal("VendingCashUp.Stale", stale.FirstError.Code);
        Assert.Equal(ErrorType.Conflict, stale.FirstError.Type);

        var recount = await TillSaveAsync(ShopTill, 1, [Usd(counted: 120m)]);
        AssertOk(recount);
        Assert.Equal(2, recount.Value.Revision);
        Assert.True(recount.Value.Balanced);
    }

    [Fact]
    public async Task A_till_count_is_refused_for_what_an_office_count_is()
    {
        await AddSaleAsync(ShopTill, ShopWarehouse, 120m, "USD");

        var cashDeclared = await Assert.ThrowsAsync<ValidationException>(() =>
            TillSaveAsync(ShopTill, 0, [Usd(counted: 120m)], [new SaveVendingCashUpTender("USD", "Cash", 120m)]));
        Assert.Contains(cashDeclared.Errors, failure => failure.ErrorMessage.Contains("Cash is counted, not declared"));

        await Assert.ThrowsAsync<ValidationException>(() =>
            Send(new SaveTillCashUpCommand(ShopTill, null, 0, [Usd(counted: 120m)], [], null, null, null, null)));

        var notes = await TillSaveAsync(ShopTill, 0,
            [new SaveVendingCashUpCurrency("USD", 0m, 150m, 0m, null, [new SaveVendingCashUpDenomination(100m, 1)])]);
        Assert.Equal("VendingCashUp.DenominationsDisagree", notes.FirstError.Code);

        var future = await TillSaveAsync(ShopTill, 0, [Usd(counted: 0m)], day: VendingCashUpSheets.TodayCat().AddDays(1));
        Assert.Equal("VendingCashUp.DateInFuture", future.FirstError.Code);
    }

    [Fact]
    public async Task A_till_cannot_count_another_drawer_through_the_office_command_either()
    {
        await AddSaleAsync(Vendor, Depot, 100m, "USD", source: SaleSourceSystems.Vending);
        await AddSaleAsync(OtherShopTill, OtherShopWarehouse, 50m, "USD");
        await AddSaleAsync(LegacyShopTill, ShopWarehouse, 70m, "USD");

        // A shop till on an older account holds the Cashier role, which keys other tills' counts.
        var vendorsDay = await OfficeSaveAsync(LegacyShopTill, Vendor, Depot, [Usd(counted: 100m)]);
        Assert.Equal("VendingCashUp.NotYourDrawer", vendorsDay.FirstError.Code);

        var otherShop = await OfficeSaveAsync(LegacyShopTill, OtherShopTill, OtherShopWarehouse, [Usd(counted: 50m)]);
        Assert.Equal("VendingCashUp.NotYourDrawer", otherShop.FirstError.Code);

        var ownElsewhere = await OfficeSaveAsync(LegacyShopTill, LegacyShopTill, OtherShopWarehouse, [Usd(counted: 0m)]);
        Assert.Equal("VendingCashUp.NotYourDrawer", ownElsewhere.FirstError.Code);

        var tillOperator = await OfficeSaveAsync(ShopTill, OtherShopTill, OtherShopWarehouse, [Usd(counted: 50m)]);
        Assert.Equal("VendingCashUp.NotAllowedToCount", tillOperator.FirstError.Code);

        Assert.Empty(await _context.VendingCashUps.AsNoTracking().ToListAsync());

        // Its own drawer at its own shop it may count, by either route.
        var own = await OfficeSaveAsync(LegacyShopTill, LegacyShopTill, ShopWarehouse, [Usd(counted: 70m)]);
        AssertOk(own);
        Assert.Equal(VendingCashUpSources.Shop, own.Value.Source);
    }

    // ── The office ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_Admin_keys_a_shop_tills_count_from_the_office_and_another_Admin_approves_it()
    {
        await AddSaleAsync(ShopTill, ShopWarehouse, 120m, "USD");

        var sheet = await new GetVendingCashUpSheetHandler(_context)
            .Handle(new GetVendingCashUpSheetQuery(ShopTill, ShopWarehouse, Day, AdminOne), CancellationToken.None);
        AssertOk(sheet);
        Assert.Equal(VendingCashUpSources.Shop, sheet.Value.Source);
        Assert.Equal(120m, sheet.Value.Currencies.Single(currency => currency.Currency == "USD").ExpectedCash);

        var saved = await OfficeSaveAsync(AdminOne, ShopTill, ShopWarehouse, [Usd(counted: 118m)], varianceReason: "Two dollars short");
        AssertOk(saved);
        Assert.Equal(VendingCashUpSources.Shop, saved.Value.Source);
        Assert.Equal(-2m, saved.Value.Currencies.Single(currency => currency.Currency == "USD").Variance);

        Assert.Equal("VendingCashUp.CannotApproveOwnCount",
            (await ApproveAsync(AdminOne, saved.Value.CashUpId!.Value, saved.Value.Revision)).FirstError.Code);
        AssertOk(await ApproveAsync(AdminTwo, saved.Value.CashUpId!.Value, saved.Value.Revision));
    }

    [Fact]
    public async Task A_shop_till_sale_landing_after_the_count_stops_the_approval_and_a_vending_sale_does_not()
    {
        await AddSaleAsync(ShopTill, ShopWarehouse, 120m, "USD");
        var saved = await TillSaveAsync(ShopTill, 0, [Usd(counted: 120m)]);

        await AddSaleAsync(ShopTill, ShopWarehouse, 9m, "USD", source: SaleSourceSystems.Vending);
        Assert.False((await TillSheetAsync(ShopTill, Day)).Value.SalesChangedSinceCount);

        await AddSaleAsync(ShopTill, ShopWarehouse, 10m, "USD");
        var refused = await ApproveAsync(AdminOne, saved.Value.CashUpId!.Value, saved.Value.Revision);
        Assert.Equal("VendingCashUp.SalesChangedSinceCount", refused.FirstError.Code);
    }

    [Fact]
    public async Task A_vending_count_is_held_against_vending_sales_only_as_before()
    {
        await AddSaleAsync(Vendor, Depot, 100m, "USD", source: SaleSourceSystems.Vending);
        await AddSaleAsync(Vendor, Depot, 50m, "USD");

        var saved = await OfficeSaveAsync(OfficeCashier, Vendor, Depot, [Usd(counted: 100m)]);

        AssertOk(saved);
        Assert.True(saved.Value.Balanced);
        Assert.Equal(VendingCashUpSources.Vending, saved.Value.Source);
        Assert.Equal(VendingCashUpSources.Vending, (await _context.VendingCashUps.AsNoTracking().SingleAsync()).Source);
    }

    [Fact]
    public async Task The_reconciliation_lists_vending_by_default_and_shop_tills_when_asked()
    {
        await AddSaleAsync(Vendor, Depot, 100m, "USD", source: SaleSourceSystems.Vending);
        await AddSaleAsync(ShopTill, ShopWarehouse, 120m, "USD");
        await AddSaleAsync(OtherShopTill, OtherShopWarehouse, 80m, "USD");
        var counted = await TillSaveAsync(ShopTill, 0, [Usd(counted: 115m)], varianceReason: "Change");
        AssertOk(counted);

        foreach (var vending in new[] { null, "vending", "VENDING", " " })
        {
            var report = await ReconcileAsync(vending);
            var row = Assert.Single(report.Rows);
            Assert.Equal(VendingCashUpSources.Vending, row.Source);
            Assert.Equal(Vendor, row.CashierUserId);
            Assert.Equal(100m, Assert.Single(report.Totals).Invoiced);
            Assert.Equal(1, report.Counts.NotCashedUp);
            Assert.Equal(0, report.Counts.AwaitingApproval);
        }

        var shops = await ReconcileAsync("shop");
        Assert.Equal(2, shops.Rows.Count);
        Assert.All(shops.Rows, row => Assert.Equal(VendingCashUpSources.Shop, row.Source));

        var factory = shops.Rows.Single(row => row.CashierUserId == ShopTill);
        Assert.Equal("Kefalos Factory Shop", factory.DepotName);
        Assert.Equal("SHOPBP1", factory.BusinessPartnerCode);
        Assert.Equal(VendingCashUpStatuses.Submitted, factory.Status);
        Assert.Equal(counted.Value.CashUpId, factory.CashUpId);
        Assert.Equal(-5m, factory.Currencies.Single().Variance);

        var town = shops.Rows.Single(row => row.CashierUserId == OtherShopTill);
        Assert.Equal("Town Shop", town.DepotName);
        Assert.Equal(VendingCashUpReconciliationStatus.NotCashedUp, town.Status);
        Assert.Null(town.Currencies.Single().Variance);

        var shopTotal = Assert.Single(shops.Totals);
        Assert.Equal(200m, shopTotal.Invoiced);
        Assert.Equal(-5m, shopTotal.NetVariance);
        Assert.Equal(5m, shopTotal.OpenShortfall);
        Assert.Equal(1, shops.Counts.AwaitingApproval);
        Assert.Equal(1, shops.Counts.NotCashedUp);

        var all = await ReconcileAsync("all");
        Assert.Equal(3, all.Rows.Count);
        Assert.Equal(300m, Assert.Single(all.Totals).Invoiced);

        var oneShop = await new GetVendingReconciliationHandler(_context)
            .Handle(new GetVendingReconciliationQuery(Day, Day, OtherShopWarehouse, "shop"), CancellationToken.None);
        Assert.Equal(OtherShopTill, Assert.Single(oneShop.Value.Rows).CashierUserId);
    }

    [Fact]
    public void A_reconciliation_source_other_than_vending_shop_or_all_is_refused()
    {
        var validator = new GetVendingReconciliationValidator();

        Assert.False(validator.Validate(new GetVendingReconciliationQuery(Day, Day, null, "shops")).IsValid);
        Assert.True(validator.Validate(new GetVendingReconciliationQuery(Day, Day, null, null)).IsValid);
        Assert.True(validator.Validate(new GetVendingReconciliationQuery(Day, Day, null, "Shop")).IsValid);
        Assert.True(validator.Validate(new GetVendingReconciliationQuery(Day, Day, null, "all")).IsValid);
    }

    [Fact]
    public void Till_roles_reach_their_own_cash_up_and_never_the_offices_reconciliation()
    {
        Assert.Equal(
            ["CartVendor", "Cashier", "TillOperator"],
            Roles(typeof(TillCashUpController)).Order(StringComparer.Ordinal));
        Assert.Equal("api/DesktopIntegration/cash-up", typeof(TillCashUpController).GetCustomAttribute<Microsoft.AspNetCore.Mvc.RouteAttribute>()!.Template);

        var office = Roles(typeof(VendingCashUpsController));
        Assert.DoesNotContain(ApplicationRoles.TillOperator, office);
        Assert.DoesNotContain(ApplicationRoles.CartVendor, office);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────────────────

    private static string[] Roles(Type controller) =>
        controller.GetCustomAttributes<AuthorizeAttribute>()
            .Where(attribute => attribute.Roles is not null)
            .SelectMany(attribute => attribute.Roles!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToArray();

    private static User User(Guid id, string username, string role, string? warehouse = null, int? shopId = null)
    {
        var user = new User
        {
            Id = id,
            Username = username,
            Email = $"{username}@example.com",
            PasswordHash = "x",
            Role = role,
            IsActive = true,
            ShopId = shopId,
            AssignedBusinessPartnerCode = role == ApplicationRoles.CartVendor ? "DEPOTBP" : null
        };

        if (warehouse is not null)
        {
            user.SetWarehouseCodes([warehouse]);
        }

        return user;
    }

    [Fact]
    public async Task A_split_sale_puts_its_cash_part_in_the_drawer_and_each_other_part_under_its_tender()
    {
        await AddSaleAsync(ShopTill, ShopWarehouse, 120m, "USD");
        // 34.50 paid 20.00 cash (25.00 handed over) and 14.50 EcoCash; a second split with a swipe.
        await AddSplitSaleAsync(ShopTill, ShopWarehouse, 34.50m,
            (TenderTypes.Cash, 20.00m, 25.00m), (TenderTypes.Ecocash, 14.50m, null));
        await AddSplitSaleAsync(ShopTill, ShopWarehouse, 50.00m,
            (TenderTypes.Swipe, 30.00m, null), (TenderTypes.Ecocash, 20.00m, null));

        var sheet = await TillSheetAsync(ShopTill, Day);

        AssertOk(sheet);
        var usd = sheet.Value.Currencies.Single(currency => currency.Currency == "USD");
        Assert.Equal(140.00m, usd.ExpectedCash);
        Assert.Equal(2, usd.ExpectedCashSales);

        var ecocash = sheet.Value.Tenders.Single(tender => tender.Tender == TenderTypes.Ecocash);
        Assert.Equal(34.50m, ecocash.Expected);
        Assert.Equal(2, ecocash.ExpectedSales);
        Assert.Equal(30.00m, sheet.Value.Tenders.Single(tender => tender.Tender == TenderTypes.Swipe).Expected);
        Assert.DoesNotContain(sheet.Value.Tenders, tender => tender.Tender == SalePayments.Split);
    }

    private async Task AddSplitSaleAsync(
        Guid cashier, string warehouse, decimal total, params (string Tender, decimal Amount, decimal? Tendered)[] parts)
    {
        _saleNumber++;
        _context.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = $"TILL-{_saleNumber}",
            SourceSystem = SaleSourceSystems.ShopTill,
            CardCode = "SHOPBP1",
            CardName = "Test shop",
            DocDate = Day,
            TotalAmount = total,
            VatAmount = 0m,
            Currency = "USD",
            WarehouseCode = warehouse,
            PaymentMethod = SalePayments.Split,
            AmountPaid = parts.Sum(part => part.Tendered ?? part.Amount),
            CreatedBy = cashier.ToString(),
            CreatedAt = Day.AddHours(10),
            Payments = parts
                .Select((part, index) => new DesktopSalePaymentEntity
                {
                    LineNum = index + 1,
                    Tender = part.Tender,
                    Reference = part.Tender == TenderTypes.Cash ? null : $"REF{index}",
                    Amount = part.Amount,
                    Tendered = part.Tendered
                })
                .ToList()
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private static SaveVendingCashUpCurrency Usd(decimal openingFloat = 0m, decimal? counted = null, decimal banked = 0m) =>
        new("USD", openingFloat, counted, banked, null, null);

    private async Task AddSaleAsync(
        Guid cashier,
        string warehouse,
        decimal total,
        string currency,
        string? paymentMethod = TenderTypes.Cash,
        DateTime? day = null,
        string source = SaleSourceSystems.ShopTill)
    {
        _saleNumber++;
        _context.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = $"TILL-{_saleNumber}",
            SourceSystem = source,
            CardCode = "SHOPBP1",
            CardName = "Test shop",
            DocDate = (day ?? Day).Date,
            TotalAmount = total,
            VatAmount = 0m,
            Currency = currency,
            WarehouseCode = warehouse,
            PaymentMethod = paymentMethod,
            AmountPaid = total,
            CreatedBy = cashier.ToString(),
            CreatedAt = (day ?? Day).Date.AddHours(9)
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task<T> Send<T>(IRequest<T> request)
    {
        using var scope = _services.CreateScope();
        try
        {
            return await scope.ServiceProvider.GetRequiredService<ISender>().Send(request, CancellationToken.None);
        }
        finally
        {
            _context.ChangeTracker.Clear();
        }
    }

    private Task<ErrorOr<VendingCashUpSheetDto>> TillSheetAsync(Guid caller, DateTime? day) =>
        Send(new GetTillCashUpSheetQuery(caller, day));

    private Task<ErrorOr<VendingCashUpSheetDto>> TillSaveAsync(
        Guid caller,
        int revision,
        IReadOnlyList<SaveVendingCashUpCurrency> currencies,
        IReadOnlyList<SaveVendingCashUpTender>? tenders = null,
        string? varianceReason = null,
        Guid? cashier = null,
        string? warehouse = null,
        DateTime? day = null) =>
        Send(new SaveTillCashUpCommand(caller, day ?? Day, revision, currencies, tenders ?? [], varianceReason, null, cashier, warehouse));

    private Task<ErrorOr<VendingCashUpSheetDto>> OfficeSaveAsync(
        Guid actor,
        Guid cashier,
        string warehouse,
        IReadOnlyList<SaveVendingCashUpCurrency> currencies,
        string? varianceReason = null) =>
        Send(new SaveVendingCashUpCommand(cashier, warehouse, Day, 0, currencies, [], varianceReason, null, actor));

    private async Task<ErrorOr<VendingCashUpSheetDto>> ApproveAsync(Guid actor, int cashUpId, int revision)
    {
        var result = await new ApproveVendingCashUpHandler(_context, new NoOpAuditService(), NullLogger<ApproveVendingCashUpHandler>.Instance)
            .Handle(new ApproveVendingCashUpCommand(cashUpId, revision, actor), CancellationToken.None);
        _context.ChangeTracker.Clear();
        return result;
    }

    private async Task<VendingReconciliationDto> ReconcileAsync(string? source)
    {
        var result = await new GetVendingReconciliationHandler(_context)
            .Handle(new GetVendingReconciliationQuery(Day, Day, null, source), CancellationToken.None);
        AssertOk(result);
        return result.Value;
    }

    private static void AssertOk<T>(ErrorOr<T> result) =>
        Assert.False(result.IsError, result.IsError ? $"{result.FirstError.Code}: {result.FirstError.Description}" : null);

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
