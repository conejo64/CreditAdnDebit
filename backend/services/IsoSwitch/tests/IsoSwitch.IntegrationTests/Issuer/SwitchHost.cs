using System.Collections.Concurrent;
using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using BuildingBlocks.Security;
using IsoSwitch.Application.Ports;
using IsoSwitch.Domain;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.Infrastructure.SwitchIso8583.Connectors;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace IsoSwitch.IntegrationTests.Issuer;

/// <summary>
/// The real IsoSwitch API on a real PostgreSQL database, calling a <see cref="FakeCardVault"/>.
/// Only the connector, Kafka and the log sink are replaced. Background workers run only when named.
/// </summary>
public sealed class SwitchHost(
    string connectionString,
    FakeCardVault vault,
    Dictionary<string, string?>? settings = null,
    params string[] workers) : WebApplicationFactory<Program>
{
    private static readonly EcdsaKeyPairPem Keys = EcdsaKeyMaterial.GenerateKeyPair();

    public RecordingConnector Connector { get; } = new();
    public RecordingPublisher Publisher { get; } = new();
    public DatabaseFault Database { get; } = new();
    public LogCapture Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            ["Tokenization:Secret"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            ["Admin:ApiKey"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            ["Jwt:PublicKeyPem"] = Keys.PublicKeyPem,
            ["OpenTelemetry:ConsoleExporter"] = "false",
            ["OpenTelemetry:OtlpEndpoint"] = "",
            ["Iso:ForceSimulator"] = "true",
            ["IssuerAuthorization:Enabled"] = "true",
            ["IssuerAuthorization:BaseUrl"] = vault.BaseUrl,
            ["IssuerAuthorization:ClientId"] = vault.ClientId,
            ["IssuerAuthorization:ClientSecret"] = vault.ClientSecret,
            ["IssuerAuthorization:OwnBins:0"] = IssuerScenario.OwnBin.ToString(),
            ["IssuerAuthorization:RequestTimeoutMs"] = "2000",
            ["IssuerAuthorization:VoidDeadlineMs"] = "10000"
        };
        foreach (var (key, value) in settings ?? []) values[key] = value;
        foreach (var (key, value) in values) builder.UseSetting(key, value);

        builder.ConfigureTestServices(services =>
        {
            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService) &&
                         !workers.Contains(d.ImplementationType?.Name)).ToList())
                services.Remove(hosted);
            services.RemoveAll<IAcquirerConnector>();
            services.AddSingleton<IAcquirerConnector>(Connector);
            services.RemoveAll<ISwitchEventPublisher>();
            services.AddSingleton<ISwitchEventPublisher>(Publisher);
            services.ConfigureDbContext<IsoSwitchDbContext>(o => o.AddInterceptors(Database));
            services.AddSingleton<ILoggerFactory>(_ =>
                new LoggerFactory([Logs], new LoggerFilterOptions { MinLevel = LogLevel.Trace }));
        });
    }

    public async Task<(int Http, JsonElement Body)> PostAsync(string path, object? body, string? key)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        var token = new JwtSecurityToken("CardVault", "CardSwitch", [new Claim("perm", "switch:operate"), new Claim("perm", "routing:manage")],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(
                new ECDsaSecurityKey(EcdsaKeyMaterial.ImportPrivateKey(Keys.PrivateKeyPem)), SecurityAlgorithms.EcdsaSha256));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        if (key is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        try
        {
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return ((int)response.StatusCode, text.StartsWith('{') ? JsonSerializer.Deserialize<JsonElement>(text) : default);
        }
        catch (Exception) when (Server is not null)
        {
            // TestServer rethrows what Kestrel would turn into a 500.
            return (500, default);
        }
    }
}

public sealed class RecordingConnector : IAcquirerConnector
{
    public string ConnectorId => "SIMULATOR";
    public ConcurrentQueue<IsoMessage> Received { get; } = new();

    public Task<IsoMessage> AuthorizeAsync(IsoMessage request, CancellationToken ct) => Answer(request, "0110");
    public Task<IsoMessage> ReversalAsync(IsoMessage request, CancellationToken ct) => Answer(request, "0410");

    private Task<IsoMessage> Answer(IsoMessage request, string mti)
    {
        Received.Enqueue(request);
        var response = new IsoMessage { Mti = mti };
        response.Set(39, "00");
        return Task.FromResult(response);
    }
}

public sealed class RecordingPublisher : ISwitchEventPublisher
{
    public ConcurrentQueue<string> Events { get; } = new();
    /// <summary>Kafka accepts the call and never answers, not even to a cancellation.</summary>
    public bool Hangs { get; set; }

    public Task PublishTxAsync(string key, object payload, CancellationToken ct) => Record(payload);
    public Task PublishIsoAsync(string key, object payload, CancellationToken ct) => Record(payload);
    public Task PublishAuditAsync(string key, object payload, CancellationToken ct) => Record(payload);

    private Task Record(object payload)
    {
        Events.Enqueue(JsonSerializer.Serialize(payload));
        return Hangs ? new TaskCompletionSource().Task : Task.CompletedTask;
    }
}

/// <summary>Breaks the switch's own database at a chosen moment.</summary>
public sealed class DatabaseFault : DbTransactionInterceptor, IDbConnectionInterceptor, IDbCommandInterceptor
{
    private int _loseNextAcknowledgement;
    private int _failNextCommit;

    public volatile bool Down;
    public bool DownAfterNextFault { get; set; }
    /// <summary>Runs once, before the first query whose text contains the given fragment.</summary>
    public (string Fragment, Func<Task> Action)? BeforeQuery { get; set; }
    public void LoseNextAcknowledgement() => _loseNextAcknowledgement = 1;
    public void FailNextCommit() => _failNextCommit = 1;

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default) =>
        Interlocked.Exchange(ref _failNextCommit, 0) == 1 ? throw Broken() : new(result);

    public override Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default) =>
        Interlocked.Exchange(ref _loseNextAcknowledgement, 0) == 1 ? throw Broken() : Task.CompletedTask;

    public ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken ct = default) =>
        Down ? throw Broken() : new(result);

    public async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
    {
        if (BeforeQuery is { } before && command.CommandText.Contains(before.Fragment))
        {
            BeforeQuery = null;
            await before.Action();
        }
        return result;
    }

    private NpgsqlException Broken()
    {
        Down |= DownAfterNextFault;
        return new NpgsqlException("synthetic database failure");
    }
}

public sealed class LogCapture : ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();
    public IEnumerable<string> Errors => Entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Text);
    public ILogger CreateLogger(string categoryName) => new Logger(this);
    public void Dispose() { }

    private sealed class Logger(LogCapture owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
            owner.Entries.Enqueue((level, $"{format(state, error)} {error}"));
    }
}
