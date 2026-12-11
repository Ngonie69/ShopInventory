using ErrorOr;
using MediatR;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetSalePaymentOptions;

/// <summary>How a till may take payment for a sale, as this server will accept it.</summary>
public sealed record GetSalePaymentOptionsQuery : IRequest<ErrorOr<SalePaymentOptions>>;

/// <summary>
/// What a till may send on <c>POST api/DesktopIntegration/sales</c>.
/// </summary>
/// <param name="SplitPayments">
/// Whether a sale may be paid with several tenders (<c>DesktopSales:SplitPaymentsEnabled</c>). False, a sale
/// sent with <c>payments</c> is refused, so a till should not offer the choice.
/// </param>
/// <param name="MaxPayments">The most payments one sale may carry.</param>
/// <param name="Tenders">The tenders a sale, or each payment of a split sale, may name.</param>
public sealed record SalePaymentOptions(bool SplitPayments, int MaxPayments, IReadOnlyList<string> Tenders);

public sealed class GetSalePaymentOptionsHandler(IOptions<DesktopSalesSettings> settings)
    : IRequestHandler<GetSalePaymentOptionsQuery, ErrorOr<SalePaymentOptions>>
{
    public Task<ErrorOr<SalePaymentOptions>> Handle(GetSalePaymentOptionsQuery request, CancellationToken cancellationToken) =>
        Task.FromResult<ErrorOr<SalePaymentOptions>>(new SalePaymentOptions(
            settings.Value.SplitPaymentsEnabled,
            SalePayments.MaxPayments,
            TenderTypes.SupportedTenders.ToList()));
}
