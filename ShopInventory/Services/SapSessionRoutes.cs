using System.Collections.Concurrent;

namespace ShopInventory.Services;

/// <summary>
/// Which Service Layer node holds each SAP session this process uses, as SAP's load balancer named it
/// in a <c>ROUTEID</c> cookie. Read and written by <see cref="Middleware.SAPSessionRouteHandler"/>.
/// </summary>
/// <remarks>
/// A singleton: both SAP clients share one session, and the HTTP client factory replaces its handlers
/// every few minutes, so the routes cannot live in a handler. Only the most recent sessions are kept.
/// The client uses one at a time; an older one matters only to requests still in flight on it when a
/// new login replaced it.
/// </remarks>
public sealed class SapSessionRoutes
{
    /// <summary>How many sessions are remembered. Far more than are ever in use at once.</summary>
    internal const int Capacity = 8;

    private readonly ConcurrentDictionary<string, Entry> _routes = new(StringComparer.Ordinal);
    private long _sequence;

    private readonly record struct Entry(string Route, long Sequence);

    /// <summary>The node that holds <paramref name="sessionId"/>, or null when none has been named.</summary>
    public string? RouteOf(string sessionId) =>
        _routes.TryGetValue(sessionId, out var entry) ? entry.Route : null;

    /// <summary>Records that <paramref name="sessionId"/> is held by the node <paramref name="route"/>.</summary>
    /// <returns>The node it was recorded on before, or null when it had none.</returns>
    public string? Remember(string sessionId, string route)
    {
        string? previous = null;
        _routes.AddOrUpdate(
            sessionId,
            _ => new Entry(route, Interlocked.Increment(ref _sequence)),
            (_, existing) =>
            {
                previous = existing.Route;
                return new Entry(route, Interlocked.Increment(ref _sequence));
            });

        if (_routes.Count > Capacity)
        {
            ForgetOldest();
        }

        return previous;
    }

    /// <summary>How many sessions are remembered, for tests.</summary>
    internal int Count => _routes.Count;

    private void ForgetOldest()
    {
        var oldest = _routes
            .OrderBy(pair => pair.Value.Sequence)
            .Take(_routes.Count - Capacity)
            .ToList();

        foreach (var pair in oldest)
        {
            _routes.TryRemove(pair);
        }
    }
}
