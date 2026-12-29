namespace ShopInventory.DTOs;

/// <summary>
/// A direct inventory transfer held locally while it moves through the approval process.
/// </summary>
public class PendingInventoryTransferDto
{
    public Guid Id { get; set; }

    /// <summary>Reference for the draft while it has no SAP document number, e.g. DT-2026-00007.</summary>
    public string? DraftNumber { get; set; }

    public string? FromWarehouse { get; set; }
    public string? ToWarehouse { get; set; }

    /// <summary>
    /// Every warehouse the transfer draws from, always populated. Each line can name its own source,
    /// so one transfer can carry stock out of several dispatch warehouses; the header's
    /// <see cref="FromWarehouse"/> is only the first of them.
    /// </summary>
    public List<string> FromWarehouses { get; set; } = [];

    /// <summary>Every warehouse the transfer delivers to, always populated.</summary>
    public List<string> ToWarehouses { get; set; } = [];

    /// <summary>AwaitingApproval, Approved, HeldInSap, Rejected, Posted, PostFailed or Cancelled.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>
    /// "Depot" (this app's approval) or "Factory" (SAP's own approval). Transfers raised before the two
    /// types existed read "Depot": they all went through this app's approval.
    /// </summary>
    public string TransferType { get; set; } = "Depot";

    /// <summary>A factory transfer's SAP draft, once it has been saved to SAP for SAP's approval.</summary>
    public int? SapDraftDocEntry { get; set; }
    public int? SapDraftDocNum { get; set; }

    /// <summary>AwaitingSapClient, Pending, Approved or Rejected, as the SAP draft read when last checked.</summary>
    public string? SapApprovalState { get; set; }

    /// <summary>The SAP approval templates that cover the route, joined.</summary>
    public string? SapApprovalTemplates { get; set; }

    /// <summary>When the SAP draft was last read.</summary>
    public DateTime? SapCheckedAtUtc { get; set; }

    public string CreatedByName { get; set; } = string.Empty;
    public string? CreatedByRole { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? DecidedAtUtc { get; set; }

    public int LineCount { get; set; }
    public decimal TotalQuantity { get; set; }
    public string? Comments { get; set; }
    public DateTime? DocDate { get; set; }
    public DateTime? DueDate { get; set; }

    /// <summary>Set once the transfer has posted to SAP.</summary>
    public int? SapDocEntry { get; set; }
    public int? SapDocNum { get; set; }
    public DateTime? PostedAtUtc { get; set; }

    /// <summary>When a post to SAP was last started, whatever came of it. Null if never tried.</summary>
    public DateTime? LastAttemptedAtUtc { get; set; }

    public string? LastError { get; set; }

    public Guid? ApprovalRequestId { get; set; }
    public string? ApprovalTemplateName { get; set; }

    /// <summary>Aggregate approval status: Pending, Approved, NotApproved, Generated or Cancelled.</summary>
    public string? ApprovalStatus { get; set; }

    public List<ApprovalStageProgressDto> ApprovalStages { get; set; } = [];

    /// <summary>Whether the caller may record a decision on this transfer right now.</summary>
    public bool CanCurrentUserDecide { get; set; }

    /// <summary>Whether the caller may change this transfer's lines right now.</summary>
    public bool CanCurrentUserEditLines { get; set; }

    /// <summary>
    /// Whether that change may ask for more: raise a quantity or add an item. False for somebody who may
    /// only lower a waiting transfer's lines or take them out.
    /// </summary>
    public bool CanCurrentUserAskForMore { get; set; }

    /// <summary>Whether the caller may withdraw this transfer while it waits for approval.</summary>
    public bool CanCurrentUserWithdraw { get; set; }

    public List<PendingInventoryTransferLineDto> Lines { get; set; } = [];

    /// <summary>
    /// Identifies the lines as they stand, always populated. Send it back with a decision
    /// (<see cref="SubmitPendingTransferDecisionDto.LinesVersion"/>) or a line change
    /// (<see cref="EditPendingTransferLinesDto.LinesVersion"/>) so it cannot land on lines that were
    /// changed after the person read them.
    /// </summary>
    public string? LinesVersion { get; set; }

    /// <summary>
    /// The distinct item codes on the transfer, always populated. The list endpoint answers
    /// without <see cref="Lines"/> to stay a single query, which left callers unable to tell
    /// what a held draft actually moves; the codes come off the payload already in hand, so
    /// they cost neither a query nor a SAP call.
    /// </summary>
    public List<string> ItemCodes { get; set; } = [];
}

public class PendingInventoryTransferLineDto
{
    public int LineNum { get; set; }
    public string? ItemCode { get; set; }

    /// <summary>
    /// Item name resolved from the local item cache when the draft is read; the stored payload
    /// only carries item codes, so this is blank for items the cache has not seen.
    /// </summary>
    public string? ItemDescription { get; set; }

    public decimal Quantity { get; set; }
    public string? UoMCode { get; set; }
    public string? FromWarehouseCode { get; set; }
    public string? ToWarehouseCode { get; set; }
}

public class PendingInventoryTransferListResponseDto
{
    public List<PendingInventoryTransferDto> Items { get; set; } = [];
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
}

/// <summary>
/// Returned when a transfer is submitted and parked for approval.
/// </summary>
public class PendingInventoryTransferSubmittedResponseDto
{
    public string Message { get; set; } = string.Empty;
    public PendingInventoryTransferDto? PendingTransfer { get; set; }
    public string? StatusUrl { get; set; }
}

/// <summary>
/// Result of approving or rejecting a pending direct transfer.
/// </summary>
public class PendingInventoryTransferDecisionResponseDto
{
    public string Message { get; set; } = string.Empty;
    public Guid PendingTransferId { get; set; }
    public string Decision { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public bool ApprovalProcessComplete { get; set; }

    /// <summary>Populated once the final approval posts the transfer to SAP.</summary>
    public InventoryTransferDto? Transfer { get; set; }
}

/// <summary>Why an approved transfer that failed to post is being withdrawn instead of retried.</summary>
public class WithdrawPendingTransferDto
{
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// Changes to the lines of a transfer that is waiting for approval, or approved and not yet in SAP.
/// Lines not named keep their quantity; a quantity of zero takes the line out;
/// <see cref="AddedLines"/> are items put on.
/// </summary>
public class EditPendingTransferLinesDto
{
    public List<EditPendingTransferLineDto> Lines { get; set; } = [];

    /// <summary>Items not on the transfer, added to it.</summary>
    public List<AddPendingTransferLineDto> AddedLines { get; set; } = [];

    /// <summary>Optional; recorded in the audit log beside what changed.</summary>
    public string? Reason { get; set; }

    /// <summary>
    /// The <see cref="PendingInventoryTransferDto.LinesVersion"/> the change was made on. Lines are named
    /// by position, so when they have changed since, the change is refused with 409 rather than applied to
    /// whatever now holds that position. Omit to apply it to whatever is there.
    /// </summary>
    public string? LinesVersion { get; set; }
}

public class EditPendingTransferLineDto
{
    /// <summary>The line's <see cref="PendingInventoryTransferLineDto.LineNum"/>.</summary>
    public int LineNum { get; set; }

    public decimal Quantity { get; set; }
}

public class AddPendingTransferLineDto
{
    public string ItemCode { get; set; } = string.Empty;

    public decimal Quantity { get; set; }

    /// <summary>Optional; taken from the product when left out. Only KG may be fractional.</summary>
    public string? UoMCode { get; set; }
}

/// <summary>The SAP number of a transfer found in SAP after its post timed out.</summary>
public class RecordPendingTransferSapDocumentDto
{
    public int SapDocNum { get; set; }
}

public class SubmitPendingTransferDecisionDto
{
    /// <summary>Approved or NotApproved.</summary>
    public string Decision { get; set; } = string.Empty;
    public Guid? StageId { get; set; }
    public string? Remarks { get; set; }

    /// <summary>
    /// The <see cref="PendingInventoryTransferDto.LinesVersion"/> the decision was made on. When the
    /// lines have changed since, the decision is refused with 409. Omit to decide on whatever is there.
    /// </summary>
    public string? LinesVersion { get; set; }
}
