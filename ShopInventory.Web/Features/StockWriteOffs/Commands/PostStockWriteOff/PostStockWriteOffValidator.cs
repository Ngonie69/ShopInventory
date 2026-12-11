using FluentValidation;

namespace ShopInventory.Web.Features.StockWriteOffs.Commands.PostStockWriteOff;

public sealed class PostStockWriteOffValidator : AbstractValidator<PostStockWriteOffCommand>
{
    public PostStockWriteOffValidator()
    {
        RuleFor(command => command.WriteOffId).GreaterThan(0);
        RuleFor(command => command.Remarks).MaximumLength(500);
    }
}
