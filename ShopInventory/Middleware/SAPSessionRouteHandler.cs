using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Services;

namespace ShopInventory.Middleware;

/// <summary>
/// Sends each SAP request to the Service Layer node that holds its session, by adding the
/// <c>ROUTEID</c> cookie SAP's load balancer set for that session. Why:
/// <see cref="SAPSettings.PinSessionToNode"/>.
/// </summary>
/// <remarks>
/// <para>
/// The client writes its own <c>Cookie: B1SESSION=…</c> header in over two hundred places, so the route
/// is added here, once, rather than at each of them. It is learned from responses. The login's answer
/// sets both cookies. Any later answer that sets <c>ROUTEID</c> means the balancer moved the session,
/// because its node stopped answering, and the new node is the one to use from then on.
/// </para>
/// <para>
/// Innermost in both SAP clients, next to the socket: the handlers outside it see the request as the
/// client wrote it, and a retry the client builds afresh is routed the same way as the first try.
/// </para>
/// <para>
/// A request that already names a route is sent as written. So is one on a session no answer has named
/// a node for yet: the balancer picks one, and its answer is remembered. The login itself carries no
/// session, so the balancer spreads logins, and with them the two deployment slots, over the nodes.
/// </para>
/// <para>
/// Nothing here logs a session id. It is as good as a password to the Service Layer until it expires.
/// </para>
/// </remarks>
public sealed class SAPSessionRouteHandler(
    SapSessionRoutes routes,
    IOptions<SAPSettings> settings,
    ILogger<SAPSessionRouteHandler> logger) : DelegatingHandler
{
    internal const string SessionCookie = "B1SESSION";
    internal const string RouteCookie = "ROUTEID";

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (!settings.Value.PinSessionToNode)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        var sent = CookiesOf(request);
        var sessionId = sent.GetValueOrDefault(SessionCookie);

        if (!sent.ContainsKey(RouteCookie)
            && !string.IsNullOrEmpty(sessionId)
            && routes.RouteOf(sessionId) is { } route)
        {
            AddRoute(request, route);
        }

        var response = await base.SendAsync(request, cancellationToken);

        var set = CookiesSetBy(response);
        if (set.GetValueOrDefault(RouteCookie) is { Length: > 0 } assigned)
        {
            var loggedIn = set.GetValueOrDefault(SessionCookie);
            var session = string.IsNullOrEmpty(loggedIn) ? sessionId : loggedIn;
            if (!string.IsNullOrEmpty(session))
            {
                Remember(session, assigned, isLogin: !string.IsNullOrEmpty(loggedIn));
            }
        }

        return response;
    }

    private void Remember(string sessionId, string route, bool isLogin)
    {
        var previous = routes.Remember(sessionId, route);

        if (previous is not null && previous != route)
        {
            logger.LogWarning(
                "SAP's load balancer moved the session from Service Layer node {FromNode} to {ToNode}; its requests now go there",
                previous,
                route);
        }
        else if (previous is null)
        {
            logger.LogInformation(
                isLogin
                    ? "SAP login landed on Service Layer node {Node}; the session's requests are sent there"
                    : "SAP's load balancer placed the session on Service Layer node {Node}; its requests are sent there",
                route);
        }
    }

    private static void AddRoute(HttpRequestMessage request, string route)
    {
        var written = request.Headers.TryGetValues("Cookie", out var values)
            ? string.Join("; ", values)
            : string.Empty;

        request.Headers.Remove("Cookie");
        request.Headers.TryAddWithoutValidation(
            "Cookie",
            written.Length == 0 ? $"{RouteCookie}={route}" : $"{written}; {RouteCookie}={route}");
    }

    /// <summary>The cookies a request sends, by name.</summary>
    internal static Dictionary<string, string> CookiesOf(HttpRequestMessage request)
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!request.Headers.TryGetValues("Cookie", out var values))
        {
            return cookies;
        }

        foreach (var pair in values.SelectMany(value => value.Split(';')))
        {
            if (NameAndValue(pair) is { } cookie)
            {
                cookies[cookie.Name] = cookie.Value;
            }
        }

        return cookies;
    }

    /// <summary>The cookies a response sets, by name, without their attributes.</summary>
    internal static Dictionary<string, string> CookiesSetBy(HttpResponseMessage response)
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return cookies;
        }

        foreach (var value in values)
        {
            // "ROUTEID=.node1; path=/;Secure;SameSite=None": the cookie is what comes before the first ';'.
            if (NameAndValue(value.Split(';', 2)[0]) is { } cookie)
            {
                cookies[cookie.Name] = cookie.Value;
            }
        }

        return cookies;
    }

    private static (string Name, string Value)? NameAndValue(string pair)
    {
        var equals = pair.IndexOf('=');
        if (equals <= 0)
        {
            return null;
        }

        var name = pair[..equals].Trim();
        return name.Length == 0 ? null : (name, pair[(equals + 1)..].Trim());
    }
}
