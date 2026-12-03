using FluentValidation;
using ShopInventory.Features.MarketBreakages.Commands.ReportMarketBreakage;

namespace ShopInventory.Features.MarketBreakages.Queries.GetMarketBreakageStock;

public sealed class GetMarketBreakageStockValidator : AbstractValidator<GetMarketBreakageStockQuery>
{
    public GetMarketBreakageStockValidator()
    {
        RuleFor(query => query.BreakageId).GreaterThan(0);

        RuleFor(query => query.ExtraItemCodes)
            .Must(codes => codes is null || codes.Count <= ReportMarketBreakageValidator.MaxLines)
            .WithMessage($"At most {ReportMarketBreakageValidator.MaxLines} extra products can be read at once.");

        RuleForEach(query => query.ExtraItemCodes).MaximumLength(50);
    }
}
