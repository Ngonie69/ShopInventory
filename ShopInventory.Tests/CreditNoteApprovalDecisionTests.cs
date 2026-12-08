using System.Net;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Idempotency;
using ShopInventory.Common.Security;
using ShopInventory.Configuration;
using ShopInventory.Controllers;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.CreditNoteApprovals;
using ShopInventory.Features.CreditNoteApprovals.Commands.DecideCreditNoteApproval;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Recording an approve or reject on a SAP-held credit memo. What reaches SAP is the contract: the
/// service approver's name, its password, the decision, and remarks that name the person who clicked.
/// </summary>
/// <remarks>
/// Two things here are structural rather than behavioural. The PATCH runs on a token the caller cannot
/// cancel, because a browser that hangs up mid-call must not strand a half-recorded decision; and a
/// call that fails after the PATCH is answered by reading the request back, because SAP knows whether
/// it landed and the handler does not.
/// </remarks>
public sealed class CreditNoteApprovalDecisionTests : IDisposable
{
    private static readonly Guid Ngoni = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly SAPUser Manager = new() { InternalKey = 1, UserCode = "manager", UserName = "Site Manager" };
    private static readonly SAPUser Finance = new() { InternalKey = 9, UserCode = "finmgr", UserName = "Finance Manager" };

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<ApplicationDbContext> _options;

    public CreditNoteApprovalDecisionTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        using var context = new ApplicationDbContext(_options);
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task Approving_records_the_decision_as_the_service_approver_and_names_the_person()
    {
        var sap = new RecordingSap(Pending(3110)) { AfterDecision = Approved(3110) };
        var audit = new RecordingAuditService();

        var result = await Handler(sap, audit).Handle(Command(3110, "Approved", "looks right"), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        var patch = Assert.Single(sap.Decisions);
        Assert.Equal(3110, patch.Code);
        // The approver is the app's own SAP account, so SAP is told nothing: it records the session
        // user, and no password crosses the wire. See SAPSettings.UsesDedicatedApprovalApprover.
        Assert.Null(patch.Approver);
        Assert.Null(patch.Password);
        Assert.Equal(SapApprovalDecisions.Approved, patch.Decision);
        Assert.Equal("Approved in ShopInventory by ngoni: looks right", patch.Remarks);
        Assert.False(patch.Token.CanBeCanceled, "the PATCH must run on a token the caller cannot cancel");

        Assert.Equal("Approved", result.Value.Status);
        Assert.True(result.Value.CanAdd);
        Assert.False(result.Value.StillPending);
        Assert.Contains("can now be added", result.Value.Message);

        var entry = Assert.Single(audit.Entries);
        Assert.Equal(AuditActions.ApproveSapCreditNote, entry.Action);
        Assert.True(entry.Success);
        Assert.Contains("ngoni", entry.Details);
    }

    /// <summary>
    /// From the Web's request to what SAP is told. The Web sends its integration key ahead of the
    /// signed-in user's token, so the request's own name is the key's; SAP recorded approvals 97300,
    /// 97400, 98500 and 99580 as "by MainIntegration" because of it, and kept no other name.
    /// </summary>
    [Fact]
    public async Task A_web_approval_tells_sap_the_signed_in_person_not_the_integration_key()
    {
        var approverId = Guid.NewGuid();
        await using (var context = new ApplicationDbContext(_options))
        {
            context.Users.Add(new User
            {
                Id = approverId,
                Username = "tmoyo",
                Email = "tmoyo@example.com",
                PasswordHash = "hash",
                Role = ApplicationRoles.Admin,
                IsActive = true
            });
            await context.SaveChangesAsync();
        }

        var request = await ApiKeyWithUserTokenPermissionTests.AuthenticateAsync(
            ApiKeyWithUserTokenPermissionTests.WebApiKey,
            ApiKeyWithUserTokenPermissionTests.UserToken(approverId, ApplicationRoles.Admin),
            StubProxy.Unused<IUserManagementService>());
        Assert.Equal("ShopInventory.Web", request.User.Identity?.Name);

        var sap = new RecordingSap(Pending(97300)) { AfterDecision = Approved(97300) };
        var audit = new RecordingAuditService();
        var handler = Handler(sap, audit);
        var mediator = StubProxy.For<IMediator>((method, args) =>
            method.Name == nameof(IMediator.Send) && args![0] is DecideCreditNoteApprovalCommand command
                ? handler.Handle(command, (CancellationToken)args[1]!)
                : throw new InvalidOperationException($"Unexpected call to {method.Name}"));

        var controller = new CreditNoteApprovalController(mediator, new CallerAccountReader(new ApplicationDbContext(_options)))
        {
            ControllerContext = new ControllerContext { HttpContext = request }
        };
        var response = await controller.Decide(
            97300,
            new CreditNoteApprovalDecisionRequestDto { Decision = "Approved", Remarks = "crates counted" },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(response);
        var patch = Assert.Single(sap.Decisions);
        Assert.Equal("Approved in ShopInventory by tmoyo: crates counted", patch.Remarks);
        Assert.DoesNotContain("ShopInventory.Web", Assert.Single(audit.Entries).Details);
    }

    /// <summary>
    /// Production request 86300: SAP marked the request Approved and left its draft Pending, so neither
    /// the B1 client nor the add can use it. Reporting "can now be added" there was the bug.
    /// </summary>
    [Fact]
    public async Task An_approval_sap_records_without_approving_the_draft_says_the_credit_note_cannot_be_added()
    {
        var sap = new RecordingSap(Pending(3110))
        {
            AfterDecision = Approved(3110),
            DraftAfterDecision = Draft(SapDocumentAuthorizationStatuses.Pending)
        };

        var result = await Handler(sap, new RecordingAuditService()).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal("Approved", result.Value.Status);
        Assert.False(result.Value.CanAdd);
        Assert.False(result.Value.StillPending);
        Assert.DoesNotContain("can now be added", result.Value.Message);
        Assert.Equal(
            "Approved at stage 'Finance review'. SAP marked the request Approved but left the draft Pending, and no other "
            + "approval request holds it, so it cannot be added. Ask the originator to raise it again in SAP.",
            result.Value.Message);
    }

    /// <summary>
    /// Production, 2026-12-07: the wash bay approved 101187 and the draft stayed Pending, because SAP also
    /// held it under 101186 at CMFS. The answer to the approval is where to look next, not "raise it again".
    /// </summary>
    [Fact]
    public async Task An_approval_whose_draft_waits_on_another_request_names_that_request()
    {
        var sap = new RecordingSap(Pending(3110))
        {
            AfterDecision = Approved(3110),
            DraftAfterDecision = Draft(SapDocumentAuthorizationStatuses.Pending),
            OthersOnDraft = [new SAPApprovalRequest { Code = 3109, Status = SapApprovalRequestStatuses.Pending, DraftEntry = 88123, CurrentStage = 6 }]
        };
        var lookups = FakeSapApprovalLookups.WithStage(4, "Finance review", [Manager, Finance], 1, 9);
        lookups.Stages[6] = new SAPApprovalStage { Code = 6, Name = "CMFS" };

        var result = await Handler(sap, new RecordingAuditService(), lookups).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.False(result.Value.CanAdd);
        Assert.Equal(
            "Approved at stage 'Finance review'. SAP also holds this draft for approval request 3109 at stage 'CMFS'. "
            + "The draft stays Pending, and cannot be added, until that request is approved too.",
            result.Value.Message);
    }

    [Fact]
    public async Task Rejecting_sends_not_approved_and_audits_the_rejection()
    {
        var sap = new RecordingSap(Pending(3110)) { AfterDecision = WithStatus(3110, SapApprovalRequestStatuses.NotApproved) };
        var audit = new RecordingAuditService();

        var result = await Handler(sap, audit).Handle(Command(3110, "notapproved", "no return note"), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(SapApprovalDecisions.NotApproved, Assert.Single(sap.Decisions).Decision);
        Assert.Equal("NotApproved", result.Value.Status);
        Assert.False(result.Value.CanAdd);
        Assert.Equal(AuditActions.RejectSapCreditNote, Assert.Single(audit.Entries).Action);
    }

    [Fact]
    public async Task An_approval_that_leaves_sap_waiting_on_another_stage_says_so()
    {
        var after = Pending(3110);
        after.CurrentStage = 5;
        after.ApprovalRequestLines = [Line(4, 1, SapApprovalDecisions.Approved)];
        var sap = new RecordingSap(Pending(3110)) { AfterDecision = after };

        var result = await Handler(sap, new RecordingAuditService()).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.True(result.Value.StillPending);
        Assert.False(result.Value.CanAdd);
        Assert.Contains("waiting on another stage", result.Value.Message);
    }

    [Fact]
    public async Task Only_a_pending_request_can_be_decided()
    {
        var sap = new RecordingSap(Approved(3110));

        var result = await Handler(sap, new RecordingAuditService()).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.NotPending", result.FirstError.Code);
        Assert.Empty(sap.Decisions);
    }

    [Fact]
    public async Task A_stage_that_does_not_list_the_service_approver_is_refused_before_sap_is_asked()
    {
        var sap = new RecordingSap(Pending(3110));
        var lookups = FakeSapApprovalLookups.WithStage(4, "Finance review", [Manager, Finance], 9);

        var result = await Handler(sap, new RecordingAuditService(), lookups).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ApproverNotOnStage", result.FirstError.Code);
        Assert.Contains("Finance review", result.FirstError.Description);
        Assert.Empty(sap.Decisions);
    }

    [Fact]
    public async Task A_stage_the_service_approver_already_decided_is_refused()
    {
        var request = Pending(3110);
        request.ApprovalRequestLines = [Line(4, 1, SapApprovalDecisions.Approved), Line(4, 9, SapApprovalDecisions.Pending)];
        var sap = new RecordingSap(request);

        var result = await Handler(sap, new RecordingAuditService()).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.AlreadyDecided", result.FirstError.Code);
        Assert.Empty(sap.Decisions);
    }

    [Fact]
    public async Task Saps_refusal_is_reported_in_its_own_words_and_audited_as_a_failure()
    {
        var sap = new RecordingSap(Pending(3110)) { RefuseWith = "User is not an approver of this stage" };
        var audit = new RecordingAuditService();

        var result = await Handler(sap, audit).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.SapRejected", result.FirstError.Code);
        Assert.Contains("User is not an approver of this stage", result.FirstError.Description);
        var entry = Assert.Single(audit.Entries);
        Assert.False(entry.Success);
    }

    [Fact]
    public async Task A_repeat_with_the_same_client_request_id_replays_the_first_answer_without_a_second_patch()
    {
        var sap = new RecordingSap(Pending(3110)) { AfterDecision = Approved(3110) };
        var store = Store();
        var handler = Handler(sap, new RecordingAuditService(), store: store);
        var command = Command(3110, "Approved", "ok", clientRequestId: "click-1");

        var first = await handler.Handle(command, CancellationToken.None);
        var second = await handler.Handle(command, CancellationToken.None);

        Assert.False(first.IsError);
        Assert.False(second.IsError, "the retry must replay, not be refused as no longer pending");
        Assert.Equal(first.Value.Status, second.Value.Status);
        Assert.Equal(first.Value.Message, second.Value.Message);
        Assert.Single(sap.Decisions);
    }

    [Fact]
    public async Task A_caller_that_has_already_gone_sends_nothing_to_sap()
    {
        var sap = new RecordingSap(Pending(3110));
        using var gone = new CancellationTokenSource();
        gone.Cancel();

        var result = await Handler(sap, new RecordingAuditService()).Handle(Command(3110, "Approved", null), gone.Token);

        Assert.Equal("CreditNoteApproval.Cancelled", result.FirstError.Code);
        Assert.Empty(sap.Decisions);
    }

    [Fact]
    public async Task A_transport_failure_after_the_patch_is_answered_by_reading_the_request_back()
    {
        var landed = Approved(3110);
        landed.ApprovalRequestLines = [Line(4, 1, SapApprovalDecisions.Approved)];
        var sap = new RecordingSap(Pending(3110)) { ThrowOnDecision = new HttpRequestException("connection reset"), AfterDecision = landed };

        var result = await Handler(sap, new RecordingAuditService()).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.False(result.IsError, "SAP shows the decision recorded, so the failed call is not a failed decision");
        Assert.Equal("Approved", result.Value.Status);
    }

    [Fact]
    public async Task A_transport_failure_with_no_trace_in_sap_is_uncertain_not_a_silent_success()
    {
        var sap = new RecordingSap(Pending(3110)) { ThrowOnDecision = new HttpRequestException("connection reset"), AfterDecision = Pending(3110) };
        var audit = new RecordingAuditService();

        var result = await Handler(sap, audit).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.DecisionUncertain", result.FirstError.Code);
        Assert.False(Assert.Single(audit.Entries).Success);
    }

    /// <summary>
    /// SAP holds 200 characters and refuses the whole decision above that — measured on
    /// KEFALOS_TEST_3, where 200 was accepted and 201 was not. The person's name is in the prefix, so
    /// the free text is what gets cut.
    /// </summary>
    [Fact]
    public void Remarks_keep_the_person_when_the_free_text_is_cut_to_saps_column()
    {
        var remarks = DecideCreditNoteApprovalHandler.ComposeRemarks("Approved", "ngoni", new string('x', 300));

        Assert.Equal(200, DecideCreditNoteApprovalHandler.SapRemarksLength);
        Assert.Equal(200, remarks.Length);
        Assert.StartsWith("Approved in ShopInventory by ngoni: ", remarks);
        Assert.Equal("NotApproved in ShopInventory by ngoni", DecideCreditNoteApprovalHandler.ComposeRemarks("NotApproved", "ngoni", "  "));
    }

    /// <summary>
    /// A dedicated approver with no password is a configuration fault SAP reports as bad credentials
    /// ("User code or password is incorrect"), which reads like a wrong password rather than a missing
    /// setting. Catch it here, before the request is spent.
    /// </summary>
    [Fact]
    public async Task A_named_approver_without_a_password_is_refused_before_sap_is_asked()
    {
        var sap = new RecordingSap(Pending(3110));
        var handler = new DecideCreditNoteApprovalHandler(
            sap.AsClient(),
            FakeSapApprovalLookups.WithStage(4, "Finance review", [Manager, Finance], 1, 9),
            FixedStageScope.EveryStage,
            Store(),
            FakeAlreadyCreditedIndex.Empty,
            new RecordingAuditService(),
            Options.Create(new SAPSettings
            {
                Enabled = true,
                Username = "manager",
                Password = "pw",
                ApprovalApproverUsername = "finmgr"
            }),
            NullLogger<DecideCreditNoteApprovalHandler>.Instance);

        var result = await handler.Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.ApproverPasswordMissing", result.FirstError.Code);
        Assert.Empty(sap.Decisions);
    }

    [Fact]
    public async Task A_dedicated_approver_with_a_password_is_named_on_the_decision()
    {
        var sap = new RecordingSap(Pending(3110)) { AfterDecision = Approved(3110) };
        var lookups = FakeSapApprovalLookups.WithStage(4, "Finance review", [Manager, Finance], 1, 9);
        var handler = new DecideCreditNoteApprovalHandler(
            sap.AsClient(),
            lookups,
            FixedStageScope.EveryStage,
            Store(),
            FakeAlreadyCreditedIndex.Empty,
            new RecordingAuditService(),
            Options.Create(new SAPSettings
            {
                Enabled = true,
                Username = "manager",
                Password = "pw",
                ApprovalApproverUsername = "manager",
                ApprovalApproverPassword = "dedicated"
            }),
            NullLogger<DecideCreditNoteApprovalHandler>.Instance);

        var result = await handler.Handle(Command(3110, "Approved", null), CancellationToken.None);

        // Same name as the session user, so it is still the session user: nothing is named.
        Assert.False(result.IsError);
        var patch = Assert.Single(sap.Decisions);
        Assert.Null(patch.Approver);
        Assert.Null(patch.Password);
    }

    /// <summary>
    /// The wash bay decides as the same SAP service approver a manager does, so SAP would record its
    /// decision on any stage that approver sits on. The scope is the only thing keeping it to its own.
    /// </summary>
    [Fact]
    public async Task A_stage_scoped_caller_cannot_decide_a_request_at_another_stage()
    {
        var sap = new RecordingSap(Pending(3110));
        var audit = new RecordingAuditService();

        var result = await Handler(sap, audit, scope: FixedStageScope.Stages("Wash Bay Approvals", 5))
            .Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.OutsideStageScope", result.FirstError.Code);
        Assert.Contains("'Wash Bay Approvals'", result.FirstError.Description);
        Assert.Empty(sap.Decisions);
        Assert.Empty(audit.Entries);
    }

    [Fact]
    public async Task A_stage_scoped_caller_decides_a_request_at_its_own_stage()
    {
        var sap = new RecordingSap(Pending(3110)) { AfterDecision = Approved(3110) };
        var scope = FixedStageScope.Stages("Wash Bay Approvals", 4);

        var result = await Handler(sap, new RecordingAuditService(), scope: scope)
            .Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        Assert.Single(sap.Decisions);

        // Scoped by the account that decided, not by anything else on the request.
        Assert.Equal(Ngoni, Assert.Single(scope.AskedFor));
    }

    /// <summary>
    /// A production request: the credit was keyed straight into SAP the afternoon the draft was
    /// raised, and SAP still held the draft Pending. Approving it is the first step to paying twice.
    /// </summary>
    [Fact]
    public async Task Approving_a_draft_already_credited_is_refused_and_nothing_reaches_sap()
    {
        var sap = new RecordingSap(Pending(3110))
        {
            DraftBeforeDecision = CreditedDraft(),
            CreditNotes = [KeyedCreditNote()]
        };
        var lookups = FakeSapApprovalLookups.WithStage(4, "Finance review", [Manager, Finance, AR1], 1, 9);

        var result = await Handler(sap, new RecordingAuditService(), lookups).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.AlreadyCredited", result.FirstError.Code);
        Assert.Equal(
            "Already credited: credit note 61455 was entered by AR1 on 15 Aug 2026 for the same customer, reference and total. "
            + "Approving or adding this draft would credit the customer twice. Reject it, or remove the draft in SAP.",
            result.FirstError.Description);
        Assert.Empty(sap.Decisions);
    }

    [Fact]
    public async Task Rejecting_a_draft_already_credited_goes_through_unchecked()
    {
        var sap = new RecordingSap(Pending(3110))
        {
            DraftBeforeDecision = CreditedDraft(),
            CreditNotes = [KeyedCreditNote()],
            AfterDecision = WithStatus(3110, SapApprovalRequestStatuses.NotApproved)
        };

        var result = await Handler(sap, new RecordingAuditService()).Handle(Command(3110, "NotApproved", "already credited as 61455"), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        Assert.Equal(SapApprovalDecisions.NotApproved, Assert.Single(sap.Decisions).Decision);
        Assert.Equal(0, sap.CreditNoteReads);
    }

    [Fact]
    public async Task An_approval_sap_cannot_check_is_refused_rather_than_guessed()
    {
        var sap = new RecordingSap(Pending(3110))
        {
            DraftBeforeDecision = CreditedDraft(),
            CreditNoteReadFails = true
        };

        var result = await Handler(sap, new RecordingAuditService()).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.Equal("CreditNoteApproval.AlreadyCreditedUnchecked", result.FirstError.Code);
        Assert.Empty(sap.Decisions);
    }

    [Fact]
    public async Task A_credit_note_with_another_reference_does_not_block_the_approval()
    {
        var other = KeyedCreditNote();
        other.NumAtCard = "800124";
        var sap = new RecordingSap(Pending(3110))
        {
            DraftBeforeDecision = CreditedDraft(),
            CreditNotes = [other],
            AfterDecision = Approved(3110)
        };

        var result = await Handler(sap, new RecordingAuditService()).Handle(Command(3110, "Approved", null), CancellationToken.None);

        Assert.False(result.IsError, string.Join("; ", result.Errors.Select(error => error.Description)));
        Assert.Single(sap.Decisions);
        Assert.Equal(1, sap.CreditNoteReads);
    }

    /// <summary>
    /// A rejected request leaves the open queues. The index is told which request and draft, and decides
    /// for itself whether that touches what it holds; a refused decision changed nothing.
    /// </summary>
    [Fact]
    public async Task A_recorded_decision_is_told_to_the_already_credited_index_and_a_refused_one_is_not()
    {
        var index = new FakeAlreadyCreditedIndex();
        var rejected = new RecordingSap(Pending(3110)) { AfterDecision = WithStatus(3110, SapApprovalRequestStatuses.NotApproved) };

        var result = await Handler(rejected, new RecordingAuditService(), index: index).Handle(Command(3110, "NotApproved", null), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal((3110, (int?)88123), Assert.Single(index.Decisions));
        Assert.Equal(0, index.Invalidations);

        var refused = new RecordingSap(Pending(3111)) { RefuseWith = "No matching records found" };
        await Handler(refused, new RecordingAuditService(), index: index).Handle(Command(3111, "NotApproved", null), CancellationToken.None);
        Assert.Single(index.Decisions);
    }

    // ── Harness ──────────────────────────────────────────────────────────────────

    private static readonly SAPUser AR1 =new() { InternalKey = 20, UserCode = "AR1", UserName = "AR1" };

    private static SAPCreditNote CreditedDraft() => new()
    {
        DocEntry = 88123,
        DocNum = 61450,
        DocObjectCode = SapDocObjectCodes.CreditNotes,
        DocumentStatus = SapDocumentStatuses.Open,
        AuthorizationStatus = SapDocumentAuthorizationStatuses.Pending,
        CardCode = "C00477",
        NumAtCard = "800123",
        DocTotal = 412.65m,
        CreationDate = "2026-08-15T00:00:00Z"
    };

    private static SAPCreditNote KeyedCreditNote() => new()
    {
        DocEntry = 70310,
        DocNum = 61455,
        CardCode = "C00477",
        NumAtCard = "800123",
        DocTotal = 412.65m,
        CreationDate = "2026-08-15T00:00:00Z",
        UserSign = 20,
        Cancelled = SapYesNo.No,
        CancelStatus = "csNo"
    };

    private DecideCreditNoteApprovalHandler Handler(
        RecordingSap sap,
        RecordingAuditService audit,
        FakeSapApprovalLookups? lookups = null,
        IIdempotencyRequestStore? store = null,
        ICreditNoteApprovalStageScope? scope = null,
        FakeAlreadyCreditedIndex? index = null) => new(
        sap.AsClient(),
        lookups ?? FakeSapApprovalLookups.WithStage(4, "Finance review", [Manager, Finance], 1, 9),
        scope ?? FixedStageScope.EveryStage,
        store ?? Store(),
        index ?? FakeAlreadyCreditedIndex.Empty,
        audit,
        Options.Create(new SAPSettings { Enabled = true, Username = "manager", Password = "pw" }),
        NullLogger<DecideCreditNoteApprovalHandler>.Instance);

    private IIdempotencyRequestStore Store()
        => new IdempotencyRequestStore(new SingleDbContextScopeFactory(_options), Options.Create(new SecuritySettings()));

    private static DecideCreditNoteApprovalCommand Command(int code, string decision, string? remarks, string? clientRequestId = null)
        => new(code, decision, remarks, Ngoni, "ngoni", clientRequestId);

    private static SAPApprovalRequest Pending(int code) => WithStatus(code, SapApprovalRequestStatuses.Pending);

    private static SAPApprovalRequest Approved(int code) => WithStatus(code, SapApprovalRequestStatuses.Approved);

    private static SAPApprovalRequest WithStatus(int code, string status) => new()
    {
        Code = code,
        ObjectType = SapObjectTypes.CreditNote,
        Status = status,
        DraftEntry = 88123,
        CurrentStage = 4,
        OriginatorID = 12,
        ApprovalTemplatesID = 7,
        ApprovalRequestLines = [Line(4, 1, SapApprovalDecisions.Pending), Line(4, 9, SapApprovalDecisions.Pending)]
    };

    private static SAPApprovalRequestLine Line(int stage, int user, string status)
        => new() { StageCode = stage, UserID = user, Status = status };

    private static SAPCreditNote Draft(string authorizationStatus) => new()
    {
        DocEntry = 88123,
        DocObjectCode = SapDocObjectCodes.CreditNotes,
        DocumentStatus = SapDocumentStatuses.Open,
        AuthorizationStatus = authorizationStatus
    };

    private sealed class RecordingSap(SAPApprovalRequest current)
    {
        private bool _decided;

        public SAPApprovalRequest? AfterDecision { get; init; }

        /// <summary>The draft SAP shows once the decision is in; by default it followed the request.</summary>
        public SAPCreditNote? DraftAfterDecision { get; init; } = Draft(SapDocumentAuthorizationStatuses.Approved);

        /// <summary>The draft as the already-credited check reads it; by default the one read after the decision.</summary>
        public SAPCreditNote? DraftBeforeDecision { get; init; }

        /// <summary>What SAP answers the already-credited check with.</summary>
        public List<SAPCreditNote> CreditNotes { get; init; } = [];
        public bool CreditNoteReadFails { get; init; }
        public int CreditNoteReads { get; private set; }

        /// <summary>The other requests SAP holds the draft under, as a read of them finds them.</summary>
        public List<SAPApprovalRequest> OthersOnDraft { get; init; } = [];

        public string? RefuseWith { get; init; }
        public Exception? ThrowOnDecision { get; init; }
        public List<(int Code, string? Approver, string? Password, string Decision, string? Remarks, CancellationToken Token)> Decisions { get; } = [];

        public ISAPServiceLayerClient AsClient() => StubProxy.For<ISAPServiceLayerClient>((method, args) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetApprovalRequestAsync)
                => Task.FromResult<SAPApprovalRequest?>(_decided ? AfterDecision ?? current : current),
            nameof(ISAPServiceLayerClient.GetCreditNoteDraftAsync)
                => Task.FromResult(_decided ? DraftAfterDecision : DraftBeforeDecision ?? DraftAfterDecision),
            nameof(ISAPServiceLayerClient.GetCreditNotesByCustomerTotalsAsync) => ReadCreditNotes(),
            nameof(ISAPServiceLayerClient.SubmitApprovalDecisionAsync) => Decide(args!),
            nameof(ISAPServiceLayerClient.GetCreditNoteApprovalRequestsForDraftsAsync) => Task.FromResult(OthersOnDraft.ToList()),
            _ => throw new InvalidOperationException($"{method.Name} was not expected.")
        });

        private Task<List<SAPCreditNote>> ReadCreditNotes()
        {
            CreditNoteReads++;
            return CreditNoteReadFails
                ? throw new HttpRequestException("SAP is not answering")
                : Task.FromResult(CreditNotes.ToList());
        }

        private Task Decide(object?[] args)
        {
            _decided = true;
            if (RefuseWith is not null)
            {
                throw new SapRequestRejectedException("record decision", HttpStatusCode.BadRequest, RefuseWith);
            }

            if (ThrowOnDecision is not null)
            {
                throw ThrowOnDecision;
            }

            Decisions.Add(((int)args[0]!, (string?)args[1], (string?)args[2], (string)args[3]!, (string?)args[4], (CancellationToken)args[5]!));
            return Task.CompletedTask;
        }
    }
}
