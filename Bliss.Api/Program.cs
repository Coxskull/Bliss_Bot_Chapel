using System.Net;
using System.Threading.RateLimiting;
using System.Text.Json.Serialization;
using Bliss.Api.Demonstrations;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Api.Security;
using Microsoft.Extensions.FileProviders;
using Bliss.Infrastructure.DependencyInjection;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
SecretFileLoader.Apply(builder.Configuration, builder.Environment.ContentRootPath);
// Private one-shot HTTPS/OIDC metadata and signing-key preflight for the existing
// Railway app container. No HTTP listener, customer identity, token, or database.
if (args.Contains("--verify-hosted-oidc=true", StringComparer.Ordinal))
{
    if (args.Length != 1)
    {
        Console.WriteLine("TASK3B_HOSTED_OIDC_DISCOVERY=DENIED_INVALID_INVOCATION");
        Environment.ExitCode = 2;
        return;
    }
    var issuerAuth = builder.Configuration
        .GetSection(BlissAuthenticationOptions.SectionName)
        .Get<BlissAuthenticationOptions>() ?? new BlissAuthenticationOptions();
    var providerResult = await HostedOidcDiscovery.RunAsync(
        issuerAuth.Authority, issuerAuth.Enabled, issuerAuth.SupabaseEnabled, issuerAuth.ClientId);
    // Fixed vocabulary only. Do NOT log issuer, OAuth secrets or discovery JSON.
    Console.WriteLine("TASK3B_HOSTED_OIDC_DISCOVERY=" + providerResult);
    Environment.ExitCode = providerResult == HostedOidcDiscovery.Pass ? 0 : 2;
    return;
}
// Explicit process-local diagnostic mode: no HTTP listener or application jobs.
if (args.Contains("--verify-hosted-database=true", StringComparer.Ordinal))
{
    var diagnostic = await HostedDatabaseDiagnostic.RunAsync(builder.Configuration.GetConnectionString("DefaultConnection"));
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(diagnostic));
    // Keep the intentionally locked public interface deployable while its
    // separate business DB has not had a backed-up initial migration.
    // All account-write requests must remain OFF. Do not call this schema-ready.
    var lockedInterfaceOnly = builder.Configuration.GetValue<bool>("Runtime:RestrictedPreview")
        && !builder.Configuration.GetValue<bool>("Authentication:AdvertiserRegistrationRequested")
        && !builder.Configuration.GetValue<bool>("Authentication:AdvertiserSelfServiceRequested")
        && !builder.Configuration.GetValue<bool>("Authentication:AdvertiserPrivacyRequestsRequested")
        && !builder.Configuration.GetValue<bool>("Authentication:CreatorSelfServiceRequested")
        && !builder.Configuration.GetValue<bool>("Authentication:AskAlphaVisitorEnrollmentRequested");
    var lockedPreviewAccepted = diagnostic.AllowsLockedPreviewPredeploy(lockedInterfaceOnly);
    Console.WriteLine(lockedPreviewAccepted
        ? "TASK3B_DEPLOYMENT_SCOPE=LOCKED_INTERFACE_PREVIEW_ONLY"
        : diagnostic.Success ? "TASK3B_DEPLOYMENT_SCOPE=SCHEMA_METADATA_PRESENT_NOT_ACCOUNT_ACCEPTANCE"
            : "TASK3B_DEPLOYMENT_SCOPE=UNVERIFIED");
    Environment.ExitCode = diagnostic.Success || lockedPreviewAccepted ? 0 : 2;
    return;
}
// The destructive initial-install mode must be an EXACT two-argument opt-in.
// A lone or malformed flag never becomes a normal migration or HTTP start.
var initialInstall = MigrationCommand.InitialInstallRequested(args);
if (args.Contains(MigrationCommand.InitialInstallArgument, StringComparer.Ordinal)
    && !initialInstall)
    throw new InvalidOperationException("Invalid guarded initial-install invocation.");
var creatorIncrementalInstall = MigrationCommand.CreatorIncrementalRequested(args);
if (args.Contains(MigrationCommand.CreatorIncrementalArgument, StringComparer.Ordinal)
    && !creatorIncrementalInstall)
    throw new InvalidOperationException("Invalid guarded creator-incremental invocation.");
var geminiIncrementalInstall = MigrationCommand.GeminiIncrementalRequested(args);
if (args.Contains(MigrationCommand.GeminiIncrementalArgument, StringComparer.Ordinal)
    && !geminiIncrementalInstall)
    throw new InvalidOperationException("Invalid guarded Gemini-incremental invocation.");
var industryIncrementalInstall = MigrationCommand.CreatorIndustryIncrementalRequested(args);
if (args.Contains(MigrationCommand.CreatorIndustryIncrementalArgument, StringComparer.Ordinal)
    && !industryIncrementalInstall)
    throw new InvalidOperationException("Invalid guarded creator-industry invocation.");
var customQuoteIncremental = MigrationCommand.CustomQuoteIncrementalRequested(args);
var customQuoteRollback = MigrationCommand.CustomQuoteRollbackRequested(args);
if ((args.Contains(MigrationCommand.CustomQuoteIncrementalArgument, StringComparer.Ordinal) && !customQuoteIncremental)
    || (args.Contains(MigrationCommand.CustomQuoteRollbackArgument, StringComparer.Ordinal) && !customQuoteRollback))
    throw new InvalidOperationException("Invalid guarded custom-quote invocation.");
var industryReviewed = MigrationCommand.CreatorIndustryReviewedRequested(args);
var industryReviewedRollback = MigrationCommand.CreatorIndustryReviewedRollbackRequested(args);
if ((args.Contains(MigrationCommand.CreatorIndustryReviewedArgument, StringComparer.Ordinal) && !industryReviewed)
    || (args.Contains(MigrationCommand.CreatorIndustryReviewedRollbackArgument, StringComparer.Ordinal) && !industryReviewedRollback))
    throw new InvalidOperationException("Invalid guarded creator-industry reviewed invocation.");
var economicsReferenceMarket = MigrationCommand.EconomicsReferenceMarketRequested(args);
if (args.Contains(MigrationCommand.EconomicsReferenceMarketArgument, StringComparer.Ordinal) && !economicsReferenceMarket)
    throw new InvalidOperationException("Invalid guarded economics-reference invocation.");
var customerBudgetStatements = MigrationCommand.CustomerBudgetStatementsRequested(args);
if (args.Contains(MigrationCommand.CustomerBudgetStatementsArgument, StringComparer.Ordinal) && !customerBudgetStatements)
    throw new InvalidOperationException("Invalid guarded customer-budget invocation.");
var applyMigrations = MigrationCommand.Requested(args);
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
var authentication = builder.Configuration
    .GetSection(BlissAuthenticationOptions.SectionName)
    .Get<BlissAuthenticationOptions>() ?? new BlissAuthenticationOptions();
var runtime = builder.Configuration
    .GetSection(BlissRuntimeOptions.SectionName)
    .Get<BlissRuntimeOptions>() ?? new BlissRuntimeOptions();

if (!authentication.Enabled && !builder.Environment.IsDevelopment() && !runtime.RestrictedPreview)
{
    throw new InvalidOperationException(
        "OIDC authentication must be enabled outside Development. "
        + "Set Authentication__Enabled=true and configure the identity provider.");
}

if (authentication.Enabled
    && (string.IsNullOrWhiteSpace(authentication.Authority)
        || string.IsNullOrWhiteSpace(authentication.ClientId)))
{
    throw new InvalidOperationException(
        "Authentication:Authority and Authentication:ClientId are required when OIDC is enabled.");
}

if (!builder.Environment.IsDevelopment()
    && string.IsNullOrWhiteSpace(runtime.DataProtectionKeysPath))
{
    throw new InvalidOperationException(
        "Runtime:DataProtectionKeysPath is required outside Development so OIDC sessions survive restarts and replicas.");
}

if (runtime.WriteRateLimitPermitLimit <= 0
    || runtime.AuthenticationRateLimitPermitLimit <= 0
    || runtime.RateLimitWindowSeconds <= 0
    || runtime.CreativeGeneration.TimeoutSeconds <= 0
    || runtime.CreativeGeneration.MaxImageBytes <= 0)
{
    throw new InvalidOperationException("Runtime rate-limit values must be positive.");
}

if (LoopbackIngress.IsConfigured(runtime, builder.Configuration))
{
    builder.WebHost.ConfigureKestrel(options => LoopbackIngress.ConfigureBackend(options, runtime.LoopbackIngress));
    if (!builder.Environment.IsDevelopment())
        Console.WriteLine(LoopbackIngress.PlatformDomainMarker(runtime, builder.Configuration));
}

var posture = ProductionPostureEvaluator.Evaluate(
    ProductionPostureEvaluator.CreateInput(builder.Environment, builder.Configuration, authentication, runtime));
// Production startup emits only fixed readiness categories; never log secrets,
// configuration values, customer identifiers, or a false hosted acceptance.
if (!builder.Environment.IsDevelopment())
    foreach (var marker in RegistrationReleaseReadinessMarkers.Build(posture, authentication, runtime))
        Console.WriteLine(marker);
// Registration-only release keeps the rest of Bliss in locked preview.
if (runtime.PublicAdvertiserRegistrationOnly
    && (!runtime.RestrictedPreview || !authentication.Enabled
        || !authentication.SupabaseEnabled
        || !authentication.AdvertiserRegistrationRequested))
    throw new InvalidOperationException(
        "Public advertiser signup requires preview isolation, issuer authentication and an explicit registration flag.");
// A pending applicant's enrollment lane is selected by the server during
// challenge, bound into protected OIDC state, and reduced to exactly one marker.
if (!runtime.RestrictedPreview || runtime.PublicAdvertiserRegistrationOnly)
    ProductionPostureEvaluator.Ensure(posture);
// Restricted preview refuses ordinary migrations. Only the existing guarded
// empty-catalog initial install or a ONE-MIGRATION creator-only path with a
// current off-host/isolated recovery receipt can execute as one-shot processes.
if (runtime.RestrictedPreview && applyMigrations && !initialInstall && !creatorIncrementalInstall && !geminiIncrementalInstall && !industryIncrementalInstall
    && !customQuoteIncremental && !customQuoteRollback && !economicsReferenceMarket && !customerBudgetStatements
    && !industryReviewed && !industryReviewedRollback)
    throw new InvalidOperationException("Migrations are unavailable in restricted preview.");

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
    });

builder.Services.AddDbContext<BlissDbContext>(options =>
{
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("DefaultConnection"));
});

builder.Services.AddBlissInfrastructure(builder.Configuration);
builder.Services.AddSingleton<ProspectDemonstrationStore>();
builder.Services.AddSingleton<DemonstrationVideoStudio>();
builder.Services.AddSingleton<ProspectDemonstrationService>();
builder.Services.AddScoped<EconomicsAcceptedPriceReader>();
// AGM-015 T04: placement planning consults the canonical hold ledger (CampaignPlacementService is in Infrastructure).
builder.Services.AddScoped<Bliss.Infrastructure.Persistence.IPlacementInventoryGuard, PlacementInventoryGuard>();
builder.Services.AddSingleton(builder.Configuration.GetSection("FinancialPreparation").Get<Bliss.Api.Financials.FinancialPreparationOptions>() ?? new Bliss.Api.Financials.FinancialPreparationOptions());
builder.Services.AddScoped<Bliss.Api.Financials.AcceptedFinancialQuoteImporter>();
builder.Services.AddScoped<Bliss.Api.Financials.IFinancialPreparation, Bliss.Api.Financials.FinancialPreparationService>();
builder.Services.AddScoped<Bliss.Api.Financials.FinancialMockWorkflow>();
builder.Services.AddScoped<Bliss.Api.Financials.FinancialMockReviewWorkflow>();
builder.Services.AddScoped<EconomicsNegotiationGate>();
builder.Services.AddScoped<BlissRematchGate>();
builder.Services.AddScoped<WeddingPlannerWakeGate>();
builder.Services.AddScoped<LaneTempoService>();
builder.Services.AddScoped<SubscriptionLedgerService>();
builder.Services.AddScoped<ContactRouteService>();
builder.Services.AddScoped<BatchMeasurementService>();
builder.Services.AddScoped<MarketplaceHandoffService>();
builder.Services.AddScoped<CreativeApprovalService>();
builder.Services.AddScoped<LearningLedgerService>();
builder.Services.AddScoped<RotationPeriodService>();
builder.Services.AddScoped<EconomicsPhaseAcceptanceService>();
builder.Services.AddScoped<HostedAcceptanceService>();
builder.Services.AddScoped<CoverageWeekService>();
builder.Services.AddScoped<MarketplaceMetricsService>();
builder.Services.AddScoped<ClosedModelsService>();
builder.Services.AddScoped<CreativeAcademyService>();
builder.Services.AddScoped<BlueprintPhaseService>();
builder.Services.AddScoped<AcademyProductionService>();
builder.Services.AddScoped<CreativeHandoffService>();
builder.Services.AddScoped<AskAlphaLineagePreflightService>();
builder.Services.AddScoped<CampaignMeasurementService>();
builder.Services.AddScoped<ControlledAiService>();
builder.Services.AddScoped<PaidStarterExecution>();
// AGM-019 Task 7: automatic latent reconsideration. The signal and mission are always registered (status reads, tests);
// the worker only when both default-off flags are set at startup.
builder.Services.AddSingleton<LatentReconsiderationSignal>();
builder.Services.AddSingleton<ResearchLeadsRevisionTracker>();
builder.Services.AddScoped<LatentReconsiderationMission>();
if (LatentReconsiderationMission.Enabled(builder.Configuration)) builder.Services.AddHostedService<LatentReconsiderationWorker>();
if (!runtime.RestrictedPreview || (runtime.PublicAdvertiserRegistrationOnly
    && authentication.Enabled && authentication.SupabaseEnabled
    && authentication.StaffCreativeReadinessRequested && authentication.StaffCreativePreparationRequested
    && authentication.AdvertiserCreativeProviderConsentRequested
    && runtime.ControlledAi.RestrictedImageRun.Configured
    && runtime.ControlledAi.RestrictedImageRun.DispatchRequested
    && runtime.ControlledAi.RestrictedImageRun.ExternalBillingReconciled))
    builder.Services.AddHostedService<ControlledAiWorker>();
builder.Services.AddHttpClient<IControlledAiProvider, ConfiguredControlledAiProvider>(client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
// #983 Mission Control Factory view: fixed read-only Factory readings over the existing Bliss read channel.
builder.Services.AddHttpClient<FactoryConsoleReader>(client =>
{
    client.BaseAddress = FactoryOrigin.Base;
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHttpClient<StarterLivePaymentReadback>(client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
// Issue #891 stage 5: custom-quote checkout. Inert without the owner-provisioned restricted key and the default-off switch.
builder.Services.AddHttpClient<ICustomQuoteCheckoutProvider, StripeCustomQuoteCheckoutProvider>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<CustomQuoteCheckoutService>();
builder.Services.AddScoped<CreativeGenerationService>();
builder.Services.AddScoped<CreativeAcceptanceVoyageService>();
builder.Services.AddScoped<MissionControlEvidenceService>();
builder.Services.AddHttpClient<ICreativeImageGenerator, ConfiguredCreativeImageGenerator>(client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false
});
builder.Services.AddSingleton(authentication);
builder.Services.AddSingleton(runtime);
builder.Services.AddSingleton(posture);
builder.Services.AddSingleton<OperationalEventStore>();
builder.Services.AddScoped<OperatorIdentity>();
builder.Services.AddScoped<WeddingPlannerAccess>();
builder.Services.AddProblemDetails();
builder.Services.Configure<ForwardedHeadersOptions>(options => TrustedForwarding.Configure(options, runtime, builder.Configuration));
var dataProtection = builder.Services
    .AddDataProtection()
    .SetApplicationName("BlissBotChapel");
if (!string.IsNullOrWhiteSpace(runtime.DataProtectionKeysPath))
{
    var keyDirectory = Directory.CreateDirectory(runtime.DataProtectionKeysPath);
    dataProtection.PersistKeysToFileSystem(keyDirectory);
}

if (!string.IsNullOrWhiteSpace(runtime.DataProtectionCertificatePath))
{
    dataProtection.ProtectKeysWithCertificate(
        DataProtectionCertificateLoader.Load(
            runtime.DataProtectionCertificatePath,
            runtime.DataProtectionCertificatePassword));
}
builder.Services
    .AddHealthChecks()
    .AddCheck<DatabaseReadinessHealthCheck>(
        "database",
        tags: ["ready"]);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        var http = context.HttpContext;
        http.Response.Headers.RetryAfter = runtime.RateLimitWindowSeconds.ToString();
        http.RequestServices.GetRequiredService<OperationalEventStore>().Record(
            new OperationalEvent(
                DateTime.UtcNow,
                "RateLimited",
                http.Request.Method,
                RequestCorrelation.SafePath(http),
                StatusCodes.Status429TooManyRequests,
                RequestCorrelation.Resolve(http)));
        await http.Response.WriteAsJsonAsync(
            new { error = "Rate limit exceeded. Retry later." },
            cancellationToken);
    };
    options.AddPolicy(
        BlissRateLimitPolicies.Authentication,
        context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = runtime.AuthenticationRateLimitPermitLimit,
                Window = TimeSpan.FromSeconds(runtime.RateLimitWindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy(
        BlissRateLimitPolicies.Writes,
        context => RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirst("sub")?.Value
                ?? context.User.Identity?.Name
                ?? context.Connection.RemoteIpAddress?.ToString()
                ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = runtime.WriteRateLimitPermitLimit,
                Window = TimeSpan.FromSeconds(runtime.RateLimitWindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "__Host-Bliss-Csrf";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.HeaderName = "X-CSRF-TOKEN";
});
var authenticationBuilder = builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    })
    .AddCookie(options =>
    {
        options.Cookie.Name = "__Host-Bliss-Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
        options.Events.OnSigningIn = context =>
        {
            if (context.Principal?.Identity is System.Security.Claims.ClaimsIdentity identity)
            {
                context.Principal = new System.Security.Claims.ClaimsPrincipal(
                    OidcRoleClaimMapper.Align(identity, authentication.NameClaimType, authentication.RoleClaimType));
            }

            return Task.CompletedTask;
        };
    });

if (authentication.Enabled)
{
    authenticationBuilder.AddOpenIdConnect(options =>
    {
        options.Authority = authentication.Authority;
        options.ClientId = authentication.ClientId;
        options.ClientSecret = authentication.ClientSecret;
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = true;
        options.MapInboundClaims = false;
        options.Scope.Clear();
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Scope.Add("email");
        options.TokenValidationParameters = new TokenValidationParameters
        {
            NameClaimType = authentication.NameClaimType,
            RoleClaimType = authentication.RoleClaimType
        };
        OidcRoleClaimMapper.Configure(options, authentication);
        if (authentication.SupabaseEnabled) SupabaseOidc.Configure(options, authentication);
    });
}

builder.Services.AddAuthorization(options =>
{
    var accessPolicy = new AuthorizationPolicyBuilder()
        .RequireAssertion(context =>
            !authentication.Enabled
            || context.User.Identity?.IsAuthenticated == true)
        .Build();
    options.DefaultPolicy = accessPolicy;
    options.FallbackPolicy = accessPolicy;
    options.AddPolicy(
        BlissAuthorization.WritePolicy,
        policy => policy.RequireAssertion(context =>
            BlissAuthorization.CanWrite(context.User, authentication)));
    options.AddPolicy(
        BlissAuthorization.StaffReadPolicy,
        policy => policy.RequireAssertion(context =>
            BlissAuthorization.CanReadOperations(context.User, authentication)));
    options.AddPolicy(
        BlissAuthorization.ReviewPolicy,
        policy => policy.RequireAssertion(context =>
            BlissAuthorization.CanReview(context.User, authentication)));
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new()
    {
        Title = "Bliss Bot Chapel API",
        Version = "v1",
        Description = "Standalone Bliss API: controlled ingestion, matching, human review, campaign placement planning, and Wedding Planner foundation."
    });
});

if (builder.Configuration.GetValue<bool>(GeminiRelayPreflight.EnabledKey))
    builder.Services.AddHostedService<GeminiRelayPreflight>();

var app = builder.Build();
// AGM-015 T09: the automatic latent pass is registered only when enabled; say so once, so a hosted log with no
// pass receipts reads as DISABLED rather than as "enabled and found nothing". Flag state only, no configuration values.
app.Logger.LogInformation("LatentReconsiderationWorker {State}",
    LatentReconsiderationMission.Enabled(app.Configuration) ? "ENABLED_REGISTERED" : "DISABLED_NOT_REGISTERED");

if (applyMigrations)
{
    // Before any DB schema write, independently verify a TLS-authenticated,
    // as-yet-empty catalog AND exactly the backed-up owner-approved target.
    // Backup receipt and target identity live only in private environment vars.
    // This mode does not start HTTP, enable signups or relax Global STOP.
    if (initialInstall)
    {
        var databaseConnection = app.Configuration.GetConnectionString("DefaultConnection");
        var catalog = await HostedDatabaseDiagnostic.RunAsync(databaseConnection);
        MigrationCommand.ValidateInitialEmptyHostedInstall(
            runtime.RestrictedPreview,
            app.Environment.IsProduction(),
            databaseConnection,
            catalog,
            Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST"),
            Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME"),
            Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_BACKUP_EVIDENCE_ID"));
    }

    using var migrateScope = app.Services.CreateScope();
    var migrateDb = migrateScope.ServiceProvider.GetRequiredService<BlissDbContext>();
    if (creatorIncrementalInstall)
    {
        // No HTTP listener, customer signup or background worker is started.
        // The backup identifier is a hash of an owner-held, fresh, independently
        // restored encrypted archive evidence receipt; never the archive itself.
        // Fixed output only; do not send SQL/connection exception details to logs.
        try
        {
            var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
            var before = await HostedDatabaseDiagnostic.RunAsync(connectionString);
            MigrationCommand.ValidateCreatorIncrementalHostedInstall(
                runtime.RestrictedPreview, app.Environment.IsProduction(),
                authentication.AdvertiserRegistrationRequested,
                authentication.CreatorRegistrationRequested,
                connectionString, before,
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST"),
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME"),
                Environment.GetEnvironmentVariable("BLISS_TASK4_CREATOR_RECOVERY_MANIFEST_SHA256"));
            var changed = await CreatorIncrementalMigration.ApplyOnceAsync(migrateDb, connectionString!, before);
            Console.WriteLine(changed ? MigrationCommand.CreatorIncrementalCompletionLine
                : MigrationCommand.CreatorIncrementalAlreadyPresentLine);
        }
        catch
        {
            Console.WriteLine("TASK4_CREATOR_INCREMENTAL_SCHEMA=REFUSED_OR_NOT_VERIFIED");
            Environment.ExitCode = 2;
        }
        return;
    }
    if (geminiIncrementalInstall)
    {
        try
        {
            var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
            var before = await HostedDatabaseDiagnostic.RunAsync(connectionString);
            MigrationCommand.ValidateGeminiIncrementalHostedInstall(
                app.Environment.IsProduction(), connectionString, before,
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST"),
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME"),
                Environment.GetEnvironmentVariable("BLISS_GEMINI_RECOVERY_MANIFEST_SHA256"));
            var changed = await GeminiIncrementalMigration.ApplyOnceAsync(migrateDb, connectionString!, before);
            Console.WriteLine(changed ? MigrationCommand.GeminiIncrementalCompletionLine
                : MigrationCommand.GeminiIncrementalAlreadyPresentLine);
        }
        catch
        {
            Console.WriteLine("GEMINI_ENGINEERING_SCHEMA=REFUSED_OR_NOT_VERIFIED");
            Environment.ExitCode = 2;
        }
        return;
    }
    if (industryIncrementalInstall)
    {
        try
        {
            var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
            var before = await HostedDatabaseDiagnostic.RunAsync(connectionString);
            // Reuse the existing populated-production target, TLS and recovery-evidence check.
            // The industry runner has its own exact migration ID and recovery receipt.
            MigrationCommand.ValidateGeminiIncrementalHostedInstall(
                app.Environment.IsProduction(), connectionString, before,
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST"),
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME"),
                Environment.GetEnvironmentVariable("BLISS_CREATOR_INDUSTRY_RECOVERY_MANIFEST_SHA256"));
            var changed = await CreatorIndustryIncrementalMigration.ApplyOnceAsync(migrateDb, connectionString!, before);
            Console.WriteLine(changed ? "CREATOR_INDUSTRY_SCHEMA=PASS" : "CREATOR_INDUSTRY_SCHEMA=ALREADY_PRESENT_VERIFIED");
        }
        catch
        {
            Console.WriteLine("CREATOR_INDUSTRY_SCHEMA=REFUSED_OR_NOT_VERIFIED");
            Environment.ExitCode = 2;
        }
        return;
    }
    if (industryReviewed || industryReviewedRollback)
    {
        var prefix = industryReviewed ? "CREATOR_INDUSTRY_REVIEWED_SCHEMA" : "CREATOR_INDUSTRY_REVIEWED_SCHEMA_ROLLBACK";
        try
        {
            var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
            var before = await HostedDatabaseDiagnostic.RunAsync(connectionString);
            // The existing populated-production target, VerifyFull TLS and recovery-receipt check; own receipt variable.
            MigrationCommand.ValidateGeminiIncrementalHostedInstall(
                app.Environment.IsProduction(), connectionString, before,
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST"),
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME"),
                Environment.GetEnvironmentVariable("BLISS_CREATOR_INDUSTRY_RECOVERY_MANIFEST_SHA256"));
            var outcome = industryReviewed
                ? await CreatorIndustryReviewedMigration.ApplyOnceAsync(migrateDb, connectionString!)
                : await CreatorIndustryReviewedMigration.RollbackIfEmptyAsync(migrateDb, connectionString!);
            Console.WriteLine(prefix + outcome switch
            {
                CreatorIndustryReviewedMigration.Outcome.Applied => "=PASS",
                CreatorIndustryReviewedMigration.Outcome.AlreadyPresentVerified => industryReviewed ? "=ALREADY_PRESENT_VERIFIED" : "=ALREADY_ABSENT_VERIFIED",
                _ => "=COMMITTED_READBACK_UNAVAILABLE",
            });
            if (outcome == CreatorIndustryReviewedMigration.Outcome.CommittedReadbackUnavailable) Environment.ExitCode = 3;
        }
        catch
        {
            Console.WriteLine(prefix + "=REFUSED_OR_NOT_VERIFIED");
            Environment.ExitCode = 2;
        }
        return;
    }
    if (customQuoteIncremental || customQuoteRollback)
    {
        var prefix = customQuoteIncremental ? "CUSTOM_QUOTE_SCHEMA" : "CUSTOM_QUOTE_SCHEMA_ROLLBACK";
        try
        {
            var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
            var before = await HostedDatabaseDiagnostic.RunAsync(connectionString);
            // The existing populated-production target, VerifyFull TLS and recovery-receipt check; own receipt variable.
            MigrationCommand.ValidateGeminiIncrementalHostedInstall(
                app.Environment.IsProduction(), connectionString, before,
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST"),
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME"),
                Environment.GetEnvironmentVariable("BLISS_CUSTOM_QUOTE_RECOVERY_MANIFEST_SHA256"));
            var outcome = customQuoteIncremental
                ? await CustomQuoteIncrementalMigration.ApplyOnceAsync(migrateDb, connectionString!)
                : await CustomQuoteIncrementalMigration.RollbackIfEmptyAsync(migrateDb, connectionString!);
            Console.WriteLine(prefix + outcome switch
            {
                CustomQuoteIncrementalMigration.Outcome.Applied => "=PASS",
                CustomQuoteIncrementalMigration.Outcome.AlreadyPresentVerified => customQuoteIncremental ? "=ALREADY_PRESENT_VERIFIED" : "=ALREADY_ABSENT_VERIFIED",
                // Verified before COMMIT and committed; only the independent read-back failed. Not a refusal: re-run to verify.
                _ => "=COMMITTED_READBACK_UNAVAILABLE",
            });
            if (outcome == CustomQuoteIncrementalMigration.Outcome.CommittedReadbackUnavailable) Environment.ExitCode = 3;
        }
        catch
        {
            Console.WriteLine(prefix + "=REFUSED_OR_NOT_VERIFIED");
            Environment.ExitCode = 2;
        }
        return;
    }
    if (customerBudgetStatements)
    {
        const string prefix = "CUSTOMER_BUDGET_STATEMENTS_SCHEMA";
        try
        {
            var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
            var before = await HostedDatabaseDiagnostic.RunAsync(connectionString);
            MigrationCommand.ValidateGeminiIncrementalHostedInstall(
                app.Environment.IsProduction(), connectionString, before,
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST"),
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME"),
                Environment.GetEnvironmentVariable("BLISS_CUSTOMER_BUDGET_RECOVERY_MANIFEST_SHA256"));
            var outcome = await Bliss.Api.Operations.CustomerBudgetStatements.InstallOnceAsync(connectionString!);
            Console.WriteLine(prefix + (outcome == Bliss.Api.Operations.CustomerBudgetStatements.InstallOutcome.Installed
                ? "=PASS" : "=ALREADY_PRESENT_VERIFIED"));
        }
        catch
        {
            Console.WriteLine(prefix + "=REFUSED_OR_NOT_VERIFIED");
            Environment.ExitCode = 2;
        }
        return;
    }
    if (economicsReferenceMarket)
    {
        const string prefix = "ECONOMICS_REFERENCE_MARKET";
        try
        {
            var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
            var before = await HostedDatabaseDiagnostic.RunAsync(connectionString);
            // The existing populated-production target, VerifyFull TLS and current recovery evidence; own receipt variable.
            MigrationCommand.ValidateGeminiIncrementalHostedInstall(
                app.Environment.IsProduction(), connectionString, before,
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_HOST"),
                Environment.GetEnvironmentVariable("BLISS_INITIAL_INSTALL_EXPECTED_DB_NAME"),
                Environment.GetEnvironmentVariable("BLISS_ECONOMICS_REFERENCE_RECOVERY_MANIFEST_SHA256"));
            var outcome = await EconomicsReferenceMarketInstaller.ApplyOnceAsync(connectionString!);
            Console.WriteLine(prefix + outcome switch
            {
                EconomicsReferenceMarketInstaller.Outcome.Inserted => "=PASS",
                EconomicsReferenceMarketInstaller.Outcome.AlreadyPresentVerified => "=ALREADY_PRESENT_VERIFIED",
                _ => "=COMMITTED_READBACK_UNAVAILABLE",
            });
            if (outcome == EconomicsReferenceMarketInstaller.Outcome.CommittedReadbackUnavailable) Environment.ExitCode = 3;
        }
        catch
        {
            Console.WriteLine(prefix + "=REFUSED_OR_NOT_VERIFIED");
            Environment.ExitCode = 2;
        }
        return;
    }
    migrateDb.Database.Migrate();
    Console.WriteLine(initialInstall
        ? MigrationCommand.InitialInstallCompletionLine
        : MigrationCommand.CompletionLine);
    return;
}

// AGM-015 T02: default-off one-shot internal assessment provisioning (INSPECT | APPLY) through this service's own database
// connection. Prints one non-secret receipt line, never throws, never activates; normal startup always continues.
if (!string.IsNullOrWhiteSpace(app.Configuration[InternalAssessmentProvisioning.ModeSetting]))
{
    InternalAssessmentProvisioning.Receipt receipt;
    try
    {
        using var provisioningScope = app.Services.CreateScope();
        var provisioningDb = provisioningScope.ServiceProvider.GetRequiredService<BlissDbContext>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        receipt = await InternalAssessmentProvisioning.RunAsync(provisioningDb, app.Configuration[InternalAssessmentProvisioning.ModeSetting],
            app.Configuration, async ct => (await provisioningDb.Database.GetPendingMigrationsAsync(ct)).ToList(),
            ct => InternalAssessmentProvisioning.MissingSchemaContract(provisioningDb, ct), timeout.Token);
    }
    catch (Exception)
    {
        receipt = new InternalAssessmentProvisioning.Receipt(InternalAssessmentProvisioning.Schema, "UNKNOWN", "REFUSED_STARTUP_ERROR",
            InternalAssessmentProvisioning.WorkspaceId, InternalAssessmentProvisioning.AdvertiserId, false, "NOT_CHECKED", 0, 0, [], false, null, null, null,
            DateTime.UtcNow.ToString("O"));
    }
    Console.WriteLine(InternalAssessmentProvisioning.Line(receipt));
}

var ingressObservations = 0;
app.Use(async (context, next) =>
{
    var observation = IngressDiagnostic.Observe(context, runtime);
    if (observation is not null && Interlocked.Increment(ref ingressObservations) <= 3)
        app.Logger.LogInformation("BlissIngressDiagnostic {Observation}", System.Text.Json.JsonSerializer.Serialize(observation));
    await next(context);
});
app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    var requestId = RequestCorrelation.Resolve(context);
    context.RequestServices.GetRequiredService<OperationalEventStore>().RememberRequest(requestId);
    context.Response.OnStarting(() =>
    {
        context.Response.Headers[RequestCorrelation.HeaderName] = requestId;
        return Task.CompletedTask;
    });
    await next();
});
app.Use(async (context, next) =>
{
    await RequestCompletionLog.InvokeAsync(context, app.Logger, next);
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
            + (context.Request.Path.Equals(new PathString("/staff-creative-preparation.html"), StringComparison.OrdinalIgnoreCase)
                || context.Request.Path.Equals(new PathString("/advertiser-dashboard.html"), StringComparison.OrdinalIgnoreCase)
                || context.Request.Path.Equals(new PathString("/production.html"), StringComparison.OrdinalIgnoreCase)
                || context.Request.Path.Equals(new PathString("/internal-academy-assessment.html"), StringComparison.OrdinalIgnoreCase)
                ? "img-src 'self' data: blob:; connect-src 'self' "
                : "img-src 'self' data:; connect-src 'self' ")
            + (authentication.SupabaseEnabled ? new Uri(authentication.Authority).GetLeftPart(UriPartial.Authority) : "")
            + (AskAlphaFrontend.HasEnabledResponse(context)
                && (context.Request.Path == "/" || context.Request.Path.Equals(new PathString("/index.html"), StringComparison.OrdinalIgnoreCase))
                ? " " + AskAlphaFrontend.GatewayOrigin : "")
            + (context.Request.Path.Equals(new PathString("/creator-operator-review.html"), StringComparison.OrdinalIgnoreCase)
                || context.Request.Path.Equals(new PathString("/staff-creative-preparation.html"), StringComparison.OrdinalIgnoreCase)
                || context.Request.Path.Equals(new PathString("/production.html"), StringComparison.OrdinalIgnoreCase)
                ? "; media-src 'self' blob:" : "")
            + "; frame-ancestors 'none'; "
            + "base-uri 'self'; form-action " + Bliss.Api.Controllers.GeminiMcpController.FormActionSources(context);
        return Task.CompletedTask;
    });
    await next();
});

// Engineering-only creator form files must NEVER become publicly served,
// even if the application preview lock is later lifted.
app.Use((context, next) => CreatorRegistrationPreviewIsolation.InvokeAsync(context, next));
var frontendRoot = FrontendHost.ResolveRoot(app.Environment);
if (runtime.RestrictedPreview)
{
    if (runtime.PublicAdvertiserRegistrationOnly)
        app.Use((context, next) => PublicAdvertiserRegistrationGate.InvokeAsync(context, next,
            authentication.Enabled && authentication.SupabaseEnabled && authentication.CreatorRegistrationRequested,
            authentication.Enabled && authentication.SupabaseEnabled && authentication.StaffCreativeReadinessRequested,
            authentication.Enabled && authentication.SupabaseEnabled && authentication.StaffCreativeReadinessRequested && authentication.StaffCreativePreparationRequested,
            // Same switch as StarterStripeWebhookController; the controller still verifies the signing secret.
            app.Configuration.GetValue<bool>("Runtime:StarterStripeWebhook:Enabled"),
            // Same predicate as GeminiMcpController; disabled unless explicitly configured.
            Bliss.Api.Controllers.GeminiMcpController.IsEnabled(app.Configuration, authentication),
            // T02: the single owner-configured internal Academy assessment workspace (unset: nothing opens).
            Bliss.Api.Operations.FactoryArtworkCustody.InternalWorkspace(app.Configuration),
            // AGM-015 section 05: staff economics research and benchmark evidence (default-off; staff identity provider required).
            authentication.Enabled && authentication.SupabaseEnabled
                && app.Configuration.GetValue<bool>("Runtime:EconomicsResearch:StaffAccessEnabled"),
            // AGM-015 T02: staff commercial review/preview only (default-off; same predicate as the controllers).
            Bliss.Api.Security.CommercialReviewAccess.Enabled(app.Configuration, authentication),
            // UI-first Executive overview for authenticated issuer-bound staff only (default-off).
            authentication.Enabled && authentication.SupabaseEnabled && authentication.StaffCreativeReadinessRequested
                && app.Configuration.GetValue<bool>("Runtime:ExecutiveOverview:StaffAccessEnabled"),
            // All console departments read-only for the same staff identity (default-off; needs the Executive switch).
            app.Configuration.GetValue<bool>("Runtime:StaffConsole:ReadAccessEnabled"),
            // Staff console internal workflows, exact POST routes only (default-off; needs the read and Executive switches).
            app.Configuration.GetValue<bool>("Runtime:StaffConsole:WriteAccessEnabled")));
    else
        app.Use((context, next) => RestrictedPreviewGate.InvokeAsync(context, next));
}
var publicFrontend = Path.Combine(frontendRoot, "public");
app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals(new PathString("/index.html"), StringComparison.OrdinalIgnoreCase)
        && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
        await AskAlphaFrontend.ServeAsync(context, publicFrontend, AskAlphaFrontend.IsEnabled(app.Configuration));
    else
        await next();
});
var operationsFrontend = Path.Combine(frontendRoot, "operations");
var generatedCreativeRoot = string.IsNullOrWhiteSpace(runtime.CreativeGeneration.OutputPath)
    ? Path.Combine(operationsFrontend, "generated")
    : Path.GetFullPath(runtime.CreativeGeneration.OutputPath);
// A locked interface preview cannot serve generated media and must never
// attempt to write into the immutable /app image as an unprivileged user.
if (!runtime.RestrictedPreview)
    Directory.CreateDirectory(generatedCreativeRoot);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(publicFrontend)
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(operationsFrontend),
    RequestPath = "/operations"
});
if (!runtime.RestrictedPreview && !Path.GetFullPath(generatedCreativeRoot).StartsWith(
        Path.GetFullPath(operationsFrontend) + Path.DirectorySeparatorChar,
        StringComparison.Ordinal))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(generatedCreativeRoot),
        RequestPath = "/operations/generated"
    });
}

if (app.Environment.IsDevelopment() && !runtime.RestrictedPreview)
{
    app.UseSwagger();
    app.UseSwaggerUI();

    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<BlissDbContext>();
    var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
    if (!string.IsNullOrWhiteSpace(connectionString) && db.Database.IsRelational())
    {
        try
        {
            if (db.Database.CanConnect())
            {
                var phase1 = scope.ServiceProvider.GetRequiredService<Phase1DataSeeder>();
                await phase1.SeedAsync();
                var phase2 = scope.ServiceProvider.GetRequiredService<Phase2DataSeeder>();
                await phase2.SeedAsync();
                var phase3 = scope.ServiceProvider.GetRequiredService<Phase3DataSeeder>();
                await phase3.SeedAsync();
                var weddingPlanner = scope.ServiceProvider.GetRequiredService<WeddingPlannerDataSeeder>();
                await weddingPlanner.SeedAsync();
                var economics = scope.ServiceProvider.GetRequiredService<EconomicsDataSeeder>();
                await economics.SeedAsync();
                var economicsPhase2 = scope.ServiceProvider.GetRequiredService<EconomicsPhase2DataSeeder>();
                await economicsPhase2.SeedAsync();
                var economicsPhase3 = scope.ServiceProvider.GetRequiredService<EconomicsPhase3DataSeeder>();
                await economicsPhase3.SeedAsync();
                var economicsPhase4 = scope.ServiceProvider.GetRequiredService<EconomicsPhase4DataSeeder>();
                await economicsPhase4.SeedAsync();
                var economicsPhase6 = scope.ServiceProvider.GetRequiredService<EconomicsPhase6DataSeeder>();
                await economicsPhase6.SeedAsync();
            }
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "Phase 1 seed skipped because the database was not reachable.");
        }
    }
}

app.UseHttpsRedirection();
app.UseAuthentication();
app.Use((context, next) => GeminiEngineeringWorkload.AuthenticateAsync(context, next, app.Configuration));
app.Use(async (context, next) =>
{
    await next();
    var status = context.Response.StatusCode;
    if (status is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
    {
        context.RequestServices.GetRequiredService<OperationalEventStore>().Record(
            new OperationalEvent(
                DateTime.UtcNow,
                status == StatusCodes.Status401Unauthorized ? "Unauthorized" : "Forbidden",
                context.Request.Method,
                RequestCorrelation.SafePath(context),
                status,
                RequestCorrelation.Resolve(context)));
    }
});
// An approved creator may read only their own verified account, not the
// legacy authenticated marketplace APIs. This does not override preview STOP,
// OIDC authentication, CSRF, rate limiting or per-record authorization.
app.Use(async (context, next) =>
{
    if (CreatorApiBoundary.ShouldDeny(context, authentication))
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new
        {
            error = "Creator account access is limited to your verified profile."
        });
        return;
    }

    await next();
});
// An advertiser cookie cannot read legacy creator directories, campaigns,
// staff routes, or another advertiser's records.
app.Use(async (context, next) =>
{
    if (AdvertiserApiBoundary.ShouldDeny(context, authentication))
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new
        {
            error = "Advertiser account access is limited to your verified business profile."
        });
        return;
    }
    await next();
});
app.Use(async (context, next) =>
{
    if (AdvertiserRegistrationBoundary.ShouldDeny(context, authentication))
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { error = "Advertiser registration is limited to the registration endpoint." });
        return;
    }
    await next();
});
app.Use(async (context, next) =>
{
    if (CreatorRegistrationBoundary.ShouldDeny(context, authentication))
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { error = "Creator registration is limited to its own registration endpoints." });
        return;
    }
    await next();
});
app.UseRateLimiter();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    var unsafeApiRequest = authentication.Enabled
        && context.Request.Path.StartsWithSegments("/api")
        && !HttpMethods.IsGet(context.Request.Method)
        && !HttpMethods.IsHead(context.Request.Method)
        && !HttpMethods.IsOptions(context.Request.Method)
        && !HttpMethods.IsTrace(context.Request.Method);

    if (unsafeApiRequest && !(GeminiEngineeringWorkload.IsEngineeringRequest(context)
        && GeminiEngineeringWorkload.IsVerified(context)))
    {
        try
        {
            await context.RequestServices
                .GetRequiredService<IAntiforgery>()
                .ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "CSRF validation failed. Refresh the session and retry."
            });
            return;
        }
    }

    await next();
});
app.MapControllers();
app.MapGet("/api/auth/supabase-config", () =>
    authentication.SupabaseEnabled && authentication.SupabasePublishableKey.StartsWith("sb_publishable_", StringComparison.Ordinal)
        ? Results.Json(new { url = new Uri(authentication.Authority).GetLeftPart(UriPartial.Authority),
            publishableKey = authentication.SupabasePublishableKey, clientId = authentication.ClientId,
            advertiserRegistrationEnabled = authentication.Enabled && authentication.AdvertiserRegistrationRequested,
            creatorRegistrationEnabled = authentication.Enabled && authentication.CreatorRegistrationRequested,
            advertiserPrivacyRequestsEnabled = authentication.Enabled && authentication.SupabaseEnabled
                && authentication.AdvertiserPrivacyRequestsRequested })
        : Results.Problem("Supabase login is not configured.", statusCode: 503))
    .AllowAnonymous();
app.MapHealthChecks(
        "/health/live",
        new HealthCheckOptions
        {
            Predicate = _ => false,
            ResponseWriter = HealthCheckResponseWriter.WriteAsync
        })
    .AllowAnonymous()
    .DisableRateLimiting();
app.MapHealthChecks(
        "/health/ready",
        new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains("ready"),
            ResponseWriter = HealthCheckResponseWriter.WriteAsync
        })
    .AllowAnonymous()
    .DisableRateLimiting();
app.MapGet("/health/posture", (ProductionPostureReport report) => Results.Json(report.Document))
    .AllowAnonymous()
    .DisableRateLimiting();
app.MapGet(
        "/",
        (HttpContext context) => AskAlphaFrontend.ServeAsync(context, publicFrontend, AskAlphaFrontend.IsEnabled(app.Configuration)))
    .AllowAnonymous();
app.MapGet(
        "/operations",
        () => Results.File(Path.Combine(operationsFrontend, "index.html"), "text/html"))
    .AllowAnonymous();
// The financial review is its own built SPA (Dockerfile copies it to operations/financial-review/). Its canonical
// directory URL must serve that app, not fall through to the Mission Control shell below (#575 8088156027). Without the
// built app the URL is 404, never the generic console. The page is static; its APIs keep the reviewer boundary.
var financialReviewIndex = Path.Combine(operationsFrontend, "financial-review", "index.html");
// One endpoint: routing treats the slash and no-slash forms as the same template (two endpoints would be ambiguous).
app.MapGet("/operations/financial-review", (HttpContext context) =>
        !(context.Request.Path.Value ?? "").EndsWith('/') ? Results.Redirect("/operations/financial-review/")
        : File.Exists(financialReviewIndex) ? Results.File(financialReviewIndex, "text/html")
        : Results.NotFound())
    .AllowAnonymous();
app.MapFallbackToFile(
        "/operations/{*path:nonfile}",
        "index.html",
        new StaticFileOptions { FileProvider = new PhysicalFileProvider(operationsFrontend) })
    .AllowAnonymous();
if (runtime.LoopbackIngress.Enabled)
{
    await using var ingress = LoopbackIngress.BuildProxy(runtime, builder.Configuration);
    await ingress.StartAsync();
    try { await app.RunAsync(); }
    finally { await ingress.StopAsync(); }
}
else app.Run();

public partial class Program;
