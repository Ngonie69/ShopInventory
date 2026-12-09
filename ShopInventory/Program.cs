using Asp.Versioning;
using Asp.Versioning.ApiExplorer;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using FluentValidation;
using MediatR;
using Serilog;
using ShopInventory.Common.Idempotency;
using ShopInventory.Authentication;
using ShopInventory.Behaviors;
using ShopInventory.Common.Caching;
using ShopInventory.Common.ProblemDetails;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Features.RateLimit;
using ShopInventory.Data;
using ShopInventory.Features.AppVersion;
using ShopInventory.Features.InventoryTransfers;
using ShopInventory.Features.Maintenance;
using ShopInventory.Features.InventoryTransfers.Queries.GetPendingRequestEdits;
using ShopInventory.Features.VanSalesCompatibility;
using ShopInventory.Features.VanSalesCustomerAuth;
using ShopInventory.Features.VanSalesOrders;
using ShopInventory.Health;
using ShopInventory.Middleware;
using ShopInventory.Models;
using ShopInventory.Services;
using ShopInventory.Services.CallTimings;
using ShopInventory.Common.Fiscalization;
using ShopInventory.Services.Fiscalisation;
using ShopInventory.Services.SlHealth;
using ShopInventory.Services.Telematics;
using System.IO.Compression;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.RateLimiting;
using ApiProblemDetails = ShopInventory.Common.ProblemDetails.ProblemDetailsDefaults;

// Configure Serilog. Log files are kept for 31 days by their date, not by count: a day is split into
// another file whenever a new process finds the day's file still held by the one it replaces (an
// overlapped recycle or a deploy), so a 31-file limit kept only about two weeks.
// It is a bootstrap logger so that UseSerilog below closes its file and the host's logger carries on
// in the same one. A plain logger held its file until the process exited, which added a file every
// time the API started.
var logFileRetention = TimeSpan.FromDays(31);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
    .WriteTo.Console()
    .WriteTo.File(
        "logs/shopinventory-api-.log",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: null,
        retainedFileTimeLimit: logFileRetention)
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting ShopInventory API");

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

    var threadPoolPerformanceOptions = builder.Configuration
        .GetSection(ThreadPoolPerformanceOptions.SectionName)
        .Get<ThreadPoolPerformanceOptions>()
        ?? new ThreadPoolPerformanceOptions();
    ApplyThreadPoolTuning(threadPoolPerformanceOptions);

    // Maximum accepted request body size. POD/crate-POD image uploads are the largest
    // payloads the app accepts. Under IIS in-process hosting the per-endpoint
    // [RequestSizeLimit] attribute is a no-op (the body-size feature is read-only), so
    // the limit must be applied at the server level. Kestrel is configured to match for
    // parity when running outside IIS (e.g. local development).
    const long MaxRequestBodyBytes = 20L * 1024 * 1024; // 20 MB
    builder.Services.Configure<IISServerOptions>(options => options.MaxRequestBodySize = MaxRequestBodyBytes);
    builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = MaxRequestBodyBytes);

    // Use Serilog — read overrides from appsettings so production can further tune levels
    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Enrich.With<ShopInventory.Common.Logging.TraceSuffixEnricher>()
        .WriteTo.Console()
        .WriteTo.File(
            "logs/shopinventory-api-.log",
            outputTemplate: ShopInventory.Common.Logging.TraceSuffixEnricher.OutputTemplate,
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: null,
            retainedFileTimeLimit: logFileRetention));

    // Add services to the container.
    builder.Services.AddControllers()
        .AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.NumberHandling =
                System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString;
        });
    builder.Services.Configure<ApiBehaviorOptions>(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            var problemDetails = new ValidationProblemDetails(context.ModelState)
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "One or more validation errors occurred.",
                Type = ApiProblemDetails.GetType(StatusCodes.Status400BadRequest),
                Detail = "The request contains validation errors."
            };
            ApiProblemDetails.Apply(context.HttpContext, problemDetails);

            return new BadRequestObjectResult(problemDetails)
            {
                ContentTypes = { "application/problem+json" }
            };
        };
    });
    builder.Services.AddProblemDetails(options =>
    {
        options.CustomizeProblemDetails = ApiProblemDetails.Customize;
    });
    builder.Services.AddExceptionHandler<ValidationExceptionHandler>();
    builder.Services.AddExceptionHandler<RequestInputExceptionHandler>();
    builder.Services.AddExceptionHandler<AuthorizationExceptionHandler>();
    builder.Services.AddExceptionHandler<RequestCanceledExceptionHandler>();
    builder.Services.AddExceptionHandler<SapExceptionHandler>();
    builder.Services.AddExceptionHandler<DependencyExceptionHandler>();
    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddEndpointsApiExplorer();
    // AV0013 wants an explicit .AddMvc() for controller-based versioning. AddApiExplorer() below
    // already calls it — every MVC versioning service is registered either way, and adding the call
    // ourselves only registers ApplyContentTypeVersionActionFilter a second time, so the filter would
    // run twice on every action. The analyzer is matching on the syntax, not on what is registered.
#pragma warning disable AV0013
    builder.Services.AddApiVersioning(options =>
    {
        options.DefaultApiVersion = new ApiVersion(1, 0);
        options.AssumeDefaultVersionWhenUnspecified = true;
        options.ReportApiVersions = true;
        options.ApiVersionReader = ApiVersionReader.Combine(
            new HeaderApiVersionReader("X-API-Version"),
            new QueryStringApiVersionReader("api-version"));
    }).AddApiExplorer(options =>
    {
        options.GroupNameFormat = "'v'VVV";
        options.SubstituteApiVersionInUrl = false;
        // Swagger documents only the query-string parameter. The X-API-Version header is still
        // accepted, but showing both gave every operation two free-text version boxes, and a browser
        // autofill put the API key in one and a page title in the other, so login failed with
        // AmbiguousApiVersion.
        options.ApiVersionParameterSource = new QueryStringApiVersionReader("api-version");
    });
#pragma warning restore AV0013
    builder.Services.AddTransient<IConfigureOptions<Swashbuckle.AspNetCore.SwaggerGen.SwaggerGenOptions>, ConfigureSwaggerOptions>();

    // Add response compression for bandwidth savings on JSON payloads
    builder.Services.AddResponseCompression(options =>
    {
        options.EnableForHttps = true;
        options.Providers.Add<BrotliCompressionProvider>();
        options.Providers.Add<GzipCompressionProvider>();
        options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
            ["application/json", "application/xml", "text/plain"]);
    });
    builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
        options.Level = CompressionLevel.Fastest);
    builder.Services.Configure<GzipCompressionProviderOptions>(options =>
        options.Level = CompressionLevel.Fastest);

    var knownReverseProxies = builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [];
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        options.ForwardLimit = 1;
        options.RequireHeaderSymmetry = false;

        foreach (var proxy in knownReverseProxies)
        {
            if (System.Net.IPAddress.TryParse(proxy, out var address))
            {
                options.KnownProxies.Add(address);
            }
        }
    });

    // Add memory cache for expensive queries and SAP call results
    builder.Services.AddMemoryCache();

    // Lookups whose loader should run once however many requests miss together. Local only: there
    // is no distributed cache, and one node serves traffic. Hits are JSON copies unless the type is
    // marked immutable, so an object? value comes back as a JsonElement — keep ReportService's
    // row dictionaries and the detached statement builds on IMemoryCache.
    builder.Services.AddHybridCache();

    var postgresConnectionPolicy = builder.Configuration
        .GetSection(PostgresConnectionPolicyOptions.SectionName)
        .Get<PostgresConnectionPolicyOptions>()
        ?? new PostgresConnectionPolicyOptions();

    var defaultConnectionString = PostgresConnectionStringValidator.Validate(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        builder.Environment,
        postgresConnectionPolicy,
        "DefaultConnection");

    // Npgsql keeps one pool per distinct connection string, and the inventory lock service, the leader
    // elector and the latency check read this key themselves. They must see the capped string, or each
    // opens a second pool at the uncapped size.
    builder.Configuration["ConnectionStrings:DefaultConnection"] = defaultConnectionString;

    // Configure PostgreSQL Database
    builder.Services.AddDbContext<ApplicationDbContext>(options =>
    {
        // Tracking is left at the EF default deliberately. This used to default to NoTracking for
        // read-heavy workloads, on the understanding that writes would opt back in — but a handler
        // that loads an entity, changes it and saves gets no error when it forgets, it just writes
        // nothing at all. That silently lost inventory transfer approvals (posted to SAP, still
        // shown awaiting approval) and daily stock snapshot adjustments, among others. Reads carry
        // AsNoTracking explicitly in the places it pays for itself, which is where the decision
        // belongs; the Web app has always run this way.
        options.UseNpgsql(defaultConnectionString);
    });
    builder.Services.AddDataProtection()
        .PersistKeysToDbContext<ApplicationDbContext>()
        .SetApplicationName("ShopInventory.Api");
    builder.Services.AddSingleton<StartupReadinessSignal>();
    builder.Services.AddSingleton<RuntimeInstanceIdentity>();
    // Registered ahead of the Quartz scheduler, so a node reads the SAP switch before any job can post.
    builder.Services.AddSingleton<SapConnectionSwitch>();
    builder.Services.AddHostedService<SapConnectionSwitchRefresher>();
    // The cluster's record of SAP outages, read before any job can post for the same reason.
    builder.Services.AddSingleton<SapAvailability>();
    builder.Services.AddHostedService<SapAvailabilityRefresher>();
    builder.Services.AddScoped<SapAvailabilityProbe>();
    // SL Health's view of the same Service Layer, read every 15 seconds beside the two above. It explains
    // an outage and backs up the probe; nothing waits on it, and with SlHealth:Url or SlHealth:Token
    // empty nothing is ever asked.
    builder.Services.AddSlHealth(builder.Configuration);
    builder.Services.AddSingleton<SapCircuitBreakerState>();
    // Retained as a Postgres advisory-lock primitive used by the price-catalog sync command
    // handlers to prevent concurrent syncs (a scheduled Quartz run vs a manual trigger).
    builder.Services.AddSingleton<BackgroundWorkerLeaderElector>();
    builder.Services.AddHealthChecks()
        .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("Process is running."), tags: ["live"])
        .AddCheck<StartupReadinessHealthCheck>("startup", tags: ["ready", "deploy-ready"])
        .AddCheck<ApplicationDbHealthCheck>("database", tags: ["ready", "deploy-ready", "dependencies"])
        .AddCheck<DatabaseConnectionLatencyHealthCheck>("db-latency", tags: ["ready", "deploy-ready", "dependencies"])
        .AddCheck<ApplicationSchemaHealthCheck>("schema", tags: ["ready", "deploy-ready", "dependencies"])
        .AddCheck<OperationalSyncHealthCheck>("operations", tags: ["ready", "dependencies"])
        .AddCheck<QuartzWorkersHealthCheck>("workers", tags: ["ready", "dependencies"])
        .AddCheck<QueuePressureHealthCheck>("queues", tags: ["dependencies"])
        .AddCheck<ThreadPoolPressureHealthCheck>("thread-pool", tags: ["ready", "deploy-ready", "dependencies"])
        .AddCheck<ApiKeyExpiryHealthCheck>("api-keys", tags: ["dependencies"])
        .AddCheck<VanSalesReceiptIngestHealthCheck>("van-receipt-ingest", tags: ["dependencies"])
        .AddCheck<SapDependencyHealthCheck>("sap", tags: ["dependencies"])
        .AddCheck<TransferListenerHealthCheck>("transfer-listener", tags: ["dependencies"])
        .AddCheck<AttachmentStorageHealthCheck>("attachment-storage", tags: ["dependencies"])
        // The session customer documents and the daily sales report go from. Its reading is reused for
        // a minute, so this endpoint does not ask the gateway on every poll. See WhatsAppSessionWatch.
        .AddCheck<WhatsAppSessionHealthCheck>("whatsapp", tags: ["dependencies"]);
    // The test write behind the attachment-storage check. The check only reads its last result, so a
    // dead share cannot hold up /api/health. See AttachmentStorageMonitor.
    builder.Services.AddSingleton<AttachmentStorageMonitor>();
    builder.Services.AddHostedService<AttachmentStorageProbeService>();
    // While the store cannot take uploads they are kept on this server's disk, and moved into the store
    // once it answers. See AttachmentSpool.
    builder.Services.AddSingleton<AttachmentSpool>();
    builder.Services.AddHostedService<AttachmentSpoolMoverService>();

    // Configure Swagger with version-aware API metadata.
    builder.Services.AddSwaggerGen();

    // Configure settings
    builder.Services.Configure<PostgresConnectionPolicyOptions>(builder.Configuration.GetSection(PostgresConnectionPolicyOptions.SectionName));
    builder.Services.Configure<ThreadPoolPerformanceOptions>(builder.Configuration.GetSection(ThreadPoolPerformanceOptions.SectionName));
    builder.Services.Configure<SAPSettings>(builder.Configuration.GetSection("SAP"));
    builder.Services.Configure<SapAvailabilitySettings>(builder.Configuration.GetSection(SapAvailabilitySettings.SectionName));
    builder.Services.Configure<JwtSettings>(builder.Configuration.GetSection("Jwt"));
    builder.Services.Configure<RateLimitSettings>(builder.Configuration.GetSection("RateLimit"));
    builder.Services.Configure<SecuritySettings>(builder.Configuration.GetSection("Security"));
    builder.Services.Configure<PasswordPolicySettings>(builder.Configuration.GetSection(PasswordPolicySettings.SectionName));
    builder.Services.Configure<VanSalesCustomerAuthSettings>(builder.Configuration.GetSection("VanSalesCustomerAuth"));
    builder.Services.Configure<TaxSettings>(builder.Configuration.GetSection(TaxSettings.SectionName));
    // Bound through AddOptions rather than Configure so the list can be validated at startup.
    // MonitoredWarehouses carries no code-level default — a default would be appended to the
    // configured list rather than replacing it — so an empty one has to be refused loudly here
    // instead of silently snapshotting no warehouses. See DailyStockSettingsValidation.
    builder.Services.AddOptions<DailyStockSettings>()
        .Bind(builder.Configuration.GetSection("DailyStock"))
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<DailyStockSettings>, DailyStockSettingsValidation>();
    builder.Services.Configure<DesktopSalePostingSettings>(
        builder.Configuration.GetSection(DesktopSalePostingSettings.SectionName));
    builder.Services.Configure<VanSalesPostingSettings>(
        builder.Configuration.GetSection(VanSalesPostingSettings.SectionName));
    builder.Services.Configure<PodReportCacheSettings>(
        builder.Configuration.GetSection(PodReportCacheSettings.SectionName));
    builder.Services.Configure<CreditNoteSyncSettings>(
        builder.Configuration.GetSection(CreditNoteSyncSettings.SectionName));
    builder.Services.Configure<CreditNoteFiscalisationSettings>(
        builder.Configuration.GetSection(CreditNoteFiscalisationSettings.SectionName));
    builder.Services.Configure<CreditNoteApprovalSettings>(
        builder.Configuration.GetSection(CreditNoteApprovalSettings.SectionName));
    builder.Services.Configure<InvoiceFiscalisationRetrySettings>(
        builder.Configuration.GetSection(InvoiceFiscalisationRetrySettings.SectionName));
    builder.Services.Configure<FiscalReceiptPickupSettings>(
        builder.Configuration.GetSection(FiscalReceiptPickupSettings.SectionName));
    builder.Services.Configure<CreditLimitSettings>(
        builder.Configuration.GetSection(CreditLimitSettings.SectionName));
    builder.Services.Configure<MarketBreakageSettings>(
        builder.Configuration.GetSection(MarketBreakageSettings.SectionName));
    builder.Services.Configure<StockWriteOffSettings>(
        builder.Configuration.GetSection(StockWriteOffSettings.SectionName));
    builder.Services.Configure<MobileVersionPolicyOptions>(builder.Configuration.GetSection(MobileVersionPolicyOptions.SectionName));

    // Get JWT settings for authentication configuration
    var jwtSettings = builder.Configuration.GetSection("Jwt").Get<JwtSettings>()
        ?? throw new InvalidOperationException("JWT settings are not configured");

    // Validate staff JWT secret at startup
    if (string.IsNullOrWhiteSpace(jwtSettings.SecretKey) ||
        jwtSettings.SecretKey.StartsWith("${", StringComparison.Ordinal) ||
        jwtSettings.SecretKey.Length < 32)
    {
        throw new InvalidOperationException(
            "Jwt:SecretKey is missing, a placeholder, or shorter than 32 characters. " +
            "Set it via: dotnet user-secrets set \"Jwt:SecretKey\" \"<your-secret>\" or the JWT__SecretKey environment variable.");
    }

    Log.Information("Staff JWT secret validation passed (Jwt:SecretKey configured, length {Length})", jwtSettings.SecretKey.Length);

    // Configure JWT Authentication
    builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings.Issuer,
            ValidAudience = jwtSettings.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.SecretKey)),
            ClockSkew = TimeSpan.FromMinutes(1) // Reduced clock skew for tighter security
        };

        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                // A hub connection cannot always send a header. See HubAccessToken.
                var token = HubAccessToken.FromQuery(context.Request.Path, context.Request.Query);
                if (token is not null)
                {
                    context.Token = token;
                }

                return Task.CompletedTask;
            },
            OnAuthenticationFailed = context =>
            {
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();

                if (context.Exception is SecurityTokenExpiredException expiredException)
                {
                    logger.LogDebug(
                        "Expired JWT rejected for {Path}. Expired at {ExpiresUtc:O}.",
                        context.Request.Path,
                        expiredException.Expires);
                    return Task.CompletedTask;
                }

                logger.LogWarning("JWT authentication failed: {Error}", context.Exception.Message);
                return Task.CompletedTask;
            },
            OnTokenValidated = context =>
            {
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();
                var username = context.Principal?.Identity?.Name;
                logger.LogDebug("Token validated for user: {Username}", username);
                return Task.CompletedTask;
            }
        };
    })
    .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
        AuthenticationSchemes.ApiKey, options => { });

    builder.Services.AddApiAuthorizationPolicies();
    builder.Services.AddServiceKeyAuthorizationPolicy();

    // A bare [Authorize] means a member of staff: van sales customer tokens share the staff signing
    // key and would otherwise satisfy it. See StaffDefaultPolicy.
    builder.Services.AddStaffDefaultAuthorizationPolicy();

    // Configure Rate Limiting for DDoS protection.
    //
    // The limits are read per request from IRateLimitConfigStore rather than captured here, so that
    // PUT /api/RateLimit/config actually moves them. The store answers from a snapshot it refreshes
    // in the background, so this costs no database work on the request path. See the store for what
    // a change does and does not reach.
    builder.Services.AddSingleton<IRateLimitConfigStore, RateLimitConfigStore>();

    // The clock, injectable so that the maintenance window and anything else that turns on "has
    // this passed yet" can be tested without waiting for it.
    builder.Services.AddSingleton(TimeProvider.System);

    // The maintenance lockout. A singleton for the same reason the rate limit store is: it
    // is read on the path of every request and must answer without touching the database. See
    // IMaintenanceStore for why this lives in SystemConfigs and not in configuration.
    builder.Services.AddSingleton<IMaintenanceStore, MaintenanceStore>();

    var securitySettings = builder.Configuration.GetSection("Security").Get<SecuritySettings>()
        ?? new SecuritySettings();

    builder.Services.AddApiRateLimiting(securitySettings);

    // SignalR for real-time notifications
    builder.Services.AddSignalR();

    // Configure CORS
    builder.Services.AddCors(options =>
    {
        options.AddPolicy("AllowConfiguredOrigins", policy =>
        {
            if (securitySettings.AllowedOrigins.Count > 0)
            {
                policy.WithOrigins(securitySettings.AllowedOrigins.ToArray())
                      .WithHeaders("Content-Type", "Authorization", "X-API-Key", "X-Requested-With", "Accept")
                      .WithMethods("GET", "POST", "PUT", "DELETE", "PATCH", "OPTIONS")
                      .AllowCredentials()
                      .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
            }
            else
            {
                // Default restrictive policy for development
                policy.WithOrigins("https://localhost:5001", "http://localhost:5000")
                      .WithHeaders("Content-Type", "Authorization", "X-API-Key", "X-Requested-With", "Accept")
                      .WithMethods("GET", "POST", "PUT", "DELETE", "PATCH", "OPTIONS");
            }
        });
    });

    // Register IHttpContextAccessor for audit service
    builder.Services.AddHttpContextAccessor();

    // Register MediatR + pipeline behaviors. MediatR 13+ is commercial and warns at every start
    // without a licence key; the key is a secret like any other, so it comes from user-secrets or
    // the MediatR__LicenseKey environment variable (see SECRETS.md), never appsettings.json.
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

    // Register audit service
    builder.Services.AddScoped<IAuditService, AuditService>();
    builder.Services.AddScoped<IInventoryTransferApprovalService, InventoryTransferApprovalService>();
    builder.Services.AddScoped<ITransferWarehouseAuthorizer, TransferWarehouseAuthorizer>();
    builder.Services.AddScoped<ShopInventory.Features.InventoryTransfers.SapApproval.ISapTransferApprovalRoutes, ShopInventory.Features.InventoryTransfers.SapApproval.SapTransferApprovalRoutes>();
    builder.Services.AddScoped<ShopInventory.Features.InventoryTransfers.SapApproval.ISapDraftApprovalNotice, ShopInventory.Features.InventoryTransfers.SapApproval.SapDraftApprovalNotice>();
    builder.Services.AddScoped<IPendingInventoryTransferPoster, PendingInventoryTransferPoster>();
    builder.Services.AddScoped<IFactoryTransferSapApproval, FactoryTransferSapApproval>();
    builder.Services.AddScoped<ShopInventory.Features.FactoryTransfers.IFactoryTransferLegPoster, ShopInventory.Features.FactoryTransfers.FactoryTransferLegPoster>();
    builder.Services.AddScoped<ShopInventory.Features.FactoryTransfers.IFactoryTransferFollowUps, ShopInventory.Features.FactoryTransfers.FactoryTransferFollowUps>();
    builder.Services.AddScoped<IPendingInventoryTransferEnricher, PendingInventoryTransferEnricher>();
    builder.Services.AddScoped<IPendingTransferRequestEditApplier, PendingTransferRequestEditApplier>();
    builder.Services.AddScoped<IPendingTransferRequestEditEnricher, PendingTransferRequestEditEnricher>();
    builder.Services.AddScoped<ShopInventory.Features.CreditNoteApprovals.ISapApprovalLookups, ShopInventory.Features.CreditNoteApprovals.SapApprovalLookups>();
    builder.Services.AddScoped<ShopInventory.Features.CreditNoteApprovals.ICreditNoteApprovalStageScope, ShopInventory.Features.CreditNoteApprovals.CreditNoteApprovalStageScope>();
    builder.Services.AddScoped<ShopInventory.Features.CreditNoteApprovals.ICreditNoteAlreadyCreditedIndex, ShopInventory.Features.CreditNoteApprovals.CreditNoteAlreadyCreditedIndex>();
    builder.Services.AddScoped<ShopInventory.Features.CreditNoteApprovals.IPlatformCreditStanding, ShopInventory.Features.CreditNoteApprovals.PlatformCreditStandingReader>();
    builder.Services.AddScoped<ShopInventory.Features.SapTransferApprovals.ISapTransferApprovalAccess, ShopInventory.Features.SapTransferApprovals.SapTransferApprovalAccess>();
    builder.Services.AddScoped<ShopInventory.Common.Security.ICallerAccountReader, ShopInventory.Common.Security.CallerAccountReader>();
    builder.Services.AddScoped<VanSalesAuditFilter>();
    builder.Services.AddScoped<ShopInventory.Features.DesktopIntegration.DesktopIntegrationAuditFilter>();
    builder.Services.AddScoped<ShopInventory.Features.VanSalesReports.VanSalesPortalReadAuditFilter>();
    builder.Services.AddScoped<MobileOrderStatusCompatibilityService>();

    builder.Services.AddSingleton<IMobileVersionPolicyEvaluator, MobileVersionPolicyEvaluator>();

    // Register authentication service
    builder.Services.AddScoped<IAuthService, AuthService>();

    // Van sales customer sign-in. A separate subject from staff with its own token issuer, so the
    // two can never be issued through the same call by accident.
    builder.Services.AddSingleton<IVanSalesCustomerTokenIssuer, VanSalesCustomerTokenIssuer>();
    builder.Services.AddScoped<IVanSalesCustomerSessionIssuer, VanSalesCustomerSessionIssuer>();
    builder.Services.AddScoped<IVanSalesCustomerOtpSender, VanSalesCustomerOtpSender>();
    builder.Services.AddScoped<IVanSalesOrderingPolicy, VanSalesOrderingPolicy>();
    builder.Services.AddScoped<IVanSalesCatalogueReader, VanSalesCatalogueReader>();
    builder.Services.AddScoped<IVanSalesCustomerNotifier, VanSalesCustomerNotifier>();
    builder.Services.AddScoped<
        ShopInventory.Features.VanSalesReports.Queries.GetVanStockReport.IVanStockSapDocuments,
        ShopInventory.Features.VanSalesReports.Queries.GetVanStockReport.SapVanStockDocuments>();
    builder.Services.AddSingleton<IPasskeyOperationStore, PasskeyOperationStore>();

    // Register stock validation service - CRITICAL for preventing negative quantities
    builder.Services.AddScoped<IStockValidationService, StockValidationService>();

    // Booked invoice cost for the sales reports' gross margin: the reports read the copy kept in this
    // database, and only SaleInvoiceCostSyncJob reads SAP for it.
    builder.Services.AddScoped<ShopInventory.Common.Sales.ISaleInvoiceCostReader, StoredSaleInvoiceCostReader>();
    builder.Services.AddScoped<ShopInventory.Common.Sales.ISapSaleInvoiceCostReader, SapSaleInvoiceCostReader>();
    builder.Services.AddScoped<SaleInvoiceCostSyncService>();

    // Register batch inventory validation service - CRITICAL for batch-managed items
    // Implements FIFO/FEFO auto-allocation and prevents negative batch quantities
    builder.Services.AddScoped<IStockLedger, StockLedger>();
    builder.Services.AddScoped<ShopInventory.Common.Stock.IUnpostedTillClaims, ShopInventory.Common.Stock.UnpostedTillClaims>();

    // Batch validation, stock reservations, and the reserved-quantity provider that nets the second
    // off the first's SAP figures. Registered together; see AddStockReservations.
    builder.Services.AddStockReservations();

    // Asks SAP whether it will accept a till sale's invoice, before the sale is taken and fiscalised.
    builder.Services.AddScoped<ShopInventory.Features.DesktopIntegration.Commands.CreateDesktopSale.CounterSapStockCheck>();
    // One per process: which warehouses' tills skip that check for now, after SAP timed out there.
    builder.Services.AddSingleton<ShopInventory.Features.DesktopIntegration.Commands.CreateDesktopSale.CounterSapCheckBackoff>();

    // Register inventory lock service - Prevents race conditions during concurrent invoice posting
    // PostgreSQL advisory locks keep inventory locking safe across multiple API instances.
    builder.Services.AddSingleton<IInventoryLockService, PostgresInventoryLockService>();

    // Register 2FA pending store - holds short-lived challenge tokens during the login 2FA step
    builder.Services.AddSingleton<ITwoFactorPendingStore, TwoFactorPendingStore>();

    // Register reporting service
    builder.Services.AddScoped<IReportService, ReportService>();
    builder.Services.AddScoped<IPodReportCacheStore, PodReportCacheStore>();

    // Singleton: it is a record of which report shapes are in use across the whole process, read by
    // a background job that has no request scope of its own.
    builder.Services.AddSingleton<PodReportWarmSet>();
    builder.Services.AddScoped<ICreditNoteProjectionSyncService, CreditNoteProjectionSyncService>();

    // Register notification services
    builder.Services.Configure<FirebaseSettings>(builder.Configuration.GetSection("Firebase"));
    builder.Services.AddScoped<IPushNotificationService, PushNotificationService>();
    builder.Services.AddScoped<INotificationService, NotificationService>();
    // A stored notification's SignalR broadcast, device push and webhook go out after the request
    // that raised it has answered; see NotificationFanOutQueue.
    builder.Services.AddSingleton<NotificationFanOutQueue>();
    builder.Services.AddSingleton<INotificationFanOutQueue>(sp => sp.GetRequiredService<NotificationFanOutQueue>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<NotificationFanOutQueue>());

    // Register email service
    builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("Email"));
    builder.Services.AddScoped<IEmailService, EmailService>();

    // Register system health alert settings
    builder.Services.Configure<SystemHealthAlertSettings>(builder.Configuration.GetSection("SystemHealthAlert"));
    builder.Services.Configure<ExchangeRateMonitorSettings>(builder.Configuration.GetSection(ExchangeRateMonitorSettings.SectionName));

    // Register sync and queue services
    builder.Services.AddScoped<IOfflineQueueService, OfflineQueueService>();
    builder.Services.AddScoped<ISyncStatusService, SyncStatusService>();

    // Register webhook service
    builder.Services.AddScoped<IWebhookService, WebhookService>();
    // For publishing from code that cannot hold the scoped service above: the SAP client, jobs.
    builder.Services.AddSingleton<WebhookEventPublisher>();

    // Register payment gateway service
    builder.Services.Configure<PaymentGatewaySettings>(builder.Configuration.GetSection("PaymentGateways"));
    builder.Services.AddScoped<IPaymentGatewayService, PaymentGatewayService>();

    // Register user management and security services
    builder.Services.AddScoped<IUserManagementService, UserManagementService>();
    builder.Services.AddScoped<ITwoFactorService, TwoFactorService>();
    builder.Services.AddScoped<IPasswordResetService, PasswordResetService>();
    builder.Services.AddScoped<ShopInventory.Features.Password.UserPasswords>();
    builder.Services.AddScoped<IUserActivityService, UserActivityService>();

    // Register statement service for PDF generation
    builder.Services.AddScoped<IStatementService, StatementService>();
    // Singleton: the in-flight map and the cached results have to outlive the request that started
    // the build, which is the whole point of it.
    builder.Services.AddSingleton<
        ShopInventory.Features.Statements.IStatementBuildCache,
        ShopInventory.Features.Statements.StatementBuildCache>();
    // The van handset's invoice history, held per window and topped up from SAP. Singleton for the
    // same reason: a read a handset gave up on is finished and kept for its retry.
    builder.Services.AddSingleton<
        ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory.VanInvoiceHistoryCache>();
    builder.Services.AddScoped<IInvoicePdfService, InvoicePdfService>();
    builder.Services.AddScoped<ShopInventory.Features.Invoices.Slip.IInvoiceSlipPdfService, ShopInventory.Features.Invoices.Slip.InvoiceSlipPdfService>();
    builder.Services.AddScoped<ShopInventory.Features.Invoices.IInvoicePdfComposer, ShopInventory.Features.Invoices.InvoicePdfComposer>();
    builder.Services.AddScoped<IQuotationPdfService, QuotationPdfService>();
    builder.Services.AddScoped<ISalesOrderPdfService, SalesOrderPdfService>();
    builder.Services.AddScoped<IIncomingPaymentService, IncomingPaymentService>();
    builder.Services.AddScoped<IInvoiceService, InvoiceService>();
    builder.Services.AddScoped<IPaymentService, PaymentService>();
    builder.Services.AddScoped<IBusinessPartnerService, BusinessPartnerService>();
    builder.Services.AddScoped<IVanSalesPartners, VanSalesPartners>();
    builder.Services.AddSingleton<IVanSalesTransferRequestLists, VanSalesTransferRequestLists>();
    builder.Services.AddScoped<ILocalPriceCatalogService, LocalPriceCatalogService>();
    // Register email queue service for password reset
    builder.Services.AddScoped<IEmailQueueService, EmailQueueService>();
    // Register sales order, purchase order, credit note, and quotation services
    builder.Services.AddScoped<IMobileOrderPostProcessingQueue, MobileOrderPostProcessingQueue>();
    // Scoped, and it matters: the service memoizes SAP credit reads for the life of the scope so a
    // create-then-post request reads once, while the next request sees the balance as it then is.
    builder.Services.AddScoped<ICreditLimitService, CreditLimitService>();
    builder.Services.AddScoped<ICreditLimitReviewService, CreditLimitReviewService>();

    // One cached sweep behind both readers: the over-limit list and the per-order headroom.
    builder.Services.AddScoped<ICreditLimitReviewCache, CreditLimitReviewCache>();
    builder.Services.AddScoped<ISalesOrderService, SalesOrderService>();
    builder.Services.AddScoped<IPurchaseOrderService, PurchaseOrderService>();
    builder.Services.AddScoped<ICreditNoteService, CreditNoteService>();
    builder.Services.AddScoped<IQuotationService, QuotationService>();
    builder.Services.AddScoped<IIdempotencyRequestStore, IdempotencyRequestStore>();

    // Register rate limit service
    builder.Services.AddScoped<IRateLimitService, RateLimitService>();

    // Register backup service
    builder.Services.Configure<ShopInventory.Features.Backups.Support.BackupCloudStorageOptions>(builder.Configuration.GetSection("Backup:CloudStorage"));
    builder.Services.AddScoped<ShopInventory.Features.Backups.Support.IBackupCloudStorage, ShopInventory.Features.Backups.Support.GoogleCloudBackupStorage>();
    builder.Services.AddScoped<IBackupService, BackupService>();

    // Register document management service
    builder.Services.AddScoped<IDocumentService, DocumentService>();
    builder.Services.AddScoped<ShopInventory.Features.Documents.DocumentAttachmentAccessService>();

    // Register invoice queue service for batch posting to SAP
    builder.Services.AddScoped<IInvoiceQueueService, InvoiceQueueService>();
    builder.Services.AddSingleton<IInvoiceFiscalizationQueue, InvoiceFiscalizationQueue>();
    builder.Services.AddSingleton<IInvoiceFiscalStatusBackfillQueue, InvoiceFiscalStatusBackfillQueue>();

    // Register inventory transfer queue service for batch posting to SAP
    builder.Services.AddScoped<IInventoryTransferQueueService, InventoryTransferQueueService>();

    // Register incoming payment queue service for durable SAP posting
    builder.Services.AddScoped<IIncomingPaymentQueueService, IncomingPaymentQueueService>();

    // In-process invoice-fiscalization queue consumer. Stays a plain hosted service: it drains an
    // in-memory Channel populated on this node, which cannot be handed to a clustered scheduler.
    builder.Services.AddHostedService<InvoiceFiscalizationBackgroundService>();

    // Same shape, for the read-back that fills in fiscal status on invoices nobody has looked up
    // yet. Separate queue and consumer because the two do opposite things: that one fiscalises a
    // document, this one only asks the fiscalisation platform what already happened to it.
    builder.Services.AddHostedService<InvoiceFiscalStatusBackfillService>();

    // Flags read-back rows written for invoices reposted after the SAP update, before the read-back
    // recorded that itself. Once per start; off when Fiscalisation:RepostedInvoiceSweepSinceUtc is null.
    builder.Services.AddHostedService<RepostedInvoiceSweepService>();

    // FetchDailyStockHandler is resolved directly by DailyStockSnapshotJob.
    builder.Services.AddScoped<ShopInventory.Features.DesktopIntegration.Commands.FetchDailyStock.FetchDailyStockHandler>();

    // A singleton, or it gates nothing: the job and the fetch endpoint each get their own scope.
    builder.Services.AddSingleton<ShopInventory.Features.DesktopIntegration.Commands.FetchDailyStock.StockFetchGate>();

    // End-of-day consolidation logic is a scoped service shared by EndOfDayConsolidationJob and
    // the DesktopIntegrationController "run now" endpoint.
    builder.Services.AddScoped<EndOfDayConsolidationService>();
    builder.Services.AddScoped<VanSalesEndOfDayPostingService>();

    // Hands out the right to post one sale to SAP. Shared by both posting routes and by the manual
    // and bulk "Post to SAP" levers, so that a person pressing Post and the background pass exclude
    // each other rather than each only excluding itself.
    builder.Services.AddScoped<IDesktopSalePostGuard, DesktopSalePostGuard>();

    // Carries shop till and vending sales to SAP, one invoice each, shortly after the till has already
    // fiscalised and printed them.
    builder.Services.AddScoped<DesktopSalePostingService>();
    builder.Services.AddScoped<DesktopSaleSapReceiptWriter>();

    // Tells the admins when one of those sales is stuck before SAP while its units are held off the
    // shelf, and before and when the hold ends.
    builder.Services.AddScoped<DesktopSaleStockHoldAlerter>();

    // Settles those invoices, and the older desktop app's consolidated ones, with one incoming payment
    // per business partner per day.
    builder.Services.AddScoped<DailyIncomingPaymentService>();

    // Signing a till or vending sale, and the sweep that signs the ones left for later. Shared so the
    // inline path and the background path cannot drift on how a result is recorded.
    builder.Services.AddScoped<DesktopSaleFiscaliser>();
    builder.Services.AddScoped<ShopInventory.Features.TradingCutoff.TradingCutoffGate>();
    // Receipt48 or A4 per business partner, for till, vending and van sales only (Settings → Fiscalisation).
    builder.Services.AddScoped<ShopInventory.Features.FiscalPrintForms.IFiscalPrintFormResolver,
        ShopInventory.Features.FiscalPrintForms.FiscalPrintFormResolver>();
    builder.Services.AddScoped<VanSaleFiscalFirstPoster>();
    // Compares each signed van sale's SAP invoice with the receipt ZIMRA holds, as the invoice posts.
    builder.Services.AddScoped<ShopInventory.Services.Fiscalisation.FiscalReceiptAmountCheck>();
    builder.Services.AddScoped<DesktopSaleFiscalisationSweep>();

    // Files SAP credit memos with ZIMRA — the approval add's own memo, and on a schedule every memo keyed
    // straight into SAP that nothing else filed. One routine, so the receipt a credit reverses is chosen
    // in one place.
    builder.Services.AddScoped<ShopInventory.Features.CreditNotes.SapCreditNoteFiscaliser>();
    builder.Services.AddScoped<SapCreditNoteFiscalisationSweep>();

    // Files again, on a schedule, the SAP invoices whose fiscalisation failed; the holds outlive a pass.
    builder.Services.AddSingleton<ShopInventory.Features.Invoices.Commands.RetryFailedInvoiceFiscalisations.InvoiceFiscalisationRetryHolds>();

    // Reads back, on a schedule, the receipts of SAP invoices and credit notes whose fiscalisation failed; the back-off
    // outlives a pass.
    builder.Services.AddSingleton<ShopInventory.Features.FiscalReceipts.Commands.PickUpFailedFiscalReceipts.FiscalReceiptPickupSchedule>();

    // Hands the fiscalisation platform the receipts vans signed for themselves offline, which is the only
    // route by which those receipts ever reach ZIMRA.
    builder.Services.AddScoped<VanSalesSignedReceiptIngestService>();

    // All other recurring background work runs on the clustered Quartz scheduler.
    builder.Services.AddShopInventoryQuartz(builder.Configuration, defaultConnectionString);

    // Add permission-based authorization
    builder.Services.AddPermissionAuthorization();

    // DelegatingHandler that limits concurrent requests to SAP Service Layer.
    // Prevents Task.WhenAll in validation/reports from flooding SAP with 10+ simultaneous requests.
    // SAPCircuitBreakerHandler is built per client below rather than registered: each one is told its
    // client's timeout, which is how it tells a timeout from a caller that stopped waiting.
    builder.Services.AddTransient<SAPConcurrencyHandler>();
    builder.Services.AddTransient<SAPRequestLoggingHandler>();
    // Innermost in both SAP clients: adds the ROUTEID SAP's load balancer set at login, so each request
    // reaches the Service Layer node holding its session (SAP:PinSessionToNode). One record of routes
    // for both clients, because they share the session.
    builder.Services.AddSingleton<SapSessionRoutes>();
    builder.Services.AddTransient<SAPSessionRouteHandler>();
    // Outermost in both SAP clients: a background read SAP is still working on is refused before it
    // queues for a slot or reaches the breaker. One state for both, so either client's stuck read holds.
    builder.Services.AddSingleton<SapStuckReadState>();
    builder.Services.AddTransient<SAPStuckReadHandler>();
    // Outermost of all, in both clients: times every SAP call, a refused one included, for the Admin
    // call timings page. Built per client like the breaker, so it knows its client's timeout. The
    // recorder also holds the inbound requests InboundCallTimingMiddleware times.
    builder.Services.Configure<CallTimingSettings>(builder.Configuration.GetSection(CallTimingSettings.SectionName));
    builder.Services.AddSingleton<CallTimingRecorder>();
    // Next in, in both clients: at most SAP:ReadFamilies' limit of each read family at SAP at once,
    // counting stuck reads for the hold. Outside the breaker and the slot limiter, so a read queued here
    // holds no slot and a refusal is not a failure. One gate for both clients.
    builder.Services.AddSingleton<SapReadFamilyGate>();
    builder.Services.AddTransient<SAPReadFamilyHandler>();
    // The sync-history rows are written off the SAP request path: the handler only enqueues, and
    // this drains in batches. Doing it inline put an insert, a trim query and a delete inside every
    // SAP call, while that call held a concurrency slot.
    builder.Services.AddSingleton<SapRequestLogQueue>();
    builder.Services.AddHostedService<SapRequestLogWriter>();
    builder.Services.AddSingleton<CacheSyncStateRecorder>();
    // Singleton: it opens its own scope per call, so the transient SAP client can hold it without
    // capturing a scoped DbContext.
    builder.Services.AddSingleton<ISapItemUomMappingStore, SapItemUomMappingStore>();

    // Configure a longer-running SAP client for bulk sync operations.
    builder.Services.AddHttpClient("SAPServiceLayerLongRunning", (serviceProvider, client) =>
    {
        var sapSettings = serviceProvider.GetRequiredService<IOptions<SAPSettings>>().Value;
        client.BaseAddress = new Uri(sapSettings.ServiceLayerUrl ?? "https://10.10.10.6:50000/b1s/v1/");
        client.DefaultRequestHeaders.Add("Accept", "application/json");
        client.Timeout = TimeSpan.FromMinutes(sapSettings.LongRunningRequestTimeoutMinutes);
    })
    .AddHttpMessageHandler(serviceProvider => ActivatorUtilities.CreateInstance<SAPCallTimingHandler>(
        serviceProvider,
        TimeSpan.FromMinutes(serviceProvider.GetRequiredService<IOptions<SAPSettings>>().Value.LongRunningRequestTimeoutMinutes)))
    .AddHttpMessageHandler<SAPStuckReadHandler>()
    .AddHttpMessageHandler<SAPReadFamilyHandler>()
    .AddHttpMessageHandler(serviceProvider => ActivatorUtilities.CreateInstance<SAPCircuitBreakerHandler>(
        serviceProvider,
        TimeSpan.FromMinutes(serviceProvider.GetRequiredService<IOptions<SAPSettings>>().Value.LongRunningRequestTimeoutMinutes)))
    .AddHttpMessageHandler<SAPConcurrencyHandler>()
    .AddHttpMessageHandler<SAPRequestLoggingHandler>()
    .AddHttpMessageHandler<SAPSessionRouteHandler>()
    .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
    {
        var sapSettings = serviceProvider.GetRequiredService<IOptions<SAPSettings>>().Value;
        var allowDevelopmentCertificateBypass = sapSettings.SkipCertificateValidation && builder.Environment.IsDevelopment();
        var allowedThumbprints = sapSettings.AllowedServerCertificateThumbprints
            .Where(value => !string.IsNullOrWhiteSpace(value) && !value.StartsWith("${", StringComparison.Ordinal))
            .Select(value => value.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new SocketsHttpHandler
        {
            UseCookies = false,
            MaxConnectionsPerServer = Math.Max(1, sapSettings.MaxConcurrentRequests),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (errors == System.Net.Security.SslPolicyErrors.None)
                    {
                        return true;
                    }

                    if (allowDevelopmentCertificateBypass)
                    {
                        return true;
                    }

                    var certificate2 = certificate as X509Certificate2 ?? (certificate != null ? new X509Certificate2(certificate) : null);
                    var thumbprint = certificate2?.Thumbprint?.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

                    return !string.IsNullOrWhiteSpace(thumbprint) && allowedThumbprints.Contains(thumbprint);
                }
            },
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            EnableMultipleHttp2Connections = true
        };
    });

    // Configure HttpClient for SAP Service Layer
    builder.Services.AddHttpClient<ISAPServiceLayerClient, SAPServiceLayerClient>((serviceProvider, client) =>
    {
        var sapSettings = serviceProvider.GetRequiredService<IOptions<SAPSettings>>().Value;
        client.BaseAddress = new Uri(sapSettings.ServiceLayerUrl ?? "https://10.10.10.6:50000/b1s/v1/");
        client.DefaultRequestHeaders.Add("Accept", "application/json");
        client.Timeout = TimeSpan.FromMinutes(sapSettings.RequestTimeoutMinutes);
    })
    .AddHttpMessageHandler(serviceProvider => ActivatorUtilities.CreateInstance<SAPCallTimingHandler>(
        serviceProvider,
        TimeSpan.FromMinutes(serviceProvider.GetRequiredService<IOptions<SAPSettings>>().Value.RequestTimeoutMinutes)))
    .AddHttpMessageHandler<SAPStuckReadHandler>()
    .AddHttpMessageHandler<SAPReadFamilyHandler>()
    .AddHttpMessageHandler(serviceProvider => ActivatorUtilities.CreateInstance<SAPCircuitBreakerHandler>(
        serviceProvider,
        TimeSpan.FromMinutes(serviceProvider.GetRequiredService<IOptions<SAPSettings>>().Value.RequestTimeoutMinutes)))
    .AddHttpMessageHandler<SAPConcurrencyHandler>()
    .AddHttpMessageHandler<SAPRequestLoggingHandler>()
    .AddHttpMessageHandler<SAPSessionRouteHandler>()
    .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
    {
        var sapSettings = serviceProvider.GetRequiredService<IOptions<SAPSettings>>().Value;
        var allowDevelopmentCertificateBypass = sapSettings.SkipCertificateValidation && builder.Environment.IsDevelopment();
        var allowedThumbprints = sapSettings.AllowedServerCertificateThumbprints
            .Where(value => !string.IsNullOrWhiteSpace(value) && !value.StartsWith("${", StringComparison.Ordinal))
            .Select(value => value.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new SocketsHttpHandler
        {
            UseCookies = false,
            MaxConnectionsPerServer = Math.Max(1, sapSettings.MaxConcurrentRequests),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                // Invalid certificates are only allowed when explicitly enabled in configuration.
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (errors == System.Net.Security.SslPolicyErrors.None)
                    {
                        return true;
                    }

                    if (allowDevelopmentCertificateBypass)
                    {
                        return true;
                    }

                    var certificate2 = certificate as X509Certificate2 ?? (certificate != null ? new X509Certificate2(certificate) : null);
                    var thumbprint = certificate2?.Thumbprint?.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

                    return !string.IsNullOrWhiteSpace(thumbprint) && allowedThumbprints.Contains(thumbprint);
                }
            },
            // Recycle connections to avoid stale/aborted TCP connections
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            // Keep-alive to detect dead connections early
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            EnableMultipleHttp2Connections = true
        };
    });

    // Register exchange rate service (depends on SAP Service Layer client)
    builder.Services.AddScoped<IExchangeRateService, ExchangeRateService>();
    builder.Services.AddScoped<ExchangeRateMonitor>();
    builder.Services.AddScoped<ExchangeRateMonitorStatusReader>();

    // Register the REVMax fiscal device client. REVMax filed everything until ZIMRA issued the in-house
    // platform its production devices. Under Fiscalisation:Provider=Platform it files nothing new, but it
    // is still asked about what it filed before, and it still credits those receipts, until
    // Revmax:Enabled is turned off. See RevmaxHistoryFiscalizationService.
    builder.Services.Configure<RevmaxSettings>(
        builder.Configuration.GetSection(RevmaxSettings.SectionName));

    // Shared by every RevmaxClient, so the next caller knows the device just failed to answer.
    builder.Services.AddSingleton<RevmaxReachability>();
    builder.Services.AddHttpClient<IRevmaxClient, RevmaxClient>()
        .ConfigurePrimaryHttpMessageHandler(serviceProvider => RevmaxClient.CreatePrimaryHandler(
            TimeSpan.FromSeconds(serviceProvider.GetRequiredService<IOptions<RevmaxSettings>>().Value.ConnectTimeoutSeconds)));

    // Register the Cartrack fleet telematics client — the vehicle half of the van sales departure
    // compliance report. Off unless a deployment turns it on: it is an external system with
    // per-endpoint rate limits on an account shared with whatever else the business runs.
    builder.Services.Configure<CartrackSettings>(
        builder.Configuration.GetSection(CartrackSettings.SectionName));

    // Singleton because the budget has to be shared by every caller in the process. See the class
    // comment for the one assumption that holds it together: every caller is a Quartz job, and the
    // clustered store runs one instance of a job key at a time.
    builder.Services.AddSingleton<ICartrackRateLimiter, CartrackRateLimiter>();

    // Scoped: one job run's request count, shared by the typed client and the service driving it.
    builder.Services.AddScoped<CartrackRequestBudget>();

    var cartrackStartupSettings = builder.Configuration
        .GetSection(CartrackSettings.SectionName)
        .Get<CartrackSettings>();

    // Said once, here, for the reason spelled out above the fiscalisation check below: the live
    // status poll runs every few minutes, so a per-request warning would write several hundred
    // identical lines a day and bury whatever else went wrong.
    if (cartrackStartupSettings?.Enabled == true && !cartrackStartupSettings.HasCredentials)
    {
        Log.Warning(
            "Cartrack telematics is enabled but no credentials are configured. Set "
            + "Cartrack__Username and Cartrack__Password — an administrator generates them in "
            + "Fleetweb under API Settings. Every request will be rejected until they are supplied, "
            + "and the compliance report will show no vehicle data rather than an error.");
    }

    builder.Services.AddHttpClient<ICartrackClient, CartrackClient>((serviceProvider, client) =>
    {
        var cartrack = serviceProvider.GetRequiredService<IOptions<CartrackSettings>>().Value;

        client.BaseAddress = new Uri(cartrack.BaseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(Math.Max(cartrack.TimeoutSeconds, 1));
        client.DefaultRequestHeaders.Add("Accept", "application/json");

        // Built in CartrackAuthentication rather than here, so the encoding choice sits somewhere
        // a test can reach it. Null when either half is missing — the startup warning above has
        // already said so once.
        client.DefaultRequestHeaders.Authorization = CartrackAuthentication.HeaderFor(cartrack);
    });

    builder.Services.AddScoped<ICartrackFleetSyncService, CartrackFleetSyncService>();
    builder.Services.AddScoped<ICartrackRollupService, CartrackRollupService>();

    // Read-side, and separate from the rollup service on purpose: the compliance report has no
    // business holding a handle that can call an external API and write rows.
    builder.Services.AddScoped<ICartrackReadService, CartrackReadService>();

    // Register the Fiscalisation platform client
    builder.Services.Configure<FiscalisationSettings>(
        builder.Configuration.GetSection(FiscalisationSettings.SectionName));

    // Every fiscalisation call comes back 401 without a key, so say so once, here. This check used
    // to live in the AddHttpClient callback below, which runs per client creation and not at
    // startup: the fiscalisation background service polls every ten seconds, so on 2026-08-13 it
    // wrote 2,019 identical warnings in a two-hour production log — about two thirds of every
    // warning and error in the file — and buried a total POD upload outage underneath them.
    var fiscalisationStartupSettings = builder.Configuration
        .GetSection(FiscalisationSettings.SectionName)
        .Get<FiscalisationSettings>();

    if (fiscalisationStartupSettings?.Enabled == true
        && fiscalisationStartupSettings.UsesPlatform
        && string.IsNullOrWhiteSpace(fiscalisationStartupSettings.ApiKey))
    {
        Log.Warning(
            "Fiscalisation is enabled but no API key is configured. Set Fiscalisation__ApiKey. "
            + "Fiscalisation requests will be rejected until it is supplied.");
    }

    // Said once here for the same reason, and separately from the key because it is a different credential
    // for a different route group: the automatic close is scheduled hourly, so a missing service account
    // would otherwise be reported twenty-four times a day.
    if (fiscalisationStartupSettings?.Enabled == true
        && fiscalisationStartupSettings.UsesPlatform
        && fiscalisationStartupSettings.FiscalDay.AutoCloseEnabled
        && !fiscalisationStartupSettings.FiscalDay.HasAnyServiceAccount)
    {
        Log.Warning(
            "Automatic fiscal day close is enabled but no platform service account is configured. Set "
            + "Fiscalisation__FiscalDay__ServiceAccount__Username and __Password, or one credential per device "
            + "under Fiscalisation__FiscalDay__DeviceServiceAccounts__<deviceId>__. Until then no fiscal day is "
            + "closed and no offline file reaches ZIMRA, however many receipts are stamped.");
    }

    var revmaxStartupSettings = builder.Configuration
        .GetSection(RevmaxSettings.SectionName)
        .Get<RevmaxSettings>() ?? new RevmaxSettings();

    if (fiscalisationStartupSettings?.UsesPlatform == true && revmaxStartupSettings.Enabled)
    {
        Log.Information(
            "Fiscalisation provider: the platform at {BaseUrl}. REVMax at {RevmaxBaseUrl} files nothing "
            + "new. It is still asked about documents dated up to {LastFilingDate}, and it still credits "
            + "the receipts it filed.",
            fiscalisationStartupSettings.BaseUrl,
            revmaxStartupSettings.BaseUrl,
            revmaxStartupSettings.LastFilingDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                ?? "any date (Revmax:LastFilingDate is not set)");
    }
    else if (fiscalisationStartupSettings?.UsesPlatform == true && revmaxStartupSettings.LastFilingDate is { } lastFilingDate)
    {
        Log.Information(
            "Fiscalisation provider: the platform at {BaseUrl}. REVMax is retired. Documents dated up to "
            + "{LastFilingDate} are held back, not filed: REVMax may hold them and is not asked.",
            fiscalisationStartupSettings.BaseUrl,
            lastFilingDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }
    else if (fiscalisationStartupSettings?.UsesPlatform == true)
    {
        Log.Information(
            "Fiscalisation provider: the platform at {BaseUrl}. REVMax is retired.",
            fiscalisationStartupSettings.BaseUrl);
    }
    else
    {
        Log.Information(
            "Fiscalisation provider: REVMax at {BaseUrl}. The platform is registered but files nothing.",
            revmaxStartupSettings.BaseUrl);
    }

    builder.Services.AddHttpClient<IFiscalisationApiClient, FiscalisationApiClient>((serviceProvider, client) =>
    {
        var fiscalisationSettings = serviceProvider.GetRequiredService<IOptions<FiscalisationSettings>>().Value;

        client.BaseAddress = new Uri(fiscalisationSettings.BaseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(Math.Max(fiscalisationSettings.TimeoutSeconds, 1));
        client.DefaultRequestHeaders.Add("Accept", "application/json");

        if (!string.IsNullOrWhiteSpace(fiscalisationSettings.ApiKey))
        {
            client.DefaultRequestHeaders.Add("X-API-Key", fiscalisationSettings.ApiKey.Trim());
        }
    });

    // The live transactions dashboard's fiscal half. Same key as above, but its own short timeout: the
    // dashboard polls every few seconds and would rather show "fiscal feed unavailable" than wait out a
    // timeout sized for a receipt submission.
    builder.Services.AddHttpClient<IFiscalActivityFeedClient, FiscalActivityFeedClient>((serviceProvider, client) =>
    {
        var fiscalisationSettings = serviceProvider.GetRequiredService<IOptions<FiscalisationSettings>>().Value;

        client.BaseAddress = new Uri(fiscalisationSettings.BaseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(fiscalisationSettings.TimeoutSeconds, 1, 10));
        client.DefaultRequestHeaders.Add("Accept", "application/json");

        if (!string.IsNullOrWhiteSpace(fiscalisationSettings.ApiKey))
        {
            client.DefaultRequestHeaders.Add("X-API-Key", fiscalisationSettings.ApiKey.Trim());
        }
    });

    // Scoped, not singleton: it depends on the typed FiscalisationApiClient, and a singleton would pin
    // one HttpClient forever and defeat the factory's handler rotation. The cached entries still
    // outlive the scope because the storage is the singleton HybridCache.
    builder.Services.AddScoped<IFiscalDeviceConfigCache, FiscalDeviceConfigCache>();

    // The platform's fiscal-day and offline-file routes need a bearer token from its own /auth/token, not
    // the X-API-Key above — they sit on its admin route group, which treats an API-key request as
    // anonymous. A second typed client rather than a second credential on the first one, so neither can
    // reach the other's endpoints by accident.
    //
    // The token store is a singleton because the typed client is not: the factory builds a client per
    // resolution, and a token cached on it would be discarded with it. Every sign-in is an audited event
    // on the platform, so re-authenticating per call would fill the taxpayer's audit trail with our noise.
    builder.Services.AddSingleton<FiscalDayServiceAccountTokenStore>();

    builder.Services.AddHttpClient<IFiscalDayAdminApiClient, FiscalDayAdminApiClient>((serviceProvider, client) =>
    {
        var fiscalisationSettings = serviceProvider.GetRequiredService<IOptions<FiscalisationSettings>>().Value;

        client.BaseAddress = new Uri(fiscalisationSettings.BaseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(Math.Max(fiscalisationSettings.TimeoutSeconds, 1));
        client.DefaultRequestHeaders.Add("Accept", "application/json");
    });

    // Closes each device's fiscal day, packages it and uploads it — the only route by which a receipt a
    // handset signed offline ever reaches ZIMRA. Driven by FiscalDayLifecycleJob.
    builder.Services.AddScoped<FiscalDayLifecycleService>();

    // Register fiscalization service - fiscalizes invoices after SAP posting
    // The read-back side of the same switch. Status syncs, invoice reads and PDFs must ask whichever
    // device actually filed the receipt; asking the dormant one reports every invoice un-fiscalised.
    builder.Services.AddScoped<PlatformFiscalReceiptReader>();
    builder.Services.AddScoped<IFiscalReceiptReader>(serviceProvider =>
    {
        var fiscalisation = serviceProvider
            .GetRequiredService<IOptions<FiscalisationSettings>>().Value;

        var revmax = serviceProvider.GetRequiredService<IOptions<RevmaxSettings>>().Value;

        if (fiscalisation.Provider != FiscalisationProvider.Platform)
        {
            return new RevmaxFiscalReceiptReader(
                serviceProvider.GetRequiredService<IRevmaxClient>(), revmax);
        }

        var platform = serviceProvider.GetRequiredService<PlatformFiscalReceiptReader>();

        // While REVMax is still in use, a platform "not fiscalised" is only half an answer. See
        // RevmaxHistoryFiscalReceiptReader.
        return revmax.Enabled
            ? new RevmaxHistoryFiscalReceiptReader(
                platform,
                new RevmaxFiscalReceiptReader(serviceProvider.GetRequiredService<IRevmaxClient>(), revmax),
                revmax.LastFilingDate)
            : platform;
    });

    // Both implementations stay registered by concrete type. Fiscalisation:Provider picks the one that
    // files, below. The other stays reachable because the platform-plus-REVMax service and the desktop
    // credit gateway still need REVMax after the switch.
    builder.Services.AddScoped<IItemHsCodes, ItemHsCodes>();
    builder.Services.AddScoped<FiscalizationService>();
    builder.Services.AddScoped<RevmaxFiscalizationService>();
    builder.Services.AddScoped<RevmaxHistoryFiscalizationService>();
    // A till credit is filed where its original was: the router asks the platform, then REVMax.
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.RevmaxDesktopCreditGateway>();
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.PlatformDesktopCreditGateway>();
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.IDesktopCreditFiscalGateway,
        ShopInventory.Features.DesktopCreditNotes.DesktopCreditFiscalRouter>();
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.IDesktopCreditExternalCredits,
        ShopInventory.Features.DesktopCreditNotes.DesktopCreditExternalCredits>();
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.IDesktopCreditFiscalDays,
        ShopInventory.Features.DesktopCreditNotes.DesktopCreditFiscalDays>();
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.DesktopCreditNoteService>();
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.IDesktopCreditTillNotifier,
        ShopInventory.Features.DesktopCreditNotes.HubDesktopCreditTillNotifier>();

    // The back-office half of a desktop credit: the SAP credit memo, raised as soon as there is an
    // invoice to raise it against. Shared by the fiscal path (which calls it the moment ZIMRA
    // accepts), the posting pass (which calls it the moment the sale reaches SAP) and the sweep that
    // retries — one implementation, so there is one place a duplicate credit memo could come from.
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.DesktopCreditSapPoster>();
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.DesktopCreditNoteListService>();
    builder.Services.AddScoped<ShopInventory.Features.DesktopCreditNotes.DesktopCreditSapSweep>();
    builder.Services.AddScoped<IFiscalizationService>(serviceProvider =>
    {
        var provider = serviceProvider
            .GetRequiredService<IOptions<FiscalisationSettings>>().Value.Provider;

        if (provider != FiscalisationProvider.Platform)
        {
            return serviceProvider.GetRequiredService<RevmaxFiscalizationService>();
        }

        // New documents go to the platform either way. While REVMax is still in use, anything it may
        // already hold is checked there first, and credits against its receipts are filed there. Once it
        // is retired, anything dated up to its last filing day is still held back, since nothing can ask.
        return RevmaxHistoryFiscalizationService.IsNeeded(
                serviceProvider.GetRequiredService<IOptions<RevmaxSettings>>().Value)
            ? serviceProvider.GetRequiredService<RevmaxHistoryFiscalizationService>()
            : serviceProvider.GetRequiredService<FiscalizationService>();
    });

    builder.Services.Configure<OpenWASettings>(builder.Configuration.GetSection(OpenWASettings.SectionName));
    builder.Services.AddHttpClient<IOpenWAClient, OpenWAClient>((serviceProvider, client) =>
    {
        var openWaSettings = serviceProvider.GetRequiredService<IOptions<OpenWASettings>>().Value;
        var logger = serviceProvider.GetRequiredService<ILogger<Program>>();

        if (!Uri.TryCreate(openWaSettings.BaseUrl, UriKind.Absolute, out var baseUri))
        {
            logger.LogWarning(
                "Invalid OpenWA base URL '{BaseUrl}'. Falling back to http://localhost:2785 for client registration.",
                openWaSettings.BaseUrl);
            baseUri = new Uri("http://localhost:2785");
        }

        client.BaseAddress = baseUri;
        // The longest per-call deadline plus a margin: OpenWAClient bounds every call itself, so this
        // only has to be long enough never to cut a document send short.
        client.Timeout = TimeSpan.FromSeconds(
            Math.Max(Math.Max(openWaSettings.TimeoutSeconds, openWaSettings.DocumentTimeoutSeconds), 1) + 5);
        client.DefaultRequestHeaders.Add("Accept", "application/json");
    });

    // TransferEventListener watches SAP for stock transfers and posts them to this API's
    // webhook/transfer-event route. This client is the other direction — the one that lets this
    // process notice the listener has stopped reading SAP, and borrow its Service Layer session when
    // our own six slots cannot answer.
    builder.Services.Configure<TransferEventListenerSettings>(
        builder.Configuration.GetSection(TransferEventListenerSettings.SectionName));
    builder.Services.AddHttpClient<ITransferEventListenerClient, TransferEventListenerClient>(
        (serviceProvider, client) =>
        {
            var listenerSettings = serviceProvider
                .GetRequiredService<IOptions<TransferEventListenerSettings>>().Value;
            var logger = serviceProvider.GetRequiredService<ILogger<Program>>();

            if (!Uri.TryCreate(listenerSettings.BaseUrl, UriKind.Absolute, out var baseUri))
            {
                logger.LogWarning(
                    "Invalid TransferEventListener base URL '{BaseUrl}'. Falling back to "
                    + "http://10.10.10.9:5050 for client registration.",
                    listenerSettings.BaseUrl);
                baseUri = new Uri("http://10.10.10.9:5050");
            }

            // Trailing slash so relative paths resolve under the base rather than replacing its
            // last segment, should the base ever gain a path.
            if (!baseUri.AbsoluteUri.EndsWith('/'))
            {
                baseUri = new Uri(baseUri.AbsoluteUri + "/");
            }

            client.BaseAddress = baseUri;
            client.Timeout = TimeSpan.FromSeconds(Math.Max(listenerSettings.TimeoutSeconds, 1));
            client.DefaultRequestHeaders.Add("Accept", "application/json");
        });

    // Registers this API's inbound webhook against each OpenWA session. Without it a paired
    // session delivers nothing and the inbox stays empty with no error raised anywhere.
    builder.Services.AddScoped<IOpenWAWebhookRegistrar, OpenWAWebhookRegistrar>();

    // Customer documents on WhatsApp: the register of numbers, and the delivery job's collaborators.
    // The job itself is declared in QuartzConfiguration from CustomerDocuments:Enabled.
    builder.Services.Configure<CustomerDocumentDeliverySettings>(
        builder.Configuration.GetSection(CustomerDocumentDeliverySettings.SectionName));
    builder.Services.AddScoped<ShopInventory.Features.CustomerDocuments.Documents.ISapInvoiceDocumentComposer,
        ShopInventory.Features.CustomerDocuments.Documents.SapInvoiceDocumentComposer>();
    builder.Services.AddScoped<ShopInventory.Features.CustomerDocuments.Delivery.ICustomerDocumentAlerts,
        ShopInventory.Features.CustomerDocuments.Delivery.CustomerDocumentAlerts>();
    builder.Services.AddScoped<ShopInventory.Features.CustomerDocuments.Delivery.ICustomerDocumentDispatchTrigger,
        ShopInventory.Features.CustomerDocuments.Delivery.CustomerDocumentDispatchTrigger>();
    builder.Services.AddSingleton<ShopInventory.Features.CustomerDocuments.Delivery.ICustomerDocumentPacer,
        ShopInventory.Features.CustomerDocuments.Delivery.CustomerDocumentPacer>();
    // Reads the documents session for the whatsapp health check, and once a minute on every node with
    // the gateway raises, emails and clears the SessionDown alert from it, whatever the delivery job does.
    builder.Services.AddSingleton<ShopInventory.Features.CustomerDocuments.Delivery.WhatsAppSessionWatch>();
    builder.Services.AddHostedService<ShopInventory.Features.CustomerDocuments.Delivery.WhatsAppSessionWatchService>();

    var app = builder.Build();
    var startupReadiness = app.Services.GetRequiredService<StartupReadinessSignal>();

    // Initialize database and seed data
    using (var scope = app.Services.CreateScope())
    {
        var services = scope.ServiceProvider;
        try
        {
            var context = services.GetRequiredService<ApplicationDbContext>();
            var logger = services.GetRequiredService<ILogger<Program>>();
            await DbInitializer.InitializeAsync(context, logger, app.Environment);

            // Provision the Quartz job-store tables before the scheduler starts.
            await ShopInventory.Configuration.QuartzSchema.EnsureAsync(defaultConnectionString, "ShopInventoryApi");

            // The sales order customer-name backfill used to run here, before readiness. It is a
            // clustered job now, fired once after start; see SalesOrderCardNameBackfillJob.

            // Load the stored rate limits before the first request rather than on the first stale
            // read. The limiter builds a client's partition once, from whatever limits are current
            // at that moment, so a cold start that served its first requests off the configured
            // values would hold those clients to them until their partition was evicted - an
            // operator's change quietly not applying to exactly the callers already hammering the
            // API. A failure here is not fatal: the configured limits are a working fallback.
            try
            {
                await services.GetRequiredService<IRateLimitConfigStore>().ReloadAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not load stored rate limits at startup; using the configured limits.");
            }

            // Same reasoning for the maintenance switch, and a sharper case: the deploy a node is
            // coming up from may well be the maintenance itself. A node that started clean while
            // the switch was on would accept transactions for its first few seconds.
            try
            {
                await services.GetRequiredService<IMaintenanceStore>().ReloadAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not load the maintenance switch at startup; treating it as off.");
            }

            startupReadiness.MarkReady();
        }
        catch (Exception ex)
        {
            startupReadiness.MarkFailed(ex);
            var logger = services.GetRequiredService<ILogger<Program>>();
            logger.LogError(ex, "An error occurred while initializing the database");
            throw;
        }
    }

    app.UseForwardedHeaders();

    // Before the exception handler and the status-code pages, so it times the whole request and keeps
    // the status the caller got. Route templates only, never paths: see InboundCallTimingMiddleware.
    app.UseInboundCallTiming();

    app.UseExceptionHandler();
    app.UseStatusCodePages(async statusCodeContext =>
    {
        var httpContext = statusCodeContext.HttpContext;
        var statusCode = httpContext.Response.StatusCode;
        if (statusCode < StatusCodes.Status400BadRequest || httpContext.Response.HasStarted)
        {
            return;
        }

        var problemDetailsService = httpContext.RequestServices.GetRequiredService<IProblemDetailsService>();
        var problemDetails = new ProblemDetails
        {
            Status = statusCode,
            Type = ApiProblemDetails.GetType(statusCode)
        };

        await ApiProblemDetails.WriteAsync(
            problemDetailsService,
            httpContext,
            null,
            problemDetails,
            httpContext.RequestAborted);
    });

    // Response compression - must be before any middleware that writes response body
    app.UseResponseCompression();

    // Security middleware - order matters!
    app.UseRequestSizeLimit();   // Enforce size limits first (DoS protection)
    app.UseRequestValidation();  // Validate & block malicious requests
    app.UseFileUploadValidation(); // Validate file uploads
    app.UseSecurityHeaders();    // Add security headers to responses

    var apiVersionDescriptions = app.DescribeApiVersions();

    // Configure the HTTP request pipeline.
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        foreach (var description in apiVersionDescriptions)
        {
            options.SwaggerEndpoint(
                $"/swagger/{description.GroupName}/swagger.json",
                $"Shop Inventory API {description.GroupName.ToUpperInvariant()}");
        }
    });

    if (app.Environment.IsDevelopment())
    {
        // Redirect root to Swagger only in development
        app.MapGet("/", () => Results.Redirect("/swagger")).AllowAnonymous();
    }
    else
    {
        // In production, return a lightweight readiness-aware summary at root.
        app.MapGet("/", async (Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService healthCheckService, CancellationToken cancellationToken) => Results.Ok(new
        {
            status = (await healthCheckService.CheckHealthAsync(registration => registration.Tags.Contains("ready"), cancellationToken)).Status.ToString(),
            service = "ShopInventory API",
            timestamp = DateTime.UtcNow,
            endpoints = new
            {
                live = "/health/live",
                deployReady = "/health/deploy-ready",
                ready = "/health/ready",
                dependencies = "/health/dependencies"
            }
        })).AllowAnonymous();
    }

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

    // The only health endpoint whose checks reach SAP (SapDependencyHealthCheck). It is polled by
    // monitoring rather than waited on by a person, so it stays in the background queue.
    app.MapHealthChecks("/health/dependencies", new HealthCheckOptions
    {
        Predicate = registration => registration.Tags.Contains("dependencies")
    }).AllowAnonymous().WithMetadata(new SapBackgroundWorkAttribute());

    // Enable HSTS in production
    if (!app.Environment.IsDevelopment() && securitySettings.EnableHsts)
    {
        app.UseHsts();
    }

    if (securitySettings.EnforceHttps)
    {
        // The middleware can only redirect to a port it knows: ASPNETCORE_HTTPS_PORT, the
        // ANCM_HTTPS_PORT that IIS's module sets when the site has an https binding, or an https
        // URL Kestrel is listening on. Without one it redirects nothing and the framework warns
        // "Failed to determine the https port for redirect" once per start — which is what the
        // production API site logs, because Deploy-IIS.ps1 gives it a plain-http binding and TLS,
        // where there is any, terminates in front of it. Registering a middleware that cannot act
        // buys only that warning, so say what the situation is and move on.
        if (HttpsPortIsKnown(builder.Configuration))
        {
            app.UseHttpsRedirection();
        }
        else
        {
            Log.Information(
                "HTTPS redirection is not active: this process has no https port to redirect to (no https binding, "
                + "ASPNETCORE_HTTPS_PORT or https URL). Set Security:EnforceHttps to false where TLS terminates in front of the API.");
        }
    }

    // Apply CORS
    app.UseCors("AllowConfiguredOrigins");

    app.UseMiddleware<MobileVersionEnforcementMiddleware>();

    // Before authentication, so that a lockout applies to every request from a phone rather than
    // only to the ones that get as far as presenting a token, and so that a refused request never
    // touches the database that is the thing under maintenance.
    app.UseMaintenance(MaintenanceStage.BeforeAuthentication);

    // Authentication must run before rate limiting so authenticated users get per-user quotas.
    app.UseAuthentication();

    // Apply rate limiting
    app.UseRateLimiter();

    // Authorization
    app.UseAuthorization();

    // The rest of the lockout: the web portal, whose answer depends on who is asking, because
    // Admins keep working while everybody else is stopped. Here rather than beside the stage above
    // because the API's policies name their own authentication schemes, so the signed-in user's
    // identity is only on context.User once the authorization middleware has run them. Before
    // idempotency and output caching, so a refused request is not recorded or served from cache.
    app.UseMaintenance(MaintenanceStage.AfterAuthorization);

    // An account that owes a password change is held to the endpoints that change it. After
    // authorization for the same reason as the stage above, and before idempotency so that a
    // refused request is not remembered as the answer to its key. Does nothing unless
    // Security:PasswordPolicy:EnforceOnApiClients is on.
    app.UsePasswordChangeGate();

    // Idempotency check after auth (needs user context for better key scoping)
    app.UseIdempotency();

    // No output cache: every endpoint requires sign-in, and ASP.NET's output cache never serves an
    // authenticated request, so the one this had cached nothing. See ApiOutputCacheTests.

    // Anything still running at this point is a person waiting on a response, so its SAP calls get
    // the slots reserved from background work.
    app.UseSapRequestPriority();

    // Map controllers with default rate limiting. Not RequireRateLimiting: that overrides every
    // [EnableRateLimiting("auth")], so the auth limit never applied. See RequireDefaultRateLimiting.
    app.MapControllers().RequireDefaultRateLimiting(ApiRateLimiting.ApiPolicy);

    // Map SignalR hub for real-time notifications
    app.MapHub<ShopInventory.Hubs.NotificationHub>("/hubs/notifications");

    // The same hub, reachable from outside the network. The mapping above is only ever hit
    // container-to-container: the web app connects to it on this service's own address, which never
    // passes the reverse proxy. A till on a shop floor does pass it, and there only /api and
    // /swagger are routed here — everything else goes to the web app, which has no such route and
    // answers 404. So tills address the hub under /api. Both stay: the internal callers are already
    // on the short path and there is no reason to move them.
    app.MapHub<ShopInventory.Hubs.NotificationHub>("/api/hubs/notifications");

    // Logout SAP session on shutdown to free the server-side session slot
    var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    lifetime.ApplicationStopping.Register(() =>
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var scope = app.Services.CreateScope();
            var sapClient = scope.ServiceProvider.GetRequiredService<ISAPServiceLayerClient>();
            sapClient.LogoutAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "SAP logout during shutdown did not complete within timeout");
        }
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

// Whether the HTTPS redirection middleware would have a port to redirect to: the same sources it
// consults itself — ASPNETCORE_HTTPS_PORT, ANCM_HTTPS_PORT (set by IIS's module from the site's
// https binding), or an https URL among the ones Kestrel is asked to listen on.
static bool HttpsPortIsKnown(IConfiguration configuration)
{
    if (!string.IsNullOrWhiteSpace(configuration["HTTPS_PORT"])
        || !string.IsNullOrWhiteSpace(configuration["ASPNETCORE_HTTPS_PORT"])
        || !string.IsNullOrWhiteSpace(configuration["ANCM_HTTPS_PORT"]))
    {
        return true;
    }

    var urls = configuration["urls"] ?? configuration["ASPNETCORE_URLS"] ?? string.Empty;
    if (urls.Contains("https://", StringComparison.OrdinalIgnoreCase))
    {
        return true;
    }

    return configuration.GetSection("Kestrel:Endpoints")
        .GetChildren()
        .Any(endpoint => (endpoint["Url"] ?? string.Empty).StartsWith("https://", StringComparison.OrdinalIgnoreCase));
}

static void ApplyThreadPoolTuning(ThreadPoolPerformanceOptions options)
{
    System.Threading.ThreadPool.GetMinThreads(out var currentWorkerThreads, out var currentCompletionPortThreads);
    System.Threading.ThreadPool.GetMaxThreads(out var maxWorkerThreads, out var maxCompletionPortThreads);

    var targetWorkerThreads = options.MinWorkerThreads > currentWorkerThreads
        ? Math.Min(options.MinWorkerThreads, maxWorkerThreads)
        : currentWorkerThreads;
    var targetCompletionPortThreads = options.MinCompletionPortThreads > currentCompletionPortThreads
        ? Math.Min(options.MinCompletionPortThreads, maxCompletionPortThreads)
        : currentCompletionPortThreads;

    if (targetWorkerThreads == currentWorkerThreads && targetCompletionPortThreads == currentCompletionPortThreads)
    {
        Log.Information(
            "Thread pool minimums unchanged. WorkerThreads={WorkerThreads}, CompletionPortThreads={CompletionPortThreads}, MaxWorkerThreads={MaxWorkerThreads}, MaxCompletionPortThreads={MaxCompletionPortThreads}",
            currentWorkerThreads,
            currentCompletionPortThreads,
            maxWorkerThreads,
            maxCompletionPortThreads);
        return;
    }

    var applied = System.Threading.ThreadPool.SetMinThreads(targetWorkerThreads, targetCompletionPortThreads);
    Log.Information(
        "Thread pool minimum tuning {Result}. WorkerThreads={CurrentWorkerThreads}->{TargetWorkerThreads}, CompletionPortThreads={CurrentCompletionPortThreads}->{TargetCompletionPortThreads}, MaxWorkerThreads={MaxWorkerThreads}, MaxCompletionPortThreads={MaxCompletionPortThreads}",
        applied ? "applied" : "failed",
        currentWorkerThreads,
        targetWorkerThreads,
        currentCompletionPortThreads,
        targetCompletionPortThreads,
        maxWorkerThreads,
        maxCompletionPortThreads);
}
