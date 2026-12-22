using FluentValidation;
using ShopInventory.Web.Features.CreditNoteApprovals.Commands.DecideCreditNoteApproval;

namespace ShopInventory.Web.Features.Approvals.Commands.DecideApproval;

public sealed class DecideApprovalValidator : AbstractValidator<DecideApprovalCommand>
{
    /// <summary>SAP's cap is the shortest of the sources', and one box serves them all.</summary>
    public const int MaxReasonLength = DecideCreditNoteApprovalValidator.MaxRemarksLength;

    public DecideApprovalValidator()
    {
        RuleFor(command => command.Decision.ClientRequestId).NotEmpty();
        RuleFor(command => command.Decision.Reason).MaximumLength(MaxReasonLength);
        RuleFor(command => command.Decision.Reason)
            .NotEmpty().WithMessage("Enter a reason before turning this down.")
            .When(command => !command.Decision.Approve);
    }
}
