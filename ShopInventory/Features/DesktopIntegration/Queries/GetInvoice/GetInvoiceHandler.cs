using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Services;
using Microsoft.Extensions.Options;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetInvoice;

public sealed class GetInvoiceHandler(
    ISAPServiceLayerClient sapClient,
    IOptions<SAPSettings> sapSettings,
    ApplicationDbContext db
) : IRequestHandler<GetInvoiceQuery, ErrorOr<InvoiceDto>>
{
    public async Task<ErrorOr<InvoiceDto>> Handle(
        GetInvoiceQuery query,
        CancellationToken cancellationToken)
    {
        if (!sapSettings.Value.Enabled)
            return Errors.DesktopIntegration.SapDisabled;

        var scope = await InvoiceReadScope.ResolveAsync(db, query.Caller, cancellationToken);
        if (scope.IsError)
            return scope.Errors;

        var invoice = await sapClient.GetInvoiceByDocEntryAsync(query.DocEntry, cancellationToken);

        // Another account's invoice answers as one that is not there, which is how the till reads both.
        if (invoice == null || !scope.Value.Allows(invoice.CardCode))
            return Errors.DesktopIntegration.InvoiceNotFound(query.DocEntry);

        // The till's invoice panel draws these lines, and lets the cashier narrow them to the ones the
        // office credited back. A ZiG invoice's amounts are put in ZiG here: the till cannot convert.
        var dto = (await TillInvoices.ReadAsync(db, [invoice], cancellationToken)).Single();

        await InvoiceSaleNumbers.StampAsync(db, [dto], cancellationToken);

        return dto;
    }
}
