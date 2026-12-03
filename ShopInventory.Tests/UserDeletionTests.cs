using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.Users.Commands.DeleteUser;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Deleting a user from User Management. The documents a user touched (POD and other uploads,
/// generated or emailed documents, signatures, templates) outlive the account: the delete goes
/// through and those rows just lose their link to the person.
/// </summary>
/// <remarks>
/// Runs on SQLite, which enforces foreign keys the way Postgres does, so a link that would make
/// Postgres refuse the delete fails here too.
/// </remarks>
public sealed class UserDeletionTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public UserDeletionTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_connection)
            .Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task A_user_who_uploaded_and_generated_documents_can_be_deleted()
    {
        var driver = AddUser("driver1", "Driver");
        AddUser("boss", "Admin");
        await _context.SaveChangesAsync();

        _context.DocumentTemplates.Add(new DocumentTemplateEntity
        {
            Name = "Invoice",
            DocumentType = "Invoice",
            HtmlContent = "<p></p>",
            CreatedByUserId = driver.Id
        });
        await _context.SaveChangesAsync();
        var templateId = await _context.DocumentTemplates.Select(t => t.Id).SingleAsync();

        _context.DocumentAttachments.Add(new DocumentAttachmentEntity
        {
            EntityType = "Invoice",
            EntityId = 1001,
            FileName = "pod.jpg",
            StoredFileName = "invoices/1001/pod.jpg",
            UploadedByUserId = driver.Id
        });
        _context.DocumentHistory.Add(new DocumentHistoryEntity
        {
            DocumentType = "Invoice",
            EntityId = 1001,
            Action = "Emailed",
            TemplateId = templateId,
            GeneratedByUserId = driver.Id
        });
        _context.DocumentSignatures.Add(new DocumentSignatureEntity
        {
            DocumentType = "Invoice",
            DocumentId = 1001,
            SignerName = "Driver One",
            SignatureData = "data:image/png;base64,AAAA",
            UserId = driver.Id
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await DeleteAsync(driver.Id);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        _context.ChangeTracker.Clear();
        Assert.False(await _context.Users.AnyAsync(u => u.Id == driver.Id));

        // The documents are kept; only the link to the deleted account goes.
        var attachment = await _context.DocumentAttachments.SingleAsync();
        Assert.Null(attachment.UploadedByUserId);
        var history = await _context.DocumentHistory.SingleAsync();
        Assert.Null(history.GeneratedByUserId);
        Assert.Equal(templateId, history.TemplateId);
        var signature = await _context.DocumentSignatures.SingleAsync();
        Assert.Null(signature.UserId);
        var template = await _context.DocumentTemplates.SingleAsync();
        Assert.Null(template.CreatedByUserId);
    }

    [Fact]
    public async Task The_last_admin_still_cannot_be_deleted()
    {
        var admin = AddUser("onlyadmin", "Admin");
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await DeleteAsync(admin.Id);

        Assert.True(result.IsError);
        Assert.Equal("User.LastAdmin", result.FirstError.Code);
        Assert.True(await _context.Users.AnyAsync(u => u.Id == admin.Id));
    }

    private User AddUser(string username, string role)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = username,
            PasswordHash = "x",
            Role = role
        };
        _context.Users.Add(user);
        return user;
    }

    private Task<ErrorOr.ErrorOr<ErrorOr.Deleted>> DeleteAsync(Guid id)
    {
        var handler = new DeleteUserHandler(
            _context,
            StubProxy.For<IAuditService>((method, _) => method.ReturnType == typeof(Task) ? Task.CompletedTask : null),
            StubProxy.For<INotificationService>((_, _) => Task.FromResult(new NotificationDto())),
            NullLogger<DeleteUserHandler>.Instance);

        return handler.Handle(new DeleteUserCommand(id), CancellationToken.None);
    }
}
