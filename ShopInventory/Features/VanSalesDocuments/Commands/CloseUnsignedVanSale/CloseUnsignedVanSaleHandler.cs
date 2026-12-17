using System.Globalization;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.VanSalesDocuments.Commands.CloseUnsignedVanSale;

/// <summary>
/// Closes an unsigned online van sale as not a sale, and releases the stock it still holds.
/// </summary>
/// <remarks>
/// <para><b>Admin only, by the account's own role.</b> A Web call carries the API key's roles too, so the
/// request's roles would answer for every signed-in user. Closing decides that goods did not leave the van
/// on a sale, which is not a counter clerk's call.</para>
///
/// <para><b>Guarded in the write itself.</b> The update only lands on a row that is still unsigned, not in SAP
/// and not closed, so a resend that signs it a moment before wins and the close is refused rather than
/// recorded over a receipt.</para>
///
/// <para>The row is marked Failed with the closure as its error, so the handset's sale lookup, which reports
/// the status by name, stops saying the sale is still being fiscalised.</para>
/// </remarks>
public sealed class CloseUnsignedVanSaleHandler(
    ApplicationDbContext db,
    IAuditService auditService,
    ILogger<CloseUnsignedVanSaleHandler> logger
) : IRequestHandler<CloseUnsignedVanSaleCommand, ErrorOr<CloseUnsignedVanSaleResult>>
{
    public async Task<ErrorOr<CloseUnsignedVanSaleResult>> Handle(
        CloseUnsignedVanSaleCommand command,
        CancellationToken cancellationToken)
    {
        var caller = await db.Users
            .AsNoTracking()
            .Where(user => user.Id == command.CallerUserId && user.IsActive)
            .Select(user => new { user.Username, user.Role })
            .FirstOrDefaultAsync(cancellationToken);

        if (caller is null || !string.Equals(caller.Role, ApplicationRoles.Admin, StringComparison.OrdinalIgnoreCase))
        {
            return Errors.VanSalesDocuments.CloseNotPermitted;
        }

        var reason = command.Reason?.Trim() ?? string.Empty;
        if (reason.Length < UnsignedVanSaleClosure.MinReasonLength || reason.Length > UnsignedVanSaleClosure.MaxReasonLength)
        {
            return Errors.VanSalesDocuments.CloseReasonRequired;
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
                s.ClosedAsNotSaleAtUtc
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (sale is null)
        {
            return Errors.VanSalesDocuments.SaleNotFound(reference);
        }

        var reservation = await db.StockReservations
            .AsNoTracking()
            .Where(r => r.ExternalReferenceId == reference && r.SourceSystem == SaleSourceSystems.VanSales)
            .Select(r => new { r.Id, r.ReservationId, r.Status, r.SAPDocNum })
            .FirstOrDefaultAsync(cancellationToken);

        var reservationId = reservation?.ReservationId;

        var queue = await db.InvoiceQueue
            .AsNoTracking()
            .Where(q => q.ExternalReference == reference
                        || (reservationId != null && q.ReservationId == reservationId))
            .Select(q => new { q.Status, q.FiscalReceiptNumber, q.SapDocNum })
            .FirstOrDefaultAsync(cancellationToken);

        var refusal = UnsignedVanSaleClosure.Refusal(
            sale.SourceSystem,
            sale.FiscalizationStatus,
            sale.FiscalizationRequiresReconciliation,
            sale.FiscalReceiptNumber ?? queue?.FiscalReceiptNumber,
            sale.SapDocNum ?? reservation?.SAPDocNum ?? queue?.SapDocNum,
            sale.ClosedAsNotSaleAtUtc,
            reservation?.Status,
            queue?.Status);

        if (refusal is not null)
        {
            return Errors.VanSalesDocuments.CloseRefused(refusal);
        }

        var now = DateTime.UtcNow;
        var note = DesktopSaleFiscaliser.FitFiscalError(
            $"Closed as not a sale by {caller.Username} on "
            + $"{AuditService.ToCAT(now).ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture)} CAT: {reason}");

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var closed = await db.DesktopSales
            .Where(s => s.Id == sale.Id
                        && s.ClosedAsNotSaleAtUtc == null
                        && s.FiscalizationStatus != DesktopSaleFiscalizationStatus.Success
                        && s.FiscalReceiptNumber == null
                        && s.SapDocNum == null
                        && !s.FiscalizationRequiresReconciliation)
            .ExecuteUpdateAsync(update => update
                .SetProperty(s => s.ClosedAsNotSaleAtUtc, now)
                .SetProperty(s => s.ClosedAsNotSaleBy, caller.Username)
                .SetProperty(s => s.ClosedAsNotSaleReason, reason)
                .SetProperty(s => s.FiscalizationStatus, DesktopSaleFiscalizationStatus.Failed)
                .SetProperty(s => s.FiscalError, note),
                cancellationToken);

        if (closed == 0)
        {
            // Signed, posted or closed between the read and the write. Whatever it is now, it is not this.
            return Errors.VanSalesDocuments.CloseRefused(
                "This sale changed while it was being closed. Open it again to see where it stands.");
        }

        // A hold still standing is stock the van has on its shelf, kept off sale for a basket that never went.
        var releasedStock = reservation is not null && await db.StockReservations
            .Where(r => r.Id == reservation.Id && r.Status == ReservationStatus.Pending)
            .ExecuteUpdateAsync(update => update
                .SetProperty(r => r.Status, ReservationStatus.Cancelled)
                .SetProperty(r => r.CancelledAt, now)
                .SetProperty(r => r.CancellationReason, "Closed as not a sale: " + reason),
                cancellationToken) > 0;

        await transaction.CommitAsync(cancellationToken);

        var saleNumber = DesktopSaleNumber.Format(sale.Id);

        logger.LogWarning(
            "Online van sale {Reference} ({SaleNumber}) closed as not a sale by {User}: {Reason}. Stock released: {Released}",
            reference,
            saleNumber,
            caller.Username,
            reason,
            releasedStock);

        try
        {
            await auditService.LogAsync(
                AuditActions.CloseVanSaleAsNotSale,
                "DesktopSale",
                reference,
                $"{saleNumber} closed as not a sale by {caller.Username}: {reason}",
                true);
        }
        catch (Exception ex)
        {
            // The sale is closed; a missing audit line is logged above in full, so it is not lost.
            logger.LogWarning(ex, "Could not write the audit entry for closing van sale {Reference}", reference);
        }

        return new CloseUnsignedVanSaleResult(reference, saleNumber, now, releasedStock);
    }
}
