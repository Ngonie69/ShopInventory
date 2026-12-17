namespace ShopInventory.Models;

/// <summary>
/// Common audit action types for API-side operations
/// </summary>
public static class AuditActions
{
    // Authentication
    public const string Login = "Login";
    public const string Logout = "Logout";
    public const string LoginFailed = "LoginFailed";
    public const string MobileBiometricLogin = "MobileBiometricLogin";
    public const string MobileBiometricLoginFailed = "MobileBiometricLoginFailed";
    public const string EnableMobileBiometricLogin = "EnableMobileBiometricLogin";
    public const string DisableMobileBiometricLogin = "DisableMobileBiometricLogin";
    public const string PasskeyLogin = "PasskeyLogin";
    public const string PasskeyLoginFailed = "PasskeyLoginFailed";
    public const string RegisterPasskey = "RegisterPasskey";
    public const string RefreshToken = "RefreshToken";
    public const string RegisterUser = "RegisterUser";

    // Invoice actions
    public const string CreateInvoice = "CreateInvoice";
    public const string FiscalizeInvoice = "FiscalizeInvoice";
    public const string ViewInvoices = "ViewInvoices";

    /// <summary>An admin withdrew a posted invoice by raising the credit note that reverses it.</summary>
    public const string CancelInvoice = "CancelInvoice";

    /// <summary>
    /// An admin closed an online van sale that never signed as not a sale, so nothing may sign it later.
    /// </summary>
    public const string CloseVanSaleAsNotSale = "CloseVanSaleAsNotSale";

    /// <summary>
    /// An admin signed an online van sale the handset left unsigned, and posted its invoice, from the office.
    /// </summary>
    public const string SignAndPostVanSale = "SignAndPostVanSale";

    // Customers' WhatsApp numbers and the documents sent to them. A saved number decides where every
    // new invoice of that customer goes, and a send cannot be taken back, so who did each is kept.
    public const string SaveCustomerWhatsAppContact = "SaveCustomerWhatsAppContact";
    public const string OptOutCustomerWhatsAppContact = "OptOutCustomerWhatsAppContact";
    public const string RemoveCustomerWhatsAppContact = "RemoveCustomerWhatsAppContact";
    public const string RequestDocumentWhatsApp = "RequestDocumentWhatsApp";
    public const string RetryDocumentWhatsApp = "RetryDocumentWhatsApp";
    public const string CancelDocumentWhatsApp = "CancelDocumentWhatsApp";
    public const string UpdateCustomerDocumentSettings = "UpdateCustomerDocumentSettings";

    // Payment actions
    public const string CreatePayment = "CreatePayment";
    public const string InitiatePayment = "InitiatePayment";
    public const string CancelPayment = "CancelPayment";
    public const string RefundPayment = "RefundPayment";

    // Credit Note actions
    public const string CreateCreditNote = "CreateCreditNote";
    public const string ApproveCreditNote = "ApproveCreditNote";
    public const string DeleteCreditNote = "DeleteCreditNote";
    public const string BulkCancelCreditNotes = "BulkCancelCreditNotes";
    public const string DuplicateCancelledCreditNotes = "DuplicateCancelledCreditNotes";

    // SAP-held credit note approvals (the B1 approval procedure, decided from here)
    public const string ApproveSapCreditNote = "ApproveSapCreditNote";
    public const string RejectSapCreditNote = "RejectSapCreditNote";
    public const string AddApprovedCreditNote = "AddApprovedCreditNote";
    public const string ViewCreditNoteDraftAttachment = "ViewCreditNoteDraftAttachment";

    // SAP-held inventory transfers (keyed in the B1 client, approved there, added from here)
    public const string AddApprovedSapTransfer = "AddApprovedSapTransfer";
    public const string ApproveSapTransfer = "ApproveSapTransfer";
    public const string RejectSapTransfer = "RejectSapTransfer";

    // Sales Order actions
    public const string CreateSalesOrder = "CreateSalesOrder";
    public const string CreateMobileSalesOrder = "Create Mobile Sales Order";
    public const string UpdateSalesOrder = "UpdateSalesOrder";
    public const string ApproveSalesOrder = "ApproveSalesOrder";
    public const string PostSalesOrderToSAP = "PostSalesOrderToSAP";

    /// <summary>
    /// A person posted a till, vending or van sale to SAP by hand rather than waiting for the pass
    /// that would. Audited whatever the outcome: a refused post is as worth knowing about as a
    /// successful one, because both mean somebody was chasing a sale that had not reached SAP.
    /// </summary>
    public const string PostDesktopSaleToSAP = "PostDesktopSaleToSAP";

    /// <summary>
    /// A person asked the fiscal device to sign a sale whose fiscalisation had failed. Audited whatever
    /// the outcome, because every attempt is a submission to ZIMRA.
    /// </summary>
    public const string RetryDesktopSaleFiscalisation = "RetryDesktopSaleFiscalisation";

    /// <summary>
    /// The back-office half of a desktop credit note reached SAP — or was refused, or was handed to a
    /// person. Audited whatever the outcome, and usually raised by no user at all: a credit taken at
    /// the counter is posted by the pass that posts the sale it reverses, hours later.
    /// </summary>
    public const string PostDesktopCreditNoteToSAP = "PostDesktopCreditNoteToSAP";

    /// <summary>A shop till asked the office for a credit against one of its sales. Nothing is filed yet.</summary>
    public const string RequestDesktopCreditNote = "RequestDesktopCreditNote";

    /// <summary>The office approved a till's credit request, which issues it.</summary>
    public const string ApproveDesktopCreditNote = "ApproveDesktopCreditNote";

    /// <summary>The office declined a till's credit request, which releases what it held.</summary>
    public const string DeclineDesktopCreditNote = "DeclineDesktopCreditNote";

    // The desktop till and vending surface.
    //
    // These sit alongside the blanket row DesktopIntegrationAuditFilter writes for every desktop
    // write. The filter's row names the endpoint and how it answered; these name the document, the
    // customer and the money, which for these six is the whole question — the sale, the two invoice
    // paths and the consolidation all carry their subject in the request body, so the endpoint alone
    // says only that something was sold, not what.
    //
    // The two reads are here because the filter deliberately drops the desktop read side: a till
    // polls stock and queue state continuously, but these two show a shop's takings and are worth a
    // row each.
    public const string CreateDesktopSale = "CreateDesktopSale";
    public const string CreateDesktopInvoice = "CreateDesktopInvoice";
    public const string QueueDesktopInvoice = "QueueDesktopInvoice";
    public const string CancelQueuedDesktopInvoice = "CancelQueuedDesktopInvoice";
    public const string RetryQueuedDesktopInvoice = "RetryQueuedDesktopInvoice";
    public const string ConsolidateDesktopSales = "ConsolidateDesktopSales";
    public const string ViewDesktopSales = "ViewDesktopSales";
    public const string ViewDesktopEndOfDayReport = "ViewDesktopEndOfDayReport";
    public const string ConvertOrderToInvoice = "ConvertOrderToInvoice";
    public const string DeleteSalesOrder = "DeleteSalesOrder";

    // Mobile merchandiser actions
    public const string ViewMobileCategories = "View Mobile Categories";
    public const string ViewMobileProducts = "View Mobile Products";
    public const string ViewMobileCustomerProducts = "View Mobile Customer Products";
    public const string ViewMobileOrders = "View Mobile Orders";

    // Purchase Order actions
    public const string CreatePurchaseOrder = "CreatePurchaseOrder";
    public const string UpdatePurchaseOrder = "UpdatePurchaseOrder";
    public const string ApprovePurchaseOrder = "ApprovePurchaseOrder";
    public const string ReceiveGoods = "ReceiveGoods";
    public const string DeletePurchaseOrder = "DeletePurchaseOrder";
    public const string UploadPurchaseOrderDocument = "UploadPurchaseOrderDocument";

    // Document management actions
    public const string CreateDocumentTemplate = "CreateDocumentTemplate";
    public const string UpdateDocumentTemplate = "UpdateDocumentTemplate";
    public const string DeleteDocumentTemplate = "DeleteDocumentTemplate";
    public const string SetDefaultDocumentTemplate = "SetDefaultDocumentTemplate";
    public const string UploadDocumentAttachment = "UploadDocumentAttachment";
    public const string DeleteDocumentAttachment = "DeleteDocumentAttachment";
    public const string UploadPod = "UploadPod";
    public const string RegisterInvoiceCrates = "RegisterInvoiceCrates";
    public const string CreateCrateOpeningBalance = "CreateCrateOpeningBalance";
    public const string UpdateCrateOpeningBalance = "UpdateCrateOpeningBalance";
    public const string DeleteCrateOpeningBalance = "DeleteCrateOpeningBalance";
    public const string UploadCratePod = "UploadCratePod";
    public const string DeleteCratePod = "DeleteCratePod";
    public const string CreateCrateGrv = "CreateCrateGrv";

    // Market breakage actions
    public const string ReportMarketBreakage = "ReportMarketBreakage";
    public const string ConfirmMarketBreakage = "ConfirmMarketBreakage";
    public const string RejectMarketBreakage = "RejectMarketBreakage";

    // Factory transfer actions
    public const string SendFactoryTransfer = "SendFactoryTransfer";
    public const string DecideFactoryTransfer = "DecideFactoryTransfer";
    public const string RecallFactoryTransfer = "RecallFactoryTransfer";
    public const string RetryFactoryTransfer = "RetryFactoryTransfer";
    public const string CancelFactoryTransfer = "CancelFactoryTransfer";

    // Stock write-off actions
    public const string CreateStockWriteOff = "CreateStockWriteOff";
    public const string RequestStockWriteOff = "RequestStockWriteOff";
    public const string RejectStockWriteOff = "RejectStockWriteOff";

    // Inventory Transfer actions
    public const string CreateTransfer = "CreateTransfer";
    public const string CreateTransferRequest = "CreateTransferRequest";
    public const string ConvertTransferRequest = "ConvertTransferRequest";
    public const string CloseTransferRequest = "CloseTransferRequest";
    public const string EditTransferRequest = "EditTransferRequest";
    public const string SubmitTransferRequestEditForApproval = "SubmitTransferRequestEditForApproval";
    public const string ApproveTransferRequestEditStage = "ApproveTransferRequestEditStage";
    public const string RejectTransferRequestEditStage = "RejectTransferRequestEditStage";
    public const string ApproveTransferRequestStage = "ApproveTransferRequestStage";
    public const string RejectTransferRequestStage = "RejectTransferRequestStage";
    public const string SubmitTransferForApproval = "SubmitTransferForApproval";
    public const string ApproveTransferStage = "ApproveTransferStage";
    public const string RejectTransferStage = "RejectTransferStage";
    public const string CancelPendingTransfer = "CancelPendingTransfer";
    public const string PostPendingTransferLinesInStock = "PostPendingTransferLinesInStock";
    public const string WithdrawPendingTransfer = "WithdrawPendingTransfer";
    public const string EditPendingTransferLines = "EditPendingTransferLines";
    public const string RecordPendingTransferSapDocument = "RecordPendingTransferSapDocument";

    // User Management actions
    public const string CreateUser = "CreateUser";
    public const string UpdateUser = "UpdateUser";
    public const string DeleteUser = "DeleteUser";
    public const string ChangePassword = "ChangePassword";
    public const string RequirePasswordChange = "RequirePasswordChange";
    public const string UnlockUser = "UnlockUser";
    public const string DeactivateUser = "DeactivateUser";
    public const string ActivateUser = "ActivateUser";
    public const string UpdatePermissions = "UpdatePermissions";
    public const string ResetTwoFactor = "ResetTwoFactor";

    // SAP user administration — accounts in the B1 company, not accounts in this application.
    // Named apart from UnlockUser and ChangePassword above on purpose: the two families look alike
    // in an audit trail and are not, and "who unlocked that account" has to be answerable of each.
    public const string UnlockSapUser = "UnlockSapUser";
    public const string ChangeSapUserPassword = "ChangeSapUserPassword";

    // Backup actions
    public const string CreateBackup = "CreateBackup";
    public const string RestoreBackup = "RestoreBackup";
    public const string DeleteBackup = "DeleteBackup";
    public const string ResetDatabase = "ResetDatabase";

    // Settings actions
    public const string UpdateSAPSettings = "UpdateSAPSettings";
    public const string UpdateSAPConnectionSwitch = "UpdateSAPConnectionSwitch";
    public const string UpdateMobileVersionPolicy = "UpdateMobileVersionPolicy";
    public const string SetMaintenance = "SetMaintenance";
    public const string UpdateFiscalisationSettings = "UpdateFiscalisationSettings";
    /// <summary>The retired all-partner switch. Kept so older audit rows still read; nothing writes it now.</summary>
    public const string UpdateDailyIncomingPaymentSettings = "UpdateDailyIncomingPaymentSettings";
    public const string SetIncomingPaymentGlMappingActive = "SetIncomingPaymentGlMappingActive";
    public const string UpdateIncomingPaymentGlMapping = "UpdateIncomingPaymentGlMapping";
    public const string UpdateFiscalPrintForm = "UpdateFiscalPrintForm";
    public const string UpdateDesktopSalesReviewSchedule = "UpdateDesktopSalesReviewSchedule";
    public const string UpdatePostingDatePolicy = "UpdatePostingDatePolicy";
    public const string UpdateTradingCutoff = "UpdateTradingCutoff";
    public const string UpdateMonitoredWarehouses = "UpdateMonitoredWarehouses";
    public const string SendDesktopSalesReview = "SendDesktopSalesReview";
    public const string UpdateSalesPerformanceEmailSchedule = "UpdateSalesPerformanceEmailSchedule";
    public const string SendSalesPerformanceEmail = "SendSalesPerformanceEmail";
    public const string UpdateDailySalesWhatsAppSettings = "UpdateDailySalesWhatsAppSettings";
    public const string SendDailySalesWhatsApp = "SendDailySalesWhatsApp";
    public const string SaveCounterMonthTargets = "SaveCounterMonthTargets";
    public const string UpdateSalesTrackerEmailSchedule = "UpdateSalesTrackerEmailSchedule";
    public const string SendSalesTrackerEmail = "SendSalesTrackerEmail";
    public const string SaveRepBudgetChain = "SaveRepBudgetChain";
    public const string UpdateRepBudgetEmailSchedule = "UpdateRepBudgetEmailSchedule";
    public const string SendRepBudgetEmail = "SendRepBudgetEmail";

    // Timesheet actions
    public const string CheckIn = "CheckIn";
    public const string CheckOut = "CheckOut";
    public const string ViewAssignedCustomers = "ViewAssignedCustomers";

    // Van sales offline ingest
    //
    // A van's backlog arrives already sold and already fiscalised, so these are the only record of what
    // reached the server. The two per-sale actions below cover the outcomes that leave nothing behind
    // anywhere else: a rejected sale is never stored, and a sale whose receipt cannot be submitted to
    // ZIMRA is stored but will quietly go missing from the fiscal day unless someone is told.
    public const string IngestVanSalesOfflineBatch = "IngestVanSalesOfflineBatch";
    public const string RejectVanSalesOfflineSale = "RejectVanSalesOfflineSale";
    public const string UnsignableVanSalesOfflineSale = "UnsignableVanSalesOfflineSale";

    // Van sales customer app sign-ins
    //
    // Granting or withdrawing one of these decides who may place orders in a shop's name, and it is
    // done in the field on a rep's say-so rather than by anyone in the office. The audit row is the
    // only place that decision is recorded.
    public const string CreateVanSalesCustomerAccount = "CreateVanSalesCustomerAccount";
    public const string DeactivateVanSalesCustomerAccount = "DeactivateVanSalesCustomerAccount";

    // Using one of those accounts.
    //
    // Staff sign-ins have always written Login and LoginFailed; these are the same events for the
    // customer app, which had none. Sign-in is split into two actions the way the staff pair is,
    // because "did anyone get in" and "is somebody grinding at this account" are the two questions
    // asked of this data and one of them wants only the failures.
    //
    // VanSalesCustomerOtpRequest is recorded whether or not a code was actually sent. The endpoint
    // answers identically either way on purpose — it will not say which numbers have accounts — so
    // the row is the only place the truth of it survives.
    //
    // VanSalesCustomerSessionRefresh carries the theft signal. A refresh token presented after it
    // was rotated is either a retry or a replay, and the handler cannot tell which, so it revokes
    // the device's whole chain. That row is a failure with the reason spelled out.
    public const string VanSalesCustomerSignIn = "VanSalesCustomerSignIn";
    public const string VanSalesCustomerSignInFailed = "VanSalesCustomerSignInFailed";
    public const string VanSalesCustomerOtpRequest = "VanSalesCustomerOtpRequest";
    public const string VanSalesCustomerSessionRefresh = "VanSalesCustomerSessionRefresh";
    public const string VanSalesCustomerSignOut = "VanSalesCustomerSignOut";
    public const string RegisterVanSalesCustomerDevice = "RegisterVanSalesCustomerDevice";

    // The handset fleet, administered from the fiscalisation console.
    //
    // Which handset signs on which fiscal device, and who may sign offline, are decisions with
    // fiscal consequences and no other record: the device row afterwards shows the state, never who
    // put it there or what it displaced.
    public const string AssignFiscalDeviceHandset = "AssignFiscalDeviceHandset";
    public const string AssignOfflineSigningLease = "AssignOfflineSigningLease";

    // Push registrations, and the broadcast.
    public const string RegisterPushDevice = "RegisterPushDevice";
    public const string UnregisterPushDevice = "UnregisterPushDevice";
    public const string SendPushNotification = "SendPushNotification";

    // Orders a van sales customer placed for themselves. Auto-accepted, so the audit row is the
    // only place a human decision is recorded — there is no approval step to look back at.
    public const string SubmitVanSalesCustomerOrder = "SubmitVanSalesCustomerOrder";
    public const string CancelVanSalesCustomerOrder = "CancelVanSalesCustomerOrder";
    public const string RecordVanSalesCustomerOrderDelivery = "RecordVanSalesCustomerOrderDelivery";

    // The moment a customer's order becomes a document in the ERP. The only crossing between the
    // standalone intake and the SAP-bound pipeline, and always a person's decision.
    public const string ConvertVanSalesCustomerOrder = "ConvertVanSalesCustomerOrder";
}
