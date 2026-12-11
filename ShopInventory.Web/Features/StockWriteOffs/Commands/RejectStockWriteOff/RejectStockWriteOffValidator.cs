using FluentValidation;

namespace ShopInventory.Web.Features.StockWriteOffs.Commands.RejectStockWriteOff;

public sealed class RejectStockWriteOffValidator : AbstractValidator<RejectStockWriteOffCommand>
{
    public RejectStockWriteOffValidator()
    {
        RuleFor(command => command.WriteOffId).GreaterThan(0);

        // The API refuses a rejection without a reason, so the Web does before it asks.
        RuleFor(command => command.Remarks)
            .NotEmpty().WithMessage("Say why the write-off is rejected.")
            .MaximumLength(500);
    }
}
