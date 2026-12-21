using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Wrong codes and wrong current passwords on the customer portal count towards the sign-in lockout.
/// </summary>
public sealed class CustomerPortalAttemptLimitTests : IDisposable
{
    private const string Code = "TST001";
    private const string Password = "Gr4nite-Kettle!92";
    private const string Ip = "192.0.2.9";
    private const int MaxAttempts = 5;

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<WebAppDbContext> _options;
    private string _emailedCode = "";

    public CustomerPortalAttemptLimitTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<WebAppDbContext>().UseSqlite(_connection).Options;

        using var context = new WebAppDbContext(_options);
        context.Database.EnsureCreated();
        context.CustomerPortalUsers.Add(new CustomerPortalUser
        {
            CardCode = Code,
            CardName = "Test Customer",
            Email = "buyer@example.test",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, 4),
            TwoFactorEnabled = true
        });
        context.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task The_emailed_code_signs_in()
    {
        var session = await PasswordStepAsync();

        var login = await EnterAsync(session, _emailedCode);

        Assert.True(login.Success, login.Message);
        Assert.False(string.IsNullOrEmpty(login.AccessToken));
    }

    [Fact]
    public async Task A_mistyped_code_can_be_corrected_and_the_count_clears()
    {
        var session = await PasswordStepAsync();

        Assert.False((await EnterAsync(session, WrongCode())).Success);
        Assert.True((await EnterAsync(session, _emailedCode)).Success);

        Assert.Equal(0, (await AccountAsync()).FailedLoginAttempts);
    }

    [Fact]
    public async Task Too_many_wrong_codes_lock_the_account_and_end_the_session()
    {
        var session = await PasswordStepAsync();
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            Assert.False((await EnterAsync(session, WrongCode())).Success);

        Assert.False((await EnterAsync(session, _emailedCode)).Success);
        Assert.True((await AccountAsync()).LockedUntil > DateTime.UtcNow);
        Assert.False((await SignInAsync()).Success);

        await using var context = new WebAppDbContext(_options);
        Assert.False(await context.AppSettings.AnyAsync(setting => setting.Category == "2FA"));
    }

    [Fact]
    public async Task Asking_for_a_new_code_does_not_restart_the_count()
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            Assert.False((await EnterAsync(await PasswordStepAsync(), WrongCode())).Success);

        Assert.False((await SignInAsync()).Success);
    }

    [Fact]
    public async Task An_account_suspended_after_the_password_step_is_not_signed_in()
    {
        var session = await PasswordStepAsync();
        await using (var context = new WebAppDbContext(_options))
        {
            var account = await context.CustomerPortalUsers.SingleAsync();
            account.IsActive = false;
            account.Status = "Suspended";
            await context.SaveChangesAsync();
        }

        Assert.False((await EnterAsync(session, _emailedCode)).Success);
        Assert.Equal("Suspended", (await AccountAsync()).Status);
    }

    [Fact]
    public async Task Wrong_current_passwords_when_changing_it_count_too()
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            Assert.False((await ChangeAsync($"guess-{attempt}")).Success);

        Assert.False((await ChangeAsync(Password)).Success);
        Assert.True((await AccountAsync()).LockedUntil > DateTime.UtcNow);
    }

    private Task<(bool Success, string Message)> ChangeAsync(string current) =>
        Service().ChangePasswordAsync(Code, new CustomerPasswordChangeRequest
        {
            CurrentPassword = current,
            NewPassword = "Vi0let-Harbour!37",
            ConfirmPassword = "Vi0let-Harbour!37"
        }, Ip);

    private Task<CustomerLoginResponse> SignInAsync() =>
        Service().LoginAsync(new CustomerLoginRequest { CardCode = Code, Password = Password }, Ip, null);

    private async Task<string> PasswordStepAsync()
    {
        var login = await SignInAsync();
        Assert.True(login.RequiresTwoFactor, login.Message);
        return login.TwoFactorToken!;
    }

    private Task<CustomerLoginResponse> EnterAsync(string session, string code) =>
        Service().VerifyTwoFactorAsync(new CustomerTwoFactorRequest { TwoFactorToken = session, Code = code }, Ip, null);

    private string WrongCode() => ((int.Parse(_emailedCode) + 1) % 1_000_000).ToString("D6");

    private async Task<CustomerPortalUser> AccountAsync()
    {
        await using var context = new WebAppDbContext(_options);
        return await context.CustomerPortalUsers.AsNoTracking().SingleAsync();
    }

    private CustomerAuthService Service() => new(
        new TestDbContextFactory(_options),
        Stub<IBusinessPartnerService>((method, _) => method.Name switch
        {
            nameof(IBusinessPartnerService.GetBusinessPartnerByCodeAsync) => Task.FromResult<BusinessPartnerDto?>(
                new BusinessPartnerDto { CardCode = Code, CardName = "Test Customer" }),
            _ => throw new NotSupportedException(method.Name)
        }),
        new CustomerLinkedAccountService(new TestDbContextFactory(_options), NullLogger<CustomerLinkedAccountService>.Instance),
        Stub<IEmailService>((method, args) =>
        {
            if (method.Name != nameof(IEmailService.SendEmailAsync))
                throw new NotSupportedException(method.Name);

            _emailedCode = Regex.Match((string)args![3]!, @"<strong>(\d{6})</strong>").Groups[1].Value;
            return Task.FromResult(true);
        }),
        NullLogger<CustomerAuthService>.Instance,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CustomerPortal:JwtSecret"] = "unit-test-only-customer-portal-signing-value-0001"
        }).Build());

    private static T Stub<T>(Func<MethodInfo, object?[]?, object?> answer) where T : class
    {
        var proxy = DispatchProxy.Create<T, StubProxy>();
        ((StubProxy)(object)proxy).Answer = answer;
        return proxy;
    }

    public class StubProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?> Answer { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer(targetMethod!, args);
    }

    private sealed class TestDbContextFactory(DbContextOptions<WebAppDbContext> options) : IDbContextFactory<WebAppDbContext>
    {
        public WebAppDbContext CreateDbContext() => new(options);
    }
}
