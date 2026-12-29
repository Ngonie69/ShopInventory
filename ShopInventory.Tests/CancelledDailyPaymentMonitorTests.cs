using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DailyIncomingPayments;
using ShopInventory.Features.DailyIncomingPayments.Queries.GetDailyIncomingPayments;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Pins the warning for a daily payment cancelled in SAP: it is raised, once, for the right payment, and it
/// never frees the payment's invoices to be paid again.
/// </summary>
public sealed class CancelledDailyPaymentMonitorTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection;
    private readonly HashSet<int> _cancelledInSap = [];
    private readonly List<(DateTime From, DateTime To)> _reads = [];
    private readonly List<CreateNotificationRequest> _bell = [];
    private readonly List<SendEmailRequest> _emails = [];
    private bool _bellFails;

    public CancelledDailyPaymentMonitorTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        using var context = NewContext();
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task Cancelled_payments_are_announced_once_on_the_bell_and_by_email()
    {
        Given("CIS006", new DateTime(2026, 12, 7), 93446, 2766.27m, 270.74m);
        Given("CIS006", new DateTime(2026, 12, 8), 93499, 6364.50m, 517.19m);
        Given("CIS006", new DateTime(2026, 12, 10), 93600, 3885.12m, 0m);
        _cancelledInSap.UnionWith([93446, 93499]);

        Assert.Equal(2, await CheckAsync());
        Assert.Equal(0, await CheckAsync());

        var bell = Assert.Single(_bell);
        Assert.Equal("2 daily payments cancelled in SAP, 9,918.70 in total", bell.Title);
        Assert.Contains("CIS006, 7 Dec 2026: SAP payment 93446 for 3,037.01, 1 invoice.", bell.Message);
        Assert.DoesNotContain("93600", bell.Message);
        Assert.Equal("/reports/desktop-sales/payments?from=2026-12-07&to=2026-12-08&status=Cancelled", bell.ActionUrl);

        var email = Assert.Single(_emails);
        Assert.Equal(["fallback@example.com"], email.To);
        Assert.Contains("93499", email.Body);
    }

    [Fact]
    public async Task A_cancelled_payment_is_named_by_its_method()
    {
        Given("CIS006", new DateTime(2026, 12, 29), 94001, 100m, 0m, method: "Cash");
        Given("CIS006", new DateTime(2026, 12, 29), 94002, 0m, 40m, method: "Ecocash");
        _cancelledInSap.Add(94002);

        Assert.Equal(1, await CheckAsync());

        var bell = Assert.Single(_bell);
        Assert.Equal("Daily payment cancelled in SAP: CIS006 Ecocash, 29 Dec 2026, 40.00", bell.Title);
        Assert.Equal(["Cash", "Ecocash"], (await ListAsync(null)).Select(payment => payment.Method).Order());
    }

    [Fact]
    public async Task A_cancelled_payment_still_claims_its_invoices()
    {
        Given("CIS006", new DateTime(2026, 12, 7), 93446, 100m, 0m);
        _cancelledInSap.Add(93446);

        await CheckAsync();

        await using var context = NewContext();
        var payment = await context.DailyIncomingPayments.Include(p => p.Lines).SingleAsync();
        Assert.Equal(DailyIncomingPaymentStatus.Posted, payment.Status);
        Assert.Equal(Now, payment.CancelledSeenAtUtc);
        Assert.Single(payment.Lines);
    }

    [Fact]
    public async Task A_notification_that_fails_is_tried_again_on_the_next_pass()
    {
        Given("CIS006", new DateTime(2026, 12, 7), 93446, 100m, 0m);
        _cancelledInSap.Add(93446);

        _bellFails = true;
        Assert.Equal(0, await CheckAsync());
        Assert.Empty(_emails);

        _bellFails = false;
        Assert.Equal(1, await CheckAsync());
        Assert.Single(_bell);
    }

    [Fact]
    public async Task Only_posted_payments_inside_the_window_are_asked_about()
    {
        Given("CIS006", new DateTime(2026, 9, 1), 90000, 100m, 0m);
        Given("CIS006", new DateTime(2026, 12, 16), null, 100m, 0m, DailyIncomingPaymentStatus.Pending);
        _cancelledInSap.Add(90000);

        Assert.Equal(0, await CheckAsync());
        Assert.Empty(_reads);
        Assert.Empty(_bell);
    }

    [Fact]
    public async Task The_list_shows_it_as_cancelled_and_not_as_posted()
    {
        Given("CIS006", new DateTime(2026, 12, 7), 93446, 100m, 0m);
        Given("CIS006", new DateTime(2026, 12, 8), 93499, 200m, 0m);
        _cancelledInSap.Add(93446);
        await CheckAsync();

        Assert.Equal(["Posted", "Cancelled"], (await ListAsync(null)).Select(p => p.Status));
        Assert.Equal(93446, Assert.Single(await ListAsync("Cancelled")).SapDocNum);
        Assert.Equal(93499, Assert.Single(await ListAsync("Posted")).SapDocNum);
        Assert.True(new GetDailyIncomingPaymentsValidator().Validate(Query("Cancelled")).IsValid);
    }

    private static GetDailyIncomingPaymentsQuery Query(string? status) =>
        new(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31), null, status);

    private async Task<List<DailyIncomingPaymentSummaryDto>> ListAsync(string? status)
    {
        await using var context = NewContext();
        return (await new GetDailyIncomingPaymentsHandler(context).Handle(Query(status), default)).Value;
    }

    private async Task<int> CheckAsync()
    {
        await using var context = NewContext();
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            Assert.Equal(nameof(ISAPServiceLayerClient.GetCancelledIncomingPaymentDocEntriesAsync), method.Name);
            _reads.Add(((DateTime)args![1]!, (DateTime)args[2]!));
            return Task.FromResult(_cancelledInSap.ToList());
        });
        var bell = StubProxy.For<INotificationService>((_, args) =>
        {
            if (_bellFails)
            {
                throw new InvalidOperationException("The bell is down.");
            }

            _bell.Add((CreateNotificationRequest)args![0]!);
            return Task.FromResult(new NotificationDto());
        });
        var email = StubProxy.For<IEmailService>((_, args) =>
        {
            _emails.Add((SendEmailRequest)args![0]!);
            return Task.FromResult(1);
        });

        return await new CancelledDailyPaymentMonitor(
            context,
            sap,
            new SapCircuitBreakerState(Options.Create(new SAPSettings())),
            bell,
            email,
            Options.Create(new DesktopSalePostingSettings()),
            Options.Create(new SystemHealthAlertSettings { AlertRecipients = ["fallback@example.com"] }),
            NullLogger<CancelledDailyPaymentMonitor>.Instance).CheckAsync(Now);
    }

    private void Given(
        string cardCode,
        DateTime day,
        int? docNum,
        decimal cash,
        decimal transfer,
        DailyIncomingPaymentStatus status = DailyIncomingPaymentStatus.Posted,
        string method = DailyIncomingPaymentEntity.AllMethods)
    {
        using var context = NewContext();
        context.DailyIncomingPayments.Add(new DailyIncomingPaymentEntity
        {
            CardCode = cardCode,
            PaymentDate = day,
            Method = method,
            Reference = $"DAYPAY-{day:yyyyMMdd}-{cardCode}",
            Status = status,
            CashSum = cash,
            TransferSum = transfer,
            SapDocEntry = docNum,
            SapDocNum = docNum,
            Lines = [new DailyIncomingPaymentLineEntity { InvoiceDocEntry = 1, CashAmount = cash, TransferAmount = transfer }]
        });
        context.SaveChanges();
    }

    private ApplicationDbContext NewContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
}
