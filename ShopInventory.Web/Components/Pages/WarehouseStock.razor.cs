using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using ShopInventory.Web.Common;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Components.Pages;

/// <summary>
/// /warehouse-stock: what the dispatch (DIS…) and CM warehouses have on hand, for a sales rep.
/// </summary>
/// <remarks>
/// <para><b>Where the figures come from.</b> The Web's warehouse stock cache, the same rows Stock in
/// Hand shows for Now: SAP's OnHand and IsCommited, refreshed from SAP when a read finds them older than
/// <see cref="WarehouseStockCacheService.CacheExpiry"/>. The header says how old the oldest warehouse's
/// figures are, and Refresh reads SAP again for any warehouse not read in the last minute.</para>
///
/// <para><b>The URL carries the warehouse</b> (<c>?warehouse=DISPCH</c>), so a link to one warehouse's
/// stock opens on it.</para>
///
/// <para>Batches are read only for the item picked, from each warehouse that has some of it on hand:
/// the stock rows know nothing of batches, and a read per item per warehouse is a SAP call.</para>
/// </remarks>
public partial class WarehouseStock : IDisposable
{
    [Inject] private IWarehouseStockCacheService StockCache { get; set; } = default!;
    [Inject] private IMasterDataCacheService MasterData { get; set; } = default!;
    [Inject] private IProductService Products { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<WarehouseStock> Logger { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "warehouse")] public string? WarehouseQuery { get; set; }

    /// <summary>Refresh skips a warehouse SAP was read for more recently than this.</summary>
    internal static readonly TimeSpan RefreshGap = TimeSpan.FromMinutes(1);

    private sealed record Filter(string Key, string Label);

    private static readonly Filter[] Filters =
    [
        new("all", "All"),
        new("in", "In stock"),
        new("out", "Out of stock")
    ];

    private List<SalesWarehouse> warehouses = [];
    private List<SalesStockItem> items = [];
    private List<string> unreadWarehouses = [];

    /// <summary>Warehouses shown with the figures of an earlier read, because the last try to read SAP failed.</summary>
    private List<string> staleWarehouses = [];

    /// <summary>The warehouse picked, or null for all of them.</summary>
    private string? scope;
    private string search = string.Empty;
    private string view = "all";

    private int loadVersion;
    private bool isLoading = true;
    private bool isRefreshing;
    private string? loadError;

    /// <summary>When the oldest of the warehouses' figures was read from SAP, UTC.</summary>
    private DateTime? readAtUtc;

    private string? selectedCode;

    /// <summary>
    /// Set by a click on an item: the next render brings the detail panel into view if it is
    /// stacked under the list, off screen.
    /// </summary>
    private bool revealDetail;
    private bool isLoadingBatches;
    private string? batchError;
    private List<SalesStockBatch> batches = [];

    private bool initialized;
    private bool disposed;

    protected override async Task OnParametersSetAsync()
    {
        if (initialized) return;
        initialized = true;

        using var pageReads = PageReads.Bind(PageLifetime);

        try
        {
            warehouses = SalesWarehouseStock.Warehouses(await MasterData.GetWarehousesAsync());
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not load the warehouse list for warehouse stock.");
            loadError = "The warehouse list could not be read from SAP.";
            isLoading = false;
            return;
        }

        scope = warehouses.FirstOrDefault(w => w.Code.Equals(WarehouseQuery?.Trim(), StringComparison.OrdinalIgnoreCase))?.Code;
        StockCache.SyncCompleted += OnSyncCompleted;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (warehouses.Count == 0)
        {
            isLoading = false;
            return;
        }

        var version = ++loadVersion;
        isLoading = true;
        loadError = null;
        StateHasChanged();

        try
        {
            var reads = await Task.WhenAll(warehouses.Select(warehouse => ReadAsync(warehouse.Code)));
            if (version != loadVersion || disposed) return;

            var stock = reads
                .Where(read => read.Rows is not null)
                .ToDictionary(read => read.Code, read => (IReadOnlyList<ProductDto>)read.Rows!, StringComparer.OrdinalIgnoreCase);

            unreadWarehouses = reads.Where(read => read.Rows is null).Select(read => read.Code).ToList();
            staleWarehouses = reads.Where(read => read.Rows is not null && read.LastSyncFailed).Select(read => read.Code).ToList();
            items = SalesWarehouseStock.Items(stock, warehouses.Select(warehouse => warehouse.Code).ToList());
            readAtUtc = reads
                .Where(read => read.Rows is not null)
                .Select(read => read.ReadAtUtc)
                .DefaultIfEmpty(null)
                .Min();

            if (stock.Count == 0)
                loadError = "None of the warehouses' stock could be read from SAP. Try Refresh in a moment.";

            if (selectedCode is not null && Selected is null)
            {
                selectedCode = null;
                batches = [];
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Warehouse stock could not be read.");
            loadError = "The warehouses' stock could not be read.";
        }
        finally
        {
            if (version == loadVersion) isLoading = false;
            if (!disposed) await InvokeAsync(StateHasChanged);
        }
    }

    /// <summary>
    /// One warehouse's rows, when they were read from SAP, and whether the last try to read SAP again
    /// failed. Null rows when the read failed, which the page reports by warehouse rather than as an
    /// empty warehouse.
    /// </summary>
    private async Task<(string Code, List<ProductDto>? Rows, DateTime? ReadAtUtc, bool LastSyncFailed)> ReadAsync(string code)
    {
        try
        {
            var response = await StockCache.GetAllCachedStockAsync(code);
            if (response?.Products is null) return (code, null, null, false);

            // The rows' own time, not the sync record's: a failed sync moves that to the attempt while
            // the figures served are still the last ones SAP gave. None cached means these rows were
            // fetched from SAP for this read.
            var readAt = await StockCache.GetStockReadAtAsync(code) ?? DateTime.UtcNow;
            var sync = await StockCache.GetSyncStatusAsync(code);
            return (code, response.Products, readAt, sync is { SyncSuccessful: false });
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Warehouse stock could not read {Warehouse}.", code);
            return (code, null, null, false);
        }
    }

    /// <summary>
    /// A background refresh this page's reads started has landed: show its figures. Ignored while
    /// Refresh is running, which reloads once every warehouse it asked for is in.
    /// </summary>
    private void OnSyncCompleted(object? sender, string warehouseCode)
    {
        if (disposed || isRefreshing) return;
        if (!warehouses.Any(warehouse => warehouse.Code.Equals(warehouseCode, StringComparison.OrdinalIgnoreCase))) return;

        _ = InvokeAsync(LoadAsync);
    }

    private async Task RefreshAsync()
    {
        if (isRefreshing || warehouses.Count == 0) return;

        using var pageReads = PageReads.Bind(PageLifetime);
        isRefreshing = true;
        StateHasChanged();

        try
        {
            var now = DateTime.UtcNow;
            var due = new List<string>();
            foreach (var warehouse in warehouses)
            {
                var sync = await StockCache.GetSyncStatusAsync(warehouse.Code);
                if (sync is not { SyncSuccessful: true } || now - sync.LastSyncedAt >= RefreshGap)
                    due.Add(warehouse.Code);
            }

            await Task.WhenAll(due.Select(code => StockCache.SyncWarehouseStockAsync(code)));
            if (disposed) return;

            await LoadAsync();
            if (Selected is { } item) await LoadBatchesAsync(item);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Warehouse stock could not refresh from SAP.");
            loadError = "SAP could not be read just now. The figures shown are the last ones read.";
        }
        finally
        {
            isRefreshing = false;
            if (!disposed) await InvokeAsync(StateHasChanged);
        }
    }

    private void PickWarehouse(string? code)
    {
        scope = code;
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameter("warehouse", code), replace: true);
    }

    /// <summary>On a phone the item's panel is a page of its own over the list, up while this is set.</summary>
    private bool detailOpen;

    private Task OpenItemAsync(string itemCode)
    {
        detailOpen = true;
        return SelectAsync(itemCode);
    }

    private async Task SelectAsync(string itemCode)
    {
        if (string.Equals(selectedCode, itemCode, StringComparison.OrdinalIgnoreCase)) return;

        selectedCode = itemCode;
        revealDetail = true;
        if (Selected is { } item) await LoadBatchesAsync(item);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!revealDetail) return;
        revealDetail = false;

        try
        {
            await JS.InvokeVoidAsync("shopInventory.scrollIntoViewIfAway", "wst-detail");
        }
        catch (JSDisconnectedException)
        {
            // The tab closed between the click and the render; there is nothing to scroll.
        }
        catch (JSException ex)
        {
            // A browser still running an app.js from before the helper existed. The detail is
            // there either way; only the scroll to it is lost.
            Logger.LogDebug(ex, "The detail panel could not be scrolled into view.");
        }
    }

    private async Task LoadBatchesAsync(SalesStockItem item)
    {
        using var pageReads = PageReads.Bind(PageLifetime);
        isLoadingBatches = true;
        batchError = null;
        batches = [];
        StateHasChanged();

        try
        {
            var holders = item.Holdings.Where(holding => holding.OnHand > 0).Select(holding => holding.Warehouse).ToList();
            var reads = await Task.WhenAll(holders.Select(async warehouse =>
                (Warehouse: warehouse, Response: await Products.GetProductBatchesAsync(item.Code, warehouse))));
            if (!IsStillSelected(item)) return;

            batches = SalesWarehouseStock.Batches(reads
                .Where(read => read.Response is not null)
                .Select(read => (read.Warehouse, (IReadOnlyList<BatchDto>)(read.Response!.Batches ?? []))));

            var unread = reads.Where(read => read.Response is null).Select(read => read.Warehouse).ToList();
            if (unread.Count > 0)
                batchError = $"Batches could not be read for {string.Join(", ", unread)}.";
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Warehouse stock could not read batches for {Item}.", item.Code);
            if (IsStillSelected(item)) batchError = "The batches could not be read.";
        }
        finally
        {
            if (IsStillSelected(item)) isLoadingBatches = false;
            if (!disposed) await InvokeAsync(StateHasChanged);
        }
    }

    private bool IsStillSelected(SalesStockItem item) =>
        !disposed && string.Equals(selectedCode, item.Code, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        disposed = true;
        StockCache.SyncCompleted -= OnSyncCompleted;
    }

    // ── What the table shows ────────────────────────────────────────────────

    private sealed record Row(SalesStockItem Item, SalesStockFigures Figures);

    /// <summary>The items the picked warehouse holds, with their figures there (or across all).</summary>
    private List<Row> ScopedRows => items
        .Select(item => item.Figures(scope) is { } figures ? new Row(item, figures) : null)
        .OfType<Row>()
        .ToList();

    private List<Row> VisibleRows => ScopedRows
        .Where(row => Matches(row.Figures, view))
        .Where(row => string.IsNullOrWhiteSpace(search)
                      || row.Item.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)
                      || row.Item.Code.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
        .ToList();

    private static bool Matches(SalesStockFigures figures, string key) => key switch
    {
        "in" => figures.Status == SalesStockStatus.InStock,
        "out" => figures.Status == SalesStockStatus.OutOfStock,
        _ => true
    };

    private int CountFor(string key) => ScopedRows.Count(row => Matches(row.Figures, key));

    /// <summary>
    /// The holdings the last column lists: every warehouse with some of the item on hand (or less than
    /// none, which SAP allows and a rep should see) when all are shown, and otherwise the others that
    /// have some on hand.
    /// </summary>
    private IEnumerable<SalesStockHolding> WhereFor(SalesStockItem item) => scope is null
        ? item.Holdings.Where(holding => holding.OnHand != 0)
        : item.Holdings.Where(holding => !holding.Warehouse.Equals(scope, StringComparison.OrdinalIgnoreCase) && holding.OnHand > 0);

    private string WhereNoneText => scope is null ? "None on hand" : "Nowhere else";

    private SalesStockItem? Selected => selectedCode is null
        ? null
        : items.FirstOrDefault(item => item.Code.Equals(selectedCode, StringComparison.OrdinalIgnoreCase));

    // ── The warehouse cards ─────────────────────────────────────────────────

    private sealed record Card(string? Code, string Title, string Sub, int Items, int OutOfStock);

    private Card AllCard => new(
        null,
        "All DIS & CM",
        warehouses.Count == 1 ? "1 warehouse" : $"{warehouses.Count} warehouses",
        items.Count,
        items.Count(item => item.Figures(null)!.Status == SalesStockStatus.OutOfStock));

    private Card CardFor(SalesWarehouse warehouse)
    {
        var held = items.Select(item => item.In(warehouse.Code)).OfType<SalesStockHolding>().ToList();
        return new Card(
            warehouse.Code,
            warehouse.Code,
            warehouse.Name.Equals(warehouse.Code, StringComparison.OrdinalIgnoreCase) ? "—" : warehouse.Name,
            held.Count,
            held.Count(holding => holding.Status == SalesStockStatus.OutOfStock));
    }

    private IEnumerable<IGrouping<string, SalesWarehouse>> Groups => warehouses.GroupBy(warehouse => warehouse.Group);

    private static string GroupLabel(string group) => group == "DIS" ? "Dispatch · DIS" : group;

    private string CardMeta(Card card) =>
        isLoading && items.Count == 0 ? "Reading…" : $"{card.Items:N0} {(card.Items == 1 ? "item" : "items")}";

    private bool IsUnread(string? code) =>
        code is not null && unreadWarehouses.Contains(code, StringComparer.OrdinalIgnoreCase);

    // ── Labels ──────────────────────────────────────────────────────────────

    private string PanelTitle => scope is null ? "Items across DIS & CM" : $"Items in {scope}";

    private string WhereHead => scope is null ? "On hand by warehouse" : "Also on hand in";

    private string ReadAtText => isRefreshing
        ? "Reading SAP…"
        : readAtUtc is { } at
            ? $"SAP stock as at {ReadAtLabel(at, DateTime.UtcNow)}"
            : isLoading ? "Reading…" : "Not read yet";

    /// <summary>
    /// The time the figures were read, in CAT, with the date when it is not today: figures kept
    /// through a SAP outage that began yesterday must not pass for this afternoon's.
    /// </summary>
    internal static string ReadAtLabel(DateTime atUtc, DateTime nowUtc)
    {
        var at = IAuditService.ToCAT(atUtc);
        return at.Date == IAuditService.ToCAT(nowUtc).Date
            ? at.ToString("HH:mm", CultureInfo.InvariantCulture)
            : at.ToString("d MMM, HH:mm", CultureInfo.InvariantCulture);
    }

    private string EmptyText => items.Count == 0
        ? "No item has stock on hand or committed in these warehouses."
        : string.IsNullOrWhiteSpace(search)
            ? "No item matches."
            : "No item matches. An item at zero in every DIS and CM warehouse is not listed.";

    private string NameOf(string code) =>
        warehouses.FirstOrDefault(warehouse => warehouse.Code.Equals(code, StringComparison.OrdinalIgnoreCase)) is { } warehouse
        && !warehouse.Name.Equals(code, StringComparison.OrdinalIgnoreCase)
            ? warehouse.Name
            : string.Empty;

    private string NotCarriedText(SalesStockItem item)
    {
        var missing = warehouses
            .Where(warehouse => item.In(warehouse.Code) is null && !IsUnread(warehouse.Code))
            .Select(warehouse => warehouse.Code)
            .ToList();
        return missing.Count == 0
            ? "Held in every DIS and CM warehouse."
            : $"None on hand or committed in {string.Join(", ", missing)}.";
    }

    private static string StatusLabel(SalesStockStatus status) => status switch
    {
        SalesStockStatus.InStock => "In stock",
        _ => "Out of stock"
    };

    private static string StatusClass(SalesStockStatus status) =>
        status == SalesStockStatus.InStock ? "is-ok" : string.Empty;

    /// <summary>A holding's on hand as a share of the largest on hand among the item's warehouses.</summary>
    private static string BarWidth(SalesStockHolding holding, SalesStockItem item)
    {
        var largest = item.Holdings.Max(h => h.OnHand);
        if (largest <= 0 || holding.OnHand <= 0) return "0%";
        return (Math.Min(1m, holding.OnHand / largest) * 100m).ToString("0.#", CultureInfo.InvariantCulture) + "%";
    }

    private static string ExpiryText(DateTime? expiry) =>
        expiry is { } date ? date.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "No expiry";

    private static string ExpiryClass(DateTime? expiry) =>
        SalesWarehouseStock.ExpiryOf(expiry, IAuditService.ToCAT(DateTime.UtcNow)) switch
        {
            BatchExpiry.Expired => "is-bad",
            BatchExpiry.Soon => "is-warn",
            _ => string.Empty
        };

    private static string ExpiryTitle(DateTime? expiry) =>
        SalesWarehouseStock.ExpiryOf(expiry, IAuditService.ToCAT(DateTime.UtcNow)) switch
        {
            BatchExpiry.Expired => "Expired",
            BatchExpiry.Soon => $"Expires within {SalesWarehouseStock.ExpiresSoonDays} days",
            _ => string.Empty
        };

    /// <summary>What a warehouse has committed, for the line under its on hand.</summary>
    private static string CommittedText(decimal committed) =>
        committed == 0 ? "nothing committed" : $"{Qty(committed)} committed";

    private static string Qty(decimal value)
    {
        var text = value == Math.Round(value)
            ? Math.Abs(value).ToString("N0", CultureInfo.InvariantCulture)
            : Math.Abs(value).ToString("N2", CultureInfo.InvariantCulture);
        return value < 0 ? "−" + text : text;
    }

    private static string QtyClass(decimal quantity) => quantity switch
    {
        > 0 => string.Empty,
        0 => "wst-zero",
        _ => "wst-neg"
    };
}
