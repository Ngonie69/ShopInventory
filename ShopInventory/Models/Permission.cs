namespace ShopInventory.Models;

/// <summary>
/// Defines all available permissions in the system
/// </summary>
public static class Permissions
{
    // Dashboard
    public const string ViewDashboard = "dashboard.view";

    // Products
    public const string ViewProducts = "products.view";
    public const string CreateProducts = "products.create";
    public const string EditProducts = "products.edit";
    public const string DeleteProducts = "products.delete";
    public const string ManageProductPrices = "products.manage_prices";

    // Invoices
    public const string ViewInvoices = "invoices.view";
    public const string CreateInvoices = "invoices.create";
    public const string EditInvoices = "invoices.edit";
    public const string DeleteInvoices = "invoices.delete";
    public const string VoidInvoices = "invoices.void";

    // Sending an invoice to a customer's WhatsApp. Its own permission rather than a part of creating
    // one, because it decides where a company document goes — and to a number typed at the time, if
    // the sender chooses. A manager reads invoices and their delivery history, and does not send.
    public const string SendInvoicesWhatsApp = "invoices.send_whatsapp";

    // Purchasing
    public const string ViewPurchaseOrders = "purchasing.view";
    public const string CreatePurchaseOrders = "purchasing.create";
    public const string EditPurchaseOrders = "purchasing.edit";
    public const string DeletePurchaseOrders = "purchasing.delete";
    public const string ApprovePurchaseOrders = "purchasing.approve";
    public const string ReceivePurchaseOrders = "purchasing.receive";
    public const string UploadPurchaseOrderDocuments = "purchasing.upload_documents";
    public const string ViewPurchaseRequests = "purchasing.requests.view";
    public const string CreatePurchaseRequests = "purchasing.requests.create";
    public const string ViewPurchaseQuotations = "purchasing.quotations.view";
    public const string CreatePurchaseQuotations = "purchasing.quotations.create";
    public const string ViewGoodsReceiptPurchaseOrders = "purchasing.grpo.view";
    public const string CreateGoodsReceiptPurchaseOrders = "purchasing.grpo.create";
    public const string ViewPurchaseInvoices = "purchasing.invoices.view";
    public const string CreatePurchaseInvoices = "purchasing.invoices.create";

    // Payments
    public const string ViewPayments = "payments.view";
    public const string CreatePayments = "payments.create";
    public const string RefundPayments = "payments.refund";
    public const string ProcessRefunds = "payments.process_refunds";

    // Inventory
    public const string ViewStock = "stock.view";
    public const string ViewInventory = "inventory.view";
    public const string EditStock = "stock.edit";
    public const string TransferStock = "stock.transfer";
    public const string TransferInventory = "inventory.transfer";
    public const string AdjustStock = "stock.adjust";
    public const string AdjustInventory = "inventory.adjust";
    public const string ViewStockWriteOffs = "stock.writeoffs.view";
    public const string PostStockWriteOffs = "stock.writeoffs.post";
    // Reporting wasted or damaged stock from a shop till. Moves nothing: the request waits for the
    // office, which posts it (stock.writeoffs.post) or rejects it. Narrowed again to the till's own
    // shop warehouse, so it is not stock.writeoffs.view and reads no other write-off.
    public const string RequestStockWriteOffs = "stock.writeoffs.request";

    // Reports
    public const string ViewReports = "reports.view";
    public const string ExportReports = "reports.export";

    // Customers/Business Partners
    public const string ViewCustomers = "customers.view";
    public const string CreateCustomers = "customers.create";
    public const string EditCustomers = "customers.edit";
    public const string DeleteCustomers = "customers.delete";

    // The WhatsApp numbers customers gave for their documents, and their consent. Separate from
    // customers.edit, which a manager holds: saving a number here is what points every new invoice of
    // that customer at a phone.
    public const string ManageCustomerWhatsApp = "customers.whatsapp.manage";

    // Users & Admin
    public const string ViewUsers = "users.view";
    public const string CreateUsers = "users.create";
    public const string CreateMerchandiserAccounts = "users.create_merchandiser_accounts";
    public const string EditUsers = "users.edit";
    public const string DeleteUsers = "users.delete";
    public const string ManageRoles = "users.manage_roles";
    public const string ManageUserRoles = "users.manage_roles";
    public const string ManagePermissions = "users.manage_permissions";
    public const string ManageUserPermissions = "users.manage_permissions";

    // SAP user accounts — accounts in the B1 company, not accounts in this application. Its own
    // family rather than the users.* one above because the two grant power over different systems:
    // somebody trusted to reset a till operator's password here is not thereby trusted to reset the
    // password of a SAP account that can post to the ledger. Admin holds these by default and no
    // other role does.
    public const string ViewSapUsers = "sapusers.view";
    public const string UnlockSapUsers = "sapusers.unlock";
    public const string ChangeSapUserPasswords = "sapusers.change_password";

    // Settings
    public const string ViewSettings = "settings.view";
    public const string EditSettings = "settings.edit";
    public const string ManageSettings = "settings.manage";
    public const string ManageIntegrations = "settings.integrations";

    // Audit
    public const string ViewAuditLogs = "audit.view";
    public const string ExportAuditLogs = "audit.export";

    // No webhook permissions, on purpose. webhooks.view and webhooks.manage were here until
    // 2026-09-21 and were never checked: an admin could grant them and nothing changed. They were
    // removed rather than wired, because managing a webhook decides where company data is sent,
    // and that stays with SystemAdmin (the AdminOnly policy on WebhookController).

    // Sales Orders
    public const string ViewSalesOrders = "salesorders.view";
    public const string CreateSalesOrders = "salesorders.create";
    public const string EditSalesOrders = "salesorders.edit";
    public const string DeleteSalesOrders = "salesorders.delete";
    public const string ApproveSalesOrders = "salesorders.approve";
    public const string PostSalesOrdersToSAP = "salesorders.post_to_sap";

    // Sales Quotations. Deliberately its own family rather than the invoice one it used to
    // borrow: a quotation commits nobody to anything, so the roles that may raise one are not
    // the roles trusted with an invoice. A sales rep quoting a customer is the case that made
    // the difference matter.
    public const string ViewQuotations = "quotations.view";
    public const string CreateQuotations = "quotations.create";
    public const string EditQuotations = "quotations.edit";
    public const string DeleteQuotations = "quotations.delete";

    // Credit note approvals — A/R credit memos raised in the SAP client and held by SAP's own approval
    // procedure. Its own family rather than invoices.*: deciding another person's credit memo and
    // posting it are management calls, not the cashier's invoicing right, and a cashier who can raise
    // a credit note must not thereby be able to approve one.
    public const string ApproveSapCreditNotes = "creditnotes.approve";
    public const string AddApprovedCreditNotes = "creditnotes.add_approved";

    // SAP-held transfers — inventory transfers and transfer requests keyed in the SAP client and held
    // by SAP's approval procedure. Deciding one is the receiving warehouse's call, narrowed again by
    // SAP stage (CreditNoteApprovals:RoleStageScopes), so it is not part of inventory.transfer.
    public const string ApproveSapTransfers = "transfers.approve_sap";

    // Sync & System
    public const string ViewSyncStatus = "sync.view";
    public const string ManageSync = "sync.manage";
    public const string SystemAdmin = "system.admin";
    public const string ManageBackups = "system.backups";

    // Backups
    public const string ViewBackups = "backups.view";
    public const string CreateBackups = "backups.create";
    public const string RestoreBackups = "backups.restore";
    public const string DeleteBackups = "backups.delete";

    // Timesheets — merchandiser visits only. Van sales attendance has its own permission below,
    // deliberately: holding this one must never be enough to read a van's day.
    public const string ViewTimesheets = "timesheets.view";
    public const string ManageTimesheets = "timesheets.manage";

    // Van sales attendance
    public const string ViewVanSalesAttendance = "vansales.attendance.view";

    // Van sales customer orders: the depot's side of orders shops placed in the app, meaning a day's
    // route load, deliveries, and conversion to a sales order. Narrower than salesorders.*, which the
    // depot roles do not hold and must not gain for this one screen.
    public const string FulfilVanSalesCustomerOrders = "vansales.customer_orders.fulfil";

    // Van sales routes: creating and editing routes and the stops on their plans. Narrower than
    // users.edit, which the route endpoints used to borrow and which also edits every user account.
    public const string ManageVanSalesRoutes = "vansales.routes.manage";

    // Market breakages: stock broken in transit on a van. Reporting is the handset's and
    // moves nothing; confirming posts a SAP transfer from the van to returns, so it is the office's.
    public const string ReportMarketBreakages = "vansales.breakages.report";
    public const string ConfirmMarketBreakages = "vansales.breakages.confirm";

    // Factory transfers: production and dispatch handing stock to each other through the holding
    // warehouse (FSRW). Sending and accepting are each narrowed again to the warehouses on the
    // account, so these say what a person may do and the account says where. AcceptAny is the
    // dispatch manager's: accept for any department, whatever warehouses the account holds.
    public const string ViewFactoryTransfers = "factory.transfers.view";
    public const string SendFactoryTransfers = "factory.transfers.send";
    public const string AcceptFactoryTransfers = "factory.transfers.accept";
    public const string AcceptAnyFactoryTransfers = "factory.transfers.accept_any";
    // Loading a truck for a depot from any of the dispatch warehouses on the account: Distribution's.
    public const string DeliverFactoryTransfers = "factory.transfers.deliver";

    /// <summary>
    /// Get all permissions grouped by category
    /// </summary>
    public static Dictionary<string, List<PermissionInfo>> GetAllPermissionsGrouped()
    {
        return new Dictionary<string, List<PermissionInfo>>
        {
            ["Dashboard"] = new()
            {
                new(ViewDashboard, "View Dashboard", "Access the main dashboard")
            },
            ["Products"] = new()
            {
                new(ViewProducts, "View Products", "View product listings and details"),
                new(CreateProducts, "Create Products", "Add new products"),
                new(EditProducts, "Edit Products", "Modify existing products"),
                new(DeleteProducts, "Delete Products", "Remove products from the system"),
                new(ManageProductPrices, "Manage Prices", "Manage product pricing")
            },
            ["Invoices"] = new()
            {
                new(ViewInvoices, "View Invoices", "View invoice listings and details"),
                new(CreateInvoices, "Create Invoices", "Create new invoices"),
                new(EditInvoices, "Edit Invoices", "Modify draft invoices"),
                new(DeleteInvoices, "Delete Invoices", "Delete draft invoices"),
                new(VoidInvoices, "Void Invoices", "Void posted invoices"),
                new(SendInvoicesWhatsApp, "Send Invoices on WhatsApp", "Send or resend an invoice to a customer's WhatsApp number")
            },
            ["Purchasing"] = new()
            {
                new(ViewPurchaseOrders, "View Purchase Orders", "View purchase order listings and details"),
                new(CreatePurchaseOrders, "Create Purchase Orders", "Create new purchase orders"),
                new(EditPurchaseOrders, "Edit Purchase Orders", "Modify draft purchase orders"),
                new(DeletePurchaseOrders, "Delete Purchase Orders", "Delete draft purchase orders"),
                new(ApprovePurchaseOrders, "Approve Purchase Orders", "Approve pending purchase orders"),
                new(ReceivePurchaseOrders, "Receive Purchase Orders", "Record goods receipt against purchase orders"),
                new(UploadPurchaseOrderDocuments, "Upload PO Documents", "Upload physical purchase order documents"),
                new(ViewPurchaseRequests, "View Purchase Requests", "View purchase request listings and details"),
                new(CreatePurchaseRequests, "Create Purchase Requests", "Create purchase requests directly in SAP"),
                new(ViewPurchaseQuotations, "View Purchase Quotations", "View purchase quotation listings and details"),
                new(CreatePurchaseQuotations, "Create Purchase Quotations", "Create purchase quotations directly in SAP"),
                new(ViewGoodsReceiptPurchaseOrders, "View Goods Receipt POs", "View goods receipt PO listings and details"),
                new(CreateGoodsReceiptPurchaseOrders, "Create Goods Receipt POs", "Create goods receipt POs directly in SAP"),
                new(ViewPurchaseInvoices, "View A/P Invoices", "View supplier invoice listings and details"),
                new(CreatePurchaseInvoices, "Create A/P Invoices", "Create supplier invoices directly in SAP")
            },
            ["Payments"] = new()
            {
                new(ViewPayments, "View Payments", "View payment records"),
                new(CreatePayments, "Create Payments", "Record new payments"),
                new(RefundPayments, "Refund Payments", "Process payment refunds"),
                new(ProcessRefunds, "Process Refunds", "Handle payment refund processing")
            },
            ["Inventory"] = new()
            {
                new(ViewStock, "View Stock", "View stock levels"),
                new(ViewInventory, "View Inventory", "View inventory details"),
                new(TransferStock, "Transfer Stock", "Transfer stock between warehouses"),
                new(TransferInventory, "Transfer Inventory", "Transfer inventory between locations"),
                new(AdjustStock, "Adjust Stock", "Make stock adjustments"),
                new(AdjustInventory, "Adjust Inventory", "Make inventory corrections"),
                new(ViewStockWriteOffs, "View Stock Write-offs", "See stock written off a warehouse and why"),
                new(PostStockWriteOffs, "Post Stock Write-offs", "Write counted stock off a warehouse, issuing it out of SAP"),
                new(RequestStockWriteOffs, "Request Stock Write-offs", "Report wasted or damaged stock from a shop till, for the office to post or reject")
            },
            ["Reports"] = new()
            {
                new(ViewReports, "View Reports", "Access reports and analytics"),
                new(ExportReports, "Export Reports", "Export reports to files")
            },
            ["Customers"] = new()
            {
                new(ViewCustomers, "View Customers", "View customer/business partner information"),
                new(CreateCustomers, "Create Customers", "Add new customers"),
                new(EditCustomers, "Edit Customers", "Modify customer information"),
                new(DeleteCustomers, "Delete Customers", "Remove customers"),
                new(ManageCustomerWhatsApp, "Manage Customer WhatsApp Numbers", "Record the WhatsApp numbers customers give for their invoices, with their consent, and opt them out")
            },
            ["Users"] = new()
            {
                new(ViewUsers, "View Users", "View user accounts"),
                new(CreateUsers, "Create Users", "Create new user accounts"),
                new(CreateMerchandiserAccounts, "Create Merchandiser Accounts", "Create merchandiser user accounts (for SalesRep role)"),
                new(EditUsers, "Edit Users", "Modify user accounts"),
                new(DeleteUsers, "Delete Users", "Delete user accounts"),
                new(ManageRoles, "Manage Roles", "Assign roles to users"),
                new(ManagePermissions, "Manage Permissions", "Assign granular permissions")
            },
            ["SAP Users"] = new()
            {
                new(ViewSapUsers, "View SAP Users", "See the SAP Business One user accounts and which of them are locked out"),
                new(UnlockSapUsers, "Unlock SAP Users", "Clear the lock keeping a SAP user account from signing in"),
                new(ChangeSapUserPasswords, "Change SAP User Passwords", "Set a new password on a SAP user account")
            },
            ["Settings"] = new()
            {
                new(ViewSettings, "View Settings", "View system settings"),
                new(EditSettings, "Edit Settings", "Modify system settings"),
                new(ManageSettings, "Manage Settings", "Full settings management"),
                new(ManageIntegrations, "Manage Integrations", "Configure third-party integrations")
            },
            ["Audit"] = new()
            {
                new(ViewAuditLogs, "View Audit Logs", "Access audit trail"),
                new(ExportAuditLogs, "Export Audit Logs", "Export audit data")
            },
            ["Sales Orders"] = new()
            {
                new(ViewSalesOrders, "View Sales Orders", "View sales order listings and details"),
                new(CreateSalesOrders, "Create Sales Orders", "Create new sales orders"),
                new(EditSalesOrders, "Edit Sales Orders", "Edit draft sales orders"),
                new(DeleteSalesOrders, "Delete Sales Orders", "Delete draft sales orders"),
                new(ApproveSalesOrders, "Approve Sales Orders", "Approve pending sales orders"),
                new(PostSalesOrdersToSAP, "Post to SAP", "Post approved sales orders to SAP")
            },
            ["Sales Quotations"] = new()
            {
                new(ViewQuotations, "View Quotations", "View customer quotation listings and details"),
                new(CreateQuotations, "Create Quotations", "Raise new customer quotations"),
                new(EditQuotations, "Edit Quotations", "Edit, reprice, approve and convert quotations"),
                new(DeleteQuotations, "Delete Quotations", "Delete quotations")
            },
            ["Credit Note Approvals"] = new()
            {
                new(ApproveSapCreditNotes, "Approve SAP Credit Notes", "Approve or reject A/R credit memos held by SAP's approval procedure"),
                new(AddApprovedCreditNotes, "Add Approved Credit Notes", "Convert an approved SAP credit memo draft into the posted credit note")
            },
            ["SAP Transfer Approvals"] = new()
            {
                new(ApproveSapTransfers, "Approve SAP Transfers", "Approve or reject inventory transfers and transfer requests held by SAP's approval procedure")
            },
            ["Timesheets"] = new()
            {
                new(ViewTimesheets, "View Timesheets", "View merchandiser check-in/check-out timesheets"),
                new(ManageTimesheets, "Manage Timesheets", "Manage timesheet entries")
            },
            ["Van Sales"] = new()
            {
                new(ViewVanSalesAttendance, "View Van Sales Attendance", "View van sales check-in/check-out activity and departure compliance"),
                new(FulfilVanSalesCustomerOrders, "Fulfil Van Sales Customer Orders", "See the orders a route's shops placed, record deliveries and turn orders into sales orders"),
                new(ManageVanSalesRoutes, "Manage Van Sales Routes", "Create and edit selling routes and the stops on each route's plan"),
                new(ReportMarketBreakages, "Report Market Breakages", "Report stock broken or damaged in transit, from the van sales handset"),
                new(ConfirmMarketBreakages, "Confirm Market Breakages", "Count reported breakages and transfer them from the van to the returns warehouse, or reject them")
            },
            ["Factory Transfers"] = new()
            {
                new(ViewFactoryTransfers, "View Factory Transfers", "See the transfers between production and dispatch for the warehouses on the account"),
                new(SendFactoryTransfers, "Send Factory Transfers", "Release stock from an assigned production warehouse to dispatch, or return it from an assigned dispatch warehouse"),
                new(AcceptFactoryTransfers, "Accept Factory Transfers", "Accept, part-accept or reject stock sent to an assigned warehouse"),
                new(AcceptAnyFactoryTransfers, "Accept Any Factory Transfer", "Accept, part-accept or reject a factory transfer for any department"),
                new(DeliverFactoryTransfers, "Load Depot Deliveries", "Load a truck for a depot from the dispatch warehouses on the account, through DEPOTRAN")
            },
            ["System"] = new()
            {
                new(ViewSyncStatus, "View Sync Status", "View SAP sync status"),
                new(ManageSync, "Manage Sync", "Trigger sync operations"),
                new(SystemAdmin, "System Admin", "Full system administration access"),
                new(ManageBackups, "Manage Backups", "Manage system backups")
            }
        };
    }

    /// <summary>
    /// Get all permission codes as a flat list
    /// </summary>
    public static List<string> GetAllPermissions()
    {
        return GetAllPermissionsGrouped().Values.SelectMany(p => p.Select(x => x.Code)).ToList();
    }

    /// <summary>
    /// Get default permissions for a role
    /// </summary>
    public static List<string> GetDefaultPermissionsForRole(string role)
    {
        return role switch
        {
            ApplicationRoles.Admin => GetAllPermissions(), // Admin gets everything
            ApplicationRoles.ApiUser => GetAllPermissions(),
            // A manager reads the business and does nothing to it (2026-10-28). No document is raised,
            // edited, posted, converted, approved or rejected under this role — not invoices, payments,
            // sales orders or quotations (2026-10-05), and not purchasing, transfers, write-offs,
            // breakages, credit memo approvals, products or customers either. Exporting a report is a
            // read. Nothing here reaches user accounts, settings, the audit trail, sync or set-up.
            // Removing a code here does not reach an account created before the change, because user
            // creation stores the role defaults on the account; the RemoveManagerSetupPermissions and
            // RemoveManagerWritePermissions migrations strip them there.
            ApplicationRoles.Manager => new List<string>
            {
                ViewDashboard, ViewProducts,
                ViewInvoices,
                ViewPayments,
                ViewStock, ViewInventory,
                ViewStockWriteOffs,
                ViewPurchaseOrders, ViewPurchaseRequests, ViewPurchaseQuotations,
                ViewGoodsReceiptPurchaseOrders, ViewPurchaseInvoices,
                ViewSalesOrders,
                ViewQuotations,
                ViewReports, ExportReports,
                ViewCustomers,
                // Van sales attendance. Merchandiser timesheets are the sales rep's to read.
                ViewVanSalesAttendance
            },
            ApplicationRoles.User => new List<string>
            {
                ViewDashboard, ViewProducts,
                ViewInvoices, CreateInvoices,
                ViewPayments, CreatePayments,
                ViewStock, ViewInventory,
                ViewCustomers
            },
            ApplicationRoles.Cashier => new List<string>
            {
                ViewDashboard, ViewProducts,
                ViewInvoices, CreateInvoices, EditInvoices,
                // The cashier raises the invoices, so the cashier sends them and keeps the numbers
                // customers give for them.
                SendInvoicesWhatsApp,
                ViewPayments, CreatePayments,
                ViewStock, ViewInventory,
                ViewCustomers, CreateCustomers, EditCustomers,
                ManageCustomerWhatsApp,
                // Posting to SAP as well as approving: /mobile-drafts and /sales-orders offer a cashier
                // "Post to SAP" on purpose (MobileDrafts.razor gates it on Admin,Cashier,SalesRep). The
                // two stay separate permissions; a cashier holds both, as a sales rep already did.
                ViewSalesOrders, CreateSalesOrders, EditSalesOrders, ApproveSalesOrders, PostSalesOrdersToSAP,
                ViewQuotations, CreateQuotations, EditQuotations,
                ViewReports,
                FulfilVanSalesCustomerOrders,
                // The legacy till accounts are cashiers bound to a shop, so they report wastage from the
                // till too. Only for their own shop's warehouse, and only as a request the office decides.
                RequestStockWriteOffs
            },
            // Narrower than Cashier on purpose. A cart vendor invoices vendors from a list somebody
            // else maintains, takes cash only, and prints nothing — so it needs no rights over
            // customers, sales orders or payments beyond raising the sale itself.
            ApplicationRoles.CartVendor => new List<string>
            {
                ViewDashboard, ViewProducts,
                ViewInvoices, CreateInvoices,
                ViewStock, ViewInventory,
                ViewCustomers
            },
            // Narrower than CartVendor, which is already narrower than Cashier. A till operator rings
            // up walk-ins on its shop's single business partner and raises stock requests against the
            // supplying warehouse — so it needs no rights over customers at all, unlike a cart vendor,
            // which picks a vendor to invoice from a list.
            ApplicationRoles.TillOperator => new List<string>
            {
                ViewDashboard, ViewProducts,
                ViewInvoices, CreateInvoices,
                ViewStock, ViewInventory, TransferStock, TransferInventory,
                // Wastage and damage seen at the counter, reported for the office to write off. Not
                // stock.writeoffs.view or .post: a till reads its own shop's requests and posts nothing.
                RequestStockWriteOffs
            },
            ApplicationRoles.StockController => new List<string>
            {
                ViewDashboard, ViewProducts,
                ViewStock, ViewInventory, TransferStock, TransferInventory,
                ViewCustomers,
                // /reports, /customers' statements and /gl-accounts' ledgers open to a stock controller
                // on the Web (UserRoles.InsightsRoles, CatalogueRoles); the API's reads now ask for it.
                ViewReports,
                // /van-sales-customer-orders: loading the van from what shops ordered.
                FulfilVanSalesCustomerOrders,
                // A stock controller both sells off a van (the handset role table) and counts what
                // comes back at the depot.
                ReportMarketBreakages, ConfirmMarketBreakages,
                // Counting what came back is half the job; writing off what cannot be sold is the
                // other half, and the returns warehouse has no other way to be drained.
                ViewStockWriteOffs, PostStockWriteOffs
            },
            // A stock controller's transfer rights plus the held credit memos at its own SAP stage:
            // deciding them, and posting the ones it approved (2026-11-06). Which memos it may decide
            // or add at all is narrowed by SAP stage — see CreditNoteApprovals:RoleStageScopes.
            ApplicationRoles.WashBay => new List<string>
            {
                ViewDashboard, ViewProducts,
                ViewStock, ViewInventory, TransferStock, TransferInventory,
                ViewCustomers,
                ApproveSapCreditNotes, AddApprovedCreditNotes,
                // Transfers into the wash bay wait at the same SAP stage as its credit memos (2026-11-23).
                ApproveSapTransfers,
                // Issues clean crates and buckets, and takes dirty ones in at its own count.
                ViewFactoryTransfers, SendFactoryTransfers
            },
            // Depot controllers are limited to inventory transfers, local stock, and loading vans from the
            // orders shops placed (/van-sales-customer-orders).
            ApplicationRoles.DepotController => new List<string>
            {
                ViewProducts,
                ViewStock, ViewInventory, TransferStock, TransferInventory,
                FulfilVanSalesCustomerOrders,
                // The depot is where a van unloads its breakages, so it counts and confirms them.
                ConfirmMarketBreakages,
                // Receives the trucks Distribution loads for its depot, and sends stock back to dispatch.
                ViewFactoryTransfers, SendFactoryTransfers, AcceptFactoryTransfers
            },
            // A shop's stock user: a depot controller's transfer rights and nothing of the depot's
            // other work. Which transfers it may act on, or approve, is narrowed again by the
            // warehouses on its account (TransferWarehouseAuthorizer) and the approval stages.
            ApplicationRoles.ShopStock => new List<string>
            {
                ViewProducts,
                ViewStock, ViewInventory, TransferStock, TransferInventory,
                // The transfers SAP holds into or out of the shop's warehouses (2026-11-23). Which ones is
                // narrowed by those warehouses, at either end (SapTransferApprovalAccess).
                ApproveSapTransfers
            },
            ApplicationRoles.ReadOnly => new List<string>
            {
                ViewDashboard, ViewProducts, ViewInvoices, ViewPayments,
                ViewStock, ViewInventory, ViewCustomers, ViewReports
            },
            ApplicationRoles.PodOperator => new List<string>
            {
                ViewDashboard, ViewInvoices,
                ViewUsers, CreateUsers, EditUsers,
                ViewTimesheets, ManageTimesheets
            },
            ApplicationRoles.Driver => new List<string>
            {
                ViewDashboard, ViewInvoices,
                ViewTimesheets, ManageTimesheets
            },
            ApplicationRoles.Operator => new List<string>
            {
                ViewInvoices
            },
            ApplicationRoles.Lab => new List<string>
            {
                ViewDashboard, ViewProducts, ViewStock, ViewInventory
            },
            // The two sides of the factory floor. Each sends from, and accepts into, only the
            // warehouses on its account; the factory transfer handlers enforce that, not these lists.
            ApplicationRoles.ProductionOfficer => new List<string>
            {
                ViewProducts, ViewStock, ViewInventory,
                ViewFactoryTransfers, SendFactoryTransfers, AcceptFactoryTransfers
            },
            ApplicationRoles.DispatchOfficer => new List<string>
            {
                ViewProducts, ViewStock, ViewInventory,
                ViewFactoryTransfers, SendFactoryTransfers, AcceptFactoryTransfers
            },
            // Distribution loads the trucks for the depots and takes back what a depot returns, from
            // and into the dispatch warehouses on the account.
            ApplicationRoles.DistributionOfficer => new List<string>
            {
                ViewProducts, ViewStock, ViewInventory,
                ViewFactoryTransfers, DeliverFactoryTransfers, AcceptFactoryTransfers
            },
            ApplicationRoles.Merchandiser => new List<string>
            {
                ViewDashboard, ViewProducts, ViewCustomers,
                ViewSalesOrders, CreateSalesOrders,
                ViewPurchaseOrders, UploadPurchaseOrderDocuments,
                ViewTimesheets, ManageTimesheets
            },
            ApplicationRoles.Adr => new List<string>
            {
                ViewDashboard,
                ViewProducts,
                ViewCustomers, CreateCustomers,
                ViewStock, ViewInventory,
                ViewSalesOrders, CreateSalesOrders,
                ViewTimesheets, ManageTimesheets,
                ReportMarketBreakages
            },
            ApplicationRoles.Sales => new List<string>
            {
                ViewDashboard,
                ViewProducts,
                ViewCustomers, CreateCustomers,
                ViewStock, ViewInventory,
                ViewInvoices, CreateInvoices,
                ViewSalesOrders, CreateSalesOrders, EditSalesOrders, ApproveSalesOrders,
                TransferStock, TransferInventory,
                ViewTimesheets, ManageTimesheets,
                ReportMarketBreakages
            },
            // A sales rep quotes a customer and, when the quote is taken up, turns it into the
            // sales order they were already trusted to raise. Quoting stops there: no invoice
            // rights come with it, which is why the quotation permissions are their own family
            // rather than the invoice ones QuotationController used to borrow.
            ApplicationRoles.SalesRep => new List<string>
            {
                ViewDashboard,
                CreateMerchandiserAccounts,
                ViewSalesOrders, CreateSalesOrders, EditSalesOrders, ApproveSalesOrders, PostSalesOrdersToSAP,
                ViewQuotations, CreateQuotations, EditQuotations,
                ViewTimesheets, ManageTimesheets
            },
            ApplicationRoles.MerchandiserPurchaseOrderViewer => new List<string>
            {
                ViewReports
            },
            _ => new List<string> { ViewDashboard }
        };
    }
}

/// <summary>
/// Alias for Permissions class (singular form for convenience)
/// </summary>
public static class Permission
{
    // Dashboard
    public const string ViewDashboard = Permissions.ViewDashboard;

    // Products
    public const string ViewProducts = Permissions.ViewProducts;
    public const string CreateProducts = Permissions.CreateProducts;
    public const string EditProducts = Permissions.EditProducts;
    public const string DeleteProducts = Permissions.DeleteProducts;
    public const string ManageProductPrices = Permissions.ManageProductPrices;

    // Invoices
    public const string ViewInvoices = Permissions.ViewInvoices;
    public const string CreateInvoices = Permissions.CreateInvoices;
    public const string EditInvoices = Permissions.EditInvoices;
    public const string DeleteInvoices = Permissions.DeleteInvoices;
    public const string VoidInvoices = Permissions.VoidInvoices;
    public const string SendInvoicesWhatsApp = Permissions.SendInvoicesWhatsApp;

    // Purchasing
    public const string ViewPurchaseOrders = Permissions.ViewPurchaseOrders;
    public const string CreatePurchaseOrders = Permissions.CreatePurchaseOrders;
    public const string EditPurchaseOrders = Permissions.EditPurchaseOrders;
    public const string DeletePurchaseOrders = Permissions.DeletePurchaseOrders;
    public const string ApprovePurchaseOrders = Permissions.ApprovePurchaseOrders;
    public const string ReceivePurchaseOrders = Permissions.ReceivePurchaseOrders;
    public const string UploadPurchaseOrderDocuments = Permissions.UploadPurchaseOrderDocuments;
    public const string ViewPurchaseRequests = Permissions.ViewPurchaseRequests;
    public const string CreatePurchaseRequests = Permissions.CreatePurchaseRequests;
    public const string ViewPurchaseQuotations = Permissions.ViewPurchaseQuotations;
    public const string CreatePurchaseQuotations = Permissions.CreatePurchaseQuotations;
    public const string ViewGoodsReceiptPurchaseOrders = Permissions.ViewGoodsReceiptPurchaseOrders;
    public const string CreateGoodsReceiptPurchaseOrders = Permissions.CreateGoodsReceiptPurchaseOrders;
    public const string ViewPurchaseInvoices = Permissions.ViewPurchaseInvoices;
    public const string CreatePurchaseInvoices = Permissions.CreatePurchaseInvoices;

    // Payments
    public const string ViewPayments = Permissions.ViewPayments;
    public const string CreatePayments = Permissions.CreatePayments;
    public const string RefundPayments = Permissions.RefundPayments;
    public const string ProcessRefunds = Permissions.ProcessRefunds;

    // Inventory
    public const string ViewStock = Permissions.ViewStock;
    public const string ViewInventory = Permissions.ViewInventory;
    public const string EditStock = Permissions.EditStock;
    public const string TransferStock = Permissions.TransferStock;
    public const string TransferInventory = Permissions.TransferInventory;
    public const string AdjustStock = Permissions.AdjustStock;
    public const string ViewStockWriteOffs = Permissions.ViewStockWriteOffs;
    public const string PostStockWriteOffs = Permissions.PostStockWriteOffs;
    public const string RequestStockWriteOffs = Permissions.RequestStockWriteOffs;
    public const string AdjustInventory = Permissions.AdjustInventory;

    // Reports
    public const string ViewReports = Permissions.ViewReports;
    public const string ExportReports = Permissions.ExportReports;

    // Customers/Business Partners
    public const string ViewCustomers = Permissions.ViewCustomers;
    public const string CreateCustomers = Permissions.CreateCustomers;
    public const string EditCustomers = Permissions.EditCustomers;
    public const string DeleteCustomers = Permissions.DeleteCustomers;
    public const string ManageCustomerWhatsApp = Permissions.ManageCustomerWhatsApp;

    // Users & Admin
    public const string ViewUsers = Permissions.ViewUsers;
    public const string CreateUsers = Permissions.CreateUsers;
    public const string CreateMerchandiserAccounts = Permissions.CreateMerchandiserAccounts;
    public const string EditUsers = Permissions.EditUsers;
    public const string DeleteUsers = Permissions.DeleteUsers;
    public const string ManageRoles = Permissions.ManageRoles;
    public const string ManageUserRoles = Permissions.ManageUserRoles;
    public const string ManagePermissions = Permissions.ManagePermissions;
    public const string ManageUserPermissions = Permissions.ManageUserPermissions;

    // SAP user accounts
    public const string ViewSapUsers = Permissions.ViewSapUsers;
    public const string UnlockSapUsers = Permissions.UnlockSapUsers;
    public const string ChangeSapUserPasswords = Permissions.ChangeSapUserPasswords;

    // Settings
    public const string ViewSettings = Permissions.ViewSettings;
    public const string EditSettings = Permissions.EditSettings;
    public const string ManageSettings = Permissions.ManageSettings;
    public const string ManageIntegrations = Permissions.ManageIntegrations;

    // Audit
    public const string ViewAuditLogs = Permissions.ViewAuditLogs;
    public const string ExportAuditLogs = Permissions.ExportAuditLogs;

    // Sync & System
    public const string ViewSyncStatus = Permissions.ViewSyncStatus;
    public const string ManageSync = Permissions.ManageSync;
    public const string SystemAdmin = Permissions.SystemAdmin;
    public const string ManageBackups = Permissions.ManageBackups;

    // Sales Orders
    public const string ViewSalesOrders = Permissions.ViewSalesOrders;
    public const string CreateSalesOrders = Permissions.CreateSalesOrders;
    public const string EditSalesOrders = Permissions.EditSalesOrders;
    public const string DeleteSalesOrders = Permissions.DeleteSalesOrders;
    public const string ApproveSalesOrders = Permissions.ApproveSalesOrders;
    public const string PostSalesOrdersToSAP = Permissions.PostSalesOrdersToSAP;

    // Sales Quotations
    public const string ViewQuotations = Permissions.ViewQuotations;
    public const string CreateQuotations = Permissions.CreateQuotations;
    public const string EditQuotations = Permissions.EditQuotations;
    public const string DeleteQuotations = Permissions.DeleteQuotations;

    // Credit note approvals
    public const string ApproveSapCreditNotes = Permissions.ApproveSapCreditNotes;
    public const string AddApprovedCreditNotes = Permissions.AddApprovedCreditNotes;

    // SAP-held transfer approvals
    public const string ApproveSapTransfers = Permissions.ApproveSapTransfers;

    // Backups
    public const string ViewBackups = Permissions.ViewBackups;
    public const string CreateBackups = Permissions.CreateBackups;
    public const string RestoreBackups = Permissions.RestoreBackups;
    public const string DeleteBackups = Permissions.DeleteBackups;

    // Timesheets
    public const string ViewTimesheets = Permissions.ViewTimesheets;
    public const string ManageTimesheets = Permissions.ManageTimesheets;

    // Van sales attendance
    public const string ViewVanSalesAttendance = Permissions.ViewVanSalesAttendance;

    // Van sales customer orders and routes
    public const string FulfilVanSalesCustomerOrders = Permissions.FulfilVanSalesCustomerOrders;
    public const string ManageVanSalesRoutes = Permissions.ManageVanSalesRoutes;

    // Market breakages
    public const string ReportMarketBreakages = Permissions.ReportMarketBreakages;
    public const string ConfirmMarketBreakages = Permissions.ConfirmMarketBreakages;

    // Factory transfers
    public const string ViewFactoryTransfers = Permissions.ViewFactoryTransfers;
    public const string SendFactoryTransfers = Permissions.SendFactoryTransfers;
    public const string AcceptFactoryTransfers = Permissions.AcceptFactoryTransfers;
    public const string AcceptAnyFactoryTransfers = Permissions.AcceptAnyFactoryTransfers;
    public const string DeliverFactoryTransfers = Permissions.DeliverFactoryTransfers;

    /// <summary>
    /// Get all permissions grouped by category (delegates to Permissions)
    /// </summary>
    public static Dictionary<string, List<PermissionInfo>> GetAllPermissionsGrouped()
        => Permissions.GetAllPermissionsGrouped();

    /// <summary>
    /// Get all permission codes as a flat list (delegates to Permissions)
    /// </summary>
    public static List<string> GetAllPermissions()
        => Permissions.GetAllPermissions();

    /// <summary>
    /// Get default permissions for a role (delegates to Permissions)
    /// </summary>
    public static List<string> GetDefaultPermissionsForRole(string role)
        => Permissions.GetDefaultPermissionsForRole(role);
}

/// <summary>
/// Permission information record
/// </summary>
public record PermissionInfo(string Code, string Name, string Description);
