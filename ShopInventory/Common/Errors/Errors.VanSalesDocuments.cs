using ErrorOr;

namespace ShopInventory.Common.Errors;

public static partial class Errors
{
    /// <summary>Failures acting on a document the van sales app created, from the portal's Van Sales pages.</summary>
    public static class VanSalesDocuments
    {
        public static Error SaleNotFound(string reference) =>
            Error.NotFound("VanSalesDocuments.SaleNotFound", $"No online van sale was found under {reference}.");

        public static readonly Error CloseNotPermitted = Error.Forbidden(
            "VanSalesDocuments.CloseNotPermitted",
            "Only an administrator may close a van sale as not a sale.");

        public static readonly Error CloseReasonRequired = Error.Validation(
            "VanSalesDocuments.CloseReasonRequired",
            "Say why this is not a sale, in at least five characters and at most 500.");

        /// <summary>The closure rule refused; the message is its own sentence.</summary>
        public static Error CloseRefused(string reason) =>
            Error.Conflict("VanSalesDocuments.CloseRefused", reason);

        public static readonly Error SignNotPermitted = Error.Forbidden(
            "VanSalesDocuments.SignNotPermitted",
            "Only an administrator may sign and post a van sale from the office.");

        /// <summary>The signing rule, or the van's stock, refused; nothing was signed. The message is its own sentence.</summary>
        public static Error SignRefused(string reason) =>
            Error.Conflict("VanSalesDocuments.SignRefused", reason);

        /// <summary>The device did not sign, or could not say whether it did. The message says which.</summary>
        public static Error SignFailed(string message) =>
            Error.Failure("VanSalesDocuments.SignFailed", message);
    }
}
