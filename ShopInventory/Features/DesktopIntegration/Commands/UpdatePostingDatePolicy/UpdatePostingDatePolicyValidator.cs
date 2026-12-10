using FluentValidation;
using ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy;

namespace ShopInventory.Features.DesktopIntegration.Commands.UpdatePostingDatePolicy;

public sealed class UpdatePostingDatePolicyValidator : AbstractValidator<UpdatePostingDatePolicyCommand>
{
    /// <summary>More than every shop there is, and few enough that the list fits its row.</summary>
    public const int MaxBusinessPartners = 200;

    /// <summary>SAP's <c>OCRD.CardCode</c> is 15 characters.</summary>
    public const int MaxCardCodeLength = 15;

    /// <summary><c>SystemConfigs.Value</c>, which holds the list as JSON.</summary>
    private const int MaxStoredLength = 4000;

    public UpdatePostingDatePolicyValidator()
    {
        RuleFor(x => x.CallerUserId).NotEmpty();

        RuleFor(x => x)
            .Must(x => x.AllowCustomPostingDate is not null || x.BusinessPartnerCodes is not null)
            .OverridePropertyName(nameof(UpdatePostingDatePolicyCommand.AllowCustomPostingDate))
            .WithMessage("Send allowCustomPostingDate, businessPartnerCodes, or both.");

        When(x => x.BusinessPartnerCodes is not null, () =>
        {
            RuleFor(x => x.BusinessPartnerCodes!.Count)
                .LessThanOrEqualTo(MaxBusinessPartners)
                .OverridePropertyName(nameof(UpdatePostingDatePolicyCommand.BusinessPartnerCodes))
                .WithMessage($"Choose at most {MaxBusinessPartners} business partners.");

            RuleForEach(x => x.BusinessPartnerCodes)
                .Cascade(CascadeMode.Stop)
                .NotEmpty().WithMessage("A business partner code cannot be blank.")
                .Must(code => code.Trim().Length <= MaxCardCodeLength)
                .WithMessage($"A business partner code is at most {MaxCardCodeLength} characters.");

            // The two rules above keep it well inside the column; this one catches what they cannot see,
            // such as codes whose characters JSON writes as escapes.
            RuleFor(x => x.BusinessPartnerCodes)
                .Must(codes => PostingDatePolicyKeys.Serialise(PostingDatePolicyKeys.Normalise(codes)).Length <= MaxStoredLength)
                .WithMessage("Too many business partners to save. Choose fewer.");
        });
    }
}
