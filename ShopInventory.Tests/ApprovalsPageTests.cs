using System.Reflection;
using System.Security.Claims;
using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Features.Approvals;
using ShopInventory.Web.Features.Approvals.Commands.DecideApproval;
using ShopInventory.Web.Features.Approvals.Queries.GetApprovalDetail;
using ShopInventory.Web.Features.Approvals.Queries.GetApprovalQueue;
using ShopInventory.Web.Features.Approvals.Queries.GetMyDecisionsToday;
using WebErrors = ShopInventory.Web.Common.Errors.Errors;

namespace ShopInventory.Tests;

/// <summary>/approvals as it renders: the list, a source that cannot be read, and deciding.</summary>
public sealed class ApprovalsPageTests
{
    private readonly List<DecideApprovalCommand> _decided = [];
    private ErrorOr<ApprovalOutcome> _answer = new ApprovalOutcome("Recorded.");
    private bool _confirm;

    [Fact]
    public async Task The_oldest_request_is_open_and_a_source_that_failed_is_named()
    {
        await RunAsync(async (_, html) =>
        {
            var page = await html();
            Assert.True(page.IndexOf("Older", StringComparison.Ordinal) < page.IndexOf("Newer", StringComparison.Ordinal));
            Assert.Contains("Raised by Tariro", page);
            Assert.Contains("Approve it", page);
            Assert.Contains("Some approvals could not be read", page);
            Assert.Contains("Purchase orders are missing", page);
            Assert.DoesNotContain("SAP is down", page);
            Assert.Contains("Purchase orders</span><span class=\"apv-num\">&#x2013;", page);
            Assert.Contains("Waiting 3 days or more", page);
        });
    }

    [Fact]
    public async Task Turning_down_asks_for_a_reason_then_moves_to_the_next_request()
    {
        await RunAsync(async (call, html) =>
        {
            await call("StartTurnDown", null);
            await call("TurnDownAsync", null);
            Assert.Contains("Enter a reason before turning this down.", await html());
            Assert.Empty(_decided);

            await call("TurnDownAsync", "Not needed");
            var after = await html();
            Assert.Equal("Not needed", Assert.Single(_decided).Decision.Reason);
            Assert.DoesNotContain("Older", after);
            Assert.Contains("Recorded.", after);
            Assert.Contains("Raised by Farai", after);
        });
    }

    [Fact]
    public async Task What_cannot_be_undone_is_asked_twice()
    {
        _confirm = true;
        await RunAsync(async (call, html) =>
        {
            await call("ApproveAsync", null);
            Assert.Empty(_decided);
            Assert.Contains("This cannot be undone.", await html());

            await call("ConfirmAskAsync", null);
            Assert.True(Assert.Single(_decided).Decision.Approve);
        });
    }

    [Fact]
    public async Task A_refused_decision_leaves_the_request_in_place_with_the_reason()
    {
        _answer = WebErrors.Approval.DecisionFailed("Somebody else decided it.");
        await RunAsync(async (call, html) =>
        {
            await call("ApproveAsync", null);
            var after = await html();
            Assert.Contains("Older", after);
            Assert.Contains("Somebody else decided it.", after);
        });
    }

    private async Task RunAsync(Func<Func<string, string?, Task>, Func<Task<string>>, Task> body)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddSingleton(StubProxy.For<IMediator>((_, args) => Answer(args![0]!)));
        services.AddSingleton(StubProxy.Unused<IJSRuntime>());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new CreditNoteApprovalAddPageTests.InteractivePageRenderer(provider);

        Approvals? page = null;
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Admin")], "Test"));
        RenderFragment content = builder =>
        {
            builder.OpenComponent<Approvals>(0);
            builder.AddComponentReferenceCapture(1, instance => page = (Approvals)instance);
            builder.CloseComponent();
        };
        HtmlRootComponent output = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent(
            typeof(CascadingValue<Task<AuthenticationState>>),
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Value"] = Task.FromResult(new AuthenticationState(user)),
                ["IsFixed"] = true,
                ["ChildContent"] = content
            })));
        await output.QuiescenceTask;

        async Task Call(string name, string? reason) => await renderer.Dispatcher.InvokeAsync(async () =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            if (reason is not null)
            {
                typeof(Approvals).GetField("reason", hidden)!.SetValue(page, reason);
            }

            var method = typeof(Approvals).GetMethod(name, hidden) ?? throw new InvalidOperationException($"Approvals.{name} no longer exists.");
            if (method.Invoke(page, null) is Task task)
            {
                await task;
            }

            typeof(ComponentBase).GetMethod("StateHasChanged", hidden)!.Invoke(page, null);
        });

        // A static renderer never calls OnAfterRender, which is where the page starts reading.
        await renderer.Dispatcher.InvokeAsync(() => (Task)typeof(Approvals)
            .GetMethod("OnAfterRenderAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [true])!);

        await body(Call, () => renderer.Dispatcher.InvokeAsync(output.ToHtmlString));
    }

    private object Answer(object request)
    {
        switch (request)
        {
            case GetApprovalQueueQuery { Source: ApprovalSourceKind.Transfers, Lane: ApprovalLane.Waiting }:
                return Task.FromResult<ErrorOr<ApprovalQueue>>(new ApprovalQueue(
                    [Item("2", "Newer", "Farai", 0), Item("1", "Older", "Tariro", 5)]));
            case GetApprovalQueueQuery { Source: ApprovalSourceKind.PurchaseOrders }:
                return Task.FromResult<ErrorOr<ApprovalQueue>>(WebErrors.Approval.LoadFailed("SAP is down"));
            case GetApprovalQueueQuery:
                return Task.FromResult<ErrorOr<ApprovalQueue>>(ApprovalQueue.Empty);
            case GetApprovalDetailQuery:
                return Task.FromResult<ErrorOr<ApprovalDetail>>(new ApprovalDetail
                {
                    CanApprove = true, CanTurnDown = true, ApproveLabel = "Approve it",
                    ConfirmApprove = _confirm, ApproveNote = _confirm ? "This cannot be undone." : null
                });
            case GetMyDecisionsTodayQuery:
                return Task.FromResult<ErrorOr<IReadOnlyList<DecisionToday>>>(new List<DecisionToday>());
            case DecideApprovalCommand decide:
                _decided.Add(decide);
                return Task.FromResult(_answer);
            default:
                throw new InvalidOperationException($"{request.GetType().Name} was not expected.");
        }
    }

    private static ApprovalItem Item(string key, string name, string by, int days) => new()
    {
        Source = ApprovalSourceKind.Transfers, Category = ApprovalCategory.Transfers, Key = key, Kind = "Transfer", Reference = $"PT-{key}",
        Name = name, RaisedBy = by, RaisedOn = DateTime.UtcNow.AddHours(2).Date.AddDays(-days)
    };
}
