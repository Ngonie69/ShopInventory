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
    }
}
