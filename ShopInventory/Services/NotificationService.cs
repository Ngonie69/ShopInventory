using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Extensions;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.Notifications;
using ShopInventory.Hubs;
using ShopInventory.Models;

namespace ShopInventory.Services;

/// <summary>
/// Interface for notification service
/// </summary>
public interface INotificationService
{
    Task<NotificationDto> CreateNotificationAsync(CreateNotificationRequest request, CancellationToken cancellationToken = default);
    Task<NotificationListResponseDto> GetNotificationsAsync(string? username, IReadOnlyCollection<string>? roles, int page = 1, int pageSize = 20, bool unreadOnly = false, string? category = null, CancellationToken cancellationToken = default);
    Task<int> GetUnreadCountAsync(string? username, IReadOnlyCollection<string>? roles, CancellationToken cancellationToken = default);
    Task MarkAsReadAsync(string? username, IReadOnlyCollection<string>? roles, List<int>? notificationIds, CancellationToken cancellationToken = default);
    Task DeleteNotificationAsync(int id, string? username, IReadOnlyCollection<string>? roles, CancellationToken cancellationToken = default);
    Task CleanupExpiredNotificationsAsync(CancellationToken cancellationToken = default);
    Task CreateLowStockAlertAsync(string itemCode, string itemName, decimal currentStock, decimal reorderLevel, CancellationToken cancellationToken = default);
    Task CreateSystemAlertAsync(string title, string message, string type = "Info", CancellationToken cancellationToken = default);
    Task CreateSalesOrderNotificationAsync(
        int orderId,
        string orderNumber,
        string customerCode,
        string customerName,
        decimal docTotal,
        string status,
        string source,
        string? createdByUsername,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Notification service implementation
/// </summary>
public class NotificationService : INotificationService
{
    /// <summary>
    /// How long a low-stock alert for an item suppresses another one for the same item.
    /// </summary>
    private const int LowStockReAlertDays = 7;

    /// <summary>
    /// How often a target with no registered devices is worth mentioning again.
    /// </summary>
    /// <remarks>
    /// Static because the service is scoped and the condition is not: a role with nobody registered
    /// stays that way for days. On 2026-08-20 every sales order raised a Cashier notification and
    /// every one of them reported reaching nobody — fifteen identical lines saying the same standing
    /// fact. Once an hour, with a count of what it stands for, is enough to notice and act on.
    /// </remarks>
    private static readonly TimeSpan NoDeviceReportInterval = TimeSpan.FromHours(1);

    internal static readonly ConcurrentDictionary<string, (DateTime LastReportedUtc, int SuppressedSince)> NoDeviceReports =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ApplicationDbContext _context;
    private readonly ILogger<NotificationService> _logger;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly IPushNotificationService _pushService;
    private readonly IWebhookService _webhookService;
    private readonly INotificationFanOutQueue? _fanOut;

    public NotificationService(ApplicationDbContext context, ILogger<NotificationService> logger, IHubContext<NotificationHub> hubContext, IPushNotificationService pushService, IWebhookService webhookService, INotificationFanOutQueue? fanOut = null)
    {
        _fanOut = fanOut;
        _context = context;
        _logger = logger;
        _hubContext = hubContext;
        _pushService = pushService;
        _webhookService = webhookService;
    }

    /// <summary>The width of <see cref="Notification.Title"/>.</summary>
    internal const int MaxTitleLength = 200;

    /// <summary>The width of <see cref="Notification.Message"/>.</summary>
    internal const int MaxMessageLength = 1000;

    /// <summary>
    /// Text cut to a column's width, marked as cut. A message usually quotes an error from somewhere else —
    /// a fiscal device's refusal can run past a thousand characters on its own — and a notification the
    /// database refuses for its length tells nobody anything.
    /// </summary>
    internal static string FitTo(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        var keep = maxLength - 1;

        // Never split a surrogate pair: half of one is not a character.
        if (char.IsHighSurrogate(value[keep - 1]))
        {
            keep--;
        }

        return string.Concat(value.AsSpan(0, keep), "\u2026");
    }

    /// <summary>
    /// Create a new notification
    /// </summary>
    public async Task<NotificationDto> CreateNotificationAsync(CreateNotificationRequest request, CancellationToken cancellationToken = default)
    {
        var normalizedActionUrl = NotificationAudienceRules.NormalizeActionUrl(request.ActionUrl);

        var notification = new Notification
        {
            UserId = request.TargetUserId,
            TargetUsername = request.TargetUsername,
            TargetRole = request.TargetRole,
            Title = FitTo(request.Title, MaxTitleLength),
            Message = FitTo(request.Message, MaxMessageLength),
            Type = request.Type,
            Category = request.Category,
            EntityType = request.EntityType,
            EntityId = request.EntityId,
            ActionUrl = normalizedActionUrl,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = "System",
            // Stored as well as pushed. Until this was persisted the fields only
            // existed on the SignalR payload, so anything that re-read the
            // notification from the list — the polling fallback, a page reload,
            // the notification panel — got the message and nothing else.
            Data = request.Data is { Count: > 0 } ? JsonSerializer.Serialize(request.Data) : null,
            ExpiresAt = DateTime.UtcNow.AddDays(30) // Auto-expire after 30 days
        };

        _context.Notifications.Add(notification);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // The context is the request's own, shared with whatever raised this notification. Left
            // tracked, a row the database refused is sent again by the caller's next save, which then
            // fails too: on 2026-12-16 a refused "Sale Not Fiscalized" alert took the van sale's own
            // Failed status down with it, and the sale sat Pending with no error while the handset told
            // the rep it was still fiscalising. A notification is never worth the work that raised it.
            _context.Entry(notification).State = EntityState.Detached;
            throw;
        }

        _logger.LogInformation("Created notification: {Title} for {Target}", request.Title, request.TargetUsername ?? request.TargetRole ?? "all");

        var dto = MapToDto(notification, request.Data);
        var work = new NotificationFanOutWork(
            dto,
            request,
            notification.Id,
            notification.CreatedAt,
            normalizedActionUrl,
            NotificationAudienceRules.GetBroadcastAudienceRoles(request.Category, normalizedActionUrl));

        // The row is stored, so the notification exists whatever happens next. Telling people about
        // it (the SignalR broadcast, a push to every device of every audience role through Firebase,
        // one role after another, and the webhook fan-out) is handed to a queue so the save that
        // raised it does not wait on Google. Inline only when no queue is registered, or it is full.
        if (_fanOut?.TryEnqueue(work) == true)
        {
            return dto;
        }

        await FanOutAsync(work, _context, _hubContext, _pushService, _webhookService, _logger, cancellationToken);
        return dto;
    }

    /// <summary>
    /// Broadcasts a stored notification over SignalR, pushes it to devices and publishes its webhook
    /// event. Each fan-out is independent: one that fails is logged and the others still run.
    /// </summary>
    /// <remarks>
    /// Runs on the request when no <see cref="INotificationFanOutQueue"/> is registered, and otherwise
    /// in the queue's own scope, which is why everything it touches is passed in.
    /// </remarks>
    internal static async Task FanOutAsync(
        NotificationFanOutWork work,
        ApplicationDbContext context,
        IHubContext<NotificationHub> hubContext,
        IPushNotificationService pushService,
        IWebhookService webhookService,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var request = work.Request;
        var dto = work.Dto;
        var normalizedActionUrl = work.NormalizedActionUrl;
        var broadcastAudienceRoles = work.BroadcastAudienceRoles;

        // Broadcast via SignalR
        try
        {
            if (!string.IsNullOrEmpty(request.TargetUsername))
                await hubContext.Clients.Group($"user:{request.TargetUsername}").SendAsync("ReceiveNotification", dto);
            else if (!string.IsNullOrEmpty(request.TargetRole))
                await hubContext.Clients.Group($"role:{request.TargetRole}").SendAsync("ReceiveNotification", dto);
            else if (broadcastAudienceRoles.Length > 0)
                await hubContext.Clients.Groups(broadcastAudienceRoles.Select(role => $"role:{role}").ToList()).SendAsync("ReceiveNotification", dto);
            else
                await hubContext.Clients.Group("all").SendAsync("ReceiveNotification", dto);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to broadcast notification via SignalR");
        }

        // Send mobile push notification
        try
        {
            Guid? targetUserId = request.TargetUserId;
            if (!targetUserId.HasValue && !string.IsNullOrWhiteSpace(request.TargetUsername))
            {
                targetUserId = await context.Users
                    .AsNoTracking()
                    .WhereUsernameMatches(request.TargetUsername)
                    .Select(user => (Guid?)user.Id)
                    .FirstOrDefaultAsync(cancellationToken);

                if (!targetUserId.HasValue)
                {
                    logger.LogWarning(
                        "Could not resolve user id for targeted push notification to username {Username}",
                        request.TargetUsername);
                }
            }

            var pushData = new Dictionary<string, string>
            {
                ["notificationId"] = work.NotificationId.ToString(),
                ["type"] = request.Type,
                ["category"] = request.Category
            };
            if (!string.IsNullOrEmpty(normalizedActionUrl))
                pushData["actionUrl"] = normalizedActionUrl;
            if (!string.IsNullOrEmpty(request.EntityType))
                pushData["entityType"] = request.EntityType;
            if (!string.IsNullOrEmpty(request.EntityId))
                pushData["entityId"] = request.EntityId;
            if (request.Data != null)
            {
                foreach (var entry in request.Data)
                {
                    pushData[entry.Key] = entry.Value;
                }
            }

            int sentCount;
            if (targetUserId.HasValue)
                sentCount = await pushService.SendToUserAsync(targetUserId.Value, request.Title, request.Message, pushData, cancellationToken);
            else if (!string.IsNullOrEmpty(request.TargetUsername))
                sentCount = await pushService.SendToUsernameAsync(request.TargetUsername, request.Title, request.Message, pushData, cancellationToken);
            else if (!string.IsNullOrEmpty(request.TargetRole))
                sentCount = await pushService.SendToRoleAsync(request.TargetRole, request.Title, request.Message, pushData, cancellationToken);
            else if (broadcastAudienceRoles.Length > 0)
            {
                sentCount = 0;
                foreach (var targetRole in broadcastAudienceRoles)
                {
                    sentCount += await pushService.SendToRoleAsync(targetRole, request.Title, request.Message, pushData, cancellationToken);
                }
            }
            else
                sentCount = await pushService.SendToAllAsync(request.Title, request.Message, pushData, cancellationToken);

            if (sentCount == 0)
            {
                // A user or role may legitimately have no registered/active devices. The
                // notification remains available in-app, so this is operational context rather
                // than a delivery-system failure — and being a standing condition rather than an
                // event, it is reported on an interval rather than per notification.
                var target = request.TargetUsername ?? request.TargetRole ?? targetUserId?.ToString() ?? "all";

                if (TryTakeNoDeviceReport(target, out var suppressedSince))
                {
                    logger.LogInformation(
                        "Push notifications for {Target} are reaching no registered device — {Count} in the last hour, " +
                        "most recently notification {NotificationId}. They are still readable in-app; a device has to be " +
                        "registered for that target, or it should not be a push audience.",
                        target,
                        suppressedSince + 1,
                        work.NotificationId);
                }
            }
            else
            {
                logger.LogInformation(
                    "Push notification {NotificationId} sent to {SentCount} device(s)",
                    work.NotificationId,
                    sentCount);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send mobile push notification");
        }

        // Third fan-out, on the same terms as the two above: a subscriber that cannot be reached does
        // not fail the notification that has already been stored and broadcast.
        //
        // This is where most of the webhook event vocabulary gets published from. Almost every module
        // that would raise an event already raises a notification here, so one opt-in field on the
        // request lights up a site without a publish call of its own. Sites with no notification to
        // ride -- the cache syncs, the health transitions -- call IWebhookService directly instead.
        if (!string.IsNullOrWhiteSpace(request.WebhookEvent))
        {
            try
            {
                if (!WebhookEventTypes.All.Contains(request.WebhookEvent))
                {
                    // Not thrown: the notification itself is fine and the caller's work is done. Logged
                    // as an error because the alternative is a subscriber waiting on an event that no
                    // longer exists under that name, which looks exactly like nothing happening.
                    logger.LogError(
                        "Notification {NotificationId} asked for unknown webhook event {WebhookEvent}; nothing was published",
                        work.NotificationId,
                        request.WebhookEvent);
                }
                else
                {
                    var webhookData = new Dictionary<string, object?>
                    {
                        ["notificationId"] = work.NotificationId,
                        ["title"] = request.Title,
                        ["message"] = request.Message,
                        ["category"] = request.Category,
                        ["entityType"] = request.EntityType,
                        ["entityId"] = request.EntityId,
                        ["occurredAt"] = work.CreatedAt
                    };

                    if (request.Data != null)
                    {
                        foreach (var entry in request.Data)
                        {
                            // Never over the keys above: a caller's "title" is its own, and a payload
                            // whose fields mean different things on different events is unreadable.
                            webhookData.TryAdd(entry.Key, entry.Value);
                        }
                    }

                    await webhookService.TriggerEventAsync(request.WebhookEvent, webhookData);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to publish webhook event {WebhookEvent}", request.WebhookEvent);
            }
        }
    }

    /// <summary>
    /// Get notifications for a user
    /// </summary>
    public async Task<NotificationListResponseDto> GetNotificationsAsync(string? username, IReadOnlyCollection<string>? roles, int page = 1, int pageSize = 20, bool unreadOnly = false, string? category = null, CancellationToken cancellationToken = default)
    {
        var query = BuildVisibleNotificationsQuery(username, roles);

        if (unreadOnly)
        {
            query = query.Where(n => !n.IsRead);
        }

        if (!string.IsNullOrEmpty(category))
        {
            query = query.Where(n => n.Category == category);
        }

        var counts = await query
            .GroupBy(_ => 1)
            .Select(g => new
            {
                TotalCount = g.Count(),
                UnreadCount = unreadOnly ? g.Count() : g.Count(n => !n.IsRead)
            })
            // Single, not First: one group is one row or none, and EF warns on a predicate-less
            // First over a GroupBy each time a new shape of this query compiles — the category and
            // unread filters give it several.
            .SingleOrDefaultAsync(cancellationToken);

        var notifications = (await query
            .OrderByDescending(n => n.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken))
            .Select(n => MapToDto(n))
            .ToList();

        return new NotificationListResponseDto
        {
            TotalCount = counts?.TotalCount ?? 0,
            UnreadCount = counts?.UnreadCount ?? 0,
            Page = page,
            PageSize = pageSize,
            Notifications = notifications
        };
    }

    /// <summary>
    /// Get unread notification count
    /// </summary>
    public async Task<int> GetUnreadCountAsync(string? username, IReadOnlyCollection<string>? roles, CancellationToken cancellationToken = default)
    {
        return await BuildVisibleNotificationsQuery(username, roles)
            .Where(n => !n.IsRead)
            .CountAsync(cancellationToken);
    }

    /// <summary>
    /// Mark notifications as read
    /// </summary>
    public async Task MarkAsReadAsync(string? username, IReadOnlyCollection<string>? roles, List<int>? notificationIds, CancellationToken cancellationToken = default)
    {
        var query = BuildVisibleNotificationsQuery(username, roles, asTracking: true)
            .Where(n => !n.IsRead);

        if (notificationIds != null && notificationIds.Any())
        {
            query = query.Where(n => notificationIds.Contains(n.Id));
        }

        var notifications = await query.ToListAsync(cancellationToken);

        foreach (var notification in notifications)
        {
            notification.IsRead = true;
            notification.ReadAt = DateTime.UtcNow;
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Marked {Count} notifications as read for {User}", notifications.Count, username ?? "user");
    }

    private IQueryable<Notification> BuildVisibleNotificationsQuery(
        string? username,
        IReadOnlyCollection<string>? roles,
        bool asTracking = false)
    {
        var normalizedRoles = NotificationAudienceRules.NormalizeRoles(roles);
        var isDriver = NotificationAudienceRules.HasAnyRole(normalizedRoles, ["Driver"]);
        var hasUsername = !string.IsNullOrWhiteSpace(username);
        var hasRoles = normalizedRoles.Length > 0;
        // A merchandiser is answerable for the orders they submitted and is shown those; a
        // notification addressed to nobody in particular is not theirs to read. Kept in step with
        // GetBroadcastAudienceRoles, which drops the same roles from every broadcast audience — the
        // two disagreeing is what put a stock-control alert on their phones.
        var receivesBroadcasts = NotificationAudienceRules.ReceivesBroadcasts(normalizedRoles);
        var canSeeSystemNotifications = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.SystemAudienceRoles);
        var canSeeSecurityNotifications = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.SecurityAudienceRoles);
        var canSeeSalesBroadcasts = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.SalesAudienceRoles);
        var canSeeInvoiceBroadcasts = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.InvoiceAudienceRoles);
        var canSeePaymentBroadcasts = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.PaymentAudienceRoles);
        var canSeeInventoryBroadcasts = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.InventoryAudienceRoles);
        var canSeePurchasingBroadcasts = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.PurchasingAudienceRoles);
        var canSeePodBroadcasts = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.PodAudienceRoles);
        var canSeeAppVersionNotifications = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.AppVersionAudienceRoles);
        var canSeeLabBroadcasts = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.LabAudienceRoles);
        var canSeeDashboardRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.DashboardAudienceRoles);
        var canSeeSalesOrderRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.SalesOrderPageAudienceRoles);
        var canSeeSalesOrderEditRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.SalesOrderEditAudienceRoles);
        var canSeeQuotationRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.QuotationAudienceRoles);
        var canSeeMobileSalesRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.MobileSalesAudienceRoles);
        var canSeeMerchandiserAccountRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.MerchandiserAccountAudienceRoles);
        var canSeeCatalogueRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.CatalogueAudienceRoles);
        var canSeeReportRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.ReportAudienceRoles);
        var canSeeMerchandiserReportRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.MerchandiserReportAudienceRoles);
        var canSeeTimesheetRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.TimesheetAudienceRoles);
        var canSeeDocumentRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.DocumentAudienceRoles);
        var canSeeManagementRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.ManagementAudienceRoles);
        var canSeeDesktopSalesRoutes = NotificationAudienceRules.HasAnyRole(normalizedRoles, NotificationAudienceRules.DesktopSalesAudienceRoles);
        var now = DateTime.UtcNow;

        var query = asTracking ? _context.Notifications.AsTracking() : _context.Notifications.AsNoTracking();
        query = query.Where(n => n.ExpiresAt == null || n.ExpiresAt > now);

        if (NotificationAudienceRules.IsAdmin(normalizedRoles))
        {
            return query.Where(n =>
                (n.TargetUsername == null && n.TargetRole == null) ||
                (hasUsername && n.TargetUsername == username) ||
                (hasRoles && n.TargetRole != null && normalizedRoles.Contains(n.TargetRole)));
        }

        return query.Where(n =>
                                (hasUsername && n.TargetUsername == username && n.Category == "TransferApproval") ||
                                (isDriver &&
                                 ((hasUsername && n.TargetUsername == username && NotificationAudienceRules.PodBroadcastCategories.Contains(n.Category)) ||
                                    (((hasUsername && n.TargetUsername == username) ||
                                        (hasRoles && n.TargetRole != null && normalizedRoles.Contains(n.TargetRole))) &&
                                     n.Category == "Security" &&
                                     n.EntityType == "BusinessPartner" &&
                                     n.ActionUrl == null) ||
                                    (((hasUsername && n.TargetUsername == username) ||
                                        (hasRoles && n.TargetRole != null && normalizedRoles.Contains(n.TargetRole))) &&
                                     n.EntityType == "AppVersion"))) ||
                                (((hasUsername && n.TargetUsername == username) ||
                                    (hasRoles && n.TargetRole != null && normalizedRoles.Contains(n.TargetRole)) ||
                                    (receivesBroadcasts && n.TargetUsername == null && n.TargetRole == null)) &&
                                 ((canSeeSystemNotifications && NotificationAudienceRules.SystemBroadcastCategories.Contains(n.Category)) ||
                                    (canSeeSecurityNotifications && NotificationAudienceRules.SecurityBroadcastCategories.Contains(n.Category)) ||
                                    (canSeeSalesBroadcasts && NotificationAudienceRules.SalesBroadcastCategories.Contains(n.Category)) ||
                                    (canSeeInvoiceBroadcasts && NotificationAudienceRules.InvoiceBroadcastCategories.Contains(n.Category)) ||
                                    (canSeePaymentBroadcasts && NotificationAudienceRules.PaymentBroadcastCategories.Contains(n.Category)) ||
                                    (canSeeInventoryBroadcasts && NotificationAudienceRules.InventoryBroadcastCategories.Contains(n.Category)) ||
                                    (canSeePurchasingBroadcasts && NotificationAudienceRules.PurchasingBroadcastCategories.Contains(n.Category)) ||
                                    (canSeePodBroadcasts && NotificationAudienceRules.PodBroadcastCategories.Contains(n.Category)) ||
                                    (canSeeAppVersionNotifications && NotificationAudienceRules.AppVersionBroadcastCategories.Contains(n.Category)) ||
                                    (canSeeLabBroadcasts && NotificationAudienceRules.LabBroadcastCategories.Contains(n.Category)))))
            .Where(n =>
                                (hasUsername && n.TargetUsername == username && n.Category == "TransferApproval") ||
                                (isDriver &&
                                 ((hasUsername && n.TargetUsername == username && NotificationAudienceRules.PodBroadcastCategories.Contains(n.Category)) ||
                                    (((hasUsername && n.TargetUsername == username) ||
                                        (hasRoles && n.TargetRole != null && normalizedRoles.Contains(n.TargetRole))) &&
                                     n.Category == "Security" &&
                                     n.EntityType == "BusinessPartner" &&
                                     n.ActionUrl == null) ||
                                    (((hasUsername && n.TargetUsername == username) ||
                                        (hasRoles && n.TargetRole != null && normalizedRoles.Contains(n.TargetRole))) &&
                                     n.EntityType == "AppVersion"))) ||
                                string.IsNullOrEmpty(n.ActionUrl) ||
                (canSeeDashboardRoutes && (n.ActionUrl == "/" || n.ActionUrl.StartsWith("/dashboard"))) ||
                (canSeeLabBroadcasts && n.ActionUrl.StartsWith("/lab/batch-status")) ||
                (canSeeSalesOrderEditRoutes && n.ActionUrl.StartsWith("/sales-orders/edit")) ||
                (canSeeSecurityNotifications && (n.ActionUrl.StartsWith("/security") || n.ActionUrl.StartsWith("/notifications"))) ||
                (canSeeMobileSalesRoutes && n.ActionUrl.StartsWith("/mobile-drafts")) ||
                (canSeeTimesheetRoutes && (n.ActionUrl.StartsWith("/timesheets") ||
                                           n.ActionUrl.StartsWith("/timesheet-report"))) ||
                (canSeeMerchandiserAccountRoutes && n.ActionUrl.StartsWith("/merchandiser-account")) ||
                (canSeeSalesOrderRoutes && n.ActionUrl.StartsWith("/sales-orders")) ||
                (canSeeQuotationRoutes && n.ActionUrl.StartsWith("/quotations")) ||
                (canSeeInvoiceBroadcasts && (n.ActionUrl.StartsWith("/invoices") || n.ActionUrl.StartsWith("/credit-notes"))) ||
                (canSeePaymentBroadcasts && n.ActionUrl.StartsWith("/payments")) ||
                (canSeeInventoryBroadcasts && (n.ActionUrl.StartsWith("/inventory-transfers") ||
                                               n.ActionUrl.StartsWith("/inventory-transfer") ||
                                               n.ActionUrl.StartsWith("/transfer-request") ||
                                               n.ActionUrl.StartsWith("/local-stock"))) ||
                (canSeeCatalogueRoutes && (n.ActionUrl.StartsWith("/products") ||
                                           n.ActionUrl.StartsWith("/stock") ||
                                           n.ActionUrl.StartsWith("/customers") ||
                                           n.ActionUrl.StartsWith("/gl-accounts") ||
                                           n.ActionUrl.StartsWith("/prices"))) ||
                (canSeePurchasingBroadcasts && (n.ActionUrl.StartsWith("/purchase-orders") ||
                                                n.ActionUrl.StartsWith("/purchase-requests") ||
                                                n.ActionUrl.StartsWith("/purchase-quotations") ||
                                                n.ActionUrl.StartsWith("/goods-receipt-pos") ||
                                                n.ActionUrl.StartsWith("/purchase-invoices"))) ||
                (canSeePodBroadcasts && (n.ActionUrl.StartsWith("/pod-dashboard") ||
                                         n.ActionUrl.StartsWith("/pods") ||
                                         n.ActionUrl.StartsWith("/pod-report"))) ||
                (canSeeMerchandiserReportRoutes && n.ActionUrl.StartsWith("/reports/merchandiser-purchase-orders")) ||
                (canSeeReportRoutes && n.ActionUrl.StartsWith("/reports") && !n.ActionUrl.StartsWith("/reports/merchandiser-purchase-orders")) ||
                (canSeeDocumentRoutes && (n.ActionUrl.StartsWith("/document-templates") ||
                                          n.ActionUrl.StartsWith("/documents") ||
                                          n.ActionUrl.StartsWith("/document-manager"))) ||
                (canSeeSystemNotifications && (n.ActionUrl.StartsWith("/sync-status") ||
                                               n.ActionUrl.StartsWith("/exception-center") ||
                                               n.ActionUrl.StartsWith("/ai-assistant"))) ||
                (canSeeManagementRoutes && n.ActionUrl.StartsWith("/user-activity")) ||
                (canSeeDesktopSalesRoutes && n.ActionUrl.StartsWith("/desktop-sales")));
    }

    /// <summary>
    /// Delete a notification
    /// </summary>
    public async Task DeleteNotificationAsync(int id, string? username, IReadOnlyCollection<string>? roles, CancellationToken cancellationToken = default)
    {
        var notification = await BuildVisibleNotificationsQuery(username, roles, asTracking: true)
            .FirstOrDefaultAsync(n => n.Id == id, cancellationToken);

        if (notification is null)
            return;

        _context.Notifications.Remove(notification);
        await _context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Cleanup expired notifications
    /// </summary>
    public async Task CleanupExpiredNotificationsAsync(CancellationToken cancellationToken = default)
    {
        var expired = await _context.Notifications
            .AsTracking()
            .Where(n => n.ExpiresAt != null && n.ExpiresAt < DateTime.UtcNow)
            .ToListAsync(cancellationToken);

        _context.Notifications.RemoveRange(expired);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Cleaned up {Count} expired notifications", expired.Count);
    }

    /// <summary>
    /// Create a low stock alert notification
    /// </summary>
    public async Task CreateLowStockAlertAsync(string itemCode, string itemName, decimal currentStock, decimal reorderLevel, CancellationToken cancellationToken = default)
    {
        var alertLevel = currentStock <= 0 ? "Critical" : currentStock < reorderLevel / 2 ? "Critical" : "Warning";
        var type = alertLevel == "Critical" ? "Error" : "Warning";

        // An item that is low today is usually still low tomorrow, and the sweep that calls this
        // runs every morning. Without this the same handful of items would re-alert daily until
        // they were replenished, which is how a useful alert becomes one people scroll past.
        var alreadyAlerted = await _context.Notifications
            .AsNoTracking()
            .AnyAsync(n => n.Category == "LowStock" &&
                           n.EntityType == "Product" &&
                           n.EntityId == itemCode &&
                           n.CreatedAt > DateTime.UtcNow.AddDays(-LowStockReAlertDays),
                cancellationToken);

        if (alreadyAlerted)
        {
            _logger.LogDebug(
                "Skipping low stock notification for {ItemCode}; one was raised within the last {Days} day(s)",
                itemCode,
                LowStockReAlertDays);
            return;
        }

        await CreateNotificationAsync(new CreateNotificationRequest
        {
            Title = $"Low Stock Alert: {itemName}",
            Message = $"Item {itemCode} ({itemName}) has low stock. Current: {currentStock}, Reorder Level: {reorderLevel}",
            Type = type,
            Category = "LowStock",
            EntityType = "Product",
            EntityId = itemCode,
            ActionUrl = $"/products?search={itemCode}",
            // Broadcast rather than TargetRole "Admin". The audience rules resolve a LowStock
            // notification pointing at /products to the intersection of the Inventory and Catalogue
            // audiences — Admin and StockController — and stock control is who acts on this.
        }, cancellationToken);
    }

    /// <summary>
    /// Create a system alert notification
    /// </summary>
    public async Task CreateSystemAlertAsync(string title, string message, string type = "Info", CancellationToken cancellationToken = default)
    {
        await CreateNotificationAsync(new CreateNotificationRequest
        {
            Title = title,
            Message = message,
            Type = type,
            Category = "System"
        }, cancellationToken);
    }

    /// <summary>
    /// Create a notification when a sales order is successfully posted
    /// </summary>
    public async Task CreateSalesOrderNotificationAsync(
        int orderId,
        string orderNumber,
        string customerCode,
        string customerName,
        decimal docTotal,
        string status,
        string source,
        string? createdByUsername,
        CancellationToken cancellationToken = default)
    {
        var isMobileOrder = string.Equals(source, "Mobile", StringComparison.OrdinalIgnoreCase);
        var sourceLabel = isMobileOrder ? "Mobile App" : "Web";
        var actionUrl = isMobileOrder ? "/mobile-drafts" : "/sales-orders";
        var title = $"New Sales Order: {orderNumber}";
        var message = $"Order {orderNumber} for {customerName} (${docTotal:N2}) submitted from {sourceLabel}" +
                      (createdByUsername != null ? $" by {createdByUsername}" : "");

        // docTotal, sourceLabel and createdBy were only ever spelled out inside the
        // message. They are carried as fields too so a consumer can lay them out
        // itself rather than parsing the sentence back apart, as the staff toast does.
        var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["orderId"] = orderId.ToString(),
            ["orderNumber"] = orderNumber,
            ["cardCode"] = customerCode,
            ["customerCode"] = customerCode,
            ["customerName"] = customerName,
            ["status"] = status,
            ["source"] = source,
            ["sourceLabel"] = sourceLabel,
            // A value to be parsed, not a figure to be printed: invariant, and
            // ungrouped. "N2" would bake en-US thousands separators into a machine
            // field, which reads correctly only for a consumer permissive enough to
            // allow them — how the amount is grouped belongs wherever it is
            // rendered. Invariant matters more than grouping does: a comma-decimal
            // server would otherwise write "4502,19" and the Web would parse it as
            // 450219.
            ["docTotal"] = docTotal.ToString(CultureInfo.InvariantCulture)
        };

        if (!string.IsNullOrWhiteSpace(createdByUsername))
        {
            data["createdBy"] = createdByUsername;
        }

        await CreateSalesOrderRoleNotificationIfMissingAsync(orderNumber, title, message, actionUrl, data, "Admin", cancellationToken);
        await CreateSalesOrderRoleNotificationIfMissingAsync(orderNumber, title, message, actionUrl, data, "Cashier", cancellationToken);
    }

    private async Task CreateSalesOrderRoleNotificationIfMissingAsync(
        string orderNumber,
        string title,
        string message,
        string actionUrl,
        Dictionary<string, string> data,
        string targetRole,
        CancellationToken cancellationToken)
    {
        var exists = await _context.Notifications
            .AsNoTracking()
            .AnyAsync(n => n.Category == "SalesOrder" &&
                           n.EntityType == "SalesOrder" &&
                           n.EntityId == orderNumber &&
                           n.TargetRole == targetRole &&
                           n.Title == title,
                cancellationToken);

        if (exists)
        {
            _logger.LogDebug(
                "Skipping duplicate sales order notification for {OrderNumber} and role {Role}",
                orderNumber,
                targetRole);
            return;
        }

        await CreateNotificationAsync(new CreateNotificationRequest
        {
            Title = title,
            Message = message,
            Type = "Success",
            Category = "SalesOrder",
            EntityType = "SalesOrder",
            EntityId = orderNumber,
            ActionUrl = actionUrl,
            TargetRole = targetRole,
            Data = new Dictionary<string, string>(data, StringComparer.OrdinalIgnoreCase)
        }, cancellationToken);
    }

    /// <summary>
    /// Whether this target's empty audience is due a mention, counting the ones held back since the
    /// last one so the report says how big the standing condition is.
    /// </summary>
    internal static bool TryTakeNoDeviceReport(string target, out int suppressedSince)
    {
        var now = DateTime.UtcNow;
        var report = false;
        var suppressed = 0;

        NoDeviceReports.AddOrUpdate(
            target,
            _ =>
            {
                report = true;
                return (now, 0);
            },
            (_, existing) =>
            {
                if (now - existing.LastReportedUtc >= NoDeviceReportInterval)
                {
                    report = true;
                    suppressed = existing.SuppressedSince;
                    return (now, 0);
                }

                return (existing.LastReportedUtc, existing.SuppressedSince + 1);
            });

        suppressedSince = suppressed;
        return report;
    }

    private static NotificationDto MapToDto(Notification n, Dictionary<string, string>? data = null) => new()
    {
        Id = n.Id,
        Title = n.Title,
        Message = n.Message,
        Type = n.Type,
        Category = n.Category,
        EntityType = n.EntityType,
        EntityId = n.EntityId,
        ActionUrl = n.ActionUrl,
        IsRead = n.IsRead,
        CreatedAt = n.CreatedAt,
        ReadAt = n.ReadAt,
        CreatedBy = n.CreatedBy,
        // The create path passes the dictionary it just wrote; every read path
        // takes it back off the row.
        Data = data is not null
            ? new Dictionary<string, string>(data, StringComparer.OrdinalIgnoreCase)
            : DeserializeData(n.Data)
    };

    /// <summary>
    /// Reads the stored Data blob back. Anything written before the column existed
    /// has none, and one malformed row is not worth failing a whole page of
    /// notifications over — either way the consumer falls back to the message.
    /// </summary>
    private static Dictionary<string, string>? DeserializeData(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return parsed is null
                ? null
                : new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
