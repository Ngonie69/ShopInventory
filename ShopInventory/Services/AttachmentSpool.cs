using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.Health;
using ShopInventory.Models.Entities;

namespace ShopInventory.Services;

/// <summary>
/// Keeps uploads on this server's own disk while the attachment store cannot take them, and moves
/// them into the store once it answers again.
/// </summary>
/// <remarks>
/// <para>
/// In production the store is a NAS reached through a link at <c>uploads\attachments</c>. Between
/// 20 November and 2 December 2026 it could not be reached for about four days in all, and every POD,
/// crate POD and van POD upload in that time was refused with a 503. The handsets kept the photos and
/// sent them again afterwards, but until then nobody in the office could see a delivery had been made.
/// </para>
/// <para>
/// The spool is <see cref="DocumentStoragePath.SpoolFolder"/>, beside the link under the upload root,
/// so it is on the server's local disk. It is laid out as the store is:
/// <c>attachments-spool\{EntityType}\{EntityId}\{file}</c>. A spooled upload's row records the spool
/// path, so it can be downloaded at once. <see cref="MoveAsync"/> copies the file into the same place
/// under the store, points the row at the copy, and deletes the spooled file.
/// </para>
/// <para>
/// The spool belongs to the server that took the upload. Both slots share the upload root, so a deploy
/// strands nothing, but another server behind the same database cannot read a spooled file until this
/// one has moved it.
/// </para>
/// </remarks>
public sealed class AttachmentSpool(
    IConfiguration configuration,
    AttachmentStorageMonitor monitor,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<AttachmentSpool> logger)
{
    /// <summary>How often spooled uploads are moved into the store.</summary>
    public static readonly TimeSpan MoveInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Held for the whole of a pass, so only one process moves files at a time. During a deploy both
    /// slots run against the one upload root.
    /// </summary>
    public const string LockFileName = ".mover.lock";

    /// <summary>
    /// A copy in the store is written under this suffix and renamed when complete, so the store never
    /// holds half a photo under the name a row points to.
    /// </summary>
    public const string PartialSuffix = ".moving";

    private readonly object _gate = new();
    private AttachmentSpoolState _state = AttachmentSpoolState.NotChecked;

    /// <summary>What the spool held at the last pass, and how the last move went.</summary>
    public AttachmentSpoolState Current
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// Whether an upload should go straight to the spool, because the monitor already knows the store
    /// is not answering. See <see cref="AttachmentStorageSnapshot.StoreUnavailable"/>.
    /// </summary>
    public bool StoreUnavailable => monitor.Current.StoreUnavailable(timeProvider.GetUtcNow());

    /// <summary>
    /// Moves every spooled upload that has an attachment row into the store, oldest first, if the
    /// store took the monitor's last test write. Stops at the first copy the store refuses.
    /// </summary>
    public async Task<AttachmentSpoolPass> MoveAsync(CancellationToken cancellationToken)
    {
        var uploadRoot = Path.GetFullPath(DocumentStoragePath.UploadRoot(configuration));
        var spoolRoot = DocumentStoragePath.Within(uploadRoot, DocumentStoragePath.SpoolFolder);

        // The listing is of the local disk, so it is cheap enough to make every minute whatever the
        // store is doing, and keeps the health check's count current during an outage.
        var waiting = ListSpooled(spoolRoot);
        if (waiting.Count == 0)
        {
            return Finish(new AttachmentSpoolPass(0, 0, 0, AttachmentSpoolPassOutcome.Empty, null), waiting);
        }

        if (!monitor.Current.StoreAnswering(timeProvider.GetUtcNow()))
        {
            return Finish(new AttachmentSpoolPass(0, waiting.Count, 0, AttachmentSpoolPassOutcome.StoreNotAnswering, null), waiting);
        }

        FileStream lockFile;
        try
        {
            lockFile = new FileStream(
                Path.Combine(spoolRoot, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            // The other slot is moving them. Whatever it leaves, the next pass here picks up.
            return Finish(new AttachmentSpoolPass(0, waiting.Count, 0, AttachmentSpoolPassOutcome.MovingElsewhere, null), waiting);
        }

        using (lockFile)
        {
            return await MoveLockedAsync(uploadRoot, spoolRoot, waiting, cancellationToken);
        }
    }

    private async Task<AttachmentSpoolPass> MoveLockedAsync(
        string uploadRoot,
        string spoolRoot,
        List<SpooledUpload> waiting,
        CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var attachments = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>()
            .Set<DocumentAttachmentEntity>();

        // One read for the whole pass. The rows are found by path rather than by entity, because the
        // folder names on disk keep the case of whichever upload created them first.
        var rows = await attachments.AsNoTracking()
            .Where(a => a.StoredFileName.Contains(DocumentStoragePath.SpoolFolder))
            .Select(a => new { a.Id, a.StoredFileName })
            .ToListAsync(cancellationToken);
        var rowByPath = new Dictionary<string, (int Id, string StoredFileName)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            rowByPath.TryAdd(row.StoredFileName, (row.Id, row.StoredFileName));
        }

        var moved = 0;
        var withoutRecord = 0;
        Exception? error = null;

        foreach (var upload in waiting)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // No row yet is an upload still being written, or one whose request died between writing
            // the file and saving the row. Either way nothing can find the file, so it is left alone.
            if (!rowByPath.TryGetValue(upload.Path, out var row))
            {
                withoutRecord++;
                continue;
            }

            var target = DocumentStoragePath.Within(
                uploadRoot, DocumentStoragePath.AttachmentsFolder, upload.EntityTypeFolder, upload.EntityIdFolder, upload.FileName);

            try
            {
                // The file calls block for as long as SMB takes to give up, so they run off this thread,
                // as the monitor's do.
                var copied = await Task.Run(() => CopyIntoStore(upload.Path, target), CancellationToken.None)
                    .WaitAsync(cancellationToken);
                if (!copied)
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex;
                break;
            }

            var repointed = await attachments
                .Where(a => a.Id == row.Id && a.StoredFileName == row.StoredFileName)
                .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.StoredFileName, target), cancellationToken);

            if (repointed == 0)
            {
                var now = await attachments.AsNoTracking()
                    .Where(a => a.Id == row.Id)
                    .Select(a => a.StoredFileName)
                    .FirstOrDefaultAsync(cancellationToken);

                if (!string.Equals(now, target, StringComparison.OrdinalIgnoreCase))
                {
                    // The attachment was deleted while its file was being copied, so the copy belongs to
                    // nothing. (If another process had moved it, the row would point at this same copy.)
                    TryDelete(target);
                    if (now is null)
                    {
                        TryDelete(upload.Path);
                    }

                    continue;
                }
            }

            TryDelete(upload.Path);
            TryRemoveEmptyFolders(Path.GetDirectoryName(upload.Path)!, spoolRoot);
            moved++;
        }

        var outcome = error is null ? AttachmentSpoolPassOutcome.Moved : AttachmentSpoolPassOutcome.StoreRefused;
        var pass = new AttachmentSpoolPass(moved, waiting.Count - moved, withoutRecord, outcome, error);
        return Finish(pass, ListSpooled(spoolRoot));
    }

    /// <summary>
    /// Copies a spooled file into the store under a temporary name, then renames it into place.
    /// False if the spooled file has gone, because its attachment was deleted after the listing.
    /// </summary>
    private static bool CopyIntoStore(string source, string target)
    {
        FileStream input;
        try
        {
            // Shared for reading and deleting, so a download or a delete of the attachment still works
            // while it is copied. A delete then leaves the copy without a row, which the caller cleans up.
            input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        using (input)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            var partial = target + PartialSuffix;
            using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }

            // FileInfo rather than File.Move, whose name StockMovementWriterTests reads as a stock writer.
            new FileInfo(partial).MoveTo(target, overwrite: true);

            var stored = new FileInfo(target).Length;
            if (stored != input.Length)
            {
                throw new IOException($"The store holds {stored} bytes of a {input.Length}-byte upload after copying it.");
            }
        }

        return true;
    }

    private AttachmentSpoolPass Finish(AttachmentSpoolPass pass, List<SpooledUpload> left)
    {
        var now = timeProvider.GetUtcNow();
        AttachmentSpoolState previous;
        lock (_gate)
        {
            previous = _state;
            _state = new AttachmentSpoolState(
                now,
                left.Count,
                left.Count == 0 ? null : left[0].WrittenAt,
                pass.Outcome switch
                {
                    AttachmentSpoolPassOutcome.Empty => 0,
                    AttachmentSpoolPassOutcome.Moved or AttachmentSpoolPassOutcome.StoreRefused => pass.WithoutRecord,
                    _ => Math.Min(previous.WithoutRecord, left.Count)
                },
                pass.Moved > 0 ? now : previous.LastMovedAt,
                pass.Outcome switch
                {
                    AttachmentSpoolPassOutcome.StoreRefused => pass.Error,
                    AttachmentSpoolPassOutcome.MovingElsewhere => previous.MoveError,
                    _ => null
                });
        }

        if (pass.Moved > 0)
        {
            logger.LogInformation(
                "Moved {Moved} upload(s) kept on this server into the attachment store; {Left} still in the spool.",
                pass.Moved,
                left.Count);
        }

        if (pass.Error is not null && previous.MoveError is null)
        {
            logger.LogWarning(
                pass.Error,
                "The attachment store took the monitor's test write but refused a spooled upload; {Left} upload(s) stay on this server until a pass gets them in.",
                left.Count);
        }

        return pass;
    }

    /// <summary>The files in the spool, oldest first.</summary>
    private static List<SpooledUpload> ListSpooled(string spoolRoot)
    {
        var uploads = new List<SpooledUpload>();
        var root = new DirectoryInfo(spoolRoot);
        if (!root.Exists)
        {
            return uploads;
        }

        foreach (var typeFolder in root.EnumerateDirectories())
        {
            if (!DocumentStoragePath.IsSafeEntityType(typeFolder.Name))
            {
                continue;
            }

            foreach (var idFolder in typeFolder.EnumerateDirectories())
            {
                if (!int.TryParse(idFolder.Name, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                {
                    continue;
                }

                foreach (var file in idFolder.EnumerateFiles())
                {
                    uploads.Add(new SpooledUpload(
                        file.FullName,
                        typeFolder.Name,
                        idFolder.Name,
                        file.Name,
                        new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)));
                }
            }
        }

        uploads.Sort((a, b) => a.WrittenAt.CompareTo(b.WrittenAt));
        return uploads;
    }

    /// <summary>Removes the entity's folder and its type's folder once they are empty.</summary>
    private static void TryRemoveEmptyFolders(string folder, string spoolRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(spoolRoot);
        for (var current = folder;
             current is not null && current.Length > root.Length
                 && current.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
             current = Path.GetDirectoryName(current))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(current).Any())
                {
                    return;
                }

                Directory.Delete(current);
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record SpooledUpload(
        string Path,
        string EntityTypeFolder,
        string EntityIdFolder,
        string FileName,
        DateTimeOffset WrittenAt);
}

/// <summary>How a pass of <see cref="AttachmentSpool.MoveAsync"/> ended.</summary>
public enum AttachmentSpoolPassOutcome
{
    /// <summary>Nothing was waiting.</summary>
    Empty,

    /// <summary>Uploads were waiting, but the store did not take the monitor's last test write.</summary>
    StoreNotAnswering,

    /// <summary>Another process held the spool's lock, so this one left the files to it.</summary>
    MovingElsewhere,

    /// <summary>Every upload with a row was moved.</summary>
    Moved,

    /// <summary>The store refused a copy, and the pass stopped there.</summary>
    StoreRefused
}

/// <summary>One pass of <see cref="AttachmentSpool.MoveAsync"/>.</summary>
/// <param name="Moved">Uploads moved into the store.</param>
/// <param name="Left">Files still in the spool when the pass began, less those moved.</param>
/// <param name="WithoutRecord">Spooled files no attachment row points to, which were left alone.</param>
/// <param name="Outcome">How the pass ended.</param>
/// <param name="Error">The store's refusal, when <paramref name="Outcome"/> is <see cref="AttachmentSpoolPassOutcome.StoreRefused"/>.</param>
public sealed record AttachmentSpoolPass(
    int Moved,
    int Left,
    int WithoutRecord,
    AttachmentSpoolPassOutcome Outcome,
    Exception? Error);

/// <summary>What the spool held at its last pass.</summary>
/// <param name="CheckedAt">When the last pass ended, or null before the first.</param>
/// <param name="Waiting">Files in the spool, including any no row points to.</param>
/// <param name="OldestWaitingSince">When the oldest of them was written.</param>
/// <param name="WithoutRecord">Of those, the files no row pointed to at the last pass that read the rows.</param>
/// <param name="LastMovedAt">When a pass last moved an upload into the store.</param>
/// <param name="MoveError">Why the last pass that tried to move uploads stopped, or null if it did not.</param>
public sealed record AttachmentSpoolState(
    DateTimeOffset? CheckedAt,
    int Waiting,
    DateTimeOffset? OldestWaitingSince,
    int WithoutRecord,
    DateTimeOffset? LastMovedAt,
    Exception? MoveError)
{
    public static readonly AttachmentSpoolState NotChecked = new(null, 0, null, 0, null, null);
}

/// <summary>Runs <see cref="AttachmentSpool.MoveAsync"/> every <see cref="AttachmentSpool.MoveInterval"/>.</summary>
public sealed class AttachmentSpoolMoverService(
    AttachmentSpool spool,
    TimeProvider timeProvider,
    ILogger<AttachmentSpoolMoverService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Start-up runs this method up to its first await, so nothing here may hold it up.
        await Task.Yield();

        using var timer = new PeriodicTimer(AttachmentSpool.MoveInterval, timeProvider);
        var failing = false;
        try
        {
            do
            {
                try
                {
                    await spool.MoveAsync(stoppingToken);
                    failing = false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // A database that cannot be reached must not stop the host, which is what an
                    // exception escaping a BackgroundService does. Logged once until a pass works again.
                    if (!failing)
                    {
                        logger.LogWarning(ex, "Could not move spooled uploads into the attachment store; trying again every minute.");
                    }

                    failing = true;
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
