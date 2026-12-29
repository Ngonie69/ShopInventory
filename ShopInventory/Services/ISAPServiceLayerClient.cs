using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Services;

public interface ISAPServiceLayerClient
{
    // Inventory Transfer Operations
    Task<List<InventoryTransfer>> GetInventoryTransfersToWarehouseAsync(string warehouseCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<List<InventoryTransfer>> GetPagedInventoryTransfersToWarehouseAsync(string warehouseCode, int page, int pageSize, CancellationToken cancellationToken = default);
    Task<List<InventoryTransfer>> GetPagedInventoryTransfersByOffsetAsync(string warehouseCode, int skip, int pageSize, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);
    Task<List<InventoryTransfer>> GetInventoryTransfersByDateAsync(string warehouseCode, DateTime date, CancellationToken cancellationToken = default);
    Task<List<InventoryTransfer>> GetInventoryTransfersByDateRangeAsync(string warehouseCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// Transfers dated in the range where the warehouse is either end of the header or of any line.
    /// </summary>
    Task<List<InventoryTransfer>> GetInventoryTransfersTouchingWarehouseAsync(string warehouseCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// A business partner's invoices or credit notes that SAP <em>created</em> between two dates,
    /// lines included, whatever date is printed on them.
    /// </summary>
    Task<List<SapStockMovementDocument>> GetSalesDocumentsCreatedAsync(SapStockDocumentKind kind, string cardCode, DateTime createdFrom, DateTime createdTo, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stock transfers SAP created between two dates whose header moves stock out of or into one of
    /// <paramref name="warehouseCodes"/>, lines included.
    /// </summary>
    Task<List<SapStockMovementDocument>> GetStockTransfersCreatedAsync(IReadOnlyCollection<string> warehouseCodes, DateTime createdFrom, DateTime createdTo, CancellationToken cancellationToken = default);
    Task<int> GetInventoryTransfersCountAsync(string warehouseCode, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);
    Task<InventoryTransfer?> GetInventoryTransferByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// The stock transfer stamped with <paramref name="orderNumber"/> in <c>U_OrderNumber</c>, dated on or
    /// after <paramref name="dateFrom"/>, lines and batches included; null when there is none. How a
    /// transfer whose reply was lost is found instead of posted again.
    /// </summary>
    Task<InventoryTransfer?> FindStockTransferByOrderNumberAsync(string orderNumber, DateTime dateFrom, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new inventory transfer in SAP Business One.
    /// CRITICAL: Validates stock availability to prevent negative quantities.
    /// </summary>
    Task<InventoryTransfer> CreateInventoryTransferAsync(CreateInventoryTransferRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new inventory transfer in SAP Business One, reusing pre-fetched data from validation
    /// to avoid redundant SAP API calls for item metadata, batches, and serial numbers.
    /// </summary>
    Task<InventoryTransfer> CreateInventoryTransferAsync(CreateInventoryTransferRequest request, TransferPreFetchedData? preFetchedData, CancellationToken cancellationToken = default);

    // Inventory Transfer Request Operations
    /// <summary>
    /// Creates a new inventory transfer request in SAP Business One.
    /// Transfer requests are draft documents that require approval before becoming actual transfers.
    /// </summary>
    Task<InventoryTransferRequest> CreateInventoryTransferRequestAsync(CreateTransferRequestDto request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets an inventory transfer request by document entry
    /// </summary>
    Task<InventoryTransferRequest?> GetInventoryTransferRequestByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all inventory transfer requests to a specific warehouse
    /// </summary>
    Task<List<InventoryTransferRequest>> GetInventoryTransferRequestsByWarehouseAsync(string warehouseCode, DateTime fromDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets inventory transfer requests with pagination, newest first. <paramref name="documentStatus"/>
    /// is a SAP status literal such as <c>bost_Open</c>; null returns every status.
    /// <paramref name="fromWarehouse"/> and <paramref name="toWarehouse"/> keep only requests whose
    /// header names that warehouse at that end; null leaves the end unfiltered. With
    /// <paramref name="includeLines"/> false only the header is read, and the requests have no lines.
    /// </summary>
    Task<List<InventoryTransferRequest>> GetPagedInventoryTransferRequestsAsync(
        int page,
        int pageSize,
        string? documentStatus = null,
        string? fromWarehouse = null,
        string? toWarehouse = null,
        bool includeLines = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Converts an inventory transfer request to an actual inventory transfer.
    /// This fetches the request details and creates a new transfer with the same line items.
    /// </summary>
    Task<InventoryTransfer> ConvertTransferRequestToTransferAsync(int requestDocEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes an inventory transfer request in SAP so it cannot be converted again.
    /// </summary>
    Task CloseInventoryTransferRequestAsync(int docEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rewrites the lines of an open inventory transfer request, and optionally reassigns either
    /// warehouse. The collection passed is the complete set the request should be left with — any
    /// existing line missing from it is removed, and a line without a LineNum is added — so callers
    /// must send every line they intend to keep. A warehouse given here replaces the header's and
    /// every kept line's, because a reassignment moves the whole document. A null
    /// <paramref name="dueDate"/> or <paramref name="comments"/> leaves the request's own; empty
    /// comments clear them. Comments are written as given, so the caller keeps the requester details
    /// they carry (<c>TransferRequestComments</c>).
    /// </summary>
    Task<InventoryTransferRequest> UpdateInventoryTransferRequestAsync(
        int docEntry,
        IReadOnlyList<TransferRequestLineChange> lines,
        string? fromWarehouse = null,
        string? toWarehouse = null,
        DateOnly? dueDate = null,
        string? comments = null,
        CancellationToken cancellationToken = default);

    // Goods Issue Operations
    /// <summary>
    /// Issues stock out of one warehouse, as a SAP Goods Issue.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The document that takes stock off SAP's books without a business partner on the other side —
    /// a write-off. Everything else this client posts either sells stock, buys it, or moves it
    /// between warehouses, so a warehouse that only ever receives (a returns warehouse) had no way
    /// to be drained before this.
    /// </para>
    /// <para>
    /// Batch and serial selections must already be on the lines. Unlike
    /// <see cref="CreateInventoryTransferAsync(CreateInventoryTransferRequest, CancellationToken)"/>,
    /// which allocates its own, this refuses a managed line that carries none rather than posting it
    /// unallocated: the allocation belongs to the caller because a write-off is a count of specific
    /// physical stock, and where the caller has no preference
    /// <c>IBatchInventoryValidationService</c> is the house allocator for choosing one.
    /// </para>
    /// </remarks>
    Task<GoodsIssue> CreateGoodsIssueAsync(CreateGoodsIssueRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one goods issue with its lines.
    /// </summary>
    Task<GoodsIssue?> GetGoodsIssueByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the goods issue carrying a given <c>Reference2</c>, or null when there is none.
    /// </summary>
    /// <remarks>
    /// How a post whose reply was lost is resolved without issuing the stock twice: the reference is
    /// derived from the caller's idempotency key, so the document a first attempt created can be
    /// recognised as belonging to this request.
    /// </remarks>
    Task<GoodsIssue?> GetGoodsIssueByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// The reasons a goods issue line may carry, as SAP itself defines them, or an empty list when
    /// this company database defines no reason user field on the goods-issue line table.
    /// </summary>
    /// <remarks>
    /// A user field is defined per table in Business One, so the <c>U_Reasons</c> field that
    /// <see cref="GetCreditNoteLineReasonsAsync"/> reads off <c>RIN1</c> says nothing about whether
    /// <c>IGE1</c> has one. An empty list here means the write-off reason cannot be sent to SAP at
    /// all and lives only on the local record and in the document's comments.
    /// </remarks>
    Task<IReadOnlyList<SapDocumentLineReason>> GetGoodsIssueLineReasonsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Inventory counts, newest first, headers only.
    /// </summary>
    /// <param name="documentStatus"><c>cdsOpen</c>, <c>cdsClosed</c>, or null for both.</param>
    /// <param name="search">A document number, or text matched inside the count's remarks.</param>
    /// <param name="top">How many to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<List<InventoryCounting>> GetInventoryCountingsAsync(
        string? documentStatus,
        string? search,
        int top,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Inventory counts dated within a range (count date, inclusive), newest first, headers only.
    /// </summary>
    Task<List<InventoryCounting>> GetInventoryCountingsByDateAsync(
        DateTime fromDate,
        DateTime toDate,
        int top,
        CancellationToken cancellationToken = default);

    /// <summary>One inventory count with its lines; null when SAP has no such document.</summary>
    Task<InventoryCounting?> GetInventoryCountingAsync(int documentEntry, CancellationToken cancellationToken = default);

    // Invoice Operations
    Task<Invoice> CreateInvoiceAsync(CreateInvoiceRequest request, CancellationToken cancellationToken = default);
    Task<Invoice?> GetInvoiceByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<Invoice?> GetInvoiceByDocNumAsync(int docNum, CancellationToken cancellationToken = default);

    /// <summary>
    /// The named header fields of one invoice, as text; null when SAP has no such document. A field the
    /// document leaves empty reads as null.
    /// </summary>
    Task<IReadOnlyDictionary<string, string?>?> GetInvoiceFieldsAsync(
        int docEntry, IReadOnlyCollection<string> fields, CancellationToken cancellationToken = default);

    /// <summary>Sets text header fields on an existing invoice (PATCH). Fields not named are left as they are.</summary>
    Task UpdateInvoiceFieldsAsync(
        int docEntry, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken = default);

    /// <summary>
    /// The named invoices with their lines. SAP takes about 70 ms an invoice to read lines, so a caller
    /// that only needs the header asks <see cref="GetPodInvoiceHeadersAsync"/> instead.
    /// </summary>
    Task<List<Invoice>> GetInvoiceHeadersByDocEntriesAsync(IEnumerable<int> docEntries, CancellationToken cancellationToken = default);

    /// <summary>
    /// The named invoices as the POD report lists them, and no lines: the same header fields
    /// <see cref="GetInvoiceHeadersByDateRangeAsync"/> reads for the invoices inside the report's dates.
    /// </summary>
    Task<List<Invoice>> GetPodInvoiceHeadersAsync(IEnumerable<int> docEntries, CancellationToken cancellationToken = default);

    /// <summary>
    /// What sending an invoice to its customer needs to know about it, and no lines: who it is for,
    /// what it is for, and whether it is a document that should go at all (cancelled, reposted,
    /// consolidated).
    /// </summary>
    Task<List<Invoice>> GetInvoiceDeliveryHeadersAsync(IEnumerable<int> docEntries, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same headers as <see cref="GetInvoiceDeliveryHeadersAsync"/> for the invoices after
    /// <paramref name="afterDocEntry"/>, oldest first, at most <paramref name="top"/> of them — how the
    /// automatic-send scan finds what was posted since it last looked.
    /// </summary>
    Task<List<Invoice>> GetInvoiceDeliveryHeadersAfterDocEntryAsync(int afterDocEntry, int top, CancellationToken cancellationToken = default);

    /// <summary>The highest invoice DocEntry in SAP, or null when there are no invoices at all.</summary>
    Task<int?> GetLatestInvoiceDocEntryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// DocTotal, PaidToDate, status and cancellation for each invoice, without lines. What a payment
    /// needs to know it is not settling an invoice twice.
    /// </summary>
    Task<List<Invoice>> GetInvoiceBalancesByDocEntriesAsync(IEnumerable<int> docEntries, CancellationToken cancellationToken = default);
    Task<List<Invoice>> GetInvoicesByDocNumsAsync(IEnumerable<int> docNums, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every A/R invoice with this DocNum, cancelled ones included: each numbering series counts from its
    /// own start, so more than one can share a number. Header only — DocEntry, DocNum, CardCode, CardName,
    /// Cancelled, CancelStatus and Comments.
    /// </summary>
    /// <remarks>
    /// <see cref="GetInvoicesByDocNumsAsync"/> keeps one invoice per number, so it cannot tell a caller
    /// that the number it holds is ambiguous.
    /// </remarks>
    Task<List<Invoice>> GetInvoiceHeadersByDocNumAsync(int docNum, CancellationToken cancellationToken = default);
    Task<List<Invoice>> GetInvoicesByVanSaleOrdersAsync(IEnumerable<string> vanSaleOrders, CancellationToken cancellationToken = default);
    Task<Invoice?> GetInvoiceByVanSaleOrderAsync(string vanSaleOrder, CancellationToken cancellationToken = default);
    Task<List<Invoice>> GetInvoicesByCustomerAsync(string cardCode, CancellationToken cancellationToken = default);
    Task<List<Invoice>> GetInvoicesByCustomerAsync(string cardCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<List<Invoice>> GetInvoicesByCustomerAsync(string cardCode, DateTime fromDate, DateTime toDate, bool includeDocumentLines, CancellationToken cancellationToken = default);
    /// <summary>
    /// Invoices for several customers over one date range, in a single set of requests rather than
    /// one walk per customer.
    /// </summary>
    Task<List<Invoice>> GetInvoicesByCustomersAsync(
        IEnumerable<string> cardCodes,
        DateTime fromDate,
        DateTime toDate,
        bool includeDocumentLines = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Open invoices for several customers, filtered by SAP rather than after the fact.
    /// </summary>
    /// <remarks>
    /// For aging and outstanding-balance work, where reading a customer's entire invoice history to
    /// keep the handful that are still open is the wrong shape.
    /// </remarks>
    Task<List<Invoice>> GetOpenInvoicesByCustomersAsync(
        IEnumerable<string> cardCodes,
        CancellationToken cancellationToken = default);

    Task<List<Invoice>> GetInvoicesByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<List<Invoice>> GetInvoiceHeadersByDateRangeAsync(DateTime fromDate, DateTime toDate, List<string>? excludeCardCodes = null, bool includeDocumentLines = false, CancellationToken cancellationToken = default);
    Task<List<Invoice>> GetPagedInvoicesAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<List<Invoice>> GetPagedInvoicesByOffsetAsync(int skip, int pageSize, CancellationToken cancellationToken = default);
    /// <summary>
    /// One window of invoices, filtered in SAP rather than here.
    /// </summary>
    /// <remarks>
    /// <c>includeDocumentLines</c> is off by default because the list screens this serves show totals
    /// only, and expanding lines multiplies the payload. A caller that renders a document has to ask
    /// for it: an invoice that arrives without its lines looks exactly like one that has none.
    /// </remarks>
    /// <param name="skip">How many invoices to pass over, newest first.</param>
    /// <param name="pageSize">How many invoices to return.</param>
    /// <param name="docNum">Only the invoice with this document number, when set.</param>
    /// <param name="cardCode">Only this customer's invoices, when set.</param>
    /// <param name="fromDate">Earliest document date, inclusive, when set.</param>
    /// <param name="toDate">Latest document date, inclusive, when set.</param>
    /// <param name="vanSalesOnly">True for van sales only, false for everything but, null for both.</param>
    /// <param name="includeDocumentLines">Whether each invoice carries its lines.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <param name="search">An exact doc number, or text anywhere in the customer code or name.</param>
    /// <param name="afterDocEntry">
    /// Only invoices whose DocEntry is greater than this, when set: the ones added since a reader last
    /// looked. SAP gives every new invoice the next DocEntry, a backdated one included.
    /// </param>
    Task<List<Invoice>> GetPagedInvoicesByOffsetAsync(int skip, int pageSize, int? docNum = null, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool? vanSalesOnly = null, bool includeDocumentLines = false, CancellationToken cancellationToken = default, string? search = null, int? afterDocEntry = null);
    Task<int> GetInvoicesCountAsync(int? docNum = null, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool? vanSalesOnly = null, CancellationToken cancellationToken = default, string? search = null);

    /// <summary>
    /// The count, document total, VAT and distinct customers of every invoice the filters match, added up
    /// by SAP (<c>$apply</c>) rather than by reading the invoices. Totals mix currencies, as the page's
    /// tiles always have.
    /// </summary>
    Task<InvoiceListTotals> SummarizeInvoicesAsync(int? docNum, string? cardCode, DateTime? fromDate, DateTime? toDate,
        bool? vanSalesOnly, string? search, CancellationToken cancellationToken = default);

    // Product/Item Operations
    Task<List<Item>> GetAllItemsAsync(CancellationToken cancellationToken = default);
    [Obsolete("Use GetPagedItemsInWarehouseAsync for UI/list paths. This full-fetch method scans all warehouse batches and must only be used by explicit background/export flows.", true)]
    Task<List<Item>> GetItemsInWarehouseAsync(string warehouseCode, CancellationToken cancellationToken = default);
    Task<(List<Item> Items, bool HasMore)> GetPagedItemsInWarehouseAsync(string warehouseCode, int page, int pageSize, bool vanSaleOnly = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one page of a warehouse's stocked items positioned by cursor rather than by offset,
    /// and dense: a code resolving to no live item is consumed rather than left as a gap in the page.
    /// </summary>
    /// <remarks>
    /// Prefer this over <see cref="GetPagedItemsInWarehouseAsync"/> for anything walking the whole
    /// warehouse. The list being paged is the codes holding stock right now, so it changes underneath
    /// a multi-page read; <see cref="WarehouseItemCursor"/> covers what that costs under offsets.
    /// </remarks>
    Task<WarehouseItemPage> GetItemPageInWarehouseAsync(string warehouseCode, string? after, int pageSize, bool vanSaleOnly = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetItemPageInWarehouseAsync"/> over codes the caller already holds, such as
    /// <see cref="WarehouseBatchSnapshot.StockedItemCodes"/>, instead of the warehouse item-code read.
    /// The codes must be in <see cref="WarehouseItemCursor"/> order.
    /// </summary>
    Task<WarehouseItemPage> GetItemPageFromCodesAsync(IReadOnlyList<string> stockedItemCodes, string warehouseCode, string? after, int pageSize, bool vanSaleOnly = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetPagedItemsInWarehouseAsync"/> over codes the caller already holds, such as
    /// <see cref="WarehouseBatchSnapshot.StockedItemCodes"/>, instead of the warehouse item-code read.
    /// </summary>
    Task<(List<Item> Items, bool HasMore)> GetPagedItemsFromCodesAsync(IReadOnlyList<string> stockedItemCodes, string warehouseCode, int page, int pageSize, bool vanSaleOnly = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// A warehouse's whole batch read for a catalogue page: current, or the last good one standing in while
    /// SAP is asked again in the background.
    /// </summary>
    /// <remarks>
    /// Display only. Stale by design — up to <c>SAP:WarehouseBatchSnapshotMaxStaleMinutes</c> — so nothing
    /// that authorises a stock movement may read it. Why, and the measurements: the remarks on
    /// <c>SAPServiceLayerClient.WarehouseBatchSnapshot.cs</c>.
    /// </remarks>
    Task<WarehouseBatchSnapshot> GetWarehouseBatchesForDisplayAsync(string warehouseCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the item codes flagged <c>U_VanSale = 'Yes'</c> on the item master — what a van is
    /// approved to sell, which is a separate question from what it is carrying.
    /// </summary>
    Task<HashSet<string>> GetVanSalesApprovedItemCodesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The same approval list resolved to item master rows, and narrowed by nothing else.
    /// </summary>
    /// <remarks>
    /// This is the catalogue a van can be <em>sent</em>, which is not the catalogue it can sell:
    /// <see cref="GetItemPageInWarehouseAsync"/> intersects the flag with the codes holding stock, so
    /// an item the van has run out of is absent from it by design. A stock transfer request is for
    /// exactly those items, so it reads this instead.
    /// </remarks>
    Task<List<Item>> GetVanSalesApprovedItemsAsync(CancellationToken cancellationToken = default);

    Task<Item?> GetItemByCodeAsync(string itemCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads several items from the item master in one round-trip per batch, keyed by item code.
    /// </summary>
    /// <remarks>
    /// Same resolution semantics as <see cref="GetItemByCodeAsync"/> — no item type or validity
    /// filter — so a set of codes resolves to exactly what reading them one at a time would, and
    /// shares that method's cache in both directions. Codes the item master does not hold are
    /// absent from the result rather than being an error. Prefer this wherever more than one code
    /// is known up front: each sequential Service Layer call carries its own chance of a
    /// multi-second stall, so the round-trip count is what a caller feels, not the row count.
    /// </remarks>
    Task<Dictionary<string, Item>> GetItemsByCodesAsync(IEnumerable<string> itemCodes, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads every sellable item's sales VAT group, keyed by item code.
    /// </summary>
    /// <remarks>
    /// For building a van handset's fiscal lease, which must state the tax on each item before the van
    /// goes offline and can no longer ask. Deliberately a whole-catalogue read rather than per item: the
    /// handset needs the answer for anything it might sell, and the alternative is a round trip at the
    /// till with no network to make it over. Items whose VAT group SAP leaves blank are absent from the
    /// result rather than defaulted, so the caller can refuse them by name.
    /// </remarks>
    Task<Dictionary<string, string>> GetItemVatGroupsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads every sellable item's sales VAT group and foreign name (its HS code) from SAP now, and
    /// replaces the cached answer <see cref="GetItemVatGroupsAsync"/> serves.
    /// </summary>
    /// <remarks>
    /// For when somebody has just changed an item's tax group in SAP and needs it in force. The cached
    /// read would hand back what SAP said up to six hours ago, so a sync built on it could report
    /// success while copying the old group. Unlike the cached read this throws on a failed page rather
    /// than returning the pages it got: a partial answer would be cached for six hours and reported as
    /// the whole catalogue.
    /// </remarks>
    Task<Dictionary<string, SapItemTaxMaster>> RefreshItemTaxMasterAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves item names for the given codes, for display next to a bare item code.
    /// </summary>
    /// <remarks>
    /// Best effort throughout: every requested code comes back as a key, carrying null where SAP
    /// had no answer, and a chunk that fails is logged and skipped rather than thrown. Callers use
    /// this to label a code they can already show on its own, so a missing name must not fail their
    /// read. It reads the Items entity set directly rather than through SQLQueries, so unlike the
    /// bulk SQL lookups it leaves no query object behind in SAP.
    ///
    /// Resolved names are cached in-process for 30 minutes, per code, so only codes this process has
    /// not seen reach SAP. Codes it could not resolve are not cached, and are retried next call.
    /// </remarks>
    Task<Dictionary<string, string?>> GetItemNamesAsync(IEnumerable<string> itemCodes, CancellationToken cancellationToken = default);
    Task<List<BatchNumber>> GetBatchNumbersForItemInWarehouseAsync(string itemCode, string warehouseCode, CancellationToken cancellationToken = default);
    /// <summary>
    /// What <see cref="GetBatchNumbersForItemInWarehouseAsync"/> returns for each of
    /// <paramref name="itemCodes"/>, live, in one read rather than one per item. Null while the query
    /// it uses is still being set up in SAP; read each item on its own then.
    /// </summary>
    Task<List<BatchNumber>?> TryGetBatchNumbersForItemSetAsync(IReadOnlyCollection<string> itemCodes, string warehouseCode, CancellationToken cancellationToken = default);
    /// <summary>
    /// The batches backing <paramref name="itemCodes"/> in one warehouse.
    /// </summary>
    /// <param name="itemCodes">The item codes to report batches for. Others are filtered out.</param>
    /// <param name="warehouseCode">The warehouse whose batch quantities are wanted.</param>
    /// <param name="allowCachedSnapshot">
    /// Answer from a recent whole-warehouse read rather than querying for these codes. For display
    /// paths only — anything that authorises a stock movement must leave it off and read live.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<List<BatchNumber>> GetBatchNumbersForItemsInWarehouseAsync(IEnumerable<string> itemCodes, string warehouseCode, bool allowCachedSnapshot = false, CancellationToken cancellationToken = default);
    Task<List<BatchNumber>> GetAllBatchNumbersInWarehouseAsync(string warehouseCode, CancellationToken cancellationToken = default);
    Task<List<BatchSearchResult>> SearchBatchesByBatchNumberAsync(string searchTerm, CancellationToken cancellationToken = default);
    Task UpdateBatchStatusAsync(int batchEntryId, string status, CancellationToken cancellationToken = default);
    Task<List<SerialNumber>> GetSerialNumbersForItemInWarehouseAsync(string itemCode, string warehouseCode, CancellationToken cancellationToken = default);

    // Price Operations (Legacy - deprecated)
    [Obsolete("Use GetPricesByPriceListAsync with specific price list number instead")]
    Task<List<ItemPriceDto>> GetItemPricesAsync(CancellationToken cancellationToken = default);
    [Obsolete("Use GetItemPriceFromListAsync with specific price list number instead")]
    Task<List<ItemPriceDto>> GetItemPriceByCodeAsync(string itemCode, CancellationToken cancellationToken = default);

    // Price Operations (New - Dynamic Price Lists)
    Task<List<PriceListDto>> GetPriceListsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a scoped in-memory cache for resolving related price lists during a single sync operation.
    /// </summary>
    IDisposable BeginPriceListResolutionScope();

    /// <summary>
    /// Gets prices for all items from a specific price list
    /// </summary>
    Task<List<ItemPriceByListDto>> GetPricesByPriceListAsync(int priceListNum, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the price for a specific item from a specific price list
    /// </summary>
    Task<ItemPriceByListDto?> GetItemPriceFromListAsync(string itemCode, int priceListNum, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets prices for specific items using a customer's assigned price list (from OCRD.ListNum).
    /// </summary>
    /// <remarks>
    /// Two OData calls — the business partner, then the Items API filtered to the requested codes.
    /// It does not go through SQLQueries, so unlike the other bulk item lookups it creates no
    /// SAP-side query object.
    /// </remarks>
    Task<List<ItemPriceByListDto>> GetItemPricesForCustomerAsync(string cardCode, IEnumerable<string> itemCodes, CancellationToken cancellationToken = default);

    /// <summary>
    /// The special prices SAP would charge this business partner today (OSPP): its own special
    /// prices, and the period and volume discounts on <paramref name="priceListNum"/> for items it
    /// has none of its own for. These override the BP's price list prices for those items.
    /// </summary>
    /// <param name="priceListNum">
    /// The price list the customer buys on. Null reads only the customer's own rows, which misses
    /// every period discount — pass it wherever it is known. See <see cref="Common.Pricing.SpecialPriceScope"/>.
    /// </param>
    Task<Dictionary<string, decimal>> GetSpecialPricesForBPAsync(string cardCode, int? priceListNum, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="GetSpecialPricesForBPAsync(string, int?, CancellationToken)"/>, for only the
    /// requested item codes.
    /// </summary>
    Task<Dictionary<string, decimal>> GetSpecialPricesForBPAsync(string cardCode, int? priceListNum, IEnumerable<string> itemCodes, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="GetSpecialPricesForBPAsync(string, int?, IEnumerable{string}, CancellationToken)"/>,
    /// but also reports whether the lookup finished. Use this anywhere the prices are written to a
    /// document: an empty result on its own cannot be told apart from a failed lookup, and pricing
    /// a customer as though they have no negotiated prices overcharges them.
    /// </summary>
    Task<SpecialPriceLookupResult> GetSpecialPricesForBPWithStatusAsync(string cardCode, int? priceListNum, IEnumerable<string>? itemCodes, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all currently active business partner special prices from SAP.
    /// </summary>
    Task<List<BusinessPartnerSpecialPriceDto>> GetAllSpecialPricesAsync(CancellationToken cancellationToken = default);

    // Incoming Payment Operations
    Task<List<IncomingPayment>> GetIncomingPaymentsAsync(CancellationToken cancellationToken = default);
    Task<List<IncomingPayment>> GetPagedIncomingPaymentsAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<IncomingPayment?> GetIncomingPaymentByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<IncomingPayment?> GetIncomingPaymentByDocNumAsync(int docNum, CancellationToken cancellationToken = default);
    Task<List<IncomingPayment>> GetIncomingPaymentsByCustomerAsync(string cardCode, CancellationToken cancellationToken = default);
    Task<List<IncomingPayment>> GetIncomingPaymentsByCustomerAsync(string cardCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<List<IncomingPayment>> GetIncomingPaymentsByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// Incoming payments for several customers over one date range, in a single set of requests
    /// rather than one walk per customer.
    /// </summary>
    Task<List<IncomingPayment>> GetIncomingPaymentsByCustomersAsync(
        IEnumerable<string> cardCodes,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The DocEntries of the customers' incoming payments in a date range that SAP holds as cancelled. Every
    /// other payment list leaves cancelled payments out.
    /// </summary>
    Task<List<int>> GetCancelledIncomingPaymentDocEntriesAsync(
        IEnumerable<string> cardCodes,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new incoming payment in SAP Business One.
    /// CRITICAL: Validates all amounts are non-negative.
    /// </summary>
    Task<IncomingPayment> CreateIncomingPaymentAsync(CreateIncomingPaymentRequest request, CancellationToken cancellationToken = default);

    // Stock Quantity Operations
    Task<List<StockQuantityDto>> GetStockQuantitiesInWarehouseAsync(string warehouseCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every item and warehouse SAP is currently holding below zero — the outcome measure for the
    /// negative-stock work, asked by the same SAP object the standalone report script uses.
    /// </summary>
    Task<List<StockQuantityDto>> GetNegativeStockAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// One warehouse's stock in the items that carry no batches, item by item.
    /// </summary>
    /// <remarks>
    /// The complement of <see cref="GetAllBatchNumbersInWarehouseAsync"/>, and the two together are
    /// the whole warehouse. That read joins <c>OBTN</c> to <c>OBTQ</c>, so an item SAP does not batch-
    /// manage has nothing to join to and is absent from it however much of it the warehouse holds —
    /// which is why bought-in lines such as the Complimentary Products group never reached a till.
    ///
    /// Batch-managed items are excluded here rather than left to the caller to de-duplicate: an item
    /// SAP manages by batch whose <c>OITW</c> row disagrees with its batches is stock that cannot be
    /// allocated at invoicing, and offering it to a cashier only moves the failure to the end of the
    /// day.
    /// </remarks>
    Task<List<StockQuantityDto>> GetNonBatchStockQuantitiesInWarehouseAsync(string warehouseCode, CancellationToken cancellationToken = default);
    Task<List<StockQuantityDto>> GetStockQuantitiesForItemsInWarehouseAsync(string warehouseCode, IEnumerable<string> itemCodes, CancellationToken cancellationToken = default);
    Task<List<StockQuantityDto>> GetPagedStockQuantitiesInWarehouseAsync(string warehouseCode, int page, int pageSize, CancellationToken cancellationToken = default);
    Task<Dictionary<string, PackagingMaterialStockDto>> GetPackagingMaterialStockAsync(IEnumerable<string> itemCodes, string warehouseCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates that sufficient stock is available for all items in an invoice request.
    /// Returns a list of validation errors if any items have insufficient stock.
    /// </summary>
    Task<List<StockValidationError>> ValidateStockAvailabilityAsync(CreateInvoiceRequest request, CancellationToken cancellationToken = default);

    // Sales Quantity Operations
    Task<List<SalesQuantityDto>> GetSalesQuantitiesByWarehouseAsync(string warehouseCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// The non-cancelled invoice lines out of one warehouse in a date range, with the gross profit SAP
    /// booked on each, in the invoice's own currency. Read by the management sales report's margin.
    /// </summary>
    Task<List<ShopInventory.Common.Sales.SaleInvoiceLineCost>> GetInvoiceLineCostsAsync(string warehouseCode, int docEntryStart, int docEntryEnd, CancellationToken cancellationToken = default);

    /// <summary>
    /// One customer's invoice lines on the invoices between two DocEntries, by invoice DocEntry, read by a
    /// query instead of from the documents. Only what the van history shows is filled in: number, item,
    /// quantity, unit prices and net totals. The gross, tax, warehouse, UoM and batch fields are not.
    /// </summary>
    Task<Dictionary<int, List<InvoiceLine>>> GetVanInvoiceLinesAsync(string cardCode, int docEntryStart, int docEntryEnd, CancellationToken cancellationToken = default);
    Task<HashSet<int>> GetCancelledInvoiceDocEntriesAsync(int docEntryStart, int docEntryEnd, CancellationToken cancellationToken = default);
    Task<List<Invoice>> GetInvoicesByWarehouseAndDateRangeAsync(string warehouseCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);

    // Warehouse Operations
    Task<List<WarehouseDto>> GetWarehousesAsync(CancellationToken cancellationToken = default);

    // Group Operations — the two lookups that turn a group code on a master record into a name.
    // Both are small, static lists; the Web caches them rather than asking per page view.
    Task<List<ItemGroupDto>> GetItemGroupsAsync(CancellationToken cancellationToken = default);
    Task<List<BusinessPartnerGroupDto>> GetBusinessPartnerGroupsAsync(CancellationToken cancellationToken = default);

    // Business Partner Operations
    Task<List<BusinessPartnerDto>> GetBusinessPartnersAsync(CancellationToken cancellationToken = default);
    Task<List<BusinessPartnerDto>> GetBusinessPartnersByTypeAsync(string cardType, CancellationToken cancellationToken = default);
    Task<List<BusinessPartnerDto>> SearchBusinessPartnersAsync(string searchTerm, CancellationToken cancellationToken = default);
    Task<BusinessPartnerDto?> GetBusinessPartnerByCodeAsync(string cardCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every customer whose <c>U_Channel</c> is <paramref name="channel"/>, exactly.
    /// </summary>
    /// <remarks>
    /// Its own read rather than a filter over <see cref="GetBusinessPartnersAsync"/>, for two reasons
    /// that both matter. The shared business partner <c>$select</c> deliberately carries no UDF: a UDF
    /// is per company and per table, so naming one there would make every business partner read in the
    /// solution fail in a company database that lacks it. And <c>BusinessPartnerDto.Channel</c> is read
    /// by <c>VanSalesCompatibilityMapper.ResolveBranch</c> as a fallback for an invoice's branch, which
    /// is dead only because nothing populates it — filling it in on the shared path would quietly start
    /// stamping a channel name into invoice branches.
    ///
    /// <para>Filtered in SAP rather than here. The channel is a column on OCRD, so the server can do it,
    /// and the alternative is walking every business partner in the company to keep a tenth of them.</para>
    /// </remarks>
    Task<List<BusinessPartnerDto>> GetCustomersByChannelAsync(string channel, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads several business partners in as few requests as possible, for callers that already
    /// know the exact set of card codes they want.
    /// <para>
    /// Prefer this over calling <see cref="GetBusinessPartnerByCodeAsync"/> in a loop: that pattern
    /// costs one SAP request per customer and saturates the shared SAP concurrency gate when a rep
    /// with a long assigned list opens the mobile app.
    /// </para>
    /// Codes SAP does not know are simply absent from the result, and the result order does not
    /// track the request order.
    /// </summary>
    Task<List<BusinessPartnerDto>> GetBusinessPartnersByCodesAsync(
        IReadOnlyCollection<string> cardCodes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The trade channel — <c>OCRD.U_Channel</c> — of each of a known set of business partners, keyed by
    /// card code without regard to case. A partner with nothing in the field maps to null; a code SAP does
    /// not know is absent.
    /// </summary>
    /// <remarks>
    /// Its own read for the reason <see cref="GetCustomersByChannelAsync"/> is: the shared business partner
    /// <c>$select</c> must not name a UDF, and <c>BusinessPartnerDto.Channel</c> must stay empty on every
    /// other path. Batched like <see cref="GetBusinessPartnersByCodesAsync"/>, one request per twenty codes
    /// and one after another.
    /// </remarks>
    Task<IReadOnlyDictionary<string, string?>> GetBusinessPartnerChannelsAsync(
        IReadOnlyCollection<string> cardCodes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one business partner's credit limit, balance and consolidating parent, live from SAP.
    /// Returns null when the card code does not exist.
    /// </summary>
    Task<BusinessPartnerCreditProfileDto?> GetBusinessPartnerCreditProfileAsync(string cardCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the credit profiles of a consolidating parent and every account that names it as its
    /// FatherCard, so exposure can be totalled across the whole group.
    /// </summary>
    Task<List<BusinessPartnerCreditProfileDto>> GetConsolidatedCreditProfilesAsync(string parentCardCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the credit profile of every customer in one sweep, for the nightly credit review.
    /// Expensive — for the review job, never for an order path.
    /// </summary>
    Task<List<BusinessPartnerCreditProfileDto>> GetCustomerCreditProfilesAsync(CancellationToken cancellationToken = default);

    // Payment Terms Operations
    Task<PaymentTermsDto?> GetPaymentTermsByCodeAsync(int groupNumber, CancellationToken cancellationToken = default);

    // G/L Account Operations
    Task<List<GLAccountDto>> GetGLAccountsAsync(CancellationToken cancellationToken = default);
    Task<List<GLAccountDto>> GetGLAccountsByTypeAsync(string accountType, CancellationToken cancellationToken = default);
    Task<GLAccountDto?> GetGLAccountByCodeAsync(string accountCode, CancellationToken cancellationToken = default);

    // Cost Centre (Profit Center) Operations
    /// <summary>
    /// Gets all active cost centres (profit centers) from SAP Business One.
    /// These rarely change and should be cached locally.
    /// </summary>
    Task<List<CostCentreDto>> GetCostCentresAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets cost centres for a specific dimension (1-5)
    /// </summary>
    Task<List<CostCentreDto>> GetCostCentresByDimensionAsync(int dimension, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a specific cost centre by code
    /// </summary>
    Task<CostCentreDto?> GetCostCentreByCodeAsync(string centerCode, CancellationToken cancellationToken = default);

    // Purchase Order Operations (from SAP)
    Task<List<SAPPurchaseOrder>> GetPurchaseOrdersFromSAPAsync(CancellationToken cancellationToken = default);
    Task<List<SAPPurchaseOrder>> GetPagedPurchaseOrdersFromSAPAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<SAPPurchaseOrder?> GetPurchaseOrderByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<List<SAPPurchaseOrder>> GetPurchaseOrdersBySupplierAsync(string cardCode, CancellationToken cancellationToken = default);
    Task<List<SAPPurchaseOrder>> GetPurchaseOrdersByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<int> GetPurchaseOrdersCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// One page of purchase orders, newest DocEntry first, filtered in SAP: exact supplier, an inclusive
    /// document-date range, and an extra OData condition (the status, see PurchaseOrderSapStatus).
    /// </summary>
    Task<List<SAPPurchaseOrder>> GetPurchaseOrderPageAsync(string? cardCode, DateTime? fromDate, DateTime? toDate,
        string? statusFilter, int skip, int top, CancellationToken cancellationToken = default);

    /// <summary>
    /// How many purchase orders <see cref="GetPurchaseOrderPageAsync"/> pages over. Throws when SAP does
    /// not answer, rather than reporting none.
    /// </summary>
    Task<int> CountPurchaseOrdersAsync(string? cardCode, DateTime? fromDate, DateTime? toDate,
        string? statusFilter, CancellationToken cancellationToken = default);

    // Purchase Request Operations (from SAP)
    Task<List<SAPPurchaseRequest>> GetPagedPurchaseRequestsAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<SAPPurchaseRequest?> GetPurchaseRequestByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<List<SAPPurchaseRequest>> GetPurchaseRequestsByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<int> GetPurchaseRequestsCountAsync(DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);
    Task<SAPPurchaseRequest> CreatePurchaseRequestAsync(CreatePurchaseRequestRequest request, CancellationToken cancellationToken = default);

    // Purchase Quotation Operations (from SAP)
    Task<List<SAPPurchaseQuotation>> GetPagedPurchaseQuotationsAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<SAPPurchaseQuotation?> GetPurchaseQuotationByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<List<SAPPurchaseQuotation>> GetPurchaseQuotationsBySupplierAsync(string cardCode, CancellationToken cancellationToken = default);
    Task<List<SAPPurchaseQuotation>> GetPurchaseQuotationsByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<int> GetPurchaseQuotationsCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);
    Task<SAPPurchaseQuotation> CreatePurchaseQuotationAsync(CreatePurchaseQuotationRequest request, CancellationToken cancellationToken = default);

    // Goods Receipt Purchase Order Operations (from SAP)
    Task<List<SAPGoodsReceiptPurchaseOrder>> GetPagedGoodsReceiptPurchaseOrdersAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<SAPGoodsReceiptPurchaseOrder?> GetGoodsReceiptPurchaseOrderByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<List<SAPGoodsReceiptPurchaseOrder>> GetGoodsReceiptPurchaseOrdersBySupplierAsync(string cardCode, CancellationToken cancellationToken = default);
    Task<List<SAPGoodsReceiptPurchaseOrder>> GetGoodsReceiptPurchaseOrdersByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<int> GetGoodsReceiptPurchaseOrdersCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);
    Task<SAPGoodsReceiptPurchaseOrder> CreateGoodsReceiptPurchaseOrderAsync(CreateGoodsReceiptPurchaseOrderRequest request, CancellationToken cancellationToken = default);

    // Purchase Invoice Operations (from SAP)
    Task<List<SAPPurchaseInvoice>> GetPagedPurchaseInvoicesAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<SAPPurchaseInvoice?> GetPurchaseInvoiceByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<List<SAPPurchaseInvoice>> GetPurchaseInvoicesBySupplierAsync(string cardCode, CancellationToken cancellationToken = default);
    Task<List<SAPPurchaseInvoice>> GetPurchaseInvoicesByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<int> GetPurchaseInvoicesCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);
    Task<SAPPurchaseInvoice> CreatePurchaseInvoiceAsync(CreatePurchaseInvoiceRequest request, CancellationToken cancellationToken = default);

    // Sales Order Operations (from SAP)
    Task<List<SAPSalesOrder>> GetSalesOrdersAsync(CancellationToken cancellationToken = default);
    Task<List<SAPSalesOrder>> GetPagedSalesOrdersAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<List<SAPSalesOrder>> GetPagedSalesOrdersByOffsetAsync(int skip, int pageSize, CancellationToken cancellationToken = default);
    Task<SAPSalesOrder?> GetSalesOrderByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<SAPSalesOrder?> GetSalesOrderByOrderNumberAsync(string orderNumber, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves several U_OrderNumber values in one pass, keyed by order number.
    /// </summary>
    /// <remarks>
    /// U_OrderNumber is an unindexed UDF, so each single-order probe costs a scan of ORDR. Asking
    /// for a batch turns a sweep of N orders into one scan instead of N. Order numbers SAP does not
    /// hold are simply absent from the result.
    /// </remarks>
    Task<IReadOnlyDictionary<string, SAPSalesOrder>> GetSalesOrdersByOrderNumbersAsync(
        IEnumerable<string> orderNumbers,
        CancellationToken cancellationToken = default);
    Task<List<SAPSalesOrder>> GetSalesOrdersByCustomerAsync(string cardCode, CancellationToken cancellationToken = default);
    Task<List<SAPSalesOrder>> GetSalesOrdersByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<List<SAPSalesOrder>> GetSalesOrderHeadersAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, int skip = 0, int pageSize = 20, string? documentStatus = null, string? cancelled = null, string? search = null, CancellationToken cancellationToken = default);
    Task<List<SAPSalesOrder>> GetSalesOrderHeadersByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<int> GetSalesOrdersCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, string? documentStatus = null, string? cancelled = null, string? search = null, CancellationToken cancellationToken = default);
    /// <param name="order">Local sales order to post.</param>
    /// <param name="cancellationToken">Cancels the SAP calls.</param>
    /// <param name="duplicateCheckAlreadyPerformed">
    /// Set by callers that have just run the U_OrderNumber duplicate probe themselves while holding
    /// the per-order posting lock. Skips a repeat of that probe, which is an unindexed scan of ORDR
    /// and the dominant cost of posting an order. Leave false when the caller has not checked.
    /// </param>
    Task<SAPSalesOrder> CreateSalesOrderAsync(ShopInventory.Models.Entities.SalesOrderEntity order, CancellationToken cancellationToken = default, bool duplicateCheckAlreadyPerformed = false);
    Task<List<Dictionary<string, object?>>> ExecuteRawSqlQueryAsync(string queryCode, string queryName, string sqlText, CancellationToken cancellationToken = default);
    /// <summary>
    /// Runs SQL under a code derived from the SQL text itself. Use this instead of
    /// <see cref="ExecuteRawSqlQueryAsync"/> whenever the SQL text varies per request: callers only
    /// share a code when their statements are identical, so no caller can overwrite another's SQL or
    /// read another's rows. The query object is left on SAP and reused by the next matching call.
    /// </summary>
    Task<List<Dictionary<string, object?>>> ExecuteScopedRawSqlQueryAsync(string queryCodePrefix, string queryNamePrefix, string sqlText, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs SQL declaring <c>:name</c> parameters under a fixed <paramref name="queryCode"/>,
    /// binding <paramref name="parameters"/> per call.
    /// </summary>
    /// <remarks>
    /// Prefer this over <see cref="ExecuteScopedRawSqlQueryAsync"/> whenever the values vary but the
    /// shape does not — a date range, a card code. Content-addressing only reuses the SAP-side object
    /// when the SQL text is identical, so interpolating those values creates a new OUQR row per
    /// request that is never reused and cannot practically be deleted. Parameters keep the text
    /// constant, which keeps the count fixed. See the implementation for the SQL SAP will not accept
    /// on this path — notably that one parameter cannot carry an <c>IN</c> list.
    ///
    /// <c>maxRows</c> stops paging once that many rows are in hand, for a statement whose result set
    /// has no natural bound. Null — the default, and what every existing caller passes — walks every
    /// page until SAP runs out, which at 500 rows a page and SAP's per-call latency is minutes for a
    /// busy control account. A caller that sets it must treat a full result as possibly truncated:
    /// ask for one more row than you intend to show and the count tells you exactly.
    /// </remarks>
    Task<List<Dictionary<string, object?>>> ExecuteParameterisedSqlQueryAsync(string queryCode, string queryName, string sqlText, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken = default, int? maxRows = null);

    /// <summary>
    /// <see cref="ExecuteParameterisedSqlQueryAsync"/> under a deadline of its own, raising a
    /// <see cref="TimeoutException"/> when <paramref name="budget"/> runs out.
    /// </summary>
    /// <remarks>
    /// Without one, a read inherits the five-minute client timeout: a Service Layer that accepts the
    /// request and never answers holds an SAP slot, and whoever is waiting, for all of it. The
    /// budget covers every page, retry and re-authentication of the one read. Caller cancellation
    /// still surfaces as an <see cref="OperationCanceledException"/>, so the two stay apart.
    /// </remarks>
    Task<List<Dictionary<string, object?>>> ExecuteParameterisedSqlQueryWithBudgetAsync(string queryCode, string queryName, string sqlText, IReadOnlyDictionary<string, string> parameters, TimeSpan budget, CancellationToken cancellationToken = default);

    /// <summary>
    /// Binds parameters under a content-addressed code, for a statement whose shape varies as well
    /// as its values.
    /// </summary>
    /// <remarks>
    /// Use when part of the statement cannot be a parameter — a <c>TOP n</c>, an optional filter
    /// clause — but the values that move every request still can. Each shape gets its own SAP-side
    /// object, and the object count then tracks the number of shapes instead of the number of
    /// requests. When the shape is constant, prefer
    /// <see cref="ExecuteParameterisedSqlQueryAsync"/> and a fixed code.
    /// </remarks>
    Task<List<Dictionary<string, object?>>> ExecuteScopedParameterisedSqlQueryAsync(string queryCodePrefix, string queryNamePrefix, string sqlText, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the SqlCodes SAP currently holds — the only available measure of how large OUQR has
    /// grown, since the table itself is not readable through SQLQueries.
    /// </summary>
    Task<List<string>> GetSqlQueryCodesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves and persists the canonical SAP UoM for the given item / requested-UoM pairs
    /// without posting anything, so an approval does not have to pay for it while a rep waits.
    /// Pairs already resolved cost nothing. Each item code may appear at most once per call.
    /// </summary>
    Task WarmSalesOrderLineSapUomsAsync(
        IEnumerable<(string? ItemCode, string? RequestedUomCode)> lines,
        CancellationToken cancellationToken = default);

    // Credit Note/Credit Memo Operations (from SAP)
    Task<List<SAPCreditNote>> GetCreditNotesAsync(CancellationToken cancellationToken = default);
    Task<List<SAPCreditNote>> GetPagedCreditNotesAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<SAPCreditNote?> GetCreditNoteByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<SAPCreditNote?> GetCreditNoteByDocNumAsync(int docNum, CancellationToken cancellationToken = default);

    /// <summary>Sets text header fields on an existing credit memo (PATCH). Fields not named are left as they are.</summary>
    Task UpdateCreditNoteFieldsAsync(
        int docEntry, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken = default);

    Task<List<SAPCreditNote>> GetCreditNotesByCustomerAsync(string cardCode, CancellationToken cancellationToken = default);
    Task<List<SAPCreditNote>> GetCreditNotesByCustomerAsync(string cardCode, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<List<SAPCreditNote>> GetCreditNotesByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// Credit notes for several customers over one date range, in a single set of requests rather
    /// than one walk per customer.
    /// </summary>
    /// <remarks>
    /// The counterpart to <see cref="GetInvoicesByCustomersAsync"/>, for reports that have to net
    /// credits off what was invoiced. Document lines come back with the headers, since the netting
    /// is per item.
    /// </remarks>
    Task<List<SAPCreditNote>> GetCreditNotesByCustomersAsync(
        IEnumerable<string> cardCodes,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The version fields of every credit note SAP last changed inside the date range: DocEntry,
    /// UpdateDate, UpdateTime, DocumentStatus, Cancelled and DocTotal, with no lines.
    /// </summary>
    /// <remarks>
    /// What the projection sweep polls, so that it fetches a whole document only when one of these
    /// has moved. SAP's UpdateDate carries no time, so the window has to span whole days.
    /// </remarks>
    Task<List<SAPCreditNote>> GetCreditNoteVersionsUpdatedSinceAsync(DateTime fromUpdateDate, DateTime toUpdateDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// The named credit notes, whole, with their lines, as the date-range reads return them (so
    /// without UpdateTime). Unknown DocEntries are left out.
    /// </summary>
    Task<List<SAPCreditNote>> GetCreditNotesByDocEntriesAsync(IEnumerable<int> docEntries, CancellationToken cancellationToken = default);
    Task<DateTime?> GetEarliestCreditNoteDateAsync(CancellationToken cancellationToken = default);

    /// <summary>Always returns an empty list.</summary>
    /// <remarks>
    /// Service Layer refuses the <c>DocumentLines/any()</c> filter this would need, so the implementation
    /// is a stub. It is no record of what an invoice has been credited: SAP's is the invoice lines'
    /// <c>RemainingOpenQuantity</c>, which the credit-note guard reads.
    /// </remarks>
    Task<List<SAPCreditNote>> GetCreditNotesByInvoiceAsync(int invoiceDocEntry, CancellationToken cancellationToken = default);
    Task<int> GetCreditNotesCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a credit note (A/R Credit Memo) in SAP Business One
    /// </summary>
    /// <summary>
    /// The credit note SAP already holds under this request reference, if any.
    /// </summary>
    /// <remarks>
    /// The counterpart of <see cref="GetInvoiceByVanSaleOrderAsync"/> for credit notes, and the
    /// reason <c>NumAtCard</c> is written on the way out: a credit note posted without one leaves
    /// nothing in SAP that a retry can ask about, so a post whose reply was lost can only be found
    /// by a person. Throws rather than answering null when SAP cannot be asked — treating "I could
    /// not ask" as "it is not there" is how a return gets credited twice.
    /// </remarks>
    Task<SAPCreditNote?> GetCreditNoteByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    Task<SAPCreditNote> CreateCreditNoteAsync(CreateCreditNoteRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a credit note (A/R Credit Memo) in SAP Business One.
    /// </summary>
    Task CancelCreditNoteAsync(int docEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// The reasons a credit note line may carry, as SAP itself defines them.
    /// </summary>
    /// <remarks>
    /// These are the valid values of <c>U_Reasons</c>, a line-level user field on <c>RIN1</c>.
    /// They are read rather than held in the app because the list is maintained in SAP and differs
    /// between company databases — production carries the cancellation reasons, the test database
    /// an older list — and because the field rejects any value that is not one of them.
    /// </remarks>
    Task<IReadOnlyList<SapDocumentLineReason>> GetCreditNoteLineReasonsAsync(CancellationToken cancellationToken = default);

    // Exchange Rate Operations
    /// <summary>
    /// Gets all exchange rates from SAP Business One
    /// </summary>
    Task<List<SAPExchangeRate>> GetExchangeRatesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the current exchange rate for a specific currency against the local currency from SAP
    /// </summary>
    Task<SAPExchangeRate?> GetExchangeRateAsync(string currency, DateTime? date = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The rate SAP has keyed for <paramref name="currency"/> on <paramref name="date"/>, through
    /// <c>SBOBobService_GetCurrencyRate</c> — the rate a document in that currency dated that day is
    /// booked at. "None keyed" (SAP -4006) is an answer; any other failure throws.
    /// </summary>
    Task<SapCurrencyRateLookup> GetCurrencyRateAsync(string currency, DateTime date, CancellationToken cancellationToken = default);

    /// <summary>
    /// The company's local currency and whether its rates are quoted directly or indirectly.
    /// </summary>
    Task<SapCurrencyRateSettings> GetCurrencyRateSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Every price list's base list, factor and currency. A list whose base is another list holds
    /// prices that are a fixed multiple of that list's, whatever the exchange rate does.
    /// </summary>
    Task<IReadOnlyList<SapPriceListFactor>> GetPriceListFactorsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets currencies defined in SAP Business One
    /// </summary>
    Task<List<SAPCurrency>> GetCurrenciesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Tests the connection to SAP Business One Service Layer
    /// </summary>
    Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks SAP for one warehouse code on the shared session, and throws if it does not answer.
    /// </summary>
    /// <remarks>
    /// What the availability probe calls. Unlike <see cref="TestConnectionAsync"/> it neither forces a
    /// fresh login nor swallows the failure, and unlike the warehouse list it is never answered from a
    /// cache, so a success means SAP served a request just now. It is not retried.
    /// </remarks>
    Task PingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Tests the connection to SAP Business One Service Layer using specific credentials
    /// </summary>
    Task<bool> TestConnectionWithCredentialsAsync(
        string serviceLayerUrl, string companyDb, string userName, string password,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly logs out the current SAP session to free the server-side session slot.
    /// </summary>
    Task LogoutAsync(CancellationToken cancellationToken = default);

    // SAP Attachment Operations
    /// <summary>
    /// Copies a file to the SAP attachments share and creates an Attachments2 metadata record.
    /// Returns the AbsoluteEntry of the created attachment.
    /// </summary>
    Task<int> UploadAttachmentToSAPAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends a file to an existing SAP Attachments2 record.
    /// Returns the unchanged AbsoluteEntry of the attachment.
    /// </summary>
    Task<int> AppendAttachmentToSAPAsync(int attachmentEntry, Stream fileStream, string fileName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Links an existing SAP attachment to an invoice by updating its AttachmentEntry field.
    /// </summary>
    Task LinkAttachmentToInvoiceAsync(int invoiceDocEntry, int attachmentEntry, CancellationToken cancellationToken = default);

    // SAP approval procedure — A/R credit memo drafts held by SAP's own approval procedure. SAP is the
    // source of truth for these; nothing here is mirrored into the local approval engine.

    /// <summary>
    /// One page of the approval requests SAP holds against A/R credit memo drafts, newest first, with
    /// the total for the same status set.
    /// </summary>
    /// <param name="sapStatuses">
    /// The Service Layer's own literals (<see cref="SapApprovalRequestStatuses"/>); an unknown one is
    /// refused before anything is sent.
    /// </param>
    /// <param name="page">Which page, when reading by offset. Ignored when a cursor is given.</param>
    /// <param name="pageSize">How many rows the page holds.</param>
    /// <param name="beforeCode">
    /// Continue below this <c>Code</c> rather than counting <paramref name="page"/> pages in from the
    /// top. The queue is live and newest-first, so an offset page shifts under a reader every time a
    /// credit memo is raised; a cursor does not. Null offsets by <paramref name="page"/> as before.
    /// </param>
    /// <param name="stageCodes">
    /// Only the requests whose current stage is one of these, in the rows and the count alike. Null reads
    /// every stage; an empty collection is refused, because a scope that names nothing must not read as
    /// "everything".
    /// </param>
    /// <param name="filter">
    /// Raised dates and originator, applied in SAP to the rows and the count alike. Null narrows nothing.
    /// </param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    Task<(List<SAPApprovalRequest> Items, int TotalCount)> GetCreditNoteApprovalRequestsAsync(
        IReadOnlyCollection<string> sapStatuses,
        int page,
        int pageSize,
        int? beforeCode = null,
        IReadOnlyCollection<int>? stageCodes = null,
        CreditNoteApprovalRequestFilter? filter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// How many credit memo approval requests SAP holds in these statuses — the same filter, stage scope
    /// included, as <see cref="GetCreditNoteApprovalRequestsAsync"/>, with no rows read.
    /// </summary>
    Task<int> CountCreditNoteApprovalRequestsAsync(
        IReadOnlyCollection<string> sapStatuses,
        IReadOnlyCollection<int>? stageCodes = null,
        CreditNoteApprovalRequestFilter? filter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The SAP users (<c>Users.InternalKey</c>) who raised a credit memo approval request in these
    /// statuses and stages — the choices for the queue's "raised by" filter. Ascending, distinct.
    /// </summary>
    Task<List<int>> GetCreditNoteApprovalOriginatorIdsAsync(
        IReadOnlyCollection<string> sapStatuses,
        IReadOnlyCollection<int>? stageCodes = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The credit memo approval requests in these statuses that hold any of these drafts, as the list
    /// reads them, newest first. Every one of them, however many reads that takes: the draft keys are
    /// cut into filters under the Service Layer's query-string limit.
    /// </summary>
    /// <param name="sapStatuses">The SAP status literals to read; an unknown one is refused.</param>
    /// <param name="draftEntries">The drafts whose requests are wanted.</param>
    /// <param name="stageCodes">Only these stages, as <see cref="GetCreditNoteApprovalRequestsAsync"/>; null reads every stage.</param>
    /// <param name="filter">Raised dates and originator, as <see cref="GetCreditNoteApprovalRequestsAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    Task<List<SAPApprovalRequest>> GetCreditNoteApprovalRequestsForDraftsAsync(
        IReadOnlyCollection<string> sapStatuses,
        IReadOnlyCollection<int> draftEntries,
        IReadOnlyCollection<int>? stageCodes = null,
        CreditNoteApprovalRequestFilter? filter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The A/R credit memo drafts SAP still holds for approval — open, and Pending or Approved — headers
    /// only. A few hundred on production, against thousands of approval requests whose drafts were added
    /// long ago. Capped at 2,000.
    /// </summary>
    Task<List<SAPCreditNote>> GetOpenHeldCreditNoteDraftsAsync(CancellationToken cancellationToken = default);

    /// <summary>One approval request with its approver lines; null when SAP has no such code.</summary>
    Task<SAPApprovalRequest?> GetApprovalRequestAsync(int code, CancellationToken cancellationToken = default);

    /// <summary>
    /// The headers of the A/R credit memo drafts with these DocEntries, without lines. A key that is
    /// not a credit memo draft is simply absent from the answer.
    /// </summary>
    Task<List<SAPCreditNote>> GetCreditNoteDraftsAsync(IReadOnlyCollection<int> docEntries, CancellationToken cancellationToken = default);

    /// <summary>
    /// One draft with its lines; null when there is no such draft. Any draft comes back — the caller
    /// checks <see cref="SAPCreditNote.DocObjectCode"/>.
    /// </summary>
    Task<SAPCreditNote?> GetCreditNoteDraftAsync(int docEntry, CancellationToken cancellationToken = default);

    /// <summary>An attachment record and its file lines; null when there is no such record.</summary>
    Task<SAPAttachment?> GetAttachmentAsync(int absoluteEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// The highest credit note DocEntry in the company, or null if there are none. Read before a draft
    /// is added, it is the line the created credit note must lie past.
    /// </summary>
    Task<int?> GetNewestCreditNoteDocEntryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// This customer's highest-numbered credit note past <paramref name="afterDocEntry"/>, in full with
    /// its lines, or null if there is none. Used to recognise the document a draft became: SAP names it
    /// nowhere else.
    /// </summary>
    Task<SAPCreditNote?> GetNewestCreditNoteForCustomerAsync(string cardCode, int afterDocEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// The credit notes, headers only, that credit each customer exactly the given total. The day bound
    /// is applied loosely — a note entered before its own key's day may come back when another key in
    /// the same read asked for an earlier one — so the caller compares each note against its own day.
    /// Cancelled credit notes and the documents that cancelled them are left out: neither credits anybody.
    /// </summary>
    Task<List<SAPCreditNote>> GetCreditNotesByCustomerTotalsAsync(
        IReadOnlyCollection<SapCreditNoteTotalKey> keys,
        CancellationToken cancellationToken = default);

    Task<SAPUser?> GetSapUserAsync(int internalKey, CancellationToken cancellationToken = default);
    Task<SAPUser?> GetSapUserByCodeAsync(string userCode, CancellationToken cancellationToken = default);

    /// <summary>Several SAP users by internal key, in one read; keys SAP does not know are simply absent.</summary>
    Task<List<SAPUser>> GetSapUsersAsync(IEnumerable<int> internalKeys, CancellationToken cancellationToken = default);

    /// <summary>
    /// The company's SAP user accounts with their lock state, ordered by user code.
    /// </summary>
    /// <param name="search">Matched against both <c>UserCode</c> and <c>UserName</c>; null reads all.</param>
    /// <param name="lockedOnly">Only the accounts SAP is currently keeping out.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <remarks>
    /// One page, capped — a B1 company has tens of users, not thousands, and an administrator looking
    /// for one searches rather than pages. A company that outgrows the cap gets the first page by
    /// user code and has to narrow with <paramref name="search"/>.
    /// </remarks>
    Task<List<SAPUserAccount>> GetSapUserAccountsAsync(
        string? search = null,
        bool lockedOnly = false,
        CancellationToken cancellationToken = default);

    /// <summary>One SAP user account with its lock state; null when SAP has no such key.</summary>
    Task<SAPUserAccount?> GetSapUserAccountAsync(int internalKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets or clears SAP's <c>Locked</c> flag on a user account. Clearing it is what lets an account
    /// locked out by failed sign-ins — or locked by hand in User Setup — sign in again.
    /// </summary>
    /// <remarks>
    /// The Service Layer session has to be a superuser or SAP refuses the write; its refusal surfaces
    /// as <see cref="SapRequestRejectedException"/> carrying SAP's own message.
    /// </remarks>
    Task SetSapUserLockedAsync(int internalKey, bool locked, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets a SAP user account's password. SAP's own password policy decides what it will accept, and
    /// refuses the whole PATCH with its reason when the new password does not meet it.
    /// </summary>
    /// <remarks>
    /// The password is never logged and never read back — <c>UserPassword</c> appears in no
    /// <c>$select</c> this client sends.
    /// </remarks>
    Task ChangeSapUserPasswordAsync(int internalKey, string newPassword, CancellationToken cancellationToken = default);
    Task<SAPApprovalTemplate?> GetApprovalTemplateAsync(int code, CancellationToken cancellationToken = default);
    Task<SAPApprovalStage?> GetApprovalStageAsync(int code, CancellationToken cancellationToken = default);

    /// <summary>
    /// The approval stages named any of <paramref name="names"/>, with their approvers. Turns the stage
    /// names a role is scoped to into the codes the requests carry.
    /// </summary>
    Task<List<SAPApprovalStage>> GetApprovalStagesByNameAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a decision on an approval request. <paramref name="sapDecision"/> is one of
    /// <see cref="SapApprovalDecisions"/>.
    /// </summary>
    /// <remarks>
    /// A null <paramref name="approverUserName"/> records the decision as the session user and sends
    /// no credential; naming an approver requires that approver's password, or SAP answers
    /// <c>400 User code or password is incorrect</c>. Remarks are capped by SAP at 200 characters and
    /// a longer one is refused outright, so the caller truncates. SAP's refusal — not an approver on
    /// the stage, already decided, wrong password — surfaces as
    /// <see cref="SapRequestRejectedException"/>; a transport failure as whatever the transport threw.
    /// </remarks>
    Task SubmitApprovalDecisionAsync(
        int code,
        string? approverUserName,
        string? approverPassword,
        string sapDecision,
        string? remarks,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Converts an approved draft into its real document (<c>DraftsService_SaveDraftToDocument</c>).
    /// Returns the created document's DocEntry when SAP's answer names it, otherwise null — the
    /// approval request's <c>ObjectEntry</c> is then the way to find it.
    /// </summary>
    Task<int?> SaveDraftToDocumentAsync(int draftDocEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// A draft's lines with their batch and serial allocations, read whole. Null when the draft does not exist.
    /// </summary>
    Task<SAPDraftAllocations?> GetDraftAllocationsAsync(int draftDocEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes line quantities on a draft (<c>PATCH Drafts(n)</c>), moving each line's batches by the
    /// deltas given. An approved draft stays approved: measured on KEFALOS_TEST_3, 2026-11-09.
    /// </summary>
    Task UpdateDraftLineQuantitiesAsync(
        int draftDocEntry,
        IReadOnlyList<SapDraftLineQuantityChange> changes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams one attached file through the Service Layer (<c>Attachments2(n)/$value</c>). The stream
    /// owns the SAP response; dispose it when done.
    /// </summary>
    /// <remarks>
    /// Throws <see cref="SapRequestRejectedException"/> carrying SAP's own message when it will not
    /// serve the bytes — including the 404 it answers when the Service Layer's attachments folder is
    /// not mounted, which is a server configuration fault and not a missing file. Where that is the
    /// landscape, read from the share instead (<c>CreditNoteApprovals:AttachmentReadMode</c>).
    /// </remarks>
    Task<SapAttachmentDownload?> DownloadAttachmentAsync(int absoluteEntry, string fileNameWithExtension, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one attached file straight off the attachments share (<c>SAP:AttachmentsPath</c>), for a
    /// Service Layer that cannot serve the folder itself. Null when the file is not there.
    /// </summary>
    Task<SapAttachmentDownload?> ReadAttachmentFromShareAsync(SAPAttachmentLine line, CancellationToken cancellationToken = default);

    // SAP approval procedure — inventory transfers keyed in the B1 client and held for approval. As for
    // the credit memos, SAP is the source of truth and nothing is mirrored into the local engine.

    /// <summary>
    /// One page of the inventory transfer and transfer request drafts that are approved and still open —
    /// waiting for somebody to add them — newest first, with the total for the same filter.
    /// </summary>
    /// <param name="page">Which page, when reading by offset. Ignored when a cursor is given.</param>
    /// <param name="pageSize">How many rows the page holds.</param>
    /// <param name="beforeDocEntry">Continue below this draft DocEntry rather than counting pages in from the top.</param>
    /// <param name="fromWarehouses">
    /// Only drafts leaving one of these warehouses, in the rows and the count alike. Null reads every
    /// warehouse; an empty collection is refused, because a scope that names nothing must not read as
    /// "everything".
    /// </param>
    /// <param name="filter">
    /// What else the queue is narrowed to — the kind (transfers, requests, or both when null), warehouses,
    /// creation day, attachment, number.
    /// </param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    Task<(List<SAPStockTransferDraft> Items, int TotalCount)> GetApprovedStockTransferDraftsAsync(
        int page,
        int pageSize,
        int? beforeDocEntry = null,
        IReadOnlyCollection<string>? fromWarehouses = null,
        SapTransferDraftFilter? filter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// How many approved, open drafts the same filter matches, without reading any — what the page's
    /// kind switch shows for the kind it is not reading.
    /// </summary>
    Task<int> CountApprovedStockTransferDraftsAsync(
        IReadOnlyCollection<string>? fromWarehouses = null,
        SapTransferDraftFilter? filter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The approval requests holding these drafts — <c>ObjectType 67</c> for a transfer draft,
    /// <c>1250000001</c> for a transfer request draft. A draft can be held by more than one request, one
    /// per template that matched it.
    /// </summary>
    Task<List<SAPApprovalRequest>> GetStockTransferApprovalRequestsAsync(
        IReadOnlyCollection<int> draftEntries,
        bool withLines = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// One stock transfer draft with its lines and their batch and serial picks; null when there is no
    /// such draft. Any draft comes back — the caller checks <see cref="SAPStockTransferDraft.DocObjectCode"/>.
    /// </summary>
    Task<SAPStockTransferDraft?> GetStockTransferDraftAsync(int docEntry, CancellationToken cancellationToken = default);

    /// <summary>Whether SAP manages each item by batch or serial; an item SAP does not know is absent.</summary>
    Task<IReadOnlyDictionary<string, SapItemManagement>> GetItemManagementAsync(
        IReadOnlyCollection<string> itemCodes,
        CancellationToken cancellationToken = default);

    /// <summary>The highest stock transfer DocEntry SAP holds, or null when it holds none.</summary>
    Task<int?> GetNewestStockTransferDocEntryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The stock transfers posted after <paramref name="afterDocEntry"/> between these warehouses,
    /// oldest first and a bounded window of them — how the transfer an add produced is recognised.
    /// </summary>
    Task<List<InventoryTransfer>> GetStockTransfersAfterAsync(
        int afterDocEntry,
        string? fromWarehouse,
        string? toWarehouse,
        CancellationToken cancellationToken = default);

    /// <summary>The highest inventory transfer request DocEntry SAP holds, or null when it holds none.</summary>
    Task<int?> GetNewestInventoryTransferRequestDocEntryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The inventory transfer requests raised after <paramref name="afterDocEntry"/> between these
    /// warehouses, oldest first and a bounded window of them — how the request an add produced is recognised.
    /// </summary>
    Task<List<InventoryTransferRequest>> GetInventoryTransferRequestsAfterAsync(
        int afterDocEntry,
        string? fromWarehouse,
        string? toWarehouse,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds an approved stock transfer or transfer request draft as the real document
    /// (<c>POST StockTransferDrafts(n)/SaveDraftToDocument</c>). Returns the created document's DocEntry
    /// when SAP's answer names it, otherwise null.
    /// </summary>
    /// <remarks>
    /// SAP's refusal — an unapproved draft, a batch or serial selection that is not complete, too little
    /// stock — surfaces as <see cref="SapRequestRejectedException"/> carrying SAP's own message.
    /// </remarks>
    Task<int?> SaveStockTransferDraftToDocumentAsync(int draftDocEntry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rewrites a posted inventory transfer's remarks (<c>PATCH StockTransfers(n)</c>, Comments only) — the
    /// one field of a posted transfer B1 lets you change, as its client does.
    /// </summary>
    Task UpdateStockTransferCommentsAsync(int docEntry, string comments, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every SAP approval template with its document types, conditions and the user queries they name
    /// — what decides whether SAP would hold an inventory transfer between two warehouses.
    /// </summary>
    Task<List<SAPApprovalTemplateCondition>> GetApprovalTemplateConditionsAsync(CancellationToken cancellationToken = default);

    /// <summary>The user queries (OUQR) with these internal keys, with their SQL text.</summary>
    Task<List<SAPUserQuery>> GetUserQueriesAsync(IReadOnlyCollection<int> internalKeys, CancellationToken cancellationToken = default);

    /// <summary>
    /// The inventory transfer drafts (<c>DocObjectCode 67</c>) carrying <paramref name="orderNumber"/> in
    /// <c>U_OrderNumber</c>, newest first, headers only.
    /// </summary>
    Task<List<SAPStockTransferDraft>> FindStockTransferDraftsByOrderNumberAsync(string orderNumber, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves an inventory transfer as a SAP draft (<c>POST StockTransferDrafts</c>) with the lines and
    /// batch picks <see cref="CreateInventoryTransferAsync(CreateInventoryTransferRequest, CancellationToken)"/>
    /// would post. No stock moves.
    /// </summary>
    Task<SAPStockTransferDraft> CreateStockTransferDraftAsync(CreateInventoryTransferRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts a message in SAP users' B1 inbox (Messages/Alerts Overview, <c>POST Messages</c>), from the
    /// Service Layer's session user. One attempt only. Answers the message's code when SAP names it.
    /// </summary>
    Task<int?> SendInboxMessageAsync(SapInboxMessage message, CancellationToken cancellationToken = default);

    // Quotation Operations (from SAP)
    Task<List<SAPQuotation>> GetQuotationsFromSAPAsync(CancellationToken cancellationToken = default);
    Task<List<SAPQuotation>> GetPagedQuotationsFromSAPAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<SAPQuotation?> GetQuotationByDocEntryAsync(int docEntry, CancellationToken cancellationToken = default);
    Task<SAPQuotation?> GetQuotationByOrderNumberAsync(string orderNumber, CancellationToken cancellationToken = default);
    Task<List<SAPQuotation>> GetQuotationsByCustomerAsync(string cardCode, CancellationToken cancellationToken = default);
    Task<List<SAPQuotation>> GetQuotationsByDateRangeAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);
    Task<int> GetQuotationsCountAsync(string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);
    Task<SAPQuotation> CreateQuotationAsync(ShopInventory.Models.Entities.QuotationEntity quotation, string externalOrderNumber, CancellationToken cancellationToken = default);
}
