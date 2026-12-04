using Microsoft.Extensions.Diagnostics.HealthChecks;
using ShopInventory.Features.CustomerDocuments.Delivery;

namespace ShopInventory.Health;

/// <summary>
/// Reports whether the WhatsApp session that sends customer documents and the daily sales report is
/// ready, from <see cref="WhatsAppSessionWatch"/>.
/// </summary>
/// <remarks>
/// <para>
/// From 2026-11-21 to 2026-12-03 that session was logged out after its host rebooted, and this
/// endpoint said Healthy the whole time: the gateway answered, and nothing asked about the session.
/// Twelve days of morning sales reports were never sent.
/// </para>
/// <para>
/// Registered under <c>dependencies</c> only, like the SAP and attachment-storage checks. That puts it
/// on the Web dashboard and in the system health alert job. A logged-out number stops WhatsApp and
/// nothing else, so it must not take the API out of rotation or block a deployment, which is what
/// <c>ready</c> and <c>deploy-ready</c> would do. For the same reason the worst it reports is
/// <c>Degraded</c>.
/// </para>
/// <para>
/// A node with <c>OpenWA:Enabled</c> off is Healthy: .58 is set up that way on purpose, and only .9
/// talks to the gateway. The reading is reused for a minute, so polling this endpoint does not ask the
/// gateway every time. The data never carries the session's phone number, the gateway key or the
/// webhook secret: the endpoint is anonymous.
/// </para>
/// </remarks>
public sealed class WhatsAppSessionHealthCheck(
    WhatsAppSessionWatch watch,
    TimeProvider timeProvider) : IHealthCheck
{
    /// <summary>How long a reading may take before the check answers without it.</summary>
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(10);

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(AnswerWithin);

        DocumentsSessionSnapshot snapshot;
        try
        {
            snapshot = await watch.GetAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The reading carries on and is kept for the next caller; only this answer goes without it.
            return HealthCheckResult.Degraded(
                $"The WhatsApp gateway (OpenWA) has not answered within {AnswerWithin.TotalSeconds:N0} s, so whether "
                + "the documents session is ready is not known. " + DocumentsSessionWording.Consequence,
                data: new Dictionary<string, object> { ["reachable"] = false });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Left to the framework this would read Unhealthy, which this check never reports.
            return HealthCheckResult.Degraded(
                "The WhatsApp documents session could not be checked: " + ex.GetBaseException().Message,
                ex);
        }

        return Evaluate(snapshot, timeProvider.GetUtcNow().UtcDateTime);
    }

    public static HealthCheckResult Evaluate(DocumentsSessionSnapshot snapshot, DateTime nowUtc)
    {
        var data = new Dictionary<string, object>
        {
            ["condition"] = snapshot.Condition.ToString(),
            ["checkedAtUtc"] = snapshot.CheckedAtUtc
        };

        if (snapshot.SessionId is { } sessionId)
        {
            data["sessionId"] = sessionId;
        }
        if (!string.IsNullOrWhiteSpace(snapshot.SessionName))
        {
            data["sessionName"] = snapshot.SessionName;
        }
        if (snapshot.Status is { } status)
        {
            data["sessionStatus"] = status;
            data["chosenAutomatically"] = snapshot.ChosenAutomatically;
        }
        if (snapshot.StatusSinceUtc is { } statusSince)
        {
            data["statusSinceUtc"] = statusSince;
            data["minutesInStatus"] = Math.Max(0, Math.Round((nowUtc - statusSince).TotalMinutes));
        }
        if (snapshot.DownSinceUtc is { } downSince)
        {
            data["downSinceUtc"] = downSince;
            data["minutesDown"] = Math.Max(0, Math.Round((nowUtc - downSince).TotalMinutes));
        }
        if (!string.IsNullOrWhiteSpace(snapshot.Error))
        {
            data["error"] = snapshot.Error;
        }

        switch (snapshot.Condition)
        {
            case DocumentsSessionCondition.GatewayOff:
                return HealthCheckResult.Healthy(
                    "WhatsApp (OpenWA) is switched off on this node, so nothing is expected of it here. "
                    + "Customer documents and the daily sales report go from the node that has it.",
                    data);

            case DocumentsSessionCondition.GatewayMisconfigured:
                return HealthCheckResult.Degraded(
                    "OpenWA is switched on for this node, but its address or API key is not set, so this node "
                    + "cannot ask the gateway anything or send on WhatsApp.",
                    data: data);

            case DocumentsSessionCondition.SendingStopped:
                return HealthCheckResult.Healthy(
                    "An administrator stopped all sending of customer documents on WhatsApp Deliveries, so no "
                    + "WhatsApp session is meant to be sending.",
                    data);

            case DocumentsSessionCondition.Unknown:
                return HealthCheckResult.Degraded(
                    "Which WhatsApp session sends customer documents could not be read from the database"
                    + (string.IsNullOrWhiteSpace(snapshot.Error) ? "." : $": {snapshot.Error}"),
                    data: data);

            case DocumentsSessionCondition.Ready:
                var readyFor = snapshot.StatusSinceUtc is { } readySince
                    ? $" It has been ready for {DocumentsSessionWording.Duration(nowUtc - readySince)}."
                    : string.Empty;
                return HealthCheckResult.Healthy(
                    $"WhatsApp session '{snapshot.DisplayName}' is ready to send customer documents"
                    + (snapshot.ChosenAutomatically ? " (chosen automatically)." : ".")
                    + readyFor,
                    data);

            default:
                var downFor = snapshot.DownSinceUtc is { } since
                    ? $" Documents have not been sendable for {DocumentsSessionWording.Duration(nowUtc - since)}, "
                      + $"since {since:yyyy-MM-dd HH:mm} UTC."
                    : string.Empty;
                return HealthCheckResult.Degraded(
                    DocumentsSessionWording.Problem(snapshot) + "." + downFor + " "
                    + DocumentsSessionWording.Consequence + " " + DocumentsSessionWording.Fix(snapshot),
                    data: data);
        }
    }
}
