using System.Text.Json.Serialization;

namespace ShopInventory.Web.Models;

public class InventoryTransferDto
{
    [JsonPropertyName("docEntry")]
    public int DocEntry { get; set; }

    [JsonPropertyName("docNum")]
    public int DocNum { get; set; }

    [JsonPropertyName("docDate")]
    public string? DocDate { get; set; }

    [JsonPropertyName("dueDate")]
    public string? DueDate { get; set; }

    [JsonPropertyName("fromWarehouse")]
    public string? FromWarehouse { get; set; }

    [JsonPropertyName("toWarehouse")]
    public string? ToWarehouse { get; set; }

    [JsonPropertyName("comments")]
    public string? Comments { get; set; }

    [JsonPropertyName("lines")]
    public List<InventoryTransferLineDto>? Lines { get; set; }
}

public class InventoryTransferLineDto
{
    [JsonPropertyName("lineNum")]
    public int LineNum { get; set; }

    [JsonPropertyName("itemCode")]
    public string? ItemCode { get; set; }

    [JsonPropertyName("itemDescription")]
    public string? ItemDescription { get; set; }

    [JsonPropertyName("quantity")]
    public decimal Quantity { get; set; }

    [JsonPropertyName("fromWarehouseCode")]
    public string? FromWarehouseCode { get; set; }

    [JsonPropertyName("toWarehouseCode")]
    public string? ToWarehouseCode { get; set; }

    [JsonPropertyName("uoMCode")]
    public string? UoMCode { get; set; }
}

public class InventoryTransferListResponse
{
    [JsonPropertyName("warehouse")]
    public string? Warehouse { get; set; }

    [JsonPropertyName("page")]
    public int Page { get; set; }

    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    [JsonPropertyName("totalPages")]
    public int TotalPages { get; set; }

    [JsonPropertyName("hasMore")]
    public bool HasMore { get; set; }

    [JsonPropertyName("transfers")]
    public List<InventoryTransferDto>? Transfers { get; set; }
}

public class InventoryTransferDateResponse
{
    [JsonPropertyName("warehouse")]
    public string? Warehouse { get; set; }

    [JsonPropertyName("date")]
    public string? Date { get; set; }

    [JsonPropertyName("fromDate")]
    public string? FromDate { get; set; }

    [JsonPropertyName("toDate")]
    public string? ToDate { get; set; }

    [JsonPropertyName("page")]
    public int Page { get; set; }

    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    [JsonPropertyName("totalPages")]
    public int TotalPages { get; set; }

    [JsonPropertyName("hasMore")]
    public bool HasMore { get; set; }

    [JsonPropertyName("transfers")]
    public List<InventoryTransferDto>? Transfers { get; set; }
}

#region Create Inventory Transfer Models

/// <summary>
/// Request DTO for creating an inventory transfer
/// </summary>
public class CreateInventoryTransferDto
{
    public string? FromWarehouse { get; set; }
    public string? ToWarehouse { get; set; }
    public string? DocDate { get; set; }
    public string? DueDate { get; set; }
    public string? Comments { get; set; }
    public string? ClientRequestId { get; set; }
    public List<CreateInventoryTransferLineDto> Lines { get; set; } = new();
}

/// <summary>
/// Line item for inventory transfer creation
/// </summary>
public class CreateInventoryTransferLineDto
{
    public string? ItemCode { get; set; }
    public decimal Quantity { get; set; }

    /// <summary>
    /// Unit of measure for the line. The API validates fractional quantities against it — both the
    /// line quantity and each FEFO-allocated batch quantity — and resolves it from its own Products
    /// table when the client leaves it null, a table nothing populates. An unsent UoM therefore
    /// rejects every decimal quantity. Send it from the product cache.
    /// </summary>
    public string? UoMCode { get; set; }

    public string? FromWarehouseCode { get; set; }
    public string? ToWarehouseCode { get; set; }
}

/// <summary>
/// DTO for inventory transfer creation response
/// </summary>
public class InventoryTransferCreatedResponse
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("transfer")]
    public InventoryTransferDto? Transfer { get; set; }

    /// <summary>
    /// True when the transfer was parked for approval rather than posted; <see cref="Transfer"/>
    /// stays null until every approval stage signs off.
    /// </summary>
    [JsonPropertyName("requiresApproval")]
    public bool RequiresApproval { get; set; }

    [JsonPropertyName("pendingTransfer")]
    public PendingInventoryTransferDto? PendingTransfer { get; set; }
}

#endregion

#region Transfer Request Models

/// <summary>
/// DTO for inventory transfer request response
/// </summary>
public class InventoryTransferRequestDto
{
    [JsonPropertyName("docEntry")]
    public int DocEntry { get; set; }

    [JsonPropertyName("docNum")]
    public int DocNum { get; set; }

    [JsonPropertyName("docDate")]
    public string? DocDate { get; set; }

    [JsonPropertyName("dueDate")]
    public string? DueDate { get; set; }

    [JsonPropertyName("fromWarehouse")]
    public string? FromWarehouse { get; set; }

    [JsonPropertyName("toWarehouse")]
    public string? ToWarehouse { get; set; }

    [JsonPropertyName("comments")]
    public string? Comments { get; set; }

    /// <summary>The comments without the requester's name and email, which SAP keeps in the same field.</summary>
    [JsonPropertyName("commentText")]
    public string? CommentText { get; set; }

    [JsonPropertyName("documentStatus")]
    public string? DocumentStatus { get; set; }

    [JsonPropertyName("requesterEmail")]
    public string? RequesterEmail { get; set; }

    [JsonPropertyName("requesterName")]
    public string? RequesterName { get; set; }

    [JsonPropertyName("requesterBranch")]
    public int? RequesterBranch { get; set; }

    [JsonPropertyName("requesterDepartment")]
    public int? RequesterDepartment { get; set; }

    [JsonPropertyName("requestedByRole")]
    public string? RequestedByRole { get; set; }

    [JsonPropertyName("requiredApproverRole")]
    public string? RequiredApproverRole { get; set; }

    [JsonPropertyName("approvalStatus")]
    public string? ApprovalStatus { get; set; }

    [JsonPropertyName("decisionBy")]
    public string? DecisionBy { get; set; }

    [JsonPropertyName("decisionByRole")]
    public string? DecisionByRole { get; set; }

    [JsonPropertyName("decisionAtUtc")]
    public DateTime? DecisionAtUtc { get; set; }

    [JsonPropertyName("approvalRequestId")]
    public Guid? ApprovalRequestId { get; set; }

    /// <summary>Who raised the request in this app; they may not approve it. Null when raised in SAP.</summary>
    [JsonPropertyName("originatorUserId")]
    public Guid? OriginatorUserId { get; set; }

    [JsonPropertyName("approvalTemplateName")]
    public string? ApprovalTemplateName { get; set; }

    [JsonPropertyName("approvalStages")]
    public List<ApprovalStageProgressModel> ApprovalStages { get; set; } = [];

    [JsonPropertyName("lines")]
    public List<InventoryTransferRequestLineDto>? Lines { get; set; }

    /// <summary>SAP's own approval templates covering this route; converting then saves a SAP draft for SAP's approval.</summary>
    [JsonPropertyName("sapApprovalTemplates")]
    public List<string> SapApprovalTemplates { get; set; } = [];

    /// <summary>False when the API could not read SAP's templates.</summary>
    [JsonPropertyName("sapApprovalKnown")]
    public bool SapApprovalKnown { get; set; }

    /// <summary>"Depot" (this app's approval) or "Factory" (SAP's own approval only).</summary>
    [JsonPropertyName("transferType")]
    public string TransferType { get; set; } = TransferTypeNames.Depot;

    [JsonIgnore]
    public bool IsFactory => string.Equals(TransferType, TransferTypeNames.Factory, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// DTO for inventory transfer request line
/// </summary>
public class InventoryTransferRequestLineDto
{
    [JsonPropertyName("lineNum")]
    public int LineNum { get; set; }

    [JsonPropertyName("itemCode")]
    public string? ItemCode { get; set; }

    [JsonPropertyName("itemDescription")]
    public string? ItemDescription { get; set; }

    [JsonPropertyName("quantity")]
    public decimal Quantity { get; set; }

    [JsonPropertyName("fromWarehouseCode")]
    public string? FromWarehouseCode { get; set; }

    [JsonPropertyName("toWarehouseCode")]
    public string? ToWarehouseCode { get; set; }

    [JsonPropertyName("uoMCode")]
    public string? UoMCode { get; set; }
}

/// <summary>
/// Request DTO for creating an inventory transfer request
/// </summary>
public class CreateTransferRequestDto
{
    /// <summary>
    /// Idempotency key for this entry, sent as the <c>Idempotency-Key</c> header (the API ignores it in
    /// the body). Kept on the request so the page's saved draft carries it. See IdempotentPost.
    /// </summary>
    public string? ClientRequestId { get; set; }

    public string? FromWarehouse { get; set; }
    public string? ToWarehouse { get; set; }
    public string? DocDate { get; set; }
    public string? DueDate { get; set; }
    public string? Comments { get; set; }
    public string? RequesterEmail { get; set; }
    public string? RequesterName { get; set; }
    public int? RequesterBranch { get; set; }
    public int? RequesterDepartment { get; set; }
    public List<CreateTransferRequestLineDto> Lines { get; set; } = new();
}

/// <summary>
/// Line item for transfer request creation
/// </summary>
public class CreateTransferRequestLineDto
{
    public string? ItemCode { get; set; }
    public decimal Quantity { get; set; }

    /// <summary>
    /// Unit of measure for the line. The API validates fractional quantities against it, and
    /// resolves it from its own Products table when the client leaves it null — a table nothing
    /// populates, so an unsent UoM rejects every decimal quantity. Send it from the product cache.
    /// </summary>
    public string? UoMCode { get; set; }

    public string? FromWarehouseCode { get; set; }
    public string? ToWarehouseCode { get; set; }
}

/// <summary>
/// DTO for paginated transfer request list response
/// </summary>
public class TransferRequestListResponse
{
    [JsonPropertyName("warehouse")]
    public string? Warehouse { get; set; }

    /// <summary>The SAP document status the list was filtered to, or null when unfiltered.</summary>
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("page")]
    public int Page { get; set; }

    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("hasMore")]
    public bool HasMore { get; set; }

    [JsonPropertyName("transferRequests")]
    public List<InventoryTransferRequestDto>? TransferRequests { get; set; }
}

/// <summary>
/// DTO for transfer request creation response
/// </summary>
public class TransferRequestCreatedResponse
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("transferRequest")]
    public InventoryTransferRequestDto? TransferRequest { get; set; }

    /// <summary>False when the request was approved as it was raised: every request an administrator raises.</summary>
    [JsonPropertyName("requiresApproval")]
    public bool RequiresApproval { get; set; } = true;
}

/// <summary>
/// DTO for transfer request conversion response
/// </summary>
public class TransferRequestConvertedResponse
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("requestDocEntry")]
    public int RequestDocEntry { get; set; }

    [JsonPropertyName("transfer")]
    public InventoryTransferDto? Transfer { get; set; }
}

public class TransferRequestDecisionResponse
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("requestDocEntry")]
    public int RequestDocEntry { get; set; }

    [JsonPropertyName("decision")]
    public string? Decision { get; set; }
}

#endregion
