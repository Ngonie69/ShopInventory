using System.Security.Claims;
using System.Text.Json;
using ErrorOr;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Common.Security;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.UserManagement.Commands.CreateUser;
using ShopInventory.Features.UserManagement.Commands.DeleteUser;
using ShopInventory.Features.UserManagement.Commands.ResetTwoFactor;
using ShopInventory.Features.UserManagement.Commands.UnlockUser;
using ShopInventory.Features.UserManagement.Commands.UpdateUser;
using ShopInventory.Features.UserManagement.Commands.UpdateUserPermissions;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// An account given the user-management permissions, without being an administrator, manages ordinary
/// accounts and nothing above itself.
/// </summary>
public sealed class AccountEditLimitsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ApplicationDbContext _context;
    private readonly User _admin;
    private readonly User _otherAdmin;
    private readonly User _integration;
    private readonly User _delegate;
    private readonly User _cashier;

    public AccountEditLimitsTests()
    {
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        _admin = Add("admin", ApplicationRoles.Admin);
        _otherAdmin = Add("admin-two", ApplicationRoles.Admin);
        _integration = Add("integration", ApplicationRoles.ApiUser);
        _cashier = Add("cashier", ApplicationRoles.Cashier);
        _delegate = Add("office", ApplicationRoles.Manager,
            Permission.ViewUsers, Permission.CreateUsers, Permission.EditUsers, Permission.DeleteUsers,
            Permission.ManageUserPermissions);
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Only_an_admin_touches_an_account_with_full_access()
    {
        foreach (var target in new[] { _otherAdmin, _integration })
        {
            foreach (var act in EveryAction(target.Id))
            {
                Refused("UserManagement.OnlyAdminManagesAdmins", await act(_delegate));
            }
        }

        foreach (var act in EveryAction(_otherAdmin.Id))
        {
            Allowed(await act(_admin));
        }
    }

    [Fact]
    public async Task Someone_given_user_management_still_manages_ordinary_accounts()
    {
        foreach (var act in EveryAction(_cashier.Id))
        {
            Allowed(await act(_delegate));
        }
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData(" admin ")]
    [InlineData("ApiUser")]
    public async Task Only_an_admin_gives_an_account_full_access(string role)
    {
        Refused("UserManagement.OnlyAdminManagesAdmins",
            await UpdateAsync(_delegate, _cashier.Id, new UpdateUserDetailRequest { Role = role }));
        Refused("UserManagement.OnlyAdminManagesAdmins",
            await UpdateAsync(_delegate, _delegate.Id, new UpdateUserDetailRequest { Role = role }));
        Refused("UserManagement.OnlyAdminManagesAdmins", await CreateAsync(_delegate, role));

        Assert.Equal(ApplicationRoles.Cashier, (await ReloadAsync(_cashier.Id)).Role);
    }

    [Fact]
    public async Task An_admin_may_make_another_admin()
    {
        Allowed(await UpdateAsync(_admin, _cashier.Id, new UpdateUserDetailRequest { Role = ApplicationRoles.Admin }));
        Allowed(await CreateAsync(_admin, ApplicationRoles.Admin));
    }

    [Fact]
    public async Task Nobody_but_an_admin_changes_their_own_role()
    {
        Refused("UserManagement.CannotChangeOwnRole",
            await UpdateAsync(_delegate, _delegate.Id, new UpdateUserDetailRequest { Role = ApplicationRoles.Cashier }));

        // The edit form sends the role back on every save, so an unchanged one is not a change.
        Allowed(await UpdateAsync(_delegate, _delegate.Id,
            new UpdateUserDetailRequest { Role = ApplicationRoles.Manager, FirstName = "Tendai" }));
    }

    [Fact]
    public async Task A_permission_is_given_only_by_someone_who_holds_it()
    {
        List<string> notHeld = [Permission.ManageBackups];

        Refused("UserManagement.CannotGrantPermissionNotHeld", await PermissionsAsync(_delegate, _cashier.Id, notHeld));
        Refused("UserManagement.CannotGrantPermissionNotHeld", await PermissionsAsync(_delegate, _delegate.Id, notHeld));
        Refused("UserManagement.CannotGrantPermissionNotHeld",
            await UpdateAsync(_delegate, _cashier.Id, new UpdateUserDetailRequest { Permissions = notHeld }));
        Refused("UserManagement.CannotGrantPermissionNotHeld",
            await CreateAsync(_delegate, ApplicationRoles.Manager, notHeld));

        Allowed(await PermissionsAsync(_admin, _cashier.Id, notHeld));
    }

    [Fact]
    public async Task The_permissions_window_may_send_back_what_the_account_already_has()
    {
        // The window ticks the account's effective permissions and sends the whole list on save. A cashier
        // holds some a manager does not.
        var held = Permission.GetDefaultPermissionsForRole(ApplicationRoles.Cashier);
        Assert.NotEmpty(held.Except(Permission.GetDefaultPermissionsForRole(ApplicationRoles.Manager)));

        Allowed(await PermissionsAsync(_delegate, _cashier.Id, [.. held, Permission.ViewUsers]));
    }

    // ---- Helpers ---------------------------------------------------------------------------------

    private IEnumerable<Func<User, Task<IErrorOr>>> EveryAction(Guid target) =>
    [
        caller => UpdateAsync(caller, target, new UpdateUserDetailRequest { FirstName = "Changed" }),
        caller => PermissionsAsync(caller, target, [Permission.ViewUsers]),
        async caller => await new ResetTwoFactorHandler(_context, As(caller), Accounts, Service, Audit)
            .Handle(new ResetTwoFactorCommand(target), default),
        async caller => await new UnlockUserHandler(_context, As(caller), Accounts, Service, Audit)
            .Handle(new UnlockUserCommand(target), default),
        async caller => await new DeleteUserHandler(_context, As(caller), Accounts, Service, Audit)
            .Handle(new DeleteUserCommand(target), default)
    ];

    private async Task<IErrorOr> UpdateAsync(User caller, Guid target, UpdateUserDetailRequest request)
    {
        _context.ChangeTracker.Clear();
        return await new UpdateUserHandler(
                _context, As(caller), new MemoryCache(new MemoryCacheOptions()), Audit,
                StubProxy.Unused<IBusinessPartnerService>(), StubProxy.Unused<INotificationService>(),
                NullLogger<UpdateUserHandler>.Instance)
            .Handle(new UpdateUserCommand(target, request), default);
    }

    private async Task<IErrorOr> CreateAsync(User caller, string role, List<string>? permissions = null) =>
        await new CreateUserHandler(
                _context, As(caller), Audit, TestPasswords.For(_context), NullLogger<CreateUserHandler>.Instance)
            .Handle(new CreateUserCommand(new CreateUserDetailRequest
            {
                Username = "new-account",
                Email = "new-account@example.test",
                Password = "a-long-Passw0rd!",
                Role = role,
                Permissions = permissions
            }), default);

    private async Task<IErrorOr> PermissionsAsync(User caller, Guid target, List<string> permissions)
    {
        _context.ChangeTracker.Clear();
        return await new UpdateUserPermissionsHandler(_context, As(caller), Service, Audit)
            .Handle(new UpdateUserPermissionsCommand(target,
                new UpdatePermissionsRequest { Permissions = permissions, ReplaceAll = true }), default);
    }

    private User Add(string username, string role, params string[] permissions)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = username,
            Email = $"{username}@example.test",
            PasswordHash = "x",
            Role = role,
            IsActive = true,
            Permissions = permissions.Length == 0 ? null : JsonSerializer.Serialize(permissions)
        };
        _context.Users.Add(user);
        return user;
    }

    private Task<User> ReloadAsync(Guid id) => _context.Users.AsNoTracking().SingleAsync(user => user.Id == id);

    private CallerAccountReader Accounts => new(_context);

    private UserManagementService Service =>
        new(_context, new MemoryCache(new MemoryCacheOptions()), NullLogger<UserManagementService>.Instance, new SignInThrottle());

    private static IAuditService Audit => StubProxy.For<IAuditService>((_, _) => Task.CompletedTask);

    private static IHttpContextAccessor As(User user) => new HttpContextAccessor
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Name, user.Username)],
                "Test"))
        }
    };

    private static void Allowed(IErrorOr result) =>
        Assert.False(result.IsError, result.IsError ? result.Errors![0].Description : null);

    private static void Refused(string code, IErrorOr result)
    {
        Assert.True(result.IsError, $"expected {code}");
        Assert.Equal(code, result.Errors![0].Code);
        Assert.Equal(ErrorType.Forbidden, result.Errors[0].Type);
    }
}
