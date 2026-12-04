using Microsoft.Extensions.Options;
using ShopInventory.Configuration;

namespace ShopInventory.Features.CustomerDocuments.Delivery;

/// <summary>
/// Reads the documents session once a minute on every node that has the gateway, and hands each
/// reading to <see cref="ICustomerDocumentAlerts.ObserveSessionAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// The SessionDown alert used to come only from the delivery job, and only once it had a session to
/// send from. With no session saved and none ready it raised nothing unless a document was waiting,
/// and with <c>CustomerDocuments:Enabled</c> off it never ran at all. A logged-out number with
/// automatic sending off and nothing queued — production from 2026-11-21 — could therefore go
/// unannounced. This runs whatever the delivery settings say and whether or not anything is queued.
/// </para>
/// <para>
/// A hosted service on each node rather than a clustered Quartz job, because a clustered job can land
/// on .58, which has no gateway settings and could only skip the pass. A node with
/// <c>OpenWA:Enabled</c> off stops here at start-up. Two nodes watching the same gateway email once
/// between them: the escalation record is swapped, not overwritten.
/// </para>
/// </remarks>
public sealed class WhatsAppSessionWatchService(
    WhatsAppSessionWatch watch,
    IServiceScopeFactory scopeFactory,
    IOptions<OpenWASettings> openWaOptions,
    TimeProvider timeProvider,
    ILogger<WhatsAppSessionWatchService> logger) : BackgroundService
{
    /// <summary>How often the session is read and the alerts are brought up to date.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Left after start-up before the first reading: the gateway on the same host may still be starting
    /// its sessions after a reboot, and the first email waits two hours anyway.
    /// </summary>
    public static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!openWaOptions.Value.Enabled)
        {
            return;
        }

        try
        {
            await Task.Delay(StartDelay, timeProvider, stoppingToken);

            using var timer = new PeriodicTimer(Interval, timeProvider);
            do
            {
                await WatchOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One reading, acted on.</summary>
    internal async Task WatchOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await watch.GetAsync(cancellationToken);

            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider
                .GetRequiredService<ICustomerDocumentAlerts>()
                .ObserveSessionAsync(snapshot, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not check the WhatsApp documents session");
        }
    }
}
