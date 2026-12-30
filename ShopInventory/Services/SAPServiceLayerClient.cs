using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using ShopInventory.Common;
using ShopInventory.Common.Caching;
using ShopInventory.Common.Pricing;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Sap;
using ShopInventory.Common.Security;
using ShopInventory.Common.Validation;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Features.InventoryTransfers;
using ShopInventory.Models;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Services;

public partial class SAPServiceLayerClient : ISAPServiceLayerClient
{
    private readonly HttpClient _httpClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SAPSettings _settings;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly ILogger<SAPServiceLayerClient> _logger;
    private readonly IMemoryCache _memoryCache;
    private readonly CacheSyncStateRecorder _cacheSyncStateRecorder;
    private readonly ISapItemUomMappingStore _itemUomMappingStore;

    /// <summary>Which UDFs carry the mobile invoice number and the sale's own reference.</summary>
    private readonly Configuration.FiscalisationUdfSettings _fiscalisationUdf;
    private readonly TimeProvider _timeProvider;
    private readonly WebhookEventPublisher? _webhookEventPublisher;

    // Session state is static so all transient instances share a single SAP session
    // instead of each injected instance creating its own login.
    private static string? _sessionId;

    /// <summary>UTC ticks after which the session is treated as lapsed. See <see cref="MarkSessionUsed"/>.</summary>
    private static long _sessionExpiryTicks;

    /// <summary>How long SAP keeps an idle session, as its login reply states. Service Layer's default is 30 minutes.</summary>
    private static TimeSpan _sessionTimeout = TimeSpan.FromMinutes(30);

    /// <summary>How long before SAP would drop an idle session this client stops trusting it.</summary>
    private static readonly TimeSpan SessionExpiryMargin = TimeSpan.FromMinutes(5);

    private static readonly SemaphoreSlim _loginLock = new(1, 1);

    private const string WarehouseCacheKey = "SAP_Warehouses";
    private const string BusinessPartnersCacheKey = "SAP_BusinessPartners";
    private const string GLAccountsCacheKey = "SAP_GLAccounts";
    private const string PriceListsCacheKey = "SAP_PriceLists";
    private const string WarehouseItemCodesCacheKeyPrefix = "SAP_WarehouseItemCodes_";
    private const string WarehouseBatchSnapshotCacheKeyPrefix = "SAP_WarehouseBatchSnapshot_";
    private const string VanSalesApprovedItemCodesCacheKey = "SAP_VanSalesApprovedItemCodes";
    private const string SalesOrderLineSapUomCacheKeyPrefix = "SAP_SalesOrderLineUoM_";
    private const string CostCentresCacheKey = "SAP_CostCentres";
    private const string CurrenciesCacheKey = "SAP_Currencies";
    private const string PaymentTermsCacheKeyPrefix = "SAP_PaymentTerms_";
    // How many item codes go into one `ItemCode eq ... or ...` filter. Forty keeps the URL well
    // inside the Service Layer's limit while collapsing a typical document's lines into one call.
    private const int ItemCodeBatchSize = 40;
    private const string ItemCacheKeyPrefix = "SAP_Item_";
    private const string ItemNameCacheKeyPrefix = "SAP_ItemName_";

    // Cost centres, currencies and payment terms are configuration: they are set up once and edited
    // rarely, but were re-read from SAP on every request that touched them.
    private static readonly TimeSpan ReferenceDataCacheLifetime = TimeSpan.FromMinutes(60);

    // The item master changes more often than the above — new items, renamed descriptions — but the
    // fields bound here are stable, and this is read per item in a loop on the sales order path.
    private static readonly TimeSpan ItemCacheLifetime = TimeSpan.FromMinutes(30);

    private static readonly SemaphoreSlim _costCentreCacheLock = new(1, 1);
    private static readonly SemaphoreSlim _currencyCacheLock = new(1, 1);
    private const string SqlQueryVerifiedCacheKeyPrefix = "SAP_SqlQueryVerified_";

    // How long this process trusts its own record that SAP holds a given statement under a given
    // query code, and so may skip the existence probe in EnsureSqlQueryAsync. Bounded rather than
    // permanent only because another node running a different build is the one thing that can
    // redefine a fixed code out from under us; an hour lets a rolling deploy settle it.
    private static readonly TimeSpan SqlQueryVerificationLifetime = TimeSpan.FromHours(1);

    // How long a whole-warehouse batch read is reused by GetBatchNumbersForItemsInWarehouseAsync's
    // snapshot callers. Deliberately the same window as the warehouse item-code cache: those callers take
    // their codes from that cache, so both halves of their page — which codes the warehouse holds, and how
    // much of each — come from about the same moment. Reading one live against the other cached is what
    // lets them disagree, and a page whose codes say "in stock" while its batches say nothing is a page of
    // items that silently vanish. The paged catalogue takes its codes from the batch read itself, and so
    // keeps it longer: see SAPServiceLayerClient.WarehouseBatchSnapshot.cs.
    // Internal because VanSalesAwaitingSap has to know how old the figure it is netted against can be.
    internal static readonly TimeSpan WarehouseBatchSnapshotLifetime = TimeSpan.FromMinutes(2);

    // One load at a time per whole-warehouse cache key, shared by every caller that finds the entry
    // missing. Static because this typed client is created per request, as the cache locks are.
    private static readonly SingleFlight WarehouseReadsInFlight = new();

    // One probe-and-create per SQL query code and statement at a time; see EnsureSqlQueryAsync.
    private static readonly SingleFlight SqlQueryProvisioning = new();

    // How many rows the U_OrderNumber duplicate probe pulls back. U_OrderNumber is meant to be
    // unique, so this only needs enough headroom to spot and report pre-existing duplicates.
    private const int DuplicateOrderProbePageSize = 5;

    // How many U_OrderNumber values a single batched probe carries. The whole filter travels in the
    // URL, so this is bounded by URL length rather than by anything SAP-side.
    private const int OrderNumberProbeChunkSize = 25;

    // Same reasoning for a set of card codes ORed into one filter.
    private const int CustomerFilterChunkSize = 25;

    // Item UoM mappings come from the item master and posted document history, both of which change
    // rarely. Caching them keeps a large multi-line approval from re-scanning OINV/INV1 every time.
    private static readonly TimeSpan SalesOrderLineSapUomCacheLifetime = TimeSpan.FromHours(6);
    private static readonly SemaphoreSlim _warehouseCacheLock = new(1, 1);
    private static readonly SemaphoreSlim _businessPartnerCacheLock = new(1, 1);
    private static readonly SemaphoreSlim _glAccountsCacheLock = new(1, 1);
    private static readonly SemaphoreSlim _priceListCacheLock = new(1, 1);
    // Survives memory-cache expiry so a SAP outage degrades the catalog sync instead of failing it.
    // Static for the same reason session state is: every injected instance is transient. All access
    // is inside _priceListCacheLock.
    private static List<PriceListDto>? _lastKnownGoodPriceLists;
    private static DateTime _lastKnownGoodPriceListsAtUtc;

    private static readonly AsyncLocal<Dictionary<int, List<ItemPriceByListDto>>?> _priceListResolutionCache = new();
    private static readonly AsyncLocal<List<PriceListDto>?> _priceListDefinitionsResolutionCache = new();
    private static readonly AsyncLocal<PriceListItemsApiSnapshot?> _priceListItemsApiSnapshot = new();

    // Regex for validating SAP identifiers (item codes, warehouse codes, card codes, etc.)
    // Allows alphanumeric, dashes, underscores, dots, spaces, forward slashes
    [GeneratedRegex(@"^[a-zA-Z0-9\-_\./\s]+$")]
    private static partial Regex SafeSapIdentifierRegex();

    /// <summary>
    /// Sanitizes a value for safe use in SAP SQL queries by escaping single quotes
    /// and validating against allowed characters.
    /// </summary>
    private static string SanitizeSqlValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Value cannot be null or empty.", nameof(value));

        // Reject values with suspicious SQL characters
        if (value.Contains(";") || value.Contains("--") || value.Contains("/*") || value.Contains("*/"))
            throw new ArgumentException($"Value contains disallowed characters: {value}", nameof(value));

        // Escape single quotes for SQL
        return value.Replace("'", "''");
    }

    /// <summary>
    /// Sanitizes a value for safe use in OData filter expressions.
    /// </summary>
    private static string SanitizeODataValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Value cannot be null or empty.", nameof(value));

        // Reject values with OData injection characters
        if (value.Contains("'") || value.Contains(";") || value.Contains("--") || value.Contains("/*"))
            throw new ArgumentException($"Value contains disallowed characters: {value}", nameof(value));

        return value;
    }

    /// <summary>
    /// Escapes a value for use inside an OData string literal, by doubling single quotes.
    /// </summary>
    /// <remarks>
    /// Use this only for free text a person typed; use <see cref="SanitizeODataValue"/> for
    /// identifiers. The difference matters: rejecting a quote is right for a card code or item code,
    /// which never legitimately contains one, but wrong for a search box, where refusing to look up
    /// "O'Brien" is a bug rather than a defence. Doubling is the whole of OData literal escaping —
    /// there is no comment syntax inside a literal for <c>--</c> or <c>/*</c> to open. Callers must
    /// still URL-encode the finished expression.
    /// </remarks>
    private static string EscapeODataStringLiteral(string value) =>
        (value ?? string.Empty).Replace("'", "''", StringComparison.Ordinal);

    public SAPServiceLayerClient(
        HttpClient httpClient,
        IHttpClientFactory httpClientFactory,
        IOptions<SAPSettings> settings,
        IHostEnvironment hostEnvironment,
        ILogger<SAPServiceLayerClient> logger,
        IMemoryCache memoryCache,
        CacheSyncStateRecorder cacheSyncStateRecorder,
        ISapItemUomMappingStore itemUomMappingStore,
        // Optional so the many tests that build this client directly are unaffected, and because the
        // default is dormant: with no UDF named, nothing is written and behaviour is exactly as before.
        IOptions<FiscalisationSettings>? fiscalisationSettings = null,
        // Runs the per-call SAP budgets, so a test can expire one without waiting it out.
        TimeProvider? timeProvider = null,
        // Optional for the same reason as the two above: some twenty tests build this client directly.
        // Null publishes nothing, which is what every one of those tests expects.
        WebhookEventPublisher? webhookEventPublisher = null)
    {
        _httpClient = httpClient;
        _httpClientFactory = httpClientFactory;
        _settings = settings.Value;
        _hostEnvironment = hostEnvironment;
        _logger = logger;
        _memoryCache = memoryCache;
        _cacheSyncStateRecorder = cacheSyncStateRecorder;
        _itemUomMappingStore = itemUomMappingStore;
        _fiscalisationUdf = fiscalisationSettings?.Value.Udf ?? new Configuration.FiscalisationUdfSettings
        {
            InvoiceNumberField = string.Empty
        };
        _timeProvider = timeProvider ?? TimeProvider.System;
        _webhookEventPublisher = webhookEventPublisher;
    }

    /// <summary>
    /// Adds the mobile invoice-number UDF to a serialised document, when one is configured.
    /// </summary>
    /// <remarks>
    /// Grafted onto the JSON rather than declared on the payload type because the field is named in
    /// configuration and differs between companies. A UDF that does not exist in the target company makes
    /// the Service Layer reject the entire document, so an unconfigured name must add nothing at all —
    /// not an empty string, not a null property.
    /// </remarks>
    private string AddMobileInvoiceNumberUdf(string json, string? mobileInvoiceNumber)
    {
        var fieldName = _fiscalisationUdf.InvoiceNumberField?.Trim();

        if (string.IsNullOrWhiteSpace(fieldName) || string.IsNullOrWhiteSpace(mobileInvoiceNumber))
        {
            return json;
        }

        var document = System.Text.Json.Nodes.JsonNode.Parse(json)?.AsObject();

        if (document is null)
        {
            return json;
        }

        document[fieldName] = mobileInvoiceNumber.Trim();
        return document.ToJsonString();
    }

    // The sizes U_Fiscal_Code and U_Fiscal_Url are defined with in the production company (UserFieldsMD).
    private const int FiscalCodeUdfSize = 100;
    private const int FiscalUrlUdfSize = 200;

    /// <summary>
    /// Adds the fiscal verification code and QR URL UDFs to a serialised invoice, for each one configured
    /// and known — the same graft, for the same reason, as <see cref="AddMobileInvoiceNumberUdf"/>.
    /// </summary>
    /// <remarks>
    /// The code is grouped in fours, as it is printed and as the platform writes it on the documents it
    /// fiscalises itself, so a layout reads one format whichever side filled the field. A value too long
    /// for its field is left out rather than cut: SAP refuses the whole document over it, and a cut URL
    /// is a QR code that resolves nowhere.
    /// </remarks>
    private string AddFiscalReceiptUdfs(string json, string? verificationCode, string? qrUrl)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        AddFiscalReceiptUdf(
            fields,
            _fiscalisationUdf.FiscalCodeField,
            string.IsNullOrWhiteSpace(verificationCode) ? null : FiscalReceiptQrComposer.FormatVerificationCode(verificationCode),
            FiscalCodeUdfSize);
        AddFiscalReceiptUdf(fields, _fiscalisationUdf.FiscalUrlField, qrUrl?.Trim(), FiscalUrlUdfSize);

        if (fields.Count == 0)
        {
            return json;
        }

        var document = System.Text.Json.Nodes.JsonNode.Parse(json)?.AsObject();

        if (document is null)
        {
            return json;
        }

        foreach (var (fieldName, value) in fields)
        {
            document[fieldName] = value;
        }

        return document.ToJsonString();
    }

    private void AddFiscalReceiptUdf(Dictionary<string, string> fields, string? fieldName, string? value, int size)
    {
        fieldName = fieldName?.Trim();

        if (string.IsNullOrEmpty(fieldName) || string.IsNullOrEmpty(value))
        {
            return;
        }

        if (value.Length > size)
        {
            _logger.LogWarning(
                "{FieldName} was left off the invoice: its value is {Length} characters and the field holds {Size}",
                fieldName,
                value.Length,
                size);
            return;
        }

        fields[fieldName] = value;
    }

    private HttpClient GetLongRunningHttpClient()
    {
        return _httpClientFactory.CreateClient("SAPServiceLayerLongRunning");
    }

    /// <summary>
    /// Serves a whole reference-data list from memory, loading it from SAP at most once across
    /// concurrent callers.
    /// </summary>
    /// <remarks>
    /// The same double-checked shape the warehouse, business partner and G/L account caches use.
    /// Those additionally report into the sync-status UI through <c>CacheStatusKeys</c>; the lists
    /// that use this helper are not on that surface, so they do not.
    /// </remarks>
    private async Task<T> GetOrLoadReferenceDataAsync<T>(
        string cacheKey,
        SemaphoreSlim gate,
        Func<CancellationToken, Task<T>> loadAsync,
        CancellationToken cancellationToken)
        where T : class
    {
        if (_memoryCache.TryGetValue(cacheKey, out T? cached) && cached is not null)
        {
            return cached;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (_memoryCache.TryGetValue(cacheKey, out cached) && cached is not null)
            {
                return cached;
            }

            var loaded = await loadAsync(cancellationToken);
            _memoryCache.Set(cacheKey, loaded, ReferenceDataCacheLifetime);
            return loaded;
        }
        finally
        {
            gate.Release();
        }
    }

    // $select field lists, one per bound model. Without them the Service Layer returns the whole
    // entity: for a marketing document that is 328 header properties plus every nested collection —
    // tax lines, batch and serial allocations, distribution rules, freight, approval requests — when
    // the models below bind between 9 and 24 fields. Each list is exactly what its model binds,
    // checked against reference/sap-service-layer-metadata.xml; an unknown name here is not a
    // silently ignored hint, it makes SAP return 400 and breaks the endpoint.
    private const string PurchaseOrderSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocTotal,DocTotalFc,VatSum,DocCurrency,DocumentStatus,Cancelled,DiscountPercent,TotalDiscount,Address,Address2,DocumentLines";
    // No DocTotal: SAP rejects it on PurchaseRequests ("Property 'DocTotal' of 'Document' is
    // invalid") even though the shared Document type declares it. A purchase request carries no
    // document total, and SAPPurchaseRequest.DocTotal is nullable and read as `?? 0` because it was
    // never populated.
    private const string PurchaseRequestSelect = "$select=DocEntry,DocNum,DocDate,RequriedDate,Comments,Requester,RequesterName,DocumentStatus,Cancelled,DocumentLines";
    private const string PurchaseQuotationSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocTotal,DocTotalFc,VatSum,DiscountPercent,TotalDiscount,DocCurrency,DocumentStatus,Cancelled,Address,Address2,DocumentLines";
    private const string GoodsReceiptPurchaseOrderSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocTotal,DocTotalFc,VatSum,DiscountPercent,TotalDiscount,DocCurrency,DocumentStatus,Cancelled,Address,Address2,DocumentLines";
    private const string PurchaseInvoiceSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocTotal,DocTotalFc,VatSum,DiscountPercent,TotalDiscount,DocCurrency,DocumentStatus,Cancelled,Address,Address2,DocumentLines";
    // No BaseEntry or BaseType: on an A/R credit memo those live on the line, not the header, and
    // SAP rejects them here. ResolveOriginalInvoiceDocEntry already reads the header field with a
    // fallback to the lines, and the fallback was always what actually answered.
    // PaidToDate and CancelStatus are the two the customer portal needs — how much of a memo is
    // used, and whether it is a cancellation rather than a credit. Both are proven on the Invoices
    // $selects above, the same SAP Document type, so asking for them here cannot 400 the read.
    private const string CreditNoteSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,UpdateDate,CardCode,CardName,NumAtCard,Comments,DocTotal,DocTotalFc,VatSum,DocCurrency,SalesPersonCode,DocumentStatus,Cancelled,CancelStatus,PaidToDate,DiscountPercent,TotalDiscount,Address,Address2,DocumentLines";
    // The projection sweep's poll: enough to tell whether a document it holds has moved, and small
    // enough to ask for every two minutes. Only this select asks for UpdateTime, so a Service Layer
    // that refused it would fail the sweep alone and leave every credit-note list and detail read
    // as they were.
    private const string CreditNoteVersionSelect = "$select=DocEntry,UpdateDate,UpdateTime,DocumentStatus,Cancelled,DocTotal";
    private const int CreditNoteDocEntryChunkSize = 20;
    private const string QuotationSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,ContactPersonCode,Comments,DocTotal,DocTotalFc,VatSum,DocCurrency,U_OrderNumber,SalesPersonCode,DocumentStatus,Cancelled,DiscountPercent,TotalDiscount,Address,Address2,ShipToCode,PayToCode,DocumentLines";
    // The quotation list shows header fields only, so it asks for no DocumentLines. On a company with
    // ~1,500 quotations the nested lines were the bulk of the payload and none of it was rendered;
    // the line items in the detail drawer are fetched per document by GetQuotationByDocEntryAsync.
    private const string QuotationListSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,ContactPersonCode,Comments,DocTotal,DocTotalFc,VatSum,DocCurrency,U_OrderNumber,SalesPersonCode,DocumentStatus,Cancelled,DiscountPercent,TotalDiscount,Address,Address2,ShipToCode,PayToCode";
    private const string StockTransferSelect = "$select=DocEntry,DocNum,DocDate,DueDate,FromWarehouse,ToWarehouse,Comments,JournalMemo,StockTransferLines";
    private const string InventoryTransferRequestSelect = "$select=DocEntry,DocNum,DocDate,DueDate,FromWarehouse,ToWarehouse,Comments,JournalMemo,DocumentStatus,StockTransferLines";
    // For lists that show only the header, as QuotationListSelect does: the depot and stock dashboards
    // read a hundred open requests to show their numbers, warehouses and ages, or just to count them,
    // and SAP built every one with its lines first, about 3.4 s a page in December 2026.
    private const string InventoryTransferRequestHeaderSelect = "$select=DocEntry,DocNum,DocDate,DueDate,FromWarehouse,ToWarehouse,Comments,JournalMemo,DocumentStatus";
    // PaymentChecks and PaymentCreditCards are not optional detail here: SAP keeps no header total
    // on a payment, so those rows are the only record of what was paid by cheque or card, and
    // IncomingPayment.DocTotal is computed from them. Dropping them to save payload would silently
    // understate every non-cash payment.
    private const string IncomingPaymentSelect = "$select=DocEntry,DocNum,DocDate,DueDate,CardCode,CardName,DocCurrency,CashSum,CashSumFC,TransferSum,Remarks,JournalRemarks,TransferReference,TransferDate,TransferAccount,CashAccount,CounterReference,Cancelled,PaymentInvoices,PaymentChecks,PaymentCreditCards";
    private const string ItemSelect = "$select=ItemCode,ItemName,ItemType,ItemsGroupCode,BarCode,ManageBatchNumbers,ManageSerialNumbers,UoMGroupEntry,InventoryUoMEntry,QuantityOnStock,QuantityOrderedFromVendors,QuantityOrderedByCustomers,InventoryUOM,SalesUnit,PurchaseUnit,DefaultWarehouse,U_ItemGroup";

    /// <summary>Rows per request when walking a document list.</summary>
    private const int DocumentListPageSize = 500;

    /// <summary>
    /// Ceiling on how many rows a "by customer" / "by supplier" list will return.
    /// </summary>
    /// <remarks>
    /// These lists have no date bound, so an old trading partner can have an unbounded history. A
    /// cap keeps one request from walking it all; hitting it is logged as a warning rather than
    /// passed over, because that is the point at which the caller needs a date filter.
    /// </remarks>
    private const int DocumentListMaxResults = 2000;

    /// <summary>
    /// Passed as <c>maxResults</c> for a list whose filter already bounds it — a date range, say —
    /// where the ceiling would truncate a legitimate answer instead of catching an unbounded one.
    /// </summary>
    private const int NoDocumentListCeiling = int.MaxValue;

    /// <summary>
    /// Reads every page of a document list, newest first, up to <paramref name="maxResults"/>.
    /// </summary>
    /// <remarks>
    /// The methods that use this used to issue a single request with no <c>$top</c>, no
    /// <c>Prefer: odata.maxpagesize</c> and no paging loop, so they returned whatever the Service
    /// Layer's default page happened to be — around 20 rows — while their names and return types
    /// promised the lot. That is a silent wrong answer, not a slow one: a supplier with 60 purchase
    /// orders showed 20, with nothing to indicate the rest existed.
    ///
    /// <paramref name="orderByClause"/> exists for the entity sets that are not documents and so have
    /// no <c>DocEntry</c> to order by — the approval requests order by <c>Code</c>.
    /// </remarks>
    private async Task<List<T>> ReadDocumentPagesAsync<T>(
        string entitySet,
        string? filterExpression,
        string selectClause,
        string operationDescription,
        CancellationToken cancellationToken,
        int maxResults = DocumentListMaxResults,
        string orderByClause = "DocEntry desc")
    {
        var all = new List<T>();
        var skip = 0;

        while (all.Count < maxResults)
        {
            var pageSize = Math.Min(DocumentListPageSize, maxResults - all.Count);
            var filterClause = string.IsNullOrWhiteSpace(filterExpression)
                ? string.Empty
                : $"$filter={Uri.EscapeDataString(filterExpression)}&";
            var selectPart = string.IsNullOrWhiteSpace(selectClause) ? string.Empty : $"{selectClause}&";
            var url = $"{entitySet}?{filterClause}{selectPart}$orderby={orderByClause}&$top={pageSize}&$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return request;
            }

            var currentSession = _sessionId;
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"{operationDescription} at skip {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();
                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"{operationDescription} at skip {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError(
                    "Failed to {Operation}: {StatusCode} - {Error}",
                    operationDescription,
                    response.StatusCode,
                    errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to {operationDescription}: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var page = JsonSerializer.Deserialize<SAPResponse<T>>(content)?.Value ?? [];

            all.AddRange(page);

            if (page.Count < pageSize)
            {
                return all;
            }

            skip += page.Count;
        }

        _logger.LogWarning(
            "Reached the {MaxResults}-row ceiling while reading {Operation}; the result is truncated and the caller should narrow it by date",
            maxResults,
            operationDescription);

        return all;
    }

    public IDisposable BeginPriceListResolutionScope()
    {
        var previousCache = _priceListResolutionCache.Value;
        var previousDefinitions = _priceListDefinitionsResolutionCache.Value;
        var previousItemsApiSnapshot = _priceListItemsApiSnapshot.Value;
        _priceListResolutionCache.Value = new Dictionary<int, List<ItemPriceByListDto>>();
        _priceListDefinitionsResolutionCache.Value = [];
        _priceListItemsApiSnapshot.Value = new PriceListItemsApiSnapshot();

        return new PriceListResolutionScope(
            previousCache,
            previousDefinitions,
            previousItemsApiSnapshot);
    }

    private sealed class PriceListResolutionScope(
        Dictionary<int, List<ItemPriceByListDto>>? previousCache,
        List<PriceListDto>? previousDefinitions,
        PriceListItemsApiSnapshot? previousItemsApiSnapshot) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _priceListResolutionCache.Value = previousCache;
            _priceListDefinitionsResolutionCache.Value = previousDefinitions;
            _priceListItemsApiSnapshot.Value = previousItemsApiSnapshot;
        }
    }

    private sealed class PriceListItemsApiSnapshot
    {
        public List<string> Pages { get; } = [];
        public bool IsComplete { get; set; }
        public bool SqlUnavailable { get; set; }

        /// <summary>
        /// SQL failures since the last one that worked, used to decide when the SQL path has stopped
        /// being worth trying for the rest of this sync.
        /// </summary>
        public int ConsecutiveSqlFailures { get; set; }
    }

    /// <summary>
    /// How many price lists in a row have to fail on the SQL path before the rest of the sync gives
    /// up on it and reads everything through the shared Items API snapshot.
    /// </summary>
    /// <remarks>
    /// Latching on the first failure is too eager for a Service Layer with this one's latency
    /// distribution. On 2026-08-02 lists 1-34 each resolved through SQL in about 0.2s, then list 37
    /// timed out once — and that single timeout pushed the remaining 76 lists onto the Items API
    /// path, which costs a full item scan up front and about 1.2s per list after it. Giving up still
    /// has to be possible, or a genuinely sick endpoint would burn the per-list budget 116 times
    /// over, so this trades one extra timeout's worth of latency for not discarding a working path
    /// on a single blip.
    /// </remarks>
    private const int PriceListSqlFailuresBeforeFallback = 3;

    private async Task<HttpResponseMessage> SendSapRequestWithTransientRetryAsync(
        HttpClient client,
        Func<HttpRequestMessage> requestFactory,
        HttpCompletionOption completionOption,
        string operation,
        CancellationToken cancellationToken,
        int maxRetries = 3)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = requestFactory();
                var response = await client.SendAsync(request, completionOption, cancellationToken);
                // A 502 or 504 the load balancer gave after a long wait is not a blip: the Service Layer
                // process behind it is still working on the read, and for good. Sending it again here
                // is the next process stuck beside it.
                if (!SapFailureClassifier.IsTransientStatusCode(response.StatusCode)
                    || attempt >= maxRetries
                    || SapRequestMarks.IsPresumedStuck(request))
                {
                    return response;
                }

                _logger.LogWarning(
                    "Transient SAP response {StatusCode} during {Operation} attempt {Attempt}/{MaxRetries}; retrying...",
                    response.StatusCode,
                    operation,
                    attempt,
                    maxRetries);

                response.Dispose();
            }
            // A read the pipeline refused to send — held, or its read family full — is not retried:
            // what stopped it lasts minutes, and an attempt sent anyway would be the next stuck Service
            // Layer process it exists to prevent.
            catch (Exception ex) when (
                attempt < maxRetries
                && ex is not SapReadNotSentException
                && !SapStalledRead.IsPresumedStuck(ex)
                && !IsClientTimeout(ex, cancellationToken)
                && SapFailureClassifier.IsTransient(ex, cancellationToken)
                && !BreakerOutlastsRemainingRetries(ex, attempt, maxRetries))
            {
                // One line, not the exception: an attempt that is about to be retried is not yet a
                // failure, and the stack under a reset connection or an aborted read is HttpClient's
                // own and identical every time. During one SAP outage these ran to sixty lines each,
                // several times a minute. If the last attempt fails too, the exception reaches the
                // caller intact and gets logged there, once, with everything attached.
                _logger.LogWarning(
                    "Transient SAP error during {Operation} attempt {Attempt}/{MaxRetries}: {ErrorType}: {ErrorMessage}; retrying...",
                    operation,
                    attempt,
                    maxRetries,
                    ex.GetType().Name,
                    ex.GetBaseException().Message);
            }

            await Task.Delay(TransientRetryDelay(attempt), cancellationToken);
        }
    }

    private static TimeSpan TransientRetryDelay(int attempt) => TimeSpan.FromSeconds(attempt * 2);

    /// <summary>
    /// True when HttpClient's own timeout ended the request, rather than the caller giving up.
    /// </summary>
    /// <remarks>
    /// SAP took the request and held it for the whole client timeout (five minutes in production), so a
    /// resend is another full wait in the same concurrency slot, not a blip retried. Retrying these held
    /// one slot for up to fifteen minutes, and the callers that never cancel are jobs and hosted services
    /// running in the four background slots. A caller that wants another attempt at a slow read should
    /// give it a budget of its own, as the stock and price-list reads do.
    /// </remarks>
    private static bool IsClientTimeout(Exception exception, CancellationToken cancellationToken) =>
        exception is TaskCanceledException { InnerException: TimeoutException }
        && !cancellationToken.IsCancellationRequested;

    /// <summary>
    /// True when the breaker will still be open after every retry this call has left, so waiting
    /// cannot get a request through and only holds the caller.
    /// </summary>
    /// <remarks>
    /// On 2026-09-16 the breaker cycled open for about 30 seconds at a time while SAP's database was
    /// unreachable, and each short-circuited call still slept 2s and 4s before giving up. The POD
    /// status check on Mobile Orders paid that 6 seconds per range, 36 requests in a row.
    /// </remarks>
    private static bool BreakerOutlastsRemainingRetries(Exception exception, int attempt, int maxRetries)
    {
        if (exception is not SapCircuitOpenException { RetryAfter: { } retryAfter })
            return false;

        var remainingWait = TimeSpan.Zero;
        for (var pending = attempt; pending < maxRetries; pending++)
            remainingWait += TransientRetryDelay(pending);

        return retryAfter > remainingWait;
    }

    private async Task<HttpResponseMessage> SendPriceListRequestWithBudgetAsync(
        HttpClient client,
        Func<HttpRequestMessage> requestFactory,
        string operation,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = Math.Clamp(_settings.PriceListSqlRequestTimeoutSeconds, 10, 300);
        var maxAttempts = Math.Clamp(_settings.PriceListSqlMaxAttempts, 1, 3);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), _timeProvider);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);

        // Unlike the stock budget, this one is deliberately not handed to the circuit breaker
        // (no SapRequestMarks.SetBreakerDeadline). It is tight on purpose and has its own way out —
        // PriceListSqlFailuresBeforeFallback moves the sync to the Items API — so its expiring means
        // "the SQL path is slow today", not "SAP is down". Counting it would let one slow catalogue
        // sync open the breaker and refuse every posting for the break duration.
        try
        {
            return await SendSapRequestWithTransientRetryAsync(
                client,
                requestFactory,
                HttpCompletionOption.ResponseHeadersRead,
                operation,
                timeoutSource.Token,
                maxAttempts);
        }
        catch (OperationCanceledException ex) when (
            !cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"SAP price-list request exceeded its {timeoutSeconds}-second performance budget.",
                ex);
        }
    }

    /// <summary>
    /// Sends a stock read under a deadline of its own, so a Service Layer that accepts the request
    /// and never answers cannot hold an SAP concurrency slot for the whole client timeout.
    /// </summary>
    /// <remarks>
    /// There are only <see cref="SAPSettings.MaxConcurrentRequests"/> slots for the process, and a
    /// stock read is on the path of every transfer submission, approval and line-level stock
    /// display. Inheriting the five-minute client timeout meant a handful of hung reads took the
    /// interactive pool with them. The failure is raised as a <see cref="TimeoutException"/>, which
    /// <c>SapFailureClassifier</c> already reads as transient, so callers fall back rather than
    /// reporting a shortage.
    ///
    /// <para>
    /// The budget running out also counts as a circuit-breaker failure: a stock read that SAP took
    /// and did not answer is the outage the breaker exists for. The deadline rides on each request
    /// and the breaker handler counts it, because only the handler knows whether the attempt it cut
    /// short had reached SAP, and only it has already counted the attempt if it failed some other
    /// way. The retries share this one budget, and it can only cut short the attempt in flight, so
    /// one expiry is one failure.
    /// </para>
    /// </remarks>
    private async Task<HttpResponseMessage> SendStockRequestWithBudgetAsync(
        Func<HttpRequestMessage> requestFactory,
        string operation,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = Math.Clamp(_settings.StockSqlRequestTimeoutSeconds, 5, 300);

        // Kept apart from the caller's token so the breaker can read it as the budget alone: a
        // caller that gives up must not look like SAP failing to answer.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), _timeProvider);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);

        HttpRequestMessage CreateRequest()
        {
            var request = requestFactory();
            SapRequestMarks.SetBreakerDeadline(request, budget.Token);
            return request;
        }

        try
        {
            return await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                operation,
                timeoutSource.Token);
        }
        catch (OperationCanceledException ex) when (
            !cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"SAP stock read exceeded its {timeoutSeconds}-second budget ({operation}).",
                ex);
        }
    }

    /// <summary>
    /// Makes sure there is a session to send the next request with, logging in only when there is none
    /// or it has lapsed.
    /// </summary>
    /// <remarks>
    /// The session used to be renewed 25 minutes after login however busy it was: the next caller
    /// logged out the session other requests were still using, then logged in again, all under the
    /// process-wide login lock. Requests in flight on the old session got 401s, and while SAP was slow
    /// every SAP caller waited behind that lock. SAP times a session out after it has been idle, not
    /// after a fixed life, so each use now pushes the expiry on (<see cref="MarkSessionUsed"/>) and a
    /// busy session is kept. A new login happens only after the session has sat idle for most of SAP's
    /// timeout, or after a 401 (<see cref="HandleAuthFailureAsync"/>). The old session is not logged
    /// out first: by then SAP has dropped it or is about to, and logging it out cost a request under
    /// the lock.
    /// </remarks>
    private async Task EnsureAuthenticatedAsync(CancellationToken cancellationToken)
    {
        if (TryUseSession())
        {
            return;
        }

        // Serialize login so concurrent requests don't each create a new SAP session
        await _loginLock.WaitAsync(cancellationToken);
        try
        {
            // Double-check after acquiring lock (another thread may have logged in)
            if (TryUseSession())
            {
                return;
            }

            await LoginAsync(cancellationToken);
        }
        finally
        {
            _loginLock.Release();
        }
    }

    /// <summary>True, and the session's expiry pushed on, when there is a session that has not lapsed.</summary>
    private bool TryUseSession()
    {
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        if (string.IsNullOrEmpty(_sessionId) || utcNow.Ticks >= Volatile.Read(ref _sessionExpiryTicks))
        {
            return false;
        }

        MarkSessionUsed(utcNow);
        return true;
    }

    /// <summary>
    /// Records a use of the session: SAP restarts its idle timer on every request, so the session is
    /// good for its timeout from now, less <see cref="SessionExpiryMargin"/>.
    /// </summary>
    private static void MarkSessionUsed(DateTime utcNow) =>
        Volatile.Write(ref _sessionExpiryTicks, (utcNow + _sessionTimeout - SessionExpiryMargin).Ticks);

    /// <summary>
    /// Safely invalidates and re-authenticates after a 401 response.
    /// Uses compare-and-swap to prevent overwriting a newer session created by another thread.
    /// </summary>
    private async Task HandleAuthFailureAsync(string? failedSessionId, CancellationToken cancellationToken)
    {
        // Only invalidate if the session is still the one that failed.
        // If another thread already re-authenticated, _sessionId will differ
        // and the CAS is a harmless no-op.
        if (failedSessionId != null)
        {
            Interlocked.CompareExchange(ref _sessionId, null, failedSessionId);
        }

        await EnsureAuthenticatedAsync(cancellationToken);
    }

    /// <summary>
    /// Awaits a step a create method takes before its document is sent, and marks a failure of it as
    /// never sent.
    /// </summary>
    /// <remarks>
    /// Logging in, logging in again after a 401, resolving the invoice series: if one of these fails,
    /// SAP has not received the document. The posting services record a post marker before calling a
    /// create method, and without the mark such a failure held the document for the grace window as
    /// though SAP might have it. See <see cref="SapFailureClassifier.DefinitelyNotCommitted"/>.
    ///
    /// <para>
    /// Only ever around a step inside the method that sends the document, and before that send. A
    /// login failure elsewhere proves nothing about a document already sent — which is why this is
    /// not simply done inside <see cref="EnsureAuthenticatedAsync"/>, which also runs for reads made
    /// after a write.
    /// </para>
    /// </remarks>
    private static async Task BeforeSendAsync(Task step)
    {
        try
        {
            await step;
        }
        catch (Exception ex) when (SapFailureClassifier.MarkNotSent(ex))
        {
            throw;
        }
    }

    /// <inheritdoc cref="BeforeSendAsync(Task)"/>
    private static async Task<T> BeforeSendAsync<T>(Task<T> step)
    {
        try
        {
            return await step;
        }
        catch (Exception ex) when (SapFailureClassifier.MarkNotSent(ex))
        {
            throw;
        }
    }

    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        var loginRequest = new LoginRequest
        {
            CompanyDB = _settings.CompanyDB,
            UserName = _settings.Username,
            Password = _settings.Password
        };

        var json = JsonSerializer.Serialize(loginRequest);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        // A budget of its own rather than the client's five minutes: every SAP caller in the process
        // waits behind the login lock while this runs, so a Service Layer that has stopped answering
        // must not hold them all for that long.
        var timeoutSeconds = Math.Clamp(_settings.LoginTimeoutSeconds, 5, 300);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), _timeProvider);
        using var loginToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);

        HttpResponseMessage response;
        string responseContent;
        try
        {
            response = await _httpClient.PostAsync("Login", content, loginToken.Token);
            responseContent = await response.Content.ReadAsStringAsync(loginToken.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException($"SAP login did not answer within {timeoutSeconds} seconds.", ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var sanitizedError = SensitiveDataSanitizer.SanitizeForLog(responseContent);
            _logger.LogError("SAP Login failed: {StatusCode} - {Error}", response.StatusCode, sanitizedError);

            // Typed by status like a read: a login creates nothing, so a 5xx — SAP's database or SLD
            // out of reach — is worth asking again, and a 4xx, the credentials refused, is not. As a
            // bare Exception its wording named neither, and a posting pass that had to log in again
            // during an outage spent an attempt for it.
            throw new SapReadFailedException(response.StatusCode, $"SAP Login failed: {response.StatusCode}");
        }

        var loginResponse = JsonSerializer.Deserialize<LoginResponse>(responseContent);

        if (loginResponse?.SessionTimeout is > 0 and var minutes)
        {
            _sessionTimeout = TimeSpan.FromMinutes(minutes);
        }

        _sessionId = loginResponse?.SessionId;
        MarkSessionUsed(_timeProvider.GetUtcNow().UtcDateTime);

        // Extract session cookie from response
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            var sessionCookie = cookies.FirstOrDefault(c => c.Contains("B1SESSION"));
            if (sessionCookie != null)
            {
                _logger.LogInformation("SAP Login successful, session established");
            }
        }
    }

    /// <summary>
    /// Explicitly logs out the current SAP session to free the server-side session slot.
    /// Called on application shutdown to prevent session accumulation.
    /// </summary>
    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_sessionId))
            return;

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "Logout");
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("SAP session logged out successfully");
        }
        catch (Exception ex) when (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            // The one caller is the shutdown hook, on a 5-second budget. A logout that does not
            // finish inside it is cancelled, which is not a fault worth a warning and a stack trace
            // on every clean restart: the session frees itself when SAP times it out regardless. The
            // whole reason for logging out early is to free the slot a little sooner.
            _logger.LogDebug(ex, "SAP logout did not finish before its deadline; the session will lapse on its own");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to logout SAP session (may have already expired)");
        }
        finally
        {
            _sessionId = null;
            Volatile.Write(ref _sessionExpiryTicks, 0);
        }
    }

    /// <summary>
    /// A warehouse's transfers, in or out, dated between <paramref name="fromDate"/> and
    /// <paramref name="toDate"/>, newest first, with their lines.
    /// </summary>
    /// <remarks>
    /// Bounded by date: this used to read every transfer the warehouse had ever made. Paged through
    /// <see cref="ReadDocumentPagesAsync{T}"/> like every other document list.
    /// </remarks>
    public async Task<List<InventoryTransfer>> GetInventoryTransfersToWarehouseAsync(
        string warehouseCode,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var safeWarehouse = SanitizeODataValue(warehouseCode);
        return await ReadDocumentPagesAsync<InventoryTransfer>(
            "StockTransfers",
            $"(ToWarehouse eq '{safeWarehouse}' or FromWarehouse eq '{safeWarehouse}') and DocDate ge '{fromDate:yyyy-MM-dd}' and DocDate le '{toDate:yyyy-MM-dd}'",
            StockTransferSelect,
            $"get inventory transfers for warehouse {warehouseCode} from {fromDate:yyyy-MM-dd} to {toDate:yyyy-MM-dd}",
            cancellationToken,
            NoDocumentListCeiling);
    }

    public async Task<List<InventoryTransfer>> GetPagedInventoryTransfersToWarehouseAsync(
        string warehouseCode,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var skip = (page - 1) * pageSize;
        return await GetPagedInventoryTransfersByOffsetAsync(warehouseCode, skip, pageSize, cancellationToken: cancellationToken);
    }

    private static string BuildInventoryTransferFilter(string warehouseCode, DateTime? fromDate = null, DateTime? toDate = null)
    {
        var safeWarehouse = SanitizeODataValue(warehouseCode);
        var filters = new List<string>
        {
            $"(ToWarehouse eq '{safeWarehouse}' or FromWarehouse eq '{safeWarehouse}')"
        };

        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");

        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");

        return string.Join(" and ", filters);
    }

    public async Task<List<InventoryTransfer>> GetPagedInventoryTransfersByOffsetAsync(
        string warehouseCode,
        int skip,
        int pageSize,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filter = BuildInventoryTransferFilter(warehouseCode, fromDate, toDate);
        var url = $"StockTransfers?$filter={filter}&{StockTransferSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get inventory transfers: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get inventory transfers: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<InventoryTransfer>>(content);

        return result?.Value ?? new List<InventoryTransfer>();
    }

    public async Task<List<InventoryTransfer>> GetInventoryTransfersByDateAsync(
        string warehouseCode,
        DateTime date,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var dateStr = date.ToString("yyyy-MM-dd");
        var safeWarehouse = SanitizeODataValue(warehouseCode);
        var allTransfers = new List<InventoryTransfer>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"StockTransfers?$filter=(ToWarehouse eq '{safeWarehouse}' or FromWarehouse eq '{safeWarehouse}') and DocDate eq '{dateStr}'&{StockTransferSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get inventory transfers by date: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get inventory transfers: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<InventoryTransfer>>(valueArray.GetRawText()) ?? new List<InventoryTransfer>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allTransfers.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        return allTransfers;
    }

    public Task<List<InventoryTransfer>> GetInventoryTransfersByDateRangeAsync(
        string warehouseCode,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        var safeWarehouse = SanitizeODataValue(warehouseCode);

        return ReadStockTransfersAsync(
            $"(ToWarehouse eq '{safeWarehouse}' or FromWarehouse eq '{safeWarehouse}') and DocDate ge '{fromDate:yyyy-MM-dd}' and DocDate le '{toDate:yyyy-MM-dd}'",
            cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The header-filtered read above misses a transfer whose header names two other warehouses but
    /// one of whose lines moves stock into or out of <paramref name="warehouseCode"/>. SAP lets a line
    /// carry its own <c>FromWarehouseCode</c> and <c>WarehouseCode</c>, and TransferEventListener
    /// already reads lines that way when it adjusts a shop's stock ledger — so the ledger could move
    /// for a document the shop's own transfer list did not show. They are rare but real: KEFSHOP has
    /// a few a year, such as 64557, headed KEFGRC to KEFGRS.
    /// </para>
    /// <para>
    /// This Service Layer refuses lambda operators on document collections
    /// (<c>DocumentLines/any(...)</c> answers 400, code 201), so lines are reached with
    /// <c>$crossjoin</c>, as the special prices are. The header read does almost all the work, the
    /// crossjoin names the documents whose lines touch the shop, and any of those the header read
    /// did not return is read by key. Every document is still matched here, line by line.
    /// </para>
    /// <para>
    /// Asking SAP by date alone and matching here, as this did from 2026-09-13, read every transfer
    /// the company posted: 3,544 documents and 117 seconds for KEFSHOP's month to 2026-10-15, against
    /// 2.8 seconds for the same 90 documents read by header. The till gives a transfer list 45
    /// seconds, so the Transfers tab failed on every month-long read.
    /// </para>
    /// </remarks>
    public async Task<List<InventoryTransfer>> GetInventoryTransfersTouchingWarehouseAsync(
        string warehouseCode,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        var transfers = await GetInventoryTransfersByDateRangeAsync(
            warehouseCode, fromDate, toDate, cancellationToken);

        var read = transfers.Select(transfer => transfer.DocEntry).ToHashSet();
        var unread = (await GetStockTransferEntriesWithLineInWarehouseAsync(
                warehouseCode, fromDate, toDate, cancellationToken))
            .Where(docEntry => !read.Contains(docEntry))
            .ToList();

        foreach (var chunk in unread.Chunk(StockTransfersByKeyChunk))
        {
            transfers.AddRange(await ReadStockTransfersAsync(
                string.Join(" or ", chunk.Select(docEntry => $"DocEntry eq {docEntry}")),
                cancellationToken));
        }

        if (unread.Count > 0)
        {
            _logger.LogInformation(
                "Read {Count} stock transfers into or out of {Warehouse} by line only: {DocEntries}",
                unread.Count,
                warehouseCode,
                string.Join(", ", unread));
        }

        return transfers
            .Where(transfer => InventoryTransferWarehouses.Touches(transfer, warehouseCode))
            .OrderByDescending(transfer => transfer.DocEntry)
            .ToList();
    }

    // Keeps a by-key read well inside the Service Layer's URL length.
    private const int StockTransfersByKeyChunk = 20;

    /// <summary>
    /// The transfers dated in the range with a line whose own warehouses name
    /// <paramref name="warehouseCode"/>.
    /// </summary>
    /// <remarks>
    /// Only <c>DocEntry</c> is selected. With header fields selected and filtered on, this Service
    /// Layer answered a crossjoin in its column captions ("Internal Number", "Filter") rather than
    /// property names, so the query is kept to the shape measured on 2026-10-15: a year of KEFSHOP's
    /// lines, 3,445 rows naming 988 documents, in under five seconds.
    /// </remarks>
    private async Task<HashSet<int>> GetStockTransferEntriesWithLineInWarehouseAsync(
        string warehouseCode,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var entries = new HashSet<int>();
        await ReadSapRowPagesAsync(
            _httpClient,
            BuildStockTransferLineWarehouseCrossJoin(warehouseCode, fromDate, toDate),
            row =>
            {
                if (row.TryGetProperty("StockTransfers", out var header) &&
                    header.TryGetProperty("DocEntry", out var docEntry) &&
                    docEntry.TryGetInt32(out var value))
                {
                    entries.Add(value);
                }
            },
            $"stock transfer lines for {warehouseCode}",
            cancellationToken);

        return entries;
    }

    // One row per line that moves stock into or out of the warehouse, carrying its document's key.
    internal static string BuildStockTransferLineWarehouseCrossJoin(string warehouseCode, DateTime fromDate, DateTime toDate)
    {
        const string lines = "StockTransfers/StockTransferLines";
        var warehouse = SanitizeODataValue(warehouseCode);
        var filter =
            $"StockTransfers/DocEntry eq {lines}/DocEntry" +
            $" and StockTransfers/DocDate ge '{fromDate:yyyy-MM-dd}' and StockTransfers/DocDate le '{toDate:yyyy-MM-dd}'" +
            $" and ({lines}/WarehouseCode eq '{warehouse}' or {lines}/FromWarehouseCode eq '{warehouse}')";

        return $"$crossjoin(StockTransfers,{lines})" +
               $"?$expand={Uri.EscapeDataString("StockTransfers($select=DocEntry)")}" +
               $"&$filter={Uri.EscapeDataString(filter)}" +
               $"&$orderby={Uri.EscapeDataString("StockTransfers/DocEntry")}";
    }

    private const string StockMovementDocumentSelect =
        "$select=DocEntry,DocNum,DocDate,CreationDate,DocTime,Comments,CardCode,DocumentLines";

    private const string StockMovementTransferSelect =
        "$select=DocEntry,DocNum,DocDate,CreationDate,Comments,FromWarehouse,ToWarehouse,StockTransferLines";

    /// <remarks>
    /// Filtered on the header's <c>CardCode</c> and <c>CreationDate</c>, both of which the Service
    /// Layer filters server-side; the warehouse is on the lines, which it will not filter
    /// (<c>DocumentLines/any(...)</c> answers 400), so the caller matches lines itself. Measured on
    /// 2026-09-26 against production: a van account's three days of invoices in 5.5s, two months of
    /// its credit notes in 0.9s.
    /// </remarks>
    public async Task<List<SapStockMovementDocument>> GetSalesDocumentsCreatedAsync(
        SapStockDocumentKind kind,
        string cardCode,
        DateTime createdFrom,
        DateTime createdTo,
        CancellationToken cancellationToken = default)
    {
        var entitySet = kind switch
        {
            SapStockDocumentKind.Invoice => "Invoices",
            SapStockDocumentKind.CreditNote => "CreditNotes",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only invoices and credit notes carry a business partner.")
        };

        var documents = await ReadDocumentPagesAsync<SapStockMovementDocument>(
            entitySet,
            $"CardCode eq '{EscapeODataStringLiteral(cardCode)}' and CreationDate ge '{createdFrom:yyyy-MM-dd}' and CreationDate le '{createdTo:yyyy-MM-dd}'",
            StockMovementDocumentSelect,
            $"read {entitySet} created for {cardCode}",
            cancellationToken,
            NoDocumentListCeiling);

        documents.ForEach(document => document.Kind = kind);
        return documents;
    }

    /// <remarks>
    /// Filtered on the header warehouses rather than read by date alone and matched line by line, as
    /// <see cref="GetInventoryTransfersTouchingWarehouseAsync"/> does: the company posts around 275
    /// transfers a day, and reading two weeks of them unfiltered took ten seconds a day. A transfer
    /// whose header names two other warehouses while a line moves stock for one of these is missed,
    /// and shows up in a stock reconciliation as a movement no document explains.
    /// </remarks>
    public async Task<List<SapStockMovementDocument>> GetStockTransfersCreatedAsync(
        IReadOnlyCollection<string> warehouseCodes,
        DateTime createdFrom,
        DateTime createdTo,
        CancellationToken cancellationToken = default)
    {
        if (warehouseCodes.Count == 0)
        {
            return [];
        }

        var warehouses = string.Join(" or ", warehouseCodes.Select(code =>
        {
            var escaped = EscapeODataStringLiteral(code);
            return $"FromWarehouse eq '{escaped}' or ToWarehouse eq '{escaped}'";
        }));

        var documents = await ReadDocumentPagesAsync<SapStockMovementDocument>(
            "StockTransfers",
            $"({warehouses}) and CreationDate ge '{createdFrom:yyyy-MM-dd}' and CreationDate le '{createdTo:yyyy-MM-dd}'",
            StockMovementTransferSelect,
            $"read stock transfers created for {string.Join(", ", warehouseCodes)}",
            cancellationToken,
            NoDocumentListCeiling);

        documents.ForEach(document => document.Kind = SapStockDocumentKind.StockTransfer);
        return documents;
    }

    /// <summary>Every stock transfer answering <paramref name="filter"/>, page by page.</summary>
    private async Task<List<InventoryTransfer>> ReadStockTransfersAsync(string filter, CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var allTransfers = new List<InventoryTransfer>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"StockTransfers?$filter={filter}&{StockTransferSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get inventory transfers by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get inventory transfers: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<InventoryTransfer>>(valueArray.GetRawText()) ?? new List<InventoryTransfer>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allTransfers.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        return allTransfers;
    }

    public async Task<int> GetInventoryTransfersCountAsync(
        string warehouseCode,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filter = BuildInventoryTransferFilter(warehouseCode, fromDate, toDate);
        var url = $"StockTransfers/$count?$filter={filter}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to get inventory transfers count for warehouse {WarehouseCode}, returning 0", warehouseCode);
            return 0;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return int.TryParse(content.Trim(), out var count) ? count : 0;
    }

    public async Task<InventoryTransfer?> GetInventoryTransferByDocEntryAsync(
        int docEntry,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"StockTransfers({docEntry})?{StockTransferSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get inventory transfer {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get inventory transfer: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<InventoryTransfer>(content);
    }

    public async Task<InventoryTransfer?> FindStockTransferByOrderNumberAsync(
        string orderNumber,
        DateTime dateFrom,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        // U_OrderNumber is not indexed, so the date bounds the scan to the days the document can be on.
        var filter = $"U_OrderNumber eq '{EscapeODataStringLiteral(orderNumber)}' and DocDate ge '{dateFrom:yyyy-MM-dd}'";
        var url = $"StockTransfers?$filter={Uri.EscapeDataString(filter)}&{StockTransferSelect}&$orderby=DocEntry desc&$top=1";

        HttpRequestMessage Build()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        var response = await _httpClient.SendAsync(Build(), cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response = await _httpClient.SendAsync(Build(), cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to look up stock transfer {OrderNumber}: {StatusCode} - {Error}",
                orderNumber, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode,
                $"Failed to look up stock transfer {orderNumber}: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var found = JsonSerializer.Deserialize<SAPResponse<InventoryTransfer>>(content);
        return found?.Value?.FirstOrDefault();
    }

    #region Invoice Operations

    /// <summary>
    /// Everything <see cref="CreateInvoiceAsync"/> does before the document goes out: validation, the
    /// session, the dates and the series.
    /// </summary>
    private async Task<PreparedInvoicePost> PrepareInvoicePostAsync(
        CreateInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        // Validate request
        ValidateInvoiceRequest(request);

        await EnsureAuthenticatedAsync(cancellationToken);

        var currentSession = _sessionId;

        // Build the invoice payload for SAP
        var docCurrency = NormalizeSapDocumentCurrency(request.DocCurrency);
        if (!string.Equals(request.DocCurrency, docCurrency, StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "Normalized invoice currency from {RequestedCurrency} to SAP document currency {SapCurrency}",
                request.DocCurrency,
                docCurrency ?? "<company default>");
        }

        var currentBusinessDate = GetCurrentSapBusinessDate();
        var docDate = ResolveSapDocumentDate(request.DocDate, nameof(request.DocDate), currentBusinessDate);
        var docDueDate = ResolveSapDocumentDate(request.DocDueDate, nameof(request.DocDueDate), docDate);
        var invoiceSeries = await ResolveConfiguredInvoiceSeriesAsync(request.Series, cancellationToken);
        var formattedDocDate = FormatSapDocumentDate(docDate);
        var formattedDocDueDate = FormatSapDocumentDate(docDueDate);
        var formattedTaxDate = formattedDocDate;
        var formattedSeries = invoiceSeries?.ToString(CultureInfo.InvariantCulture) ?? "<default>";
        var sapCompanyDb = string.IsNullOrWhiteSpace(_settings.CompanyDB) ? "<unknown>" : _settings.CompanyDB;

        if (invoiceSeries.HasValue)
        {
            _logger.LogInformation(
                "Using SAP A/R invoice series {Series} for posting date {DocDate} in SAP company {CompanyDb}",
                invoiceSeries.Value,
                formattedDocDate,
                sapCompanyDb);
        }

        _logger.LogInformation(
            "Prepared SAP invoice payload for company {CompanyDb}: DocDate={DocDate}, TaxDate={TaxDate}, DocDueDate={DocDueDate}, Series={Series}",
            sapCompanyDb,
            formattedDocDate,
            formattedTaxDate,
            formattedDocDueDate,
            formattedSeries);

        var invoicePayload = new
        {
            CardCode = request.CardCode,
            DocDate = formattedDocDate,
            DocDueDate = formattedDocDueDate,
            TaxDate = formattedTaxDate,
            Series = invoiceSeries,
            NumAtCard = request.NumAtCard,
            Comments = request.Comments,
            DocCurrency = docCurrency,
            SalesPersonCode = request.SalesPersonCode,
            U_Van_saleorder = request.U_Van_saleorder,
            DocumentLines = request.Lines?.Select((line, index) => new
            {
                LineNum = index,
                ItemCode = line.ItemCode,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                WarehouseCode = line.WarehouseCode,
                // The document's own standard-rated group in place of the item master's O1, which is the
                // retired ZWL group: O01 on a USD document, O8 on a ZiG one. See CurrencyTaxCodes.
                TaxCode = CurrencyTaxCodes.ForCurrency(line.TaxCode, request.DocCurrency),
                // Where the line's tax actually lives on this company: a group sent only as TaxCode
                // loses to the customer card's own, and with no group on the card SAP falls back to
                // the item's. Every van card carries O8, 15.5% ZiG, whose tax account is locked to
                // ZiG, and a USD van sale was refused with -1250000090 after its receipt had been
                // signed - so a USD line is always pinned. A ZiG line is pinned only to O8: the shop
                // ZiG cards were opened with no group, and the first ZiG till sale (842436 on COR013,
                // 21 Dec 2026) fell back to the item's O1. Other groups on a ZiG document are still
                // left to the card, as they always were.
                VatGroup = VatGroupToPin(line.TaxCode, request.DocCurrency, docCurrency),
                DiscountPercent = line.DiscountPercent,
                UoMCode = line.UoMCode,
                AccountCode = line.AccountCode,
                CostingCode = line.CostCentreCode,
                // Null on every line that is not based on a document, and then left out below.
                BaseType = line.BaseType,
                BaseEntry = line.BaseEntry,
                BaseLine = line.BaseLine,
                BatchNumbers = line.BatchNumbers?.Select(b => new
                {
                    BatchNumber = b.BatchNumber,
                    Quantity = b.Quantity,
                    BaseLineNumber = index
                }).ToList(),
                SerialNumbers = line.SerialNumbers?.Select(s => new
                {
                    InternalSerialNumber = s.InternalSerialNumber,
                    SystemSerialNumber = s.SystemSerialNumber,
                    Quantity = 1,
                    BaseLineNumber = index
                }).ToList()
            }).ToList()
        };

        var json = JsonSerializer.Serialize(invoicePayload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        json = AddMobileInvoiceNumberUdf(json, request.MobileInvoiceNumber);
        json = AddFiscalReceiptUdfs(json, request.FiscalVerificationCode, request.FiscalQrUrl);

        return new PreparedInvoicePost(
            json, currentSession, sapCompanyDb, formattedDocDate, formattedTaxDate, formattedDocDueDate, formattedSeries);
    }

    private sealed record PreparedInvoicePost(
        string Json,
        string? Session,
        string CompanyDb,
        string DocDate,
        string TaxDate,
        string DocDueDate,
        string Series);

    public async Task<Invoice> CreateInvoiceAsync(
        CreateInvoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        // Nothing in the preparation has been sent yet, so a failure there - the login, the series
        // lookup - is marked as never sent. See BeforeSendAsync.
        var prepared = await BeforeSendAsync(PrepareInvoicePostAsync(request, cancellationToken));

        var currentSession = prepared.Session;
        var json = prepared.Json;
        var sapCompanyDb = prepared.CompanyDb;
        var formattedDocDate = prepared.DocDate;
        var formattedTaxDate = prepared.TaxDate;
        var formattedDocDueDate = prepared.DocDueDate;
        var formattedSeries = prepared.Series;

        var httpContent = new StringContent(json, Encoding.UTF8, "application/json");

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "Invoices");
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Content = httpContent;

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            // SAP answered the first attempt with a 401, so nothing was created by it, and a failure
            // to log in again happens before the second attempt is sent.
            await BeforeSendAsync(HandleAuthFailureAsync(currentSession, cancellationToken));

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "Invoices");
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            var sapError = ExtractSAPErrorMessage(errorContent);
            var sanitizedSapError = SensitiveDataSanitizer.SanitizeForLog(sapError ?? errorContent);

            if (IsPostingPeriodDateError(errorContent, sapError))
            {
                var postingPeriodMessage = BuildPostingPeriodErrorMessage(
                    sapCompanyDb,
                    formattedDocDate,
                    formattedTaxDate,
                    formattedDocDueDate,
                    formattedSeries,
                    sanitizedSapError);
                _logger.LogWarning(
                    "SAP company {CompanyDb} rejected invoice dates DocDate={DocDate}, TaxDate={TaxDate}, DocDueDate={DocDueDate}, Series={Series}: {SapError}",
                    sapCompanyDb,
                    formattedDocDate,
                    formattedTaxDate,
                    formattedDocDueDate,
                    formattedSeries,
                        sanitizedSapError);

                throw new SapPostingPeriodException(
                    postingPeriodMessage,
                    formattedDocDate,
                        sanitizedSapError);
            }

            _logger.LogError("Failed to create invoice: {StatusCode} - {Error}", response.StatusCode, sanitizedSapError);

            // No SAP error envelope: something in front of the Service Layer answered — the balancer's
            // 502/503/504 page — not SAP. That is not a refusal. SAP may never have seen the post, or
            // may have committed it behind a gateway that gave up waiting, so the invoice's existence is
            // unknown. An HttpRequestException says exactly that: transient to the posting passes, so
            // an outage does not spend a sale's attempts, and not DefinitelyNotCommitted, so the sale
            // is looked up before it is sent again. It used to be a rejection, which did both wrong.
            if (sapError is null && SapFailureClassifier.IsTransientStatusCode(response.StatusCode))
            {
                throw new HttpRequestException(
                    $"SAP did not answer the invoice post: {(int)response.StatusCode} {response.ReasonPhrase} from the gateway. "
                    + "The invoice may or may not exist.",
                    null,
                    response.StatusCode);
            }

            // SapRequestRejectedException rather than a bare Exception, and the type is the point:
            // SAP answered, and the answer was no, so the invoice definitively does not exist. The
            // posting services need that distinction to decide whether a sale may be posted again —
            // see SapFailureClassifier.DefinitelyNotCommitted. A bare Exception here is
            // indistinguishable from the deserialize failure below, which happens *after* SAP has
            // committed the document.
            // Unless what SAP said is that its database was out of reach. That is the outage the
            // gateway branch above handles, wearing SAP's envelope, and it leaves the invoice unknown.
            ThrowIfSapBackendUnreachable("create the invoice", response.StatusCode, sapError);

            if (IsBusinessPartnerDataError(errorContent))
            {
                throw new SapRequestRejectedException(
                    "create the invoice",
                    response.StatusCode,
                    $"Customer '{request.CardCode}' has corrupted or invalid data in SAP (e.g., broken Discount Group, "
                    + $"Payment Terms, addresses, or contacts). Please check and repair this Business Partner's master "
                    + $"data in SAP B1. SAP error: {sanitizedSapError}");
            }

            throw new SapRequestRejectedException("create the invoice", response.StatusCode, sanitizedSapError);
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        var invoice = JsonSerializer.Deserialize<Invoice>(responseContent);

        _logger.LogInformation("Invoice created successfully with DocEntry: {DocEntry}", invoice?.DocEntry);

        return invoice ?? throw new Exception("Failed to deserialize created invoice");
    }

    private void ValidateInvoiceRequest(CreateInvoiceRequest request)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(request.CardCode))
        {
            errors.Add("Customer code (CardCode) is required");
        }

        if (string.IsNullOrWhiteSpace(request.DocCurrency))
        {
            errors.Add("Currency is required");
        }
        else
        {
            request.DocCurrency = request.DocCurrency.Trim().ToUpperInvariant();
        }

        if (request.Series.HasValue && request.Series.Value <= 0)
        {
            errors.Add("SAP invoice series must be greater than zero");
        }

        if (request.Lines == null || request.Lines.Count == 0)
        {
            errors.Add("At least one line item is required");
        }
        else
        {
            for (int i = 0; i < request.Lines.Count; i++)
            {
                var line = request.Lines[i];

                if (string.IsNullOrWhiteSpace(line.ItemCode))
                {
                    errors.Add($"Line {i + 1}: Item code is required");
                }

                if (line.Quantity <= 0)
                {
                    errors.Add($"Line {i + 1}: Quantity must be greater than zero (current: {line.Quantity})");
                }

                if (line.UnitPrice.HasValue && line.UnitPrice.Value < 0)
                {
                    errors.Add($"Line {i + 1}: Unit price cannot be negative (current: {line.UnitPrice})");
                }

                if (line.DiscountPercent.HasValue && (line.DiscountPercent.Value < 0 || line.DiscountPercent.Value > 100))
                {
                    errors.Add($"Line {i + 1}: Discount percent must be between 0 and 100 (current: {line.DiscountPercent})");
                }

                errors.AddRange(DescribeIncompleteLineSelection(
                    i,
                    line.ItemCode,
                    line.Quantity,
                    line.BatchNumbers?.Select(b => (b.BatchNumber, b.Quantity)),
                    line.SerialNumbers?.Select(s => s.InternalSerialNumber)));
            }
        }

        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join("; ", errors));
        }
    }

    /// <summary>
    /// Reports a batch or serial selection that does not account for the whole line quantity.
    /// </summary>
    /// <remarks>
    /// The rule itself lives in <see cref="UomQuantityValidation.DescribeLineSelectionProblems"/>,
    /// with every other line-quantity rule, so a document validated by a handler and the same
    /// document validated here cannot disagree. This stays as the last gate before SAP: a caller
    /// that reaches the client directly still gets checked.
    /// </remarks>
    private static IEnumerable<string> DescribeIncompleteLineSelection(
        int lineIndex,
        string? itemCode,
        decimal quantity,
        IEnumerable<(string? BatchNumber, decimal Quantity)>? batches,
        IEnumerable<string?>? serialNumbers)
        => UomQuantityValidation.DescribeLineSelectionProblems(
            lineIndex, itemCode, quantity, batches, serialNumbers);

    private static string? NormalizeSapDocumentCurrency(string? currency)
    {
        if (string.IsNullOrWhiteSpace(currency))
        {
            return null;
        }

        // USD is the company's local currency, so it is left for SAP to fill in.
        return CurrencyTaxCodes.IsUsd(currency) ? null : SapCurrencyCodes.ToSapCode(currency);
    }

    /// <summary>
    /// The VAT group an A/R invoice line is pinned to, or null to leave it to the customer card. Every
    /// line on a local-currency (USD) document; on a ZiG document only a standard-rated line, pinned to
    /// <see cref="CurrencyTaxCodes.ZigStandard"/>. Any other document is left to the card.
    /// </summary>
    internal static string? VatGroupToPin(string? taxCode, string? requestCurrency, string? docCurrency)
    {
        var code = CurrencyTaxCodes.ForCurrency(taxCode, requestCurrency);
        if (docCurrency is null)
            return code;

        return CurrencyTaxCodes.IsZig(requestCurrency)
               && string.Equals(code, CurrencyTaxCodes.ZigStandard, StringComparison.OrdinalIgnoreCase)
            ? CurrencyTaxCodes.ZigStandard
            : null;
    }

    private static DateOnly GetCurrentSapBusinessDate()
    {
        return DateOnly.FromDateTime(AuditService.ToCAT(DateTime.UtcNow));
    }

    private static DateOnly ResolveSapDocumentDate(string? requestedDate, string fieldName, DateOnly defaultDate)
    {
        if (string.IsNullOrWhiteSpace(requestedDate))
        {
            return defaultDate;
        }

        var trimmedDate = requestedDate.Trim();
        if (DateOnly.TryParseExact(trimmedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return dateOnly;
        }

        if (DateTimeOffset.TryParse(trimmedDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateTimeOffset))
        {
            return DateOnly.FromDateTime(dateTimeOffset.DateTime);
        }

        if (DateTime.TryParse(trimmedDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateTime))
        {
            return DateOnly.FromDateTime(dateTime);
        }

        throw new ArgumentException($"{fieldName} must be a valid date in yyyy-MM-dd format.");
    }

    private static string FormatSapDocumentDate(DateOnly date)
    {
        return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private async Task<int?> ResolveConfiguredInvoiceSeriesAsync(
        int? requestSeries,
        CancellationToken cancellationToken)
    {
        if (requestSeries.HasValue)
        {
            return requestSeries.Value;
        }

        if (_settings.InvoiceSeries > 0)
        {
            return _settings.InvoiceSeries;
        }

        var configuredSeriesName = _settings.InvoiceSeriesName?.Trim();
        if (string.IsNullOrWhiteSpace(configuredSeriesName))
        {
            return null;
        }

        var cacheKey = $"SAP_InvoiceSeriesName_{configuredSeriesName}";
        if (_memoryCache.TryGetValue<int>(cacheKey, out var cachedSeries))
        {
            return cachedSeries;
        }

        var resolvedSeries = await ResolveInvoiceSeriesByNameAsync(configuredSeriesName, cancellationToken);
        _memoryCache.Set(cacheKey, resolvedSeries, TimeSpan.FromHours(6));
        return resolvedSeries;
    }

    private async Task<int> ResolveInvoiceSeriesByNameAsync(
        string seriesName,
        CancellationToken cancellationToken)
    {
        var normalizedSeriesName = seriesName.Trim();
        var rows = await GetDocumentSeriesRowsAsync("13", "--", cancellationToken);

        var exactMatches = rows
            .Select(x => new { Row = x, Name = GetSeriesLookupName(x) })
            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
            .Where(x => string.Equals(x.Name, normalizedSeriesName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => GetRequiredInt32(x.Row, "Series"))
            .ToList();

        var matchedRow = exactMatches.FirstOrDefault();
        var matchedSeriesName = matchedRow?.Name;
        var row = matchedRow?.Row;

        if (row is null)
        {
            var normalizedLookupKey = NormalizeSeriesLookupKey(normalizedSeriesName);
            var normalizedMatches = rows
                .Select(x => new { Row = x, Name = GetSeriesLookupName(x) })
                .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                .Where(x => string.Equals(
                    NormalizeSeriesLookupKey(x.Name!),
                    normalizedLookupKey,
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => GetRequiredInt32(x.Row, "Series"))
                .ToList();

            if (normalizedMatches.Count == 1)
            {
                matchedRow = normalizedMatches[0];
                matchedSeriesName = matchedRow.Name;
                row = matchedRow.Row;

                _logger.LogWarning(
                    "Configured SAP A/R invoice series name {ConfiguredSeriesName} did not match exactly; using unique normalized match {ResolvedSeriesName}",
                    normalizedSeriesName,
                    matchedSeriesName);
            }
        }

        if (row is null)
        {
            var availableSeriesNames = rows
                .Select(GetSeriesLookupName)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var availableSeriesMessage = availableSeriesNames.Count > 0
                ? $" Available series: {string.Join(", ", availableSeriesNames)}."
                : string.Empty;

            throw new ArgumentException(
                $"SAP A/R Invoice series '{seriesName}' was not found. Check Administration > System Initialization > Document Numbering > A/R Invoices.{availableSeriesMessage}");
        }

        var series = GetRequiredInt32(row, "Series");
        var locked = GetOptionalString(row, "Locked");
        if (IsSapTruthy(locked))
        {
            throw new ArgumentException($"SAP A/R Invoice series '{seriesName}' is locked.");
        }

        _logger.LogInformation(
            "Resolved SAP A/R invoice series name {SeriesName} to internal series {Series} using SAP series label {ResolvedSeriesName}",
            seriesName,
            series,
            matchedSeriesName ?? normalizedSeriesName);

        return series;
    }

    private static string? GetSeriesLookupName(Dictionary<string, object?> row)
    {
        return GetOptionalString(row, "Name")?.Trim()
            ?? GetOptionalString(row, "SeriesName")?.Trim();
    }

    private static string NormalizeSeriesLookupKey(string value)
    {
        var trimmed = value.Trim();
        var endIndex = trimmed.Length;

        while (endIndex > 0 && char.IsDigit(trimmed[endIndex - 1]))
        {
            endIndex--;
        }

        return trimmed[..endIndex].Trim();
    }

    private async Task<List<Dictionary<string, object?>>> GetDocumentSeriesRowsAsync(
        string document,
        string documentSubType,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var payload = new
        {
            DocumentTypeParams = new
            {
                Document = document,
                DocumentSubType = documentSubType
            }
        };

        var json = JsonSerializer.Serialize(payload);

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "SeriesService_GetDocumentSeries")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "SeriesService_GetDocumentSeries")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            var sapError = ExtractSAPErrorMessage(errorContent) ?? errorContent;
            _logger.LogError(
                "Failed to get document series for SAP document {Document}/{DocumentSubType}: {StatusCode} - {Error}",
                document,
                documentSubType,
                response.StatusCode,
                sapError);
            throw new Exception($"Failed to get document series: {sapError}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var rows = ParseServiceLayerRows(content);

        _logger.LogInformation(
            "Fetched {Count} SAP document series rows for document {Document}/{DocumentSubType}",
            rows.Count,
            document,
            documentSubType);

        return rows;
    }

    private static List<Dictionary<string, object?>> ParseServiceLayerRows(string content)
    {
        using var doc = JsonDocument.Parse(content);

        JsonElement rowsElement;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            rowsElement = doc.RootElement;
        }
        else if (doc.RootElement.TryGetProperty("value", out var valueArray) && valueArray.ValueKind == JsonValueKind.Array)
        {
            rowsElement = valueArray;
        }
        else
        {
            var firstArrayProperty = doc.RootElement.ValueKind == JsonValueKind.Object
                ? doc.RootElement.EnumerateObject().FirstOrDefault(x => x.Value.ValueKind == JsonValueKind.Array)
                : default;

            if (firstArrayProperty.Value.ValueKind != JsonValueKind.Array)
            {
                return new List<Dictionary<string, object?>>();
            }

            rowsElement = firstArrayProperty.Value;
        }

        var rows = new List<Dictionary<string, object?>>();
        foreach (var row in rowsElement.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in row.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Number => prop.Value.TryGetInt64(out var longValue) ? longValue : prop.Value.GetDecimal(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => prop.Value.GetRawText()
                };
            }

            rows.Add(dict);
        }

        return rows;
    }

    private static int GetRequiredInt32(Dictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var rawValue) || rawValue is null)
        {
            throw new ArgumentException($"SAP SQL result did not include required column '{key}'.");
        }

        return rawValue switch
        {
            int intValue => intValue,
            long longValue => checked((int)longValue),
            decimal decimalValue => decimal.ToInt32(decimalValue),
            string stringValue when int.TryParse(stringValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedValue) => parsedValue,
            JsonElement jsonElement when jsonElement.ValueKind == JsonValueKind.Number && jsonElement.TryGetInt32(out var jsonValue) => jsonValue,
            _ => throw new ArgumentException($"SAP SQL column '{key}' was not a valid integer.")
        };
    }

    private static string? GetOptionalString(Dictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var rawValue) || rawValue is null)
        {
            return null;
        }

        return rawValue switch
        {
            string stringValue => stringValue,
            JsonElement jsonElement when jsonElement.ValueKind == JsonValueKind.String => jsonElement.GetString(),
            _ => Convert.ToString(rawValue, CultureInfo.InvariantCulture)
        };
    }

    private static bool IsSapTruthy(string? value)
    {
        return string.Equals(value, "Y", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "tYES", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "Yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "True", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "1", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPostingPeriodDateError(string errorContent, string? sapError)
    {
        var message = string.Concat(errorContent, " ", sapError);
        return message.Contains("Posting Date deviates", StringComparison.OrdinalIgnoreCase)
            || (message.Contains("posting period", StringComparison.OrdinalIgnoreCase)
                && message.Contains("Posting Date", StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildPostingPeriodErrorMessage(
        string companyDb,
        string docDate,
        string taxDate,
        string docDueDate,
        string series,
        string sapError)
    {
        return $"SAP company {companyDb} rejected invoice dates DocDate={docDate}, TaxDate={taxDate}, DocDueDate={docDueDate}, Series={series} because at least one document date is outside the configured posting period. " +
            "If that period is already unlocked, check that the default A/R Invoice numbering series is assigned to the same period indicator, " +
            "or configure SAP:InvoiceSeries/SAP:InvoiceSeriesName/pass Series for a valid A/R Invoice series. " +
            $"SAP error: {sapError}";
    }

    public async Task<SAPPurchaseInvoice> CreatePurchaseInvoiceAsync(
        CreatePurchaseInvoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidatePurchaseInvoiceRequest(request);

        await BeforeSendAsync(EnsureAuthenticatedAsync(cancellationToken));

        var currentSession = _sessionId;
        var payload = new
        {
            CardCode = request.CardCode,
            DocDate = (request.DocDate ?? DateTime.Today).ToString("yyyy-MM-dd"),
            DocDueDate = (request.DocDueDate ?? request.DocDate ?? DateTime.Today).ToString("yyyy-MM-dd"),
            NumAtCard = request.NumAtCard,
            Comments = request.Comments,
            DocCurrency = string.IsNullOrWhiteSpace(request.DocCurrency) ? null : request.DocCurrency,
            DiscountPercent = request.DiscountPercent,
            DocumentLines = request.Lines.Select((line, index) => new
            {
                LineNum = index,
                ItemCode = line.ItemCode,
                ItemDescription = line.ItemDescription,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                DiscountPercent = line.DiscountPercent,
                WarehouseCode = line.WarehouseCode,
                TaxCode = line.TaxCode,
                UoMCode = line.UoMCode,
                UoMEntry = line.UoMEntry
            }).ToList()
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "PurchaseInvoices")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await BeforeSendAsync(HandleAuthFailureAsync(currentSession, cancellationToken));

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "PurchaseInvoices")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to create purchase invoice: {StatusCode} - {Error}", response.StatusCode, errorContent);
            // SAP's own error envelope means SAP answered, and the answer was no: nothing was
            // created. Without it (a 502 from the balancer, an HTML page) the post may have
            // committed, so it stays a bare Exception — see SapFailureClassifier.DefinitelyNotCommitted.
            var sapError = ExtractSAPErrorMessage(errorContent);
            // Unless what SAP said is that its database was out of reach: an outage in SAP's envelope,
            // which leaves the document unknown rather than refused.
            ThrowIfSapBackendUnreachable("create the purchase invoice", response.StatusCode, sapError);
            throw sapError is not null
                ? new SapRequestRejectedException("create the purchase invoice", response.StatusCode, sapError)
                : new Exception($"Failed to create purchase invoice: {response.StatusCode} - {errorContent}");
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        var invoice = JsonSerializer.Deserialize<SAPPurchaseInvoice>(responseContent);

        _logger.LogInformation("Purchase invoice created successfully with DocEntry: {DocEntry}", invoice?.DocEntry);

        return invoice ?? throw new Exception("Failed to deserialize created purchase invoice");
    }


    public async Task<Invoice?> GetInvoiceByDocEntryAsync(
        int docEntry,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"Invoices({docEntry})";

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        // Through the transient retry, like the stock and price-list reads: a reset connection or a
        // 500 from a Service Layer node that has just lost its database is a blip to retry, not an
        // answer. This read sits inside POD upload, so before that a single blip failed the upload.
        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"get invoice {docEntry}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"get invoice {docEntry} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            // Debug, not Error: the exception carries the status and body verbatim, and every caller
            // either logs it at the level its own fallback warrants or lets the global handler do so.
            // Logging here as well made one recovered blip read as two errors.
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogDebug("Failed to get invoice {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get invoice: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<Invoice>(content);
    }

    public async Task<IReadOnlyDictionary<string, string?>?> GetInvoiceFieldsAsync(
        int docEntry,
        IReadOnlyCollection<string> fields,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"Invoices({docEntry})?$select={string.Join(",", fields)}";

        HttpRequestMessage CreateRequest() => CreateSapJsonRequest(HttpMethod.Get, url);

        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"get fields of invoice {docEntry}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"get fields of invoice {docEntry} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new SapReadFailedException(
                response.StatusCode, $"Failed to get fields of invoice {docEntry}: {response.StatusCode} - {errorContent}");
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var field in fields)
        {
            values[field] = document.RootElement.TryGetProperty(field, out var value)
                ? value.ValueKind switch
                {
                    JsonValueKind.String => string.IsNullOrEmpty(value.GetString()) ? null : value.GetString(),
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    _ => value.GetRawText()
                }
                : null;
        }

        return values;
    }

    public async Task UpdateInvoiceFieldsAsync(
        int docEntry,
        IReadOnlyDictionary<string, string> fields,
        CancellationToken cancellationToken = default)
    {
        await BeforeSendAsync(EnsureAuthenticatedAsync(cancellationToken));
        var currentSession = _sessionId;

        var patchPayload = JsonSerializer.Serialize(fields);
        var url = $"Invoices({docEntry})";

        var response = await _httpClient.SendAsync(CreateSapJsonRequest(HttpMethod.Patch, url, patchPayload), cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();
            response = await _httpClient.SendAsync(CreateSapJsonRequest(HttpMethod.Patch, url, patchPayload), cancellationToken);
        }

        using var responseOwner = response;

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new Exception($"Failed to update invoice {docEntry}: {response.StatusCode} - {errorContent}");
        }
    }

    public async Task UpdateCreditNoteFieldsAsync(
        int docEntry,
        IReadOnlyDictionary<string, string> fields,
        CancellationToken cancellationToken = default)
    {
        await BeforeSendAsync(EnsureAuthenticatedAsync(cancellationToken));
        var currentSession = _sessionId;

        var patchPayload = JsonSerializer.Serialize(fields);
        var url = $"CreditNotes({docEntry})";

        var response = await _httpClient.SendAsync(CreateSapJsonRequest(HttpMethod.Patch, url, patchPayload), cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();
            response = await _httpClient.SendAsync(CreateSapJsonRequest(HttpMethod.Patch, url, patchPayload), cancellationToken);
        }

        using var responseOwner = response;

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new Exception($"Failed to update credit note {docEntry}: {response.StatusCode} - {errorContent}");
        }
    }

    public async Task<Invoice?> GetInvoiceByDocNumAsync(
        int docNum,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filter = $"$filter=DocNum eq {docNum}";
        var url = $"Invoices?{filter}";

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        // Same reasoning as GetInvoiceByDocEntryAsync. On 2026-08-15 one "Fail to connect to SLD"
        // (SAP error 312, a 500) failed this read outright while the SQL-query reads beside it
        // retried through the same blip and succeeded.
        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"get invoice by DocNum {docNum}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"get invoice by DocNum {docNum} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        if (!response.IsSuccessStatusCode)
        {
            // Debug for the same reason as GetInvoiceByDocEntryAsync: the caller logs this once, at
            // the level its outcome deserves.
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogDebug("Failed to get invoice by DocNum {DocNum}: {StatusCode} - {Error}", docNum, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get invoice: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<Invoice>>(content);

        return result?.Value?.FirstOrDefault();
    }

    public async Task<List<Invoice>> GetInvoicesByDocNumsAsync(
        IEnumerable<int> docNums,
        CancellationToken cancellationToken = default)
    {
        var distinctDocNums = docNums
            .Where(docNum => docNum > 0)
            .Distinct()
            .ToList();

        if (distinctDocNums.Count == 0)
            return [];

        await EnsureAuthenticatedAsync(cancellationToken);
        var allInvoices = new List<Invoice>();

        foreach (var chunk in distinctDocNums.Chunk(50))
        {
            var currentSession = _sessionId;
            var filter = string.Join(" or ", chunk.Select(docNum => $"DocNum eq {docNum}"));
            // Comments for the fiscalisation work queue, which reads the reposted-invoice marker there.
            var url = $"Invoices?$filter={filter}&$select=DocEntry,DocNum,DocDate,CardCode,CardName,DocTotal,DocCurrency,Comments&$top={chunk.Length}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={chunk.Length}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={chunk.Length}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to bulk get invoices by DocNum: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to bulk get invoices: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var result = JsonSerializer.Deserialize<SAPResponse<Invoice>>(content);
            if (result?.Value is { Count: > 0 })
                allInvoices.AddRange(result.Value);
        }

        return allInvoices
            .GroupBy(invoice => invoice.DocNum)
            .Select(group => group.First())
            .ToList();
    }

    public async Task<List<Invoice>> GetInvoiceHeadersByDocNumAsync(
        int docNum,
        CancellationToken cancellationToken = default)
    {
        if (docNum <= 0)
            return [];

        // A handful at most — one per numbering series — so one page of 50 holds them all.
        const int pageSize = 50;
        var response = await ReadSapJsonAsync<SAPResponse<Invoice>>(
            // DocDate and DocTotal for the credit memo approval guard, which weighs a memo against the invoice it names,
            // and U_Van_saleorder because a till, van or vending sale's receipt is filed under that and not the DocNum.
            $"Invoices?$filter=DocNum eq {docNum}&$select=DocEntry,DocNum,DocDate,CardCode,CardName,DocTotal,DocTotalFc,DocCurrency,Cancelled,CancelStatus,Comments,U_Van_saleorder&$top={pageSize}",
            $"read invoices with DocNum {docNum}",
            cancellationToken,
            pageSize);

        return response?.Value ?? [];
    }

    public async Task<List<Invoice>> GetInvoicesByVanSaleOrdersAsync(
        IEnumerable<string> vanSaleOrders,
        CancellationToken cancellationToken = default)
    {
        var distinctVanSaleOrders = vanSaleOrders
            .Where(vanSaleOrder => !string.IsNullOrWhiteSpace(vanSaleOrder))
            .Select(vanSaleOrder => vanSaleOrder.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctVanSaleOrders.Count == 0)
            return [];

        await EnsureAuthenticatedAsync(cancellationToken);
        var allInvoices = new List<Invoice>();

        foreach (var chunk in distinctVanSaleOrders.Chunk(20))
        {
            var currentSession = _sessionId;
            var filter = string.Join(" or ", chunk.Select(vanSaleOrder => $"U_Van_saleorder eq '{vanSaleOrder.Replace("'", "''")}'"));
            var url = $"Invoices?$filter={filter}&$select=DocEntry,DocNum,DocDate,CardCode,CardName,DocTotal,DocCurrency,U_Van_saleorder&$top={chunk.Length}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={chunk.Length}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={chunk.Length}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to bulk get invoices by U_Van_saleorder: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to bulk get invoices by U_Van_saleorder: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var result = JsonSerializer.Deserialize<SAPResponse<Invoice>>(content);
            if (result?.Value is { Count: > 0 })
                allInvoices.AddRange(result.Value);
        }

        return allInvoices
            .Where(invoice => !string.IsNullOrWhiteSpace(invoice.U_Van_saleorder))
            .GroupBy(invoice => invoice.U_Van_saleorder!, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(invoice => invoice.DocEntry)
                .ThenByDescending(invoice => invoice.DocNum)
                .First())
            .ToList();
    }

    public Task<List<Invoice>> GetInvoiceHeadersByDocEntriesAsync(
        IEnumerable<int> docEntries,
        CancellationToken cancellationToken = default) =>
        GetInvoicesByDocEntriesAsync(
            docEntries,
            "$select=DocEntry,DocNum,DocDate,CardCode,CardName,DocTotal,DocCurrency,UserSign,DocumentStatus,Cancelled,DocumentLines",
            cancellationToken);

    public Task<List<Invoice>> GetPodInvoiceHeadersAsync(
        IEnumerable<int> docEntries,
        CancellationToken cancellationToken = default) =>
        GetInvoicesByDocEntriesAsync(docEntries, PodInvoiceHeaderSelect, cancellationToken);

    /// <summary>
    /// No DocumentLines. On 2026-12-22 the emailed POD report spent 30 of its 39 seconds reading 402
    /// credited invoices with lines nothing went on to use; 2,727 headers beside them took about one.
    /// </summary>
    private const string PodInvoiceHeaderSelect =
        "$select=DocEntry,DocNum,DocDate,CardCode,CardName,DocTotal,DocCurrency,UserSign";

    public Task<List<Invoice>> GetInvoiceDeliveryHeadersAsync(
        IEnumerable<int> docEntries,
        CancellationToken cancellationToken = default) =>
        // No DocumentLines: deciding whether and where to send an invoice needs none of them, and the
        // full document is read only once it is about to be rendered.
        GetInvoicesByDocEntriesAsync(docEntries, InvoiceDeliveryHeaderSelect, cancellationToken);

    private const string InvoiceDeliveryHeaderSelect =
        "$select=DocEntry,DocNum,DocDate,CardCode,CardName,NumAtCard,DocTotal,DocTotalFc,DocCurrency,Comments,U_Van_saleorder,Cancelled,CancelStatus,DocumentStatus";

    public async Task<List<Invoice>> GetInvoiceDeliveryHeadersAfterDocEntryAsync(
        int afterDocEntry,
        int top,
        CancellationToken cancellationToken = default)
    {
        var pageSize = Math.Clamp(top, 1, 500);
        return await GetInvoicePageAsync(
            $"Invoices?$filter=DocEntry gt {Math.Max(0, afterDocEntry)}&{InvoiceDeliveryHeaderSelect}&$orderby=DocEntry asc&$top={pageSize}",
            pageSize,
            $"invoice headers after DocEntry {afterDocEntry}",
            cancellationToken);
    }

    public async Task<int?> GetLatestInvoiceDocEntryAsync(CancellationToken cancellationToken = default)
    {
        var newest = await GetInvoicePageAsync(
            "Invoices?$select=DocEntry&$orderby=DocEntry desc&$top=1",
            1,
            "the newest invoice DocEntry",
            cancellationToken);

        return newest.Count == 0 ? null : newest[0].DocEntry;
    }

    /// <summary>One page of invoices, no paging: the caller's query already says how many it wants.</summary>
    private async Task<List<Invoice>> GetInvoicePageAsync(
        string url,
        int pageSize,
        string operation,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            // Without it the Service Layer pages at 20 whatever $top says.
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            operation,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();
            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"{operation} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to read {Operation}: {StatusCode} - {Error}", operation, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to read {operation}: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<SAPResponse<Invoice>>(content)?.Value ?? [];
    }

    public Task<List<Invoice>> GetInvoiceBalancesByDocEntriesAsync(
        IEnumerable<int> docEntries,
        CancellationToken cancellationToken = default) =>
        // No DocumentLines. A day's payment reads every invoice it settles, and the lines are most of
        // what each one weighs.
        GetInvoicesByDocEntriesAsync(
            docEntries,
            "$select=DocEntry,DocNum,CardCode,DocTotal,PaidToDate,DocCurrency,DocumentStatus,Cancelled",
            cancellationToken);

    private async Task<List<Invoice>> GetInvoicesByDocEntriesAsync(
        IEnumerable<int> docEntries,
        string selectClause,
        CancellationToken cancellationToken)
    {
        var distinctDocEntries = docEntries
            .Where(docEntry => docEntry > 0)
            .Distinct()
            .ToList();

        if (distinctDocEntries.Count == 0)
            return [];

        await EnsureAuthenticatedAsync(cancellationToken);
        var allInvoices = new List<Invoice>();

        foreach (var chunk in GetDocEntryQueryChunks(distinctDocEntries, selectClause))
        {
            var currentSession = _sessionId;
            var filter = string.Join(" or ", chunk.Select(docEntry => $"DocEntry eq {docEntry}"));
            var url = $"Invoices?$filter={filter}&{selectClause}&$top={chunk.Length}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={chunk.Length}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return request;
            }

            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"bulk invoice lookup for {chunk.Length} DocEntries",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();
                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"bulk invoice lookup for {chunk.Length} DocEntries after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to bulk get invoices by DocEntry: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to bulk get invoices by DocEntry: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var result = JsonSerializer.Deserialize<SAPResponse<Invoice>>(content);

            if (result?.Value is { Count: > 0 })
                allInvoices.AddRange(result.Value);
        }

        return allInvoices
            .GroupBy(invoice => invoice.DocEntry)
            .Select(group => group.First())
            .ToList();

        static IEnumerable<int[]> GetDocEntryQueryChunks(IReadOnlyList<int> values, string selectClause)
        {
            const int maxUrlLength = 1800;
            var baseUrlLength = "Invoices?$filter=".Length + "&".Length + selectClause.Length + "&$top=".Length;
            var currentChunk = new List<int>();
            var currentFilterLength = 0;

            foreach (var value in values)
            {
                var clauseLength = "DocEntry eq ".Length + value.ToString(CultureInfo.InvariantCulture).Length;
                var separatorLength = currentChunk.Count > 0 ? " or ".Length : 0;
                var nextChunkCount = currentChunk.Count + 1;
                var candidateUrlLength = baseUrlLength
                    + currentFilterLength
                    + separatorLength
                    + clauseLength
                    + nextChunkCount.ToString(CultureInfo.InvariantCulture).Length;

                if (candidateUrlLength > maxUrlLength && currentChunk.Count > 0)
                {
                    yield return [.. currentChunk];
                    currentChunk.Clear();
                    currentFilterLength = 0;
                    separatorLength = 0;
                }

                currentChunk.Add(value);
                currentFilterLength += separatorLength + clauseLength;
            }

            if (currentChunk.Count > 0)
            {
                yield return [.. currentChunk];
            }
        }
    }

    public async Task<List<Invoice>> GetInvoicesByCustomerAsync(
        string cardCode,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var safeCardCode = SanitizeODataValue(cardCode);
        var allInvoices = new List<Invoice>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"Invoices?$filter=CardCode eq '{safeCardCode}'&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}&{CustomerInvoiceSelect}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", "odata.maxpagesize=500");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get invoices for customer {CardCode}: {StatusCode} - {Error}", cardCode, response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get invoices: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<Invoice>>(valueArray.GetRawText()) ?? new List<Invoice>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allInvoices.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} invoices for customer {CardCode}", allInvoices.Count, cardCode);
        return allInvoices;
    }

    public async Task<List<Invoice>> GetInvoicesByCustomerAsync(
        string cardCode,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        return await GetInvoicesByCustomerAsync(
            cardCode,
            fromDate,
            toDate,
            includeDocumentLines: false,
            cancellationToken);
    }

    public async Task<List<Invoice>> GetInvoicesByCustomerAsync(
        string cardCode,
        DateTime fromDate,
        DateTime toDate,
        bool includeDocumentLines,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var safeCardCode = SanitizeODataValue(cardCode);
        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var select = includeDocumentLines ? CustomerInvoiceWithLinesSelect : CustomerInvoiceSelect;
        var allInvoices = new List<Invoice>();
        int skip = 0;
        var pageSize = includeDocumentLines ? 100 : 500;
        const int sapDefaultPageSize = 20;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"Invoices?$filter=CardCode eq '{safeCardCode}' and DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}&{select}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get invoices for customer {CardCode} in date range: {StatusCode} - {Error}", cardCode, response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get invoices: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<Invoice>>(valueArray.GetRawText()) ?? new List<Invoice>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allInvoices.AddRange(pageItems);
                skip += pageItems.Count;
                var hasNextLink = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                                  doc.RootElement.TryGetProperty("@odata.nextLink", out _);
                hasMore = hasNextLink ||
                          pageItems.Count == pageSize ||
                          pageItems.Count >= sapDefaultPageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} invoices for customer {CardCode} between {From} and {To}. IncludeDocumentLines={IncludeDocumentLines}",
            allInvoices.Count, cardCode, fromDateStr, toDateStr, includeDocumentLines);
        return allInvoices;
    }

    // One customer's invoices, which the till's Invoice history is read from.
    //
    // U_Van_saleorder is how that history finds the sale an invoice was posted for, and reprints from it with
    // the ZIMRA QR code and verification code. Without it every copy printed from the SAP invoice, with no
    // fiscal block.
    //
    // DocTotalFc is the total in the document's own currency: without it a ZiG invoice can only be listed
    // at its USD value (Common.Sales.TillInvoices). VatSumFc and PaidToDateFC are left out on purpose.
    // Both are in SAP's $metadata, but that does not prove Invoices accepts them, and a name it refuses
    // fails this read for every shop. SapDocumentQueryTests asks SAP; until it has, tax and paid are
    // converted at the invoice's own ratio of its two totals.
    private const string CustomerInvoiceSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocCurrency,DocTotal,DocTotalFc,PaidToDate,VatSum,DiscountPercent,TotalDiscount,Address,Address2,DocumentStatus,Cancelled,U_Van_saleorder";
    private const string CustomerInvoiceWithLinesSelect = CustomerInvoiceSelect + ",DocumentLines";

    // The paged invoice lists, and the van handset's invoice history. DocTotalFc gives that history a ZiG
    // invoice's rate (Common.Sales.SaleCredits.ForInvoicesInDollarsAsync); VatSumFc and PaidToDateFC are left
    // out for the reason given above.
    private const string PagedInvoiceSelect = "$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocCurrency,DocTotal,DocTotalFc,VatSum,DiscountPercent,TotalDiscount,Address,Address2,DocumentStatus,Cancelled,U_Van_saleorder";
    private const string PagedInvoiceWithLinesSelect = PagedInvoiceSelect + ",DocumentLines";

    /// <summary>Invoice header fields, plus lines when the caller needs them.</summary>
    // DocTotalFc is for the portal, which states a ZiG invoice in ZiG; PaidToDateFC is left out for the reason
    // given above CustomerInvoiceSelect.
    private const string InvoiceHeaderSelectFields = "DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocCurrency,DocTotal,DocTotalFc,PaidToDate,VatSum,DiscountPercent,TotalDiscount,Address,Address2,DocumentStatus,Cancelled";

    public Task<List<Invoice>> GetInvoicesByCustomersAsync(
        IEnumerable<string> cardCodes,
        DateTime fromDate,
        DateTime toDate,
        bool includeDocumentLines = false,
        CancellationToken cancellationToken = default) =>
        ReadInvoicesForCustomersAsync(
            cardCodes,
            $"DocDate ge '{fromDate:yyyy-MM-dd}' and DocDate le '{toDate:yyyy-MM-dd}'",
            includeDocumentLines,
            "invoices for customers over a date range",
            cancellationToken);

    public Task<List<Invoice>> GetOpenInvoicesByCustomersAsync(
        IEnumerable<string> cardCodes,
        CancellationToken cancellationToken = default) =>
        ReadInvoicesForCustomersAsync(
            cardCodes,
            // Cancelled is checked as well as the status: a cancelled invoice normally closes, but
            // the caller this replaced excluded cancellations explicitly and that should not become
            // an assumption about SAP's bookkeeping.
            "DocumentStatus eq 'bost_Open' and Cancelled eq 'tNO'",
            includeDocumentLines: false,
            "open invoices for customers",
            cancellationToken);

    /// <summary>
    /// Reads invoices for a set of customers in one walk per chunk of card codes.
    /// </summary>
    /// <remarks>
    /// Callers used to loop over customers and issue a paged walk each. One ORed CardCode filter
    /// covers the set instead, which for a report over thirty accounts is the difference between
    /// thirty sequential walks and one or two.
    /// </remarks>
    private async Task<List<Invoice>> ReadInvoicesForCustomersAsync(
        IEnumerable<string> cardCodes,
        string additionalFilter,
        bool includeDocumentLines,
        string operationDescription,
        CancellationToken cancellationToken)
    {
        var codes = cardCodes
            .Where(cardCode => !string.IsNullOrWhiteSpace(cardCode))
            .Select(cardCode => cardCode.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(cardCode => cardCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return [];
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        var selectFields = includeDocumentLines
            ? $"{InvoiceHeaderSelectFields},DocumentLines"
            : InvoiceHeaderSelectFields;

        // Lines multiply the payload, so a page carries fewer documents when they are asked for.
        var pageSize = includeDocumentLines ? 100 : 500;
        var invoices = new List<Invoice>();

        foreach (var chunk in codes.Chunk(CustomerFilterChunkSize))
        {
            var customerFilter = string.Join(
                " or ",
                chunk.Select(cardCode => $"CardCode eq '{SanitizeODataValue(cardCode)}'"));
            var filter = $"({customerFilter}) and {additionalFilter}";

            var skip = 0;
            while (true)
            {
                var url = $"Invoices?$filter={Uri.EscapeDataString(filter)}&$select={selectFields}"
                    + $"&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

                HttpRequestMessage CreateRequest()
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                    return request;
                }

                var currentSession = _sessionId;
                var response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"read {operationDescription} at skip {skip}",
                    cancellationToken);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    await HandleAuthFailureAsync(currentSession, cancellationToken);
                    response.Dispose();
                    response = await SendSapRequestWithTransientRetryAsync(
                        _httpClient,
                        CreateRequest,
                        HttpCompletionOption.ResponseContentRead,
                        $"read {operationDescription} at skip {skip} after SAP re-authentication",
                        cancellationToken);
                }

                using var responseOwner = response;

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogError(
                        "Failed to read {Operation}: {StatusCode} - {Error}",
                        operationDescription,
                        response.StatusCode,
                        errorContent);
                    throw new SapReadFailedException(response.StatusCode, $"Failed to read {operationDescription}: {response.StatusCode} - {errorContent}");
                }

                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                var page = JsonSerializer.Deserialize<SAPResponse<Invoice>>(content)?.Value ?? [];
                invoices.AddRange(page);

                if (page.Count < pageSize)
                {
                    break;
                }

                skip += page.Count;
            }
        }

        _logger.LogInformation(
            "Read {InvoiceCount} invoice(s) as {Operation} for {CustomerCount} customer(s)",
            invoices.Count,
            operationDescription,
            codes.Count);

        return invoices;
    }

    public async Task<List<IncomingPayment>> GetIncomingPaymentsByCustomersAsync(
        IEnumerable<string> cardCodes,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        var codes = cardCodes
            .Where(cardCode => !string.IsNullOrWhiteSpace(cardCode))
            .Select(cardCode => cardCode.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(cardCode => cardCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return [];
        }

        var payments = new List<IncomingPayment>();

        foreach (var chunk in codes.Chunk(CustomerFilterChunkSize))
        {
            var customerFilter = string.Join(
                " or ",
                chunk.Select(cardCode => $"CardCode eq '{SanitizeODataValue(cardCode)}'"));

            payments.AddRange(await ReadDocumentPagesAsync<IncomingPayment>(
                "IncomingPayments",
                $"({customerFilter}) and DocDate ge '{fromDate:yyyy-MM-dd}' and DocDate le '{toDate:yyyy-MM-dd}' and Cancelled eq 'tNO'",
                IncomingPaymentSelect,
                $"get incoming payments for {chunk.Length} customer(s)",
                cancellationToken));
        }

        return payments;
    }

    public async Task<List<int>> GetCancelledIncomingPaymentDocEntriesAsync(
        IEnumerable<string> cardCodes,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        var codes = cardCodes
            .Where(cardCode => !string.IsNullOrWhiteSpace(cardCode))
            .Select(cardCode => cardCode.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(cardCode => cardCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var docEntries = new List<int>();

        foreach (var chunk in codes.Chunk(CustomerFilterChunkSize))
        {
            var customerFilter = string.Join(
                " or ",
                chunk.Select(cardCode => $"CardCode eq '{SanitizeODataValue(cardCode)}'"));

            var cancelled = await ReadDocumentPagesAsync<IncomingPayment>(
                "IncomingPayments",
                $"({customerFilter}) and DocDate ge '{fromDate:yyyy-MM-dd}' and DocDate le '{toDate:yyyy-MM-dd}' and Cancelled eq 'tYES'",
                "$select=DocEntry",
                $"get cancelled incoming payments for {chunk.Length} customer(s)",
                cancellationToken);

            docEntries.AddRange(cancelled.Select(payment => payment.DocEntry));
        }

        return docEntries;
    }

    public async Task<List<Invoice>> GetInvoicesByDateRangeAsync(
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allInvoices = new List<Invoice>();
        int skip = 0;
        const int pageSize = 500;
        const int sapDefaultPageSize = 20;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"Invoices?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get invoices by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get invoices: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<Invoice>>(valueArray.GetRawText()) ?? new List<Invoice>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allInvoices.AddRange(pageItems);
                skip += pageItems.Count;
                var hasNextLink = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                                  doc.RootElement.TryGetProperty("@odata.nextLink", out _);
                hasMore = hasNextLink ||
                          pageItems.Count == pageSize ||
                          pageItems.Count >= sapDefaultPageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} invoices from SAP for date range {From} to {To}", allInvoices.Count, fromDateStr, toDateStr);
        return allInvoices;
    }

    public async Task<List<Invoice>> GetInvoiceHeadersByDateRangeAsync(
        DateTime fromDate,
        DateTime toDate,
        List<string>? excludeCardCodes = null,
        bool includeDocumentLines = false,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allInvoices = new List<Invoice>();
        int skip = 0;
        var pageSize = includeDocumentLines ? 100 : 500;
        bool hasMore = true;

        // Build filter with date range and optional CardCode exclusions
        var filter = $"DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'";
        if (excludeCardCodes?.Count > 0)
        {
            var exclusions = string.Join(" and ", excludeCardCodes.Select(c => $"CardCode ne '{c}'"));
            filter += $" and {exclusions}";
        }

        var selectFields = includeDocumentLines
            ? "DocEntry,DocNum,DocDate,CardCode,CardName,DocTotal,DocCurrency,UserSign,DocumentLines"
            : "DocEntry,DocNum,DocDate,CardCode,CardName,DocTotal,DocCurrency,UserSign";
        var select = $"$select={selectFields}";

        while (hasMore)
        {
            var url = $"Invoices?$filter={filter}&{select}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get invoice headers by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get invoices: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<Invoice>>(valueArray.GetRawText()) ?? new List<Invoice>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allInvoices.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} invoice headers from SAP for date range {From} to {To}", allInvoices.Count, fromDateStr, toDateStr);
        return allInvoices;
    }

    public async Task<List<Invoice>> GetPagedInvoicesAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var skip = (page - 1) * pageSize;
        var filter = $"$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";
        var url = $"Invoices?{filter}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get paged invoices: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get invoices: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<Invoice>>(content);

        return result?.Value ?? new List<Invoice>();
    }

    public async Task<List<Invoice>> GetPagedInvoicesByOffsetAsync(int skip, int pageSize, CancellationToken cancellationToken = default)
    {
        return await GetPagedInvoicesByOffsetAsync(skip, pageSize, null, null, null, null, null, cancellationToken: cancellationToken);
    }

    public async Task<List<Invoice>> GetPagedInvoicesByOffsetAsync(int skip, int pageSize, int? docNum = null, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool? vanSalesOnly = null, bool includeDocumentLines = false, CancellationToken cancellationToken = default, string? search = null, int? afterDocEntry = null)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filters = BuildInvoiceListFilters(docNum, cardCode, fromDate, toDate, vanSalesOnly, search);
        if (afterDocEntry is { } after)
            filters.Add($"DocEntry gt {after}");

        var filterClause = filters.Count > 0 ? $"$filter={string.Join(" and ", filters)}&" : "";
        var selectClause = includeDocumentLines ? PagedInvoiceWithLinesSelect : PagedInvoiceSelect;

        // Lines multiply the rows behind each invoice, so they are asked for in smaller bites. The
        // same 100 GetInvoiceHeadersByDateRangeAsync uses for the same reason.
        const int linesPageSize = 100;

        // SAP B1 Service Layer returns max 20 records per response by default.
        // We must loop using odata.nextLink to get all requested records.
        const int sapDefaultPageSize = 20;
        var allInvoices = new List<Invoice>();
        var currentSkip = skip;
        var remaining = pageSize;

        while (remaining > 0)
        {
            var requestTop = includeDocumentLines ? Math.Min(remaining, linesPageSize) : remaining;
            var url = $"Invoices?{filterClause}{selectClause}&$orderby=DocEntry desc&$top={requestTop}&$skip={currentSkip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={(includeDocumentLines ? linesPageSize : 500)}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return request;
            }

            // Through the transient retry: this is the read behind every invoice list, and on
            // 2026-08-15 one reset TLS handshake failed a customer's list outright ("Network error
            // connecting to SAP Service Layer") while the reads around it retried and carried on.
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"get invoices page at skip {currentSkip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"get invoices page at skip {currentSkip} after SAP re-authentication",
                    cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get paged invoices by offset: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get invoices: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<Invoice>>(valueArray.GetRawText()) ?? new List<Invoice>();

            if (pageItems.Count == 0)
                break;

            allInvoices.AddRange(pageItems);
            currentSkip += pageItems.Count;
            remaining -= pageItems.Count;

            // Check if SAP indicates more data via odata.nextLink
            var hasNextLink = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                              doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            // Stop if no more data: no nextLink AND returned fewer than SAP's page size
            if (!hasNextLink && pageItems.Count < sapDefaultPageSize)
                break;
        }

        return allInvoices;
    }

    public async Task<int> GetInvoicesCountAsync(int? docNum = null, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool? vanSalesOnly = null, CancellationToken cancellationToken = default, string? search = null)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filters = BuildInvoiceListFilters(docNum, cardCode, fromDate, toDate, vanSalesOnly, search);

        var url = "Invoices/$count";
        if (filters.Count > 0)
            url += "?$filter=" + string.Join(" and ", filters);

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to get invoices count, returning 0");
            return 0;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (int.TryParse(content.Trim(), out var count))
            return count;

        return 0;
    }

    public async Task<InvoiceListTotals> SummarizeInvoicesAsync(int? docNum, string? cardCode, DateTime? fromDate, DateTime? toDate,
        bool? vanSalesOnly, string? search, CancellationToken cancellationToken = default)
    {
        var filters = BuildInvoiceListFilters(docNum, cardCode, fromDate, toDate, vanSalesOnly, search);
        var filterStep = filters.Count == 0 ? string.Empty : $"filter({string.Join(" and ", filters)})/";

        var totalsUrl = "Invoices?$apply=" + Uri.EscapeDataString(
            filterStep + "aggregate(DocTotal with sum as Total,VatSum with sum as Vat,$count as Count)");
        decimal total = 0, vat = 0;
        var count = 0;
        using (var response = await SendDocumentReadAsync(totalsUrl, pageSize: null, "invoice totals", cancellationToken))
        {
            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (doc.RootElement.GetProperty("value").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } row)
            {
                total = row.TryGetProperty("Total", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetDecimal() : 0;
                vat = row.TryGetProperty("Vat", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0;
                count = row.TryGetProperty("Count", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
            }
        }

        // Distinct customers: SAP groups, this counts the groups. A page that brings no new code ends the
        // walk, so a Service Layer that ignored $skip could not loop.
        const int groupPage = 1000;
        var customers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var skip = 0; ; skip += groupPage)
        {
            var groupsUrl = "Invoices?$apply=" + Uri.EscapeDataString(filterStep + "groupby((CardCode))")
                + $"&$top={groupPage}&$skip={skip}";
            using var response = await SendDocumentReadAsync(groupsUrl, groupPage, "invoice customers", cancellationToken);
            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);

            var rows = 0;
            var added = 0;
            foreach (var row in doc.RootElement.GetProperty("value").EnumerateArray())
            {
                rows++;
                if (row.TryGetProperty("CardCode", out var code) && code.GetString() is { } cardCodeValue && customers.Add(cardCodeValue))
                    added++;
            }

            if (rows < groupPage || added == 0)
                break;
        }

        return new InvoiceListTotals(count, total, vat, customers.Count);
    }

    /// <summary>
    /// The invoice list's SAP conditions. The search is an exact doc number or text anywhere in the
    /// customer code or name, the way the page's quick filter read before it paged on the server.
    /// </summary>
    private static List<string> BuildInvoiceListFilters(int? docNum, string? cardCode, DateTime? fromDate, DateTime? toDate,
        bool? vanSalesOnly, string? search)
    {
        var filters = new List<string>();
        if (docNum.HasValue)
            filters.Add($"DocNum eq {docNum.Value}");
        if (!string.IsNullOrEmpty(cardCode))
            filters.Add($"CardCode eq '{SanitizeODataValue(cardCode)}'");
        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");
        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");
        if (vanSalesOnly.HasValue)
            filters.Add(vanSalesOnly.Value
                ? "(U_Van_saleorder ne null and U_Van_saleorder ne '')"
                : "(U_Van_saleorder eq null or U_Van_saleorder eq '')");
        if (!string.IsNullOrWhiteSpace(search))
        {
            // contains() is case-sensitive here and the Service Layer refuses tolower()/toupper(), so the
            // text is tried as typed, in capitals and in title case: codes are capitals, names mostly
            // title case or capitals. On the test company "kefalos" alone found none of 4,535 invoices.
            var term = search.Trim();
            var variants = new[]
                {
                    term,
                    term.ToUpperInvariant(),
                    System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(term.ToLowerInvariant())
                }
                .Distinct(StringComparer.Ordinal)
                .Select(SanitizeODataValue)
                .ToList();

            var clauses = variants
                .SelectMany(variant => new[] { $"contains(CardCode,'{variant}')", $"contains(CardName,'{variant}')" })
                .ToList();
            if (int.TryParse(term, out var searchDocNum))
                clauses.Insert(0, $"DocNum eq {searchDocNum}");
            filters.Add($"({string.Join(" or ", clauses)})");
        }

        return filters;
    }

    public async Task<Invoice?> GetInvoiceByVanSaleOrderAsync(
        string vanSaleOrder,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        // Query the Invoices entity directly by the U_Van_saleorder UDF (same pattern as the bulk
        // lookup in GetInvoicesByVanSaleOrdersAsync). Do NOT use SQLQueries('...')/List with a
        // SqlText body: the Service Layer executes the stored query text and ignores SqlText on
        // /List, which silently broke this duplicate check.
        var safeValue = SanitizeODataValue(vanSaleOrder);
        // PaidToDate is load-bearing, not decoration: it is what the per-sale posting service checks
        // before settling an adopted invoice, and Invoice.PaidToDate is a non-nullable decimal, so
        // leaving it out of the projection makes it deserialize as 0 and the guard read every invoice
        // as unpaid — which would settle an already-settled one a second time.
        var url = $"Invoices?$filter=U_Van_saleorder eq '{safeValue}' and Cancelled eq 'tNO'&$orderby=DocEntry desc&$top=1&$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocTotal,PaidToDate,DocCurrency,U_Van_saleorder";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to check invoice by U_Van_saleorder '{VanSaleOrder}': {StatusCode} - {Error}", vanSaleOrder, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to check invoice by U_Van_saleorder: {response.StatusCode} - {errorContent}");
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<Invoice>>(responseContent);
        return result?.Value?.FirstOrDefault();
    }

    #endregion

    #region Product/Item Operations

    public async Task<List<Item>> GetAllItemsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var items = new List<Item>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            // Get items that are inventory items (sales items)
            // ItemsGroupCode is asked for explicitly: leave it out and SAP simply omits it, the
            // property deserializes as null on every row, and everything downstream reads "no
            // group" rather than an error — which is how the Sales Analysis group filter came to
            // narrow against a column that was empty for every product.
            var endpoint = $"Items?$select=ItemCode,ItemName,BarCode,ItemType,ItemsGroupCode,ManageBatchNumbers,DefaultWarehouse,SalesUnit,U_ItemGroup&$filter=ItemType eq 'itItems' and Valid eq 'tYES'&$orderby=ItemCode&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get items: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get items: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            // Parse response and check for nextLink
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<Item>>(valueArray.GetRawText()) ?? new List<Item>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                items.AddRange(pageItems);
                _logger.LogDebug("Retrieved {PageCount} items at skip={Skip}, total: {Total}", pageItems.Count, skip, items.Count);
                skip += pageItems.Count;

                // Check for odata.nextLink to determine if there are more pages
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} items from SAP", items.Count);
        return items;
    }

    [Obsolete("Use GetPagedItemsInWarehouseAsync for UI/list paths. This full-fetch method scans all warehouse batches and must only be used by explicit background/export flows.", true)]
    public async Task<List<Item>> GetItemsInWarehouseAsync(
        string warehouseCode,
        CancellationToken cancellationToken = default)
    {
        // First get all batch numbers in the warehouse to identify which items have stock
        var batches = await GetAllBatchNumbersInWarehouseAsync(warehouseCode, cancellationToken);

        // Get unique item codes from batches
        var itemCodes = batches.Select(b => b.ItemCode).Where(c => !string.IsNullOrEmpty(c)).Distinct().ToList();

        return await GetStockItemsByCodesAsync(itemCodes!, cancellationToken);
    }

    public async Task<(List<Item> Items, bool HasMore)> GetPagedItemsInWarehouseAsync(
        string warehouseCode,
        int page,
        int pageSize,
        bool vanSaleOnly = false,
        CancellationToken cancellationToken = default)
    {
        var itemCodes = await GetAllItemCodesInWarehouseAsync(warehouseCode, cancellationToken);

        return await GetPagedItemsFromCodesAsync(itemCodes, warehouseCode, page, pageSize, vanSaleOnly, cancellationToken);
    }

    public async Task<(List<Item> Items, bool HasMore)> GetPagedItemsFromCodesAsync(
        IReadOnlyList<string> stockedItemCodes,
        string warehouseCode,
        int page,
        int pageSize,
        bool vanSaleOnly = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedPage = Math.Max(page, 1);
        var normalizedPageSize = Math.Max(pageSize, 1);
        var skip = (normalizedPage - 1) * normalizedPageSize;

        IReadOnlyList<string> itemCodes = stockedItemCodes;

        if (vanSaleOnly)
        {
            // Narrow before paging, so the page stays dense and HasMore counts approved items only.
            var approved = await GetVanSalesApprovedItemCodesAsync(cancellationToken);
            itemCodes = itemCodes.Where(approved.Contains).ToList();
        }

        if (itemCodes.Count == 0)
        {
            return ([], false);
        }

        var pageItemCodes = itemCodes
            .Skip(skip)
            .Take(normalizedPageSize)
            .ToList();

        var hasMore = skip + pageItemCodes.Count < itemCodes.Count;

        var items = await GetStockItemsByCodesAsync(pageItemCodes, cancellationToken);
        return (items, hasMore);
    }

    private async Task<List<string>> GetAllItemCodesInWarehouseAsync(
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        var cacheKey = BuildWarehouseItemCodesCacheKey(warehouseCode);
        if (_memoryCache.TryGetValue(cacheKey, out List<string>? cachedItemCodes) && cachedItemCodes is not null)
        {
            return cachedItemCodes;
        }

        return await WarehouseReadsInFlight.JoinAsync(cacheKey, async () =>
        {
            var itemCodes = await QueryAllItemCodesInWarehouseAsync(warehouseCode, CancellationToken.None);
            _memoryCache.Set(cacheKey, itemCodes, TimeSpan.FromMinutes(2));
            return itemCodes;
        }, cancellationToken);
    }

    private async Task<List<string>> QueryAllItemCodesInWarehouseAsync(
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var safeWarehouse = SanitizeSqlValue(warehouseCode);
        var sqlText = $@"SELECT DISTINCT T0.""ItemCode""
FROM OBTN T0
INNER JOIN OBTQ T1 ON T0.""AbsEntry"" = T1.""MdAbsEntry""
WHERE T1.""WhsCode"" = '{safeWarehouse}' AND T1.""Quantity"" > 0
ORDER BY T0.""ItemCode""";

        var queryCode = BuildContentAddressedQueryCode(
            $"WHS_ITEM_CODES_{warehouseCode.Replace("-", "_").Replace("/", "_").ToUpperInvariant()}",
            sqlText);

        await EnsureSqlQueryAsync(queryCode, $"Warehouse item codes for {warehouseCode}", sqlText, cancellationToken);

        var itemCodes = new List<string>();
        const int pageSize = 500;
        var skip = 0;

        while (true)
        {
            var url = skip == 0
                ? $"SQLQueries('{queryCode}')/List"
                : $"SQLQueries('{queryCode}')/List?$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return request;
            }

            var response = await SendStockRequestWithBudgetAsync(
                CreateRequest,
                $"read all item codes for warehouse {warehouseCode} from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendStockRequestWithBudgetAsync(
                    CreateRequest,
                    $"read all item codes for warehouse {warehouseCode} from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return [];
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError(
                    "Failed to get warehouse item codes for {Warehouse}: {StatusCode} - {Error}",
                    warehouseCode,
                    response.StatusCode,
                    errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get warehouse item codes: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pageItemCodes = ParseItemCodesFromSqlResult(content);
            if (pageItemCodes.Count == 0)
            {
                break;
            }

            itemCodes.AddRange(pageItemCodes);

            if (pageItemCodes.Count < pageSize)
            {
                break;
            }

            skip += pageItemCodes.Count;
        }

        return itemCodes
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string BuildWarehouseItemCodesCacheKey(string warehouseCode)
        => WarehouseItemCodesCacheKeyPrefix + warehouseCode.Trim().ToUpperInvariant();

    /// <summary>
    /// Reads the item codes a van may sell — the items flagged <c>U_VanSale = 'Yes'</c> on the item master,
    /// less item group 150.
    /// </summary>
    /// <remarks>
    /// This is an approval list, not a stock list: it says nothing about what is on the van. Callers
    /// intersect it with a warehouse's codes. The SQL is a fixed literal, so the content-addressed
    /// code resolves to one SQLQueries object that is created once and re-used, never per request.
    /// </remarks>
    public async Task<HashSet<string>> GetVanSalesApprovedItemCodesAsync(
        CancellationToken cancellationToken = default)
    {
        if (_memoryCache.TryGetValue(VanSalesApprovedItemCodesCacheKey, out HashSet<string>? cached)
            && cached is not null)
        {
            return cached;
        }

        var approved = await QueryVanSalesApprovedItemCodesAsync(cancellationToken);

        // An empty approval list is held briefly rather than for the usual quarter of an hour. Every
        // van sells nothing while it stands, so it is either a flag nobody has set yet or a mistake
        // someone is fixing right now — and in the second case a fifteen-minute cache means the fix
        // lands and the vans stay dead anyway. Long enough to blunt a retry storm, short enough that
        // putting the flag back in SAP is visibly the remedy.
        _memoryCache.Set(
            VanSalesApprovedItemCodesCacheKey,
            approved,
            approved.Count == 0 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(15));

        return approved;
    }

    private async Task<HashSet<string>> QueryVanSalesApprovedItemCodesAsync(
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        // Item group 150 never reaches a van, even when the item is flagged — SUP001 Superior White
        // carries U_VanSale = 'Yes' and is in that group. Excluded here rather than at each caller
        // because this list is the only thing the van app's product routes read.
        const string sqlText = @"SELECT T0.""ItemCode"", T0.""ItemName"", T0.""U_VanSale""
FROM OITM T0
WHERE T0.""U_VanSale"" = 'Yes'
AND T0.""ItmsGrpCod"" <> 150
ORDER BY T0.""ItemCode""";

        var queryCode = BuildContentAddressedQueryCode("VAN_SALE_ITEMS", sqlText);
        await EnsureSqlQueryAsync(queryCode, "Van sales approved items", sqlText, cancellationToken);

        var itemCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int pageSize = 500;
        var skip = 0;

        while (true)
        {
            var url = skip == 0
                ? $"SQLQueries('{queryCode}')/List"
                : $"SQLQueries('{queryCode}')/List?$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return request;
            }

            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read van sales approved item codes from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"read van sales approved item codes from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            // Not "no item is approved for van sale". The statement was just ensured to exist, so a
            // 404 means SAP no longer holds the query object this read names — another node redefining
            // it, or a create that did not take. Answering [] would intersect every warehouse page
            // down to nothing and hand back an HTTP 200: every van in the fleet empty, with no error
            // anywhere for a rep to report. Forget the verification so the next caller re-establishes
            // the query, and say what happened.
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                InvalidateSqlQueryVerification(queryCode);

                _logger.LogError(
                    "Van sales approval query '{QueryCode}' is missing from SAP; refusing to report an empty catalogue",
                    queryCode);

                throw new HttpRequestException(
                    $"The van sales approval list could not be read: SAP does not hold query '{queryCode}'.",
                    null,
                    HttpStatusCode.NotFound);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError(
                    "Failed to get van sales approved item codes: {StatusCode} - {Error}",
                    response.StatusCode,
                    errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get van sales approved item codes: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pageItemCodes = ParseItemCodesFromSqlResult(content);
            if (pageItemCodes.Count == 0)
            {
                break;
            }

            foreach (var itemCode in pageItemCodes)
            {
                itemCodes.Add(itemCode);
            }

            if (pageItemCodes.Count < pageSize)
            {
                break;
            }

            skip += pageItemCodes.Count;
        }

        _logger.LogInformation("Van sales approved catalogue holds {Count} items", itemCodes.Count);
        return itemCodes;
    }

    /// <summary>
    /// Reads valid inventory items by code, with the stock quantities the warehouse paths bind.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="GetItemsByCodesAsync"/>: this one restricts to
    /// <c>ItemType eq 'itItems' and Valid eq 'tYES'</c>, so it answers "which of these codes are
    /// live inventory items" rather than "read these codes". Callers resolving master data for a
    /// code the user already named want the other one, or an inactive item silently goes missing.
    /// </remarks>
    private async Task<List<Item>> GetStockItemsByCodesAsync(
        IEnumerable<string> itemCodes,
        CancellationToken cancellationToken)
    {
        var codes = itemCodes
            .Select(UomQuantityValidation.NormalizeItemCode)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return [];
        }

        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;
        var itemsByCode = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);

        foreach (var batch in codes.Chunk(ItemCodeBatchSize))
        {
            var safeItemCodes = batch.Select(SanitizeODataValue).ToList();
            var itemFilter = string.Join(" or ", safeItemCodes.Select(code => $"ItemCode eq '{code}'"));
            var endpoint = "Items?$select=ItemCode,ItemName,BarCode,ItemType,ItemsGroupCode,ManageBatchNumbers,DefaultWarehouse,SalesUnit,InventoryUOM,U_ItemGroup,QuantityOnStock,QuantityOrderedFromVendors,QuantityOrderedByCustomers"
                + $"&$filter=ItemType eq 'itItems' and Valid eq 'tYES' and ({itemFilter})"
                + $"&$top={batch.Length}";

            // Asking for forty codes is not asking for forty rows: without an explicit page size the
            // Service Layer answers with its default twenty and says nothing about the rest, so half
            // of every full batch used to go missing as though SAP did not hold those items.
            HttpRequestMessage CreateBatchRequest()
            {
                var batchRequest = new HttpRequestMessage(HttpMethod.Get, endpoint);
                batchRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                batchRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                batchRequest.Headers.Add("Prefer", $"odata.maxpagesize={batch.Length}");
                return batchRequest;
            }

            var response = await _httpClient.SendAsync(CreateBatchRequest(), cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response = await _httpClient.SendAsync(CreateBatchRequest(), cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get items by codes: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get items by codes: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var result = JsonSerializer.Deserialize<SAPResponse<Item>>(content);
            foreach (var item in result?.Value ?? [])
            {
                if (!string.IsNullOrWhiteSpace(item.ItemCode))
                {
                    itemsByCode[item.ItemCode] = item;
                }
            }
        }

        return codes
            .Where(itemsByCode.ContainsKey)
            .Select(code => itemsByCode[code])
            .OrderBy(item => item.ItemCode)
            .ToList();
    }

    private async Task<List<string>> GetPagedItemCodesInWarehouseAsync(
        string warehouseCode,
        int skip,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var safeWarehouse = SanitizeSqlValue(warehouseCode);
        var sqlText = $@"SELECT DISTINCT T0.""ItemCode""
FROM OBTN T0
INNER JOIN OBTQ T1 ON T0.""AbsEntry"" = T1.""MdAbsEntry""
WHERE T1.""WhsCode"" = '{safeWarehouse}' AND T1.""Quantity"" > 0
ORDER BY T0.""ItemCode""";

        var queryCode = BuildContentAddressedQueryCode(
            $"WHS_ITEM_CODES_{warehouseCode.Replace("-", "_").Replace("/", "_").ToUpperInvariant()}",
            sqlText);

        await EnsureSqlQueryAsync(queryCode, $"Paged item codes for {warehouseCode}", sqlText, cancellationToken);

        var url = skip == 0
            ? $"SQLQueries('{queryCode}')/List"
            : $"SQLQueries('{queryCode}')/List?$skip={skip}";

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            return request;
        }

        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"read item codes for warehouse {warehouseCode} from row {skip}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read item codes for warehouse {warehouseCode} from row {skip} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get paged item codes in warehouse {Warehouse}: {StatusCode} - {Error}",
                warehouseCode, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get paged item codes: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseItemCodesFromSqlResult(content);
    }

    private List<string> ParseItemCodesFromSqlResult(string jsonContent)
    {
        var itemCodes = new List<string>();

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (!doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                return itemCodes;
            }

            foreach (var item in valueArray.EnumerateArray())
            {
                if (!item.TryGetProperty("ItemCode", out var itemCodeElement))
                {
                    continue;
                }

                var itemCode = itemCodeElement.GetString();
                if (!string.IsNullOrWhiteSpace(itemCode))
                {
                    itemCodes.Add(itemCode);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse SQL result for paged warehouse item codes");
        }

        return itemCodes;
    }

    /// <summary>
    /// Reads one item from the item master.
    /// </summary>
    /// <remarks>
    /// Two things were wrong with this. It had no <c>$select</c>, so SAP returned the whole item —
    /// every price list under <c>ItemPrices</c>, a row per warehouse under
    /// <c>ItemWarehouseInfoCollection</c>, the UoM and packaging collections — into a flat model
    /// that binds 15 scalar fields. And it was uncached while being called per item in a loop on
    /// the sales order path, so a multi-line order re-read the same items every time.
    /// </remarks>
    public async Task<Item?> GetItemByCodeAsync(
        string itemCode,
        CancellationToken cancellationToken = default)
    {
        var normalizedItemCode = UomQuantityValidation.NormalizeItemCode(itemCode)
            ?? throw new ArgumentException("Item code is required.", nameof(itemCode));

        var cacheKey = $"{ItemCacheKeyPrefix}{normalizedItemCode}";
        if (_memoryCache.TryGetValue(cacheKey, out Item? cachedItem) && cachedItem is not null)
        {
            return cachedItem;
        }

        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var safeItemCode = SanitizeODataValue(normalizedItemCode);
        var url = $"Items('{safeItemCode}')?{ItemSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get item {ItemCode}: {StatusCode} - {Error}", itemCode, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get item: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var item = JsonSerializer.Deserialize<Item>(content);

        if (item is not null)
        {
            _memoryCache.Set(cacheKey, item, ItemCacheLifetime);
        }

        return item;
    }

    private const string ItemVatGroupsCacheKey = "sap:item-vat-groups";

    /// <inheritdoc />
    public async Task<Dictionary<string, string>> GetItemVatGroupsAsync(
        CancellationToken cancellationToken = default)
    {
        if (_memoryCache.TryGetValue(ItemVatGroupsCacheKey, out Dictionary<string, string>? cached) && cached is not null)
        {
            return cached;
        }

        var master = await ReadItemTaxMasterAsync(throwOnFailedPage: false, cancellationToken);
        return VatGroupsOf(master);
    }

    /// <inheritdoc />
    public Task<Dictionary<string, SapItemTaxMaster>> RefreshItemTaxMasterAsync(CancellationToken cancellationToken = default)
        => ReadItemTaxMasterAsync(throwOnFailedPage: true, cancellationToken);

    private static Dictionary<string, string> VatGroupsOf(Dictionary<string, SapItemTaxMaster> master)
        => master.ToDictionary(pair => pair.Key, pair => pair.Value.VatGroup, StringComparer.OrdinalIgnoreCase);

    private async Task<Dictionary<string, SapItemTaxMaster>> ReadItemTaxMasterAsync(
        bool throwOnFailedPage,
        CancellationToken cancellationToken)
    {
        var masterByCode = new Dictionary<string, SapItemTaxMaster>(StringComparer.OrdinalIgnoreCase);
        const int pageSize = 200;
        var skip = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var endpoint =
                $"Items?$select=ItemCode,SalesVATGroup,ForeignName&$filter=ItemType eq 'itItems' and Valid eq 'tYES'" +
                $"&$orderby=ItemCode&$top={pageSize}&$skip={skip}";

            var requestSession = _sessionId;

            HttpRequestMessage CreateRequest(string? sessionId)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                request.Headers.Add("Cookie", $"B1SESSION={sessionId}");

                // $top alone does not lift the Service Layer's ~20-row default page, and the truncation
                // is silent — a lease would simply be missing most of the catalogue.
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return request;
            }

            var response = await _httpClient.SendAsync(CreateRequest(requestSession), cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(requestSession, cancellationToken);
                response = await _httpClient.SendAsync(CreateRequest(_sessionId), cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                if (throwOnFailedPage)
                {
                    throw new InvalidOperationException(
                        $"SAP refused item VAT groups at row {skip}: {(int)response.StatusCode} {response.StatusCode} - {errorContent}");
                }

                _logger.LogWarning(
                    "Failed to read item VAT groups from SAP: {StatusCode} - {Error}",
                    response.StatusCode,
                    errorContent);
                break;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var page = JsonSerializer.Deserialize<SAPResponse<Item>>(content)?.Value ?? [];

            foreach (var item in page)
            {
                var code = UomQuantityValidation.NormalizeItemCode(item.ItemCode);

                // A blank VAT group is left out rather than defaulted. The handset then refuses that
                // item by name instead of stamping a receipt with a tax the item may not attract.
                if (code is null || string.IsNullOrWhiteSpace(item.VatGroup))
                {
                    continue;
                }

                masterByCode[code] = new SapItemTaxMaster(item.VatGroup.Trim(), item.ForeignName?.Trim());
            }

            if (page.Count < pageSize)
            {
                break;
            }

            skip += pageSize;
        }

        // Item VAT groups change about as often as the price book, and a stale entry is caught by the
        // handset's own gate, so this is cached hard rather than re-read per lease.
        _memoryCache.Set(ItemVatGroupsCacheKey, VatGroupsOf(masterByCode), TimeSpan.FromHours(6));

        return masterByCode;
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, Item>> GetItemsByCodesAsync(
        IEnumerable<string> itemCodes,
        CancellationToken cancellationToken = default)
    {
        var itemsByCode = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);

        var codes = itemCodes
            .Select(UomQuantityValidation.NormalizeItemCode)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return itemsByCode;
        }

        // Shares GetItemByCodeAsync's entries, so a document whose items were read one at a time
        // earlier in the request costs nothing here, and what this reads is there for later.
        var uncachedCodes = new List<string>();
        foreach (var code in codes)
        {
            if (_memoryCache.TryGetValue($"{ItemCacheKeyPrefix}{code}", out Item? cachedItem) && cachedItem is not null)
            {
                itemsByCode[code] = cachedItem;
            }
            else
            {
                uncachedCodes.Add(code);
            }
        }

        if (uncachedCodes.Count == 0)
        {
            return itemsByCode;
        }

        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        foreach (var batch in uncachedCodes.Chunk(ItemCodeBatchSize))
        {
            var itemFilter = string.Join(
                " or ",
                batch.Select(code => $"ItemCode eq '{SanitizeODataValue(code)}'"));
            var endpoint = $"Items?{ItemSelect}&$filter=({itemFilter})&$top={batch.Length}";

            HttpRequestMessage CreateBatchRequest()
            {
                var batchRequest = new HttpRequestMessage(HttpMethod.Get, endpoint);
                batchRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                batchRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                batchRequest.Headers.Add("Prefer", $"odata.maxpagesize={batch.Length}");
                return batchRequest;
            }

            try
            {
                var response = await _httpClient.SendAsync(CreateBatchRequest(), cancellationToken);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    await HandleAuthFailureAsync(currentSession, cancellationToken);
                    response = await _httpClient.SendAsync(CreateBatchRequest(), cancellationToken);
                }

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogWarning(
                        "Failed to read {Count} items by code: {StatusCode} - {Error}",
                        batch.Length,
                        response.StatusCode,
                        errorContent);
                    continue;
                }

                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                var result = JsonSerializer.Deserialize<SAPResponse<Item>>(content);

                foreach (var item in result?.Value ?? [])
                {
                    if (string.IsNullOrWhiteSpace(item.ItemCode))
                    {
                        continue;
                    }

                    itemsByCode[item.ItemCode] = item;
                    _memoryCache.Set($"{ItemCacheKeyPrefix}{item.ItemCode}", item, ItemCacheLifetime);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A batch that fails leaves its codes unresolved rather than failing the caller:
                // this reads master data callers treat as best-effort, and the per-code path it
                // replaced degraded the same way.
                _logger.LogWarning(ex, "Failed to read a batch of {Count} items by code", batch.Length);
            }
        }

        return itemsByCode;
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, string?>> GetItemNamesAsync(
        IEnumerable<string> itemCodes,
        CancellationToken cancellationToken = default)
    {
        var codes = itemCodes
            .Select(UomQuantityValidation.NormalizeItemCode)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var namesByCode = codes.ToDictionary(
            code => code,
            _ => (string?)null,
            StringComparer.OrdinalIgnoreCase);

        if (codes.Count == 0)
            return namesByCode;

        // Names are re-read for every line each time someone opens a document, so the same handful
        // of codes comes back around constantly. Only the codes this process has not resolved yet
        // reach SAP.
        var unresolved = new List<string>(codes.Count);
        foreach (var code in codes)
        {
            if (_memoryCache.TryGetValue($"{ItemNameCacheKeyPrefix}{code}", out string? cachedName) &&
                !string.IsNullOrWhiteSpace(cachedName))
            {
                namesByCode[code] = cachedName;
            }
            else
            {
                unresolved.Add(code);
            }
        }

        if (unresolved.Count == 0)
            return namesByCode;

        try
        {
            await EnsureAuthenticatedAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The caller can live without the names; it cannot live with an exception.
            _logger.LogWarning(ex, "Could not reach SAP to resolve {RequestedCount} item names", unresolved.Count);
            return namesByCode;
        }

        foreach (var chunk in unresolved.Chunk(40))
        {
            try
            {
                var itemFilter = string.Join(
                    " or ",
                    chunk.Select(code => $"ItemCode eq '{SanitizeODataValue(code)}'"));
                var endpoint =
                    $"Items?$select=ItemCode,ItemName&$filter=({itemFilter})&$top={chunk.Length}";

                var requestSession = _sessionId;

                HttpRequestMessage CreateRequest(string? sessionId)
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                    request.Headers.Add("Cookie", $"B1SESSION={sessionId}");
                    // $top alone does not lift the Service Layer's ~20-row default page, so a chunk
                    // of 40 came back half-answered and the rest of the names silently stayed blank.
                    request.Headers.Add("Prefer", $"odata.maxpagesize={chunk.Length}");
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    return request;
                }

                var response = await _httpClient.SendAsync(CreateRequest(requestSession), cancellationToken);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    await HandleAuthFailureAsync(requestSession, cancellationToken);
                    response = await _httpClient.SendAsync(CreateRequest(_sessionId), cancellationToken);
                }

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogWarning(
                        "Failed to bulk-fetch item names: {StatusCode} - {Error}",
                        response.StatusCode,
                        errorContent);
                    continue;
                }

                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                var result = JsonSerializer.Deserialize<SAPResponse<Item>>(content);
                foreach (var item in result?.Value ?? [])
                {
                    var resolvedCode = UomQuantityValidation.NormalizeItemCode(item.ItemCode);
                    if (resolvedCode is null)
                        continue;

                    namesByCode[resolvedCode] = item.ItemName;

                    // Only a name that came back is worth keeping. A code SAP had no answer for may
                    // be a transient gap rather than a missing item, and caching the blank would
                    // hold the bare code in front of the reader for the whole lifetime.
                    if (!string.IsNullOrWhiteSpace(item.ItemName))
                    {
                        _memoryCache.Set(
                            $"{ItemNameCacheKeyPrefix}{resolvedCode}",
                            item.ItemName,
                            ItemCacheLifetime);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to bulk-fetch item names for {Count} items", chunk.Length);
            }
        }

        return namesByCode;
    }

    public async Task<List<BatchNumber>> GetBatchNumbersForItemInWarehouseAsync(
        string itemCode,
        string warehouseCode,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        // Argument checks only: both values are bound rather than written into the SQL. Kept ahead
        // of the try, where a blank or suspicious code has always surfaced as an ArgumentException.
        _ = SanitizeSqlValue(itemCode);
        _ = SanitizeSqlValue(warehouseCode);

        try
        {
            // SAP's "no matching records" answer comes back from here as an empty list.
            var rows = await ExecuteStockSqlQueryWithBudgetAsync(
                ItemBatchesQueryCode,
                "Batches for an item in a warehouse",
                ItemBatchesSql,
                BuildItemWarehouseParameters(itemCode, warehouseCode),
                $"read batch numbers for {itemCode} in warehouse {warehouseCode}",
                cancellationToken);

            return MapBatchNumberRows(rows, warehouseCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (TimeoutException)
        {
            // The read ran out its budget. Left as itself rather than wrapped, like every other
            // stock read's budget, so SapFailureClassifier and the callers can tell "SAP did not
            // answer in time" from "SAP answered with an error".
            throw;
        }
        catch (Exception ex)
        {
            // There is no second source for a warehouse's batch quantities. BatchNumberDetails,
            // which this used to fall back to, carries neither a warehouse nor a quantity — see
            // the committed $metadata — so every row it returned arrived with a null batch number
            // and a quantity of zero, and a read that had merely failed was reported to the
            // operator as an item with nothing left in the warehouse.
            throw new InvalidOperationException(
                $"Could not read the batches of {itemCode} in warehouse {warehouseCode}.", ex);
        }
    }

    internal const string ItemBatchesQueryCode = "ITEM_BATCHES_V1";

    /// <summary>
    /// The batches of one item in one warehouse, with both bound as parameters.
    /// </summary>
    /// <remarks>
    /// Same statement as the one it replaces, with the two literals turned into
    /// <c>:itemCode</c> and <c>:whsCode</c>. Three things were wrong with that one. Its code was
    /// <c>ITEM_BATCHES_{item}_{whs}</c>, so the first read of each pair minted a permanent SQLQueries
    /// object — a 30–43s POST against the oversized OUQR, on an invoice's validation path. It had no
    /// budget, so a hung read held one of the process's SAP slots for the five-minute client timeout.
    /// And it asked for one page with no <c>Prefer: odata.maxpagesize</c>, so SAP's default of 20
    /// rows cut an item with more batches than that short without saying so.
    /// The parameterised SQL path pages until SAP stops sending a nextLink.
    /// The per-pair objects already minted stay behind; SQLQueries DELETE does not work here.
    /// </remarks>
    internal static readonly string ItemBatchesSql = $"""
SELECT T0."ItemCode", T0."DistNumber" as "BatchNum", {SapSqlAmount.Column("T1", "Quantity")}, T1."WhsCode", T0."ExpDate", T0."MnfDate", T0."InDate", T0."Notes"
FROM OBTN T0 INNER JOIN OBTQ T1 ON T0."AbsEntry" = T1."MdAbsEntry"
WHERE T0."ItemCode" = :itemCode AND T1."WhsCode" = :whsCode AND T1."Quantity" > 0
ORDER BY T0."DistNumber"
""";

    /// <summary>
    /// Maps batch rows field for field as <see cref="ParseBatchNumbersFromSqlResult"/> maps JSON:
    /// <c>InStock</c> ahead of <c>Quantity</c>, dates left as the strings SAP sent, and the
    /// warehouse taken from the caller rather than the row.
    /// </summary>
    internal static List<BatchNumber> MapBatchNumberRows(
        IEnumerable<IReadOnlyDictionary<string, object?>> rows,
        string warehouseCode) =>
        rows.Select(row => new BatchNumber
        {
            ItemCode = RowString(row, "ItemCode"),
            ItemName = RowString(row, "ItemName"),
            BatchNum = RowString(row, "BatchNum"),
            Quantity = row.TryGetValue("InStock", out _) ? SapSqlAmount.Read(row, "InStock")
                     : SapSqlAmount.Read(row, "Quantity"),
            Warehouse = warehouseCode,
            ExpiryDate = RowString(row, "ExpDate"),
            ManufacturingDate = RowString(row, "MnfDate"),
            AdmissionDate = RowString(row, "InDate"),
            Notes = RowString(row, "Notes")
        }).ToList();

    /// <summary>
    /// The batches of several items in one warehouse, read together: the rows
    /// <see cref="GetBatchNumbersForItemInWarehouseAsync"/> returns for each of them, in one read per
    /// <see cref="ItemSetBatchesSlotCount"/> items. Null while this process has not yet confirmed the
    /// query exists in SAP.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why.</b> A till sale is checked against SAP before it is taken, and the check read each batch
    /// line's batches on its own, one after another, with the customer waiting. Each read is quick: on
    /// 2026-12-07 the per-item read answered in 54 ms at the median and 113 ms at p95. But any SAP read
    /// can take about six seconds instead (that day's longest was 6.4 s), and the sale pays for every read
    /// it makes. In the API logs for 23 Nov to 6 Dec, 600 of the 889 till sales that took over five seconds
    /// finished between 6.0 and 7.75 s. Fewer reads per sale means fewer chances of that.
    /// </para>
    /// <para>
    /// <b>Bound, not written in.</b> One parameter cannot carry an <c>IN</c> list (see
    /// <see cref="BuildSalesOrderLineUomHistorySql"/>), so the codes go into a fixed number of
    /// single-value slots, OR'd. Spare slots are bound to the empty string, which no item code equals.
    /// The text never changes, so this is one query object in SAP, not one per set of items.
    /// </para>
    /// <para>
    /// <b>Null rather than a wait.</b> The first time this query is ever created is a POST of 30 to 40
    /// seconds against SAP's oversized query table, and a till sale must not wait for that. So when this
    /// process has not confirmed the query exists, the call returns null at once and the caller reads each
    /// item as before. The query is checked, or created, in the background. If that fails, no further
    /// attempt is made for <see cref="ItemSetBatchesRetryAfter"/>, so a statement SAP refuses is not
    /// re-POSTed on every sale.
    /// </para>
    /// </remarks>
    public async Task<List<BatchNumber>?> TryGetBatchNumbersForItemSetAsync(
        IReadOnlyCollection<string> itemCodes,
        string warehouseCode,
        CancellationToken cancellationToken = default)
    {
        var codes = itemCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (codes.Count == 0)
        {
            return [];
        }

        // Argument checks only, as in the per-item read: every value is bound.
        foreach (var code in codes)
        {
            _ = SanitizeSqlValue(code);
        }

        _ = SanitizeSqlValue(warehouseCode);

        if (!IsSqlQueryVerified(ItemSetBatchesQueryCode, ItemSetBatchesSql))
        {
            StartItemSetBatchesProvisioning();
            return null;
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        try
        {
            var batches = new List<BatchNumber>();
            foreach (var chunk in codes.Chunk(ItemSetBatchesSlotCount))
            {
                var rows = await ExecuteStockSqlQueryWithBudgetAsync(
                    ItemSetBatchesQueryCode,
                    ItemSetBatchesQueryName,
                    ItemSetBatchesSql,
                    BuildItemSetBatchesParameters(chunk, warehouseCode),
                    $"read batch numbers for {chunk.Length} items in warehouse {warehouseCode}",
                    cancellationToken);

                batches.AddRange(MapBatchNumberRows(rows, warehouseCode));
            }

            return batches;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            // Left as themselves, as the per-item read leaves them.
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not read the batches of {codes.Count} items in warehouse {warehouseCode}.", ex);
        }
    }

    /// <summary>
    /// Checks, or creates, the item-set batch query without anyone waiting on it.
    /// </summary>
    /// <remarks>
    /// Shares <see cref="EnsureSqlQueryAsync"/>'s single run with any other caller, so concurrent sales
    /// start one probe between them. The retry hold lives in the shared memory cache rather than on this
    /// client, which is created per request.
    /// </remarks>
    private void StartItemSetBatchesProvisioning()
    {
        if (_memoryCache.TryGetValue(ItemSetBatchesRetryHoldCacheKey, out _))
        {
            return;
        }

        _ = ProvisionAsync();

        async Task ProvisionAsync()
        {
            try
            {
                await EnsureAuthenticatedAsync(CancellationToken.None);
                await EnsureSqlQueryAsync(
                    ItemSetBatchesQueryCode, ItemSetBatchesQueryName, ItemSetBatchesSql, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _memoryCache.Set(ItemSetBatchesRetryHoldCacheKey, true, ItemSetBatchesRetryAfter);
                _logger.LogWarning(ex,
                    "Could not set up SAP query {QueryCode}; documents read their batches one item at a time, and it is tried again in {RetryAfter}",
                    ItemSetBatchesQueryCode,
                    ItemSetBatchesRetryAfter);
            }
        }
    }

    internal const string ItemSetBatchesQueryCode = "ITEMSET_BATCHES_V1";

    private const string ItemSetBatchesQueryName = "Batches for items in a warehouse";

    internal const string ItemSetBatchesRetryHoldCacheKey = "SAP_ItemSetBatches_RetryHold";

    /// <summary>How long a failed setup of the item-set batch query waits before it is tried again.</summary>
    internal static readonly TimeSpan ItemSetBatchesRetryAfter = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How many item codes one item-set batch read carries. Changing it changes the statement, which
    /// is then re-created under the same code.
    /// </summary>
    internal const int ItemSetBatchesSlotCount = 20;

    /// <summary>
    /// <see cref="ItemBatchesSql"/> for up to <see cref="ItemSetBatchesSlotCount"/> items at once, with
    /// the item code added to the ordering so each item's batches come back together.
    /// </summary>
    internal static readonly string ItemSetBatchesSql = $"""
SELECT T0."ItemCode", T0."DistNumber" as "BatchNum", {SapSqlAmount.Column("T1", "Quantity")}, T1."WhsCode", T0."ExpDate", T0."MnfDate", T0."InDate", T0."Notes"
FROM OBTN T0 INNER JOIN OBTQ T1 ON T0."AbsEntry" = T1."MdAbsEntry"
WHERE ({BuildItemSetBatchesItemPredicate()}) AND T1."WhsCode" = :whsCode AND T1."Quantity" > 0
ORDER BY T0."ItemCode", T0."DistNumber"
""";

    private static string BuildItemSetBatchesItemPredicate() =>
        string.Join(
            " OR ",
            Enumerable
                .Range(1, ItemSetBatchesSlotCount)
                .Select(slot => $@"T0.""ItemCode"" = :{ItemSetBatchesSlotName(slot)}"));

    private static string ItemSetBatchesSlotName(int slot) => $"i{slot:D2}";

    /// <summary>
    /// Binds one chunk of codes across the fixed slots, the spare ones to a value no item code equals,
    /// so a short chunk matches exactly what a full one would.
    /// </summary>
    internal static Dictionary<string, string> BuildItemSetBatchesParameters(
        IReadOnlyList<string> itemCodes,
        string warehouseCode)
    {
        var parameters = new Dictionary<string, string>(ItemSetBatchesSlotCount + 1);
        for (var slot = 1; slot <= ItemSetBatchesSlotCount; slot++)
        {
            parameters[ItemSetBatchesSlotName(slot)] = slot <= itemCodes.Count ? itemCodes[slot - 1] : string.Empty;
        }

        parameters["whsCode"] = warehouseCode;
        return parameters;
    }

    /// <summary>
    /// The batches backing <paramref name="itemCodes"/> in one warehouse.
    /// </summary>
    /// <param name="itemCodes">The item codes to report batches for. Others are filtered out.</param>
    /// <param name="warehouseCode">The warehouse whose batch quantities are wanted.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <param name="allowCachedSnapshot">
    /// Answer from a recent whole-warehouse read instead of querying for these codes.
    /// <para>
    /// Off by default, and it must stay off wherever the answer authorises a stock movement —
    /// validation and transfer allocation read live because a two-minute-old quantity there is a
    /// document that cannot post. It is for the display paths, where it is the difference between a
    /// catalogue that loads and one a rep gives up on: the per-code path buckets by item-code prefix
    /// and issues one query per family <em>per page</em>, so walking a van's catalogue costs dozens
    /// of round trips that between them fetch the same warehouse the snapshot fetches once.
    /// </para>
    /// </param>
    public async Task<List<BatchNumber>> GetBatchNumbersForItemsInWarehouseAsync(
        IEnumerable<string> itemCodes,
        string warehouseCode,
        bool allowCachedSnapshot = false,
        CancellationToken cancellationToken = default)
    {
        var codes = itemCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return [];
        }

        if (allowCachedSnapshot)
        {
            var snapshot = await GetWarehouseBatchSnapshotAsync(warehouseCode, cancellationToken);
            var wanted = new HashSet<string>(codes, StringComparer.OrdinalIgnoreCase);

            return snapshot
                .Where(batch => !string.IsNullOrWhiteSpace(batch.ItemCode) && wanted.Contains(batch.ItemCode))
                .ToList();
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        // Argument check only: the warehouse is bound rather than written into the SQL. Kept so a
        // blank or suspicious code still surfaces as an ArgumentException, as it always has.
        _ = SanitizeSqlValue(warehouseCode);

        // One read per item-code family rather than per requested set or per code — see
        // SqlItemCodePrefixCover. Each returns every batch in the family, filtered below. Warehouse
        // and family are both bound, so every read runs the one stored query: see
        // WarehouseItemBatchesSql.
        var batches = new List<BatchNumber>();
        foreach (var prefix in SqlItemCodePrefixCover.Cover(codes))
        {
            var rows = await ExecuteStockSqlQueryWithBudgetAsync(
                WarehouseItemBatchesQueryCode,
                "Batches for an item family in a warehouse",
                WarehouseItemBatchesSql,
                BuildWarehouseItemFamilyParameters(warehouseCode, prefix),
                $"read batch numbers for {prefix} items in warehouse {warehouseCode}",
                cancellationToken);

            var family = MapBatchNumberRows(rows, warehouseCode);
            batches.AddRange(family);

            _logger.LogInformation(
                "Retrieved {Count} batches of {Prefix} items from warehouse {Warehouse}",
                family.Count,
                prefix,
                warehouseCode);
        }

        var requested = new HashSet<string>(codes, StringComparer.OrdinalIgnoreCase);
        return batches
            .Where(batch => !string.IsNullOrWhiteSpace(batch.ItemCode) && requested.Contains(batch.ItemCode))
            .ToList();
    }

    internal const string WarehouseItemBatchesQueryCode = "WHS_BATCHES_PREFIX_V1";

    /// <summary>
    /// The batches of one item-code family in one warehouse, with both bound as parameters.
    /// </summary>
    /// <remarks>
    /// Same statement as the one it replaces, with the two literals turned into <c>:whsCode</c> and
    /// <c>:prefix</c>. That one ran under <c>WHS_BATCHES_{warehouse}_{fingerprint}</c>, the
    /// fingerprint taken over text that held the warehouse and the family, so the first read of each
    /// warehouse and family pair created a permanent SQLQueries object: a 47–50 s POST against the
    /// oversized OUQR, on the path of transfer posting and stock validation. From 30 Nov to 7 Dec
    /// 2026 it was most of every transfer conversion or approval that took over 50 s, eight of 49,
    /// while each later read of the same pair took 0.1 s. Dozens of warehouses times dozens of
    /// families is thousands of pairs, so the stalls were never going to stop. The objects already
    /// created stay behind; SQLQueries DELETE does not work here.
    ///
    /// <para>
    /// A bound prefix across a join has been slow before: the merchandiser's OITM/ITM1 join under
    /// <c>ItemCode LIKE :prefix</c> took 46–93 s per family on the test company (see
    /// <c>MerchandiserItemSql</c>). This one keeps the shape of statements that run fast bound in
    /// production: <see cref="ItemBatchesSql"/> binds the warehouse across the same OBTN/OBTQ join,
    /// and <see cref="BatchSearchSql"/> binds a <c>LIKE</c> across the same three tables. Its
    /// timings show under <c>WHS_BATCHES_PREFIX_V1</c> on the call-timings page.
    /// </para>
    ///
    /// <para>
    /// The code stays in the <c>WHS_BATCHES</c> read family (<see cref="SAPSettings.ReadFamilies"/>),
    /// as the per-pair codes were. The bound values travel in the URL, so the stuck-read hold still
    /// tells one warehouse's read from another's.
    /// </para>
    /// </remarks>
    internal static readonly string WarehouseItemBatchesSql = $"""
SELECT T0."ItemCode", T2."ItemName", T0."DistNumber" as "BatchNum", {SapSqlAmount.Column("T1", "Quantity", "InStock")}, T1."WhsCode",
T0."ExpDate", T0."MnfDate", T0."InDate", T0."Notes"
FROM OBTN T0 INNER JOIN OBTQ T1 ON T0."AbsEntry" = T1."MdAbsEntry"
INNER JOIN OITM T2 ON T0."ItemCode" = T2."ItemCode"
WHERE T1."WhsCode" = :whsCode AND T1."Quantity" > 0 AND T0."ItemCode" LIKE :prefix
ORDER BY T0."ItemCode", T0."DistNumber"
""";

    /// <summary>
    /// Binds one read's warehouse and family for <see cref="WarehouseItemBatchesSql"/>, the family as
    /// the <c>LIKE</c> pattern the literal used to spell out.
    /// </summary>
    internal static Dictionary<string, string> BuildWarehouseItemFamilyParameters(string warehouseCode, string prefix) =>
        new()
        {
            ["whsCode"] = warehouseCode,
            [SqlItemCodePrefixQuery.PrefixParameter] = $"{prefix}%"
        };

    internal List<BatchNumber> ParseBatchNumbersFromSqlResult(string jsonContent, string warehouseCode)
    {
        var batches = new List<BatchNumber>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var batch = new BatchNumber
                    {
                        ItemCode = item.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null,
                        ItemName = item.TryGetProperty("ItemName", out var iname) ? iname.GetString() : null,
                        BatchNum = item.TryGetProperty("BatchNum", out var bn) ? bn.GetString() : null,
                        Quantity = item.TryGetProperty("InStock", out _) ? SapSqlAmount.Read(item, "InStock")
                                 : SapSqlAmount.Read(item, "Quantity"),
                        Warehouse = warehouseCode,
                        ExpiryDate = item.TryGetProperty("ExpDate", out var exp) ? exp.GetString() : null,
                        ManufacturingDate = item.TryGetProperty("MnfDate", out var mnf) ? mnf.GetString() : null,
                        AdmissionDate = item.TryGetProperty("InDate", out var ind) ? ind.GetString() : null,
                        Notes = item.TryGetProperty("Notes", out var notes) ? notes.GetString() : null
                    };
                    batches.Add(batch);
                }
            }
        }
        catch (Exception ex) when (ex is not SapAmountFormatException)
        {
            _logger.LogWarning(ex, "Failed to parse SQL result for batch numbers");
        }
        return batches;
    }

    public async Task<List<BatchSearchResult>> SearchBatchesByBatchNumberAsync(
        string searchTerm,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var trimmedSearchTerm = searchTerm.Trim();
        if (string.IsNullOrWhiteSpace(trimmedSearchTerm))
        {
            return [];
        }

        await EnsureSqlQueryAsync(
            BatchSearchQueryCode,
            "Batch search by batch number",
            BatchSearchSql,
            cancellationToken);

        var parameterQuery = BuildSqlParameterQueryString(
            BuildBatchSearchParameters(trimmedSearchTerm));

        return await ExecuteBatchSearchQueryAsync(BatchSearchQueryCode, parameterQuery, cancellationToken);
    }

    /// <summary>V2: its quantity comes back as text. See <see cref="StockQueryPrefix"/> for why the code moved.</summary>
    private const string BatchSearchQueryCode = "BATCH_SEARCH_V2";

    /// <summary>
    /// The search term arrives bound rather than interpolated, so one query object serves every
    /// search instead of one per distinct term typed.
    /// </summary>
    /// <remarks>
    /// This was the worst of the remaining OUQR leaks: the term is free text from a user, so the
    /// content-addressed code it used to produce had no bound at all, and a SQLQueries object
    /// cannot practically be deleted once created.
    ///
    /// <para>
    /// The case fold this replaced — <c>UPPER(T0."DistNumber") LIKE '%TERM%'</c> — cannot be bound.
    /// SAP rejects a parameter compared against a function-wrapped column at create, with
    /// <c>701 Invalid parameterized expression 'UPPER(T0."DistNumber")LIKE:searchTerm'</c>, and
    /// <c>'%' || :term || '%'</c> is out for the same reason <c>||</c> always is. Matching the
    /// column bare against the term upper-cased, lower-cased and exactly as typed is what is left.
    /// It covers every batch number stored in one case, and a mixed-case one whenever the user types
    /// it as stored — measured against live, 824 of 66,984 batch numbers are not already upper-case,
    /// so that is the population this narrows for. Confirmed no slower than the literal it replaces.
    /// </para>
    /// </remarks>
    internal static readonly string BatchSearchSql = $"""
SELECT T0."AbsEntry" as "BatchEntryId", T0."ItemCode", T2."ItemName", T0."DistNumber" as "BatchNum", {SapSqlAmount.Column("T1", "Quantity")}, T1."WhsCode" as "WarehouseCode", T0."Status", T0."ExpDate", T0."MnfDate", T0."InDate", T0."Notes"
FROM OBTN T0 INNER JOIN OBTQ T1 ON T0."AbsEntry" = T1."MdAbsEntry"
INNER JOIN OITM T2 ON T0."ItemCode" = T2."ItemCode"
WHERE T1."Quantity" > 0
  AND (T0."DistNumber" LIKE :upperTerm OR T0."DistNumber" LIKE :lowerTerm OR T0."DistNumber" LIKE :exactTerm)
ORDER BY T0."DistNumber", T0."ItemCode", T1."WhsCode"
""";

    /// <summary>
    /// Binds one search's term for <see cref="BatchSearchSql"/> in the three cases it matches on,
    /// wildcarded for the contains match the statement used to spell out.
    /// </summary>
    /// <remarks>
    /// A <c>%</c> or <c>_</c> the user typed still reaches SAP as a wildcard, exactly as it did when
    /// the term was interpolated into the literal.
    /// </remarks>
    internal static Dictionary<string, string> BuildBatchSearchParameters(string searchTerm)
    {
        var trimmed = searchTerm.Trim();
        return new Dictionary<string, string>
        {
            ["upperTerm"] = $"%{trimmed.ToUpperInvariant()}%",
            ["lowerTerm"] = $"%{trimmed.ToLowerInvariant()}%",
            ["exactTerm"] = $"%{trimmed}%"
        };
    }

    public async Task UpdateBatchStatusAsync(int batchEntryId, string status, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var patchPayload = JsonSerializer.Serialize(new
        {
            Status = BatchStatusValues.ToSapValue(status)
        });

        var httpRequest = CreateSapJsonRequest(HttpMethod.Patch, $"BatchNumberDetails({batchEntryId})", patchPayload);
        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            httpRequest = CreateSapJsonRequest(HttpMethod.Patch, $"BatchNumberDetails({batchEntryId})", patchPayload);
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            var sapError = ExtractSAPErrorMessage(errorContent) ?? errorContent;
            _logger.LogError(
                "Failed to update batch {BatchEntryId} status to {Status}: {StatusCode} - {Error}",
                batchEntryId,
                status,
                response.StatusCode,
                sapError);
            throw new Exception($"Failed to update batch status: {(int)response.StatusCode} - {sapError}");
        }

        _logger.LogInformation(
            "Updated batch {BatchEntryId} status to {Status}",
            batchEntryId,
            status);
    }

    private async Task<List<BatchSearchResult>> ExecuteBatchSearchQueryAsync(
        string queryCode,
        string parameterQuery,
        CancellationToken cancellationToken)
    {
        var results = new List<BatchSearchResult>();
        var skip = 0;
        const int pageSize = 500;
        const int maxResults = 100;
        var hasMore = true;

        while (hasMore && results.Count < maxResults)
        {
            var url = $"SQLQueries('{queryCode}')/List?{parameterQuery}$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                return request;
            }

            var currentSession = _sessionId;
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"search batches with SQL query '{queryCode}' from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"search batches with SQL query '{queryCode}' from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                break;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError(
                    "Failed to search batches with query {QueryCode}: {StatusCode} - {Error}",
                    queryCode,
                    response.StatusCode,
                    content);
                throw new SapReadFailedException(response.StatusCode, $"Failed to search batches: {response.StatusCode} - {content}");
            }

            var pageResults = ParseBatchSearchResultsFromSqlResult(content);
            results.AddRange(pageResults);

            using var doc = JsonDocument.Parse(content);
            hasMore = (doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                       doc.RootElement.TryGetProperty("@odata.nextLink", out _)) &&
                      pageResults.Count > 0;

            if (hasMore)
            {
                skip += pageSize;
            }
        }

        return results
            .GroupBy(result => new { result.BatchEntryId, result.WarehouseCode })
            .Select(group => group.First())
            .Take(maxResults)
            .ToList();
    }

    private List<BatchSearchResult> ParseBatchSearchResultsFromSqlResult(string jsonContent)
    {
        var results = new List<BatchSearchResult>();

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (!doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                return results;
            }

            foreach (var item in valueArray.EnumerateArray())
            {
                var result = new BatchSearchResult
                {
                    BatchEntryId = item.TryGetProperty("BatchEntryId", out var batchEntryId) ? batchEntryId.GetInt32() : 0,
                    ItemCode = item.TryGetProperty("ItemCode", out var itemCode) ? itemCode.GetString() ?? string.Empty : string.Empty,
                    ItemName = item.TryGetProperty("ItemName", out var itemName) ? itemName.GetString() : null,
                    BatchNumber = item.TryGetProperty("BatchNum", out var batchNum) ? batchNum.GetString() ?? string.Empty : string.Empty,
                    WarehouseCode = item.TryGetProperty("WarehouseCode", out var warehouseCode)
                        ? warehouseCode.GetString() ?? string.Empty
                        : item.TryGetProperty("WhsCode", out var legacyWarehouseCode)
                            ? legacyWarehouseCode.GetString() ?? string.Empty
                            : string.Empty,
                    Quantity = SapSqlAmount.Read(item, "Quantity"),
                    Status = item.TryGetProperty("Status", out var status)
                        ? BatchStatusValues.ToLabel(status.ToString())
                        : BatchStatusValues.ToLabel(null),
                    ExpiryDate = item.TryGetProperty("ExpDate", out var expiryDate) ? expiryDate.GetString() : null,
                    ManufacturingDate = item.TryGetProperty("MnfDate", out var manufacturingDate) ? manufacturingDate.GetString() : null,
                    AdmissionDate = item.TryGetProperty("InDate", out var admissionDate) ? admissionDate.GetString() : null,
                    Notes = item.TryGetProperty("Notes", out var notes) ? notes.GetString() : null
                };

                if (result.BatchEntryId > 0 && !string.IsNullOrWhiteSpace(result.BatchNumber))
                {
                    results.Add(result);
                }
            }
        }
        catch (Exception ex) when (ex is not SapAmountFormatException)
        {
            _logger.LogWarning(ex, "Failed to parse SQL result for batch search");
        }

        return results;
    }

    public Task<List<BatchNumber>> GetAllBatchNumbersInWarehouseAsync(
        string warehouseCode,
        CancellationToken cancellationToken = default) =>
        ReadAllBatchNumbersInWarehouseAsync(warehouseCode, displayOnly: false, cancellationToken);

    /// <param name="warehouseCode">The warehouse to read.</param>
    /// <param name="displayOnly">
    /// The answer only feeds a screen: see <see cref="SapRequestMarks.MarkDisplayOnly"/>. Never for a read
    /// that allocates or validates stock, which must reach SAP whoever else is stuck on the same URL.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    private async Task<List<BatchNumber>> ReadAllBatchNumbersInWarehouseAsync(
        string warehouseCode,
        bool displayOnly,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var queryCode = $"{WarehouseBatchesQueryPrefix}{warehouseCode.Replace("-", "_").ToUpperInvariant()}";

        // SQL query to get all batch numbers in a warehouse. One literal, so the codemod and the test
        // that keep decimals out of the select list can see where the list ends.
        var safeWarehouse = SanitizeSqlValue(warehouseCode);
        var sqlText = $@"SELECT T0.""ItemCode"", T2.""ItemName"", T0.""DistNumber"" as ""BatchNum"", {SapSqlAmount.Column("T1", "Quantity", "InStock")}, T1.""WhsCode"",
T0.""ExpDate"", T0.""MnfDate"", T0.""InDate"", T0.""Notes""
FROM OBTN T0 INNER JOIN OBTQ T1 ON T0.""AbsEntry"" = T1.""MdAbsEntry""
INNER JOIN OITM T2 ON T0.""ItemCode"" = T2.""ItemCode""
WHERE T1.""WhsCode"" = '{safeWarehouse}' AND T1.""Quantity"" > 0
ORDER BY T0.""ItemCode"", T0.""DistNumber""";

        // Create the SQL query
        await EnsureSqlQueryAsync(queryCode, $"Batches in {warehouseCode}", sqlText, cancellationToken);

        // Execute the query and retrieve results
        return await ExecuteBatchQueryAsync(queryCode, warehouseCode, cancellationToken, displayOnly);
    }

    private async Task<List<BatchNumber>> ExecuteBatchQueryAsync(
        string queryCode,
        string warehouseCode,
        CancellationToken cancellationToken,
        bool displayOnly = false)
    {
        var batches = new List<BatchNumber>();
        var skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"SQLQueries('{queryCode}')/List?$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                if (displayOnly)
                {
                    SapRequestMarks.MarkDisplayOnly(request);
                }

                return request;
            }

            var currentSession = _sessionId;
            var response = await SendStockRequestWithBudgetAsync(
                CreateRequest,
                $"read batch numbers for warehouse {warehouseCode} from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendStockRequestWithBudgetAsync(
                    CreateRequest,
                    $"read batch numbers for warehouse {warehouseCode} from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            // Not "the warehouse holds no batches". A query with no rows answers 200 with an empty
            // value array, and this loop ends on the absence of a nextLink — so a 404 is never how
            // either the end of the results or an empty result arrives. It means SAP no longer holds
            // the query object this read names, moments after it was ensured to exist.
            //
            // Breaking here returned whatever had been read so far as though it were the whole
            // warehouse: empty on the first page, truncated on a later one. Both understate stock,
            // and neither leaves an error for anyone to act on — a batch quantity that goes missing
            // reads downstream as an item nobody is carrying.
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                InvalidateSqlQueryVerification(queryCode);

                _logger.LogError(
                    "Batch query '{QueryCode}' for warehouse {Warehouse} is missing from SAP at row {Skip}; "
                        + "refusing to report {Count} batches as the whole warehouse",
                    queryCode,
                    warehouseCode,
                    skip,
                    batches.Count);

                throw new HttpRequestException(
                    $"The batches in warehouse {warehouseCode} could not be read: SAP does not hold query '{queryCode}'.",
                    null,
                    HttpStatusCode.NotFound);
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Failed to get batch numbers in warehouse {Warehouse}: {StatusCode} - {Error}",
                    warehouseCode, response.StatusCode, content);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get batch numbers: {response.StatusCode} - {content}");
            }

            var pageBatches = ParseBatchNumbersFromSqlResult(content, warehouseCode);
            batches.AddRange(pageBatches);

            // Check if there are more pages
            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (hasMore)
            {
                skip += pageSize;
            }

            _logger.LogInformation("Retrieved {PageCount} batches from warehouse {Warehouse}, total: {Total}",
                pageBatches.Count, warehouseCode, batches.Count);
        }

        return batches;
    }

    /// <summary>
    /// Gets available serial numbers for an item in a specific warehouse.
    /// Uses SQL query via SAP Service Layer to query OSRN/OSRQ tables.
    /// </summary>
    /// <remarks>
    /// Any failure — including the read running out its budget — is logged and answered as an empty
    /// list, as it always has been. See <see cref="ItemSerialsSql"/> for the query itself.
    /// </remarks>
    public async Task<List<SerialNumber>> GetSerialNumbersForItemInWarehouseAsync(
        string itemCode,
        string warehouseCode,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        // Argument checks only: both values are bound rather than written into the SQL. Kept ahead
        // of the try, where a blank or suspicious code has always surfaced as an ArgumentException.
        _ = SanitizeSqlValue(itemCode);
        _ = SanitizeSqlValue(warehouseCode);

        try
        {
            var rows = await ExecuteStockSqlQueryWithBudgetAsync(
                ItemSerialsQueryCode,
                "Serials for an item in a warehouse",
                ItemSerialsSql,
                BuildItemWarehouseParameters(itemCode, warehouseCode),
                $"read serial numbers for {itemCode} in warehouse {warehouseCode}",
                cancellationToken);

            return MapSerialNumberRows(rows, warehouseCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get serial numbers for item {ItemCode} in warehouse {Warehouse}", itemCode, warehouseCode);
            return new List<SerialNumber>();
        }
    }

    internal const string ItemSerialsQueryCode = "ITEM_SERIALS_V1";

    /// <summary>
    /// The serial numbers of one item in one warehouse, with both bound as parameters.
    /// </summary>
    /// <remarks>
    /// Same statement as the one it replaces, with the two literals turned into
    /// <c>:itemCode</c> and <c>:whsCode</c>. The code used to be <c>ITEM_SERIALS_{item}_{whs}</c>,
    /// which minted a permanent SQLQueries object — a 30–43s POST against the oversized OUQR — the
    /// first time each pair was read. The objects already minted that way stay behind; SQLQueries
    /// DELETE does not work on this server.
    ///
    /// <para>
    /// The column list is corrected, not only bound. The statement it replaces selected
    /// <c>T0."IntrSerial"</c>, which OSRN does not have: SAP refused the create with error 703
    /// ("Column '"IntrSerial"' from table 'OSRN' not exist", KEFALOS_TEST_3, 2026-09-18), so every
    /// serial read failed and the catch below answered it as "no serials". The internal serial
    /// number is <c>DistNumber</c> — what <c>SerialNumberDetails.SerialNumber</c> maps to, and what
    /// posting already falls back to — and <c>SystemSerialNumber</c> on a document line is
    /// <c>SysNumber</c> (<c>SerialNumberDetails.SystemNumber</c>), not the row id <c>AbsEntry</c>.
    /// </para>
    /// </remarks>
    internal static readonly string ItemSerialsSql = $"""
SELECT T0."ItemCode", T0."DistNumber", {SapSqlAmount.Column("T1", "Quantity")}, T1."WhsCode", T0."SysNumber" as "SystemNumber", T0."DistNumber" as "InternalSerialNumber", T0."MnfSerial" as "ManufacturerSerialNumber"
FROM OSRN T0 INNER JOIN OSRQ T1 ON T0."AbsEntry" = T1."MdAbsEntry"
WHERE T0."ItemCode" = :itemCode AND T1."WhsCode" = :whsCode AND T1."Quantity" > 0
ORDER BY T0."DistNumber"
""";

    /// <summary>
    /// Maps <see cref="ItemSerialsSql"/> rows, field for field as the JSON parser this replaced did.
    /// The warehouse comes from the caller, not the row.
    /// </summary>
    internal static List<SerialNumber> MapSerialNumberRows(
        IEnumerable<IReadOnlyDictionary<string, object?>> rows,
        string warehouseCode) =>
        rows.Select(row => new SerialNumber
        {
            ItemCode = RowString(row, "ItemCode"),
            DistNumber = RowString(row, "DistNumber"),
            Quantity = SapSqlAmount.Read(row, "Quantity"),
            WhsCode = warehouseCode,
            SystemNumber = row.TryGetValue("SystemNumber", out var systemNumber)
                ? Convert.ToInt32(systemNumber, CultureInfo.InvariantCulture)
                : 0,
            InternalSerialNumber = RowString(row, "InternalSerialNumber"),
            ManufacturerSerialNumber = RowString(row, "ManufacturerSerialNumber")
        }).ToList();

    private static Dictionary<string, string> BuildItemWarehouseParameters(string itemCode, string warehouseCode) =>
        new()
        {
            ["itemCode"] = itemCode,
            ["whsCode"] = warehouseCode
        };

    private static string? RowString(IReadOnlyDictionary<string, object?> row, string column) =>
        row.TryGetValue(column, out var value) ? value as string : null;

    /// <summary>
    /// Runs a parameterised stock read under <see cref="SAPSettings.StockSqlRequestTimeoutSeconds"/>,
    /// raising a <see cref="TimeoutException"/> when that budget — and only that budget — runs out.
    /// </summary>
    /// <remarks>
    /// The same deadline <see cref="SendStockRequestWithBudgetAsync"/> puts on a single request,
    /// here over every page, retry and re-authentication of one read, so a hung read gives its SAP
    /// slot back in a minute rather than holding it for the five-minute client timeout. Caller
    /// cancellation still surfaces as an <see cref="OperationCanceledException"/>.
    ///
    /// <para>
    /// Its expiry also counts as a circuit-breaker failure, as the stock budget's does: every page
    /// request carries the budget as its breaker deadline, and the budget can only cut short the
    /// attempt in flight, so one expiry is one failure.
    /// </para>
    ///
    /// <para>
    /// The query object is provisioned before the clock starts. The code is fixed, so this is a
    /// memoised no-op after the first call in a process and a cheap GET after the first on a server;
    /// only the very first ever is the slow POST, and cutting that off part-way would leave SAP
    /// committing an object the next caller then tries to create again.
    /// </para>
    /// </remarks>
    private async Task<List<Dictionary<string, object?>>> ExecuteStockSqlQueryWithBudgetAsync(
        string queryCode,
        string queryName,
        string sqlText,
        IReadOnlyDictionary<string, string> parameters,
        string operation,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = Math.Clamp(_settings.StockSqlRequestTimeoutSeconds, 5, 300);

        return await ExecuteSqlQueryUnderBudgetAsync(
            queryCode,
            queryName,
            sqlText,
            parameters,
            TimeSpan.FromSeconds(timeoutSeconds),
            budgetCountsAsSapFailure: true,
            $"SAP stock read exceeded its {timeoutSeconds}-second budget ({operation}).",
            cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Unlike a stock read, this budget running out is not counted as a circuit-breaker failure. A
    /// stock read that SAP takes and never answers is the outage the breaker exists for. A single
    /// stuck report read is weaker evidence: the customer statement's reads answer in under a second
    /// almost every time, yet at least two in twelve sat out the full five minutes in early November
    /// 2026. Counting those would let a few statements open the breaker and refuse every posting for
    /// the break duration — the same reasoning that keeps the price-list budget out of it. The caller
    /// decides what a timeout means, and may retry.
    /// </remarks>
    public async Task<List<Dictionary<string, object?>>> ExecuteParameterisedSqlQueryWithBudgetAsync(
        string queryCode,
        string queryName,
        string sqlText,
        IReadOnlyDictionary<string, string> parameters,
        TimeSpan budget,
        CancellationToken cancellationToken = default)
        => await ExecuteSqlQueryUnderBudgetAsync(
            queryCode,
            queryName,
            sqlText,
            parameters,
            budget,
            budgetCountsAsSapFailure: false,
            $"SAP did not answer SQL query '{queryCode}' within {budget.TotalSeconds:0} seconds.",
            cancellationToken);

    /// <summary>
    /// Runs one parameterised read, every page, retry and re-authentication of it, under a single
    /// deadline, and turns that deadline running out — and only that — into a
    /// <see cref="TimeoutException"/>. Caller cancellation still surfaces as an
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <remarks>
    /// The query object is provisioned before the clock starts. The code is fixed, so this is a
    /// memoised no-op after the first call in a process and a cheap GET after the first on a server;
    /// only the very first ever is the slow POST, and cutting that off part-way would leave SAP
    /// committing an object the next caller then tries to create again.
    /// </remarks>
    private async Task<List<Dictionary<string, object?>>> ExecuteSqlQueryUnderBudgetAsync(
        string queryCode,
        string queryName,
        string sqlText,
        IReadOnlyDictionary<string, string> parameters,
        TimeSpan budget,
        bool budgetCountsAsSapFailure,
        string timeoutMessage,
        CancellationToken cancellationToken)
    {
        await EnsureSqlQueryAsync(queryCode, queryName, sqlText, cancellationToken);

        // Kept apart from the caller's token, as in SendStockRequestWithBudgetAsync, so the breaker
        // can read it as the budget alone.
        using var deadline = new CancellationTokenSource(budget, _timeProvider);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        try
        {
            return await ExecuteRawSqlQueryAsync(
                queryCode,
                queryName,
                sqlText,
                parameters,
                timeoutSource.Token,
                breakerDeadline: budgetCountsAsSapFailure ? deadline.Token : null);
        }
        catch (OperationCanceledException ex) when (
            !cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException(timeoutMessage, ex);
        }
    }

    #endregion

    #region Price Operations

    // Legacy hardcoded price list constants - deprecated in favor of dynamic price lists
    [Obsolete("Use GetPricesByPriceListAsync instead")]
    private const int UsdPriceList = 13;
    [Obsolete("Use GetPricesByPriceListAsync instead")]
    private const int ZigPriceList = 12;
    [Obsolete("Use GetPricesByPriceListAsync instead")]
    private const string PriceQueryCode = "SHOP_PRICES_V2";

    [Obsolete("Use GetPricesByPriceListAsync with specific price list number instead")]
    public async Task<List<ItemPriceDto>> GetItemPricesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;


        // Create and execute the SQL query
        var sqlText = $@"SELECT T1.""ItemCode"", T1.""ItemName"", {SapSqlAmount.Column("T0", "Price")}, 'USD' AS ""Currency"" FROM ITM1 T0 INNER JOIN OITM T1 ON T0.""ItemCode"" = T1.""ItemCode"" WHERE T0.""PriceList"" = 13 AND T0.""Price"" > 0 UNION ALL SELECT T1.""ItemCode"", T1.""ItemName"", {SapSqlAmount.Column("T0", "Price")}, 'ZIG' AS ""Currency"" FROM ITM1 T0 INNER JOIN OITM T1 ON T0.""ItemCode"" = T1.""ItemCode"" WHERE T0.""PriceList"" = 12 AND T0.""Price"" > 0";

        await EnsureSqlQueryAsync(PriceQueryCode, "Shop Item Prices", sqlText, cancellationToken);

        var prices = await ExecuteSqlQueryAsync(PriceQueryCode, cancellationToken);

        _logger.LogInformation("Retrieved {Count} item prices from SAP", prices.Count);
        return prices;
    }

    [Obsolete("Use GetItemPriceFromListAsync with specific price list number instead")]
    public async Task<List<ItemPriceDto>> GetItemPriceByCodeAsync(string itemCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var queryCode = $"SHOP_PRICE_{itemCode.Replace("-", "_").ToUpperInvariant()}";


        // Create item-specific query
        var safeItem = SanitizeSqlValue(itemCode);
        var sqlText = $@"SELECT T1.""ItemCode"", T1.""ItemName"", {SapSqlAmount.Column("T0", "Price")}, 'USD' AS ""Currency"" FROM ITM1 T0 INNER JOIN OITM T1 ON T0.""ItemCode"" = T1.""ItemCode"" WHERE T0.""PriceList"" = 13 AND T0.""Price"" > 0 AND T1.""ItemCode"" = '{safeItem}' UNION ALL SELECT T1.""ItemCode"", T1.""ItemName"", {SapSqlAmount.Column("T0", "Price")}, 'ZIG' AS ""Currency"" FROM ITM1 T0 INNER JOIN OITM T1 ON T0.""ItemCode"" = T1.""ItemCode"" WHERE T0.""PriceList"" = 12 AND T0.""Price"" > 0 AND T1.""ItemCode"" = '{safeItem}'";

        await EnsureSqlQueryAsync(queryCode, $"Price for {itemCode}", sqlText, cancellationToken);

        var prices = await ExecuteSqlQueryAsync(queryCode, cancellationToken);

        return prices;
    }

    /// <summary>
    /// Makes sure <paramref name="queryCode"/> exists on SAP with exactly <paramref name="sqlText"/>,
    /// doing no write at all when it is already correct.
    /// </summary>
    /// <remarks>
    /// Reads against SQLQueries stay in the tens of milliseconds even on a bloated OUQR, while POST
    /// and PATCH degrade into tens of seconds. Checking first therefore turns the steady state —
    /// the query is already there from a previous call — into a cheap GET.
    /// </remarks>
    /// <summary>
    /// Guarantees that SAP holds <paramref name="sqlText"/> under <paramref name="queryCode"/>,
    /// creating or repairing the query object when it does not.
    /// </summary>
    /// <remarks>
    /// The existence probe is skipped once this process has already established the pairing — see
    /// <see cref="IsSqlQueryVerified"/>. Nothing in this application writes a SQL query except this
    /// method, and the codes are content-addressed, so a confirmed pairing cannot go stale on its
    /// own. Without the memo every SQL-backed call cost a GET before its execute, which for the
    /// typical single-page report or stock query doubled the SAP round-trips.
    ///
    /// <para>
    /// Callers that arrive together before the pairing is established share one probe and one
    /// create (<see cref="SqlQueryProvisioning"/>). Each used to run its own: a first POST against
    /// the oversized OUQR takes 30 to 40 seconds, so the second caller's probe still found nothing,
    /// its POST met "entry already exists", and it PATCHed the object the first had just written.
    /// The shared run ignores any one caller's token, as a stock read's provisioning already sat
    /// outside its budget: a create cut off part-way leaves SAP committing an object the next
    /// caller then tries to create again.
    /// </para>
    /// </remarks>
    private async Task EnsureSqlQueryAsync(string queryCode, string queryName, string sqlText, CancellationToken cancellationToken)
    {
        if (IsSqlQueryVerified(queryCode, sqlText))
        {
            return;
        }

        await SqlQueryProvisioning.JoinAsync(
            $"{queryCode}|{ComputeSqlFingerprint(sqlText)}",
            async () =>
            {
                await ProvisionSqlQueryAsync(queryCode, queryName, sqlText, CancellationToken.None);
                return true;
            },
            cancellationToken);
    }

    /// <summary>The probe, and the create or repair it calls for, behind <see cref="EnsureSqlQueryAsync"/>.</summary>
    private async Task ProvisionSqlQueryAsync(string queryCode, string queryName, string sqlText, CancellationToken cancellationToken)
    {
        // A run that finished just before this one started has already done the work.
        if (IsSqlQueryVerified(queryCode, sqlText))
        {
            return;
        }

        var existingSqlText = await TryGetSqlQueryTextAsync(queryCode, cancellationToken);

        if (existingSqlText is not null && SqlTextsAreEquivalent(existingSqlText, sqlText))
        {
            _logger.LogDebug("Reusing existing SAP SQL query '{QueryCode}'", queryCode);
            MarkSqlQueryVerified(queryCode, sqlText);
            return;
        }

        if (existingSqlText is not null)
        {
            // Same code, different text: either a fingerprint collision or the statement was edited.
            // Repair it so the caller never executes someone else's SQL.
            _logger.LogInformation(
                "SAP SQL query '{QueryCode}' exists with different text; updating it before execution",
                queryCode);
            var patchStatus = await PatchSqlQueryAsync(queryCode, sqlText, cancellationToken);
            if ((int)patchStatus is >= 200 and < 300)
            {
                MarkSqlQueryVerified(queryCode, sqlText);
                return;
            }

            if (patchStatus != HttpStatusCode.NotFound)
            {
                throw new HttpRequestException(
                    $"Failed to update SAP SQL query '{queryCode}': PATCH returned {patchStatus}.",
                    null,
                    patchStatus);
            }
        }

        await CreateSqlQueryAsync(queryCode, BuildQueryName(queryName, sqlText), sqlText, cancellationToken);
        MarkSqlQueryVerified(queryCode, sqlText);
    }

    private static string BuildSqlQueryVerificationKey(string queryCode) =>
        $"{SqlQueryVerifiedCacheKeyPrefix}{queryCode}";

    /// <summary>
    /// True when this process has already confirmed that SAP holds exactly this statement under
    /// this code.
    /// </summary>
    /// <remarks>
    /// Keyed on the code with the statement's fingerprint as the value rather than folding both
    /// into the key: a fixed code — <c>SHOP_ITEM_PRICES</c>, the per-warehouse stock queries — is
    /// legitimately redefined when its SQL is edited in a release, and only comparing the
    /// fingerprint catches that. It also lets <see cref="InvalidateSqlQueryVerification"/> drop the
    /// entry knowing only the code.
    /// </remarks>
    private bool IsSqlQueryVerified(string queryCode, string sqlText) =>
        _memoryCache.TryGetValue(BuildSqlQueryVerificationKey(queryCode), out string? verifiedFingerprint)
        && string.Equals(verifiedFingerprint, ComputeSqlFingerprint(sqlText), StringComparison.Ordinal);

    private void MarkSqlQueryVerified(string queryCode, string sqlText) =>
        _memoryCache.Set(
            BuildSqlQueryVerificationKey(queryCode),
            ComputeSqlFingerprint(sqlText),
            SqlQueryVerificationLifetime);

    /// <summary>
    /// Forgets that <paramref name="queryCode"/> was verified, so the next caller probes SAP again.
    /// Called when an execution against the query fails: the cheapest correct response to "SAP did
    /// not behave as though this query is what we think it is" is to re-establish that it is.
    /// </summary>
    private void InvalidateSqlQueryVerification(string queryCode) =>
        _memoryCache.Remove(BuildSqlQueryVerificationKey(queryCode));

    /// <summary>
    /// Stamps the SQL fingerprint onto the human-readable name so the name is unique whenever the
    /// code is.
    /// </summary>
    /// <remarks>
    /// SAP has been observed rejecting a create with -2035 ("entry already exists") for a SqlCode
    /// that a GET reports as 404, which points at SqlName being constrained too. Deriving both from
    /// the same fingerprint means a caller can never collide on the name without also colliding on
    /// the code — where sharing the object is the intended behaviour. SAP caps the name near 50
    /// characters, hence the truncation.
    /// </remarks>
    private static string BuildQueryName(string queryName, string sqlText)
    {
        var fingerprint = ComputeSqlFingerprint(sqlText);
        return queryName.EndsWith(fingerprint, StringComparison.Ordinal)
            ? queryName
            : $"{Truncate(queryName, 36)} {fingerprint}";
    }

    /// <summary>
    /// Returns the stored SqlText for <paramref name="queryCode"/>, or null when it does not exist.
    /// </summary>
    private async Task<string?> TryGetSqlQueryTextAsync(string queryCode, CancellationToken cancellationToken)
    {
        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"SQLQueries('{queryCode}')?$select=SqlText");
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        var currentSession = _sessionId;
        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"look up SQL query '{queryCode}'",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"look up SQL query '{queryCode}' after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            // Treat an unreadable probe as "not present" and let the create path report the real
            // failure, rather than failing the caller on a lookup that is only an optimisation.
            return null;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        try
        {
            using var document = JsonDocument.Parse(content);
            return document.RootElement.TryGetProperty("SqlText", out var sqlTextElement)
                && sqlTextElement.ValueKind == JsonValueKind.String
                    ? sqlTextElement.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Strips the statement terminator SAP will not accept.
    /// </summary>
    /// <remarks>
    /// The SQLQueries endpoint rejects a trailing semicolon outright — "Invalid SQL syntax …
    /// Incorrect syntax near ';'" — and every caller here builds a single statement, so a
    /// terminator is never meaningful. It is also an easy thing to leave on the end of SQL pasted
    /// in from a query tool, and the failure surfaces only at runtime as a broken feature: one
    /// stray semicolon made customer statements fail 3 out of 3 times in production on
    /// 2026-07-27. Normalising here fixes the whole class of it rather than one call site.
    /// </remarks>
    internal static string NormalizeSapSqlText(string sqlText)
        => sqlText?.TrimEnd(';', ' ', '\t', '\r', '\n') ?? string.Empty;

    private async Task CreateSqlQueryAsync(string queryCode, string queryName, string sqlText, CancellationToken cancellationToken)
    {
        var payload = new
        {
            SqlCode = queryCode,
            SqlName = queryName,
            SqlText = NormalizeSapSqlText(sqlText)
        };

        var json = JsonSerializer.Serialize(payload);

        HttpRequestMessage CreateRequest()
        {
            var httpRequest = new HttpRequestMessage(HttpMethod.Post, "SQLQueries");
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return httpRequest;
        }

        for (var provisionAttempt = 1; provisionAttempt <= 2; provisionAttempt++)
        {
            var currentSession = _sessionId;
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"create SQL query '{queryCode}'",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"create SQL query '{queryCode}' after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;
            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogDebug("Create SQL Query response: {StatusCode}", response.StatusCode);

            if (response.IsSuccessStatusCode)
            {
                return;
            }

            var queryMayAlreadyExist = response.StatusCode == HttpStatusCode.Conflict
                || (response.StatusCode == HttpStatusCode.BadRequest && responseContent.Contains("-2035"));
            if (!queryMayAlreadyExist)
            {
                throw new Exception($"Failed to create SQL query: {response.StatusCode} - {responseContent}");
            }

            _logger.LogDebug(
                "SQL query '{QueryCode}' may already exist; updating it via PATCH",
                queryCode);
            var patchStatus = await PatchSqlQueryAsync(queryCode, sqlText, cancellationToken);
            if ((int)patchStatus is >= 200 and < 300)
            {
                return;
            }

            if (patchStatus != HttpStatusCode.NotFound || provisionAttempt == 2)
            {
                throw new HttpRequestException(
                    $"Failed to provision SAP SQL query '{queryCode}': PATCH returned {patchStatus}.",
                    null,
                    patchStatus);
            }

            _logger.LogInformation(
                "SAP reported that SQL query '{QueryCode}' existed but PATCH could not find it; retrying query creation once",
                queryCode);
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
        }
    }

    private async Task<HttpStatusCode> PatchSqlQueryAsync(string queryCode, string sqlText, CancellationToken cancellationToken)
    {
        // Same normalisation as the create path: PATCH updates the stored query text, so a
        // terminator SAP rejects on create would be just as invalid here.
        var patchPayload = new { SqlText = NormalizeSapSqlText(sqlText) };
        var patchJson = JsonSerializer.Serialize(patchPayload);

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Patch, $"SQLQueries('{queryCode}')");
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new StringContent(patchJson, Encoding.UTF8, "application/json");
            return request;
        }

        var currentSession = _sessionId;
        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"patch SQL query '{queryCode}'",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();
            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"patch SQL query '{queryCode}' after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "PATCH for SQL query '{QueryCode}' returned {StatusCode}; query provisioning is incomplete",
                queryCode,
                response.StatusCode);
        }

        return response.StatusCode;
    }

    private async Task<List<ItemPriceDto>> ExecuteSqlQueryAsync(string queryCode, CancellationToken cancellationToken)
    {
        var prices = new List<ItemPriceDto>();
        var skip = 0;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"SQLQueries('{queryCode}')/List?$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                return request;
            }

            var currentSession = _sessionId;
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read prices from SQL query '{queryCode}' from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"read prices from SQL query '{queryCode}' from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                break;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Failed to execute SQL query: {StatusCode} - {Error}", response.StatusCode, responseContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to execute SQL query: {response.StatusCode} - {responseContent}");
            }

            var (pagePrices, nextLink) = ParsePricesAndNextLink(responseContent);
            prices.AddRange(pagePrices);
            _logger.LogInformation("Page at skip={Skip}: Retrieved {PageCount} prices, total so far: {Total}, nextLink: {NextLink}",
                skip, pagePrices.Count, prices.Count, nextLink ?? "null");

            // If we got fewer than expected or no nextLink, we're done
            if (pagePrices.Count == 0 || string.IsNullOrEmpty(nextLink))
            {
                hasMore = false;
            }
            else
            {
                skip += pagePrices.Count;
            }
        }

        return prices;
    }

    /// <summary>
    /// Provisions a stored Service Layer SQL query (create, or PATCH its text if it already
    /// exists) and executes it, returning every result row. Use this instead of posting a
    /// SqlText body to SQLQueries('...')/List — the Service Layer executes the stored query
    /// text on /List and silently ignores SqlText in the request body.
    /// </summary>
    private async Task<List<JsonElement>> RunStoredSqlQueryAsync(
        string queryCode,
        string queryName,
        string sqlText,
        CancellationToken cancellationToken)
    {
        await EnsureSqlQueryAsync(queryCode, queryName, sqlText, cancellationToken);

        var rows = new List<JsonElement>();
        var skip = 0;
        var hasMore = true;

        while (hasMore)
        {
            var url = $"SQLQueries('{queryCode}')/List?$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                return request;
            }

            var currentSession = _sessionId;
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"execute stored SQL query '{queryCode}' from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"execute stored SQL query '{queryCode}' from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                // Some Service Layer versions report an empty result set as 404 -2028 instead
                // of an empty value array.
                if (IsSapNoMatchingRecordsError(response.StatusCode, responseContent))
                {
                    break;
                }

                // The query may have gone or been redefined under us; make the next caller re-probe.
                InvalidateSqlQueryVerification(queryCode);
                _logger.LogError("Failed to execute stored SQL query '{QueryCode}': {StatusCode} - {Error}", queryCode, response.StatusCode, responseContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to execute stored SQL query '{queryCode}': {response.StatusCode} - {responseContent}");
            }

            using var doc = JsonDocument.Parse(responseContent);

            var pageCount = 0;
            if (doc.RootElement.TryGetProperty("value", out var valueArray) && valueArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in valueArray.EnumerateArray())
                {
                    rows.Add(row.Clone());
                    pageCount++;
                }
            }

            var nextLink = doc.RootElement.TryGetProperty("odata.nextLink", out var nextLinkProp)
                ? nextLinkProp.GetString()
                : null;

            if (pageCount == 0 || string.IsNullOrEmpty(nextLink))
            {
                hasMore = false;
            }
            else
            {
                skip += pageCount;
            }
        }

        return rows;
    }

    private (List<ItemPriceDto> prices, string? nextLink) ParsePricesAndNextLink(string jsonContent)
    {
        var prices = new List<ItemPriceDto>();
        string? nextLink = null;

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);

            // Check for next page link
            if (doc.RootElement.TryGetProperty("odata.nextLink", out var nextLinkProp))
            {
                nextLink = nextLinkProp.GetString();
            }
            else if (doc.RootElement.TryGetProperty("@odata.nextLink", out var nextLinkProp2))
            {
                nextLink = nextLinkProp2.GetString();
            }

            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var price = new ItemPriceDto
                    {
                        ItemCode = item.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null,
                        ItemName = item.TryGetProperty("ItemName", out var name) ? name.GetString() : null,
                        Price = SapSqlAmount.Read(item, "Price"),
                        Currency = item.TryGetProperty("Currency", out var curr) ? curr.GetString() : null
                    };
                    prices.Add(price);
                }
            }
        }
        catch (Exception ex) when (ex is not SapAmountFormatException)
        {
            _logger.LogWarning(ex, "Failed to parse SQL result");
        }

        return (prices, nextLink);
    }

    /// <summary>
    /// Gets all price lists from SAP Business One, through the OData <c>PriceLists</c> entity set
    /// with a SQL read of OPLN as the fallback.
    /// </summary>
    public async Task<List<PriceListDto>> GetPriceListsAsync(CancellationToken cancellationToken = default)
    {
        var scopedDefinitions = _priceListDefinitionsResolutionCache.Value;
        if (scopedDefinitions is { Count: > 0 })
        {
            return scopedDefinitions;
        }

        if (_memoryCache.TryGetValue(PriceListsCacheKey, out List<PriceListDto>? cached) && cached != null)
        {
            CapturePriceListDefinitionsForResolutionScope(cached);
            return cached;
        }

        await _priceListCacheLock.WaitAsync(cancellationToken);
        try
        {
            if (_memoryCache.TryGetValue(PriceListsCacheKey, out cached) && cached != null)
            {
                CapturePriceListDefinitionsForResolutionScope(cached);
                return cached;
            }

            // Price list definitions gate the whole catalog sync, so they degrade in stages rather
            // than failing outright: the native OData entity set first, then the SQL query, and only
            // then the last set we read successfully.
            //
            // OData leads because the two paths read the same six OPLN columns — PriceListNo,
            // PriceListName, BasePriceList, Factor, RoundingMethod and Active map one-for-one onto
            // ListNum, ListName, BASE_NUM, Factor, RoundSys and ValidFor — so nothing is given up by
            // preferring it, and it is by far the more reliable of the two. Every observed run of
            // the SQL path on 2026-08-02 spent its entire 20-second budget on a single request for
            // ~116 rows and then handed over to OData, which answered in about three seconds. That
            // is 20 seconds burned before any useful work, on the catalog sync and on the
            // interactive GetPricesByBusinessPartner path alike. Leading with OData also stops the
            // sync touching the SHOP_PRICE_LISTS SQLQueries row at all unless OData is down, which
            // keeps writes off an already-oversized OUQR.
            List<PriceListDto> result;
            var isFresh = true;

            try
            {
                result = await GetPriceListsFromSapODataAsync(cancellationToken);
            }
            catch (Exception odataException) when (odataException is not OperationCanceledException)
            {
                _logger.LogWarning(
                    odataException,
                    "Failed to read price list definitions through the OData PriceLists entity set; trying the SQL query fallback.");

                try
                {
                    result = await GetPriceListsFromSAPAsync(cancellationToken);
                    _logger.LogInformation(
                        "Recovered {Count} price list definition(s) through the SQL query fallback after the OData path failed.",
                        result.Count);
                }
                catch (Exception sqlException) when (
                    sqlException is not OperationCanceledException && _lastKnownGoodPriceLists is { Count: > 0 })
                {
                    // Both live paths are down. OPLN changes rarely, so the last good read is far
                    // closer to correct than failing the sync. Deliberately not written back into
                    // the 60-minute cache — the next call must retry SAP rather than pin stale data.
                    // Carries the fallback's failure: the OData one that opened this block was
                    // already logged as a warning above.
                    _logger.LogError(
                        sqlException,
                        "Both the OData and SQL price list paths failed; serving the last known good set of {Count} price list(s) read at {ReadAtUtc:O}.",
                        _lastKnownGoodPriceLists.Count,
                        _lastKnownGoodPriceListsAtUtc);

                    result = _lastKnownGoodPriceLists;
                    isFresh = false;
                }
            }

            if (isFresh)
            {
                _memoryCache.Set(PriceListsCacheKey, result, TimeSpan.FromMinutes(60));
                _lastKnownGoodPriceLists = result;
                _lastKnownGoodPriceListsAtUtc = DateTime.UtcNow;
            }

            CapturePriceListDefinitionsForResolutionScope(result);
            return result;
        }
        finally
        {
            _priceListCacheLock.Release();
        }
    }

    private static void CapturePriceListDefinitionsForResolutionScope(IEnumerable<PriceListDto> priceLists)
    {
        var scopedDefinitions = _priceListDefinitionsResolutionCache.Value;
        if (scopedDefinitions is null || scopedDefinitions.Count > 0)
        {
            return;
        }

        scopedDefinitions.AddRange(priceLists);
    }

    private async Task<List<PriceListDto>> GetPriceListsFromSAPAsync(CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;
        var syncHttpClient = GetLongRunningHttpClient();

        var priceLists = new List<PriceListDto>();
        var queryCode = "SHOP_PRICE_LISTS";


        // Create SQL query to fetch price lists from OPLN table
        // BASE_NUM and Factor are needed for price lists derived from another list.
        //
        // No trailing whitespace on any line. SAP strips it before storing, and NormalizeSqlText
        // only trims the ends of the whole string, so a line ending in a space made the stored text
        // never compare equal to this one — every probe logged "exists with different text" and
        // PATCHed a query that had not changed since the day it was created.
        var sqlText = $@"SELECT
            T0.""ListNum"",
            T0.""ListName"",
            T0.""BASE_NUM"" AS ""BasePriceList"",
            {SapSqlAmount.Column("T0", "Factor")},
            T0.""RoundSys"",
            T0.""ValidFor""
        FROM OPLN T0
        ORDER BY T0.""ListNum""";

        await EnsureSqlQueryAsync(queryCode, "Get Price Lists", sqlText, cancellationToken);

        var skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"SQLQueries('{queryCode}')/List?$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return request;
            }

            // Same performance budget as the per-price-list item queries below. OPLN holds a few
            // dozen rows, so this can only be slow when the SQLQueries endpoint itself is
            // degraded — and when that happened, three attempts each ran the full five minutes
            // into a proxy 502, burning a quarter hour and holding a SAP concurrency slot the
            // whole time before failing the entire catalog sync.
            var response = await SendPriceListRequestWithBudgetAsync(
                syncHttpClient,
                CreateRequest,
                $"price lists query '{queryCode}' at skip {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendPriceListRequestWithBudgetAsync(
                    syncHttpClient,
                    CreateRequest,
                    $"price lists query '{queryCode}' at skip {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;
            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get price lists: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get price lists: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pageLists = ParsePriceListsFromSqlResponse(content);
            priceLists.AddRange(pageLists);

            _logger.LogDebug("Retrieved {PageCount} price lists at skip={Skip}, total: {Total}",
                pageLists.Count, skip, priceLists.Count);

            // Check for more pages
            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (!hasMore && pageLists.Count >= pageSize)
            {
                hasMore = true;
            }

            if (pageLists.Count == 0)
            {
                hasMore = false;
            }

            skip += pageLists.Count > 0 ? pageLists.Count : pageSize;
        }

        _logger.LogInformation("Total price lists retrieved: {Count}", priceLists.Count);
        return priceLists;
    }

    /// <summary>
    /// Reads price list definitions from the native OData <c>PriceLists</c> entity set (OPLN).
    /// Used when the SQLQueries endpoint is degraded: it returns the same definitions through a
    /// different Service Layer path, so a sick SQL endpoint no longer takes the whole price catalog
    /// sync down with it. Field names and enum members are per the SAP B1 $metadata contract —
    /// <c>PriceListNo</c>, <c>PriceListName</c>, <c>BasePriceList</c>, <c>Factor</c>,
    /// <c>RoundingMethod</c> (BoRoundingMethod), <c>Active</c> (BoYesNoEnum).
    /// </summary>
    private async Task<List<PriceListDto>> GetPriceListsFromSapODataAsync(CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var priceLists = new List<PriceListDto>();
        var skip = 0;
        const int pageSize = 500;
        var hasMore = true;

        while (hasMore)
        {
            // $orderby on PriceListNo is the primary key of a table holding a few dozen rows, so
            // unlike the U_OrderNumber probe this sort costs nothing. It keeps the ordering the SQL
            // path produced via ORDER BY ListNum.
            var url = $"PriceLists?$select=PriceListNo,PriceListName,BasePriceList,Factor,RoundingMethod,Active&$orderby=PriceListNo&$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return request;
            }

            var response = await SendPriceListRequestWithBudgetAsync(
                _httpClient,
                CreateRequest,
                $"price list definitions OData fallback at skip {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendPriceListRequestWithBudgetAsync(
                    _httpClient,
                    CreateRequest,
                    $"price list definitions OData fallback at skip {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;
            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError(
                    "Failed to get price list definitions from the OData fallback: {StatusCode} - {Error}",
                    response.StatusCode,
                    errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get price list definitions from OData: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pageLists = ParsePriceListsFromODataResponse(content);
            priceLists.AddRange(pageLists);

            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (!hasMore && pageLists.Count == pageSize)
            {
                hasMore = true;
            }

            if (pageLists.Count == 0)
            {
                hasMore = false;
            }

            skip += pageLists.Count > 0 ? pageLists.Count : pageSize;
        }

        return priceLists;
    }

    private List<PriceListDto> ParsePriceListsFromODataResponse(string jsonContent)
    {
        var priceLists = new List<PriceListDto>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (!doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                return priceLists;
            }

            foreach (var item in valueArray.EnumerateArray())
            {
                var listNum = item.TryGetProperty("PriceListNo", out var pln) ? GetIntOrString(pln) ?? 0 : 0;
                var basePriceList = item.TryGetProperty("BasePriceList", out var bpl) ? GetIntOrString(bpl) : null;

                priceLists.Add(new PriceListDto
                {
                    ListNum = listNum,
                    ListName = item.TryGetProperty("PriceListName", out var pname) ? pname.GetString() : null,
                    BasePriceList = basePriceList is > 0 && basePriceList != listNum
                        ? basePriceList.Value.ToString(CultureInfo.InvariantCulture)
                        : null,
                    // Left null to match the SQL path exactly: currency is determined by the prices
                    // themselves, and the two sources must not disagree about a populated field.
                    Currency = null,
                    // Exact parity with the SQL path's ValidFor handling: absent defaults to active,
                    // an explicit null or tNO does not.
                    IsActive = !item.TryGetProperty("Active", out var act) || ParseBooleanValue(act),
                    Factor = item.TryGetProperty("Factor", out var f) ? GetDecimalOrNull(f) : null,
                    RoundingMethod = FormatPriceListRoundingMethodEnum(
                        item.TryGetProperty("RoundingMethod", out var rm) ? rm.GetString() : null)
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse price lists from the OData fallback response");
        }

        return priceLists;
    }

    /// <summary>
    /// Maps BoRoundingMethod enum members to the same display strings
    /// <see cref="FormatPriceListRoundingMethod"/> produces for the SQL path's numeric RoundSys,
    /// so both sources yield identical DTOs.
    /// </summary>
    private static string? FormatPriceListRoundingMethodEnum(string? roundingMethod)
        => roundingMethod switch
        {
            null or "" => null,
            "borm_NoRounding" => "No Rounding",
            "borm_RoundToFullDecAmount" => "Round to Full Decimal Amount",
            "borm_RoundToFullAmount" => "Round to Full Amount",
            "borm_RoundToFullTensAmount" => "Round to Full Tens Amount",
            "borm_FixedEnding" => "Fixed Ending",
            "borm_FixedInterval" => "Fixed Interval",
            _ => roundingMethod
        };

    private List<PriceListDto> ParsePriceListsFromSqlResponse(string jsonContent)
    {
        var priceLists = new List<PriceListDto>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var listNum = item.TryGetProperty("ListNum", out var ln) ? ln.GetInt32() : 0;
                    var listName = item.TryGetProperty("ListName", out var lname) ? lname.GetString() : null;
                    var basePriceList = item.TryGetProperty("BasePriceList", out var bpl) ? GetIntOrString(bpl) : null;
                    var factor = item.TryGetProperty("Factor", out var f) ? GetDecimalOrNull(f) : null;
                    var roundSys = item.TryGetProperty("RoundSys", out var rs) ? GetIntOrString(rs) : null;
                    var validFor = item.TryGetProperty("ValidFor", out var vf) ? vf.GetString() : "Y";

                    var priceList = new PriceListDto
                    {
                        ListNum = listNum,
                        ListName = listName,
                        BasePriceList = basePriceList is > 0 && basePriceList != listNum
                            ? basePriceList.Value.ToString(CultureInfo.InvariantCulture)
                            : null,
                        Currency = null,       // Not directly available, determined by prices
                        IsActive = validFor == "Y" || validFor == "tYES",
                        Factor = factor,
                        RoundingMethod = FormatPriceListRoundingMethod(roundSys)
                    };
                    priceLists.Add(priceList);
                }
            }
        }
        catch (Exception ex) when (ex is not SapAmountFormatException)
        {
            _logger.LogWarning(ex, "Failed to parse price lists from SQL response");
        }
        return priceLists;
    }

    private static string? FormatPriceListRoundingMethod(int? roundSys)
    {
        return roundSys switch
        {
            null => null,
            0 => "No Rounding",
            1 => "Round to Full Decimal Amount",
            2 => "Round to Full Amount",
            3 => "Round to Full Tens Amount",
            4 => "Fixed Ending",
            5 => "Fixed Interval",
            _ => roundSys.Value.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static int? GetIntOrString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.GetInt32(),
            JsonValueKind.String => int.TryParse(element.GetString(), out var val) ? val : null,
            _ => null
        };
    }

    /// <summary>
    /// A price or a price-list factor, from an entity read (a number) or a stored query (text; see
    /// <see cref="SapSqlAmount"/>). Text that is not a number stops the read.
    /// </summary>
    private static decimal? GetDecimalOrNull(JsonElement element) =>
        element.ValueKind is JsonValueKind.Number or JsonValueKind.String
            ? SapSqlAmount.Parse(element, "the amount")
            : null;

    private static bool ParseBooleanValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() == "tYES" || element.GetString() == "Y" || element.GetString() == "true",
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => false
        };
    }

    /// <summary>
    /// Gets prices for all items from a specific price list using SQL query.
    /// Falls back to OData Items API if SQL query returns empty.
    /// </summary>
    public async Task<List<ItemPriceByListDto>> GetPricesByPriceListAsync(int priceListNum, CancellationToken cancellationToken = default)
        => await GetPricesByPriceListAsync(priceListNum, new HashSet<int>(), cancellationToken);

    private async Task<List<ItemPriceByListDto>> GetPricesByPriceListAsync(
        int priceListNum,
        ISet<int> visitedPriceLists,
        CancellationToken cancellationToken)
    {
        if (!visitedPriceLists.Add(priceListNum))
        {
            _logger.LogWarning("Detected circular price list derivation while resolving price list {PriceListNum}", priceListNum);
            return [];
        }

        try
        {
            var resolutionCache = _priceListResolutionCache.Value;
            if (resolutionCache is not null && resolutionCache.TryGetValue(priceListNum, out var cachedPrices))
            {
                _logger.LogDebug("Using scoped SAP price-list cache for price list {PriceListNum}", priceListNum);
                return cachedPrices;
            }

            await EnsureAuthenticatedAsync(cancellationToken);
            var priceLists = await GetPriceListsAsync(cancellationToken);
            var priceList = priceLists.FirstOrDefault(list => list.ListNum == priceListNum);
            var isDerivedPriceList = TryGetPriceListDerivation(
                priceList,
                priceListNum,
                out var basePriceList,
                out var factor);

            var sqlText = $@"
SELECT T0.""ItemCode"",
       T1.""ItemName"",
       T1.""FrgnName"",
       P.""ListNum"" AS ""PriceList"",
       {SapSqlAmount.Column("T0", "Price")},
       T0.""Currency"",
       P.""ListName"",
       P.""BASE_NUM"" AS ""BasePriceList"",
       {SapSqlAmount.Column("P", "Factor")}
FROM ""ITM1"" T0
INNER JOIN ""OITM"" T1 ON T0.""ItemCode"" = T1.""ItemCode""
INNER JOIN ""OPLN"" P ON P.""ListNum"" = T0.""PriceList""
WHERE T0.""PriceList"" = {priceListNum}
  AND T0.""Price"" > 0
ORDER BY T0.""ItemCode""";

            // Keyed by the statement, so every sync of this list reuses one SAP-side object. The
            // code carries the list number purely to stay legible in SAP's query manager.
            var queryCode = BuildContentAddressedQueryCode($"SH_PL{priceListNum}", sqlText);

            List<ItemPriceByListDto> prices;
            var resolutionSnapshot = _priceListItemsApiSnapshot.Value;
            var shouldAttemptSql = resolutionSnapshot?.SqlUnavailable != true;
            var sqlQueryFailed = !shouldAttemptSql;
            var sqlTimeoutSeconds = Math.Clamp(_settings.PriceListSqlRequestTimeoutSeconds, 10, 300);
            if (shouldAttemptSql)
            {
                using var sqlTimeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                sqlTimeoutSource.CancelAfter(TimeSpan.FromSeconds(sqlTimeoutSeconds));

                // The query object is deliberately left in place. It is keyed by this statement, so
                // the next sync of this list reuses it instead of paying for another create.
                try
                {
                    await EnsureSqlQueryAsync(queryCode, $"Prices for List {priceListNum}", sqlText, sqlTimeoutSource.Token);
                    prices = await ExecutePriceListQueryAsync(queryCode, priceListNum, isDerivedPriceList, sqlTimeoutSource.Token);

                    if (resolutionSnapshot is not null)
                    {
                        resolutionSnapshot.ConsecutiveSqlFailures = 0;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    sqlQueryFailed = true;

                    var consecutiveFailures = 1;
                    if (resolutionSnapshot is not null)
                    {
                        consecutiveFailures = ++resolutionSnapshot.ConsecutiveSqlFailures;
                        resolutionSnapshot.SqlUnavailable =
                            consecutiveFailures >= PriceListSqlFailuresBeforeFallback;
                    }

                    var latched = resolutionSnapshot?.SqlUnavailable == true;

                    // The budget expiring is the ordinary way this path gives up on a slow list, and it
                    // is by design; a sixty-line HttpClient stack under it says nothing the timeout
                    // does not. Anything else that fails here is worth the whole exception.
                    if (ex is OperationCanceledException or TimeoutException && !cancellationToken.IsCancellationRequested)
                    {
                        if (latched)
                        {
                            _logger.LogWarning(
                                "SQL query path for price list {PriceListNum} exceeded its {TimeoutSeconds}s budget, {FailureCount} in a row; the remaining lists in this sync will use the shared Items API fallback",
                                priceListNum,
                                sqlTimeoutSeconds,
                                consecutiveFailures);
                        }
                        else
                        {
                            _logger.LogWarning(
                                "SQL query path for price list {PriceListNum} exceeded its {TimeoutSeconds}s budget; falling back to the Items API for this list and retrying SQL on the next one",
                                priceListNum,
                                sqlTimeoutSeconds);
                        }
                    }
                    else if (latched)
                    {
                        _logger.LogWarning(
                            ex,
                            "SQL query path failed for price list {PriceListNum}, {FailureCount} in a row; the remaining lists in this sync will use the shared Items API fallback",
                            priceListNum,
                            consecutiveFailures);
                    }
                    else
                    {
                        _logger.LogWarning(
                            ex,
                            "SQL query path failed for price list {PriceListNum}; falling back to the Items API for this list and retrying SQL on the next one",
                            priceListNum);
                    }

                    prices = [];
                }
            }
            else
            {
                prices = [];
                _logger.LogDebug(
                    "Skipping SAP SQL for price list {PriceListNum} because an earlier list failed in this resolution scope",
                    priceListNum);
            }

            // A read is authoritative when the path behind it ran to completion: only then does an
            // empty result mean "SAP holds no price here" rather than "we could not find out".
            var resolvedAuthoritatively = !sqlQueryFailed;

            // If SQL query returned empty, fall back to OData Items API for direct lists.
            // Derived lists often have no direct ITM1 rows, so skip the full item scan and derive from BASE_NUM/Factor below.
            if (prices.Count == 0)
            {
                if (isDerivedPriceList && !sqlQueryFailed)
                {
                    _logger.LogInformation(
                        "Price list {PriceListNum} has no direct item prices; deriving from base price list {BasePriceList} with factor {Factor}",
                        priceListNum,
                        basePriceList,
                        factor);
                }
                else if (sqlQueryFailed)
                {
                    _logger.LogInformation("Using OData Items API fallback for price list {PriceListNum} after SQL query failure", priceListNum);
                    (prices, resolvedAuthoritatively) = await GetPricesByPriceListViaItemsApiAsync(priceListNum, cancellationToken);
                }
                else
                {
                    _logger.LogInformation(
                        "SQL query returned 0 prices for price list {PriceListNum}; confirming against the OData Items API, which also sees prices SAP computes rather than stores",
                        priceListNum);
                    (prices, resolvedAuthoritatively) = await GetPricesByPriceListViaItemsApiAsync(priceListNum, cancellationToken);
                }
            }

            prices = await MergeDerivedPriceListItemsAsync(priceListNum, prices, priceLists, visitedPriceLists, cancellationToken);

            if (prices.Count == 0 && priceList?.IsActive == true)
            {
                ReportEmptyActivePriceList(priceListNum, resolvedAuthoritatively, isDerivedPriceList, basePriceList);
            }

            resolutionCache ??= _priceListResolutionCache.Value;
            if (resolutionCache is not null)
            {
                resolutionCache[priceListNum] = prices;
            }

            _logger.LogInformation("Retrieved {Count} item prices from price list {ListNum}",
                prices.Count, priceListNum);

            return prices;
        }
        finally
        {
            visitedPriceLists.Remove(priceListNum);
        }
    }

    private async Task<List<ItemPriceByListDto>> MergeDerivedPriceListItemsAsync(
        int priceListNum,
        List<ItemPriceByListDto> prices,
        IReadOnlyCollection<PriceListDto> priceLists,
        ISet<int> visitedPriceLists,
        CancellationToken cancellationToken)
    {
        var priceList = priceLists.FirstOrDefault(list => list.ListNum == priceListNum);
        if (!TryGetPriceListDerivation(priceList, priceListNum, out var basePriceList, out var factor))
        {
            return prices;
        }

        if (visitedPriceLists.Contains(basePriceList))
        {
            _logger.LogWarning(
                "Skipping circular price list derivation from {PriceListNum} to base list {BasePriceList}",
                priceListNum,
                basePriceList);
            return prices;
        }

        if (factor <= 0)
        {
            _logger.LogWarning(
                "Skipping derived prices for price list {PriceListNum} because factor {Factor} is not positive",
                priceListNum,
                factor);
            return prices;
        }

        var priceListName = priceList!.ListName ?? prices.FirstOrDefault()?.PriceListName ?? $"Price List {priceListNum}";
        var mergedPrices = new Dictionary<string, ItemPriceByListDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var price in prices)
        {
            if (string.IsNullOrWhiteSpace(price.ItemCode))
            {
                continue;
            }

            price.PriceListNum = priceListNum;
            price.PriceListName ??= priceListName;
            price.BasePriceList ??= basePriceList;
            price.Factor ??= factor;
            mergedPrices[price.ItemCode] = price;
        }

        var basePrices = await GetPricesByPriceListAsync(basePriceList, visitedPriceLists, cancellationToken);
        var addedCount = 0;

        foreach (var basePrice in basePrices)
        {
            if (string.IsNullOrWhiteSpace(basePrice.ItemCode) ||
                mergedPrices.ContainsKey(basePrice.ItemCode) ||
                basePrice.Price <= 0)
            {
                continue;
            }

            var derivedPrice = basePrice.Price * factor;
            if (derivedPrice <= 0)
            {
                continue;
            }

            mergedPrices[basePrice.ItemCode] = new ItemPriceByListDto
            {
                ItemCode = basePrice.ItemCode,
                ItemName = basePrice.ItemName,
                ForeignName = basePrice.ForeignName,
                Price = derivedPrice,
                PriceListNum = priceListNum,
                PriceListName = priceListName,
                Currency = basePrice.Currency,
                BasePriceList = basePriceList,
                Factor = factor
            };
            addedCount++;
        }

        if (addedCount > 0)
        {
            _logger.LogInformation(
                "Derived {Count} missing item prices for price list {PriceListNum} from base price list {BasePriceList} with factor {Factor}",
                addedCount,
                priceListNum,
                basePriceList,
                factor);
        }

        return mergedPrices.Values
            .OrderBy(price => price.ItemCode, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Says why an active price list resolved to nothing, at the only point that knows.
    /// </summary>
    /// <remarks>
    /// An active list with no prices used to be one warning per list per sync, regardless of cause —
    /// 27 of them on 2026-08-02, all reading "retaining existing cached prices for this list". Most
    /// were lists SAP genuinely holds no price for, where there is nothing to act on and nothing
    /// stale being served; the warning that mattered would have been indistinguishable among them.
    ///
    /// A completed read that finds nothing is information. Only a read that did not finish is a
    /// warning, because that is the one where the cached prices being kept might be wrong.
    /// </remarks>
    private void ReportEmptyActivePriceList(
        int priceListNum,
        bool resolvedAuthoritatively,
        bool isDerivedPriceList,
        int basePriceList)
    {
        if (!resolvedAuthoritatively)
        {
            _logger.LogWarning(
                "Could not establish prices for active price list {PriceListNum}: neither the SQL path nor the Items API scan completed. Any cached prices for this list are being kept and may be stale.",
                priceListNum);
            return;
        }

        if (isDerivedPriceList)
        {
            // Says only what this level established. Whether the base was itself read successfully
            // is the base's own resolution to report, and it does — MergeDerivedPriceListItemsAsync
            // resolves it through this same method, so a failed base read is already a warning of
            // its own rather than something to infer here.
            _logger.LogInformation(
                "Active price list {PriceListNum} resolved to no prices: it holds none directly, and base list {BasePriceList} contributed none.",
                priceListNum,
                basePriceList);
            return;
        }

        _logger.LogInformation(
            "Active price list {PriceListNum} resolved to no prices; SAP holds none for it, stored or computed.",
            priceListNum);
    }

    private static bool TryGetPriceListDerivation(
        PriceListDto? priceList,
        int priceListNum,
        out int basePriceList,
        out decimal factor)
    {
        basePriceList = 0;
        factor = 1m;

        if (priceList is null ||
            !int.TryParse(priceList.BasePriceList, NumberStyles.Integer, CultureInfo.InvariantCulture, out basePriceList) ||
            basePriceList <= 0 ||
            basePriceList == priceListNum)
        {
            return false;
        }

        factor = priceList.Factor.GetValueOrDefault(1m);
        return factor > 0;
    }

    /// <summary>
    /// Fallback: Gets prices for a specific price list using the SAP Items OData API.
    /// This correctly handles derived price lists where SAP calculates prices on the fly.
    /// </summary>
    /// <returns>
    /// The prices found, and whether the scan behind them ran to completion. An incomplete scan
    /// cannot tell an empty price list apart from one it never finished reading, which is the
    /// difference between "SAP holds no price here" and "we do not know".
    /// </returns>
    private async Task<(List<ItemPriceByListDto> Prices, bool ScanCompleted)> GetPricesByPriceListViaItemsApiAsync(
        int priceListNum,
        CancellationToken cancellationToken)
    {
        var prices = new List<ItemPriceByListDto>();
        var priceListName = _priceListDefinitionsResolutionCache.Value?
            .FirstOrDefault(priceList => priceList.ListNum == priceListNum)?
            .ListName ?? $"Price List {priceListNum}";
        var snapshot = _priceListItemsApiSnapshot.Value;

        if (snapshot?.IsComplete == true)
        {
            foreach (var page in snapshot.Pages)
            {
                var (pageItems, _) = ParseItemPricesFromItemsApi(page, priceListNum, priceListName);
                prices.AddRange(pageItems);
            }

            var snapshotPrices = DeduplicateItemPriceRows(prices);
            _logger.LogInformation(
                "Shared Items API snapshot supplied {Count} prices for price list {ListNum}",
                snapshotPrices.Count,
                priceListNum);
            // The snapshot is only marked complete after a scan that finished, so anything served
            // from it is as authoritative as the scan that built it.
            return (snapshotPrices, true);
        }

        var syncHttpClient = GetLongRunningHttpClient();
        var skip = 0;
        const int pageSize = 100;
        var hasMore = true;
        var scanCompleted = true;

        while (hasMore)
        {
            var url = $"Items?$select=ItemCode,ItemName,ForeignName,ItemPrices&$filter=ItemType eq 'itItems'&$orderby=ItemCode&$top={pageSize}&$skip={skip}";

            var currentSession = _sessionId;

            HttpRequestMessage CreateRequest()
            {
                var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
                httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                httpRequest.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return httpRequest;
            }

            var response = await SendSapRequestWithTransientRetryAsync(
                syncHttpClient,
                CreateRequest,
                HttpCompletionOption.ResponseHeadersRead,
                $"Items API price list {priceListNum} at skip {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    syncHttpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    $"Items API price list {priceListNum} at skip {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;
            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Items API fallback failed: {StatusCode} - {Error}", response.StatusCode, errorContent);
                scanCompleted = false;
                break;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            snapshot?.Pages.Add(content);
            var (pageItems, nextLink) = ParseItemPricesFromItemsApi(content, priceListNum, priceListName);
            prices.AddRange(pageItems);
            var sourceItemCount = GetODataValueCount(content);
            if (sourceItemCount == 0 && !string.IsNullOrEmpty(nextLink))
            {
                scanCompleted = false;
                _logger.LogWarning(
                    "Items API price snapshot returned an empty page with a continuation link at skip {Skip}; stopping to avoid repeating the same page",
                    skip);
                break;
            }

            skip += sourceItemCount;
            hasMore = !string.IsNullOrEmpty(nextLink) || sourceItemCount >= pageSize;

            // Safety limit to prevent infinite loops
            if (skip > 50000)
            {
                scanCompleted = false;
                _logger.LogWarning("Stopped Items API price snapshot after {ItemCount} items to avoid an unbounded pagination loop", skip);
                break;
            }
        }

        if (snapshot is not null && scanCompleted)
        {
            snapshot.IsComplete = true;
        }

        var deduplicatedPrices = DeduplicateItemPriceRows(prices);

        if (deduplicatedPrices.Count != prices.Count)
        {
            _logger.LogWarning(
                "Items API fallback returned {DuplicateCount} duplicate item-price row(s) for price list {ListNum}; deterministic de-duplication retained {Count} items",
                prices.Count - deduplicatedPrices.Count,
                priceListNum,
                deduplicatedPrices.Count);
        }

        _logger.LogInformation(
            "Items API fallback retrieved {Count} prices for price list {ListNum}",
            deduplicatedPrices.Count,
            priceListNum);
        return (deduplicatedPrices, scanCompleted);
    }

    private static List<ItemPriceByListDto> DeduplicateItemPriceRows(
        IEnumerable<ItemPriceByListDto> prices)
        => prices
            .Where(price => !string.IsNullOrWhiteSpace(price.ItemCode))
            .GroupBy(price => price.ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.FirstOrDefault(price => price.Price > 0) ?? group.First())
            .OrderBy(price => price.ItemCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static int GetODataValueCount(string jsonContent)
    {
        using var document = JsonDocument.Parse(jsonContent);
        return document.RootElement.TryGetProperty("value", out var value)
            && value.ValueKind == JsonValueKind.Array
                ? value.GetArrayLength()
                : 0;
    }

    /// <summary>
    /// Parses item prices from the SAP Items OData API response, extracting prices for a specific price list.
    /// </summary>
    private (List<ItemPriceByListDto> prices, string? nextLink) ParseItemPricesFromItemsApi(string jsonContent, int priceListNum, string priceListName)
    {
        var prices = new List<ItemPriceByListDto>();
        string? nextLink = null;

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);

            if (doc.RootElement.TryGetProperty("odata.nextLink", out var nl1))
                nextLink = nl1.GetString();
            else if (doc.RootElement.TryGetProperty("@odata.nextLink", out var nl2))
                nextLink = nl2.GetString();

            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var itemCode = item.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null;
                    var itemName = item.TryGetProperty("ItemName", out var iname) ? iname.GetString() : null;
                    var foreignName = item.TryGetProperty("ForeignName", out var fn) ? fn.GetString() : null;

                    if (string.IsNullOrEmpty(itemCode)) continue;

                    // Look through ItemPrices array to find the price for our price list
                    if (item.TryGetProperty("ItemPrices", out var itemPricesArray) && itemPricesArray.ValueKind == JsonValueKind.Array)
                    {
                        var resolved = ResolvePriceForList(itemPricesArray, priceListNum, itemCode);
                        if (resolved is not null)
                        {
                            prices.Add(new ItemPriceByListDto
                            {
                                ItemCode = itemCode,
                                ItemName = itemName,
                                ForeignName = foreignName,
                                Price = resolved.Value.Price,
                                PriceListNum = priceListNum,
                                PriceListName = priceListName,
                                Currency = resolved.Value.Currency
                            });
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse Items API response for price list {PriceListNum}", priceListNum);
        }

        return (prices, nextLink);
    }

    /// <summary>
    /// Finds the price an item carries on <paramref name="priceListNum"/>, looking past a
    /// zero header row into the per-UoM prices nested beneath it.
    /// </summary>
    /// <remarks>
    /// An item priced per unit of measure returns a zero (or absent) Price on the ItemPrices
    /// entry itself and holds the real figure in UoMPrices. Reading only the header dropped
    /// such an item from the result with no error, and the approval path then posted the line
    /// to SAP at 0.00 — see the guard in SalesOrderService.EnsureOrderLinesArePriced.
    ///
    /// Where the nested rows disagree the item is deliberately left unpriced rather than
    /// guessed at: this lookup is not told which UoM the order line uses, and a wrong price on
    /// a posted document is worse than a blocked approval naming the item.
    /// </remarks>
    private (decimal Price, string? Currency)? ResolvePriceForList(
        JsonElement itemPricesArray,
        int priceListNum,
        string itemCode)
    {
        var resolved = ResolveItemPriceForList(itemPricesArray, priceListNum, out var ambiguousCandidates);

        if (resolved is null && ambiguousCandidates.Count > 1)
        {
            _logger.LogWarning(
                "Item {ItemCode} has no price on the header of price list {PriceListNum} and its per-UoM prices disagree ({Prices}); leaving it unpriced rather than choosing one",
                itemCode,
                priceListNum,
                string.Join(", ", ambiguousCandidates));
        }

        return resolved;
    }

    /// <summary>
    /// The pure resolution the logging wrapper above delegates to. Reports the distinct per-UoM
    /// prices it saw so the caller can say why an item came back unpriced.
    /// </summary>
    internal static (decimal Price, string? Currency)? ResolveItemPriceForList(
        JsonElement itemPricesArray,
        int priceListNum,
        out IReadOnlyList<decimal> ambiguousCandidates)
    {
        ambiguousCandidates = [];
        var uomCandidates = new List<(decimal Price, string? Currency)>();

        foreach (var priceEntry in itemPricesArray.EnumerateArray())
        {
            var pl = priceEntry.TryGetProperty("PriceList", out var plProp) ? GetIntOrString(plProp) ?? -1 : -1;
            if (pl != priceListNum)
            {
                continue;
            }

            var price = priceEntry.TryGetProperty("Price", out var priceProp) ? GetDecimalOrNull(priceProp) : null;
            var currency = priceEntry.TryGetProperty("Currency", out var currProp) ? currProp.GetString() : null;

            // A priced header wins outright; SAP applies it whatever the UoM.
            if (price is > 0)
            {
                return (price.Value, currency);
            }

            if (!priceEntry.TryGetProperty("UoMPrices", out var uomPrices)
                || uomPrices.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var uomPrice in uomPrices.EnumerateArray())
            {
                // A UoM row may repeat the price list or inherit it from the entry it sits in.
                var uomList = uomPrice.TryGetProperty("PriceList", out var uomListProp)
                    ? GetIntOrString(uomListProp)
                    : null;
                if (uomList.HasValue && uomList.Value != priceListNum)
                {
                    continue;
                }

                var nestedPrice = uomPrice.TryGetProperty("Price", out var uomPriceProp)
                    ? GetDecimalOrNull(uomPriceProp)
                    : null;
                if (nestedPrice is not > 0)
                {
                    continue;
                }

                var nestedCurrency = uomPrice.TryGetProperty("Currency", out var uomCurrProp)
                    ? uomCurrProp.GetString()
                    : currency;

                uomCandidates.Add((nestedPrice.Value, nestedCurrency ?? currency));
            }
        }

        var distinctPrices = uomCandidates
            .Select(candidate => candidate.Price)
            .Distinct()
            .ToList();

        if (distinctPrices.Count == 1)
        {
            return uomCandidates[0];
        }

        ambiguousCandidates = distinctPrices;
        return null;
    }

    private async Task<List<ItemPriceByListDto>> ExecutePriceListQueryAsync(
        string queryCode,
        int priceListNum,
        bool isDerivedPriceList,
        CancellationToken cancellationToken)
    {
        var prices = new List<ItemPriceByListDto>();
        var syncHttpClient = GetLongRunningHttpClient();
        var skip = 0;
        var hasMore = true;
        while (hasMore)
        {
            var url = $"SQLQueries('{queryCode}')/List?$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
                httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                httpRequest.Headers.Add("Prefer", "odata.maxpagesize=500");
                return httpRequest;
            }

            var currentSession = _sessionId;
            var response = await SendPriceListRequestWithBudgetAsync(
                syncHttpClient,
                CreateRequest,
                $"price list query '{queryCode}' at skip {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendPriceListRequestWithBudgetAsync(
                    syncHttpClient,
                    CreateRequest,
                    $"price list query '{queryCode}' at skip {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;
            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new HttpRequestException(
                    $"SAP price list query '{queryCode}' was not available during execution.",
                    null,
                    response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                var sanitizedError = SensitiveDataSanitizer.SanitizeForLog(responseContent);
                if (sanitizedError.Length > 500)
                {
                    sanitizedError = sanitizedError[..500];
                }

                _logger.LogWarning(
                    "SAP price list SQL query {QueryCode} returned {StatusCode}; the caller will use the Items API fallback. Response: {Error}",
                    queryCode,
                    response.StatusCode,
                    sanitizedError);
                throw new HttpRequestException(
                    $"SAP price list query returned {response.StatusCode}.",
                    null,
                    response.StatusCode);
            }

            var (pagePrices, nextLink) = ParsePricesByListAndNextLink(responseContent, priceListNum);

            if (pagePrices.Count == 0 && skip == 0)
            {
                if (isDerivedPriceList)
                {
                    _logger.LogInformation(
                        "SQL query '{QueryCode}' returned 0 direct items for derived price list {PriceListNum}; base-list derivation will be attempted",
                        queryCode,
                        priceListNum);
                }
                else
                {
                    // Not a fault: a good quarter of the active lists hold no stored prices, and the
                    // caller confirms each one against the Items API and says so at Information. This
                    // used to be a warning with the whole response attached — 189 of them a day.
                    _logger.LogDebug("SQL query '{QueryCode}' returned 0 items on first page. Response: {Response}",
                        queryCode, responseContent.Length > 2000 ? responseContent[..2000] : responseContent);
                }
            }

            prices.AddRange(pagePrices);

            if (pagePrices.Count == 0 || string.IsNullOrEmpty(nextLink))
            {
                hasMore = false;
            }
            else
            {
                skip += pagePrices.Count;
            }
        }

        return prices;
    }

    private (List<ItemPriceByListDto> prices, string? nextLink) ParsePricesByListAndNextLink(string jsonContent, int priceListNum)
    {
        var prices = new List<ItemPriceByListDto>();
        string? nextLink = null;

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);

            if (doc.RootElement.TryGetProperty("odata.nextLink", out var nextLinkProp))
            {
                nextLink = nextLinkProp.GetString();
            }
            else if (doc.RootElement.TryGetProperty("@odata.nextLink", out var nextLinkProp2))
            {
                nextLink = nextLinkProp2.GetString();
            }

            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var priceValue = item.TryGetProperty("Price", out var p) ? GetDecimalOrNull(p) : null;
                    if (!priceValue.HasValue || priceValue.Value <= 0)
                    {
                        continue;
                    }

                    var price = new ItemPriceByListDto
                    {
                        ItemCode = item.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null,
                        ItemName = item.TryGetProperty("ItemName", out var name) ? name.GetString() : null,
                        ForeignName = item.TryGetProperty("FrgnName", out var frgnName) ? frgnName.GetString() : null,
                        Price = priceValue.Value,
                        PriceListNum = item.TryGetProperty("PriceList", out var pl) ? GetIntOrString(pl) ?? priceListNum : priceListNum,
                        PriceListName = item.TryGetProperty("ListName", out var listName) ? listName.GetString() : $"Price List {priceListNum}",
                        Currency = item.TryGetProperty("Currency", out var curr) ? curr.GetString() : null,
                        BasePriceList = item.TryGetProperty("BasePriceList", out var basePriceList) ? GetIntOrString(basePriceList) : null,
                        Factor = item.TryGetProperty("Factor", out var factor) ? GetDecimalOrNull(factor) : null
                    };
                    prices.Add(price);
                }
            }
        }
        catch (Exception ex) when (ex is not SapAmountFormatException)
        {
            _logger.LogError(ex, "Failed to parse price list query result. Content length: {ContentLength}, Preview: {Preview}",
                jsonContent.Length, jsonContent.Length > 500 ? jsonContent[..500] : jsonContent);
        }

        return (prices, nextLink);
    }

    /// <summary>
    /// Gets prices for specific items using a customer's assigned price list (from OCRD.ListNum).
    /// Resolves the BP price list first, then queries only the requested items from that list.
    /// </summary>
    public async Task<List<ItemPriceByListDto>> GetItemPricesForCustomerAsync(string cardCode, IEnumerable<string> itemCodes, CancellationToken cancellationToken = default)
    {
        var codes = itemCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0) return [];

        var businessPartner = await GetBusinessPartnerByCodeAsync(cardCode, cancellationToken);

        // Falling back to list 1 was silent and wrong. List 1 is the base list and carries 0.00 for
        // a great many items, so a BP lookup that came back empty — an outage, a bad code — priced
        // the whole order from a list the customer does not use and produced zeros that read as
        // real prices. There is no safe default for "which list does this customer buy on".
        if (businessPartner?.PriceListNum is not > 0)
        {
            throw new InvalidOperationException(
                $"Cannot price items for customer {cardCode}: SAP did not return a price list for this business partner.");
        }

        var priceListNum = businessPartner.PriceListNum.Value;

        var prices = await GetItemPricesForPriceListAsync(priceListNum, codes, cancellationToken);

        _logger.LogInformation(
            "Retrieved {Count} customer prices for {CardCode} from price list {PriceListNum} ({ItemCount} items requested)",
            prices.Count,
            cardCode,
            priceListNum,
            codes.Count);

        return prices;
    }

    private async Task<List<ItemPriceByListDto>> GetItemPricesForPriceListAsync(
        int priceListNum,
        IReadOnlyCollection<string> itemCodes,
        CancellationToken cancellationToken)
    {
        return await GetItemPricesForPriceListViaItemsApiAsync(priceListNum, itemCodes, cancellationToken);
    }

    private async Task<List<ItemPriceByListDto>> GetItemPricesForPriceListViaItemsApiAsync(
        int priceListNum,
        IReadOnlyCollection<string> itemCodes,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var safeItemCodes = itemCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(SanitizeODataValue)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (safeItemCodes.Count == 0)
        {
            return [];
        }

        var priceListName = $"Price List {priceListNum}";
        var prices = new Dictionary<string, ItemPriceByListDto>(StringComparer.OrdinalIgnoreCase);
        const int pageSize = 100;

        foreach (var batch in safeItemCodes.Chunk(40))
        {
            var skip = 0;

            while (true)
            {
                var itemFilter = string.Join(" or ", batch.Select(code => $"ItemCode eq '{code}'"));
                // $orderby is not cosmetic: without it SAP is free to return these rows in any
                // order, so which items land on which page changes between identical calls. Paired
                // with the skip arithmetic below, an unordered page boundary is what lets one item
                // vanish from one call and come back on the next.
                var url = $"Items?$select=ItemCode,ItemName,ForeignName,ItemPrices&$filter=ItemType eq 'itItems' and ({itemFilter})&$orderby=ItemCode&$top={pageSize}&$skip={skip}";
                var currentSession = _sessionId;

                var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
                httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                httpRequest.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");

                var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    await HandleAuthFailureAsync(currentSession, cancellationToken);

                    httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
                    httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                    httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    httpRequest.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                    response = await _httpClient.SendAsync(httpRequest, cancellationToken);
                }

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogWarning(
                        "Targeted Items API lookup failed for price list {PriceListNum}: {StatusCode} - {Error}",
                        priceListNum,
                        response.StatusCode,
                        errorContent);
                    break;
                }

                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                var (pageItems, nextLink) = ParseItemPricesFromItemsApi(content, priceListNum, priceListName);

                foreach (var price in pageItems)
                {
                    if (!string.IsNullOrWhiteSpace(price.ItemCode))
                    {
                        prices[price.ItemCode] = price;
                    }
                }

                if (string.IsNullOrEmpty(nextLink))
                {
                    break;
                }

                // Advance by the rows SAP actually returned, not by the page size we asked for.
                // These entities are large — an item carries ~100 ItemPrices rows — so SAP can cut
                // a page short and still hand back a continuation link. Adding the full page size
                // to skip then steps straight over every item in the gap, and they come back
                // unpriced with no error anywhere. The full-catalogue scan above already advances
                // by the row count; this path did not.
                var rowsReturned = GetODataValueCount(content);
                if (rowsReturned <= 0)
                {
                    _logger.LogWarning(
                        "Targeted Items API lookup for price list {PriceListNum} returned an empty page with a continuation link at skip {Skip}; stopping rather than repeating the same page",
                        priceListNum,
                        skip);
                    break;
                }

                skip += rowsReturned;
            }
        }

        // Anything the caller asked about that SAP did not return has no price as far as the rest
        // of the system is concerned, and a sales order line for it would post at 0.00. Name them
        // here, at the point the information is lost, rather than leaving the posting guard to be
        // the first place anyone finds out.
        var missingItemCodes = safeItemCodes
            .Where(code => !prices.ContainsKey(code))
            .ToList();

        if (missingItemCodes.Count > 0)
        {
            _logger.LogWarning(
                "Targeted Items API lookup returned no price on list {PriceListNum} for {MissingCount} of {RequestedCount} requested item(s): {MissingItemCodes}",
                priceListNum,
                missingItemCodes.Count,
                safeItemCodes.Count,
                string.Join(", ", missingItemCodes));
        }

        _logger.LogInformation(
            "Targeted Items API lookup retrieved {Count} prices for price list {PriceListNum}",
            prices.Count,
            priceListNum);

        return prices.Values.ToList();
    }

    /// <summary>
    /// Gets the price for a specific item from a specific price list
    /// </summary>
    public async Task<ItemPriceByListDto?> GetItemPriceFromListAsync(string itemCode, int priceListNum, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var safeItemCode = itemCode.Replace("-", "_").Replace("'", "").ToUpperInvariant();
        var queryCode = $"SHOP_ITEM_PRICE_{safeItemCode}_{priceListNum}";


        // SQL query for specific item and price list - includes FrgnName for fiscalisation
        var safeItem = SanitizeSqlValue(itemCode);
        var sqlText = $@"SELECT T0.""ItemCode"", T1.""ItemName"", T1.""FrgnName"", T0.""PriceList"", {SapSqlAmount.Column("T0", "Price")}, T0.""Currency"" FROM ITM1 T0 INNER JOIN OITM T1 ON T0.""ItemCode"" = T1.""ItemCode"" WHERE T0.""PriceList"" = {priceListNum} AND T0.""ItemCode"" = '{safeItem}'";

        await EnsureSqlQueryAsync(queryCode, $"Price for {itemCode} in List {priceListNum}", sqlText, cancellationToken);

        var url = $"SQLQueries('{queryCode}')/List";

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"read price for {itemCode} in list {priceListNum}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read price for {itemCode} in list {priceListNum} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get item price from list: {StatusCode} - {Error}", response.StatusCode, errorContent);
            return null;
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

        try
        {
            using var doc = JsonDocument.Parse(responseContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                var firstItem = valueArray.EnumerateArray().FirstOrDefault();
                if (firstItem.ValueKind != JsonValueKind.Undefined)
                {
                    return new ItemPriceByListDto
                    {
                        ItemCode = firstItem.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : itemCode,
                        ItemName = firstItem.TryGetProperty("ItemName", out var name) ? name.GetString() : null,
                        ForeignName = firstItem.TryGetProperty("FrgnName", out var frgnName) ? frgnName.GetString() : null,
                        Price = SapSqlAmount.Read(firstItem, "Price"),
                        PriceListNum = firstItem.TryGetProperty("PriceList", out var pl) ? pl.GetInt32() : priceListNum,
                        PriceListName = $"Price List {priceListNum}",
                        Currency = firstItem.TryGetProperty("Currency", out var curr) ? curr.GetString() : null
                    };
                }
            }
        }
        catch (Exception ex) when (ex is not SapAmountFormatException)
        {
            _logger.LogWarning(ex, "Failed to parse item price from list response");
        }

        return null;
    }

    public async Task<Dictionary<string, decimal>> GetSpecialPricesForBPAsync(string cardCode, int? priceListNum, CancellationToken cancellationToken = default)
        => await GetSpecialPricesForBPAsync(cardCode, priceListNum, itemCodes: null, cancellationToken);

    /// <summary>
    /// Every special price SAP would charge today, across all business partners.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SAP keeps every special price it has ever held: on KEFALOS_TEST_3 (2026-10-02) 9 of 11,206 were
    /// current, and reading them all to discard the rest took 113 requests and 94 seconds. This asks
    /// SAP only for the rows that can be current and still runs each through
    /// <see cref="ParseCurrentBusinessPartnerSpecialPrice"/>, so the server filters decide only what
    /// is read, never what is kept.
    /// </para>
    /// <para>
    /// A row is current when its header window covers today or one of its period rows
    /// (<c>SpecialPriceDataAreas</c>) does, and a current period row wins even after the header has
    /// expired. The Service Layer refuses <c>any()</c> on a collection, so period rows are found with
    /// <c>$crossjoin</c>, and any record they name that the header read did not return is read by key.
    /// Both windows reach a day either side of today so no time-zone reading of a SAP date makes a
    /// filter narrower than the parser. A row missed here is charged at list price (order 2209,
    /// 2026-07-27).
    /// </para>
    /// <para>
    /// Production holds most of its special prices current: on 9 December 2026 the header read was
    /// 8,624 rows, and reading them 100 at a time, one page after another, was 87 round trips at about
    /// 0.6 s each and nearly all of the 50 s the Sync special prices button kept someone waiting, five
    /// times that day. The header read now has <see cref="SpecialPricePagesInFlight"/> pages at SAP at
    /// once (<see cref="ReadSapRowPagesConcurrentlyAsync"/>) and hands the rows over in the same order.
    /// OSPP is not on SAP's SQL table allowlist, so one SQL read is not available.
    /// </para>
    /// </remarks>
    public async Task<List<BusinessPartnerSpecialPriceDto>> GetAllSpecialPricesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var syncHttpClient = GetLongRunningHttpClient();

        var todayUtc = DateTime.UtcNow.Date;
        var result = new Dictionary<string, BusinessPartnerSpecialPriceDto>(StringComparer.OrdinalIgnoreCase);
        var readKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filteredOutCount = 0;

        void Evaluate(JsonElement item)
        {
            if (TryGetSpecialPriceKey(item, out var key, out _, out _))
                readKeys.Add(key);

            var specialPrice = ParseCurrentBusinessPartnerSpecialPrice(item, todayUtc);
            if (specialPrice is null)
            {
                filteredOutCount++;
                return;
            }

            result[$"{specialPrice.CardCode}::{specialPrice.ItemCode}"] = specialPrice;
        }

        var headerFilter = Uri.EscapeDataString(BuildCurrentSpecialPriceHeaderFilter(todayUtc));
        var headerRowCount = await ReadSapRowPagesConcurrentlyAsync(
            syncHttpClient,
            $"SpecialPrices?$filter={headerFilter}&$orderby=CardCode,ItemCode",
            $"SpecialPrices/$count?$filter={headerFilter}",
            SpecialPricePagesInFlight,
            Evaluate,
            "special prices with a current header",
            cancellationToken);

        var periodKeys = new Dictionary<string, (string CardCode, string ItemCode)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await ReadSapRowPagesAsync(
                syncHttpClient,
                BuildCurrentSpecialPricePeriodCrossJoin(todayUtc),
                row =>
                {
                    if (row.TryGetProperty("SpecialPrices", out var header) &&
                        TryGetSpecialPriceKey(header, out var key, out var cardCode, out var itemCode))
                    {
                        periodKeys[key] = (cardCode, itemCode);
                    }
                },
                "special price periods in force",
                cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            // The header read alone can miss a date-banded price, so read everything rather than
            // return a set that may be short.
            _logger.LogWarning(ex, "Could not list the special price periods in force; reading every special price instead");
            periodKeys.Clear();
            await ReadSapRowPagesAsync(
                syncHttpClient,
                "SpecialPrices?$orderby=CardCode,ItemCode",
                item =>
                {
                    if (!TryGetSpecialPriceKey(item, out var key, out _, out _) || !readKeys.Contains(key))
                        Evaluate(item);
                },
                "every special price",
                cancellationToken);
        }

        var unreadPeriodKeys = periodKeys
            .Where(entry => !readKeys.Contains(entry.Key))
            .Select(entry => entry.Value)
            .ToList();

        foreach (var keyFilter in BuildSpecialPriceKeyFilters(unreadPeriodKeys))
        {
            await ReadSapRowPagesAsync(
                syncHttpClient,
                $"SpecialPrices?$filter={Uri.EscapeDataString(keyFilter)}&$orderby=CardCode,ItemCode",
                Evaluate,
                "special prices with a period in force",
                cancellationToken);
        }

        _logger.LogInformation(
            "Special price sync read {HeaderRowCount} rows with a current header window and {PeriodKeyCount} with a period in force, {UnreadPeriodKeyCount} of them by key",
            headerRowCount,
            periodKeys.Count,
            unreadPeriodKeys.Count);

        if (filteredOutCount > 0)
        {
            _logger.LogInformation(
                "Filtered out {Count} inactive or expired special price records during full SAP sync",
                filteredOutCount);
        }

        _logger.LogInformation(
            "Retrieved {Count} active special prices across all business partners",
            result.Count);

        return result.Values.ToList();
    }

    // Every row whose header window could include today; the parser makes the exact call.
    internal static string BuildCurrentSpecialPriceHeaderFilter(DateTime todayUtc)
    {
        var (from, to) = SpecialPriceFilterWindow(todayUtc);
        return $"(ValidFrom eq null or ValidFrom le '{to}') and (ValidTo eq null or ValidTo ge '{from}')";
    }

    // One row per period row that could be in force today, carrying its record's key.
    internal static string BuildCurrentSpecialPricePeriodCrossJoin(DateTime todayUtc)
    {
        var (from, to) = SpecialPriceFilterWindow(todayUtc);
        const string area = "SpecialPrices/SpecialPriceDataAreas";
        var expand = $"SpecialPrices($select=CardCode,ItemCode),{area}($select=DateFrom,Dateto)";
        var filter =
            $"SpecialPrices/CardCode eq {area}/BPCode and SpecialPrices/ItemCode eq {area}/ItemNo" +
            $" and ({area}/DateFrom eq null or {area}/DateFrom le '{to}')" +
            $" and ({area}/Dateto eq null or {area}/Dateto ge '{from}')";

        return $"$crossjoin(SpecialPrices,{area})" +
               $"?$expand={Uri.EscapeDataString(expand)}" +
               $"&$filter={Uri.EscapeDataString(filter)}" +
               $"&$orderby={Uri.EscapeDataString("SpecialPrices/CardCode,SpecialPrices/ItemCode")}";
    }

    private static (string From, string To) SpecialPriceFilterWindow(DateTime todayUtc) =>
        (todayUtc.Date.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
         todayUtc.Date.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    internal static List<string> BuildSpecialPriceKeyFilters(IEnumerable<(string CardCode, string ItemCode)> keys)
    {
        static string Literal(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

        var filters = new List<string>();
        var current = new StringBuilder();

        foreach (var (cardCode, itemCode) in keys)
        {
            var clause = $"(CardCode eq {Literal(cardCode)} and ItemCode eq {Literal(itemCode)})";
            if (current.Length > 0 && current.Length + " or ".Length + clause.Length > MaxSpecialPricesFilterLength)
            {
                filters.Add(current.ToString());
                current.Clear();
            }

            if (current.Length > 0)
                current.Append(" or ");
            current.Append(clause);
        }

        if (current.Length > 0)
            filters.Add(current.ToString());

        return filters;
    }

    private static bool TryGetSpecialPriceKey(JsonElement item, out string key, out string cardCode, out string itemCode)
    {
        key = cardCode = itemCode = string.Empty;
        if (!item.TryGetProperty("CardCode", out var cardCodeProp) || cardCodeProp.ValueKind != JsonValueKind.String ||
            !item.TryGetProperty("ItemCode", out var itemCodeProp) || itemCodeProp.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        cardCode = cardCodeProp.GetString()!;
        itemCode = itemCodeProp.GetString()!;
        key = $"{cardCode}::{itemCode}";
        return true;
    }

    /// <summary>Rows asked for per page by the paged row reads, and the page size SAP is asked to keep to.</summary>
    private const int RowPageSize = 100;

    /// <summary>How many pages of the special price header read are at SAP at once.</summary>
    /// <remarks>
    /// The read runs on the long-running client, whose connections are its own
    /// (<see cref="SAPSettings.MaxConcurrentRequests"/> of them), so these never queue other people's
    /// SAP calls behind them.
    /// </remarks>
    internal const int SpecialPricePagesInFlight = 4;

    // Pages a read to the end, resuming at the rows actually received: SAP can cut a page short and
    // still send a continuation link (see CustomerItemPricePagingTests). Returns where the read ended,
    // which from the default start is the rows read.
    private async Task<int> ReadSapRowPagesAsync(
        HttpClient httpClient,
        string query,
        Action<JsonElement> onRow,
        string description,
        CancellationToken cancellationToken,
        int startSkip = 0)
    {
        var skip = startSkip;

        while (true)
        {
            var (count, hasNextLink) = await ReadSapRowPageAsync(
                httpClient, query, skip, RowPageSize, onRow, description, cancellationToken);
            skip += count;

            if (count == 0 || (!hasNextLink && count < RowPageSize))
                return skip;
        }
    }

    /// <summary>
    /// A paged read with up to <paramref name="pagesInFlight"/> pages at SAP at once, handing every row
    /// to <paramref name="onRow"/> in the order the one-page-at-a-time read would. Returns the rows read.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SAP counts the rows first, and the read is cut into windows of <see cref="RowPageSize"/> at fixed
    /// offsets. A page SAP cuts short inside a window, with a continuation link, is resumed at the rows
    /// received until the window is full, as the one-page-at-a-time read resumes it. Past the last window,
    /// or from the start when SAP could not count, the read carries on one page at a time until a page says
    /// there are no more, so rows added after the count are read too.
    /// </para>
    /// <para>
    /// Rows are handed over only once every window is in, so <paramref name="onRow"/> runs on one thread.
    /// </para>
    /// </remarks>
    private async Task<int> ReadSapRowPagesConcurrentlyAsync(
        HttpClient httpClient,
        string query,
        string countUrl,
        int pagesInFlight,
        Action<JsonElement> onRow,
        string description,
        CancellationToken cancellationToken)
    {
        int expected;
        try
        {
            expected = await ReadSapCountAsync(countUrl, $"count {description}", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not count {Description}; reading them one page after another", description);
            expected = 0;
        }

        var windowCount = Math.Max(0, (expected + RowPageSize - 1) / RowPageSize);
        var windows = new (List<JsonElement> Rows, bool Ended)[windowCount];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, windowCount),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, pagesInFlight), CancellationToken = cancellationToken },
            async (window, token) =>
                windows[window] = await ReadSapRowWindowAsync(httpClient, query, window * RowPageSize, description, token));

        var read = 0;
        foreach (var (rows, _) in windows)
        {
            foreach (var row in rows)
                onRow(row);

            read += rows.Count;
        }

        if (windowCount == 0 || !windows[^1].Ended)
        {
            var carriedOnFrom = windowCount * RowPageSize;
            read += await ReadSapRowPagesAsync(
                httpClient, query, onRow, description, cancellationToken, startSkip: carriedOnFrom) - carriedOnFrom;
        }

        return read;
    }

    /// <summary>
    /// The <see cref="RowPageSize"/> rows from <paramref name="skip"/>, and whether SAP said the read ends
    /// inside them.
    /// </summary>
    private async Task<(List<JsonElement> Rows, bool Ended)> ReadSapRowWindowAsync(
        HttpClient httpClient,
        string query,
        int skip,
        string description,
        CancellationToken cancellationToken)
    {
        var rows = new List<JsonElement>();

        while (rows.Count < RowPageSize)
        {
            var requested = RowPageSize - rows.Count;
            var (count, hasNextLink) = await ReadSapRowPageAsync(
                httpClient, query, skip + rows.Count, requested, row => rows.Add(row.Clone()), description, cancellationToken);

            if (count == 0 || (!hasNextLink && count < requested))
                return (rows, true);
        }

        return (rows, false);
    }

    /// <summary>One page: its rows handed to <paramref name="onRow"/>, and whether SAP linked a next one.</summary>
    private async Task<(int Count, bool HasNextLink)> ReadSapRowPageAsync(
        HttpClient httpClient,
        string query,
        int skip,
        int top,
        Action<JsonElement> onRow,
        string description,
        CancellationToken cancellationToken)
    {
        var url = $"{query}&$top={top}&$skip={skip}";
        var requestSession = _sessionId;

        HttpRequestMessage CreateRequest()
        {
            var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            httpRequest.Headers.Add("Prefer", $"odata.maxpagesize={RowPageSize}");
            return httpRequest;
        }

        var response = await SendSapRequestWithTransientRetryAsync(
            httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseHeadersRead,
            $"{description} at skip {skip}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(requestSession, cancellationToken);
            response.Dispose();
            response = await SendSapRequestWithTransientRetryAsync(
                httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseHeadersRead,
                $"{description} at skip {skip} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;
        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Failed to retrieve {description} from SAP: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(content);
        var count = 0;

        if (doc.RootElement.TryGetProperty("value", out var valueArray))
        {
            foreach (var row in valueArray.EnumerateArray())
            {
                count++;
                onRow(row);
            }
        }

        var hasNextLink = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _);
        return (count, hasNextLink);
    }

    public async Task<Dictionary<string, decimal>> GetSpecialPricesForBPAsync(string cardCode, int? priceListNum, IEnumerable<string>? itemCodes, CancellationToken cancellationToken = default)
        => (await GetSpecialPricesForBPWithStatusAsync(cardCode, priceListNum, itemCodes, cancellationToken)).Prices;

    public async Task<SpecialPriceLookupResult> GetSpecialPricesForBPWithStatusAsync(string cardCode, int? priceListNum, IEnumerable<string>? itemCodes, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        // The customer's own rows and its price list's period and volume discounts (*46) come back
        // in one read; SpecialPriceScope decides between them once both are known.
        var safeCardCodes = SpecialPriceScope.CardCodes(cardCode, priceListNum)
            .Select(SanitizeODataValue)
            .ToList();
        var safeItemCodes = itemCodes?
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(SanitizeODataValue)
            .ToList();

        // Use OData SpecialPrices endpoint — OSPP is not on the SQL table allowlist.
        // Fetch the full entity so we can honor validity windows and ignore expired BP overrides.
        var currentRows = new List<(string CardCode, string ItemCode, decimal Price)>();
        const int pageSize = 100;
        var todayUtc = DateTime.UtcNow.Date;
        var filteredOutCount = 0;
        var lookupComplete = true;
        var itemCodeBatches = BuildSpecialPriceItemCodeBatches(safeCardCodes, safeItemCodes);

        if (safeItemCodes is { Count: > 0 } && itemCodeBatches.Count > 1)
        {
            _logger.LogInformation(
                "Fetching special prices for BP {CardCode} in {BatchCount} SAP-safe batches for {ItemCount} requested items",
                cardCode,
                itemCodeBatches.Count,
                safeItemCodes.Count);
        }

        try
        {
            foreach (var itemCodeBatch in itemCodeBatches)
            {
                var skip = 0;

                while (true)
                {
                    var filter = BuildSpecialPriceFilter(safeCardCodes, itemCodeBatch);
                    var url = $"SpecialPrices?$filter={filter}&$top={pageSize}&$skip={skip}";
                    var requestSession = _sessionId;

                    var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
                    httpRequest.Headers.Add("Cookie", $"B1SESSION={requestSession}");
                    httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    httpRequest.Headers.Add("Prefer", "odata.maxpagesize=100");

                    var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

                    if (response.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        await HandleAuthFailureAsync(requestSession, cancellationToken);

                        httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
                        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                        httpRequest.Headers.Add("Prefer", "odata.maxpagesize=100");
                        response = await _httpClient.SendAsync(httpRequest, cancellationToken);
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                        _logger.LogWarning("Failed to get special prices for BP {CardCode}: {StatusCode} - {Error}",
                            cardCode, response.StatusCode, errorContent);
                        break;
                    }

                    var content = await response.Content.ReadAsStringAsync(cancellationToken);
                    using var doc = JsonDocument.Parse(content);
                    var count = 0;

                    if (doc.RootElement.TryGetProperty("value", out var valueArray))
                    {
                        foreach (var item in valueArray.EnumerateArray())
                        {
                            count++;
                            var itemCode = item.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null;
                            if (string.IsNullOrWhiteSpace(itemCode))
                                continue;

                            if (!TryExtractCurrentSpecialPrice(item, todayUtc, out var price))
                            {
                                filteredOutCount++;
                                continue;
                            }

                            var rowCardCode = item.TryGetProperty("CardCode", out var cc) ? cc.GetString() : null;
                            currentRows.Add((rowCardCode ?? string.Empty, itemCode, price));
                        }
                    }

                    // No more pages
                    if (count < pageSize)
                        break;

                    skip += pageSize;
                }
            }
        }
        catch (Exception ex)
        {
            // Swallowed on purpose so a special-price outage does not take pricing down with it,
            // but the caller is told the result is partial — see SpecialPriceLookupResult.
            lookupComplete = false;
            _logger.LogWarning(ex, "Error fetching special prices for BP {CardCode}", cardCode);
        }

        var result = SpecialPriceScope.Resolve(cardCode, currentRows);

        if (filteredOutCount > 0)
        {
            _logger.LogInformation(
                "Filtered out {Count} inactive or expired special prices for BP {CardCode}",
                filteredOutCount,
                cardCode);
        }

        var scope = safeItemCodes is { Count: > 0 } ? $" across {safeItemCodes.Count} requested items" : string.Empty;

        if (!lookupComplete)
        {
            // Must not read as "this customer has none" — that is what made an incomplete lookup
            // indistinguishable from a genuine empty result in the 2026-07-27 logs.
            _logger.LogWarning(
                "Special price lookup for BP {CardCode} did not complete{Scope}; returning {Count} price(s), which may be missing negotiated prices. Anything priced from this result can be too high.",
                cardCode,
                scope,
                result.Count);
        }
        else
        {
            _logger.LogInformation(
                "Retrieved {Count} active special prices for BP {CardCode}{Scope}",
                result.Count,
                cardCode,
                scope);
        }

        return new SpecialPriceLookupResult(result, lookupComplete);
    }

    internal static BusinessPartnerSpecialPriceDto? ParseCurrentBusinessPartnerSpecialPrice(JsonElement item, DateTime todayUtc)
    {
        var cardCode = item.TryGetProperty("CardCode", out var cardCodeProp)
            ? cardCodeProp.GetString()?.Trim()
            : null;
        var itemCode = item.TryGetProperty("ItemCode", out var itemCodeProp)
            ? itemCodeProp.GetString()?.Trim()
            : null;

        if (string.IsNullOrWhiteSpace(cardCode) || string.IsNullOrWhiteSpace(itemCode))
        {
            return null;
        }

        if (!TryExtractCurrentSpecialPrice(item, todayUtc, out var price, out var validFrom, out var validTo))
        {
            return null;
        }

        var isActive = !TryGetSpecialPriceActiveFlag(item, out var active) || active;

        return new BusinessPartnerSpecialPriceDto
        {
            CardCode = cardCode,
            ItemCode = itemCode,
            Price = price,
            ValidFrom = validFrom,
            ValidTo = validTo,
            IsActive = isActive
        };
    }

    private const int MaxSpecialPricesFilterLength = 1200;

    private static List<IReadOnlyList<string>> BuildSpecialPriceItemCodeBatches(
        IReadOnlyList<string> safeCardCodes,
        IReadOnlyList<string>? safeItemCodes)
    {
        if (safeItemCodes is not { Count: > 0 })
            return new List<IReadOnlyList<string>> { Array.Empty<string>() };

        var batches = new List<IReadOnlyList<string>>();
        var currentBatch = new List<string>();

        foreach (var safeItemCode in safeItemCodes)
        {
            currentBatch.Add(safeItemCode);

            if (currentBatch.Count <= 1 || BuildSpecialPriceFilter(safeCardCodes, currentBatch).Length <= MaxSpecialPricesFilterLength)
                continue;

            currentBatch.RemoveAt(currentBatch.Count - 1);
            batches.Add(currentBatch);
            currentBatch = new List<string> { safeItemCode };
        }

        if (currentBatch.Count > 0)
            batches.Add(currentBatch);

        return batches;
    }

    internal static string BuildSpecialPriceFilter(IReadOnlyList<string> safeCardCodes, IReadOnlyCollection<string> safeItemCodes)
    {
        var filter = safeCardCodes.Count == 1
            ? $"CardCode eq '{safeCardCodes[0]}'"
            : $"({string.Join(" or ", safeCardCodes.Select(code => $"CardCode eq '{code}'"))})";
        if (safeItemCodes.Count == 0)
            return filter;

        var itemFilter = string.Join(" or ", safeItemCodes.Select(code => $"ItemCode eq '{code}'"));
        return $"{filter} and ({itemFilter})";
    }

    internal static bool TryExtractCurrentSpecialPrice(JsonElement item, DateTime todayUtc, out decimal price)
        => TryExtractCurrentSpecialPrice(item, todayUtc, out price, out _, out _);

    /// <summary>
    /// The special price SAP would charge today, and the validity window of the row it came from:
    /// a period discount's own dates when one is current, otherwise the header's.
    /// </summary>
    /// <remarks>
    /// The window has to be the source row's. The catalogue stores it and filters on it between
    /// syncs, so a period price stored under the header's open-ended window keeps being charged
    /// after SAP has stopped charging it.
    /// </remarks>
    private static bool TryExtractCurrentSpecialPrice(
        JsonElement item,
        DateTime todayUtc,
        out decimal price,
        out DateTime? validFrom,
        out DateTime? validTo)
    {
        price = 0m;
        validFrom = null;
        validTo = null;

        if (TryGetSpecialPriceActiveFlag(item, out var isActive) && !isActive)
            return false;

        if (TryGetSpecialPriceFromDataAreas(item, todayUtc, out price, out validFrom, out validTo))
            return true;

        if (TryGetSpecialPriceDateRange(item, out validFrom, out validTo) &&
            !IsSpecialPriceDateRangeActive(validFrom, validTo, todayUtc))
        {
            return false;
        }

        return TryGetSpecialPriceValue(item, out price);
    }

    // The period rows (SPP1) of a special price. A row in force today wins; with none in force the
    // caller falls through to the header, because SAP does the same: CompanyService_GetItemPrice on
    // KEFALOS_TEST_3 (2026-09-29) priced MAC002/YOG001 at its header special price on 2023-12-15,
    // after its only period row had ended but while the header was still valid.
    private static bool TryGetSpecialPriceFromDataAreas(
        JsonElement item,
        DateTime todayUtc,
        out decimal price,
        out DateTime? validFrom,
        out DateTime? validTo)
    {
        price = 0m;
        validFrom = null;
        validTo = null;

        if (!item.TryGetProperty("SpecialPriceDataAreas", out var dataAreas) ||
            dataAreas.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var area in dataAreas.EnumerateArray())
        {
            if (TryGetSpecialPriceActiveFlag(area, out var isAreaActive) && !isAreaActive)
                continue;

            if (TryGetSpecialPriceDateRange(area, out var areaFrom, out var areaTo) &&
                !IsSpecialPriceDateRangeActive(areaFrom, areaTo, todayUtc))
            {
                continue;
            }

            validFrom = areaFrom;
            validTo = areaTo;

            if (TryGetSpecialPriceValue(area, out price))
                return true;
        }

        validFrom = null;
        validTo = null;
        return false;
    }

    private static bool TryGetSpecialPriceValue(JsonElement element, out decimal price)
    {
        foreach (var propertyName in new[] { "PriceAfterDiscount", "SpecialPrice", "Price" })
        {
            if (!element.TryGetProperty(propertyName, out var value))
                continue;

            if (TryGetDecimalValue(value, out price) && price > 0)
                return true;
        }

        price = 0m;
        return false;
    }

    private static bool TryGetSpecialPriceDateRange(JsonElement element, out DateTime? validFrom, out DateTime? validTo)
    {
        validFrom = TryGetNamedDate(element, "DateFrom", "ValidFrom", "EffectiveFrom", "FromDate", "StartDate");
        // "Dateto" is how SpecialPriceDataArea spells it, and property lookup is case-sensitive.
        validTo = TryGetNamedDate(element, "DateTo", "Dateto", "ValidTo", "EffectiveTo", "ToDate", "EndDate");
        return validFrom.HasValue || validTo.HasValue;
    }

    private static DateTime? TryGetNamedDate(JsonElement element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (!element.TryGetProperty(propertyName, out var value))
                continue;

            var parsed = TryParseServiceLayerDate(value);
            if (parsed.HasValue)
                return parsed.Value;
        }

        return null;
    }

    private static bool IsSpecialPriceDateRangeActive(DateTime? validFrom, DateTime? validTo, DateTime todayUtc)
    {
        if (validFrom.HasValue && validFrom.Value.Date > todayUtc)
            return false;

        if (validTo.HasValue && validTo.Value.Date < todayUtc)
            return false;

        return true;
    }

    private static DateTime? TryParseServiceLayerDate(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
            return null;

        if (value.ValueKind == JsonValueKind.String)
        {
            return TryParseServiceLayerDate(value.GetString());
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var unixMilliseconds))
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).UtcDateTime.Date;
        }

        return null;
    }

    private static DateTime? TryParseServiceLayerDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim();

        const string sapDatePrefix = "/Date(";
        if (value.StartsWith(sapDatePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var endIndex = value.IndexOf(')', sapDatePrefix.Length);
            if (endIndex > sapDatePrefix.Length)
            {
                var timestamp = value[sapDatePrefix.Length..endIndex];
                var plusIndex = timestamp.IndexOf('+', 1);
                var minusIndex = timestamp.IndexOf('-', 1);
                var offsetIndex = plusIndex > 0
                    ? plusIndex
                    : minusIndex > 0
                        ? minusIndex
                        : -1;

                TimeSpan? offset = null;

                if (offsetIndex > 0)
                {
                    var offsetValue = timestamp[offsetIndex..];
                    timestamp = timestamp[..offsetIndex];

                    if (offsetValue.Length == 5 &&
                        int.TryParse(offsetValue[1..3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) &&
                        int.TryParse(offsetValue[3..5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
                    {
                        offset = new TimeSpan(hours, minutes, 0);
                        if (offsetValue[0] == '-')
                        {
                            offset = -offset.Value;
                        }
                    }
                }

                if (long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixMilliseconds))
                {
                    var date = DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds);
                    return offset.HasValue ? date.ToOffset(offset.Value).Date : date.Date;
                }
            }
        }

        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dateTimeOffset))
        {
            return dateTimeOffset.Date;
        }

        if (DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dateTime))
        {
            return dateTime.Date;
        }

        return null;
    }

    private static bool TryGetSpecialPriceActiveFlag(JsonElement element, out bool isActive)
    {
        foreach (var propertyName in new[] { "Active", "Valid" })
        {
            if (!element.TryGetProperty(propertyName, out var value))
                continue;

            if (TryGetBooleanValue(value, out isActive))
                return true;
        }

        isActive = false;
        return false;
    }

    private static bool TryGetBooleanValue(JsonElement value, out bool result)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.True:
                result = true;
                return true;
            case JsonValueKind.False:
                result = false;
                return true;
            case JsonValueKind.String:
                var rawValue = value.GetString();
                if (string.Equals(rawValue, "tYES", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rawValue, "Y", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rawValue, "Yes", StringComparison.OrdinalIgnoreCase))
                {
                    result = true;
                    return true;
                }

                if (string.Equals(rawValue, "tNO", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rawValue, "N", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rawValue, "No", StringComparison.OrdinalIgnoreCase))
                {
                    result = false;
                    return true;
                }

                return bool.TryParse(rawValue, out result);
            default:
                result = false;
                return false;
        }
    }

    private static bool TryGetDecimalValue(JsonElement value, out decimal result)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                return value.TryGetDecimal(out result);
            case JsonValueKind.String:
                return decimal.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out result);
            default:
                result = 0m;
                return false;
        }
    }

    #endregion

    #region Incoming Payment Operations

    public async Task<List<IncomingPayment>> GetIncomingPaymentsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        return await ReadDocumentPagesAsync<IncomingPayment>(
            "IncomingPayments",
            filterExpression: null,
            IncomingPaymentSelect,
            "get incoming payments",
            cancellationToken);
    }


    public async Task<List<IncomingPayment>> GetPagedIncomingPaymentsAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        const int maxRetries = 3;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                await EnsureAuthenticatedAsync(cancellationToken);
                var currentSession = _sessionId;

                var skip = (page - 1) * pageSize;
                var filter = $"$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";
                var url = $"IncomingPayments?{filter}&{IncomingPaymentSelect}";

                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                var response = await _httpClient.SendAsync(request, cancellationToken);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    await HandleAuthFailureAsync(currentSession, cancellationToken);

                    request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                    request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    response = await _httpClient.SendAsync(request, cancellationToken);
                }

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogError("Failed to get paged incoming payments: {StatusCode} - {Error}", response.StatusCode, errorContent);
                    throw new SapReadFailedException(response.StatusCode, $"Failed to get incoming payments: {response.StatusCode} - {errorContent}");
                }

                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                var result = JsonSerializer.Deserialize<SAPResponse<IncomingPayment>>(content);

                return result?.Value ?? new List<IncomingPayment>();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // Client canceled â€” don't retry
            }
            catch (Exception ex) when (attempt < maxRetries && IsTransientError(ex))
            {
                _logger.LogWarning(ex, "Transient error on attempt {Attempt}/{MaxRetries} retrieving incoming payments, retrying...", attempt, maxRetries);
                // Session will be re-validated by EnsureAuthenticatedAsync on next attempt.
                // If the session is truly dead, the 401 handler (HandleAuthFailureAsync) will catch it.
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
            }
        }

        // Should not be reached, but satisfy compiler
        throw new Exception("Failed to get incoming payments after all retry attempts");
    }

    /// <summary>
    /// Determines whether an exception is a transient network/connection error worth retrying.
    /// </summary>
    private static bool IsTransientError(Exception ex)
    {
        return ex is HttpRequestException
            || ex is TaskCanceledException
            || ex is IOException
            || (ex.InnerException != null && IsTransientError(ex.InnerException));
    }

    public async Task<IncomingPayment?> GetIncomingPaymentByDocEntryAsync(
        int docEntry,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"IncomingPayments({docEntry})?{IncomingPaymentSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get incoming payment {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get incoming payment: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<IncomingPayment>(content);
    }

    public async Task<IncomingPayment?> GetIncomingPaymentByDocNumAsync(
        int docNum,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filter = $"$filter=DocNum eq {docNum}";
        var url = $"IncomingPayments?{filter}&{IncomingPaymentSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get incoming payment by DocNum {DocNum}: {StatusCode} - {Error}", docNum, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get incoming payment: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<IncomingPayment>>(content);

        return result?.Value?.FirstOrDefault();
    }

    public async Task<List<IncomingPayment>> GetIncomingPaymentsByCustomerAsync(
        string cardCode,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var safeCardCode = SanitizeODataValue(cardCode);
        var allPayments = new List<IncomingPayment>();
        int skip = 0;
        const int pageSize = 500;
        const int sapDefaultPageSize = 20;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"IncomingPayments?$filter=CardCode eq '{safeCardCode}' and Cancelled eq 'tNO'&{IncomingPaymentSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get incoming payments for customer {CardCode}: {StatusCode} - {Error}", cardCode, response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get incoming payments: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pagePayments = JsonSerializer.Deserialize<List<IncomingPayment>>(valueArray.GetRawText()) ?? new List<IncomingPayment>();

            if (pagePayments.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allPayments.AddRange(pagePayments);
                skip += pagePayments.Count;
                var hasNextLink = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                                  doc.RootElement.TryGetProperty("@odata.nextLink", out _);
                hasMore = hasNextLink ||
                          pagePayments.Count == pageSize ||
                          pagePayments.Count >= sapDefaultPageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} incoming payments for customer {CardCode}", allPayments.Count, cardCode);
        return allPayments;
    }

    public async Task<List<IncomingPayment>> GetIncomingPaymentsByCustomerAsync(
        string cardCode,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var safeCardCode = SanitizeODataValue(cardCode);
        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allPayments = new List<IncomingPayment>();
        int skip = 0;
        const int pageSize = 500;
        const int sapDefaultPageSize = 20;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"IncomingPayments?$filter=CardCode eq '{safeCardCode}' and DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}' and Cancelled eq 'tNO'&{IncomingPaymentSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get incoming payments for customer {CardCode} between {FromDate} and {ToDate}: {StatusCode} - {Error}",
                    cardCode, fromDateStr, toDateStr, response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get incoming payments: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pagePayments = JsonSerializer.Deserialize<List<IncomingPayment>>(valueArray.GetRawText()) ?? new List<IncomingPayment>();

            if (pagePayments.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allPayments.AddRange(pagePayments);
                skip += pagePayments.Count;
                var hasNextLink = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                                  doc.RootElement.TryGetProperty("@odata.nextLink", out _);
                hasMore = hasNextLink ||
                          pagePayments.Count == pageSize ||
                          pagePayments.Count >= sapDefaultPageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} incoming payments for customer {CardCode} between {FromDate} and {ToDate}",
            allPayments.Count, cardCode, fromDateStr, toDateStr);
        return allPayments;
    }

    public async Task<List<IncomingPayment>> GetIncomingPaymentsByDateRangeAsync(
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allPayments = new List<IncomingPayment>();
        int skip = 0;
        const int pageSize = 500;
        const int sapDefaultPageSize = 20;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"IncomingPayments?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}' and Cancelled eq 'tNO'&{IncomingPaymentSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get incoming payments by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get incoming payments: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<IncomingPayment>>(valueArray.GetRawText()) ?? new List<IncomingPayment>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allPayments.AddRange(pageItems);
                skip += pageItems.Count;
                var hasNextLink = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                                  doc.RootElement.TryGetProperty("@odata.nextLink", out _);
                hasMore = hasNextLink ||
                          pageItems.Count == pageSize ||
                          pageItems.Count >= sapDefaultPageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} incoming payments for date range {From} to {To}", allPayments.Count, fromDateStr, toDateStr);
        return allPayments;
    }

    #endregion

    #region Stock Quantity Operations

    /// <summary>
    /// One recurring query object per warehouse. <c>V2</c> since the quantities are selected as text
    /// (<see cref="SapSqlAmount"/>).
    /// </summary>
    /// <remarks>
    /// A new code rather than new text under the old one, here and for <see cref="WarehouseBatchesQueryPrefix"/>,
    /// <see cref="NonBatchStockQueryPrefix"/>, <c>BATCH_SEARCH_V2</c>, <c>SHOP_PRICES_V2</c> and <c>SALES_QTY_V2</c>. A build from
    /// before the change reads these rows with <c>JsonElement.GetDecimal()</c>, which throws on text inside a
    /// parser that logs and answers an empty list: no stock, no batches. Such a build runs beside this one
    /// across every blue/green cutover, and for good on a node nobody deployed to, and each would otherwise
    /// rewrite the other's statement once an hour. With codes of their own the two never meet. The old
    /// objects stay behind in SAP; a SQLQueries object cannot practically be deleted. The codes still start
    /// with their read family's name (<c>SAPSettings.ReadFamilies</c>).
    /// </remarks>
    private const string StockQueryPrefix = "STOCK_QTY_V2_";

    /// <summary>A warehouse's whole batch read. <c>V2</c> for the reason <see cref="StockQueryPrefix"/> is.</summary>
    private const string WarehouseBatchesQueryPrefix = "WHS_BATCHES_V2_";

    /// <summary>
    /// One recurring query object per warehouse, matching <c>WHS_BATCHES_</c>. Never built per
    /// request: a SQLQueries object cannot practically be deleted, so a code that varies per call
    /// leaves a permanent OUQR row behind on every call.
    /// </summary>
    private const string NonBatchStockQueryPrefix = "NOBATCH_QTY_V2_";

    public async Task<List<StockQuantityDto>> GetStockQuantitiesInWarehouseAsync(
        string warehouseCode,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var queryCode = $"{StockQueryPrefix}{warehouseCode.Replace("-", "_").ToUpperInvariant()}";


        // SQL query to get stock quantities - conditionally include custom packaging code fields
        var customFieldsSql = _settings.UseCustomFields
            ? @",
            T0.""U_PackagingCode"" as ""PackagingCode"",
            T0.""U_PackagingCodeLabels"" as ""PackagingCodeLabels"",
            T0.""U_PackagingCodeLids"" as ""PackagingCodeLids"""
            : "";

        // No trailing whitespace on any line — SAP strips it before storing, so a line ending in a
        // space makes the stored text never compare equal and every probe re-PATCHes.
        var sqlText = $@"SELECT
            T0.""ItemCode"",
            T0.""ItemName"",
            T0.""CodeBars"" as ""BarCode"",
            T1.""WhsCode"" as ""WarehouseCode"",
            {SapSqlAmount.Column("T1", "OnHand", "InStock")},
            {SapSqlAmount.Column("T1", "IsCommited", "Committed")},
            {SapSqlAmount.Column("T1", "OnOrder", "Ordered")},
            T0.""InvntryUom"" as ""UoM""{customFieldsSql}
        FROM OITM T0
        INNER JOIN OITW T1 ON T0.""ItemCode"" = T1.""ItemCode""
        WHERE T1.""WhsCode"" = '{SanitizeSqlValue(warehouseCode)}'
        ORDER BY T0.""ItemCode""";

        // Create the SQL query
        await EnsureSqlQueryAsync(queryCode, $"Stock Quantities in {warehouseCode}", sqlText, cancellationToken);

        // Execute the query and retrieve results
        return await ExecuteStockQueryAsync(queryCode, warehouseCode, cancellationToken);
    }

    /// <summary>
    /// Every item and warehouse SAP is currently holding below zero.
    /// </summary>
    /// <remarks>
    /// <para>The outcome measure for the whole negative-stock effort. Everything else in this area
    /// is a guard against a document that <i>would</i> take stock under; this counts the ones that
    /// already did, which is the only number that says whether any of it worked.</para>
    ///
    /// <para><b>One statement, one object, one question.</b> The SQL below is character-for-character
    /// what <c>scripts/NegativeStock/report_negative_stock.py</c> sends, and both derive the query
    /// code the same way — so they resolve to the same SAP object and cannot drift into measuring
    /// slightly different things. The baseline a person takes by hand and the daily figure the job
    /// records are the same measurement, which is the point of having both.</para>
    ///
    /// <para>Company-wide and cheap: one indexed comparison over OITW rather than a per-warehouse
    /// scan. Callers filter to the warehouses they care about.</para>
    /// </remarks>
    public async Task<List<StockQuantityDto>> GetNegativeStockAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var queryCode = BuildContentAddressedQueryCode("NEGSTK_WHS", NegativeStockSql);
        await EnsureSqlQueryAsync(queryCode, "Negative warehouse stock", NegativeStockSql, cancellationToken);

        return await ExecuteStockQueryAsync(queryCode, "<all warehouses>", cancellationToken);
    }

    /// <summary>
    /// Kept as a constant so it is one permanent SQLQueries object rather than one per call. See
    /// <see cref="GetNegativeStockAsync"/> for why it is worded exactly as it is.
    /// </summary>
    internal static readonly string NegativeStockSql = $"""
SELECT T1."ItemCode", T0."ItemName", T1."WhsCode" as "WarehouseCode", {SapSqlAmount.Column("T1", "OnHand", "InStock")}, {SapSqlAmount.Column("T1", "IsCommited", "Committed")}, {SapSqlAmount.Column("T1", "OnOrder", "Ordered")}
FROM OITW T1
INNER JOIN OITM T0 ON T0."ItemCode" = T1."ItemCode"
WHERE T1."OnHand" < 0
ORDER BY T1."WhsCode", T1."ItemCode"
""";

    /// <inheritdoc />
    public async Task<List<StockQuantityDto>> GetNonBatchStockQuantitiesInWarehouseAsync(
        string warehouseCode,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var queryCode = $"{NonBatchStockQueryPrefix}{warehouseCode.Replace("-", "_").ToUpperInvariant()}";

        // "ManBtchNum" = 'N' is the whole point: a batch-managed item's stock is read from OBTQ by
        // GetAllBatchNumbersInWarehouseAsync and would be counted twice here. "InvntItem" = 'Y'
        // keeps the two flags together, as the one hand-written SAP query that already asks this
        // question does ("Warehouse non-batch item quantities", 2026-08-12), which is where both
        // spellings are confirmed from.
        //
        // Serial-managed items are deliberately NOT filtered. No item in the company is serial-
        // managed (checked 2026-09-08, ManageSerialNumbers eq 'tYES' returns none), so the clause
        // would exclude nothing — and a column name SAP rejects fails the whole statement, which
        // would silently take every unbatched item off every till again.
        //
        // "OnHand" > 0 rather than the derived availability, to match what the batch read answers,
        // and because stock a warehouse does not have is not sellable however it nets out. OITW
        // carries a row per item per warehouse whether or not the warehouse holds any, so without it
        // this returns the whole item master for every shop.
        //
        // No trailing whitespace on any line — SAP strips it before storing, so a line ending in a
        // space makes the stored text never compare equal and every probe re-PATCHes.
        var sqlText = $@"SELECT
            T0.""ItemCode"",
            T0.""ItemName"",
            T0.""CodeBars"" as ""BarCode"",
            T1.""WhsCode"" as ""WarehouseCode"",
            {SapSqlAmount.Column("T1", "OnHand", "InStock")},
            {SapSqlAmount.Column("T1", "IsCommited", "Committed")},
            {SapSqlAmount.Column("T1", "OnOrder", "Ordered")},
            T0.""InvntryUom"" as ""UoM""
        FROM OITM T0
        INNER JOIN OITW T1 ON T0.""ItemCode"" = T1.""ItemCode""
        WHERE T1.""WhsCode"" = '{SanitizeSqlValue(warehouseCode)}'
            AND T1.""OnHand"" > 0
            AND T0.""ManBtchNum"" = 'N'
            AND T0.""InvntItem"" = 'Y'
        ORDER BY T0.""ItemCode""";

        await EnsureSqlQueryAsync(
            queryCode, $"Non-batch stock in {warehouseCode}", sqlText, cancellationToken);

        return await ExecuteStockQueryAsync(queryCode, warehouseCode, cancellationToken);
    }

    public async Task<List<StockQuantityDto>> GetStockQuantitiesForItemsInWarehouseAsync(
        string warehouseCode,
        IEnumerable<string> itemCodes,
        CancellationToken cancellationToken = default)
    {
        var codes = itemCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return [];
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        // Read with a $crossjoin of Items and their warehouse rows, not a SQLQueries('STK_ITEMS_…') object.
        // The SQL read was the same rows, but a SQLQueries read can leave a Service Layer worker spinning
        // at 100% CPU for hours, formatting the result as JSON, long after the caller gave up; on
        // 17 Nov 2026 one held 1.8 GB on "YOG in VAN010", which this answers in ~150 ms. On 10–11 Nov
        // every one of the 85 requests that ran past ten minutes was a SQLQueries read; no entity or
        // $crossjoin read did. Those workers' memory is what gets HANA's index server killed.
        //
        // Still scoped by item-code family (SqlItemCodePrefixCover) rather than by the exact codes:
        // SAP compares codes case-sensitively, and the upper-cased prefix plus the case-insensitive
        // filter below is how a request for "yog001" has always found YOG001. Every family of the
        // batch goes in one filter, so overlapping families (AB and ABC) return each row once.
        var stocks = new List<StockQuantityDto>();
        foreach (var prefixes in SqlItemCodePrefixCover.Cover(codes).Chunk(ItemStockPrefixesPerRead))
        {
            stocks.AddRange(await ReadItemStockCrossJoinAsync(
                BuildItemStockCrossJoin(warehouseCode, prefixes, _settings.UseCustomFields),
                warehouseCode,
                cancellationToken));
        }

        // Drop the codes the families returned that nobody asked for. Case-insensitive, matching the
        // Distinct above.
        var requested = new HashSet<string>(codes, StringComparer.OrdinalIgnoreCase);
        stocks = stocks
            .Where(stock => !string.IsNullOrWhiteSpace(stock.ItemCode) && requested.Contains(stock.ItemCode))
            .ToList();

        // Debug: the handler that asked logs the same read at Information ("Retrieved stock for ..."), so this
        // line only doubled it (127 of them on 2026-11-30).
        _logger.LogDebug("Retrieved stock quantities for {ItemCount} requested items in warehouse {Warehouse}, matched {MatchedCount}",
            codes.Count, warehouseCode, stocks.Count);
        return stocks;
    }

    private const string ItemStockLine = "Items/ItemWarehouseInfoCollection";

    // Keeps the filter well inside the Service Layer's URL length: a 100-code batch rarely spans more
    // than a dozen families.
    private const int ItemStockPrefixesPerRead = 20;

    /// <summary>
    /// One row per item in <paramref name="prefixes"/>' families and its row in
    /// <paramref name="warehouseCode"/>, stock or none, as the STK_ITEMS SQL returned.
    /// </summary>
    /// <remarks>
    /// Measured on v1 against production on 2026-11-17: YOG in VAN010, 162 rows, in 146 ms. Only item
    /// and warehouse-row fields are selected and only those are filtered on, the shape that answers in
    /// property names (see <see cref="GetStockTransferEntriesWithLineInWarehouseAsync"/>).
    /// </remarks>
    internal static string BuildItemStockCrossJoin(string warehouseCode, IReadOnlyCollection<string> prefixes, bool useCustomFields)
    {
        if (prefixes.Count == 0)
            throw new ArgumentException("At least one item-code prefix is required.", nameof(prefixes));

        var itemFields = "ItemCode,ItemName,BarCode,InventoryUOM" +
            (useCustomFields ? ",U_PackagingCode,U_PackagingCodeLabels,U_PackagingCodeLids" : "");
        var families = string.Join(" or ", prefixes.Select(prefix =>
            $"startswith(Items/ItemCode,'{EscapeODataStringLiteral(prefix)}')"));
        var filter =
            $"Items/ItemCode eq {ItemStockLine}/ItemCode" +
            $" and {ItemStockLine}/WarehouseCode eq '{EscapeODataStringLiteral(warehouseCode)}'" +
            $" and ({families})";

        return $"$crossjoin(Items,{ItemStockLine})" +
               $"?$expand={Uri.EscapeDataString($"Items($select={itemFields}),{ItemStockLine}($select=WarehouseCode,InStock,Committed,Ordered)")}" +
               $"&$filter={Uri.EscapeDataString(filter)}" +
               $"&$orderby={Uri.EscapeDataString("Items/ItemCode")}";
    }

    /// <summary>
    /// Reads every page of a <see cref="BuildItemStockCrossJoin"/> query under the stock read's own
    /// budget, failing as the SQL read did: <see cref="SapReadFailedException"/> for an answer that is
    /// not a success, <see cref="TimeoutException"/> for the budget.
    /// </summary>
    private async Task<List<StockQuantityDto>> ReadItemStockCrossJoinAsync(
        string query,
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        var stocks = new List<StockQuantityDto>();
        var skip = 0;

        while (true)
        {
            var url = skip == 0 ? query : $"{query}&$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                return request;
            }

            var currentSession = _sessionId;
            var response = await SendStockRequestWithBudgetAsync(
                CreateRequest,
                $"read item stock for warehouse {warehouseCode} from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendStockRequestWithBudgetAsync(
                    CreateRequest,
                    $"read item stock for warehouse {warehouseCode} from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("Failed to read item stock in warehouse {Warehouse}: {StatusCode} - {Error}",
                    warehouseCode, response.StatusCode, content);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get stock quantities: {response.StatusCode} - {content}");
            }

            using var doc = JsonDocument.Parse(content);
            var page = ParseItemStockCrossJoinPage(doc.RootElement);
            stocks.AddRange(page);

            // Resume at the rows actually received: SAP can cut a page short and still link the next.
            skip += page.Count;
            var hasNextLink = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                              doc.RootElement.TryGetProperty("@odata.nextLink", out _);
            if (page.Count == 0 || !hasNextLink)
            {
                return stocks;
            }
        }
    }

    /// <summary>The rows of one <see cref="BuildItemStockCrossJoin"/> page, as the SQL read named them.</summary>
    internal static List<StockQuantityDto> ParseItemStockCrossJoinPage(JsonElement root)
    {
        var stocks = new List<StockQuantityDto>();
        if (!root.TryGetProperty("value", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return stocks;
        }

        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static decimal Number(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : 0;

        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("Items", out var item) || !row.TryGetProperty(ItemStockLine, out var line))
            {
                continue;
            }

            var inStock = Number(line, "InStock");
            var committed = Number(line, "Committed");
            var ordered = Number(line, "Ordered");
            stocks.Add(new StockQuantityDto
            {
                ItemCode = Text(item, "ItemCode"),
                ItemName = Text(item, "ItemName"),
                BarCode = Text(item, "BarCode"),
                WarehouseCode = Text(line, "WarehouseCode"),
                InStock = inStock,
                Committed = committed,
                Ordered = ordered,
                Available = inStock - committed + ordered,
                UoM = Text(item, "InventoryUOM"),
                PackagingCode = Text(item, "U_PackagingCode"),
                PackagingCodeLabels = Text(item, "U_PackagingCodeLabels"),
                PackagingCodeLids = Text(item, "U_PackagingCodeLids")
            });
        }

        return stocks;
    }

    public async Task<List<StockQuantityDto>> GetPagedStockQuantitiesInWarehouseAsync(
        string warehouseCode,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var skip = (page - 1) * pageSize;

        // Use custom SQL query with OData pagination on the /List endpoint
        // This is the most reliable approach - SQL filters items with stock, OData handles pagination
        return await GetStockViaSimpleQueryAsync(warehouseCode, skip, pageSize, cancellationToken);
    }

    private async Task<List<StockQuantityDto>> GetStockViaSimpleQueryAsync(
        string warehouseCode,
        int skip,
        int pageSize,
        CancellationToken cancellationToken)
    {
        // Use the existing working stock query without pagination in SQL
        // Then apply OData pagination on the /List endpoint
        var queryCode = $"{StockQueryPrefix}{warehouseCode.Replace("-", "_").ToUpperInvariant()}";


        // Simple SQL without pagination - SAP doesn't support standard SQL pagination
        // Filter only items with stock to improve performance
        // No trailing whitespace on any line — SAP strips it before storing, so a line ending in a
        // space makes the stored text never compare equal and every probe re-PATCHes.
        var sqlText = $@"SELECT
            T0.""ItemCode"",
            T0.""ItemName"",
            T0.""CodeBars"" as ""BarCode"",
            T1.""WhsCode"" as ""WarehouseCode"",
            {SapSqlAmount.Column("T1", "OnHand", "InStock")},
            {SapSqlAmount.Column("T1", "IsCommited", "Committed")},
            {SapSqlAmount.Column("T1", "OnOrder", "Ordered")},
            T0.""InvntryUom"" as ""UoM""
        FROM OITM T0
        INNER JOIN OITW T1 ON T0.""ItemCode"" = T1.""ItemCode""
        WHERE T1.""WhsCode"" = '{SanitizeSqlValue(warehouseCode)}'
        ORDER BY T0.""ItemCode""";

        await EnsureSqlQueryAsync(queryCode, $"Stock Quantities in {warehouseCode}", sqlText, cancellationToken);

        // Execute and apply OData pagination on results (this is the key!)
        var url = $"SQLQueries('{queryCode}')/List?$skip={skip}&$top={pageSize}";

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            return request;
        }

        // This method used to carry its own retry loop — three attempts, 500ms steps, catching
        // TaskCanceledException / IOException / HttpRequestException by hand. It was the only stored
        // query in this client that retried at all, and it caught a narrower set than
        // SapFailureClassifier does. One policy is easier to reason about than two, and this one
        // loses nothing: everything the hand-rolled catches, the shared helper classifies as
        // transient too.
        var currentSession = _sessionId;
        var response = await SendStockRequestWithBudgetAsync(
            CreateRequest,
            $"read stock for warehouse {warehouseCode} from row {skip}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendStockRequestWithBudgetAsync(
                CreateRequest,
                $"read stock for warehouse {warehouseCode} from row {skip} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Failed to get stock via simple query: {StatusCode} - {Error}",
                response.StatusCode, content);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get stock quantities: {response.StatusCode} - {content}");
        }

        return ParseStockQuantitiesFromSqlResult(content);
    }

    private async Task TryCreateSqlQueryAsync(string queryCode, string queryName, string sqlText, CancellationToken cancellationToken)
    {
        try
        {
            await EnsureSqlQueryAsync(queryCode, queryName, sqlText, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to provision SQL query {QueryCode}", queryCode);
        }
    }

    /// <summary>
    /// Execute a raw SQL query via SAP Service Layer and return results as dictionaries.
    /// Reuses the named SQLQueries entry when it already holds this exact statement.
    /// </summary>
    public async Task<List<Dictionary<string, object?>>> ExecuteRawSqlQueryAsync(string queryCode, string queryName, string sqlText, CancellationToken cancellationToken = default)
        => await ExecuteRawSqlQueryAsync(queryCode, queryName, sqlText, parameters: null, cancellationToken);

    /// <summary>
    /// Runs SQL that declares <c>:name</c> parameters, binding <paramref name="parameters"/> per
    /// call. The statement itself never varies, so one SAP-side query object serves every caller.
    /// </summary>
    /// <remarks>
    /// This is the only way to run per-request SQL without growing OUQR. The content-addressed
    /// <see cref="ExecuteScopedRawSqlQueryAsync"/> reuses an object only when the SQL text is
    /// byte-identical, so any statement carrying an interpolated date or code mints a fresh row on
    /// every request — the leak this codebase has removed everywhere else.
    ///
    /// Verified against the live Service Layer (2026-08-01): <c>:name</c> binding filters exactly as
    /// the equivalent literal does, costs the same, pages normally under
    /// <c>Prefer: odata.maxpagesize</c>, and 10 executions with 10 distinct parameter sets left the
    /// SQLQueries row count unchanged. Three limits found the same way and worth knowing before
    /// writing a statement for this path:
    /// <list type="bullet">
    /// <item><description><c>TO_DATE</c> is rejected outright by SAP's validator. Compare a date
    /// column against the bare parameter; SAP accepts <c>yyyy-MM-dd</c>.</description></item>
    /// <item><description>One parameter cannot carry an <c>IN</c> list. <c>IN (:codes)</c> binds the
    /// whole value as a single literal, so a comma-separated string matches nothing — silently, as
    /// zero rows. Call once per value instead.</description></item>
    /// <item><description>String concatenation with <c>||</c> is rejected by the validator, which
    /// rules out the usual delimited-list matching tricks.</description></item>
    /// <item><description><c>BETWEEN :a AND :b</c> is rejected. The validator strips the statement's
    /// whitespace before parsing, so it sees <c>colBETWEEN:aAND:b</c> and refuses the whole
    /// expression. Write <c>col &gt;= :a AND col &lt;= :b</c>, which every working report uses.
    /// A single bound parameter against a literal bound is fine.</description></item>
    /// </list>
    /// </remarks>
    public async Task<List<Dictionary<string, object?>>> ExecuteParameterisedSqlQueryAsync(
        string queryCode,
        string queryName,
        string sqlText,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken cancellationToken = default,
        int? maxRows = null)
        => await ExecuteRawSqlQueryAsync(queryCode, queryName, sqlText, parameters, cancellationToken, maxRows);

    /// <summary>
    /// Binds <paramref name="parameters"/> like
    /// <see cref="ExecuteParameterisedSqlQueryAsync"/>, but under a code derived from the SQL text
    /// rather than a fixed one — for statements whose shape varies as well as their values.
    /// </summary>
    /// <remarks>
    /// The two axes are separate problems. A value that moves every request (a date range) belongs
    /// in a parameter, or the text changes and OUQR grows without bound. A shape that varies across
    /// a small fixed set (a <c>TOP n</c>, an optional filter clause) cannot go in a parameter, but
    /// it cannot share a fixed code either: the shapes would overwrite each other's SqlText through
    /// <see cref="EnsureSqlQueryAsync"/> and every call would PATCH. Content-addressing the varying
    /// shape gives each one its own object, and binding the varying values keeps the count of them
    /// equal to the number of shapes rather than the number of requests.
    /// </remarks>
    public async Task<List<Dictionary<string, object?>>> ExecuteScopedParameterisedSqlQueryAsync(
        string queryCodePrefix,
        string queryNamePrefix,
        string sqlText,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken cancellationToken = default)
        => await ExecuteRawSqlQueryAsync(
            BuildContentAddressedQueryCode(queryCodePrefix, sqlText),
            queryNamePrefix,
            sqlText,
            parameters,
            cancellationToken);

    /// <summary>
    /// Lists the SqlCodes SAP currently holds.
    /// </summary>
    /// <remarks>
    /// The only way to observe OUQR's size from here: the table itself is not readable through
    /// SQLQueries — SAP answers "Table 'OUQR' not accessible" — and this entity set is the
    /// supported view of it. Reads nothing else and runs no SQL, so it cannot perturb the count.
    /// </remarks>
    public async Task<List<string>> GetSqlQueryCodesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var codes = new List<string>();
        var skip = 0;

        while (true)
        {
            var url = $"SQLQueries?$select=SqlCode&$skip={skip}";

            HttpRequestMessage CreateRequest(string? sessionId)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                return request;
            }

            var requestSession = _sessionId;
            var response = await _httpClient.SendAsync(CreateRequest(requestSession), cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(requestSession, cancellationToken);
                response = await _httpClient.SendAsync(CreateRequest(_sessionId), cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new SapReadFailedException(response.StatusCode, $"Failed to list SAP SQL queries: {response.StatusCode} - {error}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);

            if (!doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                break;
            }

            var pageCount = 0;
            foreach (var row in valueArray.EnumerateArray())
            {
                if (row.TryGetProperty("SqlCode", out var code) && code.ValueKind == JsonValueKind.String)
                {
                    codes.Add(code.GetString()!);
                }

                pageCount++;
            }

            var hasMore = (doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                           doc.RootElement.TryGetProperty("@odata.nextLink", out _)) && pageCount > 0;
            if (!hasMore)
            {
                break;
            }

            skip += pageCount;
        }

        return codes;
    }

    private async Task<List<Dictionary<string, object?>>> ExecuteRawSqlQueryAsync(
        string queryCode,
        string queryName,
        string sqlText,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken cancellationToken,
        int? maxRows = null,
        CancellationToken? breakerDeadline = null)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        await EnsureSqlQueryAsync(queryCode, queryName, sqlText, cancellationToken);

        var parameterQuery = BuildSqlParameterQueryString(parameters);
        var allRows = new List<Dictionary<string, object?>>();
        var skip = 0;
        var hasMore = true;

        while (hasMore)
        {
            var url = $"SQLQueries('{queryCode}')/List?{parameterQuery}$skip={skip}";

            HttpRequestMessage CreateRequest(string? sessionId)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                if (breakerDeadline is { } deadline)
                {
                    SapRequestMarks.SetBreakerDeadline(request, deadline);
                }

                return request;
            }

            // Retried like every other call in this client. This leg was the one exception, and it
            // is the leg every SQL-backed report ends on: on 2026-08-07 the sales order vs invoice
            // report lost a single TLS handshake to SAP (SocketException 10054) two minutes into a
            // four-minute budget and answered the user a 400, while the PATCH immediately before it
            // retried the same fault class without anyone noticing. Reads of a stored query are
            // idempotent, so a page can be asked for again.
            var requestSession = _sessionId;
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                () => CreateRequest(_sessionId),
                HttpCompletionOption.ResponseContentRead,
                $"execute SQL query '{queryCode}' from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(requestSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    () => CreateRequest(_sessionId),
                    HttpCompletionOption.ResponseContentRead,
                    $"execute SQL query '{queryCode}' from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            if (!response.IsSuccessStatusCode)
            {
                var errContent = await response.Content.ReadAsStringAsync(cancellationToken);
                if (IsSapNoMatchingRecordsError(response.StatusCode, errContent))
                {
                    _logger.LogInformation(
                        "SQL query {Code} ({Name}) returned no matching SAP records; treating as an empty result set",
                        queryCode,
                        queryName);
                    return allRows;
                }

                // The query may have gone or been redefined under us; make the next caller re-probe.
                InvalidateSqlQueryVerification(queryCode);
                _logger.LogError("Failed to execute SQL query {Code} ({Name}): {Status} - {Error}", queryCode, queryName, response.StatusCode, errContent);
                var failure = new SapReadFailedException(response.StatusCode, $"Failed to execute SQL query: {response.StatusCode} - {errContent}");
                if (SapRequestMarks.IsPresumedStuck(response.RequestMessage))
                {
                    // The load balancer stopped waiting; the Service Layer has not. See SapStalledRead.
                    SapStalledRead.Mark(failure);
                }

                throw failure;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);

            if (!doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                hasMore = false;
                continue;
            }

            var pageCount = 0;
            foreach (var row in valueArray.EnumerateArray())
            {
                var dict = new Dictionary<string, object?>();
                foreach (var prop in row.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? l : prop.Value.GetDecimal(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Null => null,
                        _ => prop.Value.GetRawText()
                    };
                }

                allRows.Add(dict);
                pageCount++;
            }

            hasMore = (doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                       doc.RootElement.TryGetProperty("@odata.nextLink", out _)) && pageCount > 0;
            skip += pageCount;

            // Checked after the page rather than before the request, so the cap costs no extra
            // round trip. The result overshoots to the page boundary; a caller that needs an exact
            // count asks for one more row than it will show.
            if (maxRows.HasValue && allRows.Count >= maxRows.Value)
            {
                _logger.LogInformation(
                    "SQL query {Code} ({Name}) stopped at {Count} rows against a {MaxRows}-row cap",
                    queryCode,
                    queryName,
                    allRows.Count,
                    maxRows.Value);
                hasMore = false;
            }
        }

        // Debug: one line per query execution, and the POD paths run a hundred of them to answer a
        // single report — 1,047 lines of one production day, 13% of the file. The row count matters
        // when someone is working on a query, not on every request that happens to use one. The
        // row-cap line above stays at Information: that one says the answer was truncated.
        _logger.LogDebug("SQL query {Code} ({Name}) returned {Count} rows", queryCode, queryName, allRows.Count);
        return allRows;
    }

    /// <summary>
    /// Execute one-off SQL under a code derived from the SQL text itself, reusing the SAP-side
    /// query object across calls instead of creating and deleting one per request.
    /// </summary>
    /// <remarks>
    /// This used to mint a random code per call and delete it in a <c>finally</c>. That leaked:
    /// DELETE against a large OUQR takes minutes and silently exceeded every cleanup budget, so
    /// each call left a row behind, which made OUQR bigger, which made the next write slower.
    /// Content-addressing the code fixes the leak and the concurrency hazard at once — two callers
    /// only collide on a code when their SQL text is byte-identical, so sharing the object cannot
    /// leak one caller's rows into the other's result. Nothing is deleted, so there is no
    /// "one caller removes the object while another is reading it" race either.
    /// </remarks>
    public async Task<List<Dictionary<string, object?>>> ExecuteScopedRawSqlQueryAsync(
        string queryCodePrefix,
        string queryNamePrefix,
        string sqlText,
        CancellationToken cancellationToken = default)
    {
        var queryCode = BuildContentAddressedQueryCode(queryCodePrefix, sqlText);

        return await ExecuteRawSqlQueryAsync(queryCode, queryNamePrefix, sqlText, cancellationToken);
    }

    /// <summary>
    /// Renders <paramref name="parameters"/> as the <c>name='value'</c> pairs SAP's
    /// <c>SQLQueries('code')/List</c> expects, ending with a separator so a caller can append its
    /// own OData options. Returns empty for a query that takes no parameters.
    /// </summary>
    /// <remarks>
    /// SAP requires the quotes around the value and rejects a bare one with "Parameter error", so
    /// the quotes are part of the value that gets URL-encoded. A quote inside the value is doubled
    /// first, the SQL literal escape, which keeps a card code like <c>O'Brien</c> from terminating
    /// the literal early.
    /// </remarks>
    internal static string BuildSqlParameterQueryString(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return string.Empty;
        }

        var pairs = parameters.Select(parameter =>
        {
            var escaped = parameter.Value.Replace("'", "''", StringComparison.Ordinal);
            return $"{Uri.EscapeDataString(parameter.Key)}={Uri.EscapeDataString($"'{escaped}'")}";
        });

        return $"{string.Join("&", pairs)}&";
    }

    /// <summary>
    /// Builds a stable SQLQueries code for <paramref name="sqlText"/>: the same SQL always maps to
    /// the same code, so repeated calls reuse one SAP-side object rather than accumulating rows.
    /// </summary>
    internal static string BuildContentAddressedQueryCode(string queryCodePrefix, string sqlText) =>
        $"{Truncate(queryCodePrefix, 24)}_{ComputeSqlFingerprint(sqlText)}";

    /// <summary>
    /// 12 hex characters of SHA-256 over the SQL text. Collisions are not a correctness concern in
    /// the way a hash collision usually is: a collision would only mean two different statements
    /// share an object, and <see cref="EnsureSqlQueryAsync"/> repairs any object whose stored text
    /// does not match what the caller is about to run.
    /// </summary>
    internal static string ComputeSqlFingerprint(string sqlText)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeSqlText(sqlText)));
        return Convert.ToHexString(hash)[..12];
    }

    /// <summary>
    /// Canonicalises a statement so it keeps one identity end to end.
    /// </summary>
    /// <remarks>
    /// Two transforms have to be applied together, and both are load-bearing:
    ///
    /// SAP rewrites the newlines it is given — text posted with CRLF comes back with bare CR. And
    /// <see cref="NormalizeSapSqlText"/> strips the trailing semicolon before the text is ever sent,
    /// so what SAP stores is already terminator-free while the caller's string still has one.
    ///
    /// Miss either and the stored text never compares equal to the text about to be sent, so every
    /// call PATCHes — exactly the slow write this is meant to avoid. Canonicalising through the same
    /// transform that <see cref="CreateSqlQueryAsync"/> applies is what keeps the two in step.
    /// </remarks>
    internal static string NormalizeSqlText(string sqlText) =>
        NormalizeSapSqlText(sqlText)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Trim();

    /// <summary>
    /// True when SAP's stored statement and the one about to be sent are the same statement, so the
    /// caller can skip the PATCH.
    /// </summary>
    /// <remarks>
    /// Deliberately separate from <see cref="NormalizeSqlText"/>, which must not change: it feeds
    /// <see cref="ComputeSqlFingerprint"/>, so loosening it would move every content-addressed query
    /// code and mint a fresh SQLQueries row for each one, orphaning the existing rows in an OUQR
    /// that is already oversized and effectively undeletable.
    ///
    /// SAP strips whitespace from the end of each stored line, which <c>NormalizeSqlText</c> cannot
    /// undo because it only trims the ends of the whole string. A statement written with a line
    /// ending in a space therefore never compared equal to itself after a round trip, so every
    /// probe logged "exists with different text" and PATCHed a query nobody had edited. Comparing
    /// line by line with the ends trimmed removes the whole class of it, rather than only the
    /// literals that happen to carry it today — including the two content-addressed statements left
    /// as written, because rewriting those would change their codes and mint new rows.
    ///
    /// Only end-of-line whitespace is ignored — runs inside a line are preserved, because those can
    /// fall inside a string literal where they change what the statement means.
    /// </remarks>
    internal static bool SqlTextsAreEquivalent(string storedSqlText, string sqlText) =>
        string.Equals(
            CanonicaliseForComparison(storedSqlText),
            CanonicaliseForComparison(sqlText),
            StringComparison.Ordinal);

    private static string CanonicaliseForComparison(string sqlText) =>
        UnquoteTableNames(TrimLineEnds(NormalizeSqlText(sqlText)));

    private static string TrimLineEnds(string normalizedSqlText) =>
        string.Join('\n', normalizedSqlText.Split('\n').Select(line => line.TrimEnd()));

    /// <summary>
    /// Drops the quotes SAP puts around a bare table name, so a statement compares equal to the
    /// text it was stored from.
    /// </summary>
    /// <remarks>
    /// The Service Layer rewrites the statement it stores: post <c>FROM ORDR T0</c> and a later GET
    /// returns <c>FROM "ORDR" T0</c>. Nothing else moves — column identifiers, <c>:name</c>
    /// parameters, indentation and line structure all round-trip untouched. Confirmed 2026-08-07
    /// against production by reading SqlText back for ORD_FULF_CUST, ORD_FULF_LINE and
    /// STOCK_QTY_KEFBYC and diffing: quoting the bare table names made all three byte-identical,
    /// and it was the only difference in any of them.
    ///
    /// Left unhandled, the probe in <see cref="EnsureSqlQueryAsync"/> could never agree with SAP,
    /// so every code PATCHed once per <see cref="SqlQueryVerificationLifetime"/> — the slow write
    /// against an oversized OUQR that the whole GET-first design exists to avoid.
    ///
    /// Only an all-uppercase identifier is unquoted, and only where it directly follows FROM or
    /// JOIN. HANA folds an unquoted identifier to upper case, so <c>"ORDR"</c> and <c>ORDR</c> name
    /// one table and collapsing them cannot change what the statement reads. <c>"MyTable"</c> and
    /// <c>MyTable</c> do not name one table, and are deliberately left alone.
    ///
    /// This belongs here rather than in the SQL literals. <see cref="NormalizeSqlText"/> feeds
    /// <see cref="ComputeSqlFingerprint"/>, so quoting the ~96 table names in those statements
    /// instead would move every content-addressed code and strand a row per statement in an OUQR
    /// where DELETE does not work. Loosening only the comparison moves no code and writes nothing.
    /// </remarks>
    private static string UnquoteTableNames(string normalizedSqlText) =>
        QuotedTableNameRegex().Replace(normalizedSqlText, "$1$2$3");

    // The case-insensitivity is scoped to the keyword. Applied to the whole pattern it would reach
    // the identifier class as well, which is the one thing that must stay case-sensitive: it is
    // what keeps "MyTable" from being collapsed onto MyTable, two different tables in HANA.
    [GeneratedRegex(@"\b((?i:FROM|JOIN))(\s+)""([A-Z][A-Z0-9_]*)""")]
    private static partial Regex QuotedTableNameRegex();

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private async Task<List<StockQuantityDto>> ExecuteStockQueryWithParameterAsync(
        string queryCode,
        string warehouseCode,
        int skip,
        int pageSize,
        CancellationToken cancellationToken)
    {
        // Execute query with parameter - SAP Service Layer format
        var safeWarehouse = SanitizeODataValue(warehouseCode);
        var url = $"SQLQueries('{queryCode}')/List?WhsCode='{safeWarehouse}'&$skip={skip}&$top={pageSize}";

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        var currentSession = _sessionId;
        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"read stock for warehouse {warehouseCode} from row {skip}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read stock for warehouse {warehouseCode} from row {skip} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation("No stock quantities found in warehouse {Warehouse}", warehouseCode);
            return new List<StockQuantityDto>();
        }

        if (!response.IsSuccessStatusCode)
        {
            // The query may have gone or been redefined under us; make the next caller re-probe.
            InvalidateSqlQueryVerification(queryCode);
            // Debug, not Error: the body is in the exception below, and every caller either logs
            // it at the level its own fallback warrants or lets the global handler log it at Error.
            // Logging Error here as well turned each recovered read into an Error paired with the
            // caller's Warning — one warehouse blip during the morning sweep read as both.
            _logger.LogDebug("Failed to get stock quantities in warehouse {Warehouse}: {StatusCode} - {Error}",
                warehouseCode, response.StatusCode, content);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get stock quantities: {response.StatusCode} - {content}");
        }

        return ParseStockQuantitiesFromSqlResult(content);
    }

    private async Task<List<StockQuantityDto>> ExecuteStockQueryAsync(
        string queryCode,
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        var stocks = new List<StockQuantityDto>();
        var skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"SQLQueries('{queryCode}')/List?$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                return request;
            }

            var currentSession = _sessionId;
            var response = await SendStockRequestWithBudgetAsync(
                CreateRequest,
                $"read stock for warehouse {warehouseCode} from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendStockRequestWithBudgetAsync(
                    CreateRequest,
                    $"read stock for warehouse {warehouseCode} from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogInformation("No stock quantities found in warehouse {Warehouse}", warehouseCode);
                break;
            }

            if (!response.IsSuccessStatusCode)
            {
                // The query may have gone or been redefined under us; make the next caller re-probe.
                InvalidateSqlQueryVerification(queryCode);
                _logger.LogDebug("Failed to get stock quantities in warehouse {Warehouse}: {StatusCode} - {Error}",
                    warehouseCode, response.StatusCode, content);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get stock quantities: {response.StatusCode} - {content}");
            }

            var pageStocks = ParseStockQuantitiesFromSqlResult(content);
            stocks.AddRange(pageStocks);

            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (hasMore)
            {
                skip += pageSize;
            }

            _logger.LogInformation("Retrieved {PageCount} stock items from warehouse {Warehouse}, total: {Total}",
                pageStocks.Count, warehouseCode, stocks.Count);
        }

        return stocks;
    }

    private async Task<List<StockQuantityDto>> ExecuteStockQueryPagedAsync(
        string queryCode,
        string warehouseCode,
        int skip,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var url = $"SQLQueries('{queryCode}')/List?$skip={skip}&$top={pageSize}";

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        var currentSession = _sessionId;
        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"read stock for warehouse {warehouseCode} from row {skip}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read stock for warehouse {warehouseCode} from row {skip} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation("No stock quantities found in warehouse {Warehouse}", warehouseCode);
            return new List<StockQuantityDto>();
        }

        if (!response.IsSuccessStatusCode)
        {
            // The query may have gone or been redefined under us; make the next caller re-probe.
            InvalidateSqlQueryVerification(queryCode);
            _logger.LogDebug("Failed to get stock quantities in warehouse {Warehouse}: {StatusCode} - {Error}",
                warehouseCode, response.StatusCode, content);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get stock quantities: {response.StatusCode} - {content}");
        }

        return ParseStockQuantitiesFromSqlResult(content);
    }

    private List<StockQuantityDto> ParseStockQuantitiesFromSqlResult(string jsonContent)
    {
        var stocks = new List<StockQuantityDto>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var inStock = SapSqlAmount.Read(item, "InStock");
                    var committed = SapSqlAmount.Read(item, "Committed");
                    var ordered = SapSqlAmount.Read(item, "Ordered");

                    var stock = new StockQuantityDto
                    {
                        ItemCode = item.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null,
                        ItemName = item.TryGetProperty("ItemName", out var name) ? name.GetString() : null,
                        BarCode = item.TryGetProperty("BarCode", out var bc) ? bc.GetString() : null,
                        WarehouseCode = item.TryGetProperty("WarehouseCode", out var whs) ? whs.GetString() : null,
                        InStock = inStock,
                        Committed = committed,
                        Ordered = ordered,
                        Available = inStock - committed + ordered,
                        UoM = item.TryGetProperty("UoM", out var uom) ? uom.GetString() : null,
                        PackagingCode = item.TryGetProperty("PackagingCode", out var pc) ? pc.GetString() : null,
                        PackagingCodeLabels = item.TryGetProperty("PackagingCodeLabels", out var pcl) ? pcl.GetString() : null,
                        PackagingCodeLids = item.TryGetProperty("PackagingCodeLids", out var pclids) ? pclids.GetString() : null
                    };
                    stocks.Add(stock);
                }
            }
        }
        catch (Exception ex) when (ex is not SapAmountFormatException)
        {
            _logger.LogWarning(ex, "Failed to parse SQL result for stock quantities");
        }
        return stocks;
    }

    public async Task<Dictionary<string, PackagingMaterialStockDto>> GetPackagingMaterialStockAsync(
        IEnumerable<string> itemCodes,
        string warehouseCode,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, PackagingMaterialStockDto>();

        // Ordered so a given set of items maps to one SAP query object however the caller listed
        // them — see GetStockQuantitiesForItemsInWarehouseAsync. Ordinal, to match the
        // case-sensitive Distinct above it: folding case here would change which codes reach the
        // IN clause, and SAP compares them case-sensitively.
        var codes = itemCodes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        if (codes.Count == 0)
            return result;

        await EnsureAuthenticatedAsync(cancellationToken);

        var currentSession = _sessionId;

        // One query object per item-code family rather than one per requested set. Embedding the
        // codes made the statement unique per request, and a SQLQueries object cannot be deleted,
        // so every call left a permanent OUQR row behind — see SqlItemCodePrefixCover. The buckets
        // fetch a superset, which is filtered back to the requested codes below.
        var prefixes = SqlItemCodePrefixCover.Cover(codes);

        _logger.LogInformation(
            "Fetching packaging material stock for {Count} items in {BucketCount} bucket(s): {Items}",
            codes.Count,
            prefixes.Count,
            string.Join(", ", codes.Take(10)));

        try
        {
            foreach (var prefix in prefixes)
            {
                await FetchPackagingMaterialStockBucketAsync(prefix, result, currentSession, cancellationToken);
            }

            _logger.LogInformation("Total packaging material stock rows retrieved: {Count}", result.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get packaging material stock for items");
        }

        // The buckets return every code in each family, so drop the surplus. Ordinal, matching the
        // case-sensitive Distinct above and how SAP compared the codes when they were listed.
        var requested = new HashSet<string>(codes, StringComparer.Ordinal);
        foreach (var extra in result.Keys.Where(code => !requested.Contains(code)).ToList())
        {
            result.Remove(extra);
        }

        return result;
    }

    /// <summary>
    /// Reads one item-code family's packaging stock into <paramref name="result"/>.
    /// </summary>
    /// <remarks>
    /// Scoped by the family rather than the caller's item list, so the SAP query object recurs
    /// across requests instead of a new one being minted per distinct set — see
    /// <see cref="SqlItemCodePrefixCover"/>. That means it returns a superset, and the caller drops
    /// the codes it did not ask for.
    /// </remarks>
    private async Task FetchPackagingMaterialStockBucketAsync(
        string prefix,
        Dictionary<string, PackagingMaterialStockDto> result,
        string? currentSession,
        CancellationToken cancellationToken)
    {
        // Total packaging material stock across ALL warehouses. Packaging materials are often
        // stored in different warehouses than the finished goods they belong to.
        var sqlText = $@"SELECT
            T0.""ItemCode"",
            T0.""ItemName"",
            {SapSqlAmount.Sum("T1", "OnHand", "InStock")},
            {SapSqlAmount.Sum("T1", "OnHand", "Available")},
            T0.""InvntryUom"" as ""UoM""
        FROM OITM T0
        INNER JOIN OITW T1 ON T0.""ItemCode"" = T1.""ItemCode""
        WHERE T0.""ItemCode"" LIKE '{SanitizeSqlValue(prefix)}%'
        GROUP BY T0.""ItemCode"", T0.""ItemName"", T0.""InvntryUom""";

        var queryCode = BuildContentAddressedQueryCode("PKG_STK", sqlText);

        await EnsureSqlQueryAsync(queryCode, $"Packaging Material Stock {prefix}", sqlText, cancellationToken);

        var skip = 0;
        var hasMore = true;

        while (hasMore)
        {
            var url = skip == 0
                ? $"SQLQueries('{queryCode}')/List"
                : $"SQLQueries('{queryCode}')/List?$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=100");
                return request;
            }

            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read packaging material stock for {prefix} from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"read packaging material stock for {prefix} from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning("Failed to get packaging material stock: {Status} - {Content}", response.StatusCode, errorContent);
                break;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pageResults = ParsePackagingMaterialStockFromSqlResult(content);

            foreach (var kvp in pageResults)
            {
                result[kvp.Key] = kvp.Value;
            }

            using var doc = JsonDocument.Parse(content);
            var hasNextLink = doc.RootElement.TryGetProperty("odata.nextLink", out var nextLinkProp) ||
                              doc.RootElement.TryGetProperty("@odata.nextLink", out nextLinkProp);

            if (hasNextLink)
            {
                skip += pageResults.Count > 0 ? pageResults.Count : 20;
                hasMore = true;
            }
            else
            {
                hasMore = false;
            }

            // Safety check
            if (pageResults.Count == 0)
            {
                hasMore = false;
            }
        }
    }

    private Dictionary<string, PackagingMaterialStockDto> ParsePackagingMaterialStockFromSqlResult(string jsonContent)
    {
        var result = new Dictionary<string, PackagingMaterialStockDto>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var itemCode = item.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null;
                    if (string.IsNullOrEmpty(itemCode))
                        continue;

                    var stock = new PackagingMaterialStockDto
                    {
                        ItemCode = itemCode,
                        ItemName = item.TryGetProperty("ItemName", out var name) ? name.GetString() : null,
                        InStock = SapSqlAmount.Read(item, "InStock"),
                        Available = SapSqlAmount.Read(item, "Available"),
                        UoM = item.TryGetProperty("UoM", out var uom) ? uom.GetString() : null
                    };
                    result[itemCode] = stock;
                }
            }
        }
        catch (Exception ex) when (ex is not SapAmountFormatException)
        {
            _logger.LogWarning(ex, "Failed to parse packaging material stock from SQL result");
        }
        return result;
    }

    #endregion

    #region Sales Quantity Operations

    /// <summary>V2: its totals come back as text. See <see cref="StockQueryPrefix"/> for why the code moved.</summary>
    private const string SalesQueryCode = "SALES_QTY_V2";

    /// <summary>
    /// Warehouse and date range arrive as bound parameters, so SAP holds exactly one query object
    /// for this report however many warehouses and ranges are asked for.
    /// </summary>
    /// <remarks>
    /// The interpolated version of this statement put the range in the SqlCode as well as the text,
    /// so every distinct range a user picked left another undeletable OUQR row behind — the leak
    /// removed from the reports on 2026-08-03, surviving here.
    ///
    /// It also ended <c>ORDER BY SUM(T1."Quantity") DESC</c>, which SAP's validator rejects at
    /// create ("Incorrect syntax near 'ORDER'"), so this statement can never have been provisioned.
    /// Ordering is now by a plain column, which keeps <c>$skip</c> paging deterministic, and the
    /// quantity ranking the callers display happens on read.
    ///
    /// No trailing whitespace on any line — SAP strips it before storing, so a line ending in a
    /// space makes the stored text never compare equal and every probe re-PATCHes.
    /// </remarks>
    internal static readonly string SalesQuantitiesSql = $"""
SELECT
    T1."ItemCode",
    T2."ItemName",
    T2."CodeBars" as "BarCode",
    {SapSqlAmount.Sum("T1", "Quantity", "TotalQuantitySold")},
    {SapSqlAmount.Sum("T1", "LineTotal", "TotalSalesValue")},
    COUNT(DISTINCT T0."DocEntry") as "InvoiceCount",
    T2."InvntryUom" as "UoM",
    T2."U_PackagingCode" as "PackagingCode",
    T2."U_PackagingCodeLabels" as "PackagingCodeLabels",
    T2."U_PackagingCodeLids" as "PackagingCodeLids"
FROM OINV T0
INNER JOIN INV1 T1 ON T0."DocEntry" = T1."DocEntry"
INNER JOIN OITM T2 ON T1."ItemCode" = T2."ItemCode"
WHERE T1."WhsCode" = :whsCode
  AND T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
  AND T0."CANCELED" = 'N'
GROUP BY T1."ItemCode", T2."ItemName", T2."CodeBars", T2."InvntryUom",
         T2."U_PackagingCode", T2."U_PackagingCodeLabels", T2."U_PackagingCodeLids"
ORDER BY T1."ItemCode"
""";

    /// <summary>
    /// Binds one call's warehouse and date range for <see cref="SalesQuantitiesSql"/>.
    /// </summary>
    internal static Dictionary<string, string> BuildSalesQuantityParameters(
        string warehouseCode,
        DateTime fromDate,
        DateTime toDate) =>
        new()
        {
            ["whsCode"] = warehouseCode.Trim(),
            // 'yyyy-MM-dd', not the yyyyMMdd SAP returns: a raw-SQL date literal in the other form
            // silently matches nothing.
            ["fromDate"] = fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["toDate"] = toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };

    public async Task<List<SalesQuantityDto>> GetSalesQuantitiesByWarehouseAsync(
        string warehouseCode,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        await EnsureSqlQueryAsync(
            SalesQueryCode,
            $"Sales Quantities in {warehouseCode}",
            SalesQuantitiesSql,
            cancellationToken);

        var parameterQuery = BuildSqlParameterQueryString(
            BuildSalesQuantityParameters(warehouseCode, fromDate, toDate));

        var sales = await ExecuteSalesQueryAsync(
            SalesQueryCode,
            parameterQuery,
            warehouseCode,
            cancellationToken);

        // The ranking the SQL used to carry. Callers render this list as-is.
        return sales
            .OrderByDescending(sale => sale.TotalQuantitySold)
            .ThenBy(sale => sale.ItemCode, StringComparer.Ordinal)
            .ToList();
    }

    private const string InvoiceLineCostQueryCode = "DSK_INV_COST_RANGE";

    private const string CancelledInvoiceQueryCode = "DSK_INV_CANCELLED_RANGE";

    /// <summary>
    /// Invoice lines with SAP's booked gross profit, for the sales reports' margin: one warehouse's lines on
    /// the invoices between two document numbers.
    /// </summary>
    /// <remarks>
    /// <para>
    /// INV1 alone, bounded by its key. This was <c>DSK_INV_COST</c>, an OINV-INV1 join filtered by warehouse
    /// and document date, and in production it never answered a first page inside the 30-second margin
    /// deadline (2026-10-18, five reads in a row, while stock reads beside them answered in 40 ms). A join
    /// under bound parameters is the shape this Service Layer is slow on — the ITM1 join that took 46-93 s
    /// against 0.5 s alone (PR #499). <c>PODCRA_RANGE</c> reads INV1 by the same bound key range and serves
    /// the POD report daily.
    /// </para>
    /// <para>
    /// The caller knows the invoices: the sales hold their <c>SapDocEntry</c>. So the range is theirs, not a
    /// date window, and a sale posted days late is covered without a grace period. The range also holds
    /// invoices raised in SAP directly from the same warehouse; the caller keeps only its own.
    /// </para>
    /// <para>
    /// Both currencies' columns are returned and the choice made on read. <c>LineTotal</c> and
    /// <c>GrssProfit</c> are in the company's local currency; <c>TotalFrgn</c> and <c>GrssProfFC</c> are in
    /// the document's, and are zero on a local-currency document. Reading the document-currency pair when
    /// it is non-zero gives every line in the currency the sale was made in, without this code needing to
    /// know which currency the company books in. The document currency itself is OINV's and is not read:
    /// the margin is filed under the sale's currency.
    /// </para>
    /// <para>
    /// Parameterised, with no values in the text, for the reason <see cref="SalesQuantitiesSql"/> is: a
    /// statement per range leaves an undeletable OUQR row per range. No trailing whitespace, for the reason
    /// given there.
    /// </para>
    /// </remarks>
    internal static readonly string InvoiceLineCostSql = $"""
SELECT
    T0."DocEntry",
    T0."ItemCode",
    T0."WhsCode",
    {SapSqlAmount.Column("T0", "Quantity")},
    {SapSqlAmount.Column("T0", "LineTotal")},
    {SapSqlAmount.Column("T0", "TotalFrgn")},
    {SapSqlAmount.Column("T0", "GrssProfit")},
    {SapSqlAmount.Column("T0", "GrssProfFC")}
FROM INV1 T0
WHERE T0."DocEntry" >= :docEntryStart AND T0."DocEntry" <= :docEntryEnd
  AND T0."WhsCode" = :whsCode
ORDER BY T0."DocEntry", T0."LineNum"
""";

    /// <summary>
    /// The cancelled invoices between two document numbers: the half of the old join's
    /// <c>CANCELED = 'N'</c> that needs OINV, read on its own so neither statement joins.
    /// </summary>
    /// <remarks>
    /// <c>'Y'</c> is a cancelled invoice. Its cancellation document is <c>'C'</c> and is never a sale's
    /// invoice, so it needs no exclusion. Few rows, whatever the range.
    /// </remarks>
    internal const string CancelledInvoiceSql = """
SELECT
    T0."DocEntry"
FROM OINV T0
WHERE T0."DocEntry" >= :docEntryStart AND T0."DocEntry" <= :docEntryEnd
  AND T0."CANCELED" = 'Y'
ORDER BY T0."DocEntry"
""";

    internal static Dictionary<string, string> BuildDocEntryRangeParameters(int docEntryStart, int docEntryEnd) =>
        new()
        {
            ["docEntryStart"] = docEntryStart.ToString(CultureInfo.InvariantCulture),
            ["docEntryEnd"] = docEntryEnd.ToString(CultureInfo.InvariantCulture)
        };

    public async Task<List<ShopInventory.Common.Sales.SaleInvoiceLineCost>> GetInvoiceLineCostsAsync(
        string warehouseCode,
        int docEntryStart,
        int docEntryEnd,
        CancellationToken cancellationToken = default)
    {
        var parameters = BuildDocEntryRangeParameters(docEntryStart, docEntryEnd);
        parameters["whsCode"] = warehouseCode.Trim();

        var rows = await ExecuteParameterisedSqlQueryAsync(
            InvoiceLineCostQueryCode,
            "Sale invoice line costs",
            InvoiceLineCostSql,
            parameters,
            cancellationToken);

        return rows.Select(ReadInvoiceLineCost).ToList();
    }

    public async Task<HashSet<int>> GetCancelledInvoiceDocEntriesAsync(
        int docEntryStart,
        int docEntryEnd,
        CancellationToken cancellationToken = default)
    {
        var rows = await ExecuteParameterisedSqlQueryAsync(
            CancelledInvoiceQueryCode,
            "Cancelled invoices",
            CancelledInvoiceSql,
            BuildDocEntryRangeParameters(docEntryStart, docEntryEnd),
            cancellationToken);

        return rows.Select(row => (int)SqlDecimal(row, "DocEntry")).ToHashSet();
    }

    /// <summary>One row of <see cref="InvoiceLineCostSql"/>, in the document's own currency.</summary>
    internal static ShopInventory.Common.Sales.SaleInvoiceLineCost ReadInvoiceLineCost(IReadOnlyDictionary<string, object?> row)
    {
        var foreignRevenue = SapSqlAmount.Read(row, "TotalFrgn");
        var inDocumentCurrency = foreignRevenue != 0m;

        return new ShopInventory.Common.Sales.SaleInvoiceLineCost(
            (int)SqlDecimal(row, "DocEntry"),
            row.GetValueOrDefault("ItemCode") as string ?? string.Empty,
            row.GetValueOrDefault("WhsCode") as string ?? string.Empty,
            SapSqlAmount.Read(row, "Quantity"),
            inDocumentCurrency ? foreignRevenue : SapSqlAmount.Read(row, "LineTotal"),
            inDocumentCurrency ? SapSqlAmount.Read(row, "GrssProfFC") : SapSqlAmount.Read(row, "GrssProfit"));
    }

    private static decimal SqlDecimal(IReadOnlyDictionary<string, object?> row, string column) =>
        row.GetValueOrDefault(column) switch
        {
            long whole => whole,
            decimal fraction => fraction,
            string text when decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0m
        };

    private async Task<List<SalesQuantityDto>> ExecuteSalesQueryAsync(
        string queryCode,
        string parameterQuery,
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        var sales = new List<SalesQuantityDto>();
        var skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"SQLQueries('{queryCode}')/List?{parameterQuery}$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", "odata.maxpagesize=500");
                return request;
            }

            var currentSession = _sessionId;
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read sales for warehouse {warehouseCode} from row {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();

                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"read sales for warehouse {warehouseCode} from row {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogInformation("No sales found in warehouse {Warehouse}", warehouseCode);
                break;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Failed to get sales quantities in warehouse {Warehouse}: {StatusCode} - {Error}",
                    warehouseCode, response.StatusCode, content);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get sales quantities: {response.StatusCode} - {content}");
            }

            var pageSales = ParseSalesQuantitiesFromSqlResult(content);
            sales.AddRange(pageSales);

            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (hasMore)
            {
                skip += pageSize;
            }

            _logger.LogInformation("Retrieved {PageCount} sales items from warehouse {Warehouse}, total: {Total}",
                pageSales.Count, warehouseCode, sales.Count);
        }

        return sales;
    }

    private List<SalesQuantityDto> ParseSalesQuantitiesFromSqlResult(string jsonContent)
    {
        var sales = new List<SalesQuantityDto>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var sale = new SalesQuantityDto
                    {
                        ItemCode = item.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null,
                        ItemName = item.TryGetProperty("ItemName", out var name) ? name.GetString() : null,
                        BarCode = item.TryGetProperty("BarCode", out var bc) ? bc.GetString() : null,
                        TotalQuantitySold = SapSqlAmount.Read(item, "TotalQuantitySold"),
                        TotalSalesValue = SapSqlAmount.Read(item, "TotalSalesValue"),
                        InvoiceCount = item.TryGetProperty("InvoiceCount", out var cnt) ? cnt.GetInt32() : 0,
                        UoM = item.TryGetProperty("UoM", out var uom) ? uom.GetString() : null,
                        PackagingCode = item.TryGetProperty("PackagingCode", out var pc) ? pc.GetString() : null,
                        PackagingCodeLabels = item.TryGetProperty("PackagingCodeLabels", out var pcl) ? pcl.GetString() : null,
                        PackagingCodeLids = item.TryGetProperty("PackagingCodeLids", out var pclids) ? pclids.GetString() : null
                    };
                    sales.Add(sale);
                }
            }
        }
        catch (Exception ex) when (ex is not SapAmountFormatException)
        {
            _logger.LogWarning(ex, "Failed to parse SQL result for sales quantities");
        }
        return sales;
    }

    public async Task<List<Invoice>> GetInvoicesByWarehouseAndDateRangeAsync(
        string warehouseCode,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allInvoices = new List<Invoice>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            // Filter invoices that have at least one line in the specified warehouse
            var url = $"Invoices?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get invoices by warehouse and date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get invoices: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<Invoice>>(valueArray.GetRawText()) ?? new List<Invoice>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allInvoices.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        // Filter client-side to only include invoices with lines in the specified warehouse
        return allInvoices.Where(inv => inv.DocumentLines?.Any(line => line.WarehouseCode == warehouseCode) == true).ToList();
    }

    #endregion

    #region Warehouse Operations

    public async Task<List<WarehouseDto>> GetWarehousesAsync(CancellationToken cancellationToken = default)
    {
        if (_memoryCache.TryGetValue(WarehouseCacheKey, out List<WarehouseDto>? cached) && cached != null)
        {
            return cached;
        }

        await _warehouseCacheLock.WaitAsync(cancellationToken);
        try
        {
            // Double-check after acquiring lock
            if (_memoryCache.TryGetValue(WarehouseCacheKey, out cached) && cached != null)
            {
                return cached;
            }

            try
            {
                var result = await GetWarehousesFromSAPAsync(cancellationToken);
                _memoryCache.Set(WarehouseCacheKey, result, TimeSpan.FromMinutes(5));
                await _cacheSyncStateRecorder.RecordSuccessAsync(
                    CacheStatusKeys.Warehouses,
                    CacheStatusKeys.Warehouses,
                    result.Count,
                    DateTime.UtcNow,
                    CancellationToken.None,
                    publishSyncEvent: true);
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await _cacheSyncStateRecorder.RecordFailureAsync(
                    CacheStatusKeys.Warehouses,
                    CacheStatusKeys.Warehouses,
                    ex.Message,
                    DateTime.UtcNow,
                    CancellationToken.None,
                    publishSyncEvent: true);
                throw;
            }
        }
        finally
        {
            _warehouseCacheLock.Release();
        }
    }

    private async Task<List<WarehouseDto>> GetWarehousesFromSAPAsync(CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var allWarehouses = new List<WarehouseDto>();
        var skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"Warehouses?$orderby=WarehouseCode&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get warehouses: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get warehouses: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pageWarehouses = ParseWarehousesFromResponse(content);
            allWarehouses.AddRange(pageWarehouses);

            _logger.LogInformation("Retrieved {PageCount} warehouses at skip={Skip}, total: {Total}",
                pageWarehouses.Count, skip, allWarehouses.Count);

            // Check if there are more pages
            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (!hasMore && pageWarehouses.Count == pageSize)
            {
                // Try next page anyway in case nextLink wasn't provided
                hasMore = true;
            }

            if (pageWarehouses.Count == 0)
            {
                hasMore = false;
            }

            skip += pageWarehouses.Count > 0 ? pageWarehouses.Count : pageSize;
        }

        return allWarehouses;
    }

    private List<WarehouseDto> ParseWarehousesFromResponse(string jsonContent)
    {
        var warehouses = new List<WarehouseDto>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var warehouse = new WarehouseDto
                    {
                        WarehouseCode = item.TryGetProperty("WarehouseCode", out var code) ? code.GetString() : null,
                        WarehouseName = item.TryGetProperty("WarehouseName", out var name) ? name.GetString() : null,
                        Location = item.TryGetProperty("Location", out var loc) ? GetStringOrNumber(loc) : null,
                        Street = item.TryGetProperty("Street", out var street) ? street.GetString() : null,
                        City = item.TryGetProperty("City", out var city) ? city.GetString() : null,
                        Country = item.TryGetProperty("Country", out var country) ? country.GetString() : null,
                        IsActive = !IsInactive(item)
                    };
                    warehouses.Add(warehouse);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse warehouses from response");
        }
        return warehouses;
    }

    /// <summary>
    /// SAP's item groups (OITB). Small and static — a few dozen rows — but read through the same
    /// paged walk as everything else, because a list that silently stops at the page size is the
    /// failure mode this Service Layer is most prone to.
    /// </summary>
    public async Task<List<ItemGroupDto>> GetItemGroupsAsync(CancellationToken cancellationToken = default)
    {
        return await GetGroupsAsync(
            "ItemGroups",
            "$select=Number,GroupName&$orderby=Number",
            element => new ItemGroupDto
            {
                Number = element.TryGetProperty("Number", out var number) && number.ValueKind == JsonValueKind.Number
                    ? number.GetInt32()
                    : 0,
                GroupName = element.TryGetProperty("GroupName", out var name) ? name.GetString() : null
            },
            cancellationToken);
    }

    /// <summary>SAP's business partner groups (OCRG).</summary>
    public async Task<List<BusinessPartnerGroupDto>> GetBusinessPartnerGroupsAsync(
        CancellationToken cancellationToken = default)
    {
        return await GetGroupsAsync(
            "BusinessPartnerGroups",
            "$select=Code,Name&$orderby=Code",
            element => new BusinessPartnerGroupDto
            {
                Code = element.TryGetProperty("Code", out var code) && code.ValueKind == JsonValueKind.Number
                    ? code.GetInt32()
                    : 0,
                Name = element.TryGetProperty("Name", out var name) ? name.GetString() : null
            },
            cancellationToken);
    }

    /// <summary>
    /// The walk both group lookups share. <c>Prefer: odata.maxpagesize</c> is not optional: without
    /// it the Service Layer returns twenty rows and says nothing about the rest.
    /// </summary>
    private async Task<List<T>> GetGroupsAsync<T>(
        string entitySet,
        string query,
        Func<JsonElement, T> parse,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var all = new List<T>();
        const int pageSize = 500;
        var skip = 0;

        while (true)
        {
            var url = $"{entitySet}?{query}&$skip={skip}";

            async Task<HttpResponseMessage> SendAsync()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return await _httpClient.SendAsync(request, cancellationToken);
            }

            var response = await SendAsync();

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response = await SendAsync();
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get {EntitySet}: {StatusCode} - {Error}",
                    entitySet, response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get {entitySet}: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            var page = new List<T>();
            using (var doc = JsonDocument.Parse(content))
            {
                if (doc.RootElement.TryGetProperty("value", out var valueArray))
                {
                    page.AddRange(valueArray.EnumerateArray().Select(parse));
                }
            }

            all.AddRange(page);

            // A short page is the end of the list. An exactly-full one is not, whether or not the
            // response bothered to carry a nextLink.
            if (page.Count < pageSize)
            {
                break;
            }

            skip += page.Count;
        }

        _logger.LogInformation("Retrieved {Count} rows from {EntitySet}", all.Count, entitySet);
        return all;
    }

    private static bool IsInactive(JsonElement item)
    {
        if (!item.TryGetProperty("Inactive", out var inactive))
            return false;

        return inactive.ValueKind switch
        {
            JsonValueKind.String => inactive.GetString() == "tYES" || inactive.GetString() == "Y",
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => false
        };
    }

    private static string? GetStringOrNumber(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            _ => null
        };
    }

    #endregion

    #region Business Partner Operations

    // Use $select to avoid SAP resolving FK references (e.g., Discount Groups/ODIS) via GetByKey,
    // which causes error -2028 when referenced records are deleted or invalid.
    private const string BusinessPartnerSelectFields = "$select=CardCode,CardName,CardType,GroupCode,Phone1,Phone2,EmailAddress,Address,City,Country,Currency,CurrentAccountBalance,Frozen,PriceListNum,PayTermsGrpCode,FederalTaxID,CardForeignName";

    // Credit control reads only what the limit check needs. OpenOrdersBalance is the value SAP shows
    // as "Orders" on the BP master: raised but not yet invoiced, so absent from CurrentAccountBalance.
    private const string BusinessPartnerCreditSelect = "$select=CardCode,CardName,Currency,CreditLimit,CurrentAccountBalance,OpenOrdersBalance,FatherCard";

    /// <summary>Ceiling on how many accounts one consolidating parent is read as having.</summary>
    private const int ConsolidatedCreditGroupMaxResults = 500;

    /// <summary>Ceiling on the nightly whole-customer-base credit sweep.</summary>
    private const int CustomerCreditSweepMaxResults = 20_000;

    public async Task<List<BusinessPartnerDto>> GetBusinessPartnersAsync(CancellationToken cancellationToken = default)
    {
        if (_memoryCache.TryGetValue(BusinessPartnersCacheKey, out List<BusinessPartnerDto>? cached) && cached != null)
        {
            return cached;
        }

        await _businessPartnerCacheLock.WaitAsync(cancellationToken);
        try
        {
            // Double-check after acquiring lock
            if (_memoryCache.TryGetValue(BusinessPartnersCacheKey, out cached) && cached != null)
            {
                return cached;
            }

            try
            {
                var result = await GetBusinessPartnersFromSAPAsync(cancellationToken);
                _memoryCache.Set(BusinessPartnersCacheKey, result, TimeSpan.FromMinutes(30));
                await _cacheSyncStateRecorder.RecordSuccessAsync(
                    CacheStatusKeys.BusinessPartners,
                    CacheStatusKeys.BusinessPartners,
                    result.Count,
                    DateTime.UtcNow,
                    CancellationToken.None,
                    publishSyncEvent: true);
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await _cacheSyncStateRecorder.RecordFailureAsync(
                    CacheStatusKeys.BusinessPartners,
                    CacheStatusKeys.BusinessPartners,
                    ex.Message,
                    DateTime.UtcNow,
                    CancellationToken.None,
                    publishSyncEvent: true);
                throw;
            }
        }
        finally
        {
            _businessPartnerCacheLock.Release();
        }
    }

    private async Task<List<BusinessPartnerDto>> GetBusinessPartnersFromSAPAsync(CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;
        var syncHttpClient = GetLongRunningHttpClient();

        var allPartners = new List<BusinessPartnerDto>();
        var skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            // Fetch both Customers and Suppliers
            var url = $"BusinessPartners?{BusinessPartnerSelectFields}&$filter=CardType eq 'cCustomer' or CardType eq 'cSupplier'&$orderby=CardCode&$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return request;
            }

            var response = await SendSapRequestWithTransientRetryAsync(
                syncHttpClient,
                CreateRequest,
                HttpCompletionOption.ResponseHeadersRead,
                $"business partners at skip {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();
                response = await SendSapRequestWithTransientRetryAsync(
                    syncHttpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    $"business partners at skip {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;
            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);

                // If a corrupted BP causes -1025 or -2028 on a batch query, try fetching with cross-join/SQL fallback
                if (IsBusinessPartnerDataError(errorContent))
                {
                    _logger.LogWarning("SAP returned BP data error at skip={Skip}. Some Business Partners have corrupted data (broken references in addresses, contacts, payment terms, or discount groups). " +
                        "Skipping this page and continuing. SAP error: {Error}", skip, ExtractSAPErrorMessage(errorContent) ?? errorContent);
                    skip += pageSize;
                    continue;
                }

                _logger.LogError("Failed to get business partners: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get business partners: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pagePartners = ParseBusinessPartnersFromResponse(content);
            allPartners.AddRange(pagePartners);

            _logger.LogInformation("Retrieved {PageCount} business partners at skip={Skip}, total: {Total}",
                pagePartners.Count, skip, allPartners.Count);

            // Check if there are more pages
            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (!hasMore && pagePartners.Count == pageSize)
            {
                hasMore = true;
            }

            if (pagePartners.Count == 0)
            {
                hasMore = false;
            }

            skip += pagePartners.Count > 0 ? pagePartners.Count : pageSize;
        }

        return allPartners;
    }

    /// <summary>
    /// The fields a channel listing needs, plus the channel itself.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="BusinessPartnerSelectFields"/> on purpose — see
    /// <c>ISAPServiceLayerClient.GetCustomersByChannelAsync</c> for why the shared select must not name
    /// a UDF. Narrow because this feeds a list on a handset over a van's network.
    /// </remarks>
    private const string BusinessPartnerChannelSelectFields =
        "$select=CardCode,CardName,CardType,Phone1,Address,City,Currency,Frozen,CurrentAccountBalance,U_Channel";

    public async Task<List<BusinessPartnerDto>> GetCustomersByChannelAsync(
        string channel,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channel))
        {
            return new List<BusinessPartnerDto>();
        }

        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        // Exact match, not contains: 'General Trade' and 'Trade' are different channels and a rep
        // reading one as the other is looking at the wrong book of customers.
        var filterExpression = $"CardType eq 'cCustomer' and U_Channel eq '{EscapeODataStringLiteral(channel)}'";

        var partners = new List<BusinessPartnerDto>();
        var skip = 0;
        const int pageSize = 500;
        var hasMore = true;

        while (hasMore)
        {
            // $orderby CardName so the handset gets the list in the order a person would look for a
            // shop in, and $skip walks it. The Prefer header is not optional: without it SAP answers
            // 20 rows and a nextLink, and a caller that trusts the body silently sees a fifth of the
            // channel. See docs/sap-interaction-audit.md.
            var url = $"BusinessPartners?{BusinessPartnerChannelSelectFields}" +
                      $"&$filter={Uri.EscapeDataString(filterExpression)}" +
                      $"&$orderby=CardName&$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return request;
            }

            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseHeadersRead,
                $"customers in channel '{channel}' at skip {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();
                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    $"customers in channel '{channel}' at skip {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;
            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);

                // A rejected $select or $filter here means the UDF is not defined on OCRD in this
                // company database, which is a configuration fact and not an empty channel. Thrown
                // rather than swallowed: answering "no customers" would read as a channel nobody is
                // in, and the office would go looking for the customers instead of the field.
                _logger.LogError(
                    "Failed to read customers in channel {Channel}: {StatusCode} - {Error}",
                    channel, response.StatusCode, errorContent);

                throw new Exception(
                    $"Failed to read customers in channel '{channel}': {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var page = ParseBusinessPartnersFromResponse(content);
            partners.AddRange(page);

            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (page.Count == 0)
            {
                hasMore = false;
            }

            skip += page.Count > 0 ? page.Count : pageSize;
        }

        _logger.LogInformation(
            "Read {Count} customer(s) in channel {Channel}", partners.Count, channel);

        return partners;
    }

    public async Task<List<BusinessPartnerDto>> GetBusinessPartnersByTypeAsync(string cardType, CancellationToken cancellationToken = default)
    {
        var allPartners = await GetBusinessPartnersAsync(cancellationToken);
        return allPartners
            .Where(partner => string.Equals(partner.CardType, cardType, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<List<BusinessPartnerDto>> SearchBusinessPartnersAsync(string searchTerm, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        // Search by CardCode or CardName containing the search term. The term is free text a person
        // typed, so it is escaped rather than rejected, and the whole expression is URL-encoded so
        // an '&' in the term cannot close the filter and append parameters of its own.
        var safeSearchTerm = EscapeODataStringLiteral(searchTerm);
        var filterExpression =
            $"(contains(CardCode,'{safeSearchTerm}') or contains(CardName,'{safeSearchTerm}')) and CardType eq 'cCustomer'";
        var filter = $"$filter={Uri.EscapeDataString(filterExpression)}&$orderby=CardCode&$top=50";
        var url = $"BusinessPartners?{BusinessPartnerSelectFields}&{filter}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", "odata.maxpagesize=50");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", "odata.maxpagesize=50");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);

            if (IsBusinessPartnerDataError(errorContent))
            {
                _logger.LogWarning("SAP returned BP data error while searching for '{SearchTerm}'. Some matching Business Partners have corrupted data. SAP error: {Error}",
                    searchTerm, ExtractSAPErrorMessage(errorContent) ?? errorContent);
                return new List<BusinessPartnerDto>();
            }

            _logger.LogError("Failed to search business partners: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to search business partners: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseBusinessPartnersFromResponse(content);
    }

    public async Task<BusinessPartnerDto?> GetBusinessPartnerByCodeAsync(string cardCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"BusinessPartners('{SanitizeODataValue(cardCode)}')?{BusinessPartnerSelectFields}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);

            if (IsBusinessPartnerDataError(errorContent))
            {
                var sapError = ExtractSAPErrorMessage(errorContent);
                _logger.LogError("Business Partner '{CardCode}' has corrupted data in SAP (broken references in linked tables such as addresses, contacts, bank accounts, payment terms, or discount groups). SAP error: {Error}",
                    cardCode, sapError ?? errorContent);
                throw new Exception($"Business Partner '{cardCode}' has corrupted data in SAP and cannot be loaded. " +
                    $"This is typically caused by broken references in linked tables (addresses, contacts, bank accounts, payment terms, or discount groups). " +
                    $"Please check and repair this Business Partner's master data directly in SAP B1. SAP error: {sapError ?? errorContent}");
            }

            _logger.LogError("Failed to get business partner {CardCode}: {StatusCode} - {Error}", cardCode, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get business partner: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseSingleBusinessPartnerFromResponse(content);
    }

    /// <summary>
    /// How many card codes go into a single OData filter. Each adds roughly 25 characters to the
    /// query string, so this keeps the URL well inside what the Service Layer accepts while still
    /// turning a rep's whole assigned list into a handful of requests.
    /// </summary>
    private const int BusinessPartnerCodeBatchSize = 20;

    public async Task<List<BusinessPartnerDto>> GetBusinessPartnersByCodesAsync(
        IReadOnlyCollection<string> cardCodes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cardCodes);

        var distinctCodes = cardCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctCodes.Count == 0)
            return new List<BusinessPartnerDto>();

        await EnsureAuthenticatedAsync(cancellationToken);

        var results = new List<BusinessPartnerDto>(distinctCodes.Count);

        // Chunks run one after another on purpose. The point of this method is to stop hammering
        // the shared SAP concurrency gate, so fanning the chunks out in parallel would undo it.
        foreach (var chunk in distinctCodes.Chunk(BusinessPartnerCodeBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.AddRange(await GetBusinessPartnerChunkAsync(chunk, BusinessPartnerSelectFields, cancellationToken));
        }

        return results;
    }

    /// <summary>The code and the channel, and nothing else: this read is asked only which channel each is in.</summary>
    private const string BusinessPartnerChannelOnlySelectFields = "$select=CardCode,U_Channel";

    public async Task<IReadOnlyDictionary<string, string?>> GetBusinessPartnerChannelsAsync(
        IReadOnlyCollection<string> cardCodes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cardCodes);

        var channels = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        var distinctCodes = cardCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctCodes.Count == 0)
            return channels;

        await EnsureAuthenticatedAsync(cancellationToken);

        // One after another, as the read above: the point is not to crowd the shared SAP gate.
        foreach (var chunk in distinctCodes.Chunk(BusinessPartnerCodeBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var partner in await GetBusinessPartnerChunkAsync(
                         chunk, BusinessPartnerChannelOnlySelectFields, cancellationToken))
            {
                if (!string.IsNullOrWhiteSpace(partner.CardCode))
                {
                    channels[partner.CardCode.Trim()] = string.IsNullOrWhiteSpace(partner.Channel) ? null : partner.Channel.Trim();
                }
            }
        }

        return channels;
    }

    private async Task<List<BusinessPartnerDto>> GetBusinessPartnerChunkAsync(
        IReadOnlyList<string> cardCodes,
        string selectFields,
        CancellationToken cancellationToken)
    {
        var currentSession = _sessionId;

        var codeFilter = string.Join(
            " or ",
            cardCodes.Select(code => $"CardCode eq '{EscapeODataStringLiteral(code)}'"));

        // Encoded whole, so a card code carrying an '&' cannot close the filter and append
        // parameters of its own.
        var filter = $"$filter={Uri.EscapeDataString($"({codeFilter})")}&$orderby=CardCode&$top={cardCodes.Count}";
        var url = $"BusinessPartners?{selectFields}&{filter}";

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={cardCodes.Count}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"read {cardCodes.Count} business partner(s) by code",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read {cardCodes.Count} business partner(s) by code",
                cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);

            // One customer with broken master data must not blank out the rep's whole list, so the
            // chunk degrades to per-code reads and drops only the partner SAP cannot serve.
            if (IsBusinessPartnerDataError(errorContent))
            {
                _logger.LogWarning(
                    "SAP returned a BP data error for a batch of {Count} card code(s); falling back to individual reads. SAP error: {Error}",
                    cardCodes.Count,
                    ExtractSAPErrorMessage(errorContent) ?? errorContent);

                return await GetBusinessPartnersIndividuallyAsync(cardCodes, cancellationToken);
            }

            _logger.LogError(
                "Failed to get business partners by code: {StatusCode} - {Error}",
                response.StatusCode,
                errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get business partners by code: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseBusinessPartnersFromResponse(content);
    }

    /// <summary>
    /// Last resort for a chunk SAP refused as a whole: read the codes one at a time and keep the
    /// ones that come back. Only reached when a batch hits corrupted master data.
    /// </summary>
    private async Task<List<BusinessPartnerDto>> GetBusinessPartnersIndividuallyAsync(
        IReadOnlyList<string> cardCodes,
        CancellationToken cancellationToken)
    {
        var partners = new List<BusinessPartnerDto>(cardCodes.Count);

        foreach (var cardCode in cardCodes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var partner = await GetBusinessPartnerByCodeAsync(cardCode, cancellationToken);
                if (partner is not null)
                    partners.Add(partner);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Skipping business partner {CardCode}: SAP could not serve it.", cardCode);
            }
        }

        return partners;
    }

    public async Task<BusinessPartnerCreditProfileDto?> GetBusinessPartnerCreditProfileAsync(
        string cardCode,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"BusinessPartners('{SanitizeODataValue(cardCode)}')?{BusinessPartnerCreditSelect}";

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"read the credit profile for business partner {cardCode}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();
            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"read the credit profile for business partner {cardCode} after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError(
                "Failed to read the credit profile for business partner {CardCode}: {StatusCode} - {Error}",
                cardCode,
                response.StatusCode,
                errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to read the credit profile for business partner {cardCode}: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(content);
        return ParseCreditProfileElement(doc.RootElement);
    }

    public async Task<List<BusinessPartnerCreditProfileDto>> GetConsolidatedCreditProfilesAsync(
        string parentCardCode,
        CancellationToken cancellationToken = default)
    {
        var safeParent = SanitizeODataValue(parentCardCode);
        return await ReadBusinessPartnerCreditPagesAsync(
            $"CardCode eq '{safeParent}' or FatherCard eq '{safeParent}'",
            $"read the credit profiles consolidated under business partner {parentCardCode}",
            ConsolidatedCreditGroupMaxResults,
            pageSize: 200,
            cancellationToken);
    }

    public async Task<List<BusinessPartnerCreditProfileDto>> GetCustomerCreditProfilesAsync(
        CancellationToken cancellationToken = default)
    {
        return await ReadBusinessPartnerCreditPagesAsync(
            "CardType eq 'cCustomer'",
            "read the credit profiles of every customer",
            CustomerCreditSweepMaxResults,
            pageSize: 500,
            cancellationToken);
    }

    /// <summary>
    /// Walks every page of a business partner credit query.
    /// </summary>
    /// <remarks>
    /// The <c>Prefer</c> header is not optional and <c>$top</c> is not a substitute for it: without
    /// the header SAP answers 20 rows and a nextLink, which here would silently understate a group's
    /// exposure and let an over-limit order through.
    /// </remarks>
    private async Task<List<BusinessPartnerCreditProfileDto>> ReadBusinessPartnerCreditPagesAsync(
        string filterExpression,
        string operationDescription,
        int maxResults,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var all = new List<BusinessPartnerCreditProfileDto>();
        var skip = 0;

        while (all.Count < maxResults)
        {
            var requestPageSize = Math.Min(pageSize, maxResults - all.Count);
            var url = $"BusinessPartners?$filter={Uri.EscapeDataString(filterExpression)}&{BusinessPartnerCreditSelect}" +
                $"&$orderby=CardCode&$top={requestPageSize}&$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={requestPageSize}");
                return request;
            }

            var currentSession = _sessionId;
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"{operationDescription} at skip {skip}",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();
                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    $"{operationDescription} at skip {skip} after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError(
                    "Failed to {Operation}: {StatusCode} - {Error}",
                    operationDescription,
                    response.StatusCode,
                    errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to {operationDescription}: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pageCount = 0;

            using (var doc = JsonDocument.Parse(content))
            {
                if (doc.RootElement.TryGetProperty("value", out var valueArray))
                {
                    foreach (var item in valueArray.EnumerateArray())
                    {
                        var profile = ParseCreditProfileElement(item);
                        if (profile != null)
                        {
                            all.Add(profile);
                        }

                        pageCount++;
                    }
                }
            }

            if (pageCount < requestPageSize)
            {
                return all;
            }

            skip += pageCount;
        }

        _logger.LogWarning(
            "Reached the {MaxResults}-account ceiling while reading {Operation}; the result is truncated and exposure is understated",
            maxResults,
            operationDescription);

        return all;
    }

    private static BusinessPartnerCreditProfileDto? ParseCreditProfileElement(JsonElement item)
    {
        var cardCode = item.TryGetProperty("CardCode", out var code) ? code.GetString() : null;
        if (string.IsNullOrWhiteSpace(cardCode))
        {
            return null;
        }

        return new BusinessPartnerCreditProfileDto
        {
            CardCode = cardCode,
            CardName = item.TryGetProperty("CardName", out var name) ? name.GetString() : null,
            Currency = item.TryGetProperty("Currency", out var currency) ? currency.GetString() : null,
            CreditLimit = GetDecimalOrZero(item, "CreditLimit"),
            Balance = GetDecimalOrZero(item, "CurrentAccountBalance"),
            OpenOrdersBalance = GetDecimalOrZero(item, "OpenOrdersBalance"),
            FatherCard = item.TryGetProperty("FatherCard", out var father) ? father.GetString() : null
        };
    }

    private static decimal GetDecimalOrZero(JsonElement item, string propertyName)
    {
        if (!item.TryGetProperty(propertyName, out var element))
        {
            return 0m;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetDecimal(out var value) ? value : 0m,
            JsonValueKind.String => decimal.TryParse(
                element.GetString(),
                NumberStyles.Any,
                CultureInfo.InvariantCulture,
                out var parsed) ? parsed : 0m,
            _ => 0m
        };
    }

    private List<BusinessPartnerDto> ParseBusinessPartnersFromResponse(string jsonContent)
    {
        var partners = new List<BusinessPartnerDto>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var partner = ParseBusinessPartnerElement(item);
                    partners.Add(partner);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse business partners from response");
        }
        return partners;
    }

    private BusinessPartnerDto? ParseSingleBusinessPartnerFromResponse(string jsonContent)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            return ParseBusinessPartnerElement(doc.RootElement);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse single business partner from response");
            return null;
        }
    }

    private BusinessPartnerDto ParseBusinessPartnerElement(JsonElement item)
    {
        return new BusinessPartnerDto
        {
            CardCode = item.TryGetProperty("CardCode", out var cardCode) ? cardCode.GetString() : null,
            CardName = item.TryGetProperty("CardName", out var cardName) ? cardName.GetString() : null,
            CardType = item.TryGetProperty("CardType", out var cardType) ? cardType.GetString() : null,
            GroupCode = item.TryGetProperty("GroupCode", out var groupCode) ? GetStringOrNumber(groupCode) : null,
            Phone1 = item.TryGetProperty("Phone1", out var phone1) ? phone1.GetString() : null,
            Phone2 = item.TryGetProperty("Phone2", out var phone2) ? phone2.GetString() : null,
            Email = item.TryGetProperty("EmailAddress", out var email) ? email.GetString() : null,
            Address = item.TryGetProperty("Address", out var address) ? address.GetString() : null,
            City = item.TryGetProperty("City", out var city) ? city.GetString() : null,
            Country = item.TryGetProperty("Country", out var country) ? country.GetString() : null,
            Currency = item.TryGetProperty("Currency", out var currency) ? currency.GetString() : null,
            Balance = item.TryGetProperty("CurrentAccountBalance", out var balance) ? balance.GetDecimal() : null,
            IsActive = !IsFrozen(item),
            PriceListNum = item.TryGetProperty("PriceListNum", out var priceListNum) ? GetIntOrNull(priceListNum) : null,
            PayTermGrpCode = item.TryGetProperty("PayTermsGrpCode", out var payTermGrpCode) ? GetIntOrNull(payTermGrpCode) : null,
            VatRegNo = item.TryGetProperty("FederalTaxID", out var fedTaxId) ? fedTaxId.GetString() : null,
            TinNumber = item.TryGetProperty("CardForeignName", out var cardForeignName) ? cardForeignName.GetString() : null,

            // Only ever present when the caller asked for it, which today is the channel listing
            // alone. Every other business partner read leaves this null, and that matters: the
            // van sales mapper reads Channel as a fallback for an invoice's branch, so populating
            // it on the shared path would change what lands on invoices.
            Channel = item.TryGetProperty("U_Channel", out var channel) ? channel.GetString() : null
        };
    }

    private static int? GetIntOrNull(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.GetInt32(),
            JsonValueKind.String => int.TryParse(element.GetString(), out var val) ? val : null,
            _ => null
        };
    }

    private static bool IsFrozen(JsonElement item)
    {
        if (!item.TryGetProperty("Frozen", out var frozen))
            return false;

        return frozen.ValueKind switch
        {
            JsonValueKind.String => frozen.GetString() == "tYES" || frozen.GetString() == "Y",
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => false
        };
    }

    #endregion

    #region Payment Terms

    /// <summary>
    /// Get payment terms configuration from SAP by GroupNumber.
    /// Returns the term name and the number of additional days/months.
    /// </summary>
    public async Task<PaymentTermsDto?> GetPaymentTermsByCodeAsync(int groupNumber, CancellationToken cancellationToken = default)
    {
        // Payment terms are configuration, and a customer statement reads them for every account it
        // covers. Cached per group rather than behind a single gate: two different groups have no
        // reason to wait for each other, and a duplicate concurrent load of the same one is a
        // harmless repeated read.
        var cacheKey = $"{PaymentTermsCacheKeyPrefix}{groupNumber}";
        if (_memoryCache.TryGetValue(cacheKey, out PaymentTermsDto? cachedTerms) && cachedTerms is not null)
        {
            return cachedTerms;
        }

        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"PaymentTermsTypes({groupNumber})?$select=GroupNumber,PaymentTermsGroupName,NumberOfAdditionalDays,NumberOfAdditionalMonths";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to get payment terms {GroupNumber}: {StatusCode}", groupNumber, response.StatusCode);
            return null;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            var paymentTerms = new PaymentTermsDto
            {
                GroupNumber = root.TryGetProperty("GroupNumber", out var gn) ? gn.GetInt32() : groupNumber,
                PaymentTermsGroupName = root.TryGetProperty("PaymentTermsGroupName", out var name) ? name.GetString() ?? "" : "",
                NumberOfAdditionalDays = root.TryGetProperty("NumberOfAdditionalDays", out var days) ? days.GetInt32() : 0,
                NumberOfAdditionalMonths = root.TryGetProperty("NumberOfAdditionalMonths", out var months) ? months.GetInt32() : 0
            };

            _memoryCache.Set(cacheKey, paymentTerms, ReferenceDataCacheLifetime);
            return paymentTerms;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse payment terms response for {GroupNumber}", groupNumber);
            return null;
        }
    }

    #endregion

    #region Stock Validation

    /// <summary>
    /// Validates that sufficient stock is available for all items in an invoice request.
    /// Checks both overall item stock and batch-specific availability.
    /// </summary>
    public async Task<List<StockValidationError>> ValidateStockAvailabilityAsync(
        CreateInvoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<StockValidationError>();

        if (request.Lines == null || request.Lines.Count == 0)
        {
            return errors;
        }

        // Group lines by warehouse to minimize API calls
        var linesByWarehouse = request.Lines
            .Select((line, index) => new { Line = line, Index = index })
            .GroupBy(x => x.Line.WarehouseCode ?? "01")
            .ToList();

        foreach (var warehouseGroup in linesByWarehouse)
        {
            var warehouseCode = warehouseGroup.Key;
            var requestedItemCodes = warehouseGroup
                .Select(item => item.Line.ItemCode)
                .Where(itemCode => !string.IsNullOrWhiteSpace(itemCode))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Only fetch the invoice item codes for this warehouse; full-warehouse SQL queries can time out on large SAP datasets.
            List<StockQuantityDto> stockQuantities;
            try
            {
                stockQuantities = await GetStockQuantitiesForItemsInWarehouseAsync(
                    warehouseCode,
                    requestedItemCodes,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to get stock quantities for warehouse {WarehouseCode}", warehouseCode);

                // This used to `continue`, on the stated grounds that SAP would reject the document
                // if stock were insufficient. SAP only does that when Block Negative Inventory is
                // enabled, which nothing here reads — so the whole warehouse went unvalidated and
                // the invoice posted. Report the unread warehouse instead, once, and let the caller
                // decide; SAPSettings.StockGuardFailClosed is what decides.
                if (!_settings.StockGuardFailClosed)
                {
                    _logger.LogWarning(
                        "SAP:StockGuardFailClosed is off, so warehouse {WarehouseCode} is being invoiced "
                        + "without a stock check.",
                        warehouseCode);
                    continue;
                }

                errors.Add(new StockValidationError
                {
                    LineNumber = warehouseGroup.Min(item => item.Index) + 1,
                    ItemCode = string.Join(", ", requestedItemCodes.Take(5)),
                    WarehouseCode = warehouseCode,
                    RequestedQuantity = warehouseGroup.Sum(item => item.Line.Quantity),
                    AvailableQuantity = 0,
                    StockReadFailed = true,
                    ReadFailureReason = $"{ex.GetType().Name}: {ex.Message}"
                });
                continue;
            }

            var stockLookup = stockQuantities.ToDictionary(
                s => s.ItemCode ?? string.Empty,
                s => s,
                StringComparer.OrdinalIgnoreCase);

            // Get batch information for batch-managed items
            List<BatchNumber>? allBatches = null;
            try
            {
                allBatches = await GetAllBatchNumbersInWarehouseAsync(warehouseCode, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get batch numbers for warehouse {WarehouseCode}", warehouseCode);
            }

            var batchLookup = allBatches?
                .GroupBy(b => b.ItemCode ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.ToDictionary(b => b.BatchNum ?? string.Empty, b => b, StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);

            var warehouseItems = warehouseGroup.ToList();

            var aggregateItemRequests = warehouseItems
                .Where(item => !string.IsNullOrWhiteSpace(item.Line.ItemCode))
                .GroupBy(item => item.Line.ItemCode ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1);

            foreach (var itemGroup in aggregateItemRequests)
            {
                var itemCode = itemGroup.Key;
                var requestedQuantity = itemGroup.Sum(item => item.Line.Quantity);

                if (stockLookup.TryGetValue(itemCode, out var stock))
                {
                    var issuableQuantity = stock.Issuable;
                    if (requestedQuantity > issuableQuantity)
                    {
                        errors.Add(new StockValidationError
                        {
                            LineNumber = itemGroup.Max(item => item.Index) + 1,
                            ItemCode = itemCode,
                            ItemName = stock.ItemName,
                            WarehouseCode = warehouseCode,
                            RequestedQuantity = requestedQuantity,
                            AvailableQuantity = issuableQuantity
                        });
                    }
                }
                else
                {
                    errors.Add(new StockValidationError
                    {
                        LineNumber = itemGroup.Max(item => item.Index) + 1,
                        ItemCode = itemCode,
                        WarehouseCode = warehouseCode,
                        RequestedQuantity = requestedQuantity,
                        AvailableQuantity = 0
                    });
                }
            }

            var aggregateBatchRequests = warehouseItems
                .Where(item => item.Line.BatchNumbers is { Count: > 0 })
                .SelectMany(item => item.Line.BatchNumbers!.Select(batch => new
                {
                    item.Index,
                    ItemCode = item.Line.ItemCode ?? string.Empty,
                    BatchNumber = batch.BatchNumber ?? string.Empty,
                    batch.Quantity
                }))
                .Where(batch => !string.IsNullOrWhiteSpace(batch.ItemCode) && !string.IsNullOrWhiteSpace(batch.BatchNumber))
                .GroupBy(batch => BuildStockValidationKey(batch.ItemCode, batch.BatchNumber))
                .Where(group => group.Count() > 1);

            foreach (var batchGroup in aggregateBatchRequests)
            {
                var firstBatchRequest = batchGroup.First();
                var requestedQuantity = batchGroup.Sum(batch => batch.Quantity);
                decimal availableBatchQuantity = 0;

                if (batchLookup != null &&
                    batchLookup.TryGetValue(firstBatchRequest.ItemCode, out var itemBatches) &&
                    itemBatches.TryGetValue(firstBatchRequest.BatchNumber, out var batch))
                {
                    availableBatchQuantity = batch.Quantity;
                }

                if (requestedQuantity > availableBatchQuantity)
                {
                    errors.Add(new StockValidationError
                    {
                        LineNumber = batchGroup.Max(batchRequest => batchRequest.Index) + 1,
                        ItemCode = firstBatchRequest.ItemCode,
                        ItemName = stockLookup.TryGetValue(firstBatchRequest.ItemCode, out var stock) ? stock.ItemName : null,
                        WarehouseCode = warehouseCode,
                        RequestedQuantity = requestedQuantity,
                        AvailableQuantity = availableBatchQuantity,
                        BatchNumber = firstBatchRequest.BatchNumber
                    });
                }
            }

            // Validate each line
            foreach (var item in warehouseItems)
            {
                var line = item.Line;
                var lineNumber = item.Index + 1;
                var itemCode = line.ItemCode ?? string.Empty;

                // Check if we have batch numbers specified
                if (line.BatchNumbers != null && line.BatchNumbers.Count > 0)
                {
                    // Validate each batch
                    foreach (var batchRequest in line.BatchNumbers)
                    {
                        var batchNum = batchRequest.BatchNumber ?? string.Empty;
                        decimal availableBatchQty = 0;

                        if (batchLookup != null &&
                            batchLookup.TryGetValue(itemCode, out var itemBatches) &&
                            itemBatches.TryGetValue(batchNum, out var batch))
                        {
                            availableBatchQty = batch.Quantity;
                        }

                        if (batchRequest.Quantity > availableBatchQty)
                        {
                            errors.Add(new StockValidationError
                            {
                                LineNumber = lineNumber,
                                ItemCode = itemCode,
                                ItemName = stockLookup.TryGetValue(itemCode, out var stock) ? stock.ItemName : null,
                                WarehouseCode = warehouseCode,
                                RequestedQuantity = batchRequest.Quantity,
                                AvailableQuantity = availableBatchQty,
                                BatchNumber = batchNum
                            });
                        }
                    }
                }
                else
                {
                    // No batches specified, check overall stock availability
                    if (stockLookup.TryGetValue(itemCode, out var stock))
                    {
                        var issuableQuantity = stock.Issuable;
                        if (line.Quantity > issuableQuantity)
                        {
                            errors.Add(new StockValidationError
                            {
                                LineNumber = lineNumber,
                                ItemCode = itemCode,
                                ItemName = stock.ItemName,
                                WarehouseCode = warehouseCode,
                                RequestedQuantity = line.Quantity,
                                AvailableQuantity = issuableQuantity
                            });
                        }
                    }
                    else
                    {
                        // Item not found in stock - might be zero or item doesn't exist
                        errors.Add(new StockValidationError
                        {
                            LineNumber = lineNumber,
                            ItemCode = itemCode,
                            WarehouseCode = warehouseCode,
                            RequestedQuantity = line.Quantity,
                            AvailableQuantity = 0
                        });
                    }
                }
            }
        }

        return errors;
    }

    private static string BuildStockValidationKey(string firstPart, string secondPart) =>
        $"{firstPart.Trim().ToUpperInvariant()}|{secondPart.Trim().ToUpperInvariant()}";


    /// <summary>
    /// Reads only the item-management flags needed while building an inventory transfer.
    /// Kept separate from the general item cache because these are deliberately partial models.
    /// </summary>
    private async Task<Dictionary<string, Item?>> GetInventoryTransferItemMetadataAsync(
        IEnumerable<string> itemCodes,
        CancellationToken cancellationToken)
    {
        var codes = itemCodes
            .Select(UomQuantityValidation.NormalizeItemCode)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var itemsByCode = codes.ToDictionary(
            code => code,
            _ => (Item?)null,
            StringComparer.OrdinalIgnoreCase);

        foreach (var chunk in codes.Chunk(40))
        {
            try
            {
                var safeItemCodes = chunk.Select(SanitizeODataValue).ToList();
                var itemFilter = string.Join(
                    " or ",
                    safeItemCodes.Select(code => $"ItemCode eq '{code}'"));
                var endpoint =
                    "Items?$select=ItemCode,ManageBatchNumbers,ManageSerialNumbers,UoMGroupEntry,InventoryUoMEntry" +
                    $"&$filter=({itemFilter})&$top={chunk.Length}";

                var requestSession = _sessionId;

                HttpRequestMessage CreateRequest(string? sessionId)
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                    request.Headers.Add("Cookie", $"B1SESSION={sessionId}");
                    // Without this the Service Layer answers a 40-code chunk with 20 rows, and every
                    // dropped item falls back to a per-item SAP query object while the transfer posts.
                    request.Headers.Add("Prefer", $"odata.maxpagesize={chunk.Length}");
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    return request;
                }

                var response = await _httpClient.SendAsync(CreateRequest(requestSession), cancellationToken);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    await HandleAuthFailureAsync(requestSession, cancellationToken);
                    response = await _httpClient.SendAsync(CreateRequest(_sessionId), cancellationToken);
                }

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogWarning(
                        "Failed to bulk-fetch inventory-transfer item metadata: {StatusCode} - {Error}",
                        response.StatusCode,
                        errorContent);
                    continue;
                }

                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                var result = JsonSerializer.Deserialize<SAPResponse<Item>>(content);
                foreach (var item in result?.Value ?? [])
                {
                    if (!string.IsNullOrWhiteSpace(item.ItemCode))
                    {
                        itemsByCode[item.ItemCode] = item;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Preserve the existing best-effort allocation behaviour. SAP will provide the
                // authoritative error if management metadata could not be loaded.
                _logger.LogWarning(
                    ex,
                    "Failed to bulk-fetch inventory-transfer item metadata for {Count} items",
                    chunk.Length);
            }
        }

        _logger.LogInformation(
            "Resolved inventory-transfer management metadata for {ResolvedCount} of {RequestedCount} items in {RequestCount} requests",
            itemsByCode.Values.Count(item => item is not null),
            codes.Count,
            (codes.Count + 39) / 40);

        return itemsByCode;
    }

    /// <summary>
    /// Reads serial allocations for all requested transfer items in one warehouse query.
    /// </summary>
    private async Task<List<SerialNumber>> GetInventoryTransferSerialNumbersAsync(
        IEnumerable<string> itemCodes,
        string warehouseCode,
        CancellationToken cancellationToken)
    {
        var codes = itemCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var safeWarehouse = SanitizeSqlValue(warehouseCode);

        // Scoped by warehouse and item-code family rather than by the requested set. Chunking the
        // codes into the SQL text minted a permanent OUQR row per distinct chunk, and the chunks
        // shift with the transfer's lines, so it never converged — see SqlItemCodePrefixCover. Each
        // bucket returns every serial in the family, filtered below.
        var serials = new List<SerialNumber>();
        foreach (var prefix in SqlItemCodePrefixCover.Cover(codes))
        {
            var sqlText = $@"SELECT T0.""ItemCode"", T0.""DistNumber"", {SapSqlAmount.Column("T1", "Quantity")}, T1.""WhsCode"",
T0.""SysNumber"" as ""SystemNumber"", T0.""DistNumber"" as ""InternalSerialNumber"",
T0.""MnfSerial"" as ""ManufacturerSerialNumber""
FROM OSRN T0 INNER JOIN OSRQ T1 ON T0.""AbsEntry"" = T1.""MdAbsEntry""
WHERE T0.""ItemCode"" LIKE '{SanitizeSqlValue(prefix)}%'
  AND T1.""WhsCode"" = '{safeWarehouse}'
  AND T1.""Quantity"" > 0
ORDER BY T0.""ItemCode"", T0.""DistNumber""";

            var rows = await ExecuteScopedRawSqlQueryAsync(
                "TRF_SERIALS",
                $"Transfer serials {prefix} in {warehouseCode}",
                sqlText,
                cancellationToken);

            foreach (var row in rows)
            {
                serials.Add(new SerialNumber
                {
                    ItemCode = GetSapSqlString(row, "ItemCode"),
                    DistNumber = GetSapSqlString(row, "DistNumber"),
                    Quantity = SapSqlAmount.Read(row, "Quantity"),
                    WhsCode = GetSapSqlString(row, "WhsCode") ?? warehouseCode,
                    SystemNumber = GetSapSqlInt32(row, "SystemNumber"),
                    InternalSerialNumber = GetSapSqlString(row, "InternalSerialNumber"),
                    ManufacturerSerialNumber = GetSapSqlString(row, "ManufacturerSerialNumber")
                });
            }
        }

        var requested = new HashSet<string>(codes, StringComparer.OrdinalIgnoreCase);
        return serials
            .Where(serial => !string.IsNullOrWhiteSpace(serial.ItemCode) && requested.Contains(serial.ItemCode))
            .ToList();
    }

    private static string? GetSapSqlString(
        IReadOnlyDictionary<string, object?> row,
        string fieldName) =>
        row.TryGetValue(fieldName, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;

    private static int GetSapSqlInt32(
        IReadOnlyDictionary<string, object?> row,
        string fieldName) =>
        row.TryGetValue(fieldName, out var value) && value is not null
            ? Convert.ToInt32(value, CultureInfo.InvariantCulture)
            : 0;

    /// <summary>
    /// Creates a new inventory transfer in SAP Business One.
    /// CRITICAL: Stock availability should be validated before calling this method.
    /// </summary>
    public async Task<InventoryTransfer> CreateInventoryTransferAsync(
        CreateInventoryTransferRequest request,
        CancellationToken cancellationToken = default)
    {
        return await CreateInventoryTransferAsync(request, null, cancellationToken);
    }

    /// <summary>
    /// Creates a new inventory transfer in SAP Business One, optionally reusing pre-fetched data
    /// from stock validation to avoid redundant SAP API calls.
    /// </summary>
    public async Task<InventoryTransfer> CreateInventoryTransferAsync(
        CreateInventoryTransferRequest request,
        TransferPreFetchedData? preFetchedData,
        CancellationToken cancellationToken = default)
    {
        var responseContent = await SendInventoryTransferAsync(request, preFetchedData, asDraft: false, cancellationToken);

        var createdTransfer = JsonSerializer.Deserialize<InventoryTransfer>(responseContent);

        _logger.LogInformation("Inventory transfer created successfully. DocEntry: {DocEntry}, DocNum: {DocNum}",
            createdTransfer?.DocEntry, createdTransfer?.DocNum);

        // Published here, at the one method every transfer goes through, rather than from the callers:
        // desktop integration, market breakages, the posting job, the pending-transfer poster and
        // request conversion all create transfers, and publishing from any one of them would have
        // described a fifth of the stock that moves.
        //
        // After the success branch only. A transfer SAP refused moved nothing, and the throws in
        // SendInventoryTransferAsync have already left by then.
        if (createdTransfer != null && _webhookEventPublisher != null)
        {
            await _webhookEventPublisher.PublishAsync(
                WebhookEventTypes.StockTransfer,
                new
                {
                    docEntry = createdTransfer.DocEntry,
                    docNum = createdTransfer.DocNum,
                    docDate = createdTransfer.DocDate,
                    fromWarehouse = createdTransfer.FromWarehouse,
                    toWarehouse = createdTransfer.ToWarehouse,
                    lineCount = createdTransfer.StockTransferLines?.Count ?? 0,
                    comments = createdTransfer.Comments
                });
        }

        return createdTransfer ?? throw new Exception("Failed to deserialize created inventory transfer");
    }

    /// <summary>
    /// Saves the inventory transfer <paramref name="request"/> describes as a SAP draft instead of
    /// posting it: the same lines, batch and serial picks and header as
    /// <see cref="CreateInventoryTransferAsync(CreateInventoryTransferRequest, CancellationToken)"/>
    /// would post, but no stock moves.
    /// </summary>
    /// <remarks>
    /// The way a conversion hands a transfer to SAP's own approval procedure. SAP runs its templates
    /// only in the B1 client, and only when a document is added there, so this draft waits for someone
    /// to open it in the client and add it; SAP then holds it for its approver, as it would a transfer
    /// keyed there. Nothing is published to webhooks: no stock has moved.
    /// </remarks>
    public async Task<SAPStockTransferDraft> CreateStockTransferDraftAsync(
        CreateInventoryTransferRequest request,
        CancellationToken cancellationToken = default)
    {
        var responseContent = await SendInventoryTransferAsync(request, null, asDraft: true, cancellationToken);

        var draft = JsonSerializer.Deserialize<SAPStockTransferDraft>(responseContent)
            ?? throw new Exception("SAP saved the transfer draft but its answer could not be read");

        _logger.LogInformation("Inventory transfer saved as SAP draft. DocEntry: {DocEntry}, DocNum: {DocNum}",
            draft.DocEntry, draft.DocNum);

        return draft;
    }

    /// <summary>
    /// Builds the SAP payload for an inventory transfer — allocating batches and serials to every line
    /// that needs them — and posts it to <c>StockTransfers</c>, or to <c>StockTransferDrafts</c> when
    /// <paramref name="asDraft"/>. Answers SAP's response body; throws with SAP's own sentence on a refusal.
    /// </summary>
    private async Task<string> SendInventoryTransferAsync(
        CreateInventoryTransferRequest request,
        TransferPreFetchedData? preFetchedData,
        bool asDraft,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        // Validate the request
        ValidateInventoryTransferRequest(request);

        // Load the transfer-specific management flags in bulk. A request per item was fast only
        // when viewed in isolation: it occupied the shared SAP request slots and made posting time
        // grow sharply once a transfer contained more lines than the concurrency limit.
        // Lines that arrive with their own selection are read too: that selection still has to add
        // up to the line quantity, and SAP reports a shortfall only as the opaque "Cannot add row
        // without complete selection of batch/serial numbers" (-4014).
        var uniqueItemCodes = request.Lines!
            .Select(l => UomQuantityValidation.NormalizeItemCode(l.ItemCode))
            .Where(code => !string.IsNullOrEmpty(code))
            .Select(code => code!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var itemMetadataCache = await GetInventoryTransferItemMetadataAsync(
            uniqueItemCodes,
            cancellationToken);

        // Pre-fetch batch numbers in parallel for all batch-managed items
        var batchCache = new Dictionary<string, List<BatchNumber>>(StringComparer.OrdinalIgnoreCase);
        var batchManagedItems = itemMetadataCache
            .Where(kvp => kvp.Value?.ManageBatchNumbers == "tYES")
            .Select(kvp => kvp.Key)
            .ToList();

        if (batchManagedItems.Count > 0)
        {
            // Lines that arrive with their own batch selection are read too. SAP measures that
            // selection against the source warehouse exactly as it measures an auto-allocated one,
            // so it needs the same quantities — see the availability check on the line below.
            var batchItemsByWarehouse = request.Lines!
                .Where(l => !string.IsNullOrEmpty(l.ItemCode) &&
                    l.SerialNumbers is not { Count: > 0 }
                    && batchManagedItems.Contains(
                        UomQuantityValidation.NormalizeItemCode(l.ItemCode)!,
                        StringComparer.OrdinalIgnoreCase))
                .GroupBy(
                    l => l.FromWarehouseCode ?? request.FromWarehouse ?? "01",
                    StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(l => l.ItemCode!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    StringComparer.OrdinalIgnoreCase);

            // Try to populate from pre-fetched validation data first, item by item: validation
            // scopes its read to the items that needed it, so an item it did not read is not an
            // item with no batches, and reusing the list for one would post it as empty.
            var warehousesNeedingFetch = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (warehouse, itemCodes) in batchItemsByWarehouse)
            {
                var unread = new List<string>();
                foreach (var itemCode in itemCodes)
                {
                    if (preFetchedData is not null &&
                        preFetchedData.CoversBatchesFor(warehouse, itemCode))
                    {
                        batchCache[BuildTransferAllocationKey(itemCode, warehouse)] =
                            preFetchedData.WarehouseBatches[warehouse]!
                                .Where(b => string.Equals(b.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase))
                                .ToList();
                    }
                    else
                    {
                        unread.Add(itemCode);
                    }
                }

                if (unread.Count > 0)
                {
                    warehousesNeedingFetch[warehouse] = unread;
                }
            }

            if (warehousesNeedingFetch.Count > 0)
            {
                _logger.LogInformation(
                    "Bulk-fetching batches for {ItemCount} batch-managed transfer items across {WarehouseCount} warehouses",
                    warehousesNeedingFetch.Values.Sum(codes => codes.Count),
                    warehousesNeedingFetch.Count);
                var batchTasks = warehousesNeedingFetch.Select(async entry =>
                {
                    try
                    {
                        // Live, never a snapshot: these batches are allocated onto a transfer.
                        var batches = await GetBatchNumbersForItemsInWarehouseAsync(
                            entry.Value,
                            entry.Key,
                            allowCachedSnapshot: false,
                            cancellationToken);
                        return (Warehouse: entry.Key, ItemCodes: entry.Value, Batches: (List<BatchNumber>?)batches);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Deliberately not an empty list. Caching one reads as "this warehouse holds
                        // no batches", which turns a failed read into a stock shortage; leaving the
                        // key unset sends the line to the per-line reader, which says what failed.
                        _logger.LogWarning(
                            ex,
                            "Failed to bulk-fetch transfer batches in {Warehouse}",
                            entry.Key);
                        return (Warehouse: entry.Key, ItemCodes: entry.Value, Batches: (List<BatchNumber>?)null);
                    }
                });
                var batchResults = await Task.WhenAll(batchTasks);
                foreach (var result in batchResults)
                {
                    if (result.Batches is null)
                    {
                        continue;
                    }

                    foreach (var itemCode in result.ItemCodes)
                    {
                        batchCache[BuildTransferAllocationKey(itemCode, result.Warehouse)] = result.Batches
                            .Where(b => string.Equals(b.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                    }
                }
            }
            else
            {
                _logger.LogInformation(
                    "All {Count} batch-managed transfer items resolved from validation cache",
                    batchItemsByWarehouse.Values.Sum(codes => codes.Count));
            }
        }

        // Pre-fetch serial numbers once per warehouse rather than once per item.
        var serialCache = new Dictionary<string, List<SerialNumber>>(StringComparer.OrdinalIgnoreCase);
        var serialManagedItems = itemMetadataCache
            .Where(kvp => kvp.Value?.ManageSerialNumbers == "tYES")
            .Select(kvp => kvp.Key)
            .ToList();

        if (serialManagedItems.Count > 0)
        {
            var serialItemsByWarehouse = request.Lines!
                .Where(l => !string.IsNullOrEmpty(l.ItemCode) &&
                    l.BatchNumbers is not { Count: > 0 } &&
                    l.SerialNumbers is not { Count: > 0 }
                    && serialManagedItems.Contains(
                        UomQuantityValidation.NormalizeItemCode(l.ItemCode)!,
                        StringComparer.OrdinalIgnoreCase))
                .GroupBy(
                    l => l.FromWarehouseCode ?? request.FromWarehouse ?? "01",
                    StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(l => l.ItemCode!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    StringComparer.OrdinalIgnoreCase);

            _logger.LogInformation(
                "Bulk-fetching serials for {ItemCount} serial-managed transfer items across {WarehouseCount} warehouses",
                serialItemsByWarehouse.Values.Sum(codes => codes.Count),
                serialItemsByWarehouse.Count);
            var serialTasks = serialItemsByWarehouse.Select(async entry =>
            {
                try
                    {
                        var serials = await GetInventoryTransferSerialNumbersAsync(
                            entry.Value,
                            entry.Key,
                            cancellationToken);
                        return (Warehouse: entry.Key, ItemCodes: entry.Value, Serials: serials);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to bulk-fetch transfer serials in {Warehouse}",
                        entry.Key);
                    return (Warehouse: entry.Key, ItemCodes: entry.Value, Serials: new List<SerialNumber>());
                }
            });
            var serialResults = await Task.WhenAll(serialTasks);
            foreach (var result in serialResults)
            {
                foreach (var itemCode in result.ItemCodes)
                {
                    serialCache[BuildTransferAllocationKey(itemCode, result.Warehouse)] = result.Serials
                        .Where(s => string.Equals(s.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
            }
        }

        // Build the SAP payload
        var lines = new List<object>();

        // SAP validates the batch/serial selection of the whole document, so two lines for the
        // same item cannot each be handed the full batch quantity. These ledgers record what the
        // earlier lines already claimed.
        var claimedBatchQuantities = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var claimedSerialNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < request.Lines!.Count; i++)
        {
            var line = request.Lines[i];

            // CRITICAL: Double-check quantity is positive
            if (line.Quantity <= 0)
            {
                throw new ArgumentException($"Line {i + 1}: Quantity must be greater than zero. Current value: {line.Quantity}");
            }

            var fromWarehouse = line.FromWarehouseCode ?? request.FromWarehouse ?? "01";
            var normalizedItemCode = UomQuantityValidation.NormalizeItemCode(line.ItemCode) ?? line.ItemCode!;
            var allocationCacheKey = BuildTransferAllocationKey(line.ItemCode, fromWarehouse);

            var linePayload = new Dictionary<string, object>
            {
                ["ItemCode"] = line.ItemCode!,
                ["Quantity"] = line.Quantity,
                ["FromWarehouseCode"] = fromWarehouse,
                ["WarehouseCode"] = line.ToWarehouseCode ?? request.ToWarehouse!
            };

            // The bulk read seeds an entry for every requested item and leaves it null when SAP
            // did not return that item. Treating the null as "not batch-managed" is what let an
            // unallocated row reach SAP, so an unresolved entry is read directly instead.
            if (!itemMetadataCache.TryGetValue(normalizedItemCode, out var item) || item is null)
            {
                try
                {
                    item = await GetItemByCodeAsync(line.ItemCode!, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to read management flags for transfer item {ItemCode}", line.ItemCode);
                    item = null;
                }

                itemMetadataCache[normalizedItemCode] = item;
            }

            var managesBatches = item?.ManageBatchNumbers == "tYES";
            var managesSerials = item?.ManageSerialNumbers == "tYES";

            // A draft names the unit; a posted transfer never has. Posted with no unit, a line counts
            // in the item's inventory unit, but the same lines saved as a draft (a request on the test
            // company, 2026-11-12) were refused: "Cannot add or update document; specify a UoM code"
            // (1470000315). Naming the inventory unit keeps the draft meaning what posting it would
            // have. The manual group (-1) has no unit to name.
            if (asDraft && item is { InventoryUoMEntry: > 0, UoMGroupEntry: not -1 })
            {
                linePayload["UoMEntry"] = item.InventoryUoMEntry.Value;
            }

            // Add batch numbers if specified
            if (line.BatchNumbers != null && line.BatchNumbers.Count > 0)
            {
                var batchNumbers = new List<object>(line.BatchNumbers.Count);

                // Blank batch numbers, non-positive quantities, and a selection that does not add
                // up to the line — the last being the most common source of SAP's "Cannot add row
                // without complete selection of batch/serial numbers" (-4014). One rule, shared with
                // the invoice and credit note paths, so a transfer and an invoice cannot come to
                // different conclusions about the same selection.
                var selectionProblems = UomQuantityValidation.DescribeLineSelectionProblems(
                    i,
                    line.ItemCode,
                    line.Quantity,
                    line.BatchNumbers.Select(batchRequest => (batchRequest.BatchNumber, batchRequest.Quantity)),
                    serialNumbers: null).ToList();

                if (selectionProblems.Count > 0)
                {
                    throw new ArgumentException(string.Join("; ", selectionProblems));
                }

                // Totalled per batch, because one line may name the same batch on more than one
                // row and SAP counts the rows together.
                var selectedByBatch = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

                foreach (var batchRequest in line.BatchNumbers)
                {
                    batchNumbers.Add(new
                    {
                        BatchNumber = batchRequest.BatchNumber,
                        Quantity = batchRequest.Quantity
                    });
                    selectedByBatch[batchRequest.BatchNumber!] =
                        (selectedByBatch.TryGetValue(batchRequest.BatchNumber!, out var running) ? running : 0m)
                        + batchRequest.Quantity;
                }

                // A selection the caller made is measured against the warehouse, not only against
                // its own arithmetic. Until this ran, the last check before SAP was that the batch
                // quantities added up to the line, so a selection made minutes or days earlier — a
                // desktop transfer queued while SAP was down, a transfer held for approval — posted
                // straight into SAP's "Insufficient quantity for item ... with batch ... in
                // warehouse", naming a batch the source warehouse no longer held.
                if (managesBatches)
                {
                    if (!batchCache.TryGetValue(allocationCacheKey, out var selectableBatches))
                    {
                        selectableBatches = await ReadTransferBatchesAsync(line, i, fromWarehouse, cancellationToken);
                        batchCache[allocationCacheKey] = selectableBatches;
                    }

                    var availableByBatch = SumBatchQuantities(selectableBatches);
                    foreach (var (batchNumber, selected) in selectedByBatch)
                    {
                        // The claim ledger is what carries this across the document: two lines
                        // naming the same batch are measured against one pool rather than against
                        // the batch twice, which is how SAP counts them.
                        var availableForBatch =
                            (availableByBatch.TryGetValue(batchNumber, out var inWarehouse) ? inWarehouse : 0m)
                            - ClaimedBatchQuantity(claimedBatchQuantities, allocationCacheKey, batchNumber);

                        if (selected - availableForBatch > AllocationQuantityTolerance)
                        {
                            throw new ArgumentException(
                                $"Line {i + 1}: batch '{batchNumber}' of item {line.ItemCode} has " +
                                $"{(availableForBatch > 0 ? availableForBatch : 0)} left in warehouse {fromWarehouse}, " +
                                $"so the {selected} selected cannot be transferred. " +
                                $"Re-pick the batches against current stock.");
                        }
                    }
                }

                foreach (var (batchNumber, selected) in selectedByBatch)
                {
                    ClaimBatchQuantity(claimedBatchQuantities, allocationCacheKey, batchNumber, selected);
                }

                linePayload["BatchNumbers"] = batchNumbers;
            }
            // Add serial numbers if specified
            else if (line.SerialNumbers != null && line.SerialNumbers.Count > 0)
            {
                RequireWholeSerialQuantity(line, i);

                var serialNumbers = new List<object>(line.SerialNumbers.Count);
                foreach (var serialRequest in line.SerialNumbers)
                {
                    if (string.IsNullOrWhiteSpace(serialRequest.InternalSerialNumber))
                    {
                        throw new ArgumentException($"Line {i + 1}: Serial number is required");
                    }

                    if (!claimedSerialNumbers.Add($"{allocationCacheKey}|{serialRequest.InternalSerialNumber}"))
                    {
                        throw new ArgumentException(
                            $"Line {i + 1}: serial number '{serialRequest.InternalSerialNumber}' for item {line.ItemCode} " +
                            $"is already allocated to another line of this transfer.");
                    }

                    var serialEntry = new Dictionary<string, object>
                    {
                        ["InternalSerialNumber"] = serialRequest.InternalSerialNumber!,
                        ["Quantity"] = 1
                    };
                    if (serialRequest.SystemSerialNumber.HasValue)
                    {
                        serialEntry["SystemSerialNumber"] = serialRequest.SystemSerialNumber.Value;
                    }
                    serialNumbers.Add(serialEntry);
                }

                // SAP counts one unit per serial number, so anything short of the line quantity is
                // an incomplete selection.
                if (serialNumbers.Count != (int)line.Quantity)
                {
                    throw new ArgumentException(
                        $"Line {i + 1}: the serial selection for item {line.ItemCode} covers {serialNumbers.Count} of {line.Quantity} units. " +
                        $"SAP requires one serial number per unit transferred.");
                }

                linePayload["SerialNumbers"] = serialNumbers;
            }
            else if (managesBatches)
            {
                _logger.LogInformation("Auto-allocating batch numbers for batch-managed item {ItemCode} in warehouse {Warehouse}",
                    line.ItemCode, fromWarehouse);

                // Use pre-fetched batches or fetch if not in cache
                if (!batchCache.TryGetValue(allocationCacheKey, out var batches))
                {
                    batches = await ReadTransferBatchesAsync(line, i, fromWarehouse, cancellationToken);
                }

                if (batches.Count == 0)
                {
                    throw new ArgumentException(
                        $"No batches found for batch-managed item {line.ItemCode} in warehouse {fromWarehouse}. " +
                        $"Batch-managed items require batch allocation for transfers.");
                }

                var batchAllocations = new List<object>();
                var remainingQuantity = line.Quantity;

                foreach (var batch in batches.OrderBy(b => b.BatchNum, StringComparer.OrdinalIgnoreCase))
                {
                    if (remainingQuantity <= 0) break;
                    if (string.IsNullOrWhiteSpace(batch.BatchNum)) continue;

                    var available = batch.Quantity - ClaimedBatchQuantity(
                        claimedBatchQuantities,
                        allocationCacheKey,
                        batch.BatchNum!);
                    if (available <= 0) continue;

                    var allocateQty = Math.Min(remainingQuantity, available);
                    batchAllocations.Add(new
                    {
                        BatchNumber = batch.BatchNum,
                        Quantity = allocateQty
                    });
                    ClaimBatchQuantity(claimedBatchQuantities, allocationCacheKey, batch.BatchNum!, allocateQty);
                    remainingQuantity -= allocateQty;
                    _logger.LogDebug("Auto-allocated {Qty} from batch {BatchNum} for item {ItemCode}",
                        allocateQty, batch.BatchNum, line.ItemCode);
                }

                if (remainingQuantity > 0)
                {
                    var allocated = line.Quantity - remainingQuantity;
                    throw new ArgumentException(
                        $"Insufficient batch quantity for item {line.ItemCode} in warehouse {fromWarehouse}. " +
                        $"Requested: {line.Quantity}, Available in batches: {allocated}. " +
                        $"Please reduce the transfer quantity or replenish stock.");
                }

                linePayload["BatchNumbers"] = batchAllocations;
                _logger.LogInformation("Auto-allocated {Count} batches for item {ItemCode}, total: {Total}",
                    batchAllocations.Count, line.ItemCode, line.Quantity);
            }
            else if (managesSerials)
            {
                _logger.LogInformation("Auto-allocating serial numbers for serial-managed item {ItemCode} in warehouse {Warehouse}",
                    line.ItemCode, fromWarehouse);

                RequireWholeSerialQuantity(line, i);

                // Use pre-fetched serials or fetch if not in cache
                if (!serialCache.TryGetValue(allocationCacheKey, out var serials))
                {
                    serials = await ReadTransferSerialsAsync(line, i, fromWarehouse, cancellationToken);
                }

                if (serials.Count == 0)
                {
                    throw new ArgumentException(
                        $"No serial numbers found for serial-managed item {line.ItemCode} in warehouse {fromWarehouse}. " +
                        $"Serial-managed items require serial number allocation for transfers.");
                }

                var serialAllocations = new List<object>();
                var remainingUnits = (int)line.Quantity;

                foreach (var serial in serials.OrderBy(s => s.DistNumber, StringComparer.OrdinalIgnoreCase))
                {
                    if (remainingUnits <= 0) break;
                    if (serial.Quantity <= 0) continue;

                    var serialNumber = serial.InternalSerialNumber ?? serial.DistNumber;
                    if (string.IsNullOrWhiteSpace(serialNumber)) continue;

                    // A serial number is one physical unit: an earlier line for the same item
                    // already moved it, so it cannot be allocated twice in one document.
                    if (!claimedSerialNumbers.Add($"{allocationCacheKey}|{serialNumber}")) continue;

                    var serialEntry = new Dictionary<string, object>
                    {
                        ["InternalSerialNumber"] = serialNumber!,
                        ["Quantity"] = 1
                    };
                    if (serial.SystemNumber > 0)
                    {
                        serialEntry["SystemSerialNumber"] = serial.SystemNumber;
                    }
                    serialAllocations.Add(serialEntry);
                    remainingUnits--;
                    _logger.LogDebug("Auto-allocated serial {SerialNum} for item {ItemCode}",
                        serial.DistNumber, line.ItemCode);
                }

                if (remainingUnits > 0)
                {
                    var allocated = (int)line.Quantity - remainingUnits;
                    throw new ArgumentException(
                        $"Insufficient serial numbers for item {line.ItemCode} in warehouse {fromWarehouse}. " +
                        $"Requested: {(int)line.Quantity}, Available: {allocated}. " +
                        $"Serial-managed items require complete serial number selection.");
                }

                linePayload["SerialNumbers"] = serialAllocations;
                _logger.LogInformation("Auto-allocated {Count} serial numbers for item {ItemCode}",
                    serialAllocations.Count, line.ItemCode);
            }
            else if (item is null)
            {
                // Management flags could not be read at all. Posting is still the better outcome
                // for the ordinary item this almost always is, and SAP remains the authority.
                _logger.LogWarning(
                    "Posting transfer line {Line} for item {ItemCode} without batch/serial allocation: management flags unavailable",
                    i + 1, line.ItemCode);
            }

            lines.Add(linePayload);
        }

        // Parsed and re-emitted rather than forwarded as sent. SAP accepts only ISO here and answers
        // anything else with "Invalid date format in property 'DocDate' of 'StockTransfer'", while
        // callers legitimately send other separators — the handset sent yyyy/MM/dd for years. The
        // invoice path has always resolved its dates this way; transfers were the path that did not.
        var docDate = FormatSapDocumentDate(
            ResolveSapDocumentDate(request.DocDate, nameof(request.DocDate), GetCurrentSapBusinessDate()));

        var payload = new Dictionary<string, object>
        {
            ["DocDate"] = docDate,
            ["FromWarehouse"] = request.FromWarehouse ?? "01",
            ["ToWarehouse"] = request.ToWarehouse!,
            ["StockTransferLines"] = lines
        };

        if (!string.IsNullOrWhiteSpace(request.DueDate))
        {
            payload["DueDate"] = FormatSapDocumentDate(
                ResolveSapDocumentDate(request.DueDate, nameof(request.DueDate), GetCurrentSapBusinessDate()));
        }

        if (!string.IsNullOrWhiteSpace(request.Comments))
        {
            payload["Comments"] = request.Comments;
        }

        if (!string.IsNullOrWhiteSpace(request.OrderNumber))
        {
            payload["U_OrderNumber"] = request.OrderNumber;
        }

        if (!string.IsNullOrWhiteSpace(request.FinalDestinationWarehouse))
        {
            payload["U_ToWhs"] = request.FinalDestinationWarehouse;
        }

        if (!string.IsNullOrWhiteSpace(request.VehiclePlate))
        {
            payload["VehiclePlate"] = request.VehiclePlate;
        }

        // A transfer draft is told which document it will become: the drafts set holds every kind.
        if (asDraft)
        {
            payload["DocObjectCode"] = SapObjectTypes.StockTransfer;
        }

        var entitySet = asDraft ? "StockTransferDrafts" : "StockTransfers";
        var what = asDraft ? "inventory transfer draft" : "inventory transfer";

        var jsonPayload = JsonSerializer.Serialize(payload);
        _logger.LogInformation("Creating {What} with payload (truncated): {Payload}",
            what, jsonPayload.Length > 2000 ? jsonPayload[..2000] + "..." : jsonPayload);

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, entitySet)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            httpRequest = new HttpRequestMessage(HttpMethod.Post, entitySet)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Failed to create {What}: {StatusCode} - {Error}",
                what, response.StatusCode, responseContent);

            // SAP's own sentence rather than the envelope around it. The raw response is on the
            // log line above; what reaches a person — a queue entry's error, a held transfer's,
            // the red box on the page — is the part they can act on.
            var sapMessage = ExtractSAPErrorMessage(responseContent) ?? responseContent;

            // SAP names neither the row nor the item in -4014, so the message says what has to be
            // true of the document instead of repeating the raw error on its own.
            if (responseContent.Contains("-4014", StringComparison.Ordinal) ||
                responseContent.Contains("complete selection of batch", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "SAP rejected the transfer because a row has an incomplete batch/serial selection. " +
                    "Every unit on a batch-managed line must be allocated to batches, and a serial-managed " +
                    $"line needs one serial number per unit: {sapMessage}");
            }

            // Check for SAP stock-related errors
            if (responseContent.Contains("insufficient", StringComparison.OrdinalIgnoreCase) ||
                responseContent.Contains("negative", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "SAP refused this transfer: there is not enough stock in the source warehouse for "
                    + "what the document moves. Re-check the quantities and batches against current "
                    + $"stock — a retry on its own cannot clear it. SAP said: {sapMessage}");
            }

            throw new Exception($"Failed to create {what}: {response.StatusCode} - {sapMessage}");
        }

        return responseContent;
    }

    /// <summary>
    /// Batch and serial allocations are cached per item and source warehouse. Item codes are
    /// normalised so a line that carries stray whitespace still hits the pre-fetched entry.
    /// </summary>
    private static string BuildTransferAllocationKey(string? itemCode, string warehouseCode) =>
        $"{UomQuantityValidation.NormalizeItemCode(itemCode)}|{warehouseCode.Trim()}";

    /// <summary>
    /// Rounding slack for comparing an allocated quantity against a line quantity. SAP keeps
    /// inventory quantities to six decimals.
    /// </summary>
    private const decimal AllocationQuantityTolerance = UomQuantityValidation.AllocationQuantityTolerance;

    private static decimal ClaimedBatchQuantity(
        Dictionary<string, decimal> claimed,
        string allocationCacheKey,
        string batchNumber) =>
        claimed.TryGetValue($"{allocationCacheKey}|{batchNumber}", out var quantity) ? quantity : 0m;

    /// <summary>
    /// Warehouse quantity per batch number. Summed rather than indexed, because one batch can
    /// arrive on more than one row of a read that spans pages.
    /// </summary>
    private static Dictionary<string, decimal> SumBatchQuantities(IEnumerable<BatchNumber> batches)
    {
        var quantities = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in batches)
        {
            if (string.IsNullOrWhiteSpace(batch.BatchNum))
            {
                continue;
            }

            quantities[batch.BatchNum!] =
                (quantities.TryGetValue(batch.BatchNum!, out var running) ? running : 0m) + batch.Quantity;
        }

        return quantities;
    }

    private static void ClaimBatchQuantity(
        Dictionary<string, decimal> claimed,
        string allocationCacheKey,
        string batchNumber,
        decimal quantity)
    {
        var key = $"{allocationCacheKey}|{batchNumber}";
        claimed[key] = (claimed.TryGetValue(key, out var existing) ? existing : 0m) + quantity;
    }

    /// <summary>
    /// A serial number stands for one physical unit, so a fractional line quantity can never be
    /// covered completely and SAP would reject the document with -4014.
    /// </summary>
    private static void RequireWholeSerialQuantity(CreateInventoryTransferLineRequest line, int lineIndex)
    {
        if (line.Quantity != Math.Truncate(line.Quantity))
        {
            throw new ArgumentException(
                $"Line {lineIndex + 1}: item {line.ItemCode} is serial-managed, so its quantity must be a whole " +
                $"number of units. Current value: {line.Quantity}");
        }
    }

    /// <summary>
    /// Reads the batches for a single transfer line. A failure here cannot be swallowed: posting
    /// the line unallocated only moves the failure to SAP, where it surfaces as -4014.
    /// </summary>
    private async Task<List<BatchNumber>> ReadTransferBatchesAsync(
        CreateInventoryTransferLineRequest line,
        int lineIndex,
        string fromWarehouse,
        CancellationToken cancellationToken)
    {
        try
        {
            return await GetBatchNumbersForItemInWarehouseAsync(line.ItemCode!, fromWarehouse, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Line {lineIndex + 1}: could not read the batches of batch-managed item {line.ItemCode} in " +
                $"warehouse {fromWarehouse}, so the line cannot be allocated.", ex);
        }
    }

    /// <summary>
    /// Reads the serial numbers for a single transfer line, for the same reason as
    /// <see cref="ReadTransferBatchesAsync"/>.
    /// </summary>
    private async Task<List<SerialNumber>> ReadTransferSerialsAsync(
        CreateInventoryTransferLineRequest line,
        int lineIndex,
        string fromWarehouse,
        CancellationToken cancellationToken)
    {
        try
        {
            return await GetSerialNumbersForItemInWarehouseAsync(line.ItemCode!, fromWarehouse, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Line {lineIndex + 1}: could not read the serial numbers of serial-managed item {line.ItemCode} in " +
                $"warehouse {fromWarehouse}, so the line cannot be allocated.", ex);
        }
    }

    private void ValidateInventoryTransferRequest(CreateInventoryTransferRequest request)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(request.ToWarehouse))
        {
            errors.Add("Destination warehouse (ToWarehouse) is required");
        }

        if (request.Lines == null || request.Lines.Count == 0)
        {
            errors.Add("At least one transfer line is required");
        }
        else
        {
            for (int i = 0; i < request.Lines.Count; i++)
            {
                var line = request.Lines[i];
                if (string.IsNullOrWhiteSpace(line.ItemCode))
                {
                    errors.Add($"Line {i + 1}: Item code is required");
                }
                if (line.Quantity <= 0)
                {
                    errors.Add($"Line {i + 1}: Quantity must be greater than zero");
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join("; ", errors));
        }
    }

    private static void ValidatePurchaseInvoiceRequest(CreatePurchaseInvoiceRequest request)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(request.CardCode))
            errors.Add("Supplier code (CardCode) is required");

        if (request.Lines == null || request.Lines.Count == 0)
            errors.Add("At least one line item is required");

        if (request.Lines != null)
        {
            for (int index = 0; index < request.Lines.Count; index++)
            {
                var line = request.Lines[index];
                if (string.IsNullOrWhiteSpace(line.ItemCode))
                    errors.Add($"Line {index + 1}: Item code is required");
                if (line.Quantity <= 0)
                    errors.Add($"Line {index + 1}: Quantity must be greater than zero");
                if (line.UnitPrice <= 0)
                    errors.Add($"Line {index + 1}: Unit price must be greater than zero");
            }
        }

        if (errors.Count > 0)
            throw new ArgumentException(string.Join("; ", errors));
    }

    #region Inventory Transfer Request Operations

    /// <summary>
    /// Creates a new inventory transfer request in SAP Business One.
    /// Transfer requests are draft documents that require approval before becoming actual transfers.
    /// </summary>
    public async Task<InventoryTransferRequest> CreateInventoryTransferRequestAsync(
        CreateTransferRequestDto request,
        CancellationToken cancellationToken = default)
    {
        await BeforeSendAsync(EnsureAuthenticatedAsync(cancellationToken));
        var currentSession = _sessionId;

        // Validate the request
        ValidateTransferRequestDto(request);

        // Build the SAP payload
        var lines = new List<object>();
        for (int i = 0; i < request.Lines!.Count; i++)
        {
            var line = request.Lines[i];

            // CRITICAL: Double-check quantity is positive
            if (line.Quantity <= 0)
            {
                throw new ArgumentException($"Line {i + 1}: Quantity must be greater than zero. Current value: {line.Quantity}");
            }

            var linePayload = new Dictionary<string, object>
            {
                ["ItemCode"] = line.ItemCode!,
                ["Quantity"] = line.Quantity,
                ["FromWarehouseCode"] = line.FromWarehouseCode ?? request.FromWarehouse ?? "01",
                ["WarehouseCode"] = line.ToWarehouseCode ?? request.ToWarehouse!
            };

            lines.Add(linePayload);
        }

        // Parsed and re-emitted rather than forwarded as sent. SAP accepts only ISO here and answers
        // anything else with "Invalid date format in property 'DocDate' of 'StockTransfer'", while
        // callers legitimately send other separators — the handset sent yyyy/MM/dd for years. The
        // invoice path has always resolved its dates this way; transfers were the path that did not.
        var docDate = FormatSapDocumentDate(
            ResolveSapDocumentDate(request.DocDate, nameof(request.DocDate), GetCurrentSapBusinessDate()));

        var payload = new Dictionary<string, object>
        {
            ["DocDate"] = docDate,
            ["FromWarehouse"] = request.FromWarehouse ?? "01",
            ["ToWarehouse"] = request.ToWarehouse!,
            ["StockTransferLines"] = lines
        };

        if (!string.IsNullOrWhiteSpace(request.DueDate))
        {
            payload["DueDate"] = FormatSapDocumentDate(
                ResolveSapDocumentDate(request.DueDate, nameof(request.DueDate), GetCurrentSapBusinessDate()));
        }

        // Comments carry the requester too (SAP doesn't have dedicated requester fields)
        if (TransferRequestComments.Build(request.RequesterName, request.RequesterEmail, request.Comments) is { } comments)
        {
            payload["Comments"] = comments;
        }

        var jsonPayload = JsonSerializer.Serialize(payload);
        _logger.LogDebug("Creating inventory transfer request with payload: {Payload}", jsonPayload);

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "InventoryTransferRequests")
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Failed to create inventory transfer request. Status: {StatusCode}, Response: {Response}",
                response.StatusCode, responseContent);

            // SAP's own error envelope means SAP answered, and the answer was no: nothing was
            // created. Without it (a 502 from the balancer, an HTML page) the post may have
            // committed, so it stays a bare Exception — see SapFailureClassifier.DefinitelyNotCommitted.
            var sapError = ExtractSAPErrorMessage(responseContent);
            // Unless what SAP said is that its database was out of reach: an outage in SAP's envelope,
            // which leaves the document unknown rather than refused.
            ThrowIfSapBackendUnreachable("create the inventory transfer request", response.StatusCode, sapError);
            throw sapError is not null
                ? new SapRequestRejectedException("create the inventory transfer request", response.StatusCode, sapError)
                : new Exception($"Failed to create inventory transfer request: {response.StatusCode} - {responseContent}");
        }

        var createdRequest = JsonSerializer.Deserialize<InventoryTransferRequest>(responseContent);

        _logger.LogInformation("Inventory transfer request created successfully. DocEntry: {DocEntry}, DocNum: {DocNum}",
            createdRequest?.DocEntry, createdRequest?.DocNum);

        return createdRequest ?? throw new Exception("Failed to deserialize created inventory transfer request");
    }

    /// <summary>
    /// Gets an inventory transfer request by document entry
    /// </summary>
    public async Task<InventoryTransferRequest?> GetInventoryTransferRequestByDocEntryAsync(
        int docEntry,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"InventoryTransferRequests({docEntry})?{InventoryTransferRequestSelect}";
        var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<InventoryTransferRequest>(content);
    }

    /// <summary>
    /// The transfer requests a warehouse has raised: every one dated on or after
    /// <paramref name="fromDate"/>, and every older one still open. Newest first, with lines.
    /// </summary>
    /// <remarks>
    /// This sent no <c>Prefer: odata.maxpagesize</c>, so SAP answered with its default 20 rows: a shop
    /// saw only its latest 20 requests, and an older one still waiting for stock dropped off the list.
    /// Open requests are kept whatever their age for that reason.
    /// </remarks>
    public async Task<List<InventoryTransferRequest>> GetInventoryTransferRequestsByWarehouseAsync(
        string warehouseCode,
        DateTime fromDate,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        return await ReadDocumentPagesAsync<InventoryTransferRequest>(
            "InventoryTransferRequests",
            $"ToWarehouse eq '{SanitizeODataValue(warehouseCode)}' and (DocDate ge '{fromDate:yyyy-MM-dd}' or DocumentStatus eq 'bost_Open')",
            InventoryTransferRequestSelect,
            $"get transfer requests for warehouse {warehouseCode} from {fromDate:yyyy-MM-dd} or still open",
            cancellationToken,
            NoDocumentListCeiling);
    }

    /// <summary>
    /// Gets inventory transfer requests with pagination, newest first, optionally narrowed to a
    /// document status and to the warehouse named at either end of the header.
    /// </summary>
    public async Task<List<InventoryTransferRequest>> GetPagedInventoryTransferRequestsAsync(
        int page,
        int pageSize,
        string? documentStatus = null,
        string? fromWarehouse = null,
        string? toWarehouse = null,
        bool includeLines = true,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var skip = (page - 1) * pageSize;
        var conditions = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(documentStatus))
            conditions.Add($"DocumentStatus eq '{SanitizeODataValue(documentStatus)}'");
        if (!string.IsNullOrWhiteSpace(fromWarehouse))
            conditions.Add($"FromWarehouse eq '{SanitizeODataValue(fromWarehouse.Trim())}'");
        if (!string.IsNullOrWhiteSpace(toWarehouse))
            conditions.Add($"ToWarehouse eq '{SanitizeODataValue(toWarehouse.Trim())}'");

        var filter = conditions.Count == 0
            ? string.Empty
            : $"$filter={Uri.EscapeDataString(string.Join(" and ", conditions))}&";
        var select = includeLines ? InventoryTransferRequestSelect : InventoryTransferRequestHeaderSelect;
        var url = $"InventoryTransferRequests?{filter}{select}&$orderby=DocEntry desc&$skip={skip}&$top={pageSize}";

        var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        response.EnsureSuccessStatusCode();

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var sapResponse = JsonSerializer.Deserialize<SAPResponse<InventoryTransferRequest>>(content);

        return sapResponse?.Value ?? new List<InventoryTransferRequest>();
    }

    private void ValidateTransferRequestDto(CreateTransferRequestDto request)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(request.ToWarehouse))
        {
            errors.Add("Destination warehouse (ToWarehouse) is required");
        }

        if (request.Lines == null || request.Lines.Count == 0)
        {
            errors.Add("At least one transfer line is required");
        }
        else
        {
            for (int i = 0; i < request.Lines.Count; i++)
            {
                var line = request.Lines[i];
                if (string.IsNullOrWhiteSpace(line.ItemCode))
                {
                    errors.Add($"Line {i + 1}: Item code is required");
                }
                if (line.Quantity <= 0)
                {
                    errors.Add($"Line {i + 1}: Quantity must be greater than zero");
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join("; ", errors));
        }
    }

    /// <summary>
    /// Converts an inventory transfer request to an actual inventory transfer.
    /// This fetches the request details and creates a new transfer with the same line items.
    /// Batch and serial allocation is left to <see cref="CreateInventoryTransferAsync(CreateInventoryTransferRequest, CancellationToken)"/>.
    /// </summary>
    public async Task<InventoryTransfer> ConvertTransferRequestToTransferAsync(
        int requestDocEntry,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        _logger.LogInformation("Converting transfer request {DocEntry} to inventory transfer", requestDocEntry);

        // First, get the transfer request details
        var transferRequest = await GetInventoryTransferRequestByDocEntryAsync(requestDocEntry, cancellationToken);
        if (transferRequest == null)
        {
            throw new ArgumentException($"Transfer request with DocEntry {requestDocEntry} not found");
        }

        // Check if the request is still open
        if (transferRequest.DocumentStatus != null &&
            (transferRequest.DocumentStatus.Equals("bost_Close", StringComparison.OrdinalIgnoreCase) ||
             transferRequest.DocumentStatus.Equals("Closed", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Transfer request {requestDocEntry} is already closed and cannot be converted");
        }

        var createTransferRequest = InventoryTransferRequestConversion.ToTransfer(transferRequest);

        if (createTransferRequest.Lines!.Count == 0)
        {
            throw new InvalidOperationException("Transfer request has no line items to convert");
        }

        _logger.LogInformation("Creating inventory transfer from request {RequestDocEntry} with {LineCount} lines",
            requestDocEntry, createTransferRequest.Lines.Count);

        // Create the actual transfer
        var transfer = await CreateInventoryTransferAsync(createTransferRequest, cancellationToken);

        _logger.LogInformation("Successfully converted transfer request {RequestDocEntry} to transfer {TransferDocEntry} (DocNum: {DocNum})",
            requestDocEntry, transfer.DocEntry, transfer.DocNum);

        // Close the transfer request in SAP to prevent duplicate conversions
        try
        {
            await CloseInventoryTransferRequestAsync(requestDocEntry, cancellationToken);
            _logger.LogInformation("Transfer request {RequestDocEntry} closed successfully after conversion", requestDocEntry);
        }
        catch (Exception ex)
        {
            // Log but don't fail the conversion â€” the transfer was already created successfully
            _logger.LogWarning(ex, "Failed to close transfer request {RequestDocEntry} after conversion. " +
                "The transfer was created successfully but the request remains open.", requestDocEntry);
        }

        return transfer;
    }

    /// <summary>
    /// Closes an inventory transfer request in SAP Business One.
    /// Uses the SAP Service Layer Close action: POST InventoryTransferRequests({docEntry})/Close
    /// </summary>
    public async Task CloseInventoryTransferRequestAsync(
        int docEntry,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        _logger.LogInformation("Closing inventory transfer request {DocEntry}", docEntry);

        var url = $"InventoryTransferRequests({docEntry})/Close";
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to close transfer request {DocEntry}: {StatusCode} - {Error}",
                docEntry, response.StatusCode, errorContent);
            throw new Exception($"Failed to close transfer request {docEntry}: {response.StatusCode} - {errorContent}");
        }

        _logger.LogInformation("Inventory transfer request {DocEntry} closed successfully", docEntry);
    }

    /// <summary>
    /// Rewrites the lines of an open inventory transfer request, and optionally its warehouses, due
    /// date and comments, via PATCH InventoryTransferRequests({docEntry}).
    /// </summary>
    /// <remarks>
    /// The Service Layer treats a document's line collection as a whole on PATCH: lines are
    /// matched by LineNum and any existing line not present in the payload is deleted. That is
    /// how a line is removed, and it is also why the caller has to send every line it keeps.
    /// <para>
    /// A warehouse change is written to the header <em>and</em> to every kept line, because the
    /// Service Layer does not push a header warehouse down to the lines — and it is the line's
    /// own FromWarehouseCode/WarehouseCode that decides where the stock actually moves. Leaving
    /// the lines behind would produce a document whose header disagrees with its own rows.
    /// </para>
    /// </remarks>
    public async Task<InventoryTransferRequest> UpdateInventoryTransferRequestAsync(
        int docEntry,
        IReadOnlyList<TransferRequestLineChange> lines,
        string? fromWarehouse = null,
        string? toWarehouse = null,
        DateOnly? dueDate = null,
        string? comments = null,
        CancellationToken cancellationToken = default)
    {
        if (lines.Count == 0)
            throw new InvalidOperationException("A transfer request must keep at least one line.");
        if (lines.Any(line => line.IsNew && string.IsNullOrWhiteSpace(line.ItemCode)))
            throw new InvalidOperationException("A line added to a transfer request must name its item.");

        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var newFromWarehouse = string.IsNullOrWhiteSpace(fromWarehouse) ? null : fromWarehouse.Trim();
        var newToWarehouse = string.IsNullOrWhiteSpace(toWarehouse) ? null : toWarehouse.Trim();

        var payload = new Dictionary<string, object>
        {
            ["StockTransferLines"] = lines
                .Select(line =>
                {
                    // A line with no LineNum is one SAP adds; a kept line is matched on its LineNum.
                    var linePayload = new Dictionary<string, object> { ["Quantity"] = line.Quantity };
                    if (line.LineNum is { } lineNum) linePayload["LineNum"] = lineNum;
                    if (line.IsNew) linePayload["ItemCode"] = line.ItemCode!.Trim();

                    var lineFrom = newFromWarehouse ?? Blank(line.FromWarehouseCode);
                    var lineTo = newToWarehouse ?? Blank(line.ToWarehouseCode);
                    if (lineFrom is not null) linePayload["FromWarehouseCode"] = lineFrom;
                    if (lineTo is not null) linePayload["WarehouseCode"] = lineTo;
                    return linePayload;
                })
                .ToList()
        };

        if (newFromWarehouse is not null) payload["FromWarehouse"] = newFromWarehouse;
        if (newToWarehouse is not null) payload["ToWarehouse"] = newToWarehouse;
        if (dueDate is { } newDueDate) payload["DueDate"] = FormatSapDocumentDate(newDueDate);
        if (comments is not null) payload["Comments"] = comments;

        var jsonPayload = JsonSerializer.Serialize(payload);
        static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        _logger.LogInformation(
            "Updating inventory transfer request {DocEntry} to {LineCount} line(s), {NewLineCount} new{WarehouseChange}",
            docEntry, lines.Count, lines.Count(line => line.IsNew),
            newFromWarehouse is null && newToWarehouse is null
                ? string.Empty
                : $", reassigning to {newFromWarehouse ?? "(unchanged)"} → {newToWarehouse ?? "(unchanged)"}");

        var url = $"InventoryTransferRequests({docEntry})";

        // Without this header a PATCH merges collections: listed lines are updated and new ones
        // appended, but a line left out is kept, so a line the user removed stayed on the request.
        // Replacing the collection is what makes "the complete set" above true.
        HttpRequestMessage BuildRequest()
        {
            var message = new HttpRequestMessage(HttpMethod.Patch, url)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            message.Headers.Add("B1S-ReplaceCollectionsOnPatch", "true");
            message.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return message;
        }

        var response = await _httpClient.SendAsync(BuildRequest(), cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response = await _httpClient.SendAsync(BuildRequest(), cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to update transfer request {DocEntry}: {StatusCode} - {Error}",
                docEntry, response.StatusCode, errorContent);
            throw new Exception($"Failed to update transfer request {docEntry}: {response.StatusCode} - {errorContent}");
        }

        // PATCH answers 204 No Content, so read the document back for the caller.
        var updated = await GetInventoryTransferRequestByDocEntryAsync(docEntry, cancellationToken);
        return updated ?? throw new Exception($"Transfer request {docEntry} could not be read back after the update.");
    }

    #endregion

    /// <summary>
    /// Creates a new incoming payment in SAP Business One.
    /// CRITICAL: All amounts are validated to be non-negative.
    /// </summary>
    public async Task<IncomingPayment> CreateIncomingPaymentAsync(
        CreateIncomingPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        await BeforeSendAsync(EnsureAuthenticatedAsync(cancellationToken));
        var currentSession = _sessionId;

        // Validate the request
        ValidateIncomingPaymentRequest(request);

        var payload = new Dictionary<string, object>
        {
            ["CardCode"] = request.CardCode!,
            ["DocDate"] = request.DocDate ?? DateTime.Today.ToString("yyyy-MM-dd")
        };

        // Add payment amounts (all validated to be non-negative)
        if (request.CashSum > 0)
        {
            payload["CashSum"] = request.CashSum;
            if (!string.IsNullOrWhiteSpace(request.CashAccount))
            {
                payload["CashAccount"] = request.CashAccount;
            }
        }

        if (request.TransferSum > 0)
        {
            payload["TransferSum"] = request.TransferSum;
            if (!string.IsNullOrWhiteSpace(request.TransferReference))
            {
                payload["TransferReference"] = request.TransferReference;
            }
            if (!string.IsNullOrWhiteSpace(request.TransferDate))
            {
                payload["TransferDate"] = request.TransferDate;
            }
            if (!string.IsNullOrWhiteSpace(request.TransferAccount))
            {
                payload["TransferAccount"] = request.TransferAccount;
            }
        }

        if (request.CheckSum > 0)
        {
            payload["CheckSum"] = request.CheckSum;
        }

        if (request.CreditSum > 0)
        {
            payload["CreditSum"] = request.CreditSum;
        }

        if (!string.IsNullOrWhiteSpace(request.Remarks))
        {
            payload["Remarks"] = request.Remarks;
        }

        if (!string.IsNullOrWhiteSpace(request.CounterReference))
        {
            payload["CounterReference"] = request.CounterReference;
        }

        if (!string.IsNullOrWhiteSpace(request.JournalRemarks))
        {
            payload["JournalRemarks"] = request.JournalRemarks;
        }

        // Add payment invoices
        if (request.PaymentInvoices != null && request.PaymentInvoices.Count > 0)
        {
            var paymentInvoices = request.PaymentInvoices.Select((inv, i) =>
            {
                if (inv.SumApplied < 0)
                {
                    throw new ArgumentException($"Invoice {i + 1}: Sum applied cannot be negative");
                }
                return new
                {
                    DocEntry = inv.DocEntry,
                    SumApplied = inv.SumApplied,
                    InvoiceType = inv.InvoiceType ?? "it_Invoice"
                };
            }).ToList();
            payload["PaymentInvoices"] = paymentInvoices;
        }

        // Add payment checks
        if (request.PaymentChecks != null && request.PaymentChecks.Count > 0)
        {
            var paymentChecks = request.PaymentChecks.Select((chk, i) =>
            {
                if (chk.CheckSum < 0)
                {
                    throw new ArgumentException($"Check {i + 1}: Check sum cannot be negative");
                }
                return new
                {
                    DueDate = chk.DueDate,
                    CheckNumber = chk.CheckNumber,
                    BankCode = chk.BankCode,
                    Branch = chk.Branch,
                    AccountNum = chk.AccountNum,
                    CheckSum = chk.CheckSum
                };
            }).ToList();
            payload["PaymentChecks"] = paymentChecks;
        }

        // Add payment credit cards
        if (request.PaymentCreditCards != null && request.PaymentCreditCards.Count > 0)
        {
            var paymentCreditCards = request.PaymentCreditCards.Select((cc, i) =>
            {
                if (cc.CreditSum < 0)
                {
                    throw new ArgumentException($"Credit card {i + 1}: Credit sum cannot be negative");
                }
                return new
                {
                    CreditCard = cc.CreditCard,
                    CreditCardNumber = cc.CreditCardNumber,
                    CardValidUntil = cc.CardValidUntil,
                    VoucherNum = cc.VoucherNum,
                    CreditSum = cc.CreditSum
                };
            }).ToList();
            payload["PaymentCreditCards"] = paymentCreditCards;
        }

        var jsonPayload = JsonSerializer.Serialize(payload);
        _logger.LogDebug("Creating incoming payment with payload: {Payload}", jsonPayload);

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "IncomingPayments")
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await BeforeSendAsync(HandleAuthFailureAsync(currentSession, cancellationToken));

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "IncomingPayments")
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Failed to create incoming payment: {StatusCode} - {Error}",
                response.StatusCode, responseContent);

            var sapError = ExtractSAPErrorMessage(responseContent);

            // A SAP error body shows SAP itself answered and refused, so no payment exists. The daily
            // payment job relies on that to send again rather than wait on an unknown outcome. Anything
            // else, such as a gateway's HTML in front of the nodes, stays a bare Exception: the payment
            // may have committed behind it.
            var sapAnswered = sapError is not null;

            // An envelope that says SAP could not reach its database is not that refusal.
            ThrowIfSapBackendUnreachable("create the incoming payment", response.StatusCode, sapError);

            if (IsBusinessPartnerDataError(responseContent))
            {
                var businessPartnerMessage =
                    $"Customer '{request.CardCode}' has corrupted or invalid data in SAP (e.g., broken Discount Group, Payment Terms, addresses, or contacts). " +
                    $"Please check and repair this Business Partner's master data in SAP B1. SAP error: {sapError ?? responseContent}";

                throw sapAnswered
                    ? new SapRequestRejectedException("create the incoming payment", response.StatusCode, businessPartnerMessage)
                    : new Exception($"Failed to create incoming payment: {businessPartnerMessage}");
            }

            throw sapAnswered
                ? new SapRequestRejectedException("create the incoming payment", response.StatusCode, sapError!)
                : new Exception($"Failed to create incoming payment: {response.StatusCode} - {responseContent}");
        }

        var createdPayment = JsonSerializer.Deserialize<IncomingPayment>(responseContent);

        _logger.LogInformation("Incoming payment created successfully. DocEntry: {DocEntry}, DocNum: {DocNum}, Customer: {CardCode}",
            createdPayment?.DocEntry, createdPayment?.DocNum, request.CardCode);

        return createdPayment ?? throw new Exception("Failed to deserialize created incoming payment");
    }

    private void ValidateIncomingPaymentRequest(CreateIncomingPaymentRequest request)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(request.CardCode))
        {
            errors.Add("Customer code (CardCode) is required");
        }

        // CRITICAL: Validate all amounts are non-negative
        if (request.CashSum < 0)
        {
            errors.Add("Cash sum cannot be negative");
        }

        if (request.TransferSum < 0)
        {
            errors.Add("Transfer sum cannot be negative");
        }

        if (request.CheckSum < 0)
        {
            errors.Add("Check sum cannot be negative");
        }

        if (request.CreditSum < 0)
        {
            errors.Add("Credit sum cannot be negative");
        }

        // Validate at least one payment method has a positive amount
        var totalPayment = request.CashSum + request.TransferSum + request.CheckSum + request.CreditSum;
        if (totalPayment <= 0)
        {
            errors.Add("At least one payment amount must be greater than zero");
        }

        // Validate payment invoices
        if (request.PaymentInvoices != null)
        {
            for (int i = 0; i < request.PaymentInvoices.Count; i++)
            {
                var inv = request.PaymentInvoices[i];
                if (inv.SumApplied < 0)
                {
                    errors.Add($"Invoice {i + 1}: Sum applied cannot be negative");
                }
            }
        }

        // Validate payment checks
        if (request.PaymentChecks != null)
        {
            for (int i = 0; i < request.PaymentChecks.Count; i++)
            {
                var chk = request.PaymentChecks[i];
                if (chk.CheckSum < 0)
                {
                    errors.Add($"Check {i + 1}: Check sum cannot be negative");
                }
            }
        }

        // Validate payment credit cards
        if (request.PaymentCreditCards != null)
        {
            for (int i = 0; i < request.PaymentCreditCards.Count; i++)
            {
                var cc = request.PaymentCreditCards[i];
                if (cc.CreditSum < 0)
                {
                    errors.Add($"Credit card {i + 1}: Credit sum cannot be negative");
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join("; ", errors));
        }
    }

    #endregion

    #region G/L Account Operations

    public async Task<List<GLAccountDto>> GetGLAccountsAsync(CancellationToken cancellationToken = default)
    {
        if (_memoryCache.TryGetValue(GLAccountsCacheKey, out List<GLAccountDto>? cached) && cached != null)
        {
            return cached;
        }

        await _glAccountsCacheLock.WaitAsync(cancellationToken);
        try
        {
            if (_memoryCache.TryGetValue(GLAccountsCacheKey, out cached) && cached != null)
            {
                return cached;
            }

            try
            {
                var result = await GetGLAccountsFromSAPAsync(cancellationToken);
                _memoryCache.Set(GLAccountsCacheKey, result, TimeSpan.FromMinutes(30));
                await _cacheSyncStateRecorder.RecordSuccessAsync(
                    CacheStatusKeys.GLAccounts,
                    CacheStatusKeys.GLAccounts,
                    result.Count,
                    DateTime.UtcNow,
                    CancellationToken.None,
                    publishSyncEvent: true);
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await _cacheSyncStateRecorder.RecordFailureAsync(
                    CacheStatusKeys.GLAccounts,
                    CacheStatusKeys.GLAccounts,
                    ex.Message,
                    DateTime.UtcNow,
                    CancellationToken.None,
                    publishSyncEvent: true);
                throw;
            }
        }
        finally
        {
            _glAccountsCacheLock.Release();
        }
    }

    public async Task<List<GLAccountDto>> GetGLAccountsByTypeAsync(string accountType, CancellationToken cancellationToken = default)
    {
        var allAccounts = await GetGLAccountsAsync(cancellationToken);
        return allAccounts
            .Where(account => string.Equals(account.AccountType, accountType, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private async Task<List<GLAccountDto>> GetGLAccountsFromSAPAsync(CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var allAccounts = new List<GLAccountDto>();
        var skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"ChartOfAccounts?$filter=ActiveAccount eq 'tYES'&$orderby=Code&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get G/L accounts: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get G/L accounts: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pageAccounts = ParseGLAccountsFromResponse(content);
            allAccounts.AddRange(pageAccounts);

            _logger.LogInformation("Retrieved {PageCount} G/L accounts at skip={Skip}, total: {Total}",
                pageAccounts.Count, skip, allAccounts.Count);

            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (!hasMore && pageAccounts.Count == pageSize)
            {
                hasMore = true;
            }

            if (pageAccounts.Count == 0)
            {
                hasMore = false;
            }

            skip += pageAccounts.Count > 0 ? pageAccounts.Count : pageSize;
        }

        return allAccounts;
    }

    public async Task<GLAccountDto?> GetGLAccountByCodeAsync(string accountCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"ChartOfAccounts('{SanitizeODataValue(accountCode)}')";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get G/L account {AccountCode}: {StatusCode} - {Error}", accountCode, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get G/L account: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseSingleGLAccountFromResponse(content);
    }

    private List<GLAccountDto> ParseGLAccountsFromResponse(string jsonContent)
    {
        var accounts = new List<GLAccountDto>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var account = ParseGLAccountElement(item);
                    accounts.Add(account);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse G/L accounts from response");
        }
        return accounts;
    }

    private GLAccountDto? ParseSingleGLAccountFromResponse(string jsonContent)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            return ParseGLAccountElement(doc.RootElement);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse single G/L account from response");
            return null;
        }
    }

    private GLAccountDto ParseGLAccountElement(JsonElement item)
    {
        var isActive = true;
        if (item.TryGetProperty("ActiveAccount", out var activeAccount))
        {
            isActive = activeAccount.ValueKind == JsonValueKind.String
                ? activeAccount.GetString() == "tYES"
                : activeAccount.ValueKind == JsonValueKind.True;
        }

        return new GLAccountDto
        {
            Code = item.TryGetProperty("Code", out var code) ? code.GetString() : null,
            Name = item.TryGetProperty("Name", out var name) ? name.GetString() : null,
            AccountType = item.TryGetProperty("AccountType", out var accountType) ? accountType.GetString() : null,
            Currency = item.TryGetProperty("AccountCurrency", out var currency) ? currency.GetString() : null,
            Balance = item.TryGetProperty("Balance", out var balance) && balance.ValueKind == JsonValueKind.Number
                ? balance.GetDecimal()
                : 0,
            IsActive = isActive
        };
    }

    #endregion

    #region Cost Centre (Profit Center) Operations

    /// <summary>
    /// Gets all active cost centres (profit centers) from SAP Business One.
    /// Uses the ProfitCenters entity in SAP Service Layer.
    /// </summary>
    public Task<List<CostCentreDto>> GetCostCentresAsync(CancellationToken cancellationToken = default) =>
        GetOrLoadReferenceDataAsync(
            CostCentresCacheKey,
            _costCentreCacheLock,
            GetCostCentresFromSAPAsync,
            cancellationToken);

    private async Task<List<CostCentreDto>> GetCostCentresFromSAPAsync(CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var allCostCentres = new List<CostCentreDto>();
        var skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            // Filter for active profit centers
            var url = $"ProfitCenters?$filter=Active eq 'tYES'&$orderby=CenterCode&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get cost centres: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get cost centres: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var pageCostCentres = ParseCostCentresFromResponse(content);
            allCostCentres.AddRange(pageCostCentres);

            using var doc = JsonDocument.Parse(content);
            hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                      doc.RootElement.TryGetProperty("@odata.nextLink", out _);

            if (!hasMore && pageCostCentres.Count == pageSize)
            {
                hasMore = true;
            }

            if (pageCostCentres.Count == 0)
            {
                hasMore = false;
            }

            skip += pageCostCentres.Count > 0 ? pageCostCentres.Count : pageSize;
        }

        _logger.LogInformation("Retrieved {Count} cost centres from SAP", allCostCentres.Count);
        return allCostCentres;
    }

    /// <summary>
    /// Gets cost centres for a specific dimension
    /// </summary>
    public Task<List<CostCentreDto>> GetCostCentresByDimensionAsync(int dimension, CancellationToken cancellationToken = default)
    {
        // Same population as GetCostCentresAsync with one more predicate, so it is a filter over the
        // cached list rather than a second paged walk of ProfitCenters.
        return FilterCostCentresByDimensionAsync(dimension, cancellationToken);
    }

    private async Task<List<CostCentreDto>> FilterCostCentresByDimensionAsync(
        int dimension,
        CancellationToken cancellationToken)
    {
        var costCentres = await GetCostCentresAsync(cancellationToken);
        return [.. costCentres.Where(costCentre => costCentre.Dimension == dimension)];
    }

    /// <summary>
    /// Gets a specific cost centre by code
    /// </summary>
    public async Task<CostCentreDto?> GetCostCentreByCodeAsync(string centerCode, CancellationToken cancellationToken = default)
    {
        // Served from the cached list when it holds the code, which is the normal case. Deliberately
        // *not* answered from the cache alone: that list is filtered to active profit centres, and
        // this lookup is by key, so an inactive centre still has to reach SAP rather than silently
        // become "not found".
        var costCentres = await GetCostCentresAsync(cancellationToken);
        var cachedCostCentre = costCentres.FirstOrDefault(costCentre =>
            string.Equals(costCentre.CenterCode, centerCode, StringComparison.OrdinalIgnoreCase));

        if (cachedCostCentre is not null)
        {
            return cachedCostCentre;
        }

        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"ProfitCenters('{SanitizeODataValue(centerCode)}')";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get cost centre {CenterCode}: {StatusCode} - {Error}", centerCode, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get cost centre: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseSingleCostCentreFromResponse(content);
    }

    private List<CostCentreDto> ParseCostCentresFromResponse(string jsonContent)
    {
        var costCentres = new List<CostCentreDto>();
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            if (doc.RootElement.TryGetProperty("value", out var valueArray))
            {
                foreach (var item in valueArray.EnumerateArray())
                {
                    var costCentre = ParseCostCentreElement(item);
                    costCentres.Add(costCentre);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse cost centres from response");
        }
        return costCentres;
    }

    private CostCentreDto? ParseSingleCostCentreFromResponse(string jsonContent)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            return ParseCostCentreElement(doc.RootElement);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse single cost centre from response");
            return null;
        }
    }

    private CostCentreDto ParseCostCentreElement(JsonElement item)
    {
        var isActive = true;
        if (item.TryGetProperty("Active", out var active))
        {
            isActive = active.ValueKind == JsonValueKind.String
                ? active.GetString() == "tYES"
                : active.ValueKind == JsonValueKind.True;
        }

        var dimension = 1;
        if (item.TryGetProperty("InWhichDimension", out var dim) && dim.ValueKind == JsonValueKind.Number)
        {
            dimension = dim.GetInt32();
        }

        return new CostCentreDto
        {
            CenterCode = item.TryGetProperty("CenterCode", out var code) ? code.GetString() : null,
            CenterName = item.TryGetProperty("CenterName", out var name) ? name.GetString() : null,
            Dimension = dimension,
            IsActive = isActive,
            ValidFrom = item.TryGetProperty("EffectiveFrom", out var from) && from.ValueKind == JsonValueKind.String ? from.GetString() : null,
            ValidTo = item.TryGetProperty("EffectiveTo", out var to) && to.ValueKind == JsonValueKind.String ? to.GetString() : null
        };
    }

    #endregion

    #region Purchase Order Operations

    public async Task<List<SAPPurchaseOrder>> GetPurchaseOrdersFromSAPAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"PurchaseOrders?{PurchaseOrderSelect}&$orderby=DocEntry desc&$top=100";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", "odata.maxpagesize=100");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", "odata.maxpagesize=100");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get purchase orders: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase orders: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPPurchaseOrder>>(content);

        return result?.Value ?? new List<SAPPurchaseOrder>();
    }

    public async Task<List<SAPPurchaseOrder>> GetPagedPurchaseOrdersFromSAPAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var skip = (page - 1) * pageSize;
        var url = $"PurchaseOrders?{PurchaseOrderSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

        _logger.LogInformation("Fetching purchase orders from SAP: {Url}", url);

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get paged purchase orders: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get paged purchase orders: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPPurchaseOrder>>(content);

        _logger.LogInformation("SAP returned {Count} purchase orders from response", result?.Value?.Count ?? 0);

        return result?.Value ?? new List<SAPPurchaseOrder>();
    }

    public async Task<SAPPurchaseOrder?> GetPurchaseOrderByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"PurchaseOrders({docEntry})?{PurchaseOrderSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get purchase order {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase order: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<SAPPurchaseOrder>(content);
    }

    public async Task<List<SAPPurchaseOrder>> GetPurchaseOrdersBySupplierAsync(string cardCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        return await ReadDocumentPagesAsync<SAPPurchaseOrder>(
            "PurchaseOrders",
            $"CardCode eq '{SanitizeODataValue(cardCode)}'",
            PurchaseOrderSelect,
            $"get purchase orders for supplier {cardCode}",
            cancellationToken);
    }


    public async Task<List<SAPPurchaseOrder>> GetPurchaseOrdersByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allOrders = new List<SAPPurchaseOrder>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"PurchaseOrders?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&{PurchaseOrderSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get purchase orders by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase orders by date range: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<SAPPurchaseOrder>>(valueArray.GetRawText()) ?? new List<SAPPurchaseOrder>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allOrders.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} purchase orders for date range {From} to {To}", allOrders.Count, fromDateStr, toDateStr);
        return allOrders;
    }

    public async Task<int> GetPurchaseOrdersCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filters = new List<string>();
        if (!string.IsNullOrEmpty(cardCode))
            filters.Add($"CardCode eq '{SanitizeODataValue(cardCode)}'");
        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");
        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");

        var filterStr = filters.Count > 0 ? $"&$filter={string.Join(" and ", filters)}" : "";
        var url = $"PurchaseOrders/$count?{filterStr}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to get purchase orders count, returning 0");
            return 0;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return int.TryParse(content.Trim(), out var count) ? count : 0;
    }

    public async Task<List<SAPPurchaseOrder>> GetPurchaseOrderPageAsync(string? cardCode, DateTime? fromDate, DateTime? toDate,
        string? statusFilter, int skip, int top, CancellationToken cancellationToken = default)
    {
        var filter = BuildPurchaseOrderFilter(cardCode, fromDate, toDate, statusFilter);
        var filterPart = filter is null ? string.Empty : "$filter=" + filter + "&";
        var url = $"PurchaseOrders?{filterPart}{PurchaseOrderSelect}&$orderby=DocEntry desc&$top={top}&$skip={skip}";

        using var response = await SendDocumentReadAsync(url, top, "purchase orders", cancellationToken);
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        var result = await JsonSerializer.DeserializeAsync<SAPResponse<SAPPurchaseOrder>>(body, cancellationToken: cancellationToken);
        return result?.Value ?? new List<SAPPurchaseOrder>();
    }

    public async Task<int> CountPurchaseOrdersAsync(string? cardCode, DateTime? fromDate, DateTime? toDate,
        string? statusFilter, CancellationToken cancellationToken = default)
    {
        var filter = BuildPurchaseOrderFilter(cardCode, fromDate, toDate, statusFilter);
        var url = filter is null ? "PurchaseOrders/$count" : "PurchaseOrders/$count?$filter=" + filter;

        using var response = await SendDocumentReadAsync(url, pageSize: null, "a purchase order count", cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return int.TryParse(content.Trim(), out var count)
            ? count
            : throw new Exception($"SAP answered a purchase order count with '{content.Trim()}'");
    }

    private static string? BuildPurchaseOrderFilter(string? cardCode, DateTime? fromDate, DateTime? toDate, string? statusFilter)
    {
        var filters = new List<string>();
        if (!string.IsNullOrEmpty(cardCode))
            filters.Add($"CardCode eq '{SanitizeODataValue(cardCode)}'");
        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");
        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");
        if (!string.IsNullOrEmpty(statusFilter))
            filters.Add(statusFilter);

        return filters.Count == 0 ? null : string.Join(" and ", filters);
    }

    /// <summary>A document read, signing in again once on a 401. Throws on any other failure.</summary>
    private async Task<HttpResponseMessage> SendDocumentReadAsync(string url, int? pageSize, string what, CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var response = await _httpClient.SendAsync(BuildRequest(), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response = await _httpClient.SendAsync(BuildRequest(), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Dispose();
            _logger.LogError("Failed to read {What} ({Url}): {StatusCode} - {Error}", what, url, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to read {what}: {response.StatusCode} - {errorContent}");
        }

        return response;

        HttpRequestMessage BuildRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            if (pageSize.HasValue)
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize.Value}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }
    }

    #endregion

    #region Purchase Request Operations

    public async Task<List<SAPPurchaseRequest>> GetPagedPurchaseRequestsAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var skip = (page - 1) * pageSize;
        var url = $"PurchaseRequests?{PurchaseRequestSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get paged purchase requests: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get paged purchase requests: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPPurchaseRequest>>(content);

        return result?.Value ?? new List<SAPPurchaseRequest>();
    }

    public async Task<SAPPurchaseRequest?> GetPurchaseRequestByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"PurchaseRequests({docEntry})?{PurchaseRequestSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get purchase request {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase request: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<SAPPurchaseRequest>(content);
    }

    public async Task<List<SAPPurchaseRequest>> GetPurchaseRequestsByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allRequests = new List<SAPPurchaseRequest>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"PurchaseRequests?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&{PurchaseRequestSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get purchase requests by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase requests by date range: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<SAPPurchaseRequest>>(valueArray.GetRawText()) ?? new List<SAPPurchaseRequest>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allRequests.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} purchase requests for date range {From} to {To}", allRequests.Count, fromDateStr, toDateStr);
        return allRequests;
    }

    public async Task<int> GetPurchaseRequestsCountAsync(DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filters = new List<string>();
        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");
        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");

        var filterStr = filters.Count > 0 ? $"$filter={string.Join(" and ", filters)}" : string.Empty;
        var url = string.IsNullOrEmpty(filterStr)
            ? "PurchaseRequests/$count"
            : $"PurchaseRequests/$count?{filterStr}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get purchase requests count: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase requests count: {response.StatusCode} - {errorContent}");
        }

        var countContent = await response.Content.ReadAsStringAsync(cancellationToken);
        if (int.TryParse(countContent, out var count))
            return count;

        return 0;
    }

    public async Task<SAPPurchaseRequest> CreatePurchaseRequestAsync(CreatePurchaseRequestRequest request, CancellationToken cancellationToken = default)
    {
        await BeforeSendAsync(EnsureAuthenticatedAsync(cancellationToken));
        var currentSession = _sessionId;

        var payload = JsonSerializer.Serialize(request);
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "PurchaseRequests")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await BeforeSendAsync(HandleAuthFailureAsync(currentSession, cancellationToken));

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "PurchaseRequests")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to create purchase request: {StatusCode} - {Error}", response.StatusCode, errorContent);
            // SAP's own error envelope means SAP answered, and the answer was no: nothing was
            // created. Without it (a 502 from the balancer, an HTML page) the post may have
            // committed, so it stays a bare Exception — see SapFailureClassifier.DefinitelyNotCommitted.
            var sapError = ExtractSAPErrorMessage(errorContent);
            // Unless what SAP said is that its database was out of reach: an outage in SAP's envelope,
            // which leaves the document unknown rather than refused.
            ThrowIfSapBackendUnreachable("create the purchase request", response.StatusCode, sapError);
            throw sapError is not null
                ? new SapRequestRejectedException("create the purchase request", response.StatusCode, sapError)
                : new Exception($"Failed to create purchase request: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var purchaseRequest = JsonSerializer.Deserialize<SAPPurchaseRequest>(content);

        _logger.LogInformation("Purchase request created successfully with DocEntry: {DocEntry}", purchaseRequest?.DocEntry);
        return purchaseRequest ?? throw new Exception("Failed to deserialize created purchase request");
    }

    #endregion

    #region Purchase Quotation Operations

    public async Task<List<SAPPurchaseQuotation>> GetPagedPurchaseQuotationsAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var skip = (page - 1) * pageSize;
        var url = $"PurchaseQuotations?{PurchaseQuotationSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get paged purchase quotations: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get paged purchase quotations: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPPurchaseQuotation>>(content);

        return result?.Value ?? new List<SAPPurchaseQuotation>();
    }

    public async Task<SAPPurchaseQuotation?> GetPurchaseQuotationByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"PurchaseQuotations({docEntry})?{PurchaseQuotationSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get purchase quotation {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase quotation: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<SAPPurchaseQuotation>(content);
    }

    public async Task<List<SAPPurchaseQuotation>> GetPurchaseQuotationsBySupplierAsync(string cardCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        return await ReadDocumentPagesAsync<SAPPurchaseQuotation>(
            "PurchaseQuotations",
            $"CardCode eq '{SanitizeODataValue(cardCode)}'",
            PurchaseQuotationSelect,
            $"get purchase quotations for supplier {cardCode}",
            cancellationToken);
    }


    public async Task<List<SAPPurchaseQuotation>> GetPurchaseQuotationsByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allQuotations = new List<SAPPurchaseQuotation>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"PurchaseQuotations?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&{PurchaseQuotationSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get purchase quotations by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase quotations by date range: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<SAPPurchaseQuotation>>(valueArray.GetRawText()) ?? new List<SAPPurchaseQuotation>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allQuotations.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} purchase quotations for date range {From} to {To}", allQuotations.Count, fromDateStr, toDateStr);
        return allQuotations;
    }

    public async Task<int> GetPurchaseQuotationsCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filters = new List<string>();
        if (!string.IsNullOrEmpty(cardCode))
            filters.Add($"CardCode eq '{SanitizeODataValue(cardCode)}'");
        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");
        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");

        var filterStr = filters.Count > 0 ? $"$filter={string.Join(" and ", filters)}" : string.Empty;
        var url = string.IsNullOrEmpty(filterStr)
            ? "PurchaseQuotations/$count"
            : $"PurchaseQuotations/$count?{filterStr}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get purchase quotations count: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase quotations count: {response.StatusCode} - {errorContent}");
        }

        var countContent = await response.Content.ReadAsStringAsync(cancellationToken);
        if (int.TryParse(countContent, out var count))
            return count;

        return 0;
    }

    public async Task<SAPPurchaseQuotation> CreatePurchaseQuotationAsync(CreatePurchaseQuotationRequest request, CancellationToken cancellationToken = default)
    {
        await BeforeSendAsync(EnsureAuthenticatedAsync(cancellationToken));
        var currentSession = _sessionId;

        var payload = JsonSerializer.Serialize(request);
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "PurchaseQuotations")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await BeforeSendAsync(HandleAuthFailureAsync(currentSession, cancellationToken));

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "PurchaseQuotations")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to create purchase quotation: {StatusCode} - {Error}", response.StatusCode, errorContent);
            // SAP's own error envelope means SAP answered, and the answer was no: nothing was
            // created. Without it (a 502 from the balancer, an HTML page) the post may have
            // committed, so it stays a bare Exception — see SapFailureClassifier.DefinitelyNotCommitted.
            var sapError = ExtractSAPErrorMessage(errorContent);
            // Unless what SAP said is that its database was out of reach: an outage in SAP's envelope,
            // which leaves the document unknown rather than refused.
            ThrowIfSapBackendUnreachable("create the purchase quotation", response.StatusCode, sapError);
            throw sapError is not null
                ? new SapRequestRejectedException("create the purchase quotation", response.StatusCode, sapError)
                : new Exception($"Failed to create purchase quotation: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var purchaseQuotation = JsonSerializer.Deserialize<SAPPurchaseQuotation>(content);

        _logger.LogInformation("Purchase quotation created successfully with DocEntry: {DocEntry}", purchaseQuotation?.DocEntry);
        return purchaseQuotation ?? throw new Exception("Failed to deserialize created purchase quotation");
    }

    #endregion

    #region Goods Receipt Purchase Order Operations

    public async Task<List<SAPGoodsReceiptPurchaseOrder>> GetPagedGoodsReceiptPurchaseOrdersAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var skip = (page - 1) * pageSize;
        var url = $"PurchaseDeliveryNotes?{GoodsReceiptPurchaseOrderSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get paged goods receipt POs: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get paged goods receipt POs: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPGoodsReceiptPurchaseOrder>>(content);

        return result?.Value ?? new List<SAPGoodsReceiptPurchaseOrder>();
    }

    public async Task<SAPGoodsReceiptPurchaseOrder?> GetGoodsReceiptPurchaseOrderByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"PurchaseDeliveryNotes({docEntry})?{GoodsReceiptPurchaseOrderSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get goods receipt PO {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get goods receipt PO: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<SAPGoodsReceiptPurchaseOrder>(content);
    }

    public async Task<List<SAPGoodsReceiptPurchaseOrder>> GetGoodsReceiptPurchaseOrdersBySupplierAsync(string cardCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        return await ReadDocumentPagesAsync<SAPGoodsReceiptPurchaseOrder>(
            "PurchaseDeliveryNotes",
            $"CardCode eq '{SanitizeODataValue(cardCode)}'",
            GoodsReceiptPurchaseOrderSelect,
            $"get goods receipt purchase orders for supplier {cardCode}",
            cancellationToken);
    }


    public async Task<List<SAPGoodsReceiptPurchaseOrder>> GetGoodsReceiptPurchaseOrdersByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allGoodsReceipts = new List<SAPGoodsReceiptPurchaseOrder>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"PurchaseDeliveryNotes?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&{GoodsReceiptPurchaseOrderSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get goods receipt POs by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get goods receipt POs by date range: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<SAPGoodsReceiptPurchaseOrder>>(valueArray.GetRawText()) ?? new List<SAPGoodsReceiptPurchaseOrder>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allGoodsReceipts.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} goods receipt POs for date range {From} to {To}", allGoodsReceipts.Count, fromDateStr, toDateStr);
        return allGoodsReceipts;
    }

    public async Task<int> GetGoodsReceiptPurchaseOrdersCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filters = new List<string>();
        if (!string.IsNullOrEmpty(cardCode))
            filters.Add($"CardCode eq '{SanitizeODataValue(cardCode)}'");
        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");
        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");

        var filterStr = filters.Count > 0 ? $"$filter={string.Join(" and ", filters)}" : string.Empty;
        var url = string.IsNullOrEmpty(filterStr)
            ? "PurchaseDeliveryNotes/$count"
            : $"PurchaseDeliveryNotes/$count?{filterStr}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get goods receipt POs count: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get goods receipt POs count: {response.StatusCode} - {errorContent}");
        }

        var countContent = await response.Content.ReadAsStringAsync(cancellationToken);
        if (int.TryParse(countContent, out var count))
            return count;

        return 0;
    }

    public async Task<SAPGoodsReceiptPurchaseOrder> CreateGoodsReceiptPurchaseOrderAsync(CreateGoodsReceiptPurchaseOrderRequest request, CancellationToken cancellationToken = default)
    {
        await BeforeSendAsync(EnsureAuthenticatedAsync(cancellationToken));
        var currentSession = _sessionId;

        var payload = JsonSerializer.Serialize(request);
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "PurchaseDeliveryNotes")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await BeforeSendAsync(HandleAuthFailureAsync(currentSession, cancellationToken));

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "PurchaseDeliveryNotes")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to create goods receipt PO: {StatusCode} - {Error}", response.StatusCode, errorContent);
            // SAP's own error envelope means SAP answered, and the answer was no: nothing was
            // created. Without it (a 502 from the balancer, an HTML page) the post may have
            // committed, so it stays a bare Exception — see SapFailureClassifier.DefinitelyNotCommitted.
            var sapError = ExtractSAPErrorMessage(errorContent);
            // Unless what SAP said is that its database was out of reach: an outage in SAP's envelope,
            // which leaves the document unknown rather than refused.
            ThrowIfSapBackendUnreachable("create the goods receipt PO", response.StatusCode, sapError);
            throw sapError is not null
                ? new SapRequestRejectedException("create the goods receipt PO", response.StatusCode, sapError)
                : new Exception($"Failed to create goods receipt PO: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var goodsReceipt = JsonSerializer.Deserialize<SAPGoodsReceiptPurchaseOrder>(content);

        _logger.LogInformation("Goods receipt PO created successfully with DocEntry: {DocEntry}", goodsReceipt?.DocEntry);
        return goodsReceipt ?? throw new Exception("Failed to deserialize created goods receipt PO");
    }

    #endregion

    #region Purchase Invoice Operations

    public async Task<List<SAPPurchaseInvoice>> GetPagedPurchaseInvoicesAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var skip = (page - 1) * pageSize;
        var url = $"PurchaseInvoices?{PurchaseInvoiceSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get paged purchase invoices: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get paged purchase invoices: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPPurchaseInvoice>>(content);

        return result?.Value ?? new List<SAPPurchaseInvoice>();
    }

    public async Task<SAPPurchaseInvoice?> GetPurchaseInvoiceByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"PurchaseInvoices({docEntry})?{PurchaseInvoiceSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get purchase invoice {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase invoice: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<SAPPurchaseInvoice>(content);
    }

    public async Task<List<SAPPurchaseInvoice>> GetPurchaseInvoicesBySupplierAsync(string cardCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        return await ReadDocumentPagesAsync<SAPPurchaseInvoice>(
            "PurchaseInvoices",
            $"CardCode eq '{SanitizeODataValue(cardCode)}'",
            PurchaseInvoiceSelect,
            $"get purchase invoices for supplier {cardCode}",
            cancellationToken);
    }


    public async Task<List<SAPPurchaseInvoice>> GetPurchaseInvoicesByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allInvoices = new List<SAPPurchaseInvoice>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"PurchaseInvoices?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&{PurchaseInvoiceSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get purchase invoices by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase invoices by date range: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<SAPPurchaseInvoice>>(valueArray.GetRawText()) ?? new List<SAPPurchaseInvoice>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allInvoices.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} purchase invoices for date range {From} to {To}", allInvoices.Count, fromDateStr, toDateStr);
        return allInvoices;
    }

    public async Task<int> GetPurchaseInvoicesCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filters = new List<string>();
        if (!string.IsNullOrEmpty(cardCode))
            filters.Add($"CardCode eq '{SanitizeODataValue(cardCode)}'");
        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");
        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");

        var filterStr = filters.Count > 0 ? $"$filter={string.Join(" and ", filters)}" : string.Empty;
        var url = string.IsNullOrEmpty(filterStr)
            ? "PurchaseInvoices/$count"
            : $"PurchaseInvoices/$count?{filterStr}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get purchase invoices count: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get purchase invoices count: {response.StatusCode} - {errorContent}");
        }

        var countContent = await response.Content.ReadAsStringAsync(cancellationToken);
        if (int.TryParse(countContent, out var count))
            return count;

        return 0;
    }

    #endregion

    #region Sales Order Operations

    public async Task<List<SAPSalesOrder>> GetSalesOrdersAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = "Orders?$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,SalesPersonCode,DocCurrency,DocTotal,DocTotalFc,VatSum,DiscountPercent,TotalDiscount,Address,Address2,DocumentStatus,Cancelled&$orderby=DocEntry desc&$top=100";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", "odata.maxpagesize=100");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", "odata.maxpagesize=100");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get sales orders: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get sales orders: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPSalesOrder>>(content);

        return result?.Value ?? new List<SAPSalesOrder>();
    }

    public async Task<List<SAPSalesOrder>> GetPagedSalesOrdersAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var skip = (page - 1) * pageSize;
        return await GetPagedSalesOrdersByOffsetAsync(skip, pageSize, cancellationToken);
    }

    public async Task<List<SAPSalesOrder>> GetPagedSalesOrdersByOffsetAsync(int skip, int pageSize, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"Orders?$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,SalesPersonCode,DocCurrency,DocTotal,DocTotalFc,VatSum,DiscountPercent,TotalDiscount,Address,Address2,DocumentStatus,Cancelled&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

        _logger.LogInformation("Fetching sales orders from SAP: {Url}", url);

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get paged sales orders: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get paged sales orders: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogDebug("SAP Sales Orders raw response: {Content}", content.Length > 1000 ? content.Substring(0, 1000) + "..." : content);

        var result = JsonSerializer.Deserialize<SAPResponse<SAPSalesOrder>>(content);

        _logger.LogInformation("SAP returned {Count} sales orders from response", result?.Value?.Count ?? 0);

        return result?.Value ?? new List<SAPSalesOrder>();
    }

    public async Task<SAPSalesOrder?> GetSalesOrderByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"Orders({docEntry})";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get sales order {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get sales order: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<SAPSalesOrder>(content);
    }

    public async Task<List<SAPSalesOrder>> GetSalesOrdersByCustomerAsync(string cardCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"Orders?$filter=CardCode eq '{SanitizeODataValue(cardCode)}'&$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,SalesPersonCode,DocCurrency,DocTotal,DocTotalFc,VatSum,DiscountPercent,TotalDiscount,Address,Address2,DocumentStatus,Cancelled&$orderby=DocEntry desc";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get sales orders for customer {CardCode}: {StatusCode} - {Error}", cardCode, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get sales orders for customer: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPSalesOrder>>(content);

        return result?.Value ?? new List<SAPSalesOrder>();
    }

    public async Task<List<SAPSalesOrder>> GetSalesOrdersByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allOrders = new List<SAPSalesOrder>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"Orders?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,SalesPersonCode,DocCurrency,DocTotal,DocTotalFc,VatSum,DiscountPercent,TotalDiscount,Address,Address2,DocumentStatus,Cancelled&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(request, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get sales orders by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get sales orders by date range: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<SAPSalesOrder>>(valueArray.GetRawText()) ?? new List<SAPSalesOrder>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allOrders.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} sales orders for date range {From} to {To}", allOrders.Count, fromDateStr, toDateStr);
        return allOrders;
    }

    private static string? BuildSalesOrderFilter(string? cardCode, DateTime? fromDate, DateTime? toDate, string? documentStatus, string? cancelled, string? search)
    {
        var filters = new List<string>();

        if (!string.IsNullOrWhiteSpace(cardCode))
        {
            var customerSearch = SanitizeODataValue(cardCode.Trim());
            filters.Add($"(contains(CardCode,'{customerSearch}') or contains(CardName,'{customerSearch}'))");
        }

        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");

        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");

        if (!string.IsNullOrWhiteSpace(documentStatus))
            filters.Add($"DocumentStatus eq '{documentStatus}'");

        if (!string.IsNullOrWhiteSpace(cancelled))
            filters.Add($"Cancelled eq '{cancelled}'");

        if (!string.IsNullOrWhiteSpace(search))
        {
            var trimmedSearch = search.Trim();
            var searchFilters = new List<string>();
            if (TryParseSalesOrderSearchDocNum(trimmedSearch, out var docNum))
                searchFilters.Add($"DocNum eq {docNum}");

            var sanitizedSearch = SanitizeODataValue(trimmedSearch);
            searchFilters.Add($"contains(NumAtCard,'{sanitizedSearch}')");
            filters.Add($"({string.Join(" or ", searchFilters)})");
        }

        return filters.Count == 0 ? null : string.Join(" and ", filters);
    }

    private static bool TryParseSalesOrderSearchDocNum(string search, out int docNum)
    {
        var normalized = search.Trim();
        if (normalized.StartsWith("SAP-", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[4..];

        return int.TryParse(normalized, out docNum);
    }

    public async Task<List<SAPSalesOrder>> GetSalesOrderHeadersAsync(
        string? cardCode = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int skip = 0,
        int pageSize = 20,
        string? documentStatus = null,
        string? cancelled = null,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filter = BuildSalesOrderFilter(cardCode, fromDate, toDate, documentStatus, cancelled, search);
        var urlBuilder = new StringBuilder("Orders?");

        if (!string.IsNullOrWhiteSpace(filter))
        {
            urlBuilder.Append("$filter=").Append(filter).Append('&');
        }

        urlBuilder.Append("$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,SalesPersonCode,DocCurrency,DocTotal,DocTotalFc,VatSum,DiscountPercent,TotalDiscount,Address,Address2,DocumentStatus,Cancelled");
        urlBuilder.Append("&$orderby=DocEntry desc");
        urlBuilder.Append($"&$top={pageSize}&$skip={skip}");

        var url = urlBuilder.ToString();
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get sales order headers: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get sales order headers: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPSalesOrder>>(content);

        return result?.Value ?? new List<SAPSalesOrder>();
    }

    /// <summary>
    /// Get sales order headers only (no DocumentLines) for faster fulfillment reports.
    /// Uses $select to exclude DocumentLines, dramatically reducing response size.
    /// </summary>
    public async Task<List<SAPSalesOrder>> GetSalesOrderHeadersByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allOrders = new List<SAPSalesOrder>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var pageItems = await GetSalesOrderHeadersAsync(
                fromDate: fromDate,
                toDate: toDate,
                skip: skip,
                pageSize: pageSize,
                cancellationToken: cancellationToken);

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allOrders.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} sales order headers for date range {From} to {To}", allOrders.Count, fromDateStr, toDateStr);
        return allOrders;
    }

    public async Task<int> GetSalesOrdersCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, string? documentStatus = null, string? cancelled = null, string? search = null, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filter = BuildSalesOrderFilter(cardCode, fromDate, toDate, documentStatus, cancelled, search);

        var url = "Orders/$count";
        if (!string.IsNullOrWhiteSpace(filter))
            url += "?$filter=" + filter;

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to get sales orders count, returning 0");
            return 0;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (int.TryParse(content.Trim(), out var count))
            return count;

        return 0;
    }

    public async Task<SAPSalesOrder> CreateSalesOrderAsync(
        ShopInventory.Models.Entities.SalesOrderEntity order,
        CancellationToken cancellationToken = default,
        bool duplicateCheckAlreadyPerformed = false)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        // The U_OrderNumber probe is the single most expensive call in an approval. Callers that
        // already ran it under the posting lock — see SalesOrderService.PostApprovedOrderToSapCoreAsync,
        // which checks immediately before calling in — pass true so we don't scan ORDR twice per post.
        if (!duplicateCheckAlreadyPerformed && !string.IsNullOrWhiteSpace(order.OrderNumber))
        {
            var existingOrder = await GetSalesOrderByOrderNumberAsync(order.OrderNumber, cancellationToken);
            if (existingOrder != null)
            {
                _logger.LogWarning(
                    "Skipping SAP sales order create for {OrderNumber} because U_OrderNumber already exists in SAP as DocEntry={DocEntry}, DocNum={DocNum}",
                    order.OrderNumber,
                    existingOrder.DocEntry,
                    existingOrder.DocNum);

                return existingOrder;
            }
        }

        if (string.IsNullOrWhiteSpace(order.Currency))
        {
            throw new Exception($"Sales order {order.OrderNumber} is missing a currency selection.");
        }

        var docCurrency = SapCurrencyCodes.ToSapCode(order.Currency);

        var lineSapUomLookup = await ResolveSalesOrderLineSapUomsAsync(
            order.Lines.Select(line => (ItemCode: (string?)line.ItemCode, RequestedUomCode: line.UoMCode)),
            cancellationToken);

        var documentLines = new List<object>();

        // Collected and reported once for the order rather than logged per line. Every mobile order
        // arrives with 'Each' on every line, so this was one Information line per line item per
        // posting attempt — 276 in a production day, 61 of them for a single 66-line order, all
        // saying the same thing. What is worth knowing is which UoMs an order had to be corrected
        // from, and that is one line.
        var normalizedUoms = new List<string>();

        foreach (var (line, index) in order.Lines.OrderBy(l => l.LineNum).Select((line, index) => (line, index)))
        {
            var normalizedItemCode = UomQuantityValidation.NormalizeItemCode(line.ItemCode);
            var normalizedRequestedUomCode = NormalizeSapUomIdentifier(line.UoMCode);
            (string? resolvedUomCode, int? resolvedUomEntry) = (normalizedRequestedUomCode, null);

            if (!string.IsNullOrWhiteSpace(normalizedItemCode)
                && lineSapUomLookup.TryGetValue(normalizedItemCode, out var resolvedSapUom))
            {
                (resolvedUomCode, resolvedUomEntry) = resolvedSapUom;
            }

            if (!resolvedUomEntry.HasValue)
            {
                throw new Exception(
                    $"Sales order {order.OrderNumber} line {index + 1} (item {line.ItemCode ?? "unknown"}) has no SAP UoMEntry. Requested UoM: '{line.UoMCode ?? "<blank>"}', resolved UoMCode: '{resolvedUomCode ?? "<blank>"}'.");
            }

            if (!string.IsNullOrWhiteSpace(normalizedItemCode))
            {
                line.ItemCode = normalizedItemCode;
            }

            if (!string.IsNullOrWhiteSpace(resolvedUomCode)
                && !string.Equals(line.UoMCode, resolvedUomCode, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug(
                    "Normalizing sales order line UoM for item {ItemCode} from '{CurrentUoMCode}' to canonical SAP UoM '{ResolvedUoMCode}' (Entry {ResolvedUoMEntry}) before posting order {OrderNumber}",
                    line.ItemCode,
                    line.UoMCode,
                    resolvedUomCode,
                    resolvedUomEntry,
                    order.OrderNumber);

                normalizedUoms.Add($"'{line.UoMCode ?? "<blank>"}'→'{resolvedUomCode}'");
                line.UoMCode = resolvedUomCode;
            }

            documentLines.Add(new
            {
                LineNum = index,
                ItemCode = normalizedItemCode,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                WarehouseCode = line.WarehouseCode,
                DiscountPercent = line.DiscountPercent,
                UoMEntry = resolvedUomEntry,
                CostingCode = line.CostCentreCode,
                // Set on a line copied from a quotation, so SAP draws the quotation down and closes it
                // when it is fully ordered. Null on every other line, and then left out below.
                BaseType = line.BaseType,
                BaseEntry = line.BaseEntry,
                BaseLine = line.BaseLine
            });
        }

        if (normalizedUoms.Count > 0)
        {
            _logger.LogInformation(
                "Normalized {NormalizedCount} of {LineCount} line UoM(s) to canonical SAP codes before posting order {OrderNumber}: {Normalizations}",
                normalizedUoms.Count,
                documentLines.Count,
                order.OrderNumber,
                string.Join(", ", normalizedUoms.Distinct()));
        }

        var payload = new
        {
            CardCode = order.CardCode,
            DocDate = order.OrderDate.ToString("yyyy-MM-dd"),
            DocDueDate = order.DeliveryDate?.ToString("yyyy-MM-dd") ?? order.OrderDate.AddDays(30).ToString("yyyy-MM-dd"),
            NumAtCard = order.CustomerRefNo,
            Comments = order.Comments,
            DocCurrency = docCurrency,
            SalesPersonCode = order.SalesPersonCode,
            DiscountPercent = order.DiscountPercent,
            Address = order.ShipToAddress,
            Address2 = order.BillToAddress,
            U_OrderNumber = order.OrderNumber,
            DocumentLines = documentLines
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        var httpContent = new StringContent(json, Encoding.UTF8, "application/json");

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "Orders");
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Content = httpContent;

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "Orders");
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to create sales order in SAP: {StatusCode} - {Error}", response.StatusCode, errorContent);
            var sapError = ExtractSAPErrorMessage(errorContent);
            throw new Exception(sapError ?? $"Failed to create sales order: {response.StatusCode} - {errorContent}");
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        var sapOrder = JsonSerializer.Deserialize<SAPSalesOrder>(responseContent);

        _logger.LogInformation("Sales order created in SAP with DocEntry: {DocEntry}, DocNum: {DocNum}",
            sapOrder?.DocEntry, sapOrder?.DocNum);

        return sapOrder ?? throw new Exception("Failed to deserialize created sales order from SAP");
    }

    public async Task WarmSalesOrderLineSapUomsAsync(
        IEnumerable<(string? ItemCode, string? RequestedUomCode)> lines,
        CancellationToken cancellationToken = default)
    {
        // The resolver already persists what it resolves and skips what is stored, so warming is
        // just a resolution nobody is waiting on. Deliberately not marked interactive.
        await ResolveSalesOrderLineSapUomsAsync(lines, cancellationToken);
    }

    private async Task<Dictionary<string, (string? UoMCode, int? UoMEntry)>> ResolveSalesOrderLineSapUomsAsync(
        IEnumerable<(string? ItemCode, string? RequestedUomCode)> lines,
        CancellationToken cancellationToken)
    {
        var normalizedLines = lines
            .Select(line => (
                ItemCode: UomQuantityValidation.NormalizeItemCode(line.ItemCode),
                RequestedUomCode: NormalizeSapUomIdentifier(line.RequestedUomCode)))
            .Where(line => !string.IsNullOrWhiteSpace(line.ItemCode))
            .ToList();

        var itemCodes = normalizedLines
            .Select(line => line.ItemCode!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var resolvedUoms = new Dictionary<string, (string? UoMCode, int? UoMEntry)>(StringComparer.OrdinalIgnoreCase);
        if (itemCodes.Count == 0)
        {
            return resolvedUoms;
        }

        // Resolution depends on both the item and the UoM the line asked for, so the cache is keyed
        // on the pair. Anything already cached costs no SAP round-trip at all; only the remainder
        // reaches the item master and the OINV/INV1 history scan below.
        var uncachedItemCodes = new List<string>();
        foreach (var itemCode in itemCodes)
        {
            var requestedUomCode = RequestedUomCodeFor(normalizedLines, itemCode);
            if (_memoryCache.TryGetValue(
                    BuildSalesOrderLineSapUomCacheKey(itemCode, requestedUomCode),
                    out (string? UoMCode, int? UoMEntry) cachedUom))
            {
                resolvedUoms[itemCode] = cachedUom;
                continue;
            }

            uncachedItemCodes.Add(itemCode);
        }

        if (uncachedItemCodes.Count == 0)
        {
            return resolvedUoms;
        }

        // Anything this process has not seen since it started may still have been resolved by an
        // earlier run or another node. The durable store costs one local query; the SAP path below
        // costs several SQLQueries round-trips per batch, each queued behind every other SAP call
        // in flight, and that is what made approvals take minutes rather than seconds.
        var storedUoms = await _itemUomMappingStore.GetAsync(
            uncachedItemCodes
                .Select(itemCode => SapItemUomKey.For(itemCode, RequestedUomCodeFor(normalizedLines, itemCode)))
                .ToList(),
            cancellationToken);

        var unstoredItemCodes = new List<string>();
        foreach (var itemCode in uncachedItemCodes)
        {
            var requestedUomCode = RequestedUomCodeFor(normalizedLines, itemCode);
            if (storedUoms.TryGetValue(SapItemUomKey.For(itemCode, requestedUomCode), out var storedUom))
            {
                var restored = (storedUom.UoMCode, (int?)storedUom.UoMEntry);
                resolvedUoms[itemCode] = restored;
                CacheSalesOrderLineSapUom(itemCode, requestedUomCode, restored);
                continue;
            }

            unstoredItemCodes.Add(itemCode);
        }

        if (unstoredItemCodes.Count == 0)
        {
            return resolvedUoms;
        }

        itemCodes = unstoredItemCodes;

        // Collected rather than written per item so the whole approval pays one local round-trip.
        var newlyResolved = new List<(SapItemUomKey Key, string? UoMCode, int UoMEntry)>();

        var itemUnitsByCode = await GetSalesOrderLineItemUnitsAsync(itemCodes, cancellationToken);
        var invoiceCandidatesByItemCode = await TryGetSalesOrderLineSapUomHistoryCandidatesAsync(
            itemCodes,
            "OINV",
            "INV1",
            "invoice",
            cancellationToken);

        var unresolvedItemCodes = new List<string>();

        foreach (var itemCode in itemCodes)
        {
            var requestedUomCode = RequestedUomCodeFor(normalizedLines, itemCode);
            itemUnitsByCode.TryGetValue(itemCode, out var itemUnits);
            invoiceCandidatesByItemCode.TryGetValue(itemCode, out var candidates);

            var match = MatchSalesOrderLineSapUomCandidate(candidates ?? [], requestedUomCode, itemUnits.SalesUnit, itemUnits.InventoryUom);
            if (match.UoMEntry.HasValue)
            {
                resolvedUoms[itemCode] = match;
                RecordResolvedUom(itemCode, requestedUomCode, match);
                continue;
            }

            unresolvedItemCodes.Add(itemCode);
        }

        if (unresolvedItemCodes.Count > 0)
        {
            var salesOrderCandidatesByItemCode = await TryGetSalesOrderLineSapUomHistoryCandidatesAsync(
                unresolvedItemCodes,
                "ORDR",
                "RDR1",
                "sales-order",
                cancellationToken);

            foreach (var itemCode in unresolvedItemCodes)
            {
                var requestedUomCode = RequestedUomCodeFor(normalizedLines, itemCode);
                itemUnitsByCode.TryGetValue(itemCode, out var itemUnits);
                salesOrderCandidatesByItemCode.TryGetValue(itemCode, out var candidates);

                var match = MatchSalesOrderLineSapUomCandidate(candidates ?? [], requestedUomCode, itemUnits.SalesUnit, itemUnits.InventoryUom);
                var resolved = match.UoMEntry.HasValue
                    ? match
                    : ResolveSalesOrderSapUomFallback(itemUnits.SalesUnit, itemUnits.InventoryUom, requestedUomCode);

                resolvedUoms[itemCode] = resolved;
                RecordResolvedUom(itemCode, requestedUomCode, resolved);
            }
        }

        await _itemUomMappingStore.SaveAsync(newlyResolved, cancellationToken);

        return resolvedUoms;

        // Mirrors CacheSalesOrderLineSapUom's rule: only a resolution that produced a UoMEntry is
        // kept. Storing a miss would keep posts on the fallback unit long after the item master is
        // corrected — and unlike the in-process cache, a stored miss would outlive a restart.
        void RecordResolvedUom(string itemCode, string? requestedUomCode, (string? UoMCode, int? UoMEntry) resolved)
        {
            CacheSalesOrderLineSapUom(itemCode, requestedUomCode, resolved);

            if (resolved.UoMEntry.HasValue)
            {
                newlyResolved.Add((
                    SapItemUomKey.For(itemCode, requestedUomCode),
                    resolved.UoMCode,
                    resolved.UoMEntry.Value));
            }
        }
    }

    private static string? RequestedUomCodeFor(
        List<(string? ItemCode, string? RequestedUomCode)> normalizedLines,
        string itemCode)
        => normalizedLines
            .First(line => string.Equals(line.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase))
            .RequestedUomCode;

    private static string BuildSalesOrderLineSapUomCacheKey(string itemCode, string? requestedUomCode)
        => $"{SalesOrderLineSapUomCacheKeyPrefix}{itemCode.ToUpperInvariant()}|{requestedUomCode?.ToUpperInvariant() ?? string.Empty}";

    /// <summary>
    /// Caches a resolved line UoM. Only resolutions that produced a UoMEntry are stored: an
    /// unresolved item means the item master or its document history is incomplete, and caching
    /// that would keep posts failing for the whole cache lifetime after the data is corrected.
    /// </summary>
    private void CacheSalesOrderLineSapUom(
        string itemCode,
        string? requestedUomCode,
        (string? UoMCode, int? UoMEntry) resolved)
    {
        if (!resolved.UoMEntry.HasValue)
        {
            return;
        }

        _memoryCache.Set(
            BuildSalesOrderLineSapUomCacheKey(itemCode, requestedUomCode),
            resolved,
            SalesOrderLineSapUomCacheLifetime);
    }

    private async Task<Dictionary<string, (string? SalesUnit, string? InventoryUom)>> GetSalesOrderLineItemUnitsAsync(
        List<string> itemCodes,
        CancellationToken cancellationToken)
    {
        try
        {
            var items = await GetStockItemsByCodesAsync(itemCodes, cancellationToken);
            return items
                .Where(item => !string.IsNullOrWhiteSpace(item.ItemCode))
                .GroupBy(item => item.ItemCode!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => (
                        SalesUnit: NormalizeSapUomIdentifier(group.First().SalesUnit),
                        InventoryUom: NormalizeSapUomIdentifier(group.First().InventoryUOM)),
                    StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to batch resolve SAP item units for sales order lines");
            return new Dictionary<string, (string? SalesUnit, string? InventoryUom)>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task<Dictionary<string, List<(string? UoMCode, int? UoMEntry)>>> TryGetSalesOrderLineSapUomHistoryCandidatesAsync(
        List<string> itemCodes,
        string headerTable,
        string lineTable,
        string sourceName,
        CancellationToken cancellationToken)
    {
        var candidatesByItemCode = new Dictionary<string, List<(string? UoMCode, int? UoMEntry)>>(StringComparer.OrdinalIgnoreCase);
        if (itemCodes.Count == 0)
        {
            return candidatesByItemCode;
        }

        var sqlText = BuildSalesOrderLineUomHistorySql(headerTable, lineTable);

        // One object per source table, for good. The statement no longer carries the item codes, so
        // two approvals resolving UoMs at the same moment share it without contending: each binds its
        // own values on its own request, and neither can see the other's rows.
        var queryCode =
            $"SO_UOM_{sourceName.Replace("-", string.Empty, StringComparison.OrdinalIgnoreCase).ToUpperInvariant()}";

        foreach (var batch in itemCodes.Chunk(UomHistorySlotCount))
        {
            try
            {
                await EnsureSqlQueryAsync(
                    queryCode,
                    $"Sales order UoM from {sourceName} history",
                    sqlText,
                    cancellationToken);

                var batchCandidates = await GetSalesOrderLineSapUomCandidatesAsync(
                    queryCode,
                    BuildSqlParameterQueryString(BuildSalesOrderLineUomHistoryParameters(batch)),
                    cancellationToken);
                foreach (var (itemCode, candidates) in batchCandidates)
                {
                    if (!candidatesByItemCode.TryGetValue(itemCode, out var existingCandidates))
                    {
                        candidatesByItemCode[itemCode] = candidates;
                        continue;
                    }

                    foreach (var candidate in candidates)
                    {
                        if (!existingCandidates.Contains(candidate))
                        {
                            existingCandidates.Add(candidate);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to batch resolve canonical SAP UoMs from {SourceName} history for {ItemCount} sales order item(s)",
                    sourceName,
                    batch.Length);
            }
        }

        return candidatesByItemCode;
    }

    private async Task<Dictionary<string, List<(string? UoMCode, int? UoMEntry)>>> GetSalesOrderLineSapUomCandidatesAsync(
        string queryCode,
        string parameterQuery,
        CancellationToken cancellationToken)
    {
        var url = $"SQLQueries('{queryCode}')/List?{parameterQuery}".TrimEnd('?', '&');

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("Prefer", "odata.maxpagesize=1000");
            return request;
        }

        var currentSession = _sessionId;
        var response = await SendSapRequestWithTransientRetryAsync(
            _httpClient,
            CreateRequest,
            HttpCompletionOption.ResponseContentRead,
            $"resolve item UoM candidates via SQL query '{queryCode}'",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response.Dispose();

            response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"resolve item UoM candidates via SQL query '{queryCode}' after SAP re-authentication",
                cancellationToken);
        }

        using var responseOwner = response;
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogDebug(
                "SAP UoM history query {QueryCode} returned no matching rows",
                queryCode);
            return new Dictionary<string, List<(string? UoMCode, int? UoMEntry)>>(StringComparer.OrdinalIgnoreCase);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new SapReadFailedException(response.StatusCode, $"Failed to resolve item UoM via SQL query: {response.StatusCode} - {errorContent}");
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(responseContent);
        if (!document.RootElement.TryGetProperty("value", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return new Dictionary<string, List<(string? UoMCode, int? UoMEntry)>>(StringComparer.OrdinalIgnoreCase);
        }

        var candidatesByItemCode = new Dictionary<string, List<(string? UoMCode, int? UoMEntry)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.EnumerateArray())
        {
            var itemCode = NormalizeSapUomIdentifier(GetSqlString(row, "ItemCode"));
            var candidate = (
                UoMCode: NormalizeSapUomIdentifier(GetSqlString(row, "UoMCode")),
                UoMEntry: GetSqlInt32(row, "UoMEntry"));

            if (string.IsNullOrWhiteSpace(itemCode) || string.IsNullOrWhiteSpace(candidate.UoMCode))
            {
                continue;
            }

            if (!candidatesByItemCode.TryGetValue(itemCode, out var candidates))
            {
                candidates = [];
                candidatesByItemCode[itemCode] = candidates;
            }

            if (!candidates.Contains(candidate))
            {
                candidates.Add(candidate);
            }
        }

        return candidatesByItemCode;
    }

    private static (string? UoMCode, int? UoMEntry) MatchSalesOrderLineSapUomCandidate(
        List<(string? UoMCode, int? UoMEntry)> candidates,
        string? requestedUomCode,
        string? salesUnit,
        string? inventoryUom)
    {
        if (candidates.Count == 0)
        {
            return ResolveSalesOrderSapUomFallback(salesUnit, inventoryUom, requestedUomCode);
        }

        var exactRequestedMatch = candidates.FirstOrDefault(candidate =>
            !string.IsNullOrWhiteSpace(candidate.UoMCode)
            && string.Equals(candidate.UoMCode, requestedUomCode, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(exactRequestedMatch.UoMCode))
        {
            return EnsureSalesOrderSapUomEntry(exactRequestedMatch);
        }

        var itemMasterCodeMatch = candidates.FirstOrDefault(candidate =>
            !string.IsNullOrWhiteSpace(candidate.UoMCode)
            && (string.Equals(candidate.UoMCode, salesUnit, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.UoMCode, inventoryUom, StringComparison.OrdinalIgnoreCase)));
        if (!string.IsNullOrWhiteSpace(itemMasterCodeMatch.UoMCode))
        {
            return EnsureSalesOrderSapUomEntry(itemMasterCodeMatch);
        }

        var requestedMatchesDisplayUnit =
            string.IsNullOrWhiteSpace(requestedUomCode)
            || string.Equals(requestedUomCode, salesUnit, StringComparison.OrdinalIgnoreCase)
            || string.Equals(requestedUomCode, inventoryUom, StringComparison.OrdinalIgnoreCase);
        if (requestedMatchesDisplayUnit)
        {
            return EnsureSalesOrderSapUomEntry(candidates[0]);
        }

        return candidates.Count == 1
            ? EnsureSalesOrderSapUomEntry(candidates[0])
            : ResolveSalesOrderSapUomFallback(salesUnit, inventoryUom, requestedUomCode);
    }

    private static (string? UoMCode, int? UoMEntry) EnsureSalesOrderSapUomEntry((string? UoMCode, int? UoMEntry) sapUom)
        => sapUom.UoMEntry.HasValue
            ? sapUom
            : ResolveSalesOrderSapUomFallback(sapUom.UoMCode);

    private static (string? UoMCode, int? UoMEntry) ResolveSalesOrderSapUomFallback(params string?[] uomCodes)
    {
        foreach (var uomCode in uomCodes)
        {
            var resolvedUom = ResolveKnownSalesOrderSapUom(uomCode);
            if (!string.IsNullOrWhiteSpace(resolvedUom.UoMCode) || resolvedUom.UoMEntry.HasValue)
            {
                return resolvedUom;
            }
        }

        return (null, null);
    }

    private static (string? UoMCode, int? UoMEntry) ResolveKnownSalesOrderSapUom(string? uomCode)
    {
        var normalizedUomCode = NormalizeSapUomIdentifier(uomCode);
        if (string.IsNullOrWhiteSpace(normalizedUomCode))
        {
            return (null, null);
        }

        if (string.Equals(normalizedUomCode, "EA", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedUomCode, "Each", StringComparison.OrdinalIgnoreCase))
        {
            return ("EA", 3);
        }

        if (string.Equals(normalizedUomCode, "Kg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedUomCode, "Kilogram", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedUomCode, "Kilograms", StringComparison.OrdinalIgnoreCase))
        {
            return ("Kg", 1);
        }

        if (string.Equals(normalizedUomCode, "Ltr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedUomCode, "Litre", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedUomCode, "Liter", StringComparison.OrdinalIgnoreCase))
        {
            return ("Ltr", 2);
        }

        return (normalizedUomCode, null);
    }

    /// <summary>
    /// Item codes bound per call rather than interpolated, under a statement whose text never moves.
    /// </summary>
    /// <remarks>
    /// The interpolated <c>IN</c> list made this statement unique to the exact set of item codes a
    /// batch happened to carry, so — content-addressed — every novel combination of lines left a
    /// permanent SAP query object behind. Order postings supply that combination, which made this the
    /// highest-rate of the remaining OUQR leaks.
    ///
    /// <para>
    /// A parameter cannot carry an <c>IN</c> list: <c>IN (:codes)</c> binds the comma-separated value
    /// as one literal and matches nothing, silently. What is left is a fixed number of single-value
    /// slots, OR'd — the spelling already proven accepted for the batch search's three cased terms.
    /// The width is fixed at <see cref="UomHistorySlotCount"/> and short batches bind the surplus to
    /// a value no item code can equal, because a width that tracked the batch size would put the
    /// shape back in the text and leak one object per distinct line count.
    /// </para>
    /// </remarks>
    private static string BuildSalesOrderLineUomHistorySql(string headerTable, string lineTable)
        => $@"SELECT
    T1.""ItemCode"" AS ""ItemCode"",
    T1.""UomCode"" AS ""UoMCode"",
    T1.""UomEntry"" AS ""UoMEntry""
FROM {headerTable} T0
INNER JOIN {lineTable} T1 ON T0.""DocEntry"" = T1.""DocEntry""
WHERE ({BuildSalesOrderLineUomHistoryItemPredicate()})
  AND T0.""CANCELED"" = 'N'
  AND T1.""UomCode"" IS NOT NULL
  AND T1.""UomCode"" <> ''
ORDER BY T0.""DocDate"" DESC, T0.""DocEntry"" DESC";

    /// <summary>
    /// How many item codes one UoM-history call carries. Changing this changes the statement, so both
    /// source statements are re-created once under their existing codes and the old text is repaired
    /// in place — it does not add objects.
    /// </summary>
    internal const int UomHistorySlotCount = 40;

    private static string BuildSalesOrderLineUomHistoryItemPredicate()
        => string.Join(
            " OR ",
            Enumerable
                .Range(1, UomHistorySlotCount)
                .Select(slot => $@"T1.""ItemCode"" = :{UomHistorySlotName(slot)}"));

    private static string UomHistorySlotName(int slot) => $"i{slot:D2}";

    /// <summary>
    /// Binds one batch across the fixed slot count, padding the surplus with a value no item code can
    /// equal so a short batch matches exactly what a full one would.
    /// </summary>
    internal static Dictionary<string, string> BuildSalesOrderLineUomHistoryParameters(
        IReadOnlyList<string> batch)
    {
        var parameters = new Dictionary<string, string>(UomHistorySlotCount);
        for (var slot = 1; slot <= UomHistorySlotCount; slot++)
        {
            parameters[UomHistorySlotName(slot)] = slot <= batch.Count ? batch[slot - 1] : string.Empty;
        }

        return parameters;
    }

    private static string? NormalizeSapUomIdentifier(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? GetSqlString(JsonElement row, string propertyName)
        => row.TryGetProperty(propertyName, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString()
            : null;

    private static int? GetSqlInt32(JsonElement row, string propertyName)
    {
        if (!row.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.TryGetInt32(out var intValue))
        {
            return intValue;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out intValue))
        {
            return intValue;
        }

        return null;
    }

    private static decimal? GetSqlDecimal(JsonElement row, string propertyName)
    {
        if (!row.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.TryGetDecimal(out var decimalValue))
        {
            return decimalValue;
        }

        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out decimalValue))
        {
            return decimalValue;
        }

        return null;
    }

    /// <summary>
    /// Resolves several U_OrderNumber values in one pass, keyed by order number.
    /// </summary>
    /// <remarks>
    /// One filter of ORed equalities rather than one request each: U_OrderNumber is unindexed, so
    /// the cost here is the scan of ORDR, and a batch pays for one scan instead of N. Chunked
    /// because the whole filter travels in the URL. As with the single-order probe there is no
    /// $orderby — sorting on the UDF would make HANA materialise and order the matched set — so
    /// duplicates are resolved client-side by taking the highest DocEntry per order number.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, SAPSalesOrder>> GetSalesOrdersByOrderNumbersAsync(
        IEnumerable<string> orderNumbers,
        CancellationToken cancellationToken = default)
    {
        var wanted = orderNumbers
            .Where(orderNumber => !string.IsNullOrWhiteSpace(orderNumber))
            .Select(orderNumber => orderNumber.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var resolved = new Dictionary<string, SAPSalesOrder>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
        {
            return resolved;
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        foreach (var chunk in wanted.Chunk(OrderNumberProbeChunkSize))
        {
            var filter = string.Join(
                " or ",
                chunk.Select(orderNumber => $"U_OrderNumber eq '{SanitizeODataValue(orderNumber)}'"));

            var url = $"Orders?$filter=({filter}) and Cancelled eq 'tNO'"
                + $"&$top={chunk.Length * DuplicateOrderProbePageSize}"
                + "&$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocTotal,DocCurrency,U_OrderNumber";

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                request.Headers.Add("Prefer", $"odata.maxpagesize={chunk.Length * DuplicateOrderProbePageSize}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return request;
            }

            var currentSession = _sessionId;
            var response = await SendSapRequestWithTransientRetryAsync(
                _httpClient,
                CreateRequest,
                HttpCompletionOption.ResponseContentRead,
                $"resolve {chunk.Length} sales order number(s) by U_OrderNumber",
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response.Dispose();
                response = await SendSapRequestWithTransientRetryAsync(
                    _httpClient,
                    CreateRequest,
                    HttpCompletionOption.ResponseContentRead,
                    "resolve sales order numbers by U_OrderNumber after SAP re-authentication",
                    cancellationToken);
            }

            using var responseOwner = response;

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError(
                    "Failed to resolve sales orders by U_OrderNumber: {StatusCode} - {Error}",
                    response.StatusCode,
                    errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to resolve sales orders by U_OrderNumber: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var matches = JsonSerializer.Deserialize<SAPResponse<SAPSalesOrder>>(content)?.Value ?? [];

            foreach (var match in matches)
            {
                if (string.IsNullOrWhiteSpace(match.U_OrderNumber))
                {
                    continue;
                }

                var key = match.U_OrderNumber.Trim();

                // Highest DocEntry wins, matching the single-order probe: U_OrderNumber is meant to
                // be unique, so more than one match means SAP already holds duplicates.
                if (!resolved.TryGetValue(key, out var existing) || match.DocEntry > existing.DocEntry)
                {
                    resolved[key] = match;
                }
            }
        }

        _logger.LogInformation(
            "Resolved {ResolvedCount} of {RequestedCount} sales order number(s) in SAP across {ChunkCount} request(s)",
            resolved.Count,
            wanted.Count,
            (wanted.Count + OrderNumberProbeChunkSize - 1) / OrderNumberProbeChunkSize);

        return resolved;
    }

    public async Task<SAPSalesOrder?> GetSalesOrderByOrderNumberAsync(
        string orderNumber,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        // Query the Orders entity directly by the U_OrderNumber UDF (mirrors GetQuotationByOrderNumberAsync).
        // Do NOT use SQLQueries('...')/List with a SqlText body here: the Service Layer executes the
        // stored query text and ignores SqlText on /List, which silently broke this duplicate check
        // and allowed the same local order to be posted to SAP twice.
        //
        // No $orderby: U_OrderNumber is an unindexed UDF, so HANA already scans ORDR to evaluate the
        // filter, and a server-side sort forces it to materialise and order the whole matched set
        // before applying $top. That sort dominated approval latency (minutes per order). We take a
        // small page instead and pick the highest DocEntry client-side, which preserves the
        // "latest document wins" semantics for any realistic number of matches — this is meant to be
        // a unique key, so the expected result count is 0 or 1.
        var safeValue = SanitizeODataValue(orderNumber);
        var url = $"Orders?$filter=U_OrderNumber eq '{safeValue}' and Cancelled eq 'tNO'&$top={DuplicateOrderProbePageSize}&$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocTotal,DocCurrency,U_OrderNumber";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={DuplicateOrderProbePageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={DuplicateOrderProbePageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to check sales order by U_OrderNumber '{OrderNumber}': {StatusCode} - {Error}", orderNumber, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to check sales order by U_OrderNumber: {response.StatusCode} - {errorContent}");
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPSalesOrder>>(responseContent);
        var matches = result?.Value ?? [];
        var existingOrder = matches.OrderByDescending(o => o.DocEntry).FirstOrDefault();

        if (matches.Count > 1)
        {
            _logger.LogWarning(
                "Found {MatchCount} non-cancelled SAP sales orders sharing U_OrderNumber '{OrderNumber}'. Using the highest DocEntry={DocEntry}. This indicates existing duplicates in SAP.",
                matches.Count,
                orderNumber,
                existingOrder?.DocEntry);
        }
        else if (existingOrder is null)
        {
            _logger.LogDebug(
                "Sales order with U_OrderNumber '{OrderNumber}' was not found in SAP during duplicate check",
                orderNumber);
        }

        return existingOrder;
    }

    #endregion

    #region Credit Note (Credit Memo) Operations

    public async Task<List<SAPCreditNote>> GetCreditNotesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"CreditNotes?{CreditNoteSelect}&$orderby=DocEntry desc&$top=100";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", "odata.maxpagesize=100");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", "odata.maxpagesize=100");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get credit notes: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get credit notes: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPCreditNote>>(content);

        return result?.Value ?? new List<SAPCreditNote>();
    }

    public async Task<List<SAPCreditNote>> GetPagedCreditNotesAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var skip = (page - 1) * pageSize;
        var url = $"CreditNotes?{CreditNoteSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get paged credit notes: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get paged credit notes: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPCreditNote>>(content);

        return result?.Value ?? new List<SAPCreditNote>();
    }

    public async Task<SAPCreditNote?> GetCreditNoteByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"CreditNotes({docEntry})?{CreditNoteSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get credit note {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get credit note: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<SAPCreditNote>(content);
    }

    public async Task<SAPCreditNote?> GetCreditNoteByDocNumAsync(int docNum, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filter = $"$filter=DocNum eq {docNum}";
        var url = $"CreditNotes?{filter}&{CreditNoteSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get credit note by DocNum {DocNum}: {StatusCode} - {Error}", docNum, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get credit note: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPCreditNote>>(content);

        return result?.Value?.FirstOrDefault();
    }

    public async Task<List<SAPCreditNote>> GetCreditNotesByCustomerAsync(string cardCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        return await ReadDocumentPagesAsync<SAPCreditNote>(
            "CreditNotes",
            $"CardCode eq '{SanitizeODataValue(cardCode)}'",
            CreditNoteSelect,
            $"get credit notes for customer {cardCode}",
            cancellationToken);
    }


    public async Task<List<SAPCreditNote>> GetCreditNotesByCustomerAsync(string cardCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        var safeCardCode = SanitizeODataValue(cardCode);
        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");

        var creditNotes = await ReadCreditNotePagesAsync(
            $"CardCode eq '{safeCardCode}' and DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'",
            $"customer {cardCode} between {fromDateStr} and {toDateStr}",
            cancellationToken);

        _logger.LogInformation("Retrieved {Count} credit notes for customer {CardCode} between {From} and {To}",
            creditNotes.Count, cardCode, fromDateStr, toDateStr);
        return creditNotes;
    }

    public async Task<List<SAPCreditNote>> GetCreditNotesByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        return await ReadCreditNotePagesAsync(
            $"DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'",
            $"document date {fromDateStr} to {toDateStr}",
            cancellationToken);
    }

    public async Task<List<SAPCreditNote>> GetCreditNotesByCustomersAsync(
        IEnumerable<string> cardCodes,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        var codes = cardCodes
            .Where(cardCode => !string.IsNullOrWhiteSpace(cardCode))
            .Select(cardCode => cardCode.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(cardCode => cardCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return [];
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var creditNotes = new List<SAPCreditNote>();

        foreach (var chunk in codes.Chunk(CustomerFilterChunkSize))
        {
            var customerFilter = string.Join(
                " or ",
                chunk.Select(cardCode => $"CardCode eq '{SanitizeODataValue(cardCode)}'"));

            creditNotes.AddRange(await ReadDocumentPagesAsync<SAPCreditNote>(
                "CreditNotes",
                $"({customerFilter}) and DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'",
                CreditNoteSelect,
                $"get credit notes for {chunk.Length} customer(s) between {fromDateStr} and {toDateStr}",
                cancellationToken,
                NoDocumentListCeiling));
        }

        _logger.LogInformation(
            "Read {CreditNoteCount} credit note(s) for {CustomerCount} customer(s) between {From} and {To}",
            creditNotes.Count,
            codes.Count,
            fromDateStr,
            toDateStr);

        return creditNotes;
    }

    public async Task<List<SAPCreditNote>> GetCreditNoteVersionsUpdatedSinceAsync(
        DateTime fromUpdateDate,
        DateTime toUpdateDate,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var fromDateStr = fromUpdateDate.ToString("yyyy-MM-dd");
        var toDateStr = toUpdateDate.ToString("yyyy-MM-dd");
        return await ReadDocumentPagesAsync<SAPCreditNote>(
            "CreditNotes",
            $"UpdateDate ge '{fromDateStr}' and UpdateDate le '{toDateStr}'",
            CreditNoteVersionSelect,
            $"get credit-note versions by update date {fromDateStr} to {toDateStr}",
            cancellationToken,
            NoDocumentListCeiling);
    }

    public async Task<List<SAPCreditNote>> GetCreditNotesByDocEntriesAsync(
        IEnumerable<int> docEntries,
        CancellationToken cancellationToken = default)
    {
        var entries = docEntries.Where(docEntry => docEntry > 0).Distinct().Order().ToList();
        if (entries.Count == 0)
        {
            return [];
        }

        var creditNotes = new List<SAPCreditNote>();
        foreach (var chunk in entries.Chunk(CreditNoteDocEntryChunkSize))
        {
            creditNotes.AddRange(await ReadCreditNotePagesAsync(
                string.Join(" or ", chunk.Select(docEntry => $"DocEntry eq {docEntry}")),
                $"{chunk.Length} DocEntr{(chunk.Length == 1 ? "y" : "ies")}",
                cancellationToken));
        }

        return creditNotes;
    }

    public async Task<DateTime?> GetEarliestCreditNoteDateAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;
        const string url = "CreditNotes?$select=DocDate&$orderby=DocDate asc&$top=1";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            using var retryRequest = new HttpRequestMessage(HttpMethod.Get, url);
            retryRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            retryRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var retryResponse = await _httpClient.SendAsync(retryRequest, cancellationToken);
            return await ReadEarliestCreditNoteDateAsync(retryResponse, cancellationToken);
        }

        return await ReadEarliestCreditNoteDateAsync(response, cancellationToken);
    }

    private static async Task<DateTime?> ReadEarliestCreditNoteDateAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new Exception(
                $"Failed to determine the earliest credit-note date: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(content);
        var value = document.RootElement.GetProperty("value");
        if (value.GetArrayLength() == 0 ||
            !value[0].TryGetProperty("DocDate", out var docDateElement) ||
            !DateTime.TryParse(
                docDateElement.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var docDate))
        {
            return null;
        }

        return DateTime.SpecifyKind(docDate.Date, DateTimeKind.Utc);
    }

    /// <summary>
    /// Walks a filtered credit-note list in 500-row pages.
    /// </summary>
    /// <remarks>
    /// This used to be a hand-rolled loop that asked for <c>$top=500</c> but sent no
    /// <c>Prefer: odata.maxpagesize</c>, so the Service Layer answered with its default page of
    /// about 20 rows and the loop needed a round trip — full nested DocumentLines and all — for
    /// every twenty credit notes. Sharing the document pager fixes the page size and picks up its
    /// transient retry. The row ceiling is lifted here because every caller's filter is already
    /// bounded by a date range, and the projection backfill reads a month at a time: truncating at
    /// 2,000 would silently drop the tail of a busy month rather than catch a runaway query.
    /// </remarks>
    private async Task<List<SAPCreditNote>> ReadCreditNotePagesAsync(
        string filter,
        string description,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var creditNotes = await ReadDocumentPagesAsync<SAPCreditNote>(
            "CreditNotes",
            filter,
            CreditNoteSelect,
            $"get credit notes by {description}",
            cancellationToken,
            NoDocumentListCeiling);

        // Debug: the projection sweep runs this every two minutes over a rolling window, so it is a
        // line per poll saying the same window still holds the same rows — 273 of them in a
        // production day. What is worth reporting is the projection moving, which the sync service
        // says once, and only when it does.
        _logger.LogDebug(
            "Retrieved {Count} credit notes by {Description}",
            creditNotes.Count,
            description);
        return creditNotes;
    }

    public async Task<List<SAPCreditNote>> GetCreditNotesByInvoiceAsync(int invoiceDocEntry, CancellationToken cancellationToken = default)
    {
        // Always empty. Service Layer cannot be asked which credit notes are based on an invoice:
        // BaseEntry and BaseType live on the lines, and
        // CreditNotes?$filter=DocumentLines/any(d: d/BaseEntry eq N and d/BaseType eq 13) answers 400,
        // code 201 "Invalid symbol in the filter condition" (KEFALOS_USD_NEW2, 2026-09-11). Callers fall
        // back to the local database, which holds only credit notes raised through this app.
        //
        // So never use this to decide what an invoice has already been credited. SAP's own record of
        // that is each invoice line's RemainingOpenQuantity, which CreateFromInvoiceAsync reads.
        _logger.LogDebug("GetCreditNotesByInvoiceAsync called for invoice {DocEntry} - returning empty list (relationship tracked locally)", invoiceDocEntry);
        return new List<SAPCreditNote>();
    }

    public async Task<int> GetCreditNotesCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filters = new List<string>();
        if (!string.IsNullOrEmpty(cardCode))
            filters.Add($"CardCode eq '{SanitizeODataValue(cardCode)}'");
        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");
        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");

        var url = "CreditNotes/$count";
        if (filters.Count > 0)
            url += "?$filter=" + string.Join(" and ", filters);

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to get credit notes count, returning 0");
            return 0;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (int.TryParse(content.Trim(), out var count))
            return count;

        return 0;
    }

    public async Task<SAPCreditNote?> GetCreditNoteByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        // NumAtCard rather than a UDF, deliberately. U_Van_saleorder is declared on the shared
        // Document type in $metadata, which cannot tell us whether ORIN actually carries the column
        // — and finding out the hard way would break every credit note this system raises.
        // NumAtCard is a standard marketing-document field, present on every one of them, and this
        // system writes nothing else into it.
        var safeValue = SanitizeODataValue(reference);
        var url = $"CreditNotes?$filter=NumAtCard eq '{safeValue}' and Cancelled eq 'tNO'&$orderby=DocEntry desc&$top=1"
            + "&$select=DocEntry,DocNum,DocDate,DocDueDate,CardCode,CardName,NumAtCard,Comments,DocTotal,VatSum,DocCurrency,Cancelled";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError(
                "Failed to check credit note by NumAtCard '{Reference}': {StatusCode} - {Error}",
                reference, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to check credit note by reference: {response.StatusCode} - {errorContent}");
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPCreditNote>>(responseContent);
        return result?.Value?.FirstOrDefault();
    }

    public async Task<SAPCreditNote> CreateCreditNoteAsync(CreateCreditNoteRequest request, CancellationToken cancellationToken = default)
    {
        await BeforeSendAsync(EnsureAuthenticatedAsync(cancellationToken));
        var currentSession = _sessionId;

        _logger.LogInformation("Creating credit note in SAP for customer {CardCode}", request.CardCode);

        var selectionErrors = request.Lines?
            .SelectMany((line, index) => DescribeIncompleteLineSelection(
                index,
                line.ItemCode,
                line.Quantity,
                line.BatchNumbers?.Select(b => (b.BatchNumber, b.Quantity)),
                line.SerialNumbers?.Select(s => s.InternalSerialNumber)))
            .ToList();
        if (selectionErrors is { Count: > 0 })
        {
            throw new ArgumentException(string.Join("; ", selectionErrors));
        }

        // Determine if we should create based on invoice (with BaseEntry/BaseType)
        var isFromInvoice = request.OriginalInvoiceDocEntry.HasValue && request.OriginalInvoiceDocEntry > 0;

        // Posted today unless the caller names a day — a van, shop or vending credit is booked on its
        // invoice's day. Only the posting date moves: the document date is then stated as today, so it
        // stays the day the credit was actually raised whatever SAP would default it to, and the due
        // date never falls before the posting date, which SAP refuses.
        var today = DateOnly.FromDateTime(DateTime.Now);
        var postingDate = request.PostingDate ?? today;
        var docDate = FormatSapDocumentDate(postingDate);
        var docDueDate = FormatSapDocumentDate(postingDate > today ? postingDate : today);
        var taxDate = request.PostingDate.HasValue ? FormatSapDocumentDate(today) : null;

        object creditNotePayload;

        if (isFromInvoice)
        {
            // Credit note based on an invoice - use BaseEntry and BaseType in document lines
            creditNotePayload = new
            {
                CardCode = request.CardCode,
                DocDate = docDate,
                DocDueDate = docDueDate,
                TaxDate = taxDate,
                Comments = request.Reason ?? request.Comments,
                // The only thing in SAP that identifies this credit note as one particular request's.
                NumAtCard = request.SapReference,
                // How the fiscalisation platform finds the memo of a credit it filed first.
                U_Van_saleorder = request.FiscalReference,
                DocCurrency = CurrencyTaxCodes.IsUsd(request.Currency) ? null : SapCurrencyCodes.ToSapCode(request.Currency!),
                DocumentLines = request.Lines?.Select((line, index) =>
                {
                    // Only include BatchNumbers if there are actual entries. Omitting them does NOT
                    // make SAP take the base invoice's batches: a batch-managed line with none is
                    // refused ("Cannot add row without complete selection of batch/serial numbers"),
                    // so callers copy the invoice's batches onto the line before calling this.
                    var batches = line.BatchNumbers?.Where(b => !string.IsNullOrEmpty(b.BatchNumber)).ToList();
                    var hasBatches = batches != null && batches.Count > 0;

                    // Serial numbers are treated the same way: a return of serial-managed stock
                    // has to name the units coming back, and an omitted list lets SAP take them
                    // from the invoice being credited.
                    var serials = line.SerialNumbers?
                        .Where(s => !string.IsNullOrWhiteSpace(s.InternalSerialNumber))
                        .ToList();
                    var hasSerials = serials != null && serials.Count > 0;

                    return new
                    {
                        LineNum = index,
                        ItemCode = line.ItemCode,
                        ItemDescription = line.ItemDescription,
                        Quantity = line.Quantity,
                        UnitPrice = line.UnitPrice,
                        WarehouseCode = line.WarehouseCode ?? request.RestockWarehouseCode,
                        DiscountPercent = line.DiscountPercent,
                        BaseEntry = request.OriginalInvoiceDocEntry, // Link to original invoice
                        BaseLine = line.OriginalInvoiceLineId ?? index, // Line from original invoice
                        BaseType = 13, // 13 = A/R Invoice
                        // SAP holds the reason on the line, not the header: U_Reasons is a
                        // valid-values UDF on RIN1 and it is what SAP's own return reporting reads.
                        // Omitted when unset so SAP applies the field's own default.
                        U_Reasons = NormalizeReturnReason(line.ReturnReason),
                        BatchNumbers = hasBatches ? batches!.Select(b => new
                        {
                            BatchNumber = b.BatchNumber,
                            Quantity = b.Quantity
                        }).ToList() : null,
                        SerialNumbers = hasSerials ? serials!.Select(s => new
                        {
                            InternalSerialNumber = s.InternalSerialNumber,
                            SystemSerialNumber = s.SystemSerialNumber,
                            Quantity = 1
                        }).ToList() : null
                    };
                }).ToList()
            };
        }
        else
        {
            // Standalone credit note (not based on invoice)
            creditNotePayload = new
            {
                CardCode = request.CardCode,
                DocDate = docDate,
                DocDueDate = docDueDate,
                TaxDate = taxDate,
                Comments = request.Reason ?? request.Comments,
                // The only thing in SAP that identifies this credit note as one particular request's.
                NumAtCard = request.SapReference,
                // How the fiscalisation platform finds the memo of a credit it filed first.
                U_Van_saleorder = request.FiscalReference,
                DocCurrency = CurrencyTaxCodes.IsUsd(request.Currency) ? null : SapCurrencyCodes.ToSapCode(request.Currency!),
                DocumentLines = request.Lines?.Select((line, index) => new
                {
                    LineNum = index,
                    ItemCode = line.ItemCode,
                    ItemDescription = line.ItemDescription,
                    Quantity = line.Quantity,
                    UnitPrice = line.UnitPrice,
                    WarehouseCode = line.WarehouseCode ?? request.RestockWarehouseCode,
                    DiscountPercent = line.DiscountPercent,
                    U_Reasons = NormalizeReturnReason(line.ReturnReason),
                    BatchNumbers = line.BatchNumbers?.Select(b => new
                    {
                        BatchNumber = b.BatchNumber,
                        Quantity = b.Quantity
                    }).ToList(),
                    SerialNumbers = line.SerialNumbers?.Select(s => new
                    {
                        InternalSerialNumber = s.InternalSerialNumber,
                        SystemSerialNumber = s.SystemSerialNumber,
                        Quantity = 1
                    }).ToList()
                }).ToList()
            };
        }

        var json = JsonSerializer.Serialize(creditNotePayload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        _logger.LogInformation("Credit note payload: {Payload}", json);

        var httpContent = new StringContent(json, Encoding.UTF8, "application/json");

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "CreditNotes");
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Content = httpContent;

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await BeforeSendAsync(HandleAuthFailureAsync(currentSession, cancellationToken));

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "CreditNotes");
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to create credit note in SAP: {StatusCode} - {Error}", response.StatusCode, errorContent);

            // Try to extract human-readable error from SAP JSON response
            var sapError = ExtractSAPErrorMessage(errorContent);

            // Whether SAP itself answered, or something in front of it did.
            //
            // The type is the whole point, and it decides more than the wording: a caller that keeps
            // its idempotency claim on an unknown outcome reads this to tell a refusal — nothing was
            // created, hand the claim back so the document can be fixed and re-sent — from a failure
            // that leaves the credit note's existence in doubt. Getting it wrong puts a second credit
            // note, and a second ZIMRA credit receipt, against one return.
            //
            // A SAP error envelope is the evidence SAP answered. A gateway that never reached it
            // returns HTML or nothing, and a request may well have committed behind a 502 from the
            // balancer in front of the six nodes — so those stay a bare Exception, meaning unknown.
            var sapAnswered = sapError is not null;

            // Except an envelope that says SAP could not reach its database: the credit note's
            // existence is as unknown as behind a gateway's 502.
            ThrowIfSapBackendUnreachable("create the credit note", response.StatusCode, sapError);

            if (IsBusinessPartnerDataError(errorContent))
            {
                var businessPartnerMessage =
                    "The customer has corrupted or invalid data in SAP (e.g., broken Discount Group, Payment Terms, "
                    + "addresses, or contacts). Please check and repair this Business Partner's master data in SAP B1. "
                    + $"SAP error: {sapError ?? errorContent}";

                throw sapAnswered
                    ? new SapRequestRejectedException("create the credit note", response.StatusCode, businessPartnerMessage)
                    : new Exception($"Failed to create credit note: {businessPartnerMessage}");
            }

            if (sapAnswered)
            {
                throw new SapRequestRejectedException("create the credit note", response.StatusCode, sapError!);
            }

            throw new Exception($"Failed to create credit note in SAP: {response.StatusCode} - {errorContent}");
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        var creditNote = JsonSerializer.Deserialize<SAPCreditNote>(responseContent);

        _logger.LogInformation("Credit note created successfully in SAP with DocEntry: {DocEntry}, DocNum: {DocNum}",
            creditNote?.DocEntry, creditNote?.DocNum);

        return creditNote ?? throw new Exception("Failed to deserialize created credit note from SAP");
    }

    public async Task CancelCreditNoteAsync(int docEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        _logger.LogInformation("Cancelling SAP credit note {DocEntry}", docEntry);

        var url = $"CreditNotes({docEntry})/Cancel";
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to cancel SAP credit note {DocEntry}: {StatusCode} - {Error}",
                docEntry, response.StatusCode, errorContent);
            throw new Exception($"Failed to cancel SAP credit note {docEntry}: {response.StatusCode} - {errorContent}");
        }

        _logger.LogInformation("SAP credit note {DocEntry} cancelled successfully", docEntry);
    }

    /// <summary>
    /// The line table whose <c>U_Reasons</c> field defines the reasons a credit note may carry.
    /// </summary>
    private const string ReturnReasonLineTable = "RIN1";

    /// <summary>The user field, without the <c>U_</c> prefix SAP adds to the column.</summary>
    private const string ReturnReasonFieldName = "Reasons";

    /// <summary>
    /// Trims a reason to what <c>U_Reasons</c> can hold, and turns an unset one into an omitted
    /// field rather than an empty string, so SAP applies the field's own default value.
    /// </summary>
    private static string? NormalizeReturnReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        var trimmed = reason.Trim();
        return trimmed.Length <= 250 ? trimmed : trimmed[..250];
    }

    public Task<IReadOnlyList<SapDocumentLineReason>> GetCreditNoteLineReasonsAsync(CancellationToken cancellationToken = default)
    {
        return ReadLineReasonsAsync(ReturnReasonLineTable, ReturnReasonFieldName, "credit note", cancellationToken);
    }

    /// <summary>
    /// Reads the valid values of a line-level reason user field on one document line table.
    /// </summary>
    /// <remarks>
    /// Parameterised by table because a user field belongs to a table in Business One, not to
    /// documents in general: <c>U_Reasons</c> on <c>RIN1</c> is a different field definition from one
    /// on <c>IGE1</c>, and a company database may define either, both or neither. A table with no
    /// such field returns an empty list rather than failing, because "this document type cannot
    /// carry a reason" is an answer callers act on.
    /// </remarks>
    private async Task<IReadOnlyList<SapDocumentLineReason>> ReadLineReasonsAsync(
        string lineTable,
        string fieldName,
        string what,
        CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        // The field is found by name rather than by FieldID: the same user field is FieldID 5 in the
        // production company database and 6 in the test one, so an id read from either is wrong
        // against the other. Paging matters here too — UserFieldsMD answers 20 rows without a
        // maxpagesize preference, and this company database defines over 700 user fields, so a
        // filtered read that does not page finds nothing and looks like "the field does not exist".
        var filter = Uri.EscapeDataString($"TableName eq '{lineTable}' and Name eq '{fieldName}'");
        var url = $"UserFieldsMD?$select=FieldID,Name,TableName&$filter={filter}";

        var listJson = await GetSapJsonAsync(url, $"{what} reason field", cancellationToken);
        using var listDocument = JsonDocument.Parse(listJson);

        if (!listDocument.RootElement.TryGetProperty("value", out var rows) || rows.GetArrayLength() == 0)
        {
            _logger.LogWarning(
                "SAP company database defines no {Field} user field on {Table}; {What} lines will carry no reason",
                fieldName, lineTable, what);
            return Array.Empty<SapDocumentLineReason>();
        }

        var fieldId = rows[0].GetProperty("FieldID").GetInt32();

        var fieldJson = await GetSapJsonAsync(
            $"UserFieldsMD(TableName='{lineTable}',FieldID={fieldId})",
            $"{what} reasons",
            cancellationToken);

        using var fieldDocument = JsonDocument.Parse(fieldJson);

        if (!fieldDocument.RootElement.TryGetProperty("ValidValuesMD", out var validValues)
            || validValues.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<SapDocumentLineReason>();
        }

        var reasons = new List<SapDocumentLineReason>(validValues.GetArrayLength());
        foreach (var validValue in validValues.EnumerateArray())
        {
            var value = validValue.TryGetProperty("Value", out var valueElement) ? valueElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var description = validValue.TryGetProperty("Description", out var descriptionElement)
                ? descriptionElement.GetString()
                : null;

            reasons.Add(new SapDocumentLineReason(
                value,
                string.IsNullOrWhiteSpace(description) ? value : description));
        }

        _logger.LogInformation(
            "Read {Count} {What} reasons from SAP ({Table}.U_{Field}, FieldID {FieldId})",
            reasons.Count, what, lineTable, fieldName, fieldId);

        return reasons;
    }

    /// <summary>
    /// A plain authenticated GET against the Service Layer, retried once on an expired session.
    /// </summary>
    private async Task<string> GetSapJsonAsync(string url, string what, CancellationToken cancellationToken)
    {
        var currentSession = _sessionId;

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", "odata.maxpagesize=500");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", "odata.maxpagesize=500");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to read {What} from SAP: {StatusCode} - {Error}", what, response.StatusCode, errorContent);
            throw new Exception(ExtractSAPErrorMessage(errorContent) ?? $"Failed to read {what} from SAP: {response.StatusCode}");
        }

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    #endregion

    #region Exchange Rate Operations

    public async Task<List<SAPExchangeRate>> GetExchangeRatesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        // Query exchange rates from SAP - ORTT table contains exchange rates
        // Today's rate, not the latest keyed: SAP keys rates ahead (production had ZiG through 30 Nov
        // on 2 Nov), and the latest of those is not the rate anything books at today.
        var today = ExchangeRateMonitorDates.TodayCat(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sqlText = $@"SELECT T0.""Currency"", T0.""RateDate"", {SapSqlAmount.Column("T0", "Rate")}
                        FROM ORTT T0
                        WHERE T0.""RateDate"" = (SELECT MAX(T1.""RateDate"") FROM ORTT T1 WHERE T1.""Currency"" = T0.""Currency"" AND T1.""RateDate"" <= '{today}')
                        ORDER BY T0.""Currency""";

        var rows = await RunStoredSqlQueryAsync(
            "SHOP_EXCH_RATES",
            "Latest exchange rates per currency",
            sqlText,
            cancellationToken);

        var rates = new List<SAPExchangeRate>();
        foreach (var item in rows)
        {
            var rate = new SAPExchangeRate
            {
                Currency = item.TryGetProperty("Currency", out var currency) ? currency.GetString() ?? "" : "",
                RateDate = item.TryGetProperty("RateDate", out var rateDate) ? DateTime.Parse(rateDate.GetString() ?? DateTime.Now.ToString()) : DateTime.Now,
                Rate = SapSqlAmount.Read(item, "Rate")
            };
            rates.Add(rate);
        }

        _logger.LogInformation("Fetched {Count} exchange rates from SAP", rates.Count);
        return rates;
    }

    public async Task<SAPExchangeRate?> GetExchangeRateAsync(string currency, DateTime? date = null, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        var rateDate = date ?? DateTime.Today;
        var formattedDate = rateDate.ToString("yyyy-MM-dd");

        // Currency codes are short alphanumerics (USD, ZIG, ...); anything else is invalid and
        // must not reach the SQL text or the stored-query code.
        var queryCodeSuffix = new string(currency.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (queryCodeSuffix.Length == 0 || queryCodeSuffix.Length != currency.Trim().Length)
        {
            _logger.LogWarning("Refusing to fetch exchange rate for invalid currency code '{Currency}'", currency);
            return null;
        }

        // Query specific exchange rate from SAP. The date literal changes per call, so
        // RunStoredSqlQueryAsync PATCHes the stored query text before executing.
        // ORTT holds SAP's own code and HANA compares it case-sensitively. ZiG is mixed case, so the
        // upper-cased suffix ('ZIG') matched no row and the ZiG rate was never found.
        var sapCode = SapCurrencyCodes.ToSapCode(currency);
        var sqlText = $@"SELECT TOP 1 T0.""Currency"", T0.""RateDate"", {SapSqlAmount.Column("T0", "Rate")}
                         FROM ORTT T0
                         WHERE T0.""Currency"" = '{sapCode}'
                         AND T0.""RateDate"" <= '{formattedDate}'
                         ORDER BY T0.""RateDate"" DESC";

        List<JsonElement> rows;
        try
        {
            rows = await RunStoredSqlQueryAsync(
                $"SHOP_EXCH_RATE_{queryCodeSuffix}",
                $"Exchange rate for {queryCodeSuffix}",
                sqlText,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch exchange rate for {Currency} from SAP", currency);
            return null;
        }

        if (rows.Count == 0)
        {
            return null;
        }

        var item = rows[0];
        return new SAPExchangeRate
        {
            Currency = item.TryGetProperty("Currency", out var currencyProp) ? currencyProp.GetString() ?? currency : currency,
            RateDate = item.TryGetProperty("RateDate", out var rateDateProp) ? DateTime.Parse(rateDateProp.GetString() ?? DateTime.Now.ToString()) : DateTime.Now,
            Rate = SapSqlAmount.Read(item, "Rate")
        };
    }

    public Task<List<SAPCurrency>> GetCurrenciesAsync(CancellationToken cancellationToken = default) =>
        GetOrLoadReferenceDataAsync(
            CurrenciesCacheKey,
            _currencyCacheLock,
            GetCurrenciesFromSAPAsync,
            cancellationToken);

    private async Task<List<SAPCurrency>> GetCurrenciesFromSAPAsync(CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var request = new HttpRequestMessage(HttpMethod.Get, "Currencies");
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, "Currencies");
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to fetch currencies from SAP: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to fetch currencies from SAP: {response.StatusCode} - {errorContent}");
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        var currencies = new List<SAPCurrency>();

        using var doc = JsonDocument.Parse(responseContent);
        if (doc.RootElement.TryGetProperty("value", out var valueArray))
        {
            foreach (var item in valueArray.EnumerateArray())
            {
                var currency = new SAPCurrency
                {
                    Code = item.TryGetProperty("Code", out var code) ? code.GetString() ?? "" : "",
                    Name = item.TryGetProperty("Name", out var name) ? name.GetString() ?? "" : "",
                    DocumentsCode = item.TryGetProperty("DocumentsCode", out var docCode) ? docCode.GetString() : null,
                    InternationalDescription = item.TryGetProperty("InternationalDescription", out var intDesc) ? intDesc.GetString() : null,
                    Decimals = item.TryGetProperty("Decimals", out var decimals) ? decimals.GetString() : null,
                    Rounding = item.TryGetProperty("Rounding", out var rounding) ? rounding.GetString() : null
                };
                currencies.Add(currency);
            }
        }

        _logger.LogInformation("Fetched {Count} currencies from SAP", currencies.Count);
        return currencies;
    }

    #endregion

    #region Connection Testing

    /// <summary>
    /// Tests the connection to SAP Business One Service Layer by forcing a fresh login
    /// </summary>
    public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Force a fresh login to actually verify credentials - don't reuse cached session. Under the
            // login lock, so a caller logging in at the same moment does not race it for the session.
            await _loginLock.WaitAsync(cancellationToken);
            try
            {
                _sessionId = null;
                Volatile.Write(ref _sessionExpiryTicks, 0);

                await LoginAsync(cancellationToken);
            }
            finally
            {
                _loginLock.Release();
            }

            if (!string.IsNullOrEmpty(_sessionId))
            {
                _logger.LogDebug("SAP connection test successful - fresh login succeeded");
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SAP connection test failed");
            return false;
        }
    }

    public async Task PingAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        HttpRequestMessage CreateRequest()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "Warehouses?$select=WarehouseCode&$top=1");
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        var response = await _httpClient.SendAsync(CreateRequest(), cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            await HandleAuthFailureAsync(currentSession, cancellationToken);
            response = await _httpClient.SendAsync(CreateRequest(), cancellationToken);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"SAP answered the availability probe with {(int)response.StatusCode} {response.ReasonPhrase}.".Trim(),
                    null,
                    response.StatusCode);
            }
        }
    }

    /// <summary>
    /// Tests the connection to SAP Business One Service Layer using specific credentials
    /// (does not affect the cached session used by the rest of the application)
    /// </summary>
    public async Task<bool> TestConnectionWithCredentialsAsync(
        string serviceLayerUrl, string companyDb, string userName, string password,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var loginRequest = new LoginRequest
            {
                CompanyDB = companyDb,
                UserName = userName,
                Password = password
            };

            var json = JsonSerializer.Serialize(loginRequest);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            // Build the full login URL using the provided service layer URL
            var baseUrl = serviceLayerUrl.TrimEnd('/');
            var loginUrl = $"{baseUrl}/Login";

            // Use the same certificate validation policy as the main SAP client
            var allowedThumbprints = _settings.AllowedServerCertificateThumbprints
                .Where(v => !string.IsNullOrWhiteSpace(v) && !v.StartsWith("${", StringComparison.Ordinal))
                .Select(v => v.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var allowDevelopmentCertificateBypass = _settings.SkipCertificateValidation && _hostEnvironment.IsDevelopment();

            using var testClient = new HttpClient(new HttpClientHandler
            {
                UseCookies = false,
                ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                {
                    if (errors == System.Net.Security.SslPolicyErrors.None)
                        return true;

                    if (allowDevelopmentCertificateBypass)
                        return true;

                    var cert2 = certificate as System.Security.Cryptography.X509Certificates.X509Certificate2
                        ?? (certificate != null ? new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate) : null);
                    var thumbprint = cert2?.Thumbprint?.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
                    return !string.IsNullOrWhiteSpace(thumbprint) && allowedThumbprints.Contains(thumbprint);
                }
            });
            testClient.Timeout = TimeSpan.FromSeconds(15);

            var response = await testClient.PostAsync(loginUrl, content, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                // Try to logout the test session to not leave orphaned sessions
                var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
                var loginResponse = JsonSerializer.Deserialize<LoginResponse>(responseContent);
                if (!string.IsNullOrEmpty(loginResponse?.SessionId))
                {
                    try
                    {
                        var logoutRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/Logout");
                        logoutRequest.Headers.Add("Cookie", $"B1SESSION={loginResponse.SessionId}");
                        await testClient.SendAsync(logoutRequest, cancellationToken);
                    }
                    catch { /* best-effort logout */ }
                }

                _logger.LogDebug("SAP connection test with custom credentials successful");
                return true;
            }

            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning("SAP connection test with custom credentials failed: {StatusCode} - {Error}",
                response.StatusCode, errorContent);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SAP connection test with custom credentials failed");
            return false;
        }
    }

    #endregion

    #region SAP Attachment Operations

    private sealed class SapAttachmentFileInfo
    {
        public required string AttachmentsPath { get; init; }
        public required string ServiceLayerSourcePath { get; init; }
        public required string FileName { get; init; }
        public required string FileExtension { get; init; }
        public required string DestinationPath { get; init; }
    }

    private string GetSapAttachmentServiceLayerSourcePath(string attachmentsPath)
    {
        return string.IsNullOrWhiteSpace(_settings.AttachmentsServiceLayerSourcePath)
            ? attachmentsPath
            : _settings.AttachmentsServiceLayerSourcePath.Trim();
    }

    private static string GetShareRoot(string uncPath)
    {
        if (!uncPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"SAP attachments path '{uncPath}' is not a UNC path.");
        }

        var parts = uncPath.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            throw new InvalidOperationException($"SAP attachments path '{uncPath}' is not a valid UNC share path.");
        }

        return $@"\\{parts[0]}\{parts[1]}";
    }

    private string? GetSapAttachmentsShareUsername()
    {
        if (string.IsNullOrWhiteSpace(_settings.AttachmentsUsername))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(_settings.AttachmentsDomain) &&
            !_settings.AttachmentsUsername.Contains('\\') &&
            !_settings.AttachmentsUsername.Contains('@'))
        {
            return $@"{_settings.AttachmentsDomain}\{_settings.AttachmentsUsername}";
        }

        return _settings.AttachmentsUsername;
    }

    /// <summary>
    /// Signs in to the attachments share with <c>SAP:AttachmentsUsername</c> when one is configured,
    /// for as long as the returned lease is held. Without one, the app pool's own identity is used and
    /// nothing is signed in.
    /// </summary>
    private IDisposable ConnectToSapShareIfNeeded(string attachmentsPath)
    {
        var shareUsername = GetSapAttachmentsShareUsername();
        if (string.IsNullOrWhiteSpace(shareUsername))
        {
            return NetworkShareConnections.None;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "SAP attachment share credentials are only supported on Windows hosts.");
        }

        var shareRoot = GetShareRoot(attachmentsPath);
        try
        {
            return NetworkShareConnections.Windows.Acquire(
                shareRoot,
                shareUsername,
                string.IsNullOrWhiteSpace(_settings.AttachmentsPassword) ? null : _settings.AttachmentsPassword);
        }
        catch (System.ComponentModel.Win32Exception refused)
        {
            throw new InvalidOperationException(DescribeShareSignInFailure(shareRoot, refused.NativeErrorCode), refused);
        }
    }

    /// <summary>
    /// Why Windows refused to sign in to the attachments share, in words the person who clicked can
    /// pass on. The codes named are the ones a wrong or stale share setting produces.
    /// </summary>
    internal static string DescribeShareSignInFailure(string shareRoot, int win32Error)
    {
        var reason = win32Error switch
        {
            5 => $"The account in SAP:AttachmentsUsername was refused access to '{shareRoot}'.",
            53 or 67 => $"The share '{shareRoot}' was not found. Check the server and share name in SAP:AttachmentsPath.",
            86 or 1326 => $"The user name or password for '{shareRoot}' is wrong (SAP:AttachmentsUsername / SAP:AttachmentsPassword).",
            1219 => $"This server is already connected to '{shareRoot}' under a different account, and Windows allows only one per server.",
            1909 => $"The account in SAP:AttachmentsUsername is locked out of '{shareRoot}'.",
            _ => $"Could not sign in to '{shareRoot}': {new System.ComponentModel.Win32Exception(win32Error).Message} (Windows error {win32Error})."
        };

        return "The SAP attachments share sign-in failed. " + reason +
            " Set the share's account with scripts/Set-SapAttachmentsShareLogin.ps1 on the API server," +
            " or run the IIS app pool under an identity that has access to the share.";
    }

    private async Task<SapAttachmentFileInfo> CopyAttachmentToSapShareAsync(
        Stream fileStream,
        string fileName,
        CancellationToken cancellationToken)
    {
        var attachmentsPath = _settings.AttachmentsPath;
        if (string.IsNullOrWhiteSpace(attachmentsPath))
        {
            throw new InvalidOperationException(
                "SAP AttachmentsPath is not configured. Set 'SAP:AttachmentsPath' in appsettings to the path " +
                "accessible by both this API server and the SAP Service Layer (e.g. a shared network folder).");
        }

        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
        var fileExtension = Path.GetExtension(fileName).TrimStart('.');

        if (string.IsNullOrWhiteSpace(fileNameWithoutExt))
        {
            fileNameWithoutExt = "attachment";
        }

        if (string.IsNullOrWhiteSpace(fileExtension))
        {
            throw new InvalidOperationException($"File '{fileName}' does not have a valid extension for SAP attachment upload.");
        }

        foreach (var invalidChar in Path.GetInvalidFileNameChars())
        {
            fileNameWithoutExt = fileNameWithoutExt.Replace(invalidChar, '_');
        }

        var uniqueFileName = $"{fileNameWithoutExt}_{DateTime.UtcNow:yyyyMMddHHmmss}";
        var destinationPath = Path.Combine(attachmentsPath, $"{uniqueFileName}.{fileExtension}");

        _logger.LogInformation("Copying attachment to SAP path: {DestPath}", destinationPath);

        try
        {
            using var shareConnection = ConnectToSapShareIfNeeded(attachmentsPath);
            Directory.CreateDirectory(attachmentsPath);

            if (fileStream.CanSeek)
            {
                fileStream.Position = 0;
            }

            using var destinationStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await fileStream.CopyToAsync(destinationStream, cancellationToken);

            _logger.LogInformation("File copied successfully ({Size} bytes)", new FileInfo(destinationPath).Length);
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "Cannot write to SAP attachments path '{Path}'. " +
                "Ensure the path is accessible from this server and the IIS app pool identity has write permissions.", attachmentsPath);

            var additionalGuidance = ex.Message.Contains("guest access", StringComparison.OrdinalIgnoreCase)
                ? " Guest access is blocked on this server. Configure SAP:AttachmentsUsername/SAP:AttachmentsPassword (and SAP:AttachmentsDomain if needed), or run the IIS app pool under a Windows identity that has access to the share."
                : string.Empty;

            throw new InvalidOperationException(
                $"Cannot write to SAP attachments path '{attachmentsPath}'. " +
                "Check that the network share exists and the app pool identity has write access." + additionalGuidance, ex);
        }

        return new SapAttachmentFileInfo
        {
            AttachmentsPath = attachmentsPath,
            ServiceLayerSourcePath = GetSapAttachmentServiceLayerSourcePath(attachmentsPath),
            FileName = uniqueFileName,
            FileExtension = fileExtension,
            DestinationPath = destinationPath
        };
    }

    private HttpRequestMessage CreateSapJsonRequest(HttpMethod method, string relativeUrl, string? jsonBody = null)
    {
        var request = new HttpRequestMessage(method, relativeUrl);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (jsonBody != null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static JsonObject CreateAttachmentLinePayload(SapAttachmentFileInfo fileInfo)
    {
        return new JsonObject
        {
            ["FileExtension"] = fileInfo.FileExtension,
            ["FileName"] = fileInfo.FileName,
            ["SourcePath"] = fileInfo.ServiceLayerSourcePath,
            ["Override"] = "tYES"
        };
    }

    private static JsonObject MapExistingAttachmentLine(JsonElement line)
    {
        string? GetString(string propertyName)
        {
            return line.TryGetProperty(propertyName, out var property) && property.ValueKind != JsonValueKind.Null
                ? property.GetString()
                : null;
        }

        var fileName = GetString("FileName");
        var fileExtension = GetString("FileExtension");
        var sourcePath = GetString("SourcePath");

        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(fileExtension) || string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new InvalidOperationException("Existing SAP attachment line is missing required metadata.");
        }

        return new JsonObject
        {
            ["FileName"] = fileName,
            ["FileExtension"] = fileExtension,
            ["SourcePath"] = sourcePath,
            ["Override"] = GetString("Override") ?? "tYES"
        };
    }

    private void TryDeleteCopiedSapAttachment(SapAttachmentFileInfo fileInfo)
    {
        try
        {
            using var shareConnection = ConnectToSapShareIfNeeded(fileInfo.AttachmentsPath);
            if (File.Exists(fileInfo.DestinationPath))
            {
                File.Delete(fileInfo.DestinationPath);
                _logger.LogInformation("Deleted copied SAP attachment file {Path} after Service Layer rejection", fileInfo.DestinationPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete copied SAP attachment file {Path} after Service Layer rejection", fileInfo.DestinationPath);
        }
    }

    private string CreateSapAttachmentFailureMessage(string operation, HttpStatusCode statusCode, string errorContent)
    {
        var sapError = ExtractSAPErrorMessage(errorContent) ?? errorContent;
        if (IsSapAttachmentFolderConfigurationError(errorContent))
        {
            var serviceLayerSourcePath = GetSapAttachmentServiceLayerSourcePath(_settings.AttachmentsPath);
            var serviceLayerPathGuidance = string.Equals(
                _settings.AttachmentsPath,
                serviceLayerSourcePath,
                StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : $" The API is telling Service Layer to read the file from '{serviceLayerSourcePath}'.";

            return $"{operation}: SAP Business One reports that its Attachments Folder is not defined or no longer valid. " +
                "Configure SAP B1 General Settings > Path > Attachments Folder to an existing folder reachable by the Service Layer. " +
                $"The API is currently copying POD files to '{_settings.AttachmentsPath}'.{serviceLayerPathGuidance} " +
                "If Service Layer runs on Linux, SAP B1's Attachments Folder and SAP:AttachmentsServiceLayerSourcePath must use the Linux-local or mounted path visible to Service Layer, while SAP:AttachmentsPath can remain the Windows UNC/Samba path used by the API. " +
                $"SAP response ({statusCode}): {sapError}";
        }

        return $"{operation}: {statusCode} - {sapError}";
    }

    private static bool IsSapAttachmentFolderConfigurationError(string errorContent)
    {
        return errorContent.Contains("-5002", StringComparison.OrdinalIgnoreCase) &&
            errorContent.Contains("Attachments folder", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Copies a file to the SAP attachments network share and creates an Attachments2 metadata
    /// Uploads a file to SAP as an attachment via the Attachments2 JSON API.
    /// 1. Copies the file to the configured SAP attachments path (shared folder)
    /// 2. POSTs JSON metadata to Attachments2 with SourcePath so the SL picks it up
    /// Returns the AbsoluteEntry of the created Attachments2 record.
    /// </summary>
    public async Task<int> UploadAttachmentToSAPAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default)
    {
        SapAttachmentFileInfo? fileInfo = null;
        var serviceLayerAcceptedFile = false;

        try
        {
            fileInfo = await CopyAttachmentToSapShareAsync(fileStream, fileName, cancellationToken);

            // 2. Create the Attachments2 record via Service Layer JSON POST
            await EnsureAuthenticatedAsync(cancellationToken);
            var currentSession = _sessionId;

            var payload = new JsonObject
            {
                ["Attachments2_Lines"] = new JsonArray(CreateAttachmentLinePayload(fileInfo))
            };

            var json = payload.ToJsonString();

            _logger.LogDebug("SAP Attachments2 POST payload: {Payload}", json);

            var httpRequest = CreateSapJsonRequest(HttpMethod.Post, "Attachments2", json);

            var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                httpRequest = CreateSapJsonRequest(HttpMethod.Post, "Attachments2", json);
                response = await _httpClient.SendAsync(httpRequest, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                var failureMessage = CreateSapAttachmentFailureMessage("Failed to create SAP Attachments2 record", response.StatusCode, errorContent);
                _logger.LogError("Failed to create SAP Attachments2 record: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new InvalidOperationException(failureMessage);
            }

            serviceLayerAcceptedFile = true;

            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogDebug("SAP Attachments2 response: {Response}", responseContent);
            using var doc = JsonDocument.Parse(responseContent);
            var absoluteEntry = doc.RootElement.GetProperty("AbsoluteEntry").GetInt32();

            _logger.LogInformation("SAP attachment created with AbsoluteEntry: {AbsoluteEntry} (file: {FileName}.{Ext})",
                absoluteEntry, fileInfo.FileName, fileInfo.FileExtension);
            return absoluteEntry;
        }
        catch
        {
            if (fileInfo is not null && !serviceLayerAcceptedFile)
            {
                TryDeleteCopiedSapAttachment(fileInfo);
            }

            throw;
        }
    }

    /// <summary>
    /// Appends a file to an existing Attachments2 record by extending its Attachments2_Lines collection.
    /// </summary>
    public async Task<int> AppendAttachmentToSAPAsync(int attachmentEntry, Stream fileStream, string fileName, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var getRequest = CreateSapJsonRequest(HttpMethod.Get, $"Attachments2({attachmentEntry})");
        var getResponse = await _httpClient.SendAsync(getRequest, cancellationToken);

        if (getResponse.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            getRequest = CreateSapJsonRequest(HttpMethod.Get, $"Attachments2({attachmentEntry})");
            getResponse = await _httpClient.SendAsync(getRequest, cancellationToken);
        }

        if (!getResponse.IsSuccessStatusCode)
        {
            var errorContent = await getResponse.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError(
                "Failed to load existing SAP attachment {AttachmentEntry}: {StatusCode} - {Error}",
                attachmentEntry,
                getResponse.StatusCode,
                errorContent);
            throw new Exception($"Failed to load existing SAP attachment {attachmentEntry}: {getResponse.StatusCode} - {errorContent}");
        }

        var existingAttachmentContent = await getResponse.Content.ReadAsStringAsync(cancellationToken);
        using var existingAttachmentDocument = JsonDocument.Parse(existingAttachmentContent);

        var attachmentLines = new JsonArray();

        if (existingAttachmentDocument.RootElement.TryGetProperty("Attachments2_Lines", out var existingLines) &&
            existingLines.ValueKind == JsonValueKind.Array)
        {
            foreach (var line in existingLines.EnumerateArray())
            {
                attachmentLines.Add(MapExistingAttachmentLine(line));
            }
        }

        SapAttachmentFileInfo? fileInfo = null;
        var serviceLayerAcceptedFile = false;

        try
        {
            fileInfo = await CopyAttachmentToSapShareAsync(fileStream, fileName, cancellationToken);
            attachmentLines.Add(CreateAttachmentLinePayload(fileInfo));

            var patchPayload = new JsonObject
            {
                ["Attachments2_Lines"] = attachmentLines
            }.ToJsonString();

            _logger.LogDebug(
                "SAP Attachments2 PATCH payload for {AttachmentEntry}: {Payload}",
                attachmentEntry,
                patchPayload);

            var patchRequest = CreateSapJsonRequest(HttpMethod.Patch, $"Attachments2({attachmentEntry})", patchPayload);
            var patchResponse = await _httpClient.SendAsync(patchRequest, cancellationToken);

            if (patchResponse.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);

                patchRequest = CreateSapJsonRequest(HttpMethod.Patch, $"Attachments2({attachmentEntry})", patchPayload);
                patchResponse = await _httpClient.SendAsync(patchRequest, cancellationToken);
            }

            if (!patchResponse.IsSuccessStatusCode)
            {
                var errorContent = await patchResponse.Content.ReadAsStringAsync(cancellationToken);
                var failureMessage = CreateSapAttachmentFailureMessage($"Failed to append file to SAP attachment {attachmentEntry}", patchResponse.StatusCode, errorContent);
                _logger.LogError(
                    "Failed to append file to SAP attachment {AttachmentEntry}: {StatusCode} - {Error}",
                    attachmentEntry,
                    patchResponse.StatusCode,
                    errorContent);
                throw new InvalidOperationException(failureMessage);
            }

            serviceLayerAcceptedFile = true;

            _logger.LogInformation(
                "Appended file {FileName}.{FileExtension} to SAP attachment {AttachmentEntry}",
                fileInfo.FileName,
                fileInfo.FileExtension,
                attachmentEntry);

            return attachmentEntry;
        }
        catch
        {
            if (fileInfo is not null && !serviceLayerAcceptedFile)
            {
                TryDeleteCopiedSapAttachment(fileInfo);
            }

            throw;
        }
    }

    /// <summary>
    /// Links an SAP attachment to an invoice by PATCHing the AttachmentEntry field.
    /// Use this only when the invoice does not already point to an Attachments2 record.
    /// </summary>
    public async Task LinkAttachmentToInvoiceAsync(int invoiceDocEntry, int attachmentEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var patchPayload = JsonSerializer.Serialize(new { AttachmentEntry = attachmentEntry });

        var httpRequest = CreateSapJsonRequest(HttpMethod.Patch, $"Invoices({invoiceDocEntry})", patchPayload);

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            httpRequest = CreateSapJsonRequest(HttpMethod.Patch, $"Invoices({invoiceDocEntry})", patchPayload);
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to link attachment {AttachmentEntry} to invoice {DocEntry}: {StatusCode} - {Error}",
                attachmentEntry, invoiceDocEntry, response.StatusCode, errorContent);
            throw new Exception($"Failed to link attachment to invoice: {response.StatusCode} - {errorContent}");
        }

        _logger.LogInformation("Linked SAP attachment {AttachmentEntry} to invoice {DocEntry} (HTTP {StatusCode})",
            attachmentEntry, invoiceDocEntry, (int)response.StatusCode);
    }

    #endregion

    #region Quotation Operations

    public async Task<List<SAPQuotation>> GetQuotationsFromSAPAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"Quotations?{QuotationSelect}&$orderby=DocEntry desc&$top=100";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Add("Prefer", "odata.maxpagesize=100");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Add("Prefer", "odata.maxpagesize=100");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get quotations from SAP: {StatusCode} - {Error}", response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get quotations from SAP: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPQuotation>>(content);

        return result?.Value ?? new List<SAPQuotation>();
    }

    public async Task<List<SAPQuotation>> GetPagedQuotationsFromSAPAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var allQuotations = new List<SAPQuotation>();
        int skip = (page - 1) * pageSize;
        const int batchSize = 500;
        bool hasMore = true;

        while (hasMore && allQuotations.Count < pageSize)
        {
            var top = Math.Min(batchSize, pageSize - allQuotations.Count);
            var url = $"Quotations?{QuotationListSelect}&$orderby=DocEntry desc&$top={top}&$skip={skip}";

            _logger.LogInformation("Fetching quotations from SAP: {Url}", url);

            HttpRequestMessage CreateRequest()
            {
                var message = new HttpRequestMessage(HttpMethod.Get, url);
                message.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                // Without this the Service Layer caps the response at its default page of ~20 rows
                // whatever $top says, so a full list took one round trip per 20 documents.
                message.Headers.Add("Prefer", $"odata.maxpagesize={top}");
                return message;
            }

            var response = await _httpClient.SendAsync(CreateRequest(), cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response = await _httpClient.SendAsync(CreateRequest(), cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get paged quotations from SAP: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get paged quotations from SAP: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<SAPQuotation>>(valueArray.GetRawText()) ?? new List<SAPQuotation>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allQuotations.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == top;
            }
        }

        _logger.LogInformation("SAP returned {Count} quotations from paged request", allQuotations.Count);

        return allQuotations;
    }

    public async Task<SAPQuotation?> GetQuotationByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var url = $"Quotations({docEntry})?{QuotationSelect}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to get quotation {DocEntry} from SAP: {StatusCode} - {Error}", docEntry, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to get quotation from SAP: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<SAPQuotation>(content);
    }

    public async Task<SAPQuotation?> GetQuotationByOrderNumberAsync(string orderNumber, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var safeValue = SanitizeODataValue(orderNumber);
        var url = $"Quotations?$filter=U_OrderNumber eq '{safeValue}'&$top=1&$select=DocEntry,DocNum,CardCode,CardName,DocDate,DocDueDate,DocTotal,VatSum,DocCurrency,U_OrderNumber";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to check quotation by U_OrderNumber '{OrderNumber}': {StatusCode} - {Error}", orderNumber, response.StatusCode, errorContent);
            throw new SapReadFailedException(response.StatusCode, $"Failed to check quotation by U_OrderNumber: {response.StatusCode} - {errorContent}");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = JsonSerializer.Deserialize<SAPResponse<SAPQuotation>>(content);
        return result?.Value?.FirstOrDefault();
    }

    public async Task<SAPQuotation> CreateQuotationAsync(ShopInventory.Models.Entities.QuotationEntity quotation, string externalOrderNumber, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var normalizedOrderNumber = string.IsNullOrWhiteSpace(externalOrderNumber)
            ? quotation.QuotationNumber
            : externalOrderNumber.Trim();

        if (!string.IsNullOrWhiteSpace(normalizedOrderNumber))
        {
            var existingQuotation = await GetQuotationByOrderNumberAsync(normalizedOrderNumber, cancellationToken);
            if (existingQuotation != null)
            {
                _logger.LogWarning(
                    "Skipping SAP quotation create for {OrderNumber} because U_OrderNumber already exists in SAP as DocEntry={DocEntry}, DocNum={DocNum}",
                    normalizedOrderNumber,
                    existingQuotation.DocEntry,
                    existingQuotation.DocNum);

                return existingQuotation;
            }
        }

        if (string.IsNullOrWhiteSpace(quotation.Currency))
        {
            throw new Exception($"Quotation {quotation.QuotationNumber} is missing a currency selection.");
        }

        var docCurrency = SapCurrencyCodes.ToSapCode(quotation.Currency);

        var lineSapUomLookup = await ResolveSalesOrderLineSapUomsAsync(
            quotation.Lines.Select(line => (ItemCode: (string?)line.ItemCode, RequestedUomCode: line.UoMCode)),
            cancellationToken);

        var documentLines = new List<object>();
        foreach (var (line, index) in quotation.Lines.OrderBy(item => item.LineNum).Select((line, index) => (line, index)))
        {
            var normalizedItemCode = UomQuantityValidation.NormalizeItemCode(line.ItemCode);
            var normalizedRequestedUomCode = NormalizeSapUomIdentifier(line.UoMCode);
            (string? resolvedUomCode, int? resolvedUomEntry) = (normalizedRequestedUomCode, null);

            if (!string.IsNullOrWhiteSpace(normalizedItemCode)
                && lineSapUomLookup.TryGetValue(normalizedItemCode, out var resolvedSapUom))
            {
                (resolvedUomCode, resolvedUomEntry) = resolvedSapUom;
            }

            if (!resolvedUomEntry.HasValue)
            {
                throw new Exception(
                    $"Quotation {quotation.QuotationNumber} line {index + 1} (item {line.ItemCode ?? "unknown"}) has no SAP UoMEntry. Requested UoM: '{line.UoMCode ?? "<blank>"}', resolved UoMCode: '{resolvedUomCode ?? "<blank>"}'.");
            }

            if (!string.IsNullOrWhiteSpace(normalizedItemCode))
            {
                line.ItemCode = normalizedItemCode;
            }

            if (!string.IsNullOrWhiteSpace(resolvedUomCode)
                && !string.Equals(line.UoMCode, resolvedUomCode, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "Normalizing quotation line UoM for item {ItemCode} from '{CurrentUoMCode}' to canonical SAP UoM '{ResolvedUoMCode}' (Entry {ResolvedUoMEntry}) before posting quotation {QuotationNumber}",
                    line.ItemCode,
                    line.UoMCode,
                    resolvedUomCode,
                    resolvedUomEntry,
                    quotation.QuotationNumber);

                line.UoMCode = resolvedUomCode;
            }

            documentLines.Add(new
            {
                LineNum = index,
                ItemCode = normalizedItemCode,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                WarehouseCode = line.WarehouseCode ?? quotation.WarehouseCode,
                DiscountPercent = line.DiscountPercent,
                UoMEntry = resolvedUomEntry
            });
        }

        var payload = new
        {
            CardCode = quotation.CardCode,
            DocDate = quotation.QuotationDate.ToString("yyyy-MM-dd"),
            DocDueDate = (quotation.ValidUntil ?? quotation.QuotationDate.AddDays(30)).ToString("yyyy-MM-dd"),
            NumAtCard = quotation.CustomerRefNo,
            Comments = quotation.Comments,
            DocCurrency = docCurrency,
            SalesPersonCode = quotation.SalesPersonCode,
            DiscountPercent = quotation.DiscountPercent,
            Address = quotation.ShipToAddress,
            Address2 = quotation.BillToAddress,
            U_OrderNumber = normalizedOrderNumber,
            DocumentLines = documentLines
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "Quotations")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            httpRequest = new HttpRequestMessage(HttpMethod.Post, "Quotations")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            httpRequest.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Failed to create quotation in SAP: {StatusCode} - {Error}", response.StatusCode, errorContent);
            var sapError = ExtractSAPErrorMessage(errorContent);
            throw new Exception(sapError ?? $"Failed to create quotation: {response.StatusCode} - {errorContent}");
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        var sapQuotation = JsonSerializer.Deserialize<SAPQuotation>(responseContent);

        _logger.LogInformation(
            "Quotation created in SAP with DocEntry: {DocEntry}, DocNum: {DocNum}",
            sapQuotation?.DocEntry,
            sapQuotation?.DocNum);

        return sapQuotation ?? throw new Exception("Failed to deserialize created quotation from SAP");
    }

    public async Task<List<SAPQuotation>> GetQuotationsByCustomerAsync(string cardCode, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);

        return await ReadDocumentPagesAsync<SAPQuotation>(
            "Quotations",
            $"CardCode eq '{SanitizeODataValue(cardCode)}'",
            QuotationListSelect,
            $"get quotations for customer {cardCode}",
            cancellationToken);
    }


    public async Task<List<SAPQuotation>> GetQuotationsByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var fromDateStr = fromDate.ToString("yyyy-MM-dd");
        var toDateStr = toDate.ToString("yyyy-MM-dd");
        var allQuotations = new List<SAPQuotation>();
        int skip = 0;
        const int pageSize = 500;
        bool hasMore = true;

        while (hasMore)
        {
            var url = $"Quotations?$filter=DocDate ge '{fromDateStr}' and DocDate le '{toDateStr}'&{QuotationListSelect}&$orderby=DocEntry desc&$top={pageSize}&$skip={skip}";

            HttpRequestMessage CreateRequest()
            {
                var message = new HttpRequestMessage(HttpMethod.Get, url);
                message.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
                message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                message.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
                return message;
            }

            var response = await _httpClient.SendAsync(CreateRequest(), cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleAuthFailureAsync(currentSession, cancellationToken);
                response = await _httpClient.SendAsync(CreateRequest(), cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Failed to get quotations by date range: {StatusCode} - {Error}", response.StatusCode, errorContent);
                throw new SapReadFailedException(response.StatusCode, $"Failed to get quotations: {response.StatusCode} - {errorContent}");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            var valueArray = doc.RootElement.GetProperty("value");
            var pageItems = JsonSerializer.Deserialize<List<SAPQuotation>>(valueArray.GetRawText()) ?? new List<SAPQuotation>();

            if (pageItems.Count == 0)
            {
                hasMore = false;
            }
            else
            {
                allQuotations.AddRange(pageItems);
                skip += pageItems.Count;
                hasMore = doc.RootElement.TryGetProperty("odata.nextLink", out _) ||
                          doc.RootElement.TryGetProperty("@odata.nextLink", out _) ||
                          pageItems.Count == pageSize;
            }
        }

        _logger.LogInformation("Retrieved {Count} quotations from SAP for date range {From} to {To}", allQuotations.Count, fromDateStr, toDateStr);
        return allQuotations;
    }

    public async Task<int> GetQuotationsCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var currentSession = _sessionId;

        var filters = new List<string>();
        if (!string.IsNullOrEmpty(cardCode))
            filters.Add($"CardCode eq '{SanitizeODataValue(cardCode)}'");
        if (fromDate.HasValue)
            filters.Add($"DocDate ge '{fromDate.Value:yyyy-MM-dd}'");
        if (toDate.HasValue)
            filters.Add($"DocDate le '{toDate.Value:yyyy-MM-dd}'");

        var filterStr = filters.Count > 0 ? $"$filter={string.Join(" and ", filters)}&" : "";
        var url = $"Quotations/$count?{filterStr}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await HandleAuthFailureAsync(currentSession, cancellationToken);

            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", $"B1SESSION={_sessionId}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await _httpClient.SendAsync(request, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to get quotations count from SAP, returning 0");
            return 0;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return int.TryParse(content.Trim(), out var count) ? count : 0;
    }

    #endregion

    /// <summary>
    /// Detects SAP errors related to corrupted or invalid Business Partner data.
    /// Error -2028: Referenced record not found (e.g., deleted Discount Group in ODIS table).
    /// Error -1025: Corrupted BP record â€” object found but cannot be loaded due to broken linked data
    /// in related tables (CRD1 addresses, OCRB bank accounts, OCPR contacts, ODIS discount groups, OCTG payment terms).
    /// </summary>
    private static bool IsBusinessPartnerDataError(string errorContent)
    {
        // Error -2028: FK reference not found (deleted discount group, payment terms, etc.)
        // Error -1025: Corrupted/inconsistent object state in BP linked tables
        return errorContent.Contains("-2028", StringComparison.OrdinalIgnoreCase) ||
               errorContent.Contains("-1025", StringComparison.OrdinalIgnoreCase) ||
               (errorContent.Contains("GetByKey", StringComparison.OrdinalIgnoreCase) &&
                (errorContent.Contains("Business", StringComparison.OrdinalIgnoreCase) ||
                 errorContent.Contains("Discount", StringComparison.OrdinalIgnoreCase) ||
                 errorContent.Contains("Partner", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsSapNoMatchingRecordsError(HttpStatusCode statusCode, string errorContent)
    {
        if (statusCode != HttpStatusCode.NotFound)
        {
            return false;
        }

        var sapError = ExtractSAPErrorMessage(errorContent);
        return errorContent.Contains("-2028", StringComparison.OrdinalIgnoreCase)
            && (errorContent.Contains("No matching records found", StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(sapError)
                    && sapError.Contains("No matching records found", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Throws <see cref="SapBackendUnreachableException"/> when SAP's error envelope says it could not
    /// reach its database, so the caller's next line can treat whatever is left as SAP refusing.
    /// </summary>
    /// <remarks>
    /// Called before every <see cref="SapRequestRejectedException"/> built from a response. SAP's own
    /// envelope is the evidence it answered, but a 500 that says "Couldn't connect to server" is an
    /// outage, not an answer: as a refusal it spent a posting attempt on every pass and released the
    /// post marker of a document whose existence nobody had checked.
    /// <c>scripts/Check-SapRejectionSites.py</c> fails when a rejection site skips this.
    /// </remarks>
    private void ThrowIfSapBackendUnreachable(string operation, HttpStatusCode statusCode, string? sapError)
    {
        if (!SapFailureClassifier.IsSapBackendUnreachable(statusCode, sapError))
        {
            return;
        }

        var sanitized = SensitiveDataSanitizer.SanitizeForLog(sapError!);
        _logger.LogWarning(
            "SAP could not reach its database to {Operation}: {StatusCode} - {SapError}",
            operation, statusCode, sanitized);

        throw new SapBackendUnreachableException(operation, statusCode, sanitized);
    }

    /// <summary>
    /// SAP's message out of either error envelope: v1 (OData 3) nests it as
    /// <c>"message": { "lang", "value" }</c>, v2 (OData 4) gives it as a plain string. Reading only
    /// the v1 shape handed the whole v2 body to the user as the "message".
    /// </summary>
    internal static string? ExtractSAPErrorMessage(string errorContent)
    {
        try
        {
            using var doc = JsonDocument.Parse(errorContent);
            if (doc.RootElement.TryGetProperty("error", out var errorObj) &&
                errorObj.TryGetProperty("message", out var msgObj))
            {
                if (msgObj.ValueKind == JsonValueKind.String)
                {
                    return msgObj.GetString();
                }

                if (msgObj.ValueKind == JsonValueKind.Object &&
                    msgObj.TryGetProperty("value", out var valueElem))
                {
                    return valueElem.GetString();
                }
            }
        }
        catch
        {
            // Not valid JSON or unexpected structure
        }
        return null;
    }
}
