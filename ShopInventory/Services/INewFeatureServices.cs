using ShopInventory.DTOs;
using ShopInventory.Models.Entities;

namespace ShopInventory.Services;

/// <summary>
/// Outcome of rewriting posted sales orders' local financial mirror from their SAP documents.
/// </summary>
/// <param name="OrdersRepaired">Orders whose header or lines changed.</param>
/// <param name="LinesRepaired">Lines that gained a tax rate they were missing.</param>
/// <param name="OrdersUnresolved">Orders whose SAP document could not be read; these are retryable.</param>
public sealed record SalesOrderTaxRepairSummary(
    int OrdersRepaired,
    int LinesRepaired,
    int OrdersUnresolved);

/// <summary>An approved sales order waiting for its post to SAP.</summary>
/// <param name="OrderId">The local order.</param>
/// <param name="OrderNumber">Its order number, which names its posting lock.</param>
/// <param name="RequestedAt">When it was approved; the post is made for this approval only.</param>
/// <param name="RequestedByUserId">Who approved it.</param>
public sealed record SalesOrderPostRequest(
    int OrderId,
    string OrderNumber,
    DateTime RequestedAt,
    Guid? RequestedByUserId);

public enum SalesOrderApprovalPostOutcome
{
    /// <summary>SAP has the order, from this post or an earlier one.</summary>
    Posted,

    /// <summary>The post failed; the order is back at its status with the reason recorded.</summary>
    Refused,

    /// <summary>Nothing to do: the request was already served, or the order is gone.</summary>
    Superseded
}

/// <summary>What became of one queued approval.</summary>
/// <param name="Outcome">Posted, refused, or already served.</param>
/// <param name="ApproverUserId">Who approved it, to hear about a refusal.</param>
/// <param name="Order">The order as it now stands; null when superseded.</param>
/// <param name="Failure">Why SAP did not get the order, when refused.</param>
public sealed record SalesOrderApprovalPostResult(
    SalesOrderApprovalPostOutcome Outcome,
    Guid? ApproverUserId,
    SalesOrderDto? Order,
    Exception? Failure)
{
    public static SalesOrderApprovalPostResult Superseded { get; } =
        new(SalesOrderApprovalPostOutcome.Superseded, null, null, null);
}

/// <summary>
/// Service interface for Sales Order operations
/// </summary>
public interface ISalesOrderService
{
    Task<SalesOrderDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<SalesOrderDto?> GetByOrderNumberAsync(string orderNumber, CancellationToken cancellationToken = default);
    Task<SalesOrderDto> CreateAsync(CreateSalesOrderRequest request, Guid userId, CancellationToken cancellationToken = default);
    Task ProcessMobileOrderPostSaveAsync(int id, CancellationToken cancellationToken = default);
    Task<SalesOrderDto> UpdateAsync(int id, CreateSalesOrderRequest request, CancellationToken cancellationToken = default);
    Task<SalesOrderDto> UpdateStatusAsync(int id, SalesOrderStatus status, Guid userId, string? comments = null, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default);
    Task<SalesOrderDto> ApproveAsync(int id, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the approval and queues the order's post to SAP, returning without waiting for SAP.
    /// </summary>
    Task<SalesOrderDto> RequestApprovalAsync(int id, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Approved orders waiting for their post to SAP, oldest first.</summary>
    Task<IReadOnlyList<SalesOrderPostRequest>> GetRequestedSapPostsAsync(int maxOrders, CancellationToken cancellationToken = default);

    /// <summary>Posts one queued approval to SAP and clears it, whatever SAP answers.</summary>
    Task<SalesOrderApprovalPostResult> PostRequestedApprovalAsync(int id, DateTime requestedAt, CancellationToken cancellationToken = default);
    Task<InvoiceDto?> ConvertToInvoiceAsync(int id, Guid userId, CancellationToken cancellationToken = default);
    Task<SalesOrderDto?> GetByIdFromLocalAsync(int id, CancellationToken cancellationToken = default);
    Task<SalesOrderDto> MarkAsFulfilledAsync(int id, int? invoiceId, CancellationToken cancellationToken = default);
    Task<string> GenerateOrderNumberAsync(CancellationToken cancellationToken = default);
    Task<SalesOrderDto> PostToSAPAsync(int id, Guid userId, CancellationToken cancellationToken = default);
    Task<int> ReconcileUnlinkedSapSalesOrdersAsync(TimeSpan lookback, int maxOrders, CancellationToken cancellationToken = default);
    Task<SalesOrderTaxRepairSummary> RepairSyncedSalesOrderTaxFromSapAsync(IReadOnlyCollection<int> orderIds, bool dryRun, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-reads posted foreign-currency orders whose totals were saved in USD and rewrites them in the
    /// order's own currency. Returns how many orders were corrected.
    /// </summary>
    Task<int> HealForeignCurrencySalesOrderTotalsAsync(TimeSpan lookback, int maxOrders, CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for Purchase Order operations
/// </summary>
public interface IPurchaseOrderService
{
    Task<PurchaseOrderDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<PurchaseOrderDto?> GetByOrderNumberAsync(string orderNumber, CancellationToken cancellationToken = default);
    Task<PurchaseOrderListResponseDto> GetAllAsync(int page, int pageSize, PurchaseOrderStatus? status = null,
        string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool includeSummary = false,
        CancellationToken cancellationToken = default);
    Task<PurchaseOrderDto> CreateAsync(CreatePurchaseOrderRequest request, Guid? userId, CancellationToken cancellationToken = default);
    Task<PurchaseOrderDto> UpdateAsync(int id, CreatePurchaseOrderRequest request, CancellationToken cancellationToken = default);
    Task<PurchaseOrderDto> UpdateStatusAsync(int id, PurchaseOrderStatus status, Guid? userId, string? comments = null, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default);
    Task<PurchaseOrderDto> ApproveAsync(int id, Guid? userId, CancellationToken cancellationToken = default);
    Task<PurchaseOrderDto> ReceiveItemsAsync(int id, ReceivePurchaseOrderRequest request, Guid? userId, CancellationToken cancellationToken = default);
    Task<string> GenerateOrderNumberAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for Credit Note operations
/// </summary>
public interface ICreditNoteService
{
    Task<CreditNoteDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<CreditNoteDto?> GetByCreditNoteNumberAsync(string creditNoteNumber, CancellationToken cancellationToken = default);
    Task<List<CreditNoteDto>> GetByInvoiceIdAsync(int invoiceId, CancellationToken cancellationToken = default);
    /// <summary>
    /// The credit-note list. <paramref name="includeLines"/> asks for the document lines as well;
    /// the local projection stores no line quantities, so asking for them reads SAP.
    /// <paramref name="vanSalesOnly"/> true keeps only credit notes against van invoices, false
    /// excludes them, and null applies no van filter — see <c>VanSaleCreditNotes</c>.
    /// </summary>
    Task<CreditNoteListResponseDto> GetAllAsync(int page, int pageSize, CreditNoteStatus? status = null,
        string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool includeLines = false,
        bool? vanSalesOnly = null, CancellationToken cancellationToken = default);
    Task<CreditNoteDto> CreateAsync(CreateCreditNoteRequest request, Guid userId, CancellationToken cancellationToken = default);
    /// <summary>
    /// Raises a credit note against an invoice SAP holds.
    /// </summary>
    /// <remarks>
    /// <c>clientRequestId</c> is the caller's idempotency key, carried through to SAP as the credit
    /// note's <c>NumAtCard</c> reference so a post whose reply is lost can be found rather than
    /// posted again.
    /// </remarks>
    Task<CreditNoteDto> CreateFromInvoiceAsync(int invoiceId, List<CreateCreditNoteLineRequest> lines, string reason,
        Guid userId, string? clientRequestId = null, CancellationToken cancellationToken = default);
    Task<CreditNoteDto> UpdateStatusAsync(int id, CreditNoteStatus status, Guid userId, CancellationToken cancellationToken = default);
    Task<CreditNoteDto> ApproveAsync(int id, Guid userId, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default);
    Task<string> GenerateCreditNoteNumberAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for Exchange Rate operations
/// </summary>
public interface IExchangeRateService
{
    Task<ExchangeRateDto?> GetCurrentRateAsync(string fromCurrency, string toCurrency, CancellationToken cancellationToken = default);
    Task<List<ExchangeRateDto>> GetAllActiveRatesAsync(CancellationToken cancellationToken = default);
    Task<ExchangeRateHistoryDto> GetRateHistoryAsync(string fromCurrency, string toCurrency, int days = 30, CancellationToken cancellationToken = default);
    Task<ExchangeRateDto> UpsertRateAsync(UpsertExchangeRateRequest request, Guid userId, CancellationToken cancellationToken = default);
    Task<decimal> ConvertAsync(decimal amount, string fromCurrency, string toCurrency, CancellationToken cancellationToken = default);
    Task FetchExternalRatesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for System Configuration operations
/// </summary>
public interface ISystemConfigService
{
    Task<List<SystemConfigDto>> GetAllAsync(string? category = null, CancellationToken cancellationToken = default);
    Task<SystemConfigDto?> GetByKeyAsync(string key, CancellationToken cancellationToken = default);
    Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default);
    Task<T?> GetValueAsync<T>(string key, CancellationToken cancellationToken = default);
    Task<SystemConfigDto> UpsertAsync(string key, string? value, string? category = null, string? description = null,
        bool isSensitive = false, Guid? userId = null, CancellationToken cancellationToken = default);
    Task<SAPConnectionSettingsDto> GetSAPSettingsAsync(CancellationToken cancellationToken = default);
    Task<bool> UpdateSAPSettingsAsync(UpdateSAPSettingsRequest request, Guid userId, CancellationToken cancellationToken = default);
    Task<bool> TestSAPConnectionAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for Backup operations
/// </summary>
public interface IBackupService
{
    Task<BackupListResponseDto> GetAllBackupsAsync(CancellationToken cancellationToken = default);
    Task<BackupDto?> GetBackupByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<BackupDto> CreateBackupAsync(CreateBackupRequest request, Guid userId, CancellationToken cancellationToken = default);
    Task<bool> RestoreBackupAsync(int backupId, Guid userId, CancellationToken cancellationToken = default);
    Task<bool> DeleteBackupAsync(int id, CancellationToken cancellationToken = default);
    Task<Stream?> DownloadBackupAsync(int id, CancellationToken cancellationToken = default);
    Task ResetDatabaseAsync(Guid userId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for API Rate Limiting
/// </summary>
public interface IRateLimitService
{
    Task<RateLimitDashboardDto> GetDashboardAsync(CancellationToken cancellationToken = default);
    Task<ApiRateLimitDto?> GetClientLimitAsync(string clientId, CancellationToken cancellationToken = default);
    Task<bool> CheckRateLimitAsync(string clientId, string clientType, string? endpoint = null, CancellationToken cancellationToken = default);
    Task IncrementRequestCountAsync(string clientId, string clientType, string? endpoint = null, CancellationToken cancellationToken = default);
    Task UpdateSettingsAsync(UpdateRateLimitSettingsRequest settings, CancellationToken cancellationToken = default);
    Task CleanupOldRecordsAsync(CancellationToken cancellationToken = default);

    // Additional methods used by controller
    Task<RateLimitListResponseDto> GetAllAsync(int page, int pageSize, bool? blockedOnly = null, CancellationToken cancellationToken = default);
    Task<ApiRateLimitDto?> GetByClientIdAsync(string clientId, CancellationToken cancellationToken = default);
    Task<RateLimitStatusDto> GetRateLimitStatusAsync(string clientId, CancellationToken cancellationToken = default);
    Task<bool> IsRequestAllowedAsync(string clientId, CancellationToken cancellationToken = default);
    Task BlockClientAsync(string clientId, int durationMinutes, string? reason = null, CancellationToken cancellationToken = default);
    Task<bool> ResetClientAsync(string clientId, CancellationToken cancellationToken = default);
    Task<List<ApiRateLimitDto>> GetBlockedClientsAsync(CancellationToken cancellationToken = default);
    Task<RateLimitStatsDto> GetStatsAsync(CancellationToken cancellationToken = default);
    RateLimitConfigDto GetConfiguration();
    Task UpdateConfigurationAsync(RateLimitConfigDto config, CancellationToken cancellationToken = default);
    Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for Role and Permission management
/// </summary>
public interface IRolePermissionService
{
    // Role operations
    Task<List<RoleDto>> GetAllRolesAsync(CancellationToken cancellationToken = default);
    Task<RoleDto?> GetRoleByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<RoleDto?> GetRoleByNameAsync(string name, CancellationToken cancellationToken = default);
    Task<RoleDto> CreateRoleAsync(UpsertRoleRequest request, CancellationToken cancellationToken = default);
    Task<RoleDto> UpdateRoleAsync(int id, UpsertRoleRequest request, CancellationToken cancellationToken = default);
    Task<bool> DeleteRoleAsync(int id, CancellationToken cancellationToken = default);

    // Permission operations
    Task<List<PermissionGroupDto>> GetAllPermissionsGroupedAsync(CancellationToken cancellationToken = default);
    Task<List<UserPermissionDto>> GetUserPermissionsAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<bool> AssignPermissionsToUserAsync(AssignUserPermissionsRequest request, Guid assignedByUserId, CancellationToken cancellationToken = default);
    Task<bool> RemoveUserPermissionAsync(Guid userId, string permission, CancellationToken cancellationToken = default);
    Task<bool> UserHasPermissionAsync(Guid userId, string permission, CancellationToken cancellationToken = default);
    Task<List<string>> GetEffectivePermissionsAsync(Guid userId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for Invoice Email operations
/// </summary>
public interface IInvoiceEmailService
{
    Task<SendEmailResponseDto> SendInvoiceEmailAsync(SendInvoiceEmailRequest request, CancellationToken cancellationToken = default);
    Task<byte[]> GenerateInvoicePdfAsync(int invoiceId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for Import/Export operations
/// </summary>
public interface IImportExportService
{
    // Export
    Task<ExportResponseDto> ExportAsync(ExportRequest request, CancellationToken cancellationToken = default);
    Task<List<string>> GetExportableEntitiesAsync(CancellationToken cancellationToken = default);

    // Import
    Task<ImportResultDto> ImportAsync(string entityType, Stream fileStream, string fileName, CancellationToken cancellationToken = default);
    Task<ImportTemplateDto> GetImportTemplateAsync(string entityType, CancellationToken cancellationToken = default);
    Task<byte[]> DownloadImportTemplateAsync(string entityType, CancellationToken cancellationToken = default);
    Task<List<string>> GetImportableEntitiesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Service interface for Quotation operations
/// </summary>
public interface IQuotationService
{
    Task<QuotationDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<QuotationDto?> GetByQuotationNumberAsync(string quotationNumber, CancellationToken cancellationToken = default);
    Task<QuotationListResponseDto> GetAllAsync(int page, int pageSize, QuotationStatus? status = null,
        string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);
    Task<QuotationDto> CreateAsync(CreateQuotationRequest request, Guid userId, CancellationToken cancellationToken = default);
    Task<QuotationDto> UpdateAsync(int id, CreateQuotationRequest request, CancellationToken cancellationToken = default);
    Task<QuotationDto> UpdateStatusAsync(int id, QuotationStatus status, Guid userId, string? comments = null, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default);
    Task<QuotationDto> ApproveAsync(int id, Guid userId, CancellationToken cancellationToken = default);
    Task<SalesOrderDto?> ConvertToSalesOrderAsync(int id, Guid userId, CancellationToken cancellationToken = default);
    Task<SalesOrderDto?> ConvertSapQuotationToSalesOrderAsync(int sapDocEntry, Guid userId, CancellationToken cancellationToken = default);
    Task<string> GenerateQuotationNumberAsync(CancellationToken cancellationToken = default);
}
