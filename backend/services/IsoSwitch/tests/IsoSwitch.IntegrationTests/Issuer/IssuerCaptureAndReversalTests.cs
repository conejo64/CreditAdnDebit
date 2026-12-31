using System.Text.Json;
using FluentAssertions;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using IsoSwitch.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using static IsoSwitch.IntegrationTests.Issuer.IssuerScenario;

namespace IsoSwitch.IntegrationTests.Issuer;

[Collection(IntegrationTestCollection.Name)]
[Trait(Category.TraitName, Category.Integration)]
public sealed class IssuerCaptureAndReversalTests(PostgresFixture fixture)
{
    private const string Capture = "/api/iso/capture";
    private const string Reversal = "/api/iso/reversal";

    private static string NewKey() => Guid.NewGuid().ToString();

    private static Dictionary<string, object?> CaptureRequest(string traceId, decimal amount = 25.50m, params (string, object?)[] changes) =>
        Request(traceId, amount, [("cardToken", null), ("mcc", null), ("countryCode", null), ("stan", "000777"), ("originalTraceId", "auth"), .. changes]);

    private static Dictionary<string, object?> ReversalRequest(string originalTraceId = "auth", params (string Name, object? Value)[] changes)
    {
        var body = new Dictionary<string, object?>
        {
            ["originalTraceId"] = originalTraceId, ["merchantId"] = "M001", ["terminalId"] = "T001", ["currency"] = "840"
        };
        foreach (var (name, value) in changes) body[name] = value;
        return body;
    }

    /// <summary>A scenario whose authorization "auth" was approved; returns its id.</summary>
    private async Task<(IssuerScenario Scenario, Guid AuthorizationId)> AuthorizedAsync()
    {
        var scenario = await CreateAsync(fixture);
        var id = Guid.NewGuid();
        (await scenario.Host().PostAsync("/api/iso/authorize", Request("auth"), id.ToString())).ShouldBe("CONFIRMED", "APPROVED", "00");
        scenario.Vault.Calls.Clear();
        return (scenario, id);
    }

    private static void ShouldBeReversal((int Http, JsonElement Body) answer, string status, string code)
    {
        answer.Http.Should().Be(200);
        answer.Body.GetProperty("originalTraceId").GetString().Should().Be("auth");
        answer.Body.GetProperty("status").GetString().Should().Be(status);
        answer.Body.GetProperty("decision").GetString().Should().Be(status);
        answer.Body.GetProperty("reversalResponseCode").GetString().Should().Be(code);
    }

    private static Func<VaultCall, Func<IResult>, Task<IResult>> LoseFirstAnswer()
    {
        var calls = 0;
        return (_, apply) =>
        {
            var answer = apply();
            return Task.FromResult(Interlocked.Increment(ref calls) == 1 ? Results.StatusCode(503) : answer);
        };
    }

    // ---- Capture ----

    [Fact(DisplayName = "Partial captures are sent against the original authorization and each one is posted once")]
    public async Task Captured()
    {
        var (scenario, authorization) = await AuthorizedAsync();
        await using var _ = scenario;
        var host = scenario.Host();
        var key = NewKey();

        (await host.PostAsync(Capture, CaptureRequest("cap-1", 10.05m), key.ToUpperInvariant())).ShouldBe("CAPTURED", "APPROVED", "00");
        (await host.PostAsync(Capture, CaptureRequest("cap-1", 10.05m), key)).ShouldBe("CAPTURED", "APPROVED", "00");
        (await host.PostAsync(Capture, CaptureRequest("cap-2", 5m), NewKey())).ShouldBe("CAPTURED", "APPROVED", "00");

        scenario.Vault.Calls.Should().HaveCount(2).And.OnlyContain(c => c.Kind == "capture" && c.AuthorizationId == authorization);
        var body = scenario.Vault.Calls.First().Body!.Value;
        body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("amount", "stan");
        body.GetProperty("amount").GetDecimal().Should().Be(10.05m);
        body.GetProperty("stan").GetString().Should().Be("000777");
        scenario.Vault.Ledger[Guid.Parse(key)].Should().Be(10.05m);

        (await scenario.TransactionAsync("cap-1")).Should().BeEquivalentTo(new
        {
            TxType = "CAPTURE", Status = "CAPTURED", Decision = "APPROVED", ResponseCode = "00", ConnectorId = "CARDVAULT",
            CorrelationId = "cap-1", OriginalTraceId = "auth", RequestMti = "0200", Amount12 = "1005", Currency = "840",
            ProcessingCode = "000000", Stan = "000777", InDoubt = false, IdempotencyKey = key
        });
        (await scenario.TransactionAsync("auth")).Status.Should().Be("CONFIRMED");
        host.Connector.Received.Should().BeEmpty();
        host.Publisher.Events.Should().HaveCount(2).And.OnlyContain(e => e.Contains("sw.tx.updated"));
    }

    [Theory(DisplayName = "With the rule removed, the BIN unlisted or the feature off, the original still decides the route")]
    [InlineData("IssuerAuthorization:OwnBins:0", "499999")]
    [InlineData("IssuerAuthorization:Enabled", "false")]
    public async Task Original_decides(string setting, string value)
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        await using (var db = scenario.Db()) await db.RoutingRulesV2.ExecuteDeleteAsync();
        var host = scenario.Host(new() { [setting] = value });

        (await host.PostAsync(Capture, CaptureRequest("cap"), NewKey())).ShouldBe("CAPTURED", "APPROVED", "00");
        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), NewKey()), "REVERSED", "00");

        host.Connector.Received.Should().BeEmpty();
        scenario.Vault.Calls.Should().HaveCount(2);
    }

    [Fact(DisplayName = "A declined capture keeps CardVault's code")]
    public async Task Capture_declined()
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        scenario.Vault.OnCall = (_, _) => Task.FromResult(FakeCardVault.Decision("DECLINED", "13"));
        var key = NewKey();

        (await scenario.Host().PostAsync(Capture, CaptureRequest("cap", 99m), key)).ShouldBe("DECLINED", "DECLINED", "13");

        (await scenario.OperationAsync(Guid.Parse(key))).State.Should().Be(IssuerOperationStates.Settled);
    }

    [Fact(DisplayName = "Lost capture answer: PENDING, then CAPTURED with one ledger entry")]
    public async Task Capture_lost_answer()
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        scenario.Vault.OnCall = LoseFirstAnswer();
        var host = scenario.Host();
        var key = NewKey();

        (await host.PostAsync(Capture, CaptureRequest("cap"), key)).ShouldBe("PENDING", "UNKNOWN", "XX");
        (await host.PostAsync(Capture, CaptureRequest("cap"), key)).ShouldBe("PENDING", "UNKNOWN", "XX");
        scenario.Vault.Count("capture").Should().Be(1, "a repetition starts nothing");
        scenario.Host(new() { ["IssuerAuthorization:Enabled"] = "false" }, Worker);

        await EventuallyAsync(async () => (await scenario.TransactionAsync("cap")).Status.Should().Be("CAPTURED"));
        (await host.PostAsync(Capture, CaptureRequest("cap"), key)).ShouldBe("CAPTURED", "APPROVED", "00");
        scenario.Vault.Calls.Should().HaveCount(2).And.OnlyContain(c => c.OperationId == Guid.Parse(key));
        scenario.Vault.Calls.Last().Body!.Value.ToString().Should().Be(scenario.Vault.Calls.First().Body!.Value.ToString());
        scenario.Vault.Ledger.Should().ContainSingle().Which.Value.Should().Be(25.50m);
    }

    [Theory(DisplayName = "Capture and reversal: anything but a decision, a 400 or a 409 stays PENDING and is retried")]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task Uncertain(int status)
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        scenario.Vault.OnCall = (_, _) => Task.FromResult(Results.StatusCode(status));
        var host = scenario.Host();
        Guid[] keys = [Guid.NewGuid(), Guid.NewGuid()];

        (await host.PostAsync(Capture, CaptureRequest("cap"), keys[0].ToString())).ShouldBe("PENDING", "UNKNOWN", "XX");
        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), keys[1].ToString()), "PENDING", "");

        foreach (var key in keys)
        {
            var operation = await scenario.OperationAsync(key);
            operation.State.Should().Be(IssuerOperationStates.Sending);
            operation.Attempts.Should().Be(1);
            operation.NextAttemptOn.Should().NotBeNull();
            operation.LastErrorCode.Should().Be($"HTTP_{status}");
        }
    }

    [Theory(DisplayName = "A bad credential does not end a capture: the token endpoint's 400 is not the operation's")]
    [InlineData(400)]
    [InlineData(409)]
    public async Task Token_rejected(int status)
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        scenario.Vault.OnToken = () => Task.FromResult<IResult?>(Results.StatusCode(status));

        (await scenario.Host().PostAsync(Capture, CaptureRequest("cap"), NewKey())).ShouldBe("PENDING", "UNKNOWN", "XX");
    }

    [Theory(DisplayName = "CardVault rejects the operation: IN_DOUBT, an alert, and no more retries")]
    [InlineData(400, false)]
    [InlineData(409, false)]
    [InlineData(409, true)]
    public async Task Rejected(int status, bool onRetry)
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        using var alerts = new AlertCounter();
        var answer = onRetry ? 503 : status;
        scenario.Vault.OnCall = (_, _) => Task.FromResult(Results.StatusCode(answer));
        var host = scenario.Host();
        Guid[] keys = [Guid.NewGuid(), Guid.NewGuid()];
        await host.PostAsync(Capture, CaptureRequest("cap"), keys[0].ToString());
        await host.PostAsync(Reversal, ReversalRequest(), keys[1].ToString());
        answer = status;

        var worker = scenario.Host(null, Worker);
        foreach (var key in keys)
            await EventuallyAsync(async () => (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Failed));
        var calls = scenario.Vault.Calls.Count;
        await Task.Delay(2500); // Longer than the first backoff.

        scenario.Vault.Calls.Should().HaveCount(calls);
        (await host.PostAsync(Capture, CaptureRequest("cap"), keys[0].ToString())).ShouldBe("IN_DOUBT", "UNKNOWN", "XX");
        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), keys[1].ToString()), "IN_DOUBT", "");
        (await scenario.TransactionAsync("cap")).InDoubt.Should().BeTrue();
        var original = await scenario.TransactionAsync("auth");
        original.Status.Should().Be("CONFIRMED");
        original.InDoubt.Should().BeTrue();
        alerts.Total.Should().Be(2);
        foreach (var key in keys)
            (onRetry ? worker : host).Logs.Errors.Should().Contain(e => e.Contains(key.ToString()));
    }

    [Fact(DisplayName = "A capture that failed ten times raises the alert and is still retried")]
    public async Task Capture_alert()
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        using var alerts = new AlertCounter();
        scenario.Vault.OnCall = (_, _) => Task.FromResult(Results.StatusCode(503));
        var key = Guid.NewGuid();
        await scenario.Host().PostAsync(Capture, CaptureRequest("cap"), key.ToString());
        await using (var db = scenario.Db())
            await db.IssuerOperations.Where(o => o.OperationId == key).ExecuteUpdateAsync(s => s.SetProperty(o => o.Attempts, 9));
        scenario.Host(null, Worker);

        await EventuallyAsync(async () => (await scenario.OperationAsync(key)).Attempts.Should().Be(10));
        await EventuallyAsync(() => { alerts.Total.Should().Be(1); return Task.CompletedTask; });

        scenario.Vault.OnCall = (_, apply) => Task.FromResult(apply());
        await scenario.MakeDueAsync(key);
        await EventuallyAsync(async () => (await scenario.TransactionAsync("cap")).Status.Should().Be("CAPTURED"));
    }

    [Theory(DisplayName = "Only a CONFIRMED issuer authorization can be captured or reversed; CardVault is not called")]
    [InlineData("CARDVAULT", "CAPTURE", "CAPTURED")]
    [InlineData("CARDVAULT", "AUTH", "DECLINED")]
    [InlineData("CARDVAULT", "AUTH", "PENDING")]
    [InlineData("CARDVAULT", "AUTH", "REVERSED")]
    [InlineData("SIMULATOR", "AUTH", "CONFIRMED")]
    [InlineData(null, null, null)]
    public async Task Not_an_issuer_authorization(string? connector, string? type, string? status)
    {
        await using var scenario = await CreateAsync(fixture);
        await using (var db = scenario.Db())
        {
            if (connector is not null)
                db.Transactions.Add(new()
                {
                    TraceId = "auth", ConnectorId = connector, TxType = type!, Status = status!, Decision = "X",
                    IdempotencyKey = NewKey(), RequestJson = $$"""{"bin":{{OwnBin}}}"""
                });
            await db.SaveChangesAsync();
        }
        var host = scenario.Host();

        (await host.PostAsync(Capture, CaptureRequest("cap"), NewKey())).Http.Should().Be(400);
        if (connector == "CARDVAULT")
            (await host.PostAsync(Reversal, ReversalRequest(), NewKey())).Http.Should().Be(400);

        scenario.Vault.Calls.Should().BeEmpty();
        host.Connector.Received.Should().BeEmpty();
        (await scenario.RowsAsync()).Operations.Should().Be(0);
    }

    [Fact(DisplayName = "Invalid captures and reversals are rejected before anything is stored or sent")]
    public async Task Invalid_requests()
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        var host = scenario.Host();
        (string, object?)[] captures =
        [
            ("bin", OtherBin), ("amount", 0m), ("amount", -5m), ("amount", 1.005m), ("currency", "978"), ("stan", " "), ("stan", "12345"), ("traceId", null),
            ("pan", "4539578763621486"), ("track2", "4539578763621486=2912"), ("pinBlock", "A1B2C3D4E5F60718"), ("emvTlv", "5A08")
        ];
        (string, object?)[] reversals = [("currency", "978"), ("pinBlock", "A1B2C3D4E5F60718"), ("emvTlv", "5A08")];

        foreach (var change in captures)
            (await host.PostAsync(Capture, CaptureRequest("cap", changes: change), NewKey())).Http.Should().Be(400, "{0} is invalid", change);
        foreach (var key in new[] { null, "abc" })
            (await host.PostAsync(Capture, CaptureRequest("cap"), key)).Http.Should().Be(400);
        foreach (var change in reversals)
            (await host.PostAsync(Reversal, ReversalRequest(changes: change), NewKey())).Http.Should().Be(400, "{0} is invalid", change);

        (await scenario.RowsAsync()).Should().Be((1, 1));
        scenario.Vault.Calls.Should().BeEmpty();
        host.Connector.Received.Should().BeEmpty();
    }

    [Fact(DisplayName = "A key identifies one operation across authorize, capture and reversal")]
    public async Task Conflicts()
    {
        var (scenario, authorization) = await AuthorizedAsync();
        await using var disposal = scenario;
        var host = scenario.Host();
        await host.PostAsync("/api/iso/authorize", Request("auth-2"), NewKey());
        var (capture, reversal) = (NewKey(), NewKey());
        await host.PostAsync(Capture, CaptureRequest("cap", 5m), capture);
        await host.PostAsync(Reversal, ReversalRequest("auth-2"), reversal);
        var calls = scenario.Vault.Calls.Count;

        (await host.PostAsync(Capture, CaptureRequest("cap", 6m), capture)).Http.Should().Be(409);
        (await host.PostAsync(Capture, CaptureRequest("cap", 5m, ("originalTraceId", "auth-2")), capture)).Http.Should().Be(409);
        (await host.PostAsync(Capture, CaptureRequest("cap-b"), authorization.ToString())).Http.Should().Be(409);
        (await host.PostAsync(Capture, CaptureRequest("cap-b"), reversal)).Http.Should().Be(409);
        (await host.PostAsync(Capture, CaptureRequest("cap"), NewKey())).Http.Should().Be(409, "the trace is taken");
        (await host.PostAsync(Reversal, ReversalRequest(), authorization.ToString())).Http.Should().Be(409);
        (await host.PostAsync(Reversal, ReversalRequest(), capture)).Http.Should().Be(409);
        (await host.PostAsync(Reversal, ReversalRequest(), reversal)).Http.Should().Be(409);
        (await host.PostAsync("/api/iso/authorize", Request("auth-3"), capture)).Http.Should().Be(409);

        scenario.Vault.Calls.Should().HaveCount(calls);
    }

    [Theory(DisplayName = "The capture outcome was not saved: the stored state is returned and the retry completes it")]
    [InlineData(true, "CAPTURED", "APPROVED", "00")]
    [InlineData(false, "PENDING", "UNKNOWN", "XX")]
    public async Task Capture_save_uncertain(bool committed, string status, string decision, string code)
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        var host = scenario.Host();
        scenario.Vault.OnCall = (_, apply) =>
        {
            if (committed) host.Database.LoseNextAcknowledgement(); else host.Database.FailNextCommit();
            return Task.FromResult(apply());
        };
        var key = Guid.NewGuid();

        (await host.PostAsync(Capture, CaptureRequest("cap"), key.ToString())).ShouldBe(status, decision, code);

        scenario.Vault.OnCall = (_, apply) => Task.FromResult(apply());
        await scenario.MakeDueAsync(key);
        scenario.Host(null, Worker);
        await EventuallyAsync(async () => (await scenario.TransactionAsync("cap")).Status.Should().Be("CAPTURED"));
        scenario.Vault.Ledger.Should().ContainSingle();
    }

    [Fact(DisplayName = "IsoSwitch stops mid-call: 503 while its database is gone, and the capture and reversal complete after a restart")]
    public async Task Restart()
    {
        var (scenario, authorization) = await AuthorizedAsync();
        await using var disposal = scenario;
        Guid[] keys = [Guid.NewGuid(), Guid.NewGuid()];
        var crashed = scenario.Host();
        crashed.Database.DownAfterNextFault = true;
        scenario.Vault.OnCall = (_, apply) => { crashed.Database.FailNextCommit(); return Task.FromResult(apply()); };
        (await crashed.PostAsync(Capture, CaptureRequest("cap"), keys[0].ToString())).Http.Should().Be(503);
        crashed.Database.Down = false;
        (await crashed.PostAsync(Reversal, ReversalRequest(), keys[1].ToString())).Http.Should().Be(503);
        await crashed.DisposeAsync();

        scenario.Vault.OnCall = (_, apply) => Task.FromResult(apply());
        foreach (var key in keys)
        {
            (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Sending);
            await scenario.MakeDueAsync(key);
        }
        scenario.Host(null, Worker);

        await EventuallyAsync(async () => (await scenario.TransactionAsync("cap")).Status.Should().Be("CAPTURED"));
        await EventuallyAsync(async () => (await scenario.TransactionAsync("auth")).Status.Should().Be("REVERSED"));
        scenario.Vault.Ledger.Should().ContainSingle();
        scenario.Vault.Authorizations[authorization].Should().Be("REVERSED");
    }

    [Fact(DisplayName = "Two instances share captures and reversals: every one is retried once")]
    public async Task Two_instances()
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        var host = scenario.Host();
        scenario.Vault.OnCall = (_, _) => Task.FromResult(Results.StatusCode(503));
        var keys = Enumerable.Range(0, 24).Select(_ => Guid.NewGuid()).ToList();
        for (var i = 0; i < keys.Count; i++) await host.PostAsync(Capture, CaptureRequest($"cap-{i}", 1m), keys[i].ToString());
        scenario.Vault.Calls.Clear();
        scenario.Vault.OnCall = async (_, apply) => { await Task.Delay(50); return apply(); };

        scenario.Host(null, Worker);
        scenario.Host(null, Worker);

        await EventuallyAsync(async () =>
        {
            await using var db = scenario.Db();
            (await db.Transactions.CountAsync(t => t.Status == "CAPTURED")).Should().Be(keys.Count);
        }, seconds: 30);
        scenario.Vault.Calls.Select(c => c.OperationId!.Value).Should().BeEquivalentTo(keys);
    }

    // ---- Reversal ----

    [Fact(DisplayName = "An accepted reversal reverses the original; afterwards it cannot be captured or reversed again")]
    public async Task Reversed()
    {
        var (scenario, authorization) = await AuthorizedAsync();
        await using var disposal = scenario;
        var host = scenario.Host();
        var key = NewKey();

        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), key.ToUpperInvariant()), "REVERSED", "00");
        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), key), "REVERSED", "00");
        (await host.PostAsync(Reversal, ReversalRequest(), NewKey())).Http.Should().Be(400);
        (await host.PostAsync(Capture, CaptureRequest("cap"), NewKey())).Http.Should().Be(400);

        var call = scenario.Vault.Calls.Should().ContainSingle().Subject;
        (call.Kind, call.AuthorizationId, call.OperationId).Should().Be(("reversal", authorization, Guid.Parse(key)));
        var original = await scenario.TransactionAsync("auth");
        original.Should().BeEquivalentTo(new
        {
            Status = "REVERSED", Decision = "REVERSED", ResponseCode = "00", InDoubt = false,
            ReversalState = "REVERSAL_CONFIRMED", ReversalStatus = "CONFIRMED", ReversalAttempts = 1
        });
        original.ReversalConfirmedOn.Should().NotBeNull();
        original.CompletedOn.Should().NotBeNull();
        host.Connector.Received.Should().BeEmpty();
        host.Publisher.Events.Should().ContainSingle().Which.Should().Contain("REVERSED");
    }

    [Fact(DisplayName = "A declined reversal leaves the authorization as it was, and another one may be tried")]
    public async Task Reversal_declined()
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        scenario.Vault.OnCall = (_, _) => Task.FromResult(FakeCardVault.Decision("DECLINED", "12"));
        var host = scenario.Host();
        var key = NewKey();

        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), key), "DECLINED", "12");
        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), key), "DECLINED", "12");
        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), NewKey()), "DECLINED", "12");

        scenario.Vault.Calls.Should().HaveCount(2);
        var original = await scenario.TransactionAsync("auth");
        original.Should().BeEquivalentTo(new
        {
            Status = "CONFIRMED", Decision = "APPROVED", ResponseCode = "00", InDoubt = false,
            ReversalState = "REVERSAL_FAILED", ReversalStatus = "FAILED"
        });
    }

    [Fact(DisplayName = "Lost reversal answer: PENDING, one at a time, then REVERSED; ReversalWorker leaves it alone")]
    public async Task Reversal_lost_answer()
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        scenario.Vault.OnCall = LoseFirstAnswer();
        var host = scenario.Host();
        var key = NewKey();

        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), key), "PENDING", "");
        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), key), "PENDING", "");
        (await host.PostAsync(Reversal, ReversalRequest(), NewKey())).Http.Should().Be(409, "another reversal is in progress");
        (await scenario.TransactionAsync("auth")).ReversalState.Should().Be("REVERSAL_PENDING");
        scenario.Vault.Calls.Should().ContainSingle();
        var workers = scenario.Host(null, Worker, "ReversalWorker");

        await EventuallyAsync(async () => (await scenario.TransactionAsync("auth")).Status.Should().Be("REVERSED"));
        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), key), "REVERSED", "00");
        scenario.Vault.Calls.Should().HaveCount(2).And.OnlyContain(c => c.OperationId == Guid.Parse(key));
        workers.Connector.Received.Should().BeEmpty();
    }

    [Theory(DisplayName = "Concurrent repetitions start one operation")]
    [InlineData(Capture)]
    [InlineData(Reversal)]
    public async Task Concurrent_duplicates(string path)
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        var gate = new TaskCompletionSource();
        scenario.Vault.OnCall = async (_, apply) => { await gate.Task; return apply(); };
        SwitchHost[] hosts = [scenario.Host(), scenario.Host()];
        var key = NewKey();
        var body = path == Capture ? CaptureRequest("cap") : ReversalRequest();

        var requests = Enumerable.Range(0, 8).Select(i => hosts[i % 2].PostAsync(path, body, key)).ToList();
        (await await Task.WhenAny(requests)).Body.GetProperty("status").GetString().Should().Be("PENDING");
        gate.SetResult();
        var answers = await Task.WhenAll(requests);

        answers.Should().OnlyContain(a => a.Http == 200);
        scenario.Vault.Calls.Should().ContainSingle();
    }

    [Fact(DisplayName = "Kafka hangs: captures and reversals still answer")]
    public async Task Kafka_hangs()
    {
        var (scenario, _) = await AuthorizedAsync();
        await using var disposal = scenario;
        var host = scenario.Host();
        host.Publisher.Hangs = true;

        (await host.PostAsync(Capture, CaptureRequest("cap", 5m), NewKey()).WaitAsync(TimeSpan.FromSeconds(20))).ShouldBe("CAPTURED", "APPROVED", "00");
        ShouldBeReversal(await host.PostAsync(Reversal, ReversalRequest(), NewKey()).WaitAsync(TimeSpan.FromSeconds(20)), "REVERSED", "00");
    }
}
