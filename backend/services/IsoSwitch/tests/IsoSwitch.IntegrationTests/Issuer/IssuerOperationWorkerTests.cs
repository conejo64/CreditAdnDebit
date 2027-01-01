using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using FluentAssertions;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using IsoSwitch.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using static IsoSwitch.IntegrationTests.Issuer.IssuerScenario;

namespace IsoSwitch.IntegrationTests.Issuer;

[Collection(IntegrationTestCollection.Name)]
[Trait(Category.TraitName, Category.Integration)]
public sealed class IssuerOperationWorkerTests(PostgresFixture fixture)
{
    // Every scenario here runs with the feature off: a rollback must not leave open voids.
    private static readonly Dictionary<string, string?> FeatureOff = new() { ["IssuerAuthorization:Enabled"] = "false" };

    [Fact(DisplayName = "IsoSwitch stops mid-call: after a restart the authorization is declined with 91 and voided")]
    public async Task Restart()
    {
        await using var scenario = await CreateAsync(fixture);
        var crashed = scenario.Host();
        crashed.Database.DownAfterNextFault = true;
        scenario.Vault.OnCall = (_, apply) => { crashed.Database.FailNextCommit(); return Task.FromResult(apply()); };
        var key = Guid.NewGuid();
        await crashed.PostAsync("/api/iso/authorize", Request("t-crash"), key.ToString());
        await crashed.DisposeAsync();
        (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Armed);
        scenario.Vault.Authorizations[key].Should().Be("APPROVED");

        scenario.Vault.OnCall = (_, apply) => Task.FromResult(apply());
        await scenario.MakeDueAsync(key);
        var restarted = scenario.Host(FeatureOff, Worker);

        await EventuallyAsync(async () => (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Voided));
        scenario.Vault.Authorizations[key].Should().Be("VOIDED");
        (await restarted.PostAsync("/api/iso/authorize", Request("t-crash"), key.ToString())).ShouldBe("DECLINED", "DECLINED", "91");
        restarted.Publisher.Events.Should().ContainSingle().Which.Should().Contain("sw.tx.updated");
    }

    [Fact(DisplayName = "An authorization still inside its deadline is left alone")]
    public async Task Not_due()
    {
        await using var scenario = await CreateAsync(fixture);
        var waiting = await scenario.LeaveAuthorizationAsync(IssuerOperationStates.Armed, due: false);
        var due = await scenario.LeaveAuthorizationAsync(IssuerOperationStates.Voiding);
        scenario.Host(FeatureOff, Worker);

        await EventuallyAsync(async () => (await scenario.OperationAsync(due)).State.Should().Be(IssuerOperationStates.Voided));

        (await scenario.OperationAsync(waiting)).State.Should().Be(IssuerOperationStates.Armed);
        scenario.Vault.Calls.Should().ContainSingle();
    }

    [Fact(DisplayName = "Two instances share the work: every void is sent once")]
    public async Task Two_instances()
    {
        await using var scenario = await CreateAsync(fixture);
        var ids = new List<Guid>();
        for (var i = 0; i < 60; i++) ids.Add(await scenario.LeaveAuthorizationAsync(IssuerOperationStates.Voiding));
        scenario.Vault.OnCall = async (_, apply) => { await Task.Delay(50); return apply(); };

        SwitchHost[] hosts = [scenario.Host(FeatureOff, Worker), scenario.Host(FeatureOff, Worker)];

        await EventuallyAsync(async () =>
        {
            await using var db = scenario.Db();
            (await db.IssuerOperations.CountAsync(o => o.State == IssuerOperationStates.Voided)).Should().Be(ids.Count,
                "nothing failed: {0}", string.Join('\n', hosts.SelectMany(h => h.Logs.Errors)));
        }, seconds: 30);
        scenario.Vault.Calls.Select(c => c.AuthorizationId).Should().BeEquivalentTo(ids);
    }

    [Theory(DisplayName = "A rejected void raises an alert at once and is still retried")]
    [InlineData(400)]
    [InlineData(409)]
    public async Task Rejected_void(int status)
    {
        await using var scenario = await CreateAsync(fixture);
        using var alerts = new AlertCounter();
        var id = await scenario.LeaveAuthorizationAsync(IssuerOperationStates.Voiding);
        scenario.Vault.OnCall = (_, _) => Task.FromResult(Results.StatusCode(status));
        var host = scenario.Host(FeatureOff, Worker);

        await EventuallyAsync(async () => (await scenario.OperationAsync(id)).Attempts.Should().BeGreaterThanOrEqualTo(2));

        var operation = await scenario.OperationAsync(id);
        operation.State.Should().Be(IssuerOperationStates.Voiding);
        operation.NextAttemptOn.Should().NotBeNull();
        operation.LastErrorCode.Should().Be($"HTTP_{status}");
        host.Logs.Errors.Should().Contain(e => e.Contains(id.ToString()));
        alerts.Total.Should().BeGreaterThanOrEqualTo(1);

        scenario.Vault.OnCall = (_, apply) => Task.FromResult(apply());
        await EventuallyAsync(async () =>
        {
            await scenario.MakeDueAsync(id);
            (await scenario.OperationAsync(id)).State.Should().Be(IssuerOperationStates.Voided);
        });
    }

    [Fact(DisplayName = "The tenth failure raises the alert, retries back off to five minutes and never stop")]
    public async Task Alert_and_backoff()
    {
        await using var scenario = await CreateAsync(fixture);
        using var alerts = new AlertCounter();
        scenario.Vault.OnCall = (_, _) => Task.FromResult(Results.StatusCode(503));
        var quiet = await scenario.LeaveAuthorizationAsync(IssuerOperationStates.Voiding, attempts: 8);
        var host = scenario.Host(FeatureOff, Worker);

        await EventuallyAsync(async () => (await scenario.OperationAsync(quiet)).Attempts.Should().Be(9));
        alerts.Total.Should().Be(0);
        host.Logs.Errors.Should().NotContain(e => e.Contains(quiet.ToString()));

        await scenario.MakeDueAsync(quiet);
        await EventuallyAsync(async () => (await scenario.OperationAsync(quiet)).Attempts.Should().Be(10));
        await EventuallyAsync(() => { alerts.Total.Should().Be(1); return Task.CompletedTask; });
        host.Logs.Errors.Should().ContainSingle(e => e.Contains(quiet.ToString()));
        (await scenario.OperationAsync(quiet)).NextAttemptOn.Should()
            .BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(5), TimeSpan.FromSeconds(10));

        var old = await scenario.LeaveAuthorizationAsync(IssuerOperationStates.Voiding, attempts: 5000);
        await EventuallyAsync(async () => (await scenario.OperationAsync(old)).Attempts.Should().Be(5001));
        (await scenario.OperationAsync(old)).NextAttemptOn.Should()
            .BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(5), TimeSpan.FromSeconds(10));

        scenario.Vault.OnCall = (_, apply) => Task.FromResult(apply());
        await scenario.MakeDueAsync(old);
        await EventuallyAsync(async () => (await scenario.OperationAsync(old)).State.Should().Be(IssuerOperationStates.Voided));
    }

    [Fact(DisplayName = "A void without a confirmation is not taken as done")]
    public async Task Unconfirmed_void()
    {
        await using var scenario = await CreateAsync(fixture);
        var id = await scenario.LeaveAuthorizationAsync(IssuerOperationStates.Voiding);
        scenario.Vault.OnCall = (_, _) => Task.FromResult(Results.Json(new { status = "PENDING" }));
        scenario.Host(FeatureOff, Worker);

        await EventuallyAsync(async () => (await scenario.OperationAsync(id)).Attempts.Should().BeGreaterThanOrEqualTo(1));

        (await scenario.OperationAsync(id)).State.Should().Be(IssuerOperationStates.Voiding);
    }
}

/// <summary>Listens to the alert metric an operator would be paged on.</summary>
internal sealed class AlertCounter : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<long> _values = new();

    public AlertCounter()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument is { Meter.Name: "IsoSwitch.Metrics", Name: "issuer_operation_alerts_total" })
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, value, _, _) => _values.Enqueue(value));
        _listener.Start();
    }

    public long Total => _values.Sum();
    public void Dispose() => _listener.Dispose();
}
