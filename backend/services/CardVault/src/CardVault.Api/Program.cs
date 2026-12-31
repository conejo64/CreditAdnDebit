using BuildingBlocks.Kafka;
using BuildingBlocks.Outbox;
using CardVault.Application.Contracts;
using CardVault.Api.Security;
using CardVault.Domain;
using CardVault.Infrastructure.Identity.Auth;
using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Outbox;
using CardVault.Infrastructure.Persistence.Catalog;
using CardVault.Infrastructure.Persistence.Routing;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using CardVault.Application;
using CardVault.Application.Services;
using CardVault.Infrastructure.Notifications;
using CardVault.Infrastructure.Notifications.Providers;
using CardVault.Infrastructure.Notifications.Templates;
using CardVault.Infrastructure.Notifications.Webhooks;
using CardVault.Infrastructure.Messaging.Consumers;
using CardVault.Infrastructure.Persistence.Issuer;
using CardVault.Api.Pci;
using CardVault.Infrastructure.Messaging.Publishers;
using CardVault.Api.Vault;
using CardVault.Infrastructure.Persistence.Billing;
using CardVault.Infrastructure.Persistence.Migrations;
using CardVault.Infrastructure.Persistence.Switch;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;
using OpenTelemetry.Metrics;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog((ctx, cfg) => cfg.ReadFrom.Configuration(ctx.Configuration));
// v26 - OpenTelemetry (Tracing + Metrics)
var otelServiceName = builder.Configuration["OpenTelemetry:ServiceName"] ?? "CardVault.Api";
var otelOtlpEndpoint = builder.Configuration["OpenTelemetry:OtlpEndpoint"]; // e.g., http://localhost:4317
var otelConsole = (builder.Configuration["OpenTelemetry:ConsoleExporter"] ?? "true").Equals("true", StringComparison.OrdinalIgnoreCase);
builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService(otelServiceName)).WithTracing(t =>
{
    t.AddSource("CardVault").AddSource("BuildingBlocks.Kafka").AddAspNetCoreInstrumentation().AddHttpClientInstrumentation();
    if (!string.IsNullOrWhiteSpace(otelOtlpEndpoint))
        t.AddOtlpExporter(o => o.Endpoint = new Uri(otelOtlpEndpoint));
    if (otelConsole)
        t.AddConsoleExporter();
}).WithMetrics(m =>
{
    m.AddMeter("CardVault.Metrics").AddAspNetCoreInstrumentation().AddRuntimeInstrumentation().AddMeter("BuildingBlocks.Kafka.Metrics").AddPrometheusExporter();
});
// ADR-4: CORS allowlist — origins driven by config (SEC-6). AllowAnyOrigin removed.
// Empty Cors:AllowedOrigins in appsettings.json = no CORS; dev origins in
// appsettings.Development.json; prod origins via env var Cors__AllowedOrigins__0..n.
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddControllers();
builder.Services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<ApplicationMarker>());
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<IssuerService>();
builder.Services.AddScoped<CreditPolicyService>();
builder.Services.AddScoped<LedgerService>();
builder.Services.AddScoped<AnalyticsService>();
builder.Services.AddScoped<AccountingService>();
builder.Services.AddScoped<LoyaltyService>();
builder.Services.AddScoped<WalletService>();
builder.Services.AddScoped<CreditLimitManagementService>();
builder.Services.AddScoped<BillingService>();
builder.Services.AddScoped<BillingMaintenanceService>();
builder.Services.AddScoped<SettlementService>();
builder.Services.AddScoped<DisputesService>();
builder.Services.AddScoped<PaymentAllocatorService>();
builder.Services.AddScoped<MinimumPaymentService>();
builder.Services.AddScoped<DailyInterestAccrualService>();
builder.Services.AddScoped<FeeService>();
builder.Services.AddScoped<DisputeService>();
builder.Services.AddScoped<HoldService>();
builder.Services.AddScoped<HoldMaintenanceService>();
builder.Services.AddScoped<IssuerAuthorizationService>();
builder.Services.AddScoped<AvailableCreditService>();
builder.Services.AddScoped<RiskDecisionService>();
builder.Services.AddScoped<AuthDecisionPublisher>();
builder.Services.AddScoped<CardVault.Application.Ports.IAuthDecisionPublisher>(sp => sp.GetRequiredService<AuthDecisionPublisher>());
builder.Services.AddScoped<StatementPdfService>();
builder.Services.AddScoped<CustomerService>();
builder.Services.AddScoped<InstallmentService>();
builder.Services.AddScoped<PinService>();
builder.Services.AddScoped<ThreeDsService>();
builder.Services.AddScoped<NotificationService>();
// ── Slice 1a: Notification channel abstractions (interfaces, FSM, registry stub) ──
builder.Services.AddSingleton<IDeliveryStateMachine>(new DeliveryStateMachine());
// ── Slice 1b: Dispatcher options + provider options ──
builder.Services.Configure<NotificationDispatcherOptions>(builder.Configuration.GetSection("Notifications:Dispatcher"));
builder.Services.Configure<TwilioOptions>(builder.Configuration.GetSection("Notifications:Providers:Twilio"));
builder.Services.Configure<SendGridOptions>(builder.Configuration.GetSection("Notifications:Providers:SendGrid"));
// ── Slice 1b: SendGrid email provider (typed HttpClient) ──
builder.Services.AddSingleton<IApiKeyProvider, EnvironmentSendGridApiKeyProvider>();
builder.Services.AddHttpClient<SendGridEmailProvider>(client =>
{
    client.BaseAddress = new Uri("https://api.sendgrid.com");
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton<INotificationProvider>(sp =>
    sp.GetRequiredService<SendGridEmailProvider>());
// ── Slice 2a: Movistar Ecuador SMS provider (typed HttpClient, registered BEFORE Twilio) ──
builder.Services.Configure<MovistarOptions>(builder.Configuration.GetSection("Notifications:Providers:MovistarEc"));
builder.Services.AddSingleton<IMovistarApiKeyProvider, EnvironmentMovistarApiKeyProvider>();
builder.Services.AddHttpClient<MovistarEcuadorSmsProvider>(client =>
{
    var baseUrl = builder.Configuration["Notifications:Providers:MovistarEc:BaseUrl"]
                  ?? "https://sms.movistar.ec";
    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton<INotificationProvider>(sp =>
    sp.GetRequiredService<MovistarEcuadorSmsProvider>());
// ── Slice 1b: Twilio SMS provider (typed HttpClient) ──
builder.Services.AddSingleton<ITwilioAuthTokenProvider, EnvironmentTwilioAuthTokenProvider>();
builder.Services.AddHttpClient<TwilioSmsProvider>(client =>
{
    client.BaseAddress = new Uri("https://api.twilio.com");
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton<INotificationProvider>(sp =>
    sp.GetRequiredService<TwilioSmsProvider>());
// Registry wires all registered INotificationProvider implementations (SendGrid + Twilio from 1b).
builder.Services.AddSingleton<INotificationProviderRegistry>(sp =>
    new NotificationProviderRegistry(sp.GetServices<INotificationProvider>()));
// ── Slice 1c: Razor template renderer + PCI guard ──
builder.Services.AddSingleton<PciTemplateGuard>();
builder.Services.AddScoped<INotificationTemplateRenderer>(_ => RazorNotificationTemplateRenderer.Create());
// ── Slice 1e: Webhook signature validator options + keyed registrations ──
builder.Services.Configure<TwilioWebhookOptions>(builder.Configuration.GetSection("Notifications:Providers:Twilio"));
builder.Services.Configure<SendGridWebhookOptions>(builder.Configuration.GetSection("Notifications:Webhook:SendGrid"));
builder.Services.Configure<MovistarWebhookOptions>(builder.Configuration.GetSection("Notifications:Webhook:MovistarEc"));
builder.Services.AddKeyedSingleton<IWebhookSignatureValidator>("twilio",
    (sp, _) => new TwilioWebhookSignatureValidator(sp.GetRequiredService<IOptions<TwilioWebhookOptions>>()));
builder.Services.AddKeyedSingleton<IWebhookSignatureValidator>("sendgrid",
    (sp, _) => new SendGridWebhookSignatureValidator(sp.GetRequiredService<IOptions<SendGridWebhookOptions>>()));
builder.Services.AddKeyedSingleton<IWebhookSignatureValidator>("movistar-ec",
    (sp, _) => new MovistarWebhookSignatureValidator(sp.GetRequiredService<IOptions<MovistarWebhookOptions>>()));
builder.Services.AddScoped<OpenBankingService>();
builder.Services.AddScoped<IPasswordResetService, PasswordResetService>();
builder.Services.AddSwaggerGen();
// G1-T5: CardVault is the token issuer. Its JWT options carry the ES256 private key (PEM via
// Jwt:PrivateKeyPem / Jwt:PrivateKeyPath, never committed); the validator fails startup on a
// missing/invalid key, a public key that does not pair with it, an ephemeral-key request
// outside Development, or a leftover HS256 Jwt:SigningKey. JwtSigningKeys turns the validated
// options into signing credentials, the bearer validation key and the JWKS entry.
builder.Services.AddOptions<JwtOptions>()
    .BindConfiguration(JwtOptions.Section)
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<JwtOptions>, JwtOptionsValidator>();
builder.Services.AddSingleton<JwtSigningKeys>();
// SEC-9: fail fast when required connection strings are absent from all config sources.
builder.Services.AddOptions<RequiredConnectionStringsOptions>()
    .BindConfiguration("ConnectionStrings")
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<RequiredConnectionStringsOptions>, RequiredConnectionStringsOptionsValidator>();
builder.Services.AddOptions<IssuerApiOptions>()
    .BindConfiguration(IssuerApiOptions.Section)
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<IssuerApiOptions>, IssuerApiOptionsValidator>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddScoped<CardVault.Application.Ports.IUserTokenService>(sp => sp.GetRequiredService<TokenService>());
builder.Services.AddScoped<CardVault.Application.Ports.IOpenBankingTokenIssuer>(sp => sp.GetRequiredService<TokenService>());
builder.Services.AddSingleton(builder.Configuration.GetSection("Pci").Get<PciOptions>() ?? new PciOptions());
builder.Services.AddScoped<PciAuditPublisher>();
builder.Services.AddScoped<CardVault.Application.Ports.IPciAuditPublisher>(sp => sp.GetRequiredService<PciAuditPublisher>());
builder.Services.AddTransient<CardVault.Api.Pci.RequestIdMiddleware>();
// SEC-12: response security headers on every response.
builder.Services.AddTransient<CardVault.Api.Security.SecurityHeadersMiddleware>();
// DbContexts
builder.Services.AddDbContext<CardVaultDbContext>(opt => opt.UseNpgsql(builder.Configuration.GetConnectionString("Postgres")));
builder.Services.AddDbContext<IdentityAppDbContext>(opt => opt.UseSqlServer(builder.Configuration.GetConnectionString("SqlServerIdentity")));
// Identity + MFA
builder.Services.AddIdentityCore<AppUser>(opt =>
{
    // G1-T2: PCI DSS v4 8.3.6 — minimum 12 characters; the default character rules
    // (digit, upper, lower, non-alphanumeric) stay in force.
    opt.Password.RequiredLength = 12;
    // G1-T1: PCI DSS v4 8.3.4 — lock after 10 consecutive failures for 30 minutes.
    // The auth handlers drive the counter through UserManager (AccessFailedAsync /
    // ResetAccessFailedCountAsync / IsLockedOutAsync).
    opt.Lockout.MaxFailedAccessAttempts = 10;
    opt.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(30);
    opt.Lockout.AllowedForNewUsers = true;
    opt.User.RequireUniqueEmail = true;
    opt.SignIn.RequireConfirmedAccount = false;
    opt.Tokens.AuthenticatorTokenProvider = TokenOptions.DefaultAuthenticatorProvider;
}).AddRoles<IdentityRole>().AddEntityFrameworkStores<IdentityAppDbContext>().AddSignInManager().AddDefaultTokenProviders();
// AuthN/AuthZ
// G1-T5: the bearer handler validates with the public half of the issuer key (ES256 only).
// Options are resolved from DI so they are the validated ones, including an ephemeral pair.
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer()
    .AddJwtBearer(IssuerApiOptions.AuthenticationScheme, _ => { });
// The internal issuer API has its own scheme: only its audience, and only from the Authorization header.
builder.Services.AddOptions<JwtBearerOptions>(IssuerApiOptions.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>, JwtSigningKeys>((o, jwtOptions, signingKeys) =>
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Value.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Value.Audience + TokenService.InternalAudienceSuffix,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKeys.PublicSecurityKey,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        });
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>, JwtSigningKeys>((o, jwtOptions, signingKeys) =>
    {
        var jwt = jwtOptions.Value;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKeys.PublicSecurityKey,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidateLifetime = true
        };
        // SEC-03: accept the access token from the cv_at cookie when no Authorization
        // header is present, so browser clients never need to read the token via JS.
        // Validation params/policies above are unchanged.
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                if (string.IsNullOrEmpty(context.Request.Headers.Authorization) &&
                    context.Request.Cookies.TryGetValue(CardVault.Api.Security.AuthCookieNames.AccessToken, out var cookieToken) &&
                    !string.IsNullOrEmpty(cookieToken))
                {
                    context.Token = cookieToken;
                }

                return Task.CompletedTask;
            }
        };
    });
builder.Services.AddAuthorization(options =>
{
    static bool HasScope(ClaimsPrincipal user, string scope)
        => user.Claims
            .Where(c => c.Type == "scope")
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Any(x => string.Equals(x, scope, StringComparison.OrdinalIgnoreCase));

    // Helper: rol canónico OR permiso granular
    static bool RoleOrPerm(ClaimsPrincipal user, string perm, params string[] roles)
        => roles.Any(user.IsInRole) || user.HasClaim("perm", perm);

    options.AddPolicy("CanOperateIssuer",       p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.IssuerOperate,        "Admin", "Operator")));
    options.AddPolicy("CanManageSwitchRoutes",  p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.RoutingManage,         "Admin")));
    options.AddPolicy("CanManageCards",         p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.CardsManage,           "Admin", "Operator")));
    options.AddPolicy("CanManageCreditPolicies",p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.CreditPoliciesManage,  "Admin")));
    options.AddPolicy("CanViewLedger",          p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.LedgerView,            "Admin", "Operator", "Auditor")));
    options.AddPolicy("CanOperateLedger",       p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.LedgerOperate,         "Admin", "Operator")));
    options.AddPolicy("CanViewBilling",         p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.BillingView,           "Admin", "Operator", "Auditor")));
    options.AddPolicy("CanOperateBilling",      p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.BillingOperate,        "Admin", "Operator")));
    options.AddPolicy("CanManageBillingPolicies",p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.BillingPoliciesManage,"Admin")));
    options.AddPolicy("CanManageRisk",          p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.RiskManage,            "Admin", "Operator")));
    options.AddPolicy("CanViewDisputes",        p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.DisputesView,          "Admin", "Operator", "Auditor")));
    options.AddPolicy("CanManageDisputes",      p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.DisputesManage,        "Admin", "Operator")));
    options.AddPolicy("CanViewSettlement",      p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.SettlementView,        "Admin", "Auditor")));
    options.AddPolicy("CanRunSettlement",       p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.SettlementRun,         "Admin")));
    options.AddPolicy("CanOperateSwitch",       p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.SwitchOperate,         "Admin", "Operator")));
    options.AddPolicy("CanViewSwitchMonitor",   p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.SwitchMonitor,         "Admin", "Auditor")));
    options.AddPolicy("CanViewAudit",           p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.AuditView,             "Admin", "Auditor")));
    options.AddPolicy("CanRotateVaultKeys",     p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.VaultRotateKeys,       "Admin")));
    options.AddPolicy("CanManageUsersRoles",    p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.UsersManage,           "Admin")));
    options.AddPolicy("CanDetokenize",          p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.VaultDetokenize,       "Admin")));
    options.AddPolicy("CanViewAnalytics",       p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.AnalyticsView,         "Admin", "Operator", "Auditor")));
    options.AddPolicy("CanViewLoyalty",         p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.LoyaltyView,           "Admin", "Operator", "Auditor")));
    options.AddPolicy("CanManageLoyalty",       p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.LoyaltyManage,         "Admin", "Operator")));
    options.AddPolicy("CanManageWallets",       p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.WalletsManage,         "Admin", "Operator")));
    options.AddPolicy("CanOperateWalletPayments",p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.WalletsPay,           "Admin", "Operator")));
    options.AddPolicy("CanViewCreditLimits",    p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.CreditLimitsView,      "Admin", "Operator", "Auditor")));
    options.AddPolicy("CanManageCreditLimits",  p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.CreditLimitsManage,    "Admin", "Operator")));
    options.AddPolicy("CanViewAccounting",      p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.AccountingView,        "Admin", "Auditor")));
    options.AddPolicy("CanManageAccounting",    p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.AccountingManage,      "Admin")));
    options.AddPolicy("CanViewCollections",     p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.CollectionsView,       "Admin", "Operator", "Auditor")));
    options.AddPolicy("CanManageCollections",   p => p.RequireAssertion(ctx => RoleOrPerm(ctx.User, PermissionCatalog.CollectionsManage,     "Admin", "Operator")));
    options.AddPolicy(IssuerApiOptions.Policy, p => p
        .AddAuthenticationSchemes(IssuerApiOptions.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireClaim("scope", TokenService.IssuerAuthorizeScope));
    options.AddPolicy("CanReadOpenBankingBalances", p => p.RequireAssertion(ctx =>
        string.Equals(ctx.User.FindFirstValue("grant_type"), "client_credentials", StringComparison.OrdinalIgnoreCase) &&
        HasScope(ctx.User, "ob:balances")));
    options.AddPolicy("CanReadOpenBankingTransactions", p => p.RequireAssertion(ctx =>
        string.Equals(ctx.User.FindFirstValue("grant_type"), "client_credentials", StringComparison.OrdinalIgnoreCase) &&
        HasScope(ctx.User, "ob:transactions")));
});
// Resolve vault options early so the rate limiter can bind limits from config
var vaultOptForRateLimit = builder.Configuration.GetSection("Vault").Get<CardVault.Api.Vault.VaultOptions>() ?? new CardVault.Api.Vault.VaultOptions();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("vault_detokenize", httpContext => RateLimitPartition.GetFixedWindowLimiter(partitionKey: httpContext.User?.Identity?.Name ?? httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon", factory: _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueProcessingOrder = QueueProcessingOrder.OldestFirst, QueueLimit = 0 }));
    options.AddPolicy("auth_password_reset", httpContext => RateLimitPartition.GetFixedWindowLimiter(partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon", factory: _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueProcessingOrder = QueueProcessingOrder.OldestFirst, QueueLimit = 0 }));
    // ── G1-T1: anonymous authentication endpoints (fixed window, per client IP) ──
    // Policy defaults: login 10/min, mfa 10/min (enable + verify share a window),
    // refresh 30/min, internal service token 10/min. Overridable through Auth:RateLimits:{Login|Mfa|Refresh|InternalToken}:PermitLimit
    // and :WindowSeconds (tests lower the limits; operators may raise them behind a
    // trusted proxy). The partition is the client IP only: the request body is not
    // available to the synchronous partitioner, so per-e-mail keying would need a
    // body-peeking middleware — IP keying is the stricter default against spraying.
    var authRlConfig = builder.Configuration;
    RateLimitPartition<string> AuthFixedWindow(HttpContext httpContext, string policy, string configKey, int defaultPermitLimit)
    {
        var permitLimit = int.TryParse(authRlConfig[$"Auth:RateLimits:{configKey}:PermitLimit"], out var pl) && pl > 0 ? pl : defaultPermitLimit;
        var windowSeconds = int.TryParse(authRlConfig[$"Auth:RateLimits:{configKey}:WindowSeconds"], out var ws) && ws > 0 ? ws : 60;
        var clientIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"{policy}:{clientIp}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = TimeSpan.FromSeconds(windowSeconds),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
    }
    options.AddPolicy("auth_login",   httpContext => AuthFixedWindow(httpContext, "auth_login",   "Login",   defaultPermitLimit: 10));
    options.AddPolicy("auth_mfa",     httpContext => AuthFixedWindow(httpContext, "auth_mfa",     "Mfa",     defaultPermitLimit: 10));
    options.AddPolicy("auth_refresh", httpContext => AuthFixedWindow(httpContext, "auth_refresh", "Refresh", defaultPermitLimit: 30));
    options.AddPolicy(IssuerApiOptions.TokenRateLimit, httpContext => AuthFixedWindow(httpContext, IssuerApiOptions.TokenRateLimit, "InternalToken", defaultPermitLimit: 10));
    options.AddPolicy("vault_admin_ops", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        partitionKey: httpContext.User?.Identity?.Name ?? httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon",
        factory: _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = vaultOptForRateLimit.AdminRateLimit.PermitLimit,
            Window = TimeSpan.FromSeconds(vaultOptForRateLimit.AdminRateLimit.WindowSeconds),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = vaultOptForRateLimit.AdminRateLimit.QueueLimit
        }));
    // ── Slice 1e: per-provider webhook delivery-callback rate-limit ──
    // Limit is read from config at request time so tests can override via UseSetting().
    // Config key: Notifications:Webhook:RateLimits:{providerId}  (case-insensitive)
    // Partition key: webhook:{providerId}  (isolated per provider)
    var webhookRlConfig = builder.Configuration;
    options.AddPolicy("notifications_webhook", httpContext =>
    {
        var providerId = httpContext.GetRouteValue("providerId")?.ToString() ?? "unknown";
        var limit = int.TryParse(
            webhookRlConfig[$"Notifications:Webhook:RateLimits:{providerId}"],
            out var l) ? l : 60; // deny-tighter-by-default: unconfigured providers get 60/min
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"webhook:{providerId}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
    });
});
// Vault (internal tokenization)
var vaultOpt = builder.Configuration.GetSection("Vault").Get<CardVault.Api.Vault.VaultOptions>() ?? new CardVault.Api.Vault.VaultOptions();
builder.Services.AddSingleton(vaultOpt);
builder.Services.AddSingleton<CardVault.Api.Vault.VaultCrypto>();
builder.Services.AddSingleton<CardVault.Application.Ports.IContactDataEncryptor>(sp => sp.GetRequiredService<CardVault.Api.Vault.VaultCrypto>());
builder.Services.AddScoped<CardVault.Api.Vault.TokenVaultService>();
builder.Services.AddScoped<CardVault.Application.Ports.IPanVault>(sp => sp.GetRequiredService<CardVault.Api.Vault.TokenVaultService>());
builder.Services.AddScoped<CardVault.Api.Vault.VaultSettingsStore>();
// Vault job options + hosted services
var vaultJobOpt = builder.Configuration.GetSection("VaultJob").Get<CardVault.Api.Vault.VaultJobOptions>() ?? new CardVault.Api.Vault.VaultJobOptions();
builder.Services.AddSingleton(vaultJobOpt);
builder.Services.AddHostedService<CardVault.Api.Vault.VaultStartupInitializer>();
builder.Services.AddHostedService<CardVault.Api.Vault.VaultReencryptHostedService>();
// Kafka event bus
var kafka = builder.Configuration.GetSection("Kafka");
builder.Services.AddSingleton<IEventBus>(_ => new KafkaEventBus(kafka["BootstrapServers"] ?? "localhost:9092", kafka["ClientId"] ?? "cardvault", kafka["SigningSecret"]));
// EF Outbox publisher
builder.Services.AddHostedService<EfOutboxPublisher>();
builder.Services.AddHostedService<SwitchTxnConsumer>();
builder.Services.AddHostedService<CardVault.Api.Background.HoldExpiryWorker>();
builder.Services.AddHostedService<CardVault.Api.Background.NotificationDispatcherWorker>();
builder.Services.AddScoped<CardVault.Infrastructure.Notifications.INotificationDispatcher,
    CardVault.Infrastructure.Notifications.NotificationDispatcher>();
builder.Services.AddHostedService<CardVault.Api.Background.DelinquencyEvaluationWorker>();
var app = builder.Build();

// ── Startup assertion: both vault rate-limit policies must be registered ──────
{
    var rlOptions = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>>().Value;
    var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("CardVault.Startup");

    // Reflect into the internal policy map to verify policy names.
    // The backing field name is "<PolicyMap>k__BackingField" in .NET 9 / ASP.NET Core 9
    // (the public PolicyMap property uses a compiler-generated backing field).
    // If the field is not found (e.g., ASP.NET Core renamed it in a future version),
    // fail loudly at startup rather than silently skipping the guard — a silent skip
    // would leave the policy-registration check permanently disabled without any warning.
    var policyMapField = typeof(Microsoft.AspNetCore.RateLimiting.RateLimiterOptions)
        .GetField("_policyMap", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
        ?? typeof(Microsoft.AspNetCore.RateLimiting.RateLimiterOptions)
        .GetField("<PolicyMap>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    if (policyMapField == null)
        throw new InvalidOperationException(
            "Startup assertion failed: could not locate RateLimiterOptions policies via reflection. " +
            "ASP.NET Core may have renamed or removed this internal field. " +
            "Update Program.cs startup guard to use the new field name.");

    if (policyMapField.GetValue(rlOptions) is System.Collections.IDictionary policyMap)
    {
        if (!policyMap.Contains("vault_detokenize"))
            throw new InvalidOperationException(
                "Rate-limit policy 'vault_detokenize' is not registered. " +
                "CardVault cannot start without all required vault rate-limit policies.");

        if (!policyMap.Contains("vault_admin_ops"))
            throw new InvalidOperationException(
                "Rate-limit policy 'vault_admin_ops' is not registered. " +
                "CardVault cannot start without all required vault rate-limit policies.");
    }

    startupLogger.LogInformation(
        "Vault admin rate-limit bound: {PermitLimit} req / {Window}s / queue {Queue}",
        vaultOptForRateLimit.AdminRateLimit.PermitLimit,
        vaultOptForRateLimit.AdminRateLimit.WindowSeconds,
        vaultOptForRateLimit.AdminRateLimit.QueueLimit);
}

// ── G1-T5: load the JWT signing key before serving anything ──────────────────
// Accessing the validated options here surfaces the operator-facing validation message
// (OptionsValidationException) ahead of any other startup work, and resolving the keys
// once logs which kid this instance signs with — the value a rotation is checked against.
{
    _ = app.Services.GetRequiredService<IOptions<JwtOptions>>().Value;
    var signingKeys = app.Services.GetRequiredService<JwtSigningKeys>();
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("CardVault.Startup").LogInformation(
        "JWT signing key loaded: alg={Algorithm} kid={KeyId} ephemeral={Ephemeral}",
        BuildingBlocks.Security.EcdsaKeyMaterial.Algorithm, signingKeys.KeyId, signingKeys.IsEphemeral);
}

// Create DBs quickly in Development (fast test). In prod, use Migrate().
using (var scope = app.Services.CreateScope())
{
    var sp = scope.ServiceProvider;
    var cardDb = sp.GetRequiredService<CardVaultDbContext>();
    var idDb = sp.GetRequiredService<IdentityAppDbContext>();
    var logger = sp.GetRequiredService<ILogger<Program>>();
    // Dev/test (or InMemory provider) uses EnsureCreated; prod applies migrations.
    // SEC-05: mirrors the identical IsoAudit.Api/IsoSwitch.Api guard — EnsureCreated/
    // Migrate() split alone would throw against a WebApplicationFactory-swapped
    // InMemory context, since Migrate() requires a relational provider.
    var isInMemory = cardDb.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) ?? false;
    var retryCount = 0;
    while (retryCount < 5)
    {
        try
        {
            logger.LogInformation("Attempting to apply migrations (Attempt {RetryCount}/5)...", retryCount + 1);
            if (app.Environment.IsDevelopment() || isInMemory)
            {
                cardDb.Database.EnsureCreated();
                try { idDb.Database.Migrate(); } catch { idDb.Database.EnsureCreated(); }
            }
            else
            {
                // Gate 0 / T7: the chain is a single InitialBaseline. A database provisioned earlier
                // with EnsureCreated() has the schema but no __EFMigrationsHistory; adopt the baseline
                // instead of re-creating every table (42P07). No-op on empty or already-migrated DBs.
                // See docs/runbooks/cardvault-migration-baseline.md.
                if (await MigrationBaselineAdoption.TryAdoptBaselineAsync(cardDb, logger))
                {
                    logger.LogWarning(
                        "CardVault database had the application schema but no migration history; " +
                        "recorded {MigrationId} as applied without running it (baseline adoption).",
                        MigrationBaselineAdoption.BaselineMigrationId);
                }
                cardDb.Database.Migrate();
                idDb.Database.Migrate();
            }
            logger.LogInformation("Migrations applied successfully.");
            break;
        }
        catch (Exception ex)
        {
            retryCount++;
            if (retryCount >= 5)
            {
                logger.LogCritical(ex, "Could not connect to databases after 5 attempts. Shutting down.");
                throw;
            }
            logger.LogWarning("Database not ready yet, retrying in 5 seconds... ({Message})", ex.Message);
            Thread.Sleep(5000);
        }
    }

    // Seed roles unconditionally — roles are not secrets (SEC-05, identity-and-access).
    var roleMgr = sp.GetRequiredService<RoleManager<IdentityRole>>();
    string[] roles = ["Admin", "Operator", "Auditor"];
    foreach (var r in roles)
        if (!await roleMgr.RoleExistsAsync(r))
            await roleMgr.CreateAsync(new IdentityRole(r));

    // SEC-05: default admin/operator/auditor USER seeding (shared password) is
    // Development-only. No compiled-in credential fallback — absent config never
    // fabricates a known admin. Matches the catalog-seed gate below.
    if (app.Environment.IsDevelopment())
    {
        var userMgr = sp.GetRequiredService<UserManager<AppUser>>();
        var adminEmail = app.Configuration["Seed:AdminEmail"];
        var sharedPass = app.Configuration["Seed:AdminPassword"];

        if (string.IsNullOrWhiteSpace(adminEmail) || string.IsNullOrWhiteSpace(sharedPass))
        {
            logger.LogWarning(
                "Seed:AdminEmail / Seed:AdminPassword not configured; skipping Development default " +
                "admin/operator/auditor user seeding.");
        }
        else
        {
            var seedUsers = new[]
            {
                new { Email = adminEmail, Roles = new[] { "Admin" }, Permissions = new[] { "vault:detokenize" } },
                new { Email = "operator@demo.com", Roles = new[] { "Operator" }, Permissions = Array.Empty<string>() },
                new { Email = "auditor@demo.com", Roles = new[] { "Auditor" }, Permissions = Array.Empty<string>() },
                new { Email = "admin.auditor@demo.com", Roles = new[] { "Admin", "Auditor" }, Permissions = new[] { "vault:detokenize" } },
                new { Email = "breakglass@demo.com", Roles = new[] { "Admin", "Operator", "Auditor" }, Permissions = new[] { "vault:detokenize" } }
            };

            foreach (var seedUser in seedUsers)
            {
                var user = await userMgr.FindByEmailAsync(seedUser.Email);
                if (user is null)
                {
                    user = new AppUser
                    {
                        UserName = seedUser.Email,
                        Email = seedUser.Email,
                        EmailConfirmed = true
                    };

                    var created = await userMgr.CreateAsync(user, sharedPass);
                    if (!created.Succeeded)
                        continue;
                }

                var currentRoles = await userMgr.GetRolesAsync(user);
                var rolesToAdd = seedUser.Roles.Except(currentRoles, StringComparer.OrdinalIgnoreCase).ToArray();
                if (rolesToAdd.Length > 0)
                    await userMgr.AddToRolesAsync(user, rolesToAdd);

                var currentClaims = await userMgr.GetClaimsAsync(user);
                foreach (var permission in seedUser.Permissions)
                {
                    if (!currentClaims.Any(c => c.Type == "perm" && string.Equals(c.Value, permission, StringComparison.OrdinalIgnoreCase)))
                        await userMgr.AddClaimAsync(user, new Claim("perm", permission));
                }
            }
        }
    }

    // Seed minimal catalogs (Development)
    if (app.Environment.IsDevelopment())
    {
        // Countries
        if (!await cardDb.Countries.AnyAsync())
        {
            cardDb.Countries.AddRange(new CountryEntity { Code = "EC", Name = "Ecuador", NumericCode = "218", Currency = "USD", Enabled = true }, new CountryEntity { Code = "US", Name = "United States", NumericCode = "840", Currency = "USD", Enabled = true });
        }

        // Card products
        if (!await cardDb.CardProducts.AnyAsync())
        {
            cardDb.CardProducts.AddRange(
                new CardProductEntity
                {
                    Code = "VISA_CREDIT_CLASSIC", Brand = "VISA", ProductType = "CREDIT", Name = "Visa Classic", Enabled = true, UpdatedOn = DateTimeOffset.UtcNow,
                    // Development seed values only, not regulatory rates. InstallmentService fails closed
                    // without a default APR, so a credit product needs one to defer purchases locally.
                    DefaultInstallmentApr = 0.16m,
                    MaxInstallmentApr = 0.18m
                },
                // Debit products never defer purchases: both APR fields stay null.
                new CardProductEntity { Code = "VISA_DEBIT", Brand = "VISA", ProductType = "DEBIT", Name = "Visa Debit", Enabled = true, UpdatedOn = DateTimeOffset.UtcNow });
        }

        // BIN ranges
        if (!await cardDb.BinRanges.AnyAsync())
        {
            cardDb.BinRanges.AddRange(new BinRangeEntity { BinStart = 400000, BinEnd = 499999, Brand = "VISA", Product = "CREDIT", IssuerName = "Demo Issuer", CountryCode = "EC", Enabled = true, UpdatedOn = DateTimeOffset.UtcNow });
        }

        await cardDb.SaveChangesAsync();

        if (!await cardDb.LedgerAccounts.AnyAsync())
        {
            cardDb.LedgerAccounts.AddRange(
                new CardVault.Infrastructure.Persistence.Accounting.LedgerAccountEntity { Id = Guid.NewGuid(), AccountCode = "100100", AccountName = "Cash Settlement", AccountType = "ASSET", CurrencyCode = "USD", Status = "ACTIVE" },
                new CardVault.Infrastructure.Persistence.Accounting.LedgerAccountEntity { Id = Guid.NewGuid(), AccountCode = "110100", AccountName = "Cardholder Receivable", AccountType = "ASSET", CurrencyCode = "USD", Status = "ACTIVE" },
                new CardVault.Infrastructure.Persistence.Accounting.LedgerAccountEntity { Id = Guid.NewGuid(), AccountCode = "110200", AccountName = "Settlement Receivable", AccountType = "ASSET", CurrencyCode = "USD", Status = "ACTIVE" },
                new CardVault.Infrastructure.Persistence.Accounting.LedgerAccountEntity { Id = Guid.NewGuid(), AccountCode = "210100", AccountName = "Network Clearing Payable", AccountType = "LIABILITY", CurrencyCode = "USD", Status = "ACTIVE" },
                new CardVault.Infrastructure.Persistence.Accounting.LedgerAccountEntity { Id = Guid.NewGuid(), AccountCode = "410100", AccountName = "Fee Income", AccountType = "INCOME", CurrencyCode = "USD", Status = "ACTIVE" },
                new CardVault.Infrastructure.Persistence.Accounting.LedgerAccountEntity { Id = Guid.NewGuid(), AccountCode = "410200", AccountName = "Interest Income", AccountType = "INCOME", CurrencyCode = "USD", Status = "ACTIVE" },
                new CardVault.Infrastructure.Persistence.Accounting.LedgerAccountEntity { Id = Guid.NewGuid(), AccountCode = "510100", AccountName = "Chargeback Expense", AccountType = "EXPENSE", CurrencyCode = "USD", Status = "ACTIVE" }
            );
            await cardDb.SaveChangesAsync();
        }

        if (!await cardDb.AccountingMappings.AnyAsync())
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            cardDb.AccountingMappings.AddRange(
                new CardVault.Infrastructure.Persistence.Accounting.AccountingMappingEntity { Id = Guid.NewGuid(), EventType = CardVault.Application.Services.AccountingService.PurchasePosted, ProductCode = "*", DebitAccountCode = "110100", CreditAccountCode = "210100", EffectiveDate = today },
                new CardVault.Infrastructure.Persistence.Accounting.AccountingMappingEntity { Id = Guid.NewGuid(), EventType = CardVault.Application.Services.AccountingService.PaymentApplied, ProductCode = "*", DebitAccountCode = "100100", CreditAccountCode = "110100", EffectiveDate = today },
                new CardVault.Infrastructure.Persistence.Accounting.AccountingMappingEntity { Id = Guid.NewGuid(), EventType = CardVault.Application.Services.AccountingService.FeePosted, ProductCode = "*", DebitAccountCode = "110100", CreditAccountCode = "410100", EffectiveDate = today },
                new CardVault.Infrastructure.Persistence.Accounting.AccountingMappingEntity { Id = Guid.NewGuid(), EventType = CardVault.Application.Services.AccountingService.InterestPosted, ProductCode = "*", DebitAccountCode = "110100", CreditAccountCode = "410200", EffectiveDate = today },
                new CardVault.Infrastructure.Persistence.Accounting.AccountingMappingEntity { Id = Guid.NewGuid(), EventType = CardVault.Application.Services.AccountingService.RefundPosted, ProductCode = "*", DebitAccountCode = "210100", CreditAccountCode = "110100", EffectiveDate = today },
                new CardVault.Infrastructure.Persistence.Accounting.AccountingMappingEntity { Id = Guid.NewGuid(), EventType = CardVault.Application.Services.AccountingService.ReversalPosted, ProductCode = "*", DebitAccountCode = "210100", CreditAccountCode = "110100", EffectiveDate = today },
                new CardVault.Infrastructure.Persistence.Accounting.AccountingMappingEntity { Id = Guid.NewGuid(), EventType = CardVault.Application.Services.AccountingService.ChargebackPosted, ProductCode = "*", DebitAccountCode = "510100", CreditAccountCode = "110100", EffectiveDate = today },
                new CardVault.Infrastructure.Persistence.Accounting.AccountingMappingEntity { Id = Guid.NewGuid(), EventType = CardVault.Application.Services.AccountingService.ClearingPosted, ProductCode = "*", DebitAccountCode = "210100", CreditAccountCode = "110200", EffectiveDate = today },
                new CardVault.Infrastructure.Persistence.Accounting.AccountingMappingEntity { Id = Guid.NewGuid(), EventType = CardVault.Application.Services.AccountingService.SettlementBatchPosted, ProductCode = "*", DebitAccountCode = "110200", CreditAccountCode = "210100", EffectiveDate = today }
            );
            await cardDb.SaveChangesAsync();
        }

        if (!await cardDb.OpenBankingClients.AnyAsync())
        {
            // SEC-05: no compiled-in fallback secret — skip with a warning rather than
            // fabricating a known Open Banking demo client secret.
            var secret = app.Configuration["Seed:OpenBankingClientSecret"];
            if (string.IsNullOrWhiteSpace(secret))
            {
                logger.LogWarning(
                    "Seed:OpenBankingClientSecret not configured; skipping Open Banking demo client seeding.");
            }
            else
            {
                cardDb.OpenBankingClients.Add(new CardVault.Infrastructure.Persistence.OpenBanking.OpenBankingClientEntity
                {
                    Id = Guid.NewGuid(),
                    ClientId = "ob_demo_client",
                    Name = "Demo Open Banking Client",
                    SecretHash = CardVault.Application.Services.OpenBankingService.HashSecret(secret),
                    AllowedScopes = "ob:balances ob:transactions",
                    Enabled = true,
                    AllowAllAccounts = true,
                    CreatedOn = DateTimeOffset.UtcNow,
                    UpdatedOn = DateTimeOffset.UtcNow
                });
                await cardDb.SaveChangesAsync();
            }
        }

        if (!await cardDb.RewardPrograms.AnyAsync())
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            cardDb.RewardPrograms.AddRange(
                new CardVault.Infrastructure.Persistence.Loyalty.RewardProgramEntity
                {
                    Id = Guid.NewGuid(),
                    ProductCode = "VISA_CREDIT_CLASSIC",
                    ProgramName = "Classic Cashback Plus",
                    CashbackRate = 0.01m,
                    PointsPerCurrencyUnit = 1m,
                    CurrencyCode = "USD",
                    IsActive = true,
                    EffectiveDate = today
                },
                new CardVault.Infrastructure.Persistence.Loyalty.RewardProgramEntity
                {
                    Id = Guid.NewGuid(),
                    ProductCode = "VISA_DEBIT",
                    ProgramName = "Debit Everyday Rewards",
                    CashbackRate = 0.0025m,
                    PointsPerCurrencyUnit = 0.25m,
                    CurrencyCode = "USD",
                    IsActive = true,
                    EffectiveDate = today
                });
            await cardDb.SaveChangesAsync();
        }

        if (!await cardDb.RewardCatalogItems.AnyAsync())
        {
            cardDb.RewardCatalogItems.AddRange(
                new CardVault.Infrastructure.Persistence.Loyalty.RewardCatalogItemEntity
                {
                    Id = Guid.NewGuid(),
                    Code = "STATEMENT_CREDIT_10",
                    Name = "Statement credit 10 USD",
                    Description = "Apply a 10 USD statement credit using accumulated cashback.",
                    CashbackCost = 10m,
                    PointsCost = 0m,
                    Status = CardVault.Infrastructure.Persistence.Loyalty.RewardCatalogItemStatus.Active
                },
                new CardVault.Infrastructure.Persistence.Loyalty.RewardCatalogItemEntity
                {
                    Id = Guid.NewGuid(),
                    Code = "AIRPORT_LOUNGE_DAYPASS",
                    Name = "Airport lounge day pass",
                    Description = "Redeem points for a lounge access benefit.",
                    CashbackCost = 0m,
                    PointsCost = 2500m,
                    Status = CardVault.Infrastructure.Persistence.Loyalty.RewardCatalogItemStatus.Active
                });
            await cardDb.SaveChangesAsync();
        }
    }
}

app.UseSerilogRequestLogging();
app.UseCors();
// SEC-12: security headers applied uniformly, before Swagger/auth/routing.
app.UseMiddleware<CardVault.Api.Security.SecurityHeadersMiddleware>();
// SEC-03/SEC-12: Swagger is gated to Development so the strict production CSP does not
// need 'unsafe-inline' to keep the docs UI working.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
app.UseAuthentication();
app.UseMiddleware<RequestIdMiddleware>();
// G1-T5 (slice-2 follow-up): the limiter runs after authentication but BEFORE authorization.
// After authorization, an anonymous request to an [Authorize] endpoint was answered 401 without
// ever being counted, so brute force against protected auth endpoints was never throttled.
// After authentication, HttpContext.User is populated, so the per-user vault_* partitions keep
// keying by principal instead of degrading to the client IP.
app.UseRateLimiter();
app.UseAuthorization();
app.MapPrometheusScrapingEndpoint("/metrics");
app.MapGet("/health", () => Results.Ok(new { service = "CardVault", status = "ok" }));
// G1-T5: public key set (RFC 7517) so validators and tooling can fetch the current signing
// key by kid. Public material only; short public cache so a rotation propagates in minutes.
app.MapGet("/.well-known/jwks.json", (JwtSigningKeys signingKeys, HttpResponse response) =>
{
    response.Headers.CacheControl = "public, max-age=300";
    return Results.Ok(new { keys = new[] { signingKeys.PublicJwk } });
}).AllowAnonymous();
app.MapGet("/health/vault", async (VaultSettingsStore store, CancellationToken ct) =>
{
    var s = await store.GetAsync(ct);
    return Results.Ok(new { activeKeyId = s.ActiveKeyId, updatedOn = s.UpdatedOn, lastReencryptRunOn = s.LastReencryptRunOn, lastReencryptUpdated = s.LastReencryptUpdated, lastReencryptStatus = s.LastReencryptStatus });
}).RequireAuthorization("CanViewAudit");
// -------------------- AUTH MOVED TO CONTROLLERS --------------------
// -------------------- ROUTING RULES MOVED TO CONTROLLERS --------------------
// -------------------- CATALOGS MOVED TO CONTROLLERS --------------------
// -------------------- DEMO PUBLISH --------------------
// -------------------- TOKENS, VAULT, AND AUDIT MOVED TO CONTROLLERS --------------------
// v28 - Audit read (PCI-safe)
// -------------------- SETTLEMENT, HOLDS, AND DISPUTES MOVED TO CONTROLLERS --------------------
app.MapControllers();
app.Run();
// Expose Program class for WebApplicationFactory in integration tests
public partial class Program { }
// Request records moved to CardVault.Application.Contracts (IssuerContracts.cs)
