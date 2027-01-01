using CardVault.Infrastructure.Messaging.Consumers;
using CardVault.Infrastructure.Persistence;
using CardVault.Tests.Infrastructure;
using Confluent.Kafka;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CardVault.Tests.Messaging;

/// <summary>
/// The topic carries informational events next to the ones that move money, and some events carry
/// card data. Informational ones are not failures, and a failure never writes the event content.
/// </summary>
public sealed class SwitchTxnConsumerEventLoggingTests : IDisposable
{
    private const string Track2 = "4111111111111111=30121010000000000000";
    private const string PinBlock = "A1B2C3D4E5F60718";

    private readonly CardVaultDbContext _db = TestDbContextFactory.Create();
    private readonly ServiceProvider _provider;
    private readonly RecordingLogger _log = new();
    private readonly SwitchTxnConsumer _sut;

    public SwitchTxnConsumerEventLoggingTests()
    {
        _provider = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        _sut = new SwitchTxnConsumer(_log, new ConfigurationBuilder().Build(), _provider);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _db.Dispose();
    }

    [Fact(DisplayName = "A status event from the switch is not an error and moves no money")]
    public async Task Status_event_is_ignored()
    {
        await _sut.ProcessAsync(Message(
            """{"type":"sw.tx.updated","traceId":"t-1","status":"CONFIRMED","decision":"APPROVED"}"""), default);

        _log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
        _db.TxnJournal.Should().BeEmpty();
        _db.LedgerEntries.Should().BeEmpty();
        _db.AuthorizationHolds.Should().BeEmpty();
    }

    [Fact(DisplayName = "A failed event is logged by its metadata, never by its content")]
    public async Task Failed_event_does_not_log_content()
    {
        // HoldService is not registered, so the handler fails after reading the payload.
        await _sut.ProcessAsync(Message($$"""
            {"eventName":"switch.v1.auth.approved","eventId":"7fe8e546a5e0475cba49a27f08de1395","payload":{
              "AccountId":"{{Guid.NewGuid()}}","Amount":10,"Network":"VISA","Mti":"0100","Stan":"000001",
              "Rrn":"000000000001","PostedOn":"2026-12-31T00:00:00Z","track2":"{{Track2}}","PinBlock":"{{PinBlock}}"} }
            """), default);

        AssertOneSafeError("switch.v1.auth.approved", "7fe8e546a5e0475cba49a27f08de1395", "sw.tx.events", "3", "77", "InvalidOperationException");
    }

    [Theory(DisplayName = "An unreadable event is an error that does not repeat its content")]
    [InlineData("not json " + Track2 + " " + PinBlock)]
    [InlineData("""{"track2":"4111111111111111=30121010000000000000","pinBlock":"A1B2C3D4E5F60718"}""")]
    [InlineData("""{"eventName":"switch.v1.auth.approved","payload":{"AccountId":"4111111111111111=30121010000000000000"}}""")]
    [InlineData("""["A1B2C3D4E5F60718"]""")]
    [InlineData("""{"eventName":"4111111111111111=30121010000000000000","eventId":"A1B2C3D4E5F60718"}""")]
    public async Task Unreadable_event_does_not_log_content(string json)
    {
        await _sut.ProcessAsync(Message(json), default);

        AssertOneSafeError("sw.tx.events", "3", "77");
    }

    private void AssertOneSafeError(params string[] expected)
    {
        var error = _log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Subject;
        error.Text.Should().ContainAll(expected);
        foreach (var entry in _log.Entries)
            entry.Text.Should().NotContainAny(Track2, PinBlock, "4111111111111111");
    }

    private static ConsumeResult<string, string> Message(string json) => new()
    {
        Topic = "sw.tx.events",
        Partition = 3,
        Offset = 77,
        Message = new Message<string, string> { Key = "k", Value = json }
    };

    private sealed class RecordingLogger : ILogger<SwitchTxnConsumer>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
            => Entries.Add((level, $"{format(state, ex)} {ex}"));
    }
}
