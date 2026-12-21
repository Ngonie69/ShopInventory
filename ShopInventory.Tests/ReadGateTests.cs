using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using ShopInventory.Authentication;
using ShopInventory.Controllers;
using ShopInventory.Models;

namespace ShopInventory.Tests;

/// <summary>
/// Which reads ask for more than a signed-in member of staff, and that the people who need them still pass.
/// </summary>
public sealed class ReadGateTests
{
    /// <summary>
    /// The desktop reads with no gate of their own, and what limits each instead. A new route belongs here
    /// only with a reason.
    /// </summary>
    private static readonly Dictionary<string, string> DesktopReadsWithoutAGate = new()
    {
        [nameof(DesktopIntegrationController.GetInvoice)] = "InvoiceReadScope, in the handler",
        [nameof(DesktopIntegrationController.GetInvoicesByCustomer)] = "InvoiceReadScope, in the handler",
        [nameof(DesktopIntegrationController.GetVendors)] = "the partner on the caller's account",
        ["GetDesktopSales"] = "DesktopSalesReadScope, in the handler",
        ["GetMonitoredWarehouses"] = "warehouse codes only",
        ["GetItemTaxRates"] = "tax rates only",
        ["GetPostingDatePolicy"] = "one setting"
    };

    [Theory]
    [InlineData(typeof(IncomingPaymentController))]
    [InlineData(typeof(PaymentController))]
    [InlineData(typeof(GLAccountController))]
    [InlineData(typeof(BusinessPartnerController))]
    [InlineData(typeof(PriceController))]
    [InlineData(typeof(InventoryTransferController))]
    public void Every_read_has_a_gate(Type controller) => Assert.Empty(ReadsWithoutAGate(controller));

    [Fact]
    public void Every_desktop_read_has_a_gate_or_a_reason() =>
        Assert.Equal(
            DesktopReadsWithoutAGate.Keys.Order(StringComparer.Ordinal),
            ReadsWithoutAGate(typeof(DesktopIntegrationController)));

    /// <summary>
    /// The sync reads left open say whether SAP answers and how healthy the sync is. Anything that lists
    /// records names its roles.
    /// </summary>
    [Fact]
    public void The_sync_reads_without_a_gate_are_health_only() =>
        Assert.Equal(
            ["CheckSapConnection", "GetHealthSummary", "GetSapAvailability"],
            ReadsWithoutAGate(typeof(SyncController)));

    [Fact]
    public void The_queue_status_and_the_queue_list_admit_the_same_roles()
    {
        var status = Roles(typeof(SyncController), "queue/status");

        Assert.Equal(Roles(typeof(SyncController), "queue/items"), status);
        Assert.Equal(status, Roles(typeof(SyncController), "queue"));
        // The one page that shows it.
        Assert.Empty(ShopInventory.Web.Data.UserRoles.SystemSetupRoles.Split(',', StringSplitOptions.TrimEntries).Except(status));
    }

    /// <summary>The same document must not be easier to read on the desktop route than on the main one.</summary>
    [Theory]
    [InlineData("invoices/by-docnum/{docNum:int}", "by-docnum/{docNum:int}")]
    [InlineData("invoices/date-range", "date-range")]
    [InlineData("invoices/paged", "paged")]
    [InlineData("invoices/{docEntry:int}/pdf", "{docEntry:int}/pdf")]
    public void A_desktop_invoice_read_admits_nobody_the_main_route_refuses(string desktop, string main)
    {
        var admitted = Roles(typeof(DesktopIntegrationController), desktop);
        var allowed = Roles(typeof(InvoiceController), main);

        Assert.NotEmpty(admitted);
        Assert.Empty(admitted.Except(allowed).Except([ApplicationRoles.ApiUser]));
    }

    [Theory]
    [InlineData(ApplicationRoles.TillOperator)]
    [InlineData(ApplicationRoles.CartVendor)]
    [InlineData(ApplicationRoles.Cashier)]
    public async Task A_till_can_still_read_what_it_shows(string role)
    {
        foreach (var route in new[]
                 {
                     "stock/{warehouseCode}/local",
                     "stock/{warehouseCode}/transfer-adjustments",
                     "stock/{warehouseCode}/credit-returns",
                     "transfer-requests/items",
                     "transfer-requests/warehouse/{warehouseCode}",
                     "transfers/warehouse/{warehouseCode}/date-range",
                     "prices/business-partner/{cardCode}"
                 })
        {
            Assert.True(await PassesAsync(typeof(DesktopIntegrationController), route, role), route);
        }
    }

    [Theory]
    [InlineData(ApplicationRoles.Adr)]
    [InlineData(ApplicationRoles.Sales)]
    public async Task The_van_handset_can_still_read_its_prices(string role)
    {
        foreach (var route in new[] { "grouped", "businesspartner/{cardCode}", "pricelists/{priceListNum:int}/items" })
            Assert.True(await PassesAsync(typeof(PriceController), route, role), route);
    }

    [Theory]
    [InlineData(ApplicationRoles.Merchandiser)]
    [InlineData(ApplicationRoles.SalesRep)]
    [InlineData(ApplicationRoles.Driver)]
    [InlineData(ApplicationRoles.PodOperator)]
    public async Task The_mobile_app_can_still_read_customers(string role)
    {
        foreach (var route in new[] { "", "batch", "{cardCode}" })
            Assert.True(await PassesAsync(typeof(BusinessPartnerController), route, role), route);
    }

    [Theory]
    [InlineData(typeof(IncomingPaymentController), "", ApplicationRoles.Manager, true)]
    [InlineData(typeof(IncomingPaymentController), "", ApplicationRoles.Cashier, true)]
    [InlineData(typeof(IncomingPaymentController), "", ApplicationRoles.Driver, false)]
    [InlineData(typeof(IncomingPaymentController), "customer/{cardCode}", ApplicationRoles.TillOperator, false)]
    [InlineData(typeof(PaymentController), "transactions", ApplicationRoles.Merchandiser, false)]
    [InlineData(typeof(GLAccountController), "", ApplicationRoles.StockController, true)]
    [InlineData(typeof(GLAccountController), "", ApplicationRoles.SalesRep, false)]
    [InlineData(typeof(BusinessPartnerController), "", ApplicationRoles.TillOperator, false)]
    [InlineData(typeof(DesktopIntegrationController), "queue", ApplicationRoles.Lab, false)]
    [InlineData(typeof(DesktopIntegrationController), "transfer-queue", ApplicationRoles.Driver, false)]
    public async Task The_people_who_work_with_it_read_it(Type controller, string route, string role, bool expected) =>
        Assert.Equal(expected, await PassesAsync(controller, route, role));

    private static Task<bool> PassesAsync(Type controller, string route, string role) =>
        WebPageGatePermissionAlignmentTests.PassesPermissions(controller, Read(controller, route), role);

    private static string[] Roles(Type controller, string route) =>
        Read(controller, route).GetCustomAttributes<AuthorizeAttribute>()
            .Where(attribute => attribute.Roles is not null)
            .SelectMany(attribute => attribute.Roles!.Split(',', StringSplitOptions.TrimEntries))
            .ToArray();

    private static MethodInfo Read(Type controller, string route) =>
        Reads(controller).Single(action =>
            action.GetCustomAttributes<HttpGetAttribute>().Any(get => (get.Template ?? "") == route));

    private static IEnumerable<MethodInfo> Reads(Type controller) =>
        controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(action => action.GetCustomAttributes<HttpMethodAttribute>().Any(attribute => attribute is HttpGetAttribute));

    private static string[] ReadsWithoutAGate(Type controller) =>
        controller.GetCustomAttributes<RequirePermissionAttribute>().Any()
            ? []
            : Reads(controller)
                .Where(action => !action.GetCustomAttributes<AllowAnonymousAttribute>().Any()
                                 && !action.GetCustomAttributes<RequirePermissionAttribute>().Any()
                                 && action.GetCustomAttributes<AuthorizeAttribute>().All(attribute => attribute.Roles is null))
                .Select(action => action.Name)
                .Order(StringComparer.Ordinal)
                .ToArray();
}
