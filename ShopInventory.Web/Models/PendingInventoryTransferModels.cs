using System.Text.Json.Serialization;

namespace ShopInventory.Web.Models;

/// <summary>
/// A direct inventory transfer held while it moves through the approval process.
/// </summary>
public class PendingInventoryTransferDto
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    /// <summary>Reference for the draft while it has no SAP document number, e.g. DT-2026-00007.</summary>
    [JsonPropertyName("draftNumber")]
    public string? DraftNumber { get; set; }

    [JsonPropertyName("fromWarehouse")]
    public string? FromWarehouse { get; set; }

    [JsonPropertyName("toWarehouse")]
    public string? ToWarehouse { get; set; }

    /// <summary>
    /// Every warehouse the transfer draws from. Lines can each name their own source, so the header's
    /// <see cref="FromWarehouse"/> is only the first. Empty from an API older than this field.
    /// </summary>
    [JsonPropertyName("fromWarehouses")]
    public List<string> FromWarehouses { get; set; } = [];

    /// <summary>Every warehouse the transfer delivers to.</summary>
    [JsonPropertyName("toWarehouses")]
    public List<string> ToWarehouses { get; set; } = [];

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    /// <summary>"Depot" (the app's approval) or "Factory" (SAP's own approval). See <see cref="TransferTypeNames"/>.</summary>
    [JsonPropertyName("transferType")]
    public string TransferType { get; set; } = TransferTypeNames.Depot;

    /// <summary>A factory transfer's SAP draft, once it has been saved to SAP for SAP's approval.</summary>
    [JsonPropertyName("sapDraftDocEntry")]
    public int? SapDraftDocEntry { get; set; }

    [JsonPropertyName("sapDraftDocNum")]
    public int? SapDraftDocNum { get; set; }

    /// <summary>AwaitingSapClient, Pending, Approved or Rejected, as the SAP draft read when last checked.</summary>
    [JsonPropertyName("sapApprovalState")]
    public string? SapApprovalState { get; set; }

    /// <summary>The SAP approval templates that cover the route, joined.</summary>
    [JsonPropertyName("sapApprovalTemplates")]
    public string? SapApprovalTemplates { get; set; }

    [JsonPropertyName("sapCheckedAtUtc")]
    public DateTime? SapCheckedAtUtc { get; set; }

    [JsonIgnore]
    public bool IsFactory => string.Equals(TransferType, TransferTypeNames.Factory, StringComparison.OrdinalIgnoreCase);

    [JsonPropertyName("createdByName")]
    public string CreatedByName { get; set; } = string.Empty;

    [JsonPropertyName("createdByRole")]
    public string? CreatedByRole { get; set; }

    [JsonPropertyName("createdByUserId")]
    public Guid CreatedByUserId { get; set; }

    [JsonPropertyName("createdAtUtc")]
    public DateTime CreatedAtUtc { get; set; }

    [JsonPropertyName("decidedAtUtc")]
    public DateTime? DecidedAtUtc { get; set; }

    [JsonPropertyName("lineCount")]
    public int LineCount { get; set; }

    [JsonPropertyName("totalQuantity")]
    public decimal TotalQuantity { get; set; }

    [JsonPropertyName("comments")]
    public string? Comments { get; set; }

    [JsonPropertyName("docDate")]
    public DateTime? DocDate { get; set; }

    [JsonPropertyName("dueDate")]
    public DateTime? DueDate { get; set; }

    [JsonPropertyName("sapDocEntry")]
    public int? SapDocEntry { get; set; }

    [JsonPropertyName("sapDocNum")]
    public int? SapDocNum { get; set; }

    [JsonPropertyName("postedAtUtc")]
    public DateTime? PostedAtUtc { get; set; }

    /// <summary>When a post to SAP was last started, whatever came of it. Null if never tried.</summary>
    [JsonPropertyName("lastAttemptedAtUtc")]
    public DateTime? LastAttemptedAtUtc { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    [JsonPropertyName("approvalRequestId")]
    public Guid? ApprovalRequestId { get; set; }

    [JsonPropertyName("approvalTemplateName")]
    public string? ApprovalTemplateName { get; set; }

    [JsonPropertyName("approvalStatus")]
    public string? ApprovalStatus { get; set; }

    [JsonPropertyName("approvalStages")]
    public List<ApprovalStageProgressModel> ApprovalStages { get; set; } = [];

    [JsonPropertyName("canCurrentUserDecide")]
    public bool CanCurrentUserDecide { get; set; }

    /// <summary>Whether the signed-in user may change this transfer's lines right now.</summary>
    [JsonPropertyName("canCurrentUserEditLines")]
    public bool CanCurrentUserEditLines { get; set; }

    /// <summary>
    /// Whether that change may raise a quantity or add an item. False for somebody who may only lower a
    /// waiting transfer's lines or take them out.
    /// </summary>
    [JsonPropertyName("canCurrentUserAskForMore")]
    public bool CanCurrentUserAskForMore { get; set; }

    /// <summary>Whether the signed-in user may withdraw this transfer right now.</summary>
    [JsonPropertyName("canCurrentUserWithdraw")]
    public bool CanCurrentUserWithdraw { get; set; }

    /// <summary>
    /// Identifies the lines as they were read. Sent back with a decision or a change, so neither lands
    /// on lines somebody else has changed since.
    /// </summary>
    [JsonPropertyName("linesVersion")]
    public string? LinesVersion { get; set; }

    [JsonPropertyName("lines")]
    public List<PendingInventoryTransferLineDto> Lines { get; set; } = [];

    /// <summary>
    /// Item codes on the transfer. Unlike <see cref="Lines"/> these are on the list response
    /// too, which is what lets the approval queue be filtered by product.
    /// </summary>
    [JsonPropertyName("itemCodes")]
    public List<string> ItemCodes { get; set; } = [];
}

public class PendingInventoryTransferLineDto
{
    [JsonPropertyName("lineNum")]
    public int LineNum { get; set; }

    [JsonPropertyName("itemCode")]
    public string? ItemCode { get; set; }

    /// <summary>Blank for items the API's item cache has not seen; show the code on its own then.</summary>
    [JsonPropertyName("itemDescription")]
    public string? ItemDescription { get; set; }

    [JsonPropertyName("quantity")]
    public decimal Quantity { get; set; }

    [JsonPropertyName("uoMCode")]
    public string? UoMCode { get; set; }

    [JsonPropertyName("fromWarehouseCode")]
    public string? FromWarehouseCode { get; set; }

    [JsonPropertyName("toWarehouseCode")]
    public string? ToWarehouseCode { get; set; }
}

public class PendingInventoryTransferListResponse
{
    [JsonPropertyName("items")]
    public List<PendingInventoryTransferDto> Items { get; set; } = [];

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    [JsonPropertyName("page")]
    public int Page { get; set; }

    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }
}

public class PendingInventoryTransferDecisionResponse
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("pendingTransferId")]
    public Guid PendingTransferId { get; set; }

    [JsonPropertyName("decision")]
    public string? Decision { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("approvalProcessComplete")]
    public bool ApprovalProcessComplete { get; set; }

    [JsonPropertyName("transfer")]
    public InventoryTransferDto? Transfer { get; set; }
}

/// <summary>
/// New quantities for an approved transfer's lines, zero taking a line out, and items added to it.
/// </summary>
public class EditPendingTransferLinesRequest
{
    [JsonPropertyName("lines")]
    public List<EditPendingTransferLineRequest> Lines { get; set; } = [];

    [JsonPropertyName("addedLines")]
    public List<AddPendingTransferLineRequest> AddedLines { get; set; } = [];

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("linesVersion")]
    public string? LinesVersion { get; set; }
}

public class EditPendingTransferLineRequest
{
    [JsonPropertyName("lineNum")]
    public int LineNum { get; set; }

    [JsonPropertyName("quantity")]
    public decimal Quantity { get; set; }
}

public class AddPendingTransferLineRequest
{
    [JsonPropertyName("itemCode")]
    public string ItemCode { get; set; } = string.Empty;

    [JsonPropertyName("quantity")]
    public decimal Quantity { get; set; }

    [JsonPropertyName("uoMCode")]
    public string? UoMCode { get; set; }
}

public class SubmitPendingTransferDecisionRequest
{
    [JsonPropertyName("decision")]
    public string Decision { get; set; } = string.Empty;

    [JsonPropertyName("stageId")]
    public Guid? StageId { get; set; }

    [JsonPropertyName("remarks")]
    public string? Remarks { get; set; }

    /// <summary>The held transfer's lines as the approver was shown them. Not used for a request change.</summary>
    [JsonPropertyName("linesVersion")]
    public string? LinesVersion { get; set; }
}

/// <summary>Statuses a held transfer can be in.</summary>
public static class PendingTransferStatuses
{
    public const string AwaitingApproval = "AwaitingApproval";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
    public const string Posted = "Posted";
    public const string PostFailed = "PostFailed";
    public const string Cancelled = "Cancelled";

    /// <summary>A factory transfer in SAP as a draft, held by SAP's own approval.</summary>
    public const string HeldInSap = "HeldInSap";
}

/// <summary>
/// The two kinds of transfer. A depot transfer touches a depot or a van and goes through
/// this app's approval; a factory transfer is everything else and goes through SAP's own approval.
/// </summary>
public static class TransferTypeNames
{
    public const string Depot = "Depot";
    public const string Factory = "Factory";
}

/// <summary>Where a factory transfer's SAP draft stands with SAP's approval.</summary>
public static class FactoryTransferSapStates
{
    public const string AwaitingSapClient = "AwaitingSapClient";
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
}
