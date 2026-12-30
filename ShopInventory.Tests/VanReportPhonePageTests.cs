using System.Collections;
using System.Reflection;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using ShopInventory.Web.Components;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;
using VanSalesCoverage = ShopInventory.Web.Components.Pages.VanSalesCoverage;

namespace ShopInventory.Tests;

/// <summary>
/// The van reports on a phone, where the period bar and the filters are a sheet: what the button that opens it says,
/// what it counts, and what its Clear puts back.
/// </summary>
public sealed class VanReportPhonePageTests
{
    private static readonly DateTime First = new(2026, 12, 1);
    private static readonly DateTime Last = new(2026, 12, 30);

    // ── The period, on the button that opens the sheet ──────────────────────

    /// <summary>The button names the figures under it. New dates in the boxes are not those until the report is run.</summary>
    [Fact]
    public async Task The_period_button_says_what_is_on_screen_and_not_what_is_in_the_boxes()
    {
        await using var sheet = await OpenSheetAsync(new()
        {
            ["From"] = First.AddMonths(-3), ["To"] = Last, ["ShownFrom"] = First, ["ShownTo"] = Last
        });

        Assert.Equal(VanReportPeriod.Describe(First, Last), sheet.Get("PeriodShown"));
        Assert.Contains($"Period: </span>{VanReportPeriod.Describe(First, Last)}", sheet.Html);
    }

    [Fact]
    public async Task Before_a_report_has_run_the_button_says_the_period_it_will_run_for()
    {
        await using var chosen = await OpenSheetAsync(new() { ["From"] = First, ["To"] = Last });
        await using var empty = await OpenSheetAsync(new() { ["From"] = First });

        Assert.Equal(VanReportPeriod.Describe(First, Last), chosen.Get("PeriodShown"));
        Assert.Equal("Choose a period", empty.Get("PeriodShown"));
    }

    /// <summary>A page with nothing to filter by has the one button, across the screen, and a sheet that is named for it.</summary>
    [Theory]
    [InlineData(false, "Period")]
    [InlineData(true, "Period and filters")]
    public async Task The_sheet_is_named_for_what_is_in_it(bool hasFilters, string title)
    {
        var parameters = new Dictionary<string, object> { ["From"] = First, ["To"] = Last };
        if (hasFilters) parameters["ChildContent"] = (RenderFragment)(builder => builder.AddContent(0, "All routes"));

        await using var sheet = await OpenSheetAsync(parameters);

        Assert.Contains($"<h2>{title}</h2>", sheet.Html);
        Assert.Equal(!hasFilters, sheet.Html.Contains("vrb-open is-only"));
        Assert.Equal(hasFilters, sheet.Html.Contains("All routes"));
    }

    [Fact]
    public async Task Running_the_report_puts_the_sheet_away()
    {
        var runs = 0;
        await using var sheet = await OpenSheetAsync(new()
        {
            ["From"] = First, ["To"] = Last, ["OnRun"] = EventCallback.Factory.Create(this, () => { runs++; })
        });
        sheet.Set("open", true);
        Assert.Contains("nfs is-open", await sheet.DrawAsync());

        Assert.DoesNotContain("nfs is-open", await sheet.PressAsync("RunAsync"));
        Assert.Equal(1, runs);
    }

    /// <summary>The boxes stand in a component of their own now, so a date typed in one has to reach the page through it.</summary>
    [Fact]
    public async Task A_date_in_the_boxes_reaches_the_page()
    {
        DateTime? from = null, to = null;
        await using var sheet = await OpenSheetAsync(new()
        {
            ["From"] = First, ["To"] = Last,
            ["FromChanged"] = EventCallback.Factory.Create<DateTime?>(this, value => { from = value; }),
            ["ToChanged"] = EventCallback.Factory.Create<DateTime?>(this, value => { to = value; })
        });

        await sheet.PressAsync("OnFromChangedAsync", First.AddDays(4));
        await sheet.PressAsync("OnToChangedAsync", First.AddDays(9));

        Assert.Equal((First.AddDays(4), First.AddDays(9)), (from, to));
    }

    // ── Clear ───────────────────────────────────────────────────────────────

    /// <summary>Clear is the only way out of a filter on a phone, so it has to undo every one the button counts.</summary>
    [Theory]
    [InlineData(typeof(VanSalesActivity), "query")]
    [InlineData(typeof(VanSalesAttendanceReport), "repFilter")]
    [InlineData(typeof(VanSalesCompliance), "selectedRouteCode", "selectedRepId")]
    [InlineData(typeof(VanSalesCoverage), "selectedRouteCode", "selectedLapseDays", "selectedGranularity")]
    [InlineData(typeof(AdrPerformance), "selectedAdrId")]
    [InlineData(typeof(OrderConversion), "selectedRole", "selectedRepId")]
    [InlineData(typeof(VanStock), "selectedDeadStockDays")]
    [InlineData(typeof(VanReplenishment), "selectedVan", "selectedDepot")]
    [InlineData(typeof(VanSalesPerformance), "selectedRouteCode", "selectedRepId")]
    [InlineData(typeof(VanDailyTruckReport))]
    [InlineData(typeof(VanSalesManagementReport))]
    public Task Clear_puts_back_what_the_page_opened_on(Type page, params string[] filters) =>
        (Task)typeof(VanReportPhonePageTests).GetMethod(nameof(ClearPutsBackAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(page).Invoke(null, [filters])!;

    private static async Task ClearPutsBackAsync<TPage>(string[] filters) where TPage : IComponent
    {
        await using var page = await OpenReportAsync<TPage>();
        string[] fields = ["fromDate", "toDate", .. filters];
        var opened = fields.Select(page.Get).ToArray();
        Assert.IsType<DateTime>(opened[0]);
        Assert.IsType<DateTime>(opened[1]);

        page.Set("fromDate", First.AddYears(-2));
        page.Set("toDate", First.AddYears(-1));
        foreach (var filter in filters) page.Set(filter, "7");
        await page.PressAsync("ResetAsync");

        Assert.Equal(opened, fields.Select(page.Get).ToArray());
    }

    [Theory]
    [InlineData(typeof(VanSalesCompliance), "selectedRouteCode", "selectedRepId")]
    [InlineData(typeof(VanSalesCoverage), "selectedRouteCode", "selectedLapseDays", "selectedGranularity")]
    [InlineData(typeof(OrderConversion), "selectedRole", "selectedRepId")]
    [InlineData(typeof(VanStock), "selectedDeadStockDays")]
    [InlineData(typeof(VanReplenishment), "selectedVan", "selectedDepot")]
    public Task The_filter_button_counts_each_filter_and_none_when_the_page_opens(Type page, params string[] filters) =>
        (Task)typeof(VanReportPhonePageTests).GetMethod(nameof(CountsEachAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(page).Invoke(null, [filters])!;

    private static async Task CountsEachAsync<TPage>(string[] filters) where TPage : IComponent
    {
        await using var page = await OpenReportAsync<TPage>();
        Assert.Equal(0, page.Get("ActiveFilterCount"));

        for (var set = 0; set < filters.Length; set++)
        {
            page.Set(filters[set], "7");
            Assert.Equal(set + 1, page.Get("ActiveFilterCount"));
        }
    }

    // ── The sales breakdown, whose bar is not the shared one ────────────────

    [Fact]
    public async Task Clearing_the_breakdown_goes_back_to_thirty_days_and_every_shop()
    {
        await using var page = await OpenReportAsync<DesktopSalesReport>();
        Assert.Equal(0, page.Get("FieldsSet"));
        page.Set("fromDate", First.AddYears(-2));
        page.Set("toDate", First.AddYears(-1));
        page.Set("warehouse", "KEF01");
        page.Set("partner", "HIL001");
        Assert.Equal(2, page.Get("FieldsSet"));

        await page.PressAsync("ResetFieldsAsync");

        Assert.Equal(DateTime.Today.AddDays(-29), page.Get("fromDate"));
        Assert.Equal(DateTime.Today, page.Get("toDate"));
        Assert.Equal(0, page.Get("FieldsSet"));
    }

    // ── What a period could not answer ──────────────────────────────────────

    /// <summary>It is one line until it is opened, on a phone; a desktop shows the list either way, so it is always drawn.</summary>
    [Fact]
    public async Task What_a_period_could_not_answer_is_drawn_only_when_there_is_something()
    {
        await using var some = await Host<VanReportCaveats>.OpenAsync("Admin", _ => { }, new() { ["Items"] = new[] { "6 sales name no shop." } });
        await using var none = await Host<VanReportCaveats>.OpenAsync("Admin", _ => { }, new() { ["Items"] = Array.Empty<string>() });

        Assert.Contains("aria-expanded=\"false\"", some.Html);
        Assert.Contains("<li>6 sales name no shop.</li>", some.Html);
        Assert.DoesNotContain("vsp-caveats", none.Html);

        some.Set("open", true);
        Assert.Contains("aria-expanded=\"true\"", await some.DrawAsync());
    }

    /// <summary>Takings in two currencies take two lines on a phone, and the break must not part an amount from its currency.</summary>
    [Fact]
    public void An_amount_is_never_parted_from_its_currency()
    {
        var says = (string)typeof(VanSalesCoverage).GetMethod("MoneyList", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new List<VanSalesMoney> { new() { Currency = "USD", Gross = 7134.14m }, new() { Currency = "ZiG", Gross = 547.94m } }])!;

        Assert.Equal(["USD\u00a07,134.14,", "ZiG\u00a0547.94"], says.Split(' '));
    }

    // ── Pages with nothing behind them ──────────────────────────────────────

    private static Task<Host<VanReportPeriodSheet>> OpenSheetAsync(Dictionary<string, object> parameters) =>
        Host<VanReportPeriodSheet>.OpenAsync("Admin", _ => { }, parameters);

    /// <summary>A report whose figures cannot be read, which each of these pages says instead of drawing them.</summary>
    private static Task<Host<TPage>> OpenReportAsync<TPage>() where TPage : IComponent => Host<TPage>.OpenAsync("Admin", services =>
    {
        services.AddSingleton(ListsOnly<IVanSalesReportService>());
        services.AddSingleton(ListsOnly<IVanSalesAttendanceService>());
        services.AddSingleton(StubProxy.Unused<IInventoryTransferService>());
        services.AddSingleton(StubProxy.Unused<IReportExportService>());
        services.AddSingleton(StubProxy.Unused<IEmailService>());
        services.AddSingleton(StubProxy.Unused<IAppSettingsService>());
        services.AddSingleton(StubProxy.Unused<IPushNotificationClientService>());
        services.AddSingleton(StubProxy.Unused<IAuditService>());
        services.AddSingleton(StubProxy.Unused<ISnackbar>());
        services.AddSingleton(StubProxy.Unused<IMediator>());
        services.AddSingleton(Nothing<IMasterDataCacheService>());
        services.AddSingleton(new PageLifetime());
    });

    /// <summary>Answers the lists the pickers are filled from with empty ones, and a report with nothing, as a failed read does.</summary>
    private static T ListsOnly<T>() where T : class => StubProxy.For<T>((method, _) =>
    {
        var answer = method.ReturnType.GetGenericArguments()[0];
        var list = answer.IsGenericType && typeof(IList).IsAssignableFrom(answer);
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(answer)
            .Invoke(null, [list || answer.IsValueType ? Activator.CreateInstance(answer) : null]);
    });
}
