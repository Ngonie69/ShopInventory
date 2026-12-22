using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Which SAP invoices a van sales handset is shown.
/// </summary>
/// <remarks>
/// <para>The screen is titled "Invoices" and a rep reads it to answer a shop asking about a document
/// it is holding. It used to answer a narrower question than that — the invoices <em>this account</em>
/// had itself fiscalised — because the SAP headers were inner-joined onto this rep's own rows in
/// <c>DesktopFiscalTransactions</c>.</para>
///
/// <para>That join very nearly emptied the screen, and the reason is worth stating because nothing
/// about it was visible. Every van sale is signed on the handset and uploaded; the invoice is cut at
/// end of day by <c>ConsolidateDailySalesHandler</c>, whose fiscal transaction is recorded through
/// <c>InvoiceFiscalTransactionSync.RecordConsolidatedInvoiceAsync</c> — and that passes no user, so
/// the row lands with a null <c>CreatedByUserId</c> and matched nobody. Only the server-fiscalised
/// fallback, which is the exception, ever appeared. <see cref="An_invoice_with_no_fiscal_transaction_is_still_listed"/>
/// is the guard for that shape specifically.</para>
///
/// <para>The other half is the one that has to hold while the first is relaxed. What replaced the
/// join as the narrowing is the customer scope, and it is now the <em>only</em> narrowing — so a
/// scope that resolves to nothing must show nothing rather than everything, and the code SAP is
/// asked for has to come from the account rather than from the request.</para>
/// </remarks>
public sealed class VanSalesInvoiceHistoryScopeTests : IDisposable
{
    private static readonly Guid Rep = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid OtherRep = Guid.Parse("55555555-5555-5555-5555-555555555555");

    /// <summary>The business partner the van is assigned to. Every shop on its route bills here.</summary>
    private const string VanBusinessPartner = "C-VAN-014";

    private const string WindowStart = "2026-08-10";
    private const string WindowEnd = "2026-08-24";

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public VanSalesInvoiceHistoryScopeTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new SqliteApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(_connection)
                .Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ── The regression: an invoice nobody on this handset fiscalised ────────

    [Fact]
    public async Task An_invoice_with_no_fiscal_transaction_is_still_listed()
    {
        // The consolidated van sale. Signed on a handset days ago, cut into a SAP invoice at end of
        // day, and stamped with no user at all — which is precisely the row the old join dropped.
        GivenVanRep();

        var history = await WhenHistoryIsRead(SapHolds(Invoice(docEntry: 9001, docNum: 4021)));

        var invoice = Assert.Single(history);
        Assert.Equal("4021", invoice.DocNum);

        // Listed, and honestly labelled. There is no fiscal row behind it, so the screen must not
        // claim one — "Not Fiscalised" is a true statement about what this server knows.
        Assert.Equal(0, invoice.Fiscalized);
        Assert.Equal("Not Fiscalised", invoice.FiscalizedText);
    }

    [Fact]
    public async Task An_invoice_fiscalised_by_another_account_carries_its_own_verification()
    {
        // Raised at the depot against the same business partner. The rep did not make it and could
        // not have; they are being shown it because the shop it names is theirs to answer for.
        GivenVanRep();
        GivenFiscalTransaction(docNum: 4022, createdBy: OtherRep.ToString(), verification: "DEPOT-77");

        var history = await WhenHistoryIsRead(SapHolds(Invoice(docEntry: 9002, docNum: 4022)));

        var invoice = Assert.Single(history);
        Assert.Equal(1, invoice.Fiscalized);
        Assert.Equal("Fiscalised", invoice.FiscalizedText);

        // The document's verification code, not the reader's. It belongs to the invoice.
        Assert.Equal("DEPOT-77", invoice.Verification);
    }

    [Fact]
    public async Task A_document_fiscalised_twice_reports_its_latest_attempt()
    {
        // A retry leaves two rows against one DocNum. The later one is what actually stands with
        // ZIMRA, so it is the code a rep would read out over the phone.
        GivenVanRep();
        GivenFiscalTransaction(
            docNum: 4023,
            createdBy: null,
            verification: "FIRST-TRY",
            at: new DateTime(2026, 8, 20, 6, 0, 0, DateTimeKind.Utc));
        GivenFiscalTransaction(
            docNum: 4023,
            createdBy: null,
            verification: "SECOND-TRY",
            at: new DateTime(2026, 8, 20, 9, 30, 0, DateTimeKind.Utc));

        var history = await WhenHistoryIsRead(SapHolds(Invoice(docEntry: 9003, docNum: 4023)));

        Assert.Equal("SECOND-TRY", Assert.Single(history).Verification);
    }

    // ── The invoices that record a sale signed before SAP ──────────────────

    /// <summary>
    /// A van sale is signed on the handset under its own reference and posted to SAP afterwards, one
    /// invoice per sale. Nothing in the fiscal transaction log names its DocNum, so the invoice read
    /// "Not Fiscalised" on the phone that signed it while the office showed the receipt.
    /// </summary>
    [Fact]
    public async Task A_van_sale_posted_per_sale_is_listed_fiscalised_under_its_sale_number()
    {
        GivenVanRep();
        var saleId = GivenSignedSale("VAN014-INV-20260820-AB12CD", sapDocNum: 4028, sapDocEntry: 9008);

        var history = await WhenHistoryIsRead(SapHolds(Invoice(docEntry: 9008, docNum: 4028)));

        var invoice = Assert.Single(history);
        Assert.Equal(1, invoice.Fiscalized);
        Assert.Equal("Fiscalised", invoice.FiscalizedText);

        // The office's number for the sale, beside — not instead of — the SAP identity.
        Assert.Equal(DesktopSaleNumber.Format(saleId), invoice.SaleNumber);
        Assert.Equal(9008, invoice.Id);

        // The receipt is the sale's own.
        Assert.Equal("07E3-19D4-D197-3BB5", invoice.Verification);
        Assert.Equal("221595", invoice.ReceiptGlobalNo);
        Assert.Equal("538", invoice.FiscalDay);
        Assert.Equal("8DE6996C0188", invoice.DeviceSerial);

        // Dated by the signing, not 02:00 on the SAP document date.
        Assert.Equal("2026-08-20 14:51:07", invoice.DueDate);
    }

    /// <summary>
    /// A van sale SAP would not take at the time reaches it later through the invoice queue. The
    /// receipt row was written before there was a DocNum, and on older code was never given one, so
    /// the invoice is matched through the reservation that posted it.
    /// </summary>
    [Fact]
    public async Task A_van_sale_that_reached_SAP_through_the_queue_is_found_by_its_reservation()
    {
        GivenVanRep();
        const string reference = "VAN014-INV-20260820-9F8E7D";
        var saleId = GivenSignedSale(reference, sapDocNum: null, sapDocEntry: null);
        GivenQueuedPost(reference, sapDocNum: 4029, sapDocEntry: 9009);

        var history = await WhenHistoryIsRead(SapHolds(Invoice(docEntry: 9009, docNum: 4029)));

        var invoice = Assert.Single(history);
        Assert.Equal(1, invoice.Fiscalized);
        Assert.Equal(DesktopSaleNumber.Format(saleId), invoice.SaleNumber);
        Assert.Equal("07E3-19D4-D197-3BB5", invoice.Verification);
    }

    /// <summary>
    /// The sale is the receipt, so a sale that never fiscalised vouches for nothing: its invoice is
    /// listed as SAP holds it, and stays fiscalisable by hand.
    /// </summary>
    [Fact]
    public async Task A_sale_that_never_fiscalised_does_not_mark_its_invoice()
    {
        GivenVanRep();
        GivenSignedSale(
            "VAN014-INV-20260820-0FF1CE",
            sapDocNum: 4030,
            sapDocEntry: 9010,
            status: DesktopSaleFiscalizationStatus.Failed);

        var history = await WhenHistoryIsRead(SapHolds(Invoice(docEntry: 9010, docNum: 4030)));

        var invoice = Assert.Single(history);
        Assert.Equal(0, invoice.Fiscalized);
        Assert.Equal(string.Empty, invoice.SaleNumber);
        Assert.Equal(string.Empty, invoice.Verification);
    }

    // ── The narrowing that is now the only one ──────────────────────────────

    [Fact]
    public async Task SAP_is_asked_only_for_the_accounts_own_business_partner()
    {
        // The code has to come off the account. Nothing in the request body names a customer, and
        // nothing should be able to: this route is reached by a handset in a van.
        GivenVanRep();

        var asked = new List<string?>();
        var history = await WhenHistoryIsRead(RecordingSap(asked, Invoice(docEntry: 9004, docNum: 4024)));

        Assert.Single(history);
        Assert.Equal(VanBusinessPartner, Assert.Single(asked));
    }

    /// <summary>
    /// An account with no business partner reads no invoices, and asks SAP for none.
    /// </summary>
    /// <remarks>
    /// The failure this pins is not an empty screen, it is a full one: with the fiscal join gone, an
    /// unscoped read is every invoice the company raised in the window, on a handset that is shared
    /// and lives in a van.
    ///
    /// <para>What holds it up is the per-code loop — no codes, no requests — rather than the early
    /// return at the top of <c>GetInvoiceHistoryAsync</c>, which was found by mutation to be
    /// redundant and is kept for the log line and for stating the intent where it is read. So the
    /// assertion is on SAP never being called, not on the return value alone: the regression worth
    /// catching is a future rewrite that reads the window unfiltered and narrows afterwards, which
    /// is the shape this route had before, and an empty-list assertion would pass right through it.</para>
    /// </remarks>
    [Fact]
    public async Task An_account_with_no_business_partner_never_reaches_SAP()
    {
        GivenVanRep(businessPartner: null);

        var history = await WhenHistoryIsRead(
            StubProxy.For<ISAPServiceLayerClient>((method, _) => throw new InvalidOperationException(
                $"SAP must not be asked at all when the account has no scope, but {method.Name} was called.")));

        Assert.Empty(history);
    }

    [Fact]
    public async Task An_invoice_against_another_business_partner_is_not_listed()
    {
        // SAP is asked for one card code, so this should not arrive — but if a future change widens
        // the read, the filter behind it has to still hold. Belt and braces on the one boundary
        // that decides whether a rep sees another van's trading.
        GivenVanRep();

        var history = await WhenHistoryIsRead(SapHolds(
            Invoice(docEntry: 9005, docNum: 4025),
            Invoice(docEntry: 9006, docNum: 4026, cardCode: "C-VAN-099")));

        Assert.Equal("4025", Assert.Single(history).DocNum);
    }

    // ── What the document has to arrive carrying ────────────────────────

    /// <summary>
    /// The invoice's own lines come back with it.
    /// </summary>
    /// <remarks>
    /// Nearly shipped without this. The read was moved onto <c>GetPagedInvoicesByOffsetAsync</c> to
    /// push the card code into SAP, and that method selected no <c>DocumentLines</c> at all — so
    /// every invoice would have arrived with an empty basket. Nothing would have failed: the list
    /// rows show a reference and a total, both of which survive, and only the detail page a rep opens
    /// in front of a customer would have been blank. The handset grosses an invoice off its lines
    /// too, falling back to a flat rate when there are none, so the totals would have quietly moved
    /// as well.
    ///
    /// <para>The lines now come from their own read (<c>VanInvoiceReader</c>), and the stub's list answers
    /// without them as SAP's does, so a history that skipped that read would list an empty basket here.</para>
    /// </remarks>
    [Fact]
    public async Task An_invoice_credited_in_the_office_tells_the_van_how_much_was_given_back()
    {
        // Credits are raised on the web, never on the handset, so this row is the only way the van
        // learns the invoice it sold was returned — and that its day's takings are smaller for it.
        GivenVanRep();
        _context.SapCreditNoteSnapshots.Add(new SapCreditNoteSnapshotEntity
        {
            SapDocEntry = 70001,
            SapDocNum = 55294,
            DocDate = new DateTime(2026, 8, 21),
            CardCode = VanBusinessPartner,
            DocCurrency = "USD",
            DocTotal = 59m,
            VatSum = 9m,
            LastSeenInSapAtUtc = DateTime.UtcNow,
            SyncedAtUtc = DateTime.UtcNow,
            Lines =
            [
                new SapCreditNoteLineSnapshotEntity
                {
                    LineNum = 0,
                    ItemCode = "MOZ-1KG",
                    BaseType = VanSaleCreditNotes.InvoiceBaseType,
                    BaseEntry = 9008,
                    BaseLine = 1,
                    LineTotal = 50m,
                    VatSum = 9m
                }
            ]
        });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();

        var credited = Invoice(docEntry: 9008, docNum: 4028);
        credited.DocumentLines =
        [
            new InvoiceLine { LineNum = 0, ItemCode = "FET-500", Quantity = 2m, UnitPrice = 5m, LineTotal = 10m },
            new InvoiceLine { LineNum = 1, ItemCode = "MOZ-1KG", Quantity = 9m, UnitPrice = 10m, LineTotal = 90m }
        ];

        var history = await WhenHistoryIsRead(SapHolds(
            credited,
            Invoice(docEntry: 9009, docNum: 4029)));

        var byDocNum = history.ToDictionary(invoice => invoice.DocNum);
        Assert.Equal(59d, byDocNum["4028"].Credited);
        Assert.Equal("55294", byDocNum["4028"].CreditNotes);
        Assert.Equal(0d, byDocNum["4029"].Credited);
        Assert.Equal(string.Empty, byDocNum["4029"].CreditNotes);

        // And which lines: the memo gave back 50.00 net of the mozzarella line, which sells at 10.00.
        var lines = byDocNum["4028"].OrderItems;
        Assert.Equal(0d, lines[0].CreditedQuantity);
        Assert.Equal(5d, lines[1].CreditedQuantity);
        Assert.Equal(59d, lines[1].CreditedAmount);
    }

    [Fact]
    public async Task An_invoice_arrives_with_its_lines()
    {
        GivenVanRep();

        var askedForLines = new List<bool>();
        var invoice = Invoice(docEntry: 9007, docNum: 4027);
        invoice.DocumentLines =
        [
            new InvoiceLine { LineNum = 0, ItemCode = "MOZ-1KG", ItemDescription = "Mozzarella 1kg", Quantity = 3m, UnitPrice = 8m, LineTotal = 24m },
            new InvoiceLine { LineNum = 1, ItemCode = "FET-500", ItemDescription = "Feta 500g", Quantity = 2m, UnitPrice = 5m, LineTotal = 10m }
        ];

        var history = await WhenHistoryIsRead(RecordingSap(new List<string?>(), askedForLines, invoice));

        // Not from the list, which takes SAP about 65 ms an invoice. VanInvoiceReader puts them on.
        Assert.False(Assert.Single(askedForLines));

        var listed = Assert.Single(history);
        Assert.Equal(2, listed.Item);
        Assert.Collection(
            listed.OrderItems,
            first =>
            {
                Assert.Equal("MOZ-1KG", first.Code);
                Assert.Equal("Mozzarella 1kg", first.Name);
                Assert.Equal(3, first.Quantity);
            },
            second =>
            {
                Assert.Equal("FET-500", second.Code);
                Assert.Equal(2, second.Quantity);
            });
    }

    // ── A later read of the same window ─────────────────────────────────

    /// <summary>
    /// The second read of a window asks SAP only for what it added since, and still lists what the
    /// van sold in between.
    /// </summary>
    /// <remarks>
    /// The handset asks for the same seven days many times a day, and reading all of them from SAP
    /// each time made this the slowest route served. The sale in between is the one a rep would be
    /// asked about first, so the cheap read must not be a stale one.
    /// </remarks>
    [Fact]
    public async Task A_later_read_asks_SAP_only_for_what_it_added_and_lists_it()
    {
        GivenVanRep();
        var cache = NewCache();
        var sapHolds = new List<Invoice> { Invoice(docEntry: 9011, docNum: 4031) };
        var askedAfter = new List<int?>();
        var sap = SapReading(() => sapHolds, new List<string?>(), new List<bool>(), askedAfter);

        await WhenHistoryIsRead(sap, cache);
        sapHolds.Add(Invoice(docEntry: 9012, docNum: 4032));
        var history = await WhenHistoryIsRead(sap, cache);

        Assert.Equal(new int?[] { null, 9011 }, askedAfter);
        Assert.Equal(["4032", "4031"], history.Select(invoice => invoice.DocNum).OrderDescending());
    }

    /// <summary>
    /// A held window is SAP's half only. Whether an invoice is fiscalised, and what was credited
    /// against it, are read from this database on every call.
    /// </summary>
    /// <remarks>
    /// Those change after SAP posts the invoice: a receipt is written back, the office raises a
    /// credit. Held with the invoice, they would show the van the morning's answer all afternoon.
    /// </remarks>
    [Fact]
    public async Task A_held_window_still_reads_fiscal_state_afresh()
    {
        GivenVanRep();
        var cache = NewCache();
        var sap = SapHolds(Invoice(docEntry: 9013, docNum: 4033));

        var before = await WhenHistoryIsRead(sap, cache);
        GivenFiscalTransaction(docNum: 4033, createdBy: null, verification: "LATER-RECEIPT");
        var after = await WhenHistoryIsRead(sap, cache);

        Assert.Equal(0, Assert.Single(before).Fiscalized);
        var invoice = Assert.Single(after);
        Assert.Equal(1, invoice.Fiscalized);
        Assert.Equal("LATER-RECEIPT", invoice.Verification);
    }

    // ── Given ───────────────────────────────────────────────────────────────

    private void GivenVanRep(string? businessPartner = VanBusinessPartner)
    {
        _context.Users.Add(new User
        {
            Id = Rep,
            Username = "van-rep",
            PasswordHash = "not-a-real-hash",
            Role = ApplicationRoles.Sales,
            IsActive = true,
            AssignedBusinessPartnerCode = businessPartner
        });

        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    private void GivenFiscalTransaction(
        int docNum,
        string? createdBy,
        string verification,
        DateTime? at = null)
    {
        _context.DesktopFiscalTransactions.Add(new DesktopFiscalTransactionEntity
        {
            ClientTransactionId = $"test-{docNum}-{verification}",
            DocumentType = "Invoice",
            DocNum = docNum,
            Status = "Success",
            VerificationCode = verification,
            CreatedByUserId = createdBy,
            TimestampUtc = at ?? new DateTime(2026, 8, 20, 9, 0, 0, DateTimeKind.Utc),
            CreatedAtUtc = new DateTime(2026, 8, 20, 9, 0, 0, DateTimeKind.Utc)
        });

        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    /// <summary>
    /// A van sale's receipt row: signed on the handset at 14:51:07 on the 20th, uploaded two minutes
    /// later, and — when it has them — carrying the SAP numbers its posting wrote back.
    /// </summary>
    private int GivenSignedSale(
        string reference,
        int? sapDocNum,
        int? sapDocEntry,
        DesktopSaleFiscalizationStatus status = DesktopSaleFiscalizationStatus.Success)
    {
        var signed = status == DesktopSaleFiscalizationStatus.Success;

        var sale = new DesktopSaleEntity
        {
            ExternalReferenceId = reference,
            SourceSystem = SaleSourceSystems.VanSalesOnline,
            CardCode = VanBusinessPartner,
            WarehouseCode = "VAN14",
            DocDate = new DateTime(2026, 8, 20),
            Currency = "USD",
            TotalAmount = 80m,
            VatAmount = 10.74m,
            AmountPaid = 80m,
            FiscalizationStatus = status,
            FiscalReceiptNumber = signed ? "221595" : null,
            ReceiptGlobalNo = signed ? 221595 : null,
            FiscalVerificationCode = signed ? "07E3-19D4-D197-3BB5" : null,
            FiscalQRCode = signed ? "https://fdms.zimra.co.zw/verify?y" : null,
            FiscalDayNo = signed ? "538" : null,
            FiscalDeviceNumber = signed ? "8DE6996C0188" : null,
            ReceiptDate = signed ? new DateTime(2026, 8, 20, 14, 51, 7, DateTimeKind.Unspecified) : null,
            SapDocNum = sapDocNum,
            SapDocEntry = sapDocEntry,
            ConsolidationStatus = DesktopSaleConsolidationStatus.Consolidated,
            CreatedAt = new DateTime(2026, 8, 20, 12, 53, 0, DateTimeKind.Utc)
        };

        _context.DesktopSales.Add(sale);
        _context.SaveChanges();
        _context.ChangeTracker.Clear();

        return sale.Id;
    }

    /// <summary>
    /// The queue marker: a reservation confirmed as the invoice, and the queue entry that fiscalised
    /// the sale before the post — the shape <c>PerSaleInvoiceRegistry</c> reads when no sale row names
    /// the DocNum.
    /// </summary>
    private void GivenQueuedPost(string reference, int sapDocNum, int sapDocEntry)
    {
        var reservation = new StockReservationEntity
        {
            ExternalReferenceId = reference,
            SourceSystem = SaleSourceSystems.VanSales,
            CardCode = VanBusinessPartner,
            Currency = "USD",
            Status = ReservationStatus.Confirmed,
            SAPDocEntry = sapDocEntry,
            SAPDocNum = sapDocNum,
            ExpiresAt = new DateTime(2026, 8, 20, 13, 53, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 8, 20, 12, 53, 0, DateTimeKind.Utc)
        };

        _context.StockReservations.Add(reservation);
        _context.SaveChanges();

        _context.InvoiceQueue.Add(new InvoiceQueueEntity
        {
            ReservationId = reservation.ReservationId,
            ExternalReference = reference,
            SourceSystem = SaleSourceSystems.VanSales,
            CustomerCode = VanBusinessPartner,
            TotalAmount = 80m,
            Currency = "USD",
            WarehouseCode = "VAN14",
            Status = InvoiceQueueStatus.Completed,
            RequiresFiscalization = true,
            FiscalReceiptNumber = "221595",
            SapDocEntry = sapDocEntry.ToString(),
            SapDocNum = sapDocNum,
            InvoicePayload = "{}",
            CreatedAt = new DateTime(2026, 8, 20, 12, 53, 0, DateTimeKind.Utc)
        });

        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    // ── When ────────────────────────────────────────────────────────────────

    /// <param name="sap">The SAP the read is answered from.</param>
    /// <param name="cache">
    /// The invoice windows held from earlier reads. A fresh one unless the test is about a later read,
    /// so every other test sees SAP asked for the whole window, as the first read of the day is.
    /// </param>
    private async Task<List<VanSalesLegacyOrderDto>> WhenHistoryIsRead(
        ISAPServiceLayerClient sap,
        VanInvoiceHistoryCache? cache = null)
    {
        var handler = new GetVanSalesOrderHistoryHandler(
            _context,
            sap,
            cache ?? NewCache(),
            NullLogger<GetVanSalesOrderHistoryHandler>.Instance);

        var result = await handler.Handle(
            new GetVanSalesOrderHistoryQuery(
                Rep,
                new VanSalesOrderSearchRequest
                {
                    // Invoices only. The sales order half reads local tables and is asserted
                    // elsewhere; mixing it in here would put rows in the list that say nothing
                    // about the scope under test.
                    Type = "INV",
                    StartDate = WindowStart,
                    EndDate = WindowEnd
                }),
            CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? string.Join("; ", result.Errors) : string.Empty);
        return result.Value;
    }

    // ── SAP stand-ins ───────────────────────────────────────────────────────

    private static Invoice Invoice(
        int docEntry,
        int docNum,
        string cardCode = VanBusinessPartner) => new()
        {
            DocEntry = docEntry,
            DocNum = docNum,
            CardCode = cardCode,
            CardName = "Shop on the route",
            DocDate = "2026-08-20",
            DocDueDate = "2026-08-20",
            DocCurrency = "USD",
            DocTotal = 118m,
            VatSum = 18m,
            DocumentLines = []
        };

    /// <summary>A SAP that answers the card code it is asked for out of a fixed set.</summary>
    private static ISAPServiceLayerClient SapHolds(params Invoice[] invoices) =>
        RecordingSap(new List<string?>(), invoices);

    private static ISAPServiceLayerClient RecordingSap(List<string?> asked, params Invoice[] invoices) =>
        RecordingSap(asked, new List<bool>(), invoices);

    /// <summary>
    /// The same, recording every card code SAP was asked for and whether lines were wanted with it.
    /// </summary>
    /// <remarks>
    /// The card code filter is applied here rather than ignored, because that is what SAP does with
    /// the argument — a stub that returned everything regardless would let a handler that forgot to
    /// pass the code pass the test.
    /// </remarks>
    private static ISAPServiceLayerClient RecordingSap(
        List<string?> asked,
        List<bool> askedForLines,
        params Invoice[] invoices) =>
        SapReading(() => invoices, asked, askedForLines, new List<int?>());

    /// <summary>
    /// A SAP whose invoices are read from <paramref name="holds"/> at the moment it is asked, so a
    /// test can add one between two reads, as the van does by selling.
    /// </summary>
    /// <remarks>
    /// It honours <c>afterDocEntry</c> and the page size the way SAP does, newest first and no more
    /// than asked for, because a top-up read against a stub that ignored them would return the whole
    /// window and pass whatever the cache did with it.
    /// </remarks>
    private static ISAPServiceLayerClient SapReading(
        Func<IEnumerable<Invoice>> holds,
        List<string?> asked,
        List<bool> askedForLines,
        List<int?> askedAfter) =>
        StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            if (VanInvoiceLineStub.Answer(method, args, holds()) is { } lines)
            {
                return lines;
            }

            if (method.Name != nameof(ISAPServiceLayerClient.GetPagedInvoicesByOffsetAsync))
            {
                throw new InvalidOperationException($"Unexpected SAP call: {method.Name}");
            }

            var cardCode = (string?)Argument(method, args, "cardCode");
            var after = (int?)Argument(method, args, "afterDocEntry");
            var top = (int)Argument(method, args, "pageSize")!;
            asked.Add(cardCode);
            askedForLines.Add((bool)(Argument(method, args, "includeDocumentLines") ?? false));
            askedAfter.Add(after);

            return Task.FromResult(holds()
                .Where(invoice => string.Equals(invoice.CardCode, cardCode, StringComparison.OrdinalIgnoreCase))
                .Where(invoice => after is null || invoice.DocEntry > after)
                .OrderByDescending(invoice => invoice.DocEntry)
                .Take(top)
                .Select(VanInvoiceLineStub.HeaderOf)
                .ToList());
        });

    private static VanInvoiceHistoryCache NewCache() =>
        new(
            new MemoryCache(new MemoryCacheOptions()),
            TimeProvider.System,
            NullLogger<VanInvoiceHistoryCache>.Instance);

    /// <summary>
    /// Reads one argument of the SAP call by parameter name.
    /// </summary>
    /// <remarks>
    /// By name rather than by position: <c>GetPagedInvoicesByOffsetAsync</c> is overloaded and
    /// carries eight optional parameters, so an argument index here would go quietly wrong the next
    /// time one is inserted — and going quietly wrong means asserting against whatever happens to
    /// sit at that index. Inserting <c>includeDocumentLines</c> ahead of the cancellation token is
    /// exactly that change, and it has already happened once.
    ///
    /// <para>A name that is not there throws rather than answering null, because the parameter going
    /// missing is itself the regression — a read that no longer takes a card code is a read that is
    /// no longer scoped.</para>
    /// </remarks>
    private static object? Argument(MethodInfo method, object?[]? args, string name)
    {
        var parameters = method.GetParameters();

        for (var index = 0; index < parameters.Length; index++)
        {
            if (parameters[index].Name == name)
            {
                return args?[index];
            }
        }

        throw new InvalidOperationException(
            $"{method.Name} has no {name} parameter, so what this test pins no longer exists.");
    }

    /// <summary>
    /// <see cref="SalesOrderEntity.RowVersion"/> is <c>[Timestamp]</c>, which Npgsql maps to the
    /// store-generated <c>xmin</c> system column. SQLite has no equivalent, so EF leaves the column
    /// out of the INSERT and the NOT NULL constraint fails.
    /// </summary>
    private sealed class SqliteApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<SalesOrderEntity>()
                .Property(order => order.RowVersion)
                .ValueGeneratedNever()
                .IsConcurrencyToken(false);
        }
    }
}
