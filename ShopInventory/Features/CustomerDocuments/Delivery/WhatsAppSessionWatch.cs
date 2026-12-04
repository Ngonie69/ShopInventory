using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Services;

namespace ShopInventory.Features.CustomerDocuments.Delivery;

/// <summary>What the documents session's last reading found.</summary>
public enum DocumentsSessionCondition
{
    /// <summary><c>OpenWA:Enabled</c> is off on this node, so it has no gateway to ask. .58 is set up this way.</summary>
    GatewayOff = 0,

    /// <summary><c>OpenWA:Enabled</c> is on, but the address or the key is empty or an unfilled placeholder.</summary>
    GatewayMisconfigured = 1,

    /// <summary>An administrator stopped all sending on WhatsApp Deliveries, so no session is meant to send.</summary>
    SendingStopped = 2,

    /// <summary>The session settings could not be read from the database.</summary>
    Unknown = 3,

    /// <summary>The session that sends documents is <c>ready</c>.</summary>
    Ready = 4,

    /// <summary>The saved session is not <c>ready</c> (<c>qr_ready</c>, <c>disconnected</c>, <c>failed</c>…) or the gateway no longer has it.</summary>
    NotReady = 5,

    /// <summary>The gateway did not answer.</summary>
    Unreachable = 6,

    /// <summary>No session is saved and the gateway has none that is ready to be chosen.</summary>
    NoneReady = 7,

    /// <summary>No session is saved and several are ready, none carrying the documents name.</summary>
    SeveralReady = 8
}

/// <summary>
/// One reading of the session customer documents and the daily sales report are sent from.
/// </summary>
/// <param name="Condition">What the reading found.</param>
/// <param name="CheckedAtUtc">When the gateway was asked.</param>
/// <param name="SessionId">The session read, when there is one to name.</param>
/// <param name="SessionName">Its name on the gateway, when the gateway gave one.</param>
/// <param name="ChosenAutomatically">True when no session is saved and this is the one the delivery job would choose.</param>
/// <param name="Error">Why the gateway or the database could not be read.</param>
/// <param name="Status">
/// The status as the gateway gives it, or what stands in for one: <c>unreachable</c>, <c>missing</c>
/// (the saved session is not on the gateway), <c>none</c> or <c>several ready</c>.
/// </param>
/// <param name="StatusSinceUtc">When this status was first seen, across restarts and nodes.</param>
/// <param name="DownSinceUtc">When documents last stopped being sendable, while they still cannot be sent.</param>
/// <remarks>Never carries the session's phone number, the gateway key or the webhook secret.</remarks>
public sealed record DocumentsSessionSnapshot(
    DocumentsSessionCondition Condition,
    DateTime CheckedAtUtc,
    string? SessionId = null,
    string? SessionName = null,
    string? Status = null,
    bool ChosenAutomatically = false,
    DateTime? StatusSinceUtc = null,
    DateTime? DownSinceUtc = null,
    string? Error = null)
{
    /// <summary>Documents cannot be sent because of the session or the gateway.</summary>
    public bool IsDown => Condition is DocumentsSessionCondition.NotReady
        or DocumentsSessionCondition.Unreachable
        or DocumentsSessionCondition.NoneReady
        or DocumentsSessionCondition.SeveralReady;

    /// <summary>The session by name when it has one, otherwise by id.</summary>
    public string? DisplayName => string.IsNullOrWhiteSpace(SessionName) ? SessionId : SessionName;
}

/// <summary>
/// Reads the documents session's status from the gateway, at most once a minute, and keeps since
/// when it has been in that status in <c>SystemConfigs</c>.
/// </summary>
/// <remarks>
/// <para>
/// On 2026-11-21 the gateway's host rebooted and the session that sends customer invoices and the
/// morning sales report came back logged out. It sat at <c>qr_ready</c> for twelve days. The gateway
/// itself was running the whole time, <c>/api/health</c> said Healthy, and the only sign was an in-app
/// alert to the Admin role every six hours, raised by the delivery job. This is what lets
/// <c>/api/health</c> and the administrators' email see it instead.
/// </para>
/// <para>
/// The session read is the one in <c>CustomerDocuments.WhatsAppSessionId</c>, or, with none saved,
/// the one the delivery job would choose (<see cref="CustomerDocumentSession.Pick"/>). Nothing is
/// saved here: choosing and saving a session stays the delivery job's.
/// </para>
/// <para>
/// One reading serves everyone for <see cref="CacheFor"/>, and callers arriving while a reading is
/// under way share it. A caller that gives up waiting does not cut the reading short, so the next
/// caller gets it. The since-times are in the database rather than in memory so that a restart in
/// the middle of an outage does not make it look new.
/// </para>
/// </remarks>
public sealed class WhatsAppSessionWatch(
    IServiceScopeFactory scopeFactory,
    IOptions<OpenWASettings> openWaOptions,
    IOptions<CustomerDocumentDeliverySettings> documentOptions,
    TimeProvider timeProvider,
    ILogger<WhatsAppSessionWatch> logger)
{
    /// <summary>How long one reading is reused before the gateway is asked again.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    private const string ReadyStatus = "ready";
    private const int ErrorMaxLength = 300;

    private readonly object _gate = new();
    private DocumentsSessionSnapshot? _last;
    private Task<DocumentsSessionSnapshot>? _inFlight;

    /// <summary>The last reading, however old, or null before the first.</summary>
    public DocumentsSessionSnapshot? Last
    {
        get
        {
            lock (_gate)
            {
                return _last;
            }
        }
    }

    /// <summary>A reading no older than <see cref="CacheFor"/>. Never throws for the gateway's sake.</summary>
    public Task<DocumentsSessionSnapshot> GetAsync(CancellationToken cancellationToken)
    {
        Task<DocumentsSessionSnapshot> reading;
        lock (_gate)
        {
            if (_last is { } last && timeProvider.GetUtcNow().UtcDateTime - last.CheckedAtUtc < CacheFor)
            {
                return Task.FromResult(last);
            }

            // Off the caller's thread, so the reading never runs inside this lock.
            reading = _inFlight ??= Task.Run(ReadAndKeepAsync, CancellationToken.None);
        }

        return reading.WaitAsync(cancellationToken);
    }

    private async Task<DocumentsSessionSnapshot> ReadAndKeepAsync()
    {
        try
        {
            // Bounded by the gateway client's own timeout, not by any one caller.
            var snapshot = await ReadAsync(CancellationToken.None);
            lock (_gate)
            {
                _last = snapshot;
            }

            return snapshot;
        }
        finally
        {
            lock (_gate)
            {
                _inFlight = null;
            }
        }
    }

    /// <summary>Asks the gateway now, whatever the cache holds, and records what it said.</summary>
    internal async Task<DocumentsSessionSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var openWa = openWaOptions.Value;

        if (!openWa.Enabled)
        {
            return new DocumentsSessionSnapshot(DocumentsSessionCondition.GatewayOff, now);
        }

        if (!WhatsAppGateway.IsConfigured(openWa))
        {
            return new DocumentsSessionSnapshot(DocumentsSessionCondition.GatewayMisconfigured, now);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var client = scope.ServiceProvider.GetRequiredService<IOpenWAClient>();

        CustomerDocumentRuntimeSettings runtime;
        try
        {
            runtime = await CustomerDocumentDeliveryKeys.ReadAsync(context, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read which WhatsApp session sends customer documents");
            return new DocumentsSessionSnapshot(DocumentsSessionCondition.Unknown, now, Error: Shorten(ex));
        }

        if (runtime.SendingStopped)
        {
            return new DocumentsSessionSnapshot(DocumentsSessionCondition.SendingStopped, now);
        }

        SessionObservation observation;
        try
        {
            var sessions = await client.GetSessionsAsync(cancellationToken);
            observation = Observe(sessions, runtime.WhatsAppSessionId, documentOptions.Value.PreferredSessionName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            observation = new SessionObservation(
                DocumentsSessionCondition.Unreachable,
                runtime.WhatsAppSessionId,
                null,
                "unreachable",
                runtime.WhatsAppSessionId is null,
                Shorten(ex));
        }

        var record = await RecordAsync(context, observation, now, cancellationToken);

        return new DocumentsSessionSnapshot(
            observation.Condition,
            now,
            observation.SessionId,
            observation.SessionName,
            observation.Status,
            observation.ChosenAutomatically,
            record.StatusSinceUtc,
            record.DownSinceUtc,
            observation.Error);
    }

    /// <summary>
    /// Which session sends documents and how it stands, from what the gateway lists. Free of the
    /// database and the gateway so every case is a plain test.
    /// </summary>
    internal static SessionObservation Observe(
        IReadOnlyCollection<WhatsAppSessionDto> sessions,
        string? savedSessionId,
        string? preferredName)
    {
        if (!string.IsNullOrWhiteSpace(savedSessionId))
        {
            var saved = sessions.FirstOrDefault(session =>
                string.Equals(session.Id, savedSessionId, StringComparison.OrdinalIgnoreCase));

            if (saved is null)
            {
                return new SessionObservation(DocumentsSessionCondition.NotReady, savedSessionId, null, "missing", false);
            }

            return new SessionObservation(
                IsReady(saved) ? DocumentsSessionCondition.Ready : DocumentsSessionCondition.NotReady,
                saved.Id,
                saved.Name,
                StatusOf(saved),
                false);
        }

        var (pick, kind) = CustomerDocumentSession.Pick(sessions, preferredName);
        if (pick is not null)
        {
            return new SessionObservation(DocumentsSessionCondition.Ready, pick.Id, pick.Name, StatusOf(pick), true);
        }

        if (kind == SendingSessionKind.SeveralReady)
        {
            return new SessionObservation(DocumentsSessionCondition.SeveralReady, null, null, "several ready", true);
        }

        // None is ready. Name the one that would have been chosen when it can be told: the one with the
        // documents name, or the only one there is. That is the one a person has to re-pair.
        var named = sessions
            .Where(session => !string.IsNullOrWhiteSpace(session.Id))
            .Where(session => !string.IsNullOrWhiteSpace(preferredName)
                && string.Equals(session.Name?.Trim(), preferredName.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        var likely = named.Count == 1
            ? named[0]
            : sessions.Count(session => !string.IsNullOrWhiteSpace(session.Id)) == 1
                ? sessions.First(session => !string.IsNullOrWhiteSpace(session.Id))
                : null;

        return likely is null
            ? new SessionObservation(DocumentsSessionCondition.NoneReady, null, null, "none", true)
            : new SessionObservation(DocumentsSessionCondition.NoneReady, likely.Id, likely.Name, StatusOf(likely), true);
    }

    /// <summary>
    /// Moves the stored since-times on for this observation, and saves them only when they change, so
    /// a steady session costs one small read a minute and no write.
    /// </summary>
    private async Task<SessionWatchRecord> RecordAsync(
        ApplicationDbContext context,
        SessionObservation observation,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var down = new DocumentsSessionSnapshot(observation.Condition, now).IsDown;
        SessionWatchRecord? previous = null;

        try
        {
            var stored = await context.SystemConfigs
                .AsNoTracking()
                .Where(config => config.Key == CustomerDocumentDeliveryKeys.SessionWatch)
                .Select(config => config.Value)
                .FirstOrDefaultAsync(cancellationToken);
            previous = SessionWatchRecord.Parse(stored);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read since when the WhatsApp documents session has been in its status");
        }

        var next = SessionWatchRecord.Advance(previous, observation.SessionId, observation.Status ?? string.Empty, down, now);
        if (next == previous)
        {
            return next;
        }

        if (previous is null || !string.Equals(previous.Status, next.Status, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(previous.SessionId, next.SessionId, StringComparison.OrdinalIgnoreCase))
        {
            if (down)
            {
                logger.LogWarning(
                    "WhatsApp documents session {SessionId} is now {Status}; customer documents and the daily sales report cannot be sent. Down since {DownSinceUtc:O}",
                    next.SessionId ?? "(none)", next.Status, next.DownSinceUtc);
            }
            else if (previous?.DownSinceUtc is { } downSince)
            {
                logger.LogInformation(
                    "WhatsApp documents session {SessionId} is ready again after {Minutes:N0} minute(s)",
                    next.SessionId, (now - downSince).TotalMinutes);
            }
        }

        try
        {
            await CustomerDocumentDeliveryKeys.StageAsync(
                context,
                CustomerDocumentDeliveryKeys.SessionWatch,
                "json",
                JsonSerializer.Serialize(next),
                "The WhatsApp documents session's last status, since when, and since when documents could not be sent.",
                isEditable: false,
                cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // Another node or slot recorded the same change at the same moment. Its times stand.
            logger.LogDebug(ex, "The WhatsApp documents session status was recorded by someone else at the same time");
            context.ChangeTracker.Clear();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not record the WhatsApp documents session status");
        }

        return next;
    }

    private static bool IsReady(WhatsAppSessionDto session) =>
        string.Equals(session.Status?.Trim(), ReadyStatus, StringComparison.OrdinalIgnoreCase);

    private static string StatusOf(WhatsAppSessionDto session) =>
        string.IsNullOrWhiteSpace(session.Status) ? "unknown" : session.Status.Trim();

    private static string Shorten(Exception ex)
    {
        var message = ex.GetBaseException().Message.ReplaceLineEndings(" ").Trim();
        return message.Length <= ErrorMaxLength ? message : message[..(ErrorMaxLength - 1)] + "…";
    }
}

/// <summary>What one look at the gateway's sessions found, before any since-time is attached.</summary>
internal sealed record SessionObservation(
    DocumentsSessionCondition Condition,
    string? SessionId,
    string? SessionName,
    string? Status,
    bool ChosenAutomatically,
    string? Error = null);

/// <summary>
/// The documents session's last status, since when, and since when documents could not be sent, as
/// kept in <c>CustomerDocuments.SessionWatch</c>.
/// </summary>
internal sealed record SessionWatchRecord(
    string? SessionId,
    string Status,
    DateTime StatusSinceUtc,
    DateTime? DownSinceUtc)
{
    public static SessionWatchRecord? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SessionWatchRecord>(value);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The record after one more observation. A new status, or a different session, starts the status
    /// clock again; the outage clock runs from the first observation that could not send until the
    /// first that can, whatever the status does in between — <c>qr_ready</c> turning to
    /// <c>unreachable</c> while the gateway restarts is the same outage.
    /// </summary>
    public static SessionWatchRecord Advance(
        SessionWatchRecord? previous,
        string? sessionId,
        string status,
        bool down,
        DateTime nowUtc)
    {
        var sameStatus = previous is not null
            && string.Equals(previous.Status, status, StringComparison.OrdinalIgnoreCase)
            && string.Equals(previous.SessionId, sessionId, StringComparison.OrdinalIgnoreCase);

        return new SessionWatchRecord(
            sessionId,
            status,
            sameStatus ? previous!.StatusSinceUtc : nowUtc,
            down ? previous?.DownSinceUtc ?? nowUtc : null);
    }
}
