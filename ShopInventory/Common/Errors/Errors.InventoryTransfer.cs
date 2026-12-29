using ErrorOr;

namespace ShopInventory.Common.Errors;

public static partial class Errors
{
    public static class InventoryTransfer
    {
        public static readonly Error SapDisabled =
            Error.Failure("InventoryTransfer.SapDisabled", "SAP integration is disabled.");

        public static Error NotFound(int docEntry) =>
            Error.NotFound("InventoryTransfer.NotFound", $"Inventory transfer with DocEntry {docEntry} not found.");

        public static Error TransferRequestNotFound(int docEntry) =>
            Error.NotFound("InventoryTransfer.TransferRequestNotFound", $"Transfer request with DocEntry {docEntry} not found.");

        public static Error ValidationFailed(string message) =>
            Error.Validation("InventoryTransfer.ValidationFailed", message);

        public static Error InvalidWarehouse(string message) =>
            Error.Validation("InventoryTransfer.InvalidWarehouse", message);

        public static Error InsufficientStock(string message) =>
            Error.Validation("InventoryTransfer.InsufficientStock", message);

        public static Error NegativeStock(string message) =>
            Error.Validation("InventoryTransfer.NegativeStock", $"Transfer rejected: {message}");

        public static Error SapTimeout =>
            Error.Failure("InventoryTransfer.SapTimeout", "Connection to SAP Service Layer timed out or was aborted.");

        /// <summary>
        /// The post was already in flight when it failed, so SAP may hold the document.
        /// </summary>
        /// <remarks>
        /// Distinct from <see cref="SapTimeout"/>, which is safe to retry because it can only be
        /// raised before anything was sent. This one must not read as "try again": the retry is
        /// how a lost reply becomes two transfer requests for the same movement.
        /// </remarks>
        public static Error SapPostUncertain =>
            Error.Failure(
                "InventoryTransfer.SapPostUncertain",
                "The transfer request was sent to SAP but the reply was lost. Check SAP for the document before creating it again.",
                // Keeps an idempotency claim standing: see Errors.Idempotency.OutcomeUnknownKey.
                new Dictionary<string, object> { [Idempotency.OutcomeUnknownKey] = true });

        public static Error SapConnectionError(string message) =>
            Error.Failure("InventoryTransfer.SapConnectionError", $"Unable to connect to SAP Service Layer. {message}");

        public static Error CreationFailed(string message) =>
            Error.Failure("InventoryTransfer.CreationFailed", message);

        public static Error InvalidDateFormat(string paramName) =>
            Error.Validation("InventoryTransfer.InvalidDateFormat", $"Invalid {paramName} format. Use yyyy-MM-dd format.");

        public static Error InvalidDateRange =>
            Error.Validation("InventoryTransfer.InvalidDateRange", "fromDate cannot be greater than toDate.");

        public static Error WarehouseCodeRequired =>
            Error.Validation("InventoryTransfer.WarehouseCodeRequired", "Warehouse code is required.");

        public static Error InvalidOperation(string message) =>
            Error.Validation("InventoryTransfer.InvalidOperation", message);

        public static readonly Error ApproverNotAuthenticated =
            Error.Unauthorized("InventoryTransfer.ApproverNotAuthenticated", "The approver is not authenticated.");

        public static readonly Error TransferRequestConverterRoleRequired =
            Error.Forbidden(
                "InventoryTransfer.TransferRequestConverterRoleRequired",
                "Only an administrator, stock controller, or depot controller can convert a transfer request.");

        public static Error ApproverRoleRequired(string roleName) =>
            Error.Forbidden("InventoryTransfer.ApproverRoleRequired", $"This transfer request must be approved by a {roleName}.");

        public static readonly Error ApprovalRequiresAdminReview =
            Error.Forbidden("InventoryTransfer.ApprovalRequiresAdminReview", "The request creator could not be verified. An administrator must review this transfer request.");

        public static Error ApproverWarehouseRequired(string warehouseCode) =>
            Error.Forbidden("InventoryTransfer.ApproverWarehouseRequired", $"You can only approve transfer requests for your assigned warehouse. Required warehouse: {warehouseCode}.");

        public static Error OwnDocumentApprovalNotAllowed(string documentLabel) =>
            Error.Forbidden("InventoryTransfer.SelfApprovalNotAllowed",
                $"You raised this {documentLabel}, so someone else has to approve it.");

        public static Error OwnChangeApprovalNotAllowed(string documentLabel) =>
            Error.Forbidden("InventoryTransfer.SelfApprovalNotAllowed",
                $"You changed this {documentLabel} after it was approved, so someone else has to approve the change.");

        public static readonly Error SelfApprovalNotAllowed =
            Error.Forbidden("InventoryTransfer.SelfApprovalNotAllowed", "You cannot approve or reject your own transfer request.");

        public static Error ApprovalAlreadyDecided(string status) =>
            Error.Conflict("InventoryTransfer.ApprovalAlreadyDecided", $"This transfer request has already been {status}.");

        public static readonly Error ApprovalInProgress =
            Error.Conflict("InventoryTransfer.ApprovalInProgress", "Another approval decision is already being processed for this transfer request.");

        /// <summary>
        /// A post for this transfer is already running. Says so plainly rather than starting a
        /// second one: a large transfer can spend minutes in SAP, and for all of that time the
        /// record still reads Approved, which is exactly when someone presses the button again.
        /// </summary>
        public static readonly Error PostInProgress =
            Error.Conflict(
                "InventoryTransfer.PostInProgress",
                "This transfer is already being posted to SAP. Give it a moment and refresh — posting it again would create a second document.");

        /// <summary>
        /// Someone else is converting this request right now. Keyed on the request, not the person, so
        /// two people pressing Convert at once cannot both post a transfer.
        /// </summary>
        public static Error ConversionInProgress(int requestDocNum) =>
            Error.Conflict(
                "InventoryTransfer.ConversionInProgress",
                $"Transfer request #{requestDocNum} is already being converted. Give it a moment and refresh; " +
                "converting it again could post a second transfer.");

        /// <summary>
        /// SAP's own approver rejected the draft a conversion saved for SAP's approval. Nothing moved, and
        /// converting again would only find the same rejected draft.
        /// </summary>
        public static Error SapApprovalRejected(int requestDocNum, int draftNum, string templates) =>
            Error.Conflict(
                "InventoryTransfer.SapApprovalRejected",
                $"SAP's approver rejected draft {draftNum} of transfer request #{requestDocNum} ({templates}), so nothing " +
                "was transferred. Close the request, or remove the draft in the SAP client and convert again to send a new one.");

        public static Error PendingTransferNotFound(Guid id) =>
            Error.NotFound("InventoryTransfer.PendingTransferNotFound", $"Pending inventory transfer {id} was not found.");

        public static Error NothingInStockToPost(string warehouseCode) =>
            Error.Conflict(
                "InventoryTransfer.NothingInStockToPost",
                $"None of this transfer's lines can be filled from {warehouseCode} right now, so there is nothing to post. " +
                "Withdraw it, or wait for the depot to be restocked.");

        /// <summary>
        /// The last post reached SAP and its answer was lost, so the document may already exist. Posting
        /// part of it now could put a second transfer in beside the first.
        /// </summary>
        public static readonly Error PostOutcomeUnknown =
            Error.Conflict(
                "InventoryTransfer.PostOutcomeUnknown",
                "The last post of this transfer timed out, so SAP may already hold it. Look for it in SAP first: " +
                "record its number if it is there, or retry the whole transfer if it is not.");

        /// <summary>
        /// The last post timed out before posts were stamped with an order number, so SAP cannot be
        /// searched for it and posting again could move the stock twice.
        /// </summary>
        public static readonly Error PostOutcomeUnsearchable =
            Error.Conflict(
                "InventoryTransfer.PostOutcomeUnsearchable",
                "The last post of this transfer timed out, and it was sent before transfers could be looked up in SAP " +
                "automatically, so it was not posted again. Look for it in SAP: record its number if it is there, " +
                "or withdraw it and raise it again if it is not.");

        public static Error WithdrawalNotAllowed(string status) =>
            Error.Conflict(
                "InventoryTransfer.WithdrawalNotAllowed",
                $"Only an approved transfer that failed to post can be withdrawn here; this one is {status}.");

        public static Error LineEditNotAllowed(string status) =>
            Error.Conflict(
                "InventoryTransfer.LineEditNotAllowed",
                $"Only a transfer waiting for approval, or approved and not yet in SAP, can have its lines changed; this one is {status}.");

        /// <summary>
        /// Someone who did not raise the transfer asked for more of it while it waits. They may be one of
        /// its approvers, and asking for more would make them unable to approve it.
        /// </summary>
        public static readonly Error LineIncreaseNotAllowed =
            Error.Forbidden(
                "InventoryTransfer.LineIncreaseNotAllowed",
                "While a transfer waits for approval, only the person who raised it or an administrator can ask for more " +
                "stock, add an item, or drop one of its warehouses. You can lower a quantity or take a line out.");

        /// <summary>The lines are not the ones the person was shown when they decided on, or changed, them.</summary>
        public static readonly Error LinesChangedSinceOpened =
            Error.Conflict(
                "InventoryTransfer.LinesChangedSinceOpened",
                "The lines of this transfer changed after you opened it, so nothing was recorded. Check them and try again.");

        /// <summary>A decision and a line change on the same waiting transfer, at the same moment.</summary>
        public static readonly Error PendingTransferBusy =
            Error.Conflict(
                "InventoryTransfer.PendingTransferBusy",
                "Someone else is changing or deciding this transfer right now. Refresh and try again.");

        public static Error SapTransferNotFound(int docNum, string toWarehouse) =>
            Error.NotFound(
                "InventoryTransfer.SapTransferNotFound",
                $"SAP has no inventory transfer #{docNum} into {toWarehouse} since this request was raised. Check the number.");

        public static Error SapTransferDoesNotMatch(int docNum, string detail) =>
            Error.Conflict(
                "InventoryTransfer.SapTransferDoesNotMatch",
                $"Inventory transfer #{docNum} in SAP is not this request: {detail}");

        public static Error SapTransferAlreadyRecorded(int docNum, string draftNumber) =>
            Error.Conflict(
                "InventoryTransfer.SapTransferAlreadyRecorded",
                $"Inventory transfer #{docNum} is already recorded against {draftNumber}.");

        public static Error PendingTransferNotActionable(string status) =>
            Error.Conflict("InventoryTransfer.PendingTransferNotActionable", $"This inventory transfer is {status} and can no longer be actioned.");

        public static Error WarehouseNotAssigned(string warehouseCode) =>
            Error.Forbidden(
                "InventoryTransfer.WarehouseNotAssigned",
                $"You are not assigned to source warehouse {warehouseCode}, so you cannot action this transfer.");

        /// <summary>
        /// Refuses a warehouse the caller picked for a document rather than one they were asked to
        /// action. Shares <c>WarehouseNotAssigned</c> so clients keep one code for both refusals.
        /// </summary>
        public static Error WarehouseNotAssignable(string warehouseCode) =>
            Error.Forbidden(
                "InventoryTransfer.WarehouseNotAssigned",
                $"You are not assigned to warehouse {warehouseCode}, so you cannot put it on this transfer request. " +
                "Choose one of your assigned warehouses.");

        public static readonly Error NoAssignedWarehouses =
            Error.Forbidden(
                "InventoryTransfer.NoAssignedWarehouses",
                "Your account has no assigned warehouses. Ask an administrator to assign one before actioning transfers.");

        public static Error PendingEditNotFound(Guid id) =>
            Error.NotFound("InventoryTransfer.PendingEditNotFound", $"Pending transfer request change {id} was not found.");

        public static readonly Error PendingEditBusy =
            Error.Conflict(
                "InventoryTransfer.PendingEditBusy",
                "Someone else is deciding or withdrawing this change right now. Refresh and try again.");

        public static Error PendingEditNotActionable(string status) =>
            Error.Conflict("InventoryTransfer.PendingEditNotActionable", $"This change is {status} and can no longer be actioned.");

        public static readonly Error TransferRequestNotEditable =
            Error.Conflict(
                "InventoryTransfer.TransferRequestNotEditable",
                "This transfer request is closed and can no longer be changed.");

        /// <summary>
        /// SAP would not close the request. <paramref name="decisionRecorded"/> says whether the
        /// local rejection was already written, because that is the difference between "nothing
        /// happened" and "we turned it down but SAP still has it open".
        /// </summary>
        public static Error TransferRequestCloseFailed(int docEntry, string reason, bool decisionRecorded = false) =>
            Error.Failure(
                "InventoryTransfer.TransferRequestCloseFailed",
                (decisionRecorded
                    ? $"The rejection was recorded, but transfer request {docEntry} could not be closed in SAP and is still open. "
                    : $"Transfer request {docEntry} could not be closed in SAP. ") + reason);

        public static Error TransferRequestEditInFlight(int docEntry) =>
            Error.Conflict(
                "InventoryTransfer.TransferRequestEditInFlight",
                $"A change to transfer request {docEntry} is already waiting for approval.");
    }
}
