namespace ShopInventory.DTOs;

/// <summary>
/// One SAP approval request against an A/R credit memo draft, as the approvals list shows it: the
/// request, the draft it holds, and what this app may do with it next.
/// </summary>
public sealed class CreditNoteApprovalListItemDto
{
    /// <summary>The SAP approval request code.</summary>
    public int Code { get; set; }

    /// <summary>Pending, Approved, NotApproved, Generated, GeneratedByAuthorizer or Cancelled.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>The originator's remarks on the request, as typed in the B1 client.</summary>
    public string? Remarks { get; set; }

    public DateTime? CreatedDate { get; set; }
    public string? CreatedTime { get; set; }

    public int? TemplateCode { get; set; }
    public string? TemplateName { get; set; }
    public int? StageCode { get; set; }
    public string? StageName { get; set; }

    public int? OriginatorId { get; set; }
    public string? OriginatorUserCode { get; set; }
    public string? OriginatorName { get; set; }

    public int? DraftEntry { get; set; }
    public int? DraftNum { get; set; }
    public string? CardCode { get; set; }
    public string? CardName { get; set; }
    public DateTime? DocDate { get; set; }
    public decimal DocTotal { get; set; }
    public decimal VatSum { get; set; }
    public string? DocCurrency { get; set; }
    public string? NumAtCard { get; set; }
    public string? Comments { get; set; }

    /// <summary>Without, Pending, Approved, Rejected, Generated, GeneratedbyAuthorizer or Cancelled — the draft's own state.</summary>
    public string? DraftAuthorizationStatus { get; set; }
    public bool DraftIsOpen { get; set; }
    public bool HasAttachment { get; set; }

    /// <summary>The credit note DocEntry once the request has been generated.</summary>
    public int? CreditNoteDocEntry { get; set; }

    /// <summary>The service approver may record a decision on the current stage — a rejection at least.</summary>
    public bool CanDecide { get; set; }

    /// <summary>
    /// The decision may be an approval. False beside <see cref="CanDecide"/> when the draft is
    /// <see cref="AlreadyCredited"/>: it can still be rejected, never approved.
    /// </summary>
    public bool CanApprove { get; set; }

    /// <summary>The request is approved and its draft is open, so it may be added.</summary>
    public bool CanAdd { get; set; }

    /// <summary>Why neither action is available, in a sentence — or what already happened.</summary>
    public string? StatusNote { get; set; }

    /// <summary>
    /// A credit note already in SAP for this customer, reference and total, entered no earlier than the
    /// draft — the credit was keyed directly while the draft waited. Approving or adding the draft
    /// would credit the customer twice. Null when there is none, or the check could not be made.
    /// </summary>
    public CreditNoteApprovalAlreadyCreditedDto? AlreadyCredited { get; set; }
}

/// <summary>The credit note that already credits a held draft.</summary>
public sealed class CreditNoteApprovalAlreadyCreditedDto
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }

    /// <summary>The day it was entered in SAP.</summary>
    public DateTime? EnteredDate { get; set; }

    /// <summary>The SAP user who entered it; null in the list, which names nobody to keep its reads down.</summary>
    public string? EnteredByUserCode { get; set; }
    public string? EnteredByName { get; set; }
}

public sealed class CreditNoteApprovalListResponseDto
{
    public List<CreditNoteApprovalListItemDto> Items { get; set; } = [];
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }

    /// <summary>The filter the list was read with: open, pending, approved, rejected or all.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>
    /// Pass back as <c>beforeCode</c> to read the next page. Null when this page is the end of the
    /// queue.
    /// </summary>
    /// <remarks>
    /// Paging by this rather than by <see cref="Page"/> is stable while credit memos are still being
    /// raised: a new one takes the highest Code, so it lands above everything here and cannot push a
    /// row this reader has already seen onto their next page.
    /// </remarks>
    public int? NextCursor { get; set; }
}

/// <summary>
/// How many requests each queue on the approvals page holds, in the caller's stage scope. Read
/// separately from the list so a page of one queue can say how long the others are.
/// </summary>
public sealed class CreditNoteApprovalCountsDto
{
    /// <summary>Waiting for a decision.</summary>
    public int Pending { get; set; }

    /// <summary>Approved and not yet added as the credit note.</summary>
    public int Approved { get; set; }

    /// <summary>Refused by an approver; SAP keeps the draft.</summary>
    public int Rejected { get; set; }
}

/// <summary>
/// One SAP user who has raised a credit memo approval request — a choice for the queue's
/// "raised by" filter.
/// </summary>
public sealed class CreditNoteApprovalOriginatorDto
{
    /// <summary>The SAP user's <c>InternalKey</c>, which the list's <c>originatorId</c> takes.</summary>
    public int Id { get; set; }

    public string? UserCode { get; set; }

    /// <summary>The SAP user name; null when SAP could not name the user, and the code is shown instead.</summary>
    public string? Name { get; set; }
}

public sealed class CreditNoteDraftLineDto
{
    public int LineNum { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal LineTotal { get; set; }
    public decimal VatSum { get; set; }
    public string? WarehouseCode { get; set; }
    public string? TaxCode { get; set; }
    public int? BaseType { get; set; }
    public int? BaseEntry { get; set; }
    public int? BaseLine { get; set; }
    public string? CreditReason { get; set; }
}

public sealed class CreditNoteDraftAttachmentDto
{
    public int LineNum { get; set; }

    /// <summary>The full file name, <c>name.ext</c>.</summary>
    public string FileName { get; set; } = string.Empty;
    public string? Extension { get; set; }
    public DateTime? AttachedOn { get; set; }
    public string? FreeText { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";

    /// <summary>A PDF or an image, which the page can show inline; anything else is download-only.</summary>
    public bool IsViewable { get; set; }

    /// <summary>The API route that streams the bytes.</summary>
    public string DownloadUrl { get; set; } = string.Empty;
}

/// <summary>One approver's row on the request: who may decide at which stage, and what they decided.</summary>
public sealed class CreditNoteApprovalDecisionLineDto
{
    public int? StageCode { get; set; }
    public string? StageName { get; set; }
    public int? UserId { get; set; }
    public string? UserCode { get; set; }
    public string? UserName { get; set; }

    /// <summary>Pending, Approved or NotApproved.</summary>
    public string Status { get; set; } = string.Empty;
    public string? Remarks { get; set; }
    public DateTime? DecidedDate { get; set; }
    public string? DecidedTime { get; set; }
}

/// <summary>The stage SAP is waiting on, and where the service approver stands on it.</summary>
public sealed class CreditNoteApprovalStageDto
{
    public int? Code { get; set; }
    public string? Name { get; set; }
    public int? ApproversRequired { get; set; }
    public List<string> ApproverUserCodes { get; set; } = [];

    /// <summary>The SAP user this app records decisions as.</summary>
    public string ServiceApproverUserCode { get; set; } = string.Empty;
    public bool ServiceApproverListed { get; set; }
    public bool ServiceApproverAlreadyDecided { get; set; }
}

public sealed class CreditNoteApprovalDetailDto
{
    public CreditNoteApprovalListItemDto Request { get; set; } = new();
    public List<CreditNoteDraftLineDto> Lines { get; set; } = [];
    public List<CreditNoteDraftAttachmentDto> Attachments { get; set; } = [];

    /// <summary>The attachment record could not be read; the rest of the detail is still good.</summary>
    public bool AttachmentsUnavailable { get; set; }
    public string? AttachmentsMessage { get; set; }
    public List<CreditNoteApprovalDecisionLineDto> Decisions { get; set; } = [];
    public CreditNoteApprovalStageDto? Stage { get; set; }

    /// <summary>
    /// What is left to credit on the invoice the open draft reverses, as the add weighs it; null when the
    /// draft is closed, names no invoice the platform could file it against, or the invoice could not be read.
    /// </summary>
    public CreditNoteApprovalInvoiceRoomDto? InvoiceRoom { get; set; }

    /// <summary>Why <see cref="InvoiceRoom"/> could not be read, when SAP did not answer; the add checks again.</summary>
    public string? InvoiceRoomMessage { get; set; }
}

/// <summary>
/// The invoice an open credit memo draft reverses, picked by the fiscal platform's rule, and what earlier
/// credit notes have already taken off it.
/// </summary>
public sealed class CreditNoteApprovalInvoiceRoomDto
{
    public int InvoiceDocEntry { get; set; }
    public int InvoiceDocNum { get; set; }

    /// <summary>The invoice's currency, which every amount here is in, as ZIMRA compares them.</summary>
    public string Currency { get; set; } = "USD";
    public decimal InvoiceTotal { get; set; }
    public decimal AlreadyCredited { get; set; }

    /// <summary>The part of <see cref="AlreadyCredited"/> the fiscal platform holds, REVMax's own credits included.</summary>
    public decimal CreditedOnPlatform { get; set; }
    public decimal Left { get; set; }

    /// <summary>The draft as raised, in <see cref="Currency"/>; the page scales it by the quantities typed.</summary>
    public decimal DraftTotal { get; set; }

    /// <summary>
    /// Every credit counted, by the number it is known under; REVMax's are marked. What ZIMRA shows credited
    /// without a document is "other credits at ZIMRA".
    /// </summary>
    public List<string> Credits { get; set; } = [];

    /// <summary>Console or Legacy when the fiscal platform's figure is in the count; null when it is not.</summary>
    public string? PlatformOrigin { get; set; }

    /// <summary>
    /// Why the platform's figure is not in the count, when it was asked; or, when it is, that ZIMRA's page could
    /// not be read, so it may be short.
    /// </summary>
    public string? PlatformNote { get; set; }

    /// <summary>Customer Ref. No. named this invoice while the lines were copied from another.</summary>
    public bool NamedOverCopiedLines { get; set; }

    /// <summary>The draft as raised credits more than is left.</summary>
    public bool Exceeds { get; set; }

    /// <summary>The invoice's standing in a sentence: total, earlier credits, what is left.</summary>
    public string Summary { get; set; } = string.Empty;
}

public sealed class CreditNoteApprovalDecisionRequestDto
{
    /// <summary>Approved or NotApproved.</summary>
    public string Decision { get; set; } = string.Empty;
    public string? Remarks { get; set; }

    /// <summary>A caller-chosen key that makes a repeated submission replay the first answer.</summary>
    public string? ClientRequestId { get; set; }
}

public sealed class CreditNoteApprovalDecisionResultDto
{
    public int Code { get; set; }
    public string Decision { get; set; } = string.Empty;

    /// <summary>The request's status after SAP recorded the decision.</summary>
    public string Status { get; set; } = string.Empty;
    public bool CanAdd { get; set; }

    /// <summary>Approved at this stage, but SAP is still waiting on a later one.</summary>
    public bool StillPending { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class AddApprovedCreditNoteRequestDto
{
    public string? ClientRequestId { get; set; }

    /// <summary>
    /// New quantities for draft lines, written to the draft before it is added. Lines left out, or
    /// given their current quantity, are left alone.
    /// </summary>
    public List<CreditNoteLineQuantityDto>? LineQuantities { get; set; }
}

public sealed class CreditNoteLineQuantityDto
{
    public int LineNum { get; set; }
    public decimal Quantity { get; set; }
}

/// <summary>A line whose quantity was changed on the draft before it was added.</summary>
public sealed class CreditNoteLineQuantityChangeDto
{
    public int LineNum { get; set; }
    public string? ItemCode { get; set; }
    public decimal From { get; set; }
    public decimal To { get; set; }
}

public sealed class CreditNoteApprovalFiscalisationDto
{
    public bool Attempted { get; set; }
    public bool Success { get; set; }
    public bool Skipped { get; set; }

    /// <summary>
    /// The device already held a receipt for this credit note, so nothing was filed and the receipt
    /// below was adopted from it.
    /// </summary>
    public bool AlreadyFiscalised { get; set; }

    /// <summary>The fiscal service's message: the full detail, as the incident and the Exception Center record it.</summary>
    public string? Message { get; set; }

    /// <summary>
    /// Why the platform refused it, in its own sentence for the person who added the note, when it sent one. The
    /// add's message shows this in place of <see cref="Message"/>.
    /// </summary>
    public string? UserMessage { get; set; }

    public string? ReceiptGlobalNo { get; set; }
}

public sealed class AddApprovedCreditNoteResultDto
{
    public int Code { get; set; }
    public int DraftEntry { get; set; }
    public int? CreditNoteDocEntry { get; set; }
    public int? CreditNoteDocNum { get; set; }

    /// <summary>False when the draft was added but SAP's answer did not name the credit note it became.</summary>
    public bool Resolved { get; set; }

    /// <summary>
    /// The SAP stage the request stood at when it was added. A repeat replays this answer after SAP
    /// has deleted the request, so it is what a stage-scoped caller's replay is checked against.
    /// </summary>
    public int? StageCode { get; set; }

    /// <summary>The lines whose quantities were changed on the draft before it was added.</summary>
    public List<CreditNoteLineQuantityChangeDto> QuantityChanges { get; set; } = [];
    public CreditNoteApprovalFiscalisationDto Fiscalisation { get; set; } = new();
    public string Message { get; set; } = string.Empty;
}
