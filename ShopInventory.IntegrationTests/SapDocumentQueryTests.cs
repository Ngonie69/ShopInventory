using ShopInventory.Models;

namespace ShopInventory.IntegrationTests;

/// <summary>
/// Asks a real Service Layer to accept every document query this codebase builds.
/// </summary>
/// <remarks>
/// This is the gap that let three broken URLs reach main. The unit tests check that each $select
/// names only fields present in the committed metadata, and that the literals interpolate — neither
/// proves SAP accepts the finished URL. An unknown field or a malformed filter is a 400, which
/// surfaces here as an exception carrying SAP's own error text.
///
/// Every test is read-only. Nothing here creates, patches or cancels a document, and the SQL-backed
/// methods are deliberately excluded: those provision SQLQueries objects, which this SAP instance
/// cannot practically delete, so running them repeatedly would leave litter behind.
/// </remarks>
[Collection("SAP")]
public class SapDocumentQueryTests(SapClientFixture fixture)
{
    private static readonly DateTime FromDate = DateTime.UtcNow.Date.AddDays(-30);
    private static readonly DateTime ToDate = DateTime.UtcNow.Date;

    [SapFact]
    public async Task Purchase_order_list_is_accepted()
        => await ShouldBeAccepted(() => fixture.Client.GetPurchaseOrdersFromSAPAsync());

    [SapFact]
    public async Task Credit_note_list_is_accepted()
        => await ShouldBeAccepted(() => fixture.Client.GetCreditNotesAsync());

    [SapFact]
    public async Task Quotation_list_is_accepted()
        => await ShouldBeAccepted(() => fixture.Client.GetQuotationsFromSAPAsync());

    [SapFact]
    public async Task Sales_order_list_is_accepted()
        => await ShouldBeAccepted(() => fixture.Client.GetSalesOrdersAsync());

    [SapFact]
    public async Task Paged_document_lists_are_accepted()
    {
        await ShouldBeAccepted(() => fixture.Client.GetPagedPurchaseRequestsAsync(1, 5));
        await ShouldBeAccepted(() => fixture.Client.GetPagedPurchaseQuotationsAsync(1, 5));
        await ShouldBeAccepted(() => fixture.Client.GetPagedGoodsReceiptPurchaseOrdersAsync(1, 5));
        await ShouldBeAccepted(() => fixture.Client.GetPagedPurchaseInvoicesAsync(1, 5));
        await ShouldBeAccepted(() => fixture.Client.GetPagedCreditNotesAsync(1, 5));
        await ShouldBeAccepted(() => fixture.Client.GetPagedQuotationsFromSAPAsync(1, 5));
        await ShouldBeAccepted(() => fixture.Client.GetPagedIncomingPaymentsAsync(1, 5));
    }

    [SapFact]
    public async Task Date_ranged_document_lists_are_accepted()
    {
        await ShouldBeAccepted(() => fixture.Client.GetPurchaseOrdersByDateRangeAsync(FromDate, ToDate));
        await ShouldBeAccepted(() => fixture.Client.GetPurchaseInvoicesByDateRangeAsync(FromDate, ToDate));
        await ShouldBeAccepted(() => fixture.Client.GetCreditNotesByDateRangeAsync(FromDate, ToDate));
        await ShouldBeAccepted(() => fixture.Client.GetQuotationsByDateRangeAsync(FromDate, ToDate));
        await ShouldBeAccepted(() => fixture.Client.GetIncomingPaymentsByDateRangeAsync(FromDate, ToDate));
    }

    [SapFact]
    public async Task Inventory_transfer_queries_are_accepted()
    {
        var warehouses = await fixture.Client.GetWarehousesAsync();
        var warehouseCode = warehouses.FirstOrDefault()?.WarehouseCode;
        Assert.False(
            string.IsNullOrWhiteSpace(warehouseCode),
            "SAP returned no warehouses, so the transfer queries cannot be exercised. Point these tests at a company with data.");

        await ShouldBeAccepted(() => fixture.Client.GetPagedInventoryTransfersToWarehouseAsync(warehouseCode!, 1, 5));
        await ShouldBeAccepted(() => fixture.Client.GetInventoryTransfersByDateRangeAsync(warehouseCode!, FromDate, ToDate));
        await ShouldBeAccepted(() => fixture.Client.GetInventoryTransfersTouchingWarehouseAsync(warehouseCode!, FromDate, ToDate));
        await ShouldBeAccepted(() => fixture.Client.GetInventoryTransferRequestsByWarehouseAsync(warehouseCode!, FromDate));
    }

    [SapFact]
    public async Task Reference_data_queries_are_accepted()
    {
        await ShouldBeAccepted(() => fixture.Client.GetWarehousesAsync());
        await ShouldBeAccepted(() => fixture.Client.GetGLAccountsAsync());
        await ShouldBeAccepted(() => fixture.Client.GetCostCentresAsync());
        await ShouldBeAccepted(() => fixture.Client.GetCurrenciesAsync());
        await ShouldBeAccepted(() => fixture.Client.GetCostCentresByDimensionAsync(1));
    }

    [SapFact]
    public async Task Inventory_count_queries_are_accepted()
    {
        List<InventoryCounting> counts = [];
        await ShouldBeAccepted(async () => counts = await fixture.Client.GetInventoryCountingsAsync(null, null, 5));
        await ShouldBeAccepted(() => fixture.Client.GetInventoryCountingsAsync("cdsOpen", "2", 5));
        await ShouldBeAccepted(() => fixture.Client.GetInventoryCountingsAsync("cdsClosed", "December", 5));
        await ShouldBeAccepted(() => fixture.Client.GetInventoryCountingsByDateAsync(DateTime.UtcNow.Date.AddDays(-30), DateTime.UtcNow.Date, 5));

        Assert.True(counts.Count > 0, "SAP returned no inventory counts, so a count's lines cannot be read.");
        InventoryCounting? count = null;
        await ShouldBeAccepted(async () => count = await fixture.Client.GetInventoryCountingAsync(counts[0].DocumentEntry));

        // Accepted is not enough: a $select naming the lines was accepted and returned none.
        Assert.True(
            count?.InventoryCountingLines is { Count: > 0 },
            $"Count {counts[0].DocumentEntry} came back with no lines.");

        var counters = counts
            .Where(count => count.SingleCounterType == "ctUser" && count.SingleCounterID is > 0)
            .Select(count => count.SingleCounterID!.Value);
        await ShouldBeAccepted(() => fixture.Client.GetSapUsersAsync(counters));
    }

    [SapFact]
    public async Task Batched_customer_queries_are_accepted()
    {
        var cardCodes = await TakeCustomerCodesAsync(3);
        Assert.False(
            cardCodes.Count == 0,
            "SAP returned no customers, so the batched customer queries cannot be exercised. Point these tests at a company with data.");

        await ShouldBeAccepted(() => fixture.Client.GetInvoicesByCustomersAsync(cardCodes, FromDate, ToDate));
        await ShouldBeAccepted(() => fixture.Client.GetOpenInvoicesByCustomersAsync(cardCodes));
        await ShouldBeAccepted(() => fixture.Client.GetIncomingPaymentsByCustomersAsync(cardCodes, FromDate, ToDate));
    }

    [SapFact]
    public async Task The_tills_customer_invoice_reads_are_accepted()
    {
        var cardCode = (await TakeCustomerCodesAsync(1)).First();

        await ShouldBeAccepted(() => fixture.Client.GetInvoicesByCustomerAsync(cardCode));
        await ShouldBeAccepted(() => fixture.Client.GetInvoicesByCustomerAsync(cardCode, FromDate, ToDate));
        await ShouldBeAccepted(() => fixture.Client.GetInvoicesByCustomerAsync(
            cardCode, FromDate, ToDate, includeDocumentLines: true));
    }

    [SapFact]
    public async Task The_paged_invoice_reads_are_accepted()
    {
        var cardCode = (await TakeCustomerCodesAsync(1)).First();

        await ShouldBeAccepted(() => fixture.Client.GetPagedInvoicesByOffsetAsync(0, 5, CancellationToken.None));
        await ShouldBeAccepted(() => fixture.Client.GetPagedInvoicesByOffsetAsync(
            0, 5, cardCode: cardCode, fromDate: FromDate, toDate: ToDate, includeDocumentLines: true, afterDocEntry: 0));
    }

    /// <summary>
    /// Whether <c>Invoices</c> accepts the foreign tax and paid amounts. Nothing selects them yet: once this
    /// has passed, the till's customer reads can, and a ZiG invoice's tax on the list is then SAP's own
    /// figure rather than one converted to within a few cents of it.
    /// </summary>
    [SapFact]
    public async Task An_invoices_foreign_tax_and_paid_amounts_can_be_selected()
    {
        var cardCodes = await TakeCustomerCodesAsync(3);
        var invoice = (await fixture.Client.GetInvoicesByCustomersAsync(cardCodes, FromDate, ToDate)).FirstOrDefault();
        Assert.True(invoice is not null, "None of the customers read has an invoice in the window, so nothing was asked.");

        await ShouldBeAccepted(() => fixture.Client.GetInvoiceFieldsAsync(
            invoice.DocEntry, ["DocTotalFc", "VatSumFc", "PaidToDateFC"]));
    }

    [SapFact]
    public async Task Batched_order_number_probe_is_accepted()
    {
        // Order numbers that cannot exist: the point is that SAP accepts the ORed filter, not that
        // it matches anything.
        var resolved = await fixture.Client.GetSalesOrdersByOrderNumbersAsync(
            ["INTEGRATION-TEST-DOES-NOT-EXIST-1", "INTEGRATION-TEST-DOES-NOT-EXIST-2"]);

        Assert.Empty(resolved);
    }

    [SapFact]
    public async Task Business_partner_search_accepts_a_quote_in_the_term()
    {
        // The escaping fix. Unescaped, the quote closes the literal and SAP rejects the filter.
        await ShouldBeAccepted(() => fixture.Client.SearchBusinessPartnersAsync("O'Brien"));
        await ShouldBeAccepted(() => fixture.Client.SearchBusinessPartnersAsync("a&b"));
    }

    [SapFact]
    public async Task Item_lookup_is_accepted_and_returns_the_bound_fields()
    {
        var items = await fixture.Client.GetAllItemsAsync();
        var itemCode = items.FirstOrDefault()?.ItemCode;
        Assert.False(
            string.IsNullOrWhiteSpace(itemCode),
            "SAP returned no items, so the item lookup cannot be exercised. Point these tests at a company with data.");

        var item = await fixture.Client.GetItemByCodeAsync(itemCode!);

        Assert.NotNull(item);
        Assert.Equal(itemCode, item.ItemCode);
        // $select must not have dropped a field the model binds.
        Assert.False(string.IsNullOrWhiteSpace(item.ItemName), "ItemName came back empty; check ItemSelect.");
    }

    private async Task<List<string>> TakeCustomerCodesAsync(int count)
    {
        var partners = await fixture.Client.GetBusinessPartnersAsync();
        return [.. partners
            .Where(partner => !string.IsNullOrWhiteSpace(partner.CardCode))
            .Select(partner => partner.CardCode!)
            .Take(count)];
    }

    /// <summary>
    /// Runs a query and fails with SAP's own words when it is rejected. The result may legitimately
    /// be empty — a test company need not hold any given document type — so nothing asserts on
    /// count.
    /// </summary>
    [SapFact]
    public async Task The_automatic_send_scan_reads_new_invoices_oldest_first_from_a_watermark()
    {
        // The scan's watermark arithmetic assumes SAP honours the order and the bound, and its paging
        // assumes a full page comes back - the 20-row default would silently stall a backlog.
        var latest = await fixture.Client.GetLatestInvoiceDocEntryAsync();
        Assert.True(latest is > 200, "SAP returned no invoices, so the scan reads cannot be exercised. Point these tests at a company with data.");

        var after = latest!.Value - 200;
        var page = await fixture.Client.GetInvoiceDeliveryHeadersAfterDocEntryAsync(after, 30);

        Assert.Equal(30, page.Count);
        Assert.All(page, invoice => Assert.True(invoice.DocEntry > after));
        Assert.Equal(page.Select(invoice => invoice.DocEntry).OrderBy(docEntry => docEntry), page.Select(invoice => invoice.DocEntry));
        Assert.All(page, invoice => Assert.True(invoice.DocEntry <= latest.Value));
    }

    private static async Task ShouldBeAccepted<T>(Func<Task<T>> query)
    {
        try
        {
            await query();
        }
        catch (Exception ex)
        {
            Assert.Fail($"SAP rejected the query: {ex.Message}");
        }
    }
}
