using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.CreateDesktopSale;
using ShopInventory.Features.FiscalPrintForms;
using ShopInventory.Features.Shops.Commands.CreateShop;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// Pins where a shop till's ZiG sale goes.
/// </summary>
/// <remarks>
/// A shop keeps a separate SAP account per currency: Graniteside sells in US dollars as its own partner
/// and in ZiG as COR013, whose default price list is 52, Cortina Shops ZWG. A ZiG sale invoiced to the
/// dollar account is priced on the wrong list and lands on an account whose invoices and payments are
/// in another currency, so it is refused rather than put there.
/// </remarks>
public sealed class ShopZigSalesTests
{
    private const string DollarAccount = "COR007";
    private const string ZigAccount = "COR013";

    private static ShopEntity Shop(string? zigAccount = ZigAccount) => new()
    {
        Id = 3,
        Code = "GRANITESIDE",
        Name = "Graniteside",
        BusinessPartnerCode = DollarAccount,
        ZigBusinessPartnerCode = zigAccount,
        WarehouseCode = "KEFGRS",
        IsActive = true,
    };

    private static User TillOperator(ShopEntity? shop) => new()
    {
        Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
        Username = "graniteside01",
        PasswordHash = "not-used-here",
        IsActive = true,
        Role = "TillOperator",
        AssignedBusinessPartnerCode = "ACCOUNT-OWN",
        AssignedWarehouseCodes = JsonSerializer.Serialize(new[] { "KEFGRS" }),
        ShopId = shop?.Id,
        Shop = shop,
    };

    private static SellingAccountAssignments Account(string? zigAccount = ZigAccount) =>
        new(Guid.NewGuid(), DollarAccount, "KEFGRS", null, zigAccount);

    private static CreateDesktopSaleRequest Sale(
        string? currency,
        string? source = SaleSourceSystems.ShopTill,
        string? cardCode = null) => new()
        {
            SourceSystem = source,
            DocCurrency = currency,
            CardCode = cardCode ?? string.Empty,
            Lines =
            [
                new CreateDesktopSaleLineRequest { LineNum = 1, ItemCode = "CHEESE", Quantity = 1, UnitPrice = 10m },
            ],
        };

    // ── The account a shop resolves to ───────────────────────────────────────────────────────────

    [Fact]
    public void A_shop_with_a_zig_account_carries_it_to_the_sale()
    {
        var resolved = SellingAccountResolver.Resolve(TillOperator(Shop(" COR013 ")));

        Assert.False(resolved.IsError);
        Assert.Equal(DollarAccount, resolved.Value.CardCode);
        Assert.Equal(ZigAccount, resolved.Value.ZigCardCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_shop_without_one_has_none(string? zigAccount)
    {
        var resolved = SellingAccountResolver.Resolve(TillOperator(Shop(zigAccount)));

        Assert.False(resolved.IsError);
        Assert.Null(resolved.Value.ZigCardCode);
    }

    [Fact]
    public void An_account_that_is_not_on_a_shop_has_none()
    {
        var resolved = SellingAccountResolver.Resolve(TillOperator(shop: null));

        Assert.False(resolved.IsError);
        Assert.Null(resolved.Value.ZigCardCode);
    }

    // ── Who the sale is invoiced to ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("ZWG")]
    [InlineData("ZiG")]
    [InlineData("zwg")]
    public void A_shop_till_sale_in_zig_is_invoiced_to_the_shops_zig_account(string currency)
    {
        var req = Sale(currency);

        var error = CreateDesktopSaleHandler.ApplyAccountToRequest(req, Account());

        Assert.Null(error);
        Assert.Equal(ZigAccount, req.CardCode);
        Assert.Equal("KEFGRS", req.WarehouseCode);
    }

    [Fact]
    public void A_shop_till_sale_with_no_currency_is_zig_and_goes_the_same_way()
    {
        // The sale is recorded, fiscalised and posted in ZWG when the request names no currency, so it
        // is a ZiG sale for this purpose too, not a dollar one.
        var req = Sale(currency: null);

        var error = CreateDesktopSaleHandler.ApplyAccountToRequest(req, Account());

        Assert.Null(error);
        Assert.Equal(ZigAccount, req.CardCode);
    }

    [Fact]
    public void A_shop_till_sale_in_dollars_stays_on_the_dollar_account()
    {
        var req = Sale("USD");

        var error = CreateDesktopSaleHandler.ApplyAccountToRequest(req, Account());

        Assert.Null(error);
        Assert.Equal(DollarAccount, req.CardCode);
    }

    [Fact]
    public void A_zig_sale_from_a_shop_with_no_zig_account_is_refused_not_put_on_the_dollar_account()
    {
        var req = Sale("ZWG");

        var error = CreateDesktopSaleHandler.ApplyAccountToRequest(req, Account(zigAccount: null));

        Assert.NotNull(error);
        Assert.Equal("DesktopSales.NoZigAccount", error.Value.Code);
        Assert.Equal(string.Empty, req.CardCode);
    }

    [Fact]
    public void A_zig_sale_naming_the_zig_account_is_accepted()
    {
        var req = Sale("ZWG", cardCode: "cor013");

        Assert.Null(CreateDesktopSaleHandler.ApplyAccountToRequest(req, Account()));
        Assert.Equal(ZigAccount, req.CardCode);
    }

    [Fact]
    public void A_zig_sale_naming_the_dollar_account_is_refused()
    {
        var req = Sale("ZWG", cardCode: DollarAccount);

        var error = CreateDesktopSaleHandler.ApplyAccountToRequest(req, Account());

        Assert.NotNull(error);
        Assert.Equal("DesktopSales.AssignmentMismatch", error.Value.Code);
    }

    [Fact]
    public void A_dollar_sale_naming_the_zig_account_is_refused()
    {
        var req = Sale("USD", cardCode: ZigAccount);

        var error = CreateDesktopSaleHandler.ApplyAccountToRequest(req, Account());

        Assert.NotNull(error);
        Assert.Equal("DesktopSales.AssignmentMismatch", error.Value.Code);
    }

    [Theory]
    [InlineData(SaleSourceSystems.Vending)]
    [InlineData(SaleSourceSystems.LegacyDesktop)]
    [InlineData(null)]
    public void Only_the_shop_till_switches_account(string? source)
    {
        // Vending bills its vendor and the older desktop sources are consolidated per partner at 18:00;
        // neither is changed by this.
        var req = Sale("ZWG", source);

        Assert.Null(CreateDesktopSaleHandler.ApplyAccountToRequest(req, Account()));
        Assert.Equal(DollarAccount, req.CardCode);
    }

    // ── Setting the shop up ──────────────────────────────────────────────────────────────────────

    private static CreateShopCommand Opening(string? zigAccount) => new(
        new CreateShopRequest
        {
            Code = "GRANITESIDE",
            Name = "Graniteside",
            BusinessPartnerCode = DollarAccount,
            ZigBusinessPartnerCode = zigAccount,
            WarehouseCode = "KEFGRS",
        },
        Guid.NewGuid());

    [Theory]
    [InlineData(ZigAccount)]
    [InlineData(null)]
    [InlineData("")]
    public void A_shop_may_have_a_zig_account_or_none(string? zigAccount)
    {
        Assert.True(new CreateShopValidator().Validate(Opening(zigAccount)).IsValid);
    }

    [Theory]
    [InlineData(DollarAccount)]
    [InlineData(" cor007 ")]
    public void The_zig_account_cannot_be_the_dollar_account(string zigAccount)
    {
        var result = new CreateShopValidator().Validate(Opening(zigAccount));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage.Contains("different account"));
    }

    // ── How its receipts print ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_zig_account_prints_as_the_dollar_account_does_unless_given_its_own_form()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();

        context.Shops.Add(Shop());
        context.BusinessPartnerFiscalPrintForms.Add(new BusinessPartnerFiscalPrintFormEntity
        {
            CardCode = DollarAccount,
            PrintForm = ReceiptPrintForm.Receipt48,
        });
        context.SaveChanges();

        var resolver = new FiscalPrintFormResolver(context, NullLogger<FiscalPrintFormResolver>.Instance);

        Assert.Equal(
            ReceiptPrintForm.Receipt48,
            await resolver.ResolveAsync(SaleSourceSystems.ShopTill, ZigAccount, CancellationToken.None));

        context.BusinessPartnerFiscalPrintForms.Add(new BusinessPartnerFiscalPrintFormEntity
        {
            CardCode = ZigAccount,
            PrintForm = ReceiptPrintForm.InvoiceA4,
        });
        context.SaveChanges();

        Assert.Equal(
            ReceiptPrintForm.InvoiceA4,
            await resolver.ResolveAsync(SaleSourceSystems.ShopTill, ZigAccount, CancellationToken.None));
    }
}
