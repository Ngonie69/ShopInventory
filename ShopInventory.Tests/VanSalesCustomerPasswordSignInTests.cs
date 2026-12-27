using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Features.VanSalesCustomerAuth;
using ShopInventory.Features.VanSalesCustomerAuth.Commands.OnboardVanSalesCustomerAccount;
using ShopInventory.Features.VanSalesCustomerAuth.Commands.SignInVanSalesCustomer;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The password sign-in the ordering app uses, which is unauthenticated and reachable by anyone.
///
/// A password is not a one-time code: it does not expire, so an attacker gets as many attempts as
/// the account lockout allows and no natural deadline. Two properties carry most of the weight, and
/// neither shows up when reading the happy path. The first is that a number with no account, a
/// number whose account has no password, and a wrong password are one answer — otherwise sign-in
/// becomes the customer-list oracle the code endpoint refuses to be, and worse, names the accounts
/// with no password on them. The second is that failures are capped on the account rather than only
/// on the endpoint, because attempts arriving from many addresses defeat a rate limiter that
/// partitions by caller but all land on one account.
///
/// Both are properties of things the code declines to do, which is what a later refactor drops
/// without noticing.
/// </summary>
public sealed class VanSalesCustomerPasswordSignInTests : IDisposable
{
    private const string TypedNumber = "0771234567";
    private const string StoredNumber = "+263771234567";
    private const string Password = "lantern-and-river";
    private const string WrongPassword = "not-the-password";

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    /// <summary>The rows the handler under test wrote, so a test can say what reached the trail.</summary>
    private RecordingAuditService Audit { get; } = new();

    public VanSalesCustomerPasswordSignInTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new SqliteApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(_connection)
                .Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ── Signing in ──────────────────────────────────────

    [Fact]
    public async Task The_right_password_returns_a_session()
    {
        await GivenCustomerAsync();

        var result = await SignInAsync(TypedNumber, Password);

        Assert.False(result.IsError);
        Assert.False(string.IsNullOrWhiteSpace(result.Value.AccessToken));
        Assert.False(string.IsNullOrWhiteSpace(result.Value.RefreshToken));
        Assert.Equal("CUST-1", result.Value.Customer.CustomerCode);
    }

    [Fact]
    public async Task The_number_may_be_typed_the_way_a_shopkeeper_says_it()
    {
        await GivenCustomerAsync();

        var local = await SignInAsync("0771234567", Password);
        var international = await SignInAsync("+263 77 123 4567", Password);

        Assert.False(local.IsError);
        Assert.False(international.IsError);
    }

    [Fact]
    public async Task A_wrong_password_is_refused()
    {
        await GivenCustomerAsync();

        var result = await SignInAsync(TypedNumber, WrongPassword);

        Assert.True(result.IsError);
        Assert.Equal(Errors.VanSalesCustomerAuth.InvalidCredentials.Code, result.FirstError.Code);
    }

    // ---- What reaches the audit trail -----------------------------------------------------------
    //
    // Staff sign-ins have always been audited; the customer app's were not, so an account that can
    // place orders in a shop's name could be signed into or ground at and only the log knew.

    [Fact]
    public async Task A_successful_sign_in_is_recorded_against_the_account()
    {
        await GivenCustomerAsync();

        var result = await SignInAsync(TypedNumber, Password);

        var row = Assert.Single(Audit.Entries);
        Assert.Equal(AuditActions.VanSalesCustomerSignIn, row.Action);
        Assert.True(row.Success);
        Assert.Equal(AccountId().ToString(), row.EntityId);
        Assert.Contains("Signed in by password", row.Details);
        Assert.False(result.IsError);
    }

    [Fact]
    public async Task A_wrong_password_is_recorded_as_a_failure()
    {
        await GivenCustomerAsync();

        await SignInAsync(TypedNumber, WrongPassword);

        var row = Assert.Single(Audit.Entries);
        Assert.Equal(AuditActions.VanSalesCustomerSignInFailed, row.Action);
        Assert.False(row.Success);
        Assert.Equal(AccountId().ToString(), row.EntityId);
    }

    /// <summary>
    /// The counterpart to the refusal-parity test above, and the reason the audit call sits around
    /// the whole attempt rather than inside the branch that found an account. One row either way
    /// means the two attempts cost the same number of writes; a row on only one of them would hand
    /// an attacker, through the clock, exactly the answer the identical error refuses to give.
    /// </summary>
    [Fact]
    public async Task An_unregistered_number_costs_the_same_one_row_as_a_registered_one()
    {
        await GivenCustomerAsync();

        await SignInAsync(TypedNumber, WrongPassword);
        var afterRegistered = Audit.Entries.Count;

        await SignInAsync("0779999999", WrongPassword);
        var afterUnregistered = Audit.Entries.Count;

        Assert.Equal(1, afterRegistered);
        Assert.Equal(2, afterUnregistered);

        // And the unregistered one names no account, because there is none to name.
        Assert.Null(Audit.Entries[1].EntityId);
    }

    [Fact]
    public async Task A_number_that_is_not_a_phone_number_still_leaves_a_row()
    {
        await GivenCustomerAsync();

        await SignInAsync("not a number", Password);

        var row = Assert.Single(Audit.Entries);
        Assert.Equal(AuditActions.VanSalesCustomerSignInFailed, row.Action);
        Assert.Null(row.EntityId);
    }

    [Fact]
    public async Task An_unregistered_number_is_refused_exactly_as_a_wrong_password_is()
    {
        // The assertion that matters. If these two ever differ, sign-in answers "is this shop your
        // customer?" to anyone willing to try numbers.
        await GivenCustomerAsync();

        var wrongPassword = await SignInAsync(TypedNumber, WrongPassword);
        var unregistered = await SignInAsync("0779999999", WrongPassword);

        Assert.True(wrongPassword.IsError);
        Assert.True(unregistered.IsError);
        Assert.Equal(wrongPassword.FirstError.Code, unregistered.FirstError.Code);
        Assert.Equal(wrongPassword.FirstError.Description, unregistered.FirstError.Description);
    }

    [Fact]
    public async Task An_account_with_no_password_is_refused_exactly_as_a_wrong_password_is()
    {
        // Accounts predating passwords have none. Saying so would hand an attacker the list of
        // accounts that cannot be signed into but also cannot refuse a reset request convincingly.
        await GivenCustomerAsync(password: null);

        var noPassword = await SignInAsync(TypedNumber, "anything at all");

        await GivenCustomerAsync("+263772222222", "CUST-2", 2);
        var wrongPassword = await SignInAsync("0772222222", WrongPassword);

        Assert.True(noPassword.IsError);
        Assert.Equal(wrongPassword.FirstError.Code, noPassword.FirstError.Code);
        Assert.Equal(wrongPassword.FirstError.Description, noPassword.FirstError.Description);
    }

    [Fact]
    public async Task An_empty_password_never_matches_an_account_that_has_none()
    {
        // The null-hash case written the way it would actually be probed: a blank password against
        // an account with a blank hash must not compare equal.
        await GivenCustomerAsync(password: null);

        var result = await SignInAsync(TypedNumber, string.Empty);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task A_deactivated_account_cannot_sign_in_with_the_right_password()
    {
        await GivenCustomerAsync(accountActive: false);

        var result = await SignInAsync(TypedNumber, Password);

        Assert.True(result.IsError);
        Assert.Equal(Errors.VanSalesCustomerAuth.AccountInactive.Code, result.FirstError.Code);
    }

    [Fact]
    public async Task Something_that_is_not_a_phone_number_is_refused_before_anything_is_looked_up()
    {
        var result = await SignInAsync("not a number", Password);

        Assert.True(result.IsError);
        Assert.Equal(Errors.VanSalesCustomerAuth.InvalidPhoneNumber.Code, result.FirstError.Code);
    }

    // ── The attempt ceiling ─────────────────────────────

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_account()
    {
        await GivenCustomerAsync();

        for (var attempt = 0; attempt < 10; attempt++)
        {
            await SignInAsync(TypedNumber, WrongPassword);
        }

        var account = await _context.VanSalesCustomerAccounts.SingleAsync();
        Assert.NotNull(account.LockedUntil);
    }

    [Fact]
    public async Task A_locked_account_refuses_even_the_right_password()
    {
        await GivenCustomerAsync();
        await LockAsync();

        var result = await SignInAsync(TypedNumber, Password);

        Assert.True(result.IsError);
        Assert.Equal(Errors.VanSalesCustomerAuth.TooManyAttempts.Code, result.FirstError.Code);
    }

    [Fact]
    public async Task Passwords_and_codes_spend_the_same_attempt_budget()
    {
        // One counter for both credentials, not one each. Two budgets would let an attacker use
        // whichever endpoint still had attempts left on it.
        await GivenCustomerAsync();
        await GivenPriorFailuresAsync(9);

        await SignInAsync(TypedNumber, WrongPassword);

        var account = await _context.VanSalesCustomerAccounts.SingleAsync();
        Assert.NotNull(account.LockedUntil);
    }

    [Fact]
    public async Task Signing_in_clears_the_failures_behind_it()
    {
        await GivenCustomerAsync();
        await GivenPriorFailuresAsync(5);

        var result = await SignInAsync(TypedNumber, Password);

        Assert.False(result.IsError);

        var account = await _context.VanSalesCustomerAccounts.SingleAsync();
        Assert.Equal(0, account.FailedOtpCount);
        Assert.Null(account.LockedUntil);
    }

    [Fact]
    public async Task Attempts_against_an_unregistered_number_leave_nothing_behind()
    {
        // Nothing to count against, and nothing that could later be read back to say the number was
        // tried — which would be its own answer to "does this account exist".
        await GivenCustomerAsync();

        await SignInAsync("0779999999", WrongPassword);

        var account = await _context.VanSalesCustomerAccounts.SingleAsync();
        Assert.Equal(0, account.FailedOtpCount);
        Assert.Null(account.LockedUntil);
    }

    // ── Setting the password ────────────────────────────

    [Fact]
    public async Task Onboarding_stores_a_hash_and_not_the_password()
    {
        await GivenRouteCustomerAsync();

        await OnboardAsync(password: Password);

        var account = await _context.VanSalesCustomerAccounts.SingleAsync();
        Assert.NotNull(account.PasswordHash);
        Assert.DoesNotContain(Password, account.PasswordHash);
        Assert.NotNull(account.PasswordSetAt);
    }

    [Fact]
    public async Task A_new_sign_in_without_a_password_is_refused()
    {
        // An account created with no password would sit in the operator's list looking finished and
        // refuse the shop with "those details do not match".
        await GivenRouteCustomerAsync();

        var result = await OnboardAsync(password: null);

        Assert.True(result.IsError);
        Assert.Equal(Errors.VanSalesCustomerAuth.PasswordRequired.Code, result.FirstError.Code);
        Assert.Empty(await _context.VanSalesCustomerAccounts.ToListAsync());
    }

    [Theory]
    // The number on the account, the way a shopkeeper would type it.
    [InlineData("0771234567")]
    [InlineData("pin771234567")]
    // The shop's own name: the fixture's shop is "Shop <code>".
    [InlineData("shop-password")]
    // The first thing anybody tries.
    [InlineData("Password123")]
    [InlineData("12345678")]
    public async Task A_shop_cannot_be_given_a_password_the_company_policy_refuses(string password)
    {
        await GivenRouteCustomerAsync();

        var result = await OnboardAsync(password);

        Assert.True(result.IsError);
        Assert.Equal("Password.PolicyNotMet", result.FirstError.Code);
        Assert.Empty(await _context.VanSalesCustomerAccounts.ToListAsync());
    }

    [Fact]
    public async Task The_password_set_at_onboarding_signs_the_shop_in()
    {
        await GivenRouteCustomerAsync();
        await OnboardAsync(password: Password);

        var result = await SignInAsync(TypedNumber, Password);

        Assert.False(result.IsError);
    }

    [Fact]
    public async Task Re_onboarding_without_a_password_keeps_the_one_already_set()
    {
        // Re-onboarding is mostly moving a shop to a new handset. Clearing the password there would
        // sign out an app that was working, with nothing on any screen to say why.
        await GivenRouteCustomerAsync();
        await OnboardAsync(password: Password);

        await OnboardAsync(password: null);

        var result = await SignInAsync(TypedNumber, Password);
        Assert.False(result.IsError);
    }

    [Fact]
    public async Task Re_onboarding_with_a_new_password_replaces_the_old_one()
    {
        // Which is how a forgotten password is reset: the rep is in the shop either way.
        await GivenRouteCustomerAsync();
        await OnboardAsync(password: Password);

        await OnboardAsync(password: "a-different-password");

        var oldOne = await SignInAsync(TypedNumber, Password);
        var newOne = await SignInAsync(TypedNumber, "a-different-password");

        Assert.True(oldOne.IsError);
        Assert.False(newOne.IsError);
    }

    [Fact]
    public async Task Two_shops_with_the_same_password_do_not_share_a_hash()
    {
        // BCrypt salts per row. Without that, one stolen table plus one known password names every
        // other account using it.
        await GivenCustomerAsync();
        await GivenCustomerAsync("+263772222222", "CUST-2", 2);

        var hashes = await _context.VanSalesCustomerAccounts
            .Select(a => a.PasswordHash)
            .ToListAsync();

        Assert.Equal(2, hashes.Count);
        Assert.NotEqual(hashes[0], hashes[1]);
    }

    // ── Fixture ─────────────────────────────────────────

    private static VanSalesCustomerAuthSettings Settings => new()
    {
        DefaultCountryCode = "+263",
        MaxConsecutiveFailuresBeforeLockout = 10,
        LockoutMinutes = 30,
        AccessTokenExpirationMinutes = 30,
        RefreshTokenExpirationDays = 90
    };

    private static JwtSettings Jwt => new()
    {
        SecretKey = "test-signing-key-that-is-long-enough-for-hs256",
        Issuer = "test-issuer",
        Audience = "test-audience"
    };

    private async Task<ErrorOr.ErrorOr<VanSalesCustomerSessionResult>> SignInAsync(
        string phone,
        string? password)
    {
        var handler = new SignInVanSalesCustomerHandler(
            _context,
            new VanSalesCustomerSessionIssuer(
                _context,
                new VanSalesCustomerTokenIssuer(Options.Create(Jwt), Options.Create(Settings)),
                Options.Create(Settings),
                NullLogger<VanSalesCustomerSessionIssuer>.Instance),
            Options.Create(Settings),
            Audit,
            NullLogger<SignInVanSalesCustomerHandler>.Instance);

        var result = await handler.Handle(
            new SignInVanSalesCustomerCommand(phone, password, "device-1", "Test Handset", "127.0.0.1"),
            default);
        _context.ChangeTracker.Clear();
        return result;
    }

    private int AccountId() =>
        _context.VanSalesCustomerAccounts.AsNoTracking().Single(a => a.PhoneE164 == StoredNumber).Id;

    [Fact]
    public async Task Once_the_rules_are_tightened_a_shops_password_needs_the_character_mix_too()
    {
        await GivenRouteCustomerAsync();
        var inForce = new PasswordPolicySettings { StrictFrom = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-2)) };
        var stillToCome = new PasswordPolicySettings { StrictFrom = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2)) };

        var refused = await OnboardAsync("lantern-and-river", inForce);
        Assert.True(refused.IsError);
        Assert.Equal("Password.PolicyNotMet", refused.FirstError.Code);

        Assert.False((await OnboardAsync("lantern-and-river", stillToCome)).IsError);
        Assert.False((await OnboardAsync("Lantern-and-river-7", inForce)).IsError);
    }

    private async Task<ErrorOr.ErrorOr<VanSalesCustomerAccountResult>> OnboardAsync(
        string? password, PasswordPolicySettings? policy = null)
    {
        var handler = new OnboardVanSalesCustomerAccountHandler(
            _context,
            new NoOpAuditService(),
            Options.Create(Settings),
            new FixedPasswordPolicy(policy ?? new PasswordPolicySettings()),
            NullLogger<OnboardVanSalesCustomerAccountHandler>.Instance);

        var result = await handler.Handle(
            new OnboardVanSalesCustomerAccountCommand(1, TypedNumber, "Owner", null, password),
            default);
        _context.ChangeTracker.Clear();
        return result;
    }

    private async Task GivenRouteCustomerAsync(
        string phone = StoredNumber,
        string code = "CUST-1",
        int routeCustomerId = 1)
    {
        _context.RouteCustomers.Add(new RouteCustomerEntity
        {
            Id = routeCustomerId,
            AssignedBusinessPartnerCode = $"BP-{routeCustomerId}",
            Code = code,
            Name = $"Shop {code}",
            Phone = phone,
            IsActive = true
        });

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    /// <summary>A shop with a sign-in, hashed the way onboarding hashes it.</summary>
    private async Task GivenCustomerAsync(
        string phone = StoredNumber,
        string code = "CUST-1",
        int routeCustomerId = 1,
        bool accountActive = true,
        string? password = Password)
    {
        await GivenRouteCustomerAsync(phone, code, routeCustomerId);

        _context.VanSalesCustomerAccounts.Add(new VanSalesCustomerAccountEntity
        {
            RouteCustomerId = routeCustomerId,
            PhoneE164 = phone,
            DisplayName = "Owner",
            IsActive = accountActive,
            PasswordHash = password is null ? null : VanSalesCustomerPassword.Hash(password),
            PasswordSetAt = password is null ? null : DateTime.UtcNow
        });

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task GivenPriorFailuresAsync(int count)
    {
        await _context.VanSalesCustomerAccounts.ExecuteUpdateAsync(
            s => s.SetProperty(a => a.FailedOtpCount, count));
        _context.ChangeTracker.Clear();
    }

    private async Task LockAsync()
    {
        await _context.VanSalesCustomerAccounts.ExecuteUpdateAsync(
            s => s.SetProperty(a => a.LockedUntil, DateTime.UtcNow.AddMinutes(30)));
        _context.ChangeTracker.Clear();
    }

    private sealed class NoOpAuditService : IAuditService
    {
        public Task LogAsync(string action, string username, string userRole, string? entityType = null,
            string? entityId = null, string? details = null, string? endpoint = null,
            bool isSuccess = true, string? errorMessage = null)
            => Task.CompletedTask;

        public Task LogAsync(string action, string? entityType = null, string? entityId = null)
            => Task.CompletedTask;

        public Task LogAsync(string action, string? entityType, string? entityId, string? details,
            bool isSuccess, string? errorMessage = null)
            => Task.CompletedTask;
    }

    /// <summary>
    /// <see cref="DailyStockSnapshotItemEntity.Version"/> is <c>[Timestamp]</c>, which Npgsql maps to
    /// the store-generated <c>xmin</c>. SQLite has no equivalent, EF leaves it out of the INSERT, and
    /// the NOT NULL constraint from EnsureCreated then fails. Nothing here touches that entity.
    /// </summary>
    private sealed class SqliteApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<DailyStockSnapshotItemEntity>()
                .Property(item => item.Version)
                .ValueGeneratedNever()
                .IsConcurrencyToken(false);
        }
    }
}
