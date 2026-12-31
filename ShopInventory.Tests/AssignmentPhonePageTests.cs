using System.Text.RegularExpressions;
using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Data;
using ShopInventory.Web.Features.UserManagement.Commands.CreateMerchandiserAccount;
using ShopInventory.Web.Features.UserManagement.Queries.GetDriverBusinessPartnerAccess;
using ShopInventory.Web.Features.UserManagement.Queries.GetManagedMerchandiserAccounts;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;
using Error = ErrorOr.Error;

namespace ShopInventory.Tests;

/// <summary>
/// The assignment pages and the G/L accounts on a phone, where lists that stand side by side on a desktop take turns:
/// which one is showing, what brings another one up, and what a phone has in place of a table's headings.
/// </summary>
public sealed class AssignmentPhonePageTests
{
    private const string AddedRoute = "ZZ TEST ROUTE";

    // ── Which shops are on which route ──────────────────────────────────────

    /// <summary>What a phone is not showing is left to wider screens, never dropped: a desktop shows all four at once.</summary>
    [Theory]
    [InlineData("Routes")]
    [InlineData("Shops")]
    [InlineData("Unassigned")]
    [InlineData("Changes")]
    public async Task A_phone_shows_the_pane_whose_tab_is_pressed_and_only_that_one(string pane)
    {
        await using var page = await OpenRoutesAsync();
        page.Set("phonePane", Enum.Parse(page.Get("phonePane")!.GetType(), pane));

        var html = await page.DrawAsync();

        Assert.Equal(pane, PressedTab(html));
        var panes = Regex.Matches(html, "<section class=\"ras-pan(?:e|el)\\b[^\"]*\"").Select(match => match.Value).ToArray();
        Assert.Equal(4, panes.Length);
        Assert.Equal(Array.IndexOf(["Routes", "Shops", "Unassigned", "Changes"], pane),
            Array.IndexOf(panes, Assert.Single(panes, classes => !classes.Contains("nmb-wide"))));
    }

    /// <summary>A phone opens on the routes, and picking one has to show its shops or the tap seems to do nothing.</summary>
    [Fact]
    public async Task Picking_a_route_opens_its_shops()
    {
        await using var page = await OpenRoutesAsync();
        Assert.Equal("Routes", PressedTab(page.Html));

        Assert.Equal("Shops", PressedTab(await page.PressAsync("SelectRoute", "BORROWDALE")));
    }

    /// <summary>A route with no shops offers to place one, from the pane that lists the shops still to be placed.</summary>
    [Fact]
    public async Task Placing_a_shop_from_an_empty_route_opens_the_unassigned_shops()
    {
        await using var page = await OpenRoutesAsync();
        await page.PressAsync("SelectRoute", "BORROWDALE");

        Assert.Equal("Unassigned", PressedTab(await page.PressAsync("FocusUnplacedAsync")));
    }

    [Fact]
    public async Task A_new_route_opens_ready_for_its_shops_and_deleting_it_goes_back_to_the_routes()
    {
        await using var page = await OpenRoutesAsync();

        Assert.Equal("Routes", PressedTab(await page.PressAsync("CreateRouteAsync")));
        Assert.Equal("Give the route a name.", page.Get("message"));

        page.Set("newRouteName", AddedRoute);
        Assert.Equal("Shops", PressedTab(await page.PressAsync("CreateRouteAsync")));
        Assert.Equal(AddedRoute, page.Get("selectedRoute"));

        Assert.Equal("Routes", PressedTab(await page.PressAsync("DeleteRouteAsync")));
        Assert.NotEqual(AddedRoute, page.Get("selectedRoute"));
    }

    // ── Driver shop access ──────────────────────────────────────────────────

    [Theory]
    [InlineData(false, "Business partners", "catalogue", "scope")]
    [InlineData(true, "In scope 1", "scope", "catalogue")]
    public async Task Driver_access_shows_one_list_at_a_time(bool scope, string tab, string shown, string left)
    {
        await using var page = await Host<DriverBusinessPartners>.OpenAsync("Admin", services => AddMediator(services, _ => new GetDriverBusinessPartnerAccessResult
        {
            Customers = [Partner("HIL001", "Hillside Superette"), Partner("BOR002", "Borrowdale Grocer")],
            AssignedCustomerCodes = ["HIL001"]
        }));
        page.Set("phoneShowsScope", scope);

        var html = await page.DrawAsync();

        Assert.Equal(tab, PressedTab(html));
        Assert.DoesNotContain("nmb-wide", Regex.Match(html, $"class=\"dsa-panel dsa-panel-{shown}[^\"]*\"").Value);
        Assert.Contains("nmb-wide", Regex.Match(html, $"class=\"dsa-panel dsa-panel-{left}[^\"]*\"").Value);
    }

    // ── Merchandiser accounts ───────────────────────────────────────────────

    /// <summary>The list is where a new account shows up, so a phone goes back to it, but only once there is one.</summary>
    [Theory]
    [InlineData(true, "Accounts 1")]
    [InlineData(false, "New account")]
    public async Task Creating_an_account_goes_back_to_the_list_unless_it_was_refused(bool created, string tab)
    {
        await using var page = await OpenMerchandisersAsync(created);
        Assert.Equal("Accounts 1", PressedTab(page.Html));
        page.Set("phoneShowsForm", true);

        Assert.Equal(tab, PressedTab(await page.PressAsync("CreateAccountAsync")));
    }

    /// <summary>The button is pinned at the bottom and the faults are marked up the page, so it says there are some.</summary>
    [Fact]
    public async Task The_pinned_button_says_how_many_details_stopped_the_account()
    {
        await using var page = await OpenMerchandisersAsync(created: true);
        var form = Assert.IsType<EditContext>(page.Get("createEditContext"));
        var faults = new ValidationMessageStore(form);
        faults.Add(form.Field(nameof(CreateMerchandiserAccountFormModel.Username)), "Username is required.");

        // Faults alone come from leaving a box while still filling the form in, which has refused nothing yet.
        Assert.DoesNotContain("Not created yet", await page.DrawAsync());

        page.Set("createRefused", true);
        Assert.Matches(@"Not created yet: 1\s+detail above to put right\.", await page.DrawAsync());

        faults.Add(form.Field(nameof(CreateMerchandiserAccountFormModel.Password)), "Password is required.");
        Assert.Matches(@"Not created yet: 2\s+details above to put right\.", await page.DrawAsync());

        faults.Clear();
        Assert.DoesNotContain("Not created yet", await page.DrawAsync());

        await page.PressAsync("ResetCreateForm");
        Assert.False((bool)page.Get("createRefused")!);
    }

    // ── G/L accounts ────────────────────────────────────────────────────────

    /// <summary>A phone has no table headings to press, so this list is the only way there to change the order.</summary>
    [Theory]
    [InlineData("Code+", "Code", "100,200,300")]
    [InlineData("Name+", "Name, A to Z", "300,100,200")]
    [InlineData("Balance-", "Balance, highest first", "200,300,100")]
    [InlineData("Balance+", "Balance, lowest first", "100,300,200")]
    public async Task Sort_by_puts_the_accounts_in_the_order_it_names(string choice, string says, string order)
    {
        await using var page = await OpenAccountsAsync();

        var html = await page.PressAsync("PickSort", choice);

        Assert.Equal(choice, page.Get("SortChoice"));
        Assert.Equal(order, string.Join(",", Regex.Matches(html, "<span class=\"ops-code\">(.*?)</span>").Select(code => code.Groups[1].Value)));
        Assert.Matches($"id=\"gl-sort\"(?s:.)*?{Regex.Escape(says)}", html);
    }

    /// <summary>The search box is on the page itself, so the sheet neither counts what is in it nor clears it.</summary>
    [Fact]
    public async Task The_account_filters_are_counted_and_cleared_without_touching_the_search()
    {
        await using var page = await OpenAccountsAsync();
        page.Set("searchTerm", "sales");
        Assert.Equal(0, page.Get("SheetFilterCount"));
        page.Set("selectedAccountType", "at_Revenues");
        Assert.Equal(1, page.Get("SheetFilterCount"));
        page.Set("selectedCurrency", "USD");
        Assert.Equal(2, page.Get("SheetFilterCount"));

        await page.PressAsync("ClearSheetFilters");

        Assert.Equal(0, page.Get("SheetFilterCount"));
        Assert.Equal("sales", page.Get("searchTerm"));
        Assert.Equal(["100", "200"], ((List<GLAccountDto>)page.Get("filteredAccounts")!).Select(account => account.Code));
    }

    // ── Pages with made-up lists behind them ────────────────────────────────

    /// <summary>What the pressed tab says, with its count beside it closed up to one space.</summary>
    internal static string PressedTab(string html)
    {
        var tabs = Regex.Match(html, "<div class=\"nmb-tabs.*?</div>", RegexOptions.Singleline).Value;
        var pressed = Assert.Single(Regex.Matches(tabs, "<button[^>]*aria-pressed=\"true\"[^>]*>(.*?)</button>", RegexOptions.Singleline));
        var words = Regex.Replace(Regex.Replace(pressed.Groups[1].Value, "<span class=\"ras-tab-n\">.*?</span>", ""), "<[^>]*>", "");
        return Regex.Replace(words, @"\s+", " ").Trim();
    }

    private static BusinessPartnerDto Partner(string code, string name) => new() { CardCode = code, CardName = name };

    /// <summary>The workbook's own routes, with whatever is added kept for as long as the page is open.</summary>
    private static Task<Host<RouteAssignments>> OpenRoutesAsync() => Host<RouteAssignments>.OpenAsync("Admin", services =>
    {
        var added = new List<CustomDeliveryRoute>();
        services.AddSingleton(StubProxy.For<IDeliveryRouteDirectory>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IDeliveryRouteDirectory.GetStateAsync):
                    return Task.FromResult(new RouteState([], [.. added]));
                case nameof(IDeliveryRouteDirectory.GetShopStandingsAsync):
                    return Task.FromResult<IReadOnlyDictionary<string, ShopStanding>>(new Dictionary<string, ShopStanding>());
                case nameof(IDeliveryRouteDirectory.ListActiveShopsAsync):
                    return Task.FromResult<IReadOnlyList<UnplacedShop>>([new("ZZZ001", "A shop on no route")]);
                case nameof(IDeliveryRouteDirectory.SearchShopsAsync):
                    return Task.FromResult<IReadOnlyList<ShopCandidate>>([]);
                case nameof(IDeliveryRouteDirectory.CreateRouteAsync):
                    added.Add(new CustomDeliveryRoute { Name = (string)args![0]! });
                    return Task.CompletedTask;
                case nameof(IDeliveryRouteDirectory.DeleteRouteAsync):
                    added.RemoveAll(route => route.Name == (string)args![0]!);
                    return Task.CompletedTask;
                default:
                    return null;
            }
        }));
        services.AddSingleton(StubProxy.For<IAuditService>((_, _) => Task.CompletedTask));
    });

    private static Task<Host<CreateMerchandiserAccount>> OpenMerchandisersAsync(bool created) =>
        Host<CreateMerchandiserAccount>.OpenAsync("Admin", services => AddMediator(services, request => request switch
        {
            CreateMerchandiserAccountCommand => created ? "t.moyo" : null,
            _ => new GetManagedMerchandiserAccountsResult { Merchandisers = [new() { Id = Guid.NewGuid(), Username = "t.moyo", IsActive = true }] }
        }));

    /// <summary>
    /// Three accounts whose order differs by code, name and balance. Only the time of the last sync comes from the
    /// database, and there is none here, so what the page says about that is put aside.
    /// </summary>
    private static async Task<Host<GLAccounts>> OpenAccountsAsync()
    {
        var page = await Host<GLAccounts>.OpenAsync("Admin", services =>
        {
            services.AddSingleton(StubProxy.For<IMasterDataCacheService>((_, _) => Task.FromResult<List<GLAccountDto>>(
            [
                new() { Code = "100", Name = "Sales: cheese", AccountType = "at_Revenues", Currency = "USD", Balance = -900m, IsActive = true },
                new() { Code = "200", Name = "Sales: milk", AccountType = "at_Revenues", Currency = "ZWG", Balance = 700m, IsActive = true },
                new() { Code = "300", Name = "Diesel", AccountType = "at_Expenses", Currency = "USD", Balance = 50m, IsActive = true }
            ])));
            services.AddSingleton(StubProxy.Unused<IDbContextFactory<WebAppDbContext>>());
            services.AddSingleton(StubProxy.For<IAppSettingsProvider>((method, _) =>
                method.ReturnType == typeof(string) ? "USD" : Activator.CreateInstance(method.ReturnType)));
        });
        page.Set("errorMessage", null);
        return page;
    }

    /// <summary>Answers each request with what it is given for it, and refuses the ones given nothing.</summary>
    private static void AddMediator(IServiceCollection services, Func<object, object?> answer)
    {
        services.AddMudServices();
        services.AddSingleton(StubProxy.For<IMediator>((_, args) => (args![0], answer(args[0]!)) switch
        {
            (GetDriverBusinessPartnerAccessQuery, GetDriverBusinessPartnerAccessResult access) => Task.FromResult<ErrorOr<GetDriverBusinessPartnerAccessResult>>(access),
            (GetManagedMerchandiserAccountsQuery, GetManagedMerchandiserAccountsResult accounts) => Task.FromResult<ErrorOr<GetManagedMerchandiserAccountsResult>>(accounts),
            (CreateMerchandiserAccountCommand, string username) => Task.FromResult<ErrorOr<string>>(username),
            (CreateMerchandiserAccountCommand, null) => Task.FromResult<ErrorOr<string>>(Error.Failure(description: "Not today.")),
            _ => null
        }));
    }
}
