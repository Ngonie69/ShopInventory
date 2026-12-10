using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.SalesOrders.Commands.ApproveSalesOrder;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using WebOrder = ShopInventory.Web.Models.SalesOrderDto;
using WebSalesOrderService = ShopInventory.Web.Services.ISalesOrderService;
using WebStatus = ShopInventory.Web.Models.SalesOrderStatus;

namespace ShopInventory.Tests;

/// <summary>
/// Everything around the background post of an approved sales order: what the approver and the
/// rep hear (<see cref="ApprovedSalesOrderPoster"/>), the job that works the queue, the approve
/// handler that wakes it, and the Web's watch for the outcome.
/// </summary>
public sealed class SalesOrderApprovalPostReportingTests : IDisposable
{
    private static readonly Guid Approver = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Rep = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime ApprovedAt = new(2026, 12, 10, 6, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly NoOpNotificationService _notifications = new();
    private readonly List<object?[]> _audits = [];

    public SalesOrderApprovalPostReportingTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _context.Users.AddRange(
            new User { Id = Approver, Username = "approver", PasswordHash = "x", Role = "Admin" },
            new User { Id = Rep, Username = "rep7", PasswordHash = "x", Role = "Sales" });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ── What people hear ──────────────────────────────────────────────

    [Fact]
    public async Task A_posted_mobile_order_tells_the_rep_and_the_staff_as_the_approve_call_did()
    {
        var posted = Order(SalesOrderSource.Mobile, sapDocNum: 91825);

        var outcome = await Poster(Posted(posted)).PostAsync(Request(), CancellationToken.None);

        Assert.Equal(SalesOrderApprovalPostOutcome.Posted, outcome);
        Assert.Equal(3, _notifications.Sent.Count);
        Assert.All(_notifications.Sent, sent =>
        {
            Assert.Equal("Sales Order Approved: SO-20261210-0001", sent.Title);
            Assert.Equal("Success", sent.Type);
            Assert.Contains("document #91825", sent.Message);
        });
        Assert.Equal(Rep, _notifications.Sent[0].TargetUserId);
        Assert.Equal(["Admin", "Cashier"], _notifications.Sent.Skip(1).Select(sent => sent.TargetRole));

        var audit = Assert.Single(_audits);
        Assert.Equal("approver", audit[1]);
        Assert.Equal("Admin", audit[2]);
        Assert.Equal("Sales order 41 posted to SAP as Doc #91825", audit[5]);
        Assert.Equal(true, audit[7]);
    }

    [Fact]
    public async Task A_posted_web_order_sends_no_notifications()
    {
        await Poster(Posted(Order(SalesOrderSource.Web, sapDocNum: 91825))).PostAsync(Request(), CancellationToken.None);

        Assert.Empty(_notifications.Sent);
        Assert.Single(_audits);
    }

    /// <summary>
    /// The approver has moved on from the call that used to tell them, so the refusal comes to them,
    /// in the words the call used: SAP's wrapping taken off, an inactive customer named.
    /// </summary>
    [Fact]
    public async Task A_refusal_tells_the_approver_why()
    {
        var refused = Refused(
            Order(SalesOrderSource.Web),
            new Exception("Failed to create sales order: 400 - Customer is inactive"));

        var outcome = await Poster(refused).PostAsync(Request(), CancellationToken.None);

        Assert.Equal(SalesOrderApprovalPostOutcome.Refused, outcome);
        var sent = Assert.Single(_notifications.Sent);
        Assert.Equal(Approver, sent.TargetUserId);
        Assert.Equal("approver", sent.TargetUsername);
        Assert.Equal("Error", sent.Type);
        Assert.Equal("/sales-orders", sent.ActionUrl);
        Assert.Equal("Sales Order Not Posted: SO-20261210-0001", sent.Title);
        Assert.Equal(
            "Sales order SO-20261210-0001 for Corner Shop did not go into SAP, so it is still waiting for approval. This sales order could not be approved because customer Corner Shop CUST001 is inactive.",
            sent.Message);

        var audit = Assert.Single(_audits);
        Assert.Equal(false, audit[7]);
        Assert.Equal("This sales order could not be approved because customer Corner Shop CUST001 is inactive.", audit[8]);
    }

    [Fact]
    public async Task A_credit_refusal_reaches_the_approver_in_its_own_words()
    {
        var refused = Refused(
            Order(SalesOrderSource.Mobile),
            new CreditLimitExceededException("CUST001 is 140.00 over its credit limit."));

        await Poster(refused).PostAsync(Request(), CancellationToken.None);

        var sent = Assert.Single(_notifications.Sent);
        Assert.EndsWith("CUST001 is 140.00 over its credit limit.", sent.Message);
        Assert.Equal("/mobile-drafts", sent.ActionUrl);
    }

    /// <summary>SAP may have the order, so the approver is not told it did not go in.</summary>
    [Fact]
    public async Task An_unconfirmed_post_is_not_reported_as_a_refusal()
    {
        var unconfirmed = Refused(
            Order(SalesOrderSource.Web),
            new InvalidOperationException("The SAP posting result is uncertain for sales order SO-20261210-0001. The app could not confirm whether SAP accepted the create request."));

        await Poster(unconfirmed).PostAsync(Request(), CancellationToken.None);

        var sent = Assert.Single(_notifications.Sent);
        Assert.Equal("Sales Order Not Confirmed in SAP: SO-20261210-0001", sent.Title);
        Assert.Equal("Warning", sent.Type);
        Assert.Equal(
            "SAP did not confirm whether it took sales order SO-20261210-0001 for Corner Shop. Approving it again after 5 minutes looks for it in SAP first and posts it only if SAP does not have it.",
            sent.Message);
    }

    [Fact]
    public async Task A_request_already_served_sends_nothing()
    {
        var outcome = await Poster(SalesOrderApprovalPostResult.Superseded).PostAsync(Request(), CancellationToken.None);

        Assert.Equal(SalesOrderApprovalPostOutcome.Superseded, outcome);
        Assert.Empty(_notifications.Sent);
        Assert.Empty(_audits);
    }

    // ── The job ───────────────────────────────────────────────────────

    /// <summary>
    /// Oldest first, one at a time; an order whose post throws before its request was checked keeps
    /// its request for the next pass and does not stop the orders behind it.
    /// </summary>
    [Fact]
    public async Task The_job_posts_each_queued_approval_and_a_failure_does_not_stop_the_rest()
    {
        var posted = new List<int>();
        var service = StubProxy.For<ISalesOrderService>((method, args) => method.Name switch
        {
            nameof(ISalesOrderService.GetRequestedSapPostsAsync) => Task.FromResult<IReadOnlyList<SalesOrderPostRequest>>(
            [
                new SalesOrderPostRequest(1, "SO-1", ApprovedAt, Approver),
                new SalesOrderPostRequest(2, "SO-2", ApprovedAt.AddSeconds(1), Approver),
                new SalesOrderPostRequest(3, "SO-3", ApprovedAt.AddSeconds(2), Approver)
            ]),
            nameof(ISalesOrderService.PostRequestedApprovalAsync) => PostOrThrow((int)args![0]!),
            _ => throw new InvalidOperationException($"Unexpected call to {method.Name}")
        });

        Task<SalesOrderApprovalPostResult> PostOrThrow(int id)
        {
            posted.Add(id);
            return id == 2
                ? Task.FromException<SalesOrderApprovalPostResult>(new InvalidOperationException("The posting lock is held."))
                : Task.FromResult(Posted(Order(SalesOrderSource.Web, sapDocNum: 90000 + id)));
        }

        var served = await Job(service).PostQueuedApprovalsAsync(CancellationToken.None);

        Assert.Equal([1, 2, 3], posted);
        Assert.Equal(2, served);
    }

    [Fact]
    public async Task The_job_stops_when_the_node_stops()
    {
        using var stopping = new CancellationTokenSource();
        var posted = new List<int>();
        var service = StubProxy.For<ISalesOrderService>((method, args) => method.Name switch
        {
            nameof(ISalesOrderService.GetRequestedSapPostsAsync) => Task.FromResult<IReadOnlyList<SalesOrderPostRequest>>(
            [
                new SalesOrderPostRequest(1, "SO-1", ApprovedAt, Approver),
                new SalesOrderPostRequest(2, "SO-2", ApprovedAt.AddSeconds(1), Approver)
            ]),
            nameof(ISalesOrderService.PostRequestedApprovalAsync) => StopDuring((int)args![0]!),
            _ => throw new InvalidOperationException($"Unexpected call to {method.Name}")
        });

        Task<SalesOrderApprovalPostResult> StopDuring(int id)
        {
            posted.Add(id);
            stopping.Cancel();
            return Task.FromCanceled<SalesOrderApprovalPostResult>(stopping.Token);
        }

        var served = await Job(service).PostQueuedApprovalsAsync(stopping.Token);

        Assert.Equal([1], posted);
        Assert.Equal(0, served);
    }

    // ── The approve handler ───────────────────────────────────────────

    [Fact]
    public async Task Approving_wakes_the_post_job_and_answers_with_the_queued_order()
    {
        var queued = Order(SalesOrderSource.Web);
        queued.SapPostRequestedAt = ApprovedAt;
        var trigger = new CountingTrigger();

        var result = await Handler(Requests(queued), trigger).Handle(new ApproveSalesOrderCommand(41, Approver), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.True(result.Value.IsPostingToSap);
        Assert.Equal(1, trigger.Wakes);
    }

    [Fact]
    public async Task Approving_an_order_already_in_SAP_does_not_wake_the_job()
    {
        var trigger = new CountingTrigger();

        var result = await Handler(Requests(Order(SalesOrderSource.Web, sapDocNum: 91825)), trigger)
            .Handle(new ApproveSalesOrderCommand(41, Approver), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(0, trigger.Wakes);
    }

    [Fact]
    public async Task An_approval_refused_before_queueing_is_answered_as_before()
    {
        var trigger = new CountingTrigger();
        var service = StubProxy.For<ISalesOrderService>((method, _) =>
            method.Name == nameof(ISalesOrderService.RequestApprovalAsync)
                ? Task.FromException<SalesOrderDto>(new InvalidOperationException("Only draft or pending orders can be approved"))
                : throw new InvalidOperationException($"Unexpected call to {method.Name}"));

        var result = await Handler(service, trigger).Handle(new ApproveSalesOrderCommand(41, Approver), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("Only draft or pending orders can be approved", result.FirstError.Description);
        Assert.Equal(0, trigger.Wakes);
    }

    // ── The Web's watch ───────────────────────────────────────────────

    [Fact]
    public async Task The_page_hears_once_the_post_has_settled()
    {
        var reads = 0;
        var web = WebReads(() => ++reads switch
        {
            1 => WebPosting(),
            2 => throw new HttpRequestException("The API restarted."),
            3 => WebPosting(),
            _ => new WebOrder { Id = 41, OrderNumber = "SO-20261210-0001", Status = WebStatus.Approved, IsSynced = true, SAPDocNum = 91825 }
        });

        var settled = await ShopInventory.Web.Services.SalesOrderSapPostWatch.WaitForSapPostAsync(
            web, 41, CancellationToken.None, pollInterval: TimeSpan.FromMilliseconds(1), giveUpAfter: TimeSpan.FromSeconds(30));

        Assert.Equal(4, reads);
        Assert.Equal(91825, settled?.SAPDocNum);
    }

    [Fact]
    public async Task The_page_stops_watching_a_post_that_does_not_settle()
    {
        var web = WebReads(WebPosting);

        var settled = await ShopInventory.Web.Services.SalesOrderSapPostWatch.WaitForSapPostAsync(
            web, 41, CancellationToken.None, pollInterval: TimeSpan.FromMilliseconds(5), giveUpAfter: TimeSpan.FromMilliseconds(50));

        Assert.Null(settled);
    }

    [Fact]
    public void The_page_says_how_the_post_went()
    {
        Assert.Equal(
            ("Order SO-1 posted to SAP as Doc #91825.", true),
            ShopInventory.Web.Services.SalesOrderSapPostWatch.Describe(
                new WebOrder { OrderNumber = "SO-1", IsSynced = true, SAPDocNum = 91825 }));
        Assert.Equal(
            ("Order SO-1 was not posted to SAP: Customer is inactive", false),
            ShopInventory.Web.Services.SalesOrderSapPostWatch.Describe(
                new WebOrder { OrderNumber = "SO-1", Status = WebStatus.Pending, SyncError = "Customer is inactive" }));
        Assert.Equal(
            ("SAP did not confirm whether it took order SO-1. Approving it again in a few minutes looks for it in SAP first.", false),
            ShopInventory.Web.Services.SalesOrderSapPostWatch.Describe(
                new WebOrder { OrderNumber = "SO-1", Status = WebStatus.Pending, SyncError = "The SAP posting result is uncertain for sales order SO-1." }));
        Assert.Equal(
            ("Order SO-1 was not posted to SAP and is waiting for approval again.", false),
            ShopInventory.Web.Services.SalesOrderSapPostWatch.Describe(
                new WebOrder { OrderNumber = "SO-1", Status = WebStatus.Pending }));
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static SalesOrderPostRequest Request() => new(41, "SO-20261210-0001", ApprovedAt, Approver);

    private static SalesOrderDto Order(SalesOrderSource source, int? sapDocNum = null) => new()
    {
        Id = 41,
        OrderNumber = "SO-20261210-0001",
        CardCode = "CUST001",
        CardName = "Corner Shop",
        Status = sapDocNum.HasValue ? SalesOrderStatus.Approved : SalesOrderStatus.Pending,
        SAPDocNum = sapDocNum,
        IsSynced = sapDocNum.HasValue,
        Source = source,
        CreatedByUserId = Rep,
        CreatedByUserName = "rep7"
    };

    private static SalesOrderApprovalPostResult Posted(SalesOrderDto order) =>
        new(SalesOrderApprovalPostOutcome.Posted, Approver, order, null);

    private static SalesOrderApprovalPostResult Refused(SalesOrderDto order, Exception failure) =>
        new(SalesOrderApprovalPostOutcome.Refused, Approver, order, failure);

    private static ISalesOrderService Requests(SalesOrderDto answer) =>
        StubProxy.For<ISalesOrderService>((method, _) =>
            method.Name == nameof(ISalesOrderService.RequestApprovalAsync)
                ? Task.FromResult(answer)
                : throw new InvalidOperationException($"Unexpected call to {method.Name}"));

    private ApprovedSalesOrderPoster Poster(SalesOrderApprovalPostResult result) =>
        Poster(StubProxy.For<ISalesOrderService>((method, _) =>
            method.Name == nameof(ISalesOrderService.PostRequestedApprovalAsync)
                ? Task.FromResult(result)
                : throw new InvalidOperationException($"Unexpected call to {method.Name}")));

    private ApprovedSalesOrderPoster Poster(ISalesOrderService service) =>
        new(service, _notifications, Audit(), _context, NullLogger<ApprovedSalesOrderPoster>.Instance);

    private IAuditService Audit() => StubProxy.For<IAuditService>((method, args) =>
    {
        _audits.Add(args!);
        return Task.CompletedTask;
    });

    private SalesOrderApprovalPostJob Job(ISalesOrderService service)
    {
        var services = new ServiceCollection();
        services.AddSingleton(service);
        services.AddSingleton<INotificationService>(_notifications);
        services.AddSingleton(Audit());
        services.AddSingleton(_context);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddScoped<ApprovedSalesOrderPoster>();
        var provider = services.BuildServiceProvider();

        return new SalesOrderApprovalPostJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SalesOrderApprovalPostJob>.Instance);
    }

    private ApproveSalesOrderHandler Handler(ISalesOrderService service, ISalesOrderApprovalPostTrigger trigger) =>
        new(service, trigger, Audit(), NullLogger<ApproveSalesOrderHandler>.Instance);

    private static WebOrder WebPosting() => new()
    {
        Id = 41,
        OrderNumber = "SO-20261210-0001",
        Status = WebStatus.Pending,
        SapPostRequestedAt = ApprovedAt
    };

    private static WebSalesOrderService WebReads(Func<WebOrder> read) =>
        StubProxy.For<WebSalesOrderService>((method, _) =>
            method.Name == nameof(WebSalesOrderService.GetLocalSalesOrderByIdAsync)
                ? ReadAsync(read)
                : throw new InvalidOperationException($"Unexpected call to {method.Name}"));

    private static Task<WebOrder?> ReadAsync(Func<WebOrder> read)
    {
        try
        {
            return Task.FromResult<WebOrder?>(read());
        }
        catch (Exception ex)
        {
            return Task.FromException<WebOrder?>(ex);
        }
    }

    private sealed class CountingTrigger : ISalesOrderApprovalPostTrigger
    {
        public int Wakes { get; private set; }

        public Task TriggerAsync(CancellationToken cancellationToken)
        {
            Wakes++;
            return Task.CompletedTask;
        }
    }
}
