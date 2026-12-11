using Microsoft.Data.Sqlite;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopCreditNotes;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using Xunit;

namespace ShopInventory.Tests;

public sealed class DesktopCreditNoteTests : IDisposable
{
    private readonly SqliteConnection connection = new("DataSource=:memory:");
    private readonly ApplicationDbContext db;
    private readonly Gateway gateway = new();
    private readonly Guid caller = Guid.NewGuid();
    private readonly DesktopCreditNoteService service;
    public DesktopCreditNoteTests()
    {
        connection.Open();
        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Users.Add(new User { Id = caller, Username = "credit-admin", PasswordHash = "x", Role = "Admin", IsActive = true });
        db.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = "TILL-123", CardCode = "C1", WarehouseCode = "W1", Currency = "USD",
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success, TotalAmount = 100m,
            FiscalDayNo = "525", FiscalReceiptNumber = "456", SourceSystem = "KefalosShopTill"
        });
        db.SaveChanges();
        service = new DesktopCreditNoteService(db, gateway, DesktopCreditPosters.Idle(db),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance);
    }

    /// <summary>
    /// An online van sale this server signed is creditable here, in SAP or not.
    /// </summary>
    /// <remarks>
    /// The row is a receipt carrier rather than a sale, which is why it used to be refused by source
    /// system. Since <c>VanSaleFiscalFirstPoster</c> the receipt is signed before the invoice goes
    /// anywhere, under the reservation's own reference — so REVMax holds it under exactly the number
    /// the gateway asks for, and a sale SAP has refused is the case that most needs crediting: the
    /// customer has a receipt and their goods back, and nothing else can reverse it.
    /// </remarks>
    [Theory]
    [InlineData(null, null)]
    [InlineData(2342939, 772109)]
    public async Task An_online_van_sale_this_server_signed_is_prepared_whether_or_not_SAP_took_it(
        int? docEntry, int? docNum)
    {
        db.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = "VAN-ONLINE-1", CardCode = "C1", WarehouseCode = "W1", Currency = "USD",
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success, TotalAmount = 100m,
            SapDocEntry = docEntry, SapDocNum = docNum,
            SourceSystem = SaleSourceSystems.VanSalesOnline,

            // What the fiscal-first poster writes: signed by the server's device, so there is no
            // handset receipt to hand on and nothing else owns the chain it went onto.
            ReceiptIngestStatus = DesktopSaleReceiptIngestStatus.NotApplicable
        });
        await db.SaveChangesAsync();

        var form = await service.PrepareAsync(caller, "VAN-ONLINE-1", default);

        Assert.Equal(1, gateway.Reads);

        // The form carries the sale's SAP state rather than guessing at it, which is what decides
        // whether the dialog can offer to post the memo now or has to defer it to the sweep.
        Assert.Equal(docEntry is not null, form.SaleInSap);
        Assert.Equal(docNum, form.SaleSapDocNum);
    }

    /// <summary>
    /// The two sales this dialog cannot credit, refused by name before anything is prepared.
    /// </summary>
    /// <remarks>
    /// Both used to fail several reads deep inside the REVMax gateway, with a message about REVMax
    /// returning a different invoice or not being enabled — a true statement about the plumbing and no
    /// help at all to the person holding the goods.
    /// </remarks>
    [Fact]
    public async Task A_handset_signed_receipt_is_refused_and_points_at_the_handset()
    {
        // Signed off the handset's own device chain and held for the platform. A device has one chain
        // with one writer, so nothing on this server can put a credit onto it — and the row says so
        // itself, which is why this is not a test on the source system: the same source is creditable
        // here when this server did the signing.
        db.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = "VAN-ONLINE-2", CardCode = "C1", WarehouseCode = "W1", Currency = "USD",
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success, TotalAmount = 100m,
            SapDocNum = 772109, SapDocEntry = 2342939,
            SourceSystem = SaleSourceSystems.VanSalesOnline,
            ReceiptIngestStatus = DesktopSaleReceiptIngestStatus.Pending
        });
        await db.SaveChangesAsync();

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PrepareAsync(caller, "VAN-ONLINE-2", default));

        Assert.Contains("handset", refusal.Message);

        // Refused before the gateway was troubled at all.
        Assert.Equal(0, gateway.Reads);
    }

    internal static DesktopCreditSource Source() => new("TILL-123", "USD", 100m, 22862, 525, 456, null,
        [new DesktopCreditLine(1, "Original product", 10m, 10m, 7, 15.5m, "O01", "12345678")]);
    private static CreateDesktopCreditRequest Request(decimal quantity = 2m, string? key = null) =>
        new(key ?? Guid.NewGuid().ToString("N"), "Customer return", [new(1, quantity)]);

    [Fact]
    public async Task A_fiscal_credit_can_be_created_without_any_SAP_document()
    {
        Assert.Null(db.DesktopSales.Single().SapDocEntry);
        var result = await service.CreateAsync(caller, "TILL-123", Request(), default);
        Assert.Equal("Fiscalised", result.Status);
        Assert.Equal(20m, result.Amount);
        Assert.Equal("TILL-123", result.OriginalFiscalNumber);
        Assert.Null(result.SapDocNum);
        Assert.Equal(1, gateway.Submissions);
        Assert.Single(db.DesktopCreditNotes);
    }

    /// <summary>
    /// A till credit takes the original sale's partner's document type, and saves it in the plan so a
    /// retry files the same form.
    /// </summary>
    [Theory]
    [InlineData(true, ShopInventory.Services.Fiscalisation.ReceiptPrintForm.Receipt48)]
    [InlineData(false, ShopInventory.Services.Fiscalisation.ReceiptPrintForm.InvoiceA4)]
    public async Task A_credit_takes_the_partners_document_type(
        bool partnerChoseReceipt, ShopInventory.Services.Fiscalisation.ReceiptPrintForm expected)
    {
        if (partnerChoseReceipt)
        {
            db.BusinessPartnerFiscalPrintForms.Add(new BusinessPartnerFiscalPrintFormEntity
            {
                CardCode = "C1",
                PrintForm = ShopInventory.Services.Fiscalisation.ReceiptPrintForm.Receipt48
            });
            await db.SaveChangesAsync();
        }

        var withPrintForms = new DesktopCreditNoteService(db, gateway, DesktopCreditPosters.Idle(db),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance,
            printForms: new ShopInventory.Features.FiscalPrintForms.FiscalPrintFormResolver(
                db, NullLogger<ShopInventory.Features.FiscalPrintForms.FiscalPrintFormResolver>.Instance));

        await withPrintForms.CreateAsync(caller, "TILL-123", Request(), default);

        var plan = JsonSerializer.Deserialize<DesktopCreditPlan>(
            db.DesktopCreditNotes.AsNoTracking().Single().PlanJson, DesktopCreditNoteService.Json)!;
        Assert.Equal(expected, plan.Receipt.ReceiptPrintForm);
        Assert.Equal(1, gateway.Submissions);
    }

    [Fact]
    public async Task Fiscalise_and_post_to_SAP_is_refused_while_the_sale_has_no_SAP_invoice()
    {
        var form = await service.PrepareAsync(caller, "TILL-123", default);
        Assert.False(form.SaleInSap);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateAsync(caller, "TILL-123", Request() with { PostToSap = true }, default));

        Assert.Contains("not in SAP yet", refusal.Message);
        Assert.Equal(0, gateway.Submissions);
        Assert.Empty(db.DesktopCreditNotes);
        Assert.Equal("Fiscalised",
            (await service.CreateAsync(caller, "TILL-123", Request() with { PostToSap = false }, default)).Status);
    }

    [Fact]
    public async Task Fiscalise_only_from_a_form_read_before_the_sale_posted_is_refused()
    {
        // Pressed on a form that said "not in SAP", it meant "the memo follows once the sale posts".
        // Taken against a sale that has since posted it would mean "SAP never hears of this".
        var sale = db.DesktopSales.Single();
        sale.SapDocEntry = 7001;
        sale.SapDocNum = 48213;
        db.SaveChanges();

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateAsync(caller, "TILL-123", Request() with { PostToSap = false, SaleInSap = false }, default));

        Assert.Contains("posted to SAP as invoice 48213 since the form was opened", refusal.Message);
        Assert.Equal(0, gateway.Submissions);
        Assert.Empty(db.DesktopCreditNotes);
    }

    [Fact]
    public async Task Fiscalise_only_on_a_sale_in_SAP_files_with_ZIMRA_and_never_touches_SAP_or_stock()
    {
        // The production case: GRC-FAC-20260911-286EEC7389FD was fiscalised twice and SAP holds the
        // one invoice it should, so the second receipt needs a fiscal credit and nothing else.
        var sale = db.DesktopSales.Single();
        sale.SapDocEntry = 7001;
        sale.SapDocNum = 48213;
        sale.ConsolidationStatus = DesktopSaleConsolidationStatus.Consolidated;
        sale.Lines.Add(new DesktopSaleLineEntity
        {
            LineNum = 1, ItemCode = "ICS025", ItemDescription = "Original product",
            Quantity = 10, UnitPrice = 10m, LineTotal = 100m, WarehouseCode = "W1"
        });
        db.SaveChanges();
        var untouched = new DesktopCreditSapPoster(db, StubProxy.Unused<ISAPServiceLayerClient>(),
            StubProxy.For<IStockLedger>((m, _) => throw new InvalidOperationException($"IStockLedger.{m.Name} was called")),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            Microsoft.Extensions.Options.Options.Create(new ShopInventory.Configuration.DesktopSalePostingSettings()),
            NullLogger<DesktopCreditSapPoster>.Instance);
        var fiscalOnly = new DesktopCreditNoteService(db, gateway, untouched,
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance);

        var result = await fiscalOnly.CreateAsync(caller, "TILL-123",
            Request() with { PostToSap = false, SaleInSap = true }, default);

        Assert.Equal("Fiscalised", result.Status);
        Assert.Equal(DesktopCreditSapStatuses.FiscalOnly, result.SapStatus);
        Assert.Null(result.SapDocNum);
        Assert.Equal(1, gateway.Submissions);

        // Nothing later decides SAP is owed it after all: not the posting hook, not the sweep.
        await untouched.SettleForSaleAsync(sale.Id, default);
        await untouched.SettleAsync(result.Id, default);
        var sweep = new DesktopCreditSapSweep(db, untouched, Options.Create(new DesktopSalePostingSettings()),
            NullLogger<DesktopCreditSapSweep>.Instance);
        Assert.Equal(0, (await sweep.SettleOutstandingAsync()).Total);
        var saved = db.DesktopCreditNotes.AsNoTracking().Single();
        Assert.Equal(DesktopCreditSapStatuses.FiscalOnly, saved.SapStatus);
        Assert.False(saved.UnitsReturnedToLedger);
        Assert.Null(saved.SapPostIssuedAtUtc);
    }

    /// <summary>
    /// A vending credit memo says it reverses a vending sale, and names the vendor it was sold to.
    /// </summary>
    /// <remarks>
    /// Every memo used to say "Reverses till sale {reference}", which is wrong on two of the three
    /// routes that reach here and sends whoever is reconciling the return to the wrong place. The
    /// vendor is named because CardCode is the depot's business partner and is the same on every sale
    /// the depot makes, so the memo could not otherwise say whose return this was.
    /// </remarks>
    [Fact]
    public async Task A_vending_credit_memo_names_the_vendor_and_the_right_source()
    {
        var sale = db.DesktopSales.Single();
        sale.SourceSystem = SaleSourceSystems.Vending;
        sale.RouteCustomerCode = "VMB001";
        sale.RouteCustomerName = "Tarisai";
        sale.SapDocEntry = 7001;
        sale.SapDocNum = 48213;
        sale.Lines.Add(new DesktopSaleLineEntity
        {
            LineNum = 1, ItemCode = "ICS025", ItemDescription = "Original product",
            Quantity = 10, UnitPrice = 10m, LineTotal = 100m, WarehouseCode = "W1"
        });
        db.SaveChanges();

        var memos = new List<CreateCreditNoteRequest>();
        var posting = new DesktopCreditNoteService(db, gateway,
            new DesktopCreditSapPoster(db,
                StubProxy.For<ISAPServiceLayerClient>((m, args) => m.Name switch
                {
                    nameof(ISAPServiceLayerClient.GetCreditNoteByReferenceAsync) => (object)Task.FromResult<SAPCreditNote?>(null),
                    nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync) =>
                        Task.FromResult(new RecordingSap().MirroringSalesFrom(db).InvoiceFor((int)args![0]!)),
                    nameof(ISAPServiceLayerClient.CreateCreditNoteAsync) => Record((CreateCreditNoteRequest)args![0]!),
                    _ => throw new NotSupportedException(m.Name)
                }),
                StubProxy.For<IStockLedger>((m, _) => m.Name == nameof(IStockLedger.ReleaseAsync)
                    ? Task.CompletedTask : throw new NotSupportedException(m.Name)),
                StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
                Microsoft.Extensions.Options.Options.Create(new ShopInventory.Configuration.DesktopSalePostingSettings()),
                NullLogger<DesktopCreditSapPoster>.Instance),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance);

        var result = await posting.CreateAsync(caller, "TILL-123", Request() with { PostToSap = true }, default);

        var memo = Assert.Single(memos);
        Assert.Equal(
            $"Reverses vending sale TILL-123 — vendor VMB001 (Tarisai) — fiscal credit {result.Number} "
            + "— against receipt 456.",
            memo.Comments);
        Assert.True(memo.Comments!.Length <= DesktopSaleInvoiceRemarks.MaxLength);

        Task<SAPCreditNote> Record(CreateCreditNoteRequest request)
        {
            memos.Add(request);
            return Task.FromResult(new SAPCreditNote { DocEntry = 88002, DocNum = 88002, NumAtCard = request.SapReference });
        }
    }

    [Fact]
    public async Task Fiscalise_and_post_to_SAP_raises_the_memo_in_the_same_request()
    {
        // The credit row is still tracked from its insert when the fiscal outcome is written with
        // ExecuteUpdate, so a poster that trusted the tracked copy read it as Prepared, did nothing,
        // and left the memo and the stock return to the sweep. Nothing detaches it here.
        var sale = db.DesktopSales.Single();
        sale.SapDocEntry = 7001;
        sale.SapDocNum = 48213;
        sale.ConsolidationStatus = DesktopSaleConsolidationStatus.Consolidated;
        sale.Lines.Add(new DesktopSaleLineEntity
        {
            LineNum = 1, ItemCode = "ICS025", ItemDescription = "Original product",
            Quantity = 10, UnitPrice = 10m, LineTotal = 100m, WarehouseCode = "W1"
        });
        db.SaveChanges();

        var memos = new List<CreateCreditNoteRequest>();
        var returned = new List<StockLedgerLine>();
        var posting = new DesktopCreditNoteService(db, gateway,
            new DesktopCreditSapPoster(db,
                StubProxy.For<ISAPServiceLayerClient>((m, args) => m.Name switch
                {
                    nameof(ISAPServiceLayerClient.GetCreditNoteByReferenceAsync) => (object)Task.FromResult<SAPCreditNote?>(null),
                    nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync) =>
                        Task.FromResult(new RecordingSap().MirroringSalesFrom(db).InvoiceFor((int)args![0]!)),
                    nameof(ISAPServiceLayerClient.CreateCreditNoteAsync) => Record((CreateCreditNoteRequest)args![0]!),
                    _ => throw new NotSupportedException(m.Name)
                }),
                StubProxy.For<IStockLedger>((m, args) => m.Name == nameof(IStockLedger.ReleaseAsync)
                    ? ReturnUnits((IReadOnlyList<StockLedgerLine>)args![0]!) : throw new NotSupportedException(m.Name)),
                StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
                Microsoft.Extensions.Options.Options.Create(new ShopInventory.Configuration.DesktopSalePostingSettings()),
                NullLogger<DesktopCreditSapPoster>.Instance),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance);

        var result = await posting.CreateAsync(caller, "TILL-123", Request() with { PostToSap = true }, default);

        Assert.Equal("Fiscalised", result.Status);
        Assert.Equal(DesktopCreditSapStatuses.Posted, result.SapStatus);
        Assert.Equal(88001, result.SapDocNum);
        Assert.Equal(7001, Assert.Single(memos).OriginalInvoiceDocEntry);
        Assert.Equal(2m, Assert.Single(returned).Quantity);

        // What SAP shows in the memo's Remarks: which sale, which fiscal credit, which receipt.
        var memo = Assert.Single(memos);
        Assert.Equal(
            $"Reverses till sale TILL-123 — fiscal credit {result.Number} — against receipt 456.",
            memo.Comments);

        // And NumAtCard still carries the fiscal credit number, not the buying party. It is the only
        // key GetCreditNoteByReferenceAsync can probe on after a lost reply — a memo nothing can find
        // again is a memo that gets raised twice, against a return that happened once. This is
        // deliberately the opposite of the invoice's arrangement.
        Assert.Equal(result.Number, memo.SapReference);

        Task<SAPCreditNote> Record(CreateCreditNoteRequest request)
        {
            memos.Add(request);
            return Task.FromResult(new SAPCreditNote { DocEntry = 88001, DocNum = 88001, NumAtCard = request.SapReference });
        }

        Task ReturnUnits(IReadOnlyList<StockLedgerLine> lines)
        {
            returned.AddRange(lines);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A credit memo whose SAP login failed was never sent, so the post marker comes off, the same as
    /// for a refusal. Left on, it said SAP might hold a memo it never received.
    /// </summary>
    [Fact]
    public async Task A_credit_memo_whose_login_failed_leaves_no_post_marker()
    {
        var sale = db.DesktopSales.Single();
        sale.SapDocEntry = 7001;
        sale.SapDocNum = 48213;
        sale.Lines.Add(new DesktopSaleLineEntity
        {
            LineNum = 1, ItemCode = "ICS025", ItemDescription = "Original product",
            Quantity = 10, UnitPrice = 10m, LineTotal = 100m, WarehouseCode = "W1"
        });
        db.SaveChanges();

        var sends = 0;
        var posting = new DesktopCreditNoteService(db, gateway,
            new DesktopCreditSapPoster(db,
                StubProxy.For<ISAPServiceLayerClient>((m, args) => m.Name switch
                {
                    nameof(ISAPServiceLayerClient.GetCreditNoteByReferenceAsync) => (object)Task.FromResult<SAPCreditNote?>(null),
                    nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync) =>
                        Task.FromResult(new RecordingSap().MirroringSalesFrom(db).InvoiceFor((int)args![0]!)),
                    nameof(ISAPServiceLayerClient.CreateCreditNoteAsync) => LoginFails(),
                    _ => throw new NotSupportedException(m.Name)
                }),
                StubProxy.For<IStockLedger>((m, _) => m.Name == nameof(IStockLedger.ReleaseAsync)
                    ? Task.CompletedTask : throw new NotSupportedException(m.Name)),
                StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
                Microsoft.Extensions.Options.Options.Create(new ShopInventory.Configuration.DesktopSalePostingSettings()),
                NullLogger<DesktopCreditSapPoster>.Instance),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance);

        var result = await posting.CreateAsync(caller, "TILL-123", Request() with { PostToSap = true }, default);

        Assert.Equal(1, sends);
        Assert.Equal("Fiscalised", result.Status);
        var saved = db.DesktopCreditNotes.AsNoTracking().Single();
        Assert.Equal(DesktopCreditSapStatuses.Failed, saved.SapStatus);
        Assert.Null(saved.SapPostIssuedAtUtc);
        Assert.Contains("No connection could be made", saved.SapError);

        Task<SAPCreditNote> LoginFails()
        {
            sends++;
            // Marked the way SAPServiceLayerClient.BeforeSendAsync marks it.
            var loginFailure = new HttpRequestException("No connection could be made to the Service Layer.");
            SapFailureClassifier.MarkNotSent(loginFailure);
            return Task.FromException<SAPCreditNote>(loginFailure);
        }
    }

    /// <summary>
    /// SAP being unreachable is not the credit's fault. The sweep runs every minute, so counting it
    /// spent all six attempts inside six minutes of an outage and left the credit waiting on a person.
    /// </summary>
    [Fact]
    public async Task A_credit_memo_sap_did_not_answer_for_spends_no_attempt_and_keeps_its_marker()
    {
        GivenSaleInSap();

        await CreateThroughPosterAsync(() => Task.FromException<SAPCreditNote>(
            new HttpRequestException("SAP did not answer: 502 from the gateway.", null, HttpStatusCode.BadGateway)));

        var saved = db.DesktopCreditNotes.AsNoTracking().Single();
        Assert.Equal(DesktopCreditSapStatuses.Failed, saved.SapStatus);
        Assert.Equal(0, saved.SapAttempts);

        // Not proven unsent, so the memo is still looked for before it is raised again.
        Assert.NotNull(saved.SapPostIssuedAtUtc);
    }

    [Fact]
    public async Task A_credit_memo_sap_refused_still_spends_its_attempt()
    {
        GivenSaleInSap();

        await CreateThroughPosterAsync(() => Task.FromException<SAPCreditNote>(
            new SapRequestRejectedException("create the credit note", HttpStatusCode.BadRequest, "Quantity exceeds the invoice")));

        var saved = db.DesktopCreditNotes.AsNoTracking().Single();
        Assert.Equal(DesktopCreditSapStatuses.Failed, saved.SapStatus);
        Assert.Equal(1, saved.SapAttempts);
    }

    [Fact]
    public async Task While_sap_is_down_the_sweep_returns_the_units_and_leaves_the_memo_owed()
    {
        // Credited at the counter before the sale posted, as a deferred credit is; then the sale posts.
        GivenSaleInSap(posted: false);
        var credit = await service.CreateAsync(caller, "TILL-123", Request() with { PostToSap = false }, default);
        var sale = db.DesktopSales.Single();
        sale.SapDocEntry = 7001;
        sale.SapDocNum = 48213;
        db.SaveChanges();
        db.ChangeTracker.Clear();

        // The units not yet back on the ledger, as for a credit whose process stopped after ZIMRA took it.
        db.DesktopCreditNotes.Where(n => n.Id == credit.Id)
            .ExecuteUpdate(update => update.SetProperty(n => n.UnitsReturnedToLedger, false));

        var returned = new List<StockLedgerLine>();
        var poster = new DesktopCreditSapPoster(db,
            StubProxy.Unused<ISAPServiceLayerClient>(),
            StubProxy.For<IStockLedger>((m, args) => m.Name == nameof(IStockLedger.ReleaseAsync)
                ? Return((IReadOnlyList<StockLedgerLine>)args![0]!) : throw new NotSupportedException(m.Name)),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            Options.Create(new DesktopSalePostingSettings()),
            NullLogger<DesktopCreditSapPoster>.Instance);

        var availability = new SapAvailability(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SapAvailability>.Instance);
        availability.Apply(new SapAvailabilityState(1, DateTime.UtcNow.AddHours(-2), SapOutageCauses.Unreachable));

        var sweep = new DesktopCreditSapSweep(db, poster, Options.Create(new DesktopSalePostingSettings()),
            NullLogger<DesktopCreditSapSweep>.Instance,
            new SapCircuitBreakerState(Options.Create(new SAPSettings()), null, availability));

        var run = await sweep.SettleOutstandingAsync();

        Assert.Equal(0, run.Failed);
        Assert.Equal(2m, Assert.Single(returned).Quantity);

        var after = db.DesktopCreditNotes.AsNoTracking().Single(n => n.Id == credit.Id);
        Assert.True(after.UnitsReturnedToLedger);
        Assert.NotEqual(DesktopCreditSapStatuses.Posted, after.SapStatus);
        Assert.Equal(0, after.SapAttempts);
        Assert.Null(after.SapPostIssuedAtUtc);

        Task Return(IReadOnlyList<StockLedgerLine> lines)
        {
            returned.AddRange(lines);
            return Task.CompletedTask;
        }
    }

    private void GivenSaleInSap(bool posted = true)
    {
        var sale = db.DesktopSales.Single();
        if (posted)
        {
            sale.SapDocEntry = 7001;
            sale.SapDocNum = 48213;
        }

        sale.Lines.Add(new DesktopSaleLineEntity
        {
            LineNum = 1, ItemCode = "ICS025", ItemDescription = "Original product",
            Quantity = 10, UnitPrice = 10m, LineTotal = 100m, WarehouseCode = "W1"
        });
        db.SaveChanges();
    }

    private async Task CreateThroughPosterAsync(Func<Task<SAPCreditNote>> createMemo)
    {
        var posting = new DesktopCreditNoteService(db, gateway,
            new DesktopCreditSapPoster(db,
                StubProxy.For<ISAPServiceLayerClient>((m, args) => m.Name switch
                {
                    nameof(ISAPServiceLayerClient.GetCreditNoteByReferenceAsync) => (object)Task.FromResult<SAPCreditNote?>(null),
                    nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync) =>
                        Task.FromResult(new RecordingSap().MirroringSalesFrom(db).InvoiceFor((int)args![0]!)),
                    nameof(ISAPServiceLayerClient.CreateCreditNoteAsync) => createMemo(),
                    _ => throw new NotSupportedException(m.Name)
                }),
                StubProxy.For<IStockLedger>((m, _) => m.Name == nameof(IStockLedger.ReleaseAsync)
                    ? Task.CompletedTask : throw new NotSupportedException(m.Name)),
                StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
                Options.Create(new DesktopSalePostingSettings()),
                NullLogger<DesktopCreditSapPoster>.Instance),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance);

        await posting.CreateAsync(caller, "TILL-123", Request() with { PostToSap = true }, default);
    }

    [Fact]
    public async Task A_credit_saved_before_its_sale_posted_still_replays_after_it_has()
    {
        var request = Request() with { PostToSap = false };
        var first = await service.CreateAsync(caller, "TILL-123", request, default);
        var sale = db.DesktopSales.Single();
        sale.SapDocEntry = 7001;
        db.SaveChanges();

        var again = await service.CreateAsync(caller, "TILL-123", request, default);

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(1, gateway.Submissions);
    }

    [Fact]
    public async Task A_request_key_saved_before_notes_and_actions_existed_still_replays()
    {
        // The hash an earlier build stored: the request serialized with only its three fields.
        var key = Guid.NewGuid().ToString("N");
        var saleId = db.DesktopSales.Single().Id;
        db.DesktopCreditNotes.Add(new DesktopCreditNoteEntity
        {
            Id = Guid.NewGuid(), SaleId = saleId, RequestKey = key, Number = $"DCN-{key}",
            RequestHash = ShopInventory.Common.Idempotency.IdempotencyRequestHash.Of(
                $$$"""{"saleId":{{{saleId}}},"request":{"requestKey":"{{{key}}}","reason":"Customer return","lines":[{"lineNo":1,"quantity":2}]}}"""),
            Reason = "Customer return", Currency = "USD", Amount = 20m, PlanJson = "{}",
            Status = DesktopCreditStatuses.Fiscalised, CreatedAtUtc = DateTime.UtcNow
        });
        db.SaveChanges();

        var replayed = await service.CreateAsync(caller, "TILL-123", Request(key: key) with { PostToSap = false }, default);

        Assert.Equal($"DCN-{key}", replayed.Number);
        Assert.Equal(0, gateway.Submissions);
    }

    [Fact]
    public void The_note_is_printed_after_the_reason_and_the_reason_stays_alone()
    {
        var plan = DesktopCreditPlanner.Build(Source(), Request() with { Note = "  Claim 4471  " },
            new Dictionary<int, decimal>(), 0m, DateTime.UtcNow);

        Assert.Equal("Customer return — Claim 4471", plan.Receipt.ReceiptNotes);
        Assert.Throws<InvalidOperationException>(() => DesktopCreditPlanner.Build(Source(),
            Request() with { Note = new string('x', 490) }, new Dictionary<int, decimal>(), 0m, DateTime.UtcNow));
    }

    [Fact]
    public async Task The_same_key_with_a_different_note_is_a_different_credit()
    {
        var request = Request() with { Note = "Claim 1" };
        await service.CreateAsync(caller, "TILL-123", request, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateAsync(caller, "TILL-123", request with { Note = "Claim 2" }, default));
    }

    // ── The till is told ─────────────────────────────────────────────────

    [Fact]
    public async Task The_till_is_told_once_when_zimra_accepts_the_credit()
    {
        var notifier = new RecordingTillNotifier();
        var withNotifier = ServiceWith(notifier);

        var request = Request();
        var credit = await withNotifier.CreateAsync(caller, "TILL-123", request, default);

        Assert.Equal([credit.Id], notifier.Issued);

        // A replay of the same request, and a reconcile of a credit already filed, change nothing and
        // must not alert the counter a second time.
        await withNotifier.CreateAsync(caller, "TILL-123", request, default);
        await withNotifier.ReconcileAsync(caller, "TILL-123", credit.Id, default);
        Assert.Single(notifier.Issued);
    }

    [Fact]
    public async Task The_till_is_not_told_about_a_credit_the_device_refused_or_has_not_confirmed()
    {
        var notifier = new RecordingTillNotifier();
        var withNotifier = ServiceWith(notifier);

        gateway.SubmitResult = new FiscalizationResult { Success = false, ErrorCode = "REVMAX_0", Message = "Refused" };
        await withNotifier.CreateAsync(caller, "TILL-123", Request(8m), default);

        gateway.SubmitResult = null;
        gateway.LoseReply = true;
        var uncertain = await withNotifier.CreateAsync(caller, "TILL-123", Request(3m), default);

        Assert.Empty(notifier.Issued);

        // The device later confirms it: that is the moment the till hears.
        gateway.Existing = new FiscalizationResult { Success = true, ReceiptGlobalNo = "790" };
        await withNotifier.ReconcileAsync(caller, "TILL-123", uncertain.Id, default);
        Assert.Equal([uncertain.Id], notifier.Issued);
    }

    private DesktopCreditNoteService ServiceWith(IDesktopCreditTillNotifier notifier) =>
        new(db, gateway, DesktopCreditPosters.Idle(db),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance, notifier);

    internal sealed class RecordingTillNotifier : IDesktopCreditTillNotifier
    {
        public List<Guid> Issued { get; } = [];
        public List<Guid> Declined { get; } = [];

        public Task NotifyIssuedAsync(Guid creditNoteId, CancellationToken cancellationToken)
        {
            Issued.Add(creditNoteId);
            return Task.CompletedTask;
        }

        public Task NotifyDeclinedAsync(Guid creditNoteId, CancellationToken cancellationToken)
        {
            Declined.Add(creditNoteId);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_permanent_request_key_replays_the_same_credit_without_resubmitting()
    {
        var request = Request();
        var first = await service.CreateAsync(caller, "TILL-123", request, default);
        var second = await service.CreateAsync(caller, "TILL-123", request, default);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Number, second.Number);
        Assert.Equal(1, gateway.Submissions);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(caller, "TILL-123",
            Request(3m, request.RequestKey), default));
    }

    [Fact]
    public async Task An_uncertain_submission_reserves_the_credit_and_is_only_looked_up()
    {
        gateway.LoseReply = true;
        var result = await service.CreateAsync(caller, "TILL-123", Request(8m), default);
        Assert.Equal("ReconciliationRequired", result.Status);
        Assert.Equal(1, gateway.Submissions);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(caller, "TILL-123", Request(3m), default));
        var missing = await service.ReconcileAsync(caller, "TILL-123", result.Id, default);
        Assert.Equal("ReconciliationRequired", missing.Status);
        Assert.Equal(1, gateway.Submissions);
        gateway.Existing = new FiscalizationResult { Success = true, ReceiptGlobalNo = "789", QRCode = "https://example.invalid/receipt" };
        var found = await service.ReconcileAsync(caller, "TILL-123", result.Id, default);
        Assert.Equal("Fiscalised", found.Status);
        Assert.Equal("789", found.ReceiptGlobalNo);
        Assert.Equal(1, gateway.Submissions);
    }

    [Fact]
    public async Task A_device_refusal_gives_the_credit_back_instead_of_reserving_it_forever()
    {
        // A refusal the device answered with proves it filed nothing, so the quantities are free
        // again. Recording it as ReconciliationRequired - which nothing resubmits - held them for
        // good, and a payload the device would never accept cost the customer the credit too.
        gateway.SubmitResult = new FiscalizationResult
        {
            Success = false, ErrorCode = "REVMAX_0",
            Message = "Transaction error: Invalid ITEMNAME2.. Item Name cannot be empty."
        };

        var refused = await service.CreateAsync(caller, "TILL-123", Request(8m), default);

        Assert.Equal("Rejected", refused.Status);
        Assert.Contains("Invalid ITEMNAME2", refused.Message);
        Assert.Contains("can be created again", refused.Message);
        Assert.Empty((await service.PrepareAsync(caller, "TILL-123", default)).ReservedQuantities);

        gateway.SubmitResult = null;
        Assert.Equal("Fiscalised", (await service.CreateAsync(caller, "TILL-123", Request(8m), default)).Status);
    }

    [Fact]
    public async Task An_unknown_outcome_still_reserves_the_credit_and_a_lookup_alone_never_releases_it()
    {
        // The device may have filed a receipt the lookup cannot see yet. A second credit receipt
        // cannot be withdrawn, so this is the one case worth holding a reservation indefinitely for.
        gateway.SubmitResult = new FiscalizationResult
        {
            Success = false, RequiresReconciliation = true, ErrorCode = "REVMAX_EMPTY_RESPONSE",
            Message = "REVMax returned an empty body."
        };

        var unknown = await service.CreateAsync(caller, "TILL-123", Request(8m), default);

        Assert.Equal("ReconciliationRequired", unknown.Status);
        Assert.Equal(8m, (await service.PrepareAsync(caller, "TILL-123", default)).ReservedQuantities[1]);
        Assert.Equal("ReconciliationRequired",
            (await service.ReconcileAsync(caller, "TILL-123", unknown.Id, default)).Status);
        Assert.Equal(1, gateway.Submissions);
    }

    [Fact]
    public async Task A_credit_already_stranded_by_a_refusal_is_released_when_the_device_confirms_it_filed_nothing()
    {
        // The production row: DCN-4c96c57065694fc3b218a1a5a93073b4 was refused over an empty
        // ITEMNAME2 and saved as ReconciliationRequired, holding USD 7.22 of its receipt for good.
        // Checking its fiscal status is the release: the stored refusal is the proof, and the device
        // is asked as well before anything is given back.
        gateway.LoseReply = true;
        var stranded = await service.CreateAsync(caller, "TILL-123", Request(8m), default);
        Assert.Equal("ReconciliationRequired", stranded.Status);
        Strand(stranded.Id, new FiscalizationResult
        {
            Success = false, ErrorCode = "REVMAX_0",
            Message = "Transaction error: Invalid ITEMNAME2.. Item Name cannot be empty."
        });

        var released = await service.ReconcileAsync(caller, "TILL-123", stranded.Id, default);

        Assert.Equal("Rejected", released.Status);
        Assert.Contains("Invalid ITEMNAME2", released.Message);
        Assert.Contains("can be created again", released.Message);
        Assert.Empty((await service.PrepareAsync(caller, "TILL-123", default)).ReservedQuantities);
        // Nothing was resubmitted to get there, and the device's own words are still on the row.
        Assert.Equal(1, gateway.Submissions);
        Assert.Contains("ITEMNAME2", db.DesktopCreditNotes.AsNoTracking().Single().FiscalResultJson!);
    }

    [Fact]
    public async Task A_credit_stranded_by_an_unknown_outcome_is_not_released_by_the_same_check()
    {
        gateway.LoseReply = true;
        var stranded = await service.CreateAsync(caller, "TILL-123", Request(8m), default);
        Strand(stranded.Id, new FiscalizationResult
        {
            Success = false, RequiresReconciliation = true, ErrorCode = "REVMAX_INDETERMINATE",
            Message = "The fiscal state is unknown."
        });

        var checked_ = await service.ReconcileAsync(caller, "TILL-123", stranded.Id, default);

        Assert.Equal("ReconciliationRequired", checked_.Status);
        Assert.Equal(8m, (await service.PrepareAsync(caller, "TILL-123", default)).ReservedQuantities[1]);
    }

    [Fact]
    public async Task A_call_that_never_reached_the_device_is_not_treated_as_a_refusal()
    {
        // REVMax's own code called this one safe to retry: the POST failed and the lookup afterwards
        // found nothing. But "nothing" a moment after a POST that may have been processed is not the
        // proof a refusal is, and the retry would file its credit under a fresh number that no
        // duplicate guard catches. The reservation stands until a person has looked. REVMax is gone,
        // but notes saved before then still carry this outcome.
        gateway.SubmitResult = new FiscalizationResult
        {
            Success = false, ErrorCode = "REVMAX_UNAVAILABLE",
            Message = "REVMax did not accept the credit and holds no receipt for it."
        };

        var unresolved = await service.CreateAsync(caller, "TILL-123", Request(8m), default);

        Assert.Equal("ReconciliationRequired", unresolved.Status);
        Assert.Equal(8m, (await service.PrepareAsync(caller, "TILL-123", default)).ReservedQuantities[1]);
        Assert.Equal("ReconciliationRequired",
            (await service.ReconcileAsync(caller, "TILL-123", unresolved.Id, default)).Status);
    }

    /// <summary>Puts the outcome a stranded note carries on its row, as the failed submission did.</summary>
    private void Strand(Guid id, FiscalizationResult outcome)
    {
        db.DesktopCreditNotes.Single(n => n.Id == id).FiscalResultJson =
            JsonSerializer.Serialize(outcome, DesktopCreditNoteService.Json);
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task A_saved_plan_exists_before_the_device_is_called()
    {
        gateway.BeforeSubmit = () => Assert.Equal("Submitting", db.DesktopCreditNotes.AsNoTracking().Single().Status);
        await service.CreateAsync(caller, "TILL-123", Request(), default);
    }

    [Fact]
    public async Task A_preflight_refusal_does_not_submit_or_reserve_the_remaining_quantity()
    {
        gateway.Refusal = "Original fiscal day is missing";
        var rejected = await service.CreateAsync(caller, "TILL-123", Request(10m), default);
        Assert.Equal("Rejected", rejected.Status);
        Assert.Equal(0, gateway.Submissions);
        gateway.Refusal = null;
        Assert.Equal("Fiscalised", (await service.CreateAsync(caller, "TILL-123", Request(10m), default)).Status);
    }

    [Fact]
    public async Task Another_warehouse_cannot_read_or_credit_the_sale()
    {
        var shop = new ShopEntity { Code = "OTHER", Name = "Other", WarehouseCode = "W2", BusinessPartnerCode = "C2" };
        db.Shops.Add(shop);
        await db.SaveChangesAsync();
        var cashier = new User { Id = Guid.NewGuid(), Username = "other-cashier", PasswordHash = "x", Role = "Cashier", IsActive = true, ShopId = shop.Id };
        db.Users.Add(cashier);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PrepareAsync(cashier.Id, "TILL-123", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CreateAsync(cashier.Id, "TILL-123", Request(), default));
        Assert.Equal(0, gateway.Submissions);
    }

    [Theory]
    [InlineData(0)] [InlineData(-1)] [InlineData(11)]
    public void Invalid_quantities_are_rejected(decimal quantity) => Assert.Throws<InvalidOperationException>(() =>
        DesktopCreditPlanner.Build(Source(), Request(quantity), new Dictionary<int, decimal>(), 0m, DateTime.UtcNow));

    [Fact]
    public void Duplicate_original_lines_are_rejected() => Assert.Throws<InvalidOperationException>(() =>
        DesktopCreditPlanner.Build(Source(), Request() with { Lines = [new(1, 1), new(1, 1)] },
            new Dictionary<int, decimal>(), 0m, DateTime.UtcNow));

    [Fact]
    public async Task A_receipt_already_fully_credited_elsewhere_is_refused_before_anything_is_filed()
    {
        gateway.ExternalAmount = 100m;
        gateway.ExternalCredits = ["SAP credit memo 91001 (receipt 217001, USD 100.00)"];

        var form = await service.PrepareAsync(caller, "TILL-123", default);
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateAsync(caller, "TILL-123", Request(1m), default));

        Assert.Equal(0m, form.RemainingAmount);
        Assert.Contains("already been fully credited", refusal.Message);
        Assert.Contains("SAP credit memo 91001", refusal.Message);
        Assert.Equal(0, gateway.Submissions);
        Assert.Empty(db.DesktopCreditNotes);
    }

    [Fact]
    public async Task A_credit_elsewhere_and_one_saved_here_both_count_against_the_balance()
    {
        gateway.ExternalAmount = 50m;
        gateway.ExternalCredits = ["SAP credit memo 91001 (receipt 217001, USD 50.00)"];
        Assert.Equal("Fiscalised", (await service.CreateAsync(caller, "TILL-123", Request(3m), default)).Status);

        Assert.Equal(20m, (await service.PrepareAsync(caller, "TILL-123", default)).RemainingAmount);
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateAsync(caller, "TILL-123", Request(3m), default));
        Assert.Contains("remaining balance of USD 20.00", refusal.Message);
        Assert.Equal("Fiscalised", (await service.CreateAsync(caller, "TILL-123", Request(2m), default)).Status);
    }

    private sealed class Gateway : IDesktopCreditFiscalGateway
    {
        /// <summary>
        /// How many times the original receipt was read. Zero is what proves a refusal happened before
        /// the device was troubled at all, rather than several reads into the gateway.
        /// </summary>
        public int Reads;
        public int Submissions;
        public bool LoseReply;
        public string? Refusal;
        public Action? BeforeSubmit;
        public FiscalizationResult? Existing;
        public FiscalizationResult? SubmitResult;
        public decimal ExternalAmount;
        public List<string> ExternalCredits = [];
        public Task<DesktopCreditSource> ReadOriginalAsync(DesktopSaleEntity sale, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Source() with
            {
                ExternalCreditedAmount = ExternalAmount,
                ExternalCredits = ExternalCredits.Count == 0 ? null : ExternalCredits
            });
        }
        public Task<FiscalizationResult?> FindAsync(DesktopCreditPlan plan, CancellationToken ct) => Task.FromResult(Existing);
        public Task<string?> PreflightAsync(DesktopCreditPlan plan, CancellationToken ct) => Task.FromResult(Refusal);
        public Task<FiscalizationResult> SubmitAsync(DesktopCreditPlan plan, CancellationToken ct)
        {
            BeforeSubmit?.Invoke();
            Submissions++;
            if (LoseReply) throw new HttpRequestException("Reply lost after submission");
            return Task.FromResult(SubmitResult ?? new FiscalizationResult { Success = true, ReceiptGlobalNo = "789" });
        }
    }
    public void Dispose() { db.Dispose(); connection.Dispose(); }
}
