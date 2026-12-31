using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Data;
using ShopInventory.Web.Features.ItemVolumeConversions;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;
using Error = ErrorOr.Error;

namespace ShopInventory.Tests;

/// <summary>
/// The reports on a phone, where the period and the filters are a sheet: what its button counts, what its Clear puts
/// back, and when putting it away reads SAP again.
/// </summary>
public sealed class ReportPhonePageTests
{
    private static readonly DateTime LongAgo = new(2024, 2, 1);

    // ── What the Filters button counts, and what Clear puts back ────────────

    /// <summary>Clear is the only way out of a filter on a phone, so it has to undo every one the button counts.</summary>
    [Theory]
    [InlineData(typeof(ManagementSalesReport), "ResetFiltersAsync", "cardCode", "HIL001", "channel", "Vans")]
    [InlineData(typeof(RouteSalesReport), "ResetFiltersAsync", "selectedRouteCode", "VAN006", "dormantDays", 60)]
    [InlineData(typeof(MerchandiserPurchaseOrderReport), "ClearFiltersAsync",
        "searchTerm", "SO-2026", "selectedMerchandiserValue", "7", "attachmentFilter", "with")]
    [InlineData(typeof(OrderFulfillment), "ResetFiltersAsync", "selectedGroup", "100", "searchText", "Gouda", "lineStatusFilter", "Pending")]
    [InlineData(typeof(PodUploadReport), "ResetAdvancedFilters", "routeFilter", "North", "currencyFilter", "ZIG",
        "uploadedByFilter", "t.moyo", "uploaderRoleFilter", "Driver", "generatedLocationFilter", "Harare")]
    public Task The_filter_button_counts_each_filter_and_clear_undoes_them(Type page, string clear, params object[] filters) =>
        (Task)typeof(ReportPhonePageTests).GetMethod(nameof(CountsAndClearsAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(page).Invoke(null, [clear, filters])!;

    private static async Task CountsAndClearsAsync<TPage>(string clear, object[] filters) where TPage : IComponent
    {
        await using var page = await OpenReportAsync<TPage>();
        var set = filters.Chunk(2).Select(pair => (Name: (string)pair[0], Value: pair[1])).ToArray();
        var opened = set.Select(filter => page.Get(filter.Name)).ToArray();
        Assert.Equal(0, page.Get("FiltersSet"));

        for (var i = 0; i < set.Length; i++)
        {
            page.Set(set[i].Name, set[i].Value);
            Assert.Equal(i + 1, page.Get("FiltersSet"));
        }

        await page.PressAsync(clear);

        Assert.Equal(0, page.Get("FiltersSet"));
        Assert.Equal(opened, set.Select(filter => page.Get(filter.Name)).ToArray());
    }

    /// <summary>The period is on the button beside, so Clear takes it back to the one the page opened on as well.</summary>
    [Theory]
    [InlineData(typeof(ManagementSalesReport), "ResetFiltersAsync")]
    [InlineData(typeof(DesktopSalesBusinessReview), "ResetFieldsAsync")]
    [InlineData(typeof(MerchandiserPurchaseOrderReport), "ClearFiltersAsync")]
    [InlineData(typeof(TimesheetReport), "ClearFilters")]
    public Task Clear_goes_back_to_the_period_the_page_opened_on(Type page, string clear) =>
        (Task)typeof(ReportPhonePageTests).GetMethod(nameof(PeriodGoesBackAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(page).Invoke(null, [clear])!;

    private static async Task PeriodGoesBackAsync<TPage>(string clear) where TPage : IComponent
    {
        await using var page = await OpenReportAsync<TPage>();
        var (from, to, shown) = (page.Get("fromDate"), page.Get("toDate"), page.Get("PeriodShown"));
        Assert.Equal(VanReportPeriod.Describe(Assert.IsType<DateTime>(from), Assert.IsType<DateTime>(to)), shown);

        page.Set("fromDate", LongAgo);
        page.Set("toDate", LongAgo.AddDays(6));
        Assert.Equal("1–7 Feb 2024", page.Get("PeriodShown"));
        await page.PressAsync(clear);

        Assert.Equal((from, to, shown), (page.Get("fromDate"), page.Get("toDate"), page.Get("PeriodShown")));
    }

    /// <summary>Its button is the van reports' shared one, which says the dates it is given.</summary>
    [Fact]
    public async Task Clearing_the_route_report_goes_back_to_its_ninety_days()
    {
        await using var page = await OpenReportAsync<RouteSalesReport>();
        var opened = (page.Get("fromDate"), page.Get("toDate"));
        page.Set("fromDate", LongAgo);
        page.Set("toDate", LongAgo.AddDays(6));

        await page.PressAsync("ResetFiltersAsync");

        Assert.Equal(opened, (page.Get("fromDate"), page.Get("toDate")));
    }

    // ── Reports SAP is slow to answer ───────────────────────────────────────

    /// <summary>A POD filter narrows what is on the page. Only new dates are worth the wait for SAP.</summary>
    [Fact]
    public async Task Putting_the_pod_filters_away_reads_sap_only_for_new_dates()
    {
        var reads = 0;
        await using var page = await OpenReportAsync<PodUploadReport>(() => reads++);
        page.Set("report", new PodUploadStatusReport());
        reads = 0;

        page.Set("currencyFilter", "ZIG");
        await page.PressAsync("ApplyFiltersAsync");
        Assert.Equal(0, reads);

        await page.PressAsync("SelectQuickRange", "7");
        Assert.True((bool)page.Get("NeedsRun")!);
        await page.PressAsync("ApplyFiltersAsync");
        Assert.True(reads > 0, "New dates were chosen and the report was not run for them.");
    }

    /// <summary>Order fulfilment opens on no dates. Its pinned button must lead to them, not stand there switched off.</summary>
    [Fact]
    public async Task The_pinned_button_opens_the_sheet_until_there_are_dates_to_load()
    {
        await using var page = await OpenReportAsync<OrderFulfillment>();
        Assert.Equal("Choose the dates", page.Get("PeriodShown"));
        Assert.Contains("Choose the dates", page.Html);

        Assert.Contains("nfs is-open", await page.PressAsync("LoadFromBarAsync"));

        page.Set("filterSheetOpen", false);
        page.Set("fromDate", LongAgo);
        page.Set("toDate", LongAgo.AddDays(6));
        Assert.DoesNotContain("nfs is-open", await page.PressAsync("LoadFromBarAsync"));
    }

    // ── The conversion factor form ──────────────────────────────────────────

    /// <summary>
    /// The Status box used to stand blank whatever the factor was: a true or false given to a select is written as an
    /// attribute with no value, which matches neither choice.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_status_box_says_whether_the_factor_is_in_use(bool isActive)
    {
        await using var page = await OpenReportAsync<ItemVolumeConversions>();

        var html = await page.PressAsync("OpenEdit", new ItemVolumeConversionResult { ItemCode = "CHE001", VolumeFactor = 2.5m, IsActive = isActive });

        var box = Regex.Match(html, "<select id=\"vcx-ed-status\".*?</select>", RegexOptions.Singleline).Value;
        Assert.Contains($"value=\"{(isActive ? "true" : "false")}\" selected", box);
        Assert.Single(Regex.Matches(box, " selected"));
    }

    // ── Rows that lose their headings ───────────────────────────────────────

    /// <summary>
    /// On a phone a table's headings are gone, so a cell that needs one has to carry it. A cell with nothing in it only
    /// keeps its place in the row.
    /// </summary>
    [Fact]
    public void Every_labelled_cell_says_what_it_is()
    {
        var pages = Directory.GetFiles(Path.Combine(FindWeb(), "Components"), "*.razor", SearchOption.AllDirectories);
        var cells = pages.SelectMany(path => Regex.Matches(File.ReadAllText(path), "<t[dh]\\b(?:\"[^\"]*\"|'[^']*'|[^>\"'])*>(?!</t[dh]>)")
            .Select(cell => (Page: Path.GetFileName(path), Cell: cell.Value))).Where(cell => Regex.IsMatch(cell.Cell, "\\bnmb-kv\\b")).ToArray();

        Assert.True(cells.Length > 100, $"Only {cells.Length} labelled cells were found, so this is not reading the pages.");
        Assert.Empty(cells.Where(cell => !cell.Cell.Contains("data-label=")).Select(cell => $"{cell.Page}: {cell.Cell}"));
    }

    private static string FindWeb()
    {
        for (var at = new DirectoryInfo(AppContext.BaseDirectory); at is not null; at = at.Parent)
        {
            var web = Path.Combine(at.FullName, "ShopInventory.Web");
            if (Directory.Exists(web)) return web;
        }

        throw new DirectoryNotFoundException("ShopInventory.Web is not above the test's own folder.");
    }

    // ── Pages with nothing behind them ──────────────────────────────────────

    /// <summary>A report whose figures cannot be read, which each of these pages says instead of drawing them.</summary>
    private static Task<Host<TPage>> OpenReportAsync<TPage>(Action? onRead = null) where TPage : IComponent => Host<TPage>.OpenAsync("Admin", services =>
    {
        services.AddSingleton(ListsOnly<IPodService>(onRead));
        services.AddSingleton(ListsOnly<IReportService>());
        services.AddSingleton(ListsOnly<ITimesheetService>());
        services.AddSingleton(ListsOnly<IRouteCustomerService>());
        services.AddSingleton(StubProxy.For<IDeliveryRouteDirectory>((_, _) => Task.FromResult<RouteMap?>(null)));
        services.AddSingleton(Nothing<IMasterDataCacheService>());
        services.AddSingleton(StubProxy.Unused<IReportExportService>());
        services.AddSingleton(StubProxy.For<IAuditService>((_, _) => Task.CompletedTask));
        services.AddMudServices();
        services.AddSingleton(StubProxy.For<IMediator>((method, _) => Refused(method.ReturnType.GetGenericArguments()[0])));
        services.AddSingleton(StubProxy.Unused<IDbContextFactory<WebAppDbContext>>());
    });

    /// <summary>A report the API would not give, as an <c>ErrorOr</c> of whatever was asked for.</summary>
    private static object? Refused(Type answer) => typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(answer).Invoke(null,
        [answer.GetMethod("From", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [new List<Error> { Error.Failure(description: "Not today.") }])]);

    /// <summary>Answers a list with an empty one, and a report with nothing, as a failed read does.</summary>
    private static T ListsOnly<T>(Action? onRead = null) where T : class => StubProxy.For<T>((method, _) =>
    {
        onRead?.Invoke();
        var answer = method.ReturnType.GetGenericArguments()[0];
        var list = answer.IsGenericType && typeof(IList).IsAssignableFrom(answer);
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(answer)
            .Invoke(null, [list || answer.IsValueType ? Activator.CreateInstance(answer) : null]);
    });
}
