using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.Auth.Commands.Login;
using ShopInventory.Features.Users.Commands.UnlockUser;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Failed sign-ins are counted per account name from an address, and per address only at a much
/// higher limit.
/// </summary>
/// <remarks>
/// Every till in a shop reaches the platform from the shop's one public address. Until 2026-12-02
/// the count was kept per address alone, so five mistyped passwords on one till locked every account
/// in the shop for fifteen minutes, and signing in as somebody else still answered "Too many failed
/// login attempts".
/// </remarks>
public sealed class SignInThrottleTests
{
    private const string Shop = "203.0.113.10";
    private const string ShopOverIpv6 = "::ffff:203.0.113.10";
    private const string OtherShop = "198.51.100.20";

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));

    private readonly SecuritySettings _settings = new()
    {
        MaxFailedLoginAttempts = 5,
        MaxFailedLoginAttemptsPerIpAddress = 25,
        LockoutDurationMinutes = 15
    };

    [Fact]
    public void Five_failures_lock_that_account_and_no_other_from_the_same_shop()
    {
        var throttle = new SignInThrottle(_clock);

        for (var attempt = 1; attempt < 5; attempt++)
        {
            Assert.Equal(SignInLockout.None, throttle.RecordFailure(Shop, "chipo", _settings));
            Assert.False(throttle.IsLockedOut(Shop, "chipo"));
        }

        Assert.Equal(SignInLockout.Account, throttle.RecordFailure(Shop, "chipo", _settings));

        Assert.True(throttle.IsLockedOut(Shop, "chipo"));
        Assert.False(throttle.IsLockedOut(Shop, "tendai"));
    }

    [Fact]
    public void An_account_locked_at_one_shop_is_not_locked_by_it_at_another()
    {
        var throttle = new SignInThrottle(_clock);
        Fail(throttle, Shop, "chipo", 5);

        // The account row's own lockout covers every address; this count is only for the one.
        Assert.False(throttle.IsLockedOut(OtherShop, "chipo"));
    }

    [Fact]
    public void Failures_across_many_accounts_lock_the_address_at_its_own_limit()
    {
        var throttle = new SignInThrottle(_clock);

        for (var name = 1; name < 25; name++)
        {
            Assert.Equal(SignInLockout.None, throttle.RecordFailure(Shop, $"guess{name}", _settings));
        }

        Assert.False(throttle.IsLockedOut(Shop, "tendai"));

        Assert.Equal(SignInLockout.Address, throttle.RecordFailure(Shop, "guess25", _settings));

        Assert.True(throttle.IsLockedOut(Shop, "tendai"));
        Assert.False(throttle.IsLockedOut(OtherShop, "tendai"));
    }

    [Fact]
    public void Failures_older_than_the_window_do_not_count()
    {
        var throttle = new SignInThrottle(_clock);
        Fail(throttle, Shop, "chipo", 4);

        _clock.Advance(TimeSpan.FromMinutes(16));
        Fail(throttle, Shop, "chipo", 4);

        Assert.False(throttle.IsLockedOut(Shop, "chipo"));

        Fail(throttle, Shop, "chipo", 1);
        Assert.True(throttle.IsLockedOut(Shop, "chipo"));
    }

    [Fact]
    public void A_lock_that_has_run_out_does_not_come_back_on_the_next_failure()
    {
        // Over IPv6 on purpose: the old code removed an expired entry by the address as received
        // rather than as stored, so for this form the count stayed at five and one more mistake
        // locked the shop again for another fifteen minutes.
        var throttle = new SignInThrottle(_clock);
        Fail(throttle, ShopOverIpv6, "chipo", 5);
        Assert.True(throttle.IsLockedOut(ShopOverIpv6, "chipo"));

        _clock.Advance(TimeSpan.FromMinutes(15));
        Assert.False(throttle.IsLockedOut(ShopOverIpv6, "chipo"));

        Assert.Equal(SignInLockout.None, throttle.RecordFailure(ShopOverIpv6, "chipo", _settings));
        Assert.False(throttle.IsLockedOut(ShopOverIpv6, "chipo"));
    }

    [Fact]
    public void An_IPv4_address_reached_over_IPv6_is_the_same_address()
    {
        var throttle = new SignInThrottle(_clock);
        Fail(throttle, ShopOverIpv6, "chipo", 5);

        Assert.True(throttle.IsLockedOut(Shop, "chipo"));
    }

    [Fact]
    public void The_name_is_matched_the_way_sign_in_matches_it()
    {
        var throttle = new SignInThrottle(_clock);
        foreach (var typed in new[] { "Chipo", " chipo ", "CHIPO", "chipo", "cHiPo" })
        {
            throttle.RecordFailure(Shop, typed, _settings);
        }

        Assert.True(throttle.IsLockedOut(Shop, "chipo"));
    }

    [Fact]
    public void Signing_in_clears_the_account_count_and_leaves_the_address_count()
    {
        var settings = new SecuritySettings
        {
            MaxFailedLoginAttempts = 5,
            MaxFailedLoginAttemptsPerIpAddress = 6,
            LockoutDurationMinutes = 15
        };
        var throttle = new SignInThrottle(_clock);

        for (var attempt = 0; attempt < 4; attempt++)
        {
            throttle.RecordFailure(Shop, "chipo", settings);
        }

        throttle.Clear(Shop, "chipo");

        Assert.Equal(SignInLockout.None, throttle.RecordFailure(Shop, "chipo", settings));
        Assert.False(throttle.IsLockedOut(Shop, "chipo"));

        // Four, then one, then this: six from the address, so one working account cannot be used to
        // reset the count between guesses at the others.
        Assert.Equal(SignInLockout.Address, throttle.RecordFailure(Shop, "tendai", settings));
        Assert.True(throttle.IsLockedOut(Shop, "rudo"));
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.20")]
    [InlineData("172.16.4.4")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("unknown")]
    [InlineData("")]
    public void Private_loopback_and_unreadable_addresses_are_never_counted(string address)
    {
        var throttle = new SignInThrottle(_clock);

        for (var attempt = 0; attempt < 30; attempt++)
        {
            Assert.Equal(SignInLockout.None, throttle.RecordFailure(address, "chipo", _settings));
        }

        Assert.False(throttle.IsLockedOut(address, "chipo"));
    }

    [Fact]
    public void Lifting_an_accounts_lockout_clears_it_at_every_address_and_under_every_name()
    {
        var throttle = new SignInThrottle(_clock);
        Fail(throttle, Shop, "chipo", 5);
        Fail(throttle, OtherShop, "Chipo@Example.test", 5);
        Fail(throttle, Shop, "tendai", 5);

        throttle.ClearAccount("Chipo", "chipo@example.test");

        Assert.False(throttle.IsLockedOut(Shop, "chipo"));
        Assert.False(throttle.IsLockedOut(OtherShop, "chipo@example.test"));
        Assert.True(throttle.IsLockedOut(Shop, "tendai"));
    }

    [Fact]
    public void Lifting_an_accounts_lockout_leaves_the_addresses_own_lock()
    {
        // The guard against one source working through many accounts is not one account's to lift.
        var throttle = new SignInThrottle(_clock);
        for (var account = 0; account < 25; account++)
        {
            Fail(throttle, Shop, $"user{account}", 1);
        }

        throttle.ClearAccount("user1", null);

        Assert.True(throttle.IsLockedOut(Shop, "user1"));
    }

    private void Fail(SignInThrottle throttle, string address, string username, int times)
    {
        for (var attempt = 0; attempt < times; attempt++)
        {
            throttle.RecordFailure(address, username, _settings);
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

/// <summary>
/// The report itself, end to end through <see cref="LoginHandler"/>: after one cashier is locked out
/// at a till, another cashier at the same shop still signs in.
/// </summary>
public sealed class LoginLockoutAcrossAccountsTests : IDisposable
{
    private const string ShopAddress = "203.0.113.10";
    private const string Password = "Correct-Horse-9";
    private const string WrongPassword = "Correct-Horse-8";

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly SignInThrottle _throttle = new();

    public LoginLockoutAcrossAccountsTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        foreach (var username in new[] { "chipo", "tendai" })
        {
            _context.Users.Add(new User
            {
                Id = Guid.NewGuid(),
                Username = username,
                Email = $"{username}@example.test",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, 4),
                PasswordChangedAt = DateTime.UtcNow,
                Role = ApplicationRoles.Cashier,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
        }

        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Another_cashier_signs_in_at_a_till_where_one_has_been_locked_out()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var refused = await SignInAsync("chipo", WrongPassword);
            Assert.True(refused.IsError);
            Assert.Equal(Errors.Auth.InvalidCredentials.Code, refused.FirstError.Code);
        }

        var locked = await SignInAsync("chipo", Password);
        Assert.True(locked.IsError);
        Assert.Equal(Errors.Auth.LockedOut.Code, locked.FirstError.Code);

        var other = await SignInAsync("tendai", Password);
        Assert.False(other.IsError, other.IsError ? other.FirstError.Code : "");
        Assert.False(string.IsNullOrEmpty(other.Value.AccessToken));
    }

    /// <summary>
    /// An unknown, a disabled and a locked account go through the password check like any other, so the time
    /// the refusal takes does not tell them apart. BCrypt refuses a null password by throwing, which shows it
    /// was reached without measuring time.
    /// </summary>
    [Theory]
    [InlineData("nobody")]
    [InlineData("chipo")]
    [InlineData("disabled")]
    [InlineData("locked")]
    public async Task Every_refused_name_is_put_through_the_password_check(string username)
    {
        await ChangeAsync("chipo", username, user =>
        {
            user.IsActive = username != "disabled";
            user.LockoutEnd = username == "locked" ? DateTime.UtcNow.AddHours(1) : null;
        });

        await Assert.ThrowsAsync<ArgumentNullException>(() => CreateAuthService().AuthenticateAsync(
            new ShopInventory.DTOs.AuthLoginRequest { Username = username, Password = null! }, ShopAddress));
    }

    [Fact]
    public async Task A_disabled_account_is_counted_out_like_a_name_nobody_has()
    {
        await ChangeAsync("chipo", "disabled", user => user.IsActive = false);

        foreach (var username in new[] { "nobody", "disabled" })
        {
            var answers = new List<string>();
            for (var attempt = 0; attempt < 6; attempt++)
            {
                answers.Add((await SignInAsync(username, WrongPassword)).FirstError.Code);
            }

            Assert.All(answers.Take(5), code => Assert.Equal(Errors.Auth.InvalidCredentials.Code, code));
            Assert.Equal(Errors.Auth.LockedOut.Code, answers[5]);
        }
    }

    /// <summary>
    /// 2026-12-31: one wrong password locked an account "after 10 failed attempts". The count had been kept
    /// through lockouts that were long over.
    /// </summary>
    [Fact]
    public async Task One_wrong_password_after_a_lockout_has_ended_does_not_lock_the_account_again()
    {
        await ChangeAsync("chipo", "chipo", user =>
        {
            user.FailedLoginAttempts = 9;
            user.LockoutEnd = DateTime.UtcNow.AddMinutes(-1);
        });

        Assert.True((await SignInAsync("chipo", WrongPassword)).IsError);

        var user = await StoredAsync("chipo");
        Assert.Equal(1, user.FailedLoginAttempts);
        Assert.Null(user.LockoutEnd);
        Assert.False((await SignInAsync("chipo", Password)).IsError);
    }

    [Fact]
    public async Task The_count_that_starts_again_still_locks_at_the_limit()
    {
        await ChangeAsync("chipo", "chipo", user =>
        {
            user.FailedLoginAttempts = 5;
            user.LockoutEnd = DateTime.UtcNow.AddMinutes(-1);
        });

        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.False((await StoredAsync("chipo")).LockoutEnd > DateTime.UtcNow);
            await SignInAsync("chipo", WrongPassword);
        }

        Assert.True((await StoredAsync("chipo")).LockoutEnd > DateTime.UtcNow);
    }

    /// <summary>
    /// Both unlock routes, and a new password. Each lifted the account's own lock and left the one kept for
    /// the address, so the person went on being told "too many failed attempts" where they had failed.
    /// </summary>
    [Theory]
    [InlineData("api/User")]
    [InlineData("api/UserManagement")]
    [InlineData("new password")]
    public async Task Once_unlocked_the_account_signs_in_from_the_address_it_was_locked_at(string route)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await SignInAsync("chipo", WrongPassword);
        }

        Assert.Equal(Errors.Auth.LockedOut.Code, (await SignInAsync("chipo", Password)).FirstError.Code);

        var user = await _context.Users.SingleAsync(user => user.Username == "chipo");
        var password = Password;
        switch (route)
        {
            case "api/User":
                Assert.False((await new UnlockUserHandler(
                        _context,
                        StubProxy.For<IAuditService>((_, _) => Task.CompletedTask),
                        _throttle,
                        NullLogger<UnlockUserHandler>.Instance)
                    .Handle(new UnlockUserCommand(user.Id, null), CancellationToken.None)).IsError);
                break;
            case "api/UserManagement":
                Assert.True((await new UserManagementService(
                        _context,
                        new MemoryCache(new MemoryCacheOptions()),
                        NullLogger<UserManagementService>.Instance,
                        _throttle)
                    .UnlockUserAsync(user.Id)).IsSuccess);
                break;
            default:
                password = "Another-Horse-7";
                await TestPasswords.For(_context, signInThrottle: _throttle)
                    .ChangeAsync(user, password, chosenByOwner: false, "Password reset by administrator", CancellationToken.None);
                await _context.SaveChangesAsync();
                break;
        }

        var signedIn = await SignInAsync("chipo", password);
        Assert.False(signedIn.IsError, signedIn.IsError ? signedIn.FirstError.Code : "");
    }

    private Task<User> StoredAsync(string username) =>
        _context.Users.AsNoTracking().SingleAsync(user => user.Username == username);

    private async Task ChangeAsync(string username, string newName, Action<User> change)
    {
        if (newName == "nobody")
        {
            return;
        }

        var user = await _context.Users.SingleAsync(user => user.Username == username);
        user.Username = newName;
        change(user);
        await _context.SaveChangesAsync();
    }

    private Task<ErrorOr.ErrorOr<ShopInventory.DTOs.AuthLoginResponse>> SignInAsync(string username, string password) =>
        new LoginHandler(
                CreateAuthService(),
                StubProxy.For<IAuditService>((_, _) => Task.CompletedTask),
                NullLogger<LoginHandler>.Instance)
            .Handle(new LoginCommand(username, password, ShopAddress), CancellationToken.None);

    private AuthService CreateAuthService() =>
        new(_context,
            Options.Create(new JwtSettings
            {
                SecretKey = new string('k', 64),
                Issuer = "ShopInventoryAPI",
                Audience = "ShopInventoryClients",
                AccessTokenExpirationMinutes = 60,
                RefreshTokenExpirationDays = 7
            }),
            Options.Create(new SecuritySettings { MaxFailedLoginAttempts = 5, LockoutDurationMinutes = 15 }),
            NullLogger<AuthService>.Instance,
            new TwoFactorPendingStore(),
            StubProxy.Unused<ITwoFactorService>(),
            TestPasswords.For(_context),
            _throttle);
}
