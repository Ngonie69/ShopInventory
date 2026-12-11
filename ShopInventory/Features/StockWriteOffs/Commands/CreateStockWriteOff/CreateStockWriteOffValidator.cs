using FluentValidation;

namespace ShopInventory.Features.StockWriteOffs.Commands.CreateStockWriteOff;

/// <summary>
/// Shape and format only. Whether the warehouse exists, whether the reason is one SAP will accept and
/// whether the stock is actually there are all decisions the handler takes, because each of them needs
/// SAP.
/// </summary>
public sealed class CreateStockWriteOffValidator : AbstractValidator<CreateStockWriteOffCommand>
{
    public CreateStockWriteOffValidator()
    {
        RuleFor(command => command.UserId).NotEmpty();

        RuleFor(command => command.Request.WarehouseCode)
            .NotEmpty().WithMessage("Choose the warehouse the stock is leaving.")
            .MaximumLength(50);

        RuleFor(command => command.Request.Reason)
            .NotEmpty().WithMessage("A write-off needs a reason.")
            .MaximumLength(100);

        RuleFor(command => command.Request.Remarks).MaximumLength(500);
        RuleFor(command => command.Request.ClientRequestId).MaximumLength(100);

        RuleFor(command => command.Request.DocDate)
            .Must(BeEmptyOrIsoDate)
            .WithMessage("Posting date must be a date like 2026-09-20.");

        RuleFor(command => command.Request.Lines)
            .NotEmpty().WithMessage("Add at least one line before writing anything off.");

        // The same line rules a till request is held to.
        RuleForEach(command => command.Request.Lines).SetValidator(new StockWriteOffLineValidator());
    }

    private static bool BeEmptyOrIsoDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;

        return DateOnly.TryParseExact(
            value.Trim(),
            "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out _);
    }
}
