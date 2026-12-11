using FluentValidation;

namespace ShopInventory.Features.VendingCashUps.Commands.SaveTillCashUp;

/// <summary>
/// Only what the till command adds. The count itself is checked by <c>SaveVendingCashUpValidator</c>
/// when the command is passed on, so the two endpoints refuse a count for the same reasons.
/// </summary>
public sealed class SaveTillCashUpValidator : AbstractValidator<SaveTillCashUpCommand>
{
    public SaveTillCashUpValidator()
    {
        RuleFor(command => command.BusinessDate)
            .NotNull()
            .WithMessage("Say which business day is being cashed up.");
        RuleFor(command => command.WarehouseCode).MaximumLength(50);
    }
}
