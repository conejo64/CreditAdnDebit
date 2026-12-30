using CardVault.Application.Services;
using CardVault.IntegrationTests.Infrastructure;
using FluentAssertions;

namespace CardVault.IntegrationTests.Audit;

/// <summary>The event type prefix is translated by PostgreSQL and treated as literal text.</summary>
public sealed class AuditQueryIntegrationTests : IntegrationTestBase
{
    private AuditService _sut = null!;

    public AuditQueryIntegrationTests(PostgresFixture fixture) : base(fixture)
    {
    }

    protected override void OnDbReady() => _sut = new AuditService(Db);

    [Fact(DisplayName = "The limit applies after the prefix, so older vault events are still returned")]
    public async Task Prefix_is_applied_before_the_limit()
    {
        await _sut.WriteAsync("vault.detokenize", new { actor = "a" }, null, null, CancellationToken.None);
        await _sut.WriteAsync("analytics.dashboard.viewed", new { }, null, null, CancellationToken.None);
        await _sut.WriteAsync("analytics.dashboard.viewed", new { }, null, null, CancellationToken.None);

        var events = await _sut.LatestAsync(1, "vault.", CancellationToken.None);

        events.Should().ContainSingle().Which.EventType.Should().Be("vault.detokenize");
    }

    [Fact(DisplayName = "LIKE wildcards in the prefix match nothing instead of everything")]
    public async Task Wildcards_are_literal()
    {
        await _sut.WriteAsync("vault.detokenize", new { }, null, null, CancellationToken.None);

        (await _sut.LatestAsync(10, "%", CancellationToken.None)).Should().BeEmpty();
        (await _sut.LatestAsync(10, "vault_", CancellationToken.None)).Should().BeEmpty();
    }

    [Fact(DisplayName = "A caller-supplied trace id longer than the column does not make the audited operation fail")]
    public async Task Oversized_trace_id_is_shortened()
    {
        var traceId = new string('x', 200);

        await _sut.WriteAsync("vault.detokenize", new { }, null, traceId, CancellationToken.None);

        var stored = (await _sut.LatestAsync(1, "vault.", CancellationToken.None)).Should().ContainSingle().Subject;
        stored.TraceId.Should().Be(traceId[..64]);
    }

    [Fact(DisplayName = "Without a prefix every event is returned, newest first")]
    public async Task No_prefix_returns_everything()
    {
        await _sut.WriteAsync("vault.detokenize", new { }, null, null, CancellationToken.None);
        await _sut.WriteAsync("analytics.dashboard.viewed", new { }, null, null, CancellationToken.None);

        var events = await _sut.LatestAsync(10, CancellationToken.None);

        events.Select(x => x.EventType).Should().Equal("analytics.dashboard.viewed", "vault.detokenize");
    }
}
