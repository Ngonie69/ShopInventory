using ShopInventory.DTOs;
using ShopInventory.Models.Entities;

namespace ShopInventory.Common.Stock;

/// <summary>
/// The request a stored reservation was made from, rebuilt from what it holds.
/// </summary>
/// <remarks>
/// For the places that act on a reservation after the request that made it is gone: checking its lines
/// against the van again before it holds stock once more, and handing a sale to the invoice queue, whose
/// entry carries the request as its payload. Quantities are the ones the sale asked for, in its own units,
/// with the batches it was given, so a check asks what a first attempt asked.
/// </remarks>
internal static class ReservationRequestRebuilder
{
    /// <summary>The reservation's lines as request lines. Needs <c>Lines</c> and their batches loaded.</summary>
    public static List<CreateStockReservationLineRequest> Lines(StockReservationEntity reservation) =>
        reservation.Lines
            .OrderBy(line => line.LineNum)
            .Select(line => new CreateStockReservationLineRequest
            {
                LineNum = line.LineNum,
                ItemCode = line.ItemCode,
                ItemDescription = line.ItemDescription,
                Quantity = line.OriginalQuantity,
                UoMCode = line.UoMCode,
                WarehouseCode = line.WarehouseCode,
                UnitPrice = line.UnitPrice,
                TaxCode = line.TaxCode,
                DiscountPercent = line.DiscountPercent,
                CostCentreCode = line.CostCentreCode,
                BatchNumbers = line.BatchAllocations.Count == 0
                    ? null
                    : line.BatchAllocations
                        .Select(batch => new ReservationBatchRequest
                        {
                            BatchNumber = batch.BatchNumber,
                            Quantity = batch.ReservedQuantity
                        })
                        .ToList(),
                AutoAllocateBatches = false
            })
            .ToList();

    /// <summary>
    /// The whole request, as the handset's sale made it: what an invoice queue entry carries as its payload.
    /// </summary>
    /// <param name="reservation">The reservation, with its lines and their batches loaded.</param>
    /// <param name="notes">The invoice remarks, which the reservation does not keep.</param>
    public static CreateStockReservationRequest Request(StockReservationEntity reservation, string? notes) =>
        new()
        {
            ExternalReference = reservation.ExternalReferenceId,
            ExternalReferenceId = reservation.ExternalReferenceId,
            SourceSystem = reservation.SourceSystem,
            DocumentType = reservation.DocumentType,
            CardCode = reservation.CardCode,
            CardName = reservation.CardName,
            RouteCustomerId = reservation.RouteCustomerId,
            RouteCustomerCode = reservation.RouteCustomerCode,
            RouteCustomerName = reservation.RouteCustomerName,
            Currency = reservation.Currency,
            PaymentMethod = reservation.PaymentMethod,
            ReservationDurationMinutes = 60,
            RequiresFiscalization = true,
            // Notes is 500 wide on the request; the sale's remarks are not bounded by it.
            Notes = notes is { Length: > 500 } ? notes[..500] : notes,
            Lines = Lines(reservation)
        };
}
