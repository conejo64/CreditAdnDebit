using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace CardVault.IntegrationTests.IssuerAuthorizations;

/// <summary>The contract with the switch (design D12), as it travels: exact paths, names and values.</summary>
public sealed class IssuerHttpTests(IssuerApi api) : IssuerTestBase(api)
{
    private const string Base = "/api/internal/issuer-authorizations";

    [Fact(DisplayName = "Authorize, capture, reverse and void over HTTP")]
    public async Task Operations_follow_the_contract()
    {
        var card = await Api.SeedCardAsync(100m);
        using var client = await SwitchClientAsync();
        var (id, capture, reversal) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await AssertJsonAsync(await client.PostAsJsonAsync($"{Base}/{id}", Body(card.Token)), """{"decision":"APPROVED","responseCode":"00"}""");
        await AssertJsonAsync(await client.PostAsJsonAsync($"{Base}/{id}/captures/{capture}", new { amount = 60m, stan = "000456" }), """{"decision":"APPROVED","responseCode":"00"}""");
        await AssertJsonAsync(await client.PostAsync($"{Base}/{id}/reversals/{reversal}", null), """{"decision":"APPROVED","responseCode":"00","releasedAmount":40.00}""");
        await AssertJsonAsync(await client.PostAsync($"{Base}/{id}/void", null), """{"status":"VOIDED"}""");
        await AssertJsonAsync(await client.PostAsync($"{Base}/{Guid.NewGuid()}/void", null), """{"status":"VOIDED"}""");
        await AssertJsonAsync(await client.PostAsJsonAsync($"{Base}/{Guid.NewGuid()}", Body(card.Token, amount: 500m)), """{"decision":"DECLINED","responseCode":"51"}""");

        (await CreditAsync(card.AccountId)).Should().BeEquivalentTo(new { PostedBalance = 60m, ActiveHolds = 0m });
    }

    [Fact(DisplayName = "The optional merchant and terminal can be missing")]
    public async Task Optional_fields_can_be_missing()
    {
        var card = await Api.SeedCardAsync(100m);
        using var client = await SwitchClientAsync();

        var response = await client.PostAsJsonAsync($"{Base}/{Guid.NewGuid()}",
            new { cardToken = card.Token, bin = IssuerApi.Bin, amount = 10m, mcc = "5411", countryCode = "EC", stan = "000123" });

        await AssertJsonAsync(response, """{"decision":"APPROVED","responseCode":"00"}""");
    }

    [Fact(DisplayName = "An id reused with other content answers 409")]
    public async Task Reused_id_is_a_conflict()
    {
        var card = await Api.SeedCardAsync(100m);
        using var client = await SwitchClientAsync();
        var (id, operationId) = (Guid.NewGuid(), Guid.NewGuid());
        await client.PostAsJsonAsync($"{Base}/{id}", Body(card.Token));
        await client.PostAsJsonAsync($"{Base}/{id}/captures/{operationId}", new { amount = 10m, stan = "000456" });

        (await client.PostAsJsonAsync($"{Base}/{id}", Body(card.Token, amount: 20m))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync($"{Base}/{id}/captures/{operationId}", new { amount = 20m, stan = "000456" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.PostAsync($"{Base}/{id}/reversals/{operationId}", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory(DisplayName = "An invalid authorization answers 400 and stores nothing")]
    [InlineData("cardToken", null)]
    [InlineData("cardToken", "tok with spaces")]
    [InlineData("bin", "12345")]
    [InlineData("bin", null)]
    [InlineData("amount", 0)]
    [InlineData("amount", -10)]
    [InlineData("amount", 10.001)]
    [InlineData("amount", null)]
    [InlineData("mcc", null)]
    [InlineData("mcc", "")]
    [InlineData("mcc", "541")]
    [InlineData("countryCode", null)]
    [InlineData("countryCode", "")]
    [InlineData("countryCode", "ECUADOR")]
    [InlineData("merchantId", "MERCHANT-WITH-A-NAME-ABOVE-THE-LIMIT")]
    [InlineData("stan", "ABC")]
    [InlineData("stan", null)]
    public async Task Invalid_authorization_is_rejected(string field, object? value)
    {
        var card = await Api.SeedCardAsync(100m);
        using var client = await SwitchClientAsync();
        var body = Body(card.Token);
        body[field] = value;
        var id = Guid.NewGuid();

        (await client.PostAsJsonAsync($"{Base}/{id}", body)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await StoredAsync(id)).Should().BeNull();
        (await HoldsAsync(card.AccountId)).Should().BeEmpty();
    }

    [Fact(DisplayName = "An invalid capture or id answers 400 and posts nothing")]
    public async Task Invalid_capture_is_rejected()
    {
        var (card, id) = await AuthorizedAsync(100m);
        using var client = await SwitchClientAsync();

        foreach (var body in new object[] { new { amount = 0m, stan = "000456" }, new { amount = 1.001m, stan = "000456" }, new { amount = 1m }, new { stan = "000456" } })
            (await client.PostAsJsonAsync($"{Base}/{id}/captures/{Guid.NewGuid()}", body)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync($"{Base}/{id}/captures/not-a-uuid", new { amount = 1m, stan = "000456" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync($"{Base}/not-a-uuid", Body(card.Token))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync($"{Base}/{Guid.Empty}/void", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await CreditAsync(card.AccountId)).PostedBalance.Should().Be(0m);
    }

    [Fact(DisplayName = "The card token and the secret are never logged, not even at the most detailed level")]
    public async Task Sensitive_values_are_not_logged()
    {
        var card = await Api.SeedCardAsync(100m);
        var logs = new IssuerApi.RecordingLogs(LogLevel.Trace);
        var (secret, wrong) = (IssuerApi.NewSecret(), IssuerApi.NewSecret());
        await using var host = Api.CreateHost(new()
        {
            ["IssuerApi:ClientId"] = Api.ClientId,
            ["IssuerApi:SecretHashes:0"] = IssuerApi.Hash(secret)
        }, logs);
        using var client = host.CreateIssuerClient();
        await client.PostAsJsonAsync("/api/internal/token", new { clientId = Api.ClientId, clientSecret = wrong });
        var token = await TokenAsync(client, Api.ClientId, secret);
        using var authorized = host.CreateIssuerClient(token);

        (await authorized.PostAsJsonAsync($"{Base}/{Guid.NewGuid()}", Body(card.Token))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await authorized.PostAsJsonAsync($"{Base}/{Guid.NewGuid()}", Body(card.Token, amount: 0m))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        logs.Entries.Should().Contain(x => x.Message.Contains("AuthorizationHolds"), "the detailed level is active");
        foreach (var value in new[] { card.Token, secret, wrong, token })
            logs.Entries.Should().NotContain(x => x.Message.Contains(value));
    }

    private static Dictionary<string, object?> Body(string cardToken, decimal amount = 100m) => new()
    {
        ["cardToken"] = cardToken, ["bin"] = IssuerApi.Bin, ["amount"] = amount, ["mcc"] = "5411", ["countryCode"] = "EC",
        ["merchantId"] = "MERCHANT01", ["terminalId"] = "TERM0001", ["stan"] = "000123"
    };

    private static async Task AssertJsonAsync(HttpResponseMessage response, string expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonElement.DeepEquals(JsonDocument.Parse(body).RootElement, JsonDocument.Parse(expected).RootElement).Should().BeTrue($"the answer was {body}");
    }
}
