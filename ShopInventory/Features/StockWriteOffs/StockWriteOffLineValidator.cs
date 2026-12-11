using FluentValidation;
using ShopInventory.DTOs;

namespace ShopInventory.Features.StockWriteOffs;

/// <summary>
/// One counted line, judged on its own: the same rules for a line counted on the Web and a line a till
/// reports.
/// </summary>
public sealed class StockWriteOffLineValidator : AbstractValidator<CreateStockWriteOffLineDto>
{
    public StockWriteOffLineValidator()
    {
        RuleFor(item => item.ItemCode)
            .NotEmpty().WithMessage("Every line needs an item code.")
            .MaximumLength(50);

        RuleFor(item => item.Quantity)
            .GreaterThan(0).WithMessage("Every line needs a quantity greater than zero.");

        RuleFor(item => item.ItemDescription).MaximumLength(200);
        RuleFor(item => item.UoMCode).MaximumLength(20);
        RuleFor(item => item.BatchNumber).MaximumLength(50);
        RuleFor(item => item.SerialNumber).MaximumLength(50);

        // SAP counts a serial number as exactly one unit, so a line naming one cannot be worth more
        // than one. Checked here because it needs nothing but the line itself.
        RuleFor(item => item)
            .Must(item => string.IsNullOrWhiteSpace(item.SerialNumber) || item.Quantity == 1)
            .WithMessage("A line naming a serial number is one unit, so its quantity must be 1.");
    }
}
