using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Health;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// While the attachment store cannot be reached, uploads are kept on the server's own disk and moved
/// into the store when it answers again. Between 20 November and 2 December 2026 the production store
/// was unreachable for about four days in all, and every POD upload in that time was refused.
/// </summary>
/// <remarks>
/// The store is broken as in <see cref="AttachmentStorageUnavailableTests"/>: a file standing where the
/// attachments folder belongs, so creating any folder under it fails, as it did through the dead link.
/// </remarks>
public sealed class AttachmentSpoolTests : IDisposable
{
    private const string EntityType = "Invoice";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<ApplicationDbContext> _options;
    private readonly ApplicationDbContext _context;
    private readonly ServiceProvider _services;
    private readonly string _uploadRoot;
    private readonly AttachmentStorageMonitor _monitor;
    private readonly CapturingLogger<AttachmentSpool> _spoolLogger = new();
    private readonly CapturingLogger<DocumentService> _serviceLogger = new();
    private readonly AttachmentSpool _spool;
    private readonly IConfiguration _configuration;

    public AttachmentSpoolTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _context = new ApplicationDbContext(_options);
        _context.Database.EnsureCreated();

        _services = new ServiceCollection()
            .AddScoped(_ => new ApplicationDbContext(_options))
            .BuildServiceProvider();

        _uploadRoot = Path.Combine(Path.GetTempPath(), $"shopinv-spool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_uploadRoot);

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["FileStorage:UploadPath"] = _uploadRoot })
            .Build();
        _monitor = new AttachmentStorageMonitor(_configuration, TimeProvider.System, NullLogger<AttachmentStorageMonitor>.Instance);
        _spool = new AttachmentSpool(
            _configuration,
            _monitor,
            _services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            _spoolLogger);
    }

    public void Dispose()
    {
        _services.Dispose();
        _context.Dispose();
        _connection.Dispose();

        try
        {
            Directory.Delete(_uploadRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Store => Path.Combine(_uploadRoot, DocumentStoragePath.AttachmentsFolder);

    private string SpoolRoot => Path.Combine(_uploadRoot, DocumentStoragePath.SpoolFolder);

    private void BreakStore() => File.WriteAllText(Store, "not a directory");

    private void MendStore()
    {
        File.Delete(Store);
        Directory.CreateDirectory(Store);
    }

    private DocumentService CreateService(AttachmentSpool? spool) => new(
        _context,
        emailService: null!,
        sapServiceLayerClient: null!,
        _serviceLogger,
        new MemoryCache(new MemoryCacheOptions()),
        HybridLookupCacheTests.NewHybridCache(),
        _configuration,
        spool);

    private static Task<AttachmentUploadOutcome> UploadAsync(
        DocumentService service,
        int entityId,
        Stream content,
        string? externalReference = null) =>
        service.UploadAttachmentWithOutcomeAsync(
            new UploadAttachmentRequest { EntityType = EntityType, EntityId = entityId, ExternalReference = externalReference },
            content,
            "pod.bin",
            "application/octet-stream",
            userId: null,
            CancellationToken.None);

    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

    private string StoredPath(int attachmentId)
    {
        using var context = new ApplicationDbContext(_options);
        return context.DocumentAttachments.AsNoTracking().Single(a => a.Id == attachmentId).StoredFileName;
    }

    private static async Task<string> ReadAllAsync(Stream stream)
    {
        await using (stream)
        {
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync();
        }
    }

    private static string[] FilesUnder(string folder) =>
        Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];

    [Fact]
    public async Task An_upload_the_store_refuses_is_kept_on_this_server_and_can_be_downloaded()
    {
        BreakStore();
        var service = CreateService(_spool);

        var outcome = await UploadAsync(service, 2201332, Bytes("pod-photo-bytes"));

        var stored = StoredPath(outcome.Attachment.Id);
        Assert.StartsWith(Path.Combine(SpoolRoot, EntityType, "2201332") + Path.DirectorySeparatorChar, stored);
        Assert.Equal("pod-photo-bytes", await File.ReadAllTextAsync(stored));

        var (stream, fileName, _) = await service.DownloadAttachmentAsync(outcome.Attachment.Id);
        Assert.Equal("pod.bin", fileName);
        Assert.Equal("pod-photo-bytes", await ReadAllAsync(stream!));

        // The store failed before the monitor knew, so this one waited on it, and says so.
        Assert.Contains(_serviceLogger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("kept it on this server"));
    }

    [Fact]
    public async Task Once_the_monitor_knows_the_store_is_down_uploads_go_straight_to_the_spool()
    {
        BreakStore();
        await _monitor.ProbeAsync(CancellationToken.None);
        Assert.True(_spool.StoreUnavailable);

        // A stream that cannot go back can only be written once, so this passes only if the store was
        // never tried. The next test is the control.
        var outcome = await UploadAsync(CreateService(_spool), 2201332, new ForwardOnlyStream(Bytes("pod-photo-bytes")));

        Assert.StartsWith(SpoolRoot, StoredPath(outcome.Attachment.Id));
        Assert.DoesNotContain(_serviceLogger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task An_upload_that_cannot_be_read_twice_still_fails_when_the_store_refuses_it_unannounced()
    {
        BreakStore();

        await Assert.ThrowsAsync<AttachmentStorageUnavailableException>(
            () => UploadAsync(CreateService(_spool), 2201332, new ForwardOnlyStream(Bytes("pod-photo-bytes"))));

        Assert.Empty(_context.DocumentAttachments);
    }

    [Fact]
    public async Task When_the_spool_fails_too_the_upload_is_refused_with_the_stores_failure()
    {
        BreakStore();
        File.WriteAllText(SpoolRoot, "not a directory either");

        var refused = await Assert.ThrowsAsync<AttachmentStorageUnavailableException>(
            () => UploadAsync(CreateService(_spool), 2201332, Bytes("pod-photo-bytes")));

        Assert.StartsWith(Store + Path.DirectorySeparatorChar, refused.AttachmentPath);
        Assert.Empty(_context.DocumentAttachments);
        Assert.Contains(_serviceLogger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("on this server either"));
    }

    [Fact]
    public async Task Spooled_uploads_move_into_the_store_once_it_answers()
    {
        BreakStore();
        await _monitor.ProbeAsync(CancellationToken.None);
        var service = CreateService(_spool);

        // One saved through EF, one through the external-reference insert, as handsets send them.
        var first = await UploadAsync(service, 2201332, Bytes("first-photo"));
        var second = await UploadAsync(service, 2201335, Bytes("second-photo"), externalReference: "pod-2201335-1");

        MendStore();
        await _monitor.ProbeAsync(CancellationToken.None);
        var pass = await _spool.MoveAsync(CancellationToken.None);

        Assert.Equal(AttachmentSpoolPassOutcome.Moved, pass.Outcome);
        Assert.Equal(2, pass.Moved);
        Assert.Null(pass.Error);

        var firstPath = StoredPath(first.Attachment.Id);
        var secondPath = StoredPath(second.Attachment.Id);
        Assert.StartsWith(Path.Combine(Store, EntityType, "2201332") + Path.DirectorySeparatorChar, firstPath);
        Assert.StartsWith(Path.Combine(Store, EntityType, "2201335") + Path.DirectorySeparatorChar, secondPath);
        Assert.Equal("first-photo", await File.ReadAllTextAsync(firstPath));
        Assert.Equal("second-photo", await File.ReadAllTextAsync(secondPath));

        // Nothing is left in the spool, not even the empty folders, and no half-copies in the store.
        Assert.All(FilesUnder(SpoolRoot), f => Assert.Equal(AttachmentSpool.LockFileName, Path.GetFileName(f)));
        Assert.Empty(Directory.GetDirectories(SpoolRoot));
        Assert.DoesNotContain(FilesUnder(Store), f => f.EndsWith(AttachmentSpool.PartialSuffix, StringComparison.Ordinal));

        Assert.Equal(0, _spool.Current.Waiting);
        Assert.NotNull(_spool.Current.LastMovedAt);
        Assert.Contains(_spoolLogger.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("Moved 2 upload(s)"));

        // A second pass finds nothing to do and changes nothing.
        var again = await _spool.MoveAsync(CancellationToken.None);
        Assert.Equal(AttachmentSpoolPassOutcome.Empty, again.Outcome);
        Assert.Equal(firstPath, StoredPath(first.Attachment.Id));
    }

    [Fact]
    public async Task A_download_holding_the_row_from_before_the_move_still_finds_the_file()
    {
        BreakStore();
        await _monitor.ProbeAsync(CancellationToken.None);
        var service = CreateService(_spool);

        // Saved through EF, so the service's context keeps tracking the row with the spool path. A
        // tracked row is returned as it is, not reread, which is the stale read a request can make.
        var outcome = await UploadAsync(service, 2201332, Bytes("pod-photo-bytes"));

        MendStore();
        await _monitor.ProbeAsync(CancellationToken.None);
        Assert.Equal(1, (await _spool.MoveAsync(CancellationToken.None)).Moved);

        var (stream, _, _) = await service.DownloadAttachmentAsync(outcome.Attachment.Id);

        Assert.NotNull(stream);
        Assert.Equal("pod-photo-bytes", await ReadAllAsync(stream!));
    }

    [Fact]
    public async Task Nothing_moves_while_the_store_is_down()
    {
        BreakStore();
        await _monitor.ProbeAsync(CancellationToken.None);
        var outcome = await UploadAsync(CreateService(_spool), 2201332, Bytes("pod-photo-bytes"));
        var spooled = StoredPath(outcome.Attachment.Id);

        var pass = await _spool.MoveAsync(CancellationToken.None);

        Assert.Equal(AttachmentSpoolPassOutcome.StoreNotAnswering, pass.Outcome);
        Assert.Equal(1, pass.Left);
        Assert.Equal(spooled, StoredPath(outcome.Attachment.Id));
        Assert.True(File.Exists(spooled));
        Assert.Equal(1, _spool.Current.Waiting);
        Assert.NotNull(_spool.Current.OldestWaitingSince);
    }

    [Fact]
    public async Task Nothing_moves_before_the_store_has_taken_a_test_write()
    {
        BreakStore();
        var outcome = await UploadAsync(CreateService(_spool), 2201332, Bytes("pod-photo-bytes"));
        MendStore();

        var pass = await _spool.MoveAsync(CancellationToken.None);

        Assert.Equal(AttachmentSpoolPassOutcome.StoreNotAnswering, pass.Outcome);
        Assert.StartsWith(SpoolRoot, StoredPath(outcome.Attachment.Id));
    }

    [Fact]
    public async Task A_spooled_file_no_row_points_to_is_left_alone()
    {
        // An upload still being written, or one whose request died before its row was saved.
        var orphan = Path.Combine(SpoolRoot, EntityType, "2201332", $"{Guid.NewGuid()}.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        await File.WriteAllTextAsync(orphan, "no row");
        await _monitor.ProbeAsync(CancellationToken.None);

        var pass = await _spool.MoveAsync(CancellationToken.None);

        Assert.Equal(AttachmentSpoolPassOutcome.Moved, pass.Outcome);
        Assert.Equal(0, pass.Moved);
        Assert.Equal(1, pass.WithoutRecord);
        Assert.True(File.Exists(orphan));
        Assert.Empty(FilesUnder(Store));

        // Counted, but not as an upload waiting to be moved, so it never raises the alert.
        var health = AttachmentStorageHealthCheck.Evaluate(_monitor.Current, DateTimeOffset.UtcNow, _spool.Current);
        Assert.Equal(HealthStatus.Healthy, health.Status);
        Assert.Equal(1, health.Data["spooledWithoutRecord"]);
        Assert.DoesNotContain("waiting", health.Description);
    }

    [Fact]
    public async Task A_second_process_leaves_the_files_to_the_one_already_moving_them()
    {
        BreakStore();
        await _monitor.ProbeAsync(CancellationToken.None);
        var outcome = await UploadAsync(CreateService(_spool), 2201332, Bytes("pod-photo-bytes"));
        MendStore();
        await _monitor.ProbeAsync(CancellationToken.None);

        // The other slot, mid-pass during a deploy.
        using (new FileStream(Path.Combine(SpoolRoot, AttachmentSpool.LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var pass = await _spool.MoveAsync(CancellationToken.None);

            Assert.Equal(AttachmentSpoolPassOutcome.MovingElsewhere, pass.Outcome);
            Assert.StartsWith(SpoolRoot, StoredPath(outcome.Attachment.Id));
        }

        Assert.Equal(1, (await _spool.MoveAsync(CancellationToken.None)).Moved);
    }

    [Fact]
    public async Task A_store_that_takes_test_writes_but_refuses_the_move_is_reported_until_it_works()
    {
        BreakStore();
        await _monitor.ProbeAsync(CancellationToken.None);
        var outcome = await UploadAsync(CreateService(_spool), 2201332, Bytes("pod-photo-bytes"));
        var spooled = StoredPath(outcome.Attachment.Id);

        // The probe writes into attachments and each folder below it. A file named Invoice is not a
        // folder, so the probe passes, but nothing can be created under it.
        MendStore();
        File.WriteAllText(Path.Combine(Store, EntityType), "not a directory");
        await _monitor.ProbeAsync(CancellationToken.None);

        var pass = await _spool.MoveAsync(CancellationToken.None);

        Assert.Equal(AttachmentSpoolPassOutcome.StoreRefused, pass.Outcome);
        Assert.IsAssignableFrom<IOException>(pass.Error);
        Assert.Equal(spooled, StoredPath(outcome.Attachment.Id));
        Assert.True(File.Exists(spooled));
        Assert.Single(_spoolLogger.AtOrAbove(LogLevel.Warning));

        var health = AttachmentStorageHealthCheck.Evaluate(_monitor.Current, DateTimeOffset.UtcNow, _spool.Current);
        Assert.Equal(HealthStatus.Degraded, health.Status);
        Assert.Contains("refused an upload kept on this server", health.Description);
        Assert.Contains("1 upload(s) are waiting", health.Description);

        // Logged once, not every minute.
        await _spool.MoveAsync(CancellationToken.None);
        Assert.Single(_spoolLogger.AtOrAbove(LogLevel.Warning));

        File.Delete(Path.Combine(Store, EntityType));
        Assert.Equal(1, (await _spool.MoveAsync(CancellationToken.None)).Moved);
        Assert.Null(_spool.Current.MoveError);
        Assert.Equal(
            HealthStatus.Healthy,
            AttachmentStorageHealthCheck.Evaluate(_monitor.Current, DateTimeOffset.UtcNow, _spool.Current).Status);
    }

    [Fact]
    public async Task An_outage_still_alerts_and_says_how_many_uploads_wait_on_this_server()
    {
        BreakStore();
        var service = CreateService(_spool);
        await _monitor.ProbeAsync(CancellationToken.None);
        await _monitor.ProbeAsync(CancellationToken.None);
        await UploadAsync(service, 2201332, Bytes("first-photo"));
        await UploadAsync(service, 2201335, Bytes("second-photo"));
        await _spool.MoveAsync(CancellationToken.None);

        var health = AttachmentStorageHealthCheck.Evaluate(_monitor.Current, DateTimeOffset.UtcNow, _spool.Current);

        Assert.Equal(HealthStatus.Unhealthy, health.Status);
        Assert.Contains("kept on this server's disk", health.Description);
        Assert.Contains("2 upload(s) are waiting on this server", health.Description);
        Assert.Equal(2, health.Data["spooledUploads"]);
        Assert.DoesNotContain(_uploadRoot, health.Description);
    }

    [Fact]
    public async Task Without_a_spool_an_upload_the_store_refuses_fails_as_it_always_did()
    {
        BreakStore();

        await Assert.ThrowsAsync<AttachmentStorageUnavailableException>(
            () => UploadAsync(CreateService(spool: null), 2201332, Bytes("pod-photo-bytes")));

        Assert.False(Directory.Exists(SpoolRoot));
    }

    /// <summary>A request body that can be read once, front to back.</summary>
    private sealed class ForwardOnlyStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
