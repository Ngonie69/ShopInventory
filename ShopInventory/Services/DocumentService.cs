using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using ShopInventory.Common.Pods;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using SkiaSharp;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ShopInventory.Services;

public class PodStatusInfo
{
    public DateTime UploadedAt { get; set; }
    public string? UploadedBy { get; set; }
    public int Count { get; set; }
    public List<PodUploadUserSummaryInfo> UploadedByUsers { get; set; } = [];

    /// <summary>The fleet numbers given on the PODs, latest upload first. Empty when none carries one.</summary>
    public List<string> FleetNumbers { get; set; } = [];
}

public class PodUploadUserSummaryInfo
{
    public string Username { get; set; } = string.Empty;
    public string? Role { get; set; }
    public string? AssignedSection { get; set; }
    public int FileCount { get; set; }
    public DateTime? LatestUploadedAt { get; set; }
}

/// <summary>
/// What an upload actually did: stored a new attachment, or matched an existing one.
/// </summary>
/// <param name="Attachment">The attachment the caller should use, new or reused.</param>
/// <param name="WasReused">
/// True when a duplicate guard matched and nothing new was stored. A caller with side effects —
/// an audit entry, a notification, a push — should skip them, because the event they announce
/// already happened.
/// </param>
public readonly record struct AttachmentUploadOutcome(DocumentAttachmentDto Attachment, bool WasReused);

/// <summary>
/// Service interface for document management operations
/// </summary>
public interface IDocumentService
{
    // Template Management
    Task<DocumentTemplateDto?> GetTemplateByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<DocumentTemplateDto?> GetDefaultTemplateAsync(string documentType, CancellationToken cancellationToken = default);
    Task<DocumentTemplateListResponseDto> GetAllTemplatesAsync(string? documentType = null, bool? activeOnly = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default);
    Task<DocumentTemplateDto> CreateTemplateAsync(UpsertDocumentTemplateRequest request, Guid userId, CancellationToken cancellationToken = default);
    Task<DocumentTemplateDto> UpdateTemplateAsync(int id, UpsertDocumentTemplateRequest request, CancellationToken cancellationToken = default);
    Task<bool> DeleteTemplateAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> SetDefaultTemplateAsync(int id, CancellationToken cancellationToken = default);
    Task<TemplatePlaceholdersDto> GetPlaceholdersAsync(string documentType, CancellationToken cancellationToken = default);

    // Document Generation
    Task<GenerateDocumentResponseDto> GenerateDocumentAsync(GenerateDocumentRequest request, Guid userId, CancellationToken cancellationToken = default);
    Task<GenerateDocumentResponseDto> EmailDocumentAsync(EmailDocumentRequest request, Guid userId, CancellationToken cancellationToken = default);

    // Document Attachments
    Task<DocumentAttachmentDto> UploadAttachmentAsync(UploadAttachmentRequest request, Stream fileStream, string fileName, string mimeType, Guid? userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="UploadAttachmentAsync"/>, but says whether an existing attachment was reused
    /// instead of a new one being stored.
    /// </summary>
    /// <remarks>
    /// The duplicate guards inside the upload are invisible to the caller — both a fresh store and a
    /// reuse return a valid attachment — so a caller with side effects fires them either way. That
    /// is what put two "POD Uploaded" notifications and two push messages on invoice 2229934 on
    /// 2026-08-20: the two requests raced, the second reused attachment 19106 as designed, and the
    /// handler went on to announce it a second time regardless.
    /// </remarks>
    Task<AttachmentUploadOutcome> UploadAttachmentWithOutcomeAsync(UploadAttachmentRequest request, Stream fileStream, string fileName, string mimeType, Guid? userId, CancellationToken cancellationToken = default);
    Task<DocumentAttachmentDto?> GetAttachmentByExternalReferenceAsync(string entityType, int entityId, string externalReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// The most recent attachment one user put on one entity inside <paramref name="window"/>, for
    /// callers that can rule out a second genuine attachment arriving that fast.
    /// </summary>
    /// <remarks>
    /// A last resort, and deliberately not used by <c>UploadAttachmentAsync</c> itself: for most
    /// entities a burst of attachments from one user is a person attaching several files at once,
    /// and collapsing those would lose their work. Only a caller that knows its own document is
    /// singular should ask.
    /// </remarks>
    Task<DocumentAttachmentDto?> FindRecentAttachmentByUploaderAsync(
        string entityType,
        int entityId,
        Guid uploaderId,
        TimeSpan window,
        CancellationToken cancellationToken = default);
    Task<DocumentAttachmentListResponseDto> GetAttachmentsAsync(string entityType, int entityId, CancellationToken cancellationToken = default);
    Task<(Stream? stream, string? fileName, string? mimeType)> DownloadAttachmentAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> DeleteAttachmentAsync(int id, CancellationToken cancellationToken = default);

    // POD (Proof of Delivery)
    Task<PodAttachmentListResponseDto> GetAllPodAttachmentsAsync(int page = 1, int pageSize = 20, string? cardCode = null, CancellationToken cancellationToken = default, DateTime? fromDate = null, DateTime? toDate = null, string? search = null, Guid? uploadedByUserId = null, string? uploadedByUsername = null, string? assignedSection = null, string? uploadedFromLocation = null);
    Task<List<int>> GetScopedPodInvoiceDocEntriesAsync(IEnumerable<int> candidateDocEntries, string assignedSection, CancellationToken cancellationToken = default);
    Task EnsureInvoiceCachedAsync(int sapDocEntry, int sapDocNum, string cardCode, string? cardName, CancellationToken cancellationToken = default);
    Task<Dictionary<int, PodStatusInfo>> GetPodStatusByDocEntriesAsync(List<int> docEntries, CancellationToken cancellationToken = default);

    // Document History
    Task<DocumentHistoryListResponseDto> GetDocumentHistoryAsync(string? documentType = null, int? entityId = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default);

    // Digital Signatures
    Task<DocumentSignatureDto> CreateSignatureAsync(CreateSignatureRequest request, Guid? userId, string? ipAddress, string? deviceInfo, CancellationToken cancellationToken = default);
    Task<DocumentSignatureListResponseDto> GetSignaturesAsync(string documentType, int documentId, CancellationToken cancellationToken = default);
    Task<bool> VerifySignatureAsync(int signatureId, CancellationToken cancellationToken = default);

    // Email Templates
    Task<EmailTemplateDto?> GetEmailTemplateByCodeAsync(string templateCode, CancellationToken cancellationToken = default);
    Task<EmailTemplateListResponseDto> GetAllEmailTemplatesAsync(bool? activeOnly = null, CancellationToken cancellationToken = default);
    Task<EmailTemplateDto> CreateEmailTemplateAsync(UpsertEmailTemplateRequest request, CancellationToken cancellationToken = default);
    Task<EmailTemplateDto> UpdateEmailTemplateAsync(int id, UpsertEmailTemplateRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Document service implementation
/// </summary>
public class DocumentService : IDocumentService
{
    private readonly ApplicationDbContext _context;
    private readonly IEmailService _emailService;
    private readonly ISAPServiceLayerClient _sapServiceLayerClient;
    private readonly ILogger<DocumentService> _logger;
    private readonly IMemoryCache _memoryCache;
    private readonly HybridCache _hybridCache;
    private readonly string _uploadPath;
    private readonly AttachmentSpool? _attachmentSpool;

    // attachmentSpool is where uploads go while the attachment store cannot take them. Without it an
    // upload the store refuses fails with AttachmentStorageUnavailableException, as it did before the
    // spool existed.
    public DocumentService(
        ApplicationDbContext context,
        IEmailService emailService,
        ISAPServiceLayerClient sapServiceLayerClient,
        ILogger<DocumentService> logger,
        IMemoryCache memoryCache,
        HybridCache hybridCache,
        IConfiguration configuration,
        AttachmentSpool? attachmentSpool = null)
    {
        _context = context;
        _emailService = emailService;
        _sapServiceLayerClient = sapServiceLayerClient;
        _logger = logger;
        _memoryCache = memoryCache;
        _hybridCache = hybridCache;
        _uploadPath = DocumentStoragePath.UploadRoot(configuration);
        _attachmentSpool = attachmentSpool;

        // Ensure upload directory exists
        if (!Directory.Exists(_uploadPath))
        {
            Directory.CreateDirectory(_uploadPath);
        }
    }

    #region Template Management

    public async Task<DocumentTemplateDto?> GetTemplateByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var template = await _context.Set<DocumentTemplateEntity>()
            .AsNoTracking()
            .Include(t => t.CreatedByUser)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

        return template == null ? null : MapToDto(template);
    }

    public async Task<DocumentTemplateDto?> GetDefaultTemplateAsync(string documentType, CancellationToken cancellationToken = default)
    {
        var template = await _context.Set<DocumentTemplateEntity>()
            .AsNoTracking()
            .Include(t => t.CreatedByUser)
            .FirstOrDefaultAsync(t => t.DocumentType == documentType && t.IsDefault && t.IsActive, cancellationToken);

        return template == null ? null : MapToDto(template);
    }

    public async Task<DocumentTemplateListResponseDto> GetAllTemplatesAsync(string? documentType = null, bool? activeOnly = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default)
    {
        var query = _context.Set<DocumentTemplateEntity>()
            .AsNoTracking()
            .Include(t => t.CreatedByUser)
            .AsQueryable();

        if (!string.IsNullOrEmpty(documentType))
        {
            query = query.Where(t => t.DocumentType == documentType);
        }

        if (activeOnly == true)
        {
            query = query.Where(t => t.IsActive);
        }

        var totalCount = await query.CountAsync(cancellationToken);
        var templates = await query
            .OrderByDescending(t => t.IsDefault)
            .ThenBy(t => t.Name)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new DocumentTemplateListResponseDto
        {
            Templates = templates.Select(MapToDto).ToList(),
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<DocumentTemplateDto> CreateTemplateAsync(UpsertDocumentTemplateRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        var template = new DocumentTemplateEntity
        {
            Name = request.Name,
            DocumentType = request.DocumentType,
            HtmlContent = request.HtmlContent,
            CssStyles = request.CssStyles,
            HeaderContent = request.HeaderContent,
            FooterContent = request.FooterContent,
            PaperSize = request.PaperSize,
            Orientation = request.Orientation,
            IsDefault = request.IsDefault,
            IsActive = request.IsActive,
            CreatedByUserId = userId,
            CreatedAt = DateTime.UtcNow
        };

        // If setting as default, unset other defaults for this document type
        if (request.IsDefault)
        {
            await UnsetDefaultTemplatesAsync(request.DocumentType, null, cancellationToken);
        }

        _context.Set<DocumentTemplateEntity>().Add(template);
        await _context.SaveChangesAsync(cancellationToken);

        return MapToDto(template);
    }

    public async Task<DocumentTemplateDto> UpdateTemplateAsync(int id, UpsertDocumentTemplateRequest request, CancellationToken cancellationToken = default)
    {
        var template = await _context.Set<DocumentTemplateEntity>()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

        if (template == null)
        {
            throw new Exception($"Template with ID {id} not found");
        }

        template.Name = request.Name;
        template.DocumentType = request.DocumentType;
        template.HtmlContent = request.HtmlContent;
        template.CssStyles = request.CssStyles;
        template.HeaderContent = request.HeaderContent;
        template.FooterContent = request.FooterContent;
        template.PaperSize = request.PaperSize;
        template.Orientation = request.Orientation;
        template.IsDefault = request.IsDefault;
        template.IsActive = request.IsActive;
        template.UpdatedAt = DateTime.UtcNow;

        // If setting as default, unset other defaults
        if (request.IsDefault)
        {
            await UnsetDefaultTemplatesAsync(request.DocumentType, id, cancellationToken);
        }

        await _context.SaveChangesAsync(cancellationToken);

        return MapToDto(template);
    }

    public async Task<bool> DeleteTemplateAsync(int id, CancellationToken cancellationToken = default)
    {
        var template = await _context.Set<DocumentTemplateEntity>()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

        if (template == null)
        {
            return false;
        }

        _context.Set<DocumentTemplateEntity>().Remove(template);
        await _context.SaveChangesAsync(cancellationToken);

        return true;
    }

    public async Task<bool> SetDefaultTemplateAsync(int id, CancellationToken cancellationToken = default)
    {
        var template = await _context.Set<DocumentTemplateEntity>()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

        if (template == null)
        {
            return false;
        }

        await UnsetDefaultTemplatesAsync(template.DocumentType, id, cancellationToken);

        template.IsDefault = true;
        template.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);

        return true;
    }

    public Task<TemplatePlaceholdersDto> GetPlaceholdersAsync(string documentType, CancellationToken cancellationToken = default)
    {
        var placeholders = new TemplatePlaceholdersDto
        {
            DocumentType = documentType,
            Placeholders = GetPlaceholdersByDocumentType(documentType)
        };

        return Task.FromResult(placeholders);
    }

    #endregion

    #region Document Generation

    public async Task<GenerateDocumentResponseDto> GenerateDocumentAsync(GenerateDocumentRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        try
        {
            // The type names the generated file, so it must be one the server knows. See DocumentStoragePath.
            var documentType = DocumentStoragePath.CanonicalDocumentType(request.DocumentType);
            if (documentType is null)
            {
                return new GenerateDocumentResponseDto
                {
                    Success = false,
                    Message = $"Unknown document type. Expected one of: {string.Join(", ", DocumentStoragePath.KnownDocumentTypes)}."
                };
            }

            // Get template
            var template = request.TemplateId.HasValue
                ? await GetTemplateByIdAsync(request.TemplateId.Value, cancellationToken)
                : await GetDefaultTemplateAsync(documentType, cancellationToken);

            if (template == null)
            {
                return new GenerateDocumentResponseDto
                {
                    Success = false,
                    Message = "Template not found"
                };
            }

            // Get document data
            var documentData = await GetDocumentDataAsync(documentType, request.EntityId, cancellationToken);
            if (documentData == null)
            {
                return new GenerateDocumentResponseDto
                {
                    Success = false,
                    Message = "Document data not found"
                };
            }

            // Generate HTML
            var html = RenderTemplate(template, documentData);

            // Convert to PDF (you would integrate a PDF library here like iTextSharp or DinkToPdf)
            var pdfBytes = await ConvertHtmlToPdfAsync(html);
            var fileName = $"{documentType}_{request.EntityId}_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf";
            var filePath = DocumentStoragePath.Within(_uploadPath, "documents", fileName);

            // Ensure directory exists
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

            // Save PDF
            await File.WriteAllBytesAsync(filePath, pdfBytes, cancellationToken);

            // Save to history
            if (request.SaveToHistory)
            {
                await SaveDocumentHistoryAsync(documentType, request.EntityId, template.Id, filePath, "Generated", userId, cancellationToken);
            }

            return new GenerateDocumentResponseDto
            {
                Success = true,
                Message = "Document generated successfully",
                FilePath = filePath,
                DownloadUrl = $"/api/document/download/{Path.GetFileName(filePath)}",
                FileContent = pdfBytes,
                FileName = fileName
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating document");
            return new GenerateDocumentResponseDto
            {
                Success = false,
                Message = $"Error generating document: {ex.Message}"
            };
        }
    }

    public async Task<GenerateDocumentResponseDto> EmailDocumentAsync(EmailDocumentRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        try
        {
            // Generate the document
            var generateRequest = new GenerateDocumentRequest
            {
                DocumentType = request.DocumentType,
                EntityId = request.EntityId,
                TemplateId = request.TemplateId,
                SaveToHistory = true
            };

            var generateResult = await GenerateDocumentAsync(generateRequest, userId, cancellationToken);
            if (!generateResult.Success)
            {
                return generateResult;
            }

            // Get email template if specified
            string emailSubject = request.Subject ?? $"{request.DocumentType} - {request.EntityId}";
            string emailBody = request.MessageBody ?? $"Please find attached your {request.DocumentType}.";

            if (request.EmailTemplateId.HasValue)
            {
                var emailTemplate = await _context.Set<EmailTemplateEntity>()
                    .FirstOrDefaultAsync(t => t.Id == request.EmailTemplateId.Value, cancellationToken);

                if (emailTemplate != null)
                {
                    var documentData = await GetDocumentDataAsync(request.DocumentType, request.EntityId, cancellationToken);
                    emailSubject = RenderEmailTemplate(emailTemplate.Subject, documentData);
                    emailBody = RenderEmailTemplate(emailTemplate.BodyContent, documentData);
                }
            }

            // Get attachments if requested
            var attachments = new List<(byte[] content, string fileName, string mimeType)>();
            attachments.Add((generateResult.FileContent!, generateResult.FileName!, "application/pdf"));

            if (request.IncludeAttachments)
            {
                var entityAttachments = await GetAttachmentsAsync(request.DocumentType, request.EntityId, cancellationToken);
                foreach (var attachment in entityAttachments.Attachments.Where(a => a.IncludeInEmail))
                {
                    var (stream, fileName, mimeType) = await DownloadAttachmentAsync(attachment.Id, cancellationToken);
                    if (stream != null)
                    {
                        using var ms = new MemoryStream();
                        await stream.CopyToAsync(ms, cancellationToken);
                        attachments.Add((ms.ToArray(), fileName!, mimeType!));
                    }
                }
            }

            // Send email
            var emailSent = await _emailService.SendEmailAsync(
                request.RecipientEmail,
                emailSubject,
                emailBody,
                attachments,
                request.CcEmails?.ToArray());

            // Save to history
            await SaveDocumentHistoryAsync(
                request.DocumentType,
                request.EntityId,
                request.TemplateId,
                generateResult.FilePath,
                "Emailed",
                userId,
                cancellationToken,
                request.RecipientEmail,
                emailSubject,
                emailSent,
                emailSent ? null : "Failed to send email");

            return new GenerateDocumentResponseDto
            {
                Success = emailSent,
                Message = emailSent ? "Document emailed successfully" : "Failed to send email",
                FilePath = generateResult.FilePath,
                FileName = generateResult.FileName
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error emailing document");
            return new GenerateDocumentResponseDto
            {
                Success = false,
                Message = $"Error emailing document: {ex.Message}"
            };
        }
    }

    #endregion

    #region Document Attachments

    /// <summary>
    /// Image MIME types eligible for compression.
    /// </summary>
    private static readonly HashSet<string> CompressibleImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg", "image/png", "image/webp"
    };

    /// <summary>
    /// What the bytes of a compressible upload must actually be: the formats of
    /// <see cref="CompressibleImageTypes"/>. A file sent as one of those types but encoded as something
    /// else is refused rather than handed to a decoder nobody meant to expose.
    /// </summary>
    private static readonly HashSet<SKEncodedImageFormat> CompressibleImageFormats =
    [
        SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Png, SKEncodedImageFormat.Webp
    ];

    /// <summary>Max dimension (width or height) for uploaded images.</summary>
    private const int MaxImageDimension = 1920;

    /// <summary>JPEG quality for compressed images (1-100).</summary>
    private const int JpegCompressionQuality = 75;

    /// <summary>
    /// How long after an upload an identical file on the same entity is treated as a re-submission
    /// of it rather than a new attachment. Long enough to cover a user retrying a failed upload,
    /// far short of deliberately attaching the same document again later.
    /// </summary>
    private static readonly TimeSpan DuplicateContentWindow = TimeSpan.FromMinutes(15);

    public async Task<DocumentAttachmentDto> UploadAttachmentAsync(UploadAttachmentRequest request, Stream fileStream, string fileName, string mimeType, Guid? userId, CancellationToken cancellationToken = default)
        => (await UploadAttachmentWithOutcomeAsync(request, fileStream, fileName, mimeType, userId, cancellationToken)).Attachment;

    public async Task<AttachmentUploadOutcome> UploadAttachmentWithOutcomeAsync(UploadAttachmentRequest request, Stream fileStream, string fileName, string mimeType, Guid? userId, CancellationToken cancellationToken = default)
    {
        var normalizedExternalReference = NormalizeExternalReference(request.ExternalReference);

        if (normalizedExternalReference is not null)
        {
            var existingAttachment = await FindAttachmentByExternalReferenceQuery(
                    request.EntityType,
                    request.EntityId,
                    normalizedExternalReference)
                .AsNoTracking()
                .Include(a => a.UploadedByUser)
                .FirstOrDefaultAsync(cancellationToken);

            if (existingAttachment is not null)
            {
                _logger.LogInformation(
                    "Reused attachment {AttachmentId} for duplicate external reference {ExternalReference} on {EntityType} {EntityId}",
                    existingAttachment.Id,
                    normalizedExternalReference,
                    request.EntityType,
                    request.EntityId);
                return new AttachmentUploadOutcome(MapToDto(existingAttachment), WasReused: true);
            }
        }

        // The entity type becomes a folder name, so it may only be a plain identifier, and the
        // folder must resolve inside the upload root. See DocumentStoragePath.
        if (!DocumentStoragePath.IsSafeEntityType(request.EntityType))
        {
            throw new ArgumentException("The entity type must be a plain name of letters, digits, '-' or '_'.");
        }

        var isCompressibleImage = CompressibleImageTypes.Contains(mimeType);

        // Compressed images are always saved as JPEG
        var fileExtension = isCompressibleImage ? ".jpg" : DocumentStoragePath.SafeExtension(fileName);
        var storedFileName = $"{Guid.NewGuid()}{fileExtension}";
        var attachmentPath = DocumentStoragePath.Within(_uploadPath, DocumentStoragePath.AttachmentsFolder, request.EntityType, request.EntityId.ToString());

        string fullPath;
        if (_attachmentSpool is { StoreUnavailable: true })
        {
            // The monitor's last test write already failed, so trying the store would only hold this
            // upload for the 20 to 60 seconds an unreachable share takes to say so.
            fullPath = await SaveUploadAsync(SpoolFolderFor(request), storedFileName, fileStream, isCompressibleImage, cancellationToken);
            _logger.LogInformation(
                "Kept an upload for {EntityType} {EntityId} on this server: the attachment store is not answering. It is moved there when it answers.",
                request.EntityType,
                request.EntityId);
        }
        else
        {
            var startPosition = fileStream.CanSeek ? fileStream.Position : (long?)null;
            try
            {
                fullPath = await SaveUploadAsync(attachmentPath, storedFileName, fileStream, isCompressibleImage, cancellationToken);
            }
            catch (AttachmentStorageUnavailableException storeFailure)
                when (_attachmentSpool is not null && startPosition is not null)
            {
                // The store failed before the monitor noticed. The upload has been read, so it can only
                // be written again from a stream that can go back; every controller passes a buffered
                // form file or a byte array, so in practice they all can.
                fileStream.Position = startPosition.Value;
                try
                {
                    fullPath = await SaveUploadAsync(SpoolFolderFor(request), storedFileName, fileStream, isCompressibleImage, cancellationToken);
                }
                catch (AttachmentStorageUnavailableException spoolFailure)
                {
                    _logger.LogError(
                        spoolFailure.InnerException,
                        "Could not keep an upload for {EntityType} {EntityId} on this server either, after the attachment store refused it. Spool: {SpoolPath}",
                        request.EntityType,
                        request.EntityId,
                        spoolFailure.AttachmentPath);
                    throw storeFailure;
                }

                _logger.LogWarning(
                    storeFailure.InnerException,
                    "The attachment store refused an upload for {EntityType} {EntityId}; kept it on this server, to be moved there when it answers. Store folder: {StorePath}",
                    request.EntityType,
                    request.EntityId,
                    storeFailure.AttachmentPath);
            }
        }

        if (isCompressibleImage)
        {
            mimeType = "image/jpeg";
        }

        // Get file size
        var fileInfo = new FileInfo(fullPath);

        // Hashed after storing rather than off the incoming stream: the stream has already been
        // consumed by the write above, and for a compressible image the stored bytes are the
        // re-encoded ones, so hashing here compares like with like on the next upload.
        var contentSha256 = await TryComputeFileHashAsync(fullPath, cancellationToken);

        var duplicateByContent = await FindRecentAttachmentByContentAsync(
            request.EntityType,
            request.EntityId,
            contentSha256,
            cancellationToken);

        if (duplicateByContent is not null)
        {
            TryDeleteStoredFile(fullPath);
            _logger.LogInformation(
                "Reused attachment {AttachmentId} for a re-upload of identical content on {EntityType} {EntityId} within {WindowMinutes} minute(s)",
                duplicateByContent.Id,
                request.EntityType,
                request.EntityId,
                DuplicateContentWindow.TotalMinutes);
            return new AttachmentUploadOutcome(MapToDto(duplicateByContent), WasReused: true);
        }

        // Create attachment record
        var attachment = new DocumentAttachmentEntity
        {
            EntityType = request.EntityType,
            EntityId = request.EntityId,
            ExternalReference = normalizedExternalReference,
            FileName = fileName,
            StoredFileName = fullPath,
            MimeType = mimeType,
            FileSizeBytes = fileInfo.Length,
            ContentSha256 = contentSha256,
            Description = request.Description,
            IncludeInEmail = request.IncludeInEmail,
            FleetNumber = request.FleetNumber,
            UploadedByUserId = userId,
            UploadedAt = DateTime.UtcNow
        };

        if (normalizedExternalReference is not null)
        {
            return await InsertAttachmentIdempotentlyAsync(attachment, fullPath, cancellationToken);
        }

        _context.Set<DocumentAttachmentEntity>().Add(attachment);
        await _context.SaveChangesAsync(cancellationToken);

        return new AttachmentUploadOutcome(MapToDto(attachment), WasReused: false);
    }

    /// <summary>The folder in <see cref="AttachmentSpool"/> an upload for this entity is kept in.</summary>
    private string SpoolFolderFor(UploadAttachmentRequest request) =>
        DocumentStoragePath.Within(_uploadPath, DocumentStoragePath.SpoolFolder, request.EntityType, request.EntityId.ToString());

    /// <summary>
    /// Writes an upload into <paramref name="folder"/>, as a compressed JPEG if it is a photo, and
    /// returns its full path. Any IO failure that is not the caller going away is reported as
    /// <see cref="AttachmentStorageUnavailableException"/>, with no file left behind.
    /// </summary>
    private async Task<string> SaveUploadAsync(
        string folder,
        string storedFileName,
        Stream fileStream,
        bool isCompressibleImage,
        CancellationToken cancellationToken)
    {
        // The attachment root is a network location in production, so an unreachable store fails
        // here for every upload at once rather than for one bad file — which is a retryable outage,
        // not a bad request. Nothing reads the client stream yet, so an IO failure at this point is
        // always storage.
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AttachmentStorageUnavailableException(folder, ex);
        }

        var fullPath = Path.Combine(folder, storedFileName);

        try
        {
            if (isCompressibleImage)
            {
                // Compress and resize the image before saving
                await CompressAndSaveImageAsync(fileStream, fullPath, cancellationToken);
            }
            else
            {
                // Save non-image files as-is
                using var fileStreamDisk = File.Create(fullPath);
                await fileStream.CopyToAsync(fileStreamDisk, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            && !cancellationToken.IsCancellationRequested)
        {
            // The cancellation guard matters here and not above: this block reads the request body,
            // and Kestrel's ConnectionResetException derives from IOException, so a caller that
            // walks away mid-upload would otherwise be logged as a storage outage. A share that dies
            // mid-write also leaves a truncated file behind — drop it so the content hash on the
            // retry does not match a partial upload.
            TryDeleteStoredFile(fullPath);
            throw new AttachmentStorageUnavailableException(folder, ex);
        }

        return fullPath;
    }

    /// <summary>
    /// Finds an attachment on the same entity holding identical content, uploaded recently enough
    /// that this upload is a re-submission of it rather than a deliberate second copy.
    /// </summary>
    /// <remarks>
    /// The external-reference check above only fires when the caller supplies a reference and
    /// supplies the same one each attempt. A client that sends none, or mints a fresh one per
    /// attempt, gets no duplicate protection at all from it — which is how invoice 2148037 ended up
    /// with two POD attachments 70 seconds apart on 2026-08-02: the retry was caught by its
    /// reference, the third attempt carried a different one and was stored.
    ///
    /// Content is the key that does not depend on the client behaving. The window is what keeps it
    /// honest: a retry arrives in seconds, so anything inside it is a duplicate submission, while
    /// re-attaching the same file days later stays a legitimate second attachment.
    ///
    /// Unlike the external-reference path this is a read followed by an insert, with no unique index
    /// to collapse a tie — the index cannot be unique precisely because the same file may be
    /// attached again later. Two genuinely simultaneous uploads of identical content can therefore
    /// still both be stored. That is narrower than the case this closes: a client retries after the
    /// first attempt answers, which serialises it. Making it airtight needs a uniqueness scope that
    /// expires, which Postgres cannot express as an index.
    /// </remarks>
    private async Task<DocumentAttachmentEntity?> FindRecentAttachmentByContentAsync(
        string entityType,
        int entityId,
        string? contentSha256,
        CancellationToken cancellationToken)
    {
        if (contentSha256 is null)
        {
            return null;
        }

        var cutoff = DateTime.UtcNow - DuplicateContentWindow;

        return await _context.Set<DocumentAttachmentEntity>()
            .AsNoTracking()
            .Include(a => a.UploadedByUser)
            .Where(a => a.EntityType == entityType
                && a.EntityId == entityId
                && a.ContentSha256 == contentSha256
                && a.UploadedAt >= cutoff)
            .OrderBy(a => a.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// SHA-256 of a stored file, or null when it cannot be read. Hashing is an optimisation for
    /// duplicate detection, never a reason to fail an upload that has already been written.
    /// </summary>
    private async Task<string?> TryComputeFileHashAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            using var sha256 = SHA256.Create();
            var hash = await sha256.ComputeHashAsync(stream, cancellationToken);
            return Convert.ToHexString(hash);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not hash stored attachment {Path}; duplicate content detection is skipped for it", path);
            return null;
        }
    }

    public async Task<DocumentAttachmentDto?> GetAttachmentByExternalReferenceAsync(string entityType, int entityId, string externalReference, CancellationToken cancellationToken = default)
    {
        var normalizedExternalReference = NormalizeExternalReference(externalReference);
        if (normalizedExternalReference is null)
        {
            return null;
        }

        var attachment = await FindAttachmentByExternalReferenceQuery(entityType, entityId, normalizedExternalReference)
            .AsNoTracking()
            .Include(a => a.UploadedByUser)
            .FirstOrDefaultAsync(cancellationToken);

        return attachment is null ? null : MapToDto(attachment);
    }

    public async Task<DocumentAttachmentDto?> FindRecentAttachmentByUploaderAsync(
        string entityType,
        int entityId,
        Guid uploaderId,
        TimeSpan window,
        CancellationToken cancellationToken = default)
    {
        if (window <= TimeSpan.Zero)
        {
            return null;
        }

        var cutoff = DateTime.UtcNow - window;

        var attachment = await _context.Set<DocumentAttachmentEntity>()
            .AsNoTracking()
            .Include(a => a.UploadedByUser)
            .Where(a => a.EntityType == entityType
                && a.EntityId == entityId
                && a.UploadedByUserId == uploaderId
                && a.UploadedAt >= cutoff)
            .OrderByDescending(a => a.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return attachment is null ? null : MapToDto(attachment);
    }

    /// <summary>
    /// Stores an uploaded photo as a JPEG no larger than <see cref="MaxImageDimension"/> on its long side,
    /// turned the way its EXIF orientation says.
    /// </summary>
    /// <remarks>
    /// Decoded by what the bytes are, not by the MIME type the client sent, and only if they are one of
    /// <see cref="CompressibleImageFormats"/>: anything else is refused as bad input before a file is
    /// written. A transparent pixel is stored black, as the ImageSharp implementation this replaced did.
    /// </remarks>
    private async Task CompressAndSaveImageAsync(Stream sourceStream, string outputPath, CancellationToken cancellationToken)
    {
        // The codec reads where it likes and a request body cannot seek, so the upload is read in first.
        using var buffer = new MemoryStream();
        await sourceStream.CopyToAsync(buffer, cancellationToken);

        using var data = SKData.CreateCopy(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        using var codec = SKCodec.Create(data);

        if (codec is null || !CompressibleImageFormats.Contains(codec.EncodedFormat))
        {
            throw new InvalidDataException("The file is not a JPEG, PNG or WebP image.");
        }

        using var decoded = SKBitmap.Decode(codec, codec.Info.WithColorType(SKColorType.Rgba8888).WithAlphaType(SKAlphaType.Premul))
            ?? throw new InvalidDataException("The image could not be read.");

        // Shrunk to fit a square box, so whether it is turned afterwards does not change the scale.
        var scale = Math.Min(1d, Math.Min((double)MaxImageDimension / decoded.Width, (double)MaxImageDimension / decoded.Height));
        var width = Math.Max(1, (int)Math.Round(decoded.Width * scale));
        var height = Math.Max(1, (int)Math.Round(decoded.Height * scale));

        var origin = codec.EncodedOrigin;
        var turnedSideways = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

        using var surface = SKSurface.Create(new SKImageInfo(
            turnedSideways ? height : width,
            turnedSideways ? width : height,
            SKColorType.Rgba8888,
            SKAlphaType.Premul))
            ?? throw new InvalidDataException("The image is too large to process.");

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(OrientationMatrix(origin, width, height));

        using (var source = SKImage.FromBitmap(decoded))
        {
            canvas.DrawImage(source, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }

        using var stored = surface.Snapshot();
        using var jpeg = stored.Encode(SKEncodedImageFormat.Jpeg, JpegCompressionQuality);

        await using var file = File.Create(outputPath);
        await jpeg.AsStream().CopyToAsync(file, cancellationToken);
    }

    /// <summary>
    /// Maps a <paramref name="width"/> × <paramref name="height"/> picture, as stored, onto the way it was
    /// taken. For the four sideways origins the result is <paramref name="height"/> wide.
    /// </summary>
    internal static SKMatrix OrientationMatrix(SKEncodedOrigin origin, float width, float height) => origin switch
    {
        // x' = ScaleX·x + SkewX·y + TransX;  y' = SkewY·x + ScaleY·y + TransY
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),        // mirrored
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1), // upside down
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),       // flipped
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),                // transposed
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, height, 1, 0, 0, 0, 0, 1),         // 90° clockwise
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, height, -1, 0, width, 0, 0, 1), // transversed
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, width, 0, 0, 1),        // 90° anticlockwise
        _ => SKMatrix.Identity
    };

    public async Task<DocumentAttachmentListResponseDto> GetAttachmentsAsync(string entityType, int entityId, CancellationToken cancellationToken = default)
    {
        var attachments = await _context.Set<DocumentAttachmentEntity>()
            .Include(a => a.UploadedByUser)
            .Where(a => a.EntityType == entityType && a.EntityId == entityId)
            .OrderByDescending(a => a.UploadedAt)
            .ToListAsync(cancellationToken);

        return new DocumentAttachmentListResponseDto
        {
            Attachments = attachments.Select(MapToDto).ToList(),
            TotalCount = attachments.Count
        };
    }

    public async Task<(Stream? stream, string? fileName, string? mimeType)> DownloadAttachmentAsync(int id, CancellationToken cancellationToken = default)
    {
        var attachment = await _context.Set<DocumentAttachmentEntity>()
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);

        if (attachment == null)
        {
            return (null, null, null);
        }

        var stream = TryOpenStoredFile(attachment.StoredFileName);
        if (stream is null)
        {
            // The spool may have moved the file into the store between reading the row and opening it,
            // and the row now says where.
            var storedNow = await _context.Set<DocumentAttachmentEntity>()
                .AsNoTracking()
                .Where(a => a.Id == id)
                .Select(a => a.StoredFileName)
                .FirstOrDefaultAsync(cancellationToken);

            if (storedNow is not null && !string.Equals(storedNow, attachment.StoredFileName, StringComparison.Ordinal))
            {
                stream = TryOpenStoredFile(storedNow);
            }
        }

        return stream is null
            ? (null, null, null)
            : (stream, attachment.FileName, attachment.MimeType);
    }

    /// <summary>The stored file opened for reading, or null if it is not there.</summary>
    private static Stream? TryOpenStoredFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return File.OpenRead(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public async Task<bool> DeleteAttachmentAsync(int id, CancellationToken cancellationToken = default)
    {
        var attachment = await _context.Set<DocumentAttachmentEntity>()
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);

        if (attachment == null)
        {
            return false;
        }

        // Delete file
        if (File.Exists(attachment.StoredFileName))
        {
            File.Delete(attachment.StoredFileName);
        }

        _context.Set<DocumentAttachmentEntity>().Remove(attachment);
        await _context.SaveChangesAsync(cancellationToken);

        return true;
    }

    /// <summary>
    /// SAP DocEntries of the invoices whose business partner is excluded from PODs, by card code or
    /// by name. Only locally cached invoices can be matched, so an invoice the app has never seen
    /// is not excluded here.
    /// </summary>
    internal static IQueryable<int> GetPodExcludedInvoiceDocEntries(ApplicationDbContext context)
    {
        var excludedCardCodes = PodExclusions.ExcludedCardCodes.ToArray();

        var excludedDocEntries = context.Invoices
            .Where(i => i.SAPDocEntry != null && i.CardCode != null && excludedCardCodes.Contains(i.CardCode.ToUpper()))
            .Select(i => i.SAPDocEntry!.Value);

        // One fragment at a time so each stays a plain ILIKE the provider can translate.
        foreach (var nameFragment in PodExclusions.ExcludedCardNameFragments)
        {
            var namePattern = $"%{nameFragment}%";
            excludedDocEntries = excludedDocEntries.Union(context.Invoices
                .Where(i => i.SAPDocEntry != null && i.CardName != null && EF.Functions.ILike(i.CardName, namePattern))
                .Select(i => i.SAPDocEntry!.Value));
        }

        return excludedDocEntries;
    }

    public async Task<PodAttachmentListResponseDto> GetAllPodAttachmentsAsync(int page = 1, int pageSize = 20, string? cardCode = null, CancellationToken cancellationToken = default, DateTime? fromDate = null, DateTime? toDate = null, string? search = null, Guid? uploadedByUserId = null, string? uploadedByUsername = null, string? assignedSection = null, string? uploadedFromLocation = null)
    {
        // Get DocEntries for excluded BPs so we can filter them out
        var excludedDocEntries = GetPodExcludedInvoiceDocEntries(_context);

        var query = _context.Set<DocumentAttachmentEntity>()
            .AsNoTracking()
            .Include(a => a.UploadedByUser)
            .Where(a => a.EntityType == "Invoice")
            .Where(a => !excludedDocEntries.Contains(a.EntityId))
            .Where(a =>
                EF.Functions.ILike(a.FileName, "%pod%") ||
                EF.Functions.ILike(a.FileName, "%proof of delivery%") ||
                (a.Description != null && (EF.Functions.ILike(a.Description, "%pod%") || EF.Functions.ILike(a.Description, "%proof of delivery%")))
            )
            .AsQueryable();

        // Filter by uploading user (used for Driver role - they only see their own PODs)
        if (uploadedByUserId.HasValue)
        {
            query = query.Where(a => a.UploadedByUserId == uploadedByUserId.Value);
        }

        if (!string.IsNullOrWhiteSpace(uploadedByUsername))
        {
            var uploadedByPattern = $"%{uploadedByUsername.Trim()}%";
            query = query.Where(a =>
                a.UploadedByUser != null &&
                a.UploadedByUser.Username != null &&
                EF.Functions.ILike(a.UploadedByUser.Username, uploadedByPattern));
        }

        if (!string.IsNullOrWhiteSpace(uploadedFromLocation))
        {
            var locationPattern = $"%{uploadedFromLocation.Trim()}%";
            query = query.Where(a =>
                a.UploadedByUser != null &&
                a.UploadedByUser.AssignedSection != null &&
                EF.Functions.ILike(a.UploadedByUser.AssignedSection, locationPattern));
        }

        if (fromDate.HasValue)
        {
            // UploadedAt is timestamptz — Npgsql requires DateTime.Utc for comparisons
            var fromUtc = DateTime.SpecifyKind(fromDate.Value.Date, DateTimeKind.Utc);
            query = query.Where(a => a.UploadedAt >= fromUtc);
        }

        if (toDate.HasValue)
        {
            var toUtc = DateTime.SpecifyKind(toDate.Value.Date.AddDays(1), DateTimeKind.Utc);
            query = query.Where(a => a.UploadedAt < toUtc);
        }

        if (!string.IsNullOrEmpty(cardCode))
        {
            // Support comma-separated card codes for multi-account customers
            var cardCodes = cardCode.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

            var invoiceDocEntries = _context.Invoices
                .Where(i => cardCodes.Contains(i.CardCode) && i.SAPDocEntry != null)
                .Select(i => i.SAPDocEntry!.Value);

            query = query.Where(a => invoiceDocEntries.Contains(a.EntityId));
        }

        // Free-text search across invoice number, customer name, customer code, and uploader username
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var pattern = $"%{term}%";
            var matchingDocEntries = _context.Invoices
                .Where(i => i.SAPDocEntry != null && (
                    (i.SAPDocNum != null && i.SAPDocNum.ToString()!.Contains(term)) ||
                    (i.CardName != null && EF.Functions.ILike(i.CardName, pattern)) ||
                    EF.Functions.ILike(i.CardCode, pattern)
                ))
                .Select(i => i.SAPDocEntry!.Value);

            var matchingUploaderIds = _context.Users
                .Where(u => u.Username != null && EF.Functions.ILike(u.Username, pattern))
                .Select(u => u.Id);

            query = query.Where(a =>
                matchingDocEntries.Contains(a.EntityId) ||
                (a.UploadedByUserId.HasValue && matchingUploaderIds.Contains(a.UploadedByUserId.Value)));
        }

        if (!string.IsNullOrWhiteSpace(assignedSection))
        {
            var sectionFilterValues = PodLocationScope.GetSectionFilterValues(assignedSection)
                .Select(value => value.ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var warehouseCodes = await GetPodWarehouseCodesForAssignedSectionAsync(assignedSection, cancellationToken);

            if (sectionFilterValues.Length == 0 && warehouseCodes.Length == 0)
            {
                return new PodAttachmentListResponseDto
                {
                    Items = [],
                    TotalCount = 0,
                    Page = page,
                    PageSize = pageSize,
                    HasMore = false
                };
            }

            query = query.Where(a =>
                (a.UploadedByUser != null &&
                 a.UploadedByUser.AssignedSection != null &&
                 sectionFilterValues.Contains(a.UploadedByUser.AssignedSection.ToUpper())) ||
                _context.Invoices.Any(invoice =>
                    invoice.SAPDocEntry == a.EntityId &&
                    invoice.DocumentLines.Any(line =>
                        line.WarehouseCode != null &&
                        warehouseCodes.Contains(line.WarehouseCode.ToUpper()))));
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var attachments = await query
            .OrderByDescending(a => a.UploadedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var entityIds = attachments.Select(a => a.EntityId).Distinct().ToList();
        var invoices = await _context.Invoices
            .Where(i => i.SAPDocEntry != null && entityIds.Contains(i.SAPDocEntry.Value))
            .Select(i => new
            {
                DocEntry = i.SAPDocEntry!.Value,
                DocNum = i.SAPDocNum ?? 0,
                i.CardCode,
                i.CardName,
                i.CreatedAt,
                i.UpdatedAt,
                i.Id
            })
            .ToListAsync(cancellationToken);

        var duplicateDocEntries = invoices
            .GroupBy(i => i.DocEntry)
            .Count(g => g.Count() > 1);

        if (duplicateDocEntries > 0)
        {
            // Debug, not Warning: the lookup below already resolves each DocEntry to its best row by
            // a fixed set of tie-breakers, so a duplicate in the cache changes nothing the caller
            // sees. It is a housekeeping observation about the local Invoices table, not a fault on
            // this read path, and it was raising a production warning on an ordinary POD list load.
            _logger.LogDebug(
                "Detected {DuplicateCount} duplicate cached invoice doc entries while loading POD attachments",
                duplicateDocEntries);
        }

        var invoiceLookup = invoices
            .GroupBy(i => i.DocEntry)
            .ToDictionary(
                g => g.Key,
                g => g
                    .OrderByDescending(i => i.DocNum > 0)
                    .ThenByDescending(i => !string.IsNullOrWhiteSpace(i.CardCode))
                    .ThenByDescending(i => !string.IsNullOrWhiteSpace(i.CardName))
                    .ThenByDescending(i => i.UpdatedAt ?? i.CreatedAt)
                    .ThenByDescending(i => i.Id)
                    .First());

        var items = attachments.Select(a =>
        {
            var dto = MapToDto(a);
            invoiceLookup.TryGetValue(a.EntityId, out var inv);
            return new PodAttachmentItemDto
            {
                Id = dto.Id,
                FileName = dto.FileName,
                MimeType = dto.MimeType,
                FileSizeBytes = dto.FileSizeBytes,
                FileSizeFormatted = dto.FileSizeFormatted,
                Description = dto.Description,
                UploadedAt = dto.UploadedAt,
                UploadedByUserName = dto.UploadedByUserName,
                UploadedFromLocation = a.UploadedByUser?.AssignedSection,
                FleetNumber = dto.FleetNumber,
                DownloadUrl = dto.DownloadUrl,
                InvoiceDocEntry = a.EntityId,
                InvoiceDocNum = inv?.DocNum ?? 0,
                CardCode = inv?.CardCode,
                CardName = inv?.CardName
            };
        }).ToList();

        return new PodAttachmentListResponseDto
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            HasMore = (page * pageSize) < totalCount
        };
    }

    public async Task<List<int>> GetScopedPodInvoiceDocEntriesAsync(
        IEnumerable<int> candidateDocEntries,
        string assignedSection,
        CancellationToken cancellationToken = default)
    {
        var distinctDocEntries = candidateDocEntries
            .Where(docEntry => docEntry > 0)
            .Distinct()
            .ToList();

        if (distinctDocEntries.Count == 0 || string.IsNullOrWhiteSpace(assignedSection))
        {
            return [];
        }

        var normalizedSection = assignedSection.Trim();
        var scopedDocEntries = new List<int>(distinctDocEntries.Count);
        var uncachedDocEntries = new List<int>();

        foreach (var docEntry in distinctDocEntries)
        {
            if (_memoryCache.TryGetValue(GetPodInvoiceSectionScopeCacheKey(normalizedSection, docEntry), out bool matchesAssignedSection))
            {
                if (matchesAssignedSection)
                {
                    scopedDocEntries.Add(docEntry);
                }

                continue;
            }

            uncachedDocEntries.Add(docEntry);
        }

        if (uncachedDocEntries.Count == 0)
        {
            return scopedDocEntries;
        }

        var localInvoiceWarehouseRows = await _context.Invoices
            .AsNoTracking()
            .Where(invoice => invoice.SAPDocEntry.HasValue && uncachedDocEntries.Contains(invoice.SAPDocEntry.Value))
            .SelectMany(invoice => invoice.DocumentLines
                .Where(line => line.WarehouseCode != null && line.WarehouseCode != string.Empty)
                .Select(line => new
                {
                    DocEntry = invoice.SAPDocEntry!.Value,
                    line.WarehouseCode
                }))
            .ToListAsync(cancellationToken);

        var (warehouseLocations, hasCompleteWarehouseLocations) =
            await TryGetWarehouseLocationLookupAsync(cancellationToken);

        var localScopeResults = localInvoiceWarehouseRows
            .GroupBy(row => row.DocEntry)
            .Select(group => new
            {
                DocEntry = group.Key,
                MatchesAssignedSection = PodLocationScope.WarehouseCodesMatchAssignedSection(
                    group.Select(row => row.WarehouseCode),
                    normalizedSection,
                    warehouseLocations)
            })
            .ToList();

        var locallyResolvedDocEntries = new HashSet<int>();

        foreach (var result in localScopeResults)
        {
            if (result.MatchesAssignedSection || hasCompleteWarehouseLocations)
            {
                locallyResolvedDocEntries.Add(result.DocEntry);
                _memoryCache.Set(
                    GetPodInvoiceSectionScopeCacheKey(normalizedSection, result.DocEntry),
                    result.MatchesAssignedSection,
                    TimeSpan.FromMinutes(15));
            }

            if (result.MatchesAssignedSection)
            {
                scopedDocEntries.Add(result.DocEntry);
            }
        }

        var sapFallbackDocEntries = uncachedDocEntries
            .Where(docEntry => !locallyResolvedDocEntries.Contains(docEntry))
            .ToList();

        if (sapFallbackDocEntries.Count == 0)
        {
            return scopedDocEntries;
        }

        _logger.LogInformation(
            "Falling back to SAP POD section scoping for {Count} invoices in section {AssignedSection}",
            sapFallbackDocEntries.Count,
            normalizedSection);

        List<Invoice> invoices;
        try
        {
            invoices = await _sapServiceLayerClient.GetInvoiceHeadersByDocEntriesAsync(sapFallbackDocEntries, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Could not load SAP invoice headers for POD section scoping; returning {Count} locally scoped invoices.",
                scopedDocEntries.Count);
            return scopedDocEntries;
        }

        if (invoices.Count == 0)
        {
            foreach (var docEntry in sapFallbackDocEntries)
            {
                _memoryCache.Set(GetPodInvoiceSectionScopeCacheKey(normalizedSection, docEntry), false, TimeSpan.FromMinutes(15));
            }

            return scopedDocEntries;
        }

        var invoicesByDocEntry = invoices
            .GroupBy(invoice => invoice.DocEntry)
            .ToDictionary(group => group.Key, group => group.First());

        foreach (var docEntry in sapFallbackDocEntries)
        {
            var matchesAssignedSection = invoicesByDocEntry.TryGetValue(docEntry, out var invoice) &&
                PodLocationScope.InvoiceMatchesAssignedSection(invoice, normalizedSection, warehouseLocations);

            if (matchesAssignedSection || hasCompleteWarehouseLocations)
            {
                _memoryCache.Set(GetPodInvoiceSectionScopeCacheKey(normalizedSection, docEntry), matchesAssignedSection, TimeSpan.FromMinutes(15));
            }

            if (matchesAssignedSection)
            {
                scopedDocEntries.Add(docEntry);
            }
        }

        return scopedDocEntries;
    }

    private async Task<(IReadOnlyDictionary<string, string?> Locations, bool IsComplete)> TryGetWarehouseLocationLookupAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var warehouses = await _sapServiceLayerClient.GetWarehousesAsync(cancellationToken);
            return (PodLocationScope.BuildWarehouseLocationLookup(warehouses), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Could not load SAP warehouse locations for POD section scoping; using local warehouse-code matching only.");
            return (new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase), false);
        }
    }

    private static string GetPodInvoiceSectionScopeCacheKey(string assignedSection, int docEntry)
    {
        return $"pod-scope:{assignedSection.ToUpperInvariant()}:{docEntry}";
    }

    private static readonly HybridCacheEntryOptions PodWarehouseCodesEntryOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(30),
        LocalCacheExpiration = TimeSpan.FromMinutes(30)
    };

    /// <remarks>
    /// POD users of one section opening the list together share one SAP warehouse read. A SAP
    /// failure throws out of the loader, so the section-name fallback is never cached and the next
    /// request tries SAP again.
    /// </remarks>
    internal async Task<string[]> GetPodWarehouseCodesForAssignedSectionAsync(
        string assignedSection,
        CancellationToken cancellationToken)
    {
        var canonicalSection = PodLocationScope.CanonicalizeSection(assignedSection);
        if (string.IsNullOrWhiteSpace(canonicalSection))
        {
            return [];
        }

        var cacheKey = $"pod-warehouse-codes:{canonicalSection.ToUpperInvariant()}";
        try
        {
            return await _hybridCache.GetOrCreateAsync(
                cacheKey,
                (_sapServiceLayerClient, canonicalSection),
                static async (state, token) =>
                {
                    var warehouses = await state._sapServiceLayerClient.GetWarehousesAsync(token);
                    return PodLocationScope.GetWarehouseCodesForAssignedSection(warehouses, state.canonicalSection)
                        .Select(code => code.ToUpperInvariant())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                },
                PodWarehouseCodesEntryOptions,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Could not load SAP warehouse codes for POD section {AssignedSection}; using section names as fallback warehouse codes.",
                canonicalSection);

            return PodLocationScope.GetSectionFilterValues(canonicalSection)
                .Select(code => code.ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public async Task EnsureInvoiceCachedAsync(int sapDocEntry, int sapDocNum, string cardCode, string? cardName, CancellationToken cancellationToken = default)
    {
        var existing = await _context.Invoices
            .FirstOrDefaultAsync(i => i.SAPDocEntry == sapDocEntry, cancellationToken);

        if (existing != null)
        {
            // Update if DocNum or customer info was missing
            if (existing.SAPDocNum == null || existing.SAPDocNum == 0)
                existing.SAPDocNum = sapDocNum;
            if (string.IsNullOrEmpty(existing.CardCode))
                existing.CardCode = cardCode;
            if (string.IsNullOrEmpty(existing.CardName))
                existing.CardName = cardName;
            existing.UpdatedAt = DateTime.UtcNow;
        }
        else
        {
            _context.Invoices.Add(new Models.Entities.InvoiceEntity
            {
                SAPDocEntry = sapDocEntry,
                SAPDocNum = sapDocNum,
                CardCode = cardCode,
                CardName = cardName,
                DocDate = DateTime.UtcNow,
                Status = "Synced",
                SyncedToSAP = true,
                SyncedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow
            });
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    #endregion

    #region Document History

    public async Task<DocumentHistoryListResponseDto> GetDocumentHistoryAsync(string? documentType = null, int? entityId = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default)
    {
        var query = _context.Set<DocumentHistoryEntity>()
            .Include(h => h.Template)
            .Include(h => h.GeneratedByUser)
            .AsQueryable();

        if (!string.IsNullOrEmpty(documentType))
        {
            query = query.Where(h => h.DocumentType == documentType);
        }

        if (entityId.HasValue)
        {
            query = query.Where(h => h.EntityId == entityId.Value);
        }

        var totalCount = await query.CountAsync(cancellationToken);
        var history = await query
            .OrderByDescending(h => h.GeneratedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new DocumentHistoryListResponseDto
        {
            History = history.Select(MapToDto).ToList(),
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    #endregion

    #region Digital Signatures

    public async Task<DocumentSignatureDto> CreateSignatureAsync(CreateSignatureRequest request, Guid? userId, string? ipAddress, string? deviceInfo, CancellationToken cancellationToken = default)
    {
        var signature = new DocumentSignatureEntity
        {
            DocumentType = request.DocumentType,
            DocumentId = request.DocumentId,
            SignerName = request.SignerName,
            SignerEmail = request.SignerEmail,
            SignerRole = request.SignerRole,
            SignatureData = request.SignatureData,
            IpAddress = ipAddress,
            DeviceInfo = deviceInfo,
            UserId = userId,
            SignedAt = DateTime.UtcNow
        };

        _context.Set<DocumentSignatureEntity>().Add(signature);
        await _context.SaveChangesAsync(cancellationToken);

        return MapToDto(signature);
    }

    public async Task<DocumentSignatureListResponseDto> GetSignaturesAsync(string documentType, int documentId, CancellationToken cancellationToken = default)
    {
        var signatures = await _context.Set<DocumentSignatureEntity>()
            .Where(s => s.DocumentType == documentType && s.DocumentId == documentId)
            .OrderBy(s => s.SignedAt)
            .ToListAsync(cancellationToken);

        return new DocumentSignatureListResponseDto
        {
            Signatures = signatures.Select(MapToDto).ToList(),
            TotalCount = signatures.Count
        };
    }

    public async Task<bool> VerifySignatureAsync(int signatureId, CancellationToken cancellationToken = default)
    {
        var signature = await _context.Set<DocumentSignatureEntity>()
            .FirstOrDefaultAsync(s => s.Id == signatureId, cancellationToken);

        if (signature == null)
        {
            return false;
        }

        signature.IsVerified = true;
        await _context.SaveChangesAsync(cancellationToken);

        return true;
    }

    #endregion

    #region Email Templates

    public async Task<EmailTemplateDto?> GetEmailTemplateByCodeAsync(string templateCode, CancellationToken cancellationToken = default)
    {
        var template = await _context.Set<EmailTemplateEntity>()
            .FirstOrDefaultAsync(t => t.TemplateCode == templateCode && t.IsActive, cancellationToken);

        return template == null ? null : MapToDto(template);
    }

    public async Task<EmailTemplateListResponseDto> GetAllEmailTemplatesAsync(bool? activeOnly = null, CancellationToken cancellationToken = default)
    {
        var query = _context.Set<EmailTemplateEntity>().AsQueryable();

        if (activeOnly == true)
        {
            query = query.Where(t => t.IsActive);
        }

        var templates = await query
            .OrderBy(t => t.Name)
            .ToListAsync(cancellationToken);

        return new EmailTemplateListResponseDto
        {
            Templates = templates.Select(MapToDto).ToList(),
            TotalCount = templates.Count
        };
    }

    public async Task<EmailTemplateDto> CreateEmailTemplateAsync(UpsertEmailTemplateRequest request, CancellationToken cancellationToken = default)
    {
        var template = new EmailTemplateEntity
        {
            Name = request.Name,
            TemplateCode = request.TemplateCode,
            Subject = request.Subject,
            BodyContent = request.BodyContent,
            CcEmails = request.CcEmails,
            BccEmails = request.BccEmails,
            IsActive = request.IsActive,
            CreatedAt = DateTime.UtcNow
        };

        _context.Set<EmailTemplateEntity>().Add(template);
        await _context.SaveChangesAsync(cancellationToken);

        return MapToDto(template);
    }

    public async Task<EmailTemplateDto> UpdateEmailTemplateAsync(int id, UpsertEmailTemplateRequest request, CancellationToken cancellationToken = default)
    {
        var template = await _context.Set<EmailTemplateEntity>()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

        if (template == null)
        {
            throw new Exception($"Email template with ID {id} not found");
        }

        template.Name = request.Name;
        template.TemplateCode = request.TemplateCode;
        template.Subject = request.Subject;
        template.BodyContent = request.BodyContent;
        template.CcEmails = request.CcEmails;
        template.BccEmails = request.BccEmails;
        template.IsActive = request.IsActive;
        template.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);

        return MapToDto(template);
    }

    #endregion

    #region Private Helper Methods

    private async Task UnsetDefaultTemplatesAsync(string documentType, int? excludeId = null, CancellationToken cancellationToken = default)
    {
        var templates = await _context.Set<DocumentTemplateEntity>()
            .Where(t => t.DocumentType == documentType && t.IsDefault)
            .ToListAsync(cancellationToken);

        foreach (var template in templates)
        {
            if (excludeId == null || template.Id != excludeId)
            {
                template.IsDefault = false;
            }
        }
    }

    private string RenderTemplate(DocumentTemplateDto template, Dictionary<string, string> data)
    {
        var html = new StringBuilder();

        // Add CSS
        if (!string.IsNullOrEmpty(template.CssStyles))
        {
            html.Append($"<style>{template.CssStyles}</style>");
        }

        // Add header
        if (!string.IsNullOrEmpty(template.HeaderContent))
        {
            html.Append(ReplacePlaceholders(template.HeaderContent, data));
        }

        // Add main content
        html.Append(ReplacePlaceholders(template.HtmlContent, data));

        // Add footer
        if (!string.IsNullOrEmpty(template.FooterContent))
        {
            html.Append(ReplacePlaceholders(template.FooterContent, data));
        }

        return html.ToString();
    }

    private string RenderEmailTemplate(string template, Dictionary<string, string> data)
    {
        return ReplacePlaceholders(template, data);
    }

    private string ReplacePlaceholders(string content, Dictionary<string, string> data)
    {
        foreach (var kvp in data)
        {
            content = content.Replace($"{{{{{kvp.Key}}}}}", kvp.Value);
        }
        return content;
    }

    private async Task<Dictionary<string, string>> GetDocumentDataAsync(string documentType, int entityId, CancellationToken cancellationToken)
    {
        var data = new Dictionary<string, string>
        {
            { "Date", DateTime.Now.ToString("yyyy-MM-dd") },
            { "Time", DateTime.Now.ToString("HH:mm:ss") },
            { "Year", DateTime.Now.Year.ToString() }
        };

        // Fetch data based on document type
        switch (documentType)
        {
            case "Invoice":
                var invoice = await _context.Invoices
                    .Include(i => i.DocumentLines)
                    .FirstOrDefaultAsync(i => i.Id == entityId, cancellationToken);
                if (invoice != null)
                {
                    data["InvoiceNumber"] = invoice.SAPDocNum?.ToString() ?? invoice.Id.ToString();
                    data["CustomerCode"] = invoice.CardCode;
                    data["CustomerName"] = invoice.CardName ?? "";
                    data["DocDate"] = invoice.DocDate.ToString("yyyy-MM-dd");
                    data["DueDate"] = invoice.DocDueDate?.ToString("yyyy-MM-dd") ?? "";
                    data["Total"] = invoice.DocTotal.ToString("N2");
                    data["Currency"] = invoice.DocCurrency ?? "USD";
                    data["VatSum"] = invoice.VatSum.ToString("N2");
                }
                break;
                // Add other document types as needed
        }

        return data;
    }

    private Task<byte[]> ConvertHtmlToPdfAsync(string html)
    {
        // This is a placeholder. In production, use a PDF library like:
        // - DinkToPdf
        // - iTextSharp
        // - PuppeteerSharp
        // For now, return empty bytes
        _logger.LogWarning("PDF conversion not implemented. Using placeholder.");
        return Task.FromResult(Encoding.UTF8.GetBytes(html));
    }

    private async Task SaveDocumentHistoryAsync(
        string documentType,
        int entityId,
        int? templateId,
        string? filePath,
        string action,
        Guid userId,
        CancellationToken cancellationToken,
        string? recipientEmail = null,
        string? emailSubject = null,
        bool? emailSent = null,
        string? emailError = null)
    {
        var history = new DocumentHistoryEntity
        {
            DocumentType = documentType,
            EntityId = entityId,
            TemplateId = templateId,
            FilePath = filePath,
            Action = action,
            RecipientEmail = recipientEmail,
            EmailSubject = emailSubject,
            EmailSent = emailSent,
            EmailError = emailError,
            GeneratedByUserId = userId,
            GeneratedAt = DateTime.UtcNow
        };

        _context.Set<DocumentHistoryEntity>().Add(history);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private List<PlaceholderDto> GetPlaceholdersByDocumentType(string documentType)
    {
        var common = new List<PlaceholderDto>
        {
            new() { Key = "Date", Description = "Current date", Example = "2026-01-12", Category = "System" },
            new() { Key = "Time", Description = "Current time", Example = "14:30:00", Category = "System" },
            new() { Key = "Year", Description = "Current year", Example = "2026", Category = "System" }
        };

        var specific = documentType switch
        {
            "Invoice" => new List<PlaceholderDto>
            {
                new() { Key = "InvoiceNumber", Description = "Invoice number", Example = "INV-001", Category = "Invoice" },
                new() { Key = "CustomerCode", Description = "Customer code", Example = "C001", Category = "Customer" },
                new() { Key = "CustomerName", Description = "Customer name", Example = "John Doe", Category = "Customer" },
                new() { Key = "DocDate", Description = "Document date", Example = "2026-01-12", Category = "Invoice" },
                new() { Key = "DueDate", Description = "Due date", Example = "2026-02-12", Category = "Invoice" },
                new() { Key = "Total", Description = "Total amount", Example = "1,500.00", Category = "Invoice" },
                new() { Key = "Currency", Description = "Currency code", Example = "USD", Category = "Invoice" },
                new() { Key = "VatSum", Description = "VAT amount", Example = "195.00", Category = "Invoice" }
            },
            _ => new List<PlaceholderDto>()
        };

        return common.Concat(specific).ToList();
    }

    private DocumentTemplateDto MapToDto(DocumentTemplateEntity entity)
    {
        return new DocumentTemplateDto
        {
            Id = entity.Id,
            Name = entity.Name,
            DocumentType = entity.DocumentType,
            HtmlContent = entity.HtmlContent,
            CssStyles = entity.CssStyles,
            HeaderContent = entity.HeaderContent,
            FooterContent = entity.FooterContent,
            PaperSize = entity.PaperSize,
            Orientation = entity.Orientation,
            IsDefault = entity.IsDefault,
            IsActive = entity.IsActive,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt,
            CreatedByUserName = entity.CreatedByUser?.Username
        };
    }

    private DocumentAttachmentDto MapToDto(DocumentAttachmentEntity entity)
    {
        return new DocumentAttachmentDto
        {
            Id = entity.Id,
            EntityType = entity.EntityType,
            EntityId = entity.EntityId,
            ExternalReference = entity.ExternalReference,
            FileName = entity.FileName,
            MimeType = entity.MimeType,
            FileSizeBytes = entity.FileSizeBytes,
            FileSizeFormatted = FormatFileSize(entity.FileSizeBytes),
            Description = entity.Description,
            IncludeInEmail = entity.IncludeInEmail,
            FleetNumber = entity.FleetNumber,
            UploadedAt = entity.UploadedAt,
            UploadedByUserName = entity.UploadedByUser?.Username,
            DownloadUrl = $"/api/document/attachments/{entity.Id}/download"
        };
    }

    private IQueryable<DocumentAttachmentEntity> FindAttachmentByExternalReferenceQuery(string entityType, int entityId, string externalReference)
    {
        return _context.Set<DocumentAttachmentEntity>()
            .Where(a => a.EntityType == entityType
                && a.EntityId == entityId
                && a.ExternalReference == externalReference);
    }

    private async Task<AttachmentUploadOutcome> InsertAttachmentIdempotentlyAsync(
        DocumentAttachmentEntity attachment,
        string newlyStoredFilePath,
        CancellationToken cancellationToken)
    {
        var insertedCount = await _context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "DocumentAttachments"
                ("Description", "EntityId", "EntityType", "ExternalReference", "FileName",
                 "FileSizeBytes", "ContentSha256", "IncludeInEmail", "MimeType", "StoredFileName",
                 "UploadedAt", "UploadedByUserId", "FleetNumber")
            VALUES
                ({attachment.Description}, {attachment.EntityId}, {attachment.EntityType}, {attachment.ExternalReference},
                 {attachment.FileName}, {attachment.FileSizeBytes}, {attachment.ContentSha256}, {attachment.IncludeInEmail},
                 {attachment.MimeType}, {attachment.StoredFileName}, {attachment.UploadedAt}, {attachment.UploadedByUserId},
                 {attachment.FleetNumber})
            ON CONFLICT ("EntityType", "EntityId", "ExternalReference") DO NOTHING
            """, cancellationToken);

        if (insertedCount == 0)
        {
            TryDeleteStoredFile(newlyStoredFilePath);
        }

        var persistedAttachment = await FindAttachmentByExternalReferenceQuery(
                attachment.EntityType,
                attachment.EntityId,
                attachment.ExternalReference!)
            .AsNoTracking()
            .Include(a => a.UploadedByUser)
            .FirstOrDefaultAsync(cancellationToken);

        if (persistedAttachment is null)
        {
            throw new InvalidOperationException(
                $"Attachment persistence completed but no record was found for {attachment.EntityType} " +
                $"{attachment.EntityId} and external reference '{attachment.ExternalReference}'.");
        }

        if (insertedCount == 0)
        {
            _logger.LogInformation(
                "Reused attachment {AttachmentId} after a concurrent duplicate upload for external reference {ExternalReference} on {EntityType} {EntityId}",
                persistedAttachment.Id,
                attachment.ExternalReference,
                attachment.EntityType,
                attachment.EntityId);
        }

        return new AttachmentUploadOutcome(MapToDto(persistedAttachment), WasReused: insertedCount == 0);
    }

    private static string? NormalizeExternalReference(string? externalReference)
    {
        return string.IsNullOrWhiteSpace(externalReference)
            ? null
            : externalReference.Trim();
    }

    private static void TryDeleteStoredFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private DocumentHistoryDto MapToDto(DocumentHistoryEntity entity)
    {
        return new DocumentHistoryDto
        {
            Id = entity.Id,
            DocumentType = entity.DocumentType,
            EntityId = entity.EntityId,
            DocumentNumber = entity.DocumentNumber,
            TemplateName = entity.Template?.Name,
            Action = entity.Action,
            RecipientEmail = entity.RecipientEmail,
            EmailSubject = entity.EmailSubject,
            EmailSent = entity.EmailSent,
            EmailError = entity.EmailError,
            GeneratedAt = entity.GeneratedAt,
            GeneratedByUserName = entity.GeneratedByUser?.Username,
            DownloadUrl = !string.IsNullOrEmpty(entity.FilePath) ? $"/api/document/history/{entity.Id}/download" : null
        };
    }

    private DocumentSignatureDto MapToDto(DocumentSignatureEntity entity)
    {
        return new DocumentSignatureDto
        {
            Id = entity.Id,
            DocumentType = entity.DocumentType,
            DocumentId = entity.DocumentId,
            SignerName = entity.SignerName,
            SignerEmail = entity.SignerEmail,
            SignerRole = entity.SignerRole,
            SignatureData = entity.SignatureData,
            SignedAt = entity.SignedAt,
            IsVerified = entity.IsVerified,
            IpAddress = entity.IpAddress
        };
    }

    private EmailTemplateDto MapToDto(EmailTemplateEntity entity)
    {
        return new EmailTemplateDto
        {
            Id = entity.Id,
            Name = entity.Name,
            TemplateCode = entity.TemplateCode,
            Subject = entity.Subject,
            BodyContent = entity.BodyContent,
            CcEmails = entity.CcEmails,
            BccEmails = entity.BccEmails,
            IsActive = entity.IsActive,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt
        };
    }

    private string FormatFileSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB" };
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len = len / 1024;
        }
        return $"{len:0.##} {sizes[order]}";
    }

    private sealed class PodAttachmentStatusCandidate
    {
        public int DocEntry { get; init; }
        public string FileName { get; init; } = string.Empty;
        public string? Description { get; init; }
        public DateTime UploadedAt { get; init; }
        public string? UploadedBy { get; init; }
        public string? UploadedByRole { get; init; }
        public string? UploadedFromLocation { get; init; }
        public string? FleetNumber { get; init; }
    }

    public async Task<Dictionary<int, PodStatusInfo>> GetPodStatusByDocEntriesAsync(List<int> docEntries, CancellationToken cancellationToken = default)
    {
        var distinctDocEntries = docEntries
            .Where(docEntry => docEntry > 0)
            .Distinct()
            .ToArray();

        if (distinctDocEntries.Length == 0)
            return new Dictionary<int, PodStatusInfo>();

        var attachmentCandidates = new List<PodAttachmentStatusCandidate>();
        foreach (var chunk in distinctDocEntries.Chunk(500))
        {
            // Restrict the database query using the indexed EntityType/EntityId columns first.
            // Applying multiple leading-wildcard ILIKE predicates in SQL caused PostgreSQL to
            // spend minutes scanning attachments for larger month-to-date reports. The small
            // candidate set is filtered for POD naming conventions in memory instead.
            var chunkDocEntries = chunk.ToArray();
            var candidates = await _context.Set<DocumentAttachmentEntity>()
                .AsNoTracking()
                .Where(attachment =>
                    attachment.EntityType == "Invoice" &&
                    chunkDocEntries.Contains(attachment.EntityId))
                .Select(attachment => new PodAttachmentStatusCandidate
                {
                    DocEntry = attachment.EntityId,
                    FileName = attachment.FileName,
                    Description = attachment.Description,
                    UploadedAt = attachment.UploadedAt,
                    UploadedBy = attachment.UploadedByUser != null ? attachment.UploadedByUser.Username : null,
                    UploadedByRole = attachment.UploadedByUser != null ? attachment.UploadedByUser.Role : null,
                    UploadedFromLocation = attachment.UploadedByUser != null ? attachment.UploadedByUser.AssignedSection : null,
                    FleetNumber = attachment.FleetNumber
                })
                .ToListAsync(cancellationToken);

            attachmentCandidates.AddRange(candidates);
        }

        var podAttachments = attachmentCandidates
            .Where(attachment =>
                IsPodAttachmentText(attachment.FileName) ||
                IsPodAttachmentText(attachment.Description))
            .ToList();

        var podData = podAttachments
            .GroupBy(a => a.DocEntry)
            .Select(group =>
            {
                var latestAttachment = group
                    .OrderByDescending(a => a.UploadedAt)
                    .First();

                var uploadedByUsers = group
                    .GroupBy(
                        a => string.IsNullOrWhiteSpace(a.UploadedBy) ? "Unknown uploader" : a.UploadedBy!.Trim(),
                        StringComparer.OrdinalIgnoreCase)
                    .Select(uploaderGroup =>
                    {
                        var latestUpload = uploaderGroup
                            .OrderByDescending(a => a.UploadedAt)
                            .First();

                        return new PodUploadUserSummaryInfo
                        {
                            Username = uploaderGroup.Key,
                            Role = string.IsNullOrWhiteSpace(latestUpload.UploadedByRole)
                                ? null
                                : latestUpload.UploadedByRole.Trim(),
                            AssignedSection = string.IsNullOrWhiteSpace(latestUpload.UploadedFromLocation)
                                ? null
                                : latestUpload.UploadedFromLocation.Trim(),
                            FileCount = uploaderGroup.Count(),
                            LatestUploadedAt = latestUpload.UploadedAt
                        };
                    })
                    .OrderByDescending(uploader => uploader.LatestUploadedAt)
                    .ThenBy(uploader => uploader.Username)
                    .ToList();

                return new
                {
                    DocEntry = group.Key,
                    LatestUploadedAt = latestAttachment.UploadedAt,
                    UploadedBy = string.IsNullOrWhiteSpace(latestAttachment.UploadedBy)
                        ? null
                        : latestAttachment.UploadedBy.Trim(),
                    Count = group.Count(),
                    UploadedByUsers = uploadedByUsers,
                    FleetNumbers = group
                        .OrderByDescending(a => a.UploadedAt)
                        .Select(a => a.FleetNumber)
                        .OfType<string>()
                        .ToList()
                };
            })
            .ToList();

        return podData.ToDictionary(
            p => p.DocEntry,
            p => new PodStatusInfo
            {
                UploadedAt = p.LatestUploadedAt,
                UploadedBy = p.UploadedBy,
                Count = p.Count,
                UploadedByUsers = p.UploadedByUsers,
                FleetNumbers = p.FleetNumbers
            });
    }

    private static bool IsPodAttachmentText(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (value.Contains("pod", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("proof of delivery", StringComparison.OrdinalIgnoreCase));

    #endregion
}
