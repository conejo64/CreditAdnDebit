using FluentAssertions;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using IsoSwitch.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static IsoSwitch.IntegrationTests.Issuer.IssuerScenario;

namespace IsoSwitch.IntegrationTests.Issuer;

/// <summary>Pins what callers of the other routes see today; the issuer route must not change it.</summary>
[Collection(IntegrationTestCollection.Name)]
[Trait(Category.TraitName, Category.Integration)]
public sealed class OtherRoutesTests(PostgresFixture fixture)
{
    private static Dictionary<string, object?> Other(string traceId, params (string, object?)[] changes) =>
        Request(traceId, changes: [("bin", OtherBin), ("cardToken", null), ("mcc", null), ("countryCode", null), .. changes]);

    [Theory(DisplayName = "Authorize and capture on another route: same answer, replay, events and audit")]
    [InlineData("/api/iso/authorize", "CONFIRMED", 1)]
    [InlineData("/api/iso/capture", "CAPTURED", 1)]
    public async Task Authorize_and_capture(string path, string status, int calls)
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        const string key = "any text is a key here";
        // PAN, other currencies and three decimals are still this route's business, and so is an unknown original.
        var body = Other("o-1", ("pan", "5400000000000005"), ("currency", "978"), ("amount", 10.019m), ("originalTraceId", "unknown"));

        var first = await host.PostAsync(path, body, key);
        var replay = await host.PostAsync(path, Other("o-2", ("amount", 99m)), key);

        foreach (var answer in new[] { first, replay })
        {
            answer.Http.Should().Be(200);
            answer.Body.GetProperty("traceId").GetString().Should().Be("o-1");
            answer.Body.GetProperty("status").GetString().Should().Be(status);
            answer.Body.GetProperty("connectorId").GetString().Should().Be("SIMULATOR");
        }
        host.Connector.Received.Should().HaveCount(calls);
        host.Connector.Received.Single().Fields[4].Should().Be("1001");
        host.Publisher.Events.Should().HaveCount(3);
        scenario.Vault.Calls.Should().BeEmpty();
        await using var db = scenario.Db();
        (await db.IsoMessageLogs.CountAsync()).Should().Be(2);
        (await scenario.RowsAsync()).Should().Be((1, 0));
    }

    [Fact(DisplayName = "Reversal and reversal advice on another route still use the connector")]
    public async Task Reversals()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        await host.PostAsync("/api/iso/authorize", Other("o-a"), null);
        await host.PostAsync("/api/iso/authorize", Other("o-b"), null);
        var key = Guid.NewGuid().ToString();
        var reversal = new { originalTraceId = "o-a", merchantId = "M001", terminalId = "T001", currency = "978" };

        var first = await host.PostAsync("/api/iso/reversal", reversal, key);
        var replay = await host.PostAsync("/api/iso/reversal", reversal, key);
        var advice = await host.PostAsync("/api/iso/reversal-advice?traceId=o-c&originalTraceId=o-b", null, null);

        first.Http.Should().Be(200);
        first.Body.GetProperty("status").GetString().Should().Be("REVERSED");
        replay.Body.ToString().Should().Be(first.Body.ToString());
        advice.Http.Should().Be(200);
        advice.Body.GetProperty("status").GetString().Should().Be("CONFIRMED");
        host.Connector.Received.Should().HaveCount(4);
        (await host.PostAsync("/api/iso/reversal", new { originalTraceId = "missing" }, key)).Http.Should().Be(404);
        (await host.PostAsync("/api/iso/reversal", reversal, "not a uuid")).Http.Should().Be(400);
    }

    [Fact(DisplayName = "ReversalWorker still serves other routes and ignores issuer rows")]
    public async Task Reversal_worker()
    {
        await using var scenario = await CreateAsync(fixture);
        await using (var db = scenario.Db())
        {
            foreach (var connector in new[] { "CARDVAULT", "SIMULATOR" })
                db.Transactions.Add(new TransactionEntity
                {
                    TraceId = connector, ConnectorId = connector, RequestJson = "{}", Status = "CONFIRMED", Decision = "APPROVED",
                    InDoubt = true, ReversalStatus = "PENDING", ReversalScheduledOn = DateTimeOffset.UtcNow.AddMinutes(-1),
                    // The issuer row is older, so it would be taken first.
                    CreatedOn = DateTimeOffset.UtcNow.AddMinutes(connector == "CARDVAULT" ? -10 : -5)
                });
            await db.SaveChangesAsync();
        }

        var host = scenario.Host(null, "ReversalWorker");

        await EventuallyAsync(async () => (await scenario.TransactionAsync("SIMULATOR")).Status.Should().Be("REVERSED"));
        var issuer = await scenario.TransactionAsync("CARDVAULT");
        issuer.Status.Should().Be("CONFIRMED");
        issuer.ReversalAttempts.Should().Be(0);
        host.Connector.Received.Should().ContainSingle();
    }
}
