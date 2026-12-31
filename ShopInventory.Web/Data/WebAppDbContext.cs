using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;

namespace ShopInventory.Web.Data;

public class WebAppDbContext : DbContext, IDataProtectionKeyContext
{
    public WebAppDbContext(DbContextOptions<WebAppDbContext> options) : base(options)
    {
    }

    public DbSet<CachedProduct> CachedProducts { get; set; }
    public DbSet<CachedPrice> CachedPrices { get; set; }
    public DbSet<CachedBusinessPartner> CachedBusinessPartners { get; set; }
    public DbSet<CachedWarehouse> CachedWarehouses { get; set; }
    public DbSet<CachedItemGroup> CachedItemGroups { get; set; }
    public DbSet<CachedBusinessPartnerGroup> CachedBusinessPartnerGroups { get; set; }
    public DbSet<CachedGLAccount> CachedGLAccounts { get; set; }
    public DbSet<CachedCostCentre> CachedCostCentres { get; set; }
    public DbSet<CachedWarehouseStock> CachedWarehouseStocks { get; set; }
    public DbSet<CachedIncomingPayment> CachedIncomingPayments { get; set; }
    public DbSet<CachedInventoryTransfer> CachedInventoryTransfers { get; set; }
    public DbSet<CacheSyncInfo> CacheSyncInfo { get; set; }
    public DbSet<AuditLog> AuditLogs { get; set; }
    public DbSet<AppSetting> AppSettings { get; set; }
    public DbSet<PodReportEmailSchedule> PodReportEmailSchedules { get; set; }
    public DbSet<VanManagementReportEmailSchedule> VanManagementReportEmailSchedules { get; set; }
    public DbSet<RouteAssignmentOverride> RouteAssignmentOverrides { get; set; }
    public DbSet<CustomDeliveryRoute> CustomDeliveryRoutes { get; set; }
    public DbSet<DataProtectionKey> DataProtectionKeys { get; set; }
    public DbSet<BrowserSession> BrowserSessions { get; set; }

    // Customer Portal entities
    public DbSet<CustomerPortalUser> CustomerPortalUsers { get; set; }
    public DbSet<CustomerSecurityLog> CustomerSecurityLogs { get; set; }
    public DbSet<CustomerRefreshToken> CustomerRefreshTokens { get; set; }
    public DbSet<CustomerRateLimit> CustomerRateLimits { get; set; }
    public DbSet<CustomerLinkedAccount> CustomerLinkedAccounts { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<DataProtectionKey>(entity =>
        {
            entity.ToTable("DataProtectionKeys");
        });

        modelBuilder.Entity<BrowserSession>(entity =>
        {
            entity.ToTable("BrowserSessions");
            entity.HasKey(e => e.IdHash);
            entity.Property(e => e.IdHash).HasMaxLength(64);
            entity.Property(e => e.Tokens).IsRequired();
            entity.Property(e => e.TicketHash).HasMaxLength(64);
            entity.HasIndex(e => e.ExpiresAt);
        });

        // CachedProduct configuration
        modelBuilder.Entity<CachedProduct>(entity =>
        {
            entity.ToTable("CachedProducts");
            entity.HasKey(e => e.ItemCode);

            entity.Property(e => e.ItemCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.ItemName)
                .HasMaxLength(200);

            entity.Property(e => e.BarCode)
                .HasMaxLength(50);

            entity.Property(e => e.ItemType)
                .HasMaxLength(20);

            entity.Property(e => e.DefaultWarehouse)
                .HasMaxLength(20);

            entity.Property(e => e.UoM)
                .HasMaxLength(20);

            entity.Property(e => e.Price)
                .HasPrecision(18, 6);

            // Index for searching
            entity.HasIndex(e => e.ItemName);
            entity.HasIndex(e => e.BarCode);
            entity.HasIndex(e => e.IsActive);
            entity.HasIndex(e => e.LastSyncedAt);
        });

        // CachedPrice configuration
        modelBuilder.Entity<CachedPrice>(entity =>
        {
            entity.ToTable("CachedPrices");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.ItemCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.ItemName)
                .HasMaxLength(200);

            entity.Property(e => e.Currency)
                .HasMaxLength(10);

            entity.Property(e => e.Price)
                .HasPrecision(18, 6);

            // Index for searching
            entity.HasIndex(e => e.ItemCode);
            entity.HasIndex(e => e.Currency);
            entity.HasIndex(e => new { e.ItemCode, e.Currency }).IsUnique();
        });

        // CachedBusinessPartner configuration
        modelBuilder.Entity<CachedBusinessPartner>(entity =>
        {
            entity.ToTable("CachedBusinessPartners");
            entity.HasKey(e => e.CardCode);

            entity.Property(e => e.CardCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.CardName)
                .HasMaxLength(200);

            entity.Property(e => e.Channel)
                .HasMaxLength(100);

            entity.Property(e => e.Balance)
                .HasPrecision(18, 6);

            // Index for searching
            entity.HasIndex(e => e.CardName);
            entity.HasIndex(e => e.CardType);
            entity.HasIndex(e => e.IsActive);
        });

        // CachedWarehouse configuration
        modelBuilder.Entity<CachedWarehouse>(entity =>
        {
            entity.ToTable("CachedWarehouses");
            entity.HasKey(e => e.WarehouseCode);

            entity.Property(e => e.WarehouseCode)
                .HasMaxLength(20)
                .IsRequired();

            entity.Property(e => e.WarehouseName)
                .HasMaxLength(100);

            // Index for searching
            entity.HasIndex(e => e.WarehouseName);
            entity.HasIndex(e => e.IsActive);
        });

        // CachedItemGroup configuration — the names behind CachedProduct.ItemsGroupCode.
        modelBuilder.Entity<CachedItemGroup>(entity =>
        {
            entity.ToTable("CachedItemGroups");
            entity.HasKey(e => e.Number);

            // SAP owns the group number, so EF must not try to generate one.
            entity.Property(e => e.Number).ValueGeneratedNever();

            entity.Property(e => e.GroupName).HasMaxLength(200);
            entity.HasIndex(e => e.GroupName);
        });

        // CachedBusinessPartnerGroup configuration — the names behind CachedBusinessPartner.GroupCode.
        modelBuilder.Entity<CachedBusinessPartnerGroup>(entity =>
        {
            entity.ToTable("CachedBusinessPartnerGroups");
            entity.HasKey(e => e.Code);

            entity.Property(e => e.Code).ValueGeneratedNever();

            entity.Property(e => e.Name).HasMaxLength(200);
            entity.HasIndex(e => e.Name);
        });

        // CachedGLAccount configuration
        modelBuilder.Entity<CachedGLAccount>(entity =>
        {
            entity.ToTable("CachedGLAccounts");
            entity.HasKey(e => e.Code);

            entity.Property(e => e.Code)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.Name)
                .HasMaxLength(200);

            entity.Property(e => e.Balance)
                .HasPrecision(18, 6);

            // Index for searching
            entity.HasIndex(e => e.Name);
            entity.HasIndex(e => e.AccountType);
            entity.HasIndex(e => e.IsActive);
        });

        // CachedCostCentre configuration
        modelBuilder.Entity<CachedCostCentre>(entity =>
        {
            entity.ToTable("CachedCostCentres");
            entity.HasKey(e => e.CenterCode);

            entity.Property(e => e.CenterCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.CenterName)
                .HasMaxLength(200);

            // Index for searching
            entity.HasIndex(e => e.CenterName);
            entity.HasIndex(e => e.Dimension);
            entity.HasIndex(e => e.IsActive);
        });

        // CachedWarehouseStock configuration
        modelBuilder.Entity<CachedWarehouseStock>(entity =>
        {
            entity.ToTable("CachedWarehouseStocks");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.ItemCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.ItemName)
                .HasMaxLength(200);

            entity.Property(e => e.BarCode)
                .HasMaxLength(50);

            entity.Property(e => e.WarehouseCode)
                .HasMaxLength(20)
                .IsRequired();

            entity.Property(e => e.UoM)
                .HasMaxLength(20);

            entity.Property(e => e.InStock)
                .HasPrecision(18, 6);

            entity.Property(e => e.Committed)
                .HasPrecision(18, 6);

            entity.Property(e => e.Ordered)
                .HasPrecision(18, 6);

            entity.Property(e => e.Available)
                .HasPrecision(18, 6);

            // Unique index on ItemCode + WarehouseCode
            entity.HasIndex(e => new { e.WarehouseCode, e.ItemCode }).IsUnique();
            entity.HasIndex(e => e.WarehouseCode);
            entity.HasIndex(e => e.ItemCode);
            entity.HasIndex(e => e.BarCode);
            entity.HasIndex(e => e.LastSyncedAt);
        });

        // CachedIncomingPayment configuration
        modelBuilder.Entity<CachedIncomingPayment>(entity =>
        {
            entity.ToTable("CachedIncomingPayments");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.CardCode)
                .HasMaxLength(50);

            entity.Property(e => e.CardName)
                .HasMaxLength(200);

            entity.Property(e => e.DocCurrency)
                .HasMaxLength(10);

            entity.Property(e => e.CashSum)
                .HasPrecision(18, 6);

            entity.Property(e => e.CheckSum)
                .HasPrecision(18, 6);

            entity.Property(e => e.TransferSum)
                .HasPrecision(18, 6);

            entity.Property(e => e.CreditSum)
                .HasPrecision(18, 6);

            entity.Property(e => e.DocTotal)
                .HasPrecision(18, 6);

            entity.Property(e => e.DocTotalInDocumentCurrency)
                .HasPrecision(18, 6);

            entity.Property(e => e.Remarks)
                .HasMaxLength(500);

            entity.Property(e => e.TransferReference)
                .HasMaxLength(100);

            entity.Property(e => e.TransferAccount)
                .HasMaxLength(50);

            // Indexes
            entity.HasIndex(e => e.DocEntry).IsUnique();
            entity.HasIndex(e => e.DocNum);
            entity.HasIndex(e => e.CardCode);
            entity.HasIndex(e => e.DocDate);
            entity.HasIndex(e => e.LastSyncedAt);
        });

        // CachedInventoryTransfer configuration
        modelBuilder.Entity<CachedInventoryTransfer>(entity =>
        {
            entity.ToTable("CachedInventoryTransfers");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.FromWarehouse)
                .HasMaxLength(20);

            entity.Property(e => e.ToWarehouse)
                .HasMaxLength(20);

            entity.Property(e => e.Comments)
                .HasMaxLength(500);

            // Indexes
            entity.HasIndex(e => e.DocEntry).IsUnique();
            entity.HasIndex(e => e.DocNum);
            entity.HasIndex(e => e.FromWarehouse);
            entity.HasIndex(e => e.ToWarehouse);
            entity.HasIndex(e => e.DocDate);
            entity.HasIndex(e => e.LastSyncedAt);
        });

        // CacheSyncInfo configuration
        modelBuilder.Entity<CacheSyncInfo>(entity =>
        {
            entity.ToTable("CacheSyncInfo");
            entity.HasKey(e => e.CacheKey);

            entity.Property(e => e.CacheKey)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.LastError)
                .HasMaxLength(500);
        });

        // AuditLog configuration
        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.ToTable("AuditLogs");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Username)
                .HasMaxLength(100)
                .IsRequired();

            entity.Property(e => e.UserRole)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.Action)
                .HasMaxLength(100)
                .IsRequired();

            entity.Property(e => e.EntityType)
                .HasMaxLength(100);

            entity.Property(e => e.EntityId)
                .HasMaxLength(100);

            entity.Property(e => e.Details)
                .HasMaxLength(1000);

            entity.Property(e => e.IpAddress)
                .HasMaxLength(50);

            entity.Property(e => e.UserAgent)
                .HasMaxLength(500);

            entity.Property(e => e.PageUrl)
                .HasMaxLength(500);

            entity.Property(e => e.ErrorMessage)
                .HasMaxLength(1000);

            // Indexes for querying
            entity.HasIndex(e => e.Username);
            entity.HasIndex(e => e.Action);
            entity.HasIndex(e => e.Timestamp);
            entity.HasIndex(e => new { e.Timestamp, e.Username });
        });

        // AppSetting configuration
        modelBuilder.Entity<AppSetting>(entity =>
        {
            entity.ToTable("AppSettings");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Category)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.Key)
                .HasMaxLength(100)
                .IsRequired();

            entity.Property(e => e.Value)
                .HasColumnType("text")
                .IsRequired();

            entity.Property(e => e.DataType)
                .HasMaxLength(20)
                .IsRequired();

            entity.Property(e => e.Description)
                .HasMaxLength(500);

            entity.Property(e => e.LastModifiedBy)
                .HasMaxLength(100);

            // Unique index on key
            entity.HasIndex(e => e.Key).IsUnique();
            entity.HasIndex(e => e.Category);
        });

        // PodReportEmailSchedule configuration
        modelBuilder.Entity<PodReportEmailSchedule>(entity =>
        {
            entity.ToTable("PodReportEmailSchedules");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Name)
                .HasMaxLength(200)
                .IsRequired();

            entity.Property(e => e.Frequency)
                .HasMaxLength(20)
                .IsRequired();

            entity.Property(e => e.ToRecipients)
                .HasColumnType("text");

            entity.Property(e => e.CcRecipients)
                .HasColumnType("text");

            entity.Property(e => e.CreatedBy)
                .HasMaxLength(100);

            entity.Property(e => e.LastModifiedBy)
                .HasMaxLength(100);

            entity.HasIndex(e => e.Enabled);
        });

        modelBuilder.Entity<VanManagementReportEmailSchedule>(entity =>
        {
            entity.ToTable("VanManagementReportEmailSchedules");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Name)
                .HasMaxLength(200)
                .IsRequired();

            entity.Property(e => e.Frequency)
                .HasMaxLength(20)
                .IsRequired();

            // Schedules made before there was a choice send the management report, as they always did.
            entity.Property(e => e.Report)
                .HasMaxLength(20)
                .IsRequired()
                .HasDefaultValue(nameof(VanManagementReportEmailReport.Management));

            entity.Property(e => e.ToRecipients)
                .HasColumnType("text");

            entity.Property(e => e.CcRecipients)
                .HasColumnType("text");

            // A month, not an instant: the first of the month the last email carried.
            entity.Property(e => e.LastSentMonth)
                .HasColumnType("date");

            entity.Property(e => e.LastError)
                .HasMaxLength(1100);

            entity.Property(e => e.CreatedBy)
                .HasMaxLength(100);

            entity.Property(e => e.LastModifiedBy)
                .HasMaxLength(100);
        });

        // RouteAssignmentOverride configuration
        modelBuilder.Entity<RouteAssignmentOverride>(entity =>
        {
            entity.ToTable("RouteAssignmentOverrides");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.CardCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.CardName)
                .HasMaxLength(200);

            entity.Property(e => e.RouteName)
                .HasMaxLength(100)
                .IsRequired();

            entity.Property(e => e.Note)
                .HasMaxLength(500);

            entity.Property(e => e.CreatedBy)
                .HasMaxLength(100);

            // One row per shop per route: adding a shop twice is the same fact,
            // and an add and a removal for the same pair would contradict.
            entity.HasIndex(e => new { e.CardCode, e.RouteName })
                .IsUnique();

            entity.HasIndex(e => e.RouteName);
        });

        // CustomDeliveryRoute configuration
        modelBuilder.Entity<CustomDeliveryRoute>(entity =>
        {
            entity.ToTable("CustomDeliveryRoutes");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Name)
                .HasMaxLength(100)
                .IsRequired();

            entity.Property(e => e.Days)
                .HasMaxLength(100);

            entity.Property(e => e.Truck)
                .HasMaxLength(20);

            entity.Property(e => e.Note)
                .HasMaxLength(500);

            entity.Property(e => e.CreatedBy)
                .HasMaxLength(100);

            // Two routes with one name would be one route with contradictory stops.
            entity.HasIndex(e => e.Name).IsUnique();
        });

        // CustomerPortalUser configuration
        modelBuilder.Entity<CustomerPortalUser>(entity =>
        {
            entity.ToTable("CustomerPortalUsers");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.CardCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.CardName)
                .HasMaxLength(200);

            entity.Property(e => e.Email)
                .HasMaxLength(200);

            entity.Property(e => e.PasswordHash)
                .HasMaxLength(200)
                .IsRequired();

            entity.Property(e => e.PasswordSalt)
                .HasMaxLength(100);

            entity.Property(e => e.TwoFactorSecret)
                .HasMaxLength(100);

            entity.Property(e => e.ReceiveStatements)
                .HasDefaultValue(true)
                .IsRequired();

            entity.Property(e => e.EmailVerificationToken)
                .HasMaxLength(200);

            entity.Property(e => e.PasswordResetToken)
                .HasMaxLength(200);

            entity.Property(e => e.LastLoginIp)
                .HasMaxLength(50);

            entity.Property(e => e.PreviousPasswordHashes)
                .HasMaxLength(2000);

            entity.Property(e => e.Status)
                .HasMaxLength(20)
                .HasDefaultValue("Active");

            entity.Property(e => e.AccountStructure)
                .HasMaxLength(20)
                .HasDefaultValue("Single");

            // Unique index on CardCode
            entity.HasIndex(e => e.CardCode).IsUnique();
            entity.HasIndex(e => e.Email);
            entity.HasIndex(e => e.Status);

            // Relationship to linked accounts
            entity.HasMany(e => e.LinkedAccounts)
                .WithOne(e => e.CustomerPortalUser)
                .HasForeignKey(e => e.CustomerPortalUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // CustomerLinkedAccount configuration
        modelBuilder.Entity<CustomerLinkedAccount>(entity =>
        {
            entity.ToTable("CustomerLinkedAccounts");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.CardCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.CardName)
                .HasMaxLength(200);

            entity.Property(e => e.AccountType)
                .HasMaxLength(20)
                .HasDefaultValue("Main")
                .IsRequired();

            entity.Property(e => e.Currency)
                .HasMaxLength(10);

            entity.Property(e => e.ParentCardCode)
                .HasMaxLength(50);

            entity.Property(e => e.Description)
                .HasMaxLength(200);

            entity.Property(e => e.AllowedTransactions)
                .HasMaxLength(200)
                .HasDefaultValue("");

            // Indexes
            entity.HasIndex(e => e.CardCode);
            entity.HasIndex(e => e.CustomerPortalUserId);
            entity.HasIndex(e => new { e.CustomerPortalUserId, e.CardCode }).IsUnique();
            entity.HasIndex(e => e.AccountType);
            entity.HasIndex(e => e.ParentCardCode);
        });

        // CustomerSecurityLog configuration
        modelBuilder.Entity<CustomerSecurityLog>(entity =>
        {
            entity.ToTable("CustomerSecurityLogs");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.CardCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.Action)
                .HasMaxLength(100)
                .IsRequired();

            entity.Property(e => e.IpAddress)
                .HasMaxLength(50);

            entity.Property(e => e.UserAgent)
                .HasMaxLength(500);

            entity.Property(e => e.Details)
                .HasMaxLength(1000);

            entity.Property(e => e.FailureReason)
                .HasMaxLength(500);

            entity.Property(e => e.RequestId)
                .HasMaxLength(100);

            entity.Property(e => e.GeoLocation)
                .HasMaxLength(200);

            // Indexes for querying
            entity.HasIndex(e => e.CardCode);
            entity.HasIndex(e => e.Action);
            entity.HasIndex(e => e.Timestamp);
            entity.HasIndex(e => new { e.CardCode, e.Timestamp });
        });

        // CustomerRefreshToken configuration
        modelBuilder.Entity<CustomerRefreshToken>(entity =>
        {
            entity.ToTable("CustomerRefreshTokens");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.CardCode)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.TokenHash)
                .HasMaxLength(200)
                .IsRequired();

            entity.Property(e => e.CreatedByIp)
                .HasMaxLength(50);

            entity.Property(e => e.RevokedByIp)
                .HasMaxLength(50);

            entity.Property(e => e.ReplacedByToken)
                .HasMaxLength(200);

            entity.Property(e => e.UserAgent)
                .HasMaxLength(500);

            entity.Property(e => e.DeviceFingerprint)
                .HasMaxLength(200);

            // Indexes
            entity.HasIndex(e => e.CardCode);
            entity.HasIndex(e => e.TokenHash);
            entity.HasIndex(e => e.ExpiresAt);
        });

        // CustomerRateLimit configuration
        modelBuilder.Entity<CustomerRateLimit>(entity =>
        {
            entity.ToTable("CustomerRateLimits");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Identifier)
                .HasMaxLength(200)
                .IsRequired();

            entity.Property(e => e.IdentifierType)
                .HasMaxLength(20)
                .HasDefaultValue("IP");

            entity.Property(e => e.Endpoint)
                .HasMaxLength(100)
                .IsRequired();

            // Indexes
            entity.HasIndex(e => new { e.Identifier, e.Endpoint }).IsUnique();
            entity.HasIndex(e => e.WindowEnd);
        });

        // Seed default warehouses for fast initial load
        SeedDefaultWarehouses(modelBuilder);
    
        // Last, and it has to be last: it reads each property's configured column type to tell
        // an instant from a calendar day, so every HasColumnType above must already have run.
        UtcDateTimeConvention.Apply(modelBuilder);
    }

    private static void SeedDefaultWarehouses(ModelBuilder modelBuilder)
    {
        var seedTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        modelBuilder.Entity<CachedWarehouse>().HasData(
            new CachedWarehouse
            {
                WarehouseCode = "01",
                WarehouseName = "General Warehouse",
                Location = "Main",
                IsActive = true,
                LastSyncedAt = seedTime
            },
            new CachedWarehouse
            {
                WarehouseCode = "02",
                WarehouseName = "Warehouse 02",
                Location = "Secondary",
                IsActive = true,
                LastSyncedAt = seedTime
            },
            new CachedWarehouse
            {
                WarehouseCode = "03",
                WarehouseName = "Warehouse 03",
                Location = "Tertiary",
                IsActive = true,
                LastSyncedAt = seedTime
            }
        );
    }
}
