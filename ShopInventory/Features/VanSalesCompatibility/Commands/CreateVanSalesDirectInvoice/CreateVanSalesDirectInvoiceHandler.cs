using System.Text.Json;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Mobile;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Stock;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.DesktopIntegration.Commands.CreateInvoiceDirect;
using ShopInventory.Features.ExceptionCenter;
using ShopInventory.Features.TradingCutoff;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.VanSalesCompatibility.Commands.CreateVanSalesDirectInvoice;

/// <summary>
/// A van sale made with signal: the invoice posts to SAP inside the request, and the rep waits for it.
/// </summary>
/// <remarks>
/// Since every handset gained a ZIMRA device this path also has a fiscal obligation, and it is the one
/// obligation that cannot be met later. The sale itself is safe the moment SAP accepts it — the money is
/// in a real invoice — but the receipt the handset signed exists only in the request that carried it and
/// on the device. If it is not stored here it is stored nowhere, the fiscalisation platform is never given
/// it, and the device's fiscal day closes short of a receipt whose number was spent. FDMS reconciles a day
/// against a contiguous chain, so a hole in it is not one missing sale, it is a day that cannot close.
///
/// <para>
/// The receipt is written as a <c>DesktopSaleEntity</c> under
/// <see cref="SaleSourceSystems.VanSalesOnline"/> — deliberately <b>not</b> under
/// <see cref="SaleSourceSystems.VanSales"/>. This sale is already represented by the confirmed
/// <c>StockReservation</c> the invoice posted from, so an offline-van row for it would be counted twice by
/// <c>VanSalesFactReader</c> and posted a second time by <c>VanSalesEndOfDayPostingService</c>. The row
/// written here carries the receipt and nothing else: it arrives already
/// <see cref="DesktopSaleConsolidationStatus.Consolidated"/>, with the posted document on it, so no
/// posting route can claim it.
/// </para>
/// </remarks>
public sealed class CreateVanSalesDirectInvoiceHandler(
    ApplicationDbContext db,
    IMediator mediator,
    IOptions<FiscalisationSettings> fiscalisationOptions,
    ILogger<CreateVanSalesDirectInvoiceHandler> logger,
    IStockReservationService reservations,
    VanSaleFiscalFirstPoster poster,
    IInvoiceQueueService queue,
    TradingCutoffGate tradingCutoff
) : IRequestHandler<CreateVanSalesDirectInvoiceCommand, ErrorOr<VanSalesDirectInvoiceResponse>>
{
    public async Task<ErrorOr<VanSalesDirectInvoiceResponse>> Handle(
        CreateVanSalesDirectInvoiceCommand command,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(command.Request.Type) &&
            !string.Equals(command.Request.Type, "INV", StringComparison.OrdinalIgnoreCase))
        {
            return Error.Validation(
                "VanSalesCompatibility.InvalidOrderType",
                "Only invoice payloads are supported by the direct van sales invoice endpoint.");
        }

        var user = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == command.UserId, cancellationToken);

        if (user is null || !user.IsActive)
        {
            return Error.Unauthorized("VanSalesCompatibility.Unauthenticated", "User is not authenticated.");
        }

        // Whether this handset was meant to sign for itself. Every van since the platform's devices came up
        // Online holds an office-fiscalised lease, and its unstamped sales are the normal case.
        var handsetSigns = fiscalisationOptions.Value.HandsetSigns(user.FiscalDeviceId);

        // Before anything reaches SAP, and that ordering is the whole point of putting it here.
        //
        // The switch says an unstamped van sale may not be accepted. Checking it after the post would
        // "refuse" a sale that already exists in SAP as a real A/R invoice — the handset would be told no,
        // would keep the sale, and the invoice would sit there with nothing pointing at it.
        if (fiscalisationOptions.Value.RefusesUnstampedVanSalesFrom(user.FiscalDeviceId) &&
            !command.Request.ClaimsReceiptSequence())
        {
            logger.LogError(
                "Van sale {Reference} was refused before posting: it carries no fiscal receipt and " +
                "Fiscalisation:RequireStampedVanSales is on. This handset is on a build older than the " +
                "signing release and cannot trade until it is updated.",
                command.Request.VanOrder);

            return Error.Validation(
                "VanSalesCompatibility.UnstampedSale",
                "This sale carries no fiscal receipt. Stamped receipts are now required, so it cannot be " +
                "accepted — update the handset to a build that signs receipts.");
        }

        // Today's trading cut-off, before anything is reserved or signed. A sale the handset already stamped
        // holds its receipt and is never refused for the hour; a resend of a sale already begun is let
        // through to find its own reservation and receipt below.
        if (!command.Request.ClaimsReceiptSequence())
        {
            var cutoff = await tradingCutoff.CheckAsync(
                SaleBusinesses.Vans,
                user.Id,
                TradingCutoffGate.Sale,
                command.Request.VanOrder,
                cancellationToken,
                token => TradingCutoffResends.IsKnownVanSaleAsync(db, command.Request.VanOrder, token));
            if (cutoff.IsError)
            {
                return cutoff.Errors;
            }
        }

        var warehouseCode = VanSalesCompatibilityMapper.ResolveAssignedWarehouseCode(user);
        if (string.IsNullOrWhiteSpace(warehouseCode))
        {
            return Error.Validation(
                "VanSalesCompatibility.MissingWarehouse",
                "An assigned warehouse is required for van sales invoicing.");
        }

        var costCentreCode = VanSalesCompatibilityMapper.ResolveAssignedCostCentreCode(user);
        if (string.IsNullOrWhiteSpace(costCentreCode))
        {
            return Error.Validation(
                "VanSalesCompatibility.MissingCostCentre",
                "An assigned cost centre is required for van sales invoicing.");
        }

        var customer = await ResolveCustomerAsync(
            command.Request,
            user,
            cancellationToken);
        if (customer is null)
        {
            return Error.Validation(
                "VanSalesCompatibility.InvalidCustomer",
                "The selected customer is not assigned to the current user.");
        }

        var invoiceRequest = VanSalesCompatibilityMapper.MapInvoiceRequest(
            command.Request,
            customer,
            warehouseCode,
            costCentreCode);

        // The last point at which the caller going away stops the sale: only the user and its scope have
        // been read, and nothing is reserved, signed or posted yet, so there is nothing to finish.
        cancellationToken.ThrowIfCancellationRequested();

        return await SellAsync(command, invoiceRequest, customer, warehouseCode, costCentreCode, handsetSigns);
    }

    /// <summary>
    /// The sale, from its reservation to its answer. Once started it runs to the end.
    /// </summary>
    /// <remarks>
    /// <para><b>It takes no token, and that is the guard.</b> ASP.NET binds the request's token to
    /// <c>HttpContext.RequestAborted</c>, and a van handset hangs up after 30 seconds. On 2026-10-07 sales
    /// order conversions waiting on SAP inside their reservation outlived that: the hang-up cancelled them
    /// mid-way and the server answered "The operation was canceled" to nobody. This sale reserves through
    /// the same service. Run to the end instead, the work is done once, and the handset's resend under the
    /// same van order finds its own reservation and receipt and is handed that receipt.</para>
    ///
    /// <para>Nothing waits forever for want of a token. Every SAP read is bounded by the client's own
    /// budget, and the fiscal device by its own timeout; the request's token only ever added a deadline the
    /// work did not need and the caller had already stopped waiting for.</para>
    /// </remarks>
    private async Task<ErrorOr<VanSalesDirectInvoiceResponse>> SellAsync(
        CreateVanSalesDirectInvoiceCommand command,
        CreateDesktopInvoiceRequest invoiceRequest,
        VanSalesCustomerResolution customer,
        string warehouseCode,
        string costCentreCode,
        bool handsetSigns)
    {
        // Deliberately and literally CancellationToken.None — see the remarks. Held in a local so that a
        // future edit adding a call here cannot quietly reintroduce the request token.
        var unstoppable = CancellationToken.None;

        // A sale the handset did not stamp is fiscalised here — before SAP, not after. A stamped one already
        // carries its receipt and keeps the path below, where the server must not sign it a second time.
        if (!command.Request.ClaimsReceiptSequence())
        {
            return await FiscaliseThenPostAsync(command, invoiceRequest, handsetSigns);
        }

        var result = await mediator.Send(
            new CreateInvoiceDirectCommand(invoiceRequest, command.UserId.ToString()),
            unstoppable);

        if (result.IsError)
        {
            return result.Errors;
        }

        // The money is in SAP; the receipt row is a durable obligation the caller no longer governs.
        await PersistSignedReceiptAsync(
            command.Request,
            result.Value,
            customer,
            command.UserId,
            warehouseCode,
            costCentreCode);

        return VanSalesCompatibilityMapper.MapInvoiceResponse(
            result.Value, command.Request.VanOrder, command.Request);
    }

    /// <summary>
    /// An unstamped van sale: reserve the stock, fiscalise, then post — in that order.
    /// </summary>
    /// <remarks>
    /// <para><b>The order is the point.</b> The handsets in the fleet sign nothing (the build fiscalises at
    /// the office), so this server is the only thing that can give the customer a receipt, and a receipt is
    /// what the rep hands over. It used to be requested after the invoice, in the background and in memory:
    /// the handset was answered before the device had signed, printed a slip with no verification code, and
    /// a restart lost the fiscalisation outright. See <see cref="VanSaleFiscalFirstPoster"/> for what keeps
    /// signing first from producing a receipt the books cannot take.</para>
    ///
    /// <para><b>What the rep is told.</b> Until the device signs, the sale can still be refused, and is:
    /// nothing was issued and nothing was charged, so saying so is the truth. Once it signs, the sale is
    /// never refused again — a SAP outage is answered with the receipt and <c>was_queued</c>, and the queue
    /// posts the invoice. A device that cannot say whether it signed is the one answer that is neither: the
    /// rep is told not to sell the goods again, and the sale waits for a person.</para>
    ///
    /// <para>A retry arrives under the same <c>van_order</c> — the handset keeps it for as long as the basket
    /// is unchanged — and finds its own reservation and receipt row, so the device is asked for an existing
    /// receipt before anything is signed. One that finds only a reservation that lapsed with nothing signed
    /// against it reserves afresh — see <see cref="SetAsideLapsedReservationAsync"/>.</para>
    ///
    /// <para>Nothing here takes the request's token, the reservation and the device's question included
    /// (see <see cref="SellAsync"/>). From a signed receipt on, it is the record of a sale that happened, and
    /// the handset going away must not stop it being written.</para>
    /// </remarks>
    private async Task<ErrorOr<VanSalesDirectInvoiceResponse>> FiscaliseThenPostAsync(
        CreateVanSalesDirectInvoiceCommand command,
        CreateDesktopInvoiceRequest invoiceRequest,
        bool handsetSigns)
    {
        var persist = CancellationToken.None;
        var reference = command.Request.VanOrder?.Trim();

        if (string.IsNullOrEmpty(reference))
        {
            // The van order is the receipt's permanent number and the only thing a retry can find it by.
            return Error.Validation(
                "VanSalesCompatibility.MissingVanOrder",
                "This sale carries no van order reference, so it cannot be fiscalised.");
        }

        // A resend of a sale the fiscal device refused. Its stock was let go when it was refused, so it is
        // checked again and held again before the existing reservation is reused below.
        var resumed = await UnsignedHold.ResumeAsync(db, reservations, reference, VanSaleFiscalFirstPoster.PostingHold);

        if (resumed.IsShort)
        {
            var shortfall = string.Join("; ", resumed.Shortfall!
                .Select(error => error.Message)
                .Where(message => !string.IsNullOrWhiteSpace(message)));

            logger.LogWarning(
                "Van sale {Reference} was resent after the fiscal device refused it, and the van no longer holds " +
                "the goods: {Shortfall}",
                reference,
                shortfall);

            return Errors.DesktopIntegration.ReservationFailed(
                string.IsNullOrWhiteSpace(shortfall) ? "The van no longer holds the stock for this sale." : shortfall);
        }

        if (resumed.Resumed)
        {
            logger.LogInformation(
                "Van sale {Reference} was resent after the fiscal device refused it; its stock was checked again " +
                "and is held again",
                reference);
        }

        var existing = await reservations.GetReservationByExternalReferenceAsync(reference, persist);

        if (existing is { SAPDocNum: null } &&
            existing.Status is ReservationStatus.Expired or ReservationStatus.Failed)
        {
            await SetAsideLapsedReservationAsync(existing.ReservationId, existing.Status, reference);

            // Read again whether or not this request was the one that set it aside: a concurrent resend may
            // have done it and reserved afresh already, and a reservation that turned out to have a receipt
            // behind it is still there and goes on as before.
            existing = await reservations.GetReservationByExternalReferenceAsync(reference, persist);
        }

        string reservationId;

        var reservationRequest = CreateInvoiceDirectHandler.ToReservationRequest(
            invoiceRequest, reference, (int)VanSaleFiscalFirstPoster.PostingHold.TotalMinutes);
        reservationRequest.Notes = invoiceRequest.Comments;
        reservationRequest.RequiresFiscalization = true;

        if (existing is null)
        {
            var created = await reservations.CreateReservationAsync(
                reservationRequest, command.UserId.ToString(), persist);

            if (!created.Success || created.Reservation is null)
            {
                // The stock refusal, when it is one. Before the device, so nothing has been issued.
                var reasons = created.Errors?.Select(error => error.Message).Where(m => !string.IsNullOrWhiteSpace(m))
                              ?? [];

                return Errors.DesktopIntegration.ReservationFailed(
                    string.Join("; ", new[] { created.Message }.Concat(reasons).Where(m => !string.IsNullOrWhiteSpace(m))));
            }

            reservationId = created.Reservation.ReservationId;
        }
        else
        {
            reservationId = existing.ReservationId;
        }

        // Signed here, posted by the queue. The rep is waiting at the counter for the receipt, and the
        // receipt and the sale number both exist before SAP is asked; waiting on SAP as well only made every
        // sale slower. PostQueuedVanInvoices posts it within seconds through this same reservation.
        var fiscalFirst = new VanSaleFiscalFirstRequest(
            reservationId,
            DocDate: invoiceRequest.DocDate,
            DocDueDate: invoiceRequest.DocDueDate,
            NumAtCard: invoiceRequest.NumAtCard,
            Comments: invoiceRequest.Comments,
            AmountPaid: SettledAmount(command.Request),
            MayAlreadyBeFiscalised: existing is not null,
            PostToSapNow: false);

        var outcome = await poster.FiscaliseThenPostAsync(fiscalFirst, persist);

        if (outcome.Sale is not null && handsetSigns && outcome.IsFiscalised)
        {
            // Where the handset is meant to stamp for itself, a sale that arrives unstamped is still the
            // rollout signal the fiscalisation console counts. Where it is not — every handset on an
            // office-fiscalised lease — there is no chain for it to be
            // missing from, so the row says there is nothing to ingest. Marking those Unstamped listed every
            // online van sale after the cut-over as "Never stamped — do not retry", fiscalised or not.
            outcome.Sale.ReceiptIngestStatus = DesktopSaleReceiptIngestStatus.Unstamped;
            await db.SaveChangesAsync(persist);
        }

        switch (outcome.Status)
        {
            case VanSaleFiscalFirstStatus.Posted:
                return VanSalesCompatibilityMapper.MapFiscalFirstResponse(outcome, reference, reservationId, null);

            case VanSaleFiscalFirstStatus.AwaitingSap:
            {
                var queued = await QueueForPostingAsync(
                    reservationRequest, reservationId, command.UserId, outcome);

                if (queued is null && outcome.Deferred)
                {
                    // The queue would not take it, so nothing would ever post it. Post it now, the way this
                    // route did before the queue took over; the sale is signed, so the device is not asked.
                    outcome = await poster.FiscaliseThenPostAsync(
                        fiscalFirst with { MayAlreadyBeFiscalised = true, PostToSapNow = true },
                        persist);

                    if (outcome.Status == VanSaleFiscalFirstStatus.AwaitingSap)
                    {
                        queued = await QueueForPostingAsync(
                            reservationRequest, reservationId, command.UserId, outcome);
                    }
                }

                return VanSalesCompatibilityMapper.MapFiscalFirstResponse(outcome, reference, reservationId, queued);
            }

            case VanSaleFiscalFirstStatus.FiscalUnresolved:
                // Queued straight to review, so it holds its stock and a person sees it. Marked as started, so
                // a Retry has InvoicePostingJob ask the device for the receipt before it signs anything.
                await QueueForPostingAsync(reservationRequest, reservationId, command.UserId, outcome);

                return Error.Conflict(
                    "VanSalesCompatibility.FiscalOutcomeUnknown",
                    "The fiscal device did not confirm whether this sale's receipt was issued. Do not sell these " +
                    "goods again — the office will check the device and confirm the sale.");

            case VanSaleFiscalFirstStatus.FiscalUnchecked:
                await ReleaseUnsignedAsync(reference, reservationId, outcome.Error);
                return Error.Failure(
                    "VanSalesCompatibility.FiscalDeviceUnavailable",
                    "The fiscal device could not be reached, so this sale was not completed and nothing was " +
                    "charged. Submit the same basket again in a moment.");

            case VanSaleFiscalFirstStatus.FiscalFailed:
                // Nothing was sold, so the stock is let go. Resubmitting the same basket checks it again and
                // holds it again (UnsignedHold). The rep is not told the device's reason, which is written for
                // the office; the office reads it on the sale's FiscalError.
                await ReleaseUnsignedAsync(reference, reservationId, outcome.Error);
                return Error.Failure(
                    "VanSalesCompatibility.FiscalisationFailed",
                    "The sale could not be fiscalised, so it was not completed and nothing was charged. " +
                    "Submit the same basket again in a few minutes. If it still fails, call the office.");

            default:
                if (existing is { Status: ReservationStatus.Confirmed, SAPDocNum: not null })
                {
                    // Posted before signing moved ahead of it, by an older build of this route, and now resent.
                    // The invoice exists; answer with it rather than refusing a sale that already happened.
                    return VanSalesCompatibilityMapper.MapInvoiceResponse(
                        new ConfirmReservationResponseDto
                        {
                            Success = true,
                            Message = "Invoice already exists for this van order",
                            ReservationId = existing.ReservationId,
                            SAPDocEntry = existing.SAPDocEntry,
                            SAPDocNum = existing.SAPDocNum
                        },
                        reference);
                }

                return Error.Validation("VanSalesCompatibility.SaleNotPostable", outcome.Error ?? "This sale cannot be posted.");
        }
    }

    /// <summary>
    /// Lets go of a refused sale's stock, so the van does not read it as sold. See <see cref="UnsignedHold"/>.
    /// </summary>
    private async Task ReleaseUnsignedAsync(string reference, string reservationId, string? why)
    {
        try
        {
            if (await UnsignedHold.ReleaseAsync(db, reservationId, why))
            {
                logger.LogInformation(
                    "Van sale {Reference} was not signed; released reservation {ReservationId}. A resend under the " +
                    "same reference checks the stock again and holds it again. Reason: {Reason}",
                    reference,
                    reservationId,
                    why);
            }
        }
        catch (Exception ex)
        {
            // The refusal still stands. The hold lapses on its own, as it did before this release existed.
            logger.LogWarning(
                ex,
                "Could not release reservation {ReservationId} after van sale {Reference} was not signed",
                reservationId,
                reference);
        }
    }

    /// <summary>
    /// Frees a van order whose reservation lapsed before its sale was ever signed, so the resend can reserve
    /// afresh.
    /// </summary>
    /// <remarks>
    /// <para><b>The stuck basket this exists for.</b> A first attempt that reserved the stock and then died —
    /// the handset giving up at two minutes, which cancels the request, or the API restarting — leaves a
    /// reservation and nothing else. An hour later the clock expires it. The handset keeps the van order for as
    /// long as the basket is unchanged and tells the rep to send it again unchanged, and every resend then met
    /// that expired reservation and was refused by <see cref="VanSaleFiscalFirstPoster"/>: "is Expired, so its
    /// stock is not held. Nothing was signed." Nothing ever would be. The sale was in no list, because no
    /// receipt row was ever written, and the one basket the rep was told not to change could never be sent.</para>
    ///
    /// <para><b>Why set aside rather than reopened.</b> Its batch allocations are an hour or more old, and the
    /// stock it once held has been free for anyone since. Reserving afresh runs the same stock check and batch
    /// choice as a first attempt; reopening the old row would sign a receipt over a hold nobody re-checked.
    /// The row is kept, under a suffixed reference, so what happened stays on the record — the reference index
    /// is unique, which is why it cannot simply stay where it is.</para>
    ///
    /// <para><b>Only what nothing stands behind.</b> The receipt row is written before the device is called, so
    /// no row under this reference means the device was never asked; no queue entry and no SAP document mean
    /// nothing is owed to SAP either. All of that is in the update's own WHERE, so a receipt written between
    /// the read and this call keeps the reservation where it is. A Cancelled reservation is left alone: a
    /// person ended it, and a resend is not theirs to overrule.</para>
    /// </remarks>
    private async Task SetAsideLapsedReservationAsync(
        string reservationId,
        string status,
        string reference)
    {
        var now = DateTime.UtcNow;
        var suffix = $"~lapsed-{now:yyyyMMddHHmmss}";

        // ExternalReferenceId is 100 wide. A van order is a fraction of that, but the suffix must never be the
        // part that is cut.
        var setAsideAs = reference[..Math.Min(reference.Length, 100 - suffix.Length)] + suffix;

        var reason =
            $"{status} before its sale was signed. A resend of {reference} at {now:yyyy-MM-dd HH:mm:ss} UTC " +
            "set it aside and reserved the stock afresh.";

        var setAside = await db.StockReservations
            .Where(row => row.ReservationId == reservationId
                && row.ExternalReferenceId == reference
                && (row.Status == ReservationStatus.Expired || row.Status == ReservationStatus.Failed)
                && row.SAPDocNum == null
                && !db.DesktopSales.Any(sale => sale.ExternalReferenceId == reference)
                && !db.InvoiceQueue.Any(queued =>
                    queued.ReservationId == reservationId || queued.ExternalReference == reference))
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(row => row.ExternalReferenceId, setAsideAs)
                    .SetProperty(row => row.CancellationReason, reason),
                CancellationToken.None);

        if (setAside == 0)
        {
            return;
        }

        // The read above tracked the row through this same context, and ExecuteUpdate does not touch tracked
        // copies. Left tracked, it would still claim the van order the database has just freed.
        foreach (var entry in db.ChangeTracker.Entries<StockReservationEntity>()
                     .Where(entry => entry.Entity.ReservationId == reservationId)
                     .ToList())
        {
            foreach (var line in entry.Entity.Lines.ToList())
            {
                foreach (var batch in line.BatchAllocations.ToList())
                {
                    db.Entry(batch).State = EntityState.Detached;
                }

                db.Entry(line).State = EntityState.Detached;
            }

            entry.State = EntityState.Detached;
        }

        logger.LogWarning(
            "Van sale {Reference} was resent after its reservation {ReservationId} had lapsed ({Status}) with " +
            "nothing signed against it. Set aside as {SetAsideAs}; the resend reserves the stock afresh.",
            reference,
            reservationId,
            status,
            setAsideAs);
    }

    /// <summary>
    /// Hands a sale the device has already been asked to sign to the invoice queue — to be posted, or to be
    /// reviewed. See <see cref="IInvoiceQueueService.EnqueueSignedVanSaleAsync"/>, which a sales order
    /// converted on a van writes through as well, so the two cannot disagree about what the entry carries.
    /// </summary>
    private Task<InvoiceQueueResultDto?> QueueForPostingAsync(
        CreateStockReservationRequest reservationRequest,
        string reservationId,
        Guid userId,
        VanSaleFiscalFirstOutcome outcome) =>
        queue.EnqueueSignedVanSaleAsync(
            reservationRequest, reservationId, userId.ToString(), outcome, salesOrderId: null, CancellationToken.None);

    /// <summary>Money the business kept: the tender less the change, never below zero.</summary>
    private static decimal SettledAmount(VanSalesOrderRequest request) =>
        Math.Max(
            0m,
            Convert.ToDecimal(request.AmountPaid, System.Globalization.CultureInfo.InvariantCulture)
            - Convert.ToDecimal(request.Change, System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Stores the receipt the handset signed, so the drain can hand it to the fiscalisation platform.
    /// </summary>
    /// <remarks>
    /// <b>After the post, and it can never fail the sale.</b> Both halves of that are deliberate.
    ///
    /// <para>
    /// After, because until SAP has accepted the invoice there is no sale to attach a receipt to, and a
    /// row written before a post that then failed would claim a fiscal document for a sale that does not
    /// exist. It also has to be after because the posted document number belongs on the row: that is what
    /// ties the ZIMRA receipt to the SAP invoice for anyone reconciling the two.
    /// </para>
    ///
    /// <para>
    /// And it cannot fail the sale, because by the time it runs the money has reached SAP. Throwing here
    /// would tell the handset the sale failed, and a handset told that re-sends — against an invoice that
    /// already exists, which the reservation's own idempotency then has to catch. A receipt that could not
    /// be written is a serious incident and is logged as one; it is not a reason to lie to the rep about
    /// where the customer's money went.
    /// </para>
    ///
    /// <para>
    /// It writes through the same request-scoped context <c>StockReservationService</c> used, whose own
    /// work is committed by the time control returns here. A failure is therefore isolated by detaching
    /// what this method added, so a half-built row cannot ride along on somebody else's later save.
    /// </para>
    ///
    /// <para>
    /// <b>And it never takes the request's token.</b> ASP.NET binds that to
    /// <c>HttpContext.RequestAborted</c>, so passing it here would make the one thing that must happen
    /// after the post the one thing a disconnect cancels. The vans on this path sell at the edge of
    /// coverage: a handset that drops the connection while waiting for the reply is the ordinary case,
    /// not the exotic one, and it arrives precisely in the window between SAP accepting the invoice and
    /// this row being written. The result would be the exact loss this method exists to prevent, and it
    /// would look like a clean cancellation in the logs. Same rule, same reason, as the last safe abort
    /// in <c>ConsolidateDailySalesHandler</c> and <c>CreateTransferRequestHandler</c>: past the commit
    /// point the caller going away must not be able to stop the record of what was committed.
    /// </para>
    /// </remarks>
    private async Task PersistSignedReceiptAsync(
        VanSalesOrderRequest request,
        ConfirmReservationResponseDto posted,
        VanSalesCustomerResolution customer,
        Guid userId,
        string warehouseCode,
        string costCentreCode)
    {
        // Deliberately and literally CancellationToken.None — see the remarks above. Held in a local so
        // that a future edit adding a read here cannot quietly reintroduce the request token.
        var persist = CancellationToken.None;

        var reference = request.VanOrder?.Trim();

        if (string.IsNullOrWhiteSpace(reference))
        {
            // Nothing to key the row on, and ExternalReferenceId is the unique index. A sale with no
            // van_order predates the fiscal contract entirely and carries no receipt to store.
            return;
        }

        DesktopSaleEntity? sale = null;

        try
        {
            // A handset that lost the reply re-sends, and the reservation answers the second request with
            // the invoice the first one posted. The receipt is already stored from that first attempt, and
            // the unique index on ExternalReferenceId would turn the duplicate into a failed save.
            var alreadyStored = await db.DesktopSales
                .AsNoTracking()
                .AnyAsync(existing => existing.ExternalReferenceId == reference, persist);

            if (alreadyStored)
            {
                return;
            }

            sale = BuildReceiptRow(request, posted, customer, userId, warehouseCode, costCentreCode, reference);

            // Before the insert, not after it. The row is subject to CK_DesktopSaleLines_Quantity_Positive
            // and the non-negative money constraints, and a constraint violation arrives as an opaque
            // provider exception naming a constraint rather than the field that was wrong — a poor thing
            // to be told about a receipt that is now unrecoverable. The offline handler validates the same
            // shape up front (IngestVanSalesOfflineSalesHandler.Validate); this path had nothing.
            var invalid = DescribeUnstorableRow(sale);

            if (invalid is not null)
            {
                logger.LogError(
                    "Online van sale {Reference} posted to SAP as {SapDocNum} but its signed ZIMRA receipt " +
                    "cannot be stored: {Reason} The sale stands and the customer holds the printed " +
                    "receipt, but the receipt on that handset is now one this server cannot account for — " +
                    "nothing will hand it to the fiscalisation platform, and device {FiscalDeviceId} " +
                    "fiscal day {FiscalDayNo} will close short of receipt {ReceiptGlobalNo}. FDMS " +
                    "reconciles a day against a contiguous chain. This needs a person.",
                    reference,
                    posted.SAPDocNum,
                    invalid,
                    request.FiscalDeviceId,
                    request.FiscalDayNo,
                    request.ReceiptGlobalNo);

                await RaiseReceiptStorageIncidentAsync(reference, request, posted, invalid, persist);
                return;
            }

            db.DesktopSales.Add(sale);
            await db.SaveChangesAsync(persist);

            if (sale.ReceiptIngestStatus == DesktopSaleReceiptIngestStatus.Unstamped)
            {
                logger.LogWarning(
                    "Online van sale {Reference} on device {FiscalDeviceId} was never stamped — the handset " +
                    "is on a build older than the signing release, so the server fiscalised the invoice on " +
                    "a device that is not this van's. Nothing is blocked and the sale is safe, but the " +
                    "receipt is on the wrong chain. Update this handset, then turn on " +
                    "Fiscalisation:RequireStampedVanSales once the fleet is done.",
                    reference,
                    request.FiscalDeviceId);
            }
            else if (sale.ReceiptIngestStatus == DesktopSaleReceiptIngestStatus.Unsignable)
            {
                logger.LogError(
                    "Online van sale {Reference} arrived without a usable device signature, so its ZIMRA " +
                    "receipt cannot be submitted. Receipt {ReceiptGlobalNo}/{ReceiptCounter} on device " +
                    "{FiscalDeviceId}, fiscal day {FiscalDayNo}. Its number is spent, so every later receipt " +
                    "from this handset is blocked behind it. SAP invoice {SapDocNum} is posted and correct; " +
                    "the fiscal side needs a person.",
                    reference,
                    request.ReceiptGlobalNo,
                    request.ReceiptCounter,
                    request.FiscalDeviceId,
                    request.FiscalDayNo,
                    posted.SAPDocNum);
            }
        }
        catch (Exception ex)
        {
            if (sale is not null)
            {
                // Otherwise the failed insert stays tracked as Added and the next SaveChanges on this
                // request's context — anyone's — retries it and fails for the same reason. The lines go
                // with it: detaching a principal does not detach its dependents, and a set of orphaned
                // Added lines would fail the very SaveChanges that writes the incident below.
                //
                // Over a copy, because detaching a line makes EF fix up the navigation and remove it from
                // sale.Lines, which is the collection being walked.
                foreach (var line in sale.Lines.ToList())
                {
                    db.Entry(line).State = EntityState.Detached;
                }

                db.Entry(sale).State = EntityState.Detached;
            }

            logger.LogError(
                ex,
                "Online van sale {Reference} posted to SAP as {SapDocNum} but its signed ZIMRA receipt " +
                "could not be stored. The sale stands and the customer holds the printed receipt, but " +
                "the receipt on that handset is now one this server cannot account for: nothing will hand " +
                "it to the fiscalisation platform, device {FiscalDeviceId} fiscal day {FiscalDayNo} will " +
                "close short of receipt {ReceiptGlobalNo}, and FDMS reconciles a day against a contiguous " +
                "chain. Worse, the shortfall is invisible to the check that would catch it — with no row " +
                "on this table the fiscal day lifecycle counts this device-day as settled, closes it and " +
                "uploads it, and FDMS refuses the day. This needs a person.",
                reference,
                posted.SAPDocNum,
                request.FiscalDeviceId,
                request.FiscalDayNo,
                request.ReceiptGlobalNo);

            await RaiseReceiptStorageIncidentAsync(
                reference, request, posted, $"The receipt row could not be written: {ex.Message}", persist);
        }
    }

    /// <summary>
    /// Why this row cannot be stored, or null if it can.
    /// </summary>
    /// <remarks>
    /// Every rule here is one the database would otherwise enforce as a check constraint or a NOT NULL,
    /// stated in the terms of the payload that broke it. Discovering a bad quantity as
    /// <c>CK_DesktopSaleLines_Quantity_Positive</c>, on a receipt that is already printed and already
    /// spent a number, tells whoever reads the incident nothing about which line to look at.
    ///
    /// <para>
    /// The empty-cart case is not a constraint but belongs with them: the platform refuses a receipt with
    /// no lines outright, so a row carrying none could never be handed over even if it stored cleanly.
    /// </para>
    /// </remarks>
    private static string? DescribeUnstorableRow(DesktopSaleEntity sale)
    {
        if (sale.Lines.Count == 0)
        {
            return "the sale carries no line items, and a receipt with no lines is one the platform refuses.";
        }

        foreach (var line in sale.Lines)
        {
            if (string.IsNullOrWhiteSpace(line.ItemCode))
            {
                return $"line {line.LineNum} has no item code.";
            }

            if (line.Quantity <= 0m)
            {
                return $"line {line.LineNum} ({line.ItemCode}) has a quantity of {line.Quantity}, which must be above zero.";
            }

            if (line.UnitPrice < 0m || line.LineTotal < 0m)
            {
                return $"line {line.LineNum} ({line.ItemCode}) is priced negatively at {line.UnitPrice} a unit.";
            }
        }

        if (sale.TotalAmount < 0m || sale.VatAmount < 0m || sale.AmountPaid < 0m)
        {
            return $"the sale totals are negative: {sale.TotalAmount} total, {sale.VatAmount} VAT, {sale.AmountPaid} paid.";
        }

        return null;
    }

    /// <summary>
    /// Puts a lost receipt in front of a person, because a log line is not a control.
    /// </summary>
    /// <remarks>
    /// The log already says what happened, and on its own that is where this ends: nothing polls the logs
    /// and nothing else on this server will ever notice. What makes it urgent rather than untidy is that
    /// the loss also disables its own detector. <c>FiscalDayLifecycleService.CountOutstandingReceiptsAsync</c>
    /// counts a device-day's outstanding receipts by reading this table, so a receipt with no row here is
    /// not outstanding — it is absent. The day therefore looks settled, is auto-closed, packaged and
    /// uploaded, and FDMS refuses it for a gap nobody on this side can see.
    ///
    /// <para>
    /// Raised the way <c>CreditNoteService</c> and <c>PaymentGatewayService</c> raise theirs, as an
    /// <c>ExceptionCenterIncidentEntity</c>, so it reaches the Exception Center where fiscal failures are
    /// already worked. <c>CanRetry</c> is false: there is no button that can re-obtain a receipt that
    /// exists only on a handset, and offering one would suggest otherwise. The way back is to read the
    /// receipt off the device.
    /// </para>
    ///
    /// <para>
    /// Its own try/catch, and only a warning if it fails. It is raised on paths that are already handling
    /// a failure — one of them a failed <c>SaveChanges</c> on this very context — so it is exactly the
    /// call most likely to fail again, and throwing would replace a logged loss with an exception thrown
    /// at a handset whose sale succeeded.
    /// </para>
    /// </remarks>
    private async Task RaiseReceiptStorageIncidentAsync(
        string reference,
        VanSalesOrderRequest request,
        ConfirmReservationResponseDto posted,
        string reason,
        CancellationToken cancellationToken)
    {
        try
        {
            var now = DateTime.UtcNow;

            var incident = new ExceptionCenterIncidentEntity
            {
                Source = ExceptionCenterSources.VanSaleReceiptStorage,
                Category = "Fiscalisation",
                Title = "Signed van receipt could not be stored",
                Reference = Truncate(reference, 200),
                Status = "RequiresReview",
                SourceSystem = Truncate(
                    $"Device {request.FiscalDeviceId}, fiscal day {request.FiscalDayNo}", 50),
                Provider = "Fiscalisation",
                LastError = Truncate(
                    $"{reason} SAP invoice {posted.SAPDocNum} is posted and correct, so the money is safe " +
                    $"and the customer holds a printed ZIMRA receipt — but this server has no record of " +
                    $"that receipt and cannot hand it to the fiscalisation platform. Receipt " +
                    $"{request.ReceiptGlobalNo}/{request.ReceiptCounter} on device {request.FiscalDeviceId}, " +
                    $"fiscal day {request.FiscalDayNo}. Because no row exists, the fiscal day lifecycle " +
                    $"reads this device-day as settled and will close and upload it; FDMS then refuses the " +
                    $"day for a gap this server cannot see. Recover the receipt from the handset.",
                    2000),
                RetryCount = 0,
                MaxRetries = 0,
                CanRetry = false,
                CreatedAtUtc = now,
                OccurredAtUtc = now,
                DetailsJson = JsonSerializer.Serialize(new
                {
                    VanOrder = reference,
                    SapDocEntry = posted.SAPDocEntry,
                    SapDocNum = posted.SAPDocNum,
                    request.FiscalDeviceId,
                    request.FiscalDayNo,
                    request.ReceiptGlobalNo,
                    request.ReceiptCounter,
                    request.VerificationCode,
                    Reason = reason
                })
            };

            db.ExceptionCenterIncidents.Add(incident);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to raise the lost-receipt incident for online van sale {Reference}. The loss is " +
                "recorded in the error above it and nowhere else.",
                reference);
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    /// <summary>
    /// The row that carries the receipt. Everything on it that is not the receipt exists to keep some
    /// other route from mistaking it for work.
    /// </summary>
    private static DesktopSaleEntity BuildReceiptRow(
        VanSalesOrderRequest request,
        ConfirmReservationResponseDto posted,
        VanSalesCustomerResolution customer,
        Guid userId,
        string warehouseCode,
        string costCentreCode,
        string reference)
    {
        var lines = request.Items.Select((item, index) =>
        {
            // The tax-inclusive unit price the receipt was signed over. Rounded here only to produce the
            // line total, exactly as the handset's composer does — the price itself is stored as sent.
            var unitPrice = Convert.ToDecimal(item.Price, System.Globalization.CultureInfo.InvariantCulture);

            return new DesktopSaleLineEntity
            {
                LineNum = index,
                ItemCode = item.Code.Trim(),
                ItemDescription = item.Description,
                Quantity = item.Quantity,
                UnitPrice = unitPrice,
                LineTotal = Math.Round(unitPrice * item.Quantity, 2, MidpointRounding.AwayFromZero),
                WarehouseCode = warehouseCode,

                // Carried so the signed receipt can be rebuilt for the platform. Order matters as much as
                // the values do — the receipt was signed over these lines in the order they arrived.
                TaxCode = item.TaxCode,
                TaxId = item.TaxId,
                TaxPercent = item.TaxPercent,
                HsCode = item.HsCode
            };
        }).ToList();

        var total = lines.Sum(line => line.LineTotal);

        var sale = new DesktopSaleEntity
        {
            ExternalReferenceId = reference,
            SourceSystem = SaleSourceSystems.VanSalesOnline,
            CardCode = customer.PostingCardCode,
            CardName = request.Reference,
            RouteCustomerId = customer.RouteCustomerId,
            RouteCustomerCode = customer.RouteCustomerCode,
            RouteCustomerName = customer.RouteCustomerName,

            // The trading day the invoice posted against, so the two records agree about which day this
            // sale belongs to even though only the reservation is counted for it.
            DocDate = (VanSalesCompatibilityMapper.ParseLegacyDate(request.DueDate) ?? DateTime.UtcNow).Date,
            NumAtCard = reference,

            // Derived from the lines the same way the handset's composer derives the printed total, which
            // is the same way the platform will derive it again: Σ round(price × qty). The receipt is
            // signed over the lines, not over a total, so a total sent separately would be a second
            // opinion about a number that has exactly one right answer.
            TotalAmount = total,
            VatAmount = lines.Sum(TaxInclusivePortion),
            Currency = string.IsNullOrWhiteSpace(request.Currency) ? "USD" : request.Currency.Trim(),

            // SAP already holds the invoice. Consolidated with the document on it is what stops every
            // posting route — the 18:00 consolidation, the van mop-up, the desktop posting job — from
            // treating this row as a sale still owed to SAP and invoicing it a second time.
            //
            // Consolidated even in the one case where SAP does not hold it yet: when the circuit was open
            // the reservation was queued instead, and the queue will post it. Either way the document is
            // the reservation's to produce and never this row's, and marking it Pending would offer a
            // duplicate invoice to whichever job noticed first.
            ConsolidationStatus = DesktopSaleConsolidationStatus.Consolidated,
            SapDocEntry = posted.SAPDocEntry,
            SapDocNum = posted.SAPDocNum,
            PostedAt = posted.SAPDocNum.HasValue ? DateTime.UtcNow : null,

            WarehouseCode = warehouseCode,
            CostCentreCode = costCentreCode,
            PaymentMethod = string.IsNullOrWhiteSpace(request.PaymentMethod)
                ? null
                : request.PaymentMethod.Trim(),
            // Settled, not tendered. `amount_paid` on this DTO sits next to `change`, so it is what the
            // customer handed over — 100.00 against a 92.50 sale when they paid with a note. AmountPaid
            // on this table means money the business kept: the offline van DTO has no `change` field and
            // sends exactly that, and every reader that sums this column is reconciling cash. Storing the
            // tender here would inflate that sum by the change given, silently and only on this one
            // source. Floored at zero because the column is check-constrained non-negative and a handset
            // that reported change larger than the tender is describing something else entirely.
            AmountPaid = Math.Max(
                0m,
                Convert.ToDecimal(request.AmountPaid, System.Globalization.CultureInfo.InvariantCulture)
                - Convert.ToDecimal(request.Change, System.Globalization.CultureInfo.InvariantCulture)),
            CreatedBy = userId.ToString(),
            CreatedAt = DateTime.UtcNow,
            Lines = lines
        };

        sale.ApplySignedReceipt(
            request,
            "The handset stamped no fiscal receipt for this sale, so the server fiscalised the SAP invoice " +
            "instead — on a device that is not this van's. The customer has a receipt and ZIMRA has a " +
            "record, but not on this handset's chain. Update the handset.");

        return sale;
    }

    /// <summary>
    /// The tax inside a tax-inclusive line total, for reporting only.
    /// </summary>
    /// <remarks>
    /// Not part of the signature and never sent to the platform, which derives the whole tax block itself
    /// from the lines and takes nobody's word for it. It is here so the row's VAT column means something
    /// to a person reading it, and it uses the same tax-inclusive formula the platform uses so the two
    /// figures do not disagree on screen.
    /// </remarks>
    private static decimal TaxInclusivePortion(DesktopSaleLineEntity line) =>
        line.TaxPercent is > 0m
            ? Math.Round(
                line.LineTotal * line.TaxPercent.Value / (100m + line.TaxPercent.Value),
                2,
                MidpointRounding.AwayFromZero)
            : 0m;

    private async Task<VanSalesCustomerResolution?> ResolveCustomerAsync(
        VanSalesOrderRequest request,
        Models.User user,
        CancellationToken cancellationToken)
    {
        if (VanSalesRouteCustomerScope.UsesLocalRouteCustomers(user))
        {
            var routeCustomers = await VanSalesRouteCustomerScope.GetAssignedRouteCustomersAsync(db, user, cancellationToken);
            var selectedCustomer = routeCustomers.FirstOrDefault(
                customer => VanSalesCompatibilityMapper.MatchesRequestedCustomer(request, customer.Code));

            var postingCardCode = user.AssignedBusinessPartnerCode?.Trim();
            return selectedCustomer is null || string.IsNullOrWhiteSpace(postingCardCode)
                ? null
                : new VanSalesCustomerResolution(postingCardCode, selectedCustomer);
        }

        var effectiveCustomerCodes = await MobileAssignedCustomerScope.GetEffectiveCustomerCodesAsync(
            db,
            user,
            logger,
            cancellationToken);

        var normalizedCodes = effectiveCustomerCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!string.IsNullOrWhiteSpace(request.CustomerCode))
        {
            var requestedCode = request.CustomerCode.Trim();
            return normalizedCodes.Contains(requestedCode, StringComparer.OrdinalIgnoreCase)
                ? new VanSalesCustomerResolution(requestedCode, null)
                : null;
        }

        var encodedMatch = normalizedCodes.FirstOrDefault(
            code => VanSalesCompatibilityMapper.EncodeCompatibilityId(code) == request.Customer);

        return encodedMatch is null ? null : new VanSalesCustomerResolution(encodedMatch, null);
    }
}
