using FluentValidation;
using ShopInventory.Features.MarketBreakages.Commands.ReportMarketBreakage;

namespace ShopInventory.Features.MarketBreakages.Commands.ConfirmMarketBreakage;

public sealed class ConfirmMarketBreakageValidator : AbstractValidator<ConfirmMarketBreakageCommand>
{
    public ConfirmMarketBreakageValidator()
    {
        RuleFor(command => command.BreakageId).GreaterThan(0);
        RuleFor(command => command.UserId).NotEmpty();
        RuleFor(command => command.Remarks).MaximumLength(500);

        RuleFor(command => command.Lines)
            .NotEmpty().WithMessage("Enter the confirmed quantity for each line.")
            .Must(lines => lines.Select(line => line.LineId).Distinct().Count() == lines.Count)
            .WithMessage("Each line may be confirmed only once.");

        RuleForEach(command => command.Lines).ChildRules(line =>
        {
            line.RuleFor(item => item.LineId).GreaterThan(0);
            line.RuleFor(item => item.ConfirmedQuantity)
                .GreaterThanOrEqualTo(0).WithMessage("A confirmed quantity cannot be negative.")
                .LessThanOrEqualTo(100_000m);
        });

        RuleFor(command => command.AddedLines)
            .NotNull()
            .Must((command, added) => command.Lines.Count + added.Count <= ReportMarketBreakageValidator.MaxLines)
            .WithMessage($"A report may carry at most {ReportMarketBreakageValidator.MaxLines} products.")
            .Must(added => added
                .Select(line => line.ItemCode?.Trim() ?? string.Empty)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() == added.Count)
            .WithMessage("Each product may be added only once.");

        // An added line exists only because something of it came off the van, so it carries a count;
        // a product the office found none of is simply not added.
        RuleForEach(command => command.AddedLines).ChildRules(line =>
        {
            line.RuleFor(item => item.ItemCode).NotEmpty().WithMessage("Choose the product to add.").MaximumLength(50);
            line.RuleFor(item => item.ItemDescription).MaximumLength(200);
            line.RuleFor(item => item.Reason).MaximumLength(100);
            line.RuleFor(item => item.ConfirmedQuantity)
                .GreaterThan(0).WithMessage("An added product needs a count above zero.")
                .LessThanOrEqualTo(100_000m);
        });
    }
}
