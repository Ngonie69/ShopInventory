using System.Globalization;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Stock;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.VanSalesDocuments.Commands.SignAndPostVanSale;

/// <summary>
/// Signs an online van sale the handset left unsigned and posts its invoice, the way the handset's resend
/// would. See <see cref="UnsignedVanSaleSigning"/> for which sales qualify and why.
/// </summary>
/// <remarks>
/// <para><b>Admin only, by the account's own role.</b> A Web call carries the API key's roles too, so the
/// request's roles would answer for every signed-in user. A receipt cannot be withdrawn, and deciding a basket
/// the rep was told had not gone through was in fact sold is not a counter clerk's call.</para>
///
/// <para><b>The stock first.</b> A sale's hold lapses an hour after it was sent, and the goods have been free
/// for anyone since. A lapsed hold is checked against the van again and taken back before the device is asked
/// (<see cref="UnsignedHold.RetakeLapsedAsync"/>). If the van no longer has the goods, nothing is signed.</para>
///
/// <para><b>Then the handset's own path.</b> <see cref="VanSaleFiscalFirstPoster"/>, with the sale's van order,
/// told an earlier attempt may have reached the device: it asks for an existing receipt before it signs, and
/// posts the invoice from the reservation, dated the day the sale was made. What it cannot finish goes where
/// the handset's request sends it — to the invoice queue to post once SAP takes it, or for review when the
/// device could not say whether it signed — and a refusal lets the stock go again.</para>
///
/// <para><b>Nothing stops it once the device is asked.</b> From the stock check on it runs on
/// <see cref="CancellationToken.None"/>: a receipt is the record of a sale, and a person closing the tab must
/// not leave it unwritten.</para>
/// </remarks>
public sealed class SignAndPostVanSaleHandler(
    ApplicationDbContext db,
    IStockReservationService reservations,
    VanSaleFiscalFirstPoster poster,
    IInvoiceQueueService queue,
    IAuditService auditService,
    ILogger<SignAndPostVanSaleHandler> logger
) : IRequestHandler<SignAndPostVanSaleCommand, ErrorOr<SignAndPostVanSaleResult>>
{
    public async Task<ErrorOr<SignAndPostVanSaleResult>> Handle(
        SignAndPostVanSaleCommand command,
        CancellationToken cancellationToken)
    {
        var caller = await db.Users
            .AsNoTracking()
            .Where(user => user.Id == command.CallerUserId && user.IsActive)
            .Select(user => new { user.Username, user.Role })
            .FirstOrDefaultAsync(cancellationToken);

        if (caller is null || !string.Equals(caller.Role, ApplicationRoles.Admin, StringComparison.OrdinalIgnoreCase))
        {
            return Errors.VanSalesDocuments.SignNotPermitted;
        }

        var reference = command.Reference?.Trim() ?? string.Empty;

        var sale = await db.DesktopSales
            .AsNoTracking()
            .Where(s => s.ExternalReferenceId == reference && s.SourceSystem == SaleSourceSystems.VanSalesOnline)
            .Select(s => new
            {
                s.Id,
                s.SourceSystem,
                s.FiscalizationStatus,
                s.FiscalizationRequiresReconciliation,
                s.FiscalReceiptNumber,
                s.SapDocNum,
                s.ClosedAsNotSaleAtUtc,
                s.DocDate,
                s.NumAtCard,
                s.Comments,
                s.AmountPaid
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (sale is null)
        {
            return Errors.VanSalesDocuments.SaleNotFound(reference);
        }

        var reservation = await db.StockReservations
            .AsNoTracking()
            .Where(r => r.ExternalReferenceId == reference && r.SourceSystem == SaleSourceSystems.VanSales)
            .Select(r => new { r.ReservationId, r.Status, r.SAPDocNum })
            .FirstOrDefaultAsync(cancellationToken);

        var reservationId = reservation?.ReservationId;

        var queued = await db.InvoiceQueue
            .AsNoTracking()
            .Where(q => q.ExternalReference == reference
                        || (reservationId != null && q.ReservationId == reservationId))
            .Select(q => new { q.Status, q.FiscalReceiptNumber, q.SapDocNum })
            .FirstOrDefaultAsync(cancellationToken);

        var refusal = UnsignedVanSaleSigning.Refusal(
            sale.SourceSystem,
            sale.FiscalizationStatus,
            sale.FiscalizationRequiresReconciliation,
            sale.FiscalReceiptNumber ?? queued?.FiscalReceiptNumber,
            sale.SapDocNum ?? reservation?.SAPDocNum ?? queued?.SapDocNum,
            sale.ClosedAsNotSaleAtUtc,
            reservation?.Status,
            queued?.Status);

        if (refusal is not null)
        {
            return Errors.VanSalesDocuments.SignRefused(refusal);
        }

        var saleNumber = DesktopSaleNumber.Format(sale.Id);
        var id = reservationId!;

        if (reservation!.Status is ReservationStatus.Expired or ReservationStatus.Failed)
        {
            var stockRefusal = await RetakeStockAsync(id, reference);

            if (stockRefusal is not null)
            {
                await AuditAsync(reference, $"{saleNumber} was not signed by {caller.Username}: {stockRefusal}", false);
                return Errors.VanSalesDocuments.SignRefused(stockRefusal);
            }
        }

        logger.LogWarning(
            "{User} is signing and posting online van sale {Reference} ({SaleNumber}) from the office",
            caller.Username,
            reference,
            saleNumber);

        var day = sale.DocDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var request = new VanSaleFiscalFirstRequest(
            id,
            DocDate: day,
            DocDueDate: day,
            NumAtCard: sale.NumAtCard,
            Comments: sale.Comments,
            AmountPaid: sale.AmountPaid,
            MayAlreadyBeFiscalised: true,
            PostToSapNow: true);

        var outcome = await poster.FiscaliseThenPostAsync(request, CancellationToken.None);
        var receipt = outcome.Sale?.FiscalReceiptNumber;

        switch (outcome.Status)
        {
            case VanSaleFiscalFirstStatus.Posted:
            {
                var message = $"{saleNumber} is signed as receipt {receipt} and posted to SAP as invoice {outcome.SapDocNum}.";
                await AuditAsync(reference, $"{message} By {caller.Username}.", true);

                return new SignAndPostVanSaleResult(
                    reference, saleNumber, SignAndPostVanSaleOutcomes.Posted, receipt, outcome.SapDocNum, message);
            }

            case VanSaleFiscalFirstStatus.AwaitingSap:
            {
                var handedOn = await QueueAsync(id, sale.Comments, command.CallerUserId, outcome);
                var message = handedOn
                    ? $"{saleNumber} is signed as receipt {receipt}. SAP did not take the invoice yet ({outcome.Error}); "
                      + "the invoice queue will post it."
                    : $"{saleNumber} is signed as receipt {receipt}. SAP did not take the invoice ({outcome.Error}), and "
                      + "it could not be handed to the invoice queue. Press Post to SAP to try again.";

                await AuditAsync(reference, $"{message} By {caller.Username}.", true);

                return new SignAndPostVanSaleResult(
                    reference, saleNumber, SignAndPostVanSaleOutcomes.Signed, receipt, null, message);
            }

            case VanSaleFiscalFirstStatus.FiscalUnresolved:
            {
                // As the handset's request does: straight to review, holding its stock, so a person checks the
                // device before anything is sent again. Retry there asks the device before it signs.
                await QueueAsync(id, sale.Comments, command.CallerUserId, outcome);

                var message =
                    $"The fiscal device did not confirm whether it signed {saleNumber}. It is in the Exception "
                    + "Center for review; Retry submission there asks the device before signing.";

                await AuditAsync(reference, $"{message} By {caller.Username}.", false, outcome.Error);
                return Errors.VanSalesDocuments.SignFailed(message);
            }

            case VanSaleFiscalFirstStatus.FiscalFailed:
            case VanSaleFiscalFirstStatus.FiscalUnchecked:
            {
                // Nothing was signed, so the stock it was holding goes back on the van.
                await ReleaseAsync(id, reference, outcome.Error);

                var why = outcome.Error ?? "The fiscal device did not sign it.";
                var message = outcome.Status == VanSaleFiscalFirstStatus.FiscalUnchecked
                    ? $"The fiscal device could not be reached to check {saleNumber}, so nothing was signed. Try again "
                      + $"in a moment. ({why})"
                    : $"The fiscal device did not sign {saleNumber}, so nothing was charged: {why}";

                await AuditAsync(reference, $"{saleNumber} was not signed by {caller.Username}.", false, why);
                return Errors.VanSalesDocuments.SignFailed(message);
            }

            default:
            {
                var why = outcome.Error ?? "This sale cannot be signed.";
                await AuditAsync(reference, $"{saleNumber} was not signed by {caller.Username}.", false, why);
                return Errors.VanSalesDocuments.SignRefused(why);
            }
        }
    }

    /// <summary>
    /// Takes back a lapsed hold after checking the van still has the goods. Null when it holds them again;
    /// otherwise why not, and nothing has been signed.
    /// </summary>
    private async Task<string?> RetakeStockAsync(string reservationId, string reference)
    {
        UnsignedHold.Resumption retaken;

        try
        {
            retaken = await UnsignedHold.RetakeLapsedAsync(
                db, reservations, reservationId, VanSaleFiscalFirstPoster.PostingHold);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not check the van's stock for van sale {Reference}; nothing was signed", reference);
            return $"The van's stock could not be checked, so nothing was signed. Try again in a moment. ({ex.Message})";
        }

        if (retaken.IsShort)
        {
            var shortfall = string.Join("; ", retaken.Shortfall!
                .Select(error => error.Message)
                .Where(message => !string.IsNullOrWhiteSpace(message)));

            logger.LogWarning(
                "Van sale {Reference} was not signed from the office: the van no longer holds the goods ({Shortfall})",
                reference,
                shortfall);

            return "The van no longer holds the goods for this sale, so nothing was signed"
                   + (string.IsNullOrWhiteSpace(shortfall) ? "." : $": {shortfall}");
        }

        return retaken.Resumed
            ? null
            : "This sale changed while it was being signed. Open it again to see where it stands.";
    }

    /// <summary>
    /// Hands the sale to the invoice queue, as the handset's request does with what it could not finish.
    /// False when the queue would not take it.
    /// </summary>
    private async Task<bool> QueueAsync(
        string reservationId,
        string? comments,
        Guid callerUserId,
        VanSaleFiscalFirstOutcome outcome)
    {
        try
        {
            var reservation = await db.StockReservations
                .AsNoTracking()
                .Include(r => r.Lines)
                .ThenInclude(line => line.BatchAllocations)
                .FirstAsync(r => r.ReservationId == reservationId, CancellationToken.None);

            var queued = await queue.EnqueueSignedVanSaleAsync(
                ReservationRequestRebuilder.Request(reservation, comments),
                reservationId,
                callerUserId.ToString(),
                outcome,
                salesOrderId: null,
                CancellationToken.None);

            return queued is { Success: true };
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Van sale on reservation {ReservationId} could not be handed to the invoice queue ({Status})",
                reservationId,
                outcome.Status);
            return false;
        }
    }

    /// <summary>Lets go of the stock of a sale the device did not sign. See <see cref="UnsignedHold"/>.</summary>
    private async Task ReleaseAsync(string reservationId, string reference, string? why)
    {
        try
        {
            await UnsignedHold.ReleaseAsync(db, reservationId, why);
        }
        catch (Exception ex)
        {
            // The hold lapses on its own within the hour.
            logger.LogWarning(ex, "Could not release the stock of unsigned van sale {Reference}", reference);
        }
    }

    /// <remarks>Never allowed to fail the action: the receipt and the invoice stand whatever the audit does.</remarks>
    private async Task AuditAsync(string reference, string details, bool succeeded, string? error = null)
    {
        try
        {
            await auditService.LogAsync(
                AuditActions.SignAndPostVanSale,
                "DesktopSale",
                reference,
                details,
                succeeded,
                error);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not write the audit entry for signing van sale {Reference}: {Details}", reference, details);
        }
    }
}
