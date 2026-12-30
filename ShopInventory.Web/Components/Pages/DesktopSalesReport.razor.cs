using System.Globalization;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using ShopInventory.Web.Data;
using ShopInventory.Web.Features.Reports.Queries.GetDesktopSalesAnalysis;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

public partial class DesktopSalesReport : IDisposable
{
    private const string PeriodToday = "today";
    private const string PeriodWeek = "week";
    private const string PeriodThirtyDays = "30";
    private const string PeriodMonth = "month";
    private const string PeriodCustom = "custom";

    private const string BreakdownShop = "shop";
    private const string BreakdownPartner = "partner";
    private const string BreakdownOperator = "operator";
    private const string BreakdownSource = "source";

    private const string MeasureTakings = "takings";
    private const string MeasureSales = "sales";

    private const string SortTakings = "takings";
    private const string SortSales = "sales";
    private const string SortName = "name";

    /// <summary>How many best sellers show before the rest are asked for.</summary>
    private const int ItemsShown = 8;

    /// <summary>A day this many times the period's daily average is called out.</summary>
    private const decimal StandoutDayFactor = 2.5m;

    private static readonly (string Key, string Label)[] PeriodOptions =
    [
        (PeriodToday, "Today"),
        (PeriodWeek, "7 days"),
        (PeriodThirtyDays, "30 days"),
        (PeriodMonth, "This month"),
        (PeriodCustom, "Range")
    ];

    private static readonly (string Key, string Label)[] ShopBreakdownOptions =
    [
        (BreakdownShop, "Shop"),
        (BreakdownPartner, "Business partner"),
        (BreakdownOperator, "Operator"),
        (BreakdownSource, "Source")
    ];

    /// <summary>
    /// The same four cuts as the van analysis answers them: the warehouse is the van, the partner the route
    /// customer it sold to, the operator the rep and the source whether it was invoiced live or uploaded.
    /// </summary>
    private static readonly (string Key, string Label)[] VanBreakdownOptions =
    [
        (BreakdownShop, "Van"),
        (BreakdownPartner, "Customer"),
        (BreakdownOperator, "Rep"),
        (BreakdownSource, "Channel")
    ];

    private static readonly (string Key, string Label)[] MeasureOptions =
    [
        (MeasureTakings, "Takings"),
        (MeasureSales, "Sales")
    ];

    /// <summary>
    /// The vans' takings rather than the counters': the same page over the van sales analysis, reached from
    /// /van-sales/reports/sales-breakdown.
    /// </summary>
    [Parameter] public bool Vans { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IMasterDataCacheService MasterDataCache { get; set; } = default!;
    [Inject] private IReportExportService ExportService { get; set; } = default!;
    [Inject] private IAuditService AuditService { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<DesktopSalesReport> Logger { get; set; } = default!;

    /// <summary>
    /// Every analysis this period and shop have asked for, so moving between days and payment methods and
    /// back again does not ask the API twice. Emptied whenever the period or shop changes, and on refresh.
    /// </summary>
    private readonly Dictionary<AnalysisKey, DesktopSalesAnalysisResult> loaded = [];

    /// <summary>The three analyses on screen; kept while the next ones load so the page does not blank.</summary>
    private Shown? shown;

    private List<WarehouseDto> warehouses = [];

    /// <summary>
    /// Every van seen selling in anything loaded so far. Nothing in the portal's warehouse list says which
    /// warehouses are vans, so the van picker offers the ones that traded — and never forgets one, or picking
    /// a van would take every other van off the list.
    /// </summary>
    private readonly SortedSet<string> vanCodes = new(StringComparer.OrdinalIgnoreCase);

    private string warehouse = "";

    /// <summary>The filter sheet, on a phone.</summary>
    private bool filterSheetOpen;

    /// <summary>The business partner the page is confined to, by CardCode; empty for every partner.</summary>
    private string partner = "";

    /// <summary>
    /// Every active partner on file, for the picker's "All partners" — a partner that took nothing is still a
    /// fair thing to ask about. Read once, after the figures, so the page never waits on the partner cache.
    /// </summary>
    private List<SalesPartnerOption> everyonePartners = [];
    private bool isLoadingPartners;
    private string period = PeriodThirtyDays;
    private DateTime? fromDate = DateTime.Today.AddDays(-29);
    private DateTime? toDate = DateTime.Today;
    private string breakdown = BreakdownShop;
    private string measure = MeasureTakings;
    private string sort = SortTakings;
    private string? currency;

    /// <summary>The payment method the page is confined to, by its reporting name.</summary>
    private string? method;

    /// <summary>The one day the page is confined to, picked from the trading pattern.</summary>
    private DateTime? day;

    /// <summary>
    /// The line of business whose best sellers are listed, by its key; null for the first that sold. Shops
    /// and vending sell different ranges, so the list is never both at once.
    /// </summary>
    private string? itemsBusiness;

    private bool showAllItems;
    private bool isLoading;
    private bool isExporting;
    private bool hasLoggedView;
    private bool isDisposed;
    private string? error;
    private string? toast;
    private CancellationTokenSource loadCts = new();
    private CancellationTokenSource toastCts = new();

    /// <summary>
    /// One analysis request, by what it is confined to.
    /// </summary>
    private readonly record struct AnalysisKey(
        DateTime From, DateTime To, string Warehouse, string Partner, string? Method);

    /// <summary>
    /// The three answers the page draws from.
    /// </summary>
    /// <param name="Context">The whole period across every payment method: the trading pattern and the alerts.</param>
    /// <param name="Focus">The period or picked day, confined to the picked method: every other figure.</param>
    /// <param name="Payments">The period or picked day across every method: how it was paid, so the other
    /// methods stay in view to be picked instead.</param>
    /// <param name="Partners">The whole period across every partner and method: the picker's ranking, and the
    /// picked partner's rank and share. The same answer as <c>Context</c> while no partner is picked.</param>
    /// <param name="Day">The day these were loaded for, which the page's own field may already have moved on from.</param>
    /// <param name="Method">The payment method these were loaded for, likewise.</param>
    /// <param name="Partner">The partner these were loaded for, likewise; empty for every partner.</param>
    private sealed record Shown(
        DesktopSalesAnalysisResult Context,
        DesktopSalesAnalysisResult Focus,
        DesktopSalesAnalysisResult Payments,
        DesktopSalesAnalysisResult Partners,
        DateTime? Day,
        string? Method,
        string Partner);

    /// <summary>The van picker's rows. The counters filter by business partner instead; see PartnerOptions.</summary>
    private IEnumerable<NocturneSelectOption<string>> WarehouseOptions =>
        vanCodes
            .Select(code => new NocturneSelectOption<string>(code, WarehouseName(code) ?? code)
            {
                Hint = WarehouseName(code) is null ? null : code
            })
            .Prepend(NocturneSelectOption.All("All vans"));

    private (string Key, string Label)[] BreakdownOptions => Vans ? VanBreakdownOptions : ShopBreakdownOptions;

    /// <summary>What one warehouse is called on this page: a shop, or a van.</summary>
    private string Place => Vans ? "van" : "shop";

    protected override async Task OnInitializedAsync()
    {
        var warehouseList = await MasterDataCache.GetWarehousesAsync();
        // Inactive ones too on the van page: it only names the vans that sold, and a van retired since
        // still sold.
        warehouses = warehouseList?.Where(w => Vans || w.IsActive).ToList() ?? [];

        await LoadAsync();

        if (!Vans)
        {
            // Draw the figures first: the partner cache can take a sync on a cold start.
            StateHasChanged();
            await LoadEveryonePartnersAsync();
        }
    }

    private async Task LoadEveryonePartnersAsync()
    {
        isLoadingPartners = true;

        try
        {
            var partners = await MasterDataCache.GetBusinessPartnersAsync();
            everyonePartners = partners
                .Where(p => !string.IsNullOrWhiteSpace(p.CardCode))
                .Select(p => new SalesPartnerOption(
                    p.CardCode!.Trim(),
                    string.IsNullOrWhiteSpace(p.CardName) ? p.CardCode!.Trim() : p.CardName.Trim()))
                .DistinctBy(p => p.Code, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            // The picker still offers every partner that traded; only the idle ones are missing.
            Logger.LogWarning(ex, "Could not read the business partner cache for the sales breakdown picker");
        }
        finally
        {
            isLoadingPartners = false;
        }
    }

    // ── Loading ──────────────────────────────────────────────────────────

    private async Task LoadAsync()
    {
        if (fromDate is not { } from || toDate is not { } to)
        {
            return;
        }

        // A slow answer arriving after a quicker one would otherwise overwrite it.
        loadCts.Cancel();
        loadCts.Dispose();
        loadCts = new CancellationTokenSource();
        var cancellationToken = loadCts.Token;

        var focusFrom = day ?? from.Date;
        var focusTo = day ?? to.Date;
        var contextKey = new AnalysisKey(from.Date, to.Date, warehouse, partner, null);
        var focusKey = new AnalysisKey(focusFrom, focusTo, warehouse, partner, method);
        var paymentsKey = new AnalysisKey(focusFrom, focusTo, warehouse, partner, null);
        var partnersKey = new AnalysisKey(from.Date, to.Date, warehouse, "", null);

        isLoading = true;
        error = null;

        try
        {
            // One after another rather than together: they share the circuit's HttpClient handlers, and at
            // most four are ever missing.
            foreach (var key in new[] { contextKey, focusKey, paymentsKey, partnersKey }.Distinct())
            {
                // Every read carries gross profit: the days come from the context and everything else from
                // the focus. It is read from the API's copy of SAP's booked cost, not from SAP itself.
                if (loaded.ContainsKey(key))
                {
                    continue;
                }

                var response = await Mediator.Send(
                    new GetDesktopSalesAnalysisQuery(
                        key.From,
                        key.To,
                        key.Warehouse == "" ? null : key.Warehouse,
                        key.Method,
                        Vans: Vans,
                        CardCode: key.Partner == "" ? null : key.Partner,
                        IncludeMargin: true),
                    cancellationToken);

                if (cancellationToken.IsCancellationRequested || isDisposed)
                {
                    return;
                }

                if (response.IsError)
                {
                    error = response.FirstError.Description;
                    shown = null;
                    return;
                }

                loaded[key] = response.Value;

                if (Vans)
                {
                    vanCodes.UnionWith(response.Value.Currencies
                        .SelectMany(section => section.ByWarehouse)
                        .Select(row => row.Key)
                        .Where(code => code != ""));
                }
            }

            shown = new Shown(
                loaded[contextKey], loaded[focusKey], loaded[paymentsKey], loaded[partnersKey], day, method, partner);

            // The chosen currency survives a reload that still trades in it.
            if (currency is null || shown.Context.Currencies.All(section => section.Currency != currency))
            {
                currency = shown.Context.Currencies.FirstOrDefault()?.Currency;
            }

            if (!hasLoggedView)
            {
                hasLoggedView = true;
                await AuditService.LogAsync(
                    AuditActions.ViewReports, "Report", Vans ? "VanSalesBreakdown" : nameof(DesktopSalesReport));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to load the desktop sales analysis page");
            shown = null;
            error = "Failed to load the sales analysis.";
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested && !isDisposed)
            {
                isLoading = false;
            }
        }
    }

    /// <summary>A different period or shop: nothing already loaded answers it, and a picked day may not be in it.</summary>
    private Task ReloadScopeAsync()
    {
        loaded.Clear();
        day = null;
        return LoadAsync();
    }

    private async Task RefreshAsync()
    {
        loaded.Clear();
        await LoadAsync();

        if (error is null)
        {
            ShowToast("Figures refreshed");
        }
    }

    private async Task SetPeriodAsync(string value)
    {
        if (period == value)
        {
            return;
        }

        period = value;
        var today = DateTime.Today;

        switch (value)
        {
            case PeriodToday:
                (fromDate, toDate) = (today, today);
                break;
            case PeriodWeek:
                (fromDate, toDate) = (today.AddDays(-6), today);
                break;
            case PeriodThirtyDays:
                (fromDate, toDate) = (today.AddDays(-29), today);
                break;
            case PeriodMonth:
                (fromDate, toDate) = (new DateTime(today.Year, today.Month, 1), today);
                break;
            default:
                // "Range" keeps whatever pair is already in the fields and reveals them.
                return;
        }

        await ReloadScopeAsync();
    }

    private async Task OnFromDateChanged(DateTime? value)
    {
        fromDate = value;
        await ReloadWhenRangeCompleteAsync();
    }

    private async Task OnToDateChanged(DateTime? value)
    {
        toDate = value;
        await ReloadWhenRangeCompleteAsync();
    }

    /// <summary>
    /// Reloads once both ends are set and in order, rather than asking the API a question it will refuse.
    /// </summary>
    private async Task ReloadWhenRangeCompleteAsync()
    {
        if (fromDate is null || toDate is null)
        {
            return;
        }

        if (fromDate > toDate)
        {
            error = "The period must start on or before the day it ends.";
            return;
        }

        await ReloadScopeAsync();
    }

    private Task SetDayAsync(DateTime? value)
    {
        day = day == value ? null : value;
        return LoadAsync();
    }

    private Task SetMethodAsync(string? value)
    {
        method = method == value ? null : value;
        return LoadAsync();
    }

    private Task ClearShopAsync()
    {
        warehouse = "";
        return ReloadScopeAsync();
    }

    /// <summary>A shop picked from "Who took it": the same reload as the van picker's.</summary>
    private Task SetWarehouseAsync(string code)
    {
        warehouse = code;
        return ReloadScopeAsync();
    }

    /// <summary>
    /// A partner, or none. Unlike a shop it keeps the picked day and method: every answer is keyed by the
    /// partner, so nothing already loaded is wrong, and a partner's day is a fair question.
    /// </summary>
    private Task SetPartnerAsync(string? code)
    {
        var value = code?.Trim() ?? "";
        if (string.Equals(value, partner, StringComparison.OrdinalIgnoreCase))
        {
            return Task.CompletedTask;
        }

        partner = value;
        return LoadAsync();
    }

    private Task ClearAllAsync()
    {
        var scopeChanged = warehouse != "";
        warehouse = "";
        partner = "";
        method = null;
        day = null;

        if (scopeChanged)
        {
            loaded.Clear();
        }

        return LoadAsync();
    }

    private async Task ExportAsync()
    {
        if (shown is null || isExporting)
        {
            return;
        }

        isExporting = true;

        try
        {
            // The figures on screen: the picked day and method, not the whole period.
            var report = shown.Focus;
            var bytes = ExportService.ExportDesktopSalesAnalysisToExcel(report);
            await JS.InvokeVoidAsync(
                "downloadFile",
                $"{(Vans ? "Van" : "Shop_Vending")}_Sales_Analysis_{report.FromDate:yyyyMMdd}_{report.ToDate:yyyyMMdd}.xlsx",
                Convert.ToBase64String(bytes));

            ShowToast("Workbook downloaded");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to export the desktop sales analysis");
            error = $"Export failed: {ex.Message}";
        }
        finally
        {
            isExporting = false;
        }
    }

    private void ShowToast(string message)
    {
        toastCts.Cancel();
        toastCts.Dispose();
        toastCts = new CancellationTokenSource();
        var token = toastCts.Token;

        toast = message;

        _ = Task.Delay(2400, token).ContinueWith(
            _ => InvokeAsync(() =>
            {
                toast = null;
                StateHasChanged();
            }),
            token,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);
    }

    // ── Sections ─────────────────────────────────────────────────────────

    /// <summary>The currency on screen: the one chosen, else the first the period traded in, which is USD.</summary>
    private string? Currency =>
        shown?.Context.Currencies.FirstOrDefault(section => section.Currency == currency)?.Currency
        ?? shown?.Context.Currencies.FirstOrDefault()?.Currency;

    /// <summary>
    /// A result's section in the currency on screen, or an empty one: a day or method with no sales still
    /// draws its zeros, with the payment methods the result lists.
    /// </summary>
    private DesktopSalesCurrencyAnalysis Section(DesktopSalesAnalysisResult result) =>
        result.Currencies.FirstOrDefault(section => section.Currency == Currency)
        ?? new DesktopSalesCurrencyAnalysis
        {
            Currency = Currency ?? "",
            ByPaymentMethod = result.PaymentMethods
                .Select(paymentMethod => new DesktopSalesPaymentMethodRow { PaymentMethod = paymentMethod })
                .ToList()
        };

    // ── The trading pattern ──────────────────────────────────────────────

    private sealed record DayColumn(
        DateTime Date,
        int SalesCount,
        decimal TotalAmount,
        decimal Value,
        List<(string Method, decimal Value)> Parts)
    {
        /// <summary>The day's gross profit, when margin was read and no payment method narrows the day.</summary>
        public DesktopSalesDayRow? Costed { get; init; }
    }

    /// <summary>
    /// Every day of the period, zeros included, confined to the picked method but never to the picked day —
    /// so the pattern stays in view to move between days.
    /// </summary>
    private List<DayColumn> DayColumns(DesktopSalesAnalysisResult context)
    {
        var section = Section(context);
        var columns = new List<DayColumn>();

        for (var date = context.FromDate.Date; date <= context.ToDate.Date; date = date.AddDays(1))
        {
            var row = section.ByDay.FirstOrDefault(d => d.Date.Date == date);
            var parts = (row?.ByPaymentMethod ?? [])
                .Where(part => method is null || part.PaymentMethod == method)
                .ToList();

            var salesCount = parts.Sum(part => part.SalesCount);
            var total = parts.Sum(part => part.TotalAmount);

            columns.Add(new DayColumn(
                date,
                salesCount,
                total,
                measure == MeasureSales ? salesCount : total,
                parts
                    .Select(part => (part.PaymentMethod, measure == MeasureSales ? (decimal)part.SalesCount : part.TotalAmount))
                    .Where(part => part.Item2 > 0)
                    .ToList())
            {
                // Profit is not split by how a sale was paid, so a day narrowed to one method shows none.
                Costed = method is null && context.Margin is { Available: true } ? row : null
            });
        }

        return columns;
    }

    /// <summary>Every nth day is labelled, so a year of columns does not print 366 overlapping numbers.</summary>
    private static int LabelStep(int days) => days switch
    {
        > 180 => 30,
        > 62 => 7,
        > 20 => 3,
        > 10 => 2,
        _ => 1
    };

    private string ColumnReadoutTitle(DayColumn column) =>
        measure == MeasureSales ? Plural(column.SalesCount, "sale") : Money(column.TotalAmount);

    private string ColumnReadoutSub(DayColumn column) =>
        $"{DayLabel(column.Date)} · " + (measure == MeasureSales ? Money(column.TotalAmount) : Plural(column.SalesCount, "sale"))
        + DayProfit(column);

    private string ColumnTitle(DayColumn column) =>
        $"{DayLabel(column.Date)} · {Plural(column.SalesCount, "sale")} · {Money(column.TotalAmount)}" + DayProfit(column);

    /// <summary>" · GP …" for a day that sold, when its profit was read; empty otherwise.</summary>
    private static string DayProfit(DayColumn column) =>
        column.Costed is { } row && column.SalesCount > 0
            ? " · " + GrossProfitFormat.Line(row.GrossProfit, row.MarginPercent, row.CostedNetAmount)
              + (GrossProfitFormat.PartOf(row.CostedSalesCount, row.SalesCount) is { } part ? $" ({part})" : "")
            : "";

    /// <summary>
    /// " · GP …" for an hour that sold, when its profit was read; empty otherwise. The hours are the
    /// focus's, which the API has already narrowed to any payment method picked.
    /// </summary>
    private string HourProfit(DesktopSalesHourRow slot) =>
        shown?.Focus.Margin is { Available: true } && slot.SalesCount > 0
            ? " · " + GrossProfitFormat.Line(slot.GrossProfit, slot.MarginPercent, slot.CostedNetAmount)
              + (GrossProfitFormat.PartOf(slot.CostedSalesCount, slot.SalesCount) is { } part ? $" ({part})" : "")
            : "";

    /// <summary>
    /// Every hour from seven to six, widened to take in any sale outside them, zeros included — so a
    /// quiet hour in the middle of the day shows as a gap rather than being closed up.
    /// </summary>
    private static List<DesktopSalesHourRow> HourSlots(DesktopSalesCurrencyAnalysis sales)
    {
        var first = Math.Min(7, sales.ByHour.Count == 0 ? 7 : sales.ByHour.Min(hour => hour.Hour));
        var last = Math.Max(18, sales.ByHour.Count == 0 ? 18 : sales.ByHour.Max(hour => hour.Hour));

        return Enumerable.Range(first, last - first + 1)
            .Select(hour => sales.ByHour.FirstOrDefault(row => row.Hour == hour) ?? new DesktopSalesHourRow { Hour = hour })
            .ToList();
    }

    // ── Headline and alerts ──────────────────────────────────────────────

    /// <summary>
    /// The change on the same number of days just before, or null where there were none before — a rise
    /// from nothing is not a percentage.
    /// </summary>
    private static decimal? ChangePercent(DesktopSalesCurrencyAnalysis sales) =>
        sales.PreviousTotalAmount > 0
            ? Math.Round((sales.TotalAmount - sales.PreviousTotalAmount) / sales.PreviousTotalAmount * 100m, 1)
            : null;

    private static string PreviousBasis(DesktopSalesAnalysisResult result)
    {
        var days = (result.ToDate.Date - result.FromDate.Date).Days + 1;
        return days == 1 ? "day" : $"{days} days";
    }

    private sealed record Alert(string Icon, string Text, string Action, Func<Task> Act);

    /// <summary>
    /// What is worth a look: wallet sales that cannot be tied to money arriving, and a day far above the
    /// period's usual.
    /// </summary>
    private List<Alert> Alerts(Shown view, List<DayColumn> columns)
    {
        var alerts = new List<Alert>();

        foreach (var row in Section(view.Payments).ByPaymentMethod)
        {
            if (NeedsReference(row.PaymentMethod) && row.WithoutReferenceCount > 0 && view.Method != row.PaymentMethod)
            {
                var paymentMethod = row.PaymentMethod;
                alerts.Add(new Alert(
                    "ph-warning",
                    $"{Plural(row.WithoutReferenceCount, $"{TenderLabel(paymentMethod)} sale")} settled without a payment reference",
                    $"Show {TenderLabel(paymentMethod)}",
                    () => SetMethodAsync(paymentMethod)));
            }
        }

        var traded = columns.Where(column => column.TotalAmount > 0).ToList();
        if (traded.Count > 1)
        {
            var average = traded.Sum(column => column.TotalAmount) / traded.Count;
            var busiest = traded.MaxBy(column => column.TotalAmount)!;

            if (busiest.TotalAmount > average * StandoutDayFactor && view.Day != busiest.Date)
            {
                alerts.Add(new Alert(
                    "ph-trend-up",
                    $"{DayLabel(busiest.Date)} took {Money(busiest.TotalAmount)} — well above the daily average",
                    "Open that day",
                    () => SetDayAsync(busiest.Date)));
            }
        }

        return alerts;
    }

    // ── Business partners ────────────────────────────────────────────────

    /// <summary>The whole period's section across every partner: what the picker ranks.</summary>
    private DesktopSalesCurrencyAnalysis PartnersSection =>
        shown is null ? new DesktopSalesCurrencyAnalysis() : Section(shown.Partners);

    /// <summary>
    /// The partners that traded in the period, ranked by takings. A sale with no partner recorded is left
    /// out: it cannot be asked for by code.
    /// </summary>
    private List<SalesPartnerOption> PartnerOptions =>
        PartnersSection.ByBusinessPartner
            .Where(row => row.Key != "")
            .Select(row => new SalesPartnerOption(
                row.Key, row.Label, row.TotalAmount, row.SalesCount, row.ShareOfValuePercent))
            .ToList();

    private string PartnerName(string code) =>
        PartnersSection.ByBusinessPartner.FirstOrDefault(row => Same(row.Key, code))?.Label
        ?? everyonePartners.FirstOrDefault(p => Same(p.Code, code))?.Name
        ?? code;

    /// <summary>How the period reads after "traded" in the picker.</summary>
    private string PeriodText =>
        fromDate is { } from && toDate is { } to && from.Date == to.Date
            ? from.Date == DateTime.Today ? "today" : $"on {DayLabel(from)}"
            : "in this period";

    /// <summary>The picked partner's share of the whole period's takings, or null with no partner picked.</summary>
    private decimal? PartnerShare(Shown view) =>
        view.Partner == ""
            ? null
            : Section(view.Partners).ByBusinessPartner.FirstOrDefault(row => Same(row.Key, view.Partner))?.ShareOfValuePercent ?? 0m;

    private sealed record Figure(string Head, string Number, string Sub);

    /// <summary>
    /// The headline's partner figure: how many partners the figures on screen were sold to and who led, or,
    /// with one picked, where it ranks among them over the period.
    /// </summary>
    private Figure PartnerFigure(Shown view, DesktopSalesCurrencyAnalysis sales)
    {
        var noun = Vans ? "customer" : "partner";

        if (view.Partner != "")
        {
            var ranked = Section(view.Partners).ByBusinessPartner.Where(row => row.Key != "").ToList();
            var at = ranked.FindIndex(row => Same(row.Key, view.Partner));

            return at < 0
                ? new Figure($"Rank among {noun}s", "—", $"No sales {PeriodText}")
                : new Figure(
                    $"Rank among {noun}s",
                    $"{at + 1:N0} of {ranked.Count:N0}",
                    $"{view.Partner} · by takings {PeriodText}");
        }

        var rows = sales.ByBusinessPartner.Where(row => row.Key != "").ToList();
        var top = rows.FirstOrDefault();

        return new Figure(
            Vans ? "Customers" : "Business partners",
            $"{rows.Count:N0} traded",
            top is null ? "None recorded" : $"Top: {top.Label} · {Pct(top.ShareOfValuePercent)}");
    }

    private static bool Same(string? a, string? b) =>
        string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

    // ── Who took it ──────────────────────────────────────────────────────

    private List<DesktopSalesBreakdownRow> BreakdownRows(DesktopSalesCurrencyAnalysis sales)
    {
        var rows = breakdown switch
        {
            BreakdownPartner => sales.ByBusinessPartner,
            BreakdownOperator => sales.ByOperator,
            BreakdownSource => sales.BySource,
            _ => sales.ByWarehouse
        };

        return sort switch
        {
            SortName => rows.OrderBy(BreakdownLabel, StringComparer.OrdinalIgnoreCase).ToList(),
            SortSales => rows.OrderByDescending(row => row.SalesCount).ThenByDescending(row => row.TotalAmount).ToList(),
            _ => rows.OrderByDescending(row => row.TotalAmount).ThenBy(BreakdownLabel, StringComparer.OrdinalIgnoreCase).ToList()
        };
    }

    private string BreakdownHeading => BreakdownOptions.First(option => option.Key == breakdown).Label;

    /// <summary>
    /// A shop by its code, which is what the tills and the sale list call it; a vending depot by its
    /// business partner's SAP name, which the API has put on the row; a business partner by the name its
    /// sales carried, with the code beneath; anything else by name.
    /// </summary>
    private string BreakdownLabel(DesktopSalesBreakdownRow row) =>
        breakdown == BreakdownShop && row.Key != "" && row.BusinessPartnerCode is null ? row.Key : row.Label;

    private string? BreakdownSub(DesktopSalesBreakdownRow row) => breakdown switch
    {
        BreakdownShop when row.BusinessPartnerCode is { } depot => $"{depot} · {row.Key}",
        BreakdownShop => WarehouseName(row.Key),
        // The code whenever it is not the name itself: "POSETA" under "Poseta" is the code SAP is searched by.
        BreakdownPartner => row.Key != "" && row.Key != row.Label ? row.Key : null,
        BreakdownSource => row.Key != "" && row.Key != row.Label ? row.Key : null,
        _ => row.SalesCount == 0 ? null : $"avg {Money(row.TotalAmount / row.SalesCount)}"
    };

    /// <summary>
    /// What clicking a row's name does: a shop narrows the page to that shop, a partner to that partner. Null
    /// where there is nothing to narrow to — a row with no key, or the filter already in force.
    /// </summary>
    private Func<Task>? RowFilter(DesktopSalesBreakdownRow row)
    {
        if (row.Key == "")
        {
            return null;
        }

        return breakdown switch
        {
            BreakdownShop when warehouse == "" => () => SetWarehouseAsync(row.Key),
            BreakdownPartner when !Vans && partner == "" => () => SetPartnerAsync(row.Key),
            _ => null
        };
    }

    private string? WarehouseName(string code) =>
        warehouses.FirstOrDefault(w => string.Equals(w.WarehouseCode, code, StringComparison.OrdinalIgnoreCase))?.WarehouseName;

    /// <summary>
    /// A vending depot's business partner name for its warehouse (KEFBYC → "Cortina Bulawayo Vending"),
    /// from the rows the API named; null for a shop, a van, or before anything has loaded.
    /// </summary>
    private string? DepotName(string code) =>
        code == "" || shown is null
            ? null
            : shown.Context.Currencies
                .SelectMany(section => section.ByWarehouse)
                .FirstOrDefault(row => row.BusinessPartnerCode is not null && Same(row.Key, code))?.Label;

    private string SortState(string key) => sort == key ? "descending" : "none";

    // ── Chips ────────────────────────────────────────────────────────────

    private string RangeText(DesktopSalesAnalysisResult context)
    {
        var dates = context.FromDate.Date == context.ToDate.Date
            ? context.FromDate.ToString("ddd dd MMM yyyy", CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{context.FromDate:dd MMM yyyy} – {context.ToDate:dd MMM yyyy}");

        // The API's word on the shop, not the filter's: a shop-confined account is narrowed to its own
        // shop without choosing one.
        return context.WarehouseCode is { Length: > 0 } shop ? $"{dates} · {DepotName(shop) ?? shop}" : $"{dates} · all {Place}s";
    }

    private string ShopChip =>
        DepotName(warehouse) ?? (WarehouseName(warehouse) is { Length: > 0 } name ? name : warehouse);

    /// <summary>The period in the fields, on the button that opens the sheet.</summary>
    private string PeriodShown =>
        fromDate is { } from && toDate is { } to ? VanReportPeriod.Describe(from, to) : "Choose a period";

    /// <summary>What the sheet's button counts: the picker in it. The period is said on the button beside it.</summary>
    private int FieldsSet => (warehouse != "" ? 1 : 0) + (partner != "" ? 1 : 0);

    /// <summary>The sheet's Clear: the thirty days the page opens on, and nothing picked.</summary>
    private Task ResetFieldsAsync()
    {
        var today = DateTime.Today;
        period = PeriodThirtyDays;
        (fromDate, toDate) = (today.AddDays(-29), today);
        loaded.Clear();
        return ClearAllAsync();
    }

    private bool HasChips => warehouse != "" || partner != "" || method != null || day != null;

    // ── Payment methods ──────────────────────────────────────────────────

    /// <summary>
    /// The colour a payment method wears, fixed by the method rather than by its rank in the period,
    /// so filtering to a shop that took no swipes does not repaint EcoCash in Swipe's colour.
    /// </summary>
    private static string TenderClass(string paymentMethod) => paymentMethod switch
    {
        "Cash" => "ops-dsa-t1",
        "Swipe" => "ops-dsa-t2",
        "Ecocash" => "ops-dsa-t3",
        "Innbucks" => "ops-dsa-t4",
        "Not recorded" => "ops-dsa-tnone",
        _ => "ops-dsa-t5"
    };

    private static string TenderLabel(string paymentMethod) => paymentMethod switch
    {
        "Ecocash" => "EcoCash",
        _ => paymentMethod
    };

    private static bool NeedsReference(string paymentMethod) => paymentMethod is "Ecocash" or "Innbucks";

    private static decimal AmountFor(List<DesktopSalesPaymentAmount> parts, string paymentMethod) =>
        parts.FirstOrDefault(part => part.PaymentMethod == paymentMethod)?.TotalAmount ?? 0m;

    private string MethodSub(DesktopSalesPaymentMethodRow row)
    {
        var text = Plural(row.SalesCount, "sale");

        if (row.SalesCount > 0)
        {
            text += $" · avg {Money(row.AverageSale)}";
        }

        return text;
    }

    private string StripDescription(DesktopSalesCurrencyAnalysis sales) =>
        "Takings by payment method: " + string.Join(", ", sales.ByPaymentMethod
            .Where(row => row.TotalAmount > 0)
            .Select(row => $"{TenderLabel(row.PaymentMethod)} {Pct(row.ShareOfValuePercent)}"));

    private string HourDescription(List<DesktopSalesHourRow> slots) =>
        "Takings by hour of day: " + string.Join(", ", slots
            .Where(slot => slot.TotalAmount > 0)
            .Select(slot => $"{HourLabel(slot.Hour)} {Money(slot.TotalAmount)}"));

    // ── Text ─────────────────────────────────────────────────────────────

    private string Money(decimal value) =>
        $"{Currency} {value.ToString("N2", CultureInfo.InvariantCulture)}".Trim();

    /// <summary>An amount without its currency, for where the currency is set apart beside it.</summary>
    private static string Amount(decimal value) =>
        value.ToString("N2", CultureInfo.InvariantCulture);

    private static string Pct(decimal percent) =>
        percent.ToString("0.#", CultureInfo.InvariantCulture) + "%";

    private static string Weight(decimal value) =>
        value.ToString(CultureInfo.InvariantCulture);

    private static string Percent(decimal part, decimal whole) =>
        whole <= 0 ? "0%" : (part / whole * 100m).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    private static string Plural(int count, string noun) =>
        $"{count.ToString("N0", CultureInfo.InvariantCulture)} {noun}{(count == 1 ? "" : "s")}";

    private static string HourLabel(int hour) => $"{hour % 24:00}:00";

    /// <summary>An hour's height, by whichever measure the trading pattern is set to.</summary>
    private decimal HourValue(DesktopSalesHourRow slot) =>
        measure == MeasureSales ? slot.SalesCount : slot.TotalAmount;

    /// <summary>The figure over an hour's column where the hours lead: whole units, the currency is in the readout.</summary>
    private string HourFigure(DesktopSalesHourRow slot) =>
        measure == MeasureSales
            ? slot.SalesCount.ToString("N0", CultureInfo.InvariantCulture)
            : slot.TotalAmount.ToString("N0", CultureInfo.InvariantCulture);

    private static string DayLabel(DateTime date) => date.ToString("ddd dd MMM", CultureInfo.InvariantCulture);

    public void Dispose()
    {
        isDisposed = true;
        loadCts.Cancel();
        loadCts.Dispose();
        toastCts.Cancel();
        toastCts.Dispose();
    }
}
