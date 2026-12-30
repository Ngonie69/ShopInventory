using System.Net;
using System.Reflection;
using System.Security.Claims;
using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using ShopInventory.Web.Components;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Data;
using ShopInventory.Web.Features.DailyIncomingPayments;
using ShopInventory.Web.Features.DailyIncomingPayments.Queries.GetDailyIncomingPayments;
using ShopInventory.Web.Features.Vending;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// What the shop and vending pages do on a phone that they do not do on a desktop. A phone's row is too narrow for
/// its buttons, so they moved into the row's dialog or a menu, and each has to keep the role and the state it had.
/// </summary>
public sealed class ShopAndVendingPhonePageTests
{
    // ── Shops: Close and Reopen moved from the row into the dialog ──────────

    [Theory]
    [InlineData(true, 3, "Close this shop", "3 till operators on it.")]
    [InlineData(false, 1, "Reopen this shop", "1 till operator on it.")]
    public async Task A_shops_dialog_offers_what_its_row_does(bool trading, int operators, string offered, string onIt)
    {
        var shop = Shop(trading, operators);
        await using var page = await OpenShopsAsync(shop);

        var html = await page.PressAsync("StartEdit", shop);

        Assert.Contains(offered, html);
        Assert.Contains(onIt, html);
        Assert.False(IsOff(html, offered));
        Assert.DoesNotContain("Save or cancel your changes first.", html);
    }

    /// <summary>The button swaps the dialog for the one that confirms, so what was typed would go without a word.</summary>
    [Theory]
    [InlineData(nameof(ShopDto.Name))]
    [InlineData(nameof(ShopDto.BusinessPartnerCode))]
    [InlineData(nameof(ShopDto.ZigBusinessPartnerCode))]
    [InlineData(nameof(ShopDto.WarehouseCode))]
    [InlineData(nameof(ShopDto.CostCentreCode))]
    [InlineData(nameof(ShopDto.SupplyingWarehouseCode))]
    public async Task A_shop_cannot_be_closed_over_changes_that_are_not_saved(string field)
    {
        var shop = Shop(trading: true, operators: 0);
        await using var page = await OpenShopsAsync(shop);
        await page.PressAsync("StartEdit", shop);

        typeof(ShopDto).GetProperty(field)!.SetValue(page.Get("editing"), "CHANGED");
        var html = await page.DrawAsync();

        Assert.True(IsOff(html, "Close this shop"));
        Assert.Contains("Save or cancel your changes first.", html);
    }

    [Fact]
    public async Task A_shop_that_is_being_added_cannot_be_closed()
    {
        await using var page = await OpenShopsAsync(Shop(trading: true, operators: 0));

        var html = await page.PressAsync("StartNew");

        Assert.Contains("shop-dialog-title", html);
        Assert.DoesNotContain("Close this shop", html);
        Assert.DoesNotContain("Reopen this shop", html);
    }

    // ── Vending: the header's actions moved into a menu and a pinned button ─

    [Theory]
    [InlineData("Admin", true, true)]
    [InlineData("Cashier", true, false)]
    [InlineData("Manager", false, false)]
    public async Task The_vendor_actions_keep_their_roles(string role, bool writes, bool accounts)
    {
        await using var page = await OpenVendingAsync(role);

        Assert.Equal(writes, page.Html.Contains("Add vendor"));
        Assert.Equal(writes, page.Html.Contains("Upload vendors"));
        Assert.Equal(writes, page.Html.Contains("Download template"));
        Assert.Equal(accounts, page.Html.Contains("Cashier accounts"));
        Assert.Contains("Export report", page.Html);
    }

    [Fact]
    public async Task Clearing_the_vendor_filter_sheet_leaves_the_search_beside_it_alone()
    {
        await using var page = await OpenVendingAsync("Admin");
        Assert.Equal(0, page.Get("ActiveSheetFilters"));

        page.Set("status", "All");
        page.Set("activity", VendorListFilters.Activity.Dormant);
        page.Set("query", "moyo");
        Assert.Equal(2, page.Get("ActiveSheetFilters"));

        await page.PressAsync("ClearSheetFilters");

        Assert.Equal(0, page.Get("ActiveSheetFilters"));
        Assert.Equal("moyo", page.Get("query"));
    }

    // ── Daily incoming payments: the period and status moved into a sheet ───

    [Fact]
    public async Task Clearing_the_payment_filter_sheet_reads_the_last_seven_days_again()
    {
        var asked = new List<GetDailyIncomingPaymentsQuery>();
        var page = new DailyIncomingPayments();
        Member(typeof(DailyIncomingPayments), "Mediator").Set(page, StubProxy.For<IMediator>((_, args) =>
        {
            asked.Add((GetDailyIncomingPaymentsQuery)args![0]!);
            return Task.FromResult<ErrorOr<List<DailyIncomingPaymentSummary>>>(new List<DailyIncomingPaymentSummary>());
        }));
        object? Read(string name) => Member(typeof(DailyIncomingPayments), name).Get(page);
        void Write(string name, object? value) => Member(typeof(DailyIncomingPayments), name).Set(page, value);
        var (from, to) = ((DateTime?)Read("fromDate"), (DateTime?)Read("toDate"));
        Assert.Equal(0, Read("ActiveSheetFilters"));

        Write("fromDate", from!.Value.AddDays(-30));
        Assert.Equal(1, Read("ActiveSheetFilters"));
        Write("statusFilter", "Failed");
        Write("runFilter", "Vans");
        Assert.Equal(3, Read("ActiveSheetFilters"));

        // The partner is picked on the page, beside the button, so the sheet neither counts nor clears it.
        Write("partnerFilter", "HAR001");
        Assert.Equal(3, Read("ActiveSheetFilters"));

        await (Task)typeof(DailyIncomingPayments).GetMethod("ClearSheetFiltersAsync", Hidden)!.Invoke(page, null)!;

        Assert.Equal(0, Read("ActiveSheetFilters"));
        Assert.Null(Read("runFilter"));
        Assert.Equal(new GetDailyIncomingPaymentsQuery(from.Value, to!.Value, "HAR001", null), Assert.Single(asked));
    }

    // ── Credit notes: Retry SAP moved from the row into the drawer ──────────

    [Theory]
    [InlineData("Admin", DesktopCreditSapStatuses.Failed, true)]
    [InlineData("Manager", DesktopCreditSapStatuses.Failed, false)]
    [InlineData("Cashier", DesktopCreditSapStatuses.Failed, false)]
    [InlineData("Admin", DesktopCreditSapStatuses.Posted, false)]
    public async Task Only_an_admin_can_retry_a_credit_and_only_one_that_sap_refused(string role, string sap, bool offered)
    {
        var credit = Credit(sap);
        await using var page = await OpenCreditsAsync(role, credit);

        var html = await page.PressAsync("OpenDetail", credit);
        var drawer = html[html.IndexOf("nmb-drawer-head", StringComparison.Ordinal)..];

        Assert.Contains("CN2048", drawer);
        Assert.Equal(offered, drawer.Contains("Retry SAP"));
    }

    // ── The menu itself ─────────────────────────────────────────────────────

    /// <summary>A desktop has no menu: the buttons in it are the page's own, and have to be there while it is shut.</summary>
    [Fact]
    public async Task A_menu_keeps_its_buttons_while_it_is_shut_and_shuts_after_one_is_pressed()
    {
        await using var page = await Host<NocturneMoreMenu>.OpenAsync("Admin", _ => { }, new()
        {
            [nameof(NocturneMoreMenu.ChildContent)] = (RenderFragment)(builder => builder.AddMarkupContent(0, "<button>Export</button>"))
        });
        Assert.Contains("<button>Export</button>", page.Html);
        Assert.Contains("aria-expanded=\"false\"", page.Html);
        Assert.DoesNotContain("nmt-scrim", page.Html);

        foreach (var shut in new Func<Task<string>>[]
        {
            () => page.PressAsync("Close"),
            () => page.PressAsync("OnKeyDown", new KeyboardEventArgs { Key = "Escape" })
        })
        {
            page.Set("_open", true);
            Assert.Contains("aria-expanded=\"true\"", await page.DrawAsync());

            var html = await shut();

            Assert.Contains("aria-expanded=\"false\"", html);
            Assert.DoesNotContain("nmt-scrim", html);
        }
    }

    // ── Made-up rows ────────────────────────────────────────────────────────

    private static ShopDto Shop(bool trading, int operators) => new()
    {
        Id = 4, Code = "HARSH1", Name = "Hillside Shop", BusinessPartnerCode = "HIL001", WarehouseCode = "HIL1",
        IsActive = trading, AssignedOperatorCount = operators
    };

    private static DesktopCreditNoteListRow Credit(string sap) => new(
        Guid.NewGuid(), "SHOP-CN-2048", "Fiscalised", sap, 29.10m, "USD", "Wrong price",
        DateTime.UtcNow, DateTime.UtcNow, "90802", null, sap == DesktopCreditSapStatuses.Posted ? 300401 : null, 3,
        sap == DesktopCreditSapStatuses.Failed ? "Quantity falls into negative inventory" : null, "TILL-1", "INV61098", true,
        "KefalosShopTill", "HIL1", "HIL001", "Hillside Shop", null, "90302", 700052, "CN2048", []);

    private static Task<Host<Shops>> OpenShopsAsync(ShopDto shop) => Host<Shops>.OpenAsync("Admin", services =>
    {
        services.AddSingleton(StubProxy.For<IShopService>((_, _) => Task.FromResult<List<ShopDto>>([shop])));
        services.AddSingleton(Nothing<IMasterDataCacheService>());
        services.AddSingleton(StubProxy.Unused<IReportExportService>());
    });

    private static Task<Host<Vending>> OpenVendingAsync(string role) => Host<Vending>.OpenAsync(role, services =>
    {
        services.AddSingleton(StubProxy.For<IVendingService>((_, _) => Task.FromResult(new VendingOverviewModel())));
        services.AddSingleton(StubProxy.Unused<IRouteCustomerService>());
        services.AddSingleton(Nothing<IMasterDataCacheService>());
        services.AddSingleton(StubProxy.Unused<IMediator>());
    });

    private static Task<Host<DesktopCreditNotes>> OpenCreditsAsync(string role, DesktopCreditNoteListRow credit) =>
        Host<DesktopCreditNotes>.OpenAsync(role, services =>
        {
            services.AddSingleton(StubProxy.For<IDesktopIntegrationService>((method, _) =>
                method.Name == nameof(IDesktopIntegrationService.ListCreditNotesAsync)
                    ? Task.FromResult(new DesktopCreditNoteListResponse([credit], 1, 1, 50, [], [], [], []))
                    : null));
            // For the credit dialog, which stands in the page unopened.
            services.AddSingleton(StubProxy.Unused<ICreditNoteService>());
        });

    /// <summary>A service that answers every list it is asked for with an empty one.</summary>
    internal static T Nothing<T>() where T : class => StubProxy.For<T>((method, _) =>
    {
        var answer = method.ReturnType.GetGenericArguments()[0];
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(answer).Invoke(null, [Activator.CreateInstance(answer)]);
    });

    /// <summary>Whether the button that says this is switched off.</summary>
    private static bool IsOff(string html, string says)
    {
        var at = html.IndexOf(says, StringComparison.Ordinal);
        Assert.True(at >= 0, $"No button says \"{says}\".");
        var button = html[html.LastIndexOf("<button", at, StringComparison.Ordinal)..at];
        return button[..button.IndexOf('>')].Contains("disabled");
    }

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    private static (Func<object, object?> Get, Action<object, object?> Set) Member(Type type, string name)
    {
        if (type.GetField(name, Hidden) is { } field) return (field.GetValue, field.SetValue);
        var property = type.GetProperty(name, Hidden) ?? throw new InvalidOperationException($"{type.Name}.{name} no longer exists.");
        return (property.GetValue, property.SetValue);
    }

    /// <summary>
    /// A page as someone in one role sees it. A static renderer cannot click, so the handlers its controls are bound
    /// to are called by name, as in <see cref="PodUploadPageTests"/>.
    /// </summary>
    internal sealed class Host<TPage> : IAsyncDisposable where TPage : IComponent
    {
        private ServiceProvider _services = null!;
        private CreditNoteApprovalAddPageTests.InteractivePageRenderer _renderer = null!;
        private HtmlRootComponent _output;
        private TPage _page = default!;

        /// <summary>The page as it opened.</summary>
        public string Html { get; private set; } = string.Empty;

        public static async Task<Host<TPage>> OpenAsync(string role, Action<IServiceCollection> add, Dictionary<string, object>? parameters = null)
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "someone"), new Claim(ClaimTypes.Role, role)], "Test"));
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthorizationCore();
            services.AddSingleton<AuthenticationStateProvider>(new SignedIn(user));
            services.AddSingleton<NavigationManager>(new NoNavigation());
            services.AddSingleton(StubProxy.Unused<IJSRuntime>());
            add(services);

            var host = new Host<TPage> { _services = services.BuildServiceProvider() };
            host._renderer = new CreditNoteApprovalAddPageTests.InteractivePageRenderer(host._services);
            RenderFragment content = builder =>
            {
                builder.OpenComponent(0, typeof(TPage));
                builder.AddMultipleAttributes(1, parameters);
                builder.AddComponentReferenceCapture(2, page => host._page = (TPage)page);
                builder.CloseComponent();
            };
            host._output = await host._renderer.Dispatcher.InvokeAsync(() => host._renderer.BeginRenderingComponent(
                typeof(CascadingValue<Task<AuthenticationState>>),
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Value"] = Task.FromResult(new AuthenticationState(user)),
                    ["IsFixed"] = true,
                    ["ChildContent"] = content
                })));
            await host._output.QuiescenceTask;
            host.Html = await host.DrawAsync();
            return host;
        }

        public object? Get(string name) => Member(typeof(TPage), name).Get(_page);

        public void Set(string name, object? value) => Member(typeof(TPage), name).Set(_page, value);

        /// <summary>Presses a control. The page is drawn again after it, as Blazor does after an event.</summary>
        public Task<string> PressAsync(string handler, params object[] args) => _renderer.Dispatcher.InvokeAsync(async () =>
        {
            var method = typeof(TPage).GetMethod(handler, Hidden)
                ?? throw new InvalidOperationException($"{typeof(TPage).Name}.{handler} no longer exists.");
            if (method.Invoke(_page, args) is Task running) await running;
            return Draw();
        });

        public Task<string> DrawAsync() => _renderer.Dispatcher.InvokeAsync(Draw);

        private string Draw()
        {
            typeof(ComponentBase).GetMethod("StateHasChanged", Hidden)!.Invoke(_page, null);
            return WebUtility.HtmlDecode(_output.ToHtmlString());
        }

        public async ValueTask DisposeAsync()
        {
            // Through the interface: Renderer's own member trips BL0006.
            await ((IAsyncDisposable)_renderer).DisposeAsync();
            await _services.DisposeAsync();
        }
    }

    private sealed class SignedIn(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }

    private sealed class NoNavigation : NavigationManager
    {
        public NoNavigation() => Initialize("http://localhost/", "http://localhost/");
    }
}
