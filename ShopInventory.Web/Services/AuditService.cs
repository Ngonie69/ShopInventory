using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Web.Common;
using ShopInventory.Web.Data;
using static ShopInventory.Web.Components.Pages.UserActivity;

namespace ShopInventory.Web.Services;

public interface IAuditService
{
    /// <summary>
    /// Central Africa Time (CAT) timezone - UTC+2
    /// </summary>
    static TimeZoneInfo CatTimeZone => TimeZoneInfo.CreateCustomTimeZone("CAT", TimeSpan.FromHours(2), "Central Africa Time", "Central Africa Time");

    /// <summary>
    /// Convert UTC DateTime to CAT timezone
    /// </summary>
    static DateTime ToCAT(DateTime utcDateTime) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcDateTime, DateTimeKind.Utc), CatTimeZone);

    /// <summary>
    /// Convert CAT local DateTime to UTC (returns DateTime with Kind=Utc)
    /// </summary>
    static DateTime ToUTC(DateTime catDateTime)
    {
        // Treat the input as CAT time (UTC+2) and convert to UTC
        var utcTime = DateTime.SpecifyKind(catDateTime, DateTimeKind.Unspecified);
        var converted = TimeZoneInfo.ConvertTimeToUtc(utcTime, CatTimeZone);
        return DateTime.SpecifyKind(converted, DateTimeKind.Utc);
    }

    Task LogAsync(string action, string username, string userRole, string? entityType = null,
        string? entityId = null, string? details = null, string? pageUrl = null,
        bool isSuccess = true, string? errorMessage = null);

    // Simplified version for easy logging
    Task LogAsync(string action, string? entityType = null, string? entityId = null);

    // Simplified version with success/failure info (auto-resolves current user)
    Task LogAsync(string action, string? entityType, string? entityId, string? details, bool isSuccess, string? errorMessage = null);

    /// <summary>One page of the log, the API's rows and this app's merged, newest first.</summary>
    Task<AuditLogPageResult> GetLogPageAsync(DateTime? fromDate = null, DateTime? toDate = null,
        string? username = null, string? action = null, int page = 1, int pageSize = 50);

    Task<AuditLogCount> GetLogCountAsync(DateTime? fromDate = null, DateTime? toDate = null,
        string? username = null, string? action = null);

    /// <summary>
    /// Every matching row, for an export. It downloads all of them, so no page may draw itself from it.
    /// Throws when the API's rows cannot all be read: a file that is missing some does not look it.
    /// </summary>
    Task<List<AuditLog>> GetAllLogsAsync(DateTime? fromDate = null, DateTime? toDate = null,
        string? username = null, string? action = null);

    /// <summary>
    /// The signed-in user's own recent activity: the API's rows from the caller-scoped
    /// api/useractivity/me, merged with this app's legacy rows for the same username.
    /// </summary>
    Task<MyAuditActivity> GetMyRecentActivityAsync(string username, int count = 10);

    /// <summary>Every username and action on record, for the filters.</summary>
    Task<AuditFilterOptions> GetFilterOptionsAsync();
    Task CleanupOldLogsAsync(int retentionDays);

    // Activity Dashboard methods
    Task<ActivityStats> GetActivityStatsAsync(DateTime startDate, DateTime endDate);

    /// <param name="knownTotal">
    /// The total this filter gave before, when only the page changes. Without it the rows are counted again.
    /// </param>
    Task<ActivityLogResult> GetActivityLogsAsync(DateTime startDate, DateTime endDate, string? username = null,
        string? action = null, int page = 1, int pageSize = 50, int? knownTotal = null);
    Task<ActivityDashboardResult> GetActivityDashboardAsync(
        DateTime startDate,
        DateTime endDate,
        string? username = null,
        string? action = null,
        int page = 1,
        int pageSize = 50);
}

public class ActivityStats
{
    public int ActiveUsers { get; set; }
    public int TotalActions { get; set; }
    public int LoginCount { get; set; }
    public int FailedActions { get; set; }

    /// <summary>The API could not be read, so this counts only the rows this app recorded.</summary>
    public bool ApiUnavailable { get; set; }
}

public class ActivityLogResult
{
    public List<ActivityLog> Items { get; set; } = new();
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }

    /// <summary>The API could not be read, so the rows or their total are only what this app recorded.</summary>
    public bool ApiUnavailable { get; set; }
}

public sealed class ActivityDashboardResult
{
    public ActivityStats Stats { get; init; } = new();
    public List<UserActivitySummary> MostActiveUsers { get; init; } = [];
    public List<ActionCount> ActionBreakdown { get; init; } = [];
    public List<HourlyCount> HourlyActivity { get; init; } = [];
    public ActivityLogResult Activities { get; init; } = new();
    public List<string> Users { get; init; } = [];
    public List<string> Actions { get; init; } = [];
}

public class AuditLogPageResult
{
    public List<AuditLog> Items { get; set; } = new();
    public bool HasMore { get; set; }

    /// <summary>The API could not be read, so these are only the rows this app recorded.</summary>
    public bool ApiUnavailable { get; set; }
}

/// <summary>
/// How many rows match. When <paramref name="ApiUnavailable"/>, only the ones this app recorded are counted.
/// </summary>
public sealed record AuditLogCount(int Total, bool ApiUnavailable);

/// <summary>
/// The names to filter by. When <paramref name="ApiUnavailable"/>, only the ones this app recorded are listed.
/// </summary>
public sealed record AuditFilterOptions(List<string> Users, List<string> Actions, bool ApiUnavailable);

internal sealed class ApiPagedResult<T>
{
    public List<T> Items { get; set; } = new();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
}

internal sealed class ApiAuditLogItem
{
    public int Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string? UserRole { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? EntityType { get; set; }
    public string? EntityId { get; set; }
    public string? Details { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public string? PageUrl { get; set; }
    public bool IsSuccess { get; set; }
    public string? ErrorMessage { get; set; }
    public string? AppVersion { get; set; }
    public string? DeviceModel { get; set; }
    public DateTime Timestamp { get; set; }
}

internal sealed class ApiAuditFilterOptions
{
    public List<string> Users { get; set; } = new();
    public List<string> Actions { get; set; } = new();
}

/// <summary>The API's UserActivityFiguresDto, from api/useractivity/figures.</summary>
internal sealed class ApiActivityFigures
{
    public int TotalActions { get; set; }
    public int FailedActions { get; set; }
    public List<ApiNameCount> Users { get; set; } = [];
    public List<ApiNameCount> Actions { get; set; } = [];
    public int[] Hours { get; set; } = [];
    public List<AuditKeyRow> Shared { get; set; } = [];
}

internal sealed record ApiNameCount(string Name, int Count, DateTime LastActivityAt);

/// <summary>The API's UserActivityPageDto, from api/useractivity/page.</summary>
internal sealed class ApiActivityPage
{
    public List<ApiActivityPageRow> Rows { get; set; } = [];
    public bool HasMore { get; set; }
}

/// <summary>One row of the page: the API's, or the id of one of this app's.</summary>
internal sealed record ApiActivityPageRow(ApiAuditLogItem? Activity, int? CallerRowId);

/// <summary>
/// The fields of the API's UserActivitySummary this app reads, from api/useractivity/me.
/// </summary>
internal sealed class ApiMyActivityResponse
{
    public int ActionsToday { get; set; }
    public int ActionsThisWeek { get; set; }
    public List<ApiAuditLogItem> RecentActivities { get; set; } = new();
}

/// <summary>
/// A user's own recent audit rows, newest first, with the API's counts for today and this week. The
/// counts are null when the API could not answer, so a caller can fall back instead of showing zero.
/// </summary>
public sealed record MyAuditActivity(List<AuditLog> Items, int? ActionsToday, int? ActionsThisWeek);

public class AuditService : IAuditService
{
    private readonly IDbContextFactory<WebAppDbContext> _dbContextFactory;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AuditService> _logger;
    private readonly AuthenticationStateProvider _authStateProvider;
    private readonly WebClientAuditContext _clientAuditContext;

    /// <summary>
    /// Rows a request, for an export. At 500 an export of more than 50,000 rows made more requests in a
    /// minute than the API allows.
    /// </summary>
    private const int ApiExportPageSize = 5000;

    private const int LocalAuditBatchSize = 5000;

    /// <summary>Read beyond the page at first, so a few repeats do not cost a second query.</summary>
    private const int RowsToSpare = 200;

    public AuditService(
        IDbContextFactory<WebAppDbContext> dbContextFactory,
        HttpClient httpClient,
        ILogger<AuditService> logger,
        AuthenticationStateProvider authStateProvider,
        WebClientAuditContext clientAuditContext)
    {
        _dbContextFactory = dbContextFactory;
        _httpClient = httpClient;
        _logger = logger;
        _authStateProvider = authStateProvider;
        _clientAuditContext = clientAuditContext;
    }

    public async Task LogAsync(string action, string username, string userRole, string? entityType = null,
        string? entityId = null, string? details = null, string? pageUrl = null,
        bool isSuccess = true, string? errorMessage = null)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();

            var log = new AuditLog
            {
                Action = action,
                Username = username,
                UserRole = userRole,
                EntityType = entityType,
                EntityId = entityId,
                Details = details,
                IpAddress = TruncateOrNull(_clientAuditContext.IpAddress, 50),
                UserAgent = TruncateOrNull(_clientAuditContext.UserAgent, 500),
                PageUrl = pageUrl,
                IsSuccess = isSuccess,
                ErrorMessage = errorMessage,
                Timestamp = DateTime.UtcNow
            };

            db.AuditLogs.Add(log);
            await db.SaveChangesAsync();

            _logger.LogDebug("Audit log created: {Action} by {Username}", action, username);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create audit log for action {Action}", action);
        }
    }

    private static string? TruncateOrNull(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    public async Task<AuditLogPageResult> GetLogPageAsync(DateTime? fromDate = null, DateTime? toDate = null,
        string? username = null, string? action = null, int page = 1, int pageSize = 50)
    {
        var (startDateUtc, endDateUtc) = NormalizeAuditDateRange(fromDate, toDate);
        return await ReadPageAsync(new AuditLogFilter(startDateUtc, endDateUtc, username, action), page, pageSize);
    }

    public async Task<AuditLogCount> GetLogCountAsync(DateTime? fromDate = null, DateTime? toDate = null,
        string? username = null, string? action = null)
    {
        var (startDateUtc, endDateUtc) = NormalizeAuditDateRange(fromDate, toDate);
        var figures = await ReadFiguresAsync(new AuditLogFilter(startDateUtc, endDateUtc, username, action));
        return new AuditLogCount(figures.Total, figures.ApiUnavailable);
    }

    public async Task<List<AuditLog>> GetAllLogsAsync(DateTime? fromDate = null, DateTime? toDate = null,
        string? username = null, string? action = null)
    {
        var (startDateUtc, endDateUtc) = NormalizeAuditDateRange(fromDate, toDate);

        var apiLogs = new List<AuditLog>();
        for (var page = 1; ; page++)
        {
            var response = await _httpClient.GetFromJsonAsync<ApiPagedResult<ApiAuditLogItem>>(
                BuildApiActivityUrl(page, ApiExportPageSize, startDateUtc, endDateUtc, username, action));

            if (response?.Items is not { Count: > 0 } items)
                break;

            apiLogs.AddRange(items.Select(MapToAuditLog));

            if (items.Count < ApiExportPageSize || page >= response.TotalPages)
                break;
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var localLogs = await BuildLocalAuditQuery(db, startDateUtc, endDateUtc, username, action).ToListAsync();

        return DeduplicateLogs(localLogs.Concat(apiLogs));
    }

    public async Task<AuditFilterOptions> GetFilterOptionsAsync()
    {
        var localTask = GetLocalNamesAsync();
        var apiTask = GetApiAuditFilterOptionsAsync();

        await Task.WhenAll(localTask, apiTask);

        var (localUsers, localActions) = localTask.Result;
        var api = apiTask.Result;
        return new AuditFilterOptions(
            Merge(localUsers, api?.Users),
            Merge(localActions, api?.Actions),
            ApiUnavailable: api is null);

        static List<string> Merge(List<string> local, List<string>? fromApi) => local
            .Concat(fromApi ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task CleanupOldLogsAsync(int retentionDays)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync();

            var cutoffDate = DateTime.UtcNow.AddDays(-retentionDays);
            var deletedCount = await db.AuditLogs
                .Where(l => l.Timestamp < cutoffDate)
                .ExecuteDeleteAsync();

            _logger.LogInformation("Cleaned up {Count} audit logs older than {Days} days", deletedCount, retentionDays);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cleanup old audit logs");
        }
    }

    public async Task LogAsync(string action, string? entityType = null, string? entityId = null)
    {
        // Auto-resolve current user from auth state
        var username = "System";
        var role = "System";
        try
        {
            var authState = await _authStateProvider.GetAuthenticationStateAsync();
            if (authState.User?.Identity?.IsAuthenticated == true)
            {
                username = authState.User.Identity.Name ?? "Unknown";
                role = authState.User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? "User";
            }
        }
        catch { /* fallback to System */ }
        await LogAsync(action, username, role, entityType, entityId);
    }

    public async Task LogAsync(string action, string? entityType, string? entityId, string? details, bool isSuccess, string? errorMessage = null)
    {
        var username = "System";
        var role = "System";
        try
        {
            var authState = await _authStateProvider.GetAuthenticationStateAsync();
            if (authState.User?.Identity?.IsAuthenticated == true)
            {
                username = authState.User.Identity.Name ?? "Unknown";
                role = authState.User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? "User";
            }
        }
        catch { /* fallback to System */ }
        await LogAsync(action, username, role, entityType, entityId, details, null, isSuccess, errorMessage);
    }

    public async Task<ActivityStats> GetActivityStatsAsync(DateTime startDate, DateTime endDate)
    {
        var period = new AuditLogFilter(ToUtcInstant(startDate), ToUtcInstant(endDate));

        // The admin dashboard reads today's figures on every view, and counting them reads the whole
        // day's log. Shared by every open dashboard for a minute instead.
        var stats = await SharedFigures.GetAsync(
            $"activity:{startDate:o}:{endDate:o}",
            SharedFigures.LifetimeFor(startDate),
            async () =>
            {
                var figures = await ReadFiguresAsync(period);

                // Null is a load that failed, which is not kept: the next view asks the API again.
                return figures.ApiUnavailable ? null : figures.ToStats();
            });

        return stats ?? (await CountOwnRowsAsync(period)).ToStats();
    }

    public async Task<ActivityLogResult> GetActivityLogsAsync(DateTime startDate, DateTime endDate, string? username = null,
        string? action = null, int page = 1, int pageSize = 50, int? knownTotal = null)
    {
        var filter = new AuditLogFilter(ToUtcInstant(startDate), ToUtcInstant(endDate), username, action, IgnoreCase: true);
        var pageTask = ReadPageAsync(filter, page, pageSize);
        var figuresTask = knownTotal is null ? ReadFiguresAsync(filter) : null;

        await Task.WhenAll(pageTask, figuresTask ?? Task.CompletedTask);

        var figures = figuresTask?.Result;
        return ToActivityLogResult(
            pageTask.Result, pageSize, knownTotal ?? figures!.Total, figures?.ApiUnavailable == true);
    }

    public async Task<ActivityDashboardResult> GetActivityDashboardAsync(
        DateTime startDate,
        DateTime endDate,
        string? username = null,
        string? action = null,
        int page = 1,
        int pageSize = 50)
    {
        // The figures are for everyone in the period; the filters narrow the list under them.
        var period = new AuditLogFilter(ToUtcInstant(startDate), ToUtcInstant(endDate));
        var listed = period with { Username = username, Action = action, IgnoreCase = true };
        var isNarrowed = !string.IsNullOrWhiteSpace(username) || !string.IsNullOrWhiteSpace(action);

        var figuresTask = ReadFiguresAsync(period);
        var listedFiguresTask = isNarrowed ? ReadFiguresAsync(listed) : figuresTask;
        var pageTask = ReadPageAsync(listed, page, pageSize);

        await Task.WhenAll(figuresTask, listedFiguresTask, pageTask);

        var figures = figuresTask.Result;
        var listedFigures = listedFiguresTask.Result;
        return new ActivityDashboardResult
        {
            Stats = figures.ToStats(),
            MostActiveUsers = figures.MostActiveUsers(10),
            ActionBreakdown = figures.ActionBreakdown(),
            HourlyActivity = figures.HourlyActivity(),
            Activities = ToActivityLogResult(
                pageTask.Result, pageSize, listedFigures.Total, listedFigures.ApiUnavailable),
            Users = figures.Users(),
            Actions = figures.Actions()
        };
    }

    private static ActivityLogResult ToActivityLogResult(
        AuditLogPageResult page, int pageSize, int totalCount, bool totalLacksApi) => new()
    {
        Items = page.Items.Select(MapToActivityLog).ToList(),
        TotalCount = totalCount,
        TotalPages = (int)Math.Ceiling(totalCount / (double)Math.Max(1, pageSize)),
        ApiUnavailable = page.ApiUnavailable || totalLacksApi
    };

    /// <summary>
    /// Counts the merged log of a period with one request, whatever the size of the log.
    /// </summary>
    /// <remarks>
    /// Whether two rows are one action depends only on rows with the same key, so each key is counted
    /// in one place. The API counts the keys this app has no row for. For the others it sends its rows
    /// back, and they are counted here together with this app's.
    /// </remarks>
    private async Task<AuditFigures> ReadFiguresAsync(AuditLogFilter filter)
    {
        var ownRows = await ReadOwnRowsAsync(filter);
        var api = await PostToApiAsync<ApiActivityFigures>("api/useractivity/figures", new
        {
            StartDate = filter.From,
            EndDate = filter.To,
            filter.Username,
            filter.Action,
            filter.IgnoreCase,
            CallerKeys = ownRows.Select(row => row.Key).Distinct().ToList()
        });

        return Count(new AuditFigures(api), ownRows.Concat(api?.Shared ?? []));
    }

    /// <summary>The figures without the API's rows, for when it cannot be read.</summary>
    private async Task<AuditFigures> CountOwnRowsAsync(AuditLogFilter filter) =>
        Count(new AuditFigures(api: null), await ReadOwnRowsAsync(filter));

    private static AuditFigures Count(AuditFigures figures, IEnumerable<AuditKeyRow> rows)
    {
        var repeats = new AuditDuplicateFilter();
        foreach (var row in rows.OrderByDescending(row => row.Timestamp).ThenByDescending(row => row.Id))
        {
            if (repeats.Keep(row.Key, row.Timestamp))
                figures.Add(row);
        }

        return figures;
    }

    /// <summary>
    /// Reads one page of the merged log with one request, whatever the size of the log.
    /// </summary>
    /// <remarks>
    /// The API does the merge. It is sent the time and key of each of this app's rows down to the end
    /// of the page, and answers with its own rows whole and this app's by id.
    /// </remarks>
    private async Task<AuditLogPageResult> ReadPageAsync(AuditLogFilter filter, int page, int pageSize)
    {
        var take = Math.Max(1, pageSize);
        var skip = checked((Math.Max(1, page) - 1) * take);

        await using var db = await _dbContextFactory.CreateDbContextAsync();

        // The API's rows can only push these further down, so one more than the page needs is enough.
        var ownRows = new List<AuditKeyRow>();
        var ownKept = new List<int>();
        var repeats = new AuditDuplicateFilter();
        await foreach (var row in ReadNewestFirstAsync(db, filter, firstBatchSize: skip + take + RowsToSpare))
        {
            ownRows.Add(row);
            if (!repeats.Keep(row.Key, row.Timestamp))
                continue;

            ownKept.Add(row.Id);
            if (ownKept.Count > skip + take)
                break;
        }

        var merged = await PostToApiAsync<ApiActivityPage>("api/useractivity/page", new
        {
            StartDate = filter.From,
            EndDate = filter.To,
            filter.Username,
            filter.Action,
            filter.IgnoreCase,
            Skip = skip,
            Take = take,
            CallerRows = ownRows.Select(row => new { row.Id, row.Timestamp, row.Key })
        });

        var rows = merged?.Rows
            ?? ownKept.Skip(skip).Take(take).Select(id => new ApiActivityPageRow(null, id)).ToList();
        var ownIds = rows.Where(row => row.CallerRowId is not null).Select(row => row.CallerRowId!.Value).ToList();
        var ownLogs = ownIds.Count == 0
            ? []
            : await db.AuditLogs.AsNoTracking().Where(log => ownIds.Contains(log.Id)).ToDictionaryAsync(log => log.Id);

        return new AuditLogPageResult
        {
            Items = rows
                .Select(row => row.Activity is { } activity
                    ? MapToAuditLog(activity)
                    : ownLogs.GetValueOrDefault(row.CallerRowId ?? 0))
                .OfType<AuditLog>()
                .ToList(),
            HasMore = merged?.HasMore ?? ownKept.Count > skip + take,
            ApiUnavailable = merged is null
        };
    }

    private async Task<List<AuditKeyRow>> ReadOwnRowsAsync(AuditLogFilter filter)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        var rows = new List<AuditKeyRow>();
        await foreach (var row in ReadNewestFirstAsync(db, filter, LocalAuditBatchSize))
            rows.Add(row);

        return rows;
    }

    /// <summary>
    /// This app's rows, newest first, in batches: only the columns that counting and de-duplicating need.
    /// </summary>
    private static async IAsyncEnumerable<AuditKeyRow> ReadNewestFirstAsync(
        WebAppDbContext db, AuditLogFilter filter, int firstBatchSize)
    {
        var matching = BuildLocalAuditQuery(
            db, filter.From, filter.To, filter.Username, filter.Action, filter.IgnoreCase);
        var remaining = matching;
        var batchSize = Math.Clamp(firstBatchSize, 1, LocalAuditBatchSize);

        while (true)
        {
            var batch = await remaining
                .OrderByDescending(log => log.Timestamp)
                .ThenByDescending(log => log.Id)
                .Take(batchSize)
                .Select(log => new
                {
                    log.Id,
                    log.Timestamp,
                    log.Username,
                    log.UserRole,
                    log.Action,
                    log.EntityType,
                    log.EntityId,
                    log.IsSuccess,
                    // The two long columns, only where the key uses them.
                    Details = log.EntityType == null || log.EntityType == string.Empty ? log.Details : null,
                    ErrorMessage = log.IsSuccess ? null : log.ErrorMessage
                })
                .ToListAsync();

            foreach (var row in batch)
            {
                yield return new AuditKeyRow(
                    row.Id,
                    row.Timestamp,
                    row.Username,
                    row.Action,
                    row.IsSuccess,
                    AuditDuplicateRule.KeyOf(
                        row.Username, row.UserRole, row.Action, row.EntityType, row.EntityId,
                        row.Details, row.ErrorMessage, row.IsSuccess));
            }

            if (batch.Count < batchSize)
                yield break;

            // The first condition repeats what the second implies, because it is the one the index on
            // Timestamp can start from.
            var (lastId, lastTimestamp) = (batch[^1].Id, batch[^1].Timestamp);
            remaining = matching.Where(log =>
                log.Timestamp <= lastTimestamp && (log.Timestamp < lastTimestamp || log.Id < lastId));
            batchSize = LocalAuditBatchSize;
        }
    }

    /// <summary>The API's answer, or null when it could not give one. The caller has to say so on the page.</summary>
    private async Task<T?> PostToApiAsync<T>(string url, object request) where T : class
    {
        try
        {
            using var response = await _httpClient.PostAsJsonAsync(url, request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read {Url}; only this app's own audit rows are available", url);
            return null;
        }
    }

    /// <summary>
    /// The UTC instant a caller's date means.
    /// </summary>
    /// <remarks>
    /// <c>AuditLogs.Timestamp</c> is written as <see cref="DateTime.UtcNow"/> and stored as
    /// <c>timestamp with time zone</c>. Npgsql will not compare that column to a DateTime whose Kind is
    /// anything but Utc — it throws rather than converting — and every caller here was handing it one
    /// that was not: the dashboards pass <c>DateTime.Today</c>, which is Local, and the activity page's
    /// pickers produce Unspecified. The whole activity log therefore failed at the database, and the
    /// page showed only the rows the API returned.
    ///
    /// Local converts to the instant it names. Unspecified is read as local rather than as UTC, because
    /// a person choosing a date on a picker means their own day, and treating it as UTC would silently
    /// shift every boundary by the CAT offset.
    ///
    /// The same value goes to the API, so the two halves of the merged list now agree about the window.
    /// They did not before: the API was sent an offset timestamp while the local query threw.
    /// </remarks>
    private static DateTime? ToUtcInstant(DateTime? value) => value?.Kind switch
    {
        null => null,
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.Value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value.Value, DateTimeKind.Local).ToUniversalTime()
    };

    /// <summary>
    /// This app's usernames and actions, read from their indexes. SELECT DISTINCT reads every row to
    /// find them; this looks up the smallest name, then the smallest after that one, and so on.
    /// </summary>
    private async Task<(List<string> Users, List<string> Actions)> GetLocalNamesAsync()
    {
        const string usernames =
            """
            WITH RECURSIVE names AS (
                SELECT MIN("Username") AS "Value" FROM "AuditLogs" WHERE "Username" > ''
                UNION ALL
                SELECT (SELECT MIN("Username") FROM "AuditLogs" WHERE "Username" > names."Value")
                FROM names WHERE names."Value" IS NOT NULL
            )
            SELECT "Value" FROM names WHERE "Value" IS NOT NULL ORDER BY "Value"
            """;
        const string actions =
            """
            WITH RECURSIVE names AS (
                SELECT MIN("Action") AS "Value" FROM "AuditLogs" WHERE "Action" > ''
                UNION ALL
                SELECT (SELECT MIN("Action") FROM "AuditLogs" WHERE "Action" > names."Value")
                FROM names WHERE names."Value" IS NOT NULL
            )
            SELECT "Value" FROM names WHERE "Value" IS NOT NULL ORDER BY "Value"
            """;

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        return (
            await db.Database.SqlQueryRaw<string>(usernames).ToListAsync(),
            await db.Database.SqlQueryRaw<string>(actions).ToListAsync());
    }

    private async Task<ApiAuditFilterOptions?> GetApiAuditFilterOptionsAsync()
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<ApiAuditFilterOptions>("api/useractivity/filter-options");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load API audit filter options; falling back to legacy web audit logs only");
            return null;
        }
    }

    public async Task<MyAuditActivity> GetMyRecentActivityAsync(string username, int count = 10)
    {
        var take = Math.Max(1, count);

        // Not GetLogPageAsync(username: ...). That reads api/useractivity, the whole audit log narrowed
        // by whatever username the caller passes, and it needs audit.view. Only Admin holds that, and
        // the API refuses everyone else now that it checks the signed-in user rather than this app's
        // API key. The account's own history is api/useractivity/me, which takes the user from the token.
        List<AuditLog> apiItems = [];
        int? actionsToday = null;
        int? actionsThisWeek = null;
        try
        {
            var response = await _httpClient.GetFromJsonAsync<ApiMyActivityResponse>(
                $"api/useractivity/me?recentCount={take}");

            if (response is not null)
            {
                apiItems = response.RecentActivities.Select(MapToAuditLog).ToList();
                actionsToday = response.ActionsToday;
                actionsThisWeek = response.ActionsThisWeek;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load the user's own API activity; showing this app's audit rows only");
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var localItems = await BuildLocalAuditQuery(db, null, null, username, null)
            .OrderByDescending(log => log.Timestamp)
            .ThenByDescending(log => log.Id)
            .Take(take)
            .ToListAsync();

        var items = DeduplicateLogs(localItems.Concat(apiItems)).Take(take).ToList();
        return new MyAuditActivity(items, actionsToday, actionsThisWeek);
    }

    private static IQueryable<AuditLog> BuildLocalAuditQuery(
        WebAppDbContext db,
        DateTime? startDate,
        DateTime? endDate,
        string? username,
        string? action,
        bool ignoreCase = false)
    {
        var query = db.AuditLogs.AsNoTracking().AsQueryable();

        if (startDate.HasValue)
            query = query.Where(log => log.Timestamp >= startDate.Value);

        if (endDate.HasValue)
            query = query.Where(log => log.Timestamp <= endDate.Value);

        if (!string.IsNullOrWhiteSpace(username))
        {
            var upper = username.ToUpperInvariant();
            query = ignoreCase
                ? query.Where(log => log.Username.ToUpper() == upper)
                : query.Where(log => log.Username == username);
        }

        if (!string.IsNullOrWhiteSpace(action))
        {
            var upper = action.ToUpperInvariant();
            query = ignoreCase
                ? query.Where(log => log.Action.ToUpper() == upper)
                : query.Where(log => log.Action == action);
        }

        return query;
    }

    private static (DateTime? StartDateUtc, DateTime? EndDateUtc) NormalizeAuditDateRange(DateTime? fromDate, DateTime? toDate)
    {
        DateTime? startDateUtc = fromDate.HasValue ? IAuditService.ToUTC(fromDate.Value.Date) : null;
        DateTime? endDateUtc = toDate.HasValue ? IAuditService.ToUTC(toDate.Value.Date.AddDays(1)).AddTicks(-1) : null;
        return (startDateUtc, endDateUtc);
    }

    private static string BuildApiActivityUrl(
        int page,
        int pageSize,
        DateTime? startDate,
        DateTime? endDate,
        string? username = null,
        string? action = null)
    {
        var query = new List<string>
        {
            $"page={page}",
            $"pageSize={pageSize}"
        };

        if (startDate.HasValue)
            query.Add($"startDate={Uri.EscapeDataString(startDate.Value.ToString("O"))}");

        if (endDate.HasValue)
            query.Add($"endDate={Uri.EscapeDataString(endDate.Value.ToString("O"))}");

        if (!string.IsNullOrWhiteSpace(username))
            query.Add($"username={Uri.EscapeDataString(username)}");

        if (!string.IsNullOrWhiteSpace(action))
            query.Add($"action={Uri.EscapeDataString(action)}");

        return $"api/useractivity?{string.Join("&", query)}";
    }

    private static AuditLog MapToAuditLog(ApiAuditLogItem item) => new()
    {
        Id = item.Id,
        Username = item.Username ?? string.Empty,
        UserRole = item.UserRole ?? string.Empty,
        Action = item.Action ?? string.Empty,
        EntityType = item.EntityType,
        EntityId = item.EntityId,
        Details = item.Details,
        IpAddress = item.IpAddress,
        UserAgent = item.UserAgent,
        PageUrl = item.PageUrl,
        IsSuccess = item.IsSuccess,
        ErrorMessage = item.ErrorMessage,
        AppVersion = item.AppVersion,
        DeviceModel = item.DeviceModel,
        Timestamp = item.Timestamp
    };

    private static ActivityLog MapToActivityLog(AuditLog log) => new()
    {
        Username = log.Username,
        Action = log.Action,
        EntityType = log.EntityType,
        EntityId = log.EntityId,
        Details = log.Details,
        IsSuccess = log.IsSuccess,
        Timestamp = log.Timestamp
    };

    private static List<AuditLog> DeduplicateLogs(IEnumerable<AuditLog> logs)
    {
        var repeats = new AuditDuplicateFilter();

        return logs
            .OrderByDescending(log => log.Timestamp)
            .ThenByDescending(log => log.Id)
            .Where(log => repeats.Keep(
                AuditDuplicateRule.KeyOf(
                    log.Username, log.UserRole, log.Action, log.EntityType, log.EntityId,
                    log.Details, log.ErrorMessage, log.IsSuccess),
                log.Timestamp))
            .ToList();
    }

    /// <summary>Which rows to read. The dates are UTC instants, both included.</summary>
    /// <param name="IgnoreCase">Whether the username and action match whatever their case.</param>
    private sealed record AuditLogFilter(
        DateTime? From,
        DateTime? To,
        string? Username = null,
        string? Action = null,
        bool IgnoreCase = false);
}
