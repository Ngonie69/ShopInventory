using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using ShopInventory.Controllers;
using ShopInventory.Models;

namespace ShopInventory.Tests;

/// <summary>
/// A shop till — a TillOperator, or a Cashier bound to a shop — reads a sale's credits and asks the
/// office for one, and raises, continues, reconciles, approves and declines none.
/// </summary>
/// <remarks>
/// The till side of <see cref="CashierDesktopSaleCreditAccessTests"/>, which still pins that a cashier
/// reaches none of the credit writes on the two credit controllers. The asking and the deciding live on
/// a third, <see cref="DesktopCreditRequestsController"/>, and its writes are swept here the same way:
/// every one refuses the till roles except the single named one that asks.
/// </remarks>
public sealed class TillCreditRequestAccessTests
{
    private static readonly Type[] CreditControllers =
    [
        typeof(DesktopCreditNotesController),
        typeof(DesktopCreditNoteListController),
        typeof(DesktopCreditRequestsController)
    ];

    private static readonly string[] TillRoles = [ApplicationRoles.TillOperator, ApplicationRoles.Cashier];

    [Theory]
    [InlineData(nameof(DesktopCreditNotesController.List))]
    [InlineData(nameof(DesktopCreditNotesController.Prepare))]
    public void A_till_reads_a_sales_credits_and_its_form(string actionName)
    {
        var roles = ActionRoles(typeof(DesktopCreditNotesController), Action(typeof(DesktopCreditNotesController), actionName));

        Assert.Contains(ApplicationRoles.TillOperator, roles);
        Assert.Contains(ApplicationRoles.Cashier, roles);
    }

    [Fact]
    public void A_till_asks_and_nobody_else_does()
    {
        var roles = ActionRoles(typeof(DesktopCreditRequestsController),
            Action(typeof(DesktopCreditRequestsController), nameof(DesktopCreditRequestsController.RequestCredit)));

        Assert.Equal(TillRoles.Order(StringComparer.Ordinal), roles.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(nameof(DesktopCreditRequestsController.Approve))]
    [InlineData(nameof(DesktopCreditRequestsController.Decline))]
    public void Only_an_administrator_decides(string actionName)
    {
        var roles = ActionRoles(typeof(DesktopCreditRequestsController), Action(typeof(DesktopCreditRequestsController), actionName));

        Assert.Equal(new[] { ApplicationRoles.Admin }, roles);
    }

    /// <summary>Swept rather than named, so a write added later that admits a till fails here.</summary>
    [Theory]
    [InlineData(ApplicationRoles.TillOperator)]
    [InlineData(ApplicationRoles.Cashier)]
    [InlineData(ApplicationRoles.Manager)]
    public void A_till_reaches_no_credit_write_but_the_request(string role)
    {
        var writes = CreditControllers.SelectMany(WriteActions)
            .Where(w => w.Action.Name != nameof(DesktopCreditRequestsController.RequestCredit))
            .ToList();
        Assert.Contains(writes, w => w.Action.Name == nameof(DesktopCreditNotesController.Create));
        Assert.Contains(writes, w => w.Action.Name == nameof(DesktopCreditNotesController.Continue));
        Assert.Contains(writes, w => w.Action.Name == nameof(DesktopCreditNotesController.Reconcile));
        Assert.Contains(writes, w => w.Action.Name == nameof(DesktopCreditRequestsController.Approve));
        Assert.Contains(writes, w => w.Action.Name == nameof(DesktopCreditRequestsController.Decline));

        foreach (var (controller, action) in writes)
        {
            var roles = ActionRoles(controller, action);
            Assert.True(roles.Length > 0, $"{controller.Name}.{action.Name} has no role gate, so a till reaches it.");
            Assert.DoesNotContain(role, roles);
        }
    }

    /// <summary>The roles that credited before still do, and still cannot ask: they credit directly.</summary>
    [Theory]
    [InlineData(ApplicationRoles.Admin)]
    [InlineData(ApplicationRoles.ApiUser)]
    [InlineData(ApplicationRoles.CartVendor)]
    public void The_crediting_roles_are_unchanged(string role)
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

        Assert.DoesNotContain(role, ActionRoles(typeof(DesktopCreditRequestsController),
            Action(typeof(DesktopCreditRequestsController), nameof(DesktopCreditRequestsController.RequestCredit))));
    }

    /// <summary>The routes the till is built against.</summary>
    [Theory]
    [InlineData(nameof(DesktopCreditRequestsController.RequestCredit), "api/DesktopIntegration/sales/{reference}/credit-notes/requests")]
    [InlineData(nameof(DesktopCreditRequestsController.Approve), "api/DesktopIntegration/credit-notes/{id:guid}/approve")]
    [InlineData(nameof(DesktopCreditRequestsController.Decline), "api/DesktopIntegration/credit-notes/{id:guid}/decline")]
    public void The_routes_are_the_contract(string actionName, string route)
    {
        var controller = typeof(DesktopCreditRequestsController);
        var prefix = controller.GetCustomAttribute<RouteAttribute>()!.Template;
        var post = Action(controller, actionName).GetCustomAttribute<HttpPostAttribute>()!.Template;

        Assert.Equal(route, $"{prefix}/{post}");
    }

    private static MethodInfo Action(Type controller, string name) => controller
        .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Single(method => method.Name == name);

    private static IEnumerable<(Type Controller, MethodInfo Action)> WriteActions(Type controller) => controller
        .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Where(method => method.GetCustomAttributes<HttpMethodAttribute>()
            .SelectMany(verb => verb.HttpMethods)
            .Any(verb => verb is "POST" or "PUT" or "PATCH" or "DELETE"))
        .Select(method => (controller, method));

    /// <summary>The roles every [Authorize(Roles)] on the controller and the action demand: their intersection.</summary>
    private static string[] ActionRoles(Type controller, MethodInfo action)
    {
        var gates = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(action.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
            .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Roles))
            .Select(attribute => attribute.Roles!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToList();

        return gates.Count == 0 ? [] : gates.Aggregate((left, right) => left.Intersect(right).ToArray());
    }
}
