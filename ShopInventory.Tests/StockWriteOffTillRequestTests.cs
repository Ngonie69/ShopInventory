using System.Reflection;
using ErrorOr;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Idempotency;
using ShopInventory.Configuration;
using ShopInventory.Controllers;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.StockWriteOffs;
using ShopInventory.Features.StockWriteOffs.Commands.CreateStockWriteOff;
using ShopInventory.Features.StockWriteOffs.Commands.PostStockWriteOff;
using ShopInventory.Features.StockWriteOffs.Commands.RejectStockWriteOff;
using ShopInventory.Features.StockWriteOffs.Commands.RequestStockWriteOff;
using ShopInventory.Features.StockWriteOffs.Queries.GetTillStockWriteOffs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Wastage a shop till reports, and the office posting or rejecting it.
/// </summary>
/// <remarks>
/// The till records; the office decides. So the cases that matter are a till reaching SAP or another
/// shop's stock (it must not), a resend recording the same wastage twice (it must not), and two people
/// in the office deciding the same request (only the first may).
/// </remarks>
public sealed class StockWriteOffTillRequestTests : IDisposable
{
    private static readonly Guid Till = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherShopTill = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ShoplessTill = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid SameShopCashier = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Office = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid OtherOffice = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly Guid ClosedShopTill = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private const string ShopWarehouse = "GRC-FAC";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<ApplicationDbContext> _options;

    public StockWriteOffTillRequestTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;

        using var context = new ApplicationDbContext(_options);
        context.Database.EnsureCreated();

        var groombridge = new ShopEntity { Code = "GRC", Name = "Groombridge", WarehouseCode = ShopWarehouse, BusinessPartnerCode = "CIS004" };
        var machipisa = new ShopEntity { Code = "MACH", Name = "Machipisa", WarehouseCode = "CORMACH2", BusinessPartnerCode = "MAC009" };
        var closed = new ShopEntity { Code = "OLD", Name = "Old shop", WarehouseCode = "OLDWH", BusinessPartnerCode = "OLD001", IsActive = false };
        context.Shops.AddRange(groombridge, machipisa, closed);
        context.SaveChanges();

        context.Users.AddRange(
            NewUser(Till, "till1", ApplicationRoles.TillOperator, "Tendai", "Till", groombridge.Id),
            NewUser(SameShopCashier, "cashier1", ApplicationRoles.Cashier, "Rudo", "Cashier", groombridge.Id),
            NewUser(OtherShopTill, "till2", ApplicationRoles.TillOperator, "Other", "Till", machipisa.Id),
            NewUser(ShoplessTill, "till3", ApplicationRoles.TillOperator, "No", "Shop", null),
            NewUser(ClosedShopTill, "till4", ApplicationRoles.TillOperator, "Closed", "Shop", closed.Id),
            NewUser(Office, "clerk", ApplicationRoles.StockController, "Office", "Clerk", null),
            NewUser(OtherOffice, "clerk2", ApplicationRoles.StockController, "Second", "Clerk", null));
        context.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    // ── The till reporting ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_till_report_is_recorded_for_the_office_and_SAP_is_asked_for_nothing_but_its_reasons()
    {
        var sap = new FakeSap();
        var wasted = Today().AddDays(-2);

        var result = await RequestAsync(sap, TillRequest("till-1", wasted, ("BATCHED01", 3m, "B-0099")));

        Assert.False(result.IsError);
        Assert.False(result.Value.AlreadyRequested);
        Assert.Contains("sent", result.Value.Message);

        var writeOff = result.Value.WriteOff;
        Assert.Equal(StockWriteOffStatuses.Requested, writeOff.Status);
        Assert.Equal(StockWriteOffSources.Till, writeOff.Source);
        Assert.Equal(wasted, writeOff.DocDate);
        Assert.Equal(ShopWarehouse, writeOff.WarehouseCode);
        Assert.Equal("Tendai Till", writeOff.RaisedByName);
        Assert.Null(writeOff.SapDocNum);
        Assert.Null(writeOff.DecidedByName);
        Assert.Equal("B-0099", Assert.Single(writeOff.Lines).BatchNumber);

        // Nothing was posted, and nothing but the reasons was read.
        Assert.Empty(sap.GoodsIssues);
        Assert.Equal([nameof(ISAPServiceLayerClient.GetGoodsIssueLineReasonsAsync)], sap.Calls);

        var stored = await ReloadAsync(writeOff.Id);
        Assert.Equal(StockWriteOffStatuses.Requested, stored.Status);
        Assert.Equal(StockWriteOffSources.Till, stored.Source);
        Assert.Equal(Till, stored.RaisedByUserId);
        Assert.Null(stored.LastAttemptedAtUtc);
    }

    [Fact]
    public async Task The_warehouse_is_the_tills_shops_whether_the_body_names_it_or_not()
    {
        var omitted = await RequestAsync(new FakeSap(), TillRequest("till-2a", Today(), ("ITEM1", 1m, null)));
        var named = await RequestAsync(new FakeSap(), Change(TillRequest("till-2b", Today(), ("ITEM1", 1m, null)), request => request.WarehouseCode = "grc-fac"));

        Assert.Equal(ShopWarehouse, omitted.Value.WriteOff.WarehouseCode);
        Assert.Equal(ShopWarehouse, named.Value.WriteOff.WarehouseCode);
    }

    [Fact]
    public async Task A_till_naming_another_shops_warehouse_is_refused_and_nothing_is_recorded()
    {
        var result = await RequestAsync(new FakeSap(),
            Change(TillRequest("till-3", Today(), ("ITEM1", 1m, null)), request => request.WarehouseCode = "CORMACH2"));

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Forbidden, result.FirstError.Type);
        Assert.Equal("StockWriteOff.WarehouseOutsideShop", result.FirstError.Code);
        Assert.Empty(await AllAsync());
    }

    [Fact]
    public async Task An_account_without_a_shop_cannot_report_wastage()
    {
        var result = await RequestAsync(new FakeSap(), TillRequest("till-4", Today(), ("ITEM1", 1m, null)), ShoplessTill);

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Forbidden, result.FirstError.Type);
        Assert.Equal("StockWriteOff.NoShop", result.FirstError.Code);
        Assert.Contains("not assigned to a shop", result.FirstError.Description);
        Assert.Empty(await AllAsync());
    }

    [Fact]
    public async Task A_till_at_a_closed_shop_cannot_report_wastage()
    {
        var result = await RequestAsync(new FakeSap(), TillRequest("till-5", Today(), ("ITEM1", 1m, null)), ClosedShopTill);

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Forbidden, result.FirstError.Type);
        Assert.Equal("StockWriteOff.ShopInactive", result.FirstError.Code);
    }

    [Fact]
    public async Task A_resend_is_answered_with_the_first_report_and_records_nothing_more()
    {
        var sap = new FakeSap();
        var request = TillRequest("till-6", Today(), ("ITEM1", 2m, null));

        var first = await RequestAsync(sap, request);
        var again = await RequestAsync(sap, request);

        Assert.False(again.IsError);
        Assert.True(again.Value.AlreadyRequested);
        Assert.Equal(first.Value.WriteOff.Id, again.Value.WriteOff.Id);
        Assert.Contains("already received", again.Value.Message);
        Assert.Single(await AllAsync());

        // The reasons are not judged again on a resend: the report is already in.
        Assert.Single(sap.Calls);
    }

    [Fact]
    public async Task Another_account_reusing_the_id_is_refused_rather_than_shown_the_first_report()
    {
        await RequestAsync(new FakeSap(), TillRequest("till-7", Today(), ("ITEM1", 2m, null)));

        var result = await RequestAsync(new FakeSap(), TillRequest("till-7", Today(), ("ITEM1", 2m, null)), SameShopCashier);

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.Conflict, result.FirstError.Type);
        Assert.Equal("StockWriteOff.DuplicateRequest", result.FirstError.Code);
        Assert.Single(await AllAsync());
    }

    [Fact]
    public async Task A_reason_SAP_does_not_list_is_refused()
    {
        var result = await RequestAsync(new FakeSap(),
            Change(TillRequest("till-8", Today(), ("ITEM1", 1m, null)), request => request.Reason = "Ate it"));

        Assert.True(result.IsError);
        Assert.Equal("StockWriteOff.UnknownReason", result.FirstError.Code);
        Assert.Empty(await AllAsync());
    }

    [Fact]
    public async Task SAP_not_answering_does_not_stop_a_till_reporting_against_the_configured_reasons()
    {
        var sap = new FakeSap { ReasonsFailure = new HttpRequestException("SAP is down") };

        var result = await RequestAsync(sap, TillRequest("till-9", Today(), ("ITEM1", 1m, null)),
            settings: new StockWriteOffSettings { Reasons = ["Expired", "Breakage"] });

        Assert.False(result.IsError);
        Assert.Equal(StockWriteOffStatuses.Requested, result.Value.WriteOff.Status);
    }

    [Theory]
    [InlineData(null, "Send a clientRequestId")]
    [InlineData("", "Send a clientRequestId")]
    public void A_till_report_needs_its_own_id(string? clientRequestId, string message)
    {
        var errors = Validate(TillRequest(clientRequestId!, Today(), ("ITEM1", 1m, null)));

        Assert.Contains(errors, error => error.Contains(message));
    }

    [Fact]
    public void A_till_report_needs_a_day_in_the_last_31_days()
    {
        Assert.Contains(Validate(TillRequest("d1", null, ("ITEM1", 1m, null))), error => error.Contains("which day"));
        Assert.Contains(Validate(Change(TillRequest("d2", Today(), ("ITEM1", 1m, null)), request => request.DocDate = "09/12/2026")),
            error => error.Contains("like 2026-12-09"));
        Assert.Contains(Validate(TillRequest("d3", Today().AddDays(1), ("ITEM1", 1m, null))), error => error.Contains("future"));
        Assert.Contains(Validate(TillRequest("d4", Today().AddDays(-32), ("ITEM1", 1m, null))), error => error.Contains("31 days back"));

        Assert.Empty(Validate(TillRequest("d5", Today().AddDays(-31), ("ITEM1", 1m, null))));
        Assert.Empty(Validate(TillRequest("d6", Today(), ("ITEM1", 1m, null))));
    }

    [Fact]
    public void A_till_report_carries_between_one_and_a_hundred_lines()
    {
        Assert.Contains(Validate(TillRequest("l1", Today())), error => error.Contains("at least one line"));

        var hundredAndOne = Enumerable.Range(1, 101).Select(index => ($"ITEM{index}", 1m, (string?)null)).ToArray();
        Assert.Contains(Validate(TillRequest("l2", Today(), hundredAndOne)), error => error.Contains("at most 100 lines"));

        var hundred = hundredAndOne.Take(100).ToArray();
        Assert.Empty(Validate(TillRequest("l3", Today(), hundred)));
    }

    // ── The till reading back its reports ─────────────────────────────────────────────────────────

    [Fact]
    public async Task A_till_sees_its_shops_reports_newest_first_and_nobody_elses()
    {
        var sap = new FakeSap();
        var older = (await RequestAsync(sap, TillRequest("list-1", Today(), ("ITEM1", 1m, null)))).Value.WriteOff.Id;
        var newer = (await RequestAsync(sap, TillRequest("list-2", Today(), ("ITEM2", 2m, "B-1")), SameShopCashier)).Value.WriteOff.Id;
        var elsewhere = (await RequestAsync(sap, TillRequest("list-3", Today(), ("ITEM3", 1m, null)), OtherShopTill)).Value.WriteOff.Id;
        var stale = (await RequestAsync(sap, TillRequest("list-4", Today(), ("ITEM4", 1m, null)))).Value.WriteOff.Id;

        await using (var context = new ApplicationDbContext(_options))
        {
            await context.StockWriteOffs.Where(row => row.Id == older)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CreatedAtUtc, DateTime.UtcNow.AddHours(-2)));
            await context.StockWriteOffs.Where(row => row.Id == stale)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CreatedAtUtc, DateTime.UtcNow.AddDays(-40)));

            // Counted on the Web against the same warehouse: the office's, not the till's.
            context.StockWriteOffs.Add(new StockWriteOffEntity
            {
                ClientRequestId = "web-seeded",
                WarehouseCode = ShopWarehouse,
                Reason = "Breakage",
                Status = StockWriteOffStatuses.Posted,
                Source = StockWriteOffSources.Web,
                RaisedByUserId = Office,
                RaisedByName = "Office Clerk",
                CreatedAtUtc = DateTime.UtcNow
            });
            await context.SaveChangesAsync();
        }

        var result = await ListAsync(Till, days: 30);

        Assert.False(result.IsError);
        Assert.Equal([newer, older], result.Value.Items.Select(item => item.Id));
        Assert.DoesNotContain(elsewhere, result.Value.Items.Select(item => item.Id));
        Assert.Equal("B-1", Assert.Single(result.Value.Items[0].Lines).BatchNumber);

        var wider = await ListAsync(Till, days: 90);
        Assert.Contains(stale, wider.Value.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task An_account_without_a_shop_cannot_list_reports_either()
    {
        var result = await ListAsync(ShoplessTill, days: 30);

        Assert.True(result.IsError);
        Assert.Equal("StockWriteOff.NoShop", result.FirstError.Code);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(90, true)]
    [InlineData(91, false)]
    public void The_list_reaches_back_between_one_and_ninety_days(int days, bool valid)
    {
        var result = new GetTillStockWriteOffsValidator().Validate(new GetTillStockWriteOffsQuery(Till, days));

        Assert.Equal(valid, result.IsValid);
    }

    // ── The office posting ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Posting_a_till_report_issues_it_on_the_day_the_till_gave_and_records_who_decided()
    {
        var sap = new FakeSap();
        var wasted = Today().AddDays(-3);
        var requested = await RequestAsync(sap, TillRequest("post-1", wasted, ("BATCHED01", 3m, "B-0099")));

        var result = await PostAsync(sap, requested.Value.WriteOff.Id, "Checked the photos");

        Assert.False(result.IsError);
        Assert.Equal(StockWriteOffStatuses.Posted, result.Value.WriteOff.Status);
        Assert.Equal(FakeSap.DocNum, result.Value.WriteOff.SapDocNum);
        Assert.Equal("Office Clerk", result.Value.WriteOff.DecidedByName);
        Assert.Equal("Checked the photos", result.Value.WriteOff.DecisionRemarks);
        Assert.NotNull(result.Value.WriteOff.DecidedAtUtc);

        var issued = Assert.Single(sap.GoodsIssues);
        Assert.Equal(ShopWarehouse, issued.WarehouseCode);
        Assert.Equal(wasted.ToString("yyyy-MM-dd"), issued.DocDate);
        Assert.Contains("Reported at the till", issued.Comments);
        Assert.Equal("B-0099", Assert.Single(Assert.Single(issued.Lines).BatchNumbers!).BatchNumber);

        var stored = await ReloadAsync(requested.Value.WriteOff.Id);
        Assert.Equal(StockWriteOffStatuses.Posted, stored.Status);
        Assert.Equal(Office, stored.DecidedByUserId);
        Assert.Equal(FakeSap.DocEntry, stored.SapDocEntry);
    }

    [Fact]
    public async Task The_second_person_to_post_the_same_report_is_refused_and_SAP_sees_it_once()
    {
        var sap = new FakeSap();
        var id = (await RequestAsync(sap, TillRequest("post-2", Today(), ("ITEM1", 1m, null)))).Value.WriteOff.Id;

        var first = await PostAsync(sap, id, null);
        var second = await PostAsync(sap, id, null, OtherOffice);

        Assert.False(first.IsError);
        Assert.True(second.IsError);
        Assert.Equal(ErrorType.Conflict, second.FirstError.Type);
        Assert.Equal("StockWriteOff.NotActionable", second.FirstError.Code);
        Assert.Single(sap.GoodsIssues);
        Assert.Equal(Office, (await ReloadAsync(id)).DecidedByUserId);
    }

    [Fact]
    public async Task Stock_SAP_will_not_confirm_leaves_the_report_failed_and_it_can_be_posted_again()
    {
        var sap = new FakeSap();
        var id = (await RequestAsync(sap, TillRequest("post-3", Today(), ("ITEM1", 5m, null)))).Value.WriteOff.Id;
        var short_ = StockValidationResult.Failure([new StockValidationError
        {
            LineNumber = 1,
            ItemCode = "ITEM1",
            WarehouseCode = ShopWarehouse,
            RequestedQuantity = 5m,
            AvailableQuantity = 1m
        }]);

        var refused = await PostAsync(sap, id, null, stock: new StaticStockValidation(short_));

        Assert.True(refused.IsError);
        Assert.Equal("StockWriteOff.InsufficientStock", refused.FirstError.Code);
        Assert.Empty(sap.GoodsIssues);
        Assert.Equal(StockWriteOffStatuses.PostFailed, (await ReloadAsync(id)).Status);

        var retried = await PostAsync(sap, id, "Recounted", OtherOffice);

        Assert.False(retried.IsError);
        Assert.Equal(StockWriteOffStatuses.Posted, retried.Value.WriteOff.Status);
        Assert.Equal("Second Clerk", retried.Value.WriteOff.DecidedByName);
        Assert.Single(sap.GoodsIssues);
    }

    [Fact]
    public async Task A_missing_write_off_is_not_found()
    {
        var result = await PostAsync(new FakeSap(), 4242, null);

        Assert.True(result.IsError);
        Assert.Equal(ErrorType.NotFound, result.FirstError.Type);
    }

    // ── The office rejecting ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Rejecting_a_till_report_writes_nothing_off_and_keeps_why()
    {
        var sap = new FakeSap();
        var id = (await RequestAsync(sap, TillRequest("reject-1", Today(), ("ITEM1", 1m, null)))).Value.WriteOff.Id;

        var result = await RejectAsync(id, "  Sold, not wasted  ");

        Assert.False(result.IsError);
        Assert.Equal(StockWriteOffStatuses.Rejected, result.Value.WriteOff.Status);
        Assert.Equal("Office Clerk", result.Value.WriteOff.DecidedByName);
        Assert.Equal("Sold, not wasted", result.Value.WriteOff.DecisionRemarks);
        Assert.NotNull(result.Value.WriteOff.DecidedAtUtc);
        Assert.Contains("Nothing was written off", result.Value.Message);
        Assert.Empty(sap.GoodsIssues);

        // The till sees the decision when it reads its reports back.
        var listed = Assert.Single((await ListAsync(Till, 30)).Value.Items);
        Assert.Equal(StockWriteOffStatuses.Rejected, listed.Status);
        Assert.Equal("Sold, not wasted", listed.DecisionRemarks);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_rejection_needs_a_reason(string? remarks)
    {
        var result = new RejectStockWriteOffValidator().Validate(new RejectStockWriteOffCommand(1, remarks!, Office));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.ErrorMessage.Contains("why the write-off is rejected"));
    }

    [Fact]
    public async Task A_rejected_report_cannot_be_posted_and_a_posted_one_cannot_be_rejected()
    {
        var sap = new FakeSap();
        var rejected = (await RequestAsync(sap, TillRequest("reject-2", Today(), ("ITEM1", 1m, null)))).Value.WriteOff.Id;
        var posted = (await RequestAsync(sap, TillRequest("reject-3", Today(), ("ITEM1", 1m, null)))).Value.WriteOff.Id;

        await RejectAsync(rejected, "Duplicate of another report");
        await PostAsync(sap, posted, null);

        var postRejected = await PostAsync(sap, rejected, null);
        var rejectPosted = await RejectAsync(posted, "Too late");
        var rejectTwice = await RejectAsync(rejected, "Again", OtherOffice);

        Assert.Equal("StockWriteOff.NotActionable", postRejected.FirstError.Code);
        Assert.Equal(ErrorType.Conflict, postRejected.FirstError.Type);
        Assert.Equal("StockWriteOff.NotRejectable", rejectPosted.FirstError.Code);
        Assert.Equal(ErrorType.Conflict, rejectPosted.FirstError.Type);
        Assert.Equal("StockWriteOff.NotRejectable", rejectTwice.FirstError.Code);

        Assert.Single(sap.GoodsIssues);
        Assert.Equal(StockWriteOffStatuses.Posted, (await ReloadAsync(posted)).Status);
        Assert.Equal(Office, (await ReloadAsync(rejected)).DecidedByUserId);
    }

    [Fact]
    public async Task A_missing_write_off_cannot_be_rejected()
    {
        var result = await RejectAsync(4242, "Nothing here");

        Assert.Equal(ErrorType.NotFound, result.FirstError.Type);
    }

    // ── The Web's own count is unchanged ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_write_off_counted_on_the_Web_is_marked_as_the_Webs_and_dated_the_day_it_posted()
    {
        var sap = new FakeSap();
        await using var context = new ApplicationDbContext(_options);
        var handler = new CreateStockWriteOffHandler(
            context,
            sap.AsClient(),
            new StaticStockValidation(StockValidationResult.Success()),
            IdempotencyStore(),
            Audit(),
            Options.Create(new SAPSettings { Enabled = true }),
            Options.Create(new StockWriteOffSettings()),
            NullLogger<CreateStockWriteOffHandler>.Instance);

        var result = await handler.Handle(new CreateStockWriteOffCommand(new CreateStockWriteOffRequestDto
        {
            ClientRequestId = "web-1",
            WarehouseCode = ShopWarehouse,
            Reason = "Breakage",
            Lines = [new CreateStockWriteOffLineDto { ItemCode = "ITEM1", Quantity = 1m }]
        }, Office), default);

        Assert.False(result.IsError);
        Assert.Equal(StockWriteOffStatuses.Posted, result.Value.WriteOff.Status);
        Assert.Equal(StockWriteOffSources.Web, result.Value.WriteOff.Source);
        Assert.Equal(StockWriteOffIntake.BusinessToday(), result.Value.WriteOff.DocDate);
        Assert.Null(result.Value.WriteOff.DecidedByName);
        Assert.Single(sap.GoodsIssues);
    }

    // ── Who may do what ──────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(ApplicationRoles.TillOperator)]
    [InlineData(ApplicationRoles.Cashier)]
    public void A_till_may_report_wastage_but_neither_see_the_office_list_nor_post(string role)
    {
        var defaults = Permission.GetDefaultPermissionsForRole(role);

        Assert.Contains(Permission.RequestStockWriteOffs, defaults);
        Assert.DoesNotContain(Permission.ViewStockWriteOffs, defaults);
        Assert.DoesNotContain(Permission.PostStockWriteOffs, defaults);
    }

    [Theory]
    [InlineData(ApplicationRoles.TillOperator)]
    [InlineData(ApplicationRoles.Cashier)]
    public async Task A_till_reaches_its_own_endpoints_and_none_of_the_offices(string role)
    {
        foreach (var action in Actions<StockWriteOffTillController>())
        {
            Assert.True(await RolePasses(typeof(StockWriteOffTillController), action, role), $"{role} should reach {action.Name}");
        }

        foreach (var action in Actions<StockWriteOffController>())
        {
            Assert.False(await RolePasses(typeof(StockWriteOffController), action, role), $"{role} should not reach {action.Name}");
        }
    }

    [Theory]
    [InlineData(ApplicationRoles.Admin, true)]
    [InlineData(ApplicationRoles.StockController, true)]
    [InlineData(ApplicationRoles.Manager, false)]
    public async Task Only_the_roles_that_post_write_offs_may_post_or_reject_a_till_report(string role, bool allowed)
    {
        Assert.Equal(allowed, await RolePasses(typeof(StockWriteOffController), Action<StockWriteOffController>("Post"), role));
        Assert.Equal(allowed, await RolePasses(typeof(StockWriteOffController), Action<StockWriteOffController>("Reject"), role));
    }

    [Theory]
    [InlineData(ApplicationRoles.Admin)]
    [InlineData(ApplicationRoles.StockController)]
    [InlineData(ApplicationRoles.Manager)]
    public async Task The_till_endpoints_are_for_tills_only(string role)
    {
        foreach (var action in Actions<StockWriteOffTillController>())
        {
            Assert.False(await RolePasses(typeof(StockWriteOffTillController), action, role), $"{role} should not reach {action.Name}");
        }
    }

    // ── harness ──────────────────────────────────────────────────────────────────────────────────

    private static DateOnly Today() => StockWriteOffIntake.BusinessToday();

    private static RequestStockWriteOffDto TillRequest(
        string clientRequestId,
        DateOnly? docDate,
        params (string ItemCode, decimal Quantity, string? Batch)[] lines) => new()
        {
            ClientRequestId = clientRequestId,
            Reason = "Breakage",
            Remarks = "Dropped a crate",
            DocDate = docDate?.ToString("yyyy-MM-dd"),
            Lines = lines
                .Select(line => new CreateStockWriteOffLineDto
                {
                    ItemCode = line.ItemCode,
                    Quantity = line.Quantity,
                    BatchNumber = line.Batch
                })
                .ToList()
        };

    private static RequestStockWriteOffDto Change(RequestStockWriteOffDto request, Action<RequestStockWriteOffDto> change)
    {
        change(request);
        return request;
    }

    private static List<string> Validate(RequestStockWriteOffDto request) =>
        new RequestStockWriteOffValidator()
            .Validate(new RequestStockWriteOffCommand(request, Till))
            .Errors.Select(error => error.ErrorMessage)
            .ToList();

    private async Task<ErrorOr<StockWriteOffRequestResultDto>> RequestAsync(
        FakeSap sap,
        RequestStockWriteOffDto request,
        Guid? userId = null,
        StockWriteOffSettings? settings = null)
    {
        await using var context = new ApplicationDbContext(_options);
        var handler = new RequestStockWriteOffHandler(
            context,
            sap.AsClient(),
            Options.Create(settings ?? new StockWriteOffSettings()),
            Audit(),
            NullLogger<RequestStockWriteOffHandler>.Instance);

        return await handler.Handle(new RequestStockWriteOffCommand(request, userId ?? Till), default);
    }

    private async Task<ErrorOr<TillStockWriteOffListDto>> ListAsync(Guid userId, int days)
    {
        await using var context = new ApplicationDbContext(_options);
        return await new GetTillStockWriteOffsHandler(context).Handle(new GetTillStockWriteOffsQuery(userId, days), default);
    }

    private async Task<ErrorOr<StockWriteOffResultDto>> PostAsync(
        FakeSap sap,
        int id,
        string? remarks,
        Guid? userId = null,
        IStockValidationService? stock = null)
    {
        await using var context = new ApplicationDbContext(_options);
        var handler = new PostStockWriteOffHandler(
            context,
            sap.AsClient(),
            stock ?? new StaticStockValidation(StockValidationResult.Success()),
            IdempotencyStore(),
            Audit(),
            Options.Create(new SAPSettings { Enabled = true }),
            Options.Create(new StockWriteOffSettings()),
            NullLogger<PostStockWriteOffHandler>.Instance);

        return await handler.Handle(new PostStockWriteOffCommand(id, remarks, userId ?? Office), default);
    }

    private async Task<ErrorOr<StockWriteOffResultDto>> RejectAsync(int id, string remarks, Guid? userId = null)
    {
        await using var context = new ApplicationDbContext(_options);
        var handler = new RejectStockWriteOffHandler(context, Audit(), NullLogger<RejectStockWriteOffHandler>.Instance);

        return await handler.Handle(new RejectStockWriteOffCommand(id, remarks, userId ?? Office), default);
    }

    private IdempotencyRequestStore IdempotencyStore() =>
        new(new SingleContextScopeFactory(_options), Options.Create(new SecuritySettings()));

    private static IAuditService Audit() => StubProxy.For<IAuditService>((_, _) => Task.CompletedTask);

    private async Task<StockWriteOffEntity> ReloadAsync(int id)
    {
        await using var fresh = new ApplicationDbContext(_options);
        return await fresh.StockWriteOffs.AsNoTracking().Include(row => row.Lines).SingleAsync(row => row.Id == id);
    }

    private async Task<List<StockWriteOffEntity>> AllAsync()
    {
        await using var fresh = new ApplicationDbContext(_options);
        return await fresh.StockWriteOffs.AsNoTracking().ToListAsync();
    }

    private static User NewUser(Guid id, string username, string role, string first, string last, int? shopId) => new()
    {
        Id = id,
        Username = username,
        PasswordHash = "x",
        Role = role,
        FirstName = first,
        LastName = last,
        ShopId = shopId,
        IsActive = true
    };

    private static IEnumerable<MethodInfo> Actions<TController>() =>
        typeof(TController).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(method => method.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>().Any());

    private static MethodInfo Action<TController>(string name) =>
        Actions<TController>().Single(method => method.Name == name);

    /// <summary>The role gate and then the permission gate, as a request signed in as <paramref name="role"/> meets them.</summary>
    private static async Task<bool> RolePasses(Type controller, MethodInfo action, string role)
    {
        var gates = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(action.GetCustomAttributes<AuthorizeAttribute>(inherit: true));

        foreach (var gate in gates)
        {
            if (!string.IsNullOrWhiteSpace(gate.Roles)
                && !gate.Roles.Split(',', StringSplitOptions.TrimEntries).Contains(role))
            {
                return false;
            }

            Assert.True(gate.Policy is null or "ApiAccess", $"{controller.Name}.{action.Name} uses policy {gate.Policy}, which this test does not know.");
        }

        return await WebPageGatePermissionAlignmentTests.PassesPermissions(controller, action, role);
    }

    /// <summary>A stock check that answers whatever the test wants.</summary>
    private sealed class StaticStockValidation(StockValidationResult result) : IStockValidationService
    {
        public Task<StockValidationResult> ValidateInventoryTransferStockAsync(
            CreateInventoryTransferRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(result);

        public Task<StockValidationResult> ValidateInvoiceStockAsync(
            CreateInvoiceRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A write-off does not validate an invoice");

        public List<string> ValidatePositiveQuantities(IEnumerable<QuantityValidationItem> items) => [];

        public Task<bool> HasSufficientBatchQuantityAsync(
            string itemCode, string batchNumber, string warehouseCode, decimal requestedQuantity,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not used by a write-off");

        public Task<decimal> GetAvailableQuantityAsync(
            string itemCode, string warehouseCode, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not used by a write-off");

        public Task UpdateLocalStockAsync(
            string itemCode, string warehouseCode, decimal quantityChange, string transactionType,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A write-off does not move the local ledger");
    }

    /// <summary>SAP as far as a write-off reaches it, remembering every call.</summary>
    private sealed class FakeSap
    {
        public const int DocEntry = 9001;
        public const int DocNum = 4471;

        public List<string> Calls { get; } = [];
        public List<CreateGoodsIssueRequest> GoodsIssues { get; } = [];
        public Exception? ReasonsFailure { get; init; }

        public ISAPServiceLayerClient AsClient() =>
            StubProxy.For<ISAPServiceLayerClient>((method, args) =>
            {
                Calls.Add(method.Name);
                return method.Name switch
                {
                    nameof(ISAPServiceLayerClient.CreateGoodsIssueAsync) => Issue((CreateGoodsIssueRequest)args![0]!),
                    nameof(ISAPServiceLayerClient.GetGoodsIssueLineReasonsAsync) => ReasonsFailure is null
                        ? Task.FromResult<IReadOnlyList<SapDocumentLineReason>>(
                            [new SapDocumentLineReason("Breakage", "Broken"), new SapDocumentLineReason("Expired", "Past its date")])
                        : Task.FromException<IReadOnlyList<SapDocumentLineReason>>(ReasonsFailure),
                    nameof(ISAPServiceLayerClient.GetWarehousesAsync) => Task.FromResult(new List<WarehouseDto>
                    {
                        new() { WarehouseCode = ShopWarehouse, WarehouseName = "Groombridge" }
                    }),
                    _ => throw new InvalidOperationException($"Unexpected SAP call: {method.Name}")
                };
            });

        private Task<GoodsIssue> Issue(CreateGoodsIssueRequest request)
        {
            GoodsIssues.Add(request);
            return Task.FromResult(new GoodsIssue { DocEntry = DocEntry, DocNum = DocNum });
        }
    }

    private sealed class SingleContextScopeFactory(DbContextOptions<ApplicationDbContext> options)
        : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        public IServiceScope CreateScope() => this;

        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType)
            => serviceType == typeof(ApplicationDbContext) ? new ApplicationDbContext(options) : null;

        public void Dispose()
        {
        }
    }
}
