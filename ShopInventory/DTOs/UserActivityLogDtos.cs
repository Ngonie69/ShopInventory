namespace ShopInventory.DTOs;

/// <summary>Which rows of the audit log to read, and which rows the caller holds itself.</summary>
public sealed class UserActivityFiguresRequest
{
    public DateTime? StartDate { get; init; }
    public DateTime? EndDate { get; init; }
    public string? Username { get; init; }
    public string? Action { get; init; }

    /// <summary>Whether the username and action match whatever their case.</summary>
    public bool IgnoreCase { get; init; }

    /// <summary>
    /// The <c>AuditDuplicateRule</c> keys of the caller's own rows in the period, each once. This API
    /// cannot tell whether its rows with these keys repeat the caller's, so it does not count them: it
    /// returns them in <see cref="UserActivityFiguresDto.Shared"/> for the caller to count with its own.
    /// </summary>
    public List<long> CallerKeys { get; init; } = [];
}

/// <summary>The audit log of a period, counted. An action recorded twice within five seconds counts once.</summary>
public sealed class UserActivityFiguresDto
{
    public int TotalActions { get; init; }
    public int FailedActions { get; init; }

    /// <summary>Actions per username, spelled as recorded. Rows without a username are left out.</summary>
    public List<UserActivityNameCount> Users { get; init; } = [];

    /// <summary>Actions per kind, spelled as recorded. Rows without an action are left out.</summary>
    public List<UserActivityNameCount> Actions { get; init; } = [];

    /// <summary>Actions per hour of the day in UTC, from 0 to 23.</summary>
    public int[] Hours { get; init; } = new int[24];

    /// <summary>The rows whose key the caller sent. They are in none of the figures above.</summary>
    public List<UserActivitySharedRow> Shared { get; init; } = [];
}

public sealed record UserActivityNameCount(string Name, int Count, DateTime LastActivityAt);

public sealed record UserActivitySharedRow(int Id, DateTime Timestamp, string Username, string Action, bool IsSuccess, long Key);

/// <summary>One page of the audit log merged with rows the caller holds itself.</summary>
public sealed class UserActivityPageRequest
{
    public DateTime? StartDate { get; init; }
    public DateTime? EndDate { get; init; }
    public string? Username { get; init; }
    public string? Action { get; init; }

    /// <summary>Whether the username and action match whatever their case.</summary>
    public bool IgnoreCase { get; init; }

    /// <summary>How many rows of the merged log come before the page.</summary>
    public int Skip { get; init; }

    public int Take { get; init; } = 50;

    /// <summary>
    /// The caller's own rows that match, newest first. Only as many as could reach the end of the page
    /// are needed: enough for one more than <see cref="Skip"/> plus <see cref="Take"/> without repeats.
    /// </summary>
    public List<CallerActivityRow> CallerRows { get; init; } = [];
}

/// <summary>A row the caller holds. <paramref name="Key"/> is its <c>AuditDuplicateRule</c> key.</summary>
public sealed record CallerActivityRow(int Id, DateTime Timestamp, long Key);

public sealed class UserActivityPageDto
{
    /// <summary>The page, newest first, without repeats.</summary>
    public List<UserActivityPageRow> Rows { get; init; } = [];

    public bool HasMore { get; init; }
}

/// <summary>One row of the page: this API's, or the id of one the caller sent.</summary>
public sealed record UserActivityPageRow(UserActivityItem? Activity, int? CallerRowId);
