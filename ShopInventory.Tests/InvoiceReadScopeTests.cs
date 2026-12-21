using ErrorOr;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Security;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.DesktopIntegration.Queries.GetInvoice;
using ShopInventory.Features.DesktopIntegration.Queries.GetInvoicesByCustomer;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The till's two invoice reads answer for the accounts the caller sells as.
/// </summary>
public sealed class InvoiceReadScopeTests
{
    [Theory]
    [InlineData(ApplicationRoles.TillOperator)]
    [InlineData(ApplicationRoles.Cashier)]
    [InlineData(ApplicationRoles.Manager)]
    public void An_account_on_a_shop_reads_both_of_the_shops_partners_and_no_other(string role)
    {
        var scope = InvoiceReadScope.Resolve(new User
        {
            Username = "u",
            PasswordHash = "x",
            Role = role,
            IsActive = true,
            // Left over from before the account was put on a shop. The shop's codes are the ones sent at sign-in.
            AssignedBusinessPartnerCode = "OLD001",
            ShopId = 7,
            Shop = new ShopEntity { Id = 7, BusinessPartnerCode = " CIS006 ", ZigBusinessPartnerCode = "COR013" }
        });

        Assert.False(scope.IsError);
        Assert.True(scope.Value.Allows("CIS006"));
        Assert.True(scope.Value.Allows("cor013"));
        Assert.False(scope.Value.Allows("OLD001"));
        Assert.False(scope.Value.Allows("ABS001"));
        Assert.False(scope.Value.Allows(null));
    }

    [Fact]
    public void A_cart_vendor_reads_the_partner_on_its_own_account()
    {
        var scope = InvoiceReadScope.Resolve(new User
        {
            Username = "u",
            PasswordHash = "x",
            Role = ApplicationRoles.CartVendor,
            IsActive = true,
            AssignedBusinessPartnerCode = "VMB001"
        });

        Assert.True(scope.Value.Allows("VMB001"));
        Assert.False(scope.Value.Allows("VMB002"));
    }

    [Theory]
    [InlineData(ApplicationRoles.Admin)]
    [InlineData(ApplicationRoles.ApiUser)]
    [InlineData(ApplicationRoles.Cashier)]
    [InlineData(ApplicationRoles.StockController)]
    [InlineData(ApplicationRoles.Manager)]
    public void The_office_reads_any_customers(string role) =>
        Assert.Null(InvoiceReadScope.Resolve(new User { Username = "u", PasswordHash = "x", Role = role, IsActive = true }).Value.PartnerCodes);

    [Fact]
    public void A_role_held_in_addition_counts()
    {
        var user = new User { Username = "u", PasswordHash = "x", Role = ApplicationRoles.Driver, IsActive = true };
        user.SetAdditionalRoles([ApplicationRoles.StockController]);

        Assert.Null(InvoiceReadScope.Resolve(user).Value.PartnerCodes);
    }

    [Theory]
    [InlineData(ApplicationRoles.TillOperator)]
    [InlineData(ApplicationRoles.Driver)]
    [InlineData(ApplicationRoles.Merchandiser)]
    [InlineData(ApplicationRoles.Lab)]
    public void Everybody_else_without_a_partner_is_refused(string role) =>
        Assert.True(InvoiceReadScope.Resolve(new User { Username = "u", PasswordHash = "x", Role = role, IsActive = true }).IsError);

    [Fact]
    public void A_disabled_account_is_refused() =>
        Assert.True(InvoiceReadScope.Resolve(new User { Username = "u", PasswordHash = "x", Role = ApplicationRoles.Admin, IsActive = false }).IsError);

    [Fact]
    public async Task The_two_routes_answer_by_the_callers_partner()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();

        var vendor = new User
        {
            Id = Guid.NewGuid(),
            Username = "vendor.one",
            PasswordHash = "x",
            Role = ApplicationRoles.CartVendor,
            IsActive = true,
            AssignedBusinessPartnerCode = "VMB001"
        };
        context.Users.Add(vendor);
        context.SaveChanges();

        var caller = new CallerAccount(vendor.Id, vendor.Username, vendor.Role);
        var settings = Options.Create(new SAPSettings { Enabled = true });
        var listed = new List<string>();
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            if (method.Name == nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync))
                return Task.FromResult<Invoice?>(new Invoice { DocEntry = (int)args![0]!, CardCode = (int)args[0]! == 1 ? "VMB001" : "ABS001" });

            Assert.Equal(nameof(ISAPServiceLayerClient.GetInvoicesByCustomerAsync), method.Name);
            listed.Add((string)args![0]!);
            return Task.FromResult(new List<Invoice>());
        });

        var one = new GetInvoiceHandler(sap, settings, context);
        Assert.False((await one.Handle(new GetInvoiceQuery(1, caller), default)).IsError);
        Assert.Equal(ErrorType.NotFound, (await one.Handle(new GetInvoiceQuery(2, caller), default)).FirstError.Type);
        Assert.False((await one.Handle(new GetInvoiceQuery(2, CallerAccount.ServiceCaller), default)).IsError);

        var list = new GetInvoicesByCustomerHandler(sap, settings, context);
        Assert.False((await list.Handle(new GetInvoicesByCustomerQuery("VMB001", caller), default)).IsError);
        Assert.Equal(ErrorType.Forbidden, (await list.Handle(new GetInvoicesByCustomerQuery("ABS001", caller), default)).FirstError.Type);
        Assert.Equal(["VMB001"], listed);
    }
}
