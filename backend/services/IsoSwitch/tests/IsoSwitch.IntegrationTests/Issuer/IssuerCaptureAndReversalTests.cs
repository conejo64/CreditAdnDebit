using FluentAssertions;
using IsoSwitch.IntegrationTests.Infrastructure;
using static IsoSwitch.IntegrationTests.Issuer.IssuerScenario;

namespace IsoSwitch.IntegrationTests.Issuer;

[Collection(IntegrationTestCollection.Name)]
[Trait(Category.TraitName, Category.Integration)]
public sealed class IssuerCaptureAndReversalTests(PostgresFixture fixture)
{
    [Fact(DisplayName = "Until CardVault serves them, captures and reversals of own cards are rejected and no connector is called")]
    public async Task Not_available()
    {
        await using var scenario = await CreateAsync(fixture);
        await using (var db = scenario.Db())
        {
            db.Transactions.Add(new() { TraceId = "own", ConnectorId = "CARDVAULT", RequestJson = "{}", Status = "CONFIRMED", Decision = "APPROVED" });
            await db.SaveChangesAsync();
        }
        var host = scenario.Host();

        var capture = await host.PostAsync("/api/iso/capture",
            Request("cap", changes: [("bin", OtherBin), ("cardToken", null), ("originalTraceId", "own")]), Guid.NewGuid().ToString());
        var reversal = await host.PostAsync("/api/iso/reversal", new { originalTraceId = "own" }, Guid.NewGuid().ToString());

        capture.Http.Should().Be(400);
        reversal.Http.Should().Be(400);
        host.Connector.Received.Should().BeEmpty();
        (await scenario.TransactionAsync("own")).Status.Should().Be("CONFIRMED");
    }
}
