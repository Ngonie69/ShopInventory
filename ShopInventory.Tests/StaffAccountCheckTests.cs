using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Authentication;
using ShopInventory.Data;
using ShopInventory.Models;

namespace ShopInventory.Tests;

/// <summary>A staff token stops working when its account is disabled or given other roles, not an hour later.</summary>
public sealed class StaffAccountCheckTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ServiceProvider _provider;
    private readonly MovableClock _clock = new();
    private readonly StaffAccountCheck _check;
    private readonly Guid _userId = Guid.NewGuid();

    public StaffAccountCheckTests()
    {
        _connection.Open();
        _provider = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(options => options.UseSqlite(_connection))
            .BuildServiceProvider();
        using var db = NewContext();
        db.Database.EnsureCreated();
        var user = new User { Id = _userId, Username = "tariro", PasswordHash = "x", Role = ApplicationRoles.Manager };
        user.SetAdditionalRoles([ApplicationRoles.Cashier]);
        db.Users.Add(user);
        db.SaveChanges();
        _check = new StaffAccountCheck(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new MemoryCache(new MemoryCacheOptions()),
            _clock,
            NullLogger<StaffAccountCheck>.Instance);
    }

    [Fact]
    public async Task A_token_naming_the_accounts_roles_passes()
    {
        Assert.True(await MatchesAsync(ApplicationRoles.Manager, ApplicationRoles.Cashier));
        Assert.True(await MatchesAsync("cashier", "manager"));
    }

    [Fact]
    public async Task A_token_with_a_role_the_account_lost_is_refused()
    {
        Assert.False(await MatchesAsync(ApplicationRoles.Admin));
        Assert.False(await MatchesAsync(ApplicationRoles.Manager));
        Assert.False(await MatchesAsync(ApplicationRoles.Manager, ApplicationRoles.Cashier, ApplicationRoles.Admin));
    }

    [Fact]
    public async Task A_disabled_account_is_refused_once_what_was_read_has_aged()
    {
        Assert.True(await MatchesAsync(ApplicationRoles.Manager, ApplicationRoles.Cashier));
        Change(user => user.IsActive = false);

        using var fresh = new MemoryCache(new MemoryCacheOptions());
        var later = new StaffAccountCheck(
            _provider.GetRequiredService<IServiceScopeFactory>(), fresh, _clock, NullLogger<StaffAccountCheck>.Instance);

        Assert.False(await later.StillMatchesAsync(Token(_userId, ApplicationRoles.Manager, ApplicationRoles.Cashier), default));
        Assert.InRange(StaffAccountCheck.KeptFor, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// The client that refreshed at once holds a newer token than what is kept. Refusing it on the old
    /// reading would send it round again until the reading aged out.
    /// </summary>
    [Fact]
    public async Task A_token_newer_than_the_last_reading_passes()
    {
        Assert.True(await MatchesAsync(ApplicationRoles.Manager, ApplicationRoles.Cashier));
        Change(user => user.Role = ApplicationRoles.Driver);
        Change(user => user.SetAdditionalRoles([]));
        _clock.Now += TimeSpan.FromSeconds(5);

        Assert.True(await MatchesAsync(ApplicationRoles.Driver));
        Assert.False(await MatchesAsync(ApplicationRoles.Manager, ApplicationRoles.Cashier));
    }

    [Fact]
    public async Task No_account_and_no_id_are_refused()
    {
        Assert.False(await _check.StillMatchesAsync(Token(Guid.NewGuid(), ApplicationRoles.Admin), default));
        Assert.False(await _check.StillMatchesAsync(new ClaimsPrincipal(new ClaimsIdentity("Bearer")), default));
    }

    [Fact]
    public async Task A_lockout_does_not_end_a_session()
    {
        Change(user => user.LockoutEnd = DateTime.UtcNow.AddHours(1));

        Assert.True(await MatchesAsync(ApplicationRoles.Manager, ApplicationRoles.Cashier));
    }

    [Fact]
    public async Task A_database_that_does_not_answer_signs_nobody_out()
    {
        using (var drop = _connection.CreateCommand())
        {
            drop.CommandText = "ALTER TABLE \"Users\" RENAME TO \"Gone\"";
            drop.ExecuteNonQuery();
        }

        Assert.True(await MatchesAsync(ApplicationRoles.Manager, ApplicationRoles.Cashier));
    }

    private Task<bool> MatchesAsync(params string[] roles) => _check.StillMatchesAsync(Token(_userId, roles), default);

    private static ClaimsPrincipal Token(Guid userId, params string[] roles) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, userId.ToString()), .. roles.Select(role => new Claim(ClaimTypes.Role, role))], "Bearer"));

    private void Change(Action<User> change)
    {
        using var db = NewContext();
        change(db.Users.Single(user => user.Id == _userId));
        db.SaveChanges();
    }

    private ApplicationDbContext NewContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private sealed class MovableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
