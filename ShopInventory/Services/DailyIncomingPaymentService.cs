using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Sap;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Services;

/// <summary>
/// Posts one incoming payment per business partner per day, settling every till, vending, van and older
/// desktop app invoice posted before the cut-off. No invoice gets a payment of its own.
/// </summary>
/// <remarks>
/// <para>
/// There are two runs, each with its own cut-off: shops at 17:00 and vans at 20:00, because van invoices
/// post at 18:00 with a mop-up at 19:30. Which run pays a partner is set on its
/// <see cref="IncomingPaymentGlMappingEntity"/>. Every pass does both runs.
/// </para>
/// <para>
/// A run works on the most recent cut-off that has passed. At 17:00 or later that is today's. Before
/// 17:00 it is yesterday's, so a pass the next morning finishes what an outage stopped the evening
/// before. Invoices posted after the cut-off belong to the next day.
/// </para>
/// <para>
/// A pass does four things, in this order:
/// <list type="number">
/// <item>Asks SAP about payments whose post was sent and never answered.</item>
/// <item>Hands back the invoices of an earlier day's payment that never reached SAP, so today's picks them up.</item>
/// <item>Creates the day's payment for each switched-on partner that has none yet, claiming its invoices.
/// A partner is switched on by its active <see cref="IncomingPaymentGlMappingEntity"/>; any other partner's
/// invoices are left open. So are a switched-on partner's invoices dated before
/// <see cref="IncomingPaymentGlMappingEntity.PaysFrom"/>, the day it was switched on.</item>
/// <item>Posts the day's payments that have not posted, to the partner's mapped G/L accounts. A payment
/// whose partner was switched off after it was claimed is held, never posted to SAP's default account.</item>
/// <item>Emails the people who receive the cash for each payment that has posted.</item>
/// </list>
/// </para>
/// <para>
/// SAP has no idempotency for a payment, so the ordering is the guarantee. Invoices are claimed before
/// anything is sent, and the post marker is committed before the request goes out. SAP is asked for the
/// payment's reference before every send. An invoice is handed back only once SAP has shown the payment
/// does not exist.
/// </para>
/// </remarks>
public sealed class DailyIncomingPaymentService(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    SapCircuitBreakerState circuitState,
    IOptions<DesktopSalePostingSettings> settings,
    IEmailService emailService,
    ILogger<DailyIncomingPaymentService> logger,
    IOptions<SapAvailabilitySettings>? availabilitySettings = null)
{
    private const int MaxErrorLength = 2000;

    /// <summary>
    /// How long after posting the email is still worth sending. Stops a first deploy, or a long email
    /// outage, from mailing old days.
    /// </summary>
    private static readonly TimeSpan EmailWindow = TimeSpan.FromDays(2);

    /// <summary>The till, vending and van sales that are paid by the day's payment.</summary>
    private static readonly string[] PaidSources =
        [.. SaleSourceSystems.PostedByDesktopSaleJob, SaleSourceSystems.VanSales];

    /// <summary>The claims that hold an invoice. A released or empty payment holds nothing.</summary>
    private static readonly DailyIncomingPaymentStatus[] ClaimingStatuses =
    [
        DailyIncomingPaymentStatus.Pending,
        DailyIncomingPaymentStatus.Unresolved,
        DailyIncomingPaymentStatus.Posted
    ];

    public async Task<DailyIncomingPaymentRunResult> RunAsync(
        DateTime utcNow,
        CancellationToken cancellationToken = default)
    {
        var result = new DailyIncomingPaymentRunResult();

        if (circuitState.ShouldHoldBackWork(out var holdBackReason))
        {
            logger.LogInformation("Skipping the daily incoming payment pass: {Reason}.", holdBackReason);
            return result;
        }

        var mappings = await context.IncomingPaymentGlMappings
            .AsNoTracking()
            .ToDictionaryAsync(mapping => mapping.CardCode, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var vanPartners = mappings.Values
            .Where(mapping => mapping.Run == DailyPaymentRun.Vans)
            .Select(mapping => mapping.CardCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Each partner is switched on or off on its own. An off partner's invoices are not claimed, so they
        // stay open in SAP for finance, exactly as before the daily payment existed.
        var enabledPartners = mappings.Values
            .Where(mapping => mapping.IsActive)
            .Select(mapping => mapping.CardCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The day each partner was switched on. Its invoices from before then were settled by its cashier,
        // sometimes as a receipt on account that the balance check cannot see, so they are never claimed.
        var paysFrom = mappings.Values
            .Where(mapping => mapping.IsActive && mapping.PaysFrom is not null)
            .ToDictionary(mapping => mapping.CardCode, mapping => mapping.PaysFrom!.Value.Date, StringComparer.OrdinalIgnoreCase);

        await ResolveUnresolvedAsync(utcNow, result, cancellationToken);

        foreach (var run in new[] { DailyPaymentRun.Shops, DailyPaymentRun.Vans })
        {
            var time = run == DailyPaymentRun.Vans
                ? ParseTime(settings.Value.VanDailyPaymentTimeCAT, new TimeSpan(20, 0, 0))
                : ParseTime(settings.Value.DailyPaymentTimeCAT, new TimeSpan(17, 0, 0));
            var (paymentDate, cutoffUtc) = PeriodFor(utcNow, time, QuartzConfiguration.CatTimeZone);
            var scope = new RunScope(run, vanPartners, enabledPartners, paysFrom);

            if (run == DailyPaymentRun.Shops)
            {
                result.PaymentDate = paymentDate;
            }
            else
            {
                result.VanPaymentDate = paymentDate;
            }

            await ReleaseEarlierDaysAsync(paymentDate, scope, result);
            await CreatePaymentsAsync(paymentDate, cutoffUtc, scope, utcNow, result, cancellationToken);
            await PostDuePaymentsAsync(paymentDate, scope, mappings, utcNow, result, cancellationToken);
        }

        await SendEmailsAsync(mappings, utcNow, result, cancellationToken);

        if (result.HasWork)
        {
            logger.LogInformation(
                "Daily incoming payments for {PaymentDate:yyyy-MM-dd} (vans {VanPaymentDate:yyyy-MM-dd}): {Created} created, "
                + "{Posted} posted, {Adopted} already in SAP, {NothingToPay} with nothing left to pay, {Unresolved} unresolved, "
                + "{Released} released, {Held} held for a G/L mapping, {Failed} failed, {Emailed} emailed.",
                result.PaymentDate, result.VanPaymentDate, result.Created, result.Posted, result.Adopted, result.NothingToPay,
                result.Unresolved, result.Released, result.Held, result.Failed, result.Emailed);
        }

        return result;
    }

    /// <summary>Which partners a run pays: a van run pays the van-mapped partners, a shop run every other.</summary>
    /// <param name="Run">Which daily run this scope belongs to.</param>
    /// <param name="VanPartners">The card codes mapped to a van; they belong to the van run and every other partner to the shop run.</param>
    /// <param name="EnabledPartners">The partners whose daily payment is switched on.</param>
    /// <param name="PaysFrom">The first trading day each switched-on partner is paid for, where one is set.</param>
    private sealed record RunScope(
        DailyPaymentRun Run,
        IReadOnlySet<string> VanPartners,
        IReadOnlySet<string> EnabledPartners,
        IReadOnlyDictionary<string, DateTime> PaysFrom)
    {
        /// <summary>Whether the partner belongs to this run, switched on or not.</summary>
        public bool Includes(string? cardCode) =>
            (Run == DailyPaymentRun.Vans) == VanPartners.Contains(cardCode ?? string.Empty);

        /// <summary>Whether this run claims the partner's invoices: it belongs to the run and is switched on.</summary>
        public bool Claims(string? cardCode) =>
            Includes(cardCode) && EnabledPartners.Contains(cardCode ?? string.Empty);

        /// <summary>
        /// Whether this run claims an invoice of the partner's dated <paramref name="tradingDay"/>: the
        /// partner is claimed, and the day is not before it was switched on.
        /// </summary>
        public bool Claims(string? cardCode, DateTime tradingDay) =>
            Claims(cardCode)
            && (!PaysFrom.TryGetValue(cardCode ?? string.Empty, out var from) || tradingDay.Date >= from);
    }

    /// <summary>
    /// The trading day a pass at <paramref name="utcNow"/> settles, and its cut-off as an instant.
    /// </summary>
    internal static (DateTime PaymentDate, DateTime CutoffUtc) PeriodFor(
        DateTime utcNow,
        TimeSpan paymentTime,
        TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone);
        var cutoffLocal = local.Date + paymentTime;

        if (local < cutoffLocal)
        {
            cutoffLocal = cutoffLocal.AddDays(-1);
        }

        var cutoffUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(cutoffLocal, DateTimeKind.Unspecified), zone);

        return (DateTime.SpecifyKind(cutoffLocal.Date, DateTimeKind.Unspecified), cutoffUtc);
    }

    private static TimeSpan ParseTime(string? value, TimeSpan fallback) =>
        TimeSpan.TryParse(value, out var time) ? time : fallback;

    // ---- 1. Sent, never answered ------------------------------------------------------------------

    private async Task ResolveUnresolvedAsync(
        DateTime utcNow,
        DailyIncomingPaymentRunResult result,
        CancellationToken cancellationToken)
    {
        var unresolved = await context.DailyIncomingPayments
            .Include(payment => payment.Lines)
            .Where(payment => payment.Status == DailyIncomingPaymentStatus.Unresolved)
            .OrderBy(payment => payment.Id)
            .ToListAsync(cancellationToken);

        var grace = TimeSpan.FromMinutes(Math.Max(0, settings.Value.UnresolvedPostGraceMinutes));

        foreach (var payment in unresolved)
        {
            IncomingPayment? found;
            try
            {
                found = await FindInSapAsync(payment, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                payment.LastError = Truncate(ex.Message);
                result.Unresolved++;
                result.Errors.Add($"{payment.Reference}: {ex.Message}");
                await context.SaveChangesAsync(CancellationToken.None);
                continue;
            }

            if (found is not null)
            {
                await RecordPostedAsync(payment, found.DocEntry, found.DocNum, utcNow);
                result.Adopted++;

                logger.LogWarning(
                    "Daily payment {Reference} was sent without a reply, and SAP holds it as payment {DocNum}. Adopted it.",
                    payment.Reference, found.DocNum);
                continue;
            }

            if (payment.PostIssuedAtUtc is { } issuedAt && utcNow - issuedAt < grace)
            {
                // A payment SAP has committed can take a few minutes to show in a list, so "not there"
                // cannot be trusted yet.
                result.Unresolved++;
                continue;
            }

            payment.LastError = Truncate(
                $"A post was sent at {payment.PostIssuedAtUtc:yyyy-MM-dd HH:mm:ss}Z with no reply, and SAP still shows "
                + "no payment for it. It will be sent again.");
            payment.Status = DailyIncomingPaymentStatus.Pending;
            payment.PostIssuedAtUtc = null;
            await context.SaveChangesAsync(CancellationToken.None);

            logger.LogWarning(
                "Daily payment {Reference} was sent without a reply and SAP does not hold it after {Grace}. It will be sent again.",
                payment.Reference, grace);
        }
    }

    // ---- 2. Earlier days that never posted ----------------------------------------------------------

    private async Task ReleaseEarlierDaysAsync(
        DateTime paymentDate,
        RunScope scope,
        DailyIncomingPaymentRunResult result)
    {
        // Pending means nothing was sent, or SAP refused what was. Either way SAP holds no payment, so
        // handing its invoices back cannot put one invoice on two payments. Scoped, because the two runs
        // are on different days between 17:00 and 20:00.
        var stale = (await context.DailyIncomingPayments
                .Where(payment => payment.Status == DailyIncomingPaymentStatus.Pending
                                  && payment.PostIssuedAtUtc == null
                                  && payment.PaymentDate < paymentDate)
                .ToListAsync())
            .Where(payment => scope.Includes(payment.CardCode))
            .ToList();

        foreach (var payment in stale)
        {
            payment.Status = DailyIncomingPaymentStatus.Released;
            payment.LastError = Truncate(
                $"Did not post on {payment.PaymentDate:yyyy-MM-dd}. Its invoices were handed to the "
                + $"{paymentDate:yyyy-MM-dd} payment. Last error: {payment.LastError ?? "none"}");
            result.Released++;

            logger.LogWarning(
                "Daily payment {Reference} never posted; its invoices move to the {PaymentDate:yyyy-MM-dd} payment.",
                payment.Reference, paymentDate);
        }

        if (stale.Count > 0)
        {
            await context.SaveChangesAsync(CancellationToken.None);
        }
    }

    // ---- 3. Claim the day's invoices ------------------------------------------------------------------

    private async Task CreatePaymentsAsync(
        DateTime paymentDate,
        DateTime cutoffUtc,
        RunScope scope,
        DateTime utcNow,
        DailyIncomingPaymentRunResult result,
        CancellationToken cancellationToken)
    {
        var options = settings.Value;
        var maxExtensionDays = (availabilitySettings?.Value ?? new SapAvailabilitySettings()).MaxLookbackExtensionDays;
        var ownLookbackStart = paymentDate.AddDays(-Math.Max(1, options.DailyPaymentLookbackDays));
        // Widened by a SAP outage: its invoices post late with their own dates, and must still be paid.
        var lookbackStart = await SapOutageReach.ExtendAsync(
            context,
            ownLookbackStart,
            maxExtensionDays,
            DateTime.UtcNow,
            cancellationToken);

        // Widened for a sale that posted late for any other reason, a fiscal outage most often: an invoice
        // posted inside the window is paid whatever its date, up to the outage limit. See LateSaleReach.
        var postedSinceUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(ownLookbackStart.Date, DateTimeKind.Unspecified), QuartzConfiguration.CatTimeZone);
        var oldestLateSale = LateSaleReach.OldestSaleDate(maxExtensionDays, utcNow);

        // A customer with any payment for the day is left alone, so a second pass never starts a second
        // payment. Invoices posted since the first wait for tomorrow's.
        var alreadyPaid = await context.DailyIncomingPayments
            .Where(payment => payment.PaymentDate == paymentDate)
            .Select(payment => payment.CardCode)
            .ToListAsync(cancellationToken);

        var sources = PaidSources;

        // Loaded for both runs and split in memory: a lookback's worth of rows, and the split is by partner.
        // With their payments: a split sale is settled from them, and one read without them is left unmapped.
        var sales = await context.DesktopSales
            .Include(sale => sale.Payments)
            .Where(sale => sale.SourceSystem != null
                           && sources.Contains(sale.SourceSystem)
                           && sale.ConsolidationStatus == DesktopSaleConsolidationStatus.Consolidated
                           && sale.SapDocEntry != null
                           && sale.PostedAt != null
                           && sale.PostedAt < cutoffUtc
                           && (sale.DocDate >= lookbackStart
                               || (sale.PostedAt >= postedSinceUtc && sale.DocDate >= oldestLateSale))
                           // Failed is a payment the old per-sale route never managed to send. Unmapped
                           // is looked at again because a card code may have been configured since.
                           && (sale.PaymentStatus == null
                               || sale.PaymentStatus == DesktopSalePaymentStatuses.Failed
                               || sale.PaymentStatus == DesktopSalePaymentStatuses.Unmapped)
                           && !alreadyPaid.Contains(sale.CardCode)
                           && !context.DailyIncomingPaymentLines.Any(line =>
                               line.DesktopSaleId == sale.Id
                               && ClaimingStatuses.Contains(line.DailyIncomingPayment!.Status)))
            .OrderBy(sale => sale.Id)
            .ToListAsync(cancellationToken);
        sales = sales.Where(sale => scope.Claims(sale.CardCode, sale.DocDate)).ToList();

        var consolidations = await context.SaleConsolidations
            .Where(consolidation => consolidation.SapDocEntry != null
                                    && consolidation.PostedAt != null
                                    && consolidation.PostedAt < cutoffUtc
                                    && consolidation.ConsolidationDate >= lookbackStart
                                    && (consolidation.PaymentStatus == null
                                        || consolidation.PaymentStatus == DesktopSalePaymentStatuses.Failed
                                        || consolidation.PaymentStatus == DesktopSalePaymentStatuses.Unmapped)
                                    && !alreadyPaid.Contains(consolidation.CardCode)
                                    && !context.DailyIncomingPaymentLines.Any(line =>
                                        line.SaleConsolidationId == consolidation.Id
                                        && ClaimingStatuses.Contains(line.DailyIncomingPayment!.Status)))
            .OrderBy(consolidation => consolidation.Id)
            .ToListAsync(cancellationToken);
        consolidations = consolidations
            .Where(consolidation => scope.Claims(consolidation.CardCode, consolidation.ConsolidationDate))
            .ToList();

        // An online van sale went straight to SAP, and its confirmed reservation is its only local record.
        var lookbackStartUtc = DateTime.SpecifyKind(lookbackStart, DateTimeKind.Utc).AddHours(-2);
        var reservations = await context.StockReservations
            .Where(reservation => reservation.SourceSystem == SaleSourceSystems.VanSales
                                  && reservation.Status == ReservationStatus.Confirmed
                                  && reservation.SAPDocEntry != null
                                  && reservation.ConfirmedAt != null
                                  && reservation.ConfirmedAt < cutoffUtc
                                  && reservation.CreatedAt >= lookbackStartUtc
                                  && !alreadyPaid.Contains(reservation.CardCode)
                                  && !context.DailyIncomingPaymentLines.Any(line =>
                                      line.StockReservationId == reservation.Id
                                      && ClaimingStatuses.Contains(line.DailyIncomingPayment!.Status)))
            .OrderBy(reservation => reservation.Id)
            .ToListAsync(cancellationToken);
        reservations = reservations
            .Where(reservation => scope.Claims(reservation.CardCode, DailyPaymentSwitch.TradingDay(reservation.CreatedAt)))
            .ToList();

        var consolidationIds = consolidations.Select(consolidation => consolidation.Id).ToList();
        var linkedSales = consolidationIds.Count == 0
            ? []
            : await context.DesktopSales
                .Include(sale => sale.Payments)
                .Where(sale => sale.ConsolidationId != null && consolidationIds.Contains(sale.ConsolidationId.Value))
                .ToListAsync(cancellationToken);

        var claims = new List<(string CardCode, string? CardName, DailyIncomingPaymentLineEntity Line)>();

        // In memory: SQLite, which the tests run on, cannot compare decimals.
        foreach (var sale in sales.Where(sale => sale.AmountPaid > 0))
        {
            var split = DailyIncomingPaymentBuilder.SplitSale(sale);
            if (!split.IsMapped)
            {
                sale.PaymentStatus = DesktopSalePaymentStatuses.Unmapped;
                sale.LastPaymentError = Truncate(split.Reason);
                continue;
            }

            claims.Add((sale.CardCode, sale.CardName, LineFor(split.Split!.Value, sale.SapDocEntry!.Value, sale.SapDocNum, saleId: sale.Id)));
        }

        foreach (var consolidation in consolidations)
        {
            var split = DailyIncomingPaymentBuilder.SplitConsolidation(
                consolidation,
                linkedSales.Where(sale => sale.ConsolidationId == consolidation.Id).ToList());

            if (!split.IsMapped)
            {
                consolidation.PaymentStatus = DesktopSalePaymentStatuses.Unmapped;
                consolidation.LastError = Truncate($"Daily payment: {split.Reason}");
                continue;
            }

            if (split.Split!.Value.Total <= 0m)
            {
                continue;
            }

            claims.Add((consolidation.CardCode, consolidation.CardName,
                LineFor(split.Split.Value, consolidation.SapDocEntry!.Value, consolidation.SapDocNum, consolidationId: consolidation.Id)));
        }

        foreach (var reservation in reservations)
        {
            var split = DailyIncomingPaymentBuilder.SplitReservation(reservation);
            if (!split.IsMapped)
            {
                // No status column to hold the reason, so it is logged. The line is simply not claimed.
                logger.LogWarning(
                    "Online van sale {Reference} ({CardCode}) was left off the daily payment: {Reason}",
                    reservation.ExternalReferenceId, reservation.CardCode, split.Reason);
                continue;
            }

            var line = LineFor(split.Split!.Value, reservation.SAPDocEntry!.Value, reservation.SAPDocNum, reservationId: reservation.Id);
            line.PayOpenBalance = true;
            claims.Add((reservation.CardCode, reservation.CardName, line));
        }

        await context.SaveChangesAsync(CancellationToken.None);

        foreach (var group in claims.GroupBy(claim => claim.CardCode, StringComparer.OrdinalIgnoreCase))
        {
            // One invoice, one line, whichever record it was found through.
            var lines = group
                .Select(claim => claim.Line)
                .GroupBy(line => line.InvoiceDocEntry)
                .Select(same => same.First())
                .ToList();
            var payment = new DailyIncomingPaymentEntity
            {
                CardCode = group.First().CardCode,
                CardName = group.Select(claim => claim.CardName).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)),
                PaymentDate = paymentDate,
                Reference = DailyIncomingPaymentBuilder.ReferenceFor(paymentDate, group.First().CardCode),
                Status = DailyIncomingPaymentStatus.Pending,
                Lines = lines
            };
            RecomputeSums(payment);

            context.DailyIncomingPayments.Add(payment);

            try
            {
                // One customer at a time, so a clash on the unique index costs that customer only.
                await context.SaveChangesAsync(CancellationToken.None);
                result.Created++;
            }
            catch (DbUpdateException ex)
            {
                context.Entry(payment).State = EntityState.Detached;
                foreach (var line in lines)
                {
                    context.Entry(line).State = EntityState.Detached;
                }

                result.Failed++;
                result.Errors.Add($"{payment.Reference}: {ex.GetBaseException().Message}");

                logger.LogWarning(
                    ex,
                    "Could not claim {Reference}: another pass may have created it. Left for that pass.",
                    payment.Reference);
            }
        }
    }

    private static DailyIncomingPaymentLineEntity LineFor(
        TenderSplit split,
        int invoiceDocEntry,
        int? invoiceDocNum,
        int? saleId = null,
        int? consolidationId = null,
        int? reservationId = null) =>
        new()
        {
            DesktopSaleId = saleId,
            SaleConsolidationId = consolidationId,
            StockReservationId = reservationId,
            InvoiceDocEntry = invoiceDocEntry,
            InvoiceDocNum = invoiceDocNum,
            CashAmount = split.Cash,
            TransferAmount = split.Transfer,
            CreditAmount = split.Credit
        };

    // ---- 4. Post ------------------------------------------------------------------------------------

    private async Task PostDuePaymentsAsync(
        DateTime paymentDate,
        RunScope scope,
        IReadOnlyDictionary<string, IncomingPaymentGlMappingEntity> mappings,
        DateTime utcNow,
        DailyIncomingPaymentRunResult result,
        CancellationToken cancellationToken)
    {
        var maxAttempts = settings.Value.MaxPostingAttempts;

        var due = (await context.DailyIncomingPayments
                .Include(payment => payment.Lines)
                .Where(payment => payment.Status == DailyIncomingPaymentStatus.Pending
                                  && payment.PaymentDate == paymentDate
                                  && payment.Attempts < maxAttempts)
                .OrderBy(payment => payment.Id)
                .ToListAsync(cancellationToken))
            .Where(payment => scope.Includes(payment.CardCode))
            .ToList();

        foreach (var payment in due)
        {
            if (cancellationToken.IsCancellationRequested || circuitState.ShouldHoldBackWork(out _))
            {
                break;
            }

            if (!mappings.TryGetValue(payment.CardCode, out var mapping) || !mapping.IsActive)
            {
                // Claimed while the partner was on, then switched off (or its mapping removed) before it was
                // sent. Held, not counted as an attempt, and never posted to SAP's default account, the
                // factory's cash. If the partner stays off, the next day's pass releases its invoices.
                payment.LastError = mapping is null
                    ? $"No G/L mapping for {payment.CardCode}. Add one on the Incoming Payments page and switch it "
                      + "on, and this payment posts on the next pass."
                    : $"Daily payments for {payment.CardCode} are switched off. Switch the partner back on and this "
                      + "payment posts on the next pass.";
                result.Held++;
                await context.SaveChangesAsync(CancellationToken.None);
                continue;
            }

            try
            {
                await PostOneAsync(payment, PaymentAccounts.From(mapping), utcNow, result, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                payment.LastError = Truncate(ex.Message);
                if (!SapFailureClassifier.IsTransient(ex, cancellationToken))
                {
                    payment.Attempts++;
                }

                result.Failed++;
                result.Errors.Add($"{payment.Reference}: {ex.Message}");

                logger.LogError(
                    ex,
                    "Daily payment {Reference} did not post. Attempt {Attempt} of {Max}.",
                    payment.Reference, payment.Attempts, maxAttempts);
            }

            await context.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task PostOneAsync(
        DailyIncomingPaymentEntity payment,
        PaymentAccounts accounts,
        DateTime utcNow,
        DailyIncomingPaymentRunResult result,
        CancellationToken cancellationToken)
    {
        // Asked before the balances, not after. A payment a lost reply left in SAP has already paid its
        // invoices, so reading the balances first would show nothing to pay and leave that payment
        // recorded nowhere.
        var existing = await FindInSapAsync(payment, cancellationToken);
        if (existing is not null)
        {
            await RecordPostedAsync(payment, existing.DocEntry, existing.DocNum, utcNow);
            result.Adopted++;
            return;
        }

        var invoices = await sapClient.GetInvoiceBalancesByDocEntriesAsync(
            payment.Lines.Select(line => line.InvoiceDocEntry), cancellationToken);

        await FitLinesToBalancesAsync(payment, invoices.ToDictionary(invoice => invoice.DocEntry), utcNow, cancellationToken);
        RecomputeSums(payment);

        if (payment.Lines.Count == 0)
        {
            payment.Status = DailyIncomingPaymentStatus.NothingToPay;
            payment.LastError = null;
            await context.SaveChangesAsync(CancellationToken.None);
            result.NothingToPay++;
            return;
        }

        var currencies = invoices
            .Where(invoice => payment.Lines.Any(line => line.InvoiceDocEntry == invoice.DocEntry))
            .Select(invoice => invoice.DocCurrency)
            .Where(currency => !string.IsNullOrWhiteSpace(currency))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (currencies.Count > 1)
        {
            throw new InvalidOperationException(
                $"Daily payment {payment.Reference} would settle invoices in {string.Join(", ", currencies)}. "
                + "One payment cannot carry two currencies.");
        }

        var request = DailyIncomingPaymentBuilder.BuildRequest(payment, accounts);
        payment.CashAccount = request.CashAccount;
        payment.TransferAccount = request.TransferAccount;

        // The last point at which walking away costs nothing.
        cancellationToken.ThrowIfCancellationRequested();

        // Durable before the request goes out, and committed on its own, together with the lines as they
        // will be sent. A lost reply is then known about and resolvable from what was actually asked for.
        payment.PostIssuedAtUtc = utcNow;
        await context.SaveChangesAsync(CancellationToken.None);

        try
        {
            var created = await sapClient.CreateIncomingPaymentAsync(request, CancellationToken.None);
            await RecordPostedAsync(payment, created.DocEntry, created.DocNum, utcNow);
            result.Posted++;

            logger.LogInformation(
                "Posted daily payment {Reference} as SAP payment {DocNum}: {Count} invoice(s), cash {Cash} to {CashAccount}, "
                + "transfer {Transfer} and card {Card} to {TransferAccount}.",
                payment.Reference, created.DocNum, payment.Lines.Count, payment.CashSum, request.CashAccount,
                payment.TransferSum, payment.CreditSum, request.TransferAccount);
        }
        catch (Exception ex) when (SapFailureClassifier.DefinitelyNotCommitted(ex))
        {
            // SAP refused it, so nothing exists and the marker comes off. The caller records the refusal.
            payment.PostIssuedAtUtc = null;
            throw;
        }
        catch (Exception ex)
        {
            payment.Status = DailyIncomingPaymentStatus.Unresolved;
            payment.LastError = Truncate(
                $"Sent to SAP and the outcome is unknown ({ex.Message}). It will not be sent again until SAP has been "
                + $"asked for '{payment.Reference}'.");
            await context.SaveChangesAsync(CancellationToken.None);
            result.Unresolved++;

            logger.LogError(
                ex,
                "Daily payment {Reference} was sent and SAP's answer was lost. It is held until SAP has been asked for it.",
                payment.Reference);
        }
    }

    /// <summary>
    /// Takes out what SAP shows as already settled or gone, and reduces a till line to what its invoice
    /// still owes.
    /// </summary>
    private async Task FitLinesToBalancesAsync(
        DailyIncomingPaymentEntity payment,
        IReadOnlyDictionary<int, Invoice> invoices,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var (sales, consolidations) = await LoadMembersAsync(payment, cancellationToken);

        foreach (var line in payment.Lines.ToList())
        {
            invoices.TryGetValue(line.InvoiceDocEntry, out var invoice);
            var sale = line.DesktopSaleId is { } saleId ? sales.GetValueOrDefault(saleId) : null;
            var consolidation = line.SaleConsolidationId is { } consolidationId
                ? consolidations.GetValueOrDefault(consolidationId)
                : null;

            if (invoice is null || string.Equals(invoice.Cancelled, "tYES", StringComparison.OrdinalIgnoreCase))
            {
                var reason = $"Invoice {line.InvoiceDocNum?.ToString() ?? line.InvoiceDocEntry.ToString()} is not in SAP "
                             + "or is cancelled, so the daily payment left it out.";
                if (sale is not null)
                {
                    sale.LastPaymentError = reason;
                }

                if (consolidation is not null)
                {
                    consolidation.LastError = reason;
                }

                DropLine(payment, line);
                continue;
            }

            line.InvoiceDocNum = invoice.DocNum;
            var open = Math.Round(invoice.DocTotal - invoice.PaidToDate, 2);

            if (line.PayOpenBalance)
            {
                // An online van sale: the invoice decides the amount, in the tender the line was claimed in.
                if (open <= 0m)
                {
                    DropLine(payment, line);
                    continue;
                }

                line.CashAmount = line.CashAmount > 0m ? open : 0m;
                line.TransferAmount = line.CashAmount == 0m && line.TransferAmount > 0m ? open : 0m;
                line.CreditAmount = line.CashAmount == 0m && line.TransferAmount == 0m ? open : 0m;
                continue;
            }

            if (open <= 0m)
            {
                // Settled in SAP some other way, usually by hand. Recorded as settled rather than
                // paid again.
                if (sale is not null)
                {
                    sale.PaymentStatus = DesktopSalePaymentStatuses.PostedUnconfirmed;
                    sale.PaymentPostedAt = utcNow;
                    sale.LastPaymentError = null;
                }

                if (consolidation is not null)
                {
                    consolidation.PaymentStatus = DesktopSalePaymentStatuses.PostedUnconfirmed;
                    consolidation.PaymentPostedAt = utcNow;
                }

                DropLine(payment, line);
                continue;
            }

            if (open >= line.SumApplied)
            {
                continue;
            }

            if (consolidation is not null)
            {
                // Several tenders and no way to know which one the settlement already made covered. A
                // person decides.
                consolidation.PaymentStatus = DesktopSalePaymentStatuses.NeedsReview;
                consolidation.LastError = Truncate(
                    $"Invoice {invoice.DocNum} owes {open:N2} but its sales paid {line.SumApplied:N2}. It is partly "
                    + "settled in SAP already, so the daily payment left it for a person to settle.");
                DropLine(payment, line);
                continue;
            }

            var capped = DailyIncomingPaymentBuilder.CapTo(
                new TenderSplit(line.CashAmount, line.TransferAmount, line.CreditAmount), open);
            line.CashAmount = capped.Cash;
            line.TransferAmount = capped.Transfer;
            line.CreditAmount = capped.Credit;
        }
    }

    private void DropLine(DailyIncomingPaymentEntity payment, DailyIncomingPaymentLineEntity line)
    {
        payment.Lines.Remove(line);
        context.DailyIncomingPaymentLines.Remove(line);
    }

    private async Task RecordPostedAsync(
        DailyIncomingPaymentEntity payment,
        int docEntry,
        int docNum,
        DateTime utcNow)
    {
        payment.Status = DailyIncomingPaymentStatus.Posted;
        payment.SapDocEntry = docEntry;
        payment.SapDocNum = docNum;
        payment.PostedAtUtc = utcNow;
        payment.LastError = null;

        var (sales, consolidations) = await LoadMembersAsync(payment, CancellationToken.None);

        foreach (var sale in sales.Values)
        {
            sale.PaymentSapDocEntry = docEntry;
            sale.PaymentSapDocNum = docNum;
            sale.PaymentPostedAt = utcNow;
            sale.PaymentStatus = DesktopSalePaymentStatuses.Posted;
            sale.LastPaymentError = null;
        }

        foreach (var consolidation in consolidations.Values)
        {
            consolidation.PaymentSapDocEntry = docEntry;
            consolidation.PaymentSapDocNum = docNum;
            consolidation.PaymentPostedAt = utcNow;
            consolidation.PaymentStatus = DesktopSalePaymentStatuses.Posted;
        }

        await context.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<(Dictionary<int, DesktopSaleEntity> Sales, Dictionary<int, SaleConsolidationEntity> Consolidations)>
        LoadMembersAsync(DailyIncomingPaymentEntity payment, CancellationToken cancellationToken)
    {
        var saleIds = payment.Lines.Where(line => line.DesktopSaleId != null).Select(line => line.DesktopSaleId!.Value).ToList();
        var consolidationIds = payment.Lines.Where(line => line.SaleConsolidationId != null).Select(line => line.SaleConsolidationId!.Value).ToList();

        var sales = saleIds.Count == 0
            ? new Dictionary<int, DesktopSaleEntity>()
            : await context.DesktopSales.Where(sale => saleIds.Contains(sale.Id)).ToDictionaryAsync(sale => sale.Id, cancellationToken);

        var consolidations = consolidationIds.Count == 0
            ? new Dictionary<int, SaleConsolidationEntity>()
            : await context.SaleConsolidations.Where(c => consolidationIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);

        return (sales, consolidations);
    }

    /// <summary>
    /// The customer's payment for the day that carries this reference, if SAP holds one.
    /// </summary>
    /// <remarks>
    /// Throws when SAP cannot be asked. Treating "could not ask" as "not there" is how a day gets paid twice.
    /// </remarks>
    private async Task<IncomingPayment?> FindInSapAsync(
        DailyIncomingPaymentEntity payment,
        CancellationToken cancellationToken)
    {
        List<IncomingPayment> payments;
        try
        {
            payments = await sapClient.GetIncomingPaymentsByCustomerAsync(
                payment.CardCode, payment.PaymentDate, payment.PaymentDate, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Not sending daily payment {payment.Reference}: SAP could not be asked whether it already holds it. {ex.Message}",
                ex);
        }

        // The colon closes the reference, so DAYPAY-20260914-C1 cannot match DAYPAY-20260914-C10.
        var prefix = payment.Reference + ":";

        return payments
            .Where(candidate => candidate.Remarks is not null
                                && candidate.Remarks.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(candidate.Cancelled, "tYES", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(candidate => candidate.DocEntry)
            .FirstOrDefault();
    }

    // ---- 5. Tell the people holding the cash ----------------------------------------------------------

    /// <summary>
    /// Emails each posted payment's recipients once. A payment is stamped only after at least one address
    /// took it, so a mail outage is retried by the next pass for as long as <see cref="EmailWindow"/>.
    /// </summary>
    private async Task SendEmailsAsync(
        IReadOnlyDictionary<string, IncomingPaymentGlMappingEntity> mappings,
        DateTime utcNow,
        DailyIncomingPaymentRunResult result,
        CancellationToken cancellationToken)
    {
        var since = utcNow - EmailWindow;

        // Only payments sent with mapped accounts. Anything posted before the mapping existed was never
        // meant to be announced.
        var posted = await context.DailyIncomingPayments
            .Include(payment => payment.Lines)
            .Where(payment => payment.Status == DailyIncomingPaymentStatus.Posted
                              && payment.EmailSentAtUtc == null
                              && payment.PostedAtUtc != null
                              && payment.PostedAtUtc >= since
                              && (payment.CashAccount != null || payment.TransferAccount != null))
            .OrderBy(payment => payment.Id)
            .ToListAsync(cancellationToken);

        foreach (var payment in posted)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var recipients = mappings.TryGetValue(payment.CardCode, out var mapping)
                ? IncomingPaymentGlMappingAddresses.Parse(mapping.NotifyEmails)
                : [];

            if (recipients.Count == 0)
            {
                continue;
            }

            var lines = await EmailLinesAsync(payment, cancellationToken);
            var partnerName = DailyIncomingPaymentEmailBody.PartnerName(payment, mapping?.CardName);
            var subject = DailyIncomingPaymentEmailBody.Subject(payment, partnerName, lines);
            var body = DailyIncomingPaymentEmailBody.Render(payment, partnerName, lines);
            List<(byte[] content, string fileName, string mimeType)> attachments =
            [
                (DailyIncomingPaymentWorkbook.Build(payment, partnerName, lines),
                 DailyIncomingPaymentWorkbook.FileName(payment, partnerName),
                 DailyIncomingPaymentWorkbook.ContentType)
            ];

            var failed = new List<string>();
            var sent = 0;

            foreach (var recipient in recipients)
            {
                bool delivered;
                try
                {
                    delivered = await emailService.SendEmailAsync(recipient, subject, body, attachments, null, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Daily payment email for {Reference} to {Recipient} failed.", payment.Reference, recipient);
                    delivered = false;
                }

                if (delivered)
                {
                    sent++;
                }
                else
                {
                    failed.Add(recipient);
                }
            }

            if (sent > 0)
            {
                payment.EmailSentAtUtc = utcNow;
                result.Emailed++;
            }

            payment.EmailError = failed.Count == 0
                ? null
                : Truncate($"Not delivered to {string.Join(", ", failed)}.", 1000);

            await context.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task<List<DailyPaymentEmailLine>> EmailLinesAsync(
        DailyIncomingPaymentEntity payment,
        CancellationToken cancellationToken)
    {
        var saleIds = payment.Lines.Where(line => line.DesktopSaleId != null).Select(line => line.DesktopSaleId!.Value).ToList();
        var consolidationIds = payment.Lines.Where(line => line.SaleConsolidationId != null).Select(line => line.SaleConsolidationId!.Value).ToList();
        var reservationIds = payment.Lines.Where(line => line.StockReservationId != null).Select(line => line.StockReservationId!.Value).ToList();

        var sales = await context.DesktopSales.AsNoTracking()
            .Where(sale => saleIds.Contains(sale.Id))
            .Select(sale => new { sale.Id, sale.ExternalReferenceId, sale.DocDate, sale.SourceSystem })
            .ToDictionaryAsync(
                sale => sale.Id,
                sale => new LinkedSale(sale.ExternalReferenceId, sale.DocDate, DailyPaymentLineSources.OfSale(sale.SourceSystem)),
                cancellationToken);
        var consolidations = await context.SaleConsolidations.AsNoTracking()
            .Where(consolidation => consolidationIds.Contains(consolidation.Id))
            .Select(consolidation => new { consolidation.Id, consolidation.ConsolidationDate })
            .ToDictionaryAsync(
                consolidation => consolidation.Id,
                consolidation => new LinkedSale(
                    "Consolidated day " + consolidation.ConsolidationDate.ToString("yyyy-MM-dd"),
                    consolidation.ConsolidationDate,
                    DailyPaymentLineSources.ConsolidatedDay),
                cancellationToken);
        var reservations = await context.StockReservations.AsNoTracking()
            .Where(reservation => reservationIds.Contains(reservation.Id))
            .Select(reservation => new { reservation.Id, reservation.ExternalReferenceId, reservation.CreatedAt })
            .ToDictionaryAsync(
                reservation => reservation.Id,
                reservation => new LinkedSale(
                    reservation.ExternalReferenceId,
                    TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(reservation.CreatedAt, DateTimeKind.Utc), QuartzConfiguration.CatTimeZone).Date,
                    DailyPaymentLineSources.VanOnline),
                cancellationToken);

        return payment.Lines
            .OrderBy(line => line.InvoiceDocNum ?? line.InvoiceDocEntry)
            .Select(line =>
            {
                var sale = line.DesktopSaleId is { } saleId ? sales.GetValueOrDefault(saleId)
                    : line.SaleConsolidationId is { } consolidationId ? consolidations.GetValueOrDefault(consolidationId)
                    : line.StockReservationId is { } reservationId ? reservations.GetValueOrDefault(reservationId)
                    : null;

                return new DailyPaymentEmailLine(
                    line.InvoiceDocNum,
                    line.InvoiceDocEntry,
                    sale?.Reference,
                    line.CashAmount,
                    line.TransferAmount + line.CreditAmount,
                    sale?.Date,
                    sale?.Source);
            })
            .ToList();
    }

    private sealed record LinkedSale(string Reference, DateTime Date, string Source);

    private static void RecomputeSums(DailyIncomingPaymentEntity payment)
    {
        payment.CashSum = payment.Lines.Sum(line => line.CashAmount);
        payment.TransferSum = payment.Lines.Sum(line => line.TransferAmount);
        payment.CreditSum = payment.Lines.Sum(line => line.CreditAmount);
    }

    private static string? Truncate(string? value, int maxLength = MaxErrorLength) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..maxLength];
}

/// <summary>What one daily payment pass did.</summary>
public sealed class DailyIncomingPaymentRunResult
{
    public DateTime PaymentDate { get; set; }
    public DateTime VanPaymentDate { get; set; }
    public int Created { get; set; }
    public int Posted { get; set; }
    public int Adopted { get; set; }
    public int NothingToPay { get; set; }
    public int Unresolved { get; set; }
    public int Released { get; set; }
    public int Failed { get; set; }

    /// <summary>Payments not sent because their partner has no active G/L mapping.</summary>
    public int Held { get; set; }

    public int Emailed { get; set; }
    public List<string> Errors { get; } = [];

    public bool HasWork =>
        Created + Posted + Adopted + NothingToPay + Unresolved + Released + Failed + Held + Emailed > 0;
}
