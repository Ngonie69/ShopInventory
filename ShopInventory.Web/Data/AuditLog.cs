namespace ShopInventory.Web.Data;

/// <summary>
/// Represents an audit log entry for tracking user-initiated events
/// </summary>
public class AuditLog
{
    public int Id { get; set; }

    /// <summary>
    /// The username of the user who initiated the action
    /// </summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// The role of the user at the time of the action
    /// </summary>
    public string UserRole { get; set; } = string.Empty;

    /// <summary>
    /// The type of action performed (e.g., "Login", "CreateInvoice", "ViewPayments")
    /// </summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>
    /// The entity type involved (e.g., "Invoice", "Payment", "Product")
    /// </summary>
    public string? EntityType { get; set; }

    /// <summary>
    /// The ID of the entity involved, if applicable
    /// </summary>
    public string? EntityId { get; set; }

    /// <summary>
    /// Additional details about the action
    /// </summary>
    public string? Details { get; set; }

    /// <summary>
    /// The IP address of the client
    /// </summary>
    public string? IpAddress { get; set; }

    /// <summary>
    /// The user agent string of the client browser
    /// </summary>
    public string? UserAgent { get; set; }

    /// <summary>
    /// The page or endpoint where the action occurred
    /// </summary>
    public string? PageUrl { get; set; }

    /// <summary>
    /// Whether the action was successful
    /// </summary>
    public bool IsSuccess { get; set; } = true;

    /// <summary>
    /// Error message if the action failed
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// App version of the mobile client, if applicable
    /// </summary>
    public string? AppVersion { get; set; }

    /// <summary>
    /// Device model of the mobile client, if applicable
    /// </summary>
    public string? DeviceModel { get; set; }

    /// <summary>
    /// The timestamp when the action occurred
    /// </summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Common audit action types
/// </summary>
public static class AuditActions
{
    // Authentication
    public const string Login = "Login";
    public const string Logout = "Logout";
    public const string LoginFailed = "LoginFailed";
    public const string RefreshToken = "RefreshToken";

    // Invoice actions
    public const string ViewInvoices = "ViewInvoices";
    public const string ViewInvoice = "ViewInvoice";
    public const string CreateInvoice = "CreateInvoice";
    public const string FiscalizeInvoice = "FiscalizeInvoice";
    public const string UpdateInvoice = "UpdateInvoice";
    public const string DeleteInvoice = "DeleteInvoice";

    /// <summary>An admin withdrew a posted invoice. Matches the API constant of the same name.</summary>
    public const string CancelInvoice = "CancelInvoice";

    // Payment actions
    public const string ViewPayments = "ViewPayments";
    public const string ViewPayment = "ViewPayment";
    public const string CreatePayment = "CreatePayment";

    // Product actions
    public const string ViewProducts = "ViewProducts";
    public const string ViewProduct = "ViewProduct";
    public const string SyncProducts = "SyncProducts";

    // Price actions
    public const string ViewPrices = "ViewPrices";
    public const string SyncPrices = "SyncPrices";

    // Inventory transfer actions
    public const string ViewTransfers = "ViewTransfers";
    public const string ViewTransfer = "ViewTransfer";
    public const string CreateTransfer = "CreateTransfer";

    // Credit Note actions
    public const string ViewCreditNotes = "ViewCreditNotes";
    public const string CreateCreditNote = "CreateCreditNote";
    public const string ApproveCreditNote = "ApproveCreditNote";
    public const string DeleteCreditNote = "DeleteCreditNote";
    public const string BulkCancelCreditNotes = "BulkCancelCreditNotes";
    public const string DuplicateCancelledCreditNotes = "DuplicateCancelledCreditNotes";
    public const string FiscalizeCrossDeviceCreditNote = "FiscalizeCrossDeviceCreditNote";

    // Quotation actions
    public const string ViewQuotations = "ViewQuotations";
    public const string CreateQuotation = "CreateQuotation";
    public const string UpdateQuotation = "UpdateQuotation";
    public const string ApproveQuotation = "ApproveQuotation";
    public const string ApplyQuotationVat = "ApplyQuotationVat";
    public const string ConvertQuotationToOrder = "ConvertQuotationToOrder";
    public const string DeleteQuotation = "DeleteQuotation";

    // Sales Order actions
    public const string ViewSalesOrders = "ViewSalesOrders";
    public const string CreateSalesOrder = "CreateSalesOrder";
    public const string UpdateSalesOrder = "UpdateSalesOrder";
    public const string ApproveSalesOrder = "ApproveSalesOrder";
    public const string PostSalesOrderToSAP = "PostSalesOrderToSAP";
    public const string ConvertOrderToInvoice = "ConvertOrderToInvoice";
    public const string DeleteSalesOrder = "DeleteSalesOrder";

    // Purchase Order actions
    public const string ViewPurchaseOrders = "ViewPurchaseOrders";
    public const string CreatePurchaseOrder = "CreatePurchaseOrder";
    public const string ApprovePurchaseOrder = "ApprovePurchaseOrder";
    public const string ReceiveGoods = "ReceiveGoods";
    public const string DeletePurchaseOrder = "DeletePurchaseOrder";

    // Purchase Request actions
    public const string ViewPurchaseRequests = "ViewPurchaseRequests";
    public const string CreatePurchaseRequest = "CreatePurchaseRequest";

    // Purchase Quotation actions
    public const string ViewPurchaseQuotations = "ViewPurchaseQuotations";
    public const string CreatePurchaseQuotation = "CreatePurchaseQuotation";

    // Goods Receipt PO actions
    public const string ViewGoodsReceiptPurchaseOrders = "ViewGoodsReceiptPurchaseOrders";
    public const string CreateGoodsReceiptPurchaseOrder = "CreateGoodsReceiptPurchaseOrder";

    // Purchase Invoice actions
    public const string ViewPurchaseInvoices = "ViewPurchaseInvoices";
    public const string CreatePurchaseInvoice = "CreatePurchaseInvoice";

    // POD actions
    public const string UploadPod = "UploadPod";
    public const string BulkUploadPod = "BulkUploadPod";
    public const string ViewPod = "ViewPod";
    public const string DownloadPod = "DownloadPod";

    // Decisions made on /approvals, whatever they were on; the source's own action is logged beside it
    public const string DecideOnApprovalsInbox = "DecideOnApprovalsInbox";

    // SAP-held credit note approvals
    public const string ApproveSapCreditNote = "ApproveSapCreditNote";
    public const string RejectSapCreditNote = "RejectSapCreditNote";
    public const string AddApprovedSapCreditNote = "AddApprovedSapCreditNote";
    public const string AddApprovedSapTransfer = "AddApprovedSapTransfer";
    public const string ApproveSapTransfer = "ApproveSapTransfer";
    public const string RejectSapTransfer = "RejectSapTransfer";
    public const string ViewSapCreditNoteAttachment = "ViewSapCreditNoteAttachment";
    public const string DownloadSapCreditNoteAttachment = "DownloadSapCreditNoteAttachment";
    public const string SendPodReportEmail = "SendPodReportEmail";

    // Market breakages
    public const string ConfirmMarketBreakage = "ConfirmMarketBreakage";
    public const string RejectMarketBreakage = "RejectMarketBreakage";

    // Factory transfers between production and dispatch
    public const string SendFactoryTransfer = "SendFactoryTransfer";
    public const string DecideFactoryTransfer = "DecideFactoryTransfer";
    public const string RecallFactoryTransfer = "RecallFactoryTransfer";
    public const string RetryFactoryTransfer = "RetryFactoryTransfer";
    public const string CancelFactoryTransfer = "CancelFactoryTransfer";

    // Van sales actions
    //
    // The attendance report leaves the building as an email with the workbook attached, so both the
    // send and the failed send are logged — who sent which period to whom is the only record that
    // a rep's hours were circulated at all.
    public const string SendVanAttendanceReportEmail = "SendVanAttendanceReportEmail";

    // Customer actions
    public const string ViewCustomers = "ViewCustomers";
    public const string UpdateRouteCustomer = "UpdateRouteCustomer";
    public const string DeleteRouteCustomer = "DeleteRouteCustomer";
    public const string ImportRouteSchedule = "ImportRouteSchedule";
    public const string GenerateStatement = "GenerateStatement";

    // Stock actions
    public const string ViewStock = "ViewStock";

    // Desktop Sales actions
    public const string ViewDesktopTransactions = "ViewDesktopTransactions";

    // Exchange Rate actions
    public const string ViewExchangeRates = "ViewExchangeRates";
    public const string UpdateExchangeRate = "UpdateExchangeRate";
    public const string FetchExternalRates = "FetchExternalRates";

    // Backup actions
    public const string ViewBackups = "ViewBackups";
    public const string CreateBackup = "CreateBackup";
    public const string RestoreBackup = "RestoreBackup";
    public const string DeleteBackup = "DeleteBackup";
    public const string DownloadBackup = "DownloadBackup";

    // Dashboard actions
    public const string ViewDashboard = "ViewDashboard";
    public const string ViewReports = "ViewReports";
    public const string ViewExceptionCenter = "ViewExceptionCenter";
    public const string RetryExceptionCenterItem = "RetryExceptionCenterItem";
    public const string RetryExceptionCenterBatch = "RetryExceptionCenterBatch";
    public const string AcknowledgeExceptionCenterItem = "AcknowledgeExceptionCenterItem";
    public const string AssignExceptionCenterItem = "AssignExceptionCenterItem";

    // Document actions
    public const string DownloadInvoicePdf = "DownloadInvoicePdf";
    public const string PrintInvoicePdf = "PrintInvoicePdf";
    public const string DownloadQuotationPdf = "DownloadQuotationPdf";
    public const string PrintQuotationPdf = "PrintQuotationPdf";
    public const string PrintSalesOrderPdf = "PrintSalesOrderPdf";

    // Settings actions
    public const string ViewSettings = "ViewSettings";
    public const string UpdateSettings = "UpdateSettings";

    // User Management actions
    public const string CreateUser = "CreateUser";
    public const string UpdateUser = "UpdateUser";
    public const string DeleteUser = "DeleteUser";

    // Audit actions
    public const string ViewAuditTrail = "ViewAuditTrail";
    public const string ExportAuditTrail = "ExportAuditTrail";

    // Database actions
    public const string ResetDatabase = "ResetDatabase";
}
