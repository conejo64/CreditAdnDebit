using BuildingBlocks.Commercial;
using BuildingBlocks.Kafka;
using BuildingBlocks.Security;
using IsoSwitch.Api;
using IsoSwitch.Application;
using IsoSwitch.Application.Config;
using IsoSwitch.Application.Features.Issuer;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.Infrastructure.Messaging;
using IsoSwitch.Infrastructure.Consumers;
using IsoSwitch.Api.Iso8583;
using IsoSwitch.Api.Issuer;
using IsoSwitch.Api.Routing;
using IsoSwitch.Api.Security;
using Confluent.Kafka;
using IsoSwitch.Infrastructure.Persistence.Migrations;
using IsoSwitch.Infrastructure.Persistence.Routing;
using IsoSwitch.Infrastructure.Persistence.Catalog;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using IsoSwitch.Infrastructure.SwitchIso8583.Connectors;
using IsoSwitch.Infrastructure.SwitchIso8583.Iso;
using IsoSwitch.Infrastructure.SwitchIso8583.Net;
using IsoSwitch.Infrastructure.SwitchIso8583.Routing;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;
using OpenTelemetry.Metrics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using IsoSwitch.Api.Background;
using IsoSwitch.Api.Tcp;
using IsoSwitch.Api.Endpoints;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog((ctx, cfg) => cfg.ReadFrom.Configuration(ctx.Configuration));
// v26 - OpenTelemetry (Tracing + Metrics)
var otelServiceName = builder.Configuration["OpenTelemetry:ServiceName"] ?? "IsoSwitch.Api";
var otelOtlpEndpoint = builder.Configuration["OpenTelemetry:OtlpEndpoint"]; // e.g., http://localhost:4317
var otelConsole = (builder.Configuration["OpenTelemetry:ConsoleExporter"] ?? "true").Equals("true", StringComparison.OrdinalIgnoreCase);
builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService(otelServiceName)).WithTracing(t =>
{
    t.AddSource("IsoSwitch").AddSource("BuildingBlocks.Kafka").AddAspNetCoreInstrumentation().AddHttpClientInstrumentation();
    if (!string.IsNullOrWhiteSpace(otelOtlpEndpoint))
        t.AddOtlpExporter(o => o.Endpoint = new Uri(otelOtlpEndpoint));
    if (otelConsole)
        t.AddConsoleExporter();
}).WithMetrics(m =>
{
    m.AddMeter("IsoSwitch.Metrics").AddAspNetCoreInstrumentation().AddRuntimeInstrumentation().AddMeter("BuildingBlocks.Kafka.Metrics").AddPrometheusExporter();
});
// ADR-4: CORS allowlist — origins driven by config (SEC-6). AllowAnyOrigin removed.
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddCommercialOptions();
var commercialOptions = builder.Configuration.GetSection(CommercialOptions.Section).Get<CommercialOptions>() ?? new CommercialOptions();
// The governed claim register is still empty: its entries carry owner, reviewer and
// evidence metadata that only a governance review can supply, and the spec forbids
// disclosing a capability as verified without evidence. Publishing the running mode
// with no claims is the truthful state until that review lands.
builder.Services.AddSingleton<IClaimRegister>(_ => new StaticClaimRegister([]));
// ADR-1: TokenizationOptions with ValidateOnStart + custom placeholder validator
builder.Services.AddOptions<TokenizationOptions>()
    .BindConfiguration(TokenizationOptions.Section)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<TokenizationOptions>, TokenizationOptionsValidator>();
// SEC-05/SEC-11: operator-supplied admin API key, fail-fast, rejects "dev-admin-key".
// This establishes the fail-fast validation contract only — Admin:ApiKey currently has
// no request-time consumer in this codebase (no auth middleware checks it yet).
builder.Services.AddOptions<AdminApiKeyOptions>()
    .BindConfiguration(AdminApiKeyOptions.Section)
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<AdminApiKeyOptions>, AdminApiKeyOptionsValidator>();
builder.Services.AddSingleton<ITokenPanService, TokenPanService>();
builder.Services.AddScoped<AuditService>();
builder.Services.AddSwaggerGen();
// G1-T5: IsoSwitch validates CardVault-issued JWTs with the ES256 public key only. Options
// are validated on start (missing/invalid key, a private key handed to this service, or the
// retired HS256 Jwt:SigningKey all stop the host) and the bearer handler reads them from DI.
builder.Services.AddOptions<JwtOptions>()
    .BindConfiguration(JwtOptions.Section)
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<JwtOptions>, JwtOptionsValidator>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>>((o, jwtOptions) =>
    {
        var jwt = jwtOptions.Value;
        var publicKey = JwtKeyConfigurationRules.LoadPublicKey(jwt.PublicKeyPem, jwt.PublicKeyPath);
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new ECDsaSecurityKey(publicKey) { KeyId = EcdsaKeyMaterial.ComputeKeyId(publicKey) },
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidateLifetime = true
        };
        // SEC-03: accept the access token from the cv_at cookie when no Authorization
        // header is present, so browser clients never need to read the token via JS.
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                if (string.IsNullOrEmpty(context.Request.Headers.Authorization) &&
                    context.Request.Cookies.TryGetValue("cv_at", out var cookieToken) &&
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
    static bool RoleOrPerm(ClaimsPrincipal user, string permission, params string[] roles)
        => roles.Any(user.IsInRole) || user.HasClaim("perm", permission);

    options.AddPolicy(IsoSwitchAuthorizationPolicies.ViewSwitchMonitor, p => p.RequireAssertion(ctx =>
        RoleOrPerm(ctx.User, IsoSwitchAuthorizationPolicies.SwitchMonitorPermission, "Admin", "Auditor")));
    options.AddPolicy(IsoSwitchAuthorizationPolicies.OperateSwitch, p => p.RequireAssertion(ctx =>
        RoleOrPerm(ctx.User, IsoSwitchAuthorizationPolicies.SwitchOperatePermission, "Admin", "Operator")));
    options.AddPolicy(IsoSwitchAuthorizationPolicies.ManageSwitchRoutes, p => p.RequireAssertion(ctx =>
        RoleOrPerm(ctx.User, IsoSwitchAuthorizationPolicies.RoutingManagePermission, "Admin")));
    options.AddPolicy(IsoSwitchAuthorizationPolicies.ViewAudit, p => p.RequireAssertion(ctx =>
        RoleOrPerm(ctx.User, IsoSwitchAuthorizationPolicies.AuditViewPermission, "Admin", "Auditor")));
});
builder.Services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<IsoSwitch.Application.ApplicationMarker>());
// Postgres (switch db)
// PendingModelChangesWarning is no longer silenced here: the snapshot is generated with the
// baseline and IsoSwitch.IntegrationTests/CleanDatabaseMigrateTest asserts it matches the model.
// G1-T7: no connection string (and no default credential) is committed. Fail closed at
// startup, in every environment, when none is configured, rather than starting and failing
// on the first database call. Development supplies it through the
// ConnectionStrings__Postgres environment variable (docs/runbooks/database-credentials.md).
var postgresConnectionString = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(postgresConnectionString))
    throw new InvalidOperationException(
        "Missing required configuration value: ConnectionStrings:Postgres. " +
        "Set it via the ConnectionStrings__Postgres environment variable or a secrets-manager provider " +
        "before starting IsoSwitch.Api (see docs/runbooks/database-credentials.md).");
builder.Services.AddDbContext<IsoSwitchDbContext>(opt =>
    opt.UseNpgsql(postgresConnectionString, b => b.MigrationsAssembly("IsoSwitch.Infrastructure.Persistence")));
builder.Services.AddSingleton<ISwitchEventPublisher, SwitchEventPublisher>();
builder.Services.AddScoped<IIsoAuditService, IsoAuditService>();
builder.Services.AddScoped<IsoSwitch.Application.Ports.ILinkedReversalAudit, IsoAuditService>();
builder.Services.AddScoped<BinaryIsoAuditService>();
builder.Services.AddScoped<CatalogAuditPersistence>();
builder.Services.AddScoped<CommercialIsoEndpointGuard>();
builder.Services.AddSingleton<Field90Service>();
builder.Services.AddHostedService<ReversalWorker>();
// Authorization of the cards CardVault issues. The worker always runs: a rollback must not leave open voids.
builder.Services.AddOptions<IssuerAuthorizationOptions>()
    .BindConfiguration(IssuerAuthorizationOptions.Section)
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<IssuerAuthorizationOptions>, IssuerAuthorizationOptionsValidator>();
builder.Services.AddHttpClient(CardVaultIssuerClient.HttpClientName, client =>
    {
        client.Timeout = Timeout.InfiniteTimeSpan; // The client sets one deadline for the whole operation.
        client.MaxResponseContentBufferSize = 64 * 1024;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers(); // Requests carry the service token and the card token.
builder.Services.AddSingleton<IIssuerAuthorizationClient, CardVaultIssuerClient>();
builder.Services.AddScoped<IssuerOperationStore>();
builder.Services.AddScoped<IssuerOperationProcessor>();
builder.Services.AddScoped<IssuerTransactionService>();
builder.Services.AddHostedService<IssuerOperationWorker>();
// IsoSimulatorOptions is registered unconditionally (pure config data, no side
// effects) so the `/simulator/options` minimal API endpoint can resolve it from
// DI in every environment; only the simulator's hosted services are dev-gated.
var simOpt = builder.Configuration.GetSection("IsoSimulator").Get<IsoSimulatorOptions>() ?? new IsoSimulatorOptions();
builder.Services.AddSingleton(simOpt);
// ISO simulator server (dev)
if (commercialOptions.CanExposeDemoSurfaces && builder.Environment.IsDevelopment() && builder.Configuration.GetValue("IsoSimulator:Enabled", true))
{
    builder.Services.AddHostedService<IsoSwitch.Infrastructure.SwitchIso8583.Net.IsoSimulatorServer>();
    // v27 - Demo Kafka consumer for PCI audit (trace correlation)
    if ((builder.Configuration["Kafka:Consumers:PciAuditEnabled"] ?? "true").Equals("true", StringComparison.OrdinalIgnoreCase))
        builder.Services.AddHostedService<PciAuditConsumer>();
    // v29 - Retry republisher (consumes <topic>.retry and republishes to original after backoff)
    if ((builder.Configuration["Kafka:RetryRepublisher:Enabled"] ?? "true").Equals("true", StringComparison.OrdinalIgnoreCase))
    {
        builder.Services.AddHostedService(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var logger = sp.GetRequiredService<ILogger<KafkaRetryRepublisherWorker>>();
            return new KafkaRetryRepublisherWorker(bootstrapServers: cfg["Kafka:BootstrapServers"] ?? "localhost:9092", groupId: cfg["Kafka:RetryRepublisher:GroupId"] ?? "isoswitch-retry-republisher", clientId: cfg["Kafka:ClientId"] ?? "IsoSwitch.Api", retryTopic: cfg["Kafka:Topics:PciAudit"] ?? "sw.audit.pci" + (cfg["Kafka:Retry:Suffix"] ?? ".retry"), logger: logger, signingSecret: cfg["Kafka:SigningSecret"], baseDelayMs: int.TryParse(cfg["Kafka:RetryRepublisher:BaseDelayMs"], out var bd) ? bd : 500, maxDelayMs: int.TryParse(cfg["Kafka:RetryRepublisher:MaxDelayMs"], out var md) ? md : 30000);
        });
    }
}

// ISO TCP client + connectors
// SEC-04/SEC-10: TcpIsoClientOptions.UseTls defaults to true; fail startup fast in
// non-Development environments when TLS is disabled for a non-loopback acquirer host.
builder.Services.AddOptions<TcpIsoClientOptions>()
    .BindConfiguration("IsoClient")
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<TcpIsoClientOptions>, TcpIsoClientOptionsValidator>();
// ADR-3: inject ILogger<TcpIsoClient> — no raw ISO frame bytes reach any log sink (SEC-5)
// ADR-7: AllowInvalidCert is permitted only in Development; production always validates certs
builder.Services.AddSingleton(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<TcpIsoClient>>();

    var opt = new TcpIsoClientOptions();
    cfg.GetSection("IsoClient").Bind(opt);

    // ADR-7: gate AllowInvalidCert — only honour the config value in Development
    opt.AllowInvalidCert = builder.Environment.IsDevelopment() && opt.AllowInvalidCert;

    return new TcpIsoClient(opt, logger);
});
builder.Services.AddScoped<RoutingEngine>();
builder.Services.AddScoped<IRoutingEngineV2, RoutingEngineV2>();
if (commercialOptions.CanExposeDemoSurfaces)
{
    builder.Services.AddSingleton<IAcquirerConnector>(sp => new SimulatorConnector(sp.GetRequiredService<TcpIsoClient>(), sp.GetRequiredService<IsoSwitch.Infrastructure.SwitchIso8583.Iso.PackagerRegistry>()));
}
builder.Services.AddSingleton<IAcquirerConnector>(sp => new TcpGatewayConnector(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IsoSwitch.Infrastructure.SwitchIso8583.Iso.PackagerRegistry>(), sp.GetRequiredService<ILogger<TcpIsoClient>>()));
// Registry by ConnectorId
builder.Services.AddSingleton<ConnectorRegistry>();
builder.Services.AddSingleton<IsoSwitch.Infrastructure.SwitchIso8583.Iso.PackagerRegistry>();
var hsmProvider = builder.Configuration.GetValue<string>("Hsm:Provider") ?? "Soft";
if (hsmProvider.Equals("Hardware", StringComparison.OrdinalIgnoreCase))
{
    var hsmHost = builder.Configuration.GetValue<string>("Hsm:Host") ?? "localhost";
    var hsmPort = builder.Configuration.GetValue<int>("Hsm:Port");
    builder.Services.AddSingleton<IsoSwitch.Infrastructure.SwitchIso8583.Iso.IHsmService>(sp => 
        new IsoSwitch.Infrastructure.SwitchIso8583.Iso.HardwareHsmProvider(hsmHost, hsmPort, sp.GetService<ILogger<IsoSwitch.Infrastructure.SwitchIso8583.Iso.HardwareHsmProvider>>()));
}
else
{
    builder.Services.AddSingleton<IsoSwitch.Infrastructure.SwitchIso8583.Iso.IHsmService, IsoSwitch.Infrastructure.SwitchIso8583.Iso.SoftHsmProvider>();
}
// Kafka consumer to sync config/events from CardVault
var kafka = builder.Configuration.GetSection("Kafka");
builder.Services.AddHostedService(sp =>
{
    var logger = sp.GetRequiredService<ILogger<ConfigSyncConsumer>>();
    return new ConfigSyncConsumer(bootstrapServers: kafka["BootstrapServers"] ?? "localhost:9092", groupId: kafka["GroupId"] ?? "isoswitch-config", clientId: kafka["ClientId"] ?? "isoswitch", sp: sp, logger: logger);
});
var app = builder.Build();
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<IsoSwitchDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    // Existing PostgreSQL databases need the migration chain even in Development.
    var isInMemory = db.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) ?? false;
    var retryCount = 0;
    while (retryCount < 5)
    {
        try
        {
            logger.LogInformation("Attempting to apply migrations for IsoSwitch (Attempt {RetryCount}/5)...", retryCount + 1);
            if (isInMemory || (app.Environment.IsDevelopment() && !db.Database.IsNpgsql()))
            {
                await db.Database.EnsureCreatedAsync();
            }
            else
            {
                // The chain begins with InitialBaseline. A database provisioned earlier
                // with EnsureCreated() has the schema but no __EFMigrationsHistory; adopt the baseline
                // instead of re-creating every table (42P07). No-op on empty or already-migrated DBs.
                // See docs/runbooks/isoswitch-migration-baseline.md.
                if (await MigrationBaselineAdoption.TryAdoptBaselineAsync(db, logger))
                {
                    logger.LogWarning(
                        "IsoSwitch database had the application schema but no migration history; " +
                        "recorded {MigrationId} as applied without running it (baseline adoption).",
                        MigrationBaselineAdoption.BaselineMigrationId);
                }
                await db.Database.MigrateAsync();
            }
            logger.LogInformation("IsoSwitch migrations applied successfully.");
            break;
        }
        catch (Exception ex)
        {
            retryCount++;
            if (retryCount >= 5)
            {
                logger.LogCritical(ex, "Could not connect to IsoSwitch database after 5 attempts. Shutting down.");
                throw;
            }
            logger.LogWarning("IsoSwitch Database not ready yet, retrying in 5 seconds... ({Message})", ex.Message);
            await Task.Delay(5000);
        }
    }

    var audit = scope.ServiceProvider.GetRequiredService<CatalogAuditPersistence>();
    await BinRoutingStore.InitializeFromDbAsync(audit, CancellationToken.None);
    await IsoSwitch.Api.Tcp.PanMapStore.InitializeFromDbAsync(audit, CancellationToken.None);

    var startupAuditRecords = IsoSwitch.Api.Background.CommercialStartupAudit.Build(commercialOptions);
    if (startupAuditRecords.Count > 0)
    {
        var startupAudit = scope.ServiceProvider.GetRequiredService<AuditService>();
        foreach (var record in startupAuditRecords)
        {
            await startupAudit.WriteAsync(
                record.EventType,
                record.Payload,
                record.CorrelationId,
                null,
                CancellationToken.None);
        }
    }
}

app.UseSerilogRequestLogging();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
if (commercialOptions.CanExposeSwagger)
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (commercialOptions.CanExposeAnonymousDiagnostics)
{
    app.MapPrometheusScrapingEndpoint("/metrics");
}

app.MapGet("/health", () => Results.Ok(new { service = "IsoSwitch", status = "ok" }));

// Map Extracted Endpoints
app.MapTransactionEndpoints();
app.MapTransactionQueriesEndpoints();
app.MapCatalogEndpoints();
if (commercialOptions.CanExposeDemoSurfaces)
{
    app.MapSimulatorEndpoints();
}
app.MapAuditEndpoints();
// Mapped in every mode on purpose: a client cannot ask what mode it is talking to if
// the answer is itself gated on that mode.
app.MapCommercialDisclosureEndpoints();

app.Run();

public sealed record SimPurchaseRequest(Guid AccountId, decimal Amount, string Network, string? Mti, string? Stan, string? Rrn, DateTimeOffset? PostedOn, string? ReasonCode);
// v42 - Preauth / Clearing simulation endpoints
public sealed record SimAuthRequest(Guid AccountId, decimal Amount, string Network, string? Mti, string? Stan, string? Rrn, string? OriginalDataElements90, string? MerchantId, string? MerchantCategory, DateTimeOffset? PostedOn);
public sealed record PanMapRequest(string Pan, Guid AccountId);
public sealed record TcpSendRequest(string FrameHex, string? Host, int? Port);
public sealed record PanMapTokenRequest(string TokenPan, string AccountId);
public sealed record TokenizePanRequest(string Pan);
public sealed record PanMapV51Request(string Pan, string AccountId);
public sealed record AuthorizeRequest(string TraceId, int Bin, decimal Amount, string Currency, string MerchantId, string TerminalId, string Stan, string? PinBlock, string? EmvTlv, // v16: optional ISO fields (demo). Avoid real PAN in production; prefer tokenization.
string? Pan, string? ExpiryYyMm, string? PosEntryMode, string? PosConditionCode, string? Track2, string? AdditionalAmounts54, string? Private60, string? Private61, string? Private62,
// Own cards: the vault token, merchant category and country on authorize; the original authorization on capture.
string? CardToken = null, string? Mcc = null, string? CountryCode = null, string? OriginalTraceId = null);
public sealed record ReversalRequest(string OriginalTraceId, string MerchantId, string TerminalId, string Currency, string? PinBlock, string? EmvTlv);
public sealed record SwitchAuthApprovedV1(Guid AccountId, decimal Amount, string Network, string Mti, string Stan, string Rrn, string? OriginalDataElements90, DateTimeOffset PostedOn);
public sealed record SwitchAuthReversedV1(Guid AccountId, decimal Amount, string Network, string Mti, string Stan, string Rrn, string? OriginalDataElements90, DateTimeOffset PostedOn);
public sealed record SwitchClearingPostedV1(Guid AccountId, decimal Amount, string Network, string Mti, string Stan, string Rrn, string? OriginalDataElements90, DateTimeOffset PostedOn);
public sealed record SwitchRefundPostedV1(Guid AccountId, decimal Amount, string Network, string Mti, string Stan, string Rrn, DateTimeOffset PostedOn);

// Required for WebApplicationFactory<Program> in integration tests
public partial class Program { }
public sealed record SwitchChargebackPostedV1(Guid AccountId, decimal Amount, string Network, string Mti, string Stan, string Rrn, string? ReasonCode, DateTimeOffset PostedOn);
