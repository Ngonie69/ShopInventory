using System.Net;
using ErrorOr;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Idempotency;
using ShopInventory.Common.Stock;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.CreditNoteApprovals;
using ShopInventory.Features.CreditNoteApprovals.Commands.AddApprovedCreditNote;
using ShopInventory.Features.CreditNoteApprovals.Queries.GetCreditNoteApproval;
using ShopInventory.Features.CreditNotes;
using ShopInventory.Features.DesktopIntegration.Commands.SyncFiscalTransaction;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// Adding an approved draft: the one SAP write that posts money, then the reads and writes that make
/// the new credit note visible and fiscalised here.
/// </summary>
/// <remarks>
/// The add happens once and stands on its own. Everything after it — projection, fiscalisation, the
/// fiscal transaction row — is best effort, because the credit note exists in SAP the moment the save
/// returns, and a failure downstream must be reported and recorded, never allowed to fail the add or
/// invite a second one.
/// </remarks>
public sealed class CreditNoteApprovalAddTests : IDisposable
{
    private static readonly Guid Ngoni = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<ApplicationDbContext> _options;
    private readonly ApplicationDbContext _context;

    public CreditNoteApprovalAddTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        // Holds snapshot rows on SQLite, so the stock ledger the handler returns units to is the real one.
        _context = new SnapshotSqliteContext(_options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Adding_saves_the_draft_reads_the_credit_note_back_projects_and_fiscalises_it()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123) };
        var fiscal = new RecordingFiscalisation { Result = new FiscalizationResult { Success = true, ReceiptGlobalNo = "4411", Message = "ok" } };
        var audit = new RecordingAuditService();
        var handler = Handler(sap, fiscal, audit);

        var result = await handler.Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        var save = Assert.Single(sap.Saves);
        Assert.Equal(88123, save.DraftEntry);
        Assert.False(save.Token.CanBeCanceled, "the save must run on a token the caller cannot cancel");

        Assert.Equal(9001, Assert.Single(sap.Projected).DocEntry);

        var fiscalised = Assert.Single(fiscal.Calls);
        Assert.Equal(9001, fiscalised.Document.DocEntry);
        Assert.Equal("5501", fiscalised.OriginalInvoiceNumber);
        Assert.Equal(245.60m, fiscalised.Document.DocTotal);

        var recorded = Assert.Single(fiscal.Recorded);
        Assert.Equal("CreditNote", recorded.Request.DocumentType);
        Assert.Equal("CreditNoteApprovalAdd", recorded.Request.SourceSystem);
        Assert.Equal("Success", recorded.Request.Status);
        Assert.Equal(9001, recorded.Request.DocNum);
        Assert.Equal(4411, recorded.Request.ReceiptGlobalNo);
        Assert.Equal("5501", recorded.Request.OriginalInvoiceNumber);

        Assert.True(result.Value.Resolved);
        Assert.Equal(9001, result.Value.CreditNoteDocEntry);
        Assert.Equal(9001, result.Value.CreditNoteDocNum);
        Assert.True(result.Value.Fiscalisation.Success);
        Assert.Contains("#9001", result.Value.Message);

        var entry = Assert.Single(audit.Entries);
        Assert.Equal(AuditActions.AddApprovedCreditNote, entry.Action);
        Assert.True(entry.Success);
        Assert.Empty(_context.ExceptionCenterIncidents);
    }

    /// <summary>
    /// SAP answers the conversion with no content and names the created document nowhere: it deletes
    /// the approval request outright and never populates ObjectEntry (both measured on
    /// KEFALOS_TEST_3). The document is therefore identified as one this customer did not have before
    /// the add, carrying the draft's total.
    /// </summary>
    [Fact]
    public async Task When_saps_answer_names_no_document_the_new_credit_note_is_identified_by_what_changed()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123))
        {
            SaveReturns = null,
            DraftAfterSave = ClosedDraft(88123),
            NewestBefore = new SAPCreditNote { DocEntry = 8000, DocTotal = -100m },
            NewestAfter = new SAPCreditNote { DocEntry = 9002, DocTotal = 245.60m },
            CreditNoteDocEntry = 9002
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.True(result.Value.Resolved);
        Assert.Equal(9002, result.Value.CreditNoteDocEntry);
    }

    /// <summary>
    /// Approved in SAP is not the same as not yet credited: the credit was keyed straight into SAP
    /// while the draft waited, and adding the draft would pay the customer twice.
    /// </summary>
    [Fact]
    public async Task An_approved_draft_already_credited_is_refused_before_anything_is_written()
    {
        var draft = OpenDraft(88123);
        draft.NumAtCard = "800123";
        draft.CreationDate = "2026-08-15T00:00:00Z";
        var keyed = CreditNote(70310, numAtCard: "800123");
        keyed.DocNum = 61455;
        keyed.DocTotal = draft.DocTotal;
        keyed.CreationDate = "2026-08-15T00:00:00Z";
        keyed.CancelStatus = "csNo";
        var sap = new RecordingSap(Approved(3110), draft) { SaveReturns = 9001, AlreadyKeyed = [keyed] };
        var audit = new RecordingAuditService();

        var result = await Handler(sap, new RecordingFiscalisation(), audit).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.AlreadyCredited", result.FirstError.Code);
        Assert.StartsWith("Already credited: credit note 61455 was entered on 15 Aug 2026", result.FirstError.Description);
        Assert.Empty(sap.Saves);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.UpdateDraftLineQuantitiesAsync), sap.Calls);
        Assert.False(Assert.Single(audit.Entries).Success);
    }

    /// <summary>
    /// The added draft leaves the held drafts, and the index is told which credit note it became: that
    /// credit note can be the one that already credits another held draft.
    /// </summary>
    [Fact]
    public async Task A_completed_add_tells_the_already_credited_index_which_draft_it_added()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123) };
        var index = new FakeAlreadyCreditedIndex();

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), index: index).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        Assert.Equal(88123, Assert.Single(index.Adds).DraftEntry);
        Assert.Equal(0, index.Invalidations);
    }

    [Fact]
    public async Task An_add_sap_cannot_check_is_refused_rather_than_guessed()
    {
        var draft = OpenDraft(88123);
        draft.NumAtCard = "800123";
        draft.CreationDate = "2026-08-15T00:00:00Z";
        var sap = new RecordingSap(Approved(3110), draft) { SaveReturns = 9001, AlreadyKeyedReadFails = true };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.AlreadyCreditedUnchecked", result.FirstError.Code);
        Assert.Empty(sap.Saves);
    }

    /// <summary>
    /// The add is SAP-bound, and SAP's latency is heavy-tailed, so every round trip the user waits on
    /// counts. The boundary read goes alongside the draft read, the original invoice is read while SAP
    /// converts the draft, and the read that finds the created credit note returns it whole.
    /// </summary>
    [Fact]
    public async Task An_add_overlaps_its_reads_and_reads_the_created_credit_note_once()
    {
        var draft = OpenDraft(88123);
        draft.DocumentLines = [new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = 4, BaseType = 13, BaseEntry = 77001 }];
        var sap = new RecordingSap(Approved(3110), draft)
        {
            SaveReturns = null,
            NewestBefore = new SAPCreditNote { DocEntry = 8000, DocTotal = -100m },
            NewestAfter = new SAPCreditNote { DocEntry = 9002, DocTotal = 245.60m }
        };
        var fiscal = new RecordingFiscalisation();

        var result = await Handler(sap, fiscal, new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(9002, result.Value.CreditNoteDocEntry);
        Assert.Single(fiscal.Calls);
        Assert.Equal("5501", fiscal.Calls[0].OriginalInvoiceNumber);

        var save = sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.SaveDraftToDocumentAsync));
        Assert.True(
            sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.GetNewestCreditNoteDocEntryAsync))
                < sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.GetCreditNoteDraftAsync)),
            "the boundary is read alongside the draft, not after it: " + string.Join(", ", sap.Calls));
        Assert.True(
            sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync)) < save,
            "the original invoice is read while SAP converts the draft: " + string.Join(", ", sap.Calls));
        Assert.Single(sap.Calls, call => call == nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync));
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.GetCreditNoteByDocEntryAsync), sap.Calls);
        Assert.Single(sap.Calls, call => call == nameof(ISAPServiceLayerClient.GetNewestCreditNoteForCustomerAsync));
    }

    /// <summary>
    /// A credit memo raised without Copy From names its invoice in Customer Ref. No., and is filed against
    /// it as the fiscal platform files it, and is weighed against that invoice before it is added.
    /// </summary>
    [Fact]
    public async Task A_draft_with_nothing_copied_is_fiscalised_against_the_invoice_in_Customer_Ref_No()
    {
        List<SAPCreditNoteLine> manual =
        [
            new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = -4, UnitPrice = 61.40m, LineTotal = -245.60m, BaseType = -1 }
        ];
        var draft = OpenDraft(88123);
        draft.NumAtCard = "5501";
        draft.DocumentLines = [new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = 4, BaseType = -1 }];
        var sap = new RecordingSap(Approved(3110), draft) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123), Lines = manual, NumAtCard = "5501" };
        var fiscal = new RecordingFiscalisation();

        var result = await Handler(sap, fiscal, new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        Assert.Equal("5501", Assert.Single(fiscal.Calls).OriginalInvoiceNumber);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync), sap.Calls);
        Assert.True(
            sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDocNumAsync))
                < sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.SaveDraftToDocumentAsync)),
            "the invoice in Customer Ref. No. is weighed against the draft before the add: " + string.Join(", ", sap.Calls));
    }

    /// <summary>
    /// The customer's newest credit note is only the created one if it is genuinely new and matches
    /// the draft. A document that was already there, or one whose total differs, must not be claimed:
    /// on KEFALOS_TEST_3 a DocNum match found a different customer's credit note entirely.
    /// </summary>
    [Fact]
    public async Task A_credit_note_that_was_already_there_or_does_not_match_is_not_claimed()
    {
        var unchanged = new RecordingSap(Approved(3110), OpenDraft(88123))
        {
            SaveReturns = null,
            DraftAfterSave = ClosedDraft(88123),
            NewestBefore = new SAPCreditNote { DocEntry = 9002, DocTotal = 245.60m },
            NewestAfter = new SAPCreditNote { DocEntry = 9002, DocTotal = 245.60m }
        };
        var first = await Handler(unchanged, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);
        Assert.False(first.IsError);
        Assert.False(first.Value.Resolved);

        var mismatched = new RecordingSap(Approved(3111), OpenDraft(88123))
        {
            SaveReturns = null,
            DraftAfterSave = ClosedDraft(88123),
            NewestBefore = new SAPCreditNote { DocEntry = 8000, DocTotal = -100m },
            NewestAfter = new SAPCreditNote { DocEntry = 9003, DocTotal = 999.99m }
        };
        var second = await Handler(mismatched, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3111), CancellationToken.None);
        Assert.False(second.IsError, "the add still happened; only the identification failed");
        Assert.False(second.Value.Resolved);
        Assert.Contains("did not say which credit note", second.Value.Message);
    }

    [Fact]
    public async Task Only_an_approved_request_can_be_added_and_an_added_one_names_its_credit_note()
    {
        var pending = new RecordingSap(Pending(3110), OpenDraft(88123));
        var pendingResult = await Handler(pending, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);
        Assert.Equal("CreditNoteApproval.NotApproved", pendingResult.FirstError.Code);
        Assert.Empty(pending.Saves);

        var generated = new RecordingSap(Generated(3111, objectEntry: 9001), OpenDraft(88123));
        var generatedResult = await Handler(generated, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3111), CancellationToken.None);
        Assert.Equal("CreditNoteApproval.AlreadyAdded", generatedResult.FirstError.Code);
        Assert.Contains("9001", generatedResult.FirstError.Description);
        Assert.Empty(generated.Saves);
    }

    [Fact]
    public async Task A_closed_or_no_longer_approved_draft_is_refused()
    {
        var closed = OpenDraft(88123);
        closed.DocumentStatus = SapDocumentStatuses.Closed;
        var closedResult = await Handler(new RecordingSap(Approved(3110), closed), new RecordingFiscalisation(), new RecordingAuditService())
            .Handle(Command(3110), CancellationToken.None);
        Assert.Equal("CreditNoteApproval.DraftNotOpen", closedResult.FirstError.Code);

        var reset = OpenDraft(88123);
        reset.AuthorizationStatus = SapDocumentAuthorizationStatuses.Pending;
        var resetResult = await Handler(new RecordingSap(Approved(3110), reset), new RecordingFiscalisation(), new RecordingAuditService())
            .Handle(Command(3110), CancellationToken.None);
        Assert.Equal("CreditNoteApproval.NotApproved", resetResult.FirstError.Code);
    }

    /// <summary>
    /// A credit note based on an invoice reposted after the SAP update: the device holds nothing under
    /// the invoice's new number. The add stands; the fiscal half goes to a person.
    /// </summary>
    [Fact]
    public async Task A_credit_note_against_a_reposted_invoice_is_added_but_not_fiscalised()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123))
        {
            SaveReturns = 9001,
            BaseInvoiceComments = "Invoice posted from SAP update. Old invoice 777418. Damaged goods"
        };
        var fiscal = new RecordingFiscalisation { Result = new FiscalizationResult { Success = true } };

        var result = await Handler(sap, fiscal, new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError, "the credit note is already in SAP; the add must stand");
        Assert.Empty(fiscal.Calls);
        Assert.False(result.Value.Fiscalisation.Success);
        Assert.Contains("reposted after the SAP update", result.Value.Message);

        var incident = Assert.Single(_context.ExceptionCenterIncidents);
        Assert.Equal(CreditNoteFiscalisationIncidents.Source, incident.Source);
        Assert.Contains("(777418)", incident.LastError);
    }

    [Fact]
    public async Task A_fiscalisation_failure_leaves_an_incident_and_the_add_stands()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001 };
        var fiscal = new RecordingFiscalisation { Result = new FiscalizationResult { Success = false, Message = "FDMS down" } };

        var result = await Handler(sap, fiscal, new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError, "a fiscal failure must not fail the add — the credit note already exists");
        Assert.False(result.Value.Fiscalisation.Success);
        Assert.Contains("FDMS down", result.Value.Message);
        Assert.Equal("Failed", Assert.Single(fiscal.Recorded).Request.Status);

        var incident = Assert.Single(_context.ExceptionCenterIncidents);
        Assert.Equal(CreditNoteFiscalisationIncidents.Source, incident.Source);
        Assert.Equal("FDMS down", incident.LastError);
        Assert.Equal("SAP-CN-9001", incident.Reference);
    }

    [Fact]
    public async Task A_refusal_is_told_in_the_consoles_own_words_and_the_detail_is_kept_for_the_incident()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001 };
        const string detail = "Device 46670: RCPT035 prevention: The total amount of all credit notes exceeds the original invoice.";
        const string sentence = "The note credits more than is left on its invoice. Reduce the note to 265.65 or less, "
            + "or link it to the right invoice, then fiscalise the document again.";
        var fiscal = new RecordingFiscalisation
        {
            Result = new FiscalizationResult { Success = false, ErrorCode = "RCPT035", Message = detail, UserMessage = sentence }
        };

        var result = await Handler(sap, fiscal, new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains(sentence, result.Value.Message);
        Assert.DoesNotContain("RCPT035 prevention", result.Value.Message);
        Assert.Equal(sentence, result.Value.Fiscalisation.UserMessage);
        Assert.Equal(detail, Assert.Single(_context.ExceptionCenterIncidents).LastError);
    }

    [Fact]
    public async Task The_person_adding_the_credit_note_is_named_to_the_platform_as_who_raised_it()
    {
        _context.Users.Add(new User
        {
            Id = Ngoni,
            Username = "ngoni",
            Email = "ngoni@example.test",
            PasswordHash = "x",
            Role = "User",
            IsActive = true,
            FirstName = "Ngoni",
            LastName = "Mutambirwa"
        });
        await _context.SaveChangesAsync();
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001 };
        var fiscal = new RecordingFiscalisation();

        await Handler(sap, fiscal, new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.Equal(new FiscalReceiptOperator("ngoni", "Ngoni Mutambirwa"), Assert.Single(fiscal.RaisedBy));
    }

    [Fact]
    public async Task Fiscalisation_after_add_can_be_switched_off()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001 };
        var fiscal = new RecordingFiscalisation();

        var result = await Handler(sap, fiscal, new RecordingAuditService(), fiscaliseAfterAdd: false).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Empty(fiscal.Calls);
        Assert.False(result.Value.Fiscalisation.Attempted);
        Assert.Single(sap.Projected);
    }

    [Fact]
    public async Task Saps_refusal_is_reported_and_nothing_downstream_runs()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { RefuseWith = "Document is locked by another user" };
        var fiscal = new RecordingFiscalisation();
        var audit = new RecordingAuditService();

        var result = await Handler(sap, fiscal, audit).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.SapRejected", result.FirstError.Code);
        Assert.Contains("locked by another user", result.FirstError.Description);
        Assert.Empty(sap.Projected);
        Assert.Empty(fiscal.Calls);
        Assert.False(Assert.Single(audit.Entries).Success);
    }

    /// <summary>
    /// Production, 2026-11-05, draft 86380: SAP's Service Layer cannot reach its attachments folder, so
    /// it will not add a draft that carries a file. Whoever clicked Add is told that nothing was added and
    /// where to add it instead; SAP's own words stay in the audit for whoever fixes the folder.
    /// </summary>
    [Fact]
    public async Task An_attachments_folder_refusal_says_nothing_was_added_and_to_use_the_sap_client()
    {
        const string sapMessage = "Attachments folder not defined, or Attachments folder has been changed or removed [Message 131-102]";
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { RefuseWith = sapMessage };
        var fiscal = new RecordingFiscalisation();
        var audit = new RecordingAuditService();

        var result = await Handler(sap, fiscal, audit).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.AddBlockedByAttachmentsFolder", result.FirstError.Code);
        Assert.Contains("Nothing was added", result.FirstError.Description);
        Assert.Contains("SAP Business One client", result.FirstError.Description);
        Assert.Empty(sap.Projected);
        Assert.Empty(fiscal.Calls);
        var entry = Assert.Single(audit.Entries);
        Assert.False(entry.Success);
        Assert.Contains(sapMessage, entry.Error);
    }

    [Fact]
    public async Task A_repeat_replays_the_first_answer_without_a_second_save()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123) };
        var handler = Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), store: Store());

        var first = await handler.Handle(Command(3110), CancellationToken.None);
        var second = await handler.Handle(Command(3110), CancellationToken.None);

        Assert.False(first.IsError);
        Assert.False(second.IsError, "a retry must replay the credit note the add produced, not be refused as already added");
        Assert.Equal(first.Value.CreditNoteDocEntry, second.Value.CreditNoteDocEntry);
        Assert.Single(sap.Saves);
    }

    /// <summary>
    /// After a call that failed mid-flight, the draft is the only witness: SAP deletes the approval
    /// request the moment the conversion succeeds, so asking it whether the add landed always answers
    /// "gone" and would report every successful add as uncertain.
    /// </summary>
    [Fact]
    public async Task A_transport_failure_is_uncertain_unless_the_draft_reads_back_closed()
    {
        var uncertain = new RecordingSap(Approved(3110), OpenDraft(88123))
        {
            ThrowOnSave = new HttpRequestException("connection reset"),
            DraftAfterSave = OpenDraft(88123)
        };
        var uncertainResult = await Handler(uncertain, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);
        Assert.Equal("CreditNoteApproval.AddUncertain", uncertainResult.FirstError.Code);

        var landed = new RecordingSap(Approved(3110), OpenDraft(88123))
        {
            ThrowOnSave = new HttpRequestException("connection reset"),
            DraftAfterSave = ClosedDraft(88123),
            NewestBefore = new SAPCreditNote { DocEntry = 8000, DocTotal = -1m },
            NewestAfter = new SAPCreditNote { DocEntry = 9001, DocTotal = 245.60m },
            CreditNoteDocEntry = 9001
        };
        var landedResult = await Handler(landed, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);
        Assert.False(landedResult.IsError, "the draft is closed, so the failed call is not a failed add");
        Assert.Equal(9001, landedResult.Value.CreditNoteDocEntry);
    }

    /// <summary>
    /// SAP puts the returned goods back in the warehouse when the draft is added, so local stock has
    /// to take them back too. Before this, only a credit note raised here returned its units, and an
    /// approved return left Local stock short until the hourly SAP check or the next morning's fetch.
    /// </summary>
    [Fact]
    public async Task Adding_returns_the_credit_notes_units_to_local_stock()
    {
        await StockOnHand("KEFSHOP", ("CHE011", 10m), ("CHE012", 5m));
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123))
        {
            SaveReturns = 9001,
            DraftAfterSave = ClosedDraft(88123),
            Lines =
            [
                new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = 4, WarehouseCode = "KEFSHOP" },
                // Entered in boxes of 12: stock is counted in units, which is InventoryQuantity.
                new SAPCreditNoteLine { LineNum = 1, ItemCode = "CHE012", Quantity = 2, InventoryQuantity = 24, WarehouseCode = "KEFSHOP" },
                // Credits money only. SAP moved no stock, so neither may the ledger.
                new SAPCreditNoteLine { LineNum = 2, ItemCode = "CHE011", Quantity = 3, WarehouseCode = "KEFSHOP", WithoutInventoryMovement = SapYesNo.Yes }
            ]
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        var ledger = Ledger();
        Assert.Equal(14m, (await ledger.ReadAsync("CHE011", "KEFSHOP")).Available);
        Assert.Equal(29m, (await ledger.ReadAsync("CHE012", "KEFSHOP")).Available);

        var movements = await _context.StockMovements.ToListAsync();
        Assert.NotEmpty(movements);
        Assert.All(movements, movement =>
        {
            Assert.Equal(StockMovementKinds.Release, movement.Kind);
            Assert.Equal(SapCreditNoteStockReturn.DocumentKey(9001), movement.DocumentKey);
        });
    }

    [Fact]
    public async Task A_repeated_add_returns_the_units_once()
    {
        await StockOnHand("KEFSHOP", ("CHE011", 10m));
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123))
        {
            SaveReturns = 9001,
            DraftAfterSave = ClosedDraft(88123),
            Lines = [new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = 4, WarehouseCode = "KEFSHOP" }]
        };
        var handler = Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), store: Store());

        await handler.Handle(Command(3110), CancellationToken.None);
        await handler.Handle(Command(3110), CancellationToken.None);

        // Returning twice is the direction that oversells.
        Assert.Equal(14m, (await Ledger().ReadAsync("CHE011", "KEFSHOP")).Available);
    }

    [Fact]
    public async Task A_ledger_that_cannot_take_the_units_back_does_not_fail_the_add()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123))
        {
            SaveReturns = 9001,
            DraftAfterSave = ClosedDraft(88123),
            Lines = [new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = 4, WarehouseCode = "KEFSHOP" }]
        };
        var broken = StubProxy.For<IStockLedger>((_, _) => throw new InvalidOperationException("database unavailable"));

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), ledger: broken)
            .Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError, "the credit note is in SAP; local stock is best effort");
        Assert.Equal(9001, result.Value.CreditNoteDocEntry);
    }

    // ── Stage scope: the wash bay adds only what it may decide ─────────────────

    [Fact]
    public async Task The_wash_bay_adds_a_request_at_its_own_stage()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123) };
        var scope = FixedStageScope.Stages("Wash Bay Approvals", 4);

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), scope: scope)
            .Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        Assert.Single(sap.Saves);
        Assert.Equal(4, result.Value.StageCode);
        Assert.Equal([Ngoni], scope.AskedFor);
    }

    /// <summary>
    /// Refused before its state is described, as a decision is: "already added" or "not approved" would
    /// tell the wash bay about a credit memo that is not its to know about.
    /// </summary>
    [Fact]
    public async Task The_wash_bay_is_refused_a_request_at_another_stage_and_nothing_reaches_sap()
    {
        var approved = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001 };
        var audit = new RecordingAuditService();
        var result = await Handler(approved, new RecordingFiscalisation(), audit, scope: FixedStageScope.Stages("Wash Bay Approvals", 5))
            .Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.OutsideStageScope", result.FirstError.Code);
        Assert.Empty(approved.Saves);
        Assert.Empty(approved.Projected);
        Assert.Empty(audit.Entries);

        var generated = new RecordingSap(Generated(3111, objectEntry: 9001), OpenDraft(88123));
        var generatedResult = await Handler(generated, new RecordingFiscalisation(), new RecordingAuditService(), scope: FixedStageScope.Stages("Wash Bay Approvals", 5))
            .Handle(Command(3111), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.OutsideStageScope", generatedResult.FirstError.Code);
        Assert.DoesNotContain("9001", generatedResult.FirstError.Description);
    }

    /// <summary>
    /// SAP deletes the request once it is added, so a repeat cannot be scoped by reading it. The first
    /// answer carries the stage instead, and a wash bay is not handed somebody else's credit note by
    /// asking for its code after an administrator added it.
    /// </summary>
    [Fact]
    public async Task A_replay_is_scoped_by_the_stage_the_add_was_made_at()
    {
        var store = Store();
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123) };

        var byAdmin = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), store: store)
            .Handle(Command(3110), CancellationToken.None);
        Assert.False(byAdmin.IsError);
        Assert.Equal(4, byAdmin.Value.StageCode);

        var otherStage = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), store: store, scope: FixedStageScope.Stages("Wash Bay Approvals", 5))
            .Handle(Command(3110), CancellationToken.None);
        Assert.Equal("CreditNoteApproval.OutsideStageScope", otherStage.FirstError.Code);

        var ownStage = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), store: store, scope: FixedStageScope.Stages("Wash Bay Approvals", 4))
            .Handle(Command(3110), CancellationToken.None);
        Assert.False(ownStage.IsError, "a retry at the caller's own stage must still replay the credit note it became");
        Assert.Equal(byAdmin.Value.CreditNoteDocEntry, ownStage.Value.CreditNoteDocEntry);

        Assert.Single(sap.Saves);
    }

    /// <summary>
    /// A wash bay whose stage is not configured is refused before it takes the add's claim, so the claim
    /// is not left held against the administrator who adds the request next.
    /// </summary>
    [Fact]
    public async Task A_scope_that_cannot_be_resolved_refuses_the_add_without_holding_its_claim()
    {
        var store = Store();
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123) };
        var unconfigured = new FixedStageScope(Errors.CreditNoteApproval.StageScopeNotConfigured(ApplicationRoles.WashBay));

        var refused = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), store: store, scope: unconfigured)
            .Handle(Command(3110), CancellationToken.None);
        Assert.Equal("CreditNoteApproval.StageScopeNotConfigured", refused.FirstError.Code);
        Assert.Empty(sap.Saves);

        var byAdmin = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), store: store)
            .Handle(Command(3110), CancellationToken.None);
        Assert.False(byAdmin.IsError, string.Join("; ", byAdmin.Errors.Select(error => error.Description)));
        Assert.Single(sap.Saves);
    }

    // ── Over-credit ──────────────────────────────────────────────────────────────

    /// <summary>
    /// A memo copied from an invoice with crate lines typed on top: SAP caps only the copied lines, so the
    /// draft credits more than the invoice, and ZIMRA refuses it (RCPT035). Added, it could never be
    /// fiscalised. The production case was USD 1,386.00 against an invoice of USD 1,155.00.
    /// </summary>
    [Fact]
    public async Task A_draft_that_credits_more_than_its_invoice_is_refused_before_anything_is_written()
    {
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 1386m)) { SaveReturns = 9001, InvoiceTotal = 1155m };
        var audit = new RecordingAuditService();
        var fiscal = new RecordingFiscalisation();

        var result = await Handler(sap, fiscal, audit).Handle(Command(3110), CancellationToken.None);

        Assert.True(result.IsError, "the add must be refused");
        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Equal(ErrorType.Conflict, result.FirstError.Type);
        Assert.Contains("USD 1,386.00", result.FirstError.Description);
        Assert.Contains("invoice 5501 is USD 1,155.00", result.FirstError.Description);
        Assert.Contains("Only USD 1,155.00 is left to credit", result.FirstError.Description);
        Assert.Contains("ZIMRA", result.FirstError.Description);
        Assert.Empty(sap.Saves);
        Assert.Empty(fiscal.Calls);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.UpdateDraftLineQuantitiesAsync), sap.Calls);
        var entry = Assert.Single(audit.Entries);
        Assert.False(entry.Success);
        Assert.Contains("USD 1,386.00", entry.Details);
    }

    /// <summary>
    /// What earlier credit notes took off the invoice is gone: copied from it, or naming it in Customer
    /// Ref. No. with nothing copied — the platform files both against it. A cancelled one, its
    /// cancellation, and a credit note of another invoice take nothing.
    /// </summary>
    [Fact]
    public async Task Earlier_credit_notes_against_the_invoice_use_up_what_is_left()
    {
        var copied = CreditNote(70001);
        copied.DocNum = 61001;
        copied.DocTotal = 600m;
        var namedByReference = CreditNote(70002, [new SAPCreditNoteLine { LineNum = 0, ItemCode = "CRA001", Quantity = 1, BaseType = -1 }], numAtCard: "5501");
        namedByReference.DocNum = 61002;
        namedByReference.DocTotal = 300m;
        var cancelled = CreditNote(70003);
        cancelled.DocTotal = 900m;
        cancelled.Cancelled = SapYesNo.Yes;
        var cancellation = CreditNote(70004);
        cancellation.DocTotal = 900m;
        cancellation.CancelStatus = "csCancellation";
        var otherInvoice = CreditNote(70005, [new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = 1, BaseType = 13, BaseEntry = 77999 }]);
        otherInvoice.DocTotal = 900m;
        List<SAPCreditNote> earlier = [copied, namedByReference, cancelled, cancellation, otherInvoice];

        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 245.60m))
        {
            SaveReturns = 9001,
            InvoiceTotal = 1000m,
            CustomerCreditNotes = earlier
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Contains("credit notes 61001, 61002 have already credited USD 900.00", result.FirstError.Description);
        Assert.Contains("Only USD 100.00 is left to credit", result.FirstError.Description);
        Assert.Empty(sap.Saves);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.GetCreditNotesByCustomerAsync), sap.Calls);

        // Exactly what is left fits.
        var fits = new RecordingSap(Approved(3111), OverInvoiceDraft(88124, total: 100m))
        {
            SaveReturns = 9001,
            DraftAfterSave = ClosedDraft(88124),
            InvoiceTotal = 1000m,
            CustomerCreditNotes = earlier
        };
        var added = await Handler(fits, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3111), CancellationToken.None);
        Assert.False(added.IsError, string.Join("; ", added.Errors.Select(error => error.Description)));
        Assert.Single(fits.Saves);
    }

    /// <summary>A memo with nothing copied is weighed against the invoice its Customer Ref. No. names.</summary>
    [Fact]
    public async Task A_draft_with_nothing_copied_is_weighed_against_the_invoice_in_Customer_Ref_No()
    {
        var draft = OpenDraft(88123);
        draft.NumAtCard = "5501";
        draft.DocTotal = 1200m;
        draft.DocumentLines = [new SAPCreditNoteLine { LineNum = 0, ItemCode = "CRA001", Quantity = 1200, BaseType = -1 }];
        var sap = new RecordingSap(Approved(3110), draft) { SaveReturns = 9001, InvoiceTotal = 1155m };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Empty(sap.Saves);
    }

    /// <summary>
    /// Request 100117's shape: copied from one invoice, with another of the customer's invoices in Customer
    /// Ref. No. The platform files it against the one named (since 2026-11-20), so that is the invoice it is
    /// weighed against here, and the one it is fiscalised against after the add.
    /// </summary>
    [Fact]
    public async Task A_draft_naming_another_of_the_customers_invoices_is_weighed_and_fiscalised_against_that_one()
    {
        var named = new Invoice { DocEntry = 77050, DocNum = 5600, DocDate = "2026-11-10T00:00:00Z", CardCode = "SPA059", DocTotal = 100m, DocCurrency = "USD" };

        // Within invoice 5501 (1,000.00), over 5600 (100.00).
        var over = OverInvoiceDraft(88123, total: 245.60m);
        over.NumAtCard = "5600";
        var sap = new RecordingSap(Approved(3110), over) { SaveReturns = 9001, OtherInvoices = [named] };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Contains("invoice 5600 (named in Customer Ref. No., not the invoice the lines were copied from) is USD 100.00", result.FirstError.Description);
        Assert.Empty(sap.Saves);

        // Within it, it is added and filed against 5600, which is picked once.
        var within = OverInvoiceDraft(88124, total: 80m);
        within.NumAtCard = "5600";
        var fits = new RecordingSap(Approved(3111), within)
        {
            SaveReturns = 9001,
            DraftAfterSave = ClosedDraft(88124),
            OtherInvoices = [named],
            NumAtCard = "5600"
        };
        var fiscal = new RecordingFiscalisation();

        var added = await Handler(fits, fiscal, new RecordingAuditService()).Handle(Command(3111), CancellationToken.None);

        Assert.False(added.IsError, string.Join("; ", added.Errors.Select(error => error.Description)));
        Assert.Equal("5600", Assert.Single(fiscal.Calls).OriginalInvoiceNumber);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync), fits.Calls);
        Assert.Single(fits.Calls, call => call == nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDocNumAsync));
    }

    /// <summary>
    /// An earlier credit note copied from the invoice but naming another of the customer's invoices in
    /// Customer Ref. No. was filed against that other one, so it takes nothing off this invoice.
    /// </summary>
    [Fact]
    public async Task An_earlier_credit_note_copied_from_the_invoice_but_naming_another_is_counted_against_the_other()
    {
        var named = new Invoice { DocEntry = 77050, DocNum = 5600, DocDate = "2026-11-10T00:00:00Z", CardCode = "SPA059", DocTotal = 900m, DocCurrency = "USD" };
        var elsewhere = CreditNote(70001, numAtCard: "5600");
        elsewhere.DocNum = 61001;
        elsewhere.DocTotal = 800m;
        var here = CreditNote(70002, numAtCard: "5501");
        here.DocNum = 61002;
        here.DocTotal = 300m;

        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 800m))
        {
            SaveReturns = 9001,
            InvoiceTotal = 1000m,
            CustomerCreditNotes = [elsewhere, here],
            OtherInvoices = [named]
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Contains("invoice 5501 is USD 1,000.00, and credit note 61002 has already credited USD 300.00 of it", result.FirstError.Description);
        Assert.Contains("Only USD 700.00 is left to credit", result.FirstError.Description);
        Assert.Empty(sap.Saves);
    }

    // ── The fiscal platform's count ──────────────────────────────────────────────

    /// <summary>
    /// An invoice REVMax filed, as the console's Legacy originals page lists 782280: ZIMRA holds USD 485.10 of
    /// credits against it, USD 185.10 of them REVMax's own with no SAP credit memo behind them. SAP's memos
    /// alone would leave USD 1,062.90; the platform's count leaves USD 877.80, and a draft past that is refused.
    /// </summary>
    [Fact]
    public async Task Credits_REVMax_filed_itself_use_up_the_invoice_though_SAP_holds_no_memo_for_them()
    {
        var fiscalised = CreditNote(70001);
        fiscalised.DocNum = 64255;
        fiscalised.DocTotal = 300m;
        var platform = new FakePlatform
        {
            Answer = new PlatformCreditStanding(
                PlatformCreditStanding.LegacyOrigin, "USD", 1362.90m, 485.10m,
                [new PlatformCredit("64255", 64255, 300m, FiledByRevMax: false), new PlatformCredit("3181-61990", 61990, 185.10m, FiledByRevMax: true)],
                null)
        };
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 889.35m))
        {
            SaveReturns = 9001,
            InvoiceTotal = 1362.90m,
            CustomerCreditNotes = [fiscalised]
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), platform: platform)
            .Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Contains(
            "invoice 5501, filed by REVMax before the fiscal console, is USD 1,362.90, and credit notes 64255, "
            + "3181-61990 (filed by REVMax) have already credited USD 485.10 of it. Only USD 877.80 is left to credit.",
            result.FirstError.Description);
        Assert.Equal(["5501"], platform.Asked);
        Assert.Empty(sap.Saves);

        // Within what the platform leaves, it is added.
        var fits = new RecordingSap(Approved(3111), OverInvoiceDraft(88124, total: 877.80m))
        {
            SaveReturns = 9001,
            DraftAfterSave = ClosedDraft(88124),
            InvoiceTotal = 1362.90m,
            CustomerCreditNotes = [fiscalised]
        };
        var added = await Handler(fits, new RecordingFiscalisation(), new RecordingAuditService(), platform: platform)
            .Handle(Command(3111), CancellationToken.None);
        Assert.False(added.IsError, string.Join("; ", added.Errors.Select(error => error.Description)));
    }

    /// <summary>
    /// Invoice 661791 on 29 December 2026: ZIMRA showed all USD 1,120.35 of it credited, by a REVMax credit note no
    /// document here stands for, while SAP's two memos of 749.69 left 370.66. A draft for that would have been added
    /// in SAP and refused by ZIMRA. The drawer says what the add says.
    /// </summary>
    [Fact]
    public async Task An_invoice_ZIMRA_shows_credited_in_full_takes_no_more_though_SAPs_memos_leave_room()
    {
        var first = CreditNote(70001);
        first.DocNum = 60001;
        first.DocTotal = 400m;
        var second = CreditNote(70002);
        second.DocNum = 60002;
        second.DocTotal = 349.69m;
        var platform = new FakePlatform
        {
            Answer = new PlatformCreditStanding(
                PlatformCreditStanding.LegacyOrigin, "USD", 1120.35m, 1120.35m, [], null, UnlistedCredit: 1120.35m)
        };
        RecordingSap Sap() => new(Approved(3110), OverInvoiceDraft(88123, total: 370.66m))
        {
            SaveReturns = 9001,
            InvoiceTotal = 1120.35m,
            CustomerCreditNotes = [first, second]
        };
        const string standing =
            "invoice 5501, filed by REVMax before the fiscal console, is USD 1,120.35, and ZIMRA already shows USD 1,120.35 "
            + "credited against it. Nothing is left to credit on it.";

        var sap = Sap();
        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), platform: platform)
            .Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.StartsWith($"Not added: this credit note is USD 370.66, but {standing}", result.FirstError.Description);
        Assert.Equal([new CreditStandingInvoiceTotal("USD", 1120.35m)], platform.AskedTotals);
        Assert.Empty(sap.Saves);

        var detail = await Detail(Sap(), platform).Handle(new GetCreditNoteApprovalQuery(3110, Ngoni), CancellationToken.None);

        var room = Assert.IsType<CreditNoteApprovalInvoiceRoomDto>(detail.Value.InvoiceRoom);
        Assert.Equal((1120.35m, 1120.35m, 0m), (room.AlreadyCredited, room.CreditedOnPlatform, room.Left));
        Assert.True(room.Exceeds);
        Assert.Equal(standing, room.Summary);
        Assert.Equal(["other credits at ZIMRA"], room.Credits);
    }

    /// <summary>
    /// SAP's memos come to more than the amount only ZIMRA shows, which may be some of them: they are the count, and a
    /// draft for exactly what they leave is added rather than refused for a sum of the two.
    /// </summary>
    [Fact]
    public async Task A_draft_that_fits_beside_the_larger_of_the_two_counts_is_added()
    {
        var memo = CreditNote(70001);
        memo.DocNum = 60001;
        memo.DocTotal = 749.69m;
        var platform = new FakePlatform
        {
            Answer = new PlatformCreditStanding(
                PlatformCreditStanding.LegacyOrigin, "USD", 1120.35m, 500m, [], null, UnlistedCredit: 500m)
        };
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 370.66m))
        {
            SaveReturns = 9001,
            DraftAfterSave = ClosedDraft(88123),
            InvoiceTotal = 1120.35m,
            CustomerCreditNotes = [memo]
        };

        var added = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), platform: platform)
            .Handle(Command(3110), CancellationToken.None);

        Assert.False(added.IsError, string.Join("; ", added.Errors.Select(error => error.Description)));
        Assert.Single(sap.Saves);
    }

    /// <summary>
    /// A SAP credit memo the platform has not fiscalised yet will be counted once it is, so it is counted now,
    /// beside the platform's figure; one it has fiscalised is in that figure and is not counted twice.
    /// </summary>
    [Fact]
    public async Task A_SAP_credit_note_the_platform_has_not_fiscalised_yet_is_counted_beside_its_figure()
    {
        var filed = CreditNote(70001);
        filed.DocNum = 64117;
        filed.DocTotal = 150.15m;
        var pending = CreditNote(70002);
        pending.DocNum = 64120;
        pending.DocTotal = 100m;
        var platform = new FakePlatform
        {
            Answer = new PlatformCreditStanding(
                PlatformCreditStanding.ConsoleOrigin, "USD", 1027.95m, 150.15m,
                [new PlatformCredit("64117", 64117, 150.15m, FiledByRevMax: false)],
                null)
        };
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 800m))
        {
            SaveReturns = 9001,
            InvoiceTotal = 1027.95m,
            CustomerCreditNotes = [filed, pending]
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), platform: platform)
            .Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Contains("credit notes 64117, 64120 have already credited USD 250.15 of it", result.FirstError.Description);
        Assert.Contains("Only USD 777.80 is left to credit", result.FirstError.Description);
    }

    /// <summary>
    /// A van sale is fiscalised under its own reference before SAP has the invoice, so the platform is asked by
    /// that beside the DocNum, whichever way the draft names its invoice. Asked by the DocNum alone it held
    /// nothing for 849538, filed as VAN009-INV-20261225-EE6C42, and the draft was weighed on SAP's memos only.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_platform_is_asked_for_a_van_sale_by_its_reference_as_well_as_its_DocNum(bool namedInCustomerRef)
    {
        const string reference = "VAN009-INV-20261225-EE6C42";
        var platform = new FakePlatform
        {
            Answer = new PlatformCreditStanding(
                PlatformCreditStanding.ConsoleOrigin, "USD", 300m, 200m,
                [new PlatformCredit("DCN-0f3c", null, 200m, FiledByRevMax: false)],
                null)
        };
        var draft = OverInvoiceDraft(88123, total: 245.60m);
        draft.NumAtCard = namedInCustomerRef ? "5501" : null;
        var sap = new RecordingSap(Approved(3110), draft) { SaveReturns = 9001, InvoiceTotal = 300m, InvoiceSaleReference = reference };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), platform: platform)
            .Handle(Command(3110), CancellationToken.None);

        Assert.Equal(["5501"], platform.Asked);
        Assert.Equal([reference], platform.AskedReferences);
        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Contains("Only USD 100.00 is left to credit", result.FirstError.Description);
        Assert.Empty(sap.Saves);
    }

    /// <summary>
    /// A return taken at the till is filed with ZIMRA as DCN-… and its SAP memo, which carries that number in
    /// Customer Ref. No., follows. It is in the platform's figure already: counted again, the 100.00 left on
    /// the sale would read as nothing and a credit that fits would be refused. The platform lists only the
    /// credits filed on the receipt's own device, so one filed on another is told by its number.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_SAP_memo_of_a_till_credit_is_not_counted_beside_the_platforms_figure(bool listedByThePlatform)
    {
        var memo = CreditNote(70001, numAtCard: "DCN-0f3c");
        memo.DocNum = 64900;
        memo.DocTotal = 200m;
        var platform = new FakePlatform
        {
            Answer = new PlatformCreditStanding(
                PlatformCreditStanding.ConsoleOrigin, "USD", 300m, 200m,
                listedByThePlatform ? [new PlatformCredit("DCN-0f3c", null, 200m, FiledByRevMax: false)] : [],
                null)
        };
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 100m))
        {
            SaveReturns = 9001,
            DraftAfterSave = ClosedDraft(88123),
            InvoiceTotal = 300m,
            InvoiceSaleReference = "KEF-FAC-20261220-AA11",
            CustomerCreditNotes = [memo]
        };

        var added = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), platform: platform)
            .Handle(Command(3110), CancellationToken.None);

        Assert.False(added.IsError, string.Join("; ", added.Errors.Select(error => error.Description)));
        Assert.Single(sap.Saves);
    }

    /// <summary>
    /// The same memo when the platform holds nothing for the invoice, or could not be asked: SAP's memos are
    /// then all there is to weigh, so it counts.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_SAP_memo_of_a_till_credit_counts_when_the_platform_has_no_figure(bool unreachable)
    {
        var memo = CreditNote(70001, numAtCard: "DCN-0f3c");
        memo.DocNum = 64900;
        memo.DocTotal = 200m;
        var platform = new FakePlatform
        {
            Unreachable = unreachable,
            Answer = new PlatformCreditStanding("NotFound", null, 0m, 0m, [], "No receipt.")
        };
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 150m))
        {
            SaveReturns = 9001,
            InvoiceTotal = 300m,
            CustomerCreditNotes = [memo]
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), platform: platform)
            .Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Contains("credit note 64900 has already credited USD 200.00 of it", result.FirstError.Description);
        Assert.Empty(sap.Saves);
    }

    /// <summary>
    /// The platform is a second opinion on SAP's count, and its own preflight still refuses an over-credit
    /// before ZIMRA sees it: when it cannot be asked, SAP's count stands, the add goes ahead on it, and the
    /// drawer says the platform's figure is missing.
    /// </summary>
    [Fact]
    public async Task A_platform_that_cannot_be_asked_leaves_SAPs_count_and_the_drawer_says_so()
    {
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 245.60m))
        {
            SaveReturns = 9001,
            DraftAfterSave = ClosedDraft(88123)
        };

        var added = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService(), platform: new FakePlatform { Unreachable = true })
            .Handle(Command(3110), CancellationToken.None);

        Assert.False(added.IsError, string.Join("; ", added.Errors.Select(error => error.Description)));
        Assert.Single(sap.Saves);

        var drawer = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 245.60m));
        var detail = await Detail(drawer, new FakePlatform { Unreachable = true })
            .Handle(new GetCreditNoteApprovalQuery(3110, Ngoni), CancellationToken.None);

        var room = Assert.IsType<CreditNoteApprovalInvoiceRoomDto>(detail.Value.InvoiceRoom);
        Assert.Null(room.PlatformOrigin);
        Assert.Contains("could not be asked", room.PlatformNote);
        Assert.False(room.Exceeds);
    }

    /// <summary>
    /// ZIMRA weighs a credit note in its receipt's currency. A ZiG invoice is weighed on SAP's foreign totals,
    /// and a USD credit memo against it is not counted: ZIMRA files no credit in another currency against it.
    /// </summary>
    [Fact]
    public async Task A_ZiG_invoice_is_weighed_in_ZiG()
    {
        var earlier = CreditNote(70001);
        earlier.DocNum = 61001;
        earlier.DocCurrency = "ZWG";
        earlier.DocTotal = 20m;
        earlier.DocTotalFc = 500m;
        var inDollars = CreditNote(70002);
        inDollars.DocNum = 61002;
        inDollars.DocTotal = 900m;
        var draft = OverInvoiceDraft(88123, total: 50m);
        draft.DocCurrency = "ZWG";
        draft.DocTotalFc = 1600m;

        var sap = new RecordingSap(Approved(3110), draft)
        {
            SaveReturns = 9001,
            InvoiceTotal = 75m,
            InvoiceTotalFc = 2000m,
            InvoiceCurrency = "ZWG",
            CustomerCreditNotes = [earlier, inDollars]
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.Contains(
            "this credit note is ZWG 1,600.00, but invoice 5501 is ZWG 2,000.00, and credit note 61001 has already "
            + "credited ZWG 500.00 of it. Only ZWG 1,500.00 is left to credit.",
            result.FirstError.Description);
    }

    /// <summary>
    /// The wash bay can bring an over-credit down by counting what came back. The total weighed is the
    /// one the draft reads back with after the new quantities, not the one it was raised with.
    /// </summary>
    [Fact]
    public async Task Lowering_the_quantities_to_fit_the_invoice_lets_the_draft_be_added()
    {
        var sap = new RecordingSap(Approved(3110), BasedCrateDraft(88123, 100m, 50m))
        {
            SaveReturns = 9001,
            InvoiceTotal = 130m,
            DraftAfterQuantityChange = BasedCrateDraft(88123, 80m, 50m),
            DraftAfterSave = ClosedDraft(88123)
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService())
            .Handle(Command(3110, (0, 80m), (1, 50m)), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        Assert.Single(sap.QuantityUpdates);
        Assert.Single(sap.Saves);
    }

    /// <summary>
    /// New quantities that still credit more than the invoice: they are on the draft by then, so the
    /// refusal says so, and nothing is added.
    /// </summary>
    [Fact]
    public async Task New_quantities_that_still_exceed_the_invoice_are_saved_but_not_added()
    {
        var sap = new RecordingSap(Approved(3110), BasedCrateDraft(88123, 100m, 50m))
        {
            SaveReturns = 9001,
            InvoiceTotal = 120m,
            DraftAfterQuantityChange = BasedCrateDraft(88123, 80m, 50m)
        };
        var audit = new RecordingAuditService();

        var result = await Handler(sap, new RecordingFiscalisation(), audit)
            .Handle(Command(3110, (0, 80m), (1, 50m)), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ExceedsInvoice", result.FirstError.Code);
        Assert.StartsWith("The new quantities were saved on draft 88123, but the credit note was not added.", result.FirstError.Description);
        Assert.Contains("USD 130.00", result.FirstError.Description);
        Assert.Single(sap.QuantityUpdates);
        Assert.Empty(sap.Saves);
        Assert.Contains(audit.Entries, entry => !entry.Success && entry.Details!.Contains("not added"));
    }

    /// <summary>Guessing wrong strands a credit note that cannot be fiscalised, so an unread invoice room refuses the add.</summary>
    [Fact]
    public async Task An_add_whose_invoice_room_cannot_be_read_is_refused_rather_than_guessed()
    {
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 245.60m))
        {
            SaveReturns = 9001,
            CustomerCreditNotesReadFails = true
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.InvoiceRoomUnchecked", result.FirstError.Code);
        Assert.Empty(sap.Saves);
    }

    // ── The drawer ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The drawer weighs the draft against its invoice as the add does, so an over-credit is seen while the
    /// request is decided. Request 100117 (USD 889.35, invoice 1,027.95 less 150.15 credited by 64117) was
    /// approved, and refused only when Add was pressed.
    /// </summary>
    [Fact]
    public async Task The_drawer_shows_what_is_left_on_the_invoice_and_that_the_draft_does_not_fit()
    {
        var earlier = CreditNote(70001);
        earlier.DocNum = 64117;
        earlier.DocTotal = 150.15m;
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 889.35m))
        {
            InvoiceTotal = 1027.95m,
            CustomerCreditNotes = [earlier]
        };

        var detail = await Detail(sap).Handle(new GetCreditNoteApprovalQuery(3110, Ngoni), CancellationToken.None);

        Assert.False(detail.IsError, string.Join("; ", detail.Errors.Select(error => error.Description)));
        var room = Assert.IsType<CreditNoteApprovalInvoiceRoomDto>(detail.Value.InvoiceRoom);
        Assert.Equal(5501, room.InvoiceDocNum);
        Assert.Equal(1027.95m, room.InvoiceTotal);
        Assert.Equal(150.15m, room.AlreadyCredited);
        Assert.Equal(877.80m, room.Left);
        Assert.Equal(889.35m, room.DraftTotal);
        Assert.Equal("USD", room.Currency);
        Assert.Equal(["64117"], room.Credits);
        Assert.Null(room.PlatformOrigin);
        Assert.True(room.Exceeds);
        Assert.False(room.NamedOverCopiedLines);
        Assert.Equal(
            "invoice 5501 is USD 1,027.95, and credit note 64117 has already credited USD 150.15 of it. Only USD 877.80 is left to credit.",
            room.Summary);
        Assert.Null(detail.Value.InvoiceRoomMessage);
        Assert.Empty(sap.Saves);
    }

    [Fact]
    public async Task A_drawer_whose_invoice_cannot_be_read_still_opens_and_says_so()
    {
        var sap = new RecordingSap(Approved(3110), OverInvoiceDraft(88123, total: 245.60m)) { CustomerCreditNotesReadFails = true };

        var detail = await Detail(sap).Handle(new GetCreditNoteApprovalQuery(3110, Ngoni), CancellationToken.None);

        Assert.False(detail.IsError, string.Join("; ", detail.Errors.Select(error => error.Description)));
        Assert.Null(detail.Value.InvoiceRoom);
        Assert.Contains("could not be read from SAP", detail.Value.InvoiceRoomMessage);
        Assert.NotEmpty(detail.Value.Lines);
    }

    [Fact]
    public async Task A_drawer_for_a_closed_draft_weighs_nothing()
    {
        var sap = new RecordingSap(Approved(3110), ClosedDraft(88123));

        var detail = await Detail(sap).Handle(new GetCreditNoteApprovalQuery(3110, Ngoni), CancellationToken.None);

        Assert.False(detail.IsError, string.Join("; ", detail.Errors.Select(error => error.Description)));
        Assert.Null(detail.Value.InvoiceRoom);
        Assert.Null(detail.Value.InvoiceRoomMessage);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.GetCreditNotesByCustomerAsync), sap.Calls);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.ExecuteParameterisedSqlQueryWithBudgetAsync), sap.Calls);
    }

    private static GetCreditNoteApprovalHandler Detail(RecordingSap sap, FakePlatform? platform = null) => new(
        sap.AsClient(),
        Lookups(),
        FixedStageScope.EveryStage,
        platform ?? new FakePlatform(),
        Options.Create(new SAPSettings { Enabled = true }),
        NullLogger<GetCreditNoteApprovalHandler>.Instance);

    /// <summary>
    /// The fiscal platform's count of an invoice's credits: none by default, as when this app does not
    /// fiscalise through it.
    /// </summary>
    private sealed class FakePlatform : IPlatformCreditStanding
    {
        public PlatformCreditStanding? Answer { get; init; }
        public bool Unreachable { get; init; }
        public List<string> Asked { get; } = [];
        public List<CreditStandingInvoiceTotal?> AskedTotals { get; } = [];
        public List<string?> AskedReferences { get; } = [];

        public Task<PlatformCreditStanding?> ReadAsync(
            string invoiceNo, CreditStandingInvoiceTotal? sapInvoice, string? saleReference, CancellationToken cancellationToken)
        {
            lock (Asked)
            {
                Asked.Add(invoiceNo);
                AskedTotals.Add(sapInvoice);
                AskedReferences.Add(saleReference);
            }

            return Unreachable
                ? throw new HttpRequestException("The fiscal console is not answering")
                : Task.FromResult(Answer);
        }
    }

    /// <summary>A draft copied from invoice 77001, one copied line and one typed on top, carrying <paramref name="total"/>.</summary>
    private static SAPCreditNote OverInvoiceDraft(int docEntry, decimal total)
    {
        var draft = OpenDraft(docEntry);
        draft.DocTotal = total;
        draft.DocumentLines =
        [
            new SAPCreditNoteLine { LineNum = 0, ItemCode = "CRA001", Quantity = 10, UnitPrice = 1m, BaseType = 13, BaseEntry = 77001, BaseLine = 0 },
            new SAPCreditNoteLine { LineNum = 1, ItemCode = "CRA001", Quantity = 10, UnitPrice = 1m, BaseType = -1 }
        ];
        return draft;
    }

    /// <summary><see cref="CrateDraft"/> with its lines copied from invoice 77001.</summary>
    private static SAPCreditNote BasedCrateDraft(int docEntry, decimal white, decimal black)
    {
        var draft = CrateDraft(docEntry, white, black);
        foreach (var line in draft.DocumentLines!)
        {
            line.BaseType = 13;
            line.BaseEntry = 77001;
            line.BaseLine = line.LineNum;
        }

        return draft;
    }

    // ── Harness ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// The wash bay counts what came back and may find it differs from the draft. The new quantities
    /// are written to the SAP draft, on a token the caller cannot cancel, before it is converted —
    /// SAP keeps the draft approved and the credit note carries them (KEFALOS_TEST_3, 2026-11-09).
    /// </summary>
    [Fact]
    public async Task New_quantities_are_written_to_the_draft_before_it_is_added()
    {
        var sap = new RecordingSap(Approved(3110), CrateDraft(88123, 100m, 50m))
        {
            SaveReturns = 9001,
            DraftAfterQuantityChange = CrateDraft(88123, 80m, 50m),
            DraftAfterSave = ClosedDraft(88123)
        };
        var audit = new RecordingAuditService();

        var result = await Handler(sap, new RecordingFiscalisation(), audit)
            .Handle(Command(3110, (0, 80m), (1, 50m)), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));

        var update = Assert.Single(sap.QuantityUpdates);
        Assert.Equal(88123, update.DraftEntry);
        Assert.False(update.Token.CanBeCanceled, "the quantity change must run on a token the caller cannot cancel");
        var change = Assert.Single(update.Changes);
        Assert.Equal(0, change.LineNum);
        Assert.Equal(80m, change.Quantity);
        Assert.Empty(change.BatchDeltas);

        Assert.True(
            sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.UpdateDraftLineQuantitiesAsync))
                < sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.SaveDraftToDocumentAsync)),
            "the quantities must reach the draft before it is converted");
        Assert.Single(sap.Saves);

        var changed = Assert.Single(result.Value.QuantityChanges);
        Assert.Equal(("CRA001", 100m, 80m), (changed.ItemCode, changed.From, changed.To));
        Assert.Contains("CRA001 100 → 80", result.Value.Message);
        Assert.Contains(audit.Entries, entry => entry.Success && entry.Details!.Contains("CRA001 100 → 80"));
    }

    /// <summary>
    /// The created credit note is recognised by the draft's total, and new quantities change it. The
    /// total compared is the one the draft reads back with after the change.
    /// </summary>
    [Fact]
    public async Task The_credit_note_is_recognised_by_the_total_the_new_quantities_came_to()
    {
        var sap = new RecordingSap(Approved(3110), CrateDraft(88123, 100m, 50m))
        {
            SaveReturns = null,
            DraftAfterQuantityChange = CrateDraft(88123, 80m, 50m),
            DraftAfterSave = ClosedDraft(88123),
            NewestBefore = new SAPCreditNote { DocEntry = 8000, DocTotal = -1m },
            NewestAfter = new SAPCreditNote { DocEntry = 9002, DocTotal = 130m },
            CreditNoteDocEntry = 9002
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService())
            .Handle(Command(3110, (0, 80m)), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.True(result.Value.Resolved);
        Assert.Equal(9002, result.Value.CreditNoteDocEntry);
    }

    [Fact]
    public async Task Quantities_sap_did_not_keep_are_never_added()
    {
        var sap = new RecordingSap(Approved(3110), CrateDraft(88123, 100m, 50m))
        {
            SaveReturns = 9001,
            // SAP answered the change, but the draft reads back as it was.
            DraftAfterQuantityChange = CrateDraft(88123, 100m, 50m)
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService())
            .Handle(Command(3110, (0, 80m)), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("CreditNoteApproval.QuantitiesNotApplied", result.FirstError.Code);
        Assert.Empty(sap.Saves);
    }

    [Fact]
    public async Task A_draft_no_longer_approved_after_the_change_is_not_added()
    {
        var after = CrateDraft(88123, 80m, 50m);
        after.AuthorizationStatus = SapDocumentAuthorizationStatuses.Pending;
        var sap = new RecordingSap(Approved(3110), CrateDraft(88123, 100m, 50m))
        {
            SaveReturns = 9001,
            DraftAfterQuantityChange = after
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService())
            .Handle(Command(3110, (0, 80m)), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("CreditNoteApproval.ApprovalLostAfterQuantityChange", result.FirstError.Code);
        Assert.Empty(sap.Saves);
    }

    [Fact]
    public async Task Sap_refusing_the_quantities_adds_nothing()
    {
        var sap = new RecordingSap(Approved(3110), CrateDraft(88123, 100m, 50m))
        {
            SaveReturns = 9001,
            RefuseQuantitiesWith = "Quantity exceeds the open quantity of the base document"
        };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService())
            .Handle(Command(3110, (0, 120m)), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("CreditNoteApproval.SapRejected", result.FirstError.Code);
        Assert.Contains("open quantity", result.FirstError.Description);
        Assert.Empty(sap.Saves);
    }

    [Fact]
    public async Task A_zero_quantity_is_refused_before_anything_reaches_sap()
    {
        var sap = new RecordingSap(Approved(3110), CrateDraft(88123, 100m, 50m)) { SaveReturns = 9001 };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService())
            .Handle(Command(3110, (0, 0m)), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("CreditNoteApproval.InvalidQuantities", result.FirstError.Code);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.UpdateDraftLineQuantitiesAsync), sap.Calls);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.SaveDraftToDocumentAsync), sap.Calls);
    }

    /// <summary>
    /// SAP records the app's own account as the memo's creator, so the remarks name who raised the
    /// draft. The receipt still files the reason alone: the name is for SAP's readers, not ZIMRA's.
    /// </summary>
    [Fact]
    public async Task Adding_writes_who_raised_the_draft_into_the_credit_notes_remarks()
    {
        var sap = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123) };
        var fiscal = new RecordingFiscalisation();

        var result = await Handler(sap, fiscal, new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.False(result.IsError);
        var update = Assert.Single(sap.CreditNoteUpdates);
        Assert.Equal(9001, update.DocEntry);
        Assert.Equal("Damaged goods | Raised by Jane Moyo (jmoyo)", Assert.Single(update.Fields, field => field.Key == "Comments").Value);
        Assert.Single(update.Fields);

        Assert.Equal("Damaged goods", Assert.Single(fiscal.Calls).Document.Comments);
        Assert.True(
            sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.UpdateCreditNoteFieldsAsync)) > sap.Calls.IndexOf(nameof(ISAPServiceLayerClient.SaveDraftToDocumentAsync)),
            "the remarks are written to the credit note, after the add, never to the draft");
    }

    /// <summary>The name is a courtesy: SAP refusing it, or not knowing the user, never fails the add.</summary>
    [Fact]
    public async Task Remarks_that_cannot_be_written_leave_the_add_standing()
    {
        var refused = new RecordingSap(Approved(3110), OpenDraft(88123)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123), RefuseCreditNoteUpdates = true };
        var refusedResult = await Handler(refused, new RecordingFiscalisation(), new RecordingAuditService()).Handle(Command(3110), CancellationToken.None);

        Assert.False(refusedResult.IsError);
        Assert.Equal(9001, refusedResult.Value.CreditNoteDocEntry);

        // A user SAP cannot name is still named by key, which can be looked up. Another request, so the
        // idempotency store does not replay the first add.
        var unknown = new RecordingSap(Approved(3111), OpenDraft(88123)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123) };
        var lookups = new FakeSapApprovalLookups { Unavailable = true };
        var unknownResult = await Handler(unknown, new RecordingFiscalisation(), new RecordingAuditService(), lookups: lookups)
            .Handle(Command(3111), CancellationToken.None);

        Assert.False(unknownResult.IsError);
        Assert.Equal("Damaged goods | Raised by SAP user 31", Assert.Single(unknown.CreditNoteUpdates).Fields["Comments"]);
    }

    /// <summary>Quantities that match the draft change nothing, so the draft is added untouched.</summary>
    [Fact]
    public async Task Quantities_equal_to_the_drafts_leave_the_draft_alone()
    {
        var sap = new RecordingSap(Approved(3110), CrateDraft(88123, 100m, 50m)) { SaveReturns = 9001, DraftAfterSave = ClosedDraft(88123) };

        var result = await Handler(sap, new RecordingFiscalisation(), new RecordingAuditService())
            .Handle(Command(3110, (0, 100m), (1, 50m)), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Empty(result.Value.QuantityChanges);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.GetDraftAllocationsAsync), sap.Calls);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.UpdateDraftLineQuantitiesAsync), sap.Calls);
        Assert.Single(sap.Saves);
    }

    private AddApprovedCreditNoteHandler Handler(
        RecordingSap sap,
        RecordingFiscalisation fiscal,
        RecordingAuditService audit,
        bool fiscaliseAfterAdd = true,
        IIdempotencyRequestStore? store = null,
        IStockLedger? ledger = null,
        ICreditNoteApprovalStageScope? scope = null,
        FakeAlreadyCreditedIndex? index = null,
        FakeSapApprovalLookups? lookups = null,
        FakePlatform? platform = null) => new(
        _context,
        sap.AsClient(),
        scope ?? FixedStageScope.EveryStage,
        sap.AsProjection(),
        new SapCreditNoteFiscaliser(
            _context,
            sap.AsClient(),
            fiscal.AsService(),
            fiscal.AsSender(),
            Options.Create(new FiscalisationSettings()),
            NullLogger<SapCreditNoteFiscaliser>.Instance),
        ledger ?? Ledger(),
        store ?? Store(),
        index ?? FakeAlreadyCreditedIndex.Empty,
        platform ?? new FakePlatform(),
        lookups ?? Lookups(),
        audit,
        Options.Create(new SAPSettings { Enabled = true }),
        Options.Create(new CreditNoteApprovalSettings { FiscaliseAfterAdd = fiscaliseAfterAdd }),
        NullLogger<AddApprovedCreditNoteHandler>.Instance);

    /// <summary>SAP user 31, who raised every request here unless a test says otherwise.</summary>
    private static FakeSapApprovalLookups Lookups()
    {
        var lookups = new FakeSapApprovalLookups();
        lookups.Users[31] = new SAPUser { InternalKey = 31, UserCode = "jmoyo", UserName = "Jane Moyo" };
        return lookups;
    }

    private StockLedger Ledger()
        => new(_context, Options.Create(new DailyStockSettings()), NullLogger<StockLedger>.Instance);

    /// <summary>Today's complete snapshot for <paramref name="warehouse"/>, holding the given units.</summary>
    private async Task StockOnHand(string warehouse, params (string Item, decimal Units)[] rows)
    {
        var snapshot = new DailyStockSnapshotEntity
        {
            SnapshotDate = StockLedgerDay.Today(new DailyStockSettings().StockFetchTimeCAT),
            WarehouseCode = warehouse,
            Status = StockSnapshotStatus.Complete
        };
        _context.DailyStockSnapshots.Add(snapshot);
        await _context.SaveChangesAsync();

        foreach (var (item, units) in rows)
        {
            _context.DailyStockSnapshotItems.Add(new DailyStockSnapshotItemEntity
            {
                SnapshotId = snapshot.Id,
                ItemCode = item,
                WarehouseCode = warehouse,
                // See SnapshotSqliteContext for why this is set by hand.
                Version = 1
            }.Opened(units));
        }

        await _context.SaveChangesAsync();
    }

    private IIdempotencyRequestStore Store()
        => new IdempotencyRequestStore(new SingleDbContextScopeFactory(_options), Options.Create(new SecuritySettings()));

    private static AddApprovedCreditNoteCommand Command(int code) => new(code, Ngoni, "ngoni", null);

    private static AddApprovedCreditNoteCommand Command(int code, params (int LineNum, decimal Quantity)[] quantities) =>
        new(code, Ngoni, "ngoni", null,
            quantities.Select(line => new CreditNoteLineQuantityDto { LineNum = line.LineNum, Quantity = line.Quantity }).ToList());

    /// <summary>A wash bay crate return: two crate lines at 1.00 each, no VAT, the total their sum.</summary>
    private static SAPCreditNote CrateDraft(int docEntry, decimal white, decimal black)
    {
        var draft = OpenDraft(docEntry);
        draft.DocTotal = white + black;
        draft.VatSum = 0m;
        draft.DocumentLines =
        [
            new SAPCreditNoteLine { LineNum = 0, ItemCode = "CRA001", Quantity = white, UnitPrice = 1m, LineTotal = white, WarehouseCode = "WASHBAY" },
            new SAPCreditNoteLine { LineNum = 1, ItemCode = "CRA002", Quantity = black, UnitPrice = 1m, LineTotal = black, WarehouseCode = "WASHBAY" }
        ];
        return draft;
    }

    private static SAPApprovalRequest Pending(int code) => WithStatus(code, SapApprovalRequestStatuses.Pending);

    private static SAPApprovalRequest Approved(int code) => WithStatus(code, SapApprovalRequestStatuses.Approved);

    private static SAPApprovalRequest Generated(int code, int objectEntry)
    {
        var request = WithStatus(code, SapApprovalRequestStatuses.Generated);
        request.ObjectEntry = objectEntry;
        return request;
    }

    private static SAPApprovalRequest WithStatus(int code, string status) => new()
    {
        Code = code, ObjectType = SapObjectTypes.CreditNote, Status = status, DraftEntry = 88123, CurrentStage = 4, OriginatorID = 31
    };

    private static SAPCreditNote ClosedDraft(int docEntry)
    {
        var draft = OpenDraft(docEntry);
        draft.DocumentStatus = SapDocumentStatuses.Closed;
        draft.AuthorizationStatus = SapDocumentAuthorizationStatuses.Without;
        return draft;
    }

    private static SAPCreditNote OpenDraft(int docEntry) => new()
    {
        DocEntry = docEntry,
        DocNum = docEntry,
        CardCode = "SPA059",
        CardName = "Spar Avondale",
        DocTotal = 245.60m,
        VatSum = 32.03m,
        DocCurrency = "USD",
        DocumentStatus = SapDocumentStatuses.Open,
        Cancelled = SapYesNo.No,
        AuthorizationStatus = SapDocumentAuthorizationStatuses.Approved,
        DocObjectCode = SapDocObjectCodes.CreditNotes
    };

    private static SAPCreditNote CreditNote(int docEntry, List<SAPCreditNoteLine>? lines = null, string? numAtCard = null) => new()
    {
        DocEntry = docEntry,
        DocNum = docEntry,
        CardCode = "SPA059",
        CardName = "Spar Avondale",
        NumAtCard = numAtCard,
        DocTotal = -245.60m,
        VatSum = -32.03m,
        DocCurrency = "USD",
        Comments = "Damaged goods",
        DocumentStatus = SapDocumentStatuses.Open,
        DocumentLines = lines ??
        [
            new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = -4, UnitPrice = 61.40m, LineTotal = -245.60m, BaseType = 13, BaseEntry = 77001 }
        ]
    };

    private sealed class RecordingSap(SAPApprovalRequest current, SAPCreditNote draft)
    {
        private bool _saved;
        private bool _quantitiesChanged;

        /// <summary>The draft's lines with their batches, as the whole-draft read returns them. Defaults to the draft's own lines, unbatched.</summary>
        public SAPDraftAllocations? Allocations { get; init; }

        /// <summary>The draft as SAP reports it once the new quantities are written. Defaults to the draft unchanged.</summary>
        public SAPCreditNote? DraftAfterQuantityChange { get; init; }

        public string? RefuseQuantitiesWith { get; init; }

        public List<(int DraftEntry, IReadOnlyList<SapDraftLineQuantityChange> Changes, CancellationToken Token)> QuantityUpdates { get; } = [];

        public int? SaveReturns { get; init; }
        public int? CreditNoteDocEntry { get; init; }
        public string? RefuseWith { get; init; }
        public Exception? ThrowOnSave { get; init; }

        /// <summary>The draft as SAP reports it once the add has landed — closed, in the real thing.</summary>
        public SAPCreditNote? DraftAfterSave { get; init; }

        /// <summary>The customer's newest credit note, before and after the add.</summary>
        public SAPCreditNote? NewestBefore { get; init; }
        public SAPCreditNote? NewestAfter { get; init; }

        /// <summary>The remarks on invoice 77001, the one the credit note is based on.</summary>
        public string? BaseInvoiceComments { get; init; }

        /// <summary>The lines the added credit note reads back with, when a test needs its own.</summary>
        public List<SAPCreditNoteLine>? Lines { get; init; }

        /// <summary>The added credit note's Customer Ref. No.</summary>
        public string? NumAtCard { get; init; }

        /// <summary>Invoice 77001's total, which a credit note against it may not exceed.</summary>
        public decimal InvoiceTotal { get; init; } = 1000m;

        /// <summary>Invoice 77001's currency, and its total in that currency when it is not the local one.</summary>
        public string InvoiceCurrency { get; init; } = "USD";
        public decimal InvoiceTotalFc { get; init; }

        /// <summary>Invoice 77001's U_Van_saleorder, set when it is a till, van or vending sale.</summary>
        public string? InvoiceSaleReference { get; init; }

        /// <summary>The customer's other invoices, found by DocEntry or by DocNum beside 77001 (DocNum 5501).</summary>
        public List<Invoice> OtherInvoices { get; init; } = [];

        private Invoice BaseInvoice => new()
        {
            DocEntry = 77001, DocNum = 5501, DocDate = "2026-11-09T00:00:00Z", CardCode = "SPA059",
            DocTotal = InvoiceTotal, DocTotalFc = InvoiceTotalFc, DocCurrency = InvoiceCurrency, Comments = BaseInvoiceComments,
            U_Van_saleorder = InvoiceSaleReference
        };

        private IEnumerable<Invoice> AllInvoices => OtherInvoices.Prepend(BaseInvoice);

        /// <summary>The customer's credit notes SAP holds since the invoice, earlier credits against it among them.</summary>
        public List<SAPCreditNote> CustomerCreditNotes { get; init; } = [];
        public bool CustomerCreditNotesReadFails { get; init; }

        /// <summary>What SAP answers the already-credited check with.</summary>
        public List<SAPCreditNote> AlreadyKeyed { get; init; } = [];
        public bool AlreadyKeyedReadFails { get; init; }

        public List<(int DraftEntry, CancellationToken Token)> Saves { get; } = [];

        /// <summary>Every header PATCH of a credit memo, with the fields it set.</summary>
        public List<(int DocEntry, IReadOnlyDictionary<string, string> Fields)> CreditNoteUpdates { get; } = [];

        public bool RefuseCreditNoteUpdates { get; init; }
        public List<SAPCreditNote> Projected { get; } = [];

        /// <summary>Every SAP call, in the order it was made.</summary>
        public List<string> Calls { get; } = [];

        public ISAPServiceLayerClient AsClient() => StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            lock (Calls)
            {
                Calls.Add(method.Name);
            }

            return Answer(method, args);
        });

        /// <summary>
        /// The customer's newest credit note past <paramref name="after"/>, whole, as the client's
        /// filtered read returns it.
        /// </summary>
        private SAPCreditNote? NewestPast(int after)
        {
            var newest = _saved ? NewestAfter : NewestBefore;
            if (newest is null || newest.DocEntry <= after)
            {
                return null;
            }

            var whole = CreditNote(newest.DocEntry, Lines, NumAtCard);
            whole.DocTotal = newest.DocTotal;
            return whole;
        }

        private object? Answer(System.Reflection.MethodInfo method, object?[]? args) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetApprovalRequestAsync)
                => Task.FromResult<SAPApprovalRequest?>(current),
            nameof(ISAPServiceLayerClient.GetCreditNoteDraftAsync)
                => Task.FromResult(_saved
                    ? DraftAfterSave ?? CurrentDraft
                    : CurrentDraft),
            nameof(ISAPServiceLayerClient.GetDraftAllocationsAsync)
                => Task.FromResult(Allocations ?? new SAPDraftAllocations
                {
                    DocEntry = draft.DocEntry,
                    DocumentLines = (draft.DocumentLines ?? [])
                        .Select(line => new SAPDraftAllocationLine { LineNum = line.LineNum, ItemCode = line.ItemCode, Quantity = line.Quantity })
                        .ToList()
                }),
            nameof(ISAPServiceLayerClient.UpdateDraftLineQuantitiesAsync) => UpdateQuantities(args!),
            nameof(ISAPServiceLayerClient.GetNewestCreditNoteDocEntryAsync)
                => Task.FromResult(_saved ? NewestAfter?.DocEntry : NewestBefore?.DocEntry),
            nameof(ISAPServiceLayerClient.GetNewestCreditNoteForCustomerAsync)
                => Task.FromResult(NewestPast((int)args![1]!)),
            nameof(ISAPServiceLayerClient.SaveDraftToDocumentAsync) => Save(args!),
            nameof(ISAPServiceLayerClient.UpdateCreditNoteFieldsAsync) => UpdateCreditNote(args!),
            nameof(ISAPServiceLayerClient.GetCreditNotesByCustomerTotalsAsync)
                => AlreadyKeyedReadFails
                    ? throw new HttpRequestException("SAP is not answering")
                    : Task.FromResult(AlreadyKeyed.ToList()),
            nameof(ISAPServiceLayerClient.GetCreditNoteByDocEntryAsync)
                => Task.FromResult<SAPCreditNote?>((int)args![0]! == (CreditNoteDocEntry ?? SaveReturns) ? CreditNote((int)args[0]!, Lines, NumAtCard) : null),
            // The invoice the credit note's lines are based on. Its receipt is filed under the DocNum,
            // which is a different number from the BaseEntry the credit note carries.
            nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync)
                => Task.FromResult(AllInvoices.FirstOrDefault(invoice => invoice.DocEntry == (int)args![0]!)),
            // The invoices found by the number a memo names in Customer Ref. No.
            nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDocNumAsync)
                => Task.FromResult(AllInvoices.Where(invoice => invoice.DocNum == (int)args![0]!).ToList()),
            // Which of them may be against the invoice, and those read whole: how the invoice room reads them.
            nameof(ISAPServiceLayerClient.ExecuteParameterisedSqlQueryWithBudgetAsync)
                when (string)args![0]! == CreditNoteInvoiceRoom.CandidateQueryCode
                => CustomerCreditNotesReadFails
                    ? throw new HttpRequestException("SAP is not answering")
                    : Task.FromResult(CreditNoteCandidateQueryModel.Rows(CustomerCreditNotes, (IReadOnlyDictionary<string, string>)args[3]!, customerAndDates: false)),
            nameof(ISAPServiceLayerClient.GetCreditNotesByDocEntriesAsync)
                => CustomerCreditNotesReadFails
                    ? throw new HttpRequestException("SAP is not answering")
                    : Task.FromResult(CustomerCreditNotes.Where(note => ((IEnumerable<int>)args![0]!).Contains(note.DocEntry)).ToList()),
            // All of them, which the invoice room falls back to when SAP will not answer the query.
            nameof(ISAPServiceLayerClient.GetCreditNotesByCustomerAsync)
                => CustomerCreditNotesReadFails
                    ? throw new HttpRequestException("SAP is not answering")
                    : Task.FromResult(CustomerCreditNotes.ToList()),
            _ => throw new InvalidOperationException($"{method.Name} was not expected.")
        };

        public ICreditNoteProjectionSyncService AsProjection() => StubProxy.For<ICreditNoteProjectionSyncService>((method, args) =>
        {
            if (method.Name != nameof(ICreditNoteProjectionSyncService.UpsertAsync))
            {
                throw new InvalidOperationException($"{method.Name} was not expected.");
            }

            Projected.AddRange((IReadOnlyCollection<SAPCreditNote>)args![0]!);
            return Task.CompletedTask;
        });

        private SAPCreditNote? CurrentDraft => _quantitiesChanged ? DraftAfterQuantityChange ?? draft : draft;

        private Task UpdateQuantities(object?[] args)
        {
            if (RefuseQuantitiesWith is not null)
            {
                throw new SapRequestRejectedException("change quantities", HttpStatusCode.BadRequest, RefuseQuantitiesWith);
            }

            QuantityUpdates.Add(((int)args[0]!, (IReadOnlyList<SapDraftLineQuantityChange>)args[1]!, (CancellationToken)args[2]!));
            _quantitiesChanged = true;
            return Task.CompletedTask;
        }

        private Task UpdateCreditNote(object?[] args)
        {
            if (RefuseCreditNoteUpdates)
            {
                throw new HttpRequestException("SAP refused the remarks");
            }

            CreditNoteUpdates.Add(((int)args[0]!, (IReadOnlyDictionary<string, string>)args[1]!));
            return Task.CompletedTask;
        }

        private Task<int?> Save(object?[] args)
        {
            _saved = true;
            if (RefuseWith is not null)
            {
                throw new SapRequestRejectedException("save draft", HttpStatusCode.BadRequest, RefuseWith);
            }

            if (ThrowOnSave is not null)
            {
                throw ThrowOnSave;
            }

            Saves.Add(((int)args[0]!, (CancellationToken)args[1]!));
            return Task.FromResult(SaveReturns);
        }
    }

    private sealed class RecordingFiscalisation
    {
        public FiscalizationResult Result { get; init; } = new() { Success = true, Message = "ok" };
        public List<(InvoiceDto Document, string OriginalInvoiceNumber)> Calls { get; } = [];
        public List<FiscalReceiptOperator?> RaisedBy { get; } = [];
        public List<SyncFiscalTransactionCommand> Recorded { get; } = [];

        public IFiscalizationService AsService() => StubProxy.For<IFiscalizationService>((method, args) =>
        {
            if (method.Name != nameof(IFiscalizationService.FiscalizeCreditNoteAsync))
            {
                throw new InvalidOperationException($"{method.Name} was not expected.");
            }

            Calls.Add(((InvoiceDto)args![0]!, (string)args[1]!));
            RaisedBy.Add((FiscalReceiptOperator?)args[3]);
            return Task.FromResult(Result);
        });

        public ISender AsSender() => StubProxy.For<ISender>((method, args) =>
        {
            if (method.Name != nameof(ISender.Send) || args?[0] is not SyncFiscalTransactionCommand command)
            {
                throw new InvalidOperationException($"{method.Name} was not expected.");
            }

            Recorded.Add(command);
            return Task.FromResult<ErrorOr<FiscalTransactionLogItemDto>>(new FiscalTransactionLogItemDto());
        });
    }
}
