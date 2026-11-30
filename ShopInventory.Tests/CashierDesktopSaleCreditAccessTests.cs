using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Routing;
using ShopInventory.Controllers;
using ShopInventory.Models;
using ShopInventory.Web.Data;
using static ShopInventory.Tests.WebPageGatePermissionAlignmentTests;

namespace ShopInventory.Tests;

/// <summary>
/// A cashier reads the sales the shops' tills, the vending depots and the vans make, and credits none of
/// them (2026-11-30). Posting and fiscalising those sales stay the cashier's.
/// </summary>
/// <remarks>
/// Pinned on both sides, because each alone has let a role through before: the API's role gates on the
/// credit writes, the Web's <see cref="UserRoles.DesktopSaleCreditRoles"/> that decides who is offered the
/// credit form, and the page gates that let a cashier in to read. The credit writes are swept rather
/// than named, so a new one copied from a list that still names Cashier fails here.
/// </remarks>
public sealed class CashierDesktopSaleCreditAccessTests
{
    /// <summary>The controllers that raise, continue or chase a credit against a till, vending or van sale.</summary>
    private static readonly Type[] CreditControllers =
    [
        typeof(DesktopCreditNotesController),
        typeof(DesktopCreditNoteListController)
    ];

    [Fact]
    public void A_cashier_is_refused_every_write_on_a_sales_credits()
    {
        var writes = CreditControllers.SelectMany(WriteActions).ToList();
        Assert.NotEmpty(writes);

        foreach (var (controller, action) in writes)
        {
            var roles = ActionRoles(controller, action);
            Assert.True(roles.Length > 0, $"{controller.Name}.{action.Name} has no role gate, so a cashier reaches it.");
            Assert.DoesNotContain(ApplicationRoles.Cashier, roles);
            Assert.DoesNotContain(ApplicationRoles.Manager, roles);
        }
    }

    /// <summary>The negative control: the roles that raised credits before still do.</summary>
    [Theory]
    [InlineData(ApplicationRoles.Admin)]
    [InlineData(ApplicationRoles.ApiUser)]
    [InlineData(ApplicationRoles.CartVendor)]
    public void The_other_crediting_roles_still_raise_and_continue_a_credit(string role)
    {
        foreach (var name in new[]
                 {
                     nameof(DesktopCreditNotesController.Create),
                     nameof(DesktopCreditNotesController.Reconcile),
                     nameof(DesktopCreditNotesController.Continue)
                 })
        {
            Assert.Contains(role, ActionRoles(typeof(DesktopCreditNotesController), Action(typeof(DesktopCreditNotesController), name)));
        }
    }

    /// <summary>What the credit dialog and the credits list read, which a cashier still opens to read.</summary>
    [Theory]
    [InlineData(typeof(DesktopCreditNotesController), nameof(DesktopCreditNotesController.List))]
    [InlineData(typeof(DesktopCreditNotesController), nameof(DesktopCreditNotesController.Prepare))]
    [InlineData(typeof(DesktopCreditNoteListController), nameof(DesktopCreditNoteListController.List))]
    public void A_cashier_still_reads_a_sales_credits(Type controller, string actionName)
    {
        Assert.Contains(ApplicationRoles.Cashier, ActionRoles(controller, Action(controller, actionName)));
    }

    /// <summary>Taking the credit away takes nothing else: posting and fiscalising stay the cashier's.</summary>
    [Theory]
    [InlineData(nameof(DesktopIntegrationController.PostDesktopSaleToSap))]
    [InlineData(nameof(DesktopIntegrationController.RetryDesktopSaleFiscalisation))]
    [InlineData(nameof(DesktopIntegrationController.PostDesktopSalesToSap))]
    [InlineData(nameof(DesktopIntegrationController.ConsolidateDailySales))]
    public void A_cashier_still_posts_and_fiscalises_a_sale(string actionName)
    {
        var controller = typeof(DesktopIntegrationController);
        Assert.Contains(ApplicationRoles.Cashier, ActionRoles(controller, Action(controller, actionName)));
        Assert.Contains(ApplicationRoles.Cashier, Split(UserRoles.DesktopSaleWriteRoles));
    }

    /// <summary>
    /// The list /desktop-sales reads. It has no role gate of its own and no permission filter; the
    /// controller's ApiAccess policy and DesktopSalesReadScope decide it, and both admit a cashier.
    /// </summary>
    [Fact]
    public async Task A_cashier_passes_the_sale_list_behind_shop_and_vending_sales()
    {
        var controller = typeof(DesktopIntegrationController);
        var action = Action(controller, nameof(DesktopIntegrationController.GetDesktopSales));

        var roles = ActionRoles(controller, action);
        Assert.True(roles.Length == 0 || roles.Contains(ApplicationRoles.Cashier));
        Assert.True(await PassesPermissions(controller, action, ApplicationRoles.Cashier));
    }

    // ---- The Web ---------------------------------------------------------------------------------

    [Fact]
    public void The_web_offers_the_credit_form_to_no_cashier_or_manager()
    {
        var roles = Split(UserRoles.DesktopSaleCreditRoles);

        Assert.DoesNotContain(UserRoles.Cashier, roles);
        Assert.DoesNotContain(UserRoles.Manager, roles);
    }

    /// <summary>
    /// The cross-project pin. A role the Web offers the form to that the API refuses is a button that
    /// submits into a 403; a staff role the API admits that the Web leaves out is a credit nobody can
    /// raise from the page. ApiUser is the integration key, which signs in to no page.
    /// </summary>
    [Fact]
    public void The_web_credit_roles_are_the_api_credit_writers()
    {
        var api = ActionRoles(typeof(DesktopCreditNotesController),
                Action(typeof(DesktopCreditNotesController), nameof(DesktopCreditNotesController.Create)))
            .Where(role => role != ApplicationRoles.ApiUser)
            .Order(StringComparer.Ordinal);

        Assert.Equal(api, Split(UserRoles.DesktopSaleCreditRoles).Order(StringComparer.Ordinal));
    }

    /// <summary>Every page that lists till, vending or van sales, or their credits, still lets a cashier in to read.</summary>
    [Theory]
    [InlineData("DesktopSales")]
    [InlineData("VendingSales")]
    [InlineData("VendingVendorSales")]
    [InlineData("DesktopSalesReport")]
    [InlineData("ShopVendingMonthOnMonth")]
    [InlineData("VanSalesInvoices")]
    [InlineData("DesktopCreditNotes")]
    public void A_cashier_may_open_the_sales_pages(string page)
    {
        Assert.Contains(UserRoles.Cashier, PageRoles($"ShopInventory.Web.Components.Pages.{page}"));
    }

    // ---------------------------------------------------------------------------------------------

    private static string[] Split(string roles) =>
        roles.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static MethodInfo Action(Type controller, string name) => controller
        .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Single(method => method.Name == name);

    private static IEnumerable<(Type Controller, MethodInfo Action)> WriteActions(Type controller) => controller
        .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Where(method => method.GetCustomAttributes<HttpMethodAttribute>()
            .SelectMany(verb => verb.HttpMethods)
            .Any(verb => verb is "POST" or "PUT" or "PATCH" or "DELETE"))
        .Select(method => (controller, method));

    /// <summary>
    /// The roles every [Authorize(Roles)] on the controller and the action demand. Several attributes all
    /// apply, so a role must appear in each; the intersection is what gets through.
    /// </summary>
    private static string[] ActionRoles(Type controller, MethodInfo action)
    {
        var gates = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(action.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
            .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Roles))
            .Select(attribute => Split(attribute.Roles!))
            .ToList();

        return gates.Count == 0 ? [] : gates.Aggregate((left, right) => left.Intersect(right).ToArray());
    }
}
