using FluentAssertions;
using IsoSwitch.Application.Features.Transactions.Queries;
using IsoSwitch.Domain;
using IsoSwitch.Infrastructure.Messaging;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace IsoSwitch.IntegrationTests.Persistence;

[Collection(IntegrationTestCollection.Name)]
[Trait(Category.TraitName, Category.Integration)]
public sealed class LinkedReversalAuditTest
{
    private readonly PostgresFixture _fixture;

    public LinkedReversalAuditTest(PostgresFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Linked_reversal_preserves_both_responses_and_replay_is_idempotent(bool upgrade)
    {
        var options = await _fixture.CreateOptionsAsync();
        await using var db = new IsoSwitchDbContext(options);
        var traceId = $"audit-{Guid.NewGuid():N}";
        const string legacyJson = "{\"mti\":\"0110\",\"fields\":{\"39\":\"00\"}}";

        if (upgrade)
        {
            await db.GetService<IMigrator>().MigrateAsync("20261006185159_InitialBaseline");
            var id = Guid.NewGuid();
            var createdOn = DateTimeOffset.UtcNow;
            const string direction = "IN";
            const string mti = "0110";
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO iso_message_logs (\"Id\", \"TraceId\", \"Direction\", \"Mti\", \"FieldsJson\", \"CreatedOn\") VALUES ({id}, {traceId}, {direction}, {mti}, {legacyJson}, {createdOn})");
        }

        await db.Database.MigrateAsync();
        var audit = new IsoAuditService(db);
        var authorization = new IsoMessage { Mti = "0110" };
        authorization.Set(39, "00");
        var reversal = new IsoMessage { Mti = "0410" };
        reversal.Set(39, "00");
        reversal.Set(52, "synthetic-pin-block");

        if (!upgrade)
            await audit.LogAsync(traceId, "IN", authorization, CancellationToken.None);

        var key = Guid.NewGuid();
        await using var other = PostgresFixture.CreateSiblingContext(db);
        await Task.WhenAll(
            audit.LogReversalAsync(traceId, key, reversal, CancellationToken.None),
            new IsoAuditService(other).LogReversalAsync(traceId, key, reversal, CancellationToken.None));

        await using var reader = PostgresFixture.CreateSiblingContext(db);
        var rows = await reader.IsoMessageLogs.AsNoTracking()
            .Where(row => row.TraceId == traceId && row.Direction == "IN")
            .ToListAsync();
        rows.Should().HaveCount(2);
        var view = rows.Select(IsoMessageLogDto.FromEntity).ToList();
        view.Select(x => x.Mti).Should().BeEquivalentTo("0110", "0410");
        view.Should().OnlyContain(x => x.TraceId == traceId && x.Direction == "IN");
        rows.Single(x => x.Mti == "0410").FieldsJson.Should().NotContain("synthetic-pin-block");
        view.Single(x => x.Mti == "0110").FieldsJson.Should().Contain("0110");
        rows.Select(row => row.Mti).Should().BeEquivalentTo("0110", "0410");
        rows.Single(row => row.Mti == "0410").ReversalId.Should().Be(key);
        if (upgrade)
            rows.Single(row => row.Mti == "0110").FieldsJson.Should().Be(legacyJson);
        await audit.LogReversalAsync(traceId, Guid.NewGuid(), reversal, CancellationToken.None);
        reversal.Set(39, "05");
        Func<Task> conflict = () => audit.LogReversalAsync(traceId, key, reversal, CancellationToken.None);
        await conflict.Should().ThrowAsync<IsoSwitch.Application.Ports.ReversalEvidenceConflictException>();
        var final = await reader.IsoMessageLogs.AsNoTracking().Where(x => x.TraceId == traceId).ToListAsync();
        final.Should().HaveCount(3);
        final.Single(x => x.ReversalId == key).FieldsJson.Should().Be(rows.Single(x => x.ReversalId == key).FieldsJson);
    }
}
