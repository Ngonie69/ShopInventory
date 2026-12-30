using System.Collections;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;

namespace ShopInventory.Tests;

/// <summary>
/// What user management, business partners and live transactions say on a phone in words of its own, because a
/// desktop says it with a column, a badge or a tip that a phone has no room or no hover for.
/// </summary>
public sealed class StaffPhonePageTests
{
    // ── User management: a row is one button, and what it opens is the menu ─

    [Fact]
    public async Task A_tap_on_a_user_offers_what_the_row_does_on_a_desktop()
    {
        await using var page = await OpenUsersAsync(UserRoles.Admin, User(locked: true));

        var html = await page.PressAsync("OpenFromRow", Row(page));
        var sheet = html[html.IndexOf("um-sheet-head", StringComparison.Ordinal)..];

        Assert.Contains("role=\"dialog\"", html);
        Assert.Contains("Cashier + Merchandiser · Locked · 2FA on · password change due", sheet);
        foreach (var offered in new[] { "Unlock Account", "Edit user", "Manage permissions", "Reset 2FA", "Reset Password", "Deactivate User", "Delete User" })
        {
            Assert.Contains(offered, sheet);
        }

        // It is due already, so there is nothing to require.
        Assert.DoesNotContain("Require Password Change", sheet);

        Assert.DoesNotContain("um-sheet-head", await page.PressAsync("CloseActionMenu"));
    }

    /// <summary>A POD operator's rows have the one action, so there is no menu to choose it from.</summary>
    [Fact]
    public async Task A_tap_on_a_driver_opens_the_form_for_a_pod_operator()
    {
        await using var page = await OpenUsersAsync(UserRoles.PodOperator, User(locked: false));

        var html = await page.PressAsync("OpenFromRow", Row(page));

        Assert.Contains("Edit till.one", html);
        Assert.DoesNotContain("um-dropdown-menu", html);
        Assert.DoesNotContain("Manage permissions", html);
    }

    /// <summary>The tab said how many rows were on the page, which with 28 users was 20.</summary>
    [Fact]
    public async Task The_user_count_is_of_every_user_and_not_of_the_page()
    {
        await using var page = await OpenUsersAsync(UserRoles.Admin, User(locked: false));

        var html = await page.DrawAsync();

        Assert.Contains("<span class=\"um-tab-count\">28</span>", html);
        Assert.Contains("1–1 of 28", html);
    }

    [Fact]
    public async Task The_filter_button_counts_the_filters_in_its_sheet_and_not_the_search_beside_it()
    {
        await using var page = await OpenUsersAsync(UserRoles.Admin, User(locked: false));

        page.Set("searchTerm", "till");
        Assert.Equal(0, page.Get("ActiveFilterCount"));

        page.Set("roleFilter", "Cashier");
        page.Set("statusFilter", "active");
        Assert.Equal(2, page.Get("ActiveFilterCount"));

        // A POD operator's list is held to drivers, which is not a filter of theirs.
        page.Set("currentUserRole", UserRoles.PodOperator);
        Assert.Equal(1, page.Get("ActiveFilterCount"));
    }

    // ── Business partners: which way a balance runs ─────────────────────────

    [Theory]
    [InlineData("cCustomer", 120.50, "Owes us", "Balance owed")]
    [InlineData("C", -74, "In credit", "Balance, in credit")]
    [InlineData("cCustomer", 0, "Settled", "Balance, settled")]
    [InlineData("cSupplier", 120.50, "Supplier", "Balance")]
    [InlineData("S", -74, "Supplier", "Balance")]
    public void A_balance_says_which_way_it_runs_for_a_customer_only(string type, double balance, string meaning, string heading)
    {
        var partner = new BusinessPartnerDto { CardType = type, Balance = (decimal)balance };

        Assert.Equal(meaning, Customers.BalanceMeaning(partner));
        Assert.Equal(heading, Customers.BalanceHeading(partner));
    }

    [Theory]
    [InlineData("0771 234 567", null, "tel:0771234567")]
    [InlineData("+263 (24) 270-0123", null, "tel:+263242700123")]
    [InlineData("024 270 0123 / 0771 234 567", null, "tel:0242700123")]
    [InlineData("n/a", "0771 234 567", "tel:0771234567")]
    [InlineData("ext 12", null, null)]
    [InlineData(null, null, null)]
    public void Call_dials_the_first_number_that_can_be_dialled(string? phone1, string? phone2, string? link) =>
        Assert.Equal(link, Customers.PhoneLink(new BusinessPartnerDto { Phone1 = phone1, Phone2 = phone2 }));

    // ── Live transactions: an hour read out ─────────────────────────────────

    [Theory]
    [InlineData(9, 42, 0, false, false, "09:00, 42 sales")]
    [InlineData(9, 1, 1, false, false, "09:00, 1 sale, 1 open failure")]
    [InlineData(14, 1200, 3, true, false, "14:00, 1,200 sales so far, 3 open failures")]
    [InlineData(20, 0, 0, false, true, "Nothing yet today")]
    public void An_hour_is_read_out_in_words(int hour, int sales, int failures, bool current, bool future, string reading)
    {
        var bar = Activator.CreateInstance(typeof(LiveTransactions).GetNestedType("HourBar", BindingFlags.NonPublic)!, hour, sales, failures, current, future);

        Assert.Equal(reading, typeof(LiveTransactions).GetMethod("HourReading", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [bar]));
    }

    // ── Made-up rows ────────────────────────────────────────────────────────

    private static UserModel User(bool locked) => new()
    {
        Id = Guid.NewGuid(), Username = "till.one", Email = "till.one@example.com", Role = "Cashier", AdditionalRoles = ["Merchandiser"],
        IsActive = true, IsLockedOut = locked, TwoFactorEnabled = true, MustChangePassword = true
    };

    private static object Row(Host<UserManagement> page) => ((IList)page.Get("users")!)[0]!;

    private static async Task<Host<UserManagement>> OpenUsersAsync(string role, UserModel user)
    {
        var page = await Host<UserManagement>.OpenAsync(role, services =>
        {
            services.AddSingleton(StubProxy.For<IUserManagementService>((method, _) =>
                method.Name == nameof(IUserManagementService.GetUsersAsync)
                    ? Task.FromResult(new UserListResponse { TotalCount = 28, TotalPages = 2, Page = 1, PageSize = 20, Items = [user] })
                    : null));
            services.AddSingleton(StubProxy.Unused<IAuditService>());
            services.AddSingleton(Nothing<IMasterDataCacheService>());
            services.AddSingleton(StubProxy.For<IAppSettingsProvider>((method, _) => method.Name == "get_PageSize" ? 20 : null));
            services.AddSingleton(StubProxy.Unused<ISnackbar>());
            services.AddSingleton(StubProxy.Unused<IVanSalesReportService>());
            services.AddSingleton(StubProxy.Unused<IShopService>());
        });

        // The page reads its list after it is first drawn, which a static renderer does not get to.
        page.Set("currentUserRole", role);
        await page.PressAsync("LoadUsers");
        return page;
    }
}
