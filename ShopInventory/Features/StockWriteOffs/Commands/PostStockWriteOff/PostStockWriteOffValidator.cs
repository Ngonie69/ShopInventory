using FluentValidation;

namespace ShopInventory.Features.StockWriteOffs.Commands.PostStockWriteOff;

public sealed class PostStockWriteOffValidator : AbstractValidator<PostStockWriteOffCommand>
{
    public PostStockWriteOffValidator()
    {
        RuleFor(command => command.WriteOffId).GreaterThan(0);
        RuleFor(command => command.UserId).NotEmpty();
        RuleFor(command => command.Remarks).MaximumLength(500);
    }
}
