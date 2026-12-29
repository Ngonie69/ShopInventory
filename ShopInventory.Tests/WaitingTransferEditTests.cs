using ErrorOr;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Idempotency;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.InventoryTransfers;
using ShopInventory.Features.InventoryTransfers.Commands.CancelPendingTransfer;
using ShopInventory.Features.InventoryTransfers.Commands.DecidePendingRequestEdit;
using ShopInventory.Features.InventoryTransfers.Commands.DecidePendingTransfer;
using ShopInventory.Features.InventoryTransfers.Commands.EditPendingTransferLines;
using ShopInventory.Features.InventoryTransfers.Queries.GetPendingRequestEdits;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Changing or withdrawing a held transfer while its approvers are still deciding: who may, what it does
/// to the approvals already given, and that a decision only ever lands on the lines the approver read.
/// </summary>
/// <remarks>
/// The edit, the decision and the approval process are the real ones over one database, because what can
/// go wrong is between them: an approval left standing on lines nobody approved, a second approval
/// swallowed as a repeat of the first, or a raise that quietly approves itself. Each step runs in its
/// own context, as each request does.
/// </remarks>
public sealed class WaitingTransferEditTests : IDisposable
{
    private const string Source = "KEFGRC";
    private const string OtherSource = "KEFBYC";
    private const string Destination = "VAN010";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<ApplicationDbContext> _options;
    private readonly NoOpNotificationService _notifications = new();
    private readonly RecordingPoster _poster;
    private int _raised;

    public WaitingTransferEditTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        using var context = NewContext();
        context.Database.EnsureCreated();
        _poster = new RecordingPoster(_options);
    }

    public void Dispose() => _connection.Dispose();

    // ── What a change does to the approvals ─────────────────────────────

    [Fact]
    public async Task Lowering_a_line_keeps_the_approval_already_given_and_goes_on_waiting()
    {
        var (raiser, first, second) = await GivenTwoStagesAsync();
        var pending = await RaiseAsync(raiser, ("YOG144", 720), ("RMA001", 40));
        Assert.False((await ApproveAsync(pending, first)).IsError);

        var edited = await EditAsync(pending, raiser, [Line(0, 700)]);

        Assert.False(edited.IsError, Describe(edited));
        Assert.False(edited.Value.ApprovalProcessComplete);
        Assert.Contains("still waiting for approval", edited.Value.Message);
        var stored = await ReadAsync(pending.Id);
        Assert.Equal(PendingInventoryTransferStatuses.AwaitingApproval, stored.Status);
        Assert.Null(stored.DecidedAtUtc);
        Assert.Equal(740, stored.TotalQuantity);
        Assert.Single(await DecisionsAsync());

        // Only the second stage is left, so its approval completes it and the lowered lines post.
        Assert.False((await ApproveAsync(pending, second)).IsError);
        Assert.Equal([700m, 40m], Assert.Single(_poster.Posted));
    }

    [Fact]
    public async Task Raising_a_line_clears_the_approval_already_given_and_asks_again()
    {
        var (raiser, first, second) = await GivenTwoStagesAsync();
        var pending = await RaiseAsync(raiser, ("YOG144", 720));
        Assert.False((await ApproveAsync(pending, first)).IsError);
        var askedBefore = _notifications.Sent.Count(alert => alert.TargetUserId == first.Id);

        var edited = await EditAsync(pending, raiser, [Line(0, 800)]);

        Assert.False(edited.IsError, Describe(edited));
        Assert.Contains("have been asked again", edited.Value.Message);
        Assert.Empty(await DecisionsAsync());
        Assert.True(_notifications.Sent.Count(alert => alert.TargetUserId == first.Id) > askedBefore);

        // The second stage alone is not enough any more.
        Assert.False((await ApproveAsync(pending, second)).IsError);
        Assert.Empty(_poster.Posted);

        // The first approver's second approval is a new decision, not a repeat of their first.
        var again = await ApproveAsync(pending, first);
        Assert.False(again.IsError, Describe(again));
        Assert.True(again.Value.ApprovalProcessComplete);
        Assert.Equal([800m], Assert.Single(_poster.Posted));
    }

    [Fact]
    public async Task Adding_an_item_asks_the_approvers_again()
    {
        var (raiser, first, _) = await GivenTwoStagesAsync();
        var pending = await RaiseAsync(raiser, ("YOG144", 720));
        Assert.False((await ApproveAsync(pending, first)).IsError);

        var edited = await EditAsync(pending, raiser, [], added: [new() { ItemCode = "LAC005", Quantity = 12, UoMCode = "EA" }]);

        Assert.False(edited.IsError, Describe(edited));
        Assert.Empty(await DecisionsAsync());
        Assert.Equal(2, (await ReadAsync(pending.Id)).LineCount);
    }

    [Fact]
    public async Task Taking_out_a_warehouses_only_line_asks_again_because_that_warehouse_is_no_longer_in_it()
    {
        var (raiser, first, _) = await GivenTwoStagesAsync();
        var pending = await RaiseAsync(raiser, [("YOG144", 720, Source), ("RMA001", 40, OtherSource)]);
        Assert.False((await ApproveAsync(pending, first)).IsError);

        // Only less is asked for, but the approval was aimed at two depots and one has dropped out.
        var byApprover = await EditAsync(pending, first, [Line(1, 0)]);
        Assert.Equal("InventoryTransfer.LineIncreaseNotAllowed", byApprover.FirstError.Code);
        Assert.Single(await DecisionsAsync());

        var byRaiser = await EditAsync(pending, raiser, [Line(1, 0)]);
        Assert.False(byRaiser.IsError, Describe(byRaiser));
        Assert.Empty(await DecisionsAsync());
    }

    // ── Who may change it ───────────────────────────────

    [Fact]
    public async Task Whoever_raised_it_may_change_it_even_out_of_a_warehouse_they_do_not_run()
    {
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, OtherSource);
        var pending = await RaiseAsync(raiser, ("YOG144", 720));

        var edited = await EditAsync(pending, raiser, [Line(0, 750)]);

        Assert.False(edited.IsError, Describe(edited));
        Assert.Equal(750, (await ReadAsync(pending.Id)).TotalQuantity);
    }

    [Fact]
    public async Task Anyone_else_must_run_the_source_warehouse()
    {
        var raiser = await AddUserAsync(ApplicationRoles.StockController);
        var elsewhere = await AddUserAsync(ApplicationRoles.DepotController, OtherSource);
        var pending = await RaiseAsync(raiser, ("YOG144", 720));

        var edited = await EditAsync(pending, elsewhere, [Line(0, 700)]);

        Assert.Equal(ErrorType.Forbidden, edited.FirstError.Type);
        Assert.Equal(720, (await ReadAsync(pending.Id)).TotalQuantity);
    }

    [Fact]
    public async Task An_approver_may_lower_a_line_and_still_approve_it_but_may_not_raise_one()
    {
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, Source);
        var officer = await AddUserAsync(ApplicationRoles.StockController);
        var pending = await RaiseAsync(raiser, ("YOG144", 720));

        // Their own increase would leave nobody but them to approve it, and them barred from doing so.
        var raise = await EditAsync(pending, officer, [Line(0, 721)]);
        Assert.Equal("InventoryTransfer.LineIncreaseNotAllowed", raise.FirstError.Code);
        var add = await EditAsync(pending, officer, [], added: [new() { ItemCode = "LAC005", Quantity = 1, UoMCode = "EA" }]);
        Assert.Equal("InventoryTransfer.LineIncreaseNotAllowed", add.FirstError.Code);
        Assert.Equal(720, (await ReadAsync(pending.Id)).TotalQuantity);

        Assert.False((await EditAsync(pending, officer, [Line(0, 600)])).IsError);
        var approved = await ApproveAsync(pending, officer);
        Assert.False(approved.IsError, Describe(approved));
        Assert.Equal([600m], Assert.Single(_poster.Posted));
    }

    [Fact]
    public async Task Whoever_raised_it_still_cannot_approve_it_after_changing_it()
    {
        var raiser = await AddUserAsync(ApplicationRoles.StockController);
        var pending = await RaiseAsync(raiser, ("YOG144", 720));
        Assert.False((await EditAsync(pending, raiser, [Line(0, 800)])).IsError);

        var approved = await ApproveAsync(pending, raiser);

        Assert.True(approved.IsError);
        Assert.Empty(_poster.Posted);
    }

    [Fact]
    public async Task An_administrators_change_to_a_waiting_transfer_does_not_approve_it()
    {
        // Their change to an approved transfer stands approved. This one nobody has decided, and
        // correcting it is not deciding it.
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, Source);
        var admin = await AddUserAsync(ApplicationRoles.Admin);
        var pending = await RaiseAsync(raiser, ("YOG144", 720));

        var edited = await EditAsync(pending, admin, [Line(0, 800)]);

        Assert.False(edited.IsError, Describe(edited));
        Assert.False(edited.Value.ApprovalProcessComplete);
        Assert.Equal(PendingInventoryTransferStatuses.AwaitingApproval, (await ReadAsync(pending.Id)).Status);
        Assert.Empty(_poster.Posted);

        Assert.False((await ApproveAsync(pending, admin)).IsError);
        Assert.Equal([800m], Assert.Single(_poster.Posted));
    }

    [Fact]
    public async Task A_second_change_does_not_let_an_earlier_editor_approve_their_own_increase()
    {
        // The officer raised it once it was approved, so they are barred. The requester changing it
        // again puts their own name to it, and must not take the officer's bar away.
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, Source);
        var officer = await AddUserAsync(ApplicationRoles.StockController);
        var other = await AddUserAsync(ApplicationRoles.StockController);
        var pending = await RaiseAsync(raiser, ("YOG144", 720));
        _poster.Fail = true;
        Assert.True((await ApproveAsync(pending, other)).IsError);
        Assert.Equal(PendingInventoryTransferStatuses.PostFailed, (await ReadAsync(pending.Id)).Status);
        _poster.Fail = false;
        Assert.False((await EditAsync(pending, officer, [Line(0, 800)])).IsError);

        Assert.False((await EditAsync(pending, raiser, [Line(0, 810)])).IsError);

        var byOfficer = await ApproveAsync(pending, officer);
        Assert.Equal("InventoryTransfer.SelfApprovalNotAllowed", byOfficer.FirstError.Code);
        Assert.False((await ApproveAsync(pending, other)).IsError);
        Assert.Equal([810m], Assert.Single(_poster.Posted));
    }

    // ── A decision lands on the lines that were read ────────────────────

    [Fact]
    public async Task An_approval_of_lines_that_have_since_changed_is_refused()
    {
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, Source);
        var officer = await AddUserAsync(ApplicationRoles.StockController);
        var pending = await RaiseAsync(raiser, ("YOG144", 720));
        var read = PendingInventoryTransferMapper.LinesVersion(await ReadAsync(pending.Id));
        Assert.False((await EditAsync(pending, raiser, [Line(0, 800)])).IsError);

        var stale = await ApproveAsync(pending, officer, read);

        Assert.Equal("InventoryTransfer.LinesChangedSinceOpened", stale.FirstError.Code);
        Assert.Equal(ErrorType.Conflict, stale.FirstError.Type);
        Assert.Empty(await DecisionsAsync());
        Assert.Empty(_poster.Posted);

        var current = PendingInventoryTransferMapper.LinesVersion(await ReadAsync(pending.Id));
        Assert.NotEqual(read, current);
        Assert.False((await ApproveAsync(pending, officer, current)).IsError);
        Assert.Equal([800m], Assert.Single(_poster.Posted));
    }

    [Fact]
    public async Task A_change_made_on_lines_that_have_since_changed_is_refused()
    {
        // Lines are named by position. The officer takes the first out, and the requester's change to
        // what was the second would otherwise land on whatever moved up into its place.
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, Source);
        var officer = await AddUserAsync(ApplicationRoles.StockController);
        var pending = await RaiseAsync(raiser, ("YOG144", 720), ("RMA001", 40), ("LAC005", 10));
        var read = PendingInventoryTransferMapper.LinesVersion(await ReadAsync(pending.Id));
        Assert.False((await EditAsync(pending, officer, [Line(0, 0)])).IsError);

        var stale = await EditAsync(pending, raiser, [Line(1, 30)], read);

        Assert.Equal("InventoryTransfer.LinesChangedSinceOpened", stale.FirstError.Code);
        Assert.Equal(50, (await ReadAsync(pending.Id)).TotalQuantity);
    }

    [Fact]
    public async Task A_change_and_a_decision_cannot_happen_at_once()
    {
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, Source);
        var officer = await AddUserAsync(ApplicationRoles.StockController);
        var pending = await RaiseAsync(raiser, ("YOG144", 720));
        var store = Store();
        var held = await store.TryAcquireAsync<InventoryTransferDto>(
            PendingInventoryTransferPoster.IdempotencyScope, pending.Id.ToString(),
            new { PendingTransferId = pending.Id }, default);

        Assert.Equal("InventoryTransfer.PendingTransferBusy", (await EditAsync(pending, raiser, [Line(0, 700)])).FirstError.Code);
        Assert.Equal("InventoryTransfer.PendingTransferBusy", (await ApproveAsync(pending, officer)).FirstError.Code);
        Assert.Empty(await DecisionsAsync());

        // Neither refusal leaves anything behind that would stop the next attempt.
        await store.ReleaseAsync(held.RequestId!.Value, default);
        Assert.False((await EditAsync(pending, raiser, [Line(0, 700)])).IsError);
        Assert.False((await ApproveAsync(pending, officer)).IsError);
        Assert.Equal([700m], Assert.Single(_poster.Posted));
    }

    // ── Withdrawing it ──────────────────────────────

    [Fact]
    public async Task Whoever_raised_it_or_an_administrator_may_withdraw_it_and_the_transfer_says_so()
    {
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, OtherSource);
        var officer = await AddUserAsync(ApplicationRoles.StockController);
        var admin = await AddUserAsync(ApplicationRoles.Admin);
        var first = await RaiseAsync(raiser, ("YOG144", 720));
        var second = await RaiseAsync(raiser, ("RMA001", 40));

        Assert.False(await SaysWithdrawAsync(first, officer));
        Assert.Equal("InventoryTransfer.CancelNotAllowed", (await WithdrawAsync(first, officer)).FirstError.Code);

        foreach (var (pending, person) in new[] { (first, raiser), (second, admin) })
        {
            Assert.True(await SaysWithdrawAsync(pending, person));
            var withdrawn = await WithdrawAsync(pending, person);
            Assert.False(withdrawn.IsError, Describe(withdrawn));
            Assert.Equal(PendingInventoryTransferStatuses.Cancelled, (await ReadAsync(pending.Id)).Status);
            Assert.False(await SaysWithdrawAsync(pending, person));
        }

        Assert.Equal("InventoryTransfer.PendingTransferNotActionable", (await ApproveAsync(first, officer)).FirstError.Code);
        Assert.Empty(_poster.Posted);
    }

    [Fact]
    public async Task It_cannot_be_withdrawn_while_it_is_being_decided_or_posted()
    {
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, Source);
        var pending = await RaiseAsync(raiser, ("YOG144", 720));
        var store = Store();
        var held = await store.TryAcquireAsync<InventoryTransferDto>(
            PendingInventoryTransferPoster.IdempotencyScope, pending.Id.ToString(),
            new { PendingTransferId = pending.Id }, default);

        Assert.Equal("InventoryTransfer.PendingTransferBusy", (await WithdrawAsync(pending, raiser)).FirstError.Code);
        Assert.Equal(PendingInventoryTransferStatuses.AwaitingApproval, (await ReadAsync(pending.Id)).Status);

        await store.ReleaseAsync(held.RequestId!.Value, default);
        Assert.False((await WithdrawAsync(pending, raiser)).IsError);
    }

    [Fact]
    public async Task A_request_change_is_withdrawn_by_its_proposer_alone_and_not_while_SAP_is_being_changed()
    {
        var proposer = await AddUserAsync(ApplicationRoles.DepotController, Source);
        var admin = await AddUserAsync(ApplicationRoles.Admin);
        var approved = await ProposeAsync(proposer, 7001);
        var withdrawn = await ProposeAsync(proposer, 7002);

        Assert.False(await SaysWithdrawChangeAsync(withdrawn, admin));
        Assert.Equal("InventoryTransfer.NotEditOriginator", (await WithdrawChangeAsync(withdrawn, admin)).FirstError.Code);
        Assert.True(await SaysWithdrawChangeAsync(withdrawn, proposer));
        Assert.False((await WithdrawChangeAsync(withdrawn, proposer)).IsError);
        Assert.False(await SaysWithdrawChangeAsync(withdrawn, proposer));

        // The proposer presses Withdraw while the approval is writing the change to SAP.
        ErrorOr<PendingTransferRequestEditDecisionResponseDto>? during = null;
        var applier = StubProxy.For<IPendingTransferRequestEditApplier>((_, args) => ApplyAsync((PendingTransferRequestEditEntity)args![0]!));
        async Task<ErrorOr<InventoryTransferRequestDto>> ApplyAsync(PendingTransferRequestEditEntity edit)
        {
            during = await WithdrawChangeAsync(edit, proposer);
            await SetChangeStatusAsync(edit.Id, PendingTransferRequestEditStatuses.Applied);
            return new InventoryTransferRequestDto();
        }

        await using (var context = NewContext())
        {
            var decided = await new DecidePendingRequestEditHandler(
                context, Approvals(context), applier, Store(), Audit(),
                Options.Create(new SAPSettings { Enabled = true }), NullLogger<DecidePendingRequestEditHandler>.Instance)
                .Handle(new DecidePendingRequestEditCommand(approved.Id, admin.Id, ApprovalDecisionValues.Approved, null, null), default);
            Assert.False(decided.IsError, Describe(decided));
        }

        Assert.Equal("InventoryTransfer.PendingEditBusy", during!.Value.FirstError.Code);
        // Once it is in SAP there is nothing to withdraw, and the claim has been let go.
        Assert.Equal("InventoryTransfer.PendingEditNotActionable", (await WithdrawChangeAsync(approved, proposer)).FirstError.Code);
    }

    // ── What the web app is told ────────────────────────

    [Fact]
    public async Task The_transfer_says_who_may_change_it_and_who_may_ask_for_more()
    {
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, OtherSource);
        var officer = await AddUserAsync(ApplicationRoles.StockController);
        var admin = await AddUserAsync(ApplicationRoles.Admin);
        var manager = await AddUserAsync(ApplicationRoles.Manager);
        var elsewhere = await AddUserAsync(ApplicationRoles.DepotController, "KEFMUT");
        var pending = await RaiseAsync(raiser, ("YOG144", 720));

        Assert.Equal((true, true), await FlagsAsync(pending, raiser));
        Assert.Equal((true, false), await FlagsAsync(pending, officer));
        Assert.Equal((true, true), await FlagsAsync(pending, admin));
        Assert.Equal((false, false), await FlagsAsync(pending, elsewhere));
        // Managers read held transfers but are not let through to the change.
        Assert.Equal((false, false), await FlagsAsync(pending, manager));

        await SetStatusAsync(pending.Id, PendingInventoryTransferStatuses.Approved);
        Assert.Equal((true, true), await FlagsAsync(pending, officer));
        // Approved, it belongs to the depot it leaves, as it did before.
        Assert.Equal((false, false), await FlagsAsync(pending, raiser));

        await SetStatusAsync(pending.Id, PendingInventoryTransferStatuses.Posted);
        Assert.Equal((false, false), await FlagsAsync(pending, admin));
    }

    // ── Fixture ─────────────────────────────────────────

    /// <summary>A requester whose transfers need a stock officer and then the wash bay to approve them.</summary>
    private async Task<(User Raiser, User First, User Second)> GivenTwoStagesAsync()
    {
        var raiser = await AddUserAsync(ApplicationRoles.DepotController, Source);
        var first = await AddUserAsync(ApplicationRoles.StockController);
        var second = await AddUserAsync(ApplicationRoles.WashBay);
        await using var context = NewContext();
        var service = Approvals(context);
        var stages = new List<Guid>();
        foreach (var role in new[] { ApplicationRoles.StockController, ApplicationRoles.WashBay })
        {
            var stage = await service.SaveStageAsync(
                new ApprovalStageDefinitionDto { Name = $"{role} agrees", AuthorizerRoles = [role] }, default);
            Assert.False(stage.IsError);
            stages.Add(stage.Value.Id);
        }

        var template = await service.SaveTemplateAsync(new ApprovalTemplateDefinitionDto
        {
            Name = "Both agree",
            DocumentType = ApprovalDocumentTypes.InventoryTransfer,
            StageIds = stages,
            Priority = 900
        }, default);
        Assert.False(template.IsError);
        return (raiser, first, second);
    }

    private Task<PendingInventoryTransferEntity> RaiseAsync(User raiser, params (string Item, decimal Quantity)[] lines)
        => RaiseAsync(raiser, lines.Select(line => (line.Item, line.Quantity, Source)).ToArray());

    private async Task<PendingInventoryTransferEntity> RaiseAsync(User raiser, (string Item, decimal Quantity, string From)[] lines)
    {
        var pending = new PendingInventoryTransferEntity
        {
            Id = Guid.NewGuid(),
            DraftNumber = $"DT-2026-{++_raised:00000}",
            FromWarehouse = Source,
            ToWarehouse = Destination,
            Status = PendingInventoryTransferStatuses.AwaitingApproval,
            CreatedByUserId = raiser.Id,
            CreatedByName = raiser.Username,
            CreatedByRole = raiser.Role,
            LineCount = lines.Length,
            TotalQuantity = lines.Sum(line => line.Quantity),
            PayloadJson = PendingInventoryTransferMapper.SerializePayload(new CreateInventoryTransferRequest
            {
                FromWarehouse = Source,
                ToWarehouse = Destination,
                Lines = lines.Select(line => new CreateInventoryTransferLineRequest
                {
                    ItemCode = line.Item,
                    Quantity = line.Quantity,
                    UoMCode = "EA",
                    FromWarehouseCode = line.From,
                    ToWarehouseCode = Destination
                }).ToList()
            })
        };
        await using var context = NewContext();
        context.PendingInventoryTransfers.Add(pending);
        await context.SaveChangesAsync();
        await Approvals(context).EnsureRequestAsync(ApprovalDocumentContext.ForPendingTransfer(pending), raiser.Id, default);
        return pending;
    }

    private static EditPendingTransferLineDto Line(int number, decimal quantity) => new() { LineNum = number, Quantity = quantity };

    private async Task<ErrorOr<PendingInventoryTransferDecisionResponseDto>> EditAsync(
        PendingInventoryTransferEntity pending, User editor, EditPendingTransferLineDto[] lines, string? version = null,
        AddPendingTransferLineDto[]? added = null)
    {
        await using var context = NewContext();
        var handler = new EditPendingTransferLinesHandler(
            context, new TransferWarehouseAuthorizer(context), Approvals(context), Store(), Audit(),
            NullLogger<EditPendingTransferLinesHandler>.Instance);
        return await handler.Handle(
            new EditPendingTransferLinesCommand(pending.Id, editor.Id, lines, null, added, version), default);
    }

    private async Task<ErrorOr<PendingInventoryTransferDecisionResponseDto>> ApproveAsync(
        PendingInventoryTransferEntity pending, User approver, string? version = null)
    {
        await using var context = NewContext();
        var handler = new DecidePendingTransferHandler(
            context, Approvals(context), new TransferWarehouseAuthorizer(context), _poster, Store(), Audit(),
            Options.Create(new SAPSettings { Enabled = true }), NullLogger<DecidePendingTransferHandler>.Instance);
        return await handler.Handle(
            new DecidePendingTransferCommand(pending.Id, approver.Id, ApprovalDecisionValues.Approved, LinesVersion: version), default);
    }

    private async Task<ErrorOr<PendingInventoryTransferDecisionResponseDto>> WithdrawAsync(
        PendingInventoryTransferEntity pending, User person)
    {
        await using var context = NewContext();
        return await new CancelPendingTransferHandler(context, Store(), Audit(), NullLogger<CancelPendingTransferHandler>.Instance)
            .Handle(new CancelPendingTransferCommand(pending.Id, person.Id), default);
    }

    private async Task<PendingTransferRequestEditEntity> ProposeAsync(User proposer, int docEntry)
    {
        var edit = new PendingTransferRequestEditEntity
        {
            RequestDocEntry = docEntry, RequestDocNum = docEntry, FromWarehouse = Source, ToWarehouse = Destination,
            OriginalLinesJson = "[]", ProposedLinesJson = "[]", ProposedComments = "Send it Friday instead",
            CreatedByUserId = proposer.Id, CreatedByName = proposer.Username, CreatedByRole = proposer.Role
        };
        await using var context = NewContext();
        context.PendingTransferRequestEdits.Add(edit);
        await context.SaveChangesAsync();
        await Approvals(context).EnsureRequestAsync(ApprovalDocumentContext.ForRequestEdit(edit), proposer.Id, default);
        return edit;
    }

    private async Task<ErrorOr<PendingTransferRequestEditDecisionResponseDto>> WithdrawChangeAsync(
        PendingTransferRequestEditEntity edit, User person)
    {
        await using var context = NewContext();
        return await new CancelPendingRequestEditHandler(context, Store(), Audit(), NullLogger<CancelPendingRequestEditHandler>.Instance)
            .Handle(new CancelPendingRequestEditCommand(edit.Id, person.Id), default);
    }

    private async Task<bool> SaysWithdrawChangeAsync(PendingTransferRequestEditEntity edit, User viewer)
    {
        await using var context = NewContext();
        var stored = await context.PendingTransferRequestEdits.AsNoTracking().FirstAsync(item => item.Id == edit.Id);
        return Assert.Single(await new PendingTransferRequestEditEnricher(context, Approvals(context))
            .EnrichAsync([stored], viewer.Id, default)).CanCurrentUserWithdraw;
    }

    private async Task SetChangeStatusAsync(Guid id, string status)
    {
        await using var context = NewContext();
        await context.PendingTransferRequestEdits.Where(item => item.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, status));
    }

    private async Task<(bool MayEdit, bool MayAskForMore)> FlagsAsync(PendingInventoryTransferEntity pending, User viewer)
    {
        var dto = await AsSeenByAsync(pending, viewer);
        return (dto.CanCurrentUserEditLines, dto.CanCurrentUserAskForMore);
    }

    private async Task<bool> SaysWithdrawAsync(PendingInventoryTransferEntity pending, User viewer)
        => (await AsSeenByAsync(pending, viewer)).CanCurrentUserWithdraw;

    private async Task<PendingInventoryTransferDto> AsSeenByAsync(PendingInventoryTransferEntity pending, User viewer)
    {
        await using var context = NewContext();
        var stored = await context.PendingInventoryTransfers.AsNoTracking().FirstAsync(item => item.Id == pending.Id);
        var enricher = new PendingInventoryTransferEnricher(
            context, Approvals(context), new TransferWarehouseAuthorizer(context),
            StubProxy.Unused<ISAPServiceLayerClient>(), Options.Create(new SAPSettings()));
        var dto = Assert.Single(await enricher.EnrichAsync([stored], viewer.Id, includeLines: false, default));
        Assert.Equal(PendingInventoryTransferMapper.LinesVersion(stored), dto.LinesVersion);
        return dto;
    }

    private async Task<User> AddUserAsync(string role, params string[] warehouseCodes)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = $"{role.ToLowerInvariant()}-{suffix}",
            Email = $"{role.ToLowerInvariant()}-{suffix}@example.test",
            PasswordHash = "x",
            Role = role,
            IsActive = true
        };
        user.SetWarehouseCodes(warehouseCodes.ToList());
        await using var context = NewContext();
        context.Users.Add(user);
        await context.SaveChangesAsync();
        return user;
    }

    private async Task<PendingInventoryTransferEntity> ReadAsync(Guid id)
    {
        await using var context = NewContext();
        return await context.PendingInventoryTransfers.AsNoTracking().FirstAsync(item => item.Id == id);
    }

    private async Task<List<ApprovalDecisionEntity>> DecisionsAsync()
    {
        await using var context = NewContext();
        return await context.ApprovalDecisions.AsNoTracking().ToListAsync();
    }

    private async Task SetStatusAsync(Guid id, string status)
    {
        await using var context = NewContext();
        await context.PendingInventoryTransfers.Where(item => item.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, status));
    }

    private static string? Describe<T>(ErrorOr<T> result) => result.IsError ? result.FirstError.Description : null;

    private ApplicationDbContext NewContext() => new(_options);

    private InventoryTransferApprovalService Approvals(ApplicationDbContext context)
        => new(context, _notifications, NullLogger<InventoryTransferApprovalService>.Instance);

    private IIdempotencyRequestStore Store()
        => new IdempotencyRequestStore(new ScopeFactory(_options), Options.Create(new SecuritySettings()));

    private static IAuditService Audit() => StubProxy.For<IAuditService>((_, _) => Task.CompletedTask);

    /// <summary>Records the quantities each post would send SAP, and settles the transfer as the real one does.</summary>
    private sealed class RecordingPoster(DbContextOptions<ApplicationDbContext> options) : IPendingInventoryTransferPoster
    {
        public List<decimal[]> Posted { get; } = [];
        public bool Fail { get; set; }

        public async Task<ErrorOr<InventoryTransferDto>> PostAsync(
            PendingInventoryTransferEntity pending, Guid postedByUserId, bool postOnlyLinesInStock = false)
        {
            // The real poster takes this claim, so the decision must have let go of it by now.
            var store = new IdempotencyRequestStore(new ScopeFactory(options), Options.Create(new SecuritySettings()));
            var claim = await store.TryAcquireAsync<InventoryTransferDto>(
                PendingInventoryTransferPoster.IdempotencyScope, pending.Id.ToString(),
                new { PendingTransferId = pending.Id }, default);
            Assert.Equal(IdempotencyAcquireOutcome.Acquired, claim.Outcome);
            await store.ReleaseAsync(claim.RequestId!.Value, default);

            if (!Fail)
                Posted.Add(PendingInventoryTransferMapper.DeserializePayload(pending).Lines!.Select(line => line.Quantity).ToArray());
            var status = Fail ? PendingInventoryTransferStatuses.PostFailed : PendingInventoryTransferStatuses.Posted;
            await using var context = new ApplicationDbContext(options);
            await context.PendingInventoryTransfers.Where(item => item.Id == pending.Id)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(item => item.Status, status)
                    .SetProperty(item => item.LastError, Fail ? "Insufficient stock in KEFGRC" : null));
            return Fail ? Error.Failure("Post.Failed", "Insufficient stock in KEFGRC") : new InventoryTransferDto { DocEntry = 1, DocNum = 1 };
        }

        public Task<InventoryTransferDto> RecordAddedInSapAsync(
            PendingInventoryTransferEntity pending, InventoryTransfer transfer, Guid postedByUserId, string auditDetail)
            => throw new NotSupportedException("A depot transfer never has a SAP draft to add.");
    }

    private sealed class ScopeFactory(DbContextOptions<ApplicationDbContext> options)
        : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        public IServiceScope CreateScope() => this;
        public IServiceProvider ServiceProvider => this;
        public object? GetService(Type serviceType)
            => serviceType == typeof(ApplicationDbContext) ? new ApplicationDbContext(options) : null;
        public void Dispose() { }
    }
}
