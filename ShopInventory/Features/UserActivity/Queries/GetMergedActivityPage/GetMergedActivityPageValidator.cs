using FluentValidation;

namespace ShopInventory.Features.UserActivity.Queries.GetMergedActivityPage;

public sealed class GetMergedActivityPageValidator : AbstractValidator<GetMergedActivityPageQuery>
{
    public const int MaxTake = 1000;

    public GetMergedActivityPageValidator()
    {
        RuleFor(x => x.Request.Skip)
            .GreaterThanOrEqualTo(0).WithMessage("Skip cannot be negative.");

        RuleFor(x => x.Request.Take)
            .InclusiveBetween(1, MaxTake).WithMessage($"Take must be between 1 and {MaxTake}.");
    }
}
