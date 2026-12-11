using FluentValidation;

namespace ShopInventory.Features.StockWriteOffs.Commands.RejectStockWriteOff;

public sealed class RejectStockWriteOffValidator : AbstractValidator<RejectStockWriteOffCommand>
{
    public RejectStockWriteOffValidator()
    {
        RuleFor(command => command.WriteOffId).GreaterThan(0);
        RuleFor(command => command.UserId).NotEmpty();

        // A rejected request tells the till nothing was written off; the reason is the only thing
        // that says why.
        RuleFor(command => command.Remarks)
            .NotEmpty().WithMessage("Say why the write-off is rejected.")
            .MaximumLength(500);
    }
}
