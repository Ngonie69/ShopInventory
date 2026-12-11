using FluentValidation;

namespace ShopInventory.Features.StockWriteOffs.Commands.RequestStockWriteOff;

/// <summary>
/// Shape, format and the date window. The line rules are the Web count's own
/// (<see cref="StockWriteOffLineValidator"/>); the reason and units are judged by the handler, as they
/// are for the Web, because the reason list may come from SAP.
/// </summary>
public sealed class RequestStockWriteOffValidator : AbstractValidator<RequestStockWriteOffCommand>
{
    /// <summary>How far back a till may date wastage. Older than this is the office's to raise.</summary>
    public const int MaxDaysBack = 31;

    /// <summary>The most lines one report may carry.</summary>
    public const int MaxLines = 100;

    public RequestStockWriteOffValidator()
    {
        RuleFor(command => command.UserId).NotEmpty();

        // Required here, unlike on the Web: a till retries on its own after a lost reply, and without
        // an id of its own each retry would report the same wastage again.
        RuleFor(command => command.Request.ClientRequestId)
            .NotEmpty().WithMessage("Send a clientRequestId so a resend is not recorded twice.")
            .MaximumLength(100);

        RuleFor(command => command.Request.Reason)
            .NotEmpty().WithMessage("A write-off needs a reason.")
            .MaximumLength(100);

        RuleFor(command => command.Request.Remarks).MaximumLength(500);
        RuleFor(command => command.Request.WarehouseCode).MaximumLength(50);

        RuleFor(command => command.Request.DocDate)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Say which day the stock spoiled or was damaged.")
            .Must(value => StockWriteOffIntake.ParseIsoDate(value) is not null)
            .WithMessage("The date must be a date like 2026-12-09.")
            .Must(value => StockWriteOffIntake.ParseIsoDate(value) is not DateOnly date
                || date <= StockWriteOffIntake.BusinessToday())
            .WithMessage("The date cannot be in the future.")
            .Must(value => StockWriteOffIntake.ParseIsoDate(value) is not DateOnly date
                || date >= StockWriteOffIntake.BusinessToday().AddDays(-MaxDaysBack))
            .WithMessage($"The date can be at most {MaxDaysBack} days back. Ask the office to write off anything older.");

        RuleFor(command => command.Request.Lines)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Add at least one line before reporting anything.")
            .Must(lines => lines is null || lines.Count <= MaxLines)
            .WithMessage($"One report can carry at most {MaxLines} lines.");

        RuleForEach(command => command.Request.Lines).SetValidator(new StockWriteOffLineValidator());
    }
}
