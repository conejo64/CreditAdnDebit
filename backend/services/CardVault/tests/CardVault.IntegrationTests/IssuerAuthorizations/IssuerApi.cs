using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using BuildingBlocks.Outbox;
using BuildingBlocks.Security;
using CardVault.Domain;
using CardVault.Infrastructure.Identity.Auth;
using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Billing;
using CardVault.Infrastructure.Persistence.Issuer;
using CardVault.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CardVault.IntegrationTests.IssuerAuthorizations;

/// <summary>
/// The real CardVault host on a fresh PostgreSQL database, one per test class. Identity stays in
/// memory (it is SQL Server in production), background workers are removed and Kafka is a stub.
/// Keys are generated for the run. Every test seeds its own account.
/// </summary>
public sealed class IssuerApi(PostgresFixture postgres) : IAsyncLifetime
{
    public const string Bin = "451234";

    private Factory _factory = null!;
    private string _connectionString = null!;

    public StubEventBus Bus { get; } = new();

    public RecordingLogs Logs { get; } = new();

    public string ClientId { get; } = $"switch-{Guid.NewGuid():N}";

    /// <summary>The two accepted secrets, as during a rotation.</summary>
    public string[] Secrets { get; } = [NewSecret(), NewSecret()];

    public async Task InitializeAsync()
    {
        _connectionString = await postgres.CreateDatabaseAsync();
        _factory = CreateHost(new()
        {
            ["IssuerApi:ClientId"] = ClientId,
            ["IssuerApi:SecretHashes:0"] = Hash(Secrets[0]),
            ["IssuerApi:SecretHashes:1"] = Hash(Secrets[1]),
            ["Auth:RateLimits:InternalToken:PermitLimit"] = "1000"
        }, Logs);
        _ = _factory.Services;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    public static string NewSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    /// <summary>Another host on the same database, for tests of its configuration.</summary>
    public Factory CreateHost(Dictionary<string, string> settings, RecordingLogs? logs = null) =>
        new(_connectionString, Bus, logs ?? new RecordingLogs(), settings);

    /// <summary>A client without cookies, so only the given token identifies it.</summary>
    public HttpClient CreateClient(string? token = null) => _factory.CreateIssuerClient(token);

    public IServiceProvider Services => _factory.Services;

    public CardVaultDbContext OpenDb() =>
        new(new DbContextOptionsBuilder<CardVaultDbContext>().UseNpgsql(_connectionString).Options);

    /// <summary>Runs one call as a request does: with its own scope, context and connection.</summary>
    public async Task<T> CallAsync<TService, T>(Func<TService, Task<T>> call) where TService : notnull
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await call(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public async Task<SeededCard> SeedCardAsync(decimal creditLimit = 100m, Action<CardEntity>? customize = null, CreditPolicyEntity? policy = null)
    {
        await using var db = OpenDb();
        var unique = Guid.NewGuid().ToString("N");
        var product = $"P{unique[..12]}";
        if (policy is not null)
        {
            policy.ProductCode = product;
            db.CreditPolicies.Add(policy);
        }

        var customer = new CustomerEntity
        {
            Id = Guid.NewGuid(), CustomerNumber = $"C{unique[..10]}", FullName = "Issuer Test Customer",
            DocumentId = $"D{unique[..12]}", Email = "issuer@test.com", Phone = "+593999000099", CreatedOn = DateTimeOffset.UtcNow
        };
        var account = new CardAccountEntity
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, AccountNumber = $"A{unique[..12]}", AccountType = AccountType.Credit,
            ProductCode = product, CreditLimit = creditLimit, AvailableLimit = creditLimit
        };
        var card = new CardEntity
        {
            Id = Guid.NewGuid(), AccountId = account.Id, Bin = Bin, PanToken = $"tok_{unique[..24]}", MaskedPan = "451234******0000",
            Last4 = "0000", ExpiryYyMm = "4912", Status = CardStatus.Active
        };
        customize?.Invoke(card);
        db.AddRange(customer, account, card);
        await db.SaveChangesAsync();
        return new SeededCard(account.Id, card.Id, card.PanToken, product);
    }

    /// <summary>Takes the account row lock from outside, as another operation in progress would.</summary>
    public async Task<OpenTransaction> LockAccountAsync(Guid accountId)
    {
        var open = await BeginAsync();
        await open.Db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Accounts\" WHERE \"Id\" = {accountId} FOR UPDATE");
        return open;
    }

    public async Task<OpenTransaction> BeginAsync()
    {
        var db = OpenDb();
        return new OpenTransaction(db, await db.Database.BeginTransactionAsync());
    }

    /// <summary>Waits until <paramref name="count"/> sessions of this database wait for a lock, so a race is set up and not guessed.</summary>
    public async Task WaitForBlockedAsync(int count, params Task[] operations)
    {
        await using var db = OpenDb();
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var blocked = await db.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync();
            if (blocked >= count) return;
            if (operations.Any(x => x.IsCompleted)) break;
            await Task.Delay(50);
        }

        Assert.Fail($"Expected {count} operation(s) waiting for a lock.");
    }

    public sealed record SeededCard(Guid AccountId, Guid CardId, string Token, string ProductCode);

    public sealed class OpenTransaction(CardVaultDbContext db, IDbContextTransaction transaction) : IAsyncDisposable
    {
        public CardVaultDbContext Db => db;

        public Task CommitAsync() => transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await db.DisposeAsync();
        }
    }

    public sealed class StubEventBus : IEventBus
    {
        /// <summary>When set, publications never finish, as with a broker that does not answer.</summary>
        public bool Hangs { get; set; }

        public Task PublishAsync(string topic, string key, string payloadJson, CancellationToken ct)
            => Hangs ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
    }

    public sealed class RecordingLogs(LogLevel minimum = LogLevel.Information) : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) Entries.Enqueue((level, $"{formatter(state, exception)} {exception}"));
        }
    }

    public sealed class Factory(string connectionString, IEventBus bus, RecordingLogs logs, Dictionary<string, string> settings) : WebApplicationFactory<Program>
    {
        public HttpClient CreateIssuerClient(string? token = null)
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
            if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var jwt = EcdsaKeyMaterial.GenerateKeyPair();
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenTelemetry:ConsoleExporter", "false");
            builder.UseSetting("Jwt:PrivateKeyPem", jwt.PrivateKeyPem);
            builder.UseSetting("Vault:ActiveKeyId", "it");
            builder.UseSetting("Vault:Keys:it", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
            builder.UseSetting("ConnectionStrings:SqlServerIdentity", "Server=unused");
            foreach (var (key, value) in settings) builder.UseSetting(key, value);

            builder.ConfigureTestServices(services =>
            {
                foreach (var hosted in services.Where(x => x.ServiceType == typeof(IHostedService)).ToList()) services.Remove(hosted);
                foreach (var identity in services.Where(x => x.ServiceType == typeof(DbContextOptions<IdentityAppDbContext>)).ToList()) services.Remove(identity);

                services.AddSingleton(new DbContextOptionsBuilder<IdentityAppDbContext>()
                    .UseInMemoryDatabase($"identity-{Guid.NewGuid():N}").Options);
                services.AddSingleton(bus);
                // Serilog replaces the factory and ignores other providers.
                services.AddSingleton(LoggerFactory.Create(x => x.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
            });
        }
    }
}
