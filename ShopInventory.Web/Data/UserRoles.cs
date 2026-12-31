using System.Security.Claims;

namespace ShopInventory.Web.Data;

/// <summary>
/// User roles in the application
/// </summary>
public static class UserRoles
{
    /// <summary>
    /// Administrator with full access to all features. Only role that can create and manage users.
    /// </summary>
    public const string Admin = "Admin";

    /// <summary>
    /// Cashier with access to incoming payments, invoicing, and sales orders
    /// </summary>
    public const string Cashier = "Cashier";

    /// <summary>
    /// Stock Controller with access to inventory transfers, and to loading vans from the orders shops
    /// placed (/van-sales-customer-orders)
    /// </summary>
    public const string StockController = "StockController";

    /// <summary>
    /// Depot Controller with access to inventory transfers, local stock, and loading vans from the orders
    /// shops placed (/van-sales-customer-orders)
    /// </summary>
    public const string DepotController = "DepotController";

    /// <summary>
    /// Manager with access to purchasing, reports, and operational oversight
    /// </summary>
    public const string Manager = "Manager";

    /// <summary>
    /// POD Operator with access to Proof of Delivery only
    /// </summary>
    public const string PodOperator = "PodOperator";

    /// <summary>
    /// Driver with access to POD and assigned mobile workflows
    /// </summary>
    public const string Driver = "Driver";

    /// <summary>
    /// Merchandiser with access to mobile sales orders and assigned customers
    /// </summary>
    public const string Merchandiser = "Merchandiser";

    /// <summary>
    /// Laboratory role with access to batch-status management
    /// </summary>
    public const string Lab = "Lab";

    /// <summary>
    /// Sales Rep with access to mobile draft sales orders
    /// </summary>
    public const string SalesRep = "SalesRep";

    /// <summary>
    /// Read-only role for reviewing merchandiser purchase-order attachment reporting
    /// </summary>
    public const string MerchandiserPurchaseOrderViewer = "MerchandiserPurchaseOrderViewer";

    /// <summary>
    /// Van sales rep working from a handset. <see cref="Adr"/> and <see cref="Sales"/>
    /// are the same job under two names — both are offered on the user management page
    /// and both are held by live accounts, so anything addressing van sales has to
    /// name the pair.
    /// </summary>
    public const string Adr = "ADR";

    /// <inheritdoc cref="Adr"/>
    public const string Sales = "Sales";
    public const string CartVendor = "CartVendor";

    /// <summary>
    /// Shop till operator, working the desktop app at a counter. Has no web pages of its own — it
    /// falls through <c>RoleLandingRoutes.For</c> to the fallback, as the other counter and handset
    /// roles do — and is listed here so an administrator can create the account and address it by
    /// role.
    /// </summary>
    public const string TillOperator = "TillOperator";

    /// <summary>
    /// The production wash bay: inventory transfers, as a stock controller has them, and the SAP
    /// credit memo approvals held at its own stage — deciding them, not adding them.
    /// </summary>
    public const string WashBay = "WashBay";

    /// <summary>
    /// A production department's stock officer: releases stock from its production warehouses to
    /// dispatch through FSRW, and accepts what dispatch returns. Scoped by its assigned warehouses.
    /// </summary>
    public const string ProductionOfficer = "ProductionOfficer";

    /// <summary>
    /// A dispatch section's controller or stock officer: accepts what production releases into its
    /// dispatch warehouse, and returns stock to production. Scoped by its assigned warehouses; the
    /// dispatch manager also holds <c>factory.transfers.accept_any</c>.
    /// </summary>
    public const string DispatchOfficer = "DispatchOfficer";

    /// <summary>
    /// Distribution: loads one truck per depot delivery from its dispatch warehouses into DEPOTRAN, and
    /// accepts what a depot returns. Scoped by its assigned warehouses.
    /// </summary>
    public const string DistributionOfficer = "DistributionOfficer";

    /// <summary>
    /// A shop's stock user, such as the factory shop's (KEFSHOP): accepts the stock sent into the
    /// shop and sends stock back out, on /inventory-transfers alone. Not a stock officer
    /// (<see cref="StockController"/>): a different person, scoped by its assigned warehouses the way
    /// a depot controller is for transfers.
    /// </summary>
    public const string ShopStock = "ShopStock";

    /// <summary>
    /// Legacy POD role. Not offered for new accounts, but still runtime-supported and
    /// still landing on the POD list — see <c>RoleLandingRoutes.For</c>.
    /// </summary>
    public const string Operator = "Operator";

    /// <summary>
    /// Legacy default role carried by older accounts.
    /// </summary>
    public const string User = "User";

    /// <summary>
    /// Legacy read-only role carried by older accounts.
    /// </summary>
    public const string ReadOnly = "ReadOnly";

    /// <summary>
    /// Comma-separated role strings for use in [Authorize(Roles = "...")] attributes
    /// </summary>
    /// <summary>
    /// Who can open /dashboard. One route, three pages: Home renders the
    /// administrator's dashboard, the sales-rep one for a SalesRep and the
    /// depot one for a DepotController. Cashier, StockController and Manager
    /// used to share it and now land on their own working page instead — see
    /// docs/role-dashboards-plan.md.
    /// </summary>
    public const string DashboardRoles = "Admin,SalesRep,DepotController";

    /// <summary>
    /// Who sees the Overview link in the nav: every role with a workspace of
    /// its own, whether it hangs off /dashboard or carries its own route. The
    /// link's href is resolved per role through <c>RoleLandingRoutes.For</c>,
    /// so this list and that chain have to agree.
    /// </summary>
    public const string DashboardNavRoles = "Admin,SalesRep,DepotController,Cashier,StockController,Manager,WashBay,ShopStock,DispatchOfficer";
    public const string CatalogueRoles = "Admin,Cashier,StockController,Manager";
    public const string InsightsRoles = "Admin,Cashier,StockController,Manager";
    public const string SystemRoles = "Admin,Cashier,StockController,Manager";

    /// <summary>
    /// Who can watch /live-transactions: every shop's takings and every fiscal device, unscoped.
    /// Must match the API's LiveTransactionsController.
    /// </summary>
    public const string LiveTransactionRoles = "Admin,Manager";

    /// <summary>
    /// Who can open the system pages that configure or administer the application rather than run
    /// the business: /sync-status, /document-templates and /exchange-rates. <see cref="SystemRoles"/>
    /// without the manager, who leaves set-up and administration to the administrator. The API agrees:
    /// a manager holds none of <c>sync.view</c>, <c>settings.*</c>, <c>users.*</c> or <c>audit.view</c>,
    /// and the template writes are Admin only.
    /// </summary>
    public const string SystemSetupRoles = "Admin,Cashier,StockController";

    /// <summary>
    /// Who may post, fiscalise or consolidate a till, vending or van sale. The pages that list those
    /// sales also admit the manager, who reads them and does none of it. Crediting one is narrower:
    /// <see cref="DesktopSaleCreditRoles"/>. Must match the API: DesktopIntegrationController's post,
    /// fiscalise, post-batch and consolidate.
    /// </summary>
    public const string DesktopSaleWriteRoles = "Admin,Cashier";

    /// <summary>
    /// Who may raise or continue a credit note against a till, vending or van sale. Not the cashier, who
    /// reads those sales on /desktop-sales, /vending/sales and /van-sales/invoices and credits none of
    /// them (2026-11-30); nor the manager. The cart vendor credits the returns handed back at its own
    /// cart, which the API confines to its own warehouse. Must match DesktopCreditNotesController's
    /// writes; <c>CashierDesktopSaleCreditAccessTests</c> pins the two.
    /// </summary>
    public const string DesktopSaleCreditRoles = "Admin,CartVendor";
    public const string InvoicingRoles = "Admin,Cashier";

    /// <summary>
    /// Who can open /invoices and /credit-notes: <see cref="InvoicingRoles"/> and the manager, who reads
    /// them without raising, editing or cancelling one. Every write on the two pages stays behind
    /// <see cref="InvoicingRoles"/> or Admin, and the API agrees — a manager holds <c>invoices.view</c>
    /// and none of <c>invoices.create</c>, <c>invoices.edit</c> or <c>invoices.void</c>.
    /// </summary>
    public const string InvoiceViewRoles = "Admin,Cashier,Manager";

    /// <summary>
    /// Who may send an invoice to a customer's WhatsApp, resend one, or withdraw one waiting to go.
    /// The roles that raise invoices; a manager reads the delivery history and sends nothing. The API
    /// agrees through <c>invoices.send_whatsapp</c>, which Admin and Cashier hold and a manager does not.
    /// </summary>
    public const string DocumentWhatsAppRoles = "Admin,Cashier";

    /// <summary>
    /// Who may save, change, opt out or remove the WhatsApp numbers customers gave for their documents.
    /// A saved number points every new invoice of that customer at a phone, so it is not part of
    /// editing a customer. The API agrees through <c>customers.whatsapp.manage</c>.
    /// </summary>
    public const string CustomerWhatsAppRoles = "Admin,Cashier";

    /// <summary>
    /// Who can open /payments: <see cref="PaymentRoles"/> and the manager, read only. The API agrees
    /// through <c>payments.view</c>, which is all a manager holds of the family.
    /// </summary>
    public const string PaymentViewRoles = "Admin,Cashier,Manager";

    /// <summary>
    /// Who can open /sales-orders: the roles that raise them, and the manager, who reads them and
    /// approves them through the approval queue but raises, edits, converts and posts none. The API
    /// agrees through <c>salesorders.view</c> and <c>salesorders.approve</c>.
    /// </summary>
    public const string SalesOrderViewRoles = "Admin,Cashier,SalesRep,Manager";

    /// <summary>
    /// Who on <see cref="SalesOrderViewRoles"/> works the orders on /sales-orders: editing, approving,
    /// rejecting, cancelling and posting them. Everyone the page admitted before the manager could read it.
    /// </summary>
    public const string SalesOrderEditRoles = "Admin,Cashier,SalesRep";

    /// <summary>
    /// Who can open /quotations: <see cref="QuotationRoles"/> and the manager, read only. The API agrees
    /// through <c>quotations.view</c>, which is all a manager holds of the family.
    /// </summary>
    public const string QuotationViewRoles = "Admin,Cashier,SalesRep,Manager";

    /// <summary>
    /// Who can open /quotations and /quotations/create. Wider than <see cref="InvoicingRoles"/>
    /// by the sales rep, and deliberately not the same list: a quotation is an offer a customer
    /// may ignore, so a rep raises one and converts it to the sales order they could already
    /// raise, without ever gaining the right to invoice. The API agrees through its own
    /// <c>quotations.*</c> permissions — see <c>QuotationController</c>.
    /// </summary>
    public const string QuotationRoles = "Admin,Cashier,SalesRep";
    public const string PaymentRoles = "Admin,Cashier";
    /// <summary>
    /// Who raises, edits, decides, posts and cancels inventory transfers and transfer requests. Not the
    /// manager, who reads them on /inventory-transfers (<see cref="InventoryTransferViewRoles"/>) and
    /// does none of it; the API agrees, refusing a manager <c>stock.transfer</c> and every write gate.
    /// </summary>
    public const string InventoryTransferRoles = "Admin,StockController,WashBay,DepotController,ShopStock";

    /// <summary>
    /// Who can open /inventory-transfers/sap-approvals and add a transfer SAP approved: the people who
    /// convert a transfer request, because adding moves stock out of the source warehouse as a
    /// conversion does. A depot controller or a shop's stock user sees only the transfers leaving its own
    /// warehouses; the API narrows that by the account, not by these roles.
    /// </summary>
    public const string SapTransferApprovalRoles = InventoryTransferRoles;

    /// <summary>
    /// The factory officers who run a warehouse and so are asked, as its owner, to agree to a transfer
    /// request delivering there. They approve or turn down that one stage for their own warehouses and
    /// do nothing else on /inventory-transfers: converting, editing and raising stay with
    /// <see cref="InventoryTransferRoles"/>, and the API refuses them the same way.
    /// </summary>
    public const string TransferRequestReceivingOwnerRoles = "DispatchOfficer,ProductionOfficer,DistributionOfficer";

    /// <summary>
    /// Who can open /inventory-transfers: <see cref="InventoryTransferRoles"/>, the manager (read only),
    /// and <see cref="TransferRequestReceivingOwnerRoles"/> (to answer requests into their warehouses).
    /// </summary>
    public const string InventoryTransferViewRoles =
        "Admin,Manager,StockController,WashBay,DepotController,ShopStock,DispatchOfficer,ProductionOfficer,DistributionOfficer";

    /// <summary>
    /// Who can open /credit-notes/approvals: the people who decide another person's SAP credit memo
    /// and post it. Not <see cref="InvoicingRoles"/> — a cashier raises credit notes and must not
    /// thereby approve them. The API agrees through its <c>creditnotes.approve</c> and
    /// <c>creditnotes.add_approved</c> permissions; <c>CreditNoteApprovalAccessTests</c> pins the two.
    /// The wash bay is here to decide and add only the requests at its own SAP stage, which the API
    /// narrows. Not the manager, who decides nothing (2026-10-28) and reads credit notes on /credit-notes.
    /// </summary>
    public const string CreditNoteApprovalRoles = "Admin,WashBay";

    /// <summary>
    /// Who on <see cref="CreditNoteApprovalRoles"/> is offered "Add credit note". Posting the approved
    /// memo is <c>creditnotes.add_approved</c>; a role on the page without it would be shown a button
    /// that only submits into a 403. The wash bay holds it since 2026-11-06.
    /// </summary>
    public const string CreditNoteAddRoles = "Admin,WashBay";

    /// <summary>
    /// Who can open a file from the crate pages: everybody one of those pages lets in. The API narrows it
    /// to the submissions each of them may see.
    /// </summary>
    public const string CrateAttachmentRoles = "Admin,Manager,Merchandiser,PodOperator,Operator,Driver,SalesRep";

    /// <summary>
    /// Who can open /approvals: everybody with something to decide on it, which is the union of the roles in
    /// <c>ApprovalSources</c>. Each source inside it is gated on its own page's roles. Not the manager, who
    /// decides nothing (2026-10-28).
    /// </summary>
    public const string ApprovalsInboxRoles = "Admin,StockController,DepotController,WashBay,ShopStock";

    /// <summary>
    /// Who can open /market-breakages: the office that counts the broken stock a van brings back and
    /// confirms it into a transfer to returns, or rejects it. The API agrees through
    /// <c>vansales.breakages.confirm</c>; <c>MarketBreakageAccessTests</c> pins the two. Reps report
    /// from the handset and never see this page. Nor does the manager, who confirms nothing.
    /// </summary>
    public const string MarketBreakageRoles = "Admin,StockController,DepotController";

    /// <summary>
    /// Who can open /factory-transfers: the two sides of the factory floor, Distribution, the depots it
    /// delivers to, and the administrator. The
    /// API agrees through <c>factory.transfers.view</c>; <c>FactoryTransferAccessTests</c> pins the two.
    /// Which transfers each person sees, sends and accepts is narrowed again by their warehouses.
    /// </summary>
    public const string FactoryTransferRoles = "Admin,ProductionOfficer,DispatchOfficer,DistributionOfficer,DepotController,WashBay";

    /// <summary>The roles whose account names factory warehouses, and must name at least one.</summary>
    public static bool IsFactoryRole(string? role) =>
        string.Equals(role, ProductionOfficer, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, DispatchOfficer, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, DistributionOfficer, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Who can open /stock-write-offs: the roles that may issue counted stock out of a warehouse in
    /// SAP. The API agrees through <c>stock.writeoffs.view</c> and <c>stock.writeoffs.post</c>;
    /// <c>WebPageGatePermissionAlignmentTests</c> pins the two. Narrower than
    /// <see cref="MarketBreakageRoles"/> on purpose — a depot controller counts what comes back, but
    /// deciding that it is worth nothing is not the depot's call.
    /// </summary>
    public const string StockWriteOffRoles = "Admin,Manager,StockController";

    /// <summary>
    /// Who on /stock-write-offs counts stock and writes it off: <see cref="StockWriteOffRoles"/> without
    /// the manager, who reads the write-offs. The API agrees through <c>stock.writeoffs.post</c>.
    /// </summary>
    public const string StockWriteOffPostRoles = "Admin,StockController";

    /// <summary>
    /// Who can open /count-variance: the roles that answer for a count coming up short. The API reads
    /// on <c>stock.view</c>; <c>WebPageGatePermissionAlignmentTests</c> pins the two.
    /// </summary>
    public const string CountVarianceRoles = "Admin,Manager,StockController";
    public const string SalesOrderRoles = "Admin,Cashier,Merchandiser,SalesRep";

    /// <summary>
    /// Who raises, edits, approves and receives purchasing documents: purchase orders, requests,
    /// quotations, goods receipts and A/P invoices. The administrator only; a manager reads them
    /// (<see cref="PurchasingViewRoles"/>) and holds none of the API's purchasing write codes.
    /// </summary>
    public const string PurchasingRoles = "Admin";

    /// <summary>Who can open the purchasing lists: <see cref="PurchasingRoles"/> and the manager, read only.</summary>
    public const string PurchasingViewRoles = "Admin,Manager";

    /// <summary>
    /// Sales order vs invoice. The insights roles read it across every customer; a sales rep reads
    /// the same report one business partner at a time — see <c>CanReadReportsAcrossCustomers</c>.
    /// </summary>
    public const string OrderFulfillmentReportRoles = "Admin,Cashier,StockController,Manager,SalesRep";

    /// <summary>
    /// Who can open /vending: the depots, their cashier accounts and the vendors they serve. The API's
    /// <c>VendingController</c> is gated on the same three.
    /// </summary>
    public const string VendingRoles = "Admin,Manager,Cashier";

    /// <summary>
    /// Who on /vending adds, edits, removes and imports vendors: <see cref="VendingRoles"/> without the
    /// manager, who reads them. The API agrees through <c>customers.create</c>, <c>customers.edit</c>
    /// and <c>customers.delete</c>.
    /// </summary>
    public const string VendingWriteRoles = "Admin,Cashier";

    /// <summary>
    /// Who can open /van-sales-customer-orders: the depot roles that fulfil the orders shops placed,
    /// and the manager, read only.
    /// </summary>
    public const string VanCustomerOrderViewRoles = "Admin,Manager,Cashier,StockController,DepotController";

    /// <summary>
    /// Who on /van-sales-customer-orders records deliveries and converts orders into sales orders.
    /// The API agrees through <c>vansales.customer_orders.fulfil</c>, which a manager does not hold.
    /// </summary>
    public const string VanCustomerOrderFulfilRoles = "Admin,Cashier,StockController,DepotController";

    /// <summary>
    /// Who can open /exception-center: the roles that clear failures, and the manager, read only.
    /// </summary>
    public const string ExceptionCenterViewRoles = "Admin,Cashier,StockController,Manager";

    /// <summary>
    /// Who on /exception-center acknowledges, takes and retries an item. Retrying re-posts a failed
    /// document, so not the manager. Must match ExceptionCenterController's write gates.
    /// </summary>
    public const string ExceptionCenterWriteRoles = "Admin,Cashier,StockController";

    public const string PodRoles ="Admin,Cashier,PodOperator,Driver,SalesRep";

    /// <summary>
    /// Who can open the proof of delivery pages to read them: <see cref="PodRoles"/> and the manager.
    /// Uploading, replacing and deleting a POD stay with <see cref="PodRoles"/>.
    /// </summary>
    public const string PodViewRoles = "Admin,Cashier,PodOperator,Driver,SalesRep,Manager";

    /// <summary>
    /// Who on /pods uploads and deletes PODs: every role the page admitted before the manager could
    /// read it. Wider than <see cref="PodRoles"/> by the legacy Operator, which /pods has always admitted.
    /// </summary>
    public const string PodWorkRoles = "Admin,Cashier,PodOperator,Operator,Driver,SalesRep";

    /// <summary>
    /// Who can open /stock-dashboard: the stock controller whose landing page it is, and the manager,
    /// who reads it. Raising a transfer from it stays with <see cref="InventoryTransferRoles"/>.
    /// </summary>
    public const string StockDashboardRoles = "Admin,StockController,Manager";

    /// <summary>
    /// The wash bay's dashboard. An administrator may open it too; what it shows is scoped by the API
    /// to the account's own SAP stage and warehouse either way.
    /// </summary>
    public const string WashBayDashboardRoles = "Admin,WashBay";

    /// <summary>
    /// The dispatch officer's dashboard at /dispatch-dashboard, their landing page. The manager reads it.
    /// </summary>
    public const string DispatchDashboardRoles = "Admin,DispatchOfficer,Manager";

    /// <summary>
    /// The factory shop's stock dashboard at /shop-stock-dashboard, the ShopStock user's landing page.
    /// The manager reads it.
    /// </summary>
    public const string ShopStockDashboardRoles = "Admin,ShopStock,Manager";

    /// <summary>
    /// Who can open /shop-sales: the ShopStock user, reading the sales of the business partner on their
    /// account. Nobody else has one; the administrator and manager read every partner at /reports/desktop-sales.
    /// </summary>
    public const string ShopSalesRoles = "ShopStock";

    /// <summary>
    /// Who can open /stock-in-hand: every role that looks after a warehouse's stock, each scoped to the
    /// warehouses on their own account, plus the manager, who reads it.
    /// </summary>
    public const string StockInHandRoles = "Admin,ShopStock,StockController,DepotController,DispatchOfficer,WashBay,Manager";

    /// <summary>
    /// Who can open /warehouse-stock: the sales rep, reading what the dispatch (DIS…) and CM warehouses
    /// can sell before promising it to a customer. Read only, and not scoped to the warehouses on the
    /// account: a rep sells from all of them. The API reads it through api/stock and api/product, which
    /// every staff role reaches.
    /// </summary>
    public const string WarehouseStockRoles = "Admin,SalesRep";
    public const string UserManagementRoles = "Admin,PodOperator,SalesRep";
    public const string MerchandiserAccountManagementRoles = "Admin,SalesRep";

    /// <summary>
    /// Every role a user account can be holding: the ones an administrator can pick on
    /// the user management page, plus the legacy ones no longer offered there but still
    /// carried by existing accounts.
    /// </summary>
    /// <remarks>
    /// Anything that addresses users <em>by role</em> has to work from this list rather
    /// than a hand-typed one, because a role left out is a set of accounts that cannot be
    /// reached at all — silently, since the send succeeds and simply matches nobody. The
    /// mobile push composer is the case that reached production: its own list of ten
    /// omitted ADR and Sales, so no van sales handset in the field could be sent an alert.
    ///
    /// Ordered field roles first, then the office ones, then the legacy names — the phones
    /// are what a push is for, and a caller rendering this straight into a picker wants
    /// them at the top.
    /// </remarks>
    public static IReadOnlyList<string> AllRoles =>
    [
        Driver,
        PodOperator,
        Operator,
        Merchandiser,
        SalesRep,
        Adr,
        Sales,
        CartVendor,
        TillOperator,
        Manager,
        Cashier,
        StockController,
        DepotController,
        WashBay,
        ProductionOfficer,
        DispatchOfficer,
        DistributionOfficer,
        ShopStock,
        Lab,
        MerchandiserPurchaseOrderViewer,
        Admin,
        User,
        ReadOnly
    ];

    /// <summary>
    /// The roles an administrator may put on a <em>new</em> account — a strict subset of
    /// <see cref="AllRoles"/>, which is every role an account can be found holding.
    /// </summary>
    /// <remarks>
    /// The two lists answer different questions and must not be conflated. Addressing existing
    /// users by role needs <see cref="AllRoles"/>, or the legacy names are unreachable; offering a
    /// role in the create form needs this one, or the API refuses the account. Operator, User and
    /// ReadOnly are the difference: still held, no longer handed out.
    ///
    /// The API owns this list — <c>ApplicationRoles.AssignableRoles</c>, served from
    /// <c>GET /api/user/roles</c> — and the user management page reads it from there, so this copy
    /// is only the fallback for when that call fails; without one a failed lookup would leave the
    /// role picker empty and no account could be created at all. This project takes no reference on
    /// the API project, so the two cannot share the array; <c>UserRoleCatalogueTests</c> pins them
    /// equal instead, which is what keeps the fallback honest.
    /// </remarks>
    public static IReadOnlyList<string> AssignableRoles =>
    [
        Admin,
        Manager,
        Cashier,
        StockController,
        DepotController,
        PodOperator,
        Driver,
        Merchandiser,
        SalesRep,
        MerchandiserPurchaseOrderViewer,
        Lab,
        Adr,
        Sales,
        CartVendor,
        TillOperator,
        WashBay,
        ProductionOfficer,
        DispatchOfficer,
        DistributionOfficer,
        ShopStock
    ];

    /// <summary>
    /// Whether an account in <paramref name="role"/> sells under a business partner and cost centre
    /// set on the account itself, from exactly one warehouse: the van roles and the cart vendor.
    /// </summary>
    /// <remarks>
    /// The web copy of <c>ApplicationRoles.UsesRouteCustomerScope</c>, which is what makes the API
    /// require all three. The user form once named ADR and Sales by hand, so it neither showed the
    /// three fields for a cart vendor nor kept them on save, and every cart vendor it submitted was
    /// refused. <c>UserRoleCatalogueTests</c> pins the two predicates equal for every assignable role.
    /// </remarks>
    public static bool SellsUnderOwnBusinessPartner(string? role) =>
        IsOneOf(role, Adr, Sales, CartVendor);

    /// <summary>
    /// Whether an account in <paramref name="role"/> reads one business partner's sales at /shop-sales,
    /// set on the user form as <c>SalesBusinessPartnerCode</c>. A read grant only: nothing sells under it.
    /// </summary>
    /// <remarks>The web copy of <c>ApplicationRoles.SupportsSalesBusinessPartnerCode</c>.</remarks>
    public static bool SeesAssignedPartnerSales(string? role) =>
        IsOneOf(role, ShopStock);

    /// <summary>
    /// Whether an account in <paramref name="role"/> is a van loaded from a depot, and so also carries
    /// a supplying warehouse, a route and optionally a fiscal device. Not the cart vendor, which sells
    /// from its own warehouse and never drives out of coverage.
    /// </summary>
    /// <remarks>The web copy of <c>ApplicationRoles.RequiresSupplyingWarehouseCode</c>.</remarks>
    public static bool IsDepotLoadedVan(string? role) =>
        IsOneOf(role, Adr, Sales);

    /// <summary>
    /// The extra roles an account whose main role is <paramref name="mainRole"/> may also hold.
    /// </summary>
    /// <remarks>
    /// The web copy of <c>ApplicationRoles.AllowedAdditionalRoles</c>, which the API enforces.
    /// <c>UserRoleCatalogueTests</c> pins the two equal for every assignable role. A cart vendor may
    /// also be a Cashier: the till keeps selling to vendors and the Web opens the cashier pages.
    /// </remarks>
    public static IReadOnlyList<string> AllowedAdditionalRoles(string? mainRole) =>
        IsOneOf(mainRole, CartVendor) ? [Cashier] : [];

    private static bool IsOneOf(string? role, params string[] roles) =>
        !string.IsNullOrWhiteSpace(role) &&
        roles.Contains(role.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="user"/> may read a report across every customer.
    /// </summary>
    /// <remarks>
    /// A sales rep may not. They reach the sales order vs invoice report through the same page as
    /// everyone else, but always for one business partner they have named — so the statement SAP
    /// runs for them carries that partner, and no other customer's orders are fetched at all.
    /// </remarks>
    public static bool CanReadReportsAcrossCustomers(ClaimsPrincipal user) =>
        IsInAnyRole(user, InsightsRoles);

    /// <summary>
    /// Whether <paramref name="user"/> holds any role in <paramref name="roles"/>, a comma-separated
    /// list read the way <c>[Authorize(Roles = ...)]</c> and <c>&lt;AuthorizeView Roles&gt;</c> read it.
    /// For a page that admits a reader its writes refuse — a manager on /invoices — and has to answer
    /// the question in code where no single element can carry an AuthorizeView.
    /// </summary>
    public static bool IsInAnyRole(ClaimsPrincipal user, string roles) =>
        roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(user.IsInRole);

    /// <summary>
    /// Check if a role has admin privileges
    /// </summary>
    public static bool IsAdmin(string role) =>
        string.Equals(role, Admin, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Check if a role can view/create invoices and credit notes
    /// </summary>
    public static bool CanCreateInvoices(string role) =>
        IsAdmin(role) ||
        string.Equals(role, Cashier, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Check if a role can view payments
    /// </summary>
    public static bool CanViewPayments(string role) =>
        IsAdmin(role) ||
        string.Equals(role, Cashier, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Check if a role can create payments
    /// </summary>
    public static bool CanCreatePayments(string role) =>
        IsAdmin(role) ||
        string.Equals(role, Cashier, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Check if a role can view/create sales orders
    /// </summary>
    public static bool CanViewSalesOrders(string role) =>
        IsAdmin(role) ||
        string.Equals(role, Cashier, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, Merchandiser, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, SalesRep, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Check if a role can view settings
    /// </summary>
    public static bool CanViewSettings(string role) =>
        IsAdmin(role);

    /// <summary>
    /// Check if a role can modify settings
    /// </summary>
    public static bool CanModifySettings(string role) =>
        IsAdmin(role);

    /// <summary>
    /// Check if a role can view audit trail
    /// </summary>
    public static bool CanViewAuditTrail(string role) =>
        IsAdmin(role);

    /// <summary>
    /// Check if a role can manage users (create, edit, delete)
    /// </summary>
    public static bool CanManageUsers(string role) =>
        IsAdmin(role);

    /// <summary>
    /// Check if a role can view products
    /// </summary>
    public static bool CanViewProducts(string role) => true;

    /// <summary>
    /// Check if a role can view prices
    /// </summary>
    public static bool CanViewPrices(string role) => true;

    /// <summary>
    /// Check if a role can view inventory transfers
    /// </summary>
    public static bool CanViewInventoryTransfers(string role) =>
        IsAdmin(role) ||
        string.Equals(role, Manager, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, StockController, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, WashBay, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, DepotController, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, ShopStock, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the user form asks for at least one assigned warehouse for <paramref name="role"/>:
    /// the stock roles and the factory floor. The van roles and the cart vendor pick theirs in the
    /// selling-account section instead.
    /// </summary>
    public static bool RequiresWarehouseAssignment(string? role) =>
        string.Equals(role, StockController, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, DepotController, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, ShopStock, StringComparison.OrdinalIgnoreCase) ||
        IsFactoryRole(role);
}
