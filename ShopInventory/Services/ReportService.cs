using Microsoft.Extensions.Caching.Memory;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using ShopInventory.Common.Caching;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Sap;
using ShopInventory.DTOs;
using ShopInventory.Models;

namespace ShopInventory.Services;

/// <summary>
/// Interface for reporting service
/// </summary>
public interface IReportService
{
    Task<SalesSummaryReportDto> GetSalesSummaryAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<TopProductsReportDto> GetTopProductsAsync(DateTime fromDate, DateTime toDate, int topCount = 10, string? warehouseCode = null, CancellationToken cancellationToken = default);
    Task<SlowMovingProductsReportDto> GetSlowMovingProductsAsync(DateTime fromDate, DateTime toDate, int daysThreshold = 30, CancellationToken cancellationToken = default);
    Task<StockSummaryReportDto> GetStockSummaryAsync(string? warehouseCode = null, CancellationToken cancellationToken = default);
    Task<StockMovementReportDto> GetStockMovementAsync(DateTime fromDate, DateTime toDate, string? warehouseCode = null, CancellationToken cancellationToken = default);
    Task<LowStockAlertReportDto> GetLowStockAlertsAsync(string? warehouseCode = null, decimal? reorderThreshold = null, CancellationToken cancellationToken = default);
    Task<PaymentSummaryReportDto> GetPaymentSummaryAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<TopCustomersReportDto> GetTopCustomersAsync(DateTime fromDate, DateTime toDate, int topCount = 10, CancellationToken cancellationToken = default);
    Task<OrderFulfillmentReportDto> GetOrderFulfillmentAsync(DateTime fromDate, DateTime toDate, string? cardCode = null, CancellationToken cancellationToken = default);
    Task<CreditNoteSummaryReportDto> GetCreditNoteSummaryAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<PurchaseOrderSummaryReportDto> GetPurchaseOrderSummaryAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<ReceivablesAgingReportDto> GetReceivablesAgingAsync(CancellationToken cancellationToken = default);
    Task<ProfitOverviewReportDto> GetProfitOverviewAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
}

/// <summary>
/// Report service implementation that fetches live data from SAP Business One.
/// All reports query SAP directly via the Service Layer for real-time accuracy.
/// </summary>
public class ReportService : IReportService
{
    private readonly ISAPServiceLayerClient _sapClient;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<ReportService> _logger;
    /// <summary>
    /// Stock at or below this counts as low when the caller does not say otherwise. The low-stock
    /// report on the Reports page is on demand only; the scheduled morning sweep that used to raise
    /// notifications from it was removed as unwanted.
    /// </summary>
    public const decimal DefaultReorderThreshold = 10m;

    private static readonly TimeSpan ReportDataCacheDuration = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ReportResultCacheDuration = TimeSpan.FromMinutes(2);
    internal static readonly KeyedAsyncLock CacheLoadLocks = new();
    private static readonly ConcurrentDictionary<string, CacheTelemetryCounters> CacheTelemetry = new(StringComparer.Ordinal);

    private sealed class CacheTelemetryCounters
    {
        public long Hits;
        public long Misses;
    }

    public ReportService(ISAPServiceLayerClient sapClient, IMemoryCache memoryCache, ILogger<ReportService> logger)
    {
        _sapClient = sapClient;
        _memoryCache = memoryCache;
        _logger = logger;
    }

    /// <summary>
    /// Parse a date as SAP returns it, in either of the two shapes that reach this class.
    /// </summary>
    /// <remarks>
    /// OData entity reads answer with ISO 8601 — "2026-08-02T00:00:00Z" — which TryParse handles.
    /// The SQLQueries List endpoint does not: it answers with the bare HANA form, 20231228, which
    /// arrives as a JSON number and stringifies to eight digits that TryParse rejects outright. The
    /// result was DateTime.MinValue on every SQL-backed row, so the sales order vs invoice report
    /// showed "-" for every order date, sorted by a constant, and could never mark an order overdue.
    /// Note this is the inverse of the outbound rule: dates are *sent* to SAP as 'yyyy-MM-dd'
    /// (see <see cref="ToSapSqlDate"/>) and come back as 'yyyyMMdd'.
    /// </remarks>
    private static DateTime ParseSapDate(string? dateStr)
    {
        if (string.IsNullOrEmpty(dateStr)) return DateTime.MinValue;

        if (DateTime.TryParseExact(dateStr, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var compact))
            return compact;

        if (DateTime.TryParse(dateStr, out var dt)) return dt;
        return DateTime.MinValue;
    }

    private static bool IsUsdCurrency(string? currency) =>
        currency is "USD" or "$" || string.IsNullOrEmpty(currency);

    private static bool IsZigCurrency(string? currency) =>
        currency is "ZIG" or "ZiG";

    private static string BuildReportCacheKey(string prefix, params object?[] parts)
    {
        var normalizedParts = parts.Select(part => part switch
        {
            DateTime dateTime => (dateTime.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)
                    : dateTime.ToUniversalTime())
                .ToString("O"),
            null => "<null>",
            _ => part.ToString() ?? string.Empty
        });

        return $"{prefix}:{string.Join("|", normalizedParts)}";
    }

    // Fixed codes, not content-addressed ones. Each statement below is constant text — the date
    // range arrives bound as :fromDate / :toDate — so one SAP query object serves every range a
    // report is ever asked for. See the remarks on ExecuteReportSqlAsync for what interpolating the
    // range instead cost.
    internal const string SalesSummaryQueryCode = "RPT_SALES_SUM";
    internal const string DailySalesQueryCode = "RPT_SALES_DAY";
    internal const string ItemLastSaleQueryCode = "RPT_LASTSALE";
    internal const string CustomerInvoiceQueryCode = "RPT_CUST_INV";
    internal const string ReceivablesAgingQueryCode = "RPT_AR_AGING";
    internal const string OrderFulfillmentCustomerQueryCode = "ORD_FULF_CUST";
    internal const string OrderFulfillmentDailyQueryCode = "ORD_FULF_DAILY";
    internal const string OrderFulfillmentLineQueryCode = "ORD_FULF_LINE";
    internal const string OrderDirectInvoiceQueryCode = "ORDINV_DIR";

    // The same four statements with one more predicate, for the report a sales rep runs against a
    // single business partner. The partner binds as :cardCode, so the scoped text is as constant as
    // the company-wide text is — four more SAP query objects in total, not four per customer. They
    // need their own codes rather than sharing the ones above because the text behind a code has to
    // be constant, or the two shapes would overwrite each other's SqlText on every call.
    internal const string OrderFulfillmentCustomerByPartnerQueryCode = "ORD_FULF_CUST_BP";
    internal const string OrderFulfillmentDailyByPartnerQueryCode = "ORD_FULF_DAILY_BP";
    internal const string OrderFulfillmentLineByPartnerQueryCode = "ORD_FULF_LINE_BP";
    internal const string OrderDirectInvoiceByPartnerQueryCode = "ORDINV_DIR_BP";

    // Unique customers used to be a COUNT(DISTINCT) column on the sales summary statement. That
    // statement now groups by currency, which changes what the count means — a customer trading in
    // both currencies falls in both groups, so adding the groups up reports them twice. It stays one
    // ungrouped count, in its own query object.
    internal const string SalesCustomerCountQueryCode = "RPT_SALES_CUST";

    // Top products gets two fixed codes rather than a content-addressed one. Neither of the two
    // shapes that used to move is still in the text: the TOP count is gone (see the statement), and
    // the warehouse filter binds as :warehouseCode, which only needs a second constant statement
    // because the text behind a code has to be constant for the object to be reused.
    //
    // _GP: the statements gained SAP's booked gross profit. New codes rather than a PATCH of the old
    // objects, because a slot still running the previous build would PATCH the text straight back.
    internal const string TopProductsQueryCode = "RPT_TOP_PROD_GP";
    internal const string TopProductsByWarehouseQueryCode = "RPT_TOP_PROD_WHS_GP";

    // SAP's booked gross profit by day, on the invoices and on the credit notes, and by customer. Each
    // is INV1's or RIN1's GrssProfit with LineTotal beside it: both are in the company currency (USD)
    // on every document, whatever its own currency, so a margin read from the pair is always
    // like-for-like. A ZiG invoice's ZiG amounts are in GrssProfFC/TotalFrgn, not here.
    internal const string InvoiceGrossProfitByDayQueryCode = "RPT_GP_DAY";
    internal const string CreditNoteGrossProfitByDayQueryCode = "RPT_CN_GP_DAY";
    internal const string CustomerGrossProfitQueryCode = "RPT_GP_CUST";

    // SAP B1 on HANA matches DATE literals in 'yyyy-MM-dd' form, and accepts the same form for a
    // bound date parameter. A bare 'yyyyMMdd' string is accepted as a valid literal but never
    // matches stored dates, so the query silently returns zero rows (SAP -2028) instead of erroring.
    private static string ToSapSqlDate(DateTime date) =>
        date.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// The <c>:fromDate</c> / <c>:toDate</c> pair every date-ranged report statement binds.
    /// </summary>
    private static Dictionary<string, string> BuildDateRangeParameters(DateTime fromDate, DateTime toDate) =>
        new(StringComparer.Ordinal)
        {
            ["fromDate"] = ToSapSqlDate(fromDate),
            ["toDate"] = ToSapSqlDate(toDate)
        };

    // The currency split that used to be SUM(CASE WHEN "DocCur" = 'USD' ...) in five statements.
    // SAP's SQLQueries validator rejects a CASE expression at create time — 701 "Cannot support the
    // case expression", confirmed 2026-08-03 against the live Service Layer for a bare
    // SUM(CASE WHEN ... END) with no parameters in sight — so not one of those five query objects
    // could ever be provisioned, and every one of the reports answered HTTP 400 before reading a row.
    //
    // The statements now SELECT the raw DocCur and GROUP BY it, and these two decide which side of a
    // report's USD/ZiG split each row lands on. They carry exactly the membership the SQL predicates
    // did: an unset DocCur counted as USD there and still does here.
    private static bool IsUsdRow(Dictionary<string, object?> row) =>
        IsUsdCurrency(GetRowString(row, "DocCur"));

    private static bool IsZigRow(Dictionary<string, object?> row) =>
        IsZigCurrency(GetRowString(row, "DocCur"));

    private enum AgingBucket
    {
        Current,
        Days31To60,
        Days61To90,
        Over90
    }

    /// <summary>
    /// Places an invoice in an aging bucket by age at <paramref name="asOfDate"/>, on the same
    /// 30/60/90-day boundaries and the same inclusive comparison the dropped SQL CASE used.
    /// </summary>
    private static AgingBucket ClassifyAging(DateTime docDate, DateTime asOfDate)
    {
        if (docDate >= asOfDate.AddDays(-30)) return AgingBucket.Current;
        if (docDate >= asOfDate.AddDays(-60)) return AgingBucket.Days31To60;
        if (docDate >= asOfDate.AddDays(-90)) return AgingBucket.Days61To90;
        return AgingBucket.Over90;
    }

    private static object? GetRowValue(Dictionary<string, object?> row, string key) =>
        row.TryGetValue(key, out var value) ? value : null;

    private static string GetRowString(Dictionary<string, object?> row, string key) =>
        GetRowValue(row, key)?.ToString() ?? string.Empty;

    private static string GetRowStringOrDefault(Dictionary<string, object?> row, string key, string fallback = "Unknown")
    {
        var value = GetRowString(row, key);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private static int GetRowInt(Dictionary<string, object?> row, string key)
    {
        var value = GetRowValue(row, key);
        if (value is null)
            return 0;

        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// An amount of a report row: text where the statement selects it as text, a number where it is
    /// still an aggregate. See <see cref="SapSqlAmount"/>.
    /// </summary>
    private static decimal GetRowDecimal(Dictionary<string, object?> row, string key) =>
        SapSqlAmount.Read(row, key);

    private static DateTime GetRowDate(Dictionary<string, object?> row, string key) =>
        ParseSapDate(GetRowValue(row, key)?.ToString());

    private Task<List<Dictionary<string, object?>>> ExecuteReportSqlAsync(
        string queryCodePrefix,
        string queryName,
        string sqlText,
        CancellationToken cancellationToken) =>
        _sapClient.ExecuteScopedRawSqlQueryAsync(
            queryCodePrefix,
            queryName,
            sqlText,
            cancellationToken);

    /// <summary>
    /// Runs a report statement whose date range arrives as bound parameters, under a fixed code.
    /// </summary>
    /// <remarks>
    /// The statements that use this are constant text, so SAP holds exactly one query object each,
    /// however many ranges are asked for. Interpolating the range instead — which every report here
    /// used to do — pushed the text through the content-addressed executor, which only reuses an
    /// object when the text is byte-identical. A moving date range never is, so each report view
    /// left permanent OUQR rows behind that could not practically be deleted.
    /// </remarks>
    private Task<List<Dictionary<string, object?>>> ExecuteReportSqlAsync(
        string queryCode,
        string queryName,
        string sqlText,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken cancellationToken) =>
        _sapClient.ExecuteParameterisedSqlQueryAsync(
            queryCode,
            queryName,
            sqlText,
            parameters,
            cancellationToken);

    private static CacheTelemetryCounters GetTelemetryCounters(string cacheName)
    {
        return CacheTelemetry.GetOrAdd(cacheName, static _ => new CacheTelemetryCounters());
    }

    private static int? GetCachedItemCount(object? value)
    {
        return value is ICollection collection ? collection.Count : null;
    }

    private void LogCacheHit(string cacheName, string cacheKey)
    {
        var counters = GetTelemetryCounters(cacheName);
        var hits = Interlocked.Increment(ref counters.Hits);
        var misses = Volatile.Read(ref counters.Misses);
        var totalRequests = hits + misses;
        var hitRate = totalRequests > 0 ? (double)hits / totalRequests : 1d;

        _logger.LogInformation(
            "Report cache hit for {CacheName}. CacheKey={CacheKey}, HitRate={HitRate:P1}, SapCallsAvoidedTotal={SapCallsAvoidedTotal}, SapCallsMadeTotal={SapCallsMadeTotal}",
            cacheName,
            cacheKey,
            hitRate,
            hits,
            misses);
    }

    private void LogCacheMiss(string cacheName, string cacheKey, TimeSpan loadDuration, object? value)
    {
        var counters = GetTelemetryCounters(cacheName);
        var misses = Interlocked.Increment(ref counters.Misses);
        var hits = Volatile.Read(ref counters.Hits);
        var totalRequests = hits + misses;
        var hitRate = totalRequests > 0 ? (double)hits / totalRequests : 0d;
        var itemCount = GetCachedItemCount(value);

        if (itemCount.HasValue)
        {
            _logger.LogInformation(
                "Report cache miss for {CacheName}. CacheKey={CacheKey}, LoadDurationMs={LoadDurationMs}, ItemCount={ItemCount}, HitRate={HitRate:P1}, SapCallsAvoidedTotal={SapCallsAvoidedTotal}, SapCallsMadeTotal={SapCallsMadeTotal}",
                cacheName,
                cacheKey,
                loadDuration.TotalMilliseconds,
                itemCount.Value,
                hitRate,
                hits,
                misses);

            return;
        }

        _logger.LogInformation(
            "Report cache miss for {CacheName}. CacheKey={CacheKey}, LoadDurationMs={LoadDurationMs}, HitRate={HitRate:P1}, SapCallsAvoidedTotal={SapCallsAvoidedTotal}, SapCallsMadeTotal={SapCallsMadeTotal}",
            cacheName,
            cacheKey,
            loadDuration.TotalMilliseconds,
            hitRate,
            hits,
            misses);
    }

    private bool TryGetCachedValue<T>(string cacheName, string cacheKey, out T? cachedValue)
        where T : class
    {
        if (_memoryCache.TryGetValue(cacheKey, out cachedValue) && cachedValue is not null)
        {
            LogCacheHit(cacheName, cacheKey);
            return true;
        }

        cachedValue = null;
        return false;
    }

    private void CacheValue<T>(string cacheName, string cacheKey, T value, TimeSpan duration, TimeSpan loadDuration)
        where T : class
    {
        _memoryCache.Set(cacheKey, value, duration);
        LogCacheMiss(cacheName, cacheKey, loadDuration, value);
    }

    private async Task<T> GetOrCreateCachedAsync<T>(string cacheName, string cacheKey, TimeSpan duration, Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken)
        where T : class
    {
        if (TryGetCachedValue(cacheName, cacheKey, out T? cachedValue))
        {
            return cachedValue!;
        }

        using (await CacheLoadLocks.AcquireAsync(cacheKey, cancellationToken))
        {
            if (TryGetCachedValue(cacheName, cacheKey, out cachedValue))
            {
                return cachedValue!;
            }

            return await CreateAndCacheAsync(cacheName, cacheKey, duration, factory, cancellationToken);
        }
    }

    private async Task<T> CreateAndCacheAsync<T>(string cacheName, string cacheKey, TimeSpan duration, Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken)
        where T : class
    {
        var stopwatch = Stopwatch.StartNew();
        var value = await factory(cancellationToken);
        stopwatch.Stop();
        CacheValue(cacheName, cacheKey, value, duration, stopwatch.Elapsed);
        return value;
    }

    private Task<List<Dictionary<string, object?>>> GetCachedReportSqlRowsAsync(
        string cacheName,
        string cacheKey,
        string queryCodePrefix,
        string queryName,
        string sqlText,
        CancellationToken cancellationToken)
    {
        return GetOrCreateCachedAsync(
            cacheName,
            cacheKey,
            ReportDataCacheDuration,
            token => ExecuteReportSqlAsync(queryCodePrefix, queryName, sqlText, token),
            cancellationToken);
    }

    private Task<List<Dictionary<string, object?>>> GetCachedReportSqlRowsAsync(
        string cacheName,
        string cacheKey,
        string queryCode,
        string queryName,
        string sqlText,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        return GetOrCreateCachedAsync(
            cacheName,
            cacheKey,
            ReportDataCacheDuration,
            token => ExecuteReportSqlAsync(queryCode, queryName, sqlText, parameters, token),
            cancellationToken);
    }

    internal static readonly string SalesSummarySql = $"""
SELECT
    T0."DocCur" AS "DocCur",
    COUNT(T0."DocEntry") AS "InvoiceCount",
    {SapSqlAmount.Sum("T0", "DocTotal", "TotalSales")},
    {SapSqlAmount.Sum("T0", "VatSum", "TotalVat")}
FROM OINV T0
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
GROUP BY T0."DocCur"
""";

    internal const string SalesCustomerCountSql = """
SELECT COUNT(DISTINCT T0."CardCode") AS "UniqueCustomers"
FROM OINV T0
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
""";

    internal static readonly string DailySalesSql = $"""
SELECT
    T0."DocDate" AS "DocDate",
    T0."DocCur" AS "DocCur",
    COUNT(T0."DocEntry") AS "InvoiceCount",
    {SapSqlAmount.Sum("T0", "DocTotal", "TotalSales")}
FROM OINV T0
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
GROUP BY T0."DocDate", T0."DocCur"
ORDER BY T0."DocDate"
""";

    // No TOP, unlike the statement this replaces. With "DocCur" in the GROUP BY the rows are
    // item-currency pairs, so a server-side TOP n would rank those pairs and could return one item
    // twice while dropping the nth item entirely. The limit is applied after the pivot instead.
    //
    // Nor is this ordered by quantity any more, which is the other half of the same point: the
    // validator refuses to order by an aggregate. ORDER BY SUM(T1."Quantity") DESC is rejected with
    // 701 "Incorrect syntax near 'ORDER'" — confirmed 2026-08-03, and only at create, so it is as
    // invisible as the CASE was. The ranking has to happen after the pivot regardless; ordering by
    // the group key here is purely so that paging the result with $skip is stable.
    internal static readonly string TopProductsSql = $"""
SELECT
    T1."ItemCode" AS "ItemCode",
    T2."ItemName" AS "ItemName",
    T0."DocCur" AS "DocCur",
    {SapSqlAmount.Sum("T1", "Quantity", "TotalQuantitySold")},
    {SapSqlAmount.Sum("T1", "LineTotal", "TotalRevenue")},
    {SapSqlAmount.Sum("T1", "GrssProfit", "GrossProfit")},
    COUNT(T1."LineNum") AS "TimesOrdered"
FROM OINV T0
INNER JOIN INV1 T1 ON T0."DocEntry" = T1."DocEntry"
LEFT JOIN OITM T2 ON T1."ItemCode" = T2."ItemCode"
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
GROUP BY T1."ItemCode", T2."ItemName", T0."DocCur"
ORDER BY T1."ItemCode", T0."DocCur"
""";

    internal static readonly string TopProductsByWarehouseSql = $"""
SELECT
    T1."ItemCode" AS "ItemCode",
    T2."ItemName" AS "ItemName",
    T0."DocCur" AS "DocCur",
    {SapSqlAmount.Sum("T1", "Quantity", "TotalQuantitySold")},
    {SapSqlAmount.Sum("T1", "LineTotal", "TotalRevenue")},
    {SapSqlAmount.Sum("T1", "GrssProfit", "GrossProfit")},
    COUNT(T1."LineNum") AS "TimesOrdered"
FROM OINV T0
INNER JOIN INV1 T1 ON T0."DocEntry" = T1."DocEntry"
LEFT JOIN OITM T2 ON T1."ItemCode" = T2."ItemCode"
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
  AND T1."WhsCode" = :warehouseCode
GROUP BY T1."ItemCode", T2."ItemName", T0."DocCur"
ORDER BY T1."ItemCode", T0."DocCur"
""";

    internal static readonly string InvoiceGrossProfitByDaySql = $"""
SELECT
    T0."DocDate" AS "DocDate",
    {SapSqlAmount.Sum("T1", "LineTotal", "Revenue")},
    {SapSqlAmount.Sum("T1", "GrssProfit", "GrossProfit")}
FROM OINV T0
INNER JOIN INV1 T1 ON T0."DocEntry" = T1."DocEntry"
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
GROUP BY T0."DocDate"
ORDER BY T0."DocDate"
""";

    internal static readonly string CreditNoteGrossProfitByDaySql = $"""
SELECT
    T0."DocDate" AS "DocDate",
    {SapSqlAmount.Sum("T1", "LineTotal", "Revenue")},
    {SapSqlAmount.Sum("T1", "GrssProfit", "GrossProfit")}
FROM ORIN T0
INNER JOIN RIN1 T1 ON T0."DocEntry" = T1."DocEntry"
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
GROUP BY T0."DocDate"
ORDER BY T0."DocDate"
""";

    internal static readonly string CustomerGrossProfitSql = $"""
SELECT
    T0."CardCode" AS "CardCode",
    {SapSqlAmount.Sum("T1", "LineTotal", "Revenue")},
    {SapSqlAmount.Sum("T1", "GrssProfit", "GrossProfit")}
FROM OINV T0
INNER JOIN INV1 T1 ON T0."DocEntry" = T1."DocEntry"
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
GROUP BY T0."CardCode"
ORDER BY T0."CardCode"
""";

    private Task<List<Dictionary<string, object?>>> GetCachedInvoiceGrossProfitByDayRowsAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken) =>
        GetCachedReportSqlRowsAsync(
            "report-data:gp-day",
            BuildReportCacheKey("report-data:gp-day", fromDate, toDate),
            InvoiceGrossProfitByDayQueryCode,
            "Report Gross Profit By Day",
            InvoiceGrossProfitByDaySql,
            BuildDateRangeParameters(fromDate, toDate),
            cancellationToken);

    private Task<List<Dictionary<string, object?>>> GetCachedCreditNoteGrossProfitByDayRowsAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken) =>
        GetCachedReportSqlRowsAsync(
            "report-data:cn-gp-day",
            BuildReportCacheKey("report-data:cn-gp-day", fromDate, toDate),
            CreditNoteGrossProfitByDayQueryCode,
            "Report Credit Note Gross Profit By Day",
            CreditNoteGrossProfitByDaySql,
            BuildDateRangeParameters(fromDate, toDate),
            cancellationToken);

    private Task<List<Dictionary<string, object?>>> GetCachedCustomerGrossProfitRowsAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken) =>
        GetCachedReportSqlRowsAsync(
            "report-data:gp-cust",
            BuildReportCacheKey("report-data:gp-cust", fromDate, toDate),
            CustomerGrossProfitQueryCode,
            "Report Gross Profit By Customer",
            CustomerGrossProfitSql,
            BuildDateRangeParameters(fromDate, toDate),
            cancellationToken);

    /// <summary>
    /// Gross profit rows for a report that stands without them: a failed read (SAP refusing the statement,
    /// say) logs and leaves the report's gross profit empty rather than failing the revenue figures with it.
    /// </summary>
    private async Task<List<Dictionary<string, object?>>?> OptionalGrossProfitRowsAsync(
        Task<List<Dictionary<string, object?>>> rows, string report)
    {
        try
        {
            return await rows;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gross profit could not be read for the {Report}; it goes out without it", report);
            return null;
        }
    }

    /// <summary>A margin to one place, or null where nothing was sold to measure it on.</summary>
    internal static decimal? MarginPercent(decimal grossProfit, decimal revenue) =>
        revenue == 0 ? null : Math.Round(grossProfit / revenue * 100m, 1, MidpointRounding.AwayFromZero);

    private Task<List<Dictionary<string, object?>>> GetCachedSalesSummaryRowsAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken) =>
        GetCachedReportSqlRowsAsync(
            "report-data:sales-summary",
            BuildReportCacheKey("report-data:sales-summary", fromDate, toDate),
            SalesSummaryQueryCode,
            "Report Sales Summary",
            SalesSummarySql,
            BuildDateRangeParameters(fromDate, toDate),
            cancellationToken);

    private Task<List<Dictionary<string, object?>>> GetCachedUniqueCustomerRowsAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken) =>
        GetCachedReportSqlRowsAsync(
            "report-data:sales-customers",
            BuildReportCacheKey("report-data:sales-customers", fromDate, toDate),
            SalesCustomerCountQueryCode,
            "Report Sales Unique Customers",
            SalesCustomerCountSql,
            BuildDateRangeParameters(fromDate, toDate),
            cancellationToken);

    private Task<List<Dictionary<string, object?>>> GetCachedDailySalesRowsAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken) =>
        GetCachedReportSqlRowsAsync(
            "report-data:sales-daily",
            BuildReportCacheKey("report-data:sales-daily", fromDate, toDate),
            DailySalesQueryCode,
            "Report Daily Sales",
            DailySalesSql,
            BuildDateRangeParameters(fromDate, toDate),
            cancellationToken);

    /// <summary>
    /// The item rows for the whole range, unlimited: the top-N cut happens after the currency pivot.
    /// </summary>
    /// <remarks>
    /// The requested limit deliberately reaches neither the statement nor the cache key, which is why
    /// it is not a parameter here at all: the rows no longer depend on it, so one cached set answers
    /// every limit asked for over the same range.
    /// </remarks>
    private Task<List<Dictionary<string, object?>>> GetCachedTopProductsRowsAsync(
        DateTime fromDate,
        DateTime toDate,
        string? warehouseCode,
        CancellationToken cancellationToken)
    {
        var parameters = BuildDateRangeParameters(fromDate, toDate);
        var filterByWarehouse = !string.IsNullOrWhiteSpace(warehouseCode);

        if (filterByWarehouse)
        {
            parameters["warehouseCode"] = warehouseCode!.Trim();
        }

        return GetCachedReportSqlRowsAsync(
            "report-data:top-products",
            BuildReportCacheKey("report-data:top-products", fromDate, toDate, warehouseCode),
            filterByWarehouse ? TopProductsByWarehouseQueryCode : TopProductsQueryCode,
            "Report Top Products",
            filterByWarehouse ? TopProductsByWarehouseSql : TopProductsSql,
            parameters,
            cancellationToken);
    }

    private Task<List<Dictionary<string, object?>>> GetCachedStockedItemRowsAsync(CancellationToken cancellationToken)
    {
        var sqlText = $@"SELECT
            T0.""ItemCode"",
            T0.""ItemName"",
            {SapSqlAmount.Sum("T1", "OnHand", "CurrentStock")}
        FROM OITM T0
        INNER JOIN OITW T1 ON T0.""ItemCode"" = T1.""ItemCode""
        WHERE T1.""OnHand"" > 0
        GROUP BY T0.""ItemCode"", T0.""ItemName""
        ORDER BY T0.""ItemCode""";

        return GetCachedReportSqlRowsAsync(
            "report-data:stocked-items",
            "report-data:stocked-items",
            "RPT_STK_ITEMS",
            "Report Stocked Items",
            sqlText,
            cancellationToken);
    }

    private Task<List<Dictionary<string, object?>>> GetCachedItemLastSaleRowsAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken)
    {
        var sqlText = @"SELECT
            T1.""ItemCode"",
            MAX(T0.""DocDate"") AS ""LastSoldDate""
        FROM OINV T0
        INNER JOIN INV1 T1 ON T0.""DocEntry"" = T1.""DocEntry""
        WHERE T0.""DocDate"" >= :fromDate AND T0.""DocDate"" <= :toDate
        GROUP BY T1.""ItemCode""";

        return GetCachedReportSqlRowsAsync(
            "report-data:item-last-sales",
            BuildReportCacheKey("report-data:item-last-sales", fromDate, toDate),
            ItemLastSaleQueryCode,
            "Report Item Last Sales",
            sqlText,
            BuildDateRangeParameters(fromDate, toDate),
            cancellationToken);
    }

    internal static readonly string CustomerInvoiceSql = $"""
SELECT
    T0."CardCode" AS "CardCode",
    T0."CardName" AS "CardName",
    T0."DocCur" AS "DocCur",
    COUNT(T0."DocEntry") AS "InvoiceCount",
    {SapSqlAmount.Sum("T0", "DocTotal", "TotalPurchases")}
FROM OINV T0
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
GROUP BY T0."CardCode", T0."CardName", T0."DocCur"
""";

    // The buckets were a second CASE. Selecting the raw "DocDate" and bucketing on read costs a wider
    // result — one row per customer, date and currency rather than per customer, bucket and currency
    // — but the extra rows are bounded by the number of invoices still carrying a balance, not by the
    // number of invoices. It also takes the rolling boundary out of the parameters entirely, so the
    // rows stay cacheable across a midnight shift rather than being invalidated by it.
    //
    // The outstanding balance is two sums subtracted on read, rather than the natural
    // SUM("DocTotal" - "PaidToDate"), because the validator rejects arithmetic between two columns
    // wherever it appears — probed 2026-08-03: SUM(a - b) and SUM(a) - SUM(b) are both refused with
    // 701 "mismatched input '.' expecting FROM", and so is (a - b) > 0.01 in the WHERE. Two plain
    // sums are accepted, and so is comparing one column against another, which is what the open-item
    // filter is now written as. That filter is marginally wider than the old one — it keeps balances
    // under a cent, which the > 0.01 test dropped — so the threshold is re-applied on read.
    internal static readonly string ReceivablesAgingSql = $"""
SELECT
    T0."CardCode" AS "CardCode",
    T0."CardName" AS "CardName",
    T0."DocDate" AS "DocDate",
    T0."DocCur" AS "DocCur",
    COUNT(T0."DocEntry") AS "InvoiceCount",
    {SapSqlAmount.Sum("T0", "DocTotal", "DocTotal")},
    {SapSqlAmount.Sum("T0", "PaidToDate", "PaidToDate")}
FROM OINV T0
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
  AND T0."DocTotal" > T0."PaidToDate"
GROUP BY T0."CardCode", T0."CardName", T0."DocDate", T0."DocCur"
ORDER BY T0."CardName"
""";

    private Task<List<Dictionary<string, object?>>> GetCachedCustomerInvoiceRowsAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken) =>
        GetCachedReportSqlRowsAsync(
            "report-data:customer-invoices",
            BuildReportCacheKey("report-data:customer-invoices", fromDate, toDate),
            CustomerInvoiceQueryCode,
            "Report Customer Invoices",
            CustomerInvoiceSql,
            BuildDateRangeParameters(fromDate, toDate),
            cancellationToken);

    // Keyed on the dates as the statement sees them, not as the caller passed them: aging is asked
    // for over DateTime.UtcNow, so a key built from the raw values differs in its time component on
    // every call and the three-minute cache would never once hit.
    private Task<List<Dictionary<string, object?>>> GetCachedReceivablesAgingRowsAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken) =>
        GetCachedReportSqlRowsAsync(
            "report-data:receivables-aging",
            BuildReportCacheKey("report-data:receivables-aging", ToSapSqlDate(fromDate), ToSapSqlDate(toDate)),
            ReceivablesAgingQueryCode,
            "Report Receivables Aging",
            ReceivablesAgingSql,
            BuildDateRangeParameters(fromDate, toDate),
            cancellationToken);

    private Task<List<WarehouseDto>> GetCachedWarehousesAsync(CancellationToken cancellationToken)
    {
        return GetOrCreateCachedAsync(
            "report-data:warehouses",
            "report-data:warehouses",
            ReportDataCacheDuration,
            token => _sapClient.GetWarehousesAsync(token),
            cancellationToken);
    }

    private Task<List<StockQuantityDto>> GetCachedStockQuantitiesInWarehouseAsync(string warehouseCode, CancellationToken cancellationToken)
    {
        return GetOrCreateCachedAsync(
            "report-data:stock",
            BuildReportCacheKey("report-data:stock", warehouseCode),
            ReportDataCacheDuration,
            token => _sapClient.GetStockQuantitiesInWarehouseAsync(warehouseCode, token),
            cancellationToken);
    }

    private Task<List<InventoryTransfer>> GetCachedInventoryTransfersByDateRangeAsync(string warehouseCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken)
    {
        return GetOrCreateCachedAsync(
            "report-data:transfers",
            BuildReportCacheKey("report-data:transfers", warehouseCode, fromDate, toDate),
            ReportDataCacheDuration,
            token => _sapClient.GetInventoryTransfersByDateRangeAsync(warehouseCode, fromDate, toDate, token),
            cancellationToken);
    }

    private Task<List<IncomingPayment>> GetCachedIncomingPaymentsByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken)
    {
        return GetOrCreateCachedAsync(
            "report-data:payments",
            BuildReportCacheKey("report-data:payments", fromDate, toDate),
            ReportDataCacheDuration,
            token => _sapClient.GetIncomingPaymentsByDateRangeAsync(fromDate, toDate, token),
            cancellationToken);
    }

    private Task<List<SAPCreditNote>> GetCachedCreditNotesByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken)
    {
        return GetOrCreateCachedAsync(
            "report-data:credit-notes",
            BuildReportCacheKey("report-data:credit-notes", fromDate, toDate),
            ReportDataCacheDuration,
            token => _sapClient.GetCreditNotesByDateRangeAsync(fromDate, toDate, token),
            cancellationToken);
    }

    private Task<List<SAPPurchaseOrder>> GetCachedPurchaseOrdersByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken)
    {
        return GetOrCreateCachedAsync(
            "report-data:purchase-orders",
            BuildReportCacheKey("report-data:purchase-orders", fromDate, toDate),
            ReportDataCacheDuration,
            token => _sapClient.GetPurchaseOrdersByDateRangeAsync(fromDate, toDate, token),
            cancellationToken);
    }

    /// <summary>
    /// Get sales summary report from SAP invoices
    /// </summary>
    public async Task<SalesSummaryReportDto> GetSalesSummaryAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        var cacheKey = BuildReportCacheKey("report-result:sales-summary", fromDate, toDate);
        return await GetOrCreateCachedAsync(
            "report-result:sales-summary",
            cacheKey,
            ReportResultCacheDuration,
            async token =>
            {
                _logger.LogInformation("Generating sales summary from SAP aggregates: {FromDate} to {ToDate}", fromDate, toDate);

                var summaryRowsTask = GetCachedSalesSummaryRowsAsync(fromDate, toDate, token);
                var uniqueCustomerRowsTask = GetCachedUniqueCustomerRowsAsync(fromDate, toDate, token);
                var dailyRowsTask = GetCachedDailySalesRowsAsync(fromDate, toDate, token);
                var grossProfitRowsTask = OptionalGrossProfitRowsAsync(
                    GetCachedInvoiceGrossProfitByDayRowsAsync(fromDate, toDate, token), "sales summary");
                await Task.WhenAll(summaryRowsTask, uniqueCustomerRowsTask, dailyRowsTask, (Task)grossProfitRowsTask);

                var grossProfitByDay = (await grossProfitRowsTask)?
                    .GroupBy(row => GetRowDate(row, "DocDate").Date)
                    .ToDictionary(
                        day => day.Key,
                        day => (Revenue: day.Sum(row => GetRowDecimal(row, "Revenue")), GrossProfit: day.Sum(row => GetRowDecimal(row, "GrossProfit"))));
                decimal? periodRevenue = grossProfitByDay?.Values.Sum(day => day.Revenue);
                decimal? periodProfit = grossProfitByDay?.Values.Sum(day => day.GrossProfit);

                var summaryRows = await summaryRowsTask;
                var dailyRows = await dailyRowsTask;
                var uniqueCustomerRow = (await uniqueCustomerRowsTask).FirstOrDefault() ?? new Dictionary<string, object?>();

                // One row per currency now, so the split is a filter rather than a column. The
                // invoice total stays a count over every row: a currency that is neither USD nor ZiG
                // belongs in it, exactly as it did when the old COUNT ran over the whole range.
                var usdRows = summaryRows.Where(IsUsdRow).ToList();
                var zigRows = summaryRows.Where(IsZigRow).ToList();

                var totalUSD = usdRows.Sum(row => GetRowDecimal(row, "TotalSales"));
                var totalZIG = zigRows.Sum(row => GetRowDecimal(row, "TotalSales"));
                var vatUSD = usdRows.Sum(row => GetRowDecimal(row, "TotalVat"));
                var vatZIG = zigRows.Sum(row => GetRowDecimal(row, "TotalVat"));
                var countUSD = usdRows.Sum(row => GetRowInt(row, "InvoiceCount"));
                var countZIG = zigRows.Sum(row => GetRowInt(row, "InvoiceCount"));

                var dailySales = dailyRows
                    .GroupBy(row => GetRowDate(row, "DocDate").Date)
                    .Where(day => day.Key != DateTime.MinValue.Date)
                    .Select(day => new DailySalesDto
                    {
                        Date = day.Key,
                        InvoiceCount = day.Sum(row => GetRowInt(row, "InvoiceCount")),
                        TotalSalesUSD = day.Where(IsUsdRow).Sum(row => GetRowDecimal(row, "TotalSales")),
                        TotalSalesZIG = day.Where(IsZigRow).Sum(row => GetRowDecimal(row, "TotalSales")),
                        GrossProfitUSD = grossProfitByDay?.TryGetValue(day.Key, out var profit) == true ? profit.GrossProfit : null,
                        RevenueBeforeVatUSD = grossProfitByDay?.TryGetValue(day.Key, out var beforeVat) == true ? beforeVat.Revenue : null,
                        GrossMarginPercent = grossProfitByDay?.TryGetValue(day.Key, out var margin) == true ? MarginPercent(margin.GrossProfit, margin.Revenue) : null
                    })
                    .OrderBy(d => d.Date)
                    .ToList();

                return new SalesSummaryReportDto
                {
                    FromDate = fromDate,
                    ToDate = toDate,
                    TotalInvoices = summaryRows.Sum(row => GetRowInt(row, "InvoiceCount")),
                    TotalSalesUSD = totalUSD,
                    TotalSalesZIG = totalZIG,
                    TotalVatUSD = vatUSD,
                    TotalVatZIG = vatZIG,
                    AverageInvoiceValueUSD = countUSD > 0 ? totalUSD / countUSD : 0,
                    AverageInvoiceValueZIG = countZIG > 0 ? totalZIG / countZIG : 0,
                    UniqueCustomers = GetRowInt(uniqueCustomerRow, "UniqueCustomers"),
                    GrossProfitUSD = periodProfit,
                    RevenueBeforeVatUSD = periodRevenue,
                    GrossMarginPercent = periodProfit is { } profitTotal && periodRevenue is { } revenueTotal ? MarginPercent(profitTotal, revenueTotal) : null,
                    DailySales = dailySales,
                    SalesByCurrency = new List<SalesByCurrencyDto>
                    {
                        new() { Currency = "USD", InvoiceCount = countUSD, TotalSales = totalUSD, TotalVat = vatUSD },
                        new() { Currency = "ZIG", InvoiceCount = countZIG, TotalSales = totalZIG, TotalVat = vatZIG }
                    }
                };
            },
            cancellationToken);
    }

    /// <summary>
    /// Get top selling products from SAP invoice lines
    /// </summary>
    public async Task<TopProductsReportDto> GetTopProductsAsync(DateTime fromDate, DateTime toDate, int topCount = 10, string? warehouseCode = null, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating top products from SAP aggregates: {FromDate} to {ToDate}, top {Count}", fromDate, toDate, topCount);

        var rows = await GetCachedTopProductsRowsAsync(fromDate, toDate, warehouseCode, cancellationToken);

        // Fold the currency rows back into one row per item first, then rank. Ranking the rows as
        // they arrive would rank item-currency pairs, which is why the statement no longer carries
        // the TOP the limit used to be applied by.
        var topProducts = rows
            .GroupBy(row => GetRowStringOrDefault(row, "ItemCode"), StringComparer.Ordinal)
            .Select(item => new
            {
                ItemCode = item.Key,
                ItemName = GetRowStringOrDefault(item.First(), "ItemName", item.Key),
                TotalQuantitySold = item.Sum(row => GetRowDecimal(row, "TotalQuantitySold")),
                TotalRevenueUSD = item.Where(IsUsdRow).Sum(row => GetRowDecimal(row, "TotalRevenue")),
                TotalRevenueZIG = item.Where(IsZigRow).Sum(row => GetRowDecimal(row, "TotalRevenue")),
                TimesOrdered = item.Sum(row => GetRowInt(row, "TimesOrdered")),
                Revenue = item.Sum(row => GetRowDecimal(row, "TotalRevenue")),
                GrossProfit = item.Sum(row => GetRowDecimal(row, "GrossProfit"))
            })
            .OrderByDescending(p => p.TotalQuantitySold)
            .Take(Math.Clamp(topCount, 1, 1000))
            .Select((p, index) => new TopProductDto
            {
                Rank = index + 1,
                ItemCode = p.ItemCode,
                ItemName = p.ItemName,
                TotalQuantitySold = p.TotalQuantitySold,
                TotalRevenueUSD = p.TotalRevenueUSD,
                TotalRevenueZIG = p.TotalRevenueZIG,
                TimesOrdered = p.TimesOrdered,
                GrossProfitUSD = p.GrossProfit,
                GrossMarginPercent = MarginPercent(p.GrossProfit, p.Revenue)
            })
            .ToList();

        return new TopProductsReportDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            TotalProductsSold = topProducts.Count,
            TopProducts = topProducts
        };
    }

    /// <summary>
    /// Get slow moving products by comparing SAP stock with recent sales
    /// </summary>
    public async Task<SlowMovingProductsReportDto> GetSlowMovingProductsAsync(DateTime fromDate, DateTime toDate, int daysThreshold = 30, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating slow moving products from SAP aggregates, threshold {Days} days", daysThreshold);

        var stockedItems = await GetCachedStockedItemRowsAsync(cancellationToken);
        var lastSaleRows = await GetCachedItemLastSaleRowsAsync(fromDate, toDate, cancellationToken);
        var lastSaleLookup = lastSaleRows
            .Select(row => new
            {
                ItemCode = GetRowString(row, "ItemCode"),
                LastSoldDate = GetRowDate(row, "LastSoldDate")
            })
            .Where(row => !string.IsNullOrWhiteSpace(row.ItemCode))
            .GroupBy(row => row.ItemCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Max(row => row.LastSoldDate),
                StringComparer.OrdinalIgnoreCase);

        var today = DateTime.UtcNow;
        var slowMoving = stockedItems
            .Select(item => new SlowMovingProductDto
            {
                ItemCode = GetRowStringOrDefault(item, "ItemCode"),
                ItemName = GetRowStringOrDefault(item, "ItemName", GetRowStringOrDefault(item, "ItemCode")),
                CurrentStock = GetRowDecimal(item, "CurrentStock"),
                LastSoldDate = lastSaleLookup.TryGetValue(GetRowString(item, "ItemCode"), out var lastSale) && lastSale != DateTime.MinValue ? lastSale : null,
                DaysSinceLastSale = lastSaleLookup.TryGetValue(GetRowString(item, "ItemCode"), out var ls) && ls != DateTime.MinValue
                    ? (int)(today - ls).TotalDays : 999,
                StockValue = 0
            })
            .Where(p => p.DaysSinceLastSale >= daysThreshold)
            .OrderByDescending(p => p.DaysSinceLastSale)
            .ToList();

        return new SlowMovingProductsReportDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            DaysThreshold = daysThreshold,
            Products = slowMoving
        };
    }

    /// <summary>
    /// Get stock summary from SAP warehouses (parallelized)
    /// </summary>
    public async Task<StockSummaryReportDto> GetStockSummaryAsync(string? warehouseCode = null, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating stock summary from SAP for warehouse {Warehouse}", warehouseCode ?? "all");

        var warehouses = await GetCachedWarehousesAsync(cancellationToken);
        var activeWarehouses = warehouses.Where(w => w.IsActive).ToList();

        if (!string.IsNullOrEmpty(warehouseCode))
        {
            activeWarehouses = activeWarehouses.Where(w => w.WarehouseCode == warehouseCode).ToList();
        }

        var results = new System.Collections.Concurrent.ConcurrentBag<(StockByWarehouseDto Dto, int InStock, int OutOfStock, int BelowReorder)>();
        var semaphore = new SemaphoreSlim(3); // Max 3 concurrent per report to avoid saturating global SAP semaphore

        var tasks = activeWarehouses.Select(async wh =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var stockItems = await GetCachedStockQuantitiesInWarehouseAsync(
                    wh.WarehouseCode!, cancellationToken);

                results.Add((new StockByWarehouseDto
                {
                    WarehouseCode = wh.WarehouseCode ?? "Unknown",
                    WarehouseName = wh.WarehouseName ?? wh.WarehouseCode ?? "Unknown",
                    ProductCount = stockItems.Count,
                    TotalQuantity = stockItems.Sum(s => s.InStock)
                },
                stockItems.Count(s => s.InStock > 0),
                stockItems.Count(s => s.InStock <= 0),
                stockItems.Count(s => s.InStock > 0 && s.InStock < 10)));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get stock for warehouse {Wh}", wh.WarehouseCode);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        var resultList = results.ToList();
        var stockByWarehouse = resultList.Select(r => r.Dto).OrderBy(s => s.WarehouseCode).ToList();

        return new StockSummaryReportDto
        {
            ReportDate = DateTime.UtcNow,
            TotalProducts = resultList.Sum(r => r.Dto.ProductCount),
            ProductsInStock = resultList.Sum(r => r.InStock),
            ProductsOutOfStock = resultList.Sum(r => r.OutOfStock),
            ProductsBelowReorderLevel = resultList.Sum(r => r.BelowReorder),
            TotalStockValueUSD = 0,
            TotalStockValueZIG = 0,
            StockByWarehouse = stockByWarehouse
        };
    }

    /// <summary>
    /// Get stock movement report from SAP inventory transfers
    /// </summary>
    public async Task<StockMovementReportDto> GetStockMovementAsync(DateTime fromDate, DateTime toDate, string? warehouseCode = null, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating stock movement from SAP: {FromDate} to {ToDate}", fromDate, toDate);

        // If warehouse specified, use warehouse-specific query; otherwise get all
        List<InventoryTransfer> transfers;
        if (!string.IsNullOrEmpty(warehouseCode))
        {
            transfers = await GetCachedInventoryTransfersByDateRangeAsync(warehouseCode, fromDate, toDate, cancellationToken);
        }
        else
        {
            // Get transfers for all active warehouses (use first warehouse approach or get all)
            // The SAP client requires a warehouse code, so we'll get all and filter client-side
            var warehouses = await GetCachedWarehousesAsync(cancellationToken);
            var activeWhs = warehouses.Where(w => w.IsActive).Select(w => w.WarehouseCode!).ToList();

            var transfersByDocEntry = new ConcurrentDictionary<int, InventoryTransfer>();
            await Parallel.ForEachAsync(
                activeWhs,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 3,
                    CancellationToken = cancellationToken
                },
                async (wh, token) =>
                {
                    try
                    {
                        var warehouseTransfers = await GetCachedInventoryTransfersByDateRangeAsync(
                            wh,
                            fromDate,
                            toDate,
                            token);
                        foreach (var transfer in warehouseTransfers)
                        {
                            transfersByDocEntry.TryAdd(transfer.DocEntry, transfer);
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to get transfers for warehouse {Wh}", wh);
                    }
                });
            transfers = transfersByDocEntry.Values.ToList();
        }

        var movements = transfers
            .Where(t => t.StockTransferLines != null)
            .SelectMany(t => t.StockTransferLines!.Select(l => new StockMovementDto
            {
                Date = ParseSapDate(t.DocDate),
                TransferType = "Transfer",
                ItemCode = l.ItemCode ?? "",
                ItemName = l.ItemDescription ?? "",
                Quantity = l.Quantity,
                FromWarehouse = l.FromWarehouseCode ?? t.FromWarehouse ?? "",
                ToWarehouse = l.WarehouseCode ?? t.ToWarehouse ?? "",
                Reference = $"T-{t.DocNum}"
            }))
            .OrderByDescending(m => m.Date)
            .ToList();

        var warehouseFlows = movements
            .SelectMany(m => new[]
            {
                new { Warehouse = m.FromWarehouse, Flow = -m.Quantity },
                new { Warehouse = m.ToWarehouse, Flow = m.Quantity }
            })
            .Where(w => !string.IsNullOrEmpty(w.Warehouse))
            .GroupBy(w => w.Warehouse)
            .Select(g => new WarehouseFlowDto
            {
                WarehouseCode = g.Key,
                WarehouseName = g.Key,
                TotalInflow = g.Where(w => w.Flow > 0).Sum(w => w.Flow),
                TotalOutflow = Math.Abs(g.Where(w => w.Flow < 0).Sum(w => w.Flow)),
                NetFlow = g.Sum(w => w.Flow),
                TransferCount = g.Count()
            })
            .ToList();

        return new StockMovementReportDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            TotalTransfers = transfers.Count,
            TotalQuantityMoved = movements.Sum(m => m.Quantity),
            Movements = movements,
            WarehouseFlows = warehouseFlows
        };
    }

    /// <summary>
    /// Item/warehouse lines at or below the reorder threshold, at every active warehouse or at one.
    /// </summary>
    /// <remarks>
    /// Scoped to lines the warehouse actually handles. SAP keeps an OITW row for every item in
    /// every warehouse whether or not that warehouse has ever seen the item, so "on hand is below
    /// the threshold" describes very nearly the whole product list at very nearly every location —
    /// swept across the vans this counted 490,580 lines and called 490,100 of them critical. Only
    /// 480 lines in the company had any stock on them at all; the rest were items a van has never
    /// carried, each reported as critically out of stock.
    ///
    /// So a line has to show that the warehouse handles the item before its quantity means
    /// anything. Nothing on hand, nothing committed to a customer and nothing on order is not a
    /// shortage — nobody is being failed by an empty bin for something that location does not
    /// carry, and no amount of replenishment is called for. What is left is the real thing: stock
    /// that has run down, and stock at zero with customers waiting on it.
    ///
    /// This scopes what is *reported*, not what is fetched — the stock query behind it still reads
    /// every row, which is why the caller allows minutes for it.
    /// </remarks>
    public async Task<LowStockAlertReportDto> GetLowStockAlertsAsync(string? warehouseCode = null, decimal? reorderThreshold = null, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating low stock alerts from SAP for warehouse {Warehouse}", warehouseCode ?? "all");

        var threshold = reorderThreshold ?? DefaultReorderThreshold;
        // Half the threshold, matching what NotificationService.CreateLowStockAlertAsync calls
        // critical, so the report and the notification raised from it cannot disagree. This was a
        // hardcoded 5, which tracked the default threshold of 10 by coincidence and nothing else:
        // lower the threshold to 3 and every line came out critical.
        var criticalLevel = threshold / 2m;
        var allItems = new System.Collections.Concurrent.ConcurrentBag<LowStockItemDto>();
        var unstockedLines = 0;

        var warehouses = await GetCachedWarehousesAsync(cancellationToken);
        var targetWarehouses = warehouses.Where(w => w.IsActive).ToList();

        if (!string.IsNullOrEmpty(warehouseCode))
        {
            targetWarehouses = targetWarehouses.Where(w => w.WarehouseCode == warehouseCode).ToList();
        }

        var semaphore = new SemaphoreSlim(3);
        var tasks = targetWarehouses.Select(async wh =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var stockItems = await GetCachedStockQuantitiesInWarehouseAsync(
                    wh.WarehouseCode!, cancellationToken);

                var unstockedHere = 0;

                foreach (var s in stockItems.Where(s => s.InStock < threshold && s.InStock >= 0))
                {
                    if (!WarehouseHandlesItem(s))
                    {
                        unstockedHere++;
                        continue;
                    }

                    allItems.Add(new LowStockItemDto
                    {
                        ItemCode = s.ItemCode ?? "Unknown",
                        ItemName = s.ItemName ?? s.ItemCode ?? "Unknown",
                        WarehouseCode = wh.WarehouseCode ?? "Unknown",
                        CurrentStock = s.InStock,
                        ReorderLevel = threshold,
                        MinimumStock = criticalLevel,
                        AlertLevel = s.InStock <= 0 || s.InStock < criticalLevel ? "Critical" : "Warning",
                        SuggestedReorderQty = Math.Max(threshold * 2 - s.InStock, 0)
                    });
                }

                Interlocked.Add(ref unstockedLines, unstockedHere);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get stock for warehouse {Wh}", wh.WarehouseCode);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        var items = allItems.OrderBy(i => i.CurrentStock).ToList();

        _logger.LogInformation(
            "Low stock alerts across {WarehouseCount} warehouse(s): {AlertCount} line(s) at or below {Threshold}, " +
            "{UnstockedCount} line(s) left out as not handled by the warehouse",
            targetWarehouses.Count,
            items.Count,
            threshold,
            unstockedLines);

        return new LowStockAlertReportDto
        {
            ReportDate = DateTime.UtcNow,
            TotalAlerts = items.Count,
            CriticalCount = items.Count(i => i.AlertLevel == "Critical"),
            WarningCount = items.Count(i => i.AlertLevel == "Warning"),
            UnstockedLinesIgnored = unstockedLines,
            Items = items
        };
    }

    /// <summary>
    /// Whether a warehouse handles an item at all: something on hand, something committed to a
    /// customer, or something on order. A row of three zeroes is SAP's placeholder for a pairing
    /// that has never happened, not a stockout.
    /// </summary>
    private static bool WarehouseHandlesItem(StockQuantityDto stock) =>
        stock.InStock != 0 || stock.Committed != 0 || stock.Ordered != 0;

    /// <summary>
    /// Get payment summary from SAP incoming payments
    /// </summary>
    public async Task<PaymentSummaryReportDto> GetPaymentSummaryAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating payment summary from SAP: {FromDate} to {ToDate}", fromDate, toDate);

        var payments = await GetCachedIncomingPaymentsByDateRangeAsync(fromDate, toDate, cancellationToken);

        // Helper: compute effective payment amount from method sums (more reliable than DocTotal in SAP)
        static decimal GetPaymentTotal(IncomingPayment p) =>
            p.CashSum + p.CheckSum + p.TransferSum + p.CreditSum;

        var usdPayments = payments.Where(p => p.DocCurrency == "USD" || p.DocCurrency == "$" || string.IsNullOrEmpty(p.DocCurrency)).ToList();
        var zigPayments = payments.Where(p => p.DocCurrency == "ZIG" || p.DocCurrency == "ZiG").ToList();

        var paymentsByMethod = new List<PaymentByMethodDto>();
        var totalAmount = payments.Sum(p => GetPaymentTotal(p));

        // Cash payments
        var cashPayments = payments.Where(p => p.CashSum > 0).ToList();
        if (cashPayments.Any())
        {
            var cashTotal = cashPayments.Sum(p => p.CashSum);
            paymentsByMethod.Add(new PaymentByMethodDto
            {
                PaymentMethod = "Cash",
                PaymentCount = cashPayments.Count,
                TotalAmountUSD = cashPayments.Where(p => p.DocCurrency == "USD" || p.DocCurrency == "$" || string.IsNullOrEmpty(p.DocCurrency)).Sum(p => p.CashSum),
                TotalAmountZIG = cashPayments.Where(p => p.DocCurrency == "ZIG" || p.DocCurrency == "ZiG").Sum(p => p.CashSum),
                PercentageOfTotal = totalAmount > 0 ? (cashTotal / totalAmount) * 100 : 0
            });
        }

        // Check payments
        var checkPayments = payments.Where(p => p.CheckSum > 0).ToList();
        if (checkPayments.Any())
        {
            var checkTotal = checkPayments.Sum(p => p.CheckSum);
            paymentsByMethod.Add(new PaymentByMethodDto
            {
                PaymentMethod = "Check",
                PaymentCount = checkPayments.Count,
                TotalAmountUSD = checkPayments.Where(p => p.DocCurrency == "USD" || p.DocCurrency == "$" || string.IsNullOrEmpty(p.DocCurrency)).Sum(p => p.CheckSum),
                TotalAmountZIG = checkPayments.Where(p => p.DocCurrency == "ZIG" || p.DocCurrency == "ZiG").Sum(p => p.CheckSum),
                PercentageOfTotal = totalAmount > 0 ? (checkTotal / totalAmount) * 100 : 0
            });
        }

        // Bank Transfer payments
        var transferPayments = payments.Where(p => p.TransferSum > 0).ToList();
        if (transferPayments.Any())
        {
            var transferTotal = transferPayments.Sum(p => p.TransferSum);
            paymentsByMethod.Add(new PaymentByMethodDto
            {
                PaymentMethod = "Bank Transfer",
                PaymentCount = transferPayments.Count,
                TotalAmountUSD = transferPayments.Where(p => p.DocCurrency == "USD" || p.DocCurrency == "$" || string.IsNullOrEmpty(p.DocCurrency)).Sum(p => p.TransferSum),
                TotalAmountZIG = transferPayments.Where(p => p.DocCurrency == "ZIG" || p.DocCurrency == "ZiG").Sum(p => p.TransferSum),
                PercentageOfTotal = totalAmount > 0 ? (transferTotal / totalAmount) * 100 : 0
            });
        }

        // Credit Card payments
        var creditPayments = payments.Where(p => p.CreditSum > 0).ToList();
        if (creditPayments.Any())
        {
            var creditTotal = creditPayments.Sum(p => p.CreditSum);
            paymentsByMethod.Add(new PaymentByMethodDto
            {
                PaymentMethod = "Credit Card",
                PaymentCount = creditPayments.Count,
                TotalAmountUSD = creditPayments.Where(p => p.DocCurrency == "USD" || p.DocCurrency == "$" || string.IsNullOrEmpty(p.DocCurrency)).Sum(p => p.CreditSum),
                TotalAmountZIG = creditPayments.Where(p => p.DocCurrency == "ZIG" || p.DocCurrency == "ZiG").Sum(p => p.CreditSum),
                PercentageOfTotal = totalAmount > 0 ? (creditTotal / totalAmount) * 100 : 0
            });
        }

        var dailyPayments = payments
            .GroupBy(p => ParseSapDate(p.DocDate).Date)
            .Where(g => g.Key != DateTime.MinValue.Date)
            .Select(g => new DailyPaymentDto
            {
                Date = g.Key,
                PaymentCount = g.Count(),
                TotalAmountUSD = g.Where(p => p.DocCurrency == "USD" || p.DocCurrency == "$" || string.IsNullOrEmpty(p.DocCurrency)).Sum(p => GetPaymentTotal(p)),
                TotalAmountZIG = g.Where(p => p.DocCurrency == "ZIG" || p.DocCurrency == "ZiG").Sum(p => GetPaymentTotal(p))
            })
            .OrderBy(d => d.Date)
            .ToList();

        return new PaymentSummaryReportDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            TotalPayments = payments.Count,
            TotalAmountUSD = usdPayments.Sum(p => GetPaymentTotal(p)),
            TotalAmountZIG = zigPayments.Sum(p => GetPaymentTotal(p)),
            PaymentsByMethod = paymentsByMethod,
            DailyPayments = dailyPayments
        };
    }

    /// <summary>
    /// Get top customers from SAP invoices and payments
    /// </summary>
    public async Task<TopCustomersReportDto> GetTopCustomersAsync(DateTime fromDate, DateTime toDate, int topCount = 10, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating top customers from SAP aggregates: {FromDate} to {ToDate}, top {Count}", fromDate, toDate, topCount);

        var customerInvoiceRowsTask = GetCachedCustomerInvoiceRowsAsync(fromDate, toDate, cancellationToken);
        var paymentsTask = GetCachedIncomingPaymentsByDateRangeAsync(fromDate, toDate, cancellationToken);
        var customerProfitTask = OptionalGrossProfitRowsAsync(
            GetCachedCustomerGrossProfitRowsAsync(fromDate, toDate, cancellationToken), "top customers report");
        await Task.WhenAll(customerInvoiceRowsTask, paymentsTask, customerProfitTask);

        var customerProfit = ((await customerProfitTask) ?? [])
            .GroupBy(row => GetRowStringOrDefault(row, "CardCode"), StringComparer.Ordinal)
            .ToDictionary(
                customer => customer.Key,
                customer => (Revenue: customer.Sum(row => GetRowDecimal(row, "Revenue")), GrossProfit: customer.Sum(row => GetRowDecimal(row, "GrossProfit"))),
                StringComparer.Ordinal);

        var customerInvoiceRows = await customerInvoiceRowsTask;
        var payments = await paymentsTask;

        var customerInvoices = customerInvoiceRows
            // Van sales accounts book stock onto the vans rather than out to a
            // customer, and they trade at a scale that takes every place in the
            // ranking. They are dropped before the fold, so the customer total
            // counts the same book of business the ranking comes from.
            .Where(row => !VanSalesAccounts.IsVanSalesAccount(GetRowStringOrDefault(row, "CardCode")))
            .GroupBy(row => GetRowStringOrDefault(row, "CardCode"), StringComparer.Ordinal)
            .Select(customer => new
            {
                CardCode = customer.Key,
                CardName = GetRowStringOrDefault(customer.First(), "CardName", customer.Key),
                InvoiceCount = customer.Sum(row => GetRowInt(row, "InvoiceCount")),
                TotalPurchasesUSD = customer.Where(IsUsdRow).Sum(row => GetRowDecimal(row, "TotalPurchases")),
                TotalPurchasesZIG = customer.Where(IsZigRow).Sum(row => GetRowDecimal(row, "TotalPurchases"))
            })
            .ToList();

        var customerPayments = payments
            .GroupBy(p => p.CardCode)
            .ToDictionary(
                g => g.Key ?? "",
                g => new
                {
                    TotalPaymentsUSD = g.Where(p => p.DocCurrency == "USD" || p.DocCurrency == "$" || string.IsNullOrEmpty(p.DocCurrency)).Sum(p => p.DocTotal),
                    TotalPaymentsZIG = g.Where(p => p.DocCurrency == "ZIG" || p.DocCurrency == "ZiG").Sum(p => p.DocTotal)
                });

        var topCustomers = customerInvoices
            .OrderByDescending(c => c.TotalPurchasesUSD + c.TotalPurchasesZIG)
            .Take(topCount)
            .Select((c, index) =>
            {
                var paymentData = customerPayments.GetValueOrDefault(c.CardCode);
                return new TopCustomerDto
                {
                    Rank = index + 1,
                    CardCode = c.CardCode,
                    CardName = c.CardName,
                    InvoiceCount = c.InvoiceCount,
                    TotalPurchasesUSD = c.TotalPurchasesUSD,
                    TotalPurchasesZIG = c.TotalPurchasesZIG,
                    TotalPaymentsUSD = paymentData?.TotalPaymentsUSD ?? 0,
                    TotalPaymentsZIG = paymentData?.TotalPaymentsZIG ?? 0,
                    OutstandingBalanceUSD = c.TotalPurchasesUSD - (paymentData?.TotalPaymentsUSD ?? 0),
                    OutstandingBalanceZIG = c.TotalPurchasesZIG - (paymentData?.TotalPaymentsZIG ?? 0),
                    GrossProfitUSD = customerProfit.TryGetValue(c.CardCode, out var profit) ? profit.GrossProfit : null,
                    RevenueBeforeVatUSD = customerProfit.TryGetValue(c.CardCode, out var beforeVat) ? beforeVat.Revenue : null,
                    GrossMarginPercent = customerProfit.TryGetValue(c.CardCode, out var margin) ? MarginPercent(margin.GrossProfit, margin.Revenue) : null
                };
            })
            .ToList();

        return new TopCustomersReportDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            TotalCustomers = customerInvoices.Count,
            TopCustomers = topCustomers
        };
    }

    /// <summary>
    /// Get sales order vs invoice report from SAP sales orders and invoice lines
    /// </summary>
    public async Task<OrderFulfillmentReportDto> GetOrderFulfillmentAsync(DateTime fromDate, DateTime toDate, string? cardCode = null, CancellationToken cancellationToken = default)
    {
        var customer = string.IsNullOrWhiteSpace(cardCode) ? null : cardCode.Trim();
        var cacheKey = BuildReportCacheKey("report-result:order-fulfillment", fromDate, toDate, customer);
        return await GetOrCreateCachedAsync(
            "report-result:order-fulfillment",
            cacheKey,
            ReportResultCacheDuration,
            token => GenerateOrderFulfillmentAsync(fromDate, toDate, customer, token),
            cancellationToken);
    }

    private async Task<OrderFulfillmentReportDto> GenerateOrderFulfillmentAsync(DateTime fromDate, DateTime toDate, string? cardCode, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Generating sales order vs invoice report via SQL from SAP: {FromDate} to {ToDate} for {CardCode}",
            fromDate,
            toDate,
            cardCode ?? "all customers");

        // Scoping to one partner adds a predicate to each statement and swaps in that statement's
        // own code. The partner itself never reaches the text — it binds — so each shape stays a
        // single SAP query object however many partners are ever reported on.
        var scoped = cardCode is not null;
        var orderFilter = scoped ? @" AND T0.""CardCode"" = :cardCode" : string.Empty;
        var invoiceFilter = scoped ? @" AND O0.""CardCode"" = :cardCode" : string.Empty;

        var dateRange = BuildDateRangeParameters(fromDate, toDate);
        if (scoped)
        {
            dateRange["cardCode"] = cardCode!;
        }

        // 1) Summary by customer + status + currency — aggregated, far fewer rows than individual orders
        var customerSql = $@"SELECT T0.""CardCode"", T0.""CardName"", T0.""DocCur"", T0.""DocStatus"", T0.""CANCELED"", COUNT(T0.""DocEntry"") AS ""OrderCount"", {SapSqlAmount.Sum("T0", "DocTotal", "TotalValue")} FROM ORDR T0 WHERE T0.""DocDate"" >= :fromDate AND T0.""DocDate"" <= :toDate AND T0.""CANCELED"" = 'N'" + orderFilter + @" GROUP BY T0.""CardCode"", T0.""CardName"", T0.""DocCur"", T0.""DocStatus"", T0.""CANCELED"" ORDER BY T0.""CardName""";

        // 2) Daily summary — one row per date+status+currency
        var dailySql = $@"SELECT T0.""DocDate"", T0.""DocCur"", T0.""DocStatus"", T0.""CANCELED"", COUNT(T0.""DocEntry"") AS ""OrderCount"", {SapSqlAmount.Sum("T0", "DocTotal", "TotalValue")} FROM ORDR T0 WHERE T0.""DocDate"" >= :fromDate AND T0.""DocDate"" <= :toDate AND T0.""CANCELED"" = 'N'" + orderFilter + @" GROUP BY T0.""DocDate"", T0.""DocCur"", T0.""DocStatus"", T0.""CANCELED"" ORDER BY T0.""DocDate""";

        // 3) Order line detail used by the dedicated order-vs-invoice page and exports.
        // The quantity and value columns are selected bare. SAP's SQLQueries validator rejects
        // COALESCE outright — "Cannot support this function or expression: 'COALESCE'" (701) — at
        // create time, so the whole report answered 400 rather than returning a row. Wrapping was
        // never needed anyway: GetRowDecimal already reads a missing or null cell as 0.
        // QuantityPending is not selected either: ApplyOrderInvoiceMetrics computes it from the
        // invoiced quantity and overwrites the key on every row before anything reads it.
        var detailSql = $@"SELECT
    T0.""DocEntry"" AS ""DocEntry"",
    T0.""DocNum"" AS ""DocNum"",
    T0.""DocDate"" AS ""DocDate"",
    T0.""DocDueDate"" AS ""DocDueDate"",
    T0.""CardCode"" AS ""CardCode"",
    T0.""CardName"" AS ""CardName"",
    T0.""DocCur"" AS ""DocCurrency"",
    {SapSqlAmount.Column("T0", "DocTotal")},
    T0.""DocStatus"" AS ""DocStatus"",
    T0.""CANCELED"" AS ""CANCELED"",
    T1.""LineNum"" AS ""LineNum"",
    T1.""ItemCode"" AS ""ItemCode"",
    T1.""Dscription"" AS ""ItemDescription"",
    T1.""WhsCode"" AS ""WarehouseCode"",
    {SapSqlAmount.Column("T1", "Quantity", "QuantityOrdered")},
    {SapSqlAmount.Column("T1", "Price", "UnitPrice")},
    {SapSqlAmount.Column("T1", "LineTotal")},
    T1.""LineStatus"" AS ""LineStatus""
FROM ORDR T0
INNER JOIN RDR1 T1 ON T0.""DocEntry"" = T1.""DocEntry""
WHERE T0.""DocDate"" >= :fromDate AND T0.""DocDate"" <= :toDate
  AND T0.""CANCELED"" = 'N'" + orderFilter + @"
ORDER BY T0.""DocDate"" DESC, T0.""DocNum"" DESC, T1.""LineNum""";

        // Match invoices raised directly from the sales order (INV1.BaseType = 17),
        // line-for-line on BaseEntry/BaseLine, excluding cancelled orders and invoices.
        var directInvoiceSql = $@"SELECT
    T1.""BaseEntry"" AS ""OrderDocEntry"",
    T1.""BaseLine"" AS ""OrderLineNum"",
    T0.""DocNum"" AS ""InvoiceDocNum"",
    {SapSqlAmount.Sum("T1", "Quantity", "QuantityInvoiced")},
    {SapSqlAmount.Sum("T1", "LineTotal", "InvoicedLineTotal")}
FROM OINV T0
INNER JOIN INV1 T1 ON T0.""DocEntry"" = T1.""DocEntry""
INNER JOIN ORDR O0 ON O0.""DocEntry"" = T1.""BaseEntry""
WHERE T1.""BaseType"" = 17
  AND T0.""CANCELED"" = 'N'
  AND O0.""CANCELED"" = 'N'
  AND O0.""DocDate"" >= :fromDate AND O0.""DocDate"" <= :toDate" + invoiceFilter + @"
GROUP BY T1.""BaseEntry"", T1.""BaseLine"", T0.""DocNum""";

        var customerRows = await ExecuteReportSqlAsync(
            scoped ? OrderFulfillmentCustomerByPartnerQueryCode : OrderFulfillmentCustomerQueryCode,
            scoped ? "Sales Order Vs Invoice By Customer (One Partner)" : "Sales Order Vs Invoice By Customer",
            customerSql, dateRange, cancellationToken);
        var dailyRows = await ExecuteReportSqlAsync(
            scoped ? OrderFulfillmentDailyByPartnerQueryCode : OrderFulfillmentDailyQueryCode,
            scoped ? "Sales Order Vs Invoice Daily (One Partner)" : "Sales Order Vs Invoice Daily",
            dailySql, dateRange, cancellationToken);
        var detailRows = await ExecuteReportSqlAsync(
            scoped ? OrderFulfillmentLineByPartnerQueryCode : OrderFulfillmentLineQueryCode,
            scoped ? "Order Vs Invoice Lines (One Partner)" : "Order Vs Invoice Lines",
            detailSql, dateRange, cancellationToken);
        var directInvoiceRows = await ExecuteReportSqlAsync(
            scoped ? OrderDirectInvoiceByPartnerQueryCode : OrderDirectInvoiceQueryCode,
            scoped ? "Sales Order Direct Invoice Lines (One Partner)" : "Sales Order Direct Invoice Lines",
            directInvoiceSql, dateRange, cancellationToken);
        ApplyOrderInvoiceMetrics(detailRows, directInvoiceRows);

        // Process customer aggregation into totals and by-customer breakdown
        int totalOrders = 0, openOrders = 0, closedOrders = 0, cancelledOrders = 0;
        decimal totalUSD = 0, totalZIG = 0, closedUSD = 0, closedZIG = 0, openUSD = 0, openZIG = 0;

        var customerAgg = new Dictionary<string, (string CardName, int Total, int Open, int Closed, decimal TotalValue, decimal PendingValue)>();

        foreach (var row in customerRows)
        {
            var docStatus = row.GetValueOrDefault("DocStatus")?.ToString() ?? "";
            var cancelled = row.GetValueOrDefault("CANCELED")?.ToString() ?? "";
            var isCancelled = cancelled == "Y";
            var isClosed = docStatus == "C";
            var status = isCancelled ? "Cancelled" : isClosed ? "Closed" : "Open";

            var count = Convert.ToInt32(row.GetValueOrDefault("OrderCount") ?? 0);
            var value = GetRowDecimal(row, "TotalValue");
            var currency = row.GetValueOrDefault("DocCur")?.ToString() ?? "USD";
            var isUSD = currency == "USD" || currency == "$" || string.IsNullOrEmpty(currency);
            var isZIG = currency == "ZIG" || currency == "ZiG";

            totalOrders += count;
            if (isCancelled) cancelledOrders += count;
            else if (isClosed) { closedOrders += count; if (isUSD) closedUSD += value; if (isZIG) closedZIG += value; }
            else { openOrders += count; if (isUSD) openUSD += value; if (isZIG) openZIG += value; }

            if (isUSD) totalUSD += value;
            if (isZIG) totalZIG += value;

            // Aggregate by customer (skip cancelled)
            if (!isCancelled)
            {
                var rowCardCode = row.GetValueOrDefault("CardCode")?.ToString() ?? "Unknown";
                var cardName = row.GetValueOrDefault("CardName")?.ToString() ?? rowCardCode;

                if (!customerAgg.TryGetValue(rowCardCode, out var existing))
                    existing = (cardName, 0, 0, 0, 0, 0);

                customerAgg[rowCardCode] = (
                    cardName,
                    existing.Total + count,
                    existing.Open + (isClosed ? 0 : count),
                    existing.Closed + (isClosed ? count : 0),
                    existing.TotalValue + value,
                    existing.PendingValue + (isClosed ? 0 : value)
                );
            }
        }

        var nonCancelledCount = openOrders + closedOrders;
        var overallFulfillment = nonCancelledCount > 0 ? (decimal)closedOrders / nonCancelledCount * 100 : 0;
        var usdOrderCount = customerRows
            .Where(r => { var c = r.GetValueOrDefault("DocCur")?.ToString() ?? ""; return c == "USD" || c == "$" || string.IsNullOrEmpty(c); })
            .Sum(r => Convert.ToInt32(r.GetValueOrDefault("OrderCount") ?? 0));
        var avgUSD = usdOrderCount > 0 ? totalUSD / usdOrderCount : 0;

        // Build customer list
        var byCustomer = customerAgg
            .Select(kvp => new FulfillmentByCustomerDto
            {
                CardCode = kvp.Key,
                CardName = kvp.Value.CardName,
                TotalOrders = kvp.Value.Total,
                OpenOrders = kvp.Value.Open,
                ClosedOrders = kvp.Value.Closed,
                TotalOrderValue = kvp.Value.TotalValue,
                FulfillmentRatePercent = kvp.Value.Total > 0 ? Math.Round((decimal)kvp.Value.Closed / kvp.Value.Total * 100, 1) : 0,
                TotalPendingValue = kvp.Value.PendingValue
            })
            .OrderByDescending(c => c.TotalOrders)
            .ToList();

        var detailMetrics = BuildOrderFulfillmentOrderDetails(detailRows);
        if (detailRows.Count > 0)
            byCustomer = BuildInvoiceByCustomer(detailMetrics.Orders);

        var hasLineDetails = detailRows.Count > 0;
        var quantityFulfillment = detailMetrics.TotalQuantityOrdered > 0
            ? detailMetrics.TotalQuantityDelivered / detailMetrics.TotalQuantityOrdered * 100
            : overallFulfillment;

        // Process daily data
        var dailyQuantityAgg = detailRows
            .Where(row => GetRowString(row, "CANCELED") != "Y")
            .GroupBy(row => GetRowDate(row, "DocDate").Date)
            .Where(group => group.Key != DateTime.MinValue.Date)
            .ToDictionary(
                group => group.Key,
                group => (
                    QuantityOrdered: group.Sum(row => Math.Max(0, GetRowDecimal(row, "QuantityOrdered"))),
                    QuantityDelivered: group.Sum(GetDeliveredQuantity)));

        var dailyAgg = new Dictionary<DateTime, (int Placed, int Closed, decimal ValueUSD)>();
        foreach (var row in dailyRows)
        {
            var date = ParseSapDate(row.GetValueOrDefault("DocDate")?.ToString());
            if (date == DateTime.MinValue) continue;
            var dateKey = date.Date;

            var docStatus = row.GetValueOrDefault("DocStatus")?.ToString() ?? "";
            var cancelled = row.GetValueOrDefault("CANCELED")?.ToString() ?? "";
            var isClosed = docStatus == "C" && cancelled != "Y";
            var count = Convert.ToInt32(row.GetValueOrDefault("OrderCount") ?? 0);
            var value = GetRowDecimal(row, "TotalValue");
            var currency = row.GetValueOrDefault("DocCur")?.ToString() ?? "USD";
            var isUSD = currency == "USD" || currency == "$" || string.IsNullOrEmpty(currency);

            if (!dailyAgg.TryGetValue(dateKey, out var existing))
                existing = (0, 0, 0);

            dailyAgg[dateKey] = (
                existing.Placed + count,
                existing.Closed + (isClosed ? count : 0),
                existing.ValueUSD + (isUSD ? value : 0)
            );
        }

        var daily = dailyAgg
            .Select(kvp => new DailyFulfillmentDto
            {
                Date = kvp.Key,
                OrdersPlaced = kvp.Value.Placed,
                OrdersClosed = kvp.Value.Closed,
                OrderValueUSD = kvp.Value.ValueUSD,
                QuantityOrdered = dailyQuantityAgg.TryGetValue(kvp.Key, out var quantities) ? quantities.QuantityOrdered : 0,
                QuantityDelivered = dailyQuantityAgg.TryGetValue(kvp.Key, out quantities) ? quantities.QuantityDelivered : 0
            })
            .OrderBy(d => d.Date)
            .ToList();

        var report = new OrderFulfillmentReportDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            TotalOrders = totalOrders,
            OpenOrders = openOrders,
            ClosedOrders = closedOrders,
            CancelledOrders = cancelledOrders,
            FulfillmentRatePercent = Math.Round(quantityFulfillment, 1),
            TotalOrderValueUSD = totalUSD,
            TotalOrderValueZIG = totalZIG,
            TotalDeliveredValueUSD = hasLineDetails ? Math.Round(detailMetrics.DeliveredValueUSD, 2) : closedUSD,
            TotalDeliveredValueZIG = hasLineDetails ? Math.Round(detailMetrics.DeliveredValueZIG, 2) : closedZIG,
            TotalPendingValueUSD = hasLineDetails ? Math.Round(detailMetrics.PendingValueUSD, 2) : openUSD,
            TotalPendingValueZIG = hasLineDetails ? Math.Round(detailMetrics.PendingValueZIG, 2) : openZIG,
            AverageOrderValueUSD = Math.Round(avgUSD, 2),
            TotalLineItems = detailMetrics.TotalLineItems,
            FullyDeliveredLines = detailMetrics.FullyDeliveredLines,
            PartiallyDeliveredLines = detailMetrics.PartiallyDeliveredLines,
            UndeliveredLines = detailMetrics.UndeliveredLines,
            Orders = detailMetrics.Orders,
            FulfillmentByCustomer = byCustomer,
            DailyFulfillment = daily
        };

        return report;
    }

    private static (
        List<OrderFulfillmentItemDto> Orders,
        int TotalLineItems,
        int FullyDeliveredLines,
        int PartiallyDeliveredLines,
        int UndeliveredLines,
        decimal TotalQuantityOrdered,
        decimal TotalQuantityDelivered,
        decimal DeliveredValueUSD,
        decimal DeliveredValueZIG,
        decimal PendingValueUSD,
        decimal PendingValueZIG) BuildOrderFulfillmentOrderDetails(List<Dictionary<string, object?>> detailRows)
    {
        var orders = new List<OrderFulfillmentItemDto>();
        var totalLineItems = 0;
        var fullyDeliveredLines = 0;
        var partiallyDeliveredLines = 0;
        var undeliveredLines = 0;
        decimal totalQuantityOrdered = 0;
        decimal totalQuantityDelivered = 0;
        decimal deliveredValueUSD = 0;
        decimal deliveredValueZIG = 0;
        decimal pendingValueUSD = 0;
        decimal pendingValueZIG = 0;

        foreach (var orderGroup in detailRows
            .GroupBy(row => GetRowInt(row, "DocEntry"))
            .OrderByDescending(group => GetRowDate(group.First(), "DocDate"))
            .ThenByDescending(group => GetRowInt(group.First(), "DocNum")))
        {
            var first = orderGroup.First();
            var docStatus = GetRowString(first, "DocStatus");
            var cancelled = GetRowString(first, "CANCELED");
            var isCancelled = cancelled == "Y";
            var status = isCancelled ? "Cancelled" : docStatus == "C" ? "Closed" : "Open";
            var currency = GetRowStringOrDefault(first, "DocCurrency", "USD");
            var lines = new List<OrderLineDetailDto>();
            decimal orderQuantityOrdered = 0;
            decimal orderQuantityDelivered = 0;
            decimal orderQuantityPending = 0;
            var deliveredLines = 0;

            foreach (var row in orderGroup.OrderBy(row => GetRowInt(row, "LineNum")))
            {
                var orderedQuantity = Math.Max(0, GetRowDecimal(row, "QuantityOrdered"));
                var pendingQuantity = Math.Max(0, GetRowDecimal(row, "QuantityPending"));
                var deliveredQuantity = GetDeliveredQuantity(row);
                var lineTotal = Math.Max(0, GetRowDecimal(row, "LineTotal"));
                var lineStatus = GetLineFulfillmentStatus(
                    orderedQuantity,
                    deliveredQuantity,
                    pendingQuantity,
                    isCancelled);

                lines.Add(new OrderLineDetailDto
                {
                    ItemCode = GetRowStringOrDefault(row, "ItemCode", "Unknown"),
                    ItemDescription = GetRowStringOrDefault(row, "ItemDescription", "No description"),
                    WarehouseCode = GetRowString(row, "WarehouseCode"),
                    QuantityOrdered = orderedQuantity,
                    QuantityDelivered = deliveredQuantity,
                    QuantityPending = pendingQuantity,
                    UnitPrice = Math.Round(Math.Max(0, GetRowDecimal(row, "UnitPrice")), 2),
                    LineTotal = Math.Round(lineTotal, 2),
                    InvoicedValue = Math.Round(Math.Max(0, GetRowDecimal(row, "InvoicedLineTotal")), 2),
                    LineStatus = lineStatus,
                    InvoiceNumbers = GetRowString(row, "InvoiceNumbers")
                });

                totalLineItems++;
                orderQuantityOrdered += orderedQuantity;
                orderQuantityDelivered += deliveredQuantity;
                orderQuantityPending += pendingQuantity;

                if (!isCancelled)
                {
                    totalQuantityOrdered += orderedQuantity;
                    totalQuantityDelivered += deliveredQuantity;

                    if (pendingQuantity <= 0)
                    {
                        fullyDeliveredLines++;
                        deliveredLines++;
                    }
                    else if (deliveredQuantity > 0)
                    {
                        partiallyDeliveredLines++;
                    }
                    else
                    {
                        undeliveredLines++;
                    }

                    var deliveredValue = row.ContainsKey("InvoicedLineTotal")
                        ? Math.Max(0, GetRowDecimal(row, "InvoicedLineTotal"))
                        : orderedQuantity > 0 ? lineTotal * deliveredQuantity / orderedQuantity : 0;
                    var pendingValue = CalculatePendingOrderLineValue(orderedQuantity, pendingQuantity, lineTotal);

                    if (IsUsdCurrency(currency))
                    {
                        deliveredValueUSD += deliveredValue;
                        pendingValueUSD += pendingValue;
                    }
                    else if (IsZigCurrency(currency))
                    {
                        deliveredValueZIG += deliveredValue;
                        pendingValueZIG += pendingValue;
                    }
                }
            }

            var dueDate = GetRowDate(first, "DocDueDate");
            var isOverdue = status == "Open" && dueDate != DateTime.MinValue && dueDate.Date < DateTime.UtcNow.Date;

            orders.Add(new OrderFulfillmentItemDto
            {
                DocNum = GetRowInt(first, "DocNum"),
                DocEntry = GetRowInt(first, "DocEntry"),
                OrderDate = GetRowDate(first, "DocDate"),
                DueDate = dueDate,
                CardCode = GetRowStringOrDefault(first, "CardCode"),
                CardName = GetRowStringOrDefault(first, "CardName"),
                DocCurrency = currency,
                OrderTotal = Math.Round(GetRowDecimal(first, "DocTotal"), 2),
                Status = status,
                TotalLines = lines.Count,
                DeliveredLines = deliveredLines,
                TotalQuantityOrdered = orderQuantityOrdered,
                TotalQuantityDelivered = orderQuantityDelivered,
                TotalQuantityPending = orderQuantityPending,
                FulfillmentPercent = orderQuantityOrdered > 0
                    ? Math.Round(orderQuantityDelivered / orderQuantityOrdered * 100, 1)
                    : 0,
                IsOverdue = isOverdue,
                DaysOverdue = isOverdue ? (DateTime.UtcNow.Date - dueDate.Date).Days : 0,
                Lines = lines
            });
        }

        return (
            orders,
            totalLineItems,
            fullyDeliveredLines,
            partiallyDeliveredLines,
            undeliveredLines,
            totalQuantityOrdered,
            totalQuantityDelivered,
            deliveredValueUSD,
            deliveredValueZIG,
            pendingValueUSD,
            pendingValueZIG);
    }

    private static void ApplyOrderInvoiceMetrics(
        List<Dictionary<string, object?>> detailRows,
        IEnumerable<Dictionary<string, object?>> directInvoiceRows)
    {
        var invoiceByOrderLine = new Dictionary<(int DocEntry, int LineNum), (decimal Quantity, decimal Value, SortedSet<int> InvoiceNumbers)>();

        AddInvoiceRows(directInvoiceRows);

        foreach (var row in detailRows)
        {
            var key = (GetRowInt(row, "DocEntry"), GetRowInt(row, "LineNum"));
            var orderedQuantity = Math.Max(0, GetRowDecimal(row, "QuantityOrdered"));
            invoiceByOrderLine.TryGetValue(key, out var invoiceMetrics);

            var invoicedQuantity = Math.Max(0, invoiceMetrics.Quantity);
            row["QuantityInvoiced"] = invoicedQuantity;
            row["InvoicedLineTotal"] = Math.Max(0, invoiceMetrics.Value);
            row["QuantityPending"] = Math.Max(0, orderedQuantity - invoicedQuantity);
            row["InvoiceNumbers"] = invoiceMetrics.InvoiceNumbers is { Count: > 0 }
                ? string.Join(", ", invoiceMetrics.InvoiceNumbers)
                : string.Empty;
        }

        void AddInvoiceRows(IEnumerable<Dictionary<string, object?>> rows)
        {
            foreach (var row in rows)
            {
                var key = (GetRowInt(row, "OrderDocEntry"), GetRowInt(row, "OrderLineNum"));
                var quantity = Math.Max(0, GetRowDecimal(row, "QuantityInvoiced"));
                var value = Math.Max(0, GetRowDecimal(row, "InvoicedLineTotal"));
                var invoiceNumber = GetRowInt(row, "InvoiceDocNum");

                if (!invoiceByOrderLine.TryGetValue(key, out var existing))
                    existing = (0, 0, new SortedSet<int>());

                if (invoiceNumber > 0)
                    existing.InvoiceNumbers.Add(invoiceNumber);

                invoiceByOrderLine[key] = (existing.Quantity + quantity, existing.Value + value, existing.InvoiceNumbers);
            }
        }
    }

    private static List<FulfillmentByCustomerDto> BuildInvoiceByCustomer(IEnumerable<OrderFulfillmentItemDto> orders)
    {
        return orders
            .Where(order => !string.Equals(order.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
            .GroupBy(order => new { order.CardCode, order.CardName })
            .Select(group =>
            {
                var totalOrdered = group.Sum(order => order.TotalQuantityOrdered);
                var totalInvoiced = group.Sum(order => order.TotalQuantityDelivered);

                return new FulfillmentByCustomerDto
                {
                    CardCode = group.Key.CardCode,
                    CardName = group.Key.CardName,
                    TotalOrders = group.Count(),
                    OpenOrders = group.Count(order => order.TotalQuantityPending > 0),
                    ClosedOrders = group.Count(order => order.TotalQuantityPending <= 0),
                    TotalOrderValue = group.Sum(order => order.OrderTotal),
                    FulfillmentRatePercent = totalOrdered > 0 ? Math.Round(totalInvoiced / totalOrdered * 100, 1) : 0,
                    TotalPendingValue = group.Sum(order => order.Lines.Sum(line =>
                        CalculatePendingOrderLineValue(line.QuantityOrdered, line.QuantityPending, line.LineTotal)))
                };
            })
            .OrderByDescending(customer => customer.TotalOrders)
            .ToList();
    }

    private static decimal CalculatePendingOrderLineValue(decimal orderedQuantity, decimal pendingQuantity, decimal lineTotal) =>
        orderedQuantity > 0 ? lineTotal * pendingQuantity / orderedQuantity : 0;

    private static decimal GetDeliveredQuantity(Dictionary<string, object?> row)
    {
        if (row.ContainsKey("QuantityInvoiced"))
            return Math.Max(0, GetRowDecimal(row, "QuantityInvoiced"));

        var orderedQuantity = Math.Max(0, GetRowDecimal(row, "QuantityOrdered"));
        var pendingQuantity = Math.Max(0, GetRowDecimal(row, "QuantityPending"));
        return Math.Min(orderedQuantity, Math.Max(0, orderedQuantity - pendingQuantity));
    }

    private static string GetLineFulfillmentStatus(
        decimal orderedQuantity,
        decimal deliveredQuantity,
        decimal pendingQuantity,
        bool isCancelled)
    {
        if (isCancelled)
            return "Cancelled";

        if (pendingQuantity <= 0 || deliveredQuantity >= orderedQuantity)
            return "Invoiced";

        if (deliveredQuantity > 0 && deliveredQuantity < orderedQuantity)
            return "Partial";

        return "Pending";
    }

    /// <summary>
    /// Get credit notes summary from SAP
    /// </summary>
    public async Task<CreditNoteSummaryReportDto> GetCreditNoteSummaryAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating credit note summary from SAP: {FromDate} to {ToDate}", fromDate, toDate);

        var creditNotes = await GetCachedCreditNotesByDateRangeAsync(fromDate, toDate, cancellationToken);
        // Exclude cancelled credit notes
        creditNotes = creditNotes.Where(cn => cn.Cancelled != "tYES").ToList();

        var usdCNs = creditNotes.Where(cn => cn.DocCurrency == "USD" || cn.DocCurrency == "$" || string.IsNullOrEmpty(cn.DocCurrency)).ToList();
        var zigCNs = creditNotes.Where(cn => cn.DocCurrency == "ZIG" || cn.DocCurrency == "ZiG").ToList();

        // By customer breakdown
        var byCustomer = creditNotes
            .GroupBy(cn => new { cn.CardCode, cn.CardName })
            .Select(g => new CreditNoteByCustomerDto
            {
                CardCode = g.Key.CardCode ?? "Unknown",
                CardName = g.Key.CardName ?? g.Key.CardCode ?? "Unknown",
                CreditNoteCount = g.Count(),
                TotalAmountUSD = g.Where(cn => cn.DocCurrency == "USD" || cn.DocCurrency == "$" || string.IsNullOrEmpty(cn.DocCurrency)).Sum(cn => cn.DocTotal),
                TotalAmountZIG = g.Where(cn => cn.DocCurrency == "ZIG" || cn.DocCurrency == "ZiG").Sum(cn => cn.DocTotal)
            })
            .OrderByDescending(c => c.TotalAmountUSD + c.TotalAmountZIG)
            .ToList();

        // Daily breakdown
        var dailyBreakdown = creditNotes
            .GroupBy(cn => ParseSapDate(cn.DocDate).Date)
            .Where(g => g.Key != DateTime.MinValue.Date)
            .Select(g => new DailyCreditNoteDto
            {
                Date = g.Key,
                Count = g.Count(),
                TotalAmountUSD = g.Where(cn => cn.DocCurrency == "USD" || cn.DocCurrency == "$" || string.IsNullOrEmpty(cn.DocCurrency)).Sum(cn => cn.DocTotal),
                TotalAmountZIG = g.Where(cn => cn.DocCurrency == "ZIG" || cn.DocCurrency == "ZiG").Sum(cn => cn.DocTotal)
            })
            .OrderBy(d => d.Date)
            .ToList();

        // Top products returned
        var topProducts = creditNotes
            .Where(cn => cn.DocumentLines != null)
            .SelectMany(cn => cn.DocumentLines!.Select(l => new { Line = l, cn.DocCurrency }))
            .GroupBy(x => new { x.Line.ItemCode, x.Line.ItemDescription })
            .Select(g => new CreditNoteByProductDto
            {
                ItemCode = g.Key.ItemCode ?? "Unknown",
                ItemName = g.Key.ItemDescription ?? g.Key.ItemCode ?? "Unknown",
                TotalQuantityReturned = g.Sum(x => Math.Abs(x.Line.Quantity)),
                TotalCreditAmountUSD = g.Where(x => x.DocCurrency == "USD" || x.DocCurrency == "$" || string.IsNullOrEmpty(x.DocCurrency)).Sum(x => Math.Abs(x.Line.LineTotal)),
                TotalCreditAmountZIG = g.Where(x => x.DocCurrency == "ZIG" || x.DocCurrency == "ZiG").Sum(x => Math.Abs(x.Line.LineTotal)),
                TimesReturned = g.Count()
            })
            .OrderByDescending(p => p.TotalQuantityReturned)
            .Take(20)
            .ToList();

        // Calculate credit-to-sales ratio
        decimal creditToSalesRatio = 0;
        try
        {
            var salesSummary = await GetSalesSummaryAsync(fromDate, toDate, cancellationToken);
            var totalSalesUSD = salesSummary.TotalSalesUSD;
            if (totalSalesUSD > 0)
                creditToSalesRatio = Math.Round(usdCNs.Sum(cn => cn.DocTotal) / totalSalesUSD * 100, 2);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not calculate credit-to-sales ratio");
        }

        return new CreditNoteSummaryReportDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            TotalCreditNotes = creditNotes.Count,
            TotalCreditAmountUSD = usdCNs.Sum(cn => cn.DocTotal),
            TotalCreditAmountZIG = zigCNs.Sum(cn => cn.DocTotal),
            TotalVatUSD = usdCNs.Sum(cn => cn.VatSum),
            TotalVatZIG = zigCNs.Sum(cn => cn.VatSum),
            AverageCreditNoteValueUSD = usdCNs.Count > 0 ? Math.Round(usdCNs.Average(cn => cn.DocTotal), 2) : 0,
            UniqueCustomers = creditNotes.Select(cn => cn.CardCode).Distinct().Count(),
            CreditToSalesRatioPercent = creditToSalesRatio,
            ByCustomer = byCustomer,
            DailyBreakdown = dailyBreakdown,
            TopProductsReturned = topProducts
        };
    }

    /// <summary>
    /// Get purchase order summary from SAP
    /// </summary>
    public async Task<PurchaseOrderSummaryReportDto> GetPurchaseOrderSummaryAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating purchase order summary from SAP: {FromDate} to {ToDate}", fromDate, toDate);

        var purchaseOrders = await GetCachedPurchaseOrdersByDateRangeAsync(fromDate, toDate, cancellationToken);

        var openPOs = purchaseOrders.Where(po => po.DocumentStatus == "bost_Open" && po.Cancelled != "tYES").ToList();
        var closedPOs = purchaseOrders.Where(po => po.DocumentStatus == "bost_Close" && po.Cancelled != "tYES").ToList();
        var cancelledPOs = purchaseOrders.Where(po => po.Cancelled == "tYES").ToList();
        var activePOs = purchaseOrders.Where(po => po.Cancelled != "tYES").ToList();

        var usdPOs = activePOs.Where(po => po.DocCurrency == "USD" || po.DocCurrency == "$" || string.IsNullOrEmpty(po.DocCurrency)).ToList();
        var zigPOs = activePOs.Where(po => po.DocCurrency == "ZIG" || po.DocCurrency == "ZiG").ToList();

        // By supplier
        var bySupplier = activePOs
            .GroupBy(po => new { po.CardCode, po.CardName })
            .Select(g => new PurchaseOrderBySupplierDto
            {
                CardCode = g.Key.CardCode ?? "Unknown",
                CardName = g.Key.CardName ?? g.Key.CardCode ?? "Unknown",
                OrderCount = g.Count(),
                TotalValueUSD = g.Where(po => po.DocCurrency == "USD" || po.DocCurrency == "$" || string.IsNullOrEmpty(po.DocCurrency)).Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0),
                TotalValueZIG = g.Where(po => po.DocCurrency == "ZIG" || po.DocCurrency == "ZiG").Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0),
                OpenOrders = g.Count(po => po.DocumentStatus == "bost_Open"),
                PendingValueUSD = g.Where(po => po.DocumentStatus == "bost_Open" && (po.DocCurrency == "USD" || po.DocCurrency == "$" || string.IsNullOrEmpty(po.DocCurrency))).Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0)
            })
            .OrderByDescending(s => s.TotalValueUSD + s.TotalValueZIG)
            .ToList();

        // Daily breakdown
        var dailyBreakdown = activePOs
            .GroupBy(po => ParseSapDate(po.DocDate).Date)
            .Where(g => g.Key != DateTime.MinValue.Date)
            .Select(g => new DailyPurchaseOrderDto
            {
                Date = g.Key,
                Count = g.Count(),
                TotalValueUSD = g.Where(po => po.DocCurrency == "USD" || po.DocCurrency == "$" || string.IsNullOrEmpty(po.DocCurrency)).Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0),
                TotalValueZIG = g.Where(po => po.DocCurrency == "ZIG" || po.DocCurrency == "ZiG").Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0)
            })
            .OrderBy(d => d.Date)
            .ToList();

        // Top purchased products
        var topProducts = activePOs
            .Where(po => po.DocumentLines != null)
            .SelectMany(po => po.DocumentLines!.Select(l => new { Line = l, po.DocCurrency, LineTotal = SapDocumentAmounts.LineTotal(po, l) }))
            .GroupBy(x => new { x.Line.ItemCode, x.Line.ItemDescription })
            .Select((g, index) => new TopPurchasedProductDto
            {
                Rank = index + 1,
                ItemCode = g.Key.ItemCode ?? "Unknown",
                ItemName = g.Key.ItemDescription ?? g.Key.ItemCode ?? "Unknown",
                TotalQuantityOrdered = g.Sum(x => x.Line.Quantity ?? 0),
                TotalCostUSD = g.Where(x => x.DocCurrency == "USD" || x.DocCurrency == "$" || string.IsNullOrEmpty(x.DocCurrency)).Sum(x => x.LineTotal ?? 0),
                TotalCostZIG = g.Where(x => x.DocCurrency == "ZIG" || x.DocCurrency == "ZiG").Sum(x => x.LineTotal ?? 0),
                TimesOrdered = g.Count()
            })
            .OrderByDescending(p => p.TotalCostUSD + p.TotalCostZIG)
            .Take(20)
            .ToList();

        // Re-rank after ordering
        for (int i = 0; i < topProducts.Count; i++) topProducts[i].Rank = i + 1;

        return new PurchaseOrderSummaryReportDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            TotalPurchaseOrders = activePOs.Count,
            OpenOrders = openPOs.Count,
            ClosedOrders = closedPOs.Count,
            CancelledOrders = cancelledPOs.Count,
            TotalOrderValueUSD = usdPOs.Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0),
            TotalOrderValueZIG = zigPOs.Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0),
            TotalPendingValueUSD = openPOs.Where(po => po.DocCurrency == "USD" || po.DocCurrency == "$" || string.IsNullOrEmpty(po.DocCurrency)).Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0),
            TotalPendingValueZIG = openPOs.Where(po => po.DocCurrency == "ZIG" || po.DocCurrency == "ZiG").Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0),
            AverageOrderValueUSD = usdPOs.Count > 0 ? Math.Round(usdPOs.Average(po => SapDocumentAmounts.DocTotal(po) ?? 0), 2) : 0,
            UniqueSuppliers = activePOs.Select(po => po.CardCode).Distinct().Count(),
            BySupplier = bySupplier,
            DailyBreakdown = dailyBreakdown,
            TopProducts = topProducts
        };
    }

    /// <summary>
    /// Get receivables aging report from SAP invoices
    /// </summary>
    public async Task<ReceivablesAgingReportDto> GetReceivablesAgingAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating receivables aging report from SAP aggregates");

        var fromDate = DateTime.UtcNow.AddDays(-365);
        var toDate = DateTime.UtcNow;
        var asOfDate = DateTime.UtcNow.Date;
        var rows = await GetCachedReceivablesAgingRowsAsync(fromDate, toDate, cancellationToken);
        var totalUSD = 0m;
        var totalZIG = 0m;
        var current = new AgingBucketDto { Label = "0-30 Days" };
        var days31 = new AgingBucketDto { Label = "31-60 Days" };
        var days61 = new AgingBucketDto { Label = "61-90 Days" };
        var over90 = new AgingBucketDto { Label = "90+ Days" };
        var customerAging = new Dictionary<string, CustomerAgingDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var currency = GetRowString(row, "DocCur");
            var isUSD = IsUsdCurrency(currency);
            var isZIG = IsZigCurrency(currency);
            // The subtraction the statement is not allowed to do, and the sub-cent threshold its
            // open-item filter can no longer express.
            var amount = GetRowDecimal(row, "DocTotal") - GetRowDecimal(row, "PaidToDate");
            if (amount <= 0.01m)
            {
                continue;
            }

            var count = GetRowInt(row, "InvoiceCount");
            var bucket = ClassifyAging(GetRowDate(row, "DocDate").Date, asOfDate);
            var cardCode = GetRowStringOrDefault(row, "CardCode");
            var cardName = GetRowStringOrDefault(row, "CardName", cardCode);

            var bucketDto = bucket switch
            {
                AgingBucket.Days31To60 => days31,
                AgingBucket.Days61To90 => days61,
                AgingBucket.Over90 => over90,
                _ => current
            };

            bucketDto.InvoiceCount += count;
            if (isUSD)
            {
                bucketDto.AmountUSD += amount;
                totalUSD += amount;
            }
            else if (isZIG)
            {
                bucketDto.AmountZIG += amount;
                totalZIG += amount;
            }

            if (!customerAging.TryGetValue(cardCode, out var customer))
            {
                customer = new CustomerAgingDto
                {
                    CardCode = cardCode,
                    CardName = cardName
                };
                customerAging[cardCode] = customer;
            }

            if (isUSD)
            {
                if (bucket == AgingBucket.Days31To60) customer.Days31To60USD += amount;
                else if (bucket == AgingBucket.Days61To90) customer.Days61To90USD += amount;
                else if (bucket == AgingBucket.Over90) customer.Over90DaysUSD += amount;
                else customer.CurrentUSD += amount;

                customer.TotalOutstandingUSD += amount;
            }
            else if (isZIG)
            {
                customer.TotalOutstandingZIG += amount;
            }

            customer.TotalInvoices += count;
        }

        var totalAll = totalUSD + totalZIG;
        foreach (var bucket in new[] { current, days31, days61, over90 })
        {
            bucket.PercentOfTotal = totalAll > 0 ? Math.Round((bucket.AmountUSD + bucket.AmountZIG) / totalAll * 100, 1) : 0;
        }

        var customerAgingList = customerAging.Values
            .OrderByDescending(c => c.TotalOutstandingUSD + c.TotalOutstandingZIG)
            .ToList();

        return new ReceivablesAgingReportDto
        {
            ReportDate = DateTime.UtcNow,
            TotalCustomers = customerAgingList.Count,
            TotalOutstandingUSD = totalUSD,
            TotalOutstandingZIG = totalZIG,
            Current = current,
            Days31To60 = days31,
            Days61To90 = days61,
            Over90Days = over90,
            CustomerAging = customerAgingList
        };
    }

    /// <summary>
    /// Get profit overview from SAP: revenue, credit notes, payments, purchase costs
    /// </summary>
    public async Task<ProfitOverviewReportDto> GetProfitOverviewAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Generating profit overview from SAP: {FromDate} to {ToDate}", fromDate, toDate);

        var salesSummary = await GetSalesSummaryAsync(fromDate, toDate, cancellationToken);

        // Gross profit is SAP's booked gross profit: each invoice line's value before VAT less the
        // stock cost SAP relieved when it left, less the same on the credit notes. It used to be the
        // takings less VAT less the period's purchase orders, which is cash spent on stock, not the
        // cost of what was sold. Both halves are in USD, the company currency, on every document.
        var invoiceProfitTask = GetCachedInvoiceGrossProfitByDayRowsAsync(fromDate, toDate, cancellationToken);
        var creditProfitTask = GetCachedCreditNoteGrossProfitByDayRowsAsync(fromDate, toDate, cancellationToken);
        await Task.WhenAll(invoiceProfitTask, creditProfitTask);
        var invoiceProfitRows = await invoiceProfitTask;
        var creditProfitRows = await creditProfitTask;

        var payments = await GetCachedIncomingPaymentsByDateRangeAsync(fromDate, toDate, cancellationToken);

        var creditNotes = await GetCachedCreditNotesByDateRangeAsync(fromDate, toDate, cancellationToken);
        creditNotes = creditNotes.Where(cn => cn.Cancelled != "tYES").ToList();

        List<SAPPurchaseOrder> purchaseOrders;
        try
        {
            purchaseOrders = await GetCachedPurchaseOrdersByDateRangeAsync(fromDate, toDate, cancellationToken);
            purchaseOrders = purchaseOrders.Where(po => po.Cancelled != "tYES").ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fetch purchase orders for profit overview");
            purchaseOrders = new List<SAPPurchaseOrder>();
        }

        // Revenue
        var revenueUSD = salesSummary.TotalSalesUSD;
        var revenueZIG = salesSummary.TotalSalesZIG;
        var vatUSD = salesSummary.TotalVatUSD;
        var vatZIG = salesSummary.TotalVatZIG;

        // Credit notes
        var cnUSD = creditNotes.Where(cn => cn.DocCurrency == "USD" || cn.DocCurrency == "$" || string.IsNullOrEmpty(cn.DocCurrency)).Sum(cn => cn.DocTotal);
        var cnZIG = creditNotes.Where(cn => cn.DocCurrency == "ZIG" || cn.DocCurrency == "ZiG").Sum(cn => cn.DocTotal);

        // Payments collected
        static decimal GetPaymentTotal(IncomingPayment p) => p.CashSum + p.CheckSum + p.TransferSum + p.CreditSum;
        var collectedUSD = payments.Where(p => p.DocCurrency == "USD" || p.DocCurrency == "$" || string.IsNullOrEmpty(p.DocCurrency)).Sum(p => GetPaymentTotal(p));
        var collectedZIG = payments.Where(p => p.DocCurrency == "ZIG" || p.DocCurrency == "ZiG").Sum(p => GetPaymentTotal(p));

        // Purchase costs
        var purchaseCostUSD = purchaseOrders.Where(po => po.DocCurrency == "USD" || po.DocCurrency == "$" || string.IsNullOrEmpty(po.DocCurrency)).Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0);
        var purchaseCostZIG = purchaseOrders.Where(po => po.DocCurrency == "ZIG" || po.DocCurrency == "ZiG").Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0);

        var netRevenueUSD = revenueUSD - cnUSD;
        var netRevenueZIG = revenueZIG - cnZIG;

        static (decimal Revenue, decimal GrossProfit) Sum(IEnumerable<Dictionary<string, object?>> rows) =>
            rows.Aggregate((Revenue: 0m, GrossProfit: 0m), (total, row) =>
                (total.Revenue + GetRowDecimal(row, "Revenue"), total.GrossProfit + GetRowDecimal(row, "GrossProfit")));

        var invoiced = Sum(invoiceProfitRows);
        var credited = Sum(creditProfitRows);
        var netSalesBeforeVatUSD = invoiced.Revenue - credited.Revenue;
        var grossProfitUSD = invoiced.GrossProfit - credited.GrossProfit;
        var grossMargin = MarginPercent(grossProfitUSD, netSalesBeforeVatUSD) ?? 0;
        var collectionRate = revenueUSD > 0 ? Math.Round(collectedUSD / revenueUSD * 100, 1) : 0;

        // Monthly breakdown
        var months = Enumerable.Range(0, (int)Math.Ceiling((toDate - fromDate).TotalDays / 30.0) + 1)
            .Select(i => fromDate.AddMonths(i))
            .Select(d => new { Year = d.Year, Month = d.Month })
            .Distinct()
            .ToList();

        var monthlyBreakdown = months.Select(m =>
        {
            var mPayments = payments.Where(p => { var d = ParseSapDate(p.DocDate); return d.Year == m.Year && d.Month == m.Month; }).ToList();
            var mCreditNotes = creditNotes.Where(cn => { var d = ParseSapDate(cn.DocDate); return d.Year == m.Year && d.Month == m.Month; }).ToList();
            var mPurchases = purchaseOrders.Where(po => { var d = ParseSapDate(po.DocDate); return d.Year == m.Year && d.Month == m.Month; }).ToList();

            var mSales = salesSummary.DailySales.Where(d => d.Date.Year == m.Year && d.Date.Month == m.Month).ToList();
            var mRevenueUSD = mSales.Sum(d => d.TotalSalesUSD);
            var mRevenueZIG = mSales.Sum(d => d.TotalSalesZIG);
            var mCnUSD = mCreditNotes.Where(cn => cn.DocCurrency == "USD" || cn.DocCurrency == "$" || string.IsNullOrEmpty(cn.DocCurrency)).Sum(cn => cn.DocTotal);
            var mCollectedUSD = mPayments.Where(p => p.DocCurrency == "USD" || p.DocCurrency == "$" || string.IsNullOrEmpty(p.DocCurrency)).Sum(p => GetPaymentTotal(p));
            var mPurchaseCostUSD = mPurchases.Where(po => po.DocCurrency == "USD" || po.DocCurrency == "$" || string.IsNullOrEmpty(po.DocCurrency)).Sum(po => SapDocumentAmounts.DocTotal(po) ?? 0);
            var mInvoiced = Sum(invoiceProfitRows.Where(row => { var d = GetRowDate(row, "DocDate"); return d.Year == m.Year && d.Month == m.Month; }));
            var mCredited = Sum(creditProfitRows.Where(row => { var d = GetRowDate(row, "DocDate"); return d.Year == m.Year && d.Month == m.Month; }));
            var mNetBeforeVat = mInvoiced.Revenue - mCredited.Revenue;
            var mProfit = mInvoiced.GrossProfit - mCredited.GrossProfit;

            return new MonthlyProfitDto
            {
                Month = new DateTime(m.Year, m.Month, 1).ToString("MMM yyyy"),
                RevenueUSD = mRevenueUSD,
                RevenueZIG = mRevenueZIG,
                CreditNotesUSD = mCnUSD,
                CollectedUSD = mCollectedUSD,
                PurchaseCostUSD = mPurchaseCostUSD,
                GrossProfitUSD = mProfit,
                NetSalesBeforeVatUSD = mNetBeforeVat,
                GrossMarginPercent = MarginPercent(mProfit, mNetBeforeVat),
                InvoiceCount = mSales.Sum(d => d.InvoiceCount),
                PaymentCount = mPayments.Count
            };
        }).ToList();

        return new ProfitOverviewReportDto
        {
            FromDate = fromDate,
            ToDate = toDate,
            TotalRevenueUSD = revenueUSD,
            TotalRevenueZIG = revenueZIG,
            TotalCreditNotesUSD = cnUSD,
            TotalCreditNotesZIG = cnZIG,
            NetRevenueUSD = netRevenueUSD,
            NetRevenueZIG = netRevenueZIG,
            TotalCollectedUSD = collectedUSD,
            TotalCollectedZIG = collectedZIG,
            CollectionRatePercent = collectionRate,
            OutstandingReceivablesUSD = netRevenueUSD - collectedUSD,
            OutstandingReceivablesZIG = netRevenueZIG - collectedZIG,
            TotalVatUSD = vatUSD,
            TotalVatZIG = vatZIG,
            TotalPurchaseCostUSD = purchaseCostUSD,
            TotalPurchaseCostZIG = purchaseCostZIG,
            GrossProfitUSD = grossProfitUSD,
            // SAP books every document's gross profit in USD, so there is no separate ZiG profit.
            GrossProfitZIG = 0,
            GrossMarginPercent = grossMargin,
            NetSalesBeforeVatUSD = netSalesBeforeVatUSD,
            CostOfSalesUSD = netSalesBeforeVatUSD - grossProfitUSD,
            TotalInvoices = salesSummary.TotalInvoices,
            TotalCreditNoteCount = creditNotes.Count,
            TotalPayments = payments.Count,
            UniqueCustomers = salesSummary.UniqueCustomers,
            MonthlyBreakdown = monthlyBreakdown
        };
    }
}
