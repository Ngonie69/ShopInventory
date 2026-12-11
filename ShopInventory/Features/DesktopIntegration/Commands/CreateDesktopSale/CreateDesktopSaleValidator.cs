using System.Globalization;
using FluentValidation;
using ShopInventory.Common.Sales;

namespace ShopInventory.Features.DesktopIntegration.Commands.CreateDesktopSale;

public sealed class CreateDesktopSaleValidator : AbstractValidator<CreateDesktopSaleCommand>
{
    public CreateDesktopSaleValidator()
    {
        // No rule on CardCode or WarehouseCode, here or on the lines. Both are read from the signed-in
        // account by the handler, and a till is expected to send neither — requiring them here would
        // reject exactly the well-formed requests this endpoint now wants. The handler still refuses a
        // request that names a customer or warehouse other than the account's.
        RuleFor(x => x.Request.Lines).NotEmpty().WithMessage("At least one line item is required");

        // The tender stays optional — a till that predates tender capture sends nothing, and the
        // compliance report would rather show that sale as unallocated than assume it was cash. What
        // is not allowed is an unrecognised tender: it would be stored, declared to ZIMRA as cash by
        // the fallback, and posted to the wrong SAP account, all without complaint.
        //
        // "Split" is the one header value that is not a tender: it says the tenders are in `payments`,
        // and is refused without them. A platform from before split payments refuses it here as an
        // unsupported tender, which is what keeps a till that is ahead of its server from selling.
        RuleFor(x => x.Request.PaymentMethod)
            .Must(TenderTypes.IsSupported)
            .When(x => !string.IsNullOrWhiteSpace(x.Request.PaymentMethod) && !SalePayments.IsSplit(x.Request.PaymentMethod))
            .WithMessage($"Payment method must be one of: {string.Join(", ", TenderTypes.SupportedTenders)}");

        RuleFor(x => x.Request.Payments)
            .NotNull()
            .When(x => SalePayments.IsSplit(x.Request.PaymentMethod))
            .WithMessage($"Payment method \"{SalePayments.Split}\" is only accepted with a payments list saying how the sale was paid");

        // A mobile wallet settles outside the till, so without the customer's confirmation reference
        // there is nothing tying the receipt to money that actually arrived.
        RuleFor(x => x.Request.PaymentReference)
            .NotEmpty()
            .When(x => TenderTypes.RequiresReference(x.Request.PaymentMethod))
            .WithMessage("A payment reference is required for Ecocash and Innbucks");

        // A sale paid several ways. The header only points at the payments, so each payment carries its
        // own tender and reference, and the money adds up from them.
        When(x => x.Request.Payments is not null, () =>
        {
            RuleFor(x => x.Request.PaymentMethod)
                .Must(SalePayments.IsSplit)
                .WithMessage($"A sale sent with payments must have payment method \"{SalePayments.Split}\"");

            RuleFor(x => x.Request.PaymentReference)
                .Empty()
                .WithMessage("A sale sent with payments carries its references on the payments; leave paymentReference empty");

            // Only a shop till takes split tenders. Vending sells for cash only, and the other routes
            // neither offer the choice nor are ready to post it.
            RuleFor(x => x.Request.Payments)
                .Must((x, _) => !SaleSourceSystems.FiscalisesInBackground(SaleSourceSystems.NormalizeTillSource(x.Request.SourceSystem)))
                .WithMessage("Vending sales are paid in cash only, so they cannot be split across payments")
                .DependentRules(() =>
                    RuleFor(x => x.Request.Payments)
                        .Must((x, _) => SaleSourceSystems.NormalizeTillSource(x.Request.SourceSystem) == SaleSourceSystems.ShopTill)
                        .WithMessage("Only a shop till sale can be paid with several tenders"));

            RuleFor(x => x.Request.Payments!.Count)
                .GreaterThanOrEqualTo(SalePayments.MinPayments)
                .OverridePropertyName("Request.Payments")
                .WithMessage("A sale paid one way is sent with paymentMethod, paymentReference and amountPaid, not as a single payment");

            RuleFor(x => x.Request.Payments!.Count)
                .LessThanOrEqualTo(SalePayments.MaxPayments)
                .OverridePropertyName("Request.Payments")
                .WithMessage($"A sale can be paid in at most {SalePayments.MaxPayments} payments");

            RuleForEach(x => x.Request.Payments).ChildRules(payment =>
            {
                payment.RuleFor(p => p.PaymentMethod)
                    .Must(TenderTypes.IsSupported)
                    .WithMessage($"Each payment's method must be one of: {string.Join(", ", TenderTypes.SupportedTenders)}");

                payment.RuleFor(p => p.PaymentReference)
                    .NotEmpty()
                    .When(p => TenderTypes.RequiresReference(p.PaymentMethod))
                    .WithMessage("An Ecocash or Innbucks payment needs its payment reference");

                payment.RuleFor(p => p.Amount)
                    .GreaterThan(0)
                    .WithMessage("Each payment's amount must be more than zero");

                payment.RuleFor(p => p.Amount)
                    .Must(InCents)
                    .WithMessage("Each payment's amount must be in whole cents");

                payment.RuleFor(p => p.Tendered)
                    .Must((p, tendered) => tendered >= p.Amount)
                    .When(p => p.Tendered is not null)
                    .WithMessage("A payment's tendered amount cannot be less than its amount");

                payment.RuleFor(p => p.Tendered)
                    .Must(tendered => InCents(tendered!.Value))
                    .When(p => p.Tendered is not null)
                    .WithMessage("A payment's tendered amount must be in whole cents");

                // Change is given in cash, so only cash can be handed over in excess of what it pays.
                payment.RuleFor(p => p.Tendered)
                    .Must((p, tendered) => tendered == p.Amount)
                    .When(p => p.Tendered is not null && !IsCash(p.PaymentMethod))
                    .WithMessage("Only a cash payment can be tendered more than its amount; leave tendered out on any other");
            });

            // What the customer handed over in all, change included, so the drawer can be reconciled
            // from the header as it always has been.
            RuleFor(x => x.Request.AmountPaid)
                .Must((x, paid) => paid == HandedOver(x.Request.Payments!))
                .When(x => x.Request.Payments!.Count > 0)
                .WithMessage(x =>
                    $"amountPaid must be what the payments handed over, {HandedOver(x.Request.Payments!).ToString("0.00", CultureInfo.InvariantCulture)}: "
                    + "each payment's tendered amount, or its amount where none was tendered");
        });

        // The format only. Whether the date may be used at all depends on the admin's switch, which is
        // data, so the handler decides that.
        RuleFor(x => x.Request.PostingDate)
            .Must(BeIsoDate)
            .When(x => !string.IsNullOrWhiteSpace(x.Request.PostingDate))
            .WithMessage("Posting date must be a date in the form yyyy-MM-dd");

        RuleForEach(x => x.Request.Lines).ChildRules(line =>
        {
            line.RuleFor(l => l.ItemCode).NotEmpty();
            line.RuleFor(l => l.Quantity).GreaterThan(0);
            line.RuleFor(l => l.UnitPrice).GreaterThanOrEqualTo(0);
            line.RuleFor(l => l.DiscountPercent).InclusiveBetween(0, 100);
        });
    }

    private static bool BeIsoDate(string? value) =>
        DateTime.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static bool InCents(decimal value) => value == Math.Round(value, 2);

    private static bool IsCash(string? tender) =>
        TenderTypes.TryNormalize(tender, out var normalized) && normalized == TenderTypes.Cash;

    /// <summary>Everything the payments handed over: each one's tendered amount, or its amount.</summary>
    internal static decimal HandedOver(IEnumerable<CreateDesktopSalePaymentRequest> payments) =>
        payments.Sum(payment => payment.Tendered ?? payment.Amount);
}
