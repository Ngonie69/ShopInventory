using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.VanSalesDocuments;
using ShopInventory.Features.VanSalesDocuments.Queries.GetVanSalesCreditNotes;
using ShopInventory.Features.VanSalesDocuments.Queries.GetVanSalesInvoice;
using ShopInventory.Features.VanSalesDocuments.Queries.GetVanSalesInvoices;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// The Van Sales → Invoices and Credit Notes pages list what the van sales app created, and say where each
/// document stands with ZIMRA and with SAP.
///
/// The failure these guard against is a list that looks complete and is not: a sale that was fiscalised but
/// never invoiced missing from it, a basket that was never a sale shown as one, or an online sale shown twice
/// because its receipt row is read as a second sale. None of those throws; each is just a wrong page.
/// </summary>
public sealed class VanSalesDocumentsTests : IDisposable
{
    private static readonly Guid Rep = Guid.Parse("77777777-7777-7777-7777-777777777777");

    /// <summary>A CAT trading day, and 09:00 UTC inside it.</summary>
    private static readonly DateTime Day = new(2026, 9, 15);
    private static readonly DateTime DuringDayUtc = new(2026, 9, 15, 9, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public VanSalesDocumentsTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        _context.Users.Add(new User
        {
            Id = Rep,
            Username = "van008",
            FirstName = "Tendai",
            LastName = "Moyo",
            PasswordHash = "x",
            Role = "Sales",
            IsActive = true
        });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // --- Invoices ---

    [Fact]
    public async Task A_posted_online_sale_is_listed_once_with_its_receipt()
    {
        AddReservation("VAN-1", ReservationStatus.Confirmed, docEntry: 501, docNum: 9501);
        AddReceiptRow("VAN-1", signed: true, docNum: 9501);

        var result = await ListInvoicesAsync();

        var row = Assert.Single(result.Rows);
        Assert.Equal(VanSalesDocumentStates.Complete, row.State);
        Assert.Equal("vc-VAN-1", row.FiscalVerificationCode);
        Assert.Equal(9501, row.SapDocNum);
        Assert.Equal("Tendai Moyo", row.RepName);
        Assert.Equal("Mbare Corner Shop", row.CustomerName);
        Assert.True(row.AmountIncludesVat);
        Assert.Equal(115.50m, row.Amount);
    }

    /// <summary>The case the fiscalise-first change creates, and the one an operator most needs to find.</summary>
    [Fact]
    public async Task A_sale_fiscalised_but_not_in_SAP_is_listed_as_awaiting_SAP()
    {
        AddReservation("VAN-2", ReservationStatus.Pending);
        AddReceiptRow("VAN-2", signed: true);

        var row = Assert.Single((await ListInvoicesAsync()).Rows);

        Assert.Equal(VanSalesDocumentStates.AwaitingSap, row.State);
        Assert.Null(row.SapDocNum);
    }

    [Fact]
    public async Task A_sale_SAP_keeps_refusing_needs_attention()
    {
        AddReservation("VAN-3", ReservationStatus.Pending);
        AddReceiptRow("VAN-3", signed: true, postingError: "Quantity falls into negative inventory");

        var row = Assert.Single((await ListInvoicesAsync()).Rows);

        Assert.Equal(VanSalesDocumentStates.NeedsAttention, row.State);
        Assert.Contains("negative inventory", row.Problem);
    }

    [Fact]
    public async Task A_basket_that_never_became_a_sale_is_not_listed()
    {
        AddReservation("VAN-HELD", ReservationStatus.Pending);
        AddReservation("VAN-GONE", ReservationStatus.Cancelled);
        AddReservation("VAN-LAPSED", ReservationStatus.Expired);

        Assert.Empty((await ListInvoicesAsync()).Rows);
    }

    /// <summary>
    /// INV48192 on 2026-12-16: the device refused the sale, the save recording the refusal failed, and the
    /// row stayed Pending while its stock hold lapsed. No receipt, no invoice — and the page left it out,
    /// because it was neither signed nor held, so nobody at the office could find it.
    /// </summary>
    [Fact]
    public async Task An_online_sale_never_signed_whose_stock_hold_lapsed_needs_attention()
    {
        AddReservation("VAN-STUCK", ReservationStatus.Expired);
        AddReceiptRow("VAN-STUCK", signed: false);

        var result = await ListInvoicesAsync();

        var row = Assert.Single(result.Rows);
        Assert.Equal(VanSalesDocumentStates.NeedsAttention, row.State);
        Assert.Contains("stock hold has lapsed", row.Problem);
        Assert.Null(row.FiscalReceiptNumber);
        Assert.Null(row.SapDocNum);
        Assert.Equal(1, result.Counts.NeedsAttention);

        // And the sale number the handset shows the rep finds it.
        var searched = await ListInvoicesAsync(search: row.SaleNumber);
        Assert.Equal("VAN-STUCK", Assert.Single(searched.Rows).Reference);
    }

    [Fact]
    public async Task The_drawer_offers_to_close_an_unsigned_sale_only_once_its_hold_lapsed()
    {
        AddReservation("VAN-LAPSED", ReservationStatus.Expired);
        AddReceiptRow("VAN-LAPSED", signed: false);
        AddReservation("VAN-HOLDING", ReservationStatus.Pending);
        AddReceiptRow("VAN-HOLDING", signed: false);
        AddReservation("VAN-SIGNED", ReservationStatus.Confirmed, docEntry: 701, docNum: 9701);
        AddReceiptRow("VAN-SIGNED", signed: true, docNum: 9701);
        await _context.SaveChangesAsync();

        var lapsed = await InvoiceHandler().Handle(new GetVanSalesInvoiceQuery("VAN-LAPSED"), CancellationToken.None);
        var holding = await InvoiceHandler().Handle(new GetVanSalesInvoiceQuery("VAN-HOLDING"), CancellationToken.None);
        var signed = await InvoiceHandler().Handle(new GetVanSalesInvoiceQuery("VAN-SIGNED"), CancellationToken.None);

        Assert.Null(lapsed.Value.CloseRefusal);
        Assert.Contains("may still be signing", holding.Value.CloseRefusal);
        Assert.Contains("fiscal receipt", signed.Value.CloseRefusal);
    }

    [Fact]
    public async Task An_online_sale_the_device_refused_says_why()
    {
        AddReservation("VAN-REFUSED", ReservationStatus.Expired);
        AddReceiptRow(
            "VAN-REFUSED",
            signed: false,
            status: DesktopSaleFiscalizationStatus.Failed,
            fiscalError: "UNCONFIRMED_SUBMISSION_BLOCKED: Device 46669 has a receipt sent to ZIMRA without a confirmed answer");

        var row = Assert.Single((await ListInvoicesAsync()).Rows);

        Assert.Equal(VanSalesDocumentStates.NeedsAttention, row.State);
        Assert.Contains("UNCONFIRMED_SUBMISSION_BLOCKED", row.Problem);
        Assert.Contains("no receipt and is not in SAP", row.Problem);
    }

    /// <summary>
    /// The row is written just before the device is called, so Pending with the stock still held may be a
    /// request waiting on the device this second. That is in progress, not a failure.
    /// </summary>
    [Fact]
    public async Task An_online_sale_still_being_signed_is_listed_in_progress()
    {
        AddReservation("VAN-SIGNING", ReservationStatus.Pending);
        AddReceiptRow("VAN-SIGNING", signed: false);

        var row = Assert.Single((await ListInvoicesAsync()).Rows);

        Assert.Equal(VanSalesDocumentStates.InProgress, row.State);
        Assert.Null(row.Problem);
    }

    [Fact]
    public async Task A_queued_conversion_is_listed_before_it_is_signed()
    {
        var reservation = AddReservation("VAN-CONV", ReservationStatus.Pending);
        _context.InvoiceQueue.Add(new InvoiceQueueEntity
        {
            ReservationId = reservation.ReservationId,
            ExternalReference = "VAN-CONV",
            CustomerCode = "C-1",
            InvoicePayload = "{}",
            Status = InvoiceQueueStatus.Pending,
            SourceSystem = SaleSourceSystems.VanSales
        });
        await _context.SaveChangesAsync();

        var row = Assert.Single((await ListInvoicesAsync()).Rows);

        Assert.Equal(VanSalesDocumentStates.InProgress, row.State);
    }

    /// <summary>
    /// An online sale from before receipts were stored has no row of its own; the fiscal log, asked by
    /// DocNum, is what says it was fiscalised.
    /// </summary>
    [Fact]
    public async Task An_older_online_sale_takes_its_fiscal_status_from_the_fiscal_log()
    {
        AddReservation("VAN-OLD", ReservationStatus.Confirmed, docEntry: 400, docNum: 9400);
        _context.DesktopFiscalTransactions.Add(new DesktopFiscalTransactionEntity
        {
            ClientTransactionId = "invoice-fiscalisation-9400",
            DocumentType = "Invoice",
            DocNum = 9400,
            Status = "Success",
            VerificationCode = "vc-9400",
            ReceiptGlobalNo = 77
        });

        AddReservation("VAN-UNSIGNED", ReservationStatus.Confirmed, docEntry: 401, docNum: 9401);
        await _context.SaveChangesAsync();

        var rows = (await ListInvoicesAsync()).Rows.ToDictionary(r => r.Reference);

        Assert.Equal(VanSalesDocumentStates.Complete, rows["VAN-OLD"].State);
        Assert.Equal("vc-9400", rows["VAN-OLD"].FiscalVerificationCode);
        Assert.Equal(VanSalesDocumentStates.NotFiscalised, rows["VAN-UNSIGNED"].State);
    }

    [Fact]
    public async Task An_offline_sale_is_listed_and_other_sources_are_not()
    {
        AddOfflineSale("VAN-OFF", SaleSourceSystems.VanSales, docNum: 9600);
        AddOfflineSale("TILL-1", SaleSourceSystems.ShopTill, docNum: 9601);

        var row = Assert.Single((await ListInvoicesAsync()).Rows);

        Assert.Equal("VAN-OFF", row.Reference);
        Assert.Equal("Offline", row.Channel);
        Assert.Equal(VanSalesDocumentStates.Complete, row.State);
    }

    [Fact]
    public async Task The_state_counts_are_taken_before_the_state_filter()
    {
        AddReservation("VAN-A", ReservationStatus.Confirmed, docEntry: 1, docNum: 91);
        AddReceiptRow("VAN-A", signed: true, docNum: 91);
        AddReservation("VAN-B", ReservationStatus.Pending);
        AddReceiptRow("VAN-B", signed: true);

        var result = await ListInvoicesAsync(state: VanSalesDocumentStates.AwaitingSap);

        Assert.Equal("VAN-B", Assert.Single(result.Rows).Reference);
        Assert.Equal(2, result.Counts.All);
        Assert.Equal(1, result.Counts.Complete);
        Assert.Equal(1, result.Counts.AwaitingSap);
    }

    [Fact]
    public async Task The_detail_carries_the_lines_and_the_QR()
    {
        AddReservation("VAN-D", ReservationStatus.Confirmed, docEntry: 700, docNum: 9700);
        AddReceiptRow("VAN-D", signed: true, docNum: 9700);
        await _context.SaveChangesAsync();

        var result = await InvoiceHandler()
            .Handle(new GetVanSalesInvoiceQuery("VAN-D"), CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        Assert.Equal("qr-VAN-D", result.Value.FiscalQrCode);
        Assert.Equal("CHS001", Assert.Single(result.Value.Lines).ItemCode);
    }

    [Fact]
    public async Task A_reference_the_app_did_not_create_is_not_found()
    {
        var result = await InvoiceHandler()
            .Handle(new GetVanSalesInvoiceQuery("WEB-123"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("VanSalesDocuments.InvoiceNotFound", result.FirstError.Code);
    }

    [Fact]
    public async Task The_channel_filter_narrows_the_list_and_its_counts_but_not_the_channel_counts()
    {
        AddReservation("VAN-ON", ReservationStatus.Confirmed, docEntry: 11, docNum: 911);
        AddReceiptRow("VAN-ON", signed: true, docNum: 911);
        AddOfflineSale("VAN-OFF-1", SaleSourceSystems.VanSales, docNum: null);
        AddOfflineSale("VAN-OFF-2", SaleSourceSystems.VanSales, docNum: null);

        var result = await ListInvoicesAsync(channel: "offline");

        Assert.All(result.Rows, row => Assert.Equal("Offline", row.Channel));
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.Counts.All);
        Assert.Equal(1, result.Summary.Online);
        Assert.Equal(2, result.Summary.Offline);
    }

    [Fact]
    public async Task An_unknown_channel_is_refused()
    {
        await _context.SaveChangesAsync();

        var result = await new GetVanSalesInvoicesHandler(_context, Options.Create(new TaxSettings())).Handle(
            new GetVanSalesInvoicesQuery(Day, Day, Channel: "Carrier pigeon"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("VanSalesDocuments.UnknownChannel", result.FirstError.Code);
    }

    /// <summary>
    /// The summary cards: money is summed per currency and never across two, a sale with no receipt row is
    /// grossed up from its reservation rather than added in at net, and what SAP has not invoiced is split by
    /// van.
    /// </summary>
    /// <remarks>
    /// VAN-NET is the shape of a converted sales order: confirmed and in SAP, fiscalised from the queue, no
    /// receipt row. It used to be summed at its net 100.00 beside a receipt's gross 115.50, which understated
    /// the period's value by its VAT and left that VAT out of the VAT figure.
    /// </remarks>
    [Fact]
    public async Task The_summary_sums_by_currency_and_splits_what_SAP_has_not_invoiced_by_van()
    {
        AddReservation("VAN-NET", ReservationStatus.Confirmed, docEntry: 21, docNum: 921);
        AddReservation("VAN-GROSS", ReservationStatus.Pending);
        AddReceiptRow("VAN-GROSS", signed: true);
        var zig = AddOfflineSale("VAN-ZIG", SaleSourceSystems.VanSales, docNum: null);
        zig.Currency = "ZWG";
        zig.WarehouseCode = "VAN009";

        var summary = (await ListInvoicesAsync()).Summary;

        var usd = Assert.Single(summary.Totals, t => t.Currency == "USD");
        Assert.Equal(231.00m, usd.Amount);
        Assert.Equal(31.00m, usd.Vat);
        Assert.Equal(2, usd.Count);
        Assert.Equal(0, usd.NetOnlyCount);
        Assert.Equal(50m, Assert.Single(summary.Totals, t => t.Currency == "ZWG").Amount);

        Assert.Equal(2, summary.NotInSapCount);
        var van8 = Assert.Single(summary.NotInSapByVan, v => v.WarehouseCode == "VAN008");
        Assert.Equal(115.50m, van8.Amount);
        Assert.Equal("USD", van8.Currency);
        Assert.Equal("Tendai Moyo", van8.RepName);
        Assert.Equal("ZWG", Assert.Single(summary.NotInSapByVan, v => v.WarehouseCode == "VAN009").Currency);
    }

    /// <summary>
    /// A receiptless sale is taxed line by line at each line's own rate, and one with no lines to tax keeps its
    /// net figure and is counted as net-only rather than passed off as gross.
    /// </summary>
    [Fact]
    public async Task A_sale_with_no_receipt_row_is_grossed_up_at_each_lines_rate()
    {
        var mixed = AddReservation("VAN-MIX", ReservationStatus.Confirmed, docEntry: 31, docNum: 931);
        mixed.Lines.Add(new StockReservationLineEntity
        {
            LineNum = 1, ItemCode = "BRD002", OriginalQuantity = 5, ReservedQuantity = 5,
            UnitPrice = 4m, LineTotal = 20m, WarehouseCode = "VAN008", TaxCode = "O0"
        });
        mixed.TotalValue = 120m;

        var bare = AddReservation("VAN-BARE", ReservationStatus.Confirmed, docEntry: 32, docNum: 932);
        bare.Lines.Clear();

        await _context.SaveChangesAsync();

        var tax = new TaxSettings();
        tax.RatesByTaxCode["O0"] = 0m;

        var result = await new GetVanSalesInvoicesHandler(_context, Options.Create(tax)).Handle(
            new GetVanSalesInvoicesQuery(Day, Day), CancellationToken.None);
        Assert.False(result.IsError);

        var row = Assert.Single(result.Value.Rows, r => r.Reference == "VAN-MIX");
        Assert.True(row.AmountIncludesVat);
        Assert.Equal(15.50m, row.VatAmount);
        Assert.Equal(135.50m, row.Amount);

        var net = Assert.Single(result.Value.Rows, r => r.Reference == "VAN-BARE");
        Assert.False(net.AmountIncludesVat);
        Assert.Null(net.VatAmount);
        Assert.Equal(100m, net.Amount);

        Assert.Equal(1, Assert.Single(result.Value.Summary.Totals).NetOnlyCount);
    }

    [Fact]
    public async Task The_detail_lists_the_credits_against_the_invoice_and_which_gave_money_back()
    {
        var sale = AddOfflineSale("VAN-CRD", SaleSourceSystems.VanSales, docNum: 9950, docEntry: 950);
        AddCreditMemo(docEntry: 70, docNum: 3070, baseEntry: 950);
        AddCreditMemo(docEntry: 71, docNum: 3071, baseEntry: 950, isCancelled: true);
        AddCreditMemo(docEntry: 72, docNum: 3072, baseEntry: 951);

        _context.DesktopCreditNotes.Add(new DesktopCreditNoteEntity
        {
            Id = Guid.NewGuid(),
            Sale = sale,
            Number = "CR-VAN-CRD-1",
            OriginalFiscalNumber = "VAN-CRD",
            Reason = "Wrong price",
            Currency = "USD",
            Amount = 5m,
            Status = DesktopCreditStatuses.Submitting,
            SapStatus = DesktopCreditSapStatuses.Deferred,
            CreatedAtUtc = DuringDayUtc
        });
        await _context.SaveChangesAsync();

        var result = await InvoiceHandler()
            .Handle(new GetVanSalesInvoiceQuery("VAN-CRD"), CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        var credits = result.Value.CreditNotes.ToDictionary(c => c.Number);

        Assert.Equal(3, credits.Count);
        Assert.True(credits["3070"].GivesBack);
        Assert.Equal("Damaged", credits["3070"].Reason);
        Assert.True(credits["3071"].IsCancelled);
        Assert.False(credits["3071"].GivesBack);
        Assert.Equal("Till", credits["CR-VAN-CRD-1"].Origin);
        Assert.False(credits["CR-VAN-CRD-1"].GivesBack);
    }

    // --- What the drawer may offer: the same rules as Desktop Sales ---

    /// <summary>
    /// The sale the drawer's buttons exist for. Signed, refused by SAP, parked for review by the queue: the
    /// detail says it may be posted on request, exactly as Desktop Sales would say of a till sale, and that
    /// it is not to be signed again.
    /// </summary>
    [Fact]
    public async Task A_refused_online_sale_may_be_posted_on_request_and_not_signed_again()
    {
        var reservation = AddReservation("VAN-RF", ReservationStatus.Failed);
        AddReceiptRow("VAN-RF", signed: true, postingError: "Quantity falls into negative inventory");
        AddQueueEntry(
            reservation.ReservationId,
            "VAN-RF",
            InvoiceQueueStatus.RequiresReview,
            "SAP did not take this fiscalised van sale (reservation Failed): Quantity falls into negative inventory",
            receipt: "812");

        var detail = await DetailAsync("VAN-RF");

        Assert.Equal(VanSalesDocumentStates.NeedsAttention, detail.Invoice.State);
        Assert.Null(detail.PostRefusal);
        Assert.Contains("already fiscalised", detail.FiscaliseRefusal);
    }

    [Fact]
    public async Task A_posted_online_sale_is_not_offered_a_post()
    {
        AddReservation("VAN-PD", ReservationStatus.Confirmed, docEntry: 501, docNum: 9501);
        AddReceiptRow("VAN-PD", signed: true, docNum: 9501, docEntry: 501);

        var detail = await DetailAsync("VAN-PD");

        Assert.Contains("already in SAP", detail.PostRefusal);
    }

    /// <summary>
    /// The number can sit on the reservation before the receipt row has it — a save that died between the
    /// two writes. The rule is asked with the invoice's number, not the row's, so SAP is not offered the sale
    /// a second time on the strength of a row that has not caught up.
    /// </summary>
    [Fact]
    public async Task An_online_sale_whose_number_only_its_reservation_carries_is_not_offered_a_post()
    {
        AddReservation("VAN-RS", ReservationStatus.Confirmed, docEntry: 502, docNum: 9502);
        AddReceiptRow("VAN-RS", signed: true);

        var detail = await DetailAsync("VAN-RS");

        Assert.Equal(9502, detail.Invoice.SapDocNum);
        Assert.Contains("already in SAP", detail.PostRefusal);
    }

    [Fact]
    public async Task A_refused_offline_sale_may_be_posted_on_request()
    {
        var sale = AddOfflineSale("VAN-OFR", SaleSourceSystems.VanSales, docNum: null);
        sale.ConsolidationStatus = DesktopSaleConsolidationStatus.Pending;
        sale.LastPostingError = "SAP rejected the invoice: item is blocked for sale.";
        sale.PostingAttempts = 4;

        var detail = await DetailAsync("VAN-OFR");

        Assert.Equal(VanSalesDocumentStates.NeedsAttention, detail.Invoice.State);
        Assert.Equal(4, detail.PostingAttempts);
        Assert.Null(detail.PostRefusal);
        Assert.Contains("already fiscalised", detail.FiscaliseRefusal);
    }

    /// <summary>
    /// A converted order has no sale row for the post command to find. Rather than a button that would
    /// answer "not found", the detail says where the sale is posted from.
    /// </summary>
    [Fact]
    public async Task A_converted_order_parked_for_review_is_sent_to_the_exception_center()
    {
        var reservation = AddReservation("VAN-CV", ReservationStatus.Failed);
        AddQueueEntry(
            reservation.ReservationId,
            "VAN-CV",
            InvoiceQueueStatus.RequiresReview,
            "SAP did not take this fiscalised van sale (reservation Failed): Bad batch",
            receipt: "640");

        var detail = await DetailAsync("VAN-CV");

        Assert.Equal(VanSalesDocumentStates.NeedsAttention, detail.Invoice.State);
        Assert.Contains("Exception Center", detail.PostRefusal);
        Assert.Contains("already fiscalised", detail.FiscaliseRefusal);
    }

    /// <summary>
    /// The sale the drawer's Retry submission exists for: the device could not say whether it signed, so the
    /// queue parked the entry and nothing else may sign or post it. The detail says the entry may be put back
    /// in line, and names it, so the drawer can offer the Exception Center's Retry on the sale itself.
    /// </summary>
    [Fact]
    public async Task An_unsigned_online_sale_parked_for_review_may_have_its_queue_entry_retried()
    {
        var reservation = AddReservation("VAN-UR", ReservationStatus.Pending);
        AddReceiptRow("VAN-UR", signed: false);
        AddQueueEntry(
            reservation.ReservationId,
            "VAN-UR-Q",
            InvoiceQueueStatus.RequiresReview,
            "The fiscal outcome is unresolved. Check the receipt on the fiscalisation console before any resubmission.");

        var detail = await DetailAsync("VAN-UR");

        Assert.Contains("no confirmed fiscal receipt", detail.PostRefusal);
        Assert.Equal("VAN-UR-Q", detail.QueueReference);
        Assert.Null(detail.QueueRetryRefusal);
    }

    /// <summary>
    /// INV48178 after its Retry: the queue signed it and SAP holds it, but its receipt row was left saying the
    /// device never answered. The invoice is complete, and nothing on it says otherwise.
    /// </summary>
    [Fact]
    public async Task A_sale_the_queue_signed_is_not_flagged_by_an_unresolved_receipt_row()
    {
        var reservation = AddReservation("VAN-QS", ReservationStatus.Confirmed, docEntry: 504, docNum: 9504);
        AddReceiptRow("VAN-QS", signed: false, docNum: 9504, docEntry: 504);
        var row = _context.DesktopSales.Local.Single(sale => sale.ExternalReferenceId == "VAN-QS");
        row.FiscalizationRequiresReconciliation = true;
        row.FiscalError = "The fiscal outcome is unresolved.";
        AddQueueEntry(reservation.ReservationId, "VAN-QS", InvoiceQueueStatus.Completed, lastError: null, receipt: "32007");

        var detail = await DetailAsync("VAN-QS");

        Assert.Equal(VanSalesDocumentStates.Complete, detail.Invoice.State);
        Assert.Null(detail.Invoice.Problem);
        Assert.Equal("32007", detail.Invoice.FiscalReceiptNumber);
    }

    /// <summary>
    /// Straight after Retry the entry is Pending. The drawer says the queue has it, not that the sale is
    /// signed "when the handset sends it again … not from here".
    /// </summary>
    [Fact]
    public async Task An_unsigned_online_sale_back_in_the_queue_says_the_queue_has_it()
    {
        var reservation = AddReservation("VAN-UP", ReservationStatus.Pending);
        AddReceiptRow("VAN-UP", signed: false);
        AddQueueEntry(reservation.ReservationId, "VAN-UP", InvoiceQueueStatus.Pending, lastError: null);

        var detail = await DetailAsync("VAN-UP");

        Assert.Contains("back in the invoice queue", detail.PostRefusal);
        Assert.NotNull(detail.QueueRetryRefusal);
    }

    [Fact]
    public async Task A_converted_order_parked_for_review_may_have_its_queue_entry_retried()
    {
        var reservation = AddReservation("VAN-CR", ReservationStatus.Failed);
        AddQueueEntry(reservation.ReservationId, "VAN-CR", InvoiceQueueStatus.Failed, "SAP timed out", receipt: "642");

        var detail = await DetailAsync("VAN-CR");

        Assert.Null(detail.QueueRetryRefusal);
    }

    [Fact]
    public async Task A_queue_entry_still_in_line_is_not_offered_a_retry()
    {
        var reservation = AddReservation("VAN-CL", ReservationStatus.Pending);
        AddQueueEntry(reservation.ReservationId, "VAN-CL", InvoiceQueueStatus.Fiscalized, lastError: null, receipt: "643");

        var detail = await DetailAsync("VAN-CL");

        Assert.Contains("Fiscalized", detail.QueueRetryRefusal);
    }

    [Fact]
    public async Task A_parked_queue_entry_behind_an_invoice_SAP_holds_is_not_offered_a_retry()
    {
        var reservation = AddReservation("VAN-CP", ReservationStatus.Confirmed, docEntry: 503, docNum: 9503);
        AddQueueEntry(reservation.ReservationId, "VAN-CP", InvoiceQueueStatus.RequiresReview, "Stale", receipt: "644");

        var detail = await DetailAsync("VAN-CP");

        Assert.Contains("already in SAP", detail.QueueRetryRefusal);
    }

    [Fact]
    public async Task An_offline_sale_with_no_queue_entry_is_not_offered_a_retry()
    {
        AddOfflineSale("VAN-OFQ", SaleSourceSystems.VanSales, docNum: null);

        var detail = await DetailAsync("VAN-OFQ");

        Assert.Null(detail.QueueReference);
        Assert.NotNull(detail.QueueRetryRefusal);
    }

    [Fact]
    public async Task A_converted_order_still_in_the_queue_is_left_to_the_queue()
    {
        var reservation = AddReservation("VAN-CQ", ReservationStatus.Pending);
        AddQueueEntry(reservation.ReservationId, "VAN-CQ", InvoiceQueueStatus.Fiscalized, lastError: null, receipt: "641");

        var detail = await DetailAsync("VAN-CQ");

        Assert.Equal(VanSalesDocumentStates.AwaitingSap, detail.Invoice.State);
        Assert.Contains("next run", detail.PostRefusal);
    }

    /// <summary>
    /// A converted order keeps only its receipt number, so the drawer had no ZIMRA link to offer. The
    /// platform's receipt check carries the device signature the link is composed from.
    /// </summary>
    [Fact]
    public async Task A_converted_order_is_given_the_ZIMRA_link_its_receipt_was_signed_with()
    {
        var reservation = AddReservation("VAN005-INV-1", ReservationStatus.Confirmed, docEntry: 784, docNum: 784863);
        AddQueueEntry(reservation.ReservationId, "VAN005-INV-1", InvoiceQueueStatus.Completed, lastError: null, receipt: "1871");
        var asked = new List<string>();

        var detail = await DetailAsync("VAN005-INV-1", PlatformSettings, Platform(asked, receiptGlobalNo: 1871));

        Assert.Equal("VAN005-INV-1", Assert.Single(asked));
        Assert.Equal(
            "https://fdms.zimra.co.zw/0000046668051020260000001871" + VerificationCode,
            detail.FiscalQrCode);
        Assert.Equal(FiscalReceiptQrComposer.FormatVerificationCode(VerificationCode), detail.Invoice.FiscalVerificationCode);
        Assert.Equal("41", detail.Invoice.FiscalDay);
        Assert.Equal("KEF-46668", detail.Invoice.FiscalDeviceSerial);
    }

    [Fact]
    public async Task A_converted_order_shows_the_receipt_its_queue_entry_kept_without_asking_the_platform()
    {
        var reservation = AddReservation("VAN005-INV-3", ReservationStatus.Confirmed, docEntry: 786, docNum: 784865);
        AddQueueEntry(reservation.ReservationId, "VAN005-INV-3", InvoiceQueueStatus.Completed, lastError: null, receipt: "1873");
        await _context.SaveChangesAsync();
        var entry = await _context.InvoiceQueue.SingleAsync(q => q.ExternalReference == "VAN005-INV-3");
        entry.FiscalQrCode = "https://fdms.zimra.co.zw/kept";
        entry.FiscalVerificationCode = "A1B2-C3D4-E5F6-0718";
        entry.FiscalDayNo = "41";
        entry.FiscalDeviceNumber = "ZIMRAVD-2121";

        var detail = await DetailAsync("VAN005-INV-3", PlatformSettings, StubProxy.Unused<IFiscalisationApiClient>());

        Assert.Equal("https://fdms.zimra.co.zw/kept", detail.FiscalQrCode);
        Assert.Equal("A1B2-C3D4-E5F6-0718", detail.Invoice.FiscalVerificationCode);
        Assert.Equal("41", detail.Invoice.FiscalDay);
        Assert.Equal("ZIMRAVD-2121", detail.Invoice.FiscalDeviceSerial);
    }

    [Fact]
    public async Task A_platform_receipt_with_another_number_is_not_linked_to_the_invoice()
    {
        var reservation = AddReservation("VAN005-INV-2", ReservationStatus.Confirmed, docEntry: 785, docNum: 784864);
        AddQueueEntry(reservation.ReservationId, "VAN005-INV-2", InvoiceQueueStatus.Completed, lastError: null, receipt: "1872");
        var asked = new List<string>();

        var detail = await DetailAsync("VAN005-INV-2", PlatformSettings, Platform(asked, receiptGlobalNo: 9999));

        // Asked under the sale's own number and then the SAP DocNum; neither answer is this receipt.
        Assert.Equal(["VAN005-INV-2", "784864"], asked);
        Assert.Null(detail.FiscalQrCode);
        Assert.Equal("1872", detail.Invoice.FiscalReceiptNumber);
    }

    [Fact]
    public async Task A_receipt_that_stored_its_QR_does_not_ask_the_platform()
    {
        AddReservation("VAN-QR", ReservationStatus.Confirmed, docEntry: 701, docNum: 9701);
        AddReceiptRow("VAN-QR", signed: true, docNum: 9701);

        var detail = await DetailAsync("VAN-QR", PlatformSettings, StubProxy.Unused<IFiscalisationApiClient>());

        Assert.Equal("qr-VAN-QR", detail.FiscalQrCode);
    }

    // --- Credit notes ---

    [Fact]
    public async Task A_SAP_credit_memo_against_a_van_invoice_is_listed_with_the_invoice_it_reverses()
    {
        AddReservation("VAN-CR", ReservationStatus.Confirmed, docEntry: 800, docNum: 9800);
        AddCreditMemo(docEntry: 50, docNum: 3050, baseEntry: 800);
        AddCreditMemo(docEntry: 51, docNum: 3051, baseEntry: 12345);

        var result = await ListCreditNotesAsync();

        var row = Assert.Single(result.Rows);
        Assert.Equal("3050", row.Number);
        var credited = Assert.Single(row.CreditedInvoices);
        Assert.Equal("VAN-CR", credited.Reference);
        Assert.Equal("Tendai Moyo", credited.RepName);
        Assert.Equal(VanSalesDocumentStates.NotFiscalised, row.State);
        Assert.True(result.SapProjectionCurrent);
    }

    /// <summary>
    /// A memo's own card is the van's posting account, shared by every shop on the round, so the shop is
    /// taken from the invoice. And the invoice's total is the receipt's gross figure, not the reservation's
    /// net one, because it is set against a gross credit.
    /// </summary>
    [Fact]
    public async Task A_SAP_memo_names_the_shop_and_the_gross_total_of_the_invoice_it_reverses()
    {
        AddReservation("VAN-SHOP", ReservationStatus.Confirmed, docEntry: 810, docNum: 9810);
        AddReceiptRow("VAN-SHOP", signed: true, docNum: 9810, docEntry: 810);
        AddCreditMemo(docEntry: 52, docNum: 3052, baseEntry: 810);

        var row = Assert.Single((await ListCreditNotesAsync()).Rows);

        Assert.Equal("Mbare Corner Shop", row.CustomerName);
        Assert.Equal("RC-17", row.CustomerCode);
        var invoice = Assert.Single(row.CreditedInvoices);
        Assert.Equal(115.50m, invoice.Amount);
        Assert.True(invoice.AmountIncludesVat);
        Assert.Equal("Online", invoice.Channel);
        Assert.Equal("VAN008", invoice.WarehouseCode);
        Assert.Equal(Day, invoice.SoldOn);
    }

    /// <summary>
    /// Investigation of SAP memo 59606 (2026-10-06): a memo whose lines are based on a van invoice and on an
    /// invoice that is not a van sale. Characterises what the list hands the drawer today — the memo's whole
    /// DocTotal, set against the one van invoice, as though it were the only one reversed.
    /// </summary>
    [Fact]
    public async Task Characterisation_a_memo_over_several_invoices_is_set_whole_against_its_one_van_invoice()
    {
        AddReservation("VAN-MIX", ReservationStatus.Confirmed, docEntry: 830, docNum: 9830);
        AddReceiptRow("VAN-MIX", signed: true, docNum: 9830, docEntry: 830);

        _context.SapCreditNoteSnapshots.Add(new SapCreditNoteSnapshotEntity
        {
            SapDocEntry = 70,
            SapDocNum = 3070,
            DocDate = Day,
            CardCode = "FOODARK",
            CardName = "Food Ark",
            DocCurrency = "USD",
            DocTotal = 23_347.75m,
            VatSum = 3_133.25m,
            LastSeenInSapAtUtc = DuringDayUtc,
            SyncedAtUtc = DuringDayUtc,
            Lines =
            [
                // 115.50 gross against the van invoice: within what it sold.
                new SapCreditNoteLineSnapshotEntity { LineNum = 0, ItemCode = "CHS001", BaseType = 13, BaseEntry = 830, LineTotal = 100m, VatSum = 15.50m, CreditReason = "Wrongly Invoiced" },
                // The rest against an invoice no van raised.
                new SapCreditNoteLineSnapshotEntity { LineNum = 1, ItemCode = "CHS002", BaseType = 13, BaseEntry = 777_777, LineTotal = 20_099m, VatSum = 3_117.75m, CreditReason = "Wrongly Invoiced" }
            ]
        });
        await _context.SaveChangesAsync();

        var row = Assert.Single((await ListCreditNotesAsync()).Rows);

        var invoice = Assert.Single(row.CreditedInvoices);   // "Reverses · 1 invoice": the other is dropped
        Assert.Equal("VAN-MIX", invoice.Reference);
        Assert.Equal(115.50m, invoice.Amount);
        Assert.Equal(23_347.75m, row.Amount);                 // the whole memo, set against 115.50
        Assert.Equal("Mbare Corner Shop", row.CustomerName);  // the van shop, not the memo's own FOODARK card
    }

    [Fact]
    public async Task Origin_and_cancelled_filters_narrow_the_list_and_the_summary_counts_what_they_hide()
    {
        AddReservation("VAN-O1", ReservationStatus.Confirmed, docEntry: 820, docNum: 9820);
        AddCreditMemo(docEntry: 53, docNum: 3053, baseEntry: 820);
        AddCreditMemo(docEntry: 54, docNum: 3054, baseEntry: 820, isCancelled: true);

        var sale = AddOfflineSale("VAN-O2", SaleSourceSystems.VanSales, docNum: null);
        _context.DesktopCreditNotes.Add(new DesktopCreditNoteEntity
        {
            Id = Guid.NewGuid(),
            Sale = sale,
            Number = "CR-VAN-O2-1",
            OriginalFiscalNumber = "VAN-O2",
            Reason = "Damaged",
            Currency = "USD",
            Amount = 7m,
            Status = DesktopCreditStatuses.Fiscalised,
            SapStatus = DesktopCreditSapStatuses.Deferred,
            CreatedAtUtc = DuringDayUtc
        });

        var result = await ListCreditNotesAsync(origin: "sap", includeCancelled: false);

        Assert.Equal("3053", Assert.Single(result.Rows).Number);
        Assert.Equal(1, result.Counts.All);
        Assert.Equal(2, result.Summary.Sap);
        Assert.Equal(1, result.Summary.Till);
        Assert.Equal(1, result.Summary.Cancelled);
        Assert.Equal(20m, Assert.Single(result.Summary.Credited).Amount);
        Assert.Equal(1, result.Summary.InvoicesReversed);
        Assert.Equal("Mbare Corner Shop", Assert.Single(result.Summary.TopCustomers).CustomerName);
    }

    [Fact]
    public async Task A_till_credit_against_an_offline_van_sale_is_listed_once_even_after_SAP_takes_it()
    {
        var sale = AddOfflineSale("VAN-OFF-CR", SaleSourceSystems.VanSales, docNum: 9900, docEntry: 900);

        _context.DesktopCreditNotes.Add(new DesktopCreditNoteEntity
        {
            Id = Guid.NewGuid(),
            Sale = sale,
            Number = "CR-VAN-OFF-CR-1",
            OriginalFiscalNumber = "VAN-OFF-CR",
            Reason = "Damaged",
            Currency = "USD",
            Amount = 20m,
            Status = DesktopCreditStatuses.Fiscalised,
            SapStatus = DesktopCreditSapStatuses.Posted,
            SapDocEntry = 60,
            SapDocNum = 3060,
            CreatedAtUtc = DuringDayUtc
        });
        AddCreditMemo(docEntry: 60, docNum: 3060, baseEntry: null);
        await _context.SaveChangesAsync();

        var row = Assert.Single((await ListCreditNotesAsync()).Rows);

        // Not in the memo projection by base document — the till credit is what ties it to the sale — so it is
        // listed as the till credit, carrying SAP's number.
        Assert.Equal(VanSalesDocumentStates.Complete, row.State);
        Assert.Equal(3060, row.SapDocNum);
        Assert.Equal("VAN-OFF-CR", Assert.Single(row.CreditedInvoices).Reference);
    }

    /// <summary>
    /// Van Sales → Credit Notes is the only list a van credit SAP has not taken appears in, so each such row
    /// carries what the two levers act on: the credit's id, and where its SAP memo stands.
    /// </summary>
    [Fact]
    public async Task A_till_credit_SAP_refused_carries_what_Retry_SAP_and_Mark_raised_act_on()
    {
        var refused = TillCredit(AddOfflineSale("VAN-REFUSED", SaleSourceSystems.VanSales, docNum: 9901, docEntry: 901),
            DesktopCreditStatuses.Fiscalised, DesktopCreditSapStatuses.Failed, sapError: "Batch selection is incomplete");
        var byHand = TillCredit(AddOfflineSale("VAN-BYHAND", SaleSourceSystems.VanSales, docNum: 9902, docEntry: 902),
            DesktopCreditStatuses.Fiscalised, DesktopCreditSapStatuses.ManualInSap);
        var unsigned = TillCredit(AddOfflineSale("VAN-UNSIGNED", SaleSourceSystems.VanSales, docNum: 9903, docEntry: 903),
            DesktopCreditStatuses.ReconciliationRequired, DesktopCreditSapStatuses.Deferred);
        AddReservation("VAN-SAP", ReservationStatus.Confirmed, docEntry: 841, docNum: 9841);
        AddCreditMemo(docEntry: 62, docNum: 3062, baseEntry: 841);
        await _context.SaveChangesAsync();

        var rows = (await ListCreditNotesAsync()).Rows.ToDictionary(row => row.Number);

        Assert.Equal((refused.Id, DesktopCreditSapStatuses.Failed), (rows[refused.Number].CreditId, rows[refused.Number].CreditSapStatus));
        Assert.Equal("Batch selection is incomplete", rows[refused.Number].Problem);
        Assert.Equal((byHand.Id, DesktopCreditSapStatuses.ManualInSap), (rows[byHand.Number].CreditId, rows[byHand.Number].CreditSapStatus));

        // ZIMRA has not accepted it, so it owes SAP nothing yet and neither lever applies.
        Assert.Equal(unsigned.Id, rows[unsigned.Number].CreditId);
        Assert.Null(rows[unsigned.Number].CreditSapStatus);

        // A memo read from SAP is already there: nothing to send, nothing to record.
        Assert.Null(rows["3062"].CreditId);
        Assert.Null(rows["3062"].CreditSapStatus);
    }

    /// <summary>
    /// A van sale arrives by two routes and its credits are one list. A credit against an online sale's
    /// receipt that SAP has not taken has nowhere else to be found.
    /// </summary>
    [Fact]
    public async Task A_till_credit_against_an_online_van_sale_is_listed_too()
    {
        var credit = TillCredit(AddOfflineSale("VAN-ONLINE-CR", SaleSourceSystems.VanSalesOnline, docNum: 9904, docEntry: 904),
            DesktopCreditStatuses.Fiscalised, DesktopCreditSapStatuses.Failed, sapError: "Refused");
        await _context.SaveChangesAsync();

        var row = Assert.Single((await ListCreditNotesAsync()).Rows);

        Assert.Equal(credit.Number, row.Number);
        Assert.Equal("Till", row.Origin);
        Assert.Equal(credit.Id, row.CreditId);
        Assert.Equal("Online", Assert.Single(row.CreditedInvoices).Channel);
    }

    private DesktopCreditNoteEntity TillCredit(DesktopSaleEntity sale, string status, string sapStatus, string? sapError = null)
    {
        var credit = new DesktopCreditNoteEntity
        {
            Id = Guid.NewGuid(),
            Sale = sale,
            Number = $"CR-{sale.ExternalReferenceId}-1",
            // Unique per credit, as the table requires.
            RequestKey = Guid.NewGuid().ToString("N"),
            OriginalFiscalNumber = sale.ExternalReferenceId,
            Reason = "Damaged",
            Currency = "USD",
            Amount = 20m,
            Status = status,
            SapStatus = sapStatus,
            SapError = sapError,
            CreatedAtUtc = DuringDayUtc
        };
        _context.DesktopCreditNotes.Add(credit);
        return credit;
    }

    /// <summary>
    /// The drawer shows the receipt as the invoice drawer does — QR, verification code, device, fiscal day —
    /// taken from the fiscal log's row for the memo's DocNum.
    /// </summary>
    [Fact]
    public async Task A_SAP_memo_carries_the_receipt_the_fiscal_log_holds_for_it()
    {
        AddReservation("VAN-FR", ReservationStatus.Confirmed, docEntry: 840, docNum: 9840);
        AddCreditMemo(docEntry: 61, docNum: 3061, baseEntry: 840);
        _context.DesktopFiscalTransactions.Add(new DesktopFiscalTransactionEntity
        {
            ClientTransactionId = "credit-note-fiscalisation-3061",
            DocumentType = "CreditNote",
            DocNum = 3061,
            Status = "Success",
            ReceiptGlobalNo = 912,
            VerificationCode = "ABCD1234EFGH5678",
            QRCode = "https://fdms.zimra.co.zw/verify/3061",
            DeviceId = "21604",
            FiscalDay = "88"
        });
        await _context.SaveChangesAsync();

        var row = Assert.Single((await ListCreditNotesAsync()).Rows);

        Assert.Equal(VanSalesDocumentStates.Complete, row.State);
        Assert.Equal("912", row.FiscalReceiptNumber);
        Assert.Equal("ABCD1234EFGH5678", row.FiscalVerificationCode);
        Assert.Equal("https://fdms.zimra.co.zw/verify/3061", row.FiscalQrCode);
        Assert.Equal("21604", row.FiscalDeviceSerial);
        Assert.Equal("88", row.FiscalDay);
    }

    /// <summary>
    /// A till credit is signed under its own number, so the fiscal log has nothing under the memo it becomes:
    /// the receipt is the device's answer stored on the credit, whether it is listed as itself or as the memo.
    /// </summary>
    [Fact]
    public async Task A_till_credit_carries_the_receipt_the_device_answered_with()
    {
        var sale = AddOfflineSale("VAN-TR", SaleSourceSystems.VanSales, docNum: null);
        _context.DesktopCreditNotes.Add(new DesktopCreditNoteEntity
        {
            Id = Guid.NewGuid(),
            Sale = sale,
            Number = "CR-VAN-TR-1",
            OriginalFiscalNumber = "VAN-TR",
            Reason = "Damaged",
            Currency = "USD",
            Amount = 7m,
            Status = DesktopCreditStatuses.Fiscalised,
            SapStatus = DesktopCreditSapStatuses.Deferred,
            FiscalResultJson = """
                {"success":true,"receiptGlobalNo":"4410","verificationCode":"WXYZ9876","qrCode":"https://fdms.zimra.co.zw/verify/4410","deviceSerial":"SN-77","fiscalDayNo":"12"}
                """,
            CreatedAtUtc = DuringDayUtc
        });
        await _context.SaveChangesAsync();

        var row = Assert.Single((await ListCreditNotesAsync()).Rows);

        Assert.Equal("4410", row.FiscalReceiptNumber);
        Assert.Equal("WXYZ9876", row.FiscalVerificationCode);
        Assert.Equal("https://fdms.zimra.co.zw/verify/4410", row.FiscalQrCode);
        Assert.Equal("SN-77", row.FiscalDeviceSerial);
        Assert.Equal("12", row.FiscalDay);
    }

    [Fact]
    public async Task A_memo_a_till_credit_became_carries_the_till_receipt()
    {
        var sale = AddOfflineSale("VAN-TM", SaleSourceSystems.VanSales, docNum: 9850, docEntry: 850);
        _context.DesktopCreditNotes.Add(new DesktopCreditNoteEntity
        {
            Id = Guid.NewGuid(),
            Sale = sale,
            Number = "CR-VAN-TM-1",
            OriginalFiscalNumber = "VAN-TM",
            Reason = "Damaged",
            Currency = "USD",
            Amount = 20m,
            Status = DesktopCreditStatuses.Fiscalised,
            SapStatus = DesktopCreditSapStatuses.Posted,
            SapDocEntry = 62,
            SapDocNum = 3062,
            FiscalResultJson = """{"success":true,"receiptGlobalNo":"4420","verificationCode":"MEMO4420","qrCode":"https://fdms.zimra.co.zw/verify/4420"}""",
            CreatedAtUtc = DuringDayUtc
        });
        AddCreditMemo(docEntry: 62, docNum: 3062, baseEntry: 850);
        await _context.SaveChangesAsync();

        var row = Assert.Single((await ListCreditNotesAsync()).Rows);

        Assert.Equal("SAP", row.Origin);
        Assert.Equal(VanSalesDocumentStates.Complete, row.State);
        Assert.Equal("4420", row.FiscalReceiptNumber);
        Assert.Equal("MEMO4420", row.FiscalVerificationCode);
        Assert.Equal("https://fdms.zimra.co.zw/verify/4420", row.FiscalQrCode);
    }

    [Theory]
    [InlineData(true, true, false, VanSalesDocumentStates.Complete)]
    [InlineData(true, true, true, VanSalesDocumentStates.Complete)]
    [InlineData(true, false, false, VanSalesDocumentStates.AwaitingSap)]
    [InlineData(true, false, true, VanSalesDocumentStates.NeedsAttention)]
    [InlineData(false, true, false, VanSalesDocumentStates.NotFiscalised)]
    [InlineData(false, false, false, VanSalesDocumentStates.InProgress)]
    [InlineData(false, false, true, VanSalesDocumentStates.NeedsAttention)]
    public void The_state_rule(bool fiscalised, bool inSap, bool hasFailure, string expected) =>
        Assert.Equal(expected, VanSalesDocumentStates.Decide(fiscalised, inSap, hasFailure));

    // --- Sale numbers ---

    /// <summary>
    /// Van sales are rows of the Desktop Sales table, so each is called by the number Desktop Sales shows for it —
    /// INV and the row id — rather than the handset's long reference.
    /// </summary>
    [Fact]
    public async Task Each_invoice_carries_the_sale_number_Desktop_Sales_shows_for_it()
    {
        AddReservation("VAN-ON", ReservationStatus.Confirmed, docEntry: 11, docNum: 911);
        AddReceiptRow("VAN-ON", signed: true, docNum: 911);
        var offline = AddOfflineSale("VAN-OFF", SaleSourceSystems.VanSales, docNum: null);
        AddReservation("VAN-OLD", ReservationStatus.Confirmed, docEntry: 12, docNum: 912);

        var rows = (await ListInvoicesAsync()).Rows.ToDictionary(r => r.Reference);
        var onlineId = _context.DesktopSales.Single(s => s.ExternalReferenceId == "VAN-ON").Id;

        Assert.Equal($"INV{onlineId}", rows["VAN-ON"].SaleNumber);
        Assert.Equal($"INV{offline.Id}", rows["VAN-OFF"].SaleNumber);
        // An online sale from before receipts were stored has no sale row, so nothing to be numbered by.
        Assert.Null(rows["VAN-OLD"].SaleNumber);
    }

    [Theory]
    [InlineData("INV{0}")]
    [InlineData("inv {0}")]
    [InlineData("#{0}")]
    public async Task Searching_a_sale_number_finds_that_sale(string pattern)
    {
        var wanted = AddOfflineSale("VAN-WANTED", SaleSourceSystems.VanSales, docNum: null);
        AddOfflineSale("VAN-OTHER", SaleSourceSystems.VanSales, docNum: null);
        await _context.SaveChangesAsync();

        var result = await ListInvoicesAsync(search: string.Format(pattern, wanted.Id));

        Assert.Equal("VAN-WANTED", Assert.Single(result.Rows).Reference);
    }

    /// <summary>A number that says it is a sale number does not also match references and SAP numbers.</summary>
    [Fact]
    public async Task A_prefixed_sale_number_does_not_match_other_fields_sharing_its_digits()
    {
        var sale = AddOfflineSale("VAN-A", SaleSourceSystems.VanSales, docNum: null);
        await _context.SaveChangesAsync();
        AddOfflineSale($"VAN-{sale.Id}99", SaleSourceSystems.VanSales, docNum: sale.Id);

        var result = await ListInvoicesAsync(search: $"INV{sale.Id}");

        Assert.Equal("VAN-A", Assert.Single(result.Rows).Reference);
    }

    // --- Helpers ---

    private async Task<VanSalesInvoiceDetail> DetailAsync(
        string reference,
        FiscalisationSettings? settings = null,
        IFiscalisationApiClient? platform = null)
    {
        await _context.SaveChangesAsync();

        var result = await InvoiceHandler(settings, platform)
            .Handle(new GetVanSalesInvoiceQuery(reference), CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private static FiscalisationSettings PlatformSettings => new();

    /// <summary>MD5 of the bytes 1..32, first 16 hex characters: the code ZIMRA's QR carries.</summary>
    private static readonly string VerificationCode = FiscalReceiptQrComposer.TryCreateVerificationCode(
        Convert.ToBase64String(Enumerable.Range(1, 32).Select(b => (byte)b).ToArray()))!;

    private GetVanSalesInvoiceHandler InvoiceHandler(
        FiscalisationSettings? settings = null,
        IFiscalisationApiClient? platform = null) =>
        new(
            _context,
            Options.Create(settings ?? new FiscalisationSettings()),
            Options.Create(new TaxSettings()),
            platform ?? StubProxy.Unused<IFiscalisationApiClient>(),
            StubProxy.For<IFiscalDeviceConfigCache>((_, args) => Task.FromResult<FiscalConfigApiResponse?>(
                new FiscalConfigApiResponse
                {
                    QrUrl = "https://fdms.zimra.co.zw/",
                    DeviceSerialNo = $"KEF-{args![0]}"
                })),
            NullLogger<GetVanSalesInvoiceHandler>.Instance);

    /// <summary>
    /// A platform holding one receipt, on device 46668, returned whatever invoice number it is asked under.
    /// </summary>
    private static IFiscalisationApiClient Platform(List<string> asked, int receiptGlobalNo) =>
        StubProxy.For<IFiscalisationApiClient>((method, args) =>
        {
            if (method.Name != nameof(IFiscalisationApiClient.CheckReceiptAsync))
            {
                return null;
            }

            asked.Add((string)args![1]!);

            return Task.FromResult(new CheckFiscalisedReceiptApiResponse
            {
                IsFiscalised = true,
                Matches =
                [
                    new FiscalisedReceiptRecordDto
                    {
                        DeviceId = 46668,
                        FiscalDayNo = 41,
                        ReceiptGlobalNo = receiptGlobalNo,
                        ReceiptDate = new DateTime(2026, 10, 5, 12, 26, 0),
                        DeviceSignatureValue = Convert.ToBase64String(Enumerable.Range(1, 32).Select(b => (byte)b).ToArray())
                    }
                ]
            });
        });

    private void AddQueueEntry(
        string reservationId,
        string reference,
        InvoiceQueueStatus status,
        string? lastError,
        string? receipt = null)
    {
        _context.InvoiceQueue.Add(new InvoiceQueueEntity
        {
            ReservationId = reservationId,
            ExternalReference = reference,
            CustomerCode = "VAN008",
            InvoicePayload = "{}",
            Status = status,
            SourceSystem = SaleSourceSystems.VanSales,
            FiscalizationSuccess = receipt is null ? null : true,
            FiscalReceiptNumber = receipt,
            LastError = lastError,
            CreatedAt = DuringDayUtc
        });
    }

    private async Task<VanSalesInvoicesResult> ListInvoicesAsync(
        string? state = null, string? channel = null, string? search = null)
    {
        await _context.SaveChangesAsync();

        var result = await new GetVanSalesInvoicesHandler(_context, Options.Create(new TaxSettings())).Handle(
            new GetVanSalesInvoicesQuery(Day, Day, State: state, Search: search, Channel: channel),
            CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private async Task<VanSalesCreditNotesResult> ListCreditNotesAsync(string? origin = null, bool includeCancelled = true)
    {
        await _context.SaveChangesAsync();

        var projection = StubProxy.For<ICreditNoteProjectionSyncService>((method, _) => method.Name switch
        {
            nameof(ICreditNoteProjectionSyncService.IsReadyForReadsAsync) => Task.FromResult(true),
            _ => throw new InvalidOperationException($"{method.Name} was not expected.")
        });

        var result = await new GetVanSalesCreditNotesHandler(_context, projection).Handle(
            new GetVanSalesCreditNotesQuery(Day, Day, Origin: origin, IncludeCancelled: includeCancelled),
            CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private StockReservationEntity AddReservation(
        string reference,
        string status,
        int? docEntry = null,
        int? docNum = null)
    {
        var reservation = new StockReservationEntity
        {
            ExternalReferenceId = reference,
            SourceSystem = SaleSourceSystems.VanSales,
            CardCode = "VAN008",
            CardName = "Van 8",
            RouteCustomerCode = "RC-17",
            RouteCustomerName = "Mbare Corner Shop",
            Currency = "USD",
            PaymentMethod = "Cash",
            TotalValue = 100m,
            Status = status,
            CreatedAt = DuringDayUtc,
            ExpiresAt = DuringDayUtc.AddHours(1),
            CreatedBy = Rep.ToString(),
            SAPDocEntry = docEntry,
            SAPDocNum = docNum,
            Lines =
            [
                new StockReservationLineEntity
                {
                    LineNum = 0, ItemCode = "CHS001", OriginalQuantity = 10, ReservedQuantity = 10,
                    UnitPrice = 10m, LineTotal = 100m, WarehouseCode = "VAN008", TaxCode = "S1"
                }
            ]
        };

        _context.StockReservations.Add(reservation);
        return reservation;
    }

    private void AddReceiptRow(
        string reference,
        bool signed,
        int? docNum = null,
        string? postingError = null,
        int? docEntry = null,
        DesktopSaleFiscalizationStatus? status = null,
        string? fiscalError = null)
    {
        _context.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = reference,
            SourceSystem = SaleSourceSystems.VanSalesOnline,
            CardCode = "VAN008",
            WarehouseCode = "VAN008",
            Currency = "USD",
            DocDate = Day,
            TotalAmount = 115.50m,
            VatAmount = 15.50m,
            ConsolidationStatus = DesktopSaleConsolidationStatus.Consolidated,
            FiscalizationStatus = status
                ?? (signed ? DesktopSaleFiscalizationStatus.Success : DesktopSaleFiscalizationStatus.Pending),
            FiscalError = fiscalError,
            FiscalReceiptNumber = signed ? "812" : null,
            FiscalVerificationCode = signed ? $"vc-{reference}" : null,
            FiscalQRCode = signed ? $"qr-{reference}" : null,
            SapDocNum = docNum,
            SapDocEntry = docEntry,
            LastPostingError = postingError,
            PostingAttempts = postingError is null ? 0 : 3,
            CreatedAt = DuringDayUtc
        });
    }

    private DesktopSaleEntity AddOfflineSale(string reference, string source, int? docNum, int? docEntry = null)
    {
        var sale = new DesktopSaleEntity
        {
            ExternalReferenceId = reference,
            SourceSystem = source,
            CardCode = "VAN008",
            RouteCustomerName = "Mbare Corner Shop",
            WarehouseCode = "VAN008",
            Currency = "USD",
            DocDate = Day,
            TotalAmount = 50m,
            VatAmount = 6.71m,
            ConsolidationStatus = DesktopSaleConsolidationStatus.Consolidated,
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success,
            FiscalReceiptNumber = "601",
            SapDocNum = docNum,
            SapDocEntry = docEntry,
            CreatedBy = Rep.ToString(),
            CreatedAt = DuringDayUtc,
            Lines =
            [
                new DesktopSaleLineEntity
                {
                    LineNum = 0, ItemCode = "CHS001", Quantity = 5, UnitPrice = 10m, LineTotal = 50m, WarehouseCode = "VAN008"
                }
            ]
        };

        _context.DesktopSales.Add(sale);
        return sale;
    }

    private void AddCreditMemo(int docEntry, int docNum, int? baseEntry, bool isCancelled = false)
    {
        _context.SapCreditNoteSnapshots.Add(new SapCreditNoteSnapshotEntity
        {
            SapDocEntry = docEntry,
            SapDocNum = docNum,
            DocDate = Day,
            CardCode = "VAN008",
            CardName = "Van 8",
            DocCurrency = "USD",
            DocTotal = 20m,
            VatSum = 2.68m,
            IsCancelled = isCancelled,
            LastSeenInSapAtUtc = DuringDayUtc,
            SyncedAtUtc = DuringDayUtc,
            Lines =
            [
                new SapCreditNoteLineSnapshotEntity
                {
                    LineNum = 0,
                    ItemCode = "CHS001",
                    BaseType = baseEntry is null ? null : 13,
                    BaseEntry = baseEntry,
                    LineTotal = 20m,
                    CreditReason = "Damaged"
                }
            ]
        });
    }
}
