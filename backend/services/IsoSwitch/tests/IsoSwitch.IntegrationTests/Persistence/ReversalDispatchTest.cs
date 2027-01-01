using FluentAssertions;
using IsoSwitch.Application.Config;
using IsoSwitch.Application.Features.Transactions.Commands.ReversalTransaction;
using IsoSwitch.Application.Ports;
using IsoSwitch.Domain;
using IsoSwitch.Infrastructure.Messaging;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using IsoSwitch.Infrastructure.SwitchIso8583.Connectors;
using IsoSwitch.Infrastructure.SwitchIso8583.Iso;
using IsoSwitch.Infrastructure.SwitchIso8583.Routing;
using IsoSwitch.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace IsoSwitch.IntegrationTests.Persistence;

[Collection(IntegrationTestCollection.Name)]
[Trait(Category.TraitName, Category.Integration)]
public sealed class ReversalDispatchTest(PostgresFixture fixture)
{
    [Theory]
    [InlineData("00", "REVERSED")]
    [InlineData("05", "DECLINED")]
    [InlineData("91", "IN_DOUBT")]
    [InlineData(null, "IN_DOUBT")]
    [InlineData("timeout", "IN_DOUBT")]
    [InlineData("missing", "IN_DOUBT")]
    [InlineData("wrong-mti", "IN_DOUBT")]
    public async Task Concurrent_and_later_replays_share_one_attempt(string? code, string outcome)
    {
        await using var db = new IsoSwitchDbContext(await fixture.CreateOptionsAsync());
        await db.Database.MigrateAsync();
        var command = new ReversalTransactionCommand("synthetic", Guid.NewGuid());
        db.Transactions.Add(new TransactionEntity
        {
            TraceId = command.OriginalTraceId, Status = "CONFIRMED", ResponseCode = "00",
            Decision = "APPROVED", RequestJson = "{}", ConnectorId = "SIMULATOR"
        });
        await db.SaveChangesAsync();

        var connector = Substitute.For<IAcquirerConnector>();
        connector.ConnectorId.Returns("SIMULATOR");
        var registry = new ConnectorRegistry(new[] { connector }, new ConfigurationBuilder().Build());
        var publisher = Substitute.For<ISwitchEventPublisher>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        connector.ReversalAsync(Arg.Any<IsoMessage>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            if (code == "timeout") throw new TimeoutException();
            if (code == "missing") return null!;
            var response = new IsoMessage { Mti = code == "wrong-mti" ? "0430" : "0410" };
            if (code != null) response.Set(39, code == "wrong-mti" ? "00" : code);
            return response;
        });

        var options = new DbContextOptionsBuilder<IsoSwitchDbContext>()
            .UseNpgsql(db.Database.GetConnectionString())
            .AddInterceptors(new ClaimBarrier()).Options;
        async Task<ReversalTransactionResult> Send(ReversalTransactionCommand request)
        {
            await using var context = new IsoSwitchDbContext(options);
            var handler = new ReversalTransactionCommandHandler(context, registry, Substitute.For<IHsmService>(),
                publisher, new IsoAuditService(context), IssuerServices.Create(context, Substitute.For<IRoutingEngineV2>()));
            return await handler.Handle(request, CancellationToken.None);
        }

        var first = Send(command);
        var second = Send(command);
        var loser = await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(15));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var pending = await loser;
            (await Send(command)).Should().Be(pending);
            calls.Should().Be(1);
            pending.Status.Should().Be("IN_DOUBT");
        }
        finally { release.TrySetResult(); }

        var result = await (loser == first ? second : first);
        result.Status.Should().Be(outcome);
        (await Send(command)).Should().Be(result);
        calls.Should().Be(1);
        var original = await db.Transactions.AsNoTracking().SingleAsync();
        original.Status.Should().Be(outcome == "REVERSED" ? "REVERSED" : "CONFIRMED");
        original.ResponseCode.Should().Be("00");
        original.Decision.Should().Be(outcome == "REVERSED" ? "REVERSED" : "APPROVED");
        original.ReversalStatus.Should().Be(outcome switch
        {
            "REVERSED" => "CONFIRMED", "DECLINED" => "FAILED", _ => "PENDING"
        });
        (await db.IsoMessageLogs.CountAsync(x => x.ReversalId == command.IdempotencyKey))
            .Should().Be(code is "timeout" or "missing" ? 0 : 1);
        if (outcome != "REVERSED")
            await publisher.DidNotReceive().PublishTxAsync(Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>());
        if (outcome == "DECLINED")
        {
            (await Send(command with { IdempotencyKey = Guid.NewGuid() })).Status.Should().Be("DECLINED");
            (await Send(command)).Should().Be(result);
            calls.Should().Be(2);
        }
    }

    // Force both independent contexts past the read checks before either claim commits.
    private sealed class ClaimBarrier : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _arrivals) == 2)
                _ready.TrySetResult();
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }
}
