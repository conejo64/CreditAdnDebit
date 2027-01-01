using System.Diagnostics;
using FluentAssertions;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using IsoSwitch.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using static IsoSwitch.IntegrationTests.Issuer.IssuerScenario;

namespace IsoSwitch.IntegrationTests.Issuer;

[Collection(IntegrationTestCollection.Name)]
[Trait(Category.TraitName, Category.Integration)]
public sealed class IssuerAuthorizeTests(PostgresFixture fixture)
{
    private const string Authorize = "/api/iso/authorize";
    private const string Capture = "/api/iso/capture";

    private static readonly Dictionary<string, string?> FeatureOff = new() { ["IssuerAuthorization:Enabled"] = "false" };

    [Fact(DisplayName = "CardVault approves: APPROVED/00/CONFIRMED, even with the simulator forced")]
    public async Task Approved()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        var key = Guid.NewGuid();

        var answer = await host.PostAsync(Authorize, Request("t-ok"), key.ToString());

        answer.ShouldBe("CONFIRMED", "APPROVED", "00");
        answer.Body.GetProperty("traceId").GetString().Should().Be("t-ok");
        answer.Body.GetProperty("idempotencyKey").GetString().Should().Be(key.ToString());
        host.Connector.Received.Should().BeEmpty();

        var call = scenario.Vault.Calls.Should().ContainSingle().Subject;
        call.Kind.Should().Be("authorize");
        call.AuthorizationId.Should().Be(key);
        call.Body!.Value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString()).Should().BeEquivalentTo(
            new Dictionary<string, string>
            {
                ["cardToken"] = CardToken, ["bin"] = "453957", ["amount"] = "25.50", ["mcc"] = "5411",
                ["countryCode"] = "EC", ["merchantId"] = "M001", ["terminalId"] = "T001", ["stan"] = "123456"
            });

        // The columns the existing transactions screen reads.
        var row = await scenario.TransactionAsync("t-ok");
        row.Should().BeEquivalentTo(new
        {
            TxType = "AUTH", Status = "CONFIRMED", Decision = "APPROVED", ResponseCode = "00", ConnectorId = "CARDVAULT",
            CorrelationId = "t-ok", RequestMti = "0100", Amount12 = "2550", Currency = "840", ProcessingCode = "000000",
            Stan = "123456", MerchantId = "M001", TerminalId = "T001", InDoubt = false, IdempotencyKey = key.ToString()
        });
        var operation = await scenario.OperationAsync(key);
        operation.State.Should().Be(IssuerOperationStates.Settled);
        operation.NextAttemptOn.Should().BeNull();

        host.Publisher.Events.Should().ContainSingle().Which.Should().Contain("sw.tx.updated").And.NotContain("switch.v1");
    }

    [Fact(DisplayName = "CardVault declines: its code is returned and the decline is final")]
    public async Task Declined()
    {
        await using var scenario = await CreateAsync(fixture);
        scenario.Vault.OnCall = (_, _) => Task.FromResult(FakeCardVault.Decision("DECLINED", "51"));
        var host = scenario.Host();
        var key = Guid.NewGuid().ToString();

        (await host.PostAsync(Authorize, Request("t-51"), key)).ShouldBe("DECLINED", "DECLINED", "51");
        scenario.Vault.OnCall = (_, apply) => Task.FromResult(apply());
        (await host.PostAsync(Authorize, Request("t-51"), key)).ShouldBe("DECLINED", "DECLINED", "51");

        scenario.Vault.Count("authorize").Should().Be(1);
        (await scenario.OperationAsync(Guid.Parse(key))).State.Should().Be(IssuerOperationStates.Settled);
    }

    [Fact(DisplayName = "Feature off: declined with 91 without calling anyone, and still 91 once it is on")]
    public async Task Feature_off()
    {
        await using var scenario = await CreateAsync(fixture);
        var off = scenario.Host(FeatureOff);
        var key = Guid.NewGuid().ToString();

        (await off.PostAsync(Authorize, Request("t-off"), key)).ShouldBe("DECLINED", "DECLINED", "91");
        (await scenario.Host().PostAsync(Authorize, Request("t-off"), key)).ShouldBe("DECLINED", "DECLINED", "91");

        off.Connector.Received.Should().BeEmpty();
        scenario.Vault.Calls.Should().BeEmpty();
    }

    [Theory(DisplayName = "Without an issuer route, an own card or a card token is rejected and no connector is called")]
    [InlineData(true, Authorize, OwnBin, null)]
    [InlineData(false, Authorize, OwnBin, null)]
    [InlineData(true, Authorize, OwnBin, CardToken)]
    [InlineData(false, Authorize, OwnBin, CardToken)]
    [InlineData(true, Authorize, OtherBin, CardToken)]
    [InlineData(true, Authorize, 45395712, null)]
    [InlineData(true, Capture, OwnBin, null)]
    [InlineData(false, Capture, OwnBin, null)]
    [InlineData(true, Capture, OtherBin, CardToken)]
    public async Task No_issuer_route(bool enabled, string path, int bin, string? token)
    {
        await using var scenario = await CreateAsync(fixture, withRule: false);
        var host = scenario.Host(enabled ? null : FeatureOff);

        var answer = await host.PostAsync(path, Request("t-x", changes: [("bin", bin), ("cardToken", token)]), Guid.NewGuid().ToString());

        answer.Http.Should().Be(400);
        host.Connector.Received.Should().BeEmpty();
        scenario.Vault.Calls.Should().BeEmpty();
        (await scenario.RowsAsync()).Should().Be((0, 0));
    }

    [Theory(DisplayName = "The number of an own card under another BIN is rejected and no connector is called")]
    [InlineData(Authorize, "pan", "4539570000000005")]
    [InlineData(Authorize, "pan", " 4539-5700 00000005 ")]
    [InlineData(Authorize, "track2", ";4539570000000005=29121010000?")]
    [InlineData(Capture, "pan", "4539570000000005")]
    [InlineData(Capture, "track2", "4539570000000005D29121010000")]
    public async Task Own_number_under_another_bin(string path, string field, string value)
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();

        var answer = await host.PostAsync(path, Request("t-pan", changes: [("bin", OtherBin), ("cardToken", null), (field, value)]), Guid.NewGuid().ToString());

        answer.Http.Should().Be(400);
        host.Connector.Received.Should().BeEmpty();
        (await scenario.RowsAsync()).Should().Be((0, 0));
    }

    [Fact(DisplayName = "The first six digits of an eight-digit own BIN are treated as own")]
    public async Task Short_form_of_a_long_own_bin()
    {
        await using var scenario = await CreateAsync(fixture, withRule: false);
        var host = scenario.Host(new() { ["IssuerAuthorization:OwnBins:0"] = "54000012" });

        var answer = await host.PostAsync(Authorize, Request("t-short", changes: [("bin", OtherBin), ("cardToken", null)]), Guid.NewGuid().ToString());

        answer.Http.Should().Be(400);
        host.Connector.Received.Should().BeEmpty();
    }

    [Fact(DisplayName = "The routing rule of the runbook can be created and then changed")]
    public async Task Routing_rule_can_be_created()
    {
        await using var scenario = await CreateAsync(fixture, withRule: false);
        var host = scenario.Host();
        var rule = new Dictionary<string, object?> { ["binStart"] = OwnBin, ["binEnd"] = OwnBin, ["priority"] = 1, ["connectorId"] = "CARDVAULT", ["enabled"] = true };

        var created = await host.PostAsync("/api/routing/rules/v2", rule, null);
        created.Http.Should().Be(200);
        (await host.PostAsync(Authorize, Request("t-rule"), Guid.NewGuid().ToString())).ShouldBe("CONFIRMED", "APPROVED", "00");

        rule["id"] = created.Body.GetProperty("id").GetString();
        rule["priority"] = 7;
        (await host.PostAsync("/api/routing/rules/v2", rule, null)).Http.Should().Be(200);

        await using var db = scenario.Db();
        (await db.RoutingRulesV2.AsNoTracking().SingleAsync()).Priority.Should().Be(7);
    }

    [Fact(DisplayName = "Commercial mode without a rule: an own card is rejected, not a server error")]
    public async Task Commercial_without_rule()
    {
        await using var scenario = await CreateAsync(fixture, withRule: false);
        var host = scenario.Host(new()
        {
            ["Commercial:Mode"] = "Commercial", ["Commercial:EnableDemoSurfaces"] = "false", ["Commercial:EnableSwagger"] = "false",
            ["Iso:ForceSimulator"] = "false"
        });

        (await host.PostAsync(Authorize, Request("t-com"), Guid.NewGuid().ToString())).Http.Should().Be(400);

        (await scenario.RowsAsync()).Should().Be((0, 0));
    }

    [Fact(DisplayName = "The country is sent in uppercase, so CardVault's country blocks match")]
    public async Task Country_is_normalized()
    {
        await using var scenario = await CreateAsync(fixture);

        await scenario.Host().PostAsync(Authorize, Request("t-kp", changes: ("countryCode", " kp ")), Guid.NewGuid().ToString());

        scenario.Vault.Calls.Should().ContainSingle().Which.Body!.Value.GetProperty("countryCode").GetString().Should().Be("KP");
    }

    [Fact(DisplayName = "A routed BIN missing from OwnBins still needs a card token and an original")]
    public async Task Routed_but_not_listed()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host(new() { ["IssuerAuthorization:OwnBins:0"] = "499999" });

        (await host.PostAsync(Authorize, Request("t-1", changes: ("cardToken", null)), Guid.NewGuid().ToString())).Http.Should().Be(400);
        (await host.PostAsync(Capture, Request("t-2", changes: ("cardToken", null)), Guid.NewGuid().ToString())).Http.Should().Be(400);

        host.Connector.Received.Should().BeEmpty();
        (await scenario.RowsAsync()).Should().Be((0, 0));
    }

    [Fact(DisplayName = "An incomplete request, or one with card secrets, is rejected before anything is stored or sent")]
    public async Task Invalid_requests()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        (string Name, object? Value)[] invalid =
        [
            ("cardToken", null), ("cardToken", " "), ("cardToken", "4539578763621486"), ("mcc", null), ("mcc", "54"),
            ("mcc", "54A1"), ("countryCode", null), ("countryCode", "218"), ("countryCode", "PRK"), ("countryCode", "K1"), ("countryCode", "ÑP"), ("mcc", "54112"), ("amount", 0m), ("amount", -1m),
            ("amount", 10.001m), ("amount", 10000000000m), ("currency", "978"), ("currency", null),
            ("stan", null), ("stan", "1234567"), ("stan", "12345"), ("stan", "12A"), ("traceId", " "), ("merchantId", null), ("terminalId", null),
            ("pan", "4539578763621486"), ("track2", "4539578763621486=2912"), ("pinBlock", "A1B2C3D4E5F60718"), ("emvTlv", "5A08")
        ];

        foreach (var change in invalid)
            (await host.PostAsync(Authorize, Request("t-bad", changes: change), Guid.NewGuid().ToString()))
                .Http.Should().Be(400, "{0}={1} is invalid", change.Name, change.Value);
        foreach (var key in new[] { null, "abc", Guid.Empty.ToString(), Guid.NewGuid().ToString("N") })
            (await host.PostAsync(Authorize, Request("t-bad"), key)).Http.Should().Be(400, "key '{0}' is not a UUID", key);

        (await scenario.RowsAsync()).Should().Be((0, 0));
        scenario.Vault.Calls.Should().BeEmpty();
        host.Connector.Received.Should().BeEmpty();
        host.Publisher.Events.Should().BeEmpty();
    }

    [Fact(DisplayName = "The card token and the service credential never reach the database, events or logs")]
    public async Task Secrets_stay_in_the_request()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        await host.PostAsync(Authorize, Request("t-secret"), Guid.NewGuid().ToString());
        scenario.Vault.OnCall = (_, _) => Task.FromResult(Results.StatusCode(500));
        await host.PostAsync(Authorize, Request("t-secret-2"), Guid.NewGuid().ToString());
        host.Database.FailNextCommit();
        await host.PostAsync(Authorize, Request("t-secret-3"), Guid.NewGuid().ToString());

        await using var db = scenario.Db();
        var stored = await db.Database.SqlQuery<string>($"""
            SELECT t::text AS "Value" FROM "Transactions" t UNION ALL
            SELECT o::text FROM "IssuerOperations" o UNION ALL
            SELECT l::text FROM iso_message_logs l UNION ALL
            SELECT a::text FROM "AuditEvents" a
            """).ToListAsync();

        stored.Should().HaveCountGreaterThanOrEqualTo(4);
        host.Logs.Entries.Should().Contain(e => e.Text.Contains("t-secret") || e.Text.Contains(Authorize), "the capture must see the request");
        foreach (var text in stored.Concat(host.Publisher.Events).Concat(host.Logs.Entries.Select(e => e.Text)))
            text.Should().NotContain(CardToken).And.NotContain(scenario.Vault.ClientSecret);
    }

    [Fact(DisplayName = "The same key in another case returns the first result, even with another card token")]
    public async Task Replay()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        var key = Guid.Parse("abcdefab-1111-4222-8333-abcdefabcdef").ToString();

        (await host.PostAsync(Authorize, Request("t-r"), key.ToUpperInvariant())).ShouldBe("CONFIRMED", "APPROVED", "00");
        (await host.PostAsync(Authorize, Request("t-r"), key)).ShouldBe("CONFIRMED", "APPROVED", "00");
        var other = await host.PostAsync(Authorize, Request("t-r", changes: [("cardToken", "tok_ffffffffffffffff"), ("currency", "USD")]), key);

        other.ShouldBe("CONFIRMED", "APPROVED", "00");
        scenario.Vault.Calls.Should().ContainSingle();
        (await scenario.TransactionAsync("t-r")).IdempotencyKey.Should().Be(key);
    }

    [Fact(DisplayName = "A key identifies one operation: any other content, type or transaction is a conflict")]
    public async Task Conflicts()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        var key = Guid.NewGuid().ToString();
        (await host.PostAsync(Authorize, Request("t-c"), key)).Http.Should().Be(200);

        (await host.PostAsync(Authorize, Request("t-c", 26m), key)).Http.Should().Be(409);
        (await host.PostAsync(Authorize, Request("t-c2"), key)).Http.Should().Be(409);
        (await host.PostAsync(Authorize, Request("t-c", changes: ("mcc", "5812")), key)).Http.Should().Be(409);
        (await host.PostAsync(Capture, Request("t-c3", changes: ("originalTraceId", "t-c")), key)).Http.Should().Be(409);
        // Another route cannot reuse an issuer key either.
        (await host.PostAsync(Authorize, Request("t-c4", changes: [("bin", OtherBin), ("cardToken", null)]), key)).Http.Should().Be(409);
        // Nor can an issuer request take a trace, or a key, that already belongs to another transaction.
        (await host.PostAsync(Authorize, Request("t-c"), Guid.NewGuid().ToString())).Http.Should().Be(409);

        scenario.Vault.Calls.Should().ContainSingle();
        host.Connector.Received.Should().BeEmpty();
    }

    [Theory(DisplayName = "A key already used on another route never returns that approval for an own card")]
    [InlineData(Authorize)]
    [InlineData(Capture)]
    public async Task Key_of_another_route(string firstPath)
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        var key = Guid.NewGuid().ToString().ToUpperInvariant();
        (await host.PostAsync(firstPath, Request("t-sim", changes: [("bin", OtherBin), ("cardToken", null)]), key)).Http.Should().Be(200);

        (await host.PostAsync(Authorize, Request("t-own"), key)).Http.Should().Be(409);

        scenario.Vault.Calls.Should().BeEmpty();
    }

    [Fact(DisplayName = "Concurrent repetitions start one authorization")]
    public async Task Concurrent_duplicates()
    {
        await using var scenario = await CreateAsync(fixture);
        var gate = new TaskCompletionSource();
        scenario.Vault.OnCall = async (_, apply) => { await gate.Task; return apply(); };
        SwitchHost[] hosts = [scenario.Host(), scenario.Host()];
        var key = Guid.NewGuid().ToString();

        var requests = Enumerable.Range(0, 8).Select(i => hosts[i % 2].PostAsync(Authorize, Request("t-dup"), key)).ToList();
        var repeated = await Task.WhenAny(requests);
        (await repeated).ShouldBe("PENDING", "UNKNOWN", "XX");
        gate.SetResult();
        var answers = await Task.WhenAll(requests);

        answers.Should().OnlyContain(a => a.Http == 200);
        answers.Count(a => a.Body.GetProperty("status").GetString() == "CONFIRMED").Should().BeGreaterThanOrEqualTo(1);
        scenario.Vault.Count("authorize").Should().Be(1);
    }

    [Fact(DisplayName = "A repetition that commits while the key is being checked is a repetition, not a conflict")]
    public async Task Duplicate_during_the_key_check()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        var other = scenario.Host();
        var key = Guid.NewGuid().ToString();
        host.Database.BeforeQuery = ("lower(", async () =>
            (await other.PostAsync(Authorize, Request("t-mid"), key)).ShouldBe("CONFIRMED", "APPROVED", "00"));

        (await host.PostAsync(Authorize, Request("t-mid"), key)).ShouldBe("CONFIRMED", "APPROVED", "00");

        host.Database.BeforeQuery.Should().BeNull();
        scenario.Vault.Count("authorize").Should().Be(1);
    }

    [Fact(DisplayName = "Timeout after the hold was placed: 91 at once, and the hold is voided")]
    public async Task Lost_answer()
    {
        await using var scenario = await CreateAsync(fixture);
        scenario.Vault.OnCall = async (call, apply) =>
        {
            var answer = apply();
            if (call.Kind == "authorize") await Task.Delay(5000);
            return answer;
        };
        var host = scenario.Host(new() { ["IssuerAuthorization:RequestTimeoutMs"] = "1000" }, Worker);
        var key = Guid.NewGuid();
        var clock = Stopwatch.StartNew();

        (await host.PostAsync(Authorize, Request("t-late"), key.ToString())).ShouldBe("DECLINED", "DECLINED", "91");

        clock.ElapsedMilliseconds.Should().BeLessThan(4000);
        await EventuallyAsync(async () => (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Voided));
        scenario.Vault.Authorizations[key].Should().Be("VOIDED");
        (await host.PostAsync(Authorize, Request("t-late"), key.ToString())).ShouldBe("DECLINED", "DECLINED", "91");
        scenario.Vault.Count("authorize").Should().Be(1);
    }

    [Theory(DisplayName = "No definite answer is a decline with a stable code, and a void")]
    [InlineData("400", "96")]
    [InlineData("409", "96")]
    [InlineData("302", "91")]
    [InlineData("401", "91")]
    [InlineData("403", "91")]
    [InlineData("404", "91")]
    [InlineData("408", "91")]
    [InlineData("429", "91")]
    [InlineData("500", "91")]
    [InlineData("503", "91")]
    [InlineData("not-json", "91")]
    [InlineData("empty", "91")]
    [InlineData("approved-51", "91")]
    [InlineData("declined-00", "91")]
    [InlineData("reset", "91")]
    public async Task Indefinite_answers(string answer, string code)
    {
        await using var scenario = await CreateAsync(fixture);
        scenario.Vault.OnCall = (call, _) => Task.FromResult(answer switch
        {
            "not-json" => Results.Text("<html>"),
            "empty" => Results.Json(new { }),
            "approved-51" => FakeCardVault.Decision("APPROVED", "51"),
            "declined-00" => FakeCardVault.Decision("DECLINED", "00"),
            "302" => Results.Redirect(scenario.Vault.BaseUrl + $"/api/internal/issuer-authorizations/{call.AuthorizationId}/void", preserveMethod: false),
            "reset" => new ResetConnection(),
            _ => Results.StatusCode(int.Parse(answer))
        });
        var host = scenario.Host();
        var key = Guid.NewGuid();

        (await host.PostAsync(Authorize, Request("t-ind"), key.ToString())).ShouldBe("DECLINED", "DECLINED", code);
        (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Voiding);
        if (code == "96") host.Logs.Errors.Should().Contain(e => e.Contains(key.ToString()));

        var worker = scenario.Host(null, Worker);
        scenario.Vault.OnCall = (_, apply) => Task.FromResult(apply());
        await EventuallyAsync(async () => (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Voided));
        (await worker.PostAsync(Authorize, Request("t-ind"), key.ToString())).ShouldBe("DECLINED", "DECLINED", code);
    }

    private sealed class ResetConnection : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Abort();
            return Task.CompletedTask;
        }
    }

    [Fact(DisplayName = "CardVault unreachable: 91, never the simulator")]
    public async Task Unreachable()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host(new() { ["IssuerAuthorization:BaseUrl"] = "http://127.0.0.1:1" });

        (await host.PostAsync(Authorize, Request("t-down"), Guid.NewGuid().ToString())).ShouldBe("DECLINED", "DECLINED", "91");

        host.Connector.Received.Should().BeEmpty();
    }

    [Fact(DisplayName = "The service token is reused, renewed before it expires, and refreshed once on 401")]
    public async Task Service_token()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        Task<(int, System.Text.Json.JsonElement)> Send(string trace) => host.PostAsync(Authorize, Request(trace), Guid.NewGuid().ToString());

        (await Send("t-1")).ShouldBe("CONFIRMED", "APPROVED", "00");
        (await Send("t-2")).ShouldBe("CONFIRMED", "APPROVED", "00");
        scenario.Vault.TokenCalls.Should().Be(1);

        scenario.Vault.RevokeTokens();
        scenario.Vault.TokenLifetimeSeconds = 2;
        (await Send("t-3")).ShouldBe("CONFIRMED", "APPROVED", "00");
        scenario.Vault.TokenCalls.Should().Be(2);

        await Task.Delay(1200); // Past the renewal margin, before the expiry itself.
        (await Send("t-4")).ShouldBe("CONFIRMED", "APPROVED", "00");
        scenario.Vault.TokenCalls.Should().Be(3);
        scenario.Vault.Count("authorize").Should().Be(4);
    }

    [Theory(DisplayName = "A credential failure is 'no answer', whatever the token endpoint says, within the same deadline")]
    [InlineData("hang")]
    [InlineData("400")]
    [InlineData("401")]
    [InlineData("409")]
    [InlineData("empty")]
    public async Task Token_endpoint_fails(string failure)
    {
        await using var scenario = await CreateAsync(fixture);
        scenario.Vault.OnToken = async () =>
        {
            if (failure == "hang") await Task.Delay(5000);
            return failure is "hang" or "empty" ? Results.Json(new { }) : Results.StatusCode(int.Parse(failure));
        };
        var host = scenario.Host(new() { ["IssuerAuthorization:RequestTimeoutMs"] = "1000" });
        var clock = Stopwatch.StartNew();

        (await host.PostAsync(Authorize, Request("t-tok"), Guid.NewGuid().ToString())).ShouldBe("DECLINED", "DECLINED", "91");

        clock.ElapsedMilliseconds.Should().BeLessThan(4000);
        scenario.Vault.Calls.Should().BeEmpty();
    }

    [Fact(DisplayName = "The outcome was committed but not acknowledged: the stored approval is returned")]
    public async Task Lost_acknowledgement()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        scenario.Vault.OnCall = (_, apply) => { host.Database.LoseNextAcknowledgement(); return Task.FromResult(apply()); };
        var key = Guid.NewGuid();

        (await host.PostAsync(Authorize, Request("t-ack"), key.ToString())).ShouldBe("CONFIRMED", "APPROVED", "00");

        (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Settled);
    }

    [Fact(DisplayName = "The outcome was not committed: 91 and a void, not an approval")]
    public async Task Failed_commit()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        scenario.Vault.OnCall = (_, apply) => { host.Database.FailNextCommit(); return Task.FromResult(apply()); };
        var key = Guid.NewGuid();

        (await host.PostAsync(Authorize, Request("t-nc"), key.ToString())).ShouldBe("DECLINED", "DECLINED", "91");

        (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Voiding);
    }

    [Theory(DisplayName = "Own database unavailable: 503, and the same key later tells what was stored")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Own_database_down(bool committed)
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        scenario.Vault.OnCall = (_, apply) =>
        {
            if (committed) host.Database.LoseNextAcknowledgement(); else host.Database.FailNextCommit();
            return Task.FromResult(apply());
        };
        host.Database.DownAfterNextFault = true;
        var key = Guid.NewGuid();

        var answer = await host.PostAsync(Authorize, Request("t-db"), key.ToString());

        answer.Http.Should().Be(503);
        host.Database.Down = false;
        var stored = await host.PostAsync(Authorize, Request("t-db"), key.ToString());
        if (committed) stored.ShouldBe("CONFIRMED", "APPROVED", "00");
        else stored.ShouldBe("PENDING", "UNKNOWN", "XX");
        scenario.Vault.Count("authorize").Should().Be(1);
    }

    [Theory(DisplayName = "The database fails before CardVault is called: 503 and nothing is sent")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Database_down_before_the_call(bool atCommit)
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        if (atCommit) host.Database.LoseNextAcknowledgement(); else host.Database.Down = true;

        (await host.PostAsync(Authorize, Request("t-db0"), Guid.NewGuid().ToString())).Http.Should().Be(503);

        scenario.Vault.Calls.Should().BeEmpty();
    }

    [Fact(DisplayName = "Kafka hangs: the decision is still returned, and nothing was published before it was saved")]
    public async Task Kafka_hangs()
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        host.Publisher.Hangs = true;
        var publishedBefore = -1;
        scenario.Vault.OnCall = (_, apply) => { publishedBefore = host.Publisher.Events.Count; return Task.FromResult(apply()); };
        var clock = Stopwatch.StartNew();

        (await host.PostAsync(Authorize, Request("t-kafka"), Guid.NewGuid().ToString()).WaitAsync(TimeSpan.FromSeconds(20))).ShouldBe("CONFIRMED", "APPROVED", "00");

        clock.ElapsedMilliseconds.Should().BeLessThan(4000);
        publishedBefore.Should().Be(0);
    }

    [Fact(DisplayName = "An approval that arrives after another instance started the void is not returned")]
    public async Task Late_approval()
    {
        await using var scenario = await CreateAsync(fixture);
        var key = Guid.NewGuid();
        scenario.Vault.OnCall = async (call, apply) =>
        {
            if (call.Kind != "authorize") return apply();
            var approval = apply();
            await scenario.MakeDueAsync(key);
            await EventuallyAsync(async () => (await scenario.OperationAsync(key)).State.Should().Be(IssuerOperationStates.Voided));
            return approval;
        };
        scenario.Host(null, Worker);
        var host = scenario.Host(new()
        {
            ["IssuerAuthorization:RequestTimeoutMs"] = "20000", ["IssuerAuthorization:VoidDeadlineMs"] = "30000"
        });

        (await host.PostAsync(Authorize, Request("t-race"), key.ToString())).ShouldBe("DECLINED", "DECLINED", "91");

        scenario.Vault.Authorizations[key].Should().Be("VOIDED");
    }

    [Theory(DisplayName = "A reversal advice of an issuer authorization is rejected")]
    [InlineData(null)]
    [InlineData("b6a7c0de-0000-4000-8000-000000000001")]
    public async Task Reversal_advice_is_rejected(string? key)
    {
        await using var scenario = await CreateAsync(fixture);
        var host = scenario.Host();
        await host.PostAsync(Authorize, Request("t-adv"), Guid.NewGuid().ToString());
        var before = await scenario.TransactionAsync("t-adv");

        var advice = await host.PostAsync("/api/iso/reversal-advice?traceId=t-adv-2&originalTraceId=t-adv", null, key);

        advice.Http.Should().Be(400);
        host.Connector.Received.Should().BeEmpty();
        (await scenario.TransactionAsync("t-adv")).Should().BeEquivalentTo(before);
        (await scenario.RowsAsync()).Transactions.Should().Be(1);
    }
}
