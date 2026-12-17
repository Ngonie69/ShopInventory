using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// A notification shares the request's database context with the work that raised it, so a notification
/// the database refuses must not take that work down with it.
/// </summary>
/// <remarks>
/// On 2026-12-16 a van sale's fiscal device refused it with a long error. The "Sale Not Fiscalized" alert
/// quoted the error, went past <c>Notifications.Message</c>'s 1,000 characters and was refused. The refused
/// row stayed tracked, so the next save (the one recording the sale as Failed) sent it again and failed
/// too. The sale sat Pending with no error, and the handset told the rep it was still fiscalising.
/// </remarks>
public sealed class NotificationSaveFailureTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly NotificationService _notifications;

    public NotificationSaveFailureTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        _notifications = new NotificationService(
            _context,
            NullLogger<NotificationService>.Instance,
            new NoOpHubContext(),
            new StubPushNotificationService(),
            new RecordingWebhookService());
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task A_message_longer_than_its_column_is_stored_cut_and_marked()
    {
        var refusal = "UNCONFIRMED_SUBMISSION_BLOCKED: " + new string('x', 1500);

        await _notifications.CreateNotificationAsync(new CreateNotificationRequest
        {
            Title = "Sale Not Fiscalized: " + new string('T', 300),
            Message = "Sale VAN008-INV-20261216-9AC08A could not be fiscalized: " + refusal,
            Type = "Error",
            Category = "SalesOrder"
        });

        var stored = await _context.Notifications.AsNoTracking().SingleAsync();
        Assert.Equal(NotificationService.MaxMessageLength, stored.Message.Length);
        Assert.EndsWith("…", stored.Message);
        Assert.StartsWith("Sale VAN008-INV-20261216-9AC08A could not be fiscalized", stored.Message);
        Assert.Equal(NotificationService.MaxTitleLength, stored.Title.Length);
    }

    [Fact]
    public void Text_that_fits_is_left_alone_and_a_surrogate_pair_is_never_split()
    {
        Assert.Equal("short", NotificationService.FitTo("short", 10));

        // An emoji is two chars; cutting at 5 would leave its high half as the last character kept.
        var cut = NotificationService.FitTo("abc\U0001F9C0defgh", 5);

        Assert.Equal("abc…", cut);
    }

    [Fact]
    public async Task A_refused_notification_does_not_fail_the_callers_next_save()
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = "van008",
            PasswordHash = "x",
            Role = "Sales",
            IsActive = true
        };
        _context.Users.Add(user);
        await _context.SaveChangesAsync();

        // The caller's own change, still unsaved when it raises the notification.
        user.FirstName = "Refused";

        // Type is NOT NULL; leaving it out is a refusal any database makes, whatever it allows for length.
        await Assert.ThrowsAsync<DbUpdateException>(() => _notifications.CreateNotificationAsync(
            new CreateNotificationRequest { Title = "t", Message = "m", Type = null! }));

        await _context.SaveChangesAsync();

        var saved = await _context.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.Equal("Refused", saved.FirstName);
        Assert.Empty(await _context.Notifications.AsNoTracking().ToListAsync());
    }
}
