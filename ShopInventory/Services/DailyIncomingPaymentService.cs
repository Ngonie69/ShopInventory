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
/// Posts each business partner's incoming payments for the day, one for each method of payment, settling
/// every till, vending, van and older desktop app invoice posted before the cut-off. No invoice gets a
/// payment of its own.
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
/// <item>Creates the day's payments for each switched-on partner that has none yet, claiming its invoices.
/// A partner is switched on by its active <see cref="IncomingPaymentGlMappingEntity"/>; any other partner's
/// invoices are left open. So are a switched-on partner's invoices dated before
/// <see cref="IncomingPaymentGlMappingEntity.PaysFrom"/>, the day it was switched on.</item>
/// <item>Posts the day's payments that have not posted, to the partner's mapped G/L accounts. A payment
/// whose partner was switched off after it was claimed is held, never posted to SAP's default account.</item>
/// <item>Emails the people who receive the cash, once for all of a partner's payments that have posted.</item>
/// </list>
/// </para>
/// <para>
/// SAP has no idempotency for a payment, so the ordering is the guarantee. Invoices are claimed before
/// anything is sent, and the post marker is committed before the request goes out. SAP is asked for the
/// payment's reference before every send. An invoice is handed back only once SAP has shown the payment
/// does not exist.
/// </para>
/// <para>
/// A sale paid several ways is on one payment for each method, and they post, fail and are handed back
/// separately. It is claimed method by method, so a later day picks up only what has not been paid, and it
/// is <see cref="DesktopSalePaymentStatuses.PartlyPosted"/> until every method is in SAP.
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
        // set. A day's payments are created together, so finding one means finding them all. Invoices
        // posted since wait for tomorrow's.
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
                               || sale.PaymentStatus == DesktopSalePaymentStatuses.PartlyPosted
                               || sale.PaymentStatus == DesktopSalePaymentStatuses.Failed
                               || sale.PaymentStatus == DesktopSalePaymentStatuses.Unmapped)
                           && !alreadyPaid.Contains(sale.CardCode)
                           // A split sale may be claimed for one method and not another; that is looked at below.
                           && (sale.PaymentMethod == SalePayments.Split
                               || !context.DailyIncomingPaymentLines.Any(line =>
                                   line.DesktopSaleId == sale.Id
                                   && ClaimingStatuses.Contains(line.DailyIncomingPayment!.Status))))
            .OrderBy(sale => sale.Id)
            .ToListAsync(cancellationToken);
        sales = sales.Where(sale => scope.Claims(sale.CardCode, sale.DocDate)).ToList();

        var consolidations = await context.SaleConsolidations
            .Where(consolidation => consolidation.SapDocEntry != null
                                    && consolidation.PostedAt != null
                                    && consolidation.PostedAt < cutoffUtc
                                    && consolidation.ConsolidationDate >= lookbackStart
                                    && (consolidation.PaymentStatus == null
                                        || consolidation.PaymentStatus == DesktopSalePaymentStatuses.PartlyPosted
                                        || consolidation.PaymentStatus == DesktopSalePaymentStatuses.Failed
                                        || consolidation.PaymentStatus == DesktopSalePaymentStatuses.Unmapped)
                                    && !alreadyPaid.Contains(consolidation.CardCode))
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

        var claimed = await ClaimedMethodsAsync(
            sales.Where(sale => SalePayments.IsSplit(sale.PaymentMethod)).Select(sale => sale.Id).ToList(),
            consolidationIds,
            cancellationToken);

        var claims = new List<Claim>();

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

            claims.Add(new Claim(
                sale.CardCode,
                sale.CardName,
                sale.SapDocEntry!.Value,
                Unclaimed(split.Parts, claimed.Sales[sale.Id])
                    .Select(part => (part.Method, LineFor(part.Amount, sale.SapDocEntry.Value, sale.SapDocNum, saleId: sale.Id)))
                    .ToList()));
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

            claims.Add(new Claim(
                consolidation.CardCode,
                consolidation.CardName,
                consolidation.SapDocEntry!.Value,
                Unclaimed(split.Parts, claimed.Consolidations[consolidation.Id])
                    .Select(part => (part.Method, LineFor(part.Amount, consolidation.SapDocEntry.Value, consolidation.SapDocNum, consolidationId: consolidation.Id)))
                    .ToList()));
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

            // One tender, so one part.
            var part = split.Parts.Single();
            var line = LineFor(part.Amount, reservation.SAPDocEntry!.Value, reservation.SAPDocNum, reservationId: reservation.Id);
            line.PayOpenBalance = true;
            claims.Add(new Claim(reservation.CardCode, reservation.CardName, line.InvoiceDocEntry, [(part.Method, line)]));
        }

        await context.SaveChangesAsync(CancellationToken.None);

        foreach (var group in claims
            .Where(claim => claim.Lines.Count > 0)
            .GroupBy(claim => claim.CardCode, StringComparer.OrdinalIgnoreCase))
        {
            var cardCode = group.First().CardCode;
            var cardName = group.Select(claim => claim.CardName).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));

            // Each invoice once, whichever record it was found through, then a payment for each method.
            var payments = group
                .GroupBy(claim => claim.InvoiceDocEntry)
                .SelectMany(same => same.First().Lines)
                .GroupBy(claim => claim.Method, claim => claim.Line, StringComparer.OrdinalIgnoreCase)
                .OrderBy(method => DailyIncomingPaymentBuilder.MethodOrder(method.Key))
                .Select(method => new DailyIncomingPaymentEntity
                {
                    CardCode = cardCode,
                    CardName = cardName,
                    PaymentDate = paymentDate,
                    Method = method.Key,
                    Reference = DailyIncomingPaymentBuilder.ReferenceFor(paymentDate, cardCode, method.Key),
                    Status = DailyIncomingPaymentStatus.Pending,
                    Lines = method.ToList()
                })
                .ToList();
            payments.ForEach(RecomputeSums);

            context.DailyIncomingPayments.AddRange(payments);

            try
            {
                // One customer at a time, so a clash on the unique index costs that customer only. All of its
                // payments at once, because the next pass takes one of them to mean the day is claimed.
                await context.SaveChangesAsync(CancellationToken.None);
                result.Created += payments.Count;
            }
            catch (DbUpdateException ex)
            {
                foreach (var payment in payments)
                {
                    var lines = payment.Lines.ToList();
                    context.Entry(payment).State = EntityState.Detached;
                    foreach (var line in lines)
                    {
                        context.Entry(line).State = EntityState.Detached;
                    }
                }

                var reference = DailyIncomingPaymentBuilder.DayReferenceFor(paymentDate, cardCode);
                result.Failed++;
                result.Errors.Add($"{reference}: {ex.GetBaseException().Message}");

                logger.LogWarning(
                    ex,
                    "Could not claim {Reference}: another pass may have created it. Left for that pass.",
                    reference);
            }
        }
    }

    /// <summary>One invoice to be paid, with a line for each method that has yet to pay its part.</summary>
    private sealed record Claim(
        string CardCode,
        string? CardName,
        int InvoiceDocEntry,
        IReadOnlyList<(string Method, DailyIncomingPaymentLineEntity Line)> Lines);

    /// <summary>The methods that already hold a claim on each of these sales and consolidations.</summary>
    private async Task<(ILookup<int, string> Sales, ILookup<int, string> Consolidations)> ClaimedMethodsAsync(
        IReadOnlyCollection<int> saleIds,
        IReadOnlyCollection<int> consolidationIds,
        CancellationToken cancellationToken)
    {
        var lines = saleIds.Count + consolidationIds.Count == 0
            ? []
            : await context.DailyIncomingPaymentLines
                .Where(line => ClaimingStatuses.Contains(line.DailyIncomingPayment!.Status)
                               && ((line.DesktopSaleId != null && saleIds.Contains(line.DesktopSaleId.Value))
                                   || (line.SaleConsolidationId != null && consolidationIds.Contains(line.SaleConsolidationId.Value))))
                .Select(line => new { line.DesktopSaleId, line.SaleConsolidationId, line.DailyIncomingPayment!.Method })
                .ToListAsync(cancellationToken);

        return (
            lines.Where(line => line.DesktopSaleId != null).ToLookup(line => line.DesktopSaleId!.Value, line => line.Method),
            lines.Where(line => line.SaleConsolidationId != null).ToLookup(line => line.SaleConsolidationId!.Value, line => line.Method));
    }

    /// <summary>The parts no payment has claimed yet. A payment for every method claims them all.</summary>
    private static IEnumerable<MethodPart> Unclaimed(IReadOnlyList<MethodPart> parts, IEnumerable<string> claimedMethods)
    {
        var claimed = claimedMethods.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return claimed.Contains(DailyIncomingPaymentEntity.AllMethods)
            ? []
            : parts.Where(part => !claimed.Contains(part.Method));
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
    /// <remarks>
    /// An invoice paid several ways is also on the day's other payments. What those have not sent yet has to
    /// come out of the same balance, so they are reduced with this one, not left to find what remains.
    /// </remarks>
    private async Task FitLinesToBalancesAsync(
        DailyIncomingPaymentEntity payment,
        IReadOnlyDictionary<int, Invoice> invoices,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var (sales, consolidations) = await LoadMembersAsync(payment, cancellationToken);
        var unsent = await UnsentElsewhereAsync(payment, cancellationToken);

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

                DropLine(line);
                continue;
            }

            line.InvoiceDocNum = invoice.DocNum;
            var open = Math.Round(invoice.DocTotal - invoice.PaidToDate, 2);

            if (line.PayOpenBalance)
            {
                // An online van sale: the invoice decides the amount, in the tender the line was claimed in.
                if (open <= 0m)
                {
                    DropLine(line);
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
                    sale.PaymentStatus = SettledElsewhere(sale.PaymentStatus);
                    sale.PaymentPostedAt = utcNow;
                    sale.LastPaymentError = null;
                }

                if (consolidation is not null)
                {
                    consolidation.PaymentStatus = SettledElsewhere(consolidation.PaymentStatus);
                    consolidation.PaymentPostedAt = utcNow;
                }

                DropLine(line);
                continue;
            }

            List<DailyIncomingPaymentLineEntity> unpaid = [line, .. unsent[line.InvoiceDocEntry]];
            var due = unpaid.Sum(part => part.SumApplied);

            if (open >= due)
            {
                continue;
            }

            if (consolidation is not null)
            {
                // Several tenders and no way to know which one the settlement already made covered. A
                // person decides.
                consolidation.PaymentStatus = DesktopSalePaymentStatuses.NeedsReview;
                consolidation.LastError = Truncate(
                    $"Invoice {invoice.DocNum} owes {open:N2} but its sales paid {due:N2}. It is partly "
                    + "settled in SAP already, so the daily payment left it for a person to settle.");
                unpaid.ForEach(DropLine);
                continue;
            }

            var shares = DailyIncomingPaymentBuilder.ShareOut(
                open,
                unpaid.Select(part => new TenderSplit(part.CashAmount, part.TransferAmount, part.CreditAmount)).ToList());

            foreach (var (part, share) in unpaid.Zip(shares))
            {
                part.CashAmount = share.Cash;
                part.TransferAmount = share.Transfer;
                part.CreditAmount = share.Credit;

                if (share.Total == 0m)
                {
                    DropLine(part);
                }
                else
                {
                    RecomputeSums(part.DailyIncomingPayment!);
                }
            }
        }
    }

    /// <summary>
    /// The lines the day's other payments hold on the same invoices and have not sent, by invoice.
    /// </summary>
    /// <remarks>
    /// Only payments still waiting. One sent without a reply may already be in the balance SAP gives, and it
    /// was reduced to fit before it went.
    /// </remarks>
    private async Task<ILookup<int, DailyIncomingPaymentLineEntity>> UnsentElsewhereAsync(
        DailyIncomingPaymentEntity payment,
        CancellationToken cancellationToken)
    {
        var invoices = payment.Lines.Select(line => line.InvoiceDocEntry).ToList();

        var lines = await context.DailyIncomingPaymentLines
            .Include(line => line.DailyIncomingPayment!)
            .ThenInclude(other => other.Lines)
            .Where(line => line.DailyIncomingPaymentId != payment.Id
                           && line.DailyIncomingPayment!.Status == DailyIncomingPaymentStatus.Pending
                           && invoices.Contains(line.InvoiceDocEntry))
            .ToListAsync(cancellationToken);

        return lines.ToLookup(line => line.InvoiceDocEntry);
    }

    /// <summary>
    /// What a sale becomes when SAP shows its invoice owing nothing: settled by us if one of its payments
    /// already posted, otherwise by somebody else.
    /// </summary>
    private static string SettledElsewhere(string? status) =>
        status is DesktopSalePaymentStatuses.PartlyPosted or DesktopSalePaymentStatuses.Posted
            ? DesktopSalePaymentStatuses.Posted
            : DesktopSalePaymentStatuses.PostedUnconfirmed;

    private void DropLine(DailyIncomingPaymentLineEntity line)
    {
        var payment = line.DailyIncomingPayment!;
        payment.Lines.Remove(line);
        context.DailyIncomingPaymentLines.Remove(line);
        RecomputeSums(payment);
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
        var owed = await StillOwedAsync(payment);

        foreach (var sale in sales.Values)
        {
            sale.PaymentSapDocEntry = docEntry;
            sale.PaymentSapDocNum = docNum;
            sale.PaymentPostedAt = utcNow;
            sale.PaymentStatus = owed.Sales.Contains(sale.Id)
                ? DesktopSalePaymentStatuses.PartlyPosted
                : DesktopSalePaymentStatuses.Posted;
            sale.LastPaymentError = null;
        }

        foreach (var consolidation in consolidations.Values)
        {
            consolidation.PaymentSapDocEntry = docEntry;
            consolidation.PaymentSapDocNum = docNum;
            consolidation.PaymentPostedAt = utcNow;

            // Another of its payments left the rest to a person, and this one posting does not settle that.
            if (consolidation.PaymentStatus != DesktopSalePaymentStatuses.NeedsReview)
            {
                consolidation.PaymentStatus = owed.Consolidations.Contains(consolidation.Id)
                    ? DesktopSalePaymentStatuses.PartlyPosted
                    : DesktopSalePaymentStatuses.Posted;
            }
        }

        await context.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// Which of a payment's sales and consolidations another method has still to pay: it has a line for that
    /// method, waiting or handed back, and none on a payment that posted.
    /// </summary>
    private async Task<(IReadOnlySet<int> Sales, IReadOnlySet<int> Consolidations)> StillOwedAsync(
        DailyIncomingPaymentEntity payment)
    {
        var saleIds = payment.Lines.Where(line => line.DesktopSaleId != null).Select(line => line.DesktopSaleId!.Value).ToList();
        var consolidationIds = payment.Lines.Where(line => line.SaleConsolidationId != null).Select(line => line.SaleConsolidationId!.Value).ToList();

        // A payment for every method leaves nothing owed, and one that was handed back was claimed again
        // method by method, so its own lines say nothing.
        var others = payment.Method == DailyIncomingPaymentEntity.AllMethods
            ? []
            : await context.DailyIncomingPaymentLines
                .AsNoTracking()
                .Where(line => line.DailyIncomingPaymentId != payment.Id
                               && line.DailyIncomingPayment!.Method != DailyIncomingPaymentEntity.AllMethods
                               && line.DailyIncomingPayment.Method != payment.Method
                               && ((line.DesktopSaleId != null && saleIds.Contains(line.DesktopSaleId.Value))
                                   || (line.SaleConsolidationId != null && consolidationIds.Contains(line.SaleConsolidationId.Value))))
                .Select(line => new
                {
                    line.DesktopSaleId,
                    line.SaleConsolidationId,
                    line.DailyIncomingPayment!.Method,
                    Posted = line.DailyIncomingPayment.Status == DailyIncomingPaymentStatus.Posted
                })
                .ToListAsync(CancellationToken.None);

        var owed = others
            .GroupBy(line => new { line.DesktopSaleId, line.SaleConsolidationId, line.Method })
            .Where(method => !method.Any(line => line.Posted))
            .Select(method => method.Key)
            .ToList();

        return (
            owed.Where(key => key.DesktopSaleId != null).Select(key => key.DesktopSaleId!.Value).ToHashSet(),
            owed.Where(key => key.SaleConsolidationId != null).Select(key => key.SaleConsolidationId!.Value).ToHashSet());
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
    /// Emails each partner's recipients once about the day's payments that have posted, all in one message:
    /// the cash holders count one day's takings, however many SAP documents carry them. A payment is stamped
    /// only after at least one address took it, so a mail outage is retried by the next pass for as long as
    /// <see cref="EmailWindow"/>.
    /// </summary>
    /// <remarks>
    /// A payment that posts on a later pass than the rest of its day is sent on its own then, and says what
    /// it leaves out. Holding the message for it would keep the cash figure from the counter all evening
    /// over a wallet SAP refused.
    /// </remarks>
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

        foreach (var day in posted.GroupBy(payment => (CardCode: payment.CardCode.ToUpperInvariant(), payment.PaymentDate)))
        {
            var payments = day.OrderBy(payment => DailyIncomingPaymentBuilder.MethodOrder(payment.Method)).ToList();
            var first = payments[0];
            var reference = DailyIncomingPaymentBuilder.DayReferenceFor(first.PaymentDate, first.CardCode);

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var recipients = mappings.TryGetValue(first.CardCode, out var mapping)
                ? IncomingPaymentGlMappingAddresses.Parse(mapping.NotifyEmails)
                : [];

            if (recipients.Count == 0)
            {
                continue;
            }

            var covered = payments.Select(payment => payment.Id).ToList();
            var others = await context.DailyIncomingPayments.AsNoTracking()
                .Where(payment => payment.CardCode == first.CardCode
                                  && payment.PaymentDate == first.PaymentDate
                                  && ClaimingStatuses.Contains(payment.Status)
                                  && !covered.Contains(payment.Id))
                .ToListAsync(cancellationToken);

            var lines = await EmailLinesAsync(payments, cancellationToken);
            var partnerName = DailyIncomingPaymentEmailBody.PartnerName(first, mapping?.CardName);
            var subject = DailyIncomingPaymentEmailBody.Subject(payments, partnerName, lines, others);
            var body = DailyIncomingPaymentEmailBody.Render(payments, partnerName, lines, others);
            List<(byte[] content, string fileName, string mimeType)> attachments =
            [
                (DailyIncomingPaymentWorkbook.Build(payments, partnerName, lines),
                 DailyIncomingPaymentWorkbook.FileName(first.PaymentDate, partnerName),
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
                    logger.LogWarning(ex, "Daily payment email for {Reference} to {Recipient} failed.", reference, recipient);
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

            foreach (var payment in payments)
            {
                payment.EmailSentAtUtc = sent > 0 ? utcNow : null;
                payment.EmailError = failed.Count == 0
                    ? null
                    : Truncate($"Not delivered to {string.Join(", ", failed)}.", 1000);
            }

            if (sent > 0)
            {
                result.Emailed++;
            }

            await context.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>One row for each invoice, with what all of the payments applied to it.</summary>
    private async Task<List<DailyPaymentEmailLine>> EmailLinesAsync(
        IReadOnlyList<DailyIncomingPaymentEntity> payments,
        CancellationToken cancellationToken)
    {
        var lines = payments.SelectMany(payment => payment.Lines).ToList();
        var saleIds = lines.Where(line => line.DesktopSaleId != null).Select(line => line.DesktopSaleId!.Value).ToList();
        var consolidationIds = lines.Where(line => line.SaleConsolidationId != null).Select(line => line.SaleConsolidationId!.Value).ToList();
        var reservationIds = lines.Where(line => line.StockReservationId != null).Select(line => line.StockReservationId!.Value).ToList();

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

        return lines
            .GroupBy(line => line.InvoiceDocEntry)
            .OrderBy(invoice => invoice.First().InvoiceDocNum ?? invoice.Key)
            .Select(invoice =>
            {
                var line = invoice.First();
                var sale = line.DesktopSaleId is { } saleId ? sales.GetValueOrDefault(saleId)
                    : line.SaleConsolidationId is { } consolidationId ? consolidations.GetValueOrDefault(consolidationId)
                    : line.StockReservationId is { } reservationId ? reservations.GetValueOrDefault(reservationId)
                    : null;

                return new DailyPaymentEmailLine(
                    line.InvoiceDocNum,
                    line.InvoiceDocEntry,
                    sale?.Reference,
                    invoice.Sum(part => part.CashAmount),
                    invoice.Sum(part => part.TransferAmount + part.CreditAmount),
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
