using ErrorOr;

namespace ShopInventory.Common.Errors;

public static partial class Errors
{
    /// <summary>Failures reading the shop and vending sales tracker, setting its targets or emailing it.</summary>
    public static class SalesTracker
    {
        /// <summary>Far above what every shop and vending centre together sell in a month, so only a slip of the keyboard reaches it.</summary>
        public const decimal MaximumMonthTarget = 50_000_000m;

        public static readonly Error DayOutOfRange =
            Error.Validation("SalesTracker.DayOutOfRange", "Choose a day between 2020 and 2100.");

        public static readonly Error FutureDay =
            Error.Validation("SalesTracker.FutureDay", "The tracker can only be sent for today or a day already past.");

        public static Error UnknownBusiness(string business) =>
            Error.Validation("SalesTracker.UnknownBusiness", $"'{business}' is not a line of business. Use shops or vending.");

        public static readonly Error OutletRequired =
            Error.Validation("SalesTracker.OutletRequired", "Every target needs the shop's warehouse or the vending centre's business partner.");

        public static readonly Error LabelRequired =
            Error.Validation("SalesTracker.LabelRequired", "Every target needs the name the outlet is reported under.");

        public static Error OutletRepeated(string code) =>
            Error.Validation("SalesTracker.OutletRepeated", $"{code} is listed twice. Send each outlet's target once.");

        public static Error TargetNotPositive(string label) =>
            Error.Validation("SalesTracker.TargetNotPositive", $"{label}: the target with VAT must be above zero. Leave the outlet out to clear its target.");

        public static Error TargetNegative(string label) =>
            Error.Validation("SalesTracker.TargetNegative", $"{label}: the target before VAT cannot be negative.");

        public static Error TargetTooLarge(string label) =>
            Error.Validation("SalesTracker.TargetTooLarge", $"{label}: a month target above {MaximumMonthTarget:N0} is more than the whole business sells. Check the figure.");

        /// <summary>The most units a month's followed-products target may be.</summary>
        public const decimal MaximumMonthUnits = 10_000_000m;

        public static readonly Error UnitsTargetOutOfRange =
            Error.Validation("SalesTracker.UnitsTargetOutOfRange", $"A units target must be more than nothing and no more than {MaximumMonthUnits:N0}. Leave it empty for none.");

        /// <summary>The most vendors a vending centre may be counted as having.</summary>
        public const int MaximumVendors = 10_000;

        public static Error VendorsOutOfRange(string label) =>
            Error.Validation("SalesTracker.VendorsOutOfRange", $"{label}: the vendors must be between 1 and {MaximumVendors:N0}. Leave it empty for none.");

        public static Error BeforeVatAboveWithVat(string label) =>
            Error.Validation("SalesTracker.BeforeVatAboveWithVat", $"{label}: the target before VAT is more than the target with VAT. Check the two figures.");

        public static Error TargetDaysOutOfRange(string label, int daysInMonth) =>
            Error.Validation("SalesTracker.TargetDaysOutOfRange", $"{label}: the target days must be between 1 and {daysInMonth}.");

        public static readonly Error NoRecipients =
            Error.Validation("SalesTracker.NoRecipients", "Name at least one email address to send the sales tracker to.");

        public static Error InvalidAddress(string address) =>
            Error.Validation("SalesTracker.InvalidAddress", $"'{address}' is not an email address.");

        public static Error UnknownCadence(string cadence) =>
            Error.Validation("SalesTracker.UnknownCadence", $"'{cadence}' is not a sales tracker email. Use daily or monthly.");

        public static readonly Error EmailDisabled =
            Error.Failure("SalesTracker.EmailDisabled", "No recipient accepted the email. Email may be switched off in the API's configuration.");
    }
}
