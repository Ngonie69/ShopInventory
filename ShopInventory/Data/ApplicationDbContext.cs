using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Data;

/// <summary>
/// Application database context for Entity Framework Core with PostgreSQL
/// </summary>
public class ApplicationDbContext : DbContext, IDataProtectionKeyContext
{
  public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
      : base(options)
  {
  }

  public override int SaveChanges()
      => SaveChanges(acceptAllChangesOnSuccess: true);

  public override int SaveChanges(bool acceptAllChangesOnSuccess)
  {
    EnsureApprovedSalesOrdersHaveSapDocNum();
    return base.SaveChanges(acceptAllChangesOnSuccess);
  }

  public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
      => SaveChangesAsync(acceptAllChangesOnSuccess: true, cancellationToken);

  public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
  {
    EnsureApprovedSalesOrdersHaveSapDocNum();
    return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
  }

  private void EnsureApprovedSalesOrdersHaveSapDocNum()
  {
    if (!ChangeTracker.HasChanges())
    {
      return;
    }

    var invalidOrder = ChangeTracker.Entries<SalesOrderEntity>()
        .Where(entry => entry.State is EntityState.Added or EntityState.Modified)
        .Select(entry => entry.Entity)
        .FirstOrDefault(order =>
            order.Status == SalesOrderStatus.Approved
            && order.SAPDocNum.GetValueOrDefault() <= 0);

    if (invalidOrder != null)
    {
      throw new InvalidOperationException(
          $"Sales order {invalidOrder.OrderNumber} cannot be saved as Approved until SAP returns a document number.");
    }
  }

  // Authentication tables
  public DbSet<User> Users { get; set; }
  public DbSet<RefreshToken> RefreshTokens { get; set; }
  public DbSet<PasswordResetToken> PasswordResetTokens { get; set; }
  public DbSet<PasskeyCredential> PasskeyCredentials { get; set; }
  public DbSet<UserPasswordHistoryEntity> UserPasswordHistory { get; set; }

  // Product tables
  public DbSet<ProductEntity> Products { get; set; }
  public DbSet<ProductBatchEntity> ProductBatches { get; set; }

  // Invoice tables
  public DbSet<InvoiceEntity> Invoices { get; set; }
  public DbSet<InvoiceLineEntity> InvoiceLines { get; set; }
  public DbSet<InvoiceLineBatchEntity> InvoiceLineBatches { get; set; }

  // Inventory Transfer tables
  public DbSet<InventoryTransferEntity> InventoryTransfers { get; set; }
  public DbSet<InventoryTransferLineEntity> InventoryTransferLines { get; set; }
  public DbSet<InventoryTransferLineBatchEntity> InventoryTransferLineBatches { get; set; }

  // Item Price tables
  public DbSet<ItemPriceEntity> ItemPrices { get; set; }
  public DbSet<PriceListEntity> PriceLists { get; set; }
  public DbSet<BusinessPartnerPriceProfileEntity> BusinessPartnerPriceProfiles { get; set; }
  public DbSet<BusinessPartnerSpecialPriceEntity> BusinessPartnerSpecialPrices { get; set; }

  // Incoming Payment tables
  public DbSet<IncomingPaymentEntity> IncomingPayments { get; set; }
  public DbSet<IncomingPaymentInvoiceEntity> IncomingPaymentInvoices { get; set; }
  public DbSet<IncomingPaymentCheckEntity> IncomingPaymentChecks { get; set; }
  public DbSet<IncomingPaymentCreditCardEntity> IncomingPaymentCreditCards { get; set; }

  // Notification and Queue tables
  public DbSet<Notification> Notifications { get; set; }
  public DbSet<OfflineQueueItem> OfflineQueueItems { get; set; }
  public DbSet<EmailQueueItem> EmailQueueItems { get; set; }
  public DbSet<SapConnectionLog> SapConnectionLogs { get; set; }
  public DbSet<CacheSyncStateEntity> CacheSyncStates { get; set; }
  public DbSet<BackgroundWorkerClusterStateEntity> BackgroundWorkerClusterStates { get; set; }
  public DbSet<UserNotificationSettings> UserNotificationSettings { get; set; }
  public DbSet<PushDeviceRegistration> PushDeviceRegistrations { get; set; }

  // Webhook tables
  public DbSet<Webhook> Webhooks { get; set; }
  public DbSet<WebhookDelivery> WebhookDeliveries { get; set; }
  public DbSet<WhatsAppWebhookEventEntity> WhatsAppWebhookEvents { get; set; }

  // Payment tables
  public DbSet<PaymentTransaction> PaymentTransactions { get; set; }
  public DbSet<PaymentGatewayConfig> PaymentGatewayConfigs { get; set; }

  // Exception Center tables
  public DbSet<ExceptionCenterIncidentEntity> ExceptionCenterIncidents { get; set; }
  public DbSet<ExceptionCenterItemStateEntity> ExceptionCenterItemStates { get; set; }

  // Audit tables
  public DbSet<AuditLog> AuditLogs { get; set; }

  // Sales Order tables
  public DbSet<SalesOrderEntity> SalesOrders { get; set; }
  public DbSet<SalesOrderLineEntity> SalesOrderLines { get; set; }

  // Route customer tables
  public DbSet<RouteCustomerEntity> RouteCustomers { get; set; }

  // Selling routes — the round a van runs, its territory and its truck
  public DbSet<RouteEntity> Routes { get; set; }

  // The published plan for each round: which areas, on which weekday or cycle week
  public DbSet<RouteStopEntity> RouteStops { get; set; }

  // Retail shops — the business partner, warehouse and cost centre a till sells on
  public DbSet<ShopEntity> Shops { get; set; }

  // One rep's trading day on a route: the departure compliance record
  public DbSet<VanRouteDayEntity> VanRouteDays { get; set; }

  // Every change an Admin made to a trading day's odometer readings, with the rep's own first
  public DbSet<VanRouteDayMileageCorrectionEntity> VanRouteDayMileageCorrections { get; set; }

  // A vending cashier's count at the end of a day, with what the sales said, and its approval
  public DbSet<VendingCashUpEntity> VendingCashUps { get; set; }
  public DbSet<VendingCashUpCurrencyEntity> VendingCashUpCurrencies { get; set; }
  public DbSet<VendingCashUpTenderEntity> VendingCashUpTenders { get; set; }
  public DbSet<VendingCashUpDenominationEntity> VendingCashUpDenominations { get; set; }

  // What the office enters for a truck's day: fuel issued, account sales, the area worked
  public DbSet<VanTruckDayEntryEntity> VanTruckDayEntries { get; set; }
  public DbSet<VanRouteMonthTargetEntity> VanRouteMonthTargets { get; set; }

  // What each shop and vending centre is expected to sell in a month, for the daily sales tracker
  public DbSet<CounterMonthTargetEntity> CounterMonthTargets { get; set; }
  public DbSet<ProductLineMonthTargetEntity> ProductLineMonthTargets { get; set; }
  public DbSet<RepBudgetChainEntity> RepBudgetChains { get; set; }
  public DbSet<RepBudgetStoreEntity> RepBudgetStores { get; set; }
  public DbSet<RepBudgetMonthEntity> RepBudgetMonths { get; set; }

  // The fleet as the telematics provider knows it, and what each tracker can measure
  public DbSet<TelematicsVehicleEntity> TelematicsVehicles { get; set; }

  // What one vehicle did on one trading day, beside what its rep recorded
  public DbSet<VehicleDayRollupEntity> VehicleDayRollups { get; set; }

  // Cold-chain evidence: the readings themselves, kept longer than the provider keeps them
  public DbSet<VehicleTemperatureSampleEntity> VehicleTemperatureSamples { get; set; }

  // Where each vehicle is now — a snapshot, overwritten each poll
  public DbSet<VehicleLiveStatusEntity> VehicleLiveStatuses { get; set; }

  // The weekly pattern of calls: which shops the van is due at on which weekday
  public DbSet<RouteCustomerVisitDayEntity> RouteCustomerVisitDays { get; set; }

  // Van sales customers signing in on the customer ordering app — a subject apart from staff Users
  public DbSet<VanSalesCustomerAccountEntity> VanSalesCustomerAccounts { get; set; }

  public DbSet<VanSalesCustomerOtpEntity> VanSalesCustomerOtps { get; set; }

  public DbSet<VanSalesCustomerRefreshTokenEntity> VanSalesCustomerRefreshTokens { get; set; }

  // Orders van sales customers placed for themselves — the intake, kept apart from SalesOrders
  public DbSet<VanSalesOrderEntity> VanSalesOrders { get; set; }

  public DbSet<VanSalesOrderLineEntity> VanSalesOrderLines { get; set; }

  // Customer handsets, kept apart from PushDeviceRegistrations so staff broadcasts cannot reach them
  public DbSet<VanSalesCustomerDeviceEntity> VanSalesCustomerDevices { get; set; }

  // Purchase Order tables
  public DbSet<PurchaseOrderEntity> PurchaseOrders { get; set; }
  public DbSet<PurchaseOrderLineEntity> PurchaseOrderLines { get; set; }

  // Credit Note tables
  public DbSet<CreditNoteEntity> CreditNotes { get; set; }
  public DbSet<CreditNoteLineEntity> CreditNoteLines { get; set; }
  public DbSet<SapCreditNoteSnapshotEntity> SapCreditNoteSnapshots { get; set; }
  public DbSet<SapCreditNoteLineSnapshotEntity> SapCreditNoteLineSnapshots { get; set; }

  // Quotation tables
  public DbSet<QuotationEntity> Quotations { get; set; }
  public DbSet<QuotationLineEntity> QuotationLines { get; set; }

  // System tables
  public DbSet<ExchangeRateEntity> ExchangeRates { get; set; }
  public DbSet<ExchangeRateObservationEntity> ExchangeRateObservations { get; set; }
  public DbSet<ExchangeRateMonitorAlertEntity> ExchangeRateMonitorAlerts { get; set; }
  public DbSet<ExchangeRateMonitorStateEntity> ExchangeRateMonitorStates { get; set; }
  public DbSet<SystemConfigEntity> SystemConfigs { get; set; }
  public DbSet<BackupEntity> Backups { get; set; }
  public DbSet<ApiRateLimitEntity> ApiRateLimits { get; set; }
  public DbSet<UserPermissionEntity> UserPermissions { get; set; }
  public DbSet<RoleEntity> Roles { get; set; }
  public DbSet<RolePermissionEntity> RolePermissions { get; set; }
  public DbSet<IdempotencyRequestEntity> IdempotencyRequests { get; set; }
  public DbSet<ApprovalStageDefinitionEntity> ApprovalStageDefinitions { get; set; }
  public DbSet<ApprovalTemplateDefinitionEntity> ApprovalTemplateDefinitions { get; set; }
  public DbSet<ApprovalRequestEntity> ApprovalRequests { get; set; }
  public DbSet<ApprovalDecisionEntity> ApprovalDecisions { get; set; }
  public DbSet<PendingInventoryTransferEntity> PendingInventoryTransfers { get; set; }
  public DbSet<PendingTransferRequestEditEntity> PendingTransferRequestEdits { get; set; }
  public DbSet<MarketBreakageEntity> MarketBreakages { get; set; }
  public DbSet<MarketBreakageLineEntity> MarketBreakageLines { get; set; }
  public DbSet<FactoryTransferEntity> FactoryTransfers { get; set; }
  public DbSet<FactoryTransferLineEntity> FactoryTransferLines { get; set; }
  public DbSet<StockWriteOffEntity> StockWriteOffs { get; set; }
  public DbSet<StockWriteOffLineEntity> StockWriteOffLines { get; set; }
  public DbSet<DataProtectionKey> DataProtectionKeys { get; set; }

  // Document Management tables
  public DbSet<DocumentTemplateEntity> DocumentTemplates { get; set; }
  public DbSet<DocumentAttachmentEntity> DocumentAttachments { get; set; }
  public DbSet<DocumentHistoryEntity> DocumentHistory { get; set; }
  public DbSet<DocumentSignatureEntity> DocumentSignatures { get; set; }
  public DbSet<EmailTemplateEntity> EmailTemplates { get; set; }

  // Stock Reservation tables (for desktop app integration)
  public DbSet<StockReservationEntity> StockReservations { get; set; }
  public DbSet<StockReservationLineEntity> StockReservationLines { get; set; }
  public DbSet<StockReservationBatchEntity> StockReservationBatches { get; set; }

  // Invoice Queue for batch posting
  public DbSet<InvoiceQueueEntity> InvoiceQueue { get; set; }

  // Inventory Transfer Queue for batch posting
  public DbSet<InventoryTransferQueueEntity> InventoryTransferQueue { get; set; }

  // Incoming Payment Queue for durable SAP posting
  public DbSet<IncomingPaymentQueueEntity> IncomingPaymentQueue { get; set; }

  // Mobile order post-processing queue for durable price enrichment and notifications
  public DbSet<MobileOrderPostProcessingQueueEntity> MobileOrderPostProcessingQueue { get; set; }

  // Crate tracking tables
  public DbSet<CrateTransactionEntity> CrateTransactions { get; set; }
  public DbSet<CratePodSubmissionEntity> CratePodSubmissions { get; set; }
  public DbSet<CrateGrvEntity> CrateGrvs { get; set; }

  // Merchandiser Product assignments
  public DbSet<MerchandiserProductEntity> MerchandiserProducts { get; set; }

  // Timesheet tables
  public DbSet<TimesheetEntryEntity> TimesheetEntries { get; set; }

  // Desktop offline invoicing tables
  public DbSet<DailyStockSnapshotEntity> DailyStockSnapshots { get; set; }
  public DbSet<DailyStockSnapshotItemEntity> DailyStockSnapshotItems { get; set; }
  public DbSet<DesktopSaleEntity> DesktopSales { get; set; }
  public DbSet<DesktopCreditNoteEntity> DesktopCreditNotes { get; set; }
  public DbSet<DesktopSaleLineEntity> DesktopSaleLines { get; set; }
  public DbSet<DesktopSalePaymentEntity> DesktopSalePayments { get; set; }
  public DbSet<SaleConsolidationEntity> SaleConsolidations { get; set; }
  public DbSet<SaleInvoiceCostEntity> SaleInvoiceCosts { get; set; }
  public DbSet<SaleInvoiceCostLineEntity> SaleInvoiceCostLines { get; set; }
  public DbSet<SaleInvoiceCostStalledReadEntity> SaleInvoiceCostStalledReads { get; set; }
  public DbSet<StockTransferAdjustmentEntity> StockTransferAdjustments { get; set; }
  public DbSet<TransferArrivalNoticeEntity> TransferArrivalNotices { get; set; }

  /// <summary>
  /// Every movement of the stock ledger, append-only. The running figure on a snapshot row says
  /// what is left; this says what moved it, and its unique index is what stops a replayed document
  /// taking the same units twice.
  /// </summary>
  public DbSet<StockMovementEntity> StockMovements { get; set; }

  /// <summary>Where the stock ledger and SAP disagreed, and by how much.</summary>
  public DbSet<StockLedgerDivergenceEntity> StockLedgerDivergences { get; set; }

  /// <summary>How much stock SAP was holding below zero, by day. The outcome measure.</summary>
  public DbSet<NegativeStockObservationEntity> NegativeStockObservations { get; set; }
  public DbSet<DesktopFiscalTransactionEntity> DesktopFiscalTransactions { get; set; }
  public DbSet<SapItemUomMappingEntity> SapItemUomMappings { get; set; }
  public DbSet<SapItemTaxGroupEntity> SapItemTaxGroups { get; set; }
  public DbSet<PodReportCacheEntryEntity> PodReportCacheEntries { get; set; }

  // Item volume reporting
  public DbSet<ItemVolumeConversionEntity> ItemVolumeConversions { get; set; }

  // Product groups a report follows on its own (complimentary lines, a new range, ...)
  public DbSet<ReportProductGroupEntity> ReportProductGroups { get; set; }
  public DbSet<ReportProductGroupMemberEntity> ReportProductGroupMembers { get; set; }

  // Which handset may sign offline on a fiscal device — one chain, one signer.
  public DbSet<FiscalDeviceOfflineLeaseEntity> FiscalDeviceOfflineLeases { get; set; }

  // How far each device's fiscal day has got towards ZIMRA: drained, closed, packaged, submitted.
  public DbSet<FiscalDayStateEntity> FiscalDayStates { get; set; }

  // One incoming payment per business partner per day, and the invoices each one settles.
  public DbSet<DailyIncomingPaymentEntity> DailyIncomingPayments { get; set; }

  /// <summary>One row per running API process, carrying the build it runs. See <see cref="Services.ClusterBuildRegistry"/>.</summary>
  public DbSet<ClusterNodeEntity> ClusterNodes { get; set; }
  public DbSet<DailyIncomingPaymentLineEntity> DailyIncomingPaymentLines { get; set; }

  public DbSet<IncomingPaymentGlMappingEntity> IncomingPaymentGlMappings { get; set; }

  /// <summary>Which partners' till, vending and van sales are fiscalised as a 48 mm receipt rather than A4.</summary>
  public DbSet<BusinessPartnerFiscalPrintFormEntity> BusinessPartnerFiscalPrintForms { get; set; }

  /// <summary>When SAP was down, as the cluster saw it. See <see cref="SapOutageEntity"/>.</summary>
  public DbSet<SapOutageEntity> SapOutages { get; set; }

  // Customers' WhatsApp numbers with their consent, and every document sent to one.
  public DbSet<CustomerWhatsAppContactEntity> CustomerWhatsAppContacts { get; set; }
  public DbSet<CustomerDocumentDeliveryEntity> CustomerDocumentDeliveries { get; set; }

  protected override void OnModelCreating(ModelBuilder modelBuilder)
  {
    base.OnModelCreating(modelBuilder);

    modelBuilder.Entity<DataProtectionKey>(entity =>
    {
      entity.ToTable("DataProtectionKeys");
    });

    modelBuilder.Entity<IdempotencyRequestEntity>(entity =>
    {
      entity.ToTable("IdempotencyRequests");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.Scope, e.IdempotencyKey })
            .IsUnique();

      entity.HasIndex(e => e.ExpiresAtUtc);

      entity.Property(e => e.Scope)
            .IsRequired()
            .HasMaxLength(120);

      entity.Property(e => e.IdempotencyKey)
            .IsRequired()
            .HasMaxLength(200);

      entity.Property(e => e.RequestHash)
            .IsRequired()
            .HasMaxLength(64);

      entity.Property(e => e.Status)
            .HasConversion<string>()
            .HasMaxLength(20);

      entity.Property(e => e.ResponsePayload)
            .HasColumnType("text");
    });

    modelBuilder.Entity<SapItemTaxGroupEntity>(entity =>
    {
      entity.ToTable("SapItemTaxGroups");
      entity.HasKey(e => e.Id);

      // The sale path reads this by item code for the basket in front of it, and the nightly warm
      // upserts on the same key - the uniqueness is what lets two nodes warming at once collapse
      // onto one row rather than double the table.
      entity.HasIndex(e => e.ItemCode)
            .IsUnique();

      entity.Property(e => e.ItemCode)
            .IsRequired()
            .HasMaxLength(100);

      entity.Property(e => e.VatGroup)
            .IsRequired()
            .HasMaxLength(50);

      entity.Property(e => e.HsCode)
            .HasMaxLength(8);
    });

    modelBuilder.Entity<SapItemUomMappingEntity>(entity =>
    {
      entity.ToTable("SapItemUomMappings");
      entity.HasKey(e => e.Id);

      // Approvals read this by the exact pair, and the upsert relies on the uniqueness to let
      // two nodes resolving the same item concurrently collapse onto one row.
      entity.HasIndex(e => new { e.ItemCode, e.RequestedUomCode })
            .IsUnique();

      entity.Property(e => e.ItemCode)
            .IsRequired()
            .HasMaxLength(100);

      entity.Property(e => e.RequestedUomCode)
            .IsRequired()
            .HasMaxLength(50);

      entity.Property(e => e.UoMCode)
            .HasMaxLength(50);
    });

    modelBuilder.Entity<PodReportCacheEntryEntity>(entity =>
    {
      entity.ToTable("PodReportCacheEntries");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.CacheKey)
            .IsUnique();
      entity.HasIndex(e => e.ExpiresAtUtc);

      entity.Property(e => e.FromDate)
            .HasColumnType("date");
      entity.Property(e => e.ToDate)
            .HasColumnType("date");
      entity.Property(e => e.PayloadJson)
            .HasColumnType("jsonb");
    });

    modelBuilder.Entity<ApprovalStageDefinitionEntity>(entity =>
    {
      entity.ToTable("ApprovalStageDefinitions");
      entity.HasIndex(e => e.Name).IsUnique();
      entity.Property(e => e.Name).IsRequired().HasMaxLength(120);
      entity.Property(e => e.Description).HasMaxLength(500);
      entity.Property(e => e.AuthorizerUserIdsJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.AuthorizerRolesJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.WarehouseScope).IsRequired().HasMaxLength(20);
    });

    modelBuilder.Entity<ApprovalTemplateDefinitionEntity>(entity =>
    {
      entity.ToTable("ApprovalTemplateDefinitions");
      entity.HasIndex(e => e.Name).IsUnique();
      entity.HasIndex(e => new { e.DocumentType, e.IsActive, e.Priority });
      entity.Property(e => e.Name).IsRequired().HasMaxLength(120);
      entity.Property(e => e.Description).HasMaxLength(500);
      entity.Property(e => e.DocumentType).IsRequired().HasMaxLength(80);
      entity.Property(e => e.OriginatorUserIdsJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.OriginatorRolesJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.StageIdsJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.FromWarehousesJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.ToWarehousesJson).IsRequired().HasColumnType("text");
    });

    modelBuilder.Entity<ApprovalRequestEntity>(entity =>
    {
      entity.ToTable("ApprovalRequests");
      entity.HasIndex(e => new { e.DocumentType, e.DocumentKey }).IsUnique();
      entity.HasIndex(e => new { e.Status, e.CreatedAtUtc });
      entity.Property(e => e.TemplateName).IsRequired().HasMaxLength(120);
      entity.Property(e => e.DocumentType).IsRequired().HasMaxLength(80);
      entity.Property(e => e.DocumentKey).IsRequired().HasMaxLength(120);
      entity.Property(e => e.DocumentNumber).HasMaxLength(120);
      entity.Property(e => e.OriginatorName).IsRequired().HasMaxLength(150);
      entity.Property(e => e.OriginatorRole).IsRequired().HasMaxLength(50);
      // A transfer can draw from, or deliver to, several warehouses; these hold the codes joined.
      entity.Property(e => e.FromWarehouse).HasMaxLength(400);
      entity.Property(e => e.ToWarehouse).HasMaxLength(400);
      entity.Property(e => e.StageSnapshotsJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.Status).IsRequired().HasMaxLength(40);
      entity.HasMany(e => e.Decisions)
        .WithOne(e => e.ApprovalRequest)
        .HasForeignKey(e => e.ApprovalRequestId)
        .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<ApprovalDecisionEntity>(entity =>
    {
      entity.ToTable("ApprovalDecisions");
      entity.HasIndex(e => new { e.ApprovalRequestId, e.StageId, e.AuthorizerUserId }).IsUnique();
      entity.Property(e => e.StageName).IsRequired().HasMaxLength(120);
      entity.Property(e => e.AuthorizerName).IsRequired().HasMaxLength(150);
      entity.Property(e => e.AuthorizerRole).IsRequired().HasMaxLength(50);
      entity.Property(e => e.Decision).IsRequired().HasMaxLength(30);
      entity.Property(e => e.Remarks).HasMaxLength(1000);
      entity.Property(e => e.WarehouseCodesJson).HasColumnType("text");
    });

    modelBuilder.Entity<PendingInventoryTransferEntity>(entity =>
    {
      entity.ToTable("PendingInventoryTransfers");
      entity.HasIndex(e => e.ClientRequestId).IsUnique().HasFilter("\"ClientRequestId\" IS NOT NULL");
      entity.HasIndex(e => e.DraftNumber).IsUnique().HasFilter("\"DraftNumber\" IS NOT NULL");
      entity.Property(e => e.DraftNumber).HasMaxLength(30);
      entity.Property(e => e.FromWarehouse).IsRequired().HasMaxLength(50);
      entity.Property(e => e.ToWarehouse).IsRequired().HasMaxLength(50);
      entity.Property(e => e.PayloadJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.Status).IsRequired().HasMaxLength(30);
      entity.Property(e => e.CreatedByName).IsRequired().HasMaxLength(150);
      entity.Property(e => e.CreatedByRole).HasMaxLength(50);
      entity.Property(e => e.ClientRequestId).HasMaxLength(200);
      entity.Property(e => e.Comments).HasMaxLength(500);
      entity.Property(e => e.LastError).HasMaxLength(2000);
    });

    // Market breakages: reported from the handset, confirmed at the office into a transfer to returns.
    modelBuilder.Entity<MarketBreakageEntity>(entity =>
    {
      entity.ToTable("MarketBreakages");
      entity.HasIndex(e => e.ClientRequestId).IsUnique();
      entity.HasMany(e => e.Lines)
            .WithOne(l => l.Breakage)
            .HasForeignKey(l => l.BreakageId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<MarketBreakageLineEntity>(entity =>
    {
      entity.ToTable("MarketBreakageLines", t =>
      {
        // A line the rep sent reported something; only a line the office added may report nothing.
        t.HasCheckConstraint("CK_MarketBreakageLines_ReportedQuantity_Positive",
          "\"ReportedQuantity\" > 0 OR (\"ReportedQuantity\" = 0 AND \"AddedByUserId\" IS NOT NULL)");
        t.HasCheckConstraint("CK_MarketBreakageLines_ConfirmedQuantity_NonNegative", "\"ConfirmedQuantity\" IS NULL OR \"ConfirmedQuantity\" >= 0");
      });
    });

    // Factory transfers: production and dispatch hand stock to each other through the holding warehouse.
    modelBuilder.Entity<FactoryTransferEntity>(entity =>
    {
      entity.ToTable("FactoryTransfers");
      entity.HasIndex(e => e.ClientRequestId).IsUnique();
      entity.HasMany(e => e.Lines)
            .WithOne(l => l.Transfer)
            .HasForeignKey(l => l.TransferId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<FactoryTransferLineEntity>(entity =>
    {
      entity.ToTable("FactoryTransferLines", t =>
      {
        t.HasCheckConstraint("CK_FactoryTransferLines_Quantity_Positive", "\"Quantity\" > 0");
        t.HasCheckConstraint("CK_FactoryTransferLines_AcceptedQuantity_InRange",
          "\"AcceptedQuantity\" IS NULL OR (\"AcceptedQuantity\" >= 0 AND \"AcceptedQuantity\" <= \"Quantity\")");
      });
    });

    // Stock write-offs: counted at a warehouse, issued out of SAP as a goods issue.
    modelBuilder.Entity<StockWriteOffEntity>(entity =>
    {
      entity.ToTable("StockWriteOffs");
      entity.HasIndex(e => e.ClientRequestId).IsUnique();
      entity.HasMany(e => e.Lines)
            .WithOne(l => l.WriteOff)
            .HasForeignKey(l => l.WriteOffId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<StockWriteOffLineEntity>(entity =>
    {
      entity.ToTable("StockWriteOffLines", t =>
      {
        t.HasCheckConstraint("CK_StockWriteOffLines_Quantity_Positive", "\"Quantity\" > 0");
      });
    });

    modelBuilder.Entity<PendingTransferRequestEditEntity>(entity =>
    {
      entity.ToTable("PendingTransferRequestEdits");
      entity.Property(e => e.FromWarehouse).IsRequired().HasMaxLength(50);
      entity.Property(e => e.ToWarehouse).IsRequired().HasMaxLength(50);
      entity.Property(e => e.ProposedLinesJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.OriginalLinesJson).IsRequired().HasColumnType("text");
      entity.Property(e => e.Status).IsRequired().HasMaxLength(30);
      entity.Property(e => e.CreatedByName).IsRequired().HasMaxLength(150);
      entity.Property(e => e.CreatedByRole).HasMaxLength(50);
      entity.Property(e => e.Reason).HasMaxLength(500);
      entity.Property(e => e.LastError).HasMaxLength(2000);
    });

    // User configuration
    modelBuilder.Entity<User>(entity =>
    {
      entity.ToTable("Users");

      entity.HasIndex(u => u.Username)
                .IsUnique();

      entity.HasIndex(u => u.Email)
                .IsUnique();

      // One handset per fiscal device, enforced by the database rather than by whoever saves last.
      //
      // A device is a single hash-chained receipt sequence. Two handsets holding the same id both sign a
      // different receipt as number N, and FDMS refuses the entire fiscal day when the file is uploaded —
      // after every customer has gone home with a printed receipt. The application already checks this on
      // create and on update, but it is a read followed by a write with nothing in between, so two
      // administrators saving at once still get through.
      entity.HasIndex(u => u.FiscalDeviceId)
                .IsUnique()
                .HasFilter("\"FiscalDeviceId\" IS NOT NULL");

      entity.Property(u => u.Username)
                .IsRequired()
                .HasMaxLength(50);

      entity.Property(u => u.Email)
                .HasMaxLength(255);

      entity.Property(u => u.PasswordHash)
                .IsRequired()
                .HasMaxLength(255);

      entity.Property(u => u.Role)
                .IsRequired()
                .HasMaxLength(50);

      entity.Property(u => u.AssignedWarehouseCodes)
                .HasMaxLength(500);

      entity.Property(u => u.AssignedBusinessPartnerCode)
                .HasMaxLength(100);

      entity.Property(u => u.AssignedCostCentreCode)
                .HasMaxLength(50);

      entity.Property(u => u.SupplyingWarehouseCode)
                .HasMaxLength(50);

      // Restrict, not cascade: deleting a route must not take the van's account with it, and being
      // asked to reassign the van first is the right prompt.
      entity.HasOne(u => u.Route)
                .WithMany()
                .HasForeignKey(u => u.RouteId)
                .OnDelete(DeleteBehavior.Restrict);

      // Restrict for the same reason as the route above, and one more: the shop is where a till
      // operator's business partner and warehouse come from, so an account left pointing at nothing
      // could not ring up a sale. Deleting a shop with operators on it should be refused, not
      // silently disarm their accounts.
      entity.HasOne(u => u.Shop)
                .WithMany(s => s.Users)
                .HasForeignKey(u => u.ShopId)
                .OnDelete(DeleteBehavior.Restrict);

      entity.HasIndex(u => u.ShopId);

      entity.Ignore(u => u.AssignedWarehouseCode);
    });

    modelBuilder.Entity<RouteCustomerEntity>(entity =>
    {
      entity.ToTable("RouteCustomers");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.AssignedBusinessPartnerCode);
      entity.HasIndex(e => new { e.AssignedBusinessPartnerCode, e.IsActive });
      entity.HasIndex(e => new { e.AssignedBusinessPartnerCode, e.Code })
            .IsUnique();

      entity.Property(e => e.AssignedBusinessPartnerCode)
            .IsRequired()
            .HasMaxLength(100);

      entity.Property(e => e.Code)
            .IsRequired()
            .HasMaxLength(50);

      entity.Property(e => e.Name)
            .IsRequired()
            .HasMaxLength(200);

      entity.Property(e => e.Phone)
            .HasMaxLength(50);

      entity.Property(e => e.Email)
            .HasMaxLength(255);

      entity.Property(e => e.Address)
            .HasMaxLength(500);

      entity.Property(e => e.VatNumber)
            .HasMaxLength(100);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // Documents outlive the account that uploaded, generated, signed or authored them. Without
    // SET NULL the database refuses to delete any user who ever uploaded a POD or emailed a document.
    modelBuilder.Entity<DocumentAttachmentEntity>()
      .HasOne(e => e.UploadedByUser)
      .WithMany()
      .HasForeignKey(e => e.UploadedByUserId)
      .OnDelete(DeleteBehavior.SetNull);

    modelBuilder.Entity<DocumentHistoryEntity>()
      .HasOne(e => e.GeneratedByUser)
      .WithMany()
      .HasForeignKey(e => e.GeneratedByUserId)
      .OnDelete(DeleteBehavior.SetNull);

    modelBuilder.Entity<DocumentSignatureEntity>()
      .HasOne(e => e.User)
      .WithMany()
      .HasForeignKey(e => e.UserId)
      .OnDelete(DeleteBehavior.SetNull);

    modelBuilder.Entity<DocumentTemplateEntity>()
      .HasOne(e => e.CreatedByUser)
      .WithMany()
      .HasForeignKey(e => e.CreatedByUserId)
      .OnDelete(DeleteBehavior.SetNull);

    // RefreshToken configuration
    modelBuilder.Entity<RefreshToken>(entity =>
    {
      entity.ToTable("RefreshTokens");

      entity.HasIndex(rt => rt.TokenHash)
                .IsUnique();

      entity.Property(rt => rt.TokenHash)
            .IsRequired()
            .HasMaxLength(128);

      entity.Property(rt => rt.ReplacedByTokenHash)
            .HasMaxLength(128);

      entity.HasOne(rt => rt.User)
                .WithMany(u => u.RefreshTokens)
                .HasForeignKey(rt => rt.UserId)
                .OnDelete(DeleteBehavior.Cascade);
    });

    // PasswordResetToken configuration
    modelBuilder.Entity<PasswordResetToken>(entity =>
    {
      entity.ToTable("PasswordResetTokens");

      entity.HasIndex(prt => prt.TokenHash)
                .IsUnique();

      entity.HasIndex(prt => prt.ExpiresAt);

      entity.Property(prt => prt.TokenHash)
                .IsRequired()
                .HasMaxLength(128);

      entity.HasOne(prt => prt.User)
                .WithMany(u => u.PasswordResetTokens)
                .HasForeignKey(prt => prt.UserId)
                .OnDelete(DeleteBehavior.Cascade);
    });

    // A staff account's replaced passwords, newest first by ReplacedAt
    modelBuilder.Entity<UserPasswordHistoryEntity>(entity =>
    {
      entity.ToTable("UserPasswordHistory");

      entity.HasIndex(history => new { history.UserId, history.ReplacedAt });

      entity.HasOne(history => history.User)
                .WithMany()
                .HasForeignKey(history => history.UserId)
                .OnDelete(DeleteBehavior.Cascade);
    });

    // Passkey credential configuration
    modelBuilder.Entity<PasskeyCredential>(entity =>
    {
      entity.ToTable("PasskeyCredentials");

      entity.HasIndex(pc => pc.CredentialId)
                .IsUnique();

      entity.HasIndex(pc => pc.UserId);

      entity.Property(pc => pc.CredentialId)
                .IsRequired()
                .HasMaxLength(512);

      entity.Property(pc => pc.FriendlyName)
                .IsRequired()
                .HasMaxLength(128);

      entity.Property(pc => pc.AaGuid)
                .HasMaxLength(64);

      entity.Property(pc => pc.AttestationFormat)
                .HasMaxLength(255);

      entity.Property(pc => pc.AuthenticatorTransports)
                .HasMaxLength(256);

      entity.HasOne(pc => pc.User)
                .WithMany(u => u.Passkeys)
                .HasForeignKey(pc => pc.UserId)
                .OnDelete(DeleteBehavior.Cascade);
    });

    // Product configuration with CHECK constraints to prevent negative quantities
    modelBuilder.Entity<ProductEntity>(entity =>
    {
      entity.HasIndex(p => p.ItemCode)
                .IsUnique();

      entity.HasIndex(p => p.BarCode);

      entity.HasMany(p => p.Batches)
                .WithOne(b => b.Product)
                .HasForeignKey(b => b.ProductId)
                .OnDelete(DeleteBehavior.Cascade);

      entity.HasMany(p => p.Prices)
                .WithOne(pr => pr.Product)
                .HasForeignKey(pr => pr.ProductId)
                .OnDelete(DeleteBehavior.SetNull);

      // CHECK constraints to prevent negative quantities - CRITICAL for stock variance prevention
      entity.ToTable(t =>
          {
            t.HasCheckConstraint("CK_Products_QuantityOnStock_NonNegative", "\"QuantityOnStock\" >= 0");
            t.HasCheckConstraint("CK_Products_QuantityOrderedFromVendors_NonNegative", "\"QuantityOrderedFromVendors\" >= 0");
            t.HasCheckConstraint("CK_Products_QuantityOrderedByCustomers_NonNegative", "\"QuantityOrderedByCustomers\" >= 0");
          });
    });

    // Product Batch configuration with CHECK constraint
    modelBuilder.Entity<ProductBatchEntity>(entity =>
    {
      entity.HasIndex(b => new { b.ProductId, b.BatchNumber })
                .IsUnique();

      entity.HasIndex(b => b.BatchNumber);

      // CHECK constraint to prevent negative batch quantities
      entity.ToTable(t => t.HasCheckConstraint("CK_ProductBatches_Quantity_NonNegative", "\"Quantity\" >= 0"));
    });

    // Invoice configuration
    modelBuilder.Entity<InvoiceEntity>(entity =>
    {
      entity.HasIndex(i => i.SAPDocEntry);
      entity.HasIndex(i => i.SAPDocNum);
      entity.HasIndex(i => i.CardCode);
      entity.HasIndex(i => i.DocDate);
      entity.HasIndex(i => i.Status);
      entity.HasIndex(i => new { i.CardCode, i.Status, i.DocDate });

      entity.HasMany(i => i.DocumentLines)
                .WithOne(l => l.Invoice)
                .HasForeignKey(l => l.InvoiceId)
                .OnDelete(DeleteBehavior.Cascade);

      // CHECK constraints for invoice amounts
      entity.ToTable(t =>
          {
            t.HasCheckConstraint("CK_Invoices_DocTotal_NonNegative", "\"DocTotal\" >= 0");
            t.HasCheckConstraint("CK_Invoices_VatSum_NonNegative", "\"VatSum\" >= 0");
          });
    });

    // Invoice Line configuration with CHECK constraints
    modelBuilder.Entity<InvoiceLineEntity>(entity =>
    {
      entity.HasIndex(l => l.ItemCode);

      entity.HasOne(l => l.Product)
                .WithMany(p => p.InvoiceLines)
                .HasForeignKey(l => l.ProductId)
                .OnDelete(DeleteBehavior.SetNull);

      entity.HasMany(l => l.BatchNumbers)
                .WithOne(b => b.InvoiceLine)
                .HasForeignKey(b => b.InvoiceLineId)
                .OnDelete(DeleteBehavior.Cascade);

      // CHECK constraints to prevent negative quantities and prices
      entity.ToTable(t =>
          {
            t.HasCheckConstraint("CK_InvoiceLines_Quantity_Positive", "\"Quantity\" > 0");
            t.HasCheckConstraint("CK_InvoiceLines_UnitPrice_NonNegative", "\"UnitPrice\" >= 0");
            t.HasCheckConstraint("CK_InvoiceLines_LineTotal_NonNegative", "\"LineTotal\" >= 0");
            t.HasCheckConstraint("CK_InvoiceLines_DiscountPercent_Valid", "\"DiscountPercent\" >= 0 AND \"DiscountPercent\" <= 100");
          });
    });

    // Invoice Line Batch configuration with CHECK constraint
    modelBuilder.Entity<InvoiceLineBatchEntity>(entity =>
    {
      // CHECK constraint to prevent negative batch quantities
      entity.ToTable(t => t.HasCheckConstraint("CK_InvoiceLineBatches_Quantity_Positive", "\"Quantity\" > 0"));
    });

    // Inventory Transfer configuration
    modelBuilder.Entity<InventoryTransferEntity>(entity =>
    {
      entity.HasIndex(t => t.SAPDocEntry);
      entity.HasIndex(t => t.SAPDocNum);
      entity.HasIndex(t => t.DocDate);
      entity.HasIndex(t => t.Status);

      entity.HasMany(t => t.StockTransferLines)
                .WithOne(l => l.InventoryTransfer)
                .HasForeignKey(l => l.InventoryTransferId)
                .OnDelete(DeleteBehavior.Cascade);
    });

    // Inventory Transfer Line configuration with CHECK constraint
    modelBuilder.Entity<InventoryTransferLineEntity>(entity =>
    {
      entity.HasIndex(l => l.ItemCode);

      entity.HasOne(l => l.Product)
                .WithMany(p => p.TransferLines)
                .HasForeignKey(l => l.ProductId)
                .OnDelete(DeleteBehavior.SetNull);

      entity.HasMany(l => l.BatchNumbers)
                .WithOne(b => b.InventoryTransferLine)
                .HasForeignKey(b => b.InventoryTransferLineId)
                .OnDelete(DeleteBehavior.Cascade);

      // CHECK constraint to prevent negative transfer quantities
      entity.ToTable(t => t.HasCheckConstraint("CK_InventoryTransferLines_Quantity_Positive", "\"Quantity\" > 0"));
    });

    // Inventory Transfer Line Batch configuration with CHECK constraint
    modelBuilder.Entity<InventoryTransferLineBatchEntity>(entity =>
    {
      // CHECK constraint to prevent negative batch quantities
      entity.ToTable(t => t.HasCheckConstraint("CK_InventoryTransferLineBatches_Quantity_Positive", "\"Quantity\" > 0"));
    });

    // Item Price configuration with CHECK constraint
    modelBuilder.Entity<ItemPriceEntity>(entity =>
    {
      entity.HasIndex(p => new { p.ItemCode, p.PriceList })
                .IsUnique();

      entity.HasIndex(p => p.ItemCode);
      entity.HasIndex(p => p.PriceList);

      // CHECK constraint to prevent negative prices
      entity.ToTable(t => t.HasCheckConstraint("CK_ItemPrices_Price_NonNegative", "\"Price\" >= 0"));
    });

    // Price List configuration
    modelBuilder.Entity<PriceListEntity>(entity =>
    {
      entity.HasIndex(p => p.ListNum).IsUnique();
      entity.HasIndex(p => p.IsActive);
    });

    modelBuilder.Entity<BusinessPartnerPriceProfileEntity>(entity =>
    {
      entity.HasIndex(p => p.CardCode).IsUnique();
      entity.HasIndex(p => p.PriceListNum);
      entity.HasIndex(p => p.IsActive);
    });

    modelBuilder.Entity<BusinessPartnerSpecialPriceEntity>(entity =>
    {
      entity.HasIndex(p => new { p.CardCode, p.ItemCode }).IsUnique();
      entity.HasIndex(p => p.CardCode);
      entity.HasIndex(p => p.ItemCode);
      entity.HasIndex(p => p.IsActive);

      entity.ToTable(t => t.HasCheckConstraint("CK_BusinessPartnerSpecialPrices_Price_NonNegative", "\"Price\" >= 0"));
    });

    // Incoming Payment configuration with CHECK constraints
    modelBuilder.Entity<IncomingPaymentEntity>(entity =>
    {
      entity.HasIndex(p => p.SAPDocEntry);
      entity.HasIndex(p => p.SAPDocNum);
      entity.HasIndex(p => p.CardCode);
      entity.HasIndex(p => p.DocDate);
      entity.HasIndex(p => p.Status);
      entity.HasIndex(p => new { p.CardCode, p.Status, p.DocDate });

      entity.HasMany(p => p.PaymentInvoices)
                .WithOne(i => i.IncomingPayment)
                .HasForeignKey(i => i.IncomingPaymentId)
                .OnDelete(DeleteBehavior.Cascade);

      entity.HasMany(p => p.PaymentChecks)
                .WithOne(c => c.IncomingPayment)
                .HasForeignKey(c => c.IncomingPaymentId)
                .OnDelete(DeleteBehavior.Cascade);

      entity.HasMany(p => p.PaymentCreditCards)
                .WithOne(cc => cc.IncomingPayment)
                .HasForeignKey(cc => cc.IncomingPaymentId)
                .OnDelete(DeleteBehavior.Cascade);

      // CHECK constraints to prevent negative payment amounts
      entity.ToTable(t =>
          {
            t.HasCheckConstraint("CK_IncomingPayments_CashSum_NonNegative", "\"CashSum\" >= 0");
            t.HasCheckConstraint("CK_IncomingPayments_CheckSum_NonNegative", "\"CheckSum\" >= 0");
            t.HasCheckConstraint("CK_IncomingPayments_TransferSum_NonNegative", "\"TransferSum\" >= 0");
            t.HasCheckConstraint("CK_IncomingPayments_CreditSum_NonNegative", "\"CreditSum\" >= 0");
            t.HasCheckConstraint("CK_IncomingPayments_DocTotal_NonNegative", "\"DocTotal\" >= 0");
          });
    });

    // Incoming Payment Invoice configuration with CHECK constraint
    modelBuilder.Entity<IncomingPaymentInvoiceEntity>(entity =>
    {
      entity.HasOne(pi => pi.Invoice)
                .WithMany(i => i.PaymentInvoices)
                .HasForeignKey(pi => pi.InvoiceId)
                .OnDelete(DeleteBehavior.SetNull);

      // CHECK constraint to prevent negative applied amounts
      entity.ToTable(t => t.HasCheckConstraint("CK_IncomingPaymentInvoices_SumApplied_NonNegative", "\"SumApplied\" >= 0"));
    });

    // Incoming Payment Check configuration with CHECK constraint
    modelBuilder.Entity<IncomingPaymentCheckEntity>(entity =>
    {
      // CHECK constraint to prevent negative check amounts
      entity.ToTable(t => t.HasCheckConstraint("CK_IncomingPaymentChecks_CheckSum_NonNegative", "\"CheckSum\" >= 0"));
    });

    // Incoming Payment Credit Card configuration with CHECK constraint
    modelBuilder.Entity<IncomingPaymentCreditCardEntity>(entity =>
    {
      // CHECK constraint to prevent negative credit amounts
      entity.ToTable(t => t.HasCheckConstraint("CK_IncomingPaymentCreditCards_CreditSum_NonNegative", "\"CreditSum\" >= 0"));
    });

    // Notification configuration
    modelBuilder.Entity<Notification>(entity =>
    {
      entity.ToTable("Notifications");
      entity.HasKey(n => n.Id);

      entity.HasIndex(n => n.UserId);
      entity.HasIndex(n => n.TargetUsername);
      entity.HasIndex(n => n.TargetRole);
      entity.HasIndex(n => n.IsRead);
      entity.HasIndex(n => n.CreatedAt);
      entity.HasIndex(n => n.Category);

      entity.HasOne(n => n.User)
                  .WithMany()
                  .HasForeignKey(n => n.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
    });

    // Offline Queue configuration
    modelBuilder.Entity<OfflineQueueItem>(entity =>
    {
      entity.ToTable("OfflineQueueItems");
      entity.HasKey(q => q.Id);

      entity.HasIndex(q => q.Status);
      entity.HasIndex(q => q.TransactionType);
      entity.HasIndex(q => q.CreatedAt);
      entity.HasIndex(q => q.NextRetryAt);
      entity.HasIndex(q => q.Priority);
    });

    // Email Queue configuration
    modelBuilder.Entity<EmailQueueItem>(entity =>
    {
      entity.ToTable("EmailQueueItems");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.Status);
      entity.HasIndex(e => e.CreatedAt);
    });

    // SAP Connection Log configuration
    modelBuilder.Entity<SapConnectionLog>(entity =>
    {
      entity.ToTable("SapConnectionLogs");
      entity.HasKey(l => l.Id);

      entity.HasIndex(l => l.CheckedAt);
      entity.HasIndex(l => l.IsSuccess);
    });

    modelBuilder.Entity<CacheSyncStateEntity>(entity =>
    {
      entity.ToTable("CacheSyncStates");
      entity.HasKey(c => c.CacheKey);

      entity.Property(c => c.CacheKey)
                  .HasMaxLength(100);

      entity.Property(c => c.DisplayName)
                  .IsRequired()
                  .HasMaxLength(100);

      entity.Property(c => c.LastError)
                  .HasMaxLength(1000);

      entity.HasIndex(c => c.LastSyncedAt);
      entity.HasIndex(c => c.LastErrorAt);
    });

    modelBuilder.Entity<BackgroundWorkerClusterStateEntity>(entity =>
    {
      entity.ToTable("BackgroundWorkerClusterStates");
      entity.HasKey(state => new { state.WorkerName, state.InstanceId });

      entity.Property(state => state.WorkerName)
                  .IsRequired()
                  .HasMaxLength(100);

      entity.Property(state => state.InstanceId)
                  .IsRequired()
                  .HasMaxLength(100);

      entity.Property(state => state.MachineName)
                  .IsRequired()
                  .HasMaxLength(100);

      entity.Property(state => state.Mode)
                  .IsRequired()
                  .HasMaxLength(32);

      entity.Property(state => state.LastError)
                  .HasMaxLength(2000);

      entity.HasIndex(state => state.LastHeartbeatUtc);
      entity.HasIndex(state => new { state.WorkerName, state.Mode, state.LastHeartbeatUtc });
    });

    // User Notification Settings configuration
    modelBuilder.Entity<UserNotificationSettings>(entity =>
    {
      entity.ToTable("UserNotificationSettings");
      entity.HasKey(s => s.UserId);

      entity.HasOne(s => s.User)
                  .WithOne()
                  .HasForeignKey<UserNotificationSettings>(s => s.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
    });

    // Push Device Registration configuration
    modelBuilder.Entity<PushDeviceRegistration>(entity =>
    {
      entity.ToTable("PushDeviceRegistrations");
      entity.HasKey(d => d.Id);

      entity.HasIndex(d => d.UserId);
      entity.HasIndex(d => d.DeviceToken).IsUnique();
      entity.HasIndex(d => d.IsRevoked);

      entity.HasOne(d => d.User)
                  .WithMany()
                  .HasForeignKey(d => d.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
    });

    // Webhook configuration
    modelBuilder.Entity<Webhook>(entity =>
    {
      entity.ToTable("Webhooks");
      entity.HasKey(w => w.Id);

      entity.HasIndex(w => w.IsActive);
      entity.HasIndex(w => w.Name);

      entity.Property(w => w.Name)
                  .IsRequired()
                  .HasMaxLength(100);

      entity.Property(w => w.Url)
                  .IsRequired()
                  .HasMaxLength(500);

      entity.Property(w => w.Events)
                  .IsRequired()
                  .HasMaxLength(500);
    });

    // Webhook Delivery configuration
    modelBuilder.Entity<WebhookDelivery>(entity =>
    {
      entity.ToTable("WebhookDeliveries");
      entity.HasKey(d => d.Id);

      entity.HasIndex(d => d.CreatedAt);
      entity.HasIndex(d => d.IsSuccess);

      entity.HasOne(d => d.Webhook)
                  .WithMany()
                  .HasForeignKey(d => d.WebhookId)
                  .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<WhatsAppWebhookEventEntity>(entity =>
    {
      entity.ToTable("WhatsAppWebhookEvents");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.IdempotencyKey)
                  .IsUnique();
      entity.HasIndex(e => e.ReceivedAtUtc);
      entity.HasIndex(e => e.OccurredAtUtc);
      entity.HasIndex(e => e.EventType);
      entity.HasIndex(e => e.MessageId);
      entity.HasIndex(e => e.SessionName);
      entity.HasIndex(e => e.ChatId);
      entity.HasIndex(e => e.DeliveryId);

      entity.Property(e => e.IdempotencyKey)
                  .HasMaxLength(255);

      entity.Property(e => e.DeliveryId)
                  .HasMaxLength(120);

      entity.Property(e => e.EventType)
                  .IsRequired()
                  .HasMaxLength(100);

      entity.Property(e => e.SessionName)
                  .HasMaxLength(120);

      entity.Property(e => e.MessageId)
                  .HasMaxLength(200);

      entity.Property(e => e.ChatId)
                  .HasMaxLength(160);

      entity.Property(e => e.SenderNumber)
                  .HasMaxLength(120);

      entity.Property(e => e.SenderDisplayName)
                  .HasMaxLength(160);

      entity.Property(e => e.MessageType)
                  .HasMaxLength(50);

      entity.Property(e => e.Direction)
                  .IsRequired()
                  .HasMaxLength(20);

      entity.Property(e => e.Status)
                  .HasMaxLength(40);

      entity.Property(e => e.SourcePath)
                  .HasMaxLength(120);

      entity.Property(e => e.TextBody)
                  .HasColumnType("text");

      entity.Property(e => e.RawPayload)
                  .IsRequired()
                  .HasColumnType("text");
    });

    // Payment Transaction configuration
    modelBuilder.Entity<PaymentTransaction>(entity =>
    {
      entity.ToTable("PaymentTransactions");
      entity.HasKey(p => p.Id);

      entity.HasIndex(p => p.ExternalTransactionId);
      entity.HasIndex(p => p.Status);
      entity.HasIndex(p => p.Provider);
      entity.HasIndex(p => p.CreatedAt);
      entity.HasIndex(p => p.CustomerCode);

      entity.Property(p => p.Provider)
                  .IsRequired()
                  .HasMaxLength(50);

      entity.Property(p => p.Amount)
                  .HasPrecision(18, 2);

      entity.Property(p => p.Status)
                  .IsRequired()
                  .HasMaxLength(20);
    });

    // Payment Gateway Config configuration
    modelBuilder.Entity<PaymentGatewayConfig>(entity =>
    {
      entity.ToTable("PaymentGatewayConfigs");
      entity.HasKey(c => c.Id);

      entity.HasIndex(c => c.Provider).IsUnique();

      entity.Property(c => c.Provider)
                  .IsRequired()
                  .HasMaxLength(50);
    });

    modelBuilder.Entity<ExceptionCenterIncidentEntity>(entity =>
    {
      entity.ToTable("ExceptionCenterIncidents");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.Source);
      entity.HasIndex(e => e.Status);
      entity.HasIndex(e => e.Provider);
      entity.HasIndex(e => e.CreatedAtUtc);

      entity.Property(e => e.Source)
                  .IsRequired()
                  .HasMaxLength(100);

      entity.Property(e => e.Category)
                  .IsRequired()
                  .HasMaxLength(100);

      entity.Property(e => e.Title)
                  .IsRequired()
                  .HasMaxLength(200);

      entity.Property(e => e.Reference)
                  .IsRequired()
                  .HasMaxLength(200);

      entity.Property(e => e.Status)
                  .IsRequired()
                  .HasMaxLength(50);

      entity.Property(e => e.SourceSystem)
                  .HasMaxLength(50);

      entity.Property(e => e.Provider)
                  .HasMaxLength(50);

      entity.Property(e => e.LastError)
                  .HasMaxLength(2000);
    });

    modelBuilder.Entity<ExceptionCenterItemStateEntity>(entity =>
    {
      entity.ToTable("ExceptionCenterItemStates");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.Source)
                  .IsRequired()
                  .HasMaxLength(100);

      entity.Property(e => e.ItemKey)
                  .HasMaxLength(100);

      entity.Property(e => e.AcknowledgedByUsername)
                  .HasMaxLength(50);

      entity.Property(e => e.AssignedToUsername)
                  .HasMaxLength(50);
    });

    // Audit Log configuration
    modelBuilder.Entity<AuditLog>(entity =>
    {
      entity.ToTable("AuditLogs");
      entity.HasKey(a => a.Id);

      entity.HasIndex(a => a.UserId);
      entity.HasIndex(a => a.Username);
      entity.HasIndex(a => a.Action);
      entity.HasIndex(a => a.EntityType);
      entity.HasIndex(a => a.Timestamp);
      entity.HasIndex(a => a.IsSuccess);
    });

    // Sales Order configuration
    modelBuilder.Entity<SalesOrderEntity>(entity =>
    {
      entity.ToTable("SalesOrders");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.OrderNumber).IsUnique();
      entity.HasIndex(e => e.ClientRequestId).IsUnique();
      entity.HasIndex(e => e.CardCode);
      entity.HasIndex(e => e.Status);
      entity.HasIndex(e => e.OrderDate);
      entity.HasIndex(e => e.SAPDocEntry);
      entity.HasIndex(e => new { e.CardCode, e.Status, e.OrderDate });
      entity.HasIndex(e => new { e.RouteCustomerId, e.OrderDate });
      entity.HasIndex(e => e.RouteCustomerCode);
      // Read by the approval post job on every pass; only orders waiting for their post are in it.
      entity.HasIndex(e => e.SapPostRequestedAt).HasFilter("\"SapPostRequestedAt\" IS NOT NULL");

      entity.HasMany(e => e.Lines)
            .WithOne(l => l.SalesOrder)
            .HasForeignKey(l => l.SalesOrderId)
            .OnDelete(DeleteBehavior.Cascade);

      // SetNull for the same reason as on DesktopSales: a deleted route customer loses its link, not
      // the orders it placed.
      entity.HasOne(e => e.RouteCustomer)
            .WithMany()
            .HasForeignKey(e => e.RouteCustomerId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasOne(e => e.Invoice)
            .WithMany()
            .HasForeignKey(e => e.InvoiceId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasOne(e => e.ApprovedByUser)
            .WithMany()
            .HasForeignKey(e => e.ApprovedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // Sales Order Line configuration
    modelBuilder.Entity<SalesOrderLineEntity>(entity =>
    {
      entity.ToTable("SalesOrderLines");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.ItemCode);

      entity.HasOne(e => e.Product)
            .WithMany()
            .HasForeignKey(e => e.ProductId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // Purchase Order configuration
    modelBuilder.Entity<PurchaseOrderEntity>(entity =>
    {
      entity.ToTable("PurchaseOrders");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.OrderNumber).IsUnique();
      entity.HasIndex(e => e.CardCode);
      entity.HasIndex(e => e.Status);
      entity.HasIndex(e => e.OrderDate);
      entity.HasIndex(e => e.SAPDocEntry);
      entity.HasIndex(e => new { e.CardCode, e.Status, e.OrderDate });

      entity.HasMany(e => e.Lines)
            .WithOne(l => l.PurchaseOrder)
            .HasForeignKey(l => l.PurchaseOrderId)
            .OnDelete(DeleteBehavior.Cascade);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasOne(e => e.ApprovedByUser)
            .WithMany()
            .HasForeignKey(e => e.ApprovedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // Purchase Order Line configuration
    modelBuilder.Entity<PurchaseOrderLineEntity>(entity =>
    {
      entity.ToTable("PurchaseOrderLines");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.ItemCode);

      entity.HasOne(e => e.Product)
            .WithMany()
            .HasForeignKey(e => e.ProductId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // Credit Note configuration
    modelBuilder.Entity<CreditNoteEntity>(entity =>
    {
      entity.ToTable("CreditNotes");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.CreditNoteNumber).IsUnique();
      entity.HasIndex(e => e.CardCode);
      entity.HasIndex(e => e.Status);
      entity.HasIndex(e => e.CreditNoteDate);
      entity.HasIndex(e => e.SAPDocEntry);
      entity.HasIndex(e => new { e.CardCode, e.Status, e.CreditNoteDate });

      entity.HasMany(e => e.Lines)
            .WithOne(l => l.CreditNote)
            .HasForeignKey(l => l.CreditNoteId)
            .OnDelete(DeleteBehavior.Cascade);

      entity.HasOne(e => e.OriginalInvoice)
            .WithMany()
            .HasForeignKey(e => e.OriginalInvoiceId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasOne(e => e.ApprovedByUser)
            .WithMany()
            .HasForeignKey(e => e.ApprovedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // Credit Note Line configuration
    modelBuilder.Entity<CreditNoteLineEntity>(entity =>
    {
      entity.ToTable("CreditNoteLines");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.ItemCode);

      entity.HasOne(e => e.Product)
            .WithMany()
            .HasForeignKey(e => e.ProductId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    modelBuilder.Entity<SapCreditNoteSnapshotEntity>(entity =>
    {
      entity.ToTable("SapCreditNoteSnapshots");
      entity.HasKey(e => e.SapDocEntry);

      // DocEntry is globally unique for the object type. DocNum can repeat across SAP series.
      entity.HasIndex(e => e.SapDocNum);
      entity.HasIndex(e => e.DocDate);
      entity.HasIndex(e => e.SapUpdateDate);
      entity.HasIndex(e => e.SyncedAtUtc);
      entity.HasIndex(e => new { e.IsCancelled, e.DocDate });

      entity.Property(e => e.DocDate).HasColumnType("date");
      entity.Property(e => e.SapUpdateDate).HasColumnType("date");
    });

    modelBuilder.Entity<SapCreditNoteLineSnapshotEntity>(entity =>
    {
      entity.ToTable("SapCreditNoteLineSnapshots");
      entity.HasKey(e => new { e.CreditNoteDocEntry, e.LineNum });

      entity.HasIndex(e => new { e.BaseType, e.BaseEntry });
      entity.HasIndex(e => e.ItemCode);

      entity.HasOne(e => e.CreditNote)
            .WithMany(e => e.Lines)
            .HasForeignKey(e => e.CreditNoteDocEntry)
            .OnDelete(DeleteBehavior.Cascade);
    });

    // Quotation configuration
    modelBuilder.Entity<QuotationEntity>(entity =>
    {
      entity.ToTable("Quotations");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.QuotationNumber).IsUnique();
      entity.HasIndex(e => e.ClientRequestId).IsUnique();
      entity.HasIndex(e => e.CardCode);
      entity.HasIndex(e => e.Status);
      entity.HasIndex(e => e.QuotationDate);
      entity.HasIndex(e => e.ValidUntil);

      entity.HasMany(e => e.Lines)
            .WithOne(l => l.Quotation)
            .HasForeignKey(l => l.QuotationId)
            .OnDelete(DeleteBehavior.Cascade);

      entity.HasOne(e => e.SalesOrder)
            .WithMany()
            .HasForeignKey(e => e.SalesOrderId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasOne(e => e.ApprovedByUser)
            .WithMany()
            .HasForeignKey(e => e.ApprovedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // Quotation Line configuration
    modelBuilder.Entity<QuotationLineEntity>(entity =>
    {
      entity.ToTable("QuotationLines");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.ItemCode);

      entity.HasOne(e => e.Product)
            .WithMany()
            .HasForeignKey(e => e.ProductId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // Exchange Rate configuration
    modelBuilder.Entity<ExchangeRateEntity>(entity =>
    {
      entity.ToTable("ExchangeRates");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.FromCurrency, e.ToCurrency, e.EffectiveDate });
      entity.HasIndex(e => e.IsActive);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // SAP exchange-rate monitor (ExchangeRateMonitor)
    modelBuilder.Entity<ExchangeRateObservationEntity>(entity =>
    {
      entity.ToTable("ExchangeRateObservations");
      entity.HasKey(e => e.Id);
      // One current value per currency and day; a re-keyed day supersedes its row before adding one.
      entity.HasIndex(e => new { e.Currency, e.RateDate })
            .IsUnique()
            .HasFilter("\"SupersededAtUtc\" IS NULL")
            .HasDatabaseName("IX_ExchangeRateObservations_Currency_RateDate_Current");
    });

    modelBuilder.Entity<ExchangeRateMonitorAlertEntity>(entity =>
    {
      entity.ToTable("ExchangeRateMonitorAlerts");
      entity.HasKey(e => e.Id);
      entity.HasIndex(e => e.AlertKey).IsUnique();
      entity.HasIndex(e => new { e.Currency, e.RaisedAtUtc });
    });

    modelBuilder.Entity<ExchangeRateMonitorStateEntity>(entity =>
    {
      entity.ToTable("ExchangeRateMonitorStates");
      entity.HasKey(e => e.Currency);
    });

    // System Config configuration
    modelBuilder.Entity<SystemConfigEntity>(entity =>
    {
      entity.ToTable("SystemConfigs");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.Key).IsUnique();
      entity.HasIndex(e => e.Category);
    });

    // Backup configuration
    modelBuilder.Entity<BackupEntity>(entity =>
    {
      entity.ToTable("Backups");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.StartedAt);
      entity.HasIndex(e => e.Status);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // API Rate Limit configuration
    modelBuilder.Entity<ApiRateLimitEntity>(entity =>
    {
      entity.ToTable("ApiRateLimits");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.ClientId);
      entity.HasIndex(e => e.IsBlocked);
      entity.HasIndex(e => e.LastRequestAt);
    });

    // User Permission configuration
    modelBuilder.Entity<UserPermissionEntity>(entity =>
    {
      entity.ToTable("UserPermissions");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.UserId, e.Permission }).IsUnique();

      entity.HasOne(e => e.User)
            .WithMany()
            .HasForeignKey(e => e.UserId)
            .OnDelete(DeleteBehavior.Cascade);

      entity.HasOne(e => e.AssignedByUser)
            .WithMany()
            .HasForeignKey(e => e.AssignedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // Role configuration
    modelBuilder.Entity<RoleEntity>(entity =>
    {
      entity.ToTable("Roles");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.Name).IsUnique();

      entity.HasMany(e => e.Permissions)
            .WithOne(p => p.Role)
            .HasForeignKey(p => p.RoleId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    // Role Permission configuration
    modelBuilder.Entity<RolePermissionEntity>(entity =>
    {
      entity.ToTable("RolePermissions");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.RoleId, e.Permission }).IsUnique();
    });

    // Stock Reservation configuration (for desktop app integration)
    modelBuilder.Entity<StockReservationEntity>(entity =>
    {
      entity.ToTable("StockReservations");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.ReservationId).IsUnique();
      entity.HasIndex(e => e.ExternalReferenceId).IsUnique();
      entity.HasIndex(e => new { e.Status, e.ExpiresAt });
      entity.HasIndex(e => e.CardCode);
      entity.HasIndex(e => e.SourceSystem);

      entity.HasMany(r => r.Lines)
            .WithOne(l => l.Reservation)
            .HasForeignKey(l => l.ReservationId)
            .OnDelete(DeleteBehavior.Cascade);

      // SetNull for the same reason as on DesktopSales: a deleted route customer loses its link, not
      // the sales it made.
      entity.HasOne(r => r.RouteCustomer)
            .WithMany()
            .HasForeignKey(r => r.RouteCustomerId)
            .OnDelete(DeleteBehavior.SetNull);

      // CHECK constraint for non-negative total value
      entity.ToTable(t => t.HasCheckConstraint("CK_StockReservations_TotalValue_NonNegative", "\"TotalValue\" >= 0"));
    });

    // Stock Reservation Line configuration
    modelBuilder.Entity<StockReservationLineEntity>(entity =>
    {
      entity.ToTable("StockReservationLines");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.ItemCode, e.WarehouseCode });

      entity.HasMany(l => l.BatchAllocations)
            .WithOne(b => b.ReservationLine)
            .HasForeignKey(b => b.ReservationLineId)
            .OnDelete(DeleteBehavior.Cascade);

      // CHECK constraints to prevent negative quantities
      entity.ToTable(t =>
      {
        t.HasCheckConstraint("CK_StockReservationLines_ReservedQuantity_Positive", "\"ReservedQuantity\" > 0");
        t.HasCheckConstraint("CK_StockReservationLines_UnitPrice_NonNegative", "\"UnitPrice\" >= 0");
        t.HasCheckConstraint("CK_StockReservationLines_LineTotal_NonNegative", "\"LineTotal\" >= 0");
      });
    });

    // Stock Reservation Batch configuration
    modelBuilder.Entity<StockReservationBatchEntity>(entity =>
    {
      entity.ToTable("StockReservationBatches");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.ItemCode, e.WarehouseCode, e.BatchNumber });

      // CHECK constraint to prevent negative batch quantities
      entity.ToTable(t => t.HasCheckConstraint("CK_StockReservationBatches_ReservedQuantity_Positive", "\"ReservedQuantity\" > 0"));
    });

    // Crate tracking configuration
    modelBuilder.Entity<CrateTransactionEntity>(entity =>
    {
      entity.ToTable("CrateTransactions");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.InvoiceDocEntry)
            .IsUnique();

      entity.HasIndex(e => e.ShopCardCode);
      entity.HasIndex(e => e.TransactionType);
      entity.HasIndex(e => e.EffectiveDate);
      entity.HasIndex(e => e.CreatedAt);

      entity.Property(e => e.TransactionType)
            .IsRequired()
            .HasMaxLength(30);

      entity.Property(e => e.ShopCardCode)
            .IsRequired()
            .HasMaxLength(50);

      entity.Property(e => e.ShopName)
            .HasMaxLength(200);

      entity.Property(e => e.Notes)
            .HasMaxLength(500);

      entity.HasMany(e => e.PodSubmissions)
            .WithOne(e => e.CrateTransaction)
            .HasForeignKey(e => e.CrateTransactionId)
            .OnDelete(DeleteBehavior.Cascade);

      entity.HasOne(e => e.Grv)
            .WithOne(e => e.CrateTransaction)
            .HasForeignKey<CrateGrvEntity>(e => e.CrateTransactionId)
            .OnDelete(DeleteBehavior.Cascade);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.ToTable(t => t.HasCheckConstraint("CK_CrateTransactions_ExpectedQuantity_NonNegative", "\"ExpectedQuantity\" >= 0"));
    });

    modelBuilder.Entity<CratePodSubmissionEntity>(entity =>
    {
      entity.ToTable("CratePodSubmissions");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.CrateTransactionId, e.SubmissionRole })
            .IsUnique();

      entity.HasIndex(e => e.SubmittedAt);

      entity.Property(e => e.SubmissionRole)
            .IsRequired()
            .HasMaxLength(20);

      entity.Property(e => e.Notes)
            .HasMaxLength(500);

      entity.HasOne(e => e.SubmittedByUser)
            .WithMany()
            .HasForeignKey(e => e.SubmittedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.ToTable(t => t.HasCheckConstraint("CK_CratePodSubmissions_Quantity_NonNegative", "\"Quantity\" >= 0"));
    });

    modelBuilder.Entity<CrateGrvEntity>(entity =>
    {
      entity.ToTable("CrateGrvs");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.CrateTransactionId)
            .IsUnique();

      entity.HasIndex(e => e.GrvNumber)
            .IsUnique();

      entity.HasIndex(e => e.CreatedAt);
      entity.HasIndex(e => e.Status);

      entity.Property(e => e.GrvNumber)
            .HasMaxLength(30);

      entity.Property(e => e.Direction)
            .IsRequired()
            .HasMaxLength(20);

      entity.Property(e => e.Reason)
            .IsRequired()
            .HasMaxLength(1000);

      entity.Property(e => e.Status)
            .IsRequired()
            .HasMaxLength(20);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.ToTable(t =>
          {
            t.HasCheckConstraint("CK_CrateGrvs_ExpectedQuantity_NonNegative", "\"ExpectedQuantity\" >= 0");
            t.HasCheckConstraint("CK_CrateGrvs_ActualQuantity_NonNegative", "\"ActualQuantity\" >= 0");
          });
    });

    // Merchandiser Product configuration
    modelBuilder.Entity<MerchandiserProductEntity>(entity =>
    {
      entity.ToTable("MerchandiserProducts");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.MerchandiserUserId, e.ItemCode })
            .IsUnique();

      entity.HasIndex(e => e.MerchandiserUserId);
      entity.HasIndex(e => e.ItemCode);

      entity.HasOne(e => e.MerchandiserUser)
            .WithMany()
            .HasForeignKey(e => e.MerchandiserUserId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    // Item volume conversion configuration
    modelBuilder.Entity<ItemVolumeConversionEntity>(entity =>
    {
      entity.ToTable("ItemVolumeConversions");
      entity.HasKey(e => e.ItemCode);

      entity.Property(e => e.ItemCode).HasMaxLength(50);
      entity.Property(e => e.ItemName).HasMaxLength(200);
      entity.Property(e => e.Notes).HasMaxLength(500);
      entity.Property(e => e.UpdatedBy).HasMaxLength(100);
      entity.Property(e => e.VolumeFactor).HasPrecision(18, 6);

      entity.HasIndex(e => e.IsActive);
    });

    // Report product groups
    modelBuilder.Entity<ReportProductGroupEntity>(entity =>
    {
      entity.ToTable("ReportProductGroups");
      entity.HasKey(e => e.Id);
      entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
      entity.Property(e => e.Description).HasMaxLength(500);
      entity.Property(e => e.UpdatedBy).HasMaxLength(100);
      entity.HasIndex(e => e.Name).IsUnique();
      entity.HasMany(e => e.Members)
            .WithOne(m => m.Group)
            .HasForeignKey(m => m.GroupId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<ReportProductGroupMemberEntity>(entity =>
    {
      entity.ToTable("ReportProductGroupMembers");
      entity.HasKey(e => e.Id);
      entity.Property(e => e.Code).HasMaxLength(50).IsRequired();
      entity.Property(e => e.Name).HasMaxLength(200);
      entity.HasIndex(e => new { e.GroupId, e.Kind, e.Code }).IsUnique();
    });

    // Timesheet Entry configuration
    modelBuilder.Entity<TimesheetEntryEntity>(entity =>
    {
      entity.ToTable("TimesheetEntries");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.UserId);
      entity.HasIndex(e => e.CustomerCode);
      entity.HasIndex(e => e.CheckInTime);
      entity.HasIndex(e => new { e.UserId, e.CheckOutTime });
      entity.HasIndex(e => e.UserId)
        .HasDatabaseName("IX_TimesheetEntries_UserId_ActiveCheckIn")
        .HasFilter("\"CheckOutTime\" IS NULL")
        .IsUnique();

      // Both lists read one channel and a date window, and the compliance report reads one rep's
      // van visits for one day, so the channel leads.
      entity.HasIndex(e => new { e.Channel, e.CheckInTime });

      // What makes a replayed offline record recognisable. Nullable on purpose: nothing created on
      // the web carries one, and Postgres allows any number of nulls under a unique index.
      entity.HasIndex(e => e.CheckInClientReference).IsUnique();
      entity.HasIndex(e => e.CheckOutClientReference).IsUnique();

      entity.Property(e => e.Username).IsRequired().HasMaxLength(50);
      entity.Property(e => e.CustomerCode).IsRequired().HasMaxLength(50);
      entity.Property(e => e.CustomerName).IsRequired().HasMaxLength(200);
      entity.Property(e => e.CheckInNotes).HasMaxLength(500);
      entity.Property(e => e.CheckOutNotes).HasMaxLength(500);
      entity.Property(e => e.CheckInClientReference).HasMaxLength(100);
      entity.Property(e => e.CheckOutClientReference).HasMaxLength(100);
      entity.Property(e => e.CheckInLocationSource).HasMaxLength(20);
      entity.Property(e => e.CheckOutLocationSource).HasMaxLength(20);
      entity.Property(e => e.LocationUnavailableReason).HasMaxLength(200);

      entity.HasOne(e => e.User)
            .WithMany()
            .HasForeignKey(e => e.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    // Selling routes — territory, round and truck for the vans
    modelBuilder.Entity<RouteEntity>(entity =>
    {
      entity.ToTable("Routes");
      entity.HasKey(e => e.Id);

      // A deleted route keeps its row but gives up its code, so the office can reuse it.
      entity.HasIndex(e => e.Code).IsUnique().HasFilter("\"DeletedAt\" IS NULL");
      entity.HasIndex(e => e.IsActive);
      entity.HasIndex(e => e.SeedKey).IsUnique();

      entity.Property(e => e.Code).IsRequired().HasMaxLength(30);
      entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
      entity.Property(e => e.Territory).HasMaxLength(100);
      entity.Property(e => e.TruckRegNo).HasMaxLength(30);
      entity.Property(e => e.SeedKey).HasMaxLength(60);

      // One decimal place is what a probe reports and what a cold-chain limit is ever written to.
      entity.Property(e => e.TemperatureMinC).HasColumnType("decimal(4,1)");
      entity.Property(e => e.TemperatureMaxC).HasColumnType("decimal(4,1)");

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // — Fleet telematics —————————————————————————————————————————————
    //
    // Four tables behind the vehicle half of the departure compliance report. Three are
    // projections that can be rebuilt from the provider at any time; VehicleTemperatureSamples
    // is not, because the provider discards temperature after about two months.
    //
    // Every one of them keys on a normalised registration rather than the plate as typed. See
    // TelematicsRegistration: the same truck is spelled three ways across two tables and the
    // provider's own console, and a join that misses reports the van as never having moved.

    modelBuilder.Entity<TelematicsVehicleEntity>(entity =>
    {
      entity.ToTable("TelematicsVehicles");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.RegistrationNormalized).IsUnique();
      entity.HasIndex(e => e.CartrackVehicleId);

      entity.Property(e => e.RegistrationNormalized).IsRequired().HasMaxLength(30);
      entity.Property(e => e.Registration).HasMaxLength(30);
      entity.Property(e => e.TerminalSerial).HasMaxLength(40);
      entity.Property(e => e.ClientVehicleName).HasMaxLength(100);
      entity.Property(e => e.Manufacturer).HasMaxLength(60);
      entity.Property(e => e.Model).HasMaxLength(60);

      // The van account this truck runs for. Indexed because the fleet audit joins the day
      // rollups to that account's sales, and a report that reads every vehicle to find one
      // account's is the shape that stops scaling the moment the fleet grows.
      entity.Property(e => e.BusinessPartnerCode).HasMaxLength(100);
      entity.Property(e => e.BusinessPartnerName).HasMaxLength(200);
      entity.HasIndex(e => e.BusinessPartnerCode);
    });

    modelBuilder.Entity<VehicleDayRollupEntity>(entity =>
    {
      entity.ToTable("VehicleDayRollups");
      entity.HasKey(e => e.Id);

      // The idempotency key. A rebuild of any day — a retry, a Quartz misfire, the nightly
      // reconciliation pass re-reading a window the provider has since corrected — upserts onto
      // this rather than adding a second opinion about the same van on the same day.
      entity.HasIndex(e => new { e.RegistrationNormalized, e.TradingDate }).IsUnique();
      entity.HasIndex(e => e.TradingDate);

      entity.Property(e => e.RegistrationNormalized).IsRequired().HasMaxLength(30);
      entity.Property(e => e.TradingDate).HasColumnType("date");
      entity.Property(e => e.LastError).HasMaxLength(1000);

      entity.Property(e => e.TemperatureMinC).HasColumnType("decimal(5,2)");
      entity.Property(e => e.TemperatureMaxC).HasColumnType("decimal(5,2)");
      entity.Property(e => e.TemperatureAvgC).HasColumnType("decimal(5,2)");
      entity.Property(e => e.LimitMinC).HasColumnType("decimal(4,1)");
      entity.Property(e => e.LimitMaxC).HasColumnType("decimal(4,1)");
    });

    modelBuilder.Entity<VehicleTemperatureSampleEntity>(entity =>
    {
      entity.ToTable("VehicleTemperatureSamples");
      entity.HasKey(e => e.Id);

      // Re-ingest is normal: the reconciliation pass re-reads days the provider may have added
      // late readings to. Uniqueness on the reading's own identity is what makes that free.
      entity.HasIndex(e => new { e.RegistrationNormalized, e.Channel, e.EventAtUtc }).IsUnique();
      entity.HasIndex(e => new { e.RegistrationNormalized, e.TradingDate });

      entity.Property(e => e.RegistrationNormalized).IsRequired().HasMaxLength(30);
      entity.Property(e => e.TradingDate).HasColumnType("date");
      entity.Property(e => e.TemperatureC).HasColumnType("decimal(5,2)");
    });

    modelBuilder.Entity<VehicleLiveStatusEntity>(entity =>
    {
      entity.ToTable("VehicleLiveStatuses");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.RegistrationNormalized).IsUnique();

      entity.Property(e => e.RegistrationNormalized).IsRequired().HasMaxLength(30);
      entity.Property(e => e.PositionDescription).HasMaxLength(300);
      entity.Property(e => e.DriverName).HasMaxLength(120);

      entity.Property(e => e.Temp1C).HasColumnType("decimal(5,2)");
      entity.Property(e => e.Temp2C).HasColumnType("decimal(5,2)");
      entity.Property(e => e.Temp3C).HasColumnType("decimal(5,2)");
      entity.Property(e => e.Temp4C).HasColumnType("decimal(5,2)");
    });

    // The areas each route works, and when — the published schedule as data
    modelBuilder.Entity<RouteStopEntity>(entity =>
    {
      entity.ToTable("RouteStops");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.RouteId, e.DayOfWeek });
      entity.HasIndex(e => new { e.RouteId, e.IsActive });

      // Unique over a nullable column: hand-added stops are all NULL and PostgreSQL counts NULLs as
      // distinct, so they never collide, while no seeded stop can be placed twice.
      entity.HasIndex(e => e.SeedKey).IsUnique();

      entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
      entity.Property(e => e.SeedKey).HasMaxLength(120);

      // Cascade rather than restrict: a stop is part of its route's definition and means nothing
      // without it. Retiring a route leaves the rows alone — that is IsActive on the route, not a
      // delete — so this only fires if a route is genuinely removed.
      entity.HasOne(e => e.Route)
            .WithMany()
            .HasForeignKey(e => e.RouteId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    // Retail shops — the selling identity a till inherits
    modelBuilder.Entity<ShopEntity>(entity =>
    {
      entity.ToTable("Shops");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => e.Code).IsUnique();
      entity.HasIndex(e => e.WarehouseCode);
      entity.HasIndex(e => e.IsActive);

      entity.Property(e => e.Code).IsRequired().HasMaxLength(30);
      entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
      entity.Property(e => e.BusinessPartnerCode).IsRequired().HasMaxLength(100);
      entity.Property(e => e.ZigBusinessPartnerCode).HasMaxLength(100);
      entity.Property(e => e.WarehouseCode).IsRequired().HasMaxLength(50);
      entity.Property(e => e.CostCentreCode).HasMaxLength(50);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasOne(e => e.UpdatedByUser)
            .WithMany()
            .HasForeignKey(e => e.UpdatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    // The van's trading day — departure compliance
    modelBuilder.Entity<VanTruckDayEntryEntity>(entity =>
    {
      entity.ToTable("VanTruckDayEntries", table =>
      {
        table.HasCheckConstraint("CK_VanTruckDayEntries_FuelLitres_NonNegative", "\"FuelLitres\" IS NULL OR \"FuelLitres\" >= 0");
        table.HasCheckConstraint("CK_VanTruckDayEntries_AccountSales_NonNegative", "\"AccountSales\" IS NULL OR \"AccountSales\" >= 0");
      });
      entity.HasKey(e => e.Id);

      // One entry per truck per day. The office corrects it in place; it never adds a second.
      entity.HasIndex(e => new { e.RouteId, e.TradingDate }).IsUnique();
      entity.HasIndex(e => e.TradingDate);

      entity.Property(e => e.AreaName).HasMaxLength(200);
      entity.Property(e => e.Notes).HasMaxLength(500);
      entity.Property(e => e.UpdatedByName).HasMaxLength(100);

      // Days that happened point at their route, so a route with entries is retired, not removed.
      entity.HasOne(e => e.Route)
            .WithMany()
            .HasForeignKey(e => e.RouteId)
            .OnDelete(DeleteBehavior.Restrict);
    });

    // What each truck is expected to sell in a month, as the office sets it.
    modelBuilder.Entity<VanRouteMonthTargetEntity>(entity =>
    {
      entity.ToTable("VanRouteMonthTargets", table =>
      {
        table.HasCheckConstraint("CK_VanRouteMonthTargets_SalesTarget_Positive", "\"SalesTarget\" > 0");
      });
      entity.HasKey(e => e.Id);

      // One figure per truck per month, corrected in place.
      entity.HasIndex(e => new { e.RouteId, e.Month }).IsUnique();
      entity.HasIndex(e => e.Month);

      entity.Property(e => e.UpdatedByName).HasMaxLength(100);

      // A route is only ever retired, never removed, so this never fires in practice; if it did, a
      // month target alone records nothing that happened and goes with it.
      entity.HasOne(e => e.Route)
            .WithMany()
            .HasForeignKey(e => e.RouteId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<CounterMonthTargetEntity>(entity =>
    {
      entity.ToTable("CounterMonthTargets", table =>
      {
        table.HasCheckConstraint("CK_CounterMonthTargets_TargetInclVat_Positive", "\"TargetInclVat\" > 0");
        table.HasCheckConstraint("CK_CounterMonthTargets_TargetExclVat_NotNegative", "\"TargetExclVat\" >= 0");
        table.HasCheckConstraint("CK_CounterMonthTargets_TargetDays_Range", "\"TargetDays\" BETWEEN 1 AND 31");
        table.HasCheckConstraint("CK_CounterMonthTargets_Vendors_Positive", "\"Vendors\" IS NULL OR \"Vendors\" > 0");
      });
      entity.HasKey(e => e.Id);

      // One figure per outlet per month, corrected in place.
      entity.HasIndex(e => new { e.Month, e.Business, e.OutletCode }).IsUnique();

      entity.Property(e => e.Business).HasMaxLength(16).IsRequired();
      entity.Property(e => e.OutletCode).HasMaxLength(50).IsRequired();
      entity.Property(e => e.Label).HasMaxLength(100).IsRequired();
      entity.Property(e => e.UpdatedByName).HasMaxLength(100);
    });

    modelBuilder.Entity<ProductLineMonthTargetEntity>(entity =>
    {
      entity.ToTable("ProductLineMonthTargets", table =>
        table.HasCheckConstraint("CK_ProductLineMonthTargets_Units_Positive", "\"Units\" > 0"));
      entity.HasKey(e => e.Id);

      // One figure per shop per product per month, corrected in place.
      entity.HasIndex(e => new { e.Month, e.OutletCode, e.ItemCode }).IsUnique();
      entity.Property(e => e.OutletCode).HasMaxLength(50).IsRequired();
      entity.Property(e => e.ItemCode).HasMaxLength(50).IsRequired();
      entity.Property(e => e.UpdatedByName).HasMaxLength(100);
    });

    modelBuilder.Entity<RepBudgetChainEntity>(entity =>
    {
      entity.ToTable("RepBudgetChains");
      entity.HasKey(e => e.Id);
      entity.HasIndex(e => e.Name).IsUnique();
      entity.HasIndex(e => e.RepUserId);
      entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
      entity.Property(e => e.UpdatedByName).HasMaxLength(100);
    });

    modelBuilder.Entity<RepBudgetStoreEntity>(entity =>
    {
      entity.ToTable("RepBudgetStores");
      entity.HasKey(e => e.Id);
      entity.HasIndex(e => new { e.ChainId, e.Label }).IsUnique();
      entity.HasIndex(e => e.CardCode);
      entity.Property(e => e.Label).HasMaxLength(150).IsRequired();
      entity.Property(e => e.CardCode).HasMaxLength(50);
      entity.HasOne(e => e.Chain)
        .WithMany(chain => chain.Stores)
        .HasForeignKey(e => e.ChainId)
        .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<RepBudgetMonthEntity>(entity =>
    {
      entity.ToTable("RepBudgetMonths", table =>
        table.HasCheckConstraint("CK_RepBudgetMonths_Budget_NotNegative", "\"Budget\" >= 0"));
      entity.HasKey(e => e.Id);

      // One budget per store per month, corrected in place.
      entity.HasIndex(e => new { e.StoreId, e.Month }).IsUnique();
      entity.HasIndex(e => e.Month);
      entity.Property(e => e.UpdatedByName).HasMaxLength(100);
      entity.HasOne(e => e.Store)
        .WithMany(store => store.Budgets)
        .HasForeignKey(e => e.StoreId)
        .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<VanRouteDayEntity>(entity =>
    {
      entity.ToTable("VanRouteDays");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.AreaName).HasMaxLength(200);

      entity.Property(e => e.Username).IsRequired().HasMaxLength(50);
      entity.Property(e => e.RouteCode).HasMaxLength(30);
      entity.Property(e => e.RouteName).HasMaxLength(100);
      entity.Property(e => e.Territory).HasMaxLength(100);
      entity.Property(e => e.TruckRegNo).HasMaxLength(30);
      entity.Property(e => e.DeclaredCurrency).HasMaxLength(10);
      entity.Property(e => e.Notes).HasMaxLength(1000);
      entity.Property(e => e.StartClientReference).HasMaxLength(100);
      entity.Property(e => e.EndClientReference).HasMaxLength(100);

      entity.HasOne(e => e.User)
            .WithMany()
            .HasForeignKey(e => e.UserId)
            .OnDelete(DeleteBehavior.Cascade);

      // The route may be retired while its days remain; the snapshot columns keep the report whole.
      entity.HasOne(e => e.Route)
            .WithMany()
            .HasForeignKey(e => e.RouteId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    modelBuilder.Entity<VanRouteDayMileageCorrectionEntity>(entity =>
    {
      entity.ToTable("VanRouteDayMileageCorrections");
      entity.HasKey(e => e.Id);

      entity.HasIndex(e => new { e.VanRouteDayId, e.CorrectedAt });

      entity.Property(e => e.Reason).IsRequired().HasMaxLength(500);
      entity.Property(e => e.CorrectedByName).HasMaxLength(100);

      // The trail goes with its day: a day is only removed when its rep's account is.
      entity.HasOne(e => e.VanRouteDay)
            .WithMany()
            .HasForeignKey(e => e.VanRouteDayId)
            .OnDelete(DeleteBehavior.Cascade);

      // The corrector's name is snapshotted, so an Admin's account can go without taking the trail.
      entity.HasOne<User>()
            .WithMany()
            .HasForeignKey(e => e.CorrectedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    modelBuilder.Entity<VendingCashUpEntity>(entity =>
    {
      entity.ToTable("VendingCashUps");
      entity.HasKey(e => e.Id);

      // One count per cashier, per depot warehouse, per day: a second count replaces the first.
      entity.HasIndex(e => new { e.CashierUserId, e.WarehouseCode, e.BusinessDate }).IsUnique();
      entity.HasIndex(e => new { e.BusinessDate, e.Status });

      // A calendar day, matched against the sales' DocDate; never shifted by a time zone.
      entity.Property(e => e.BusinessDate).HasColumnType("date");
      entity.Property(e => e.CashierUsername).IsRequired().HasMaxLength(100);
      entity.Property(e => e.WarehouseCode).IsRequired().HasMaxLength(50);
      entity.Property(e => e.Status).IsRequired().HasMaxLength(20);

      // Every count saved before shop tills counted their own was a vending count.
      entity.Property(e => e.Source).IsRequired().HasMaxLength(20).HasDefaultValue("Vending");

      // No foreign key to the cashier, the capturer or the approver: a cash-up is a money record and
      // outlives the accounts on it, so their names are snapshotted instead.

      entity.HasMany(e => e.Currencies)
            .WithOne(e => e.CashUp)
            .HasForeignKey(e => e.CashUpId)
            .OnDelete(DeleteBehavior.Cascade);
      entity.HasMany(e => e.Tenders)
            .WithOne(e => e.CashUp)
            .HasForeignKey(e => e.CashUpId)
            .OnDelete(DeleteBehavior.Cascade);
      entity.HasMany(e => e.Denominations)
            .WithOne(e => e.CashUp)
            .HasForeignKey(e => e.CashUpId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<VendingCashUpCurrencyEntity>(entity =>
    {
      entity.ToTable("VendingCashUpCurrencies", table =>
      {
        table.HasCheckConstraint("CK_VendingCashUpCurrencies_NonNegative",
          "\"OpeningFloat\" >= 0 AND \"CountedCash\" >= 0 AND \"Banked\" >= 0");
      });
      entity.HasIndex(e => new { e.CashUpId, e.Currency }).IsUnique();
      entity.Property(e => e.Currency).IsRequired().HasMaxLength(10);
    });

    modelBuilder.Entity<VendingCashUpTenderEntity>(entity =>
    {
      entity.ToTable("VendingCashUpTenders", table =>
      {
        table.HasCheckConstraint("CK_VendingCashUpTenders_NonNegative", "\"Declared\" >= 0");
      });
      entity.HasIndex(e => new { e.CashUpId, e.Currency, e.Tender }).IsUnique();
      entity.Property(e => e.Currency).IsRequired().HasMaxLength(10);
      entity.Property(e => e.Tender).IsRequired().HasMaxLength(30);
    });

    modelBuilder.Entity<VendingCashUpDenominationEntity>(entity =>
    {
      entity.ToTable("VendingCashUpDenominations", table =>
      {
        table.HasCheckConstraint("CK_VendingCashUpDenominations_Positive", "\"Value\" > 0 AND \"Quantity\" >= 0");
      });
      entity.HasIndex(e => new { e.CashUpId, e.Currency, e.Value }).IsUnique();
      entity.Property(e => e.Currency).IsRequired().HasMaxLength(10);
    });

    modelBuilder.Entity<RouteCustomerVisitDayEntity>(entity =>
    {
      entity.ToTable("RouteCustomerVisitDays");
      entity.HasKey(e => e.Id);

      // Once a weekday for a shop called on every week, and once a weekday per trip for an upcountry
      // one. Two indexes, because PostgreSQL counts NULLs as distinct: the second alone would let the
      // same weekly day in twice.
      entity.HasIndex(e => new { e.RouteCustomerId, e.DayOfWeek })
            .IsUnique()
            .HasFilter("\"WeekNumber\" IS NULL");
      entity.HasIndex(e => new { e.RouteCustomerId, e.DayOfWeek, e.WeekNumber }).IsUnique();

      // Cascade: the schedule is a property of the customer and means nothing without it. Route
      // customers are hard-deleted here, and a widowed schedule row would keep a deleted shop on
      // the van's load list.
      entity.HasOne(e => e.RouteCustomer)
            .WithMany()
            .HasForeignKey(e => e.RouteCustomerId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    // ── Van sales customer ordering: the customer's own sign-in ──────────

    modelBuilder.Entity<VanSalesCustomerAccountEntity>(entity =>
    {
      entity.ToTable("VanSalesCustomerAccounts");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.PhoneE164).IsRequired().HasMaxLength(20);
      entity.Property(e => e.DisplayName).HasMaxLength(200);
      entity.Property(e => e.PasswordHash).HasMaxLength(255);

      // Restrict, not Cascade: a route customer being removed must not silently delete the
      // sign-in that placed orders under it. Deactivate the account instead.
      entity.HasOne(e => e.RouteCustomer)
            .WithMany()
            .HasForeignKey(e => e.RouteCustomerId)
            .OnDelete(DeleteBehavior.Restrict);

      entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    });

    modelBuilder.Entity<VanSalesCustomerOtpEntity>(entity =>
    {
      entity.ToTable("VanSalesCustomerOtps");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.PhoneE164).IsRequired().HasMaxLength(20);
      entity.Property(e => e.CodeHash).IsRequired().HasMaxLength(128);
      entity.Property(e => e.RequestedFromIp).HasMaxLength(64);
      entity.Property(e => e.DeliveryChannel).HasMaxLength(20);
    });

    modelBuilder.Entity<VanSalesCustomerRefreshTokenEntity>(entity =>
    {
      entity.ToTable("VanSalesCustomerRefreshTokens");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.TokenHash).IsRequired().HasMaxLength(128);
      entity.Property(e => e.ReplacedByTokenHash).HasMaxLength(128);
      entity.Property(e => e.DeviceId).HasMaxLength(128);
      entity.Property(e => e.DeviceName).HasMaxLength(200);
      entity.Property(e => e.CreatedByIp).HasMaxLength(64);

      entity.HasOne(e => e.Account)
            .WithMany()
            .HasForeignKey(e => e.VanSalesCustomerAccountId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<VanSalesOrderEntity>(entity =>
    {
      entity.ToTable("VanSalesOrders");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.OrderNumber).IsRequired().HasMaxLength(50);
      entity.Property(e => e.ClientRequestId).IsRequired().HasMaxLength(100);
      entity.Property(e => e.RouteCustomerCode).IsRequired().HasMaxLength(50);
      entity.Property(e => e.RouteCustomerName).IsRequired().HasMaxLength(200);

      // Restrict on both: an order is a record of what a shop asked for, and deleting the account
      // or the customer must not take the evidence with it. The snapshot columns exist for the
      // same reason.
      entity.HasOne(e => e.Account)
            .WithMany()
            .HasForeignKey(e => e.VanSalesCustomerAccountId)
            .OnDelete(DeleteBehavior.Restrict);

      entity.HasOne(e => e.RouteCustomer)
            .WithMany()
            .HasForeignKey(e => e.RouteCustomerId)
            .OnDelete(DeleteBehavior.Restrict);

      entity.HasOne(e => e.ConvertedSalesOrder)
            .WithMany()
            .HasForeignKey(e => e.ConvertedSalesOrderId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.HasMany(e => e.Lines)
            .WithOne(l => l.Order!)
            .HasForeignKey(l => l.VanSalesOrderId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<VanSalesOrderLineEntity>(entity =>
    {
      entity.ToTable("VanSalesOrderLines");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.ItemCode).IsRequired().HasMaxLength(50);
      entity.Property(e => e.ItemDescription).HasMaxLength(200);
      entity.Property(e => e.UoMCode).HasMaxLength(50);
    });

    modelBuilder.Entity<VanSalesCustomerDeviceEntity>(entity =>
    {
      entity.ToTable("VanSalesCustomerDevices");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.DeviceToken).IsRequired().HasMaxLength(512);
      entity.Property(e => e.DeviceId).HasMaxLength(128);
      entity.Property(e => e.DeviceName).HasMaxLength(200);
      entity.Property(e => e.AppVersion).HasMaxLength(50);

      // Cascade: a registration is meaningless without the account, and an account being removed
      // should take its push tokens with it rather than leave a handset receiving another shop's
      // notifications if the id were ever reused.
      entity.HasOne(e => e.Account)
            .WithMany()
            .HasForeignKey(e => e.VanSalesCustomerAccountId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    // ── Desktop Offline Invoicing ────────────────────────────────────────

    // Daily Stock Snapshot
    modelBuilder.Entity<DailyStockSnapshotEntity>(entity =>
    {
      entity.ToTable("DailyStockSnapshots");
      entity.HasKey(e => e.Id);

      entity.HasMany(s => s.Items)
            .WithOne(i => i.Snapshot)
            .HasForeignKey(i => i.SnapshotId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    // Daily Stock Snapshot Item
    modelBuilder.Entity<DailyStockSnapshotItemEntity>(entity =>
    {
      entity.ToTable("DailyStockSnapshotItems");
      entity.HasKey(e => e.Id);

      // PostgreSQL xmin concurrency is configured via [Timestamp] on uint Version property

      entity.ToTable(t =>
      {
        t.HasCheckConstraint("CK_SnapshotItems_OriginalQuantity_NonNegative", "\"OriginalQuantity\" >= 0");
        t.HasCheckConstraint("CK_SnapshotItems_AvailableQuantity_NonNegative", "\"AvailableQuantity\" >= 0");
      });
    });

    modelBuilder.Entity<DesktopCreditNoteEntity>()
        .HasOne(n => n.Sale).WithMany().HasForeignKey(n => n.SaleId)
        .OnDelete(DeleteBehavior.Restrict);

    // Desktop Sale
    modelBuilder.Entity<DesktopSaleEntity>(entity =>
    {
      entity.ToTable("DesktopSales");
      entity.HasKey(e => e.Id);

      entity.HasMany(s => s.Lines)
            .WithOne(l => l.Sale)
            .HasForeignKey(l => l.SaleId)
            .OnDelete(DeleteBehavior.Cascade);

      entity.HasOne(s => s.Consolidation)
            .WithMany(c => c.Sales)
            .HasForeignKey(s => s.ConsolidationId)
            .OnDelete(DeleteBehavior.SetNull);

      // SetNull, not Cascade: deleting a route customer must never delete the sales it made. The code
      // and name snapshots on the sale keep the row readable once the id is gone.
      entity.HasOne(s => s.RouteCustomer)
            .WithMany()
            .HasForeignKey(s => s.RouteCustomerId)
            .OnDelete(DeleteBehavior.SetNull);

      entity.ToTable(t =>
      {
        t.HasCheckConstraint("CK_DesktopSales_TotalAmount_NonNegative", "\"TotalAmount\" >= 0");
        t.HasCheckConstraint("CK_DesktopSales_VatAmount_NonNegative", "\"VatAmount\" >= 0");
        t.HasCheckConstraint("CK_DesktopSales_AmountPaid_NonNegative", "\"AmountPaid\" >= 0");
      });

      // A split sale's tenders go with it. Only ever deleted alongside the sale; nothing edits them.
      entity.HasMany(s => s.Payments)
            .WithOne(p => p.Sale)
            .HasForeignKey(p => p.DesktopSaleId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    // Desktop Sale Payment — one tender of a sale paid several ways.
    modelBuilder.Entity<DesktopSalePaymentEntity>(entity =>
    {
      entity.ToTable("DesktopSalePayments");
      entity.HasKey(e => e.Id);

      entity.ToTable(t =>
      {
        t.HasCheckConstraint("CK_DesktopSalePayments_Amount_Positive", "\"Amount\" > 0");
      });
    });

    // Desktop Sale Line
    modelBuilder.Entity<DesktopSaleLineEntity>(entity =>
    {
      entity.ToTable("DesktopSaleLines");
      entity.HasKey(e => e.Id);

      entity.ToTable(t =>
      {
        t.HasCheckConstraint("CK_DesktopSaleLines_Quantity_Positive", "\"Quantity\" > 0");
        t.HasCheckConstraint("CK_DesktopSaleLines_UnitPrice_NonNegative", "\"UnitPrice\" >= 0");
        t.HasCheckConstraint("CK_DesktopSaleLines_LineTotal_NonNegative", "\"LineTotal\" >= 0");
        t.HasCheckConstraint("CK_DesktopSaleLines_DiscountPercent_Valid", "\"DiscountPercent\" >= 0 AND \"DiscountPercent\" <= 100");
      });
    });

    // Sale Consolidation
    modelBuilder.Entity<SaleConsolidationEntity>(entity =>
    {
      entity.ToTable("SaleConsolidations");
      entity.HasKey(e => e.Id);

      entity.ToTable(t =>
      {
        t.HasCheckConstraint("CK_SaleConsolidations_TotalAmount_NonNegative", "\"TotalAmount\" >= 0");
        t.HasCheckConstraint("CK_SaleConsolidations_TotalVat_NonNegative", "\"TotalVat\" >= 0");
        t.HasCheckConstraint("CK_SaleConsolidations_SaleCount_Positive", "\"SaleCount\" > 0");
      });
    });

    modelBuilder.Entity<DailyIncomingPaymentEntity>(entity =>
    {
      // Stored by name so a person reading the table can tell a stuck payment from a finished one.
      entity.Property(e => e.Status)
            .HasConversion<string>()
            .HasMaxLength(20);

      entity.HasMany(e => e.Lines)
            .WithOne(l => l.DailyIncomingPayment)
            .HasForeignKey(l => l.DailyIncomingPaymentId)
            .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<IncomingPaymentGlMappingEntity>(entity =>
    {
      entity.Property(e => e.Run)
            .HasConversion<string>()
            .HasMaxLength(10);

      entity.HasData(IncomingPaymentGlMappingSeed.Rows);
    });

    modelBuilder.Entity<BusinessPartnerFiscalPrintFormEntity>(entity =>
    {
      entity.Property(e => e.PrintForm)
            .HasConversion<string>()
            .HasMaxLength(20);
    });

    // Stock Transfer Adjustment
    modelBuilder.Entity<StockTransferAdjustmentEntity>(entity =>
    {
      entity.ToTable("StockTransferAdjustments");
      entity.HasKey(e => e.Id);
    });

    // Transfers into till warehouses the tills there have been told about
    modelBuilder.Entity<TransferArrivalNoticeEntity>(entity =>
    {
      entity.ToTable("TransferArrivalNotices");
      entity.HasKey(e => e.Id);
    });

    // Stock Movements - the ledger's journal
    modelBuilder.Entity<StockMovementEntity>(entity =>
    {
      entity.ToTable("StockMovements");
      entity.HasKey(e => e.Id);
    });

    modelBuilder.Entity<CustomerWhatsAppContactEntity>(entity =>
    {
      entity.ToTable("CustomerWhatsAppContacts", t =>
        t.HasCheckConstraint("CK_CustomerWhatsAppContacts_OneOwner", "(\"CardCode\" IS NULL) <> (\"RouteCustomerId\" IS NULL)"));

      entity.Property(e => e.ConsentSource)
            .HasConversion<string>()
            .HasMaxLength(20);

      entity.Property(e => e.OptedOutSource)
            .HasConversion<string>()
            .HasMaxLength(20);

      // One live row per number per customer. An opted-out row still counts, so saving the same
      // number again with fresh consent revives that row rather than adding a second beside it.
      entity.HasIndex(e => new { e.CardCode, e.PhoneE164 })
            .IsUnique()
            .HasFilter("\"CardCode\" IS NOT NULL AND \"RemovedAtUtc\" IS NULL");

      entity.HasIndex(e => new { e.RouteCustomerId, e.PhoneE164 })
            .IsUnique()
            .HasFilter("\"RouteCustomerId\" IS NOT NULL AND \"RemovedAtUtc\" IS NULL");

      // Route customers are deactivated, never deleted, and a contact must not vanish with one.
      entity.HasOne(e => e.RouteCustomer)
            .WithMany()
            .HasForeignKey(e => e.RouteCustomerId)
            .OnDelete(DeleteBehavior.Restrict);
    });

    modelBuilder.Entity<CustomerDocumentDeliveryEntity>(entity =>
    {
      entity.ToTable("CustomerDocumentDeliveries", t =>
      {
        // A send asked for at a van sale names the sale first and takes the SAP invoice's numbers once the
        // office has posted it, so both can be set; one of them always is.
        t.HasCheckConstraint("CK_CustomerDocumentDeliveries_HasDocument", "\"SapDocEntry\" IS NOT NULL OR \"DesktopSaleId\" IS NOT NULL");
        t.HasCheckConstraint("CK_CustomerDocumentDeliveries_DispatchAttempts_NonNegative", "\"DispatchAttempts\" >= 0");
      });

      // Stored by name so a person reading the table can tell a stuck send from a finished one.
      entity.Property(e => e.DocumentType)
            .HasConversion<string>()
            .HasMaxLength(20);

      entity.Property(e => e.Status)
            .HasConversion<string>()
            .HasMaxLength(30);

      entity.Property(e => e.Trigger)
            .HasConversion<string>()
            .HasMaxLength(20);

      entity.HasIndex(e => new { e.Status, e.NextAttemptAtUtc });
      entity.HasIndex(e => e.SapDocEntry);
      entity.HasIndex(e => new { e.CardCode, e.CreatedAtUtc });
      entity.HasIndex(e => new { e.RouteCustomerId, e.CreatedAtUtc });
      entity.HasIndex(e => new { e.RecipientE164, e.CreatedAtUtc });
      entity.HasIndex(e => e.SendIssuedAtUtc);

      // The guard against sending one invoice to one number twice on its own. A person may still
      // resend on purpose: those rows are Manual and sit outside the filter.
      entity.HasIndex(e => new { e.SapDocEntry, e.RecipientE164 })
            .IsUnique()
            .HasFilter("\"Trigger\" = 'Auto' AND \"SapDocEntry\" IS NOT NULL");

      // What makes the till's "send this receipt" call safe to repeat.
      entity.HasIndex(e => new { e.DesktopSaleId, e.RecipientE164 })
            .IsUnique()
            .HasFilter("\"Trigger\" = 'Counter' AND \"DesktopSaleId\" IS NOT NULL");

      entity.HasOne<DesktopSaleEntity>()
            .WithMany()
            .HasForeignKey(e => e.DesktopSaleId)
            .OnDelete(DeleteBehavior.Restrict);

      entity.HasOne<RouteCustomerEntity>()
            .WithMany()
            .HasForeignKey(e => e.RouteCustomerId)
            .OnDelete(DeleteBehavior.Restrict);

      entity.HasOne<CustomerWhatsAppContactEntity>()
            .WithMany()
            .HasForeignKey(e => e.ContactId)
            .OnDelete(DeleteBehavior.Restrict);
    });

    // Last, and it has to be last: it reads each property's configured column type to tell an instant
    // from a calendar day, so every HasColumnType above must already have run.
    UtcDateTimeConvention.Apply(modelBuilder);
  }
}
