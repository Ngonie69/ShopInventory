using FluentValidation;

namespace ShopInventory.Features.StockWriteOffs.Queries.GetTillStockWriteOffs;

public sealed class GetTillStockWriteOffsValidator : AbstractValidator<GetTillStockWriteOffsQuery>
{
    public const int MaxDays = 90;

    public GetTillStockWriteOffsValidator()
    {
        RuleFor(query => query.UserId).NotEmpty();
        RuleFor(query => query.Days)
            .InclusiveBetween(1, MaxDays)
            .WithMessage($"days must be between 1 and {MaxDays}.");
    }
}
