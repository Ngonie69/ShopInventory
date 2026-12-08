using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Middleware;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Each SAP request goes to the Service Layer node that holds its session, as SAP documents: the
/// <c>ROUTEID</c> the load balancer set at login goes back with <c>B1SESSION</c> on every request.
/// </summary>
/// <remarks>
/// The client sent <c>B1SESSION</c> alone, so the balancer spread one session over all of KFLDB's
/// nodes, and a node handed a session it did not create logs it in again before answering. These pin
/// what the route handler adds, what it learns from SAP's answers, and what it leaves alone.
/// </remarks>
public sealed class SapSessionRouteTests
{
    private readonly SapSessionRoutes _routes = new();
    private readonly FakeLoadBalancer _sap = new();

    [Fact]
    public async Task After_login_every_request_on_the_session_goes_to_the_node_that_logged_it_in()
    {
        using var client = Client();

        _sap.Next = LoginAnswer("PTRzIjYK-weN6", ".node3");
        await client.PostAsync("Login", new StringContent("{}"));
        await client.SendAsync(Get("Items('A1')", "B1SESSION=PTRzIjYK-weN6"));

        Assert.Equal("B1SESSION=PTRzIjYK-weN6; ROUTEID=.node3", _sap.CookiesSent[^1]);
    }

    [Fact]
    public async Task The_login_is_left_for_the_balancer_to_place()
    {
        using var client = Client();
        _sap.Next = LoginAnswer("first", ".node1");
        await client.PostAsync("Login", new StringContent("{}"));

        _sap.Next = LoginAnswer("second", ".node2");
        await client.PostAsync("Login", new StringContent("{}"));

        Assert.All(_sap.CookiesSent, cookie => Assert.Null(cookie));
    }

    [Fact]
    public async Task A_session_no_answer_has_placed_is_sent_as_written_and_placed_by_the_answer()
    {
        using var client = Client();

        _sap.Next = () => WithCookies(new HttpResponseMessage(HttpStatusCode.OK), "ROUTEID=.node2; path=/;Secure;SameSite=None");
        await client.SendAsync(Get("Items('A1')", "B1SESSION=borrowed"));
        await client.SendAsync(Get("Items('A2')", "B1SESSION=borrowed"));

        Assert.Equal(["B1SESSION=borrowed", "B1SESSION=borrowed; ROUTEID=.node2"], _sap.CookiesSent);
    }

    /// <summary>
    /// The balancer only sets <c>ROUTEID</c> on a request that named a route when that node stopped
    /// answering and it sent the request elsewhere. That node has logged the session in now, so the
    /// session follows it rather than going back to the one that failed.
    /// </summary>
    [Fact]
    public async Task A_session_the_balancer_moves_follows_it_to_the_new_node()
    {
        using var client = Client();
        _sap.Next = LoginAnswer("PTRzIjYK-weN6", ".node1");
        await client.PostAsync("Login", new StringContent("{}"));

        _sap.Next = () => WithCookies(new HttpResponseMessage(HttpStatusCode.OK), "ROUTEID=.node4; path=/");
        await client.SendAsync(Get("Items('A1')", "B1SESSION=PTRzIjYK-weN6"));
        await client.SendAsync(Get("Items('A2')", "B1SESSION=PTRzIjYK-weN6"));

        Assert.Equal(
            ["B1SESSION=PTRzIjYK-weN6; ROUTEID=.node1", "B1SESSION=PTRzIjYK-weN6; ROUTEID=.node4"],
            _sap.CookiesSent.Skip(1));
    }

    [Fact]
    public async Task A_request_already_naming_a_node_is_sent_as_written()
    {
        using var client = Client();
        _sap.Next = LoginAnswer("PTRzIjYK-weN6", ".node1");
        await client.PostAsync("Login", new StringContent("{}"));

        await client.SendAsync(Get("Items('A1')", "B1SESSION=PTRzIjYK-weN6; ROUTEID=.node2"));

        Assert.Equal("B1SESSION=PTRzIjYK-weN6; ROUTEID=.node2", _sap.CookiesSent[^1]);
    }

    /// <summary>
    /// A request still in flight on the session a new login replaced goes to that session's node, not
    /// the new one's, where it would be logged in again.
    /// </summary>
    [Fact]
    public async Task Each_session_goes_to_its_own_node()
    {
        using var client = Client();
        _sap.Next = LoginAnswer("old", ".node1");
        await client.PostAsync("Login", new StringContent("{}"));
        _sap.Next = LoginAnswer("new", ".node2");
        await client.PostAsync("Login", new StringContent("{}"));

        await client.SendAsync(Get("Items('A1')", "B1SESSION=new"));
        await client.SendAsync(Get("Items('A2')", "B1SESSION=old"));

        Assert.Equal(["B1SESSION=new; ROUTEID=.node2", "B1SESSION=old; ROUTEID=.node1"], _sap.CookiesSent.Skip(2));
    }

    [Fact]
    public async Task A_request_with_no_session_is_sent_as_written()
    {
        using var client = Client();
        _sap.Next = LoginAnswer("PTRzIjYK-weN6", ".node1");
        await client.PostAsync("Login", new StringContent("{}"));

        // The client writes "B1SESSION=" when it has no session; nothing is known about an empty one.
        await client.SendAsync(Get("Items('A1')", "B1SESSION="));

        Assert.Equal("B1SESSION=", _sap.CookiesSent[^1]);
    }

    [Fact]
    public async Task Switched_off_nothing_is_added_and_nothing_is_learned()
    {
        using var client = Client(pinSessionToNode: false);

        _sap.Next = LoginAnswer("PTRzIjYK-weN6", ".node3");
        await client.PostAsync("Login", new StringContent("{}"));
        await client.SendAsync(Get("Items('A1')", "B1SESSION=PTRzIjYK-weN6"));

        Assert.Equal("B1SESSION=PTRzIjYK-weN6", _sap.CookiesSent[^1]);
        Assert.Null(_routes.RouteOf("PTRzIjYK-weN6"));
    }

    [Fact]
    public void Only_the_most_recent_sessions_are_remembered()
    {
        var sessions = Enumerable.Range(1, SapSessionRoutes.Capacity + 3).Select(n => $"session-{n}").ToList();

        foreach (var session in sessions)
        {
            _routes.Remember(session, ".node1");
        }

        Assert.Equal(SapSessionRoutes.Capacity, _routes.Count);
        Assert.Null(_routes.RouteOf(sessions[0]));
        Assert.Equal(".node1", _routes.RouteOf(sessions[^1]));
    }

    private HttpClient Client(bool pinSessionToNode = true) =>
        new(new SAPSessionRouteHandler(
            _routes,
            Options.Create(new SAPSettings { PinSessionToNode = pinSessionToNode }),
            NullLogger<SAPSessionRouteHandler>.Instance)
        {
            InnerHandler = _sap
        })
        {
            BaseAddress = new Uri("https://sap.invalid/b1s/v1/")
        };

    private static HttpRequestMessage Get(string path, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return request;
    }

    /// <summary>What SAP answers a login with: the session, and the node the balancer chose for it.</summary>
    private static Func<HttpResponseMessage> LoginAnswer(string sessionId, string route) =>
        () => WithCookies(
            new HttpResponseMessage(HttpStatusCode.OK),
            $"B1SESSION={sessionId};HttpOnly;",
            $"ROUTEID={route}; path=/;Secure;SameSite=None");

    private static HttpResponseMessage WithCookies(HttpResponseMessage response, params string[] cookies)
    {
        foreach (var cookie in cookies)
        {
            response.Headers.TryAddWithoutValidation("Set-Cookie", cookie);
        }

        return response;
    }

    /// <summary>Records the cookie each request reached SAP with, and answers with <see cref="Next"/>.</summary>
    private sealed class FakeLoadBalancer : HttpMessageHandler
    {
        public List<string?> CookiesSent { get; } = [];

        public Func<HttpResponseMessage> Next { get; set; } = () => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CookiesSent.Add(request.Headers.TryGetValues("Cookie", out var values) ? string.Join("; ", values) : null);
            return Task.FromResult(Next());
        }
    }
}
