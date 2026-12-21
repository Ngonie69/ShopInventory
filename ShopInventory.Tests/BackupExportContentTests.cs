using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>A backup export carries the records, and none of the values people or integrations sign in with.</summary>
public sealed class BackupExportContentTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("backup-export-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task The_export_leaves_out_sign_in_values_and_keeps_the_rest()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();

        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = "tendai",
            Role = ApplicationRoles.Admin,
            PasswordHash = "SECRET-password-hash",
            TwoFactorSecret = "SECRET-authenticator",
            TwoFactorBackupCodes = "SECRET-codes",
            TwoFactorEnabled = true
        };
        context.Users.Add(user);
        context.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = "SECRET-refresh",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1),
            CreatedByIp = "127.0.0.1"
        });
        context.Webhooks.Add(new Webhook
        {
            Name = "orders",
            Url = "https://example.test/hook",
            Secret = "SECRET-signing",
            CustomHeaders = "SECRET-header"
        });
        context.SystemConfigs.AddRange(
            new SystemConfigEntity { Key = "smtp.password", Value = "SECRET-smtp", ValueType = "encrypted" },
            new SystemConfigEntity { Key = "company.name", Value = "Kept Value", ValueType = "string" });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var service = new BackupService(
            context,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:Path"] = _folder })
                .Build(),
            NullLogger<BackupService>.Instance);
        var backup = await service.CreateBackupAsync(new CreateBackupRequest { BackupType = "Full" }, user.Id);

        using var zip = ZipFile.OpenRead(Path.Combine(_folder, backup.FileName));
        var files = zip.Entries.ToDictionary(entry => entry.Name, entry =>
        {
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        });

        Assert.All(files, file => Assert.DoesNotContain("SECRET", file.Value));
        Assert.DoesNotContain("refresh_tokens.json", files.Keys);

        using var users = JsonDocument.Parse(files["users.json"]);
        var exported = users.RootElement.EnumerateArray().Single(row => row.GetProperty("username").GetString() == "tendai");
        Assert.True(exported.GetProperty("twoFactorEnabled").GetBoolean());
        Assert.False(exported.TryGetProperty("passwordHash", out _));
        Assert.Contains("Kept Value", files["system_configs.json"]);
        Assert.Contains("https://example.test/hook", files["webhooks.json"]);
        Assert.Contains("User.PasswordHash", files["_metadata.json"]);

        // The setting itself is untouched: the export blanked its own copy.
        Assert.Equal("SECRET-smtp", (await context.SystemConfigs.AsNoTracking().SingleAsync(c => c.Key == "smtp.password")).Value);
    }
}
