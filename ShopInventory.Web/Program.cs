using Blazored.LocalStorage;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using MediatR;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;
using Serilog;
using ShopInventory.Web.Features.Approvals;
using ShopInventory.Web.Configuration;
using ShopInventory.Web.Behaviors;
using ShopInventory.Web.Common.ProblemDetails;
using ShopInventory.Web.Components;
using ShopInventory.Web.Data;
using ShopInventory.Web.Health;
using ShopInventory.Web.Middleware;
using ShopInventory.Web.Services;
using System.Net;
using System.IO.Compression;

// Configure Serilog. Log files are kept for 31 days by their date, not by count: a day is split into
// another file whenever a new process finds the day's file still held by the one it replaces (an
// overlapped recycle or a deploy), so a 31-file limit kept only about two weeks.
// It is a bootstrap logger so that UseSerilog below closes its file and the host's logger carries on
// in the same one. A plain logger held its file until the process exited, which added a file every
// time the app started.
var logFileRetention = TimeSpan.FromDays(31);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
    .WriteTo.Console()
    .WriteTo.File(
        "logs/shopinventory-web-.log",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: null,
        retainedFileTimeLimit: logFileRetention)
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting ShopInventory Web Application");

    // Clean up old IIS stdout log files (older than 31 days)
    try
    {
        var logsDir = Path.Combine(AppContext.BaseDirectory, "logs");
        if (Directory.Exists(logsDir))
        {
            var cutoff = DateTime.UtcNow.AddDays(-31);
            foreach (var file in Directory.GetFiles(logsDir, "stdout_*"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    File.Delete(file);
            }
        }
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Failed to clean up old stdout log files");
    }

    var builder = WebApplication.CreateBuilder(args);

    // Validate customer portal JWT secret at startup — NO fallback to Jwt:SecretKey
    var customerPortalJwtSecret = builder.Configuration["CustomerPortal:JwtSecret"];
    if (string.IsNullOrWhiteSpace(customerPortalJwtSecret) ||
        customerPortalJwtSecret.StartsWith("${", StringComparison.Ordinal) ||
        customerPortalJwtSecret.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase) ||
        customerPortalJwtSecret.Length < 32)
    {
        throw new InvalidOperationException(
            "CustomerPortal:JwtSecret is missing, a placeholder, or shorter than 32 characters. " +
            "This secret MUST be configured independently from Jwt:SecretKey. " +
            "Set it via: dotnet user-secrets set \"CustomerPortal:JwtSecret\" \"<your-secret>\" or the CustomerPortal__JwtSecret environment variable.");
    }

    // Warn if customer portal secret is identical to staff JWT secret (compare hashes)
    var staffJwtSecret = builder.Configuration["Jwt:SecretKey"];
    if (!string.IsNullOrEmpty(staffJwtSecret) &&
        string.Equals(customerPortalJwtSecret, staffJwtSecret, StringComparison.Ordinal))
    {
        Log.Warning("SECURITY: CustomerPortal:JwtSecret and Jwt:SecretKey are identical. " +
            "Staff and customer portal tokens MUST use different signing keys. " +
            "Generate a separate secret for CustomerPortal:JwtSecret.");
    }
    else
    {
        Log.Information("Customer portal JWT secret validation passed (independently configured, length {Length})", customerPortalJwtSecret.Length);
    }

    // Use Serilog — read overrides from appsettings so production can further tune levels
    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        // A read cancelled because its page was left, logged by a service that logs every failure,
        // is the user moving on rather than a fault; see PageReads.
        .Filter.ByExcluding(logEvent => logEvent.Exception is OperationCanceledException && PageReads.HasLeft)
        .WriteTo.Console()
        .WriteTo.File(
            "logs/shopinventory-web-.log",
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: null,
            retainedFileTimeLimit: logFileRetention));

    // Add services to the container.
    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents(options =>
        {
            // Enable detailed errors for debugging (configured in appsettings)
            options.DetailedErrors = builder.Configuration.GetValue<bool>("DetailedErrors", false);

            // Circuit retention limits to cap memory usage from disconnected browsers. Each retained
            // circuit keeps its page's state; 100 is the framework default (it was 200), and a browser
            // that comes back after its circuit was dropped reloads the page.
            options.DisconnectedCircuitMaxRetained = 100;
            options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(3);

            // Max render batches the server will buffer while waiting for client acknowledgement.
            // Prevents runaway memory when a client falls behind.
            options.MaxBufferedUnacknowledgedRenderBatches = 10;
        })
        .AddHubOptions(options =>
        {
            // The default 32 KB is too small for a drawn signature, or for the names of a bulk POD
            // selection. The files themselves do not come this way; see BrowserUploads.
            options.MaximumReceiveMessageSize = 1024 * 1024; // 1 MB

            // Allow enough parallel invocations for bulk POD uploads (5 at a time + UI updates).
            options.MaximumParallelInvocationsPerClient = 10;
        });
    builder.Services.AddProblemDetails(options =>
    {
        options.CustomizeProblemDetails = ProblemDetailsDefaults.Customize;
    });
    builder.Services.AddExceptionHandler<ValidationExceptionHandler>();
    builder.Services.AddExceptionHandler<RequestInputExceptionHandler>();
    builder.Services.AddExceptionHandler<AuthorizationExceptionHandler>();
    builder.Services.AddExceptionHandler<RequestCanceledExceptionHandler>();
    builder.Services.AddExceptionHandler<DependencyExceptionHandler>();
    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

    // Add MudBlazor services
    builder.Services.AddMudServices();

    // A toast raised by code still running for a page the user has left is dropped; see PageReads.
    var mudSnackbar = builder.Services.Last(descriptor => descriptor.ServiceType == typeof(MudBlazor.ISnackbar));
    builder.Services.Remove(mudSnackbar);
    builder.Services.Add(ServiceDescriptor.Describe(
        typeof(MudBlazor.ISnackbar),
        sp => new PageAwareSnackbar(mudSnackbar.ImplementationFactory is { } factory
            ? (MudBlazor.ISnackbar)factory(sp)
            : (MudBlazor.ISnackbar)ActivatorUtilities.CreateInstance(sp, mudSnackbar.ImplementationType!)),
        mudSnackbar.Lifetime));
    builder.Services.AddScoped<PageLifetime>();

    // Add Blazored LocalStorage
    builder.Services.AddBlazoredLocalStorage();

    var postgresConnectionPolicy = builder.Configuration
        .GetSection(PostgresConnectionPolicyOptions.SectionName)
        .Get<PostgresConnectionPolicyOptions>()
        ?? new PostgresConnectionPolicyOptions();

    var defaultConnectionString = PostgresConnectionStringValidator.Validate(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        builder.Environment,
        postgresConnectionPolicy,
        "DefaultConnection");

    // Add PostgreSQL Database for caching products
    builder.Services.AddDbContextFactory<WebAppDbContext>(options =>
        options.UseNpgsql(defaultConnectionString));
    builder.Services.AddDataProtection()
        .PersistKeysToDbContext<WebAppDbContext>()
        .SetApplicationName("ShopInventory.Web");
    builder.Services.Configure<PostgresConnectionPolicyOptions>(builder.Configuration.GetSection(PostgresConnectionPolicyOptions.SectionName));
    builder.Services.AddSingleton<StartupReadinessSignal>();
    builder.Services.AddHealthChecks()
        .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("Process is running."), tags: ["live"])
        .AddCheck<StartupReadinessHealthCheck>("startup", tags: ["ready", "deploy-ready"])
        .AddCheck<WebAppDbHealthCheck>("database", tags: ["ready", "deploy-ready", "dependencies"])
        .AddCheck<WebAppSchemaHealthCheck>("schema", tags: ["ready", "deploy-ready", "dependencies"])
        .AddCheck<WebQuartzWorkersHealthCheck>("workers", tags: ["ready", "dependencies"])
        .AddCheck<ApiDependencyHealthCheck>("api", tags: ["dependencies"]);

    // Add Cascading Authentication State (for Blazor component-level auth)
    // Note: We don't use server-side cookie auth - auth is handled by our custom AuthStateProvider
    // from the browser's session (BrowserSessionStore). AuthorizeRouteView handles redirects for unauthenticated users.
    builder.Services.AddCascadingAuthenticationState();

    // Configure HttpClient for API calls with proper timeout and API key
    // Note: SAP queries can be very slow for large datasets, so we use a 5 minute timeout
    var apiKey = builder.Configuration["ApiSettings:ApiKey"] ?? "";
    var apiBaseUrl = builder.Configuration["ApiSettings:BaseUrl"] ?? "http://localhost:5106/";

    // Use IHttpClientFactory for proper HttpClient lifecycle management
    builder.Services.AddHttpClient("ShopInventoryApi", client =>
    {
        client.BaseAddress = new Uri(apiBaseUrl);
        client.Timeout = TimeSpan.FromMinutes(5); // 5 minutes for slow SAP price list syncs
        if (!string.IsNullOrEmpty(apiKey))
        {
            client.DefaultRequestHeaders.Add(CircuitApiKeyHandler.HeaderName, apiKey);
        }
        // Says which audience the API's maintenance lockout should judge these calls as. Every
        // client that reaches the API carries it, including the ones that only ever read: a
        // lockout that covered some of the portal's calls and not others would be worse than one
        // that covered none, because nobody could tell which they had hit.
        WebApiClientIdentity.IdentifyAsWebPortal(client);
    })
    // Off a request with no bearer token from a circuit, bar a proved portal customer's (WebApiCaller).
    .AddHttpMessageHandler(() => new CircuitApiKeyHandler())
    // Cache sweeps started with SapBackgroundPriority.Run tell the API they are background work,
    // so they cannot take the SAP slots it keeps for people. Other requests pass untouched.
    .AddHttpMessageHandler(() => new SapBackgroundPriorityHandler())
    // A page that binds its reads to its own life (PageReads) has them cancelled when it is left.
    .AddHttpMessageHandler(() => new PageReadCancellationHandler())
    // Says whether a circuit request came from the customer portal or a staff page (call timings).
    .AddHttpMessageHandler(() => new WebSurfaceHandler());

    builder.Services.AddHttpClient("ShopInventoryApiLongRunning", client =>
    {
        client.BaseAddress = new Uri(apiBaseUrl);
        client.Timeout = TimeSpan.FromMinutes(35); // Keep the admin UI waiting longer than the server-side sync window.
        if (!string.IsNullOrEmpty(apiKey))
        {
            client.DefaultRequestHeaders.Add(CircuitApiKeyHandler.HeaderName, apiKey);
        }
        WebApiClientIdentity.IdentifyAsWebPortal(client);
    })
    // Off a request with no bearer token from a circuit, bar a proved portal customer's (WebApiCaller).
    .AddHttpMessageHandler(() => new CircuitApiKeyHandler())
    .AddHttpMessageHandler(() => new SapBackgroundPriorityHandler())
    // A page that binds its reads to its own life (PageReads) has them cancelled when it is left.
    .AddHttpMessageHandler(() => new PageReadCancellationHandler())
    // Says whether a circuit request came from the customer portal or a staff page (call timings).
    .AddHttpMessageHandler(() => new WebSurfaceHandler());

    builder.Services.AddHttpClient("ShopInventoryApiUser", client =>
    {
        client.BaseAddress = new Uri(apiBaseUrl);
        client.Timeout = TimeSpan.FromMinutes(5);
        WebApiClientIdentity.IdentifyAsWebPortal(client);
    })
    .AddHttpMessageHandler(() => new PageReadCancellationHandler())
    // Says whether a circuit request came from the customer portal or a staff page (call timings).
    .AddHttpMessageHandler(() => new WebSurfaceHandler());

    builder.Services.AddSingleton(_ => new SalesOrderPodStatusCache(TimeProvider.System));
    builder.Services.AddHttpClient<IPodService, PodService>(client =>
    {
        client.BaseAddress = new Uri(apiBaseUrl);
        client.Timeout = TimeSpan.FromMinutes(35);
        if (!string.IsNullOrEmpty(apiKey))
        {
            client.DefaultRequestHeaders.Add(CircuitApiKeyHandler.HeaderName, apiKey);
        }
        WebApiClientIdentity.IdentifyAsWebPortal(client);
    })
    // Off a request with no bearer token from a circuit, bar a proved portal customer's (WebApiCaller).
    .AddHttpMessageHandler(() => new CircuitApiKeyHandler())
    .AddHttpMessageHandler(() => new PageReadCancellationHandler())
    // Says whether a circuit request came from the customer portal or a staff page (call timings).
    .AddHttpMessageHandler(() => new WebSurfaceHandler());

    // The scoped HttpClient every circuit calls the API through: the factory's client above, with
    // the circuit's own access token applied, and renewed, as each request leaves.
    builder.Services.AddCircuitApiClient("ShopInventoryApi");

    builder.Services.AddSingleton(services => new BrowserSessionStore(
        services.GetRequiredService<IDbContextFactory<WebAppDbContext>>(),
        services.GetRequiredService<IDataProtectionProvider>(),
        TimeProvider.System));
    builder.Services.AddScoped<IBrowserSession, BrowserSessionContext>();
    // One for the whole site: the request that brings a file is not on the circuit that waits for it.
    builder.Services.AddSingleton<BrowserUploads>();

    // Add Authentication State Provider
    builder.Services.AddScoped<CustomAuthStateProvider>();
    builder.Services.AddScoped<AuthenticationStateProvider>(sp => sp.GetRequiredService<CustomAuthStateProvider>());
    builder.Services.AddScoped<AuthenticatedDownloadProxy>();

    // Add Authentication services - configure to not redirect (Blazor handles auth via AuthorizeRouteView)
    builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = "BlazorServer";
    })
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, BlazorServerAuthHandler>("BlazorServer", null)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiBearerAuthenticationHandler>(ApiBearerAuthenticationHandler.SchemeName, null);
    builder.Services.AddAuthorizationCore();
    builder.Services.AddAuthorization();

    // MediatR 13+ is commercial and warns at every start without a licence key; the key comes from
    // user-secrets or the MediatR__LicenseKey environment variable (see SECRETS.md), as in the API.
    builder.Services.AddMediatR(cfg =>
    {
        cfg.RegisterServicesFromAssembly(typeof(Program).Assembly);

        var mediatRLicenseKey = builder.Configuration["MediatR:LicenseKey"];
        if (!string.IsNullOrWhiteSpace(mediatRLicenseKey))
        {
            cfg.LicenseKey = mediatRLicenseKey.Trim();
        }
    });
    builder.Services.AddValidatorsFromAssembly(typeof(Program).Assembly);
    builder.Services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
    builder.Services.AddTransient(typeof(IPipelineBehavior<,>), typeof(LoggingBehavior<,>));

    builder.Services.AddMemoryCache();

    // Add response compression for HTTP responses (static files, initial page load)
    builder.Services.AddResponseCompression(options =>
    {
        options.EnableForHttps = true;
        options.Providers.Add<BrotliCompressionProvider>();
        options.Providers.Add<GzipCompressionProvider>();
    });
    builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
    builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.SmallestSize);

    // Add application services
    builder.Services.AddScoped<IAuthService, AuthService>();
    builder.Services.AddScoped<IInvoiceService, InvoiceService>();
    builder.Services.AddScoped<IInventoryTransferCacheService, InventoryTransferCacheService>();
    builder.Services.AddScoped<IInventoryTransferService, InventoryTransferService>();
    builder.Services.AddScoped<IApprovalProcessService, ApprovalProcessService>();
    builder.Services.AddScoped<ICreditNoteApprovalService, CreditNoteApprovalService>();
    builder.Services.AddScoped<ISapTransferApprovalService, SapTransferApprovalService>();
    builder.Services.AddApprovalSources();
    builder.Services.AddScoped<IMarketBreakageService, MarketBreakageService>();
    builder.Services.AddScoped<IFactoryTransferService, FactoryTransferService>();
    builder.Services.AddScoped<IStockHistoryService, StockHistoryService>();
    builder.Services.AddScoped<IStockWriteOffService, StockWriteOffService>();
    builder.Services.AddScoped<ICountVarianceService, CountVarianceService>();
    builder.Services.AddScoped<IIncomingPaymentCacheService, IncomingPaymentCacheService>();
    builder.Services.AddScoped<IPaymentService, PaymentService>();
    builder.Services.AddScoped<IWarehouseStockCacheService, WarehouseStockCacheService>();
    builder.Services.AddScoped<IProductService, ProductService>();
    builder.Services.AddScoped<IPriceService, PriceService>();
    builder.Services.AddScoped<IBusinessPartnerPricingService, BusinessPartnerPricingService>();
    builder.Services.AddScoped<IBusinessPartnerService, BusinessPartnerService>();
    builder.Services.AddScoped<IMasterDataCacheService, MasterDataCacheService>();
    builder.Services.AddScoped<IGLAccountLedgerService, GLAccountLedgerService>();

    builder.Services.AddHttpContextAccessor();

    // Add audit and settings services
    builder.Services.AddScoped<WebClientAuditContext>();
    builder.Services.AddScoped<CircuitHandler, WebClientAuditCircuitHandler>();
    // Whether each circuit may call the API as the Web app; the keyed API clients take the key off a
    // circuit's tokenless requests unless it is a proved portal customer's (CircuitApiKeyHandler).
    builder.Services.AddScoped<WebApiCaller>();
    builder.Services.AddScoped<CircuitHandler, WebApiCallerCircuitHandler>();
    builder.Services.AddScoped<IAuditService, AuditService>();
    builder.Services.AddScoped<IAppSettingsService, AppSettingsService>();
    builder.Services.AddSingleton<IAppSettingsProvider, AppSettingsProvider>();

    // Add new feature services
    builder.Services.AddScoped<IReportService, ReportService>();
    builder.Services.AddScoped<IReportExportService, ReportExportService>();
    builder.Services.AddScoped<IDeliveryRouteDirectory, DeliveryRouteDirectory>();
    builder.Services.AddScoped<IGlobalSearchService, GlobalSearchService>();
    builder.Services.AddScoped<IUserManagementService, UserManagementService>();
    // SAP Business One's own user accounts, which are unrelated to this application's above.
    builder.Services.AddScoped<ISapUserAccountService, SapUserAccountService>();
    builder.Services.AddScoped<INotificationClientService, NotificationClientService>();
    builder.Services.AddScoped<IPushNotificationClientService, PushNotificationClientService>();
    builder.Services.AddScoped<INotificationHubService, NotificationHubService>();
    builder.Services.AddScoped<ISyncStatusClientService, SyncStatusClientService>();
    builder.Services.AddScoped<IExceptionCenterService, ExceptionCenterService>();
    builder.Services.AddScoped<ILiveTransactionService, LiveTransactionService>();
    builder.Services.AddScoped<ISystemHealthService, SystemHealthService>();
    builder.Services.AddScoped<ITransferListenerService, TransferListenerService>();
    builder.Services.AddScoped<ICallTimingsService, CallTimingsService>();

    // Add Sales Order, Purchase Order, Credit Note, and Quotation services
    builder.Services.AddScoped<ISalesOrderService, SalesOrderService>();
    builder.Services.AddScoped<IRouteCustomerService, RouteCustomerService>();
    builder.Services.AddScoped<IVanSalesOrderService, VanSalesOrderService>();
    builder.Services.AddScoped<IVanSalesCustomerAccountService, VanSalesCustomerAccountService>();
    builder.Services.AddScoped<IVanSalesDocumentService, VanSalesDocumentService>();
    // Customers' WhatsApp numbers and the invoices sent to them.
    builder.Services.AddScoped<ICustomerDocumentService, CustomerDocumentService>();
    builder.Services.AddScoped<IPurchaseOrderService, PurchaseOrderService>();
    builder.Services.AddScoped<IPurchaseRequestService, PurchaseRequestService>();
    builder.Services.AddScoped<IPurchaseQuotationService, PurchaseQuotationService>();
    builder.Services.AddScoped<IGoodsReceiptPurchaseOrderService, GoodsReceiptPurchaseOrderService>();
    builder.Services.AddScoped<IPurchaseInvoiceService, PurchaseInvoiceService>();
    builder.Services.AddScoped<ICreditNoteService, CreditNoteService>();
    builder.Services.AddScoped<IQuotationService, QuotationService>();

    // Add Merchandiser service
    builder.Services.AddScoped<IMerchandiserService, MerchandiserService>();

    // Add System services (Exchange Rates, Backups, Webhooks)
    builder.Services.AddScoped<IExchangeRateService, ExchangeRateService>();
    builder.Services.AddScoped<IBackupService, BackupService>();
    builder.Services.AddScoped<IMobileVersionPolicySettingsService, MobileVersionPolicySettingsService>();
    builder.Services.AddScoped<IMaintenanceService, MaintenanceService>();
    builder.Services.AddScoped<ISapAvailabilityService, SapAvailabilityService>();
    builder.Services.AddScoped<ISAPSettingsService, SAPSettingsService>();
    builder.Services.AddScoped<IFiscalisationSettingsService, FiscalisationSettingsService>();
    builder.Services.AddScoped<IOfflineSigningLeaseService, OfflineSigningLeaseService>();
    builder.Services.AddScoped<IFiscalisationConsoleService, FiscalisationConsoleService>();
    builder.Services.AddScoped<IWebhookService, WebhookService>();
    builder.Services.AddScoped<IWhatsAppAdminService, WhatsAppAdminService>();

    // Add Two-Factor Authentication service
    builder.Services.AddScoped<ITwoFactorWebService, TwoFactorWebService>();

    // Add Customer Portal services
    builder.Services.AddScoped<ICustomerLinkedAccountService, CustomerLinkedAccountService>();
    builder.Services.AddScoped<ICustomerAuthService, CustomerAuthService>();
    builder.Services.AddScoped<ICustomerPortalSessionService, CustomerPortalSessionService>();
    builder.Services.AddScoped<ICustomerStatementService, CustomerStatementService>();
    builder.Services.AddScoped<ICrateTrackingService, CrateTrackingService>();

    // Add Desktop Integration service (for viewing desktop app transactions)
    builder.Services.AddScoped<IDesktopIntegrationService, DesktopIntegrationService>();

    // Merchandiser timesheets. Van sales attendance is a separate service below, on purpose.
    builder.Services.AddScoped<ITimesheetService, TimesheetService>();

    // Van sales reporting — the departure compliance report and the route master
    builder.Services.AddScoped<IVanSalesReportService, VanSalesReportService>();

    // Retail shops — the business partner, warehouse and cost centre a till operator sells on
    builder.Services.AddScoped<IShopService, ShopService>();

    // Vending — the depots, their cashier accounts and the vendors they serve
    builder.Services.AddScoped<IVendingService, VendingService>();

    // Van sales check-in/check-out
    builder.Services.AddScoped<IVanSalesAttendanceService, VanSalesAttendanceService>();

    // Add Email service with MailKit
    builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("Email"));
    builder.Services.AddScoped<IEmailService, EmailService>();
    builder.Services.AddScoped<IPodReportEmailScheduleService, PodReportEmailScheduleService>();
    builder.Services.AddScoped<IPodReportEmailService, PodReportEmailService>();
    builder.Services.AddScoped<IVanManagementReportEmailScheduleService, VanManagementReportEmailScheduleService>();
    builder.Services.AddScoped<IVanManagementReportEmailService, VanManagementReportEmailService>();
    builder.Services.Configure<StatementEmailSettings>(builder.Configuration.GetSection("StatementEmails"));

    // Scheduled statement + POD report emails run on the clustered Quartz scheduler
    // (StatementEmailJob, PodReportEmailJob) instead of per-instance BackgroundService timers.
    builder.Services.AddShopInventoryWebQuartz(defaultConnectionString);

    // Add Theme, Localization, and Search services
    builder.Services.AddScoped<IThemeService, ThemeService>();
    builder.Services.AddScoped<ILocalizationService, LocalizationService>();

    // Which sidebar groups the user has collapsed. Per circuit rather than per
    // NavMenu: the shell rebuilds the nav when it crosses the md breakpoint.
    builder.Services.AddScoped<NavSectionState>();

    // Add AI service, with its own HttpClient for the provider
    builder.Services.AddAIService(builder.Configuration);

    // Add background service to preload cache on startup
    builder.Services.AddHostedService<CachePreloadService>();

    // Trims the customer portal's security log, expired tokens and stale rate-limit counters daily.
    builder.Services.AddHostedService<CustomerPortalRetentionService>();

    // Configure forwarded headers for IIS behind reverse proxy
    // This ensures the app correctly detects HTTPS scheme and client IP
    // when behind a load balancer or reverse proxy that terminates SSL
    var knownReverseProxies = builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [];
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        options.ForwardLimit = 1;
        options.RequireHeaderSymmetry = false;

        // The names the public proxies forward for. Any other X-Forwarded-Host is ignored.
        options.AllowedHosts = builder.Configuration.GetSection("ReverseProxy:ForwardedHosts").Get<string[]>() ?? [];

        foreach (var proxy in knownReverseProxies)
        {
            if (IPAddress.TryParse(proxy, out var address))
            {
                options.KnownProxies.Add(address);
            }
        }
    });

    var app = builder.Build();
    var startupReadiness = app.Services.GetRequiredService<StartupReadinessSignal>();

    // Topbar is rendered on every authenticated page. Resolve its application-level dependency
    // during startup so a missing registration fails the deployment warm-up instead of returning
    // a blank Blazor shell on every route.
    using (var topbarDependencyScope = app.Services.CreateScope())
    {
        _ = topbarDependencyScope.ServiceProvider.GetRequiredService<IGlobalSearchService>();
    }

    // Apply database migrations and seed default data
    try
    {
        using var scope = app.Services.CreateScope();
        await DatabaseInitializer.InitializeAsync(scope.ServiceProvider);

        // Provision the Quartz job-store tables before the scheduler starts.
        await ShopInventory.Web.Services.QuartzSchema.EnsureAsync(defaultConnectionString, "ShopInventoryWeb");
    }
    catch (Exception ex)
    {
        startupReadiness.MarkFailed(ex);
        throw;
    }

    // Load cached application settings (CompanyName, DateFormat, etc.)
    try
    {
        await app.Services.GetRequiredService<IAppSettingsProvider>().ReloadAsync();
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Could not load cached application settings — will use defaults until database is available");
    }

    startupReadiness.MarkReady();

    // Configure the HTTP request pipeline.

    // ForwardedHeaders MUST be first - before any middleware that checks scheme/host/IP
    // This is critical for IIS behind a reverse proxy (e.g., load balancer terminating SSL)
    app.UseForwardedHeaders();

    app.UseResponseCompression();

    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        app.UseHsts();
    }
    app.UseStatusCodePages(async statusCodeContext =>
    {
        var httpContext = statusCodeContext.HttpContext;
        var statusCode = httpContext.Response.StatusCode;
        if (statusCode < StatusCodes.Status400BadRequest
            || httpContext.Response.HasStarted
            || !ProblemDetailsDefaults.ShouldWriteProblemDetails(httpContext))
        {
            return;
        }

        var problemDetailsService = httpContext.RequestServices.GetRequiredService<IProblemDetailsService>();
        var problemDetails = new ProblemDetails
        {
            Status = statusCode,
            Type = ProblemDetailsDefaults.GetType(statusCode)
        };

        await ProblemDetailsDefaults.WriteAsync(
            problemDetailsService,
            httpContext,
            null,
            problemDetails,
            httpContext.RequestAborted);
    });

    // Swagger proxy - must be before security middleware to avoid interference
    app.UseSwaggerProxy();

    // Security middleware - order matters!
    app.UseSimpleRateLimit();         // Rate limiting first (DDoS protection)
    app.UseWebRequestValidation();    // Block malicious requests
    app.UseWebSecurityHeaders();      // Add security headers to all responses
    app.UseMiddleware<FontCacheMiddleware>();

    // Add Serilog request logging
    app.UseSerilogRequestLogging(options => options.GetLevel = RequestLogLevels.For);

    // Only redirect to HTTPS if the request is actually HTTP
    // With ForwardedHeaders configured, this correctly detects the original scheme
    app.UseHttpsRedirection();

    app.UseStaticFiles();

    app.UseAuthentication();
    app.UseAuthorization();

    app.UseAntiforgery();

    app.MapHealthChecks("/health/live", new HealthCheckOptions
    {
        Predicate = registration => registration.Tags.Contains("live")
    }).AllowAnonymous();

    app.MapHealthChecks("/health/deploy-ready", new HealthCheckOptions
    {
        Predicate = registration => registration.Tags.Contains("deploy-ready")
    }).AllowAnonymous();

    app.MapHealthChecks("/health/ready", new HealthCheckOptions
    {
        Predicate = registration => registration.Tags.Contains("ready")
    }).AllowAnonymous();

    app.MapHealthChecks("/health/dependencies", new HealthCheckOptions
    {
        Predicate = registration => registration.Tags.Contains("dependencies")
    }).AllowAnonymous();

    app.MapStaticAssets();
    // AllowAnonymous at the endpoint level so the HTTP pipeline always renders the
    // Blazor HTML shell (App.razor) regardless of [Authorize] attributes on pages.
    // With prerender:false, no sensitive content is rendered during SSR anyway.
    // Actual authorization is enforced by AuthorizeRouteView + CustomAuthStateProvider
    // after the SignalR circuit connects and the browser's session is read.
    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode()
        .AllowAnonymous();

    app.MapBrowserSessionCookies();

    // Files chosen on a page. The ticket is the permission; see BrowserUploads.
    app.MapPost(BrowserUploads.PathPrefix + "{ticket}", (string ticket, HttpContext context, BrowserUploads uploads) =>
        uploads.AcceptAsync(ticket, context)).AllowAnonymous();

    // Minimal API endpoint for backup file downloads.
    app.MapGet("/download/backup/{id:int}", async (
        int id,
        HttpContext httpContext,
        AuthenticatedDownloadProxy proxy,
        CancellationToken ct) =>
        await proxy.ProxyAsync(
            httpContext,
            $"api/backup/{id}/download",
            $"backup-{id}.bak",
            ["Admin"],
            ct))
        .RequireAuthorization(new AuthorizeAttribute
        {
            AuthenticationSchemes = ApiBearerAuthenticationHandler.SchemeName,
            Roles = "Admin"
        });

    // Minimal API endpoint for POD file viewing/downloads.
    // Streams the file directly via HTTP, bypassing the SignalR connection
    // which cannot handle large binary payloads (images/PDFs).
    app.MapGet("/download/pod/{docEntry:int}/{attachmentId:int}", async (
        int docEntry,
        int attachmentId,
        HttpContext httpContext,
        AuthenticatedDownloadProxy proxy,
        CancellationToken ct) =>
        await proxy.ProxyAsync(
            httpContext,
            $"api/invoice/{docEntry}/attachments/{attachmentId}/download",
            $"pod-{attachmentId}",
            ["Admin", "Cashier", "PodOperator", "Operator", "Driver", "SalesRep", "Manager"],
            ct))
        .RequireAuthorization(new AuthorizeAttribute
        {
            AuthenticationSchemes = ApiBearerAuthenticationHandler.SchemeName,
            Roles = "Admin,Cashier,PodOperator,Operator,Driver,SalesRep,Manager"
        });

    // Minimal API endpoint for external purchase order file viewing/downloads.
    // Physical PO uploads come from the backend document system and need the
    // factory-configured API client to stream them back through the web app.
    app.MapGet("/download/purchase-order/{attachmentId:int}", async (
        int attachmentId,
        HttpContext httpContext,
        AuthenticatedDownloadProxy proxy,
        CancellationToken ct) =>
        await proxy.ProxyAsync(
            httpContext,
            $"api/document/attachments/{attachmentId}/download",
            $"purchase-order-{attachmentId}",
            ["Admin", "Manager", "Cashier", "Merchandiser", "SalesRep", "MerchandiserPurchaseOrderViewer"],
            ct))
        .RequireAuthorization(new AuthorizeAttribute
        {
            AuthenticationSchemes = ApiBearerAuthenticationHandler.SchemeName,
            Roles = "Admin,Manager,Cashier,Merchandiser,SalesRep,MerchandiserPurchaseOrderViewer"
        });

    // Photos and papers on a crate POD, GRV or opening balance. The API decides which of them this
    // person may open; the roles here are the crate pages' own.
    app.MapGet("/download/crate-attachment/{attachmentId:int}", async (
        int attachmentId,
        HttpContext httpContext,
        AuthenticatedDownloadProxy proxy,
        CancellationToken ct) =>
        await proxy.ProxyAsync(
            httpContext,
            $"api/document/attachments/{attachmentId}/download",
            $"crate-attachment-{attachmentId}",
            ShopInventory.Web.Data.UserRoles.CrateAttachmentRoles.Split(','),
            ct))
        .RequireAuthorization(new AuthorizeAttribute
        {
            AuthenticationSchemes = ApiBearerAuthenticationHandler.SchemeName,
            Roles = ShopInventory.Web.Data.UserRoles.CrateAttachmentRoles
        });

    // Files attached to a SAP-held credit memo draft, streamed from SAP through the API. The same
    // shape as the POD route above: the page turns the response into a blob URL for its viewer.
    // Whoever may open the page may open its files, so both read the page's own role list; the API
    // narrows a stage-scoped role to the requests at its stages.
    app.MapGet("/download/credit-note-approval/{code:int}/{lineNum:int}", async (
        int code,
        int lineNum,
        HttpContext httpContext,
        AuthenticatedDownloadProxy proxy,
        CancellationToken ct) =>
        await proxy.ProxyAsync(
            httpContext,
            $"api/credit-note-approvals/{code}/attachments/{lineNum}/download",
            $"credit-note-draft-{code}-{lineNum}",
            ShopInventory.Web.Data.UserRoles.CreditNoteApprovalRoles.Split(','),
            ct))
        .RequireAuthorization(new AuthorizeAttribute
        {
            AuthenticationSchemes = ApiBearerAuthenticationHandler.SchemeName,
            Roles = ShopInventory.Web.Data.UserRoles.CreditNoteApprovalRoles
        });

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}
