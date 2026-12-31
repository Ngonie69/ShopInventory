using static ShopInventory.Web.Components.Pages.UserActivity;

namespace ShopInventory.Web.Services;

/// <summary>The part of an audit row that counting and de-duplicating need.</summary>
internal sealed record AuditKeyRow(int Id, DateTime Timestamp, string Username, string Action, bool IsSuccess, long Key);

/// <summary>
/// A period of the merged audit log, counted: the API's totals, plus every row that was counted here.
/// </summary>
internal sealed class AuditFigures
{
    private readonly Dictionary<string, NameCount> _users = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NameCount> _actions = new(StringComparer.Ordinal);
    private readonly int[] _hours = new int[24];

    /// <param name="api">The API's totals, or null when it could not answer.</param>
    public AuditFigures(ApiActivityFigures? api)
    {
        ApiUnavailable = api is null;
        if (api is null)
            return;

        Total = api.TotalActions;
        Failed = api.FailedActions;

        foreach (var user in api.Users)
            Count(_users, user.Name, user.Count, user.LastActivityAt);

        foreach (var action in api.Actions)
            Count(_actions, action.Name, action.Count, action.LastActivityAt);

        for (var hour = 0; hour < Math.Min(_hours.Length, api.Hours.Length); hour++)
            _hours[hour] = api.Hours[hour];
    }

    /// <summary>Whether the API's rows are missing from the figures.</summary>
    public bool ApiUnavailable { get; }

    public int Total { get; private set; }

    public int Failed { get; private set; }

    public void Add(AuditKeyRow row)
    {
        Total++;
        if (!row.IsSuccess)
            Failed++;

        _hours[row.Timestamp.Hour]++;
        Count(_users, row.Username, 1, row.Timestamp);
        Count(_actions, row.Action, 1, row.Timestamp);
    }

    public ActivityStats ToStats() => new()
    {
        ActiveUsers = WhateverTheCase(_users).Count(),
        TotalActions = Total,
        LoginCount = _actions
            .Where(action => action.Key.Contains("Login", StringComparison.OrdinalIgnoreCase))
            .Sum(action => action.Value.Count),
        FailedActions = Failed,
        ApiUnavailable = ApiUnavailable
    };

    public List<UserActivitySummary> MostActiveUsers(int count) => WhateverTheCase(_users)
        .OrderByDescending(user => user.Count)
        .ThenByDescending(user => user.Newest)
        .Take(count)
        .Select(user => new UserActivitySummary
        {
            Username = user.Name,
            ActionCount = user.Count,
            LastActivityAt = user.Newest
        })
        .ToList();

    public List<ActionCount> ActionBreakdown() => _actions
        .OrderByDescending(action => action.Value.Count)
        .ThenByDescending(action => action.Value.Newest)
        .Select(action => new ActionCount { Action = action.Key, Count = action.Value.Count })
        .ToList();

    public List<HourlyCount> HourlyActivity() => _hours
        .Select((count, hour) => new HourlyCount { Hour = hour, Count = count })
        .ToList();

    public List<string> Users() => WhateverTheCase(_users).Select(user => user.Name).OrderBy(name => name).ToList();

    public List<string> Actions() => WhateverTheCase(_actions).Select(action => action.Name).OrderBy(name => name).ToList();

    private static void Count(Dictionary<string, NameCount> names, string name, int count, DateTime newest)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        names[name] = names.TryGetValue(name, out var seen)
            ? new NameCount(seen.Count + count, seen.Newest > newest ? seen.Newest : newest)
            : new NameCount(count, newest);
    }

    /// <summary>Names that differ only in case, as one, in the spelling used last.</summary>
    private static IEnumerable<(string Name, int Count, DateTime Newest)> WhateverTheCase(Dictionary<string, NameCount> names) =>
        names
            .GroupBy(name => name.Key, StringComparer.OrdinalIgnoreCase)
            .Select(spellings =>
            {
                var newest = spellings.MaxBy(spelling => spelling.Value.Newest);
                return (newest.Key, spellings.Sum(spelling => spelling.Value.Count), newest.Value.Newest);
            });

    private readonly record struct NameCount(int Count, DateTime Newest);
}
