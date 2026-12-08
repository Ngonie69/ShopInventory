using Microsoft.EntityFrameworkCore;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using System.Net.Http.Json;
using System.Text.Json;

namespace ShopInventory.Web.Services;

public interface IWarehouseStockCacheService
{
    /// <summary>
    /// Gets cached stock for a warehouse. Returns cached data immediately if available,
    /// and triggers background sync if cache is stale.
    /// </summary>
    /// <param name="warehouseCode">
    /// The SAP warehouse. It is what the cache is keyed by, so an unknown code reads as an empty
    /// warehouse rather than an error.
    /// </param>
    /// <param name="page">1-based, applied after the search has run across the whole warehouse.</param>
    /// <param name="pageSize">Rows per page. The count returned describes the filtered set, not the page.</param>
    /// <param name="search">
    /// Optional item code / name / barcode substring, matched across the whole
    /// warehouse before paging — so a caller's filter reaches every row rather than
    /// only the page already in hand.
    /// </param>
    /// <param name="cancellationToken">Cancels this read's database work.</param>
    Task<WarehouseProductsPagedResponse?> GetCachedStockAsync(
        string warehouseCode,
        int page = 1,
        int pageSize = 20,
        string? search = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets ALL cached stock for a warehouse without pagination.
    /// Returns cached data immediately if available, and triggers background sync if stale.
    /// Falls back to fetching all pages from the API if no cache exists.
    /// </summary>
    Task<WarehouseProductsResponse?> GetAllCachedStockAsync(string warehouseCode);

    /// <summary>
    /// Gets stock for specific items in a warehouse, using cached rows when fresh and SAP fallback when needed.
    /// </summary>
    Task<IReadOnlyDictionary<string, ProductDto>> GetStockForItemsAsync(
        string warehouseCode,
        IEnumerable<string> itemCodes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// In-stock figures straight from the local cache — no SAP call, no sync, however old the rows.
    /// For hints that must cost nothing to show, like stock beside each match in a search list or
    /// which other warehouse holds an item; anything that decides must read through
    /// <see cref="GetStockForItemsAsync"/> instead.
    /// </summary>
    /// <param name="warehouseCode">One warehouse, or null for every cached warehouse.</param>
    /// <param name="itemCodes">The items to read, or null for every item cached for the warehouse.</param>
    /// <param name="cancellationToken">Cancels the database read.</param>
    Task<IReadOnlyList<CachedStockFigure>> PeekCachedInStockAsync(
        string? warehouseCode,
        IReadOnlyCollection<string>? itemCodes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds one item in a warehouse by barcode, falling back to an item-code match
    /// so a hand-typed code works in the same field. Served from the cache, which is
    /// where the barcode already is — the paged stock query selects OITM.CodeBars.
    /// </summary>
    Task<ProductDto?> FindByBarcodeAsync(
        string warehouseCode,
        string barcode,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts across every cached row for a warehouse, not just one page — so a
    /// figure shown beside a paged list describes the warehouse it names.
    /// </summary>
    Task<WarehouseStockSummary> GetStockSummaryAsync(
        string warehouseCode,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Forces a full sync of stock data for a warehouse
    /// </summary>
    Task<bool> SyncWarehouseStockAsync(string warehouseCode);

    /// <summary>
    /// Gets the sync status for a warehouse
    /// </summary>
    Task<CacheSyncInfo?> GetSyncStatusAsync(string warehouseCode);

    /// <summary>
    /// When the warehouse's cached rows were read from SAP, UTC, or null when it has none. Unlike
    /// <see cref="GetSyncStatusAsync"/>'s time, which a failed sync moves to the attempt, this is
    /// the sync that wrote the figures being served.
    /// </summary>
    Task<DateTime?> GetStockReadAtAsync(string warehouseCode);

    /// <summary>
    /// Event raised when background sync completes
    /// </summary>
    event EventHandler<string>? SyncCompleted;
}

/// <summary>One cached in-stock figure: SAP's OnHand for an item in a warehouse, as last synced.</summary>
public sealed record CachedStockFigure(string WarehouseCode, string ItemCode, decimal InStock);

public class WarehouseStockCacheService : IWarehouseStockCacheService
{
    private readonly IDbContextFactory<WebAppDbContext> _dbContextFactory;
    private readonly HttpClient _httpClient;
    private readonly ILogger<WarehouseStockCacheService> _logger;
    /// <summary>
    /// How long a warehouse's rows are served before a resync. Fifteen minutes rather than the five
    /// it was: every expiry costs SAP the whole warehouse again — one stored query over every item
    /// in it — and on 2026-09-21 those sweeps were the largest share of this application's load on
    /// the HANA server. The rows are a picker's stock figures and a dashboard's counts; the transfer
    /// and sale posts that have to be exact validate against SAP themselves.
    /// </summary>
    internal static readonly TimeSpan CacheExpiry = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// How many warehouses may refresh at once.
    /// </summary>
    /// <remarks>
    /// It was one, shared by every warehouse, and a whole-warehouse read can take four minutes when
    /// SAP is slow, so one slow warehouse held every other warehouse's refresh behind it. Only one
    /// refresh per warehouse can be waiting here (see <see cref="CacheRefresh"/>), so two slots
    /// bound the SAP load without a queue of repeats.
    /// </remarks>
    private static readonly SemaphoreSlim _refreshSlots = new(2, 2);

    public event EventHandler<string>? SyncCompleted;

    public WarehouseStockCacheService(
        IDbContextFactory<WebAppDbContext> dbContextFactory,
        HttpClient httpClient,
        ILogger<WarehouseStockCacheService> logger)
    {
        _dbContextFactory = dbContextFactory;
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<WarehouseProductsPagedResponse?> GetCachedStockAsync(
        string warehouseCode,
        int page = 1,
        int pageSize = 20,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("GetCachedStockAsync called for warehouse {WarehouseCode}, page {Page}, pageSize {PageSize}", warehouseCode, page, pageSize);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        _logger.LogDebug("DbContext created successfully");

        var cacheKey = $"WarehouseStock_{warehouseCode}";
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim().ToLowerInvariant();

        try
        {
            var syncInfo = await dbContext.CacheSyncInfo.FindAsync([cacheKey], cancellationToken);
            _logger.LogDebug("CacheSyncInfo lookup completed. Found: {Found}", syncInfo != null);

            var isCacheStale = CacheRefresh.IsDue(syncInfo, CacheExpiry, DateTime.UtcNow);

            // Get cached data. The search is applied before both the count and the
            // page, so the total describes the same set the rows came from.
            _logger.LogDebug("Attempting to query CachedWarehouseStocks table for warehouse {WarehouseCode}", warehouseCode);
            var matching = dbContext.CachedWarehouseStocks
                .AsNoTracking()
                .Where(s => s.WarehouseCode == warehouseCode);

            if (term is not null)
            {
                matching = matching.Where(s =>
                    s.ItemCode.ToLower().Contains(term) ||
                    (s.ItemName != null && s.ItemName.ToLower().Contains(term)) ||
                    (s.BarCode != null && s.BarCode.ToLower().Contains(term)));
            }

            var cachedCount = await matching.CountAsync(cancellationToken);
            _logger.LogDebug("CachedWarehouseStocks count query completed. Count: {Count}", cachedCount);

            // A search that matches nothing is an answer, not a cache miss — falling
            // through to the API here would refetch the warehouse and still find
            // nothing.
            if (cachedCount > 0 || (term is not null && await dbContext.CachedWarehouseStocks
                    .AnyAsync(s => s.WarehouseCode == warehouseCode, cancellationToken)))
            {
                // Return cached data
                var skip = (page - 1) * pageSize;
                var cachedItems = await matching
                    .OrderBy(s => s.ItemCode)
                    .Skip(skip)
                    .Take(pageSize)
                    .ToListAsync(cancellationToken);

                var response = new WarehouseProductsPagedResponse
                {
                    WarehouseCode = warehouseCode,
                    Page = page,
                    PageSize = pageSize,
                    Count = cachedCount,
                    HasMore = skip + cachedItems.Count < cachedCount,
                    Products = cachedItems.Select(MapCachedToProduct).ToList()
                };

                // Trigger background sync if cache is stale
                if (isCacheStale)
                {
                    CacheRefresh.StartInBackground(cacheKey, () => InRefreshSlotAsync(() => SyncWarehouseStockInBackgroundAsync(warehouseCode)));
                }

                return response;
            }
        }
        catch (Npgsql.PostgresException pgEx)
        {
            _logger.LogError(pgEx, "PostgreSQL error querying CachedWarehouseStocks. SqlState: {SqlState}, Message: {Message}, Position: {Position}",
                pgEx.SqlState, pgEx.MessageText, pgEx.Position);
            _logger.LogError("Full PostgreSQL exception details: {Details}", pgEx.ToString());
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error querying cache tables: {Message}", ex.Message);
            throw;
        }

        // No cached data - fetch first page from API and start background sync
        _logger.LogInformation("No cached stock for warehouse {WarehouseCode}, fetching from API", warehouseCode);

        try
        {
            // Fetch first page immediately
            var apiResponse = await FetchStockFromApiAsync(
                warehouseCode,
                page,
                pageSize,
                cancellationToken);
            if (apiResponse != null && apiResponse.Items?.Any() == true)
            {
                // Save first page to cache
                await SaveStockToCacheAsync(warehouseCode, apiResponse.Items);

                // Start background sync for remaining items
                CacheRefresh.StartInBackground(cacheKey, () => InRefreshSlotAsync(() => SyncRemainingStockInBackgroundAsync(warehouseCode, apiResponse.HasMore)));

                var products = apiResponse.Items.Select(MapStockToProduct).ToList();

                // This branch runs only while the warehouse has no cache at all, so
                // a search can only be applied to the page in hand. Count follows
                // the rows so the two agree; HasMore tells the caller the figure is
                // a floor, not a total.
                if (term is not null)
                {
                    products = products
                        .Where(p => Matches(p.ItemCode, term) || Matches(p.ItemName, term) || Matches(p.BarCode, term))
                        .ToList();
                }

                return new WarehouseProductsPagedResponse
                {
                    WarehouseCode = apiResponse.WarehouseCode,
                    Page = apiResponse.Page,
                    PageSize = apiResponse.PageSize,
                    Count = term is null ? apiResponse.Count : products.Count,
                    HasMore = apiResponse.HasMore,
                    Products = products
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching stock from API for warehouse {WarehouseCode}", warehouseCode);
        }

        return null;
    }

    public async Task<WarehouseProductsResponse?> GetAllCachedStockAsync(string warehouseCode)
    {
        _logger.LogInformation("GetAllCachedStockAsync called for warehouse {WarehouseCode}", warehouseCode);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var cacheKey = $"WarehouseStock_{warehouseCode}";

        try
        {
            var syncInfo = await dbContext.CacheSyncInfo.FindAsync(cacheKey);
            var isCacheStale = CacheRefresh.IsDue(syncInfo, CacheExpiry, DateTime.UtcNow);

            // Get ALL cached data (no pagination)
            var cachedItems = await dbContext.CachedWarehouseStocks
                .AsNoTracking()
                .Where(s => s.WarehouseCode == warehouseCode)
                .OrderBy(s => s.ItemCode)
                .ToListAsync();

            if (cachedItems.Count > 0)
            {
                _logger.LogInformation("Returning {Count} cached products for warehouse {WarehouseCode}", cachedItems.Count, warehouseCode);

                // Trigger background sync if cache is stale
                if (isCacheStale)
                {
                    CacheRefresh.StartInBackground(cacheKey, () => InRefreshSlotAsync(() => SyncWarehouseStockInBackgroundAsync(warehouseCode)));
                }

                return new WarehouseProductsResponse
                {
                    WarehouseCode = warehouseCode,
                    TotalProducts = cachedItems.Count,
                    ProductsWithBatches = 0,
                    Products = cachedItems.Select(MapCachedToProduct).ToList()
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error querying all cached stock for warehouse {WarehouseCode}", warehouseCode);
            throw;
        }

        // No cached data - do a full sync from API
        _logger.LogInformation("No cached stock for warehouse {WarehouseCode}, triggering full sync", warehouseCode);

        try
        {
            // Fetch first page to return immediately
            var firstPage = await FetchStockFromApiAsync(warehouseCode, 1, 100);
            if (firstPage?.Items?.Any() == true)
            {
                await SaveStockToCacheAsync(warehouseCode, firstPage.Items);

                // Start background sync for remaining items
                CacheRefresh.StartInBackground(cacheKey, () => InRefreshSlotAsync(() => SyncRemainingStockInBackgroundAsync(warehouseCode, firstPage.HasMore)));

                var products = firstPage.Items.Select(MapStockToProduct).ToList();
                return new WarehouseProductsResponse
                {
                    WarehouseCode = warehouseCode,
                    TotalProducts = firstPage.Count,
                    ProductsWithBatches = 0,
                    Products = products
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching stock from API for warehouse {WarehouseCode}", warehouseCode);
        }

        return null;
    }

    public async Task<ProductDto?> FindByBarcodeAsync(
        string warehouseCode,
        string barcode,
        CancellationToken cancellationToken = default)
    {
        var term = barcode?.Trim();
        if (string.IsNullOrWhiteSpace(warehouseCode) || string.IsNullOrWhiteSpace(term))
            return null;

        // Lowered here rather than inside the expression tree, so the comparison is
        // unambiguously a parameter against a translated LOWER(column).
        var lowered = term.ToLowerInvariant();

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var warehouseRows = dbContext.CachedWarehouseStocks
            .AsNoTracking()
            .Where(s => s.WarehouseCode == warehouseCode);

        // Barcode first — that is what the field is for. The item-code fallback is
        // for the half of the traffic that types rather than scans; both are exact,
        // because a scan that resolved to "something similar" would be worse than
        // no result at all.
        var match = await warehouseRows
            .Where(s => s.BarCode != null && s.BarCode.ToLower() == lowered)
            .OrderBy(s => s.ItemCode)
            .FirstOrDefaultAsync(cancellationToken)
            ?? await warehouseRows
                .Where(s => s.ItemCode.ToLower() == lowered)
                .FirstOrDefaultAsync(cancellationToken);

        if (match is not null)
            return MapCachedToProduct(match);

        // With rows cached for this warehouse, no match is a real answer.
        var cachedForWarehouse = await warehouseRows.AnyAsync(cancellationToken);
        if (cachedForWarehouse)
            return null;

        // Nothing cached at all, so try SAP before saying no. Note the limit: the
        // items endpoint takes item codes, so this rescues a typed item code and
        // not a true barcode — a barcode still needs the warehouse synced. Which is
        // why the page offers a sync when a warehouse comes back empty.

        var apiItems = await FetchStockForItemsFromApiAsync(warehouseCode, [term], cancellationToken);
        var apiMatch = apiItems.FirstOrDefault(item =>
            string.Equals(item.BarCode?.Trim(), term, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.ItemCode?.Trim(), term, StringComparison.OrdinalIgnoreCase));

        return apiMatch is null ? null : MapStockToProduct(apiMatch);
    }

    public async Task<WarehouseStockSummary> GetStockSummaryAsync(
        string warehouseCode,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // One aggregate round trip rather than materialising the warehouse.
        var counts = await dbContext.CachedWarehouseStocks
            .AsNoTracking()
            .Where(s => s.WarehouseCode == warehouseCode)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                InStock = g.Count(s => s.InStock > 0),
                Committed = g.Count(s => s.Committed > 0),
                OnOrder = g.Count(s => s.Ordered > 0)
            })
            // Single, not First: one group is one row or none, and EF warns on a predicate-less
            // First over a GroupBy when the query compiles.
            .SingleOrDefaultAsync(cancellationToken);

        if (counts is null)
            return new WarehouseStockSummary(0, 0, 0, 0, 0);

        return new WarehouseStockSummary(
            counts.Total,
            counts.InStock,
            counts.Total - counts.InStock,
            counts.Committed,
            counts.OnOrder);
    }

    public Task<bool> SyncWarehouseStockAsync(string warehouseCode) =>
        CacheRefresh.RunNowAsync(
            $"WarehouseStock_{warehouseCode}",
            () => InRefreshSlotAsync(() => SyncWarehouseStockInBackgroundAsync(warehouseCode)));

    private static async Task<T> InRefreshSlotAsync<T>(Func<Task<T>> refresh)
    {
        // Shared: the slots are process-wide and the stock read fills every user's cache.
        using var sharedLoad = PageReads.Detach();
        await _refreshSlots.WaitAsync();
        try
        {
            return await refresh();
        }
        finally
        {
            _refreshSlots.Release();
        }
    }

    private static Task InRefreshSlotAsync(Func<Task> refresh) =>
        InRefreshSlotAsync(async () =>
        {
            await refresh();
            return true;
        });

    public async Task<IReadOnlyDictionary<string, ProductDto>> GetStockForItemsAsync(
        string warehouseCode,
        IEnumerable<string> itemCodes,
        CancellationToken cancellationToken = default)
    {
        var requestedCodes = itemCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToList();

        if (string.IsNullOrWhiteSpace(warehouseCode) || requestedCodes.Count == 0)
            return new Dictionary<string, ProductDto>(StringComparer.OrdinalIgnoreCase);

        var results = new Dictionary<string, ProductDto>(StringComparer.OrdinalIgnoreCase);
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var cacheKey = $"WarehouseStock_{warehouseCode}";
        var syncInfo = await dbContext.CacheSyncInfo.FindAsync([cacheKey], cancellationToken);
        var cacheFresh = syncInfo != null &&
                         syncInfo.SyncSuccessful &&
                         DateTime.UtcNow - syncInfo.LastSyncedAt <= CacheExpiry;

        var cachedItems = await dbContext.CachedWarehouseStocks
            .AsNoTracking()
            .Where(s => s.WarehouseCode == warehouseCode && requestedCodes.Contains(s.ItemCode))
            .ToListAsync(cancellationToken);

        foreach (var cachedItem in cachedItems)
        {
            if (!string.IsNullOrWhiteSpace(cachedItem.ItemCode))
                results[cachedItem.ItemCode] = MapCachedToProduct(cachedItem);
        }

        if (cacheFresh && results.Count == requestedCodes.Count)
            return results;

        var apiItems = await FetchStockForItemsFromApiAsync(warehouseCode, requestedCodes, cancellationToken);
        if (apiItems.Count > 0)
        {
            await SaveStockToCacheAsync(warehouseCode, apiItems);

            foreach (var apiItem in apiItems)
            {
                if (!string.IsNullOrWhiteSpace(apiItem.ItemCode))
                    results[apiItem.ItemCode] = MapStockToProduct(apiItem);
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<CachedStockFigure>> PeekCachedInStockAsync(
        string? warehouseCode,
        IReadOnlyCollection<string>? itemCodes,
        CancellationToken cancellationToken = default)
    {
        // Both filters open would read every cached row in every warehouse.
        if (string.IsNullOrWhiteSpace(warehouseCode) && (itemCodes is null || itemCodes.Count == 0))
            return [];

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = dbContext.CachedWarehouseStocks.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(warehouseCode))
        {
            var code = warehouseCode.Trim();
            rows = rows.Where(s => s.WarehouseCode == code);
        }

        if (itemCodes is { Count: > 0 })
        {
            var codes = itemCodes
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            rows = rows.Where(s => codes.Contains(s.ItemCode));
        }

        return await rows
            .Select(s => new CachedStockFigure(s.WarehouseCode, s.ItemCode, s.InStock))
            .ToListAsync(cancellationToken);
    }

    public async Task<CacheSyncInfo?> GetSyncStatusAsync(string warehouseCode)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var cacheKey = $"WarehouseStock_{warehouseCode}";
        return await dbContext.CacheSyncInfo.FindAsync(cacheKey);
    }

    public async Task<DateTime?> GetStockReadAtAsync(string warehouseCode)
    {
        // A successful sync writes every row of the warehouse with one time; a failed one writes none.
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        return await dbContext.CachedWarehouseStocks
            .AsNoTracking()
            .Where(s => s.WarehouseCode == warehouseCode)
            .MaxAsync(s => (DateTime?)s.LastSyncedAt);
    }

    private async Task<bool> SyncWarehouseStockInBackgroundAsync(string warehouseCode)
    {
        // One refresh per warehouse at a time is the caller's claim (CacheRefresh), not a lock here.
        try
        {
            _logger.LogInformation("Starting full stock sync for warehouse {WarehouseCode}", warehouseCode);

            // The whole warehouse in one request. This used to page through the API a hundred rows
            // at a time, and the API answers each such page by running the warehouse's stored stock
            // query on SAP again and skipping to the page — so a warehouse of four thousand items
            // cost forty executions of a query over all four thousand. The unpaged read the API
            // already has fetches the same rows in pages of five hundred on the SAP side and
            // returns them together.
            var allItems = await FetchWholeWarehouseFromApiAsync(warehouseCode);

            if (allItems is null)
            {
                // Not an empty warehouse: the read failed or timed out, and the rows already cached
                // are better than none. Recorded as a failed sync so the next read tries again
                // rather than serving the old rows for the whole expiry as if they were fresh.
                await UpdateSyncInfoAsync(warehouseCode, 0, false, "The warehouse could not be read from the API");
                return false;
            }

            if (allItems.Any())
            {
                await ReplaceWarehouseStockCacheAsync(warehouseCode, allItems);
                await UpdateSyncInfoAsync(warehouseCode, allItems.Count, true, null);
                _logger.LogInformation("Completed stock sync for warehouse {WarehouseCode}: {Count} items", warehouseCode, allItems.Count);
                SyncCompleted?.Invoke(this, warehouseCode);
                return true;
            }
            else
            {
                await UpdateSyncInfoAsync(warehouseCode, 0, true, "No items found");
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during stock sync for warehouse {WarehouseCode}", warehouseCode);
            await UpdateSyncInfoAsync(warehouseCode, 0, false, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Finishes a warehouse whose first page was fetched and cached to answer a read straight away.
    /// </summary>
    private async Task SyncRemainingStockInBackgroundAsync(string warehouseCode, bool hasMore)
    {
        if (!hasMore)
        {
            // The first page was the whole warehouse and is already cached. This writes the sync
            // record it was missing: without one, every read treated the warehouse as never synced
            // and started a full sync of rows it already had.
            try
            {
                await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
                var cachedCount = await dbContext.CachedWarehouseStocks
                    .CountAsync(s => s.WarehouseCode == warehouseCode);

                await UpdateSyncInfoAsync(warehouseCode, cachedCount, true, null);
                SyncCompleted?.Invoke(this, warehouseCode);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error recording the stock sync for warehouse {WarehouseCode}", warehouseCode);
            }

            return;
        }

        // The rest of the warehouse is read the same way as the whole of it: one request, after
        // which the first page's rows are replaced along with everything else. Paging on from page
        // two used to cost SAP one execution of the warehouse's stock query per hundred rows.
        await SyncWarehouseStockInBackgroundAsync(warehouseCode);
    }

    /// <summary>
    /// Every stock row in a warehouse, from the API's unpaged read. Null when the read failed, as
    /// against an empty list for a warehouse with no rows.
    /// </summary>
    private async Task<List<StockItemDto>?> FetchWholeWarehouseFromApiAsync(
        string warehouseCode,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Longer than a page used to be allowed: this is the whole warehouse, which the API reads
            // from SAP in pages of five hundred, each under its own stock budget. Still inside the
            // client's five-minute timeout, so a hung read ends here and is recorded rather than lost.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMinutes(4));

            // Packaging stock is not cached, and asking for it is a further SAP read per warehouse.
            var encodedWarehouse = Uri.EscapeDataString(warehouseCode);
            var response = await _httpClient.GetFromJsonAsync<StockItemsApiResponse>(
                $"api/stock/warehouse/{encodedWarehouse}?includePackagingStock=false",
                _jsonOptions,
                cts.Token);

            return response?.Items ?? [];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Stock read timed out for warehouse {WarehouseCode}", warehouseCode);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading stock from the API for warehouse {WarehouseCode}", warehouseCode);
            return null;
        }
    }

    private async Task<StockPagedApiResponse?> FetchStockFromApiAsync(
        string warehouseCode,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Use a 60-second timeout for individual stock fetch requests
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            return await _httpClient.GetFromJsonAsync<StockPagedApiResponse>(
                $"api/stock/warehouse/{warehouseCode}/paged?page={page}&pageSize={pageSize}", _jsonOptions, cts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Stock fetch timed out for warehouse {WarehouseCode}, page {Page}", warehouseCode, page);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching stock from API for warehouse {WarehouseCode}, page {Page}", warehouseCode, page);
            return null;
        }
    }

    private async Task<List<StockItemDto>> FetchStockForItemsFromApiAsync(
        string warehouseCode,
        List<string> itemCodes,
        CancellationToken cancellationToken)
    {
        try
        {
            var encodedWarehouse = Uri.EscapeDataString(warehouseCode);
            var encodedCodes = string.Join(",", itemCodes.Select(Uri.EscapeDataString));
            var response = await _httpClient.GetFromJsonAsync<StockItemsApiResponse>(
                $"api/stock/warehouse/{encodedWarehouse}/items?itemCodes={encodedCodes}",
                _jsonOptions,
                cancellationToken);

            return response?.Items ?? [];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Item stock fetch timed out for warehouse {WarehouseCode}", warehouseCode);
            return [];
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching item stock from API for warehouse {WarehouseCode}", warehouseCode);
            return [];
        }
    }

    private async Task SaveStockToCacheAsync(string warehouseCode, List<StockItemDto> items)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var now = DateTime.UtcNow;
        var distinctItems = items
            .Where(item => !string.IsNullOrWhiteSpace(item.ItemCode))
            .GroupBy(item => item.ItemCode!, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToList();
        var itemCodes = distinctItems.Select(item => item.ItemCode!).ToList();
        var existingByItemCode = (await dbContext.CachedWarehouseStocks
                .Where(stock => stock.WarehouseCode == warehouseCode && itemCodes.Contains(stock.ItemCode))
                .ToListAsync())
            .GroupBy(stock => stock.ItemCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var item in distinctItems)
        {
            if (existingByItemCode.TryGetValue(item.ItemCode!, out var existing))
            {
                existing.ItemName = item.ItemName;
                existing.BarCode = item.BarCode;
                existing.InStock = item.InStock;
                existing.Committed = item.Committed;
                existing.Ordered = item.Ordered;
                existing.Available = item.Available;
                existing.UoM = item.UoM;
                existing.LastSyncedAt = now;
            }
            else
            {
                dbContext.CachedWarehouseStocks.Add(new CachedWarehouseStock
                {
                    ItemCode = item.ItemCode ?? string.Empty,
                    ItemName = item.ItemName,
                    BarCode = item.BarCode,
                    WarehouseCode = warehouseCode,
                    InStock = item.InStock,
                    Committed = item.Committed,
                    Ordered = item.Ordered,
                    Available = item.Available,
                    UoM = item.UoM,
                    LastSyncedAt = now
                });
            }
        }

        await dbContext.SaveChangesAsync();
    }

    private async Task ReplaceWarehouseStockCacheAsync(string warehouseCode, List<StockItemDto> items)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();

        // Delete existing stock for this warehouse
        await dbContext.CachedWarehouseStocks
            .Where(s => s.WarehouseCode == warehouseCode)
            .ExecuteDeleteAsync();

        // Add all new items
        var now = DateTime.UtcNow;
        var newItems = items.Select(item => new CachedWarehouseStock
        {
            ItemCode = item.ItemCode ?? string.Empty,
            ItemName = item.ItemName,
            BarCode = item.BarCode,
            WarehouseCode = warehouseCode,
            InStock = item.InStock,
            Committed = item.Committed,
            Ordered = item.Ordered,
            Available = item.Available,
            UoM = item.UoM,
            LastSyncedAt = now
        }).ToList();

        dbContext.CachedWarehouseStocks.AddRange(newItems);
        await dbContext.SaveChangesAsync();
    }

    private async Task UpdateSyncInfoAsync(string warehouseCode, int itemCount, bool success, string? error)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var cacheKey = $"WarehouseStock_{warehouseCode}";

        var syncInfo = await dbContext.CacheSyncInfo.FindAsync(cacheKey);
        if (syncInfo == null)
        {
            syncInfo = new CacheSyncInfo { CacheKey = cacheKey };
            dbContext.CacheSyncInfo.Add(syncInfo);
        }

        syncInfo.LastSyncedAt = DateTime.UtcNow;
        syncInfo.ItemCount = itemCount;
        syncInfo.SyncSuccessful = success;
        syncInfo.LastError = error;

        await dbContext.SaveChangesAsync();
    }

    private static bool Matches(string? value, string lowercaseTerm)
        => value is not null && value.Contains(lowercaseTerm, StringComparison.OrdinalIgnoreCase);

    // Ordered is carried, not dropped: Available is InStock - Committed + Ordered
    // (SAPServiceLayerClient.ParseStockQuantitiesFromSqlResult), so a caller given
    // only the first three cannot reconcile the fourth.
    //
    // ManagesBatches is false here because this row knows nothing about batches —
    // the stock query reads OITM/OITW only. It is "not asked", not "no": callers
    // that need batches fetch them per item from
    // api/product/warehouse/{whs}/item/{item}/batches, and must not read this flag
    // as an answer.
    private static ProductDto MapCachedToProduct(CachedWarehouseStock cached)
    {
        return new ProductDto
        {
            ItemCode = cached.ItemCode,
            ItemName = cached.ItemName,
            BarCode = cached.BarCode,
            QuantityInStock = cached.InStock,
            QuantityAvailable = cached.Available,
            QuantityCommitted = cached.Committed,
            QuantityOrdered = cached.Ordered,
            QuantityOnStock = cached.InStock,
            UoM = cached.UoM,
            ManagesBatches = false,
            Batches = null
        };
    }

    private static ProductDto MapStockToProduct(StockItemDto stock)
    {
        return new ProductDto
        {
            ItemCode = stock.ItemCode,
            ItemName = stock.ItemName,
            BarCode = stock.BarCode,
            QuantityInStock = stock.InStock,
            QuantityAvailable = stock.Available,
            QuantityCommitted = stock.Committed,
            QuantityOrdered = stock.Ordered,
            QuantityOnStock = stock.InStock,
            UoM = stock.UoM,
            ManagesBatches = false,
            Batches = null
        };
    }
}

/// <summary>
/// Warehouse-wide counts over the cached stock rows. Counts rather than summed
/// quantities on purpose: a warehouse mixes Each, KG and Case, so adding the
/// quantities together would produce a figure in no unit at all.
/// </summary>
public sealed record WarehouseStockSummary(
    int TotalItems,
    int InStockItems,
    int OutOfStockItems,
    int CommittedItems,
    int OnOrderItems);

// DTOs for stock API responses (internal to this service)
internal class StockPagedApiResponse
{
    public string? WarehouseCode { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Count { get; set; }
    public bool HasMore { get; set; }
    public DateTime QueryDate { get; set; }
    public List<StockItemDto>? Items { get; set; }
}

internal class StockItemsApiResponse
{
    public string? WarehouseCode { get; set; }
    public int TotalItems { get; set; }
    public int ItemsInStock { get; set; }
    public DateTime QueryDate { get; set; }
    public List<StockItemDto>? Items { get; set; }
}

internal class StockItemDto
{
    public string? ItemCode { get; set; }
    public string? ItemName { get; set; }
    public string? BarCode { get; set; }
    public string? WarehouseCode { get; set; }
    public decimal InStock { get; set; }
    public decimal Committed { get; set; }
    public decimal Ordered { get; set; }
    public decimal Available { get; set; }
    public string? UoM { get; set; }
}
