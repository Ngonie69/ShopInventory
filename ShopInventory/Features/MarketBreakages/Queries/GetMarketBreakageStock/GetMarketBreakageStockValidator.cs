using FluentValidation;

namespace ShopInventory.Features.MarketBreakages.Queries.GetMarketBreakageStock;

public sealed class GetMarketBreakageStockValidator : AbstractValidator<GetMarketBreakageStockQuery>
{
    public GetMarketBreakageStockValidator()
    {
        RuleFor(query => query.BreakageId).GreaterThan(0);
    }
}
