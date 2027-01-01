using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.Infrastructure.Persistence.Routing;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using IsoSwitch.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace IsoSwitch.IntegrationTests.Issuer;

/// <summary>One database, one CardVault and any number of switch instances over them.</summary>
public sealed class IssuerScenario : IAsyncDisposable
{
    public const int OwnBin = 453957;
    public const int OtherBin = 540000;
    public const string Worker = "IssuerOperationWorker";
    public const string CardToken = "tok_0123456789abcdef";

    private readonly string _connectionString;
    private readonly List<SwitchHost> _hosts = [];

    private IssuerScenario(string connectionString, FakeCardVault vault)
    {
        _connectionString = connectionString;
        Vault = vault;
    }

    public FakeCardVault Vault { get; }

    public static async Task<IssuerScenario> CreateAsync(PostgresFixture fixture, bool withRule = true)
    {
        // Pooled, as in production: the fixture's unpooled default opens a connection per statement.
        var connection = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = true };
        var scenario = new IssuerScenario(connection.ConnectionString, await FakeCardVault.StartAsync());
        await using var db = scenario.Db();
        await db.Database.MigrateAsync();
        if (withRule)
        {
            db.RoutingRulesV2.Add(new RoutingRuleV2Entity
            {
                Id = Guid.NewGuid(), Priority = 1, BinStart = OwnBin, BinEnd = OwnBin, ConnectorId = "CARDVAULT"
            });
            await db.SaveChangesAsync();
        }
        return scenario;
    }

    public SwitchHost Host(Dictionary<string, string?>? settings = null, params string[] workers)
    {
        var host = new SwitchHost(_connectionString, Vault, settings, workers);
        _hosts.Add(host);
        _ = host.Server; // Start now, so a worker runs even when no request is sent.
        return host;
    }

    public IsoSwitchDbContext Db() =>
        new(new DbContextOptionsBuilder<IsoSwitchDbContext>().UseNpgsql(_connectionString).Options);

    public async Task<IssuerOperation> OperationAsync(Guid id)
    {
        await using var db = Db();
        return await db.IssuerOperations.AsNoTracking().SingleAsync(o => o.OperationId == id);
    }

    public async Task<TransactionEntity> TransactionAsync(string traceId)
    {
        await using var db = Db();
        return await db.Transactions.AsNoTracking().SingleAsync(t => t.TraceId == traceId);
    }

    public async Task<(int Transactions, int Operations)> RowsAsync()
    {
        await using var db = Db();
        return (await db.Transactions.CountAsync(), await db.IssuerOperations.CountAsync());
    }

    /// <summary>Makes the worker consider the operation now instead of waiting for its backoff.</summary>
    public async Task MakeDueAsync(Guid id)
    {
        await using var db = Db();
        await db.IssuerOperations.Where(o => o.OperationId == id && o.NextAttemptOn != null)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.NextAttemptOn, DateTimeOffset.UtcNow.AddSeconds(-1)));
    }

    /// <summary>An issuer operation left behind by an earlier process.</summary>
    public async Task<Guid> LeaveAuthorizationAsync(string state, int attempts = 0, bool due = true)
    {
        var id = Guid.NewGuid();
        await using var db = Db();
        db.Transactions.Add(new TransactionEntity
        {
            TraceId = id.ToString("N"), IdempotencyKey = id.ToString(), ConnectorId = "CARDVAULT", RequestJson = "{}",
            Status = state == IssuerOperationStates.Armed ? "PENDING" : "DECLINED", Decision = "UNKNOWN"
        });
        db.IssuerOperations.Add(new IssuerOperation
        {
            OperationId = id, AuthorizationId = id, TraceId = id.ToString("N"), Type = IssuerOperationTypes.Authorize,
            Fingerprint = "", State = state, Attempts = attempts,
            NextAttemptOn = DateTimeOffset.UtcNow.AddSeconds(due ? -1 : 60)
        });
        await db.SaveChangesAsync();
        return id;
    }

    public static Dictionary<string, object?> Request(string traceId, decimal amount = 25.50m, params (string Name, object? Value)[] changes)
    {
        var body = new Dictionary<string, object?>
        {
            ["traceId"] = traceId, ["bin"] = OwnBin, ["amount"] = amount, ["currency"] = "840",
            ["merchantId"] = "M001", ["terminalId"] = "T001", ["stan"] = "123456",
            ["cardToken"] = CardToken, ["mcc"] = "5411", ["countryCode"] = "EC"
        };
        foreach (var (name, value) in changes) body[name] = value;
        return body;
    }

    public static async Task EventuallyAsync(Func<Task> assertion, int seconds = 15)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await assertion();
                return;
            }
            catch (Exception) when (clock.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                await Task.Delay(100);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts) await host.DisposeAsync();
        await Vault.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
    }
}

internal static class AnswerAssertions
{
    public static void ShouldBe(this (int Http, JsonElement Body) answer, string status, string decision, string code)
    {
        answer.Http.Should().Be(200);
        answer.Body.GetProperty("status").GetString().Should().Be(status);
        answer.Body.GetProperty("decision").GetString().Should().Be(decision);
        answer.Body.GetProperty("responseCode").GetString().Should().Be(code);
        answer.Body.GetProperty("connectorId").GetString().Should().Be("CARDVAULT");
    }
}
