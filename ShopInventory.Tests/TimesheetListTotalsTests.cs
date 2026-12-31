using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.Features.Timesheets.Queries.GetTimesheets;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Web.Models;

namespace ShopInventory.Tests;

/// <summary>
/// The four figures over the merchandisers' visits. The page counted three of them from the twenty visits it had been
/// sent, beside a total for the whole result, so they were too low and changed as the pages were turned.
/// </summary>
public sealed class TimesheetListTotalsTests : IDisposable
{
    private const int PageSize = 20;

    private static readonly Guid Rudo = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTime FirstVisit = new(2026, 3, 2, 6, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public TimesheetListTotalsTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new SqliteApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _context.Users.Add(GivenUser(Rudo, "r.ncube"));
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    /// <summary>
    /// The newest visits come first, so page one holds the open ones and page three none: counting a page would give a
    /// different answer on each.
    /// </summary>
    [Fact]
    public async Task The_figures_cover_every_visit_and_are_the_same_on_every_page()
    {
        Given(40, minutes: 30);
        Given(2, minutes: null);
        Given(5, minutes: null, open: true);

        var pages = new List<TimesheetListResult>();
        for (var page = 1; page <= 3; page++) pages.Add(await ReadAsync(page));

        Assert.Equal([20, 20, 7], pages.Select(page => page.Entries.Count));
        Assert.All(pages, page => Assert.Equal(
            (47, 42, 5, 1200d),
            (page.TotalCount, page.CompletedCount, page.ActiveCount, page.TotalMinutes)));
    }

    [Fact]
    public async Task The_figures_leave_out_what_the_filter_leaves_out()
    {
        Given(25, minutes: 10);
        Given(3, minutes: null, open: true);
        Given(4, minutes: 60, customer: "LAK001");
        Given(2, minutes: null, open: true, customer: "LAK001");
        Given(6, minutes: 60, channel: TimesheetChannel.VanSales);

        var result = await ReadAsync(1, customer: "HIL001");

        Assert.Equal((28, 25, 3, 250d), (result.TotalCount, result.CompletedCount, result.ActiveCount, result.TotalMinutes));
    }

    [Fact]
    public async Task Visits_that_all_lack_a_duration_come_to_no_time()
    {
        Given(3, minutes: null, open: true);

        var result = await ReadAsync(1);

        Assert.Equal((3, 0, 3, 0d), (result.TotalCount, result.CompletedCount, result.ActiveCount, result.TotalMinutes));
    }

    [Fact]
    public async Task Nothing_matched_is_a_result_of_zeros()
    {
        Given(2, minutes: 10);

        var result = await ReadAsync(1, customer: "NOWHERE");

        Assert.Empty(result.Entries);
        Assert.Equal((0, 0, 0, 0d), (result.TotalCount, result.CompletedCount, result.ActiveCount, result.TotalMinutes));
    }

    /// <summary>The rest runs on SQLite. This compiles the query for PostgreSQL, which needs no connection.</summary>
    [Fact]
    public void The_figures_are_one_query_that_PostgreSQL_can_take()
    {
        using var postgres = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=translation_only;Username=none;Password=none;Timeout=1")
            .Options);

        var sql = GetTimesheetsHandler.TotalsQuery(postgres.TimesheetEntries).ToQueryString();

        Assert.Contains("GROUP BY", sql);
        Assert.Contains("count(*)", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sum(", sql, StringComparison.OrdinalIgnoreCase);
    }

    // ── What the Web makes of the answer ────────────────────────────────────

    /// <summary>The two sides share no type, and a field under another name would only ever show as "not known".</summary>
    [Fact]
    public async Task The_web_reads_the_figures_under_the_names_the_api_sends()
    {
        var sent = JsonSerializer.Serialize(new TimesheetListResult([], 47, 1, PageSize, 42, 5, 1200), JsonSerializerOptions.Web);

        var read = await ReadAsTheWebDoesAsync(sent);

        Assert.Equal((47, 42, 5, 1200d), (read.TotalCount, read.CompletedCount, read.ActiveCount, read.TotalMinutes));
    }

    [Fact]
    public async Task Figures_an_older_api_does_not_send_are_not_known_rather_than_zero()
    {
        var read = await ReadAsTheWebDoesAsync("""{"entries":[],"totalCount":47,"page":1,"pageSize":20}""");

        Assert.Equal(47, read.TotalCount);
        Assert.Null(read.CompletedCount);
        Assert.Null(read.ActiveCount);
        Assert.Null(read.TotalMinutes);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private async Task<TimesheetListResult> ReadAsync(int page, string? customer = null)
    {
        var result = await new GetTimesheetsHandler(_context).Handle(
            new GetTimesheetsQuery(page, PageSize, null, null, customer, null, null), default);

        Assert.False(result.IsError);
        return result.Value;
    }

    private static async Task<TimesheetListResponse> ReadAsTheWebDoesAsync(string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        return (await content.ReadFromJsonAsync<TimesheetListResponse>())!;
    }

    /// <summary>
    /// Visits an hour apart, each later than the ones already there. An open one gets a merchandiser of its own, because
    /// the database allows nobody two at once.
    /// </summary>
    private void Given(int visits, double? minutes, bool open = false, string customer = "HIL001",
        TimesheetChannel channel = TimesheetChannel.Merchandiser)
    {
        var already = _context.TimesheetEntries.Count();
        for (var number = already; number < already + visits; number++)
        {
            var (userId, username) = (Rudo, "r.ncube");
            if (open)
            {
                (userId, username) = (Guid.NewGuid(), $"merchandiser{number}");
                _context.Users.Add(GivenUser(userId, username));
            }

            var checkIn = FirstVisit.AddHours(number);
            _context.TimesheetEntries.Add(new TimesheetEntryEntity
            {
                Channel = channel,
                UserId = userId,
                Username = username,
                CustomerCode = customer,
                CustomerName = $"Customer {customer}",
                CheckInTime = checkIn,
                CheckOutTime = open ? null : checkIn.AddMinutes(minutes ?? 45),
                DurationMinutes = minutes
            });
        }

        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    private static User GivenUser(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        PasswordHash = "not-a-real-hash",
        Role = ApplicationRoles.Merchandiser
    };

    private sealed class SqliteApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options);
}
