using ErrorOr;

namespace ShopInventory.Common.Errors;

public static partial class Errors
{
    public static class StockWriteOff
    {
        public static readonly Error SapDisabled =
            Error.Failure("StockWriteOff.SapDisabled", "SAP integration is disabled, so nothing can be written off.");

        public static Error NotFound(int id) =>
            Error.NotFound("StockWriteOff.NotFound", $"Write-off {id} was not found.");

        public static readonly Error UserNotFound =
            Error.NotFound("StockWriteOff.UserNotFound", "Your account could not be found.");

        public static readonly Error WarehouseRequired =
            Error.Validation("StockWriteOff.WarehouseRequired", "Choose the warehouse the stock is leaving.");

        public static Error UnknownWarehouse(string warehouseCode) =>
            Error.Validation("StockWriteOff.UnknownWarehouse",
                $"SAP has no warehouse '{warehouseCode}'.");

        public static Error UnknownReason(string reason) =>
            Error.Validation("StockWriteOff.UnknownReason",
                $"'{reason}' is not one of the reasons a write-off may be given. Pick one from the list.");

        public static readonly Error NothingToWriteOff =
            Error.Validation("StockWriteOff.NothingToWriteOff", "Add at least one line before writing anything off.");

        public static Error LinesInvalid(string message) =>
            Error.Validation("StockWriteOff.LinesInvalid", message);

        public static Error NotActionable(string status) =>
            Error.Conflict("StockWriteOff.NotActionable", $"This write-off is {status} and can no longer be posted.");

        public static readonly Error PostInProgress =
            Error.Conflict("StockWriteOff.PostInProgress",
                "This write-off is already being posted to SAP. Wait for it to finish, then refresh.");

        public static readonly Error DuplicateRequestFromAnotherUser =
            Error.Conflict("StockWriteOff.DuplicateRequest", "This write-off id has already been used by another account.");

        public static Error InsufficientStock(string message) =>
            Error.Validation("StockWriteOff.InsufficientStock", message);

        public static Error PostFailed(string message) =>
            Error.Failure("StockWriteOff.PostFailed", message);

        /// <summary>
        /// The Web's one-step create found a till request under its id. A till request is the
        /// office's to post by id, where the decision is recorded, not something a create may adopt.
        /// </summary>
        public static readonly Error AwaitingOffice =
            Error.Conflict("StockWriteOff.AwaitingOffice",
                "This write-off was reported from a till and is waiting for the office. Post or reject it from the till requests.");

        public static Error NotRejectable(string status) =>
            Error.Conflict("StockWriteOff.NotRejectable", $"This write-off is {status} and can no longer be rejected.");

        // ── A till reporting wastage ─────────────────────────────────────────────────────────────
        // Forbidden, not validation: each says the account may not report write-offs at all as it
        // stands, which no change to the request would fix.

        public static readonly Error TillAccountInactive =
            Error.Forbidden("StockWriteOff.TillAccountInactive",
                "This account is not active, so it cannot report stock write-offs.");

        public static readonly Error TillNotAssignedToShop =
            Error.Forbidden("StockWriteOff.NoShop",
                "This account is not assigned to a shop, so it cannot report stock write-offs. Ask the office to assign it to its shop.");

        public static Error TillShopInactive(string shopName) =>
            Error.Forbidden("StockWriteOff.ShopInactive",
                $"Shop '{shopName}' is not active, so it cannot report stock write-offs.");

        public static Error TillShopHasNoWarehouse(string shopName) =>
            Error.Forbidden("StockWriteOff.ShopHasNoWarehouse",
                $"Shop '{shopName}' has no warehouse set, so there is nothing to write stock off from. Ask the office to set it.");

        /// <summary>Refused rather than rewritten: a till naming another warehouse is a bug or a probe.</summary>
        public static Error WarehouseOutsideShop(string requested, string shopWarehouse) =>
            Error.Forbidden("StockWriteOff.WarehouseOutsideShop",
                $"This till reports write-offs for its shop's warehouse {shopWarehouse} only, not {requested}.");
    }
}
