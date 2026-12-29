using System.Text.Json.Serialization;
namespace ShopInventory.DTOs;

/// <summary>
/// DTO for inventory transfer response
/// </summary>
public class InventoryTransferDto
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public string? DocDate { get; set; }
    public string? DueDate { get; set; }
    public string? FromWarehouse { get; set; }
    public string? ToWarehouse { get; set; }
    public string? Comments { get; set; }
    public List<InventoryTransferLineDto>? Lines { get; set; }
}

/// <summary>
/// DTO for inventory transfer line
/// </summary>
public class InventoryTransferLineDto
{
    public int LineNum { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public string? FromWarehouseCode { get; set; }
    public string? ToWarehouseCode { get; set; }
    public string? UoMCode { get; set; }
}

/// <summary>
/// DTO for paginated inventory transfer response
/// </summary>
public class InventoryTransferListResponseDto
{
    public string? Warehouse { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Count { get; set; }
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }
    public bool HasMore { get; set; }
    public List<InventoryTransferDto>? Transfers { get; set; }
}

/// <summary>
/// DTO for inventory transfer response by date
/// </summary>
public class InventoryTransferDateResponseDto
{
    public string? Warehouse { get; set; }
    public string? Date { get; set; }
    public string? FromDate { get; set; }
    public string? ToDate { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Count { get; set; }
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }
    public bool HasMore { get; set; }
    public List<InventoryTransferDto>? Transfers { get; set; }
}

/// <summary>
/// DTO for inventory transfer creation response
/// </summary>
public class InventoryTransferCreatedResponseDto
{
    public string Message { get; set; } = "Inventory transfer created successfully";
    public InventoryTransferDto? Transfer { get; set; }
    public bool WasQueued { get; set; }
    public int? QueueId { get; set; }
    public string? QueueStatus { get; set; }
    public string? QueueExternalReference { get; set; }
    public int? EstimatedProcessingSeconds { get; set; }
    public string? StatusUrl { get; set; }

    /// <summary>
    /// True when the transfer was parked for approval rather than posted. <see cref="Transfer"/>
    /// stays null until every approval stage signs off.
    /// </summary>
    public bool RequiresApproval { get; set; }

    /// <summary>The held transfer, when <see cref="RequiresApproval"/> is true.</summary>
    public PendingInventoryTransferDto? PendingTransfer { get; set; }
}

#region Transfer Request DTOs

/// <summary>
/// DTO for inventory transfer request response
/// </summary>
public class InventoryTransferRequestDto
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public string? DocDate { get; set; }
    public string? DueDate { get; set; }
    public string? FromWarehouse { get; set; }
    public string? ToWarehouse { get; set; }
    public string? Comments { get; set; }

    /// <summary>
    /// <see cref="Comments"/> without the requester's name and email, which SAP keeps in the same
    /// field: what an edit's comments replace.
    /// </summary>
    public string? CommentText { get; set; }
    public string? DocumentStatus { get; set; }
    public string? RequesterEmail { get; set; }
    public string? RequesterName { get; set; }
    public int? RequesterBranch { get; set; }
    public int? RequesterDepartment { get; set; }
    public string? RequestedByRole { get; set; }
    public string? RequiredApproverRole { get; set; }
    public string? ApprovalStatus { get; set; }
    public string? DecisionBy { get; set; }
    public string? DecisionByRole { get; set; }
    public DateTime? DecisionAtUtc { get; set; }
    public Guid? ApprovalRequestId { get; set; }

    /// <summary>Who raised the request in this app; they may not approve it. Null when raised in SAP.</summary>
    public Guid? OriginatorUserId { get; set; }
    public string? ApprovalTemplateName { get; set; }
    public List<ApprovalStageProgressDto> ApprovalStages { get; set; } = [];
    public List<InventoryTransferRequestLineDto>? Lines { get; set; }

    /// <summary>
    /// SAP's own approval templates that cover this request's route: once approved here, converting it
    /// saves a SAP draft for SAP's approval instead of posting. Empty when none does, when the route
    /// touches a depot or a van, or when SAP's templates could not be read (<see cref="SapApprovalKnown"/>).
    /// </summary>
    public List<string> SapApprovalTemplates { get; set; } = [];

    /// <summary>False when SAP's templates could not be read, so <see cref="SapApprovalTemplates"/> says nothing.</summary>
    public bool SapApprovalKnown { get; set; }

    /// <summary>
    /// "Depot" (touches a depot, the factory shop or a van: this app's approval) or "Factory" (SAP's own
    /// approval only). Decided by the warehouses, so it is known without reading SAP.
    /// </summary>
    public string TransferType { get; set; } = "Depot";
}

/// <summary>
/// DTO for inventory transfer request line
/// </summary>
public class InventoryTransferRequestLineDto
{
    public int LineNum { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public string? FromWarehouseCode { get; set; }
    public string? ToWarehouseCode { get; set; }
    public string? UoMCode { get; set; }
}

/// <summary>
/// Request DTO for creating an inventory transfer request
/// </summary>
public class CreateTransferRequestDto
{
    /// <summary>
    /// The idempotency key: arrives in the <c>Idempotency-Key</c> header, and the controller copies it
    /// here. Never bound from the body or written back out, because some of these requests are
    /// serialized as they stand into the SAP payload, and SAP refuses a property it does not know.
    /// </summary>
    [JsonIgnore]
    public string? ClientRequestId { get; set; }

    /// <summary>
    /// Source warehouse code (can be overridden per line)
    /// </summary>
    public string? FromWarehouse { get; set; }

    /// <summary>
    /// Destination warehouse code (required)
    /// </summary>
    [System.ComponentModel.DataAnnotations.Required(ErrorMessage = "Destination warehouse is required")]
    public string? ToWarehouse { get; set; }

    /// <summary>
    /// Optional document date (defaults to today)
    /// </summary>
    public string? DocDate { get; set; }

    /// <summary>
    /// Optional due date
    /// </summary>
    public string? DueDate { get; set; }

    /// <summary>
    /// Optional comments/notes
    /// </summary>
    public string? Comments { get; set; }

    /// <summary>
    /// Email of the requester
    /// </summary>
    public string? RequesterEmail { get; set; }

    /// <summary>
    /// Name of the requester
    /// </summary>
    public string? RequesterName { get; set; }

    /// <summary>
    /// Branch ID of the requester
    /// </summary>
    public int? RequesterBranch { get; set; }

    /// <summary>
    /// Department ID of the requester
    /// </summary>
    public int? RequesterDepartment { get; set; }

    /// <summary>
    /// Transfer request line items (at least one required)
    /// </summary>
    [System.ComponentModel.DataAnnotations.Required(ErrorMessage = "At least one line item is required")]
    [System.ComponentModel.DataAnnotations.MinLength(1, ErrorMessage = "At least one line item is required")]
    public List<CreateTransferRequestLineDto>? Lines { get; set; }
}

/// <summary>
/// Line item for transfer request creation
/// </summary>
public class CreateTransferRequestLineDto
{
    /// <summary>
    /// Item code (required)
    /// </summary>
    [System.ComponentModel.DataAnnotations.Required(ErrorMessage = "Item code is required")]
    public string? ItemCode { get; set; }

    /// <summary>
    /// Quantity to transfer (must be positive)
    /// </summary>
    [System.ComponentModel.DataAnnotations.Required(ErrorMessage = "Quantity is required")]
    [System.ComponentModel.DataAnnotations.Range(0.00001, double.MaxValue, ErrorMessage = "Quantity must be greater than zero")]
    public decimal Quantity { get; set; }

    /// <summary>
    /// Optional UoM code for decimal quantity validation.
    /// </summary>
    public string? UoMCode { get; set; }

    /// <summary>
    /// Source warehouse for this line (overrides header FromWarehouse)
    /// </summary>
    public string? FromWarehouseCode { get; set; }

    /// <summary>
    /// Destination warehouse for this line (overrides header ToWarehouse)
    /// </summary>
    public string? ToWarehouseCode { get; set; }
}

/// <summary>
/// DTO for paginated transfer request list response
/// </summary>
public class TransferRequestListResponseDto
{
    public string? Warehouse { get; set; }

    /// <summary>The SAP document status the list was filtered to, or null when unfiltered.</summary>
    public string? Status { get; set; }

    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Count { get; set; }
    public bool HasMore { get; set; }
    public List<InventoryTransferRequestDto>? TransferRequests { get; set; }
}

/// <summary>
/// DTO for transfer request creation response
/// </summary>
public class TransferRequestCreatedResponseDto
{
    public string Message { get; set; } = "Transfer request created successfully";
    public InventoryTransferRequestDto? TransferRequest { get; set; }

    /// <summary>
    /// False when the request was approved as it was raised, which is every request an
    /// administrator raises: it can be converted to a transfer straight away.
    /// </summary>
    public bool RequiresApproval { get; set; } = true;
}

/// <summary>
/// DTO for transfer request conversion response
/// </summary>
public class TransferRequestConvertedResponseDto
{
    public string Message { get; set; } = "Transfer request converted successfully";
    public int RequestDocEntry { get; set; }
    public InventoryTransferDto? Transfer { get; set; }

    /// <summary>
    /// Where the request stands with SAP's own approval, when one of SAP's transfer templates covers its
    /// route: Saved (sent to SAP as a draft just now), AwaitingSapClient (the draft waits to be added in the
    /// B1 client), Pending (SAP's approver has it), or Added (SAP approved it and it is now a transfer).
    /// Null when SAP's approval does not apply.
    /// </summary>
    public string? SapApproval { get; set; }

    /// <summary>The SAP draft the transfer waits in for SAP's approval.</summary>
    public int? SapDraftDocEntry { get; set; }

    public int? SapDraftDocNum { get; set; }

    /// <summary>The SAP approval templates that cover the route.</summary>
    public List<string> SapApprovalTemplates { get; set; } = [];
}

public class TransferRequestDecisionResponseDto
{
    public string Message { get; set; } = string.Empty;
    public int RequestDocEntry { get; set; }
    public string Decision { get; set; } = string.Empty;
}

#endregion
