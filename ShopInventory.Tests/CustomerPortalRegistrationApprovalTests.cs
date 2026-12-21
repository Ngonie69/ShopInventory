using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Signing up on the customer portal asks for access. The account opens when staff approve it.
/// </summary>
public sealed class CustomerPortalRegistrationApprovalTests : IDisposable
{
    private const string Code = "TST001";
    private const string Password = "Gr4nite-Kettle!92";
    private const string NewPassword = "Vi0let-Harbour!37";
    private const string Email = "asker@example.test";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<WebAppDbContext> _options;
    private readonly List<string> _resetTokens = [];

    public CustomerPortalRegistrationApprovalTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<WebAppDbContext>().UseSqlite(_connection).Options;

        using var context = new WebAppDbContext(_options);
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task A_new_registration_cannot_sign_in()
    {
        Assert.True(await Service().RegisterCustomerAsync(Code, Email, Password, "192.0.2.1"));

        var account = Assert.Single(await AccountsAsync());
        Assert.False(account.IsActive);
        Assert.True(account.IsAwaitingApproval);

        var login = await SignInAsync(Code, Password);
        Assert.False(login.Success);
        Assert.Null(login.AccessToken);
    }

    [Fact]
    public async Task Once_approved_it_can_sign_in()
    {
        await Service().RegisterCustomerAsync(Code, Email, Password, "192.0.2.1");
        await ChangeAsync(account =>
        {
            account.IsActive = true;
            account.Status = account.SettledStatus;
        });

        var login = await SignInAsync(Code, Password);

        Assert.True(login.Success, login.Message);
        Assert.False(string.IsNullOrEmpty(login.AccessToken));
    }

    [Fact]
    public async Task A_password_reset_does_not_approve_it()
    {
        await Service().RegisterCustomerAsync(Code, Email, Password, "192.0.2.1");

        await Service().RequestPasswordResetAsync(
            new CustomerPasswordResetRequest { CardCode = Code, Email = Email }, "192.0.2.1");
        var reset = await Service().ResetPasswordAsync(Assert.Single(_resetTokens), NewPassword, "192.0.2.1");

        Assert.True(reset.Success, reset.Message);
        Assert.True(Assert.Single(await AccountsAsync()).IsAwaitingApproval);
        Assert.False((await SignInAsync(Code, NewPassword)).Success);
    }

    [Fact]
    public async Task Sign_in_by_email_prefers_the_active_account()
    {
        // The waiting row comes first, so an unordered lookup by email would find it.
        await Service().RegisterCustomerAsync("TST002", Email, NewPassword, "192.0.2.1");
        await using (var context = new WebAppDbContext(_options))
        {
            context.CustomerPortalUsers.Add(new CustomerPortalUser
            {
                CardCode = Code,
                CardName = "Real Customer",
                Email = Email,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, 4)
            });
            await context.SaveChangesAsync();
        }

        var login = await SignInAsync(Email, Password);

        Assert.True(login.Success, login.Message);
    }

    [Fact]
    public async Task The_same_code_in_another_case_is_the_same_account()
    {
        Assert.True(await Service().RegisterCustomerAsync(Code, Email, Password, "192.0.2.1"));
        Assert.False(await Service().RegisterCustomerAsync(Code.ToLowerInvariant(), Email, Password, "192.0.2.2"));

        Assert.Equal(Code, Assert.Single(await AccountsAsync()).CardCode);
    }

    [Fact]
    public async Task One_address_can_only_ask_three_times_in_five_minutes()
    {
        for (var i = 1; i <= 3; i++)
            Assert.True(await Service().RegisterCustomerAsync($"TST10{i}", Email, Password, "192.0.2.1"));

        Assert.False(await Service().RegisterCustomerAsync("TST104", Email, Password, "192.0.2.1"));
        Assert.True(await Service().RegisterCustomerAsync("TST104", Email, Password, "192.0.2.2"));
    }

    [Theory]
    [InlineData(true, CustomerPortalUser.PendingStatus, "Active")]
    [InlineData(false, CustomerPortalUser.PendingStatus, CustomerPortalUser.PendingStatus)]
    [InlineData(false, "Active", "Suspended")]
    [InlineData(false, "Suspended", "Suspended")]
    public void A_staff_edit_leaves_a_waiting_account_waiting(bool isActive, string status, string expected) =>
        Assert.Equal(expected, new CustomerPortalUser { IsActive = isActive, Status = status }.SettledStatus);

    private Task<CustomerLoginResponse> SignInAsync(string identifier, string password) =>
        Service().LoginAsync(new CustomerLoginRequest { CardCode = identifier, Password = password }, "192.0.2.9", null);

    private async Task<List<CustomerPortalUser>> AccountsAsync()
    {
        await using var context = new WebAppDbContext(_options);
        return await context.CustomerPortalUsers.AsNoTracking().ToListAsync();
    }

    private async Task ChangeAsync(Action<CustomerPortalUser> change)
    {
        await using var context = new WebAppDbContext(_options);
        change(await context.CustomerPortalUsers.SingleAsync());
        await context.SaveChangesAsync();
    }

    private CustomerAuthService Service() => new(
        new TestDbContextFactory(_options),
        Stub<IBusinessPartnerService>((method, args) => method.Name switch
        {
            // SAP finds a code whatever case it is typed in and answers with its own spelling.
            nameof(IBusinessPartnerService.GetBusinessPartnerByCodeAsync) => Task.FromResult<BusinessPartnerDto?>(
                new BusinessPartnerDto { CardCode = ((string)args![0]!).ToUpperInvariant(), CardName = "Test Customer" }),
            _ => throw new NotSupportedException(method.Name)
        }),
        new CustomerLinkedAccountService(new TestDbContextFactory(_options), NullLogger<CustomerLinkedAccountService>.Instance),
        Stub<IEmailService>((method, args) =>
        {
            if (method.Name != nameof(IEmailService.SendPasswordResetAsync))
                throw new NotSupportedException(method.Name);

            _resetTokens.Add((string)args![2]!);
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
