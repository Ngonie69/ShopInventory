using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Features.DesktopCreditNotes;
using ShopInventory.Hubs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// A shop till asks the office for a credit against one of its sales; an administrator approves it,
/// which issues it, or declines it, which releases what it held and tells the till.
/// </summary>
public sealed class TillCreditRequestTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ApplicationDbContext _db;
    private readonly Gateway _gateway = new();
    private readonly DesktopCreditNoteTests.RecordingTillNotifier _notifier = new();
    private readonly Guid _admin = Guid.NewGuid();
    private readonly Guid _till = Guid.NewGuid();
    private readonly Guid _shopCashier = Guid.NewGuid();
    private readonly Guid _otherTill = Guid.NewGuid();
    private readonly DesktopCreditNoteService _service;

    public TillCreditRequestTests()
    {
        _connection.Open();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();

        var shop = new ShopEntity { Code = "GRS", Name = "Groombridge", WarehouseCode = "W1", BusinessPartnerCode = "C1" };
        var otherShop = new ShopEntity { Code = "OTH", Name = "Other", WarehouseCode = "W2", BusinessPartnerCode = "C2" };
        _db.Shops.AddRange(shop, otherShop);
        _db.SaveChanges();

        _db.Users.AddRange(
            new User { Id = _admin, Username = "office", FirstName = "Olivia", LastName = "Office", PasswordHash = "x", Role = ApplicationRoles.Admin, IsActive = true },
            new User { Id = _till, Username = "grs-till-1", FirstName = "Tendai", LastName = "Till", PasswordHash = "x", Role = ApplicationRoles.TillOperator, IsActive = true, ShopId = shop.Id },
            new User { Id = _shopCashier, Username = "grs-cashier", PasswordHash = "x", Role = ApplicationRoles.Cashier, IsActive = true, ShopId = shop.Id },
            new User { Id = _otherTill, Username = "oth-till-1", PasswordHash = "x", Role = ApplicationRoles.TillOperator, IsActive = true, ShopId = otherShop.Id });

        _db.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = "TILL-123", CardCode = "C1", WarehouseCode = "W1", Currency = "USD",
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success, TotalAmount = 100m,
            FiscalDayNo = "525", FiscalReceiptNumber = "456", SourceSystem = SaleSourceSystems.ShopTill
        });
        _db.SaveChanges();

        _service = new DesktopCreditNoteService(_db, _gateway, DesktopCreditPosters.Idle(_db),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance, _notifier);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private static RequestDesktopCreditRequest Ask(decimal quantity = 8m, string? key = null, string? note = "Box crushed") =>
        new(key ?? Guid.NewGuid().ToString("N"), "Customer return", [new DesktopCreditQuantity(1, quantity)], note);

    private static CreateDesktopCreditRequest Credit(decimal quantity, string? key = null) =>
        new(key ?? Guid.NewGuid().ToString("N"), "Customer return", [new DesktopCreditQuantity(1, quantity)]);

    // ── Asking ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_till_request_reserves_its_lines_but_is_neither_issued_nor_credited()
    {
        var request = await _service.RequestAsync(_till, "TILL-123", Ask(), default);

        Assert.Equal(DesktopCreditStatuses.PendingApproval, request.Status);
        Assert.Equal(80m, request.Amount);
        Assert.Equal("Tendai Till", request.RequestedByName);
        Assert.Null(request.DecidedByName);
        Assert.Null(request.DecidedAtUtc);
        Assert.Null(request.DecisionNote);
        var line = Assert.Single(request.Lines!);
        Assert.Equal(new DesktopCreditNoteResultLine(1, "Original product", 8m, 80m), line);

        // Nothing went to the device, and nobody was told a credit exists.
        Assert.Equal(0, _gateway.Submissions);
        Assert.Empty(_notifier.Issued);

        // Held: the form offers only what is left, and nothing can take the held units.
        var form = await _service.PrepareAsync(_till, "TILL-123", default);
        Assert.Equal(8m, form.ReservedQuantities[1]);
        Assert.Equal(20m, form.RemainingAmount);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.CreateAsync(_admin, "TILL-123", Credit(3m), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RequestAsync(_till, "TILL-123", Ask(3m), default));

        // But not credited: the sales list, the registry and the SAP half all count Fiscalised only.
        var sale = _db.DesktopSales.AsNoTracking().Single();
        Assert.Empty(await SaleCredits.ForSalesAsync(_db, [(sale.Id, null)], default));
        Assert.Equal(DesktopCreditSapStatuses.Deferred, _db.DesktopCreditNotes.AsNoTracking().Single().SapStatus);
    }

    [Fact]
    public async Task A_cashier_bound_to_the_shop_asks_the_same_way()
    {
        var request = await _service.RequestAsync(_shopCashier, "TILL-123", Ask(2m), default);

        Assert.Equal(DesktopCreditStatuses.PendingApproval, request.Status);
        Assert.Equal("grs-cashier", request.RequestedByName);
        Assert.Equal(0, _gateway.Submissions);
    }

    [Fact]
    public async Task A_till_outside_the_sales_shop_is_refused()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _service.RequestAsync(_otherTill, "TILL-123", Ask(), default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _service.PrepareAsync(_otherTill, "TILL-123", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _service.ListAsync(_otherTill, "TILL-123", default));

        Assert.Empty(_db.DesktopCreditNotes);
        Assert.Equal(0, _gateway.Reads);
    }

    [Fact]
    public async Task The_planner_rules_apply_to_a_request()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RequestAsync(_till, "TILL-123", Ask(11m), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RequestAsync(_till, "TILL-123", Ask() with { Reason = " " }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RequestAsync(_till, "TILL-123", Ask() with { RequestKey = "not-a-guid" }, default));

        var sale = _db.DesktopSales.Single();
        sale.FiscalizationStatus = DesktopSaleFiscalizationStatus.Failed;
        _db.SaveChanges();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RequestAsync(_till, "TILL-123", Ask(), default));

        Assert.Empty(_db.DesktopCreditNotes);
    }

    // ── Replays ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_same_request_again_answers_with_the_saved_one_and_never_issues_it()
    {
        var ask = Ask();
        var first = await _service.RequestAsync(_till, "TILL-123", ask, default);
        var again = await _service.RequestAsync(_till, "TILL-123", ask with { Lines = [.. ask.Lines] }, default);

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(DesktopCreditStatuses.PendingApproval, again.Status);
        Assert.Single(_db.DesktopCreditNotes);
        Assert.Equal(0, _gateway.Submissions);

        // The same key for something else is a different credit, refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RequestAsync(_till, "TILL-123", ask with { Lines = [new DesktopCreditQuantity(1, 7m)] }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RequestAsync(_till, "TILL-123", ask with { Note = "Another note" }, default));

        // And a request's key cannot be replayed as a direct credit, which would issue it.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.CreateAsync(_admin, "TILL-123", Credit(8m, ask.RequestKey) with { Note = ask.Note }, default));
        Assert.Equal(0, _gateway.Submissions);
    }

    [Fact]
    public async Task A_replay_after_approval_answers_with_the_credit_and_files_nothing_more()
    {
        var ask = Ask();
        var request = await _service.RequestAsync(_till, "TILL-123", ask, default);
        await _service.ApproveAsync(_admin, request.Id, null, default);

        var replay = await _service.RequestAsync(_till, "TILL-123", ask, default);

        Assert.Equal(DesktopCreditStatuses.Fiscalised, replay.Status);
        Assert.Equal(1, _gateway.Submissions);
    }

    [Fact]
    public async Task Continue_and_reconcile_leave_a_request_waiting()
    {
        var request = await _service.RequestAsync(_till, "TILL-123", Ask(), default);

        Assert.Equal(DesktopCreditStatuses.PendingApproval,
            (await _service.ContinueAsync(_admin, "TILL-123", request.Id, default)).Status);
        Assert.Equal(DesktopCreditStatuses.PendingApproval,
            (await _service.ReconcileAsync(_admin, "TILL-123", request.Id, default)).Status);
        Assert.Equal(0, _gateway.Submissions);
        Assert.Equal(0, _gateway.Lookups);
    }

    // ── Approving ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Approving_issues_the_request_as_any_credit_is_issued()
    {
        var request = await _service.RequestAsync(_till, "TILL-123", Ask(), default);

        var approved = await _service.ApproveAsync(_admin, request.Id, "  Checked the box  ", default);

        Assert.Equal(DesktopCreditStatuses.Fiscalised, approved.Status);
        Assert.Equal("789", approved.ReceiptGlobalNo);
        Assert.Equal("Tendai Till", approved.RequestedByName);
        Assert.Equal("Olivia Office", approved.DecidedByName);
        Assert.Equal("Checked the box", approved.DecisionNote);
        Assert.NotNull(approved.DecidedAtUtc);
        Assert.Equal(1, _gateway.Submissions);
        Assert.Equal([request.Id], _notifier.Issued);
        Assert.Empty(_notifier.Declined);

        // Now it counts as credited, like any other credit.
        var sale = _db.DesktopSales.AsNoTracking().Single();
        Assert.Equal(80m, (await SaleCredits.ForSalesAsync(_db, [(sale.Id, null)], default))[sale.Id].Amount);

        var row = _db.DesktopCreditNotes.AsNoTracking().Single();
        Assert.Equal(_admin, row.DecidedByUserId);
        Assert.Equal(_till, row.CreatedBy);
    }

    [Fact]
    public async Task A_second_approver_is_told_it_was_already_decided()
    {
        var request = await _service.RequestAsync(_till, "TILL-123", Ask(), default);
        await _service.ApproveAsync(_admin, request.Id, null, default);

        var second = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApproveAsync(_admin, request.Id, null, default));
        var decline = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.DeclineAsync(_admin, request.Id, "Too late", default));

        Assert.Contains("already approved by Olivia Office", second.Message);
        Assert.Contains("already approved", decline.Message);
        Assert.Equal(1, _gateway.Submissions);
        Assert.Single(_notifier.Issued);
    }

    /// <summary>
    /// Two administrators open the same request. The second read it while it was still waiting, and
    /// somebody else's decline lands between that read and its own write: the guarded write is what
    /// refuses it, and nothing is filed.
    /// </summary>
    [Fact]
    public async Task Of_two_decisions_racing_only_the_first_write_wins()
    {
        var request = await _service.RequestAsync(_till, "TILL-123", Ask(), default);

        var competitor = new DecideInBetween(_connection, request.Id);
        await using var racing = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_connection).AddInterceptors(competitor).Options);
        var service = new DesktopCreditNoteService(racing, _gateway, DesktopCreditPosters.Idle(racing),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance, _notifier);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApproveAsync(_admin, request.Id, null, default));

        Assert.True(competitor.Fired);
        Assert.Contains("already declined by Someone Else", refusal.Message);
        Assert.Equal(DesktopCreditStatuses.Declined, _db.DesktopCreditNotes.AsNoTracking().Single().Status);
        Assert.Equal(0, _gateway.Submissions);
        Assert.Empty(_notifier.Issued);
    }

    /// <summary>Declines the request the moment the approver's service first reads a user, i.e. after it read the request.</summary>
    private sealed class DecideInBetween(SqliteConnection connection, Guid id)
        : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("\"Users\"", StringComparison.Ordinal))
            {
                Fired = true;
                using var decline = connection.CreateCommand();
                decline.CommandText = """
                    UPDATE "DesktopCreditNotes"
                    SET "Status" = 'Declined', "DecidedByName" = 'Someone Else', "DecidedAtUtc" = '2026-12-11 08:00:00'
                    WHERE "Id" = $id
                    """;
                decline.Parameters.AddWithValue("$id", id.ToString().ToUpperInvariant());
                Assert.Equal(1, decline.ExecuteNonQuery());
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task A_credit_nobody_asked_for_cannot_be_approved_or_declined()
    {
        var credit = await _service.CreateAsync(_admin, "TILL-123", Credit(2m), default);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApproveAsync(_admin, credit.Id, null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.DeclineAsync(_admin, credit.Id, "No", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApproveAsync(_admin, Guid.NewGuid(), null, default));

        Assert.Contains("not waiting for approval", refusal.Message);
        Assert.Null(credit.RequestedByName);
        Assert.Equal(1, _gateway.Submissions);
    }

    // ── Declining ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Declining_releases_the_lines_and_tells_the_till()
    {
        var request = await _service.RequestAsync(_till, "TILL-123", Ask(10m), default);

        var declined = await _service.DeclineAsync(_admin, request.Id, " No receipt was shown ", default);

        Assert.Equal(DesktopCreditStatuses.Declined, declined.Status);
        Assert.Equal("Olivia Office", declined.DecidedByName);
        Assert.Equal("No receipt was shown", declined.DecisionNote);
        Assert.NotNull(declined.DecidedAtUtc);
        Assert.Equal([request.Id], _notifier.Declined);
        Assert.Empty(_notifier.Issued);
        Assert.Equal(0, _gateway.Submissions);

        // Released exactly as a refusal is: the whole receipt is creditable again.
        var form = await _service.PrepareAsync(_till, "TILL-123", default);
        Assert.Empty(form.ReservedQuantities);
        Assert.Equal(100m, form.RemainingAmount);
        Assert.Equal(DesktopCreditStatuses.PendingApproval,
            (await _service.RequestAsync(_till, "TILL-123", Ask(10m), default)).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task A_decline_says_why(string? note)
    {
        var request = await _service.RequestAsync(_till, "TILL-123", Ask(), default);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.DeclineAsync(_admin, request.Id, note, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.DeclineAsync(_admin, request.Id, new string('x', 501), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ApproveAsync(_admin, request.Id, new string('x', 501), default));

        Assert.Equal(DesktopCreditStatuses.PendingApproval, _db.DesktopCreditNotes.AsNoTracking().Single().Status);
        Assert.Empty(_notifier.Declined);
    }

    // ── The office's list ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_office_lists_waiting_requests_across_shops_and_counts_them_whatever_is_filtered()
    {
        _db.DesktopSales.Add(new DesktopSaleEntity
        {
            ExternalReferenceId = "TILL-456", CardCode = "C2", WarehouseCode = "W2", Currency = "USD",
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success, TotalAmount = 100m,
            FiscalDayNo = "525", FiscalReceiptNumber = "457", SourceSystem = SaleSourceSystems.ShopTill
        });
        await _db.SaveChangesAsync();

        await _service.RequestAsync(_till, "TILL-123", Ask(2m), default);
        await _service.RequestAsync(_otherTill, "TILL-456", Ask(3m, note: null), default);
        await _service.CreateAsync(_admin, "TILL-123", Credit(1m), default);

        var list = new DesktopCreditNoteListService(_db, DesktopCreditPosters.Idle(_db),
            StubProxy.Unused<ISAPServiceLayerClient>(),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteListService>.Instance);

        var waiting = await list.ListAsync(_admin,
            new DesktopCreditNoteListQuery(Status: DesktopCreditStatuses.PendingApproval), default);
        Assert.Equal(2, waiting.TotalCount);
        Assert.Equal(["W1", "W2"], waiting.Items.Select(i => i.SaleWarehouseCode).Order().ToArray());
        Assert.Equal(2, waiting.PendingApprovalCount);

        var row = waiting.Items.Single(i => i.SaleWarehouseCode == "W1");
        Assert.Equal("Tendai Till", row.RequestedByName);
        Assert.Equal("Box crushed", row.Note);
        Assert.Equal(2m, Assert.Single(row.Lines!).Quantity);
        Assert.Null(waiting.Items.Single(i => i.SaleWarehouseCode == "W2").Note);

        // Filtered to the issued credits, the count of what is waiting still stands.
        var issued = await list.ListAsync(_admin,
            new DesktopCreditNoteListQuery(Status: DesktopCreditStatuses.Fiscalised), default);
        Assert.Equal(1, issued.TotalCount);
        Assert.Equal(2, issued.PendingApprovalCount);
        Assert.Equal(10m, issued.TotalsByCurrency["USD"]);

        // A shop-bound reader counts its own shop's only.
        var own = await list.ListAsync(_till, new DesktopCreditNoteListQuery(), default);
        Assert.Equal(1, own.PendingApprovalCount);
    }

    // ── The till is told ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_decline_is_sent_to_the_sales_warehouse_with_the_offices_reason()
    {
        var sent = new List<(string Group, string Method, object?[] Args)>();
        var hubNotifier = new HubDesktopCreditTillNotifier(_db, Hub(sent), NullLogger<HubDesktopCreditTillNotifier>.Instance);
        var service = new DesktopCreditNoteService(_db, _gateway, DesktopCreditPosters.Idle(_db),
            StubProxy.For<IAuditService>((m, _) => m.Name == "LogAsync" ? Task.CompletedTask : throw new NotSupportedException()),
            NullLogger<DesktopCreditNoteService>.Instance, hubNotifier);

        var request = await service.RequestAsync(_till, "TILL-123", Ask(), default);
        await hubNotifier.NotifyDeclinedAsync(request.Id, default);
        Assert.Empty(sent);

        await service.DeclineAsync(_admin, request.Id, "No receipt was shown", default);

        var (group, method, args) = Assert.Single(sent);
        Assert.Equal(NotificationHub.WarehouseGroup("W1"), group);
        Assert.Equal(HubDesktopCreditTillNotifier.DeclinedMethodName, method);
        var notice = Assert.IsType<DesktopCreditDeclinedNotice>(Assert.Single(args));
        Assert.Equal(request.Id, notice.CreditNoteId);
        Assert.Equal(request.Number, notice.CreditNoteNumber);
        Assert.Equal("TILL-123", notice.SaleReference);
        Assert.Equal(DesktopSaleNumber.Format(_db.DesktopSales.Single().Id), notice.SaleNumber);
        Assert.Equal("W1", notice.WarehouseCode);
        Assert.Equal(80m, notice.Amount);
        Assert.Equal("USD", notice.Currency);
        Assert.Equal("Customer return", notice.Reason);
        Assert.Equal("No receipt was shown", notice.Note);
        Assert.Equal("Olivia Office", notice.DeclinedByName);
    }

    /// <summary>The till reads these names. A rename here that is not made there leaves it an alert full of blanks.</summary>
    [Fact]
    public void The_decline_payload_carries_exactly_the_names_the_till_reads()
    {
        var json = JsonSerializer.SerializeToElement(
            new DesktopCreditDeclinedNotice(Guid.NewGuid(), "DCN-1", "REF", "INV1", "KEFGRS", 1m, "USD", "r", "n",
                "Olivia Office", DateTime.UtcNow),
            new JsonHubProtocolOptions().PayloadSerializerOptions);

        Assert.Equal(
            ["amount", "creditNoteId", "creditNoteNumber", "currency", "declinedAtUtc", "declinedByName", "note",
             "reason", "saleNumber", "saleReference", "warehouseCode"],
            json.EnumerateObject().Select(p => p.Name).Order().ToArray());
    }

    /// <summary>The four request fields and the lines, by the names the till reads off the result.</summary>
    [Fact]
    public void The_result_carries_the_request_fields_by_name()
    {
        var json = JsonSerializer.SerializeToElement(
            new DesktopCreditNoteResult(Guid.NewGuid(), "DCN-1", DesktopCreditStatuses.PendingApproval, 1m, "USD", "r",
                "SI-1", DateTime.UtcNow, null, null, null, null, Lines: [new DesktopCreditNoteResultLine(1, "Milk", 1m, 1m)]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        foreach (var name in new[] { "requestedByName", "decidedByName", "decidedAtUtc", "decisionNote", "lines" })
            Assert.True(json.TryGetProperty(name, out _), name);
        Assert.Equal(["amount", "lineNo", "name", "quantity"],
            json.GetProperty("lines")[0].EnumerateObject().Select(p => p.Name).Order().ToArray());
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private static IHubContext<NotificationHub> Hub(List<(string Group, string Method, object?[] Args)> sent)
    {
        IClientProxy GroupProxy(string group) => StubProxy.For<IClientProxy>((method, args) =>
        {
            if (method.Name != nameof(IClientProxy.SendCoreAsync))
                throw new InvalidOperationException($"IClientProxy.{method.Name} was not expected.");
            sent.Add((group, (string)args![0]!, (object?[])args[1]!));
            return Task.CompletedTask;
        });

        var clients = StubProxy.For<IHubClients>((method, args) => method.Name == nameof(IHubClients.Group)
            ? GroupProxy((string)args![0]!)
            : throw new InvalidOperationException($"IHubClients.{method.Name} was not expected."));

        return StubProxy.For<IHubContext<NotificationHub>>((method, _) => method.Name == "get_Clients"
            ? clients
            : throw new InvalidOperationException($"IHubContext.{method.Name} was not expected."));
    }

    private sealed class Gateway : IDesktopCreditFiscalGateway
    {
        public int Reads;
        public int Lookups;
        public int Submissions;


        public Task<DesktopCreditSource> ReadOriginalAsync(DesktopSaleEntity sale, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(DesktopCreditNoteTests.Source());
        }

        public Task<FiscalizationResult?> FindAsync(DesktopCreditPlan plan, CancellationToken ct)
        {
            Lookups++;
            return Task.FromResult<FiscalizationResult?>(null);
        }

        public Task<string?> PreflightAsync(DesktopCreditPlan plan, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<FiscalizationResult> SubmitAsync(DesktopCreditPlan plan, CancellationToken ct)
        {

            Submissions++;
            return Task.FromResult(new FiscalizationResult { Success = true, ReceiptGlobalNo = "789" });
        }
    }
}
