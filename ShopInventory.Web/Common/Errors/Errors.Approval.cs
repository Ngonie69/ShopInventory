using ErrorOr;

namespace ShopInventory.Web.Common.Errors;

public static partial class Errors
{
    public static class Approval
    {
        public static Error LoadFailed(string message) => Error.Failure("Approval.LoadFailed", message);

        public static Error DecisionFailed(string message) => Error.Failure("Approval.DecisionFailed", message);

        public static Error NoLongerWaiting(string what) =>
            Error.Conflict("Approval.NoLongerWaiting", $"{what} is no longer waiting. Somebody has already decided it.");

        public static Error NotYours => Error.Forbidden("Approval.NotYours", "Your role cannot decide this kind of request.");

        public static Error NotAddable => Error.Validation("Approval.NotAddable", "This kind of request is not added to SAP from here.");
    }
}
