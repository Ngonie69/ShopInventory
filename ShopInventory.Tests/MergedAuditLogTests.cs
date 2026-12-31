using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.UserActivity.Queries.GetActivityFigures;
using ShopInventory.Features.UserActivity.Queries.GetActivityFilterOptions;
using ShopInventory.Features.UserActivity.Queries.GetMergedActivityPage;
using ShopInventory.Services;
using ShopInventory.Web.Common;
using ShopInventory.Web.Data;
using ShopInventory.Web.Services;
using ApiAuditLog = ShopInventory.Models.Entities.AuditLog;
using AuditLog = ShopInventory.Web.Data.AuditLog;
using AuditService = ShopInventory.Web.Services.AuditService;

namespace ShopInventory.Tests;

/// <summary>
/// The activity pages' figures and rows, from the API's audit log and the Web's own merged.
/// </summary>
/// <remarks>
/// <para>
/// The Web used to download the API's whole log for the period, 500 rows a request, and count it in
/// memory. Now the API counts and pages it. The figures must not move for that, so the tests keep the
/// old reading (<see cref="OldReading"/>) and compare the two on the same rows.
/// </para>
/// <para>
/// The Web's service runs against the API's real handlers through JSON, each on a database of its own.
/// </para>
/// </remarks>
[Collection(nameof(SharedFigures))]
public sealed class MergedAuditLogTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _webConnection = Open();
    private readonly SqliteConnection _apiConnection = Open();
    private readonly DbContextOptions<WebAppDbContext> _webOptions;
    private readonly DbContextOptions<ApplicationDbContext> _apiOptions;
    private readonly Api _api;
    private readonly AuditService _service;

    public MergedAuditLogTests()
    {
        SharedFigures.ResetForTests();
        _webOptions = new DbContextOptionsBuilder<WebAppDbContext>().UseSqlite(_webConnection).Options;
        _apiOptions = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_apiConnection).Options;
        using (var web = new WebAppDbContext(_webOptions))
            web.Database.EnsureCreated();
        using (var api = new ApplicationDbContext(_apiOptions))
            api.Database.EnsureCreated();

        _api = new Api(_apiOptions);
        _service = new AuditService(
            new WebFactory(_webOptions),
            new HttpClient(_api) { BaseAddress = new Uri("http://api.test/") },
            NullLogger<AuditService>.Instance,
            new SignedOut(),
            new WebClientAuditContext());
    }

    public void Dispose()
    {
        SharedFigures.ResetForTests();
        _webConnection.Dispose();
        _apiConnection.Dispose();
    }

    // ── The same figures as before ──────────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task The_activity_figures_are_the_ones_the_whole_log_gave(int seed)
    {
        await SeedAsync(seed, ownRows: 300, apiRows: 500);
        var old = await OldReadingAsync(Start, End);
        Assert.True(old.Repeats > 150, $"{old.Repeats} repeats are too few to test the merge.");
        Assert.True(old.RepeatsAcross > 50, $"{old.RepeatsAcross} repeats of the other log are too few to test the merge.");

        var dashboard = await _service.GetActivityDashboardAsync(Start, End, pageSize: 25);

        Assert.False(dashboard.Stats.ApiUnavailable);
        Assert.Equal(old.Stats, Describe(dashboard.Stats));
        Assert.Equal(old.MostActive, dashboard.MostActiveUsers.Select(user => (user.Username, user.ActionCount, user.LastActivityAt!.Value)));
        Assert.Equal(old.Breakdown, dashboard.ActionBreakdown.Select(action => (action.Action, action.Count)));
        Assert.Equal(old.Hours, dashboard.HourlyActivity.Select(hour => (hour.Hour, hour.Count)));
        Assert.Equal(old.Users, dashboard.Users);
        Assert.Equal(old.Actions, dashboard.Actions);
        Assert.Equal(old.Stats, Describe(await _service.GetActivityStatsAsync(Start, End)));
    }

    /// <summary>The activity page's filters ignore case, because its lists show one spelling of each name.</summary>
    [Theory]
    [InlineData(1, "", "", 25)]
    [InlineData(2, "ADMIN", "", 10)]
    [InlineData(3, "", "login", 7)]
    [InlineData(4, "admin", "Login", 10)]
    [InlineData(5, "nobody", "", 10)]
    public async Task Every_page_of_the_activity_list_is_the_one_the_whole_log_gave(int seed, string user, string action, int pageSize)
    {
        await SeedAsync(seed, ownRows: 200, apiRows: 300);
        var old = (await OldReadingAsync(Start, End)).Rows
            .Where(row => user == "" || row.Username.Equals(user, StringComparison.OrdinalIgnoreCase))
            .Where(row => action == "" || row.Action.Equals(action, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var first = (await _service.GetActivityDashboardAsync(Start, End, user, action, 1, pageSize)).Activities;
        Assert.Equal(old.Count, first.TotalCount);
        Assert.Equal((int)Math.Ceiling(old.Count / (double)pageSize), first.TotalPages);

        for (var page = 1; page <= first.TotalPages + 1; page++)
        {
            var read = await _service.GetActivityLogsAsync(Start, End, user, action, page, pageSize);

            Assert.Equal(old.Count, read.TotalCount);
            Assert.Equal(
                old.Skip((page - 1) * pageSize).Take(pageSize).Select(row => (row.Timestamp, row.Username, row.Action, row.EntityId, row.Details)),
                read.Items.Select(row => (row.Timestamp, row.Username, row.Action, row.EntityId, row.Details)));
        }
    }

    [Theory]
    [InlineData(1, null, null, 50)]
    [InlineData(2, "admin", null, 9)]
    [InlineData(3, null, "Login", 20)]
    [InlineData(4, "Admin", "CreateInvoice", 5)]
    public async Task Every_page_of_the_audit_trail_is_the_one_the_whole_log_gave(int seed, string? user, string? action, int pageSize)
    {
        await SeedAsync(seed, ownRows: 200, apiRows: 300);

        // Harare's days, which start at 22:00 the evening before in UTC.
        var (from, to) = (new DateTime(2026, 12, 29), new DateTime(2026, 12, 30));
        var old = (await OldReadingAsync(
            new DateTime(2026, 12, 28, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 30, 22, 0, 0, DateTimeKind.Utc).AddTicks(-1),
            user, action)).Rows;
        Assert.NotEmpty(old);

        Assert.Equal(new AuditLogCount(old.Count, ApiUnavailable: false), await _service.GetLogCountAsync(from, to, user, action));

        for (var page = 1; (page - 1) * pageSize <= old.Count; page++)
        {
            var read = await _service.GetLogPageAsync(from, to, user, action, page, pageSize);

            Assert.Equal(old.Skip((page - 1) * pageSize).Take(pageSize).Select(Describe), read.Items.Select(Describe));
            Assert.Equal(old.Count > page * pageSize, read.HasMore);
        }

        Assert.Equal(old.Select(Describe), (await _service.GetAllLogsAsync(from, to, user, action)).Select(Describe));
    }

    // ── The merge ───────────────────────────────────────────────────────────

    /// <summary>
    /// The one the split could get wrong: the API counts what the Web has no row for, so a row the Web
    /// does have must be counted by the Web alone, however the repeats fall between the two.
    /// </summary>
    [Fact]
    public async Task An_action_in_both_logs_counts_once_and_again_after_five_seconds()
    {
        var at = End.AddHours(-1);
        await SaveOwnAsync(Own("tmoyo", "CreateInvoice", at, "Invoice", "42"));
        await SaveApiAsync(
            FromApi("T.Moyo", "Create Invoice", at.AddSeconds(4), "invoice", "#42"),
            FromApi("tmoyo", "CreateInvoice", at.AddSeconds(-4), "Invoice", "42"),
            FromApi("tmoyo", "CreateInvoice", at.AddSeconds(-4), "Invoice", "43"));

        var dashboard = await _service.GetActivityDashboardAsync(Start, End);

        // The newest is kept, this website's is four seconds from it, and the one eight seconds from it is kept.
        Assert.Equal(3, dashboard.Stats.TotalActions);
        Assert.Equal(["#42", "43", "42"], dashboard.Activities.Items.Select(item => item.EntityId));
        Assert.Equal(3, dashboard.Activities.TotalCount);
    }

    [Fact]
    public async Task Of_rows_written_at_the_same_moment_the_higher_id_comes_first_then_this_websites()
    {
        var at = End.AddHours(-1);
        await SaveOwnAsync(Own("own", "Login", at, details: "own 1"), Own("own", "Login", at, details: "own 2"));
        await SaveApiAsync(FromApi("api", "Login", at, details: "api 1"), FromApi("api", "Login", at, details: "api 2"), FromApi("api", "Login", at, details: "api 3"));

        string[] expected = ["api 3", "own 2", "api 2", "own 1", "api 1"];
        Assert.Equal(expected, (await _service.GetLogPageAsync(pageSize: 10)).Items.Select(row => row.Details));

        // And the same split over pages.
        Assert.Equal(["api 2", "own 1"], (await _service.GetLogPageAsync(page: 2, pageSize: 2)).Items.Select(row => row.Details));
    }

    [Fact]
    public async Task Names_that_differ_in_case_are_one_user_in_the_spelling_used_last()
    {
        await SaveOwnAsync(Own("ADMIN", "ViewStock", End.AddHours(-3)));
        await SaveApiAsync(FromApi("admin", "Login", End.AddHours(-2)), FromApi("Admin", "Logout", End.AddHours(-1)));

        var dashboard = await _service.GetActivityDashboardAsync(Start, End);

        Assert.Equal(1, dashboard.Stats.ActiveUsers);
        Assert.Equal(["Admin"], dashboard.Users);
        var user = Assert.Single(dashboard.MostActiveUsers);
        Assert.Equal(("Admin", 3, End.AddHours(-1)), (user.Username, user.ActionCount, user.LastActivityAt));
    }

    // ── How much is asked of the API ────────────────────────────────────────

    /// <summary>
    /// 12,000 rows were 24 requests a counting before. They are also more than either app reads from its
    /// database at once, so this holds the joins between those batches to the old figures too.
    /// </summary>
    [Theory]
    [InlineData(20, 30)]
    [InlineData(6_000, 12_000)]
    public async Task Opening_a_page_makes_the_same_few_requests_whatever_the_size_of_the_log(int ownRows, int apiRows)
    {
        await SeedAsync(seed: 9, ownRows, apiRows);
        var old = await OldReadingAsync(Start, End);

        var dashboard = await _service.GetActivityDashboardAsync(Start, End, pageSize: 25);
        Assert.Equal(["POST /api/useractivity/figures", "POST /api/useractivity/page"], _api.TakeRequests());
        Assert.Equal(old.Stats, Describe(dashboard.Stats));
        Assert.Equal(old.Breakdown, dashboard.ActionBreakdown.Select(action => (action.Action, action.Count)));

        // Turning to another page does not count again.
        var last = await _service.GetActivityLogsAsync(
            Start, End, page: dashboard.Activities.TotalPages, pageSize: 25, knownTotal: dashboard.Activities.TotalCount);
        Assert.Equal(["POST /api/useractivity/page"], _api.TakeRequests());
        Assert.Equal(dashboard.Activities.TotalPages, last.TotalPages);
        Assert.Equal(
            old.Rows.Skip((dashboard.Activities.TotalPages - 1) * 25).Select(row => (row.Timestamp, row.Username, row.Action)),
            last.Items.Select(row => (row.Timestamp, row.Username, row.Action)));

        await _service.GetActivityDashboardAsync(Start, End, "admin", "Login");
        Assert.Equal(3, _api.TakeRequests().Length);

        // The audit trail.
        await _service.GetFilterOptionsAsync();
        await _service.GetLogPageAsync(Start, End);
        await _service.GetLogCountAsync(Start, End);
        Assert.Equal(
            ["GET /api/useractivity/filter-options", "POST /api/useractivity/figures", "POST /api/useractivity/page"],
            _api.TakeRequests());

        // The admin dashboard.
        await _service.GetActivityStatsAsync(Start, End);
        await _service.GetLogPageAsync(pageSize: 6);
        Assert.Equal(["POST /api/useractivity/figures", "POST /api/useractivity/page"], _api.TakeRequests());
    }

    [Fact]
    public async Task The_filter_lists_name_everyone_on_record_once()
    {
        await SaveOwnAsync(Own("tmoyo", "ViewStock", Start.AddYears(-1)), Own("ADMIN", "Login", End), Own("", "Login", End));
        await SaveApiAsync(
            FromApi("rchikwanha", "Login", Start.AddYears(-2)), FromApi("admin", "Logout", End),
            FromApi("rchikwanha", "Login", End), FromApi("", "", End));

        var options = await _service.GetFilterOptionsAsync();

        Assert.Equal(["ADMIN", "rchikwanha", "tmoyo"], options.Users);
        Assert.Equal(["Login", "Logout", "ViewStock"], options.Actions);
        Assert.False(options.ApiUnavailable);
    }

    /// <summary>The whole log's names come from the indexes and a period's from its rows. They must agree.</summary>
    [Fact]
    public async Task The_api_lists_the_same_names_with_and_without_a_period()
    {
        await SeedAsync(seed: 6, ownRows: 0, apiRows: 300);
        await SaveApiAsync(FromApi("", "", End));
        await using var context = new ApplicationDbContext(_apiOptions);
        var handler = new GetActivityFilterOptionsHandler(context, NullLogger<GetActivityFilterOptionsHandler>.Instance);

        var whole = (await handler.Handle(new GetActivityFilterOptionsQuery(null, null), default)).Value;
        var period = (await handler.Handle(new GetActivityFilterOptionsQuery(Start.AddYears(-1), End.AddYears(1)), default)).Value;

        Assert.NotEmpty(whole.Users);
        Assert.Equal(period.Users, whole.Users);
        Assert.Equal(period.Actions, whole.Actions);
    }

    [Theory]
    [InlineData(-1, 10, false)]
    [InlineData(0, 0, false)]
    [InlineData(0, 1001, false)]
    [InlineData(0, 1000, true)]
    public void A_page_is_bounded(int skip, int take, bool isValid) =>
        Assert.Equal(isValid, new GetMergedActivityPageValidator()
            .Validate(new GetMergedActivityPageQuery(new UserActivityPageRequest { Skip = skip, Take = take })).IsValid);

    // ── A read that failed ──────────────────────────────────────────────────

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task When_the_api_cannot_answer_what_is_left_says_so(HttpStatusCode status)
    {
        await SaveOwnAsync(Own("tmoyo", "ViewStock", End.AddHours(-2)), Own("tmoyo", "ViewStock", End.AddHours(-1)));
        await SaveApiAsync(FromApi("rchikwanha", "Login", End.AddHours(-1)));
        _api.Refuses = _ => status;

        var dashboard = await _service.GetActivityDashboardAsync(Start, End);
        Assert.True(dashboard.Stats.ApiUnavailable);
        Assert.Equal(2, dashboard.Stats.TotalActions);
        Assert.True(dashboard.Activities.ApiUnavailable);
        Assert.Equal(["tmoyo", "tmoyo"], dashboard.Activities.Items.Select(row => row.Username));

        var page = await _service.GetLogPageAsync(page: 2, pageSize: 1);
        Assert.True(page.ApiUnavailable);
        Assert.Equal(End.AddHours(-2), Assert.Single(page.Items).Timestamp);
        Assert.False(page.HasMore);
        Assert.True((await _service.GetLogPageAsync(page: 1, pageSize: 1)).HasMore);

        Assert.Equal(new AuditLogCount(2, ApiUnavailable: true), await _service.GetLogCountAsync());
        Assert.True((await _service.GetFilterOptionsAsync()).ApiUnavailable);
    }

    /// <summary>The figures and the list are read apart, so either can be the one that failed.</summary>
    [Theory]
    [InlineData("/api/useractivity/figures", true)]
    [InlineData("/api/useractivity/page", false)]
    public async Task Only_what_could_not_be_read_is_marked(string refused, bool figuresFailed)
    {
        await SaveApiAsync(FromApi("rchikwanha", "Login", End.AddHours(-1)));
        _api.Refuses = request => request.RequestUri!.AbsolutePath == refused ? HttpStatusCode.TooManyRequests : null;

        var dashboard = await _service.GetActivityDashboardAsync(Start, End);

        Assert.Equal(figuresFailed, dashboard.Stats.ApiUnavailable);
        Assert.Equal(figuresFailed ? 0 : 1, dashboard.Stats.TotalActions);
        Assert.Equal(figuresFailed ? 1 : 0, dashboard.Activities.Items.Count);
        // The list's total is a figure too, so the list is incomplete either way.
        Assert.True(dashboard.Activities.ApiUnavailable);
    }

    /// <summary>A minute of everyone seeing a quiet day, because one read of it failed.</summary>
    [Fact]
    public async Task Figures_without_the_api_are_not_shared_with_the_next_dashboard()
    {
        await SaveApiAsync(FromApi("rchikwanha", "Login", End.AddHours(-1)));
        _api.Refuses = _ => HttpStatusCode.TooManyRequests;
        Assert.True((await _service.GetActivityStatsAsync(Start, End)).ApiUnavailable);

        _api.Refuses = _ => null;
        var stats = await _service.GetActivityStatsAsync(Start, End);
        Assert.False(stats.ApiUnavailable);
        Assert.Equal(1, stats.TotalActions);

        _api.TakeRequests();
        await _service.GetActivityStatsAsync(Start, End);
        Assert.Empty(_api.TakeRequests());
    }

    /// <summary>An export with rows missing looks like any other export, so there is none.</summary>
    [Fact]
    public async Task An_export_that_cannot_read_every_row_fails()
    {
        await SeedAsync(seed: 7, ownRows: 10, apiRows: 5_100);
        _api.Refuses = request => request.RequestUri!.Query.Contains("page=2") ? HttpStatusCode.TooManyRequests : null;

        await Assert.ThrowsAsync<HttpRequestException>(() => _service.GetAllLogsAsync());
    }

    // ── The old reading ─────────────────────────────────────────────────────

    /// <summary>
    /// The merged log as the Web read it until now: every row of both logs, de-duplicated in memory by
    /// the Web's own code of the time, and counted from that.
    /// </summary>
    private sealed record OldReading(List<AuditLog> Rows, int Repeats, int RepeatsAcross)
    {
        public (int, int, int, int) Stats => (
            Rows.Select(row => row.Username).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            Rows.Count,
            Rows.Count(row => row.Action.Contains("Login", StringComparison.OrdinalIgnoreCase)),
            Rows.Count(row => !row.IsSuccess));

        public IEnumerable<(string, int, DateTime)> MostActive => Rows
            .Where(row => !string.IsNullOrWhiteSpace(row.Username))
            .GroupBy(row => row.Username, StringComparer.OrdinalIgnoreCase)
            .Select(user => (user.Key, Count: user.Count(), user.Max(row => row.Timestamp)))
            .OrderByDescending(user => user.Count)
            .Take(10);

        public IEnumerable<(string, int)> Breakdown => Rows
            .Where(row => !string.IsNullOrWhiteSpace(row.Action))
            .GroupBy(row => row.Action)
            .Select(action => (action.Key, Count: action.Count()))
            .OrderByDescending(action => action.Count);

        public IEnumerable<(int, int)> Hours => Enumerable.Range(0, 24).Select(hour => (hour, Rows.Count(row => row.Timestamp.Hour == hour)));

        public IEnumerable<string> Users => Names(row => row.Username);

        public IEnumerable<string> Actions => Names(row => row.Action);

        private IEnumerable<string> Names(Func<AuditLog, string> name) => Rows
            .Select(name).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value);

        public static OldReading Of(List<(AuditLog Row, bool IsApis)> rows)
        {
            var kept = new List<AuditLog>();
            var across = 0;
            var latest = new Dictionary<string, (DateTime At, bool IsApis)>(StringComparer.Ordinal);
            foreach (var (row, isApis) in rows.OrderByDescending(row => row.Row.Timestamp).ThenByDescending(row => row.Row.Id))
            {
                var key = Key(row);
                if (latest.TryGetValue(key, out var newer) && newer.At - row.Timestamp <= TimeSpan.FromSeconds(5))
                {
                    if (newer.IsApis != isApis)
                        across++;
                    continue;
                }

                latest[key] = (row.Timestamp, isApis);
                kept.Add(row);
            }

            return new OldReading(kept, rows.Count - kept.Count, across);
        }

        private static string Key(AuditLog row)
        {
            var (entityType, entityId) = (Token(row.EntityType), Token(row.EntityId));
            return string.Join('\u001F',
                Token(row.Username), Token(row.UserRole), Token(row.Action), entityType, entityId,
                entityType == "" && entityId == "" ? Token(row.Details) : "",
                row.IsSuccess ? "" : Token(row.ErrorMessage),
                row.IsSuccess);
        }

        private static string Token(string? value) =>
            string.IsNullOrWhiteSpace(value) ? "" : new string([.. value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)]);
    }

    private async Task<OldReading> OldReadingAsync(DateTime from, DateTime to, string? user = null, string? action = null)
    {
        await using var web = new WebAppDbContext(_webOptions);
        await using var api = new ApplicationDbContext(_apiOptions);
        var own = await web.AuditLogs.AsNoTracking().ToListAsync();
        var apis = (await api.AuditLogs.AsNoTracking().ToListAsync()).Select(row => new AuditLog
        {
            Id = row.Id, Username = row.Username, UserRole = row.UserRole, Action = row.Action, EntityType = row.EntityType,
            EntityId = row.EntityId, Details = row.Details, IsSuccess = row.IsSuccess, ErrorMessage = row.ErrorMessage, Timestamp = row.Timestamp
        });

        return OldReading.Of([.. own.Select(row => (Row: row, IsApis: false)).Concat(apis.Select(row => (Row: row, IsApis: true)))
            .Where(row => row.Row.Timestamp >= from && row.Row.Timestamp <= to)
            .Where(row => user is null || row.Row.Username == user)
            .Where(row => action is null || row.Row.Action == action)]);
    }

    private static (int, int, int, int) Describe(ActivityStats stats) =>
        (stats.ActiveUsers, stats.TotalActions, stats.LoginCount, stats.FailedActions);

    private static (int, DateTime, string, string, string, string?, string?, string?, string?, bool) Describe(AuditLog row) =>
        (row.Id, row.Timestamp, row.Username, row.UserRole, row.Action, row.EntityType, row.EntityId, row.Details, row.ErrorMessage, row.IsSuccess);

    // ── The two logs ────────────────────────────────────────────────────────

    /// <summary>
    /// Rows close enough together, with few enough names, that many repeat another: within one log,
    /// across the two, and in runs longer than five seconds.
    /// </summary>
    private async Task SeedAsync(int seed, int ownRows, int apiRows)
    {
        var random = new Random(seed);
        T Pick<T>(params T[] from) => from[random.Next(from.Length)];

        // Bursts of fifteen seconds, spread over the period, so that a repeat has something to repeat.
        var bursts = Enumerable.Range(0, Math.Max(2, (ownRows + apiRows) / 40))
            .Select(_ => Start.AddSeconds(random.Next((int)(End - Start).TotalSeconds)))
            .ToArray();
        DateTime When() => Pick(bursts).AddMilliseconds(500 * random.Next(30)).AddTicks(10 * random.Next(3));

        // A dozen different actions, each spelled a little differently from one row to the next.
        (string User, string Role, string Action, string? Type, string? Id, string? Details, string? Error, bool Ok) Row()
        {
            var action = random.Next(12);
            var ok = action % 4 > 0;
            var namesInvoice = action % 3 == 0;
            return (
                (action % 5) switch { 0 or 1 => Pick("admin", "Admin"), 2 => "tmoyo", 3 => "rchikwanha", _ => "" },
                action % 2 == 0 ? "Admin" : "Cashier",
                (action % 4) switch { 0 => "LoginFailed", 1 => "Login", 2 => "CreateInvoice", _ => "ViewStock" },
                namesInvoice ? Pick("Invoice", "invoice") : Pick(null, ""), namesInvoice ? Pick("42", "#42") : null,
                action > 8 ? Pick("From the till", "from the till.") : null, ok ? null : action > 4 ? "Timed out" : "Refused", ok);
        }

        await SaveOwnAsync([.. Enumerable.Range(0, ownRows).Select(_ =>
        {
            var row = Row();
            return new AuditLog
            {
                Username = row.User, UserRole = row.Role, Action = row.Action, EntityType = row.Type, EntityId = row.Id,
                Details = row.Details, ErrorMessage = row.Error, IsSuccess = row.Ok, Timestamp = When()
            };
        })]);
        await SaveApiAsync([.. Enumerable.Range(0, apiRows).Select(_ =>
        {
            var row = Row();
            return new ApiAuditLog
            {
                Username = row.User, UserRole = row.Role, Action = row.Action, EntityType = row.Type, EntityId = row.Id,
                Details = row.Details, ErrorMessage = row.Error, IsSuccess = row.Ok, Timestamp = When()
            };
        })]);
    }

    private async Task SaveOwnAsync(params AuditLog[] rows)
    {
        await using var context = new WebAppDbContext(_webOptions);
        context.AuditLogs.AddRange(rows);
        await context.SaveChangesAsync();
    }

    private async Task SaveApiAsync(params ApiAuditLog[] rows)
    {
        await using var context = new ApplicationDbContext(_apiOptions);
        context.AuditLogs.AddRange(rows);
        await context.SaveChangesAsync();
    }

    private static AuditLog Own(string user, string action, DateTime at, string? entityType = null, string? entityId = null, string? details = null) => new()
    {
        Username = user, UserRole = "Cashier", Action = action, EntityType = entityType, EntityId = entityId, Details = details, Timestamp = at
    };

    private static ApiAuditLog FromApi(string user, string action, DateTime at, string? entityType = null, string? entityId = null, string? details = null) => new()
    {
        Username = user, UserRole = "Cashier", Action = action, EntityType = entityType, EntityId = entityId, Details = details, Timestamp = at
    };

    private static SqliteConnection Open()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        return connection;
    }

    /// <summary>The API's own handlers, reached as the Web reaches them, with a count of the requests.</summary>
    private sealed class Api(DbContextOptions<ApplicationDbContext> options) : HttpMessageHandler
    {
        // As Program.cs sets the controllers up: the web defaults.
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        // One connection serves every context here, and SQLite's takes one command at a time.
        private readonly SemaphoreSlim _oneAtATime = new(1, 1);
        private readonly List<string> _requests = [];

        public Func<HttpRequestMessage, HttpStatusCode?> Refuses { get; set; } = _ => null;

        /// <summary>What was asked since the last call, in an order that does not depend on which got here first.</summary>
        public string[] TakeRequests()
        {
            string[] taken = [.. _requests.Order(StringComparer.Ordinal)];
            _requests.Clear();
            return taken;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await _oneAtATime.WaitAsync(cancellationToken);
            try
            {
                var asked = $"{request.Method} {request.RequestUri!.AbsolutePath}";
                _requests.Add(asked);
                if (Refuses(request) is { } status)
                    return new HttpResponseMessage(status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };

                await using var context = new ApplicationDbContext(options);
                object answer = asked switch
                {
                    "POST /api/useractivity/figures" => (await new GetActivityFiguresHandler(context, NullLogger<GetActivityFiguresHandler>.Instance)
                        .Handle(new GetActivityFiguresQuery((await BodyAsync<UserActivityFiguresRequest>(request))!), cancellationToken)).Value,
                    "POST /api/useractivity/page" => (await new GetMergedActivityPageHandler(context, NullLogger<GetMergedActivityPageHandler>.Instance)
                        .Handle(new GetMergedActivityPageQuery((await BodyAsync<UserActivityPageRequest>(request))!), cancellationToken)).Value,
                    "GET /api/useractivity/filter-options" => (await new GetActivityFilterOptionsHandler(context, NullLogger<GetActivityFilterOptionsHandler>.Instance)
                        .Handle(new GetActivityFilterOptionsQuery(null, null), cancellationToken)).Value,
                    "GET /api/useractivity" => await GetActivitiesAsync(context, request.RequestUri.Query, cancellationToken),
                    _ => throw new InvalidOperationException($"{asked} was not expected.")
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType(), options: Json) };
            }
            finally
            {
                _oneAtATime.Release();
            }
        }

        private static async Task<T?> BodyAsync<T>(HttpRequestMessage request) =>
            JsonSerializer.Deserialize<T>(await request.Content!.ReadAsStringAsync(), Json);

        private static Task<PagedResult<UserActivityItem>> GetActivitiesAsync(
            ApplicationDbContext context, string query, CancellationToken cancellationToken)
        {
            var asked = QueryHelpers.ParseQuery(query);
            string? Text(string name) => asked.TryGetValue(name, out var value) ? value.ToString() : null;
            DateTime? At(string name) => Text(name) is { } value ? DateTimeOffset.Parse(value).UtcDateTime : null;

            return new UserActivityService(context, NullLogger<UserActivityService>.Instance).GetActivitiesAsync(
                int.Parse(Text("page")!), int.Parse(Text("pageSize")!), username: Text("username"), action: Text("action"),
                startDate: At("startDate"), endDate: At("endDate"), cancellationToken: cancellationToken);
        }
    }

    private sealed class WebFactory(DbContextOptions<WebAppDbContext> options) : IDbContextFactory<WebAppDbContext>
    {
        public WebAppDbContext CreateDbContext() => new(options);
    }

    private sealed class SignedOut : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
