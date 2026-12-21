using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Services;
using Microsoft.Extensions.Options;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetInvoicesByCustomer;

public sealed class GetInvoicesByCustomerHandler(
    ISAPServiceLayerClient sapClient,
    IOptions<SAPSettings> sapSettings,
    ApplicationDbContext db
) : IRequestHandler<GetInvoicesByCustomerQuery, ErrorOr<List<InvoiceDto>>>
{
    public async Task<ErrorOr<List<InvoiceDto>>> Handle(
        GetInvoicesByCustomerQuery query,
        CancellationToken cancellationToken)
    {
        if (!sapSettings.Value.Enabled)
            return Errors.DesktopIntegration.SapDisabled;

        var scope = await InvoiceReadScope.ResolveAsync(db, query.Caller, cancellationToken);
        if (scope.IsError)
            return scope.Errors;

        if (!scope.Value.Allows(query.CardCode))
            return Errors.DesktopSales.SalesPartnerOutsideScope(query.CardCode, scope.Value.PartnerCodes!);

        Models.Invoice[] invoices;
        if (query.FromDate.HasValue && query.ToDate.HasValue)
        {
            var list = await sapClient.GetInvoicesByCustomerAsync(
                query.CardCode, query.FromDate.Value, query.ToDate.Value, cancellationToken);
            invoices = list.ToArray();
        }
        else
        {
            var list = await sapClient.GetInvoicesByCustomerAsync(query.CardCode, cancellationToken);
            invoices = list.ToArray();
        }

        // The till's invoice history is this list. Without the credits it showed a returned invoice in
        // full, and its figures counted money the shop had given back. A ZiG invoice's amounts are put in
        // ZiG here, credits included: the till cannot convert.
        var dtos = await TillInvoices.ReadAsync(db, invoices, cancellationToken);

        // What the receipt says, so a cashier can find the sale a customer brings back.
        await InvoiceSaleNumbers.StampAsync(db, dtos, cancellationToken);

        return dtos;
    }
}
