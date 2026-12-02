using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.VanSalesReports;
using ShopInventory.Features.VanSalesReports.Commands.SaveVanMonthTargets;
using ShopInventory.Features.VanSalesReports.Queries.GetVanDailyTruckReport;
using ShopInventory.Features.VanSalesReports.Queries.GetVanMonthTargets;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using Xunit;

namespace ShopInventory.Tests;

/// <summary>
/// Month targets: a truck's own figure for a month, kept per month, read by the truck report (and so the
/// management report) in place of its daily target, which still stands in for a month without one.
/// October 2026 has 22 working days and November 21.
/// </summary>
public sealed class VanMonthTargetsTests : IDisposable
{
    private static readonly DateTime October = new(2026, 10, 1);
    private static readonly DateTime November = new(2026, 11, 1);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly RouteEntity _west;
    private readonly RouteEntity _upc;
    private readonly RecordingAudit _audit = new();

    public VanMonthTargetsTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        _west = new RouteEntity { Code = "WEST1", Name = "West 1 Truck", Territory = "Harare", DailySalesTarget = 2500m };
        _upc = new RouteEntity { Code = "UPC1", Name = "Upc 1", Territory = "UPC", DailySalesTarget = 3000m };
        _context.Routes.AddRange(_west, _upc);
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // — The arithmetic ——————————————————————————————————————————————————————————————————————

    [Fact]
    public void Working_days_are_monday_to_friday()
    {
        Assert.Equal(22, VanRouteTargets.WorkingDaysIn(October));
        Assert.Equal(21, VanRouteTargets.WorkingDaysIn(November));
        Assert.Equal(23, VanRouteTargets.WorkingDaysIn(new DateTime(2026, 12, 15)));
    }

    [Fact]
    public void A_whole_month_owes_exactly_its_target_and_part_of_one_its_share()
    {
        var targets = new VanRouteTargets(new Dictionary<(int, DateTime), decimal> { [(1, October)] = 60_000m });
        var octoberDays = WorkingDays(October, October.AddMonths(1).AddDays(-1));

        // 60,000 over 22 days does not divide; the month still totals to the cent.
        Assert.Equal(60_000m, targets.ForDays(1, 2500m, octoberDays));
        Assert.Equal(27_272.73m, targets.ForDays(1, 2500m, octoberDays.Take(10)));
        Assert.Equal(2727.27m, targets.ForDay(1, 2500m, new DateTime(2026, 10, 5)));
        Assert.Null(targets.ForDay(1, 2500m, new DateTime(2026, 10, 3)));
    }

    [Fact]
    public void A_month_without_its_own_target_is_held_to_the_daily_one()
    {
        var targets = new VanRouteTargets(new Dictionary<(int, DateTime), decimal> { [(1, October)] = 60_000m });
        var autumn = WorkingDays(October, November.AddMonths(1).AddDays(-1));

        // October's own target plus November's 21 days at 2,500.
        Assert.Equal(60_000m + 21 * 2500m, targets.ForDays(1, 2500m, autumn));
        Assert.Equal(2500m, targets.ForDay(1, 2500m, new DateTime(2026, 11, 2)));

        // No month target and no daily one: nothing is owed, which is not the same as zero.
        Assert.Null(VanRouteTargets.None.ForDays(2, null, autumn));
    }

    // — The truck report ————————————————————————————————————————————————————————————————————

    [Fact]
    public async Task The_truck_report_holds_a_truck_to_its_month_target_and_the_rest_to_their_daily_one()
    {
        _context.VanRouteMonthTargets.Add(new VanRouteMonthTargetEntity { RouteId = _west.Id, Month = October, SalesTarget = 66_000m });
        await _context.SaveChangesAsync();

        var result = await new GetVanDailyTruckReportHandler(_context, Options.Create(new TaxSettings()))
            .Handle(new GetVanDailyTruckReportQuery(October, October.AddMonths(1).AddDays(-1)), CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        var west = result.Value.Trucks.Single(truck => truck.RouteId == _west.Id);
        var upc = result.Value.Trucks.Single(truck => truck.RouteId == _upc.Id);

        Assert.Equal((66_000m, 3000m), (west.PeriodTarget, west.DailySalesTarget));
        Assert.Equal((66_000m, 3000m), (upc.PeriodTarget, upc.DailySalesTarget));
        Assert.Equal(132_000m, result.Value.Total.PeriodTarget);
        Assert.All(
            result.Value.Days.Where(day => day.RouteId == _west.Id && day.IsWorkingDay),
            day => Assert.Equal(3000m, day.DailySalesTarget));
    }

    // — Saving ——————————————————————————————————————————————————————————————————————————————

    [Fact]
    public async Task Saving_sets_changes_and_clears_one_month_without_touching_another()
    {
        await SaveAsync(October, (_west.Id, 66_000m), (_upc.Id, 70_000m));
        await SaveAsync(November, (_west.Id, 50_000m));

        var october = await SaveAsync(October, (_west.Id, 68_000.456m), (_upc.Id, null));

        var west = october.Routes.Single(route => route.RouteId == _west.Id);
        var upc = october.Routes.Single(route => route.RouteId == _upc.Id);
        Assert.Equal((68_000.46m, 68_000.46m), (west.MonthTarget, west.EffectiveTarget));
        Assert.Equal((null, 66_000m, 66_000m), (upc.MonthTarget, upc.FromDailyTarget, upc.EffectiveTarget));
        Assert.Equal(68_000.46m + 66_000m, october.Total);

        var november = await new GetVanMonthTargetsHandler(_context).Handle(new GetVanMonthTargetsQuery(November.AddDays(9)), CancellationToken.None);
        Assert.Equal(50_000m, november.Value.Routes.Single(route => route.RouteId == _west.Id).MonthTarget);

        Assert.Contains(_audit.Details, line => line.Contains("WEST1 $66,000 → $68,000.46") && line.Contains("UPC1 cleared (was $70,000)"));
    }

    [Fact]
    public async Task Saving_the_same_figures_again_writes_nothing()
    {
        await SaveAsync(October, (_west.Id, 66_000m));
        _audit.Details.Clear();

        await SaveAsync(October, (_west.Id, 66_000m));

        Assert.Empty(_audit.Details);
    }

    [Theory]
    [InlineData(-1, "VanTargets.TargetNegative")]
    [InlineData(10_000_001, "VanTargets.TargetTooLarge")]
    public async Task A_figure_that_cannot_be_a_target_is_refused(decimal figure, string code)
    {
        var result = await Handler().Handle(
            new SaveVanMonthTargetsCommand(October, [new VanRouteMonthTargetInput(_west.Id, figure)], null),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal(code, result.FirstError.Code);
        Assert.Empty(_context.VanRouteMonthTargets);
    }

    [Fact]
    public async Task A_truck_listed_twice_or_one_that_is_gone_is_refused()
    {
        var twice = await Handler().Handle(
            new SaveVanMonthTargetsCommand(October, [new(_west.Id, 1m), new(_west.Id, 2m)], null), CancellationToken.None);
        var gone = await Handler().Handle(
            new SaveVanMonthTargetsCommand(October, [new(9999, 1m)], null), CancellationToken.None);

        Assert.Equal("VanTargets.RouteRepeated", twice.FirstError.Code);
        Assert.Equal("VanTargets.RouteNotFound", gone.FirstError.Code);
    }

    private async Task<VanMonthTargetsResult> SaveAsync(DateTime month, params (int RouteId, decimal? Target)[] targets)
    {
        var result = await Handler().Handle(
            new SaveVanMonthTargetsCommand(month, targets.Select(target => new VanRouteMonthTargetInput(target.RouteId, target.Target)).ToList(), null),
            CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private SaveVanMonthTargetsHandler Handler() =>
        new(_context, _audit, NullLogger<SaveVanMonthTargetsHandler>.Instance);

    private static List<DateTime> WorkingDays(DateTime from, DateTime to) =>
        Enumerable.Range(0, (to - from).Days + 1)
            .Select(offset => from.AddDays(offset))
            .Where(GetVanDailyTruckReportHandler.IsWorkingDay)
            .ToList();

    private sealed class RecordingAudit : IAuditService
    {
        public List<string> Details { get; } = [];

        public Task LogAsync(string action, string username, string userRole, string? entityType = null,
            string? entityId = null, string? details = null, string? endpoint = null,
            bool isSuccess = true, string? errorMessage = null)
        {
            Details.Add(details ?? action);
            return Task.CompletedTask;
        }

        public Task LogAsync(string action, string? entityType = null, string? entityId = null)
        {
            Details.Add(action);
            return Task.CompletedTask;
        }

        public Task LogAsync(string action, string? entityType, string? entityId, string? details,
            bool isSuccess, string? errorMessage = null)
        {
            Details.Add(details ?? action);
            return Task.CompletedTask;
        }
    }
}
