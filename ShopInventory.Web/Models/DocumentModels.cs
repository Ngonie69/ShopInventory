namespace ShopInventory.Web.Models;

public class DocumentAttachmentDto
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string? MimeType { get; set; }
    public long FileSizeBytes { get; set; }
    public string FileSizeFormatted { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IncludeInEmail { get; set; }
    public string? FleetNumber { get; set; }
    public DateTime UploadedAt { get; set; }
    public string? UploadedByUserName { get; set; }
    public string DownloadUrl { get; set; } = string.Empty;
}

public class DocumentAttachmentListResponse
{
    public List<DocumentAttachmentDto> Attachments { get; set; } = new();
    public int TotalCount { get; set; }
}

public class PodAttachmentItemDto
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string? MimeType { get; set; }
    public long FileSizeBytes { get; set; }
    public string FileSizeFormatted { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DateTime UploadedAt { get; set; }
    public string? UploadedByUserName { get; set; }
    public string? UploadedFromLocation { get; set; }
    public string? FleetNumber { get; set; }
    public string DownloadUrl { get; set; } = string.Empty;
    public int InvoiceDocEntry { get; set; }
    public int InvoiceDocNum { get; set; }
    public string? CardCode { get; set; }
    public string? CardName { get; set; }
}

public class PodAttachmentListResponse
{
    public List<PodAttachmentItemDto> Items { get; set; } = new();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public bool HasMore { get; set; }
}

public class PodUploadStatusItem
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public string? DocDate { get; set; }
    public string? CardCode { get; set; }
    public string? CardName { get; set; }

    /// <summary>
    /// In US dollars, which SAP keeps every invoice's total in. <see cref="DocCurrency"/> is only what the invoice was
    /// raised in, so these add up across currencies and are never to be labelled with it.
    /// </summary>
    public decimal DocTotal { get; set; }
    public string? DocCurrency { get; set; }
    public int? CreatedByUserId { get; set; }
    public string? CreatedByUserCode { get; set; }
    public string? CreatedLocation { get; set; }
    public bool IsFullyCredited { get; set; }
    public string? CreditNoteNumber { get; set; }
    public string? CreditNoteReason { get; set; }
    public bool IsCrateInvoice { get; set; }
    public bool HasPod { get; set; }
    public bool HasProductPod { get; set; }
    public bool HasCratePod { get; set; }
    public DateTime? PodUploadedAt { get; set; }
    public string? PodUploadedBy { get; set; }
    public List<PodUploadUserSummary> PodUploadedByUsers { get; set; } = new();

    /// <summary>
    /// The truck the delivery was made with, as given on its PODs. Null when none of them carries a number.
    /// </summary>
    public string? FleetNumber { get; set; }

    public int PodCount { get; set; }
    public int ProductPodCount { get; set; }
    public int CratePodCount { get; set; }
}

public class PodUploadUserSummary
{
    public string Username { get; set; } = string.Empty;
    public string? Role { get; set; }
    public string? AssignedSection { get; set; }
    public int FileCount { get; set; }
    public DateTime? LatestUploadedAt { get; set; }
}

public class PodUploadStatusReport
{
    public string FromDate { get; set; } = string.Empty;
    public string ToDate { get; set; } = string.Empty;

    /// <summary>
    /// These counts, and <see cref="Items"/> itself, cover only the invoices the report still
    /// asks for a POD on. Invoices that credit notes have fully reversed are held apart in
    /// <see cref="FullyCreditedItems"/>, so they neither pad the total nor sit in the pending
    /// column of a completion figure nobody can move.
    /// </summary>
    public int TotalInvoices { get; set; }
    public int UploadedCount { get; set; }
    public int PendingCount { get; set; }
    public int FullyCreditedCount { get; set; }
    public bool CreditNoteDataComplete { get; set; } = true;
    public string? CreditNoteDataWarning { get; set; }
    public List<PodUploadStatusItem> Items { get; set; } = new();

    /// <summary>
    /// Invoices credit notes have fully reversed, reported as their own list and exported as
    /// their own workbook.
    /// </summary>
    public List<PodUploadStatusItem> FullyCreditedItems { get; set; } = new();
}

public class PodDashboardModel
{
    public string Username { get; set; } = string.Empty;
    public int UploadsToday { get; set; }
    public int UploadsThisWeek { get; set; }
    public int UploadsThisMonth { get; set; }
    public int TotalUploads { get; set; }
    public long TotalFileSizeBytes { get; set; }
    public string TotalFileSizeFormatted { get; set; } = string.Empty;
    public int UniqueInvoicesCovered { get; set; }
    public List<PodRecentUpload> RecentUploads { get; set; } = new();
    public List<PodDailyCount> DailyUploads { get; set; } = new();
}

public class PodRecentUpload
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public int InvoiceDocEntry { get; set; }
    public int InvoiceDocNum { get; set; }
    public string? CardName { get; set; }
    public string FileSizeFormatted { get; set; } = string.Empty;
    public DateTime UploadedAt { get; set; }
}

public class PodDailyCount
{
    public string Date { get; set; } = string.Empty;
    public int Count { get; set; }
}
