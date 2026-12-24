using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.Notifications;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Covers the sweep that signs the sales stored unsigned.
///
/// Vending raises an invoice against a cart vendor, prints nothing, and has nobody waiting at a
/// counter, so its sale is stored Pending and fiscalised moments later. That makes this sweep
/// load-bearing rather than an optimisation: nothing else moves a sale out of Pending, and the SAP
/// posting service only takes sales that have fiscalised — so a vending sale this misses is signed by
/// nobody and invoiced by nobody, indefinitely and with nothing logged.
///
/// The retry rules are the delicate part. Every attempt here is a submission to ZIMRA, and a duplicate
/// fiscal receipt cannot be withdrawn.
/// </summary>
public sealed class DesktopSaleFiscalisationSweepTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public DesktopSaleFiscalisationSweepTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(_connection)
                .Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private DesktopSaleEntity Seed(
        string externalReference,
        string sourceSystem = SaleSourceSystems.Vending,
        DesktopSaleFiscalizationStatus status = DesktopSaleFiscalizationStatus.Pending,
        int attempts = 0,
        bool requiresReconciliation = false,
        DateTime? unresolvedAt = null)
    {
        var sale = new DesktopSaleEntity
        {
            ExternalReferenceId = externalReference,
            SourceSystem = sourceSystem,
            CardCode = "VEND-BP",
            DocDate = DateTime.UtcNow.Date,
            WarehouseCode = "VAN008",
            Currency = "USD",
            TotalAmount = 25m,
            AmountPaid = 25m,
            PaymentMethod = TenderTypes.Cash,
            FiscalizationStatus = status,
            FiscalizationAttempts = attempts,
            FiscalizationRequiresReconciliation = requiresReconciliation,
            FiscalizationUnresolvedAtUtc = unresolvedAt,
            ConsolidationStatus = DesktopSaleConsolidationStatus.Pending,
            CreatedAt = DateTime.UtcNow,
        };

        _context.DesktopSales.Add(sale);
        return sale;
    }

    private int _notifications;

    private Task<int> Notified()
    {
        _notifications++;
        return Task.FromResult(0);
    }

    private static FiscalizationResult Unresolved() => new()
    {
        Success = false,
        Message = "The fiscal outcome is unresolved.",
        RequiresReconciliation = true
    };

    private static FiscalizationResult Blocked() => new()
    {
        Success = false,
        Message = "All configured devices failed to fiscalise: Device 46669: UNCONFIRMED_SUBMISSION_BLOCKED: ...",
        DeviceBlocked = true
    };

    /// <summary>Puts every blocked sale past the wait, as if the minutes had gone by.</summary>
    private async Task LetTheBlockedWaitPassAsync()
    {
        _context.ChangeTracker.Clear();
        foreach (var sale in await _context.DesktopSales.Where(s => s.FiscalizationBlockedAtUtc != null).ToListAsync())
        {
            sale.FiscalizationBlockedAtUtc = sale.FiscalizationBlockedAtUtc!.Value
                .AddMinutes(-new DesktopSalePostingSettings().BlockedFiscalRetryMinutes - 1);
        }

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private static DateTime PastTheWait() =>
        DateTime.UtcNow.AddMinutes(-new DesktopSalePostingSettings().UnresolvedFiscalRetryMinutes - 1);

    private DesktopSaleFiscaliser BuildFiscaliser(
        Func<FiscalizationResult> respond,
        int callBudget = 50,
        Func<FiscalizationResult?>? existingReceipt = null)
    {
        var calls = 0;

        var fiscalisation = StubProxy.For<IFiscalizationService>((method, _) => method.Name switch
        {
            nameof(IFiscalizationService.FindPreSapReceiptAsync) =>
                (object)Task.FromResult<FiscalizationResult?>(existingReceipt?.Invoke()),

            nameof(IFiscalizationService.FiscalizePreSapInvoiceAsync) =>
                ++calls <= callBudget
                    ? Task.FromResult(respond())
                    : throw new InvalidOperationException($"The platform was called more than {callBudget} time(s)."),

            _ => throw new InvalidOperationException($"IFiscalizationService.{method.Name} was not expected.")
        });

        var notifications = StubProxy.For<INotificationService>((method, _) => method.Name switch
        {
            nameof(INotificationService.CreateNotificationAsync) => Notified(),
            _ => throw new InvalidOperationException($"INotificationService.{method.Name} was not expected.")
        });

        return new DesktopSaleFiscaliser(
            fiscalisation,
            notifications,
            Options.Create(new TaxSettings()),
            NoFiscalPrintFormChoices.Instance, NullLogger<DesktopSaleFiscaliser>.Instance);
    }

    private DesktopSaleFiscalisationSweep BuildSweep(
        Func<FiscalizationResult> respond,
        int callBudget = 50,
        Func<FiscalizationResult?>? existingReceipt = null,
        DesktopSalePostingSettings? settings = null)
    {
        // The pre-submission lookup answering null means "the platform positively has no receipt for
        // this sale", which is what lets the submission proceed.
        return new DesktopSaleFiscalisationSweep(
            _context,
            BuildFiscaliser(respond, callBudget, existingReceipt),
            Options.Create(settings ?? new DesktopSalePostingSettings()),
            NullLogger<DesktopSaleFiscalisationSweep>.Instance);
    }

    private static FiscalizationResult Signed() => new()
    {
        Success = true,
        ReceiptGlobalNo = "771",
        DeviceSerial = "DEV-1",
        QRCode = "qr",
        VerificationCode = "vc",
        FiscalDayNo = "12"
    };

    [Fact]
    public async Task A_pending_vending_sale_is_signed_and_becomes_postable()
    {
        Seed("VEND-20260813-0001");
        await _context.SaveChangesAsync();

        var result = await BuildSweep(Signed).FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);

        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Success, sale.FiscalizationStatus);
        Assert.Equal("771", sale.FiscalReceiptNumber);
        // The handoff: the posting service only takes Success or Skipped, so this is what makes a
        // vending sale reach SAP at all.
        Assert.Equal(1, sale.FiscalizationAttempts);
        // And the time it became postable, which keeps a late-signed sale inside the posting window.
        Assert.NotNull(sale.FiscalisedAtUtc);
        Assert.InRange(sale.FiscalisedAtUtc!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
    }

    [Fact]
    public async Task An_unresolved_sale_is_not_asked_about_again_before_the_wait_is_over()
    {
        Seed("VEND-20260813-0002", status: DesktopSaleFiscalizationStatus.Failed, attempts: 1,
            requiresReconciliation: true, unresolvedAt: DateTime.UtcNow.AddMinutes(-1));
        await _context.SaveChangesAsync();

        // callBudget 0 — any call to the platform fails the test.
        var result = await BuildSweep(Signed, callBudget: 0)
            .FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(0, result.Total);
    }

    /// <summary>
    /// The reported case: KEF-FAC-20261219-42E113C1E3EF got no answer from ZIMRA, the platform released it
    /// 12 minutes later, and nothing here ever asked again, so it reached SAP four days late.
    /// </summary>
    [Fact]
    public async Task An_unresolved_sale_the_platform_has_released_is_signed_after_the_wait()
    {
        Seed("TILL-20261219-0001", SaleSourceSystems.ShopTill, DesktopSaleFiscalizationStatus.Failed,
            attempts: 1, requiresReconciliation: true, unresolvedAt: PastTheWait());
        await _context.SaveChangesAsync();

        var lookups = 0;
        var result = await BuildSweep(Signed, existingReceipt: () => { lookups++; return null; })
            .FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);
        Assert.Equal(1, lookups); // asked before anything was sent

        _context.ChangeTracker.Clear();
        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Success, sale.FiscalizationStatus);
        Assert.False(sale.FiscalizationRequiresReconciliation);
        Assert.Null(DesktopSalePostEligibility.Refusal(sale));
    }

    [Fact]
    public async Task An_unresolved_sale_ZIMRA_turned_out_to_hold_is_adopted_not_signed_again()
    {
        Seed("TILL-20261219-0002", SaleSourceSystems.ShopTill, DesktopSaleFiscalizationStatus.Failed,
            attempts: 1, requiresReconciliation: true, unresolvedAt: PastTheWait());
        await _context.SaveChangesAsync();

        var result = await BuildSweep(
                Signed,
                callBudget: 0,
                existingReceipt: () => new FiscalizationResult { Success = true, ReceiptGlobalNo = "34099" })
            .FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);
        Assert.Equal("34099", (await _context.DesktopSales.SingleAsync()).FiscalReceiptNumber);
    }

    [Fact]
    public async Task A_sale_the_platform_still_refuses_waits_again_without_spending_an_attempt_or_notifying()
    {
        Seed("TILL-20261219-0003", SaleSourceSystems.ShopTill, DesktopSaleFiscalizationStatus.Failed,
            attempts: 1, requiresReconciliation: true, unresolvedAt: PastTheWait());
        await _context.SaveChangesAsync();

        await BuildSweep(Unresolved).FiscalisePendingSalesAsync(CancellationToken.None);

        _context.ChangeTracker.Clear();
        var sale = await _context.DesktopSales.SingleAsync();
        Assert.True(sale.FiscalizationRequiresReconciliation);
        Assert.Equal(1, sale.FiscalizationAttempts);
        Assert.InRange(sale.FiscalizationUnresolvedAtUtc!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        Assert.Equal(0, _notifications);

        _context.ChangeTracker.Clear();
        var second = await BuildSweep(Signed, callBudget: 0).FiscalisePendingSalesAsync(CancellationToken.None);
        Assert.Equal(0, second.Total);
    }

    [Fact]
    public async Task Unresolved_sales_are_left_for_a_person_when_the_wait_is_switched_off()
    {
        Seed("VEND-20261219-0004", status: DesktopSaleFiscalizationStatus.Failed, attempts: 1,
            requiresReconciliation: true);
        await _context.SaveChangesAsync();

        var result = await BuildSweep(
                Signed, callBudget: 0,
                settings: new DesktopSalePostingSettings { UnresolvedFiscalRetryMinutes = 0 })
            .FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task A_reconciliation_verdict_is_recorded_and_notified_once_and_the_next_pass_leaves_it_alone()
    {
        Seed("VEND-20260813-0003");
        await _context.SaveChangesAsync();

        var sweep = BuildSweep(() => new FiscalizationResult
        {
            Success = false,
            Message = "The platform did not answer.",
            RequiresReconciliation = true
        });

        await sweep.FiscalisePendingSalesAsync(CancellationToken.None);

        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Failed, sale.FiscalizationStatus);
        Assert.True(sale.FiscalizationRequiresReconciliation);
        Assert.NotNull(sale.FiscalizationUnresolvedAtUtc);
        Assert.Equal(1, sale.FiscalizationAttempts);
        Assert.Equal(1, _notifications);

        // And the next pass leaves it alone: the budget of 0 means any further call fails the test.
        _context.ChangeTracker.Clear();
        var second = await BuildSweep(Signed, callBudget: 0)
            .FiscalisePendingSalesAsync(CancellationToken.None);
        Assert.Equal(0, second.Total);
    }

    /// <summary>
    /// A device that does not answer at all is the same device for every sale in the batch, so the
    /// pass stops at the first. It used to ask again for each of them, each lookup waiting out the full
    /// timeout.
    /// </summary>
    [Fact]
    public async Task A_device_that_does_not_answer_stops_the_pass_at_the_first_sale()
    {
        for (var n = 1; n <= 3; n++)
        {
            Seed($"VEND-20260927-000{n}", status: DesktopSaleFiscalizationStatus.Failed, attempts: 1);
        }
        await _context.SaveChangesAsync();

        var lookups = 0;
        var result = await BuildSweep(
                Signed,
                callBudget: 0,
                existingReceipt: () =>
                {
                    lookups++;
                    throw new InvalidOperationException(
                        "The platform could not be asked.",
                        new HttpRequestException("No connection could be made because the target machine actively refused it."));
                })
            .FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, lookups);
        Assert.Equal(1, result.Failed);
    }

    /// <summary>A device that answered, however unhelpfully, only holds up the sale it was asked about.</summary>
    [Fact]
    public async Task A_device_that_answers_busy_holds_up_only_that_sale()
    {
        for (var n = 1; n <= 3; n++)
        {
            Seed($"VEND-20260927-001{n}", status: DesktopSaleFiscalizationStatus.Failed, attempts: 1);
        }
        await _context.SaveChangesAsync();

        var lookups = 0;
        var result = await BuildSweep(
                Signed,
                callBudget: 0,
                existingReceipt: () =>
                {
                    lookups++;
                    throw new InvalidOperationException(
                        "The platform did not say whether it already holds this receipt.");
                })
            .FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(3, lookups);
        Assert.Equal(3, result.Failed);
    }

    [Fact]
    public async Task An_unresolved_sale_is_asked_about_even_when_its_attempts_are_spent()
    {
        // The budget rations submissions. Asking whether an open question has been settled is not one.
        Seed("VEND-20260919-0005", status: DesktopSaleFiscalizationStatus.Failed,
            attempts: new DesktopSalePostingSettings().MaxFiscalisationAttempts, requiresReconciliation: true,
            unresolvedAt: PastTheWait());
        await _context.SaveChangesAsync();

        var result = await BuildSweep(Signed).FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);
    }

    [Fact]
    public async Task A_sale_that_has_run_out_of_attempts_is_left_for_a_human()
    {
        Seed("VEND-20260813-0004", attempts: new DesktopSalePostingSettings().MaxFiscalisationAttempts);
        await _context.SaveChangesAsync();

        var result = await BuildSweep(Signed, callBudget: 0).FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task An_ordinary_failure_stays_pending_and_is_retried()
    {
        Seed("VEND-20260813-0005");
        await _context.SaveChangesAsync();

        await BuildSweep(() => new FiscalizationResult { Success = false, Message = "network" })
            .FiscalisePendingSalesAsync(CancellationToken.None);

        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Failed, sale.FiscalizationStatus);
        Assert.False(sale.FiscalizationRequiresReconciliation);
        Assert.Equal(1, sale.FiscalizationAttempts);
    }

    /// <summary>
    /// The reported case: on 2026-12-23 both devices were blocked for 12 minutes, and sales made meanwhile spent
    /// all five attempts in under three and waited for a person.
    /// </summary>
    [Theory]
    [InlineData(SaleSourceSystems.Vending, DesktopSaleFiscalizationStatus.Pending)]
    [InlineData(SaleSourceSystems.ShopTill, DesktopSaleFiscalizationStatus.Failed)]
    public async Task A_block_that_outlasts_the_attempt_budget_spends_none_of_it_and_the_sale_is_signed_once_it_clears(
        string source, DesktopSaleFiscalizationStatus status)
    {
        Seed("KEF-20261223-0001", source, status);
        await _context.SaveChangesAsync();

        var budget = new DesktopSalePostingSettings().MaxFiscalisationAttempts;
        for (var pass = 0; pass < budget + 3; pass++)
        {
            var refused = await BuildSweep(Blocked).FiscalisePendingSalesAsync(CancellationToken.None);
            Assert.Equal(1, refused.Failed);
            await LetTheBlockedWaitPassAsync();
        }

        var blocked = await _context.DesktopSales.AsNoTracking().SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Failed, blocked.FiscalizationStatus);
        Assert.Equal(0, blocked.FiscalizationAttempts);
        Assert.Equal(1, _notifications); // the first refusal only

        var lookups = 0;
        var result = await BuildSweep(Signed, existingReceipt: () => { lookups++; return null; })
            .FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);
        Assert.Equal(1, lookups); // still asked first, though no attempt was ever counted

        _context.ChangeTracker.Clear();
        var signed = await _context.DesktopSales.SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Success, signed.FiscalizationStatus);
        Assert.Null(signed.FiscalizationBlockedAtUtc);
        Assert.Null(DesktopSalePostEligibility.Refusal(signed));
    }

    [Fact]
    public async Task A_real_rejection_still_stops_at_the_attempt_budget()
    {
        Seed("VEND-20261223-0002");
        await _context.SaveChangesAsync();

        var budget = new DesktopSalePostingSettings().MaxFiscalisationAttempts;
        var submissions = 0;
        for (var pass = 0; pass < budget + 3; pass++)
        {
            await BuildSweep(() =>
                {
                    submissions++;
                    return new FiscalizationResult { Success = false, Message = "RCPT025: invalid tax", ErrorCode = "RCPT025" };
                })
                .FiscalisePendingSalesAsync(CancellationToken.None);
            _context.ChangeTracker.Clear();
        }

        Assert.Equal(budget, submissions);
        Assert.Equal(budget, (await _context.DesktopSales.SingleAsync()).FiscalizationAttempts);
    }

    [Fact]
    public async Task A_rejection_after_a_block_counts_and_is_notified()
    {
        Seed("VEND-20261223-0003");
        await _context.SaveChangesAsync();

        await BuildSweep(Blocked).FiscalisePendingSalesAsync(CancellationToken.None);
        await LetTheBlockedWaitPassAsync();
        await BuildSweep(() => new FiscalizationResult { Success = false, Message = "RCPT025: invalid tax" })
            .FiscalisePendingSalesAsync(CancellationToken.None);

        _context.ChangeTracker.Clear();
        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(1, sale.FiscalizationAttempts);
        Assert.Null(sale.FiscalizationBlockedAtUtc);
        Assert.Equal(2, _notifications);
    }

    [Fact]
    public async Task A_blocked_device_is_offered_one_sale_and_then_nothing_until_the_wait_is_over()
    {
        for (var n = 1; n <= 3; n++)
        {
            Seed($"VEND-20261223-001{n}");
        }
        await _context.SaveChangesAsync();

        // One submission allowed for all three sales.
        var first = await BuildSweep(Blocked, callBudget: 1).FiscalisePendingSalesAsync(CancellationToken.None);
        Assert.Equal(1, first.Total);

        _context.ChangeTracker.Clear();
        var during = await BuildSweep(Signed, callBudget: 0).FiscalisePendingSalesAsync(CancellationToken.None);
        Assert.Equal(0, during.Total);

        // Another sale takes its turn, so one that is always refused cannot hold up the rest.
        await LetTheBlockedWaitPassAsync();
        await BuildSweep(Blocked, callBudget: 1).FiscalisePendingSalesAsync(CancellationToken.None);
        _context.ChangeTracker.Clear();
        Assert.Equal(2, await _context.DesktopSales.CountAsync(s => s.FiscalizationBlockedAtUtc != null));

        await LetTheBlockedWaitPassAsync();
        var after = await BuildSweep(Signed).FiscalisePendingSalesAsync(CancellationToken.None);
        Assert.Equal(3, after.Fiscalised);
    }

    [Fact]
    public async Task An_unresolved_sale_with_no_attempts_left_that_then_meets_a_block_is_not_stranded()
    {
        Seed("TILL-20261223-0004", SaleSourceSystems.ShopTill, DesktopSaleFiscalizationStatus.Failed,
            attempts: new DesktopSalePostingSettings().MaxFiscalisationAttempts, requiresReconciliation: true,
            unresolvedAt: PastTheWait());
        await _context.SaveChangesAsync();

        await BuildSweep(Blocked).FiscalisePendingSalesAsync(CancellationToken.None);
        await LetTheBlockedWaitPassAsync();
        var result = await BuildSweep(Signed).FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);
    }

    [Fact]
    public async Task A_sale_that_has_already_been_signed_is_not_signed_again()
    {
        Seed("VEND-20260813-0006", status: DesktopSaleFiscalizationStatus.Success);
        Seed("VEND-20260813-0007", status: DesktopSaleFiscalizationStatus.Skipped);
        await _context.SaveChangesAsync();

        var result = await BuildSweep(Signed, callBudget: 0).FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task A_shop_till_sale_its_own_request_is_still_fiscalising_is_not_swept()
    {
        // The one that matters most. A till sale is committed Pending and stays Pending for the whole
        // ZIMRA round trip it is making inline, so if the sweep claimed it in that window it would submit
        // the same receipt while the request still had it in flight.
        Seed("TILL-20260813-0001", sourceSystem: SaleSourceSystems.ShopTill);
        await _context.SaveChangesAsync();

        var result = await BuildSweep(Signed, callBudget: 0).FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task A_shop_till_sale_that_failed_at_the_counter_is_recovered()
    {
        // The reported case: KEF-FAC-20260914-8DFB97306920 failed inline and sat "Fiscal Failed" with
        // nothing to retry it and nothing to invoice it, because the posting job takes fiscalised sales only.
        var sale = Seed("TILL-20260914-0002", sourceSystem: SaleSourceSystems.ShopTill,
            status: DesktopSaleFiscalizationStatus.Failed, attempts: 1);
        sale.FiscalError = "Init error -1";
        await _context.SaveChangesAsync();

        var lookups = 0;
        var result = await BuildSweep(Signed, existingReceipt: () => { lookups++; return null; })
            .FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);
        Assert.Equal(1, lookups); // the device was asked before anything was sent

        _context.ChangeTracker.Clear();
        var stored = await _context.DesktopSales.SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Success, stored.FiscalizationStatus);
        Assert.Equal("771", stored.FiscalReceiptNumber);
        Assert.Equal("qr", stored.FiscalQRCode);
        Assert.Null(stored.FiscalError);
        Assert.Null(DesktopSalePostEligibility.Refusal(stored)); // and it can now reach SAP
    }

    [Fact]
    public async Task A_shop_till_sale_whose_request_died_is_finished_by_asking_the_device_first()
    {
        // Pending well past the request window, and the attempt counter reads zero because the request
        // never saved it. The counter cannot be trusted to say no attempt reached the device.
        var sale = Seed("TILL-20260914-0003", sourceSystem: SaleSourceSystems.ShopTill);
        sale.CreatedAt = DateTime.UtcNow - DesktopSaleFiscalisationRetry.InlineRequestWindow - TimeSpan.FromMinutes(1);
        await _context.SaveChangesAsync();

        var sweep = BuildSweep(
            Signed,
            callBudget: 0, // any submission fails the test
            existingReceipt: () => new FiscalizationResult
            {
                Success = true,
                ReceiptGlobalNo = "216500",
                QRCode = "https://fdms.zimra.co.zw/0000022862",
                VerificationCode = "ABCD1234",
                DeviceSerial = "8DE6996C0188"
            });

        var result = await sweep.FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);
        var stored = await _context.DesktopSales.SingleAsync();
        Assert.Equal("216500", stored.FiscalReceiptNumber);
        // Adopted with what a reprint needs, not just the number.
        Assert.Equal("https://fdms.zimra.co.zw/0000022862", stored.FiscalQRCode);
        Assert.Equal("ABCD1234", stored.FiscalVerificationCode);
        Assert.Equal("8DE6996C0188", stored.FiscalDeviceNumber);
    }

    [Fact]
    public async Task A_failed_vending_sale_is_retried()
    {
        // A failure sets Failed, so selecting on Pending alone made one transient error terminal: the
        // sale was never signed, never invoiced, and the attempt budget was unreachable.
        Seed("VEND-20260813-0008", status: DesktopSaleFiscalizationStatus.Failed, attempts: 1);
        await _context.SaveChangesAsync();

        var result = await BuildSweep(Signed).FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);
        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Success, sale.FiscalizationStatus);
    }

    [Fact]
    public async Task A_receipt_an_earlier_attempt_already_signed_is_adopted_not_signed_again()
    {
        // The window the retry itself opens: an attempt reached the platform and its outcome never
        // reached us, so the row still looks unsigned. Submitting again would sign a second receipt.
        Seed("VEND-20260813-0009", attempts: 1);
        await _context.SaveChangesAsync();

        var sweep = BuildSweep(
            Signed,
            callBudget: 0, // any submission fails the test
            existingReceipt: () => new FiscalizationResult
            {
                Success = true,
                ReceiptGlobalNo = "812",
                FiscalDayNo = "12"
            });

        var result = await sweep.FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Fiscalised);
        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Success, sale.FiscalizationStatus);
        Assert.Equal("812", sale.FiscalReceiptNumber);
    }

    [Fact]
    public async Task A_sale_is_left_alone_when_the_platform_cannot_be_asked_whether_it_signed()
    {
        // "I could not check" must never be read as "there is nothing there" — that is exactly how the
        // duplicate gets signed. The sale is left untouched for the next pass, and the failed lookup
        // does not spend an attempt.
        Seed("VEND-20260813-0010", attempts: 1);
        await _context.SaveChangesAsync();

        var sweep = BuildSweep(
            Signed,
            callBudget: 0,
            existingReceipt: () => throw new InvalidOperationException("the platform is unreachable"));

        var result = await sweep.FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(1, result.Failed);
        _context.ChangeTracker.Clear();

        var sale = await _context.DesktopSales.SingleAsync();
        Assert.Equal(DesktopSaleFiscalizationStatus.Pending, sale.FiscalizationStatus);
        Assert.Equal(1, sale.FiscalizationAttempts);
    }

    [Fact]
    public async Task A_van_sale_is_left_to_its_own_route_on_the_platform()
    {
        // Under the in-house platform a van sale is signed on the handset, not by this sweep. Offering
        // one to the platform here would submit a receipt that already exists.
        Seed("VAN-20260813-0001", sourceSystem: SaleSourceSystems.VanSales);
        await _context.SaveChangesAsync();

        var result = await BuildSweep(
                Signed, callBudget: 0)
            .FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task An_online_van_sale_row_is_never_swept()
    {
        // KefalosVanSalesOnline rows carry a receipt, not a sale: the sale is already an SAP invoice,
        // fiscalised in the request that made it. Sweeping one would fiscalise that invoice twice.
        Seed("VAN-ONLINE-0001", sourceSystem: SaleSourceSystems.VanSalesOnline);
        await _context.SaveChangesAsync();

        var result = await BuildSweep(Signed, callBudget: 0).FiscalisePendingSalesAsync(CancellationToken.None);

        Assert.Equal(0, result.Total);
    }

    [Fact]
    public void Only_vending_defers_its_fiscalisation()
    {
        // A shop till fiscalises in the request, because the receipt has to print before the customer
        // walks away. Deferring it would hand over an unsigned receipt.
        Assert.True(SaleSourceSystems.FiscalisesInBackground(SaleSourceSystems.Vending));
        Assert.False(SaleSourceSystems.FiscalisesInBackground(SaleSourceSystems.ShopTill));
        Assert.False(SaleSourceSystems.FiscalisesInBackground(SaleSourceSystems.VanSales));
        Assert.False(SaleSourceSystems.FiscalisesInBackground(null));
    }
}
