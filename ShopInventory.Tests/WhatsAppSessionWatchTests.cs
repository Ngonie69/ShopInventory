using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.CustomerDocuments.Delivery;
using ShopInventory.Health;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// From 2026-11-21 to 2026-12-03 the session that sends customer invoices and the morning sales report
/// sat logged out (<c>qr_ready</c>) after its host rebooted. The gateway answered throughout,
/// <c>/api/health</c> said Healthy, automatic sending was off and nothing was queued, and the only
/// sign was an in-app alert every six hours that nobody read. These tests rebuild that and check it
/// now shows on the health endpoint and reaches the administrators' email.
/// </summary>
public sealed class WhatsAppSessionWatchTests : IDisposable
{
    private const string ProductionSession = "fiscal-alerts";
    private const string Phone = "+263771234567";
    private const string GatewayKey = "openwa-key-do-not-leak";

    private static readonly DateTimeOffset Reboot = new(2026, 11, 21, 0, 49, 0, TimeSpan.Zero);

    private readonly CustomerDocumentTestKit _kit = new();
    private readonly FakeOpenWAClient _gateway = new() { SessionPhone = Phone };
    private readonly MovableClock _clock = new(Reboot);
    private readonly NoOpNotificationService _notifications = new();

    public void Dispose() => _kit.Dispose();

    // ── The health check ────────────────────────────────────────────────

    [Fact]
    public async Task A_node_with_OpenWA_switched_off_is_healthy_with_a_note_and_never_asks_the_gateway()
    {
        await using var node = Node(openWa: CustomerDocumentTestKit.Gateway(configured: false));

        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("switched off on this node", result.Description);
        Assert.Equal(0, _gateway.SessionReads);
    }

    [Fact]
    public async Task OpenWA_switched_on_without_a_key_is_degraded()
    {
        var openWa = CustomerDocumentTestKit.Gateway();
        openWa.ApiKey = "${OPENWA_API_KEY}";
        await using var node = Node(openWa: openWa);

        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(0, _gateway.SessionReads);
    }

    [Fact]
    public async Task A_ready_session_is_healthy_and_says_how_long_it_has_been_ready()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session("ready")];
        await using var node = Node();

        await CheckAsync(node);
        _clock.Advance(TimeSpan.FromHours(3));
        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("ready", result.Data["sessionStatus"]);
        Assert.Equal(ProductionSession, result.Data["sessionId"]);
        Assert.Equal(180d, result.Data["minutesInStatus"]);
        Assert.False(result.Data.ContainsKey("downSinceUtc"));
        Assert.Contains("ready for 3 h 0 min", result.Description);
    }

    [Fact]
    public async Task The_logged_out_session_from_production_is_degraded_with_its_status_and_how_long()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session("qr_ready")];
        await using var node = Node();

        await CheckAsync(node);
        _clock.Advance(TimeSpan.FromDays(12).Add(TimeSpan.FromHours(12)));
        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal("qr_ready", result.Data["sessionStatus"]);
        Assert.Equal(Reboot.UtcDateTime, result.Data["downSinceUtc"]);
        Assert.Equal(TimeSpan.FromDays(12.5).TotalMinutes, result.Data["minutesDown"]);
        Assert.Equal(TimeSpan.FromDays(12.5).TotalMinutes, result.Data["minutesInStatus"]);
        Assert.Contains("logged out", result.Description);
        Assert.Contains("12 d 12 h", result.Description);
        Assert.Contains("scan its QR code", result.Description);
    }

    [Theory]
    [InlineData("disconnected")]
    [InlineData("failed")]
    [InlineData("initializing")]
    public async Task Any_status_but_ready_is_degraded(string status)
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session(status)];
        await using var node = Node();

        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(status, result.Data["sessionStatus"]);
        Assert.Contains($"'{status}', not ready", result.Description);
    }

    [Fact]
    public async Task A_saved_session_the_gateway_no_longer_has_is_degraded()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [new WhatsAppSessionDto { Id = "another", Name = "another", Status = "ready" }];
        await using var node = Node();

        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal("missing", result.Data["sessionStatus"]);
    }

    [Fact]
    public async Task A_gateway_that_cannot_be_reached_is_degraded()
    {
        await SaveSessionAsync();
        _gateway.SessionsFailure = new HttpRequestException("No connection could be made because the target machine actively refused it. (10.10.10.9:2785)");
        await using var node = Node();

        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(nameof(DocumentsSessionCondition.Unreachable), result.Data["condition"]);
        Assert.Contains("could not be reached", result.Description);
        Assert.Contains("actively refused", (string)result.Data["error"]);
    }

    [Fact]
    public async Task With_no_session_saved_the_one_the_delivery_job_would_choose_is_watched()
    {
        _gateway.Sessions = [Session("ready", name: "customer-documents")];
        await using var node = Node();

        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(true, result.Data["chosenAutomatically"]);
        Assert.Null(await _kit.SavedSessionIdAsync()); // watching never saves a choice
    }

    [Fact]
    public async Task With_no_session_saved_and_the_only_one_logged_out_it_is_named_and_degraded()
    {
        _gateway.Sessions = [Session("qr_ready")];
        await using var node = Node();

        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(nameof(DocumentsSessionCondition.NoneReady), result.Data["condition"]);
        Assert.Equal(ProductionSession, result.Data["sessionId"]);
        Assert.Equal("qr_ready", result.Data["sessionStatus"]);
    }

    [Fact]
    public async Task Sending_stopped_by_an_administrator_is_healthy_with_a_note()
    {
        await _kit.SetRuntimeAsync(sessionId: null, stopped: true);
        _gateway.Sessions = [Session("qr_ready")];
        await using var node = Node();

        var result = await CheckAsync(node);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("stopped all sending", result.Description);
    }

    [Fact]
    public async Task Nothing_the_anonymous_endpoint_shows_carries_the_phone_number_or_the_gateway_key()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session("qr_ready")];
        var openWa = CustomerDocumentTestKit.Gateway();
        openWa.ApiKey = GatewayKey;
        openWa.WebhookSecret = "webhook-secret-do-not-leak";
        await using var node = Node(openWa: openWa);

        var result = await CheckAsync(node);
        var shown = result.Description + JsonSerializer.Serialize(result.Data);

        Assert.DoesNotContain("771234567", shown);
        Assert.DoesNotContain(GatewayKey, shown);
        Assert.DoesNotContain("webhook-secret", shown);
    }

    [Fact]
    public async Task A_reading_is_reused_for_a_minute()
    {
        await SaveSessionAsync();
        await using var node = Node();

        await CheckAsync(node);
        _clock.Advance(TimeSpan.FromSeconds(59));
        await CheckAsync(node);
        await CheckAsync(node);
        Assert.Equal(1, _gateway.SessionReads);

        _clock.Advance(TimeSpan.FromSeconds(2));
        await CheckAsync(node);
        Assert.Equal(2, _gateway.SessionReads);
    }

    [Fact]
    public async Task Since_when_survives_a_restart_and_a_change_of_status_while_still_down()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session("qr_ready")];
        await using (var before = Node())
        {
            await CheckAsync(before);
        }

        // The API restarts a day later; the gateway is restarting too.
        _clock.Advance(TimeSpan.FromDays(1));
        _gateway.SessionsFailure = new HttpRequestException("refused");
        await using var after = Node();
        var restarting = await CheckAsync(after);

        Assert.Equal(Reboot.UtcDateTime, restarting.Data["downSinceUtc"]);
        Assert.Equal(_clock.UtcNow, restarting.Data["statusSinceUtc"]);

        _clock.Advance(TimeSpan.FromMinutes(5));
        _gateway.SessionsFailure = null;
        var stillLoggedOut = await CheckAsync(after);
        Assert.Equal(Reboot.UtcDateTime, stillLoggedOut.Data["downSinceUtc"]);

        _clock.Advance(TimeSpan.FromMinutes(5));
        _gateway.Sessions = [Session("ready")];
        var back = await CheckAsync(after);
        Assert.Equal(HealthStatus.Healthy, back.Status);
        Assert.False(back.Data.ContainsKey("downSinceUtc"));
        Assert.Equal(0d, back.Data["minutesInStatus"]);
    }

    // ── When to email ───────────────────────────────────────────────────

    [Fact]
    public void An_outage_shorter_than_the_wait_is_never_emailed_nor_its_end()
    {
        var start = Reboot.UtcDateTime;
        var (email, state) = Decide(null, down: true, start, start.AddMinutes(119));
        Assert.Equal(SessionDownEmail.None, email);
        Assert.NotNull(state);

        (email, state) = Decide(state, down: false, null, start.AddMinutes(130));
        Assert.Equal(SessionDownEmail.None, email);
        Assert.Null(state);
    }

    [Fact]
    public void An_outage_is_emailed_after_two_hours_then_once_a_day_then_when_it_is_back()
    {
        var start = Reboot.UtcDateTime;
        var emails = new List<(SessionDownEmail Email, double Hours)>();
        SessionDownEscalationState? state = null;

        // Every minute for three days, then the session is re-paired.
        for (var minute = 0; minute <= 3 * 24 * 60; minute++)
        {
            var now = start.AddMinutes(minute);
            (var email, state) = Decide(state, down: true, start, now);
            if (email != SessionDownEmail.None)
            {
                emails.Add((email, (now - start).TotalHours));
            }
        }

        var end = start.AddDays(3).AddMinutes(1);
        (var last, state) = Decide(state, down: false, null, end);
        emails.Add((last, (end - start).TotalHours));

        Assert.Equal(
            new List<(SessionDownEmail Email, double Hours)>
            {
                (SessionDownEmail.Down, 2d),
                (SessionDownEmail.Reminder, 26d),
                (SessionDownEmail.Reminder, 50d),
                (SessionDownEmail.BackUp, (end - start).TotalHours)
            },
            emails);
        Assert.Null(state);
    }

    [Fact]
    public void The_wait_before_the_first_email_is_configurable()
    {
        var start = Reboot.UtcDateTime;
        var (email, _) = SessionDownEscalation.Decide(
            null, true, start, start.AddMinutes(30), TimeSpan.FromMinutes(30), TimeSpan.FromHours(24));

        Assert.Equal(SessionDownEmail.Down, email);
    }

    [Fact]
    public void A_new_outage_whose_start_differs_from_the_remembered_one_starts_the_count_again()
    {
        var first = Reboot.UtcDateTime;
        var (_, state) = Decide(null, down: true, first, first.AddHours(3));
        Assert.NotNull(state!.LastEmailedUtc);

        var second = first.AddHours(4);
        var (email, next) = Decide(state, down: true, second, second.AddMinutes(10));

        Assert.Equal(SessionDownEmail.None, email);
        Assert.Equal(new SessionDownEscalationState(second, null, 0), next);
    }

    // ── The escalation, end to end ──────────────────────────────────────

    [Fact]
    public async Task The_production_outage_reaches_the_administrators_by_email_once_then_daily_and_when_it_is_back()
    {
        // As production stood: a session saved, automatic sending off, nothing queued.
        await _kit.SetRuntimeAsync(autoSend: false, sessionId: ProductionSession);
        _gateway.Sessions = [Session("qr_ready")];
        await using var node = Node();
        var watcher = node.Provider.GetRequiredService<WhatsAppSessionWatchService>();

        // Every five minutes for the first 52 hours.
        for (var minutes = 0; minutes <= 52 * 60; minutes += 5)
        {
            _clock.Set(Reboot.AddMinutes(minutes));
            await watcher.WatchOnceAsync(CancellationToken.None);
            if (minutes == 115)
            {
                Assert.Empty(await QueuedEmailsAsync());
            }
        }

        // Re-scanned at 13:22 on 3 December.
        _gateway.Sessions = [Session("ready")];
        _clock.Set(new DateTimeOffset(2026, 12, 3, 13, 22, 0, TimeSpan.Zero));
        await watcher.WatchOnceAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await watcher.WatchOnceAsync(CancellationToken.None);

        var emails = await QueuedEmailsAsync();
        Assert.Equal(4, emails.Count);
        Assert.Equal("WhatsApp is down: customer invoices and sales reports have not been sent for 2 h 0 min", emails[0].Subject);
        Assert.StartsWith("Still down after 1 d 2 h", emails[1].Subject);
        Assert.StartsWith("Still down after 2 d 2 h", emails[2].Subject);
        Assert.StartsWith("WhatsApp is back", emails[3].Subject);
        Assert.Contains("12 d 12 h", emails[3].Subject);
        Assert.All(emails, email =>
        {
            Assert.Equal(CustomerDocumentAlerts.EmailCategory, email.Category);
            Assert.Contains("support@example.com", email.ToAddresses);
            Assert.True(email.IsHtml);
            Assert.DoesNotContain("771234567", email.Body);
        });
        Assert.Contains("scan its QR code", emails[0].Body);

        // The bell still rings, for the Admin role, no more than every six hours.
        var bells = _notifications.Sent.Where(sent => sent.Title == CustomerDocumentAlerts.SessionDownTitle).ToList();
        Assert.Equal(9, bells.Count); // 0 h, 6 h … 48 h
        Assert.All(bells, bell => Assert.Equal("Admin", bell.TargetRole));
        Assert.Single(_notifications.Sent, sent => sent.Type == "Success");
    }

    [Fact]
    public async Task The_email_goes_out_even_with_customer_documents_switched_off()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session("qr_ready")];
        await using var node = Node(settings: CustomerDocumentTestKit.Settings(settings => settings.Enabled = false));
        var watcher = node.Provider.GetRequiredService<WhatsAppSessionWatchService>();

        await watcher.WatchOnceAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(2));
        await watcher.WatchOnceAsync(CancellationToken.None);

        Assert.Single(await QueuedEmailsAsync());
    }

    [Fact]
    public async Task Configured_recipients_take_the_place_of_the_system_health_ones()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session("qr_ready")];
        await using var node = Node(settings: CustomerDocumentTestKit.Settings(settings =>
            settings.AlertRecipients = ["admin@example.com", " ADMIN@example.com ", ""]));
        var watcher = node.Provider.GetRequiredService<WhatsAppSessionWatchService>();

        await watcher.WatchOnceAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(2));
        await watcher.WatchOnceAsync(CancellationToken.None);

        var email = Assert.Single(await QueuedEmailsAsync());
        Assert.Contains("admin@example.com", email.ToAddresses);
        Assert.DoesNotContain("support@example.com", email.ToAddresses);
    }

    [Fact]
    public async Task With_nobody_to_email_nothing_is_queued_and_the_bell_still_rings()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session("qr_ready")];
        await using var node = Node(health: new SystemHealthAlertSettings());
        var watcher = node.Provider.GetRequiredService<WhatsAppSessionWatchService>();

        await watcher.WatchOnceAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(2));
        await watcher.WatchOnceAsync(CancellationToken.None);

        Assert.Empty(await QueuedEmailsAsync());
        Assert.Contains(_notifications.Sent, sent => sent.Title == CustomerDocumentAlerts.SessionDownTitle);
    }

    [Fact]
    public async Task Two_nodes_watching_the_same_gateway_email_once_between_them()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session("qr_ready")];
        await using var blue = Node();
        await using var green = Node();
        var watchers = new[]
        {
            blue.Provider.GetRequiredService<WhatsAppSessionWatchService>(),
            green.Provider.GetRequiredService<WhatsAppSessionWatchService>()
        };

        foreach (var hours in new[] { 0, 2, 3 })
        {
            _clock.Set(Reboot.AddHours(hours));
            foreach (var watcher in watchers)
            {
                await watcher.WatchOnceAsync(CancellationToken.None);
            }
        }

        Assert.Single(await QueuedEmailsAsync());
    }

    [Fact]
    public async Task A_node_without_the_gateway_raises_and_records_nothing()
    {
        await SaveSessionAsync();
        _gateway.Sessions = [Session("qr_ready")];
        await using var node = Node(openWa: CustomerDocumentTestKit.Gateway(configured: false));
        var watcher = node.Provider.GetRequiredService<WhatsAppSessionWatchService>();

        await watcher.WatchOnceAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(3));
        await watcher.WatchOnceAsync(CancellationToken.None);

        Assert.Empty(_notifications.Sent);
        Assert.Empty(await QueuedEmailsAsync());
        await using var context = _kit.NewContext();
        Assert.False(await context.SystemConfigs.AnyAsync(config =>
            config.Key == "CustomerDocuments.SessionWatch" || config.Key == "CustomerDocuments.SessionDownEscalation"));
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static (SessionDownEmail Email, SessionDownEscalationState? State) Decide(
        SessionDownEscalationState? state, bool down, DateTime? downSince, DateTime now) =>
        SessionDownEscalation.Decide(state, down, downSince, now, TimeSpan.FromHours(2), TimeSpan.FromHours(24));

    private static WhatsAppSessionDto Session(string status, string name = ProductionSession) =>
        new() { Id = ProductionSession, Name = name, Status = status, Phone = Phone };

    private Task SaveSessionAsync() => _kit.SetRuntimeAsync(autoSend: false, sessionId: ProductionSession);

    private async Task<HealthCheckResult> CheckAsync(TestNode node)
    {
        var check = new WhatsAppSessionHealthCheck(node.Provider.GetRequiredService<WhatsAppSessionWatch>(), _clock);
        return await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);
    }

    private async Task<List<ShopInventory.Models.EmailQueueItem>> QueuedEmailsAsync()
    {
        await using var context = _kit.NewContext();
        return await context.EmailQueueItems.AsNoTracking().OrderBy(email => email.Id).ToListAsync();
    }

    private TestNode Node(
        OpenWASettings? openWa = null,
        CustomerDocumentDeliverySettings? settings = null,
        SystemHealthAlertSettings? health = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _kit.NewContext());
        services.AddSingleton<IOpenWAClient>(_gateway);
        services.AddSingleton<INotificationService>(_notifications);
        services.AddScoped<IEmailService>(provider => new EmailService(
            Options.Create(new EmailSettings()),
            provider.GetRequiredService<ApplicationDbContext>(),
            NullLogger<EmailService>.Instance));
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(Options.Create(openWa ?? CustomerDocumentTestKit.Gateway()));
        services.AddSingleton(Options.Create(settings ?? CustomerDocumentTestKit.Settings()));
        services.AddSingleton(Options.Create(health ?? new SystemHealthAlertSettings { AlertRecipients = ["support@example.com"] }));
        services.AddSingleton<WhatsAppSessionWatch>();
        services.AddScoped<ICustomerDocumentAlerts, CustomerDocumentAlerts>();
        services.AddSingleton<WhatsAppSessionWatchService>();
        return new TestNode(services.BuildServiceProvider());
    }

    private sealed class TestNode(ServiceProvider provider) : IAsyncDisposable
    {
        public ServiceProvider Provider { get; } = provider;

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private sealed class MovableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public DateTime UtcNow => _now.UtcDateTime;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;

        public void Set(DateTimeOffset at) => _now = at;
    }
}
