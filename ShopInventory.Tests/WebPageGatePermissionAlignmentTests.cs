using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ShopInventory.Authentication;
using ShopInventory.Controllers;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Web pages a role can open, meeting the API permissions behind them.
/// </summary>
/// <remarks>
/// The Web gates pages by role and the API gates endpoints by permission. Until the API checked the
/// signed-in user on Web traffic, the Web's API key carried every request past the permission, so a
/// mismatch never showed. scripts/find_page_permission_gaps.py lists the mismatches. Each test here
/// pins one decision about a mismatch, by running the real filter against the role's defaults.
/// </remarks>
public sealed class WebPageGatePermissionAlignmentTests
{
    /// <summary>
    /// /mobile-drafts and /sales-orders offer a cashier "Post to SAP" on purpose.
    /// </summary>
    [Fact]
    public async Task A_cashier_can_post_an_approved_order_to_sap()
    {
        Assert.True(await Passes<SalesOrderController>(nameof(SalesOrderController.PostToSAP), ApplicationRoles.Cashier));
    }

    /// <summary>
    /// The /mobile-drafts order drawer loads the customer's uploaded purchase order for everyone who
    /// works the order.
    /// </summary>
    [Theory]
    [InlineData(ApplicationRoles.Cashier)]
    [InlineData(ApplicationRoles.SalesRep)]
    [InlineData(ApplicationRoles.Merchandiser)]
    public async Task Roles_working_mobile_orders_can_read_the_uploaded_purchase_order(string role)
    {
        Assert.True(await Passes<PurchaseOrderController>(nameof(PurchaseOrderController.GetDocuments), role));
    }

    /// <summary>
    /// The negative control for the widening above: a role with neither purchasing nor sales orders
    /// is still refused.
    /// </summary>
    [Theory]
    [InlineData(ApplicationRoles.Driver)]
    [InlineData(ApplicationRoles.PodOperator)]
    [InlineData(ApplicationRoles.DepotController)]
    public async Task Roles_without_orders_are_still_refused_the_purchase_order_files(string role)
    {
        Assert.False(await Passes<PurchaseOrderController>(nameof(PurchaseOrderController.GetDocuments), role));
    }

    /// <summary>
    /// /sales-orders shows the credit room before somebody approves. A sales rep approves orders but
    /// holds no customers.view.
    /// </summary>
    [Fact]
    public async Task A_sales_rep_who_approves_orders_can_see_credit_headroom()
    {
        Assert.Contains(Permission.ApproveSalesOrders, Permission.GetDefaultPermissionsForRole(ApplicationRoles.SalesRep));
        Assert.DoesNotContain(Permission.ViewCustomers, Permission.GetDefaultPermissionsForRole(ApplicationRoles.SalesRep));

        Assert.True(await Passes<CreditControlController>(nameof(CreditControlController.GetCreditHeadroom), ApplicationRoles.SalesRep));
    }

    [Theory]
    [InlineData(ApplicationRoles.Driver)]
    [InlineData(ApplicationRoles.TillOperator)]
    public async Task Roles_that_neither_approve_nor_view_customers_are_refused_credit_headroom(string role)
    {
        var defaults = Permission.GetDefaultPermissionsForRole(role);
        Assert.DoesNotContain(Permission.ViewCustomers, defaults);
        Assert.DoesNotContain(Permission.ApproveSalesOrders, defaults);

        Assert.False(await Passes<CreditControlController>(nameof(CreditControlController.GetCreditHeadroom), role));
    }

    /// <summary>
    /// /van-sales-customer-orders is where the depot roles load a van from what shops ordered. They
    /// hold the narrow fulfilment permission, not salesorders.*.
    /// </summary>
    [Theory]
    [InlineData(ApplicationRoles.StockController, nameof(VanSalesOrdersController.GetRouteLoad))]
    [InlineData(ApplicationRoles.StockController, nameof(VanSalesOrdersController.RecordDelivery))]
    [InlineData(ApplicationRoles.StockController, nameof(VanSalesOrdersController.Convert))]
    [InlineData(ApplicationRoles.DepotController, nameof(VanSalesOrdersController.GetRouteLoad))]
    [InlineData(ApplicationRoles.DepotController, nameof(VanSalesOrdersController.RecordDelivery))]
    [InlineData(ApplicationRoles.DepotController, nameof(VanSalesOrdersController.Convert))]
    public async Task The_depot_roles_can_fulfil_van_customer_orders(string role, string action)
    {
        Assert.True(await Passes<VanSalesOrdersController>(action, role));
    }

    /// <summary>The negative control: the fulfilment permission is not a way into sales orders.</summary>
    [Theory]
    [InlineData(ApplicationRoles.StockController)]
    [InlineData(ApplicationRoles.DepotController)]
    public async Task Fulfilling_van_orders_does_not_open_the_sales_order_api(string role)
    {
        Assert.False(await Passes<SalesOrderController>(nameof(SalesOrderController.Create), role));
    }

    [Fact]
    public async Task Every_role_the_customer_orders_page_admits_can_load_it()
    {
        foreach (var role in PageRoles("ShopInventory.Web.Components.Pages.VanSalesCustomerOrders"))
        {
            Assert.True(
                await Passes<VanSalesOrdersController>(nameof(VanSalesOrdersController.GetRouteLoad), role),
                $"{role} can open /van-sales-customer-orders but the API refuses its route load.");
        }
    }

    /// <summary>
    /// Selling routes are set-up, so /van-sales/routes is the administrator's and a manager holds no
    /// vansales.routes.manage. The route writes still accept it beside users.edit, so the permission can
    /// be granted to one user without handing them every user account.
    /// </summary>
    [Theory]
    [InlineData(nameof(VanSalesReportController.CreateRoute))]
    [InlineData(nameof(VanSalesReportController.UpdateRoute))]
    [InlineData(nameof(VanSalesReportController.CreateRouteStop))]
    [InlineData(nameof(VanSalesReportController.UpdateRouteStop))]
    [InlineData(nameof(VanSalesReportController.DeleteRouteStop))]
    [InlineData(nameof(VanSalesReportController.ReorderRouteStops))]
    public async Task A_manager_no_longer_edits_routes_and_stops(string action)
    {
        Assert.False(await Passes<VanSalesReportController>(action, ApplicationRoles.Manager));
        Assert.Contains(
            Permission.ManageVanSalesRoutes,
            typeof(VanSalesReportController).GetMethods().Single(method => method.Name == action)
                .GetCustomAttributes<RequirePermissionAttribute>().Single().RequiredPermissions);
    }

    /// <summary>The negative control: a manager edits no user account either.</summary>
    [Fact]
    public async Task A_manager_does_not_edit_users()
    {
        Assert.False(await Passes<UserManagementController>(nameof(UserManagementController.UpdateUser), ApplicationRoles.Manager));
    }

    /// <summary>
    /// UpdateUserPermissionsAsync rejects a permission missing from the catalogue, so a permission left
    /// out of it could never be granted to one user.
    /// </summary>
    [Fact]
    public void The_van_sales_permissions_are_in_the_catalogue()
    {
        var all = Permission.GetAllPermissions();
        Assert.Contains(Permission.FulfilVanSalesCustomerOrders, all);
        Assert.Contains(Permission.ManageVanSalesRoutes, all);
    }

    /// <summary>
    /// Merchandiser timesheets are the sales rep's to read, and a manager holds no timesheets.view, so
    /// the timesheet pages must not admit a manager. Stated over every role each page admits, so the next
    /// role added to a gate has to hold the permission too.
    /// </summary>
    [Theory]
    [InlineData("ShopInventory.Web.Components.Pages.Timesheets", nameof(TimesheetController.GetTimesheets))]
    [InlineData("ShopInventory.Web.Components.Pages.TimesheetReport", nameof(TimesheetController.GetReport))]
    public async Task Every_role_a_timesheet_page_admits_can_read_timesheets(string pageTypeName, string action)
    {
        var roles = PageRoles(pageTypeName);
        Assert.DoesNotContain(ApplicationRoles.Manager, roles);

        foreach (var role in roles)
        {
            Assert.True(
                await Passes<TimesheetController>(action, role),
                $"{role} can open {pageTypeName} but the API refuses {action}.");
        }
    }

    /// <summary>
    /// /sales-orders/edit saves the order, which is salesorders.edit. A merchandiser reads mobile orders
    /// but does not hold it, so the page must not admit one, even by a typed URL.
    /// </summary>
    [Fact]
    public async Task Every_role_the_sales_order_editor_admits_can_save_the_order()
    {
        var roles = PageRoles("ShopInventory.Web.Components.Pages.SalesOrderEdit");
        Assert.DoesNotContain(ApplicationRoles.Merchandiser, roles);

        foreach (var role in roles)
        {
            Assert.True(
                await Passes<SalesOrderController>(nameof(SalesOrderController.Update), role),
                $"{role} can open /sales-orders/edit but the API refuses the save.");
        }
    }

    /// <summary>/count-variance lists SAP's counts and values one; every role it admits must be able to do both.</summary>
    [Theory]
    [InlineData(nameof(CountVarianceController.GetDocuments))]
    [InlineData(nameof(CountVarianceController.GetReport))]
    [InlineData(nameof(CountVarianceController.GetVans))]
    public async Task Every_role_the_count_variance_page_admits_can_read_it(string action)
    {
        foreach (var role in PageRoles("ShopInventory.Web.Components.Pages.CountVariance"))
        {
            Assert.True(
                await Passes<CountVarianceController>(action, role),
                $"{role} can open /count-variance but the API refuses {action}.");
        }
    }

    /// <summary>
    /// The invoice drawer shows every role /invoices admits what was sent on WhatsApp, a manager
    /// included.
    /// </summary>
    [Fact]
    public async Task Every_role_the_invoices_page_admits_can_read_an_invoices_whatsapp_sends()
    {
        foreach (var role in PageRoles("ShopInventory.Web.Components.Pages.Invoices"))
        {
            Assert.True(
                await Passes<CustomerDocumentDeliveriesController>(nameof(CustomerDocumentDeliveriesController.GetDeliveries), role),
                $"{role} can open /invoices but the API refuses the invoice's WhatsApp history.");
        }
    }

    /// <summary>
    /// The drawer offers sending, previewing, resending and withdrawing to
    /// <c>UserRoles.DocumentWhatsAppRoles</c>, and the dialogs as well as the buttons sit behind that
    /// gate; each of those roles must get past the API.
    /// </summary>
    [Theory]
    [InlineData(nameof(CustomerDocumentDeliveriesController.RequestInvoice))]
    [InlineData(nameof(CustomerDocumentDeliveriesController.PreviewInvoice))]
    [InlineData(nameof(CustomerDocumentDeliveriesController.Retry))]
    [InlineData(nameof(CustomerDocumentDeliveriesController.Cancel))]
    public async Task The_roles_offered_whatsapp_sending_can_send(string action)
    {
        foreach (var role in WebRoles(ShopInventory.Web.Data.UserRoles.DocumentWhatsAppRoles))
        {
            Assert.True(
                await Passes<CustomerDocumentDeliveriesController>(action, role),
                $"{role} is offered WhatsApp sending on /invoices but the API refuses {action}.");
        }
    }

    /// <summary>The negative control: a manager reads the invoice and its sends, and sends nothing.</summary>
    [Theory]
    [InlineData(nameof(CustomerDocumentDeliveriesController.RequestInvoice))]
    [InlineData(nameof(CustomerDocumentDeliveriesController.PreviewInvoice))]
    [InlineData(nameof(CustomerDocumentDeliveriesController.Retry))]
    [InlineData(nameof(CustomerDocumentDeliveriesController.Cancel))]
    public async Task A_manager_cannot_send_an_invoice_on_whatsapp(string action)
    {
        Assert.DoesNotContain(ApplicationRoles.Manager, WebRoles(ShopInventory.Web.Data.UserRoles.DocumentWhatsAppRoles));
        Assert.False(await Passes<CustomerDocumentDeliveriesController>(action, ApplicationRoles.Manager));
    }

    /// <summary>
    /// /customers shows the WhatsApp numbers panel to <c>UserRoles.CustomerWhatsAppRoles</c>, and every
    /// one of them must be able to keep the register it shows.
    /// </summary>
    [Theory]
    [InlineData(nameof(CustomerWhatsAppContactsController.GetContacts))]
    [InlineData(nameof(CustomerWhatsAppContactsController.GetRegister))]
    [InlineData(nameof(CustomerWhatsAppContactsController.GetDetail))]
    [InlineData(nameof(CustomerWhatsAppContactsController.Save))]
    [InlineData(nameof(CustomerWhatsAppContactsController.Update))]
    [InlineData(nameof(CustomerWhatsAppContactsController.OptOut))]
    [InlineData(nameof(CustomerWhatsAppContactsController.Recheck))]
    [InlineData(nameof(CustomerWhatsAppContactsController.Remove))]
    public async Task The_roles_shown_customers_whatsapp_numbers_can_keep_them(string action)
    {
        foreach (var role in WebRoles(ShopInventory.Web.Data.UserRoles.CustomerWhatsAppRoles))
        {
            Assert.True(
                await Passes<CustomerWhatsAppContactsController>(action, role),
                $"{role} is shown the WhatsApp numbers on /customers but the API refuses {action}.");
        }

        Assert.False(await Passes<CustomerWhatsAppContactsController>(action, ApplicationRoles.Manager));
    }

    /// <summary>
    /// /warehouse-stock reads each DIS and CM warehouse's stock rows and, for the item picked, its
    /// batches. Neither endpoint carries a permission of its own, only the ApiAccess role gate, so every
    /// role the page admits must be in that gate and pass whatever permission the action may gain.
    /// </summary>
    [Theory]
    [InlineData(typeof(StockController), nameof(StockController.GetStockInWarehouse))]
    [InlineData(typeof(StockController), nameof(StockController.GetStockInWarehousePaged))]
    [InlineData(typeof(ProductController), nameof(ProductController.GetProductBatchesInWarehouse))]
    public async Task Every_role_the_warehouse_stock_page_admits_can_read_it(Type controller, string action)
    {
        var policy = controller.GetCustomAttributes<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>(inherit: true)
            .Select(attribute => attribute.Policy)
            .Single();
        Assert.Equal("ApiAccess", policy);

        var method = controller
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Single(candidate => candidate.Name == action);
        Assert.Empty(method.GetCustomAttributes<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>(inherit: true));

        foreach (var role in PageRoles("ShopInventory.Web.Components.Pages.WarehouseStock"))
        {
            Assert.Contains(role, ApplicationRoles.ApiAccessRoles);
            Assert.True(
                await PassesPermissions(controller, method, role),
                $"{role} can open /warehouse-stock but the API refuses {action}.");
        }
    }

    /// <summary>The non-Admin roles in a Web role list such as <c>UserRoles.DocumentWhatsAppRoles</c>.</summary>
    private static string[] WebRoles(string roleList) => roleList
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(role => role != ApplicationRoles.Admin)
        .ToArray();

    /// <summary>The non-Admin roles a compiled Web page admits, read off its [Authorize] attribute.</summary>
    internal static string[] PageRoles(string pageTypeName)
    {
        var page = typeof(ShopInventory.Web.Data.UserRoles).Assembly.GetType(pageTypeName);
        Assert.NotNull(page);

        var authorize = page!.GetCustomAttributes<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>(inherit: true).Single();
        var roles = authorize.Roles!
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(role => role != ApplicationRoles.Admin)
            .ToArray();

        Assert.NotEmpty(roles);
        return roles;
    }

    /// <summary>
    /// Whether every [RequirePermission] on the action lets a user with the role's default permissions
    /// through, answered by the filter itself.
    /// </summary>
    internal static async Task<bool> Passes<TController>(string actionName, string role)
    {
        var action = typeof(TController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Single(method => method.Name == actionName);

        Assert.NotEmpty(typeof(TController).GetCustomAttributes<RequirePermissionAttribute>(inherit: true)
            .Concat(action.GetCustomAttributes<RequirePermissionAttribute>(inherit: true)));

        return await PassesPermissions(typeof(TController), action, role);
    }

    /// <summary>
    /// Whether every [RequirePermission] on the controller and the action lets the role's default
    /// permissions through. True when there is none.
    /// </summary>
    internal static async Task<bool> PassesPermissions(Type controller, MethodInfo action, string role)
    {
        var attributes = controller.GetCustomAttributes<RequirePermissionAttribute>(inherit: true)
            .Concat(action.GetCustomAttributes<RequirePermissionAttribute>(inherit: true))
            .ToArray();

        foreach (var attribute in attributes)
        {
            var context = FilterContextFor(role);
            await attribute.OnAuthorizationAsync(context);
            if (context.Result is not null)
            {
                return false;
            }
        }

        return true;
    }

    private static AuthorizationFilterContext FilterContextFor(string role)
    {
        var userId = Guid.NewGuid();
        var defaults = Permission.GetDefaultPermissionsForRole(role);

        var services = new ServiceCollection();
        services.AddSingleton(StubProxy.For<IUserManagementService>((method, args) =>
            method.Name == nameof(IUserManagementService.GetEffectivePermissionsAsync) && (Guid)args![0]! == userId
                ? Task.FromResult(defaults)
                : throw new InvalidOperationException($"IUserManagementService.{method.Name} was not expected to be called.")));

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(ClaimTypes.Role, role)],
            authenticationType: "Bearer");

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
            RequestServices = services.BuildServiceProvider()
        };

        return new AuthorizationFilterContext(new ActionContext(httpContext, new RouteData(), new ActionDescriptor()), []);
    }
}
