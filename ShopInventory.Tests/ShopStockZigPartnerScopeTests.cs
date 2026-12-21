using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSales;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Tests;

/// <summary>
/// Pins that a ShopStock account given one of a shop's two selling accounts reads the shop's sales on
/// both — its US dollar one and its ZiG one — and nothing more.
///
/// From 2026-12-21 a shop till rings up ZiG sales in the shop's own warehouse but invoices them to the
/// shop's ZiG account. A stock user's scope is by business partner, so a scope of only the account on
/// the user showed half the shop's takings. The assertions that matter as much are the ones about what
/// stays out: another shop's accounts, a customer's, and anything at all for a partner that is no shop's.
/// </summary>
public sealed class ShopStockZigPartnerScopeTests : IDisposable
{
    private static readonly DateTime Day = new(2026, 12, 21);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public ShopStockZigPartnerScopeTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(_connection)
                .Options);
        _context.Database.EnsureCreated();

        _context.Shops.AddRange(
            Shop("BYO", "Bulawayo", "COR011", "COR013", "KEFBYO"),
            Shop("GRC", "Graniteside", "COR007", "COR014", "KEFGRC"),
            Shop("FAC", "Factory shop", "CIS006", null, "KEFSHOP"));

        _context.DesktopSales.AddRange(
            Sale("BYO-USD", "KEFBYO", "COR011", "USD", 100m),
            Sale("BYO-ZIG", "KEFBYO", "COR013", "ZWG", 2_500m),
            Sale("GRC-USD", "KEFGRC", "COR007", "USD", 50m),
            Sale("GRC-ZIG", "KEFGRC", "COR014", "ZWG", 900m),
            Sale("FAC-USD", "KEFSHOP", "CIS006", "USD", 70m),
            // A customer's sale rung up in Bulawayo's warehouse: a scope widened to the warehouse
            // instead of to the shop's accounts would show it.
            Sale("BYO-CUST", "KEFBYO", "FARM-BP", "USD", 10m));
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ---- The list ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_stock_user_on_a_shops_dollar_account_also_sees_its_zig_sales()
    {
        var stockUser = await AddStockUser("COR011");

        var result = await List(stockUser, cardCode: null);

        Assert.False(result.IsError);
        Assert.Equal(["BYO-USD", "BYO-ZIG"], References(result.Value));
        Assert.Equal(2, result.Value.TotalCount);
    }

    [Fact]
    public async Task A_stock_user_on_a_shops_zig_account_also_sees_its_dollar_sales()
    {
        var stockUser = await AddStockUser("COR014");

        var result = await List(stockUser, cardCode: null);

        Assert.False(result.IsError);
        Assert.Equal(["GRC-USD", "GRC-ZIG"], References(result.Value));
    }

    [Fact]
    public async Task The_facet_counts_stay_inside_the_shops_two_accounts()
    {
        var stockUser = await AddStockUser("COR011");

        var result = await List(stockUser, cardCode: null, includeFacets: true);

        Assert.False(result.IsError);
        Assert.Equal(2, result.Value.UnfilteredCount);
        Assert.Equal(2, result.Value.Facets!.Warehouse.Sum(facet => facet.Count));
    }

    [Fact]
    public async Task Naming_the_shops_zig_account_narrows_to_it()
    {
        var stockUser = await AddStockUser("COR011");

        var result = await List(stockUser, cardCode: "COR013");

        Assert.False(result.IsError);
        Assert.Equal(["BYO-ZIG"], References(result.Value));
    }

    [Fact]
    public async Task Naming_another_shops_zig_account_is_refused()
    {
        var stockUser = await AddStockUser("COR011");

        var result = await List(stockUser, cardCode: "COR014");

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SalesPartnerOutsideScope", result.FirstError.Code);
        Assert.Contains("'COR011' and 'COR013'", result.FirstError.Description);
    }

    [Fact]
    public async Task A_shop_with_no_zig_account_reads_its_one_account()
    {
        var stockUser = await AddStockUser("CIS006");

        var result = await List(stockUser, cardCode: null);

        Assert.False(result.IsError);
        Assert.Equal(["FAC-USD"], References(result.Value));
    }

    [Fact]
    public async Task A_customer_partner_pairs_with_nothing()
    {
        // FARM-BP's only sale is in Bulawayo's warehouse; the shop's accounts must not ride along.
        var stockUser = await AddStockUser("FARM-BP");

        var result = await List(stockUser, cardCode: null);

        Assert.False(result.IsError);
        Assert.Equal(["BYO-CUST"], References(result.Value));
    }

    [Fact]
    public async Task A_manager_still_reads_every_partner()
    {
        var managerId = await AddUser(ApplicationRoles.Manager, salesPartner: null);

        var result = await List(managerId, cardCode: null);

        Assert.False(result.IsError);
        Assert.Equal(6, result.Value.TotalCount);
    }

    // ---- The resolver -----------------------------------------------------------------------------

    [Fact]
    public async Task The_async_resolver_pairs_the_partner_with_its_shops_other_account()
    {
        var scope = await DesktopSalesReadScopeResolver.ResolveForPartnerReadsAsync(
            _context, StockUser("COR011"), CancellationToken.None);

        Assert.False(scope.IsError);
        Assert.Equal("COR011", scope.Value.PartnerCode);
        Assert.Equal(["COR013"], scope.Value.PairedPartnerCodes);
        Assert.Equal(["COR011", "COR013"], scope.Value.PartnerCodes);
        Assert.Null(scope.Value.WarehouseCode);
        Assert.False(scope.Value.IsUnrestricted);
    }

    [Fact]
    public void The_synchronous_resolver_carries_no_pairs()
    {
        var scope = DesktopSalesReadScopeResolver.ResolveForPartnerReads(StockUser("COR011"));

        Assert.False(scope.IsError);
        Assert.Empty(scope.Value.PairedPartnerCodes);
        Assert.Equal(["COR011"], scope.Value.PartnerCodes);
    }

    [Fact]
    public void Pairing_reads_only_the_shops_the_partner_is_an_account_of()
    {
        // Graniteside is passed in too; nothing of it may be added to a Bulawayo partner's scope.
        var shops = new[]
        {
            Shop("BYO", "Bulawayo", "COR011", "COR013", "KEFBYO"),
            Shop("GRC", "Graniteside", "COR007", "COR014", "KEFGRC")
        };

        var scope = DesktopSalesReadScopeResolver.ResolveForPartnerReads(StockUser(" cor013 "), shops);

        Assert.False(scope.IsError);
        Assert.Equal("cor013", scope.Value.PartnerCode);
        Assert.Equal(["COR011"], scope.Value.PairedPartnerCodes);
    }

    [Fact]
    public void Pairing_never_applies_to_anyone_but_a_stock_user()
    {
        // A till operator on a shop is confined by the shop's warehouse, which already holds both
        // currencies' sales; the shop list must not turn that into a partner scope.
        var shop = Shop("BYO", "Bulawayo", "COR011", "COR013", "KEFBYO");
        var till = new User
        {
            Id = Guid.NewGuid(),
            Username = "till",
            PasswordHash = "x",
            Role = ApplicationRoles.TillOperator,
            IsActive = true,
            ShopId = 1,
            Shop = shop,
        };

        var scope = DesktopSalesReadScopeResolver.ResolveForPartnerReads(till, [shop]);

        Assert.False(scope.IsError);
        Assert.Equal(new DesktopSalesReadScope("KEFBYO"), scope.Value);
        Assert.Empty(scope.Value.PartnerCodes);
    }

    [Fact]
    public void An_inactive_stock_user_is_refused_before_any_pairing()
    {
        var user = StockUser("COR011");
        user.IsActive = false;

        var scope = DesktopSalesReadScopeResolver.ResolveForPartnerReads(
            user, [Shop("BYO", "Bulawayo", "COR011", "COR013", "KEFBYO")]);

        Assert.True(scope.IsError);
        Assert.Equal("DesktopSales.Unauthenticated", scope.FirstError.Code);
    }

    // ---- Narrowing --------------------------------------------------------------------------------

    [Fact]
    public void The_single_partner_narrowing_reads_the_users_account_unless_a_pair_is_named()
    {
        // The one-partner form the analysis uses: unnamed stays the account on the user, so it never
        // silently becomes a total over two currencies' accounts; a paired account may be named.
        var scope = new DesktopSalesReadScope(null, "COR011") { PairedPartnerCodes = ["COR013"] };

        Assert.Equal("COR011", scope.NarrowPartner(null).Value);
        Assert.Equal("COR013", scope.NarrowPartner(" cor013 ").Value);
        Assert.Equal("DesktopSales.SalesPartnerOutsideScope", scope.NarrowPartner("COR014").FirstError.Code);
    }

    [Fact]
    public void The_many_partner_narrowing_is_every_account_or_the_one_named()
    {
        var scope = new DesktopSalesReadScope(null, "COR011") { PairedPartnerCodes = ["COR013"] };

        Assert.Equal(["COR011", "COR013"], scope.NarrowPartners(null).Value);
        Assert.Equal(["COR013"], scope.NarrowPartners("cor013").Value);
        Assert.True(scope.NarrowPartners("COR014").IsError);
        Assert.Empty(DesktopSalesReadScope.Unrestricted.NarrowPartners(null).Value);
        Assert.Equal(["COR014"], DesktopSalesReadScope.Unrestricted.NarrowPartners("COR014").Value);
    }

    [Fact]
    public void Scopes_over_the_same_accounts_are_equal()
    {
        var one = new DesktopSalesReadScope(null, "COR011") { PairedPartnerCodes = ["COR013"] };
        var two = new DesktopSalesReadScope(null, "COR011") { PairedPartnerCodes = new List<string> { "COR013" } };
        var other = new DesktopSalesReadScope(null, "COR011");

        Assert.Equal(one, two);
        Assert.Equal(one.GetHashCode(), two.GetHashCode());
        Assert.NotEqual(one, other);
        Assert.Equal(one with { WarehouseCode = "KEFBYO" }, one.Narrow("KEFBYO").Value);
    }

    // ---- The analysis (the shop-stock dashboard card and Shop Sales) ---------------------------------

    [Fact]
    public async Task The_analysis_shows_a_stock_users_shop_in_dollars_and_in_zig()
    {
        var stockUser = await AddStockUser("COR011");

        var result = await Analyse(stockUser, cardCode: null);

        Assert.False(result.IsError);
        // Still titled with the account on the user.
        Assert.Equal("COR011", result.Value.CardCode);
        var byCurrency = result.Value.Currencies.ToDictionary(c => c.Currency, c => c.SalesCount);
        Assert.Equal(2, byCurrency.Count);
        Assert.Equal(1, byCurrency["USD"]);
        Assert.Equal(1, byCurrency["ZIG"]);
    }

    [Fact]
    public async Task The_analysis_narrowed_to_the_zig_account_shows_only_zig()
    {
        var stockUser = await AddStockUser("COR011");

        var result = await Analyse(stockUser, cardCode: "COR013");

        Assert.False(result.IsError);
        Assert.Equal("ZIG", Assert.Single(result.Value.Currencies).Currency);
    }

    [Fact]
    public async Task The_analysis_refuses_another_shops_zig_account()
    {
        var stockUser = await AddStockUser("COR011");

        var result = await Analyse(stockUser, cardCode: "COR014");

        Assert.True(result.IsError);
    }

    // ---- Harness ----------------------------------------------------------------------------------

    private static string[] References(DesktopSalesListResult result) =>
        result.Sales.Select(s => s.ExternalReferenceId).OrderBy(r => r, StringComparer.Ordinal).ToArray();

    private static ShopEntity Shop(string code, string name, string dollarAccount, string? zigAccount, string warehouse) => new()
    {
        Code = code,
        Name = name,
        BusinessPartnerCode = dollarAccount,
        ZigBusinessPartnerCode = zigAccount,
        WarehouseCode = warehouse,
        IsActive = true,
    };

    private static User StockUser(string? salesPartner) => new()
    {
        Id = Guid.NewGuid(),
        Username = "stock",
        PasswordHash = "x",
        Role = ApplicationRoles.ShopStock,
        IsActive = true,
        SalesBusinessPartnerCode = salesPartner,
    };

    private static DesktopSaleEntity Sale(
        string reference, string warehouseCode, string cardCode, string currency, decimal total) => new()
    {
        ExternalReferenceId = reference,
        SourceSystem = "KefShop",
        CardCode = cardCode,
        WarehouseCode = warehouseCode,
        DocDate = Day,
        TotalAmount = total,
        VatAmount = Math.Round(total * 0.13m, 2),
        AmountPaid = total,
        Currency = currency,
        CreatedAt = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc),
    };

    private Task<Guid> AddStockUser(string salesPartner) => AddUser(ApplicationRoles.ShopStock, salesPartner);

    private async Task<Guid> AddUser(string role, string? salesPartner)
    {
        var id = Guid.NewGuid();
        var user = new User
        {
            Id = id,
            Username = $"u{id:N}"[..12],
            PasswordHash = "x",
            Role = role,
            IsActive = true,
            SalesBusinessPartnerCode = salesPartner,
        };
        user.SetWarehouseCodes(["KEFBYO"]);
        _context.Users.Add(user);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return id;
    }

    private Task<ErrorOr.ErrorOr<ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesAnalysis.DesktopSalesAnalysisResult>> Analyse(
        Guid callerId, string? cardCode) =>
        new ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesAnalysis.GetDesktopSalesAnalysisHandler(
                _context, new RecordingAuditService())
            .Handle(
                new ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesAnalysis.GetDesktopSalesAnalysisQuery(
                    callerId, Day, Day, CardCode: cardCode),
                CancellationToken.None);

    private Task<ErrorOr.ErrorOr<DesktopSalesListResult>> List(
        Guid callerId, string? cardCode, bool includeFacets = false) =>
        new GetDesktopSalesHandler(
                _context,
                new RecordingAuditService(),
                Microsoft.Extensions.Options.Options.Create(new ShopInventory.Configuration.DesktopSalePostingSettings()),
                Microsoft.Extensions.Options.Options.Create(new ShopInventory.Configuration.VanSalesPostingSettings()))
            .Handle(
                new GetDesktopSalesQuery(callerId, null, cardCode, IncludeFacets: includeFacets),
                CancellationToken.None);
}
