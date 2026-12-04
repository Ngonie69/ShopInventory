using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.CustomerDocuments.Delivery;

/// <summary>
/// Administrator alerts for customer documents, with a cooldown per condition kept in
/// <c>SystemConfigs</c> so it holds across passes and nodes.
/// </summary>
/// <remarks>
/// <para>
/// Addressed to the Admin role rather than broadcast: <c>CreateSystemAlertAsync</c> would put a
/// gateway fault on every cashier's and manager's bell. And never one per document — invoices are
/// raised all day, and a per-invoice alert is how the bell's recent list gets flooded until it shows
/// nothing else.
/// </para>
/// <para>
/// Works in a scope of its own, so saving the cooldown can never also save half-finished changes
/// the delivery pass is holding on its own context.
/// </para>
/// <para>
/// A session that stays down is also emailed (<see cref="ObserveSessionAsync"/>). The in-app alert
/// alone was raised every six hours for the twelve days from 2026-11-21 that the documents session
/// sat logged out, and nobody acted on it.
/// </para>
/// </remarks>
public sealed class CustomerDocumentAlerts(
    IServiceScopeFactory scopeFactory,
    IOptions<CustomerDocumentDeliverySettings> options,
    IOptions<SystemHealthAlertSettings> healthAlertOptions,
    TimeProvider timeProvider,
    ILogger<CustomerDocumentAlerts> logger) : ICustomerDocumentAlerts
{
    public const string ActionUrl = "/whatsapp-deliveries";

    /// <summary>The page a logged-out session is re-paired on.</summary>
    public const string InboxUrl = "/whatsapp-inbox";

    /// <summary>The email queue category, so these can be told apart in <c>EmailQueueItems</c>.</summary>
    public const string EmailCategory = "WhatsAppSession";

    /// <summary>The title of the in-app SessionDown alert.</summary>
    public const string SessionDownTitle = "WhatsApp documents are not being sent";

    public async Task ObserveSessionAsync(DocumentsSessionSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (!snapshot.IsDown && snapshot.Condition != DocumentsSessionCondition.Ready)
        {
            return;
        }

        if (snapshot.IsDown)
        {
            // The same condition and cooldown the delivery job raises it under, so the two never double up.
            await RaiseAsync(
                OpenWADispatchOutcomeClassifier.SessionDownAlert,
                SessionDownTitle,
                $"{DocumentsSessionWording.Problem(snapshot)}. {DocumentsSessionWording.Consequence} {DocumentsSessionWording.Fix(snapshot)}",
                cancellationToken);
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var settings = options.Value;
            var now = timeProvider.GetUtcNow().UtcDateTime;

            var stored = await context.SystemConfigs
                .AsNoTracking()
                .Where(config => config.Key == CustomerDocumentDeliveryKeys.SessionDownEscalation)
                .Select(config => new { config.Value })
                .FirstOrDefaultAsync(cancellationToken);

            var state = SessionDownEscalationState.Parse(stored?.Value);
            var (email, next) = SessionDownEscalation.Decide(
                state,
                snapshot.IsDown,
                snapshot.DownSinceUtc,
                now,
                TimeSpan.FromMinutes(Math.Max(1, settings.SessionDownEmailAfterMinutes)),
                TimeSpan.FromHours(Math.Max(1, settings.SessionDownReminderHours)));

            if (next == state)
            {
                return;
            }

            // Only the caller that moves the record on sends the email, so two nodes, or a blue and a
            // green slot, watching the same gateway mail once between them.
            if (!await SwapEscalationAsync(context, stored is not null, stored?.Value, next, now, cancellationToken))
            {
                return;
            }

            if (email == SessionDownEmail.None)
            {
                return;
            }

            var downSince = email == SessionDownEmail.BackUp ? state!.DownSinceUtc : next!.DownSinceUtc;
            await EmailAsync(scope.ServiceProvider, email, snapshot, downSince, now, cancellationToken);

            if (email == SessionDownEmail.BackUp)
            {
                await scope.ServiceProvider.GetRequiredService<INotificationService>().CreateNotificationAsync(new CreateNotificationRequest
                {
                    Title = "WhatsApp documents are being sent again",
                    Message = $"WhatsApp session '{snapshot.DisplayName}' is ready again after {DocumentsSessionWording.Duration(now - downSince)}.",
                    Type = "Success",
                    Category = "System",
                    EntityType = "CustomerDocumentDelivery",
                    ActionUrl = ActionUrl,
                    TargetRole = "Admin"
                }, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not escalate the WhatsApp documents session alert");
        }
    }

    /// <summary>
    /// Replaces the stored escalation with <paramref name="next"/> only if it still holds
    /// <paramref name="expected"/>. False when someone else got there first.
    /// </summary>
    private static async Task<bool> SwapEscalationAsync(
        ApplicationDbContext context,
        bool exists,
        string? expected,
        SessionDownEscalationState? next,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var value = next?.Serialize();

        if (exists)
        {
            var changed = await context.SystemConfigs
                .Where(config => config.Key == CustomerDocumentDeliveryKeys.SessionDownEscalation && config.Value == expected)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(config => config.Value, value)
                    .SetProperty(config => config.UpdatedAt, now),
                    cancellationToken);
            return changed == 1;
        }

        context.SystemConfigs.Add(new SystemConfigEntity
        {
            Key = CustomerDocumentDeliveryKeys.SessionDownEscalation,
            Value = value,
            ValueType = "json",
            Category = CustomerDocumentDeliveryKeys.Category,
            Description = "The emails sent about the current WhatsApp documents session outage. Empty when there is none.",
            IsEditable = false,
            UpdatedAt = now
        });

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            context.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task EmailAsync(
        IServiceProvider services,
        SessionDownEmail email,
        DocumentsSessionSnapshot snapshot,
        DateTime downSinceUtc,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var recipients = Recipients();
        if (recipients.Count == 0)
        {
            logger.LogWarning(
                "The WhatsApp documents session alert ({Email}) was not emailed: set CustomerDocuments:AlertRecipients or SystemHealthAlert:AlertRecipients",
                email);
            return;
        }

        var (subject, body) = SessionDownEscalation.Compose(email, snapshot, downSinceUtc, now);

        try
        {
            await services.GetRequiredService<IEmailService>().QueueEmailAsync(new SendEmailRequest
            {
                To = recipients,
                Subject = subject,
                Body = body,
                IsHtml = true
            }, EmailCategory, cancellationToken);

            logger.LogWarning(
                "Queued the WhatsApp documents session email \"{Subject}\" to {Count} recipient(s)",
                subject, recipients.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Not retried every minute: the bell still has it, and the next reminder is a day away.
            logger.LogError(ex, "Could not queue the WhatsApp documents session email \"{Subject}\"", subject);
        }
    }

    /// <summary><c>CustomerDocuments:AlertRecipients</c>, or the system health recipients when that is empty.</summary>
    internal List<string> Recipients()
    {
        var own = options.Value.AlertRecipients ?? [];
        var fallback = healthAlertOptions.Value.AlertRecipients ?? [];

        return (own.Any(address => !string.IsNullOrWhiteSpace(address)) ? own : fallback)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => address.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task RaiseAsync(string condition, string title, string message, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var notifications = scope.ServiceProvider.GetRequiredService<INotificationService>();

            var now = timeProvider.GetUtcNow().UtcDateTime;
            var cooldown = TimeSpan.FromHours(Math.Max(1, options.Value.AlertCooldownHours));

            var row = await context.SystemConfigs
                .AsTracking()
                .FirstOrDefaultAsync(config => config.Key == CustomerDocumentDeliveryKeys.AlertState, cancellationToken);

            var state = Read(row?.Value);
            if (state.TryGetValue(condition, out var lastRaised) && now - lastRaised < cooldown)
            {
                return;
            }

            state[condition] = now;

            await CustomerDocumentDeliveryKeys.StageAsync(
                context,
                CustomerDocumentDeliveryKeys.AlertState,
                "json",
                JsonSerializer.Serialize(state),
                "When each customer-document alert was last raised, so it is not raised again within the cooldown.",
                isEditable: false,
                cancellationToken);

            await context.SaveChangesAsync(cancellationToken);

            await notifications.CreateNotificationAsync(new CreateNotificationRequest
            {
                Title = title,
                Message = message,
                Type = "Warning",
                Category = "System",
                EntityType = "CustomerDocumentDelivery",
                ActionUrl = ActionUrl,
                TargetRole = "Admin"
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not raise the customer-document alert {Condition}: {Title}", condition, title);
        }
    }

    private static Dictionary<string, DateTime> Read(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(value);
            return parsed is null
                ? new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, DateTime>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
