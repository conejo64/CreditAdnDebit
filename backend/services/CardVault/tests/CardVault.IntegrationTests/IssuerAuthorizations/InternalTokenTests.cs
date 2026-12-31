using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using CardVault.Api.Security;
using CardVault.Infrastructure.Identity.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CardVault.IntegrationTests.IssuerAuthorizations;

public sealed class InternalTokenTests(IssuerApi api) : IssuerTestBase(api)
{
    private const string TokenPath = "/api/internal/token";
    private const string Base = "/api/internal/issuer-authorizations";
    private const string Scope = "issuer:authorize";

    [Fact(DisplayName = "Each of the two configured secrets gets a short-lived token for the internal audience")]
    public async Task Both_secrets_get_a_token()
    {
        using var client = Api.CreateClient();
        foreach (var secret in Api.Secrets)
        {
            var response = await client.PostAsJsonAsync(TokenPath, new { clientId = Api.ClientId, clientSecret = secret });

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            body.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo("accessToken", "expiresIn");
            var token = new JwtSecurityTokenHandler().ReadJwtToken(body.GetProperty("accessToken").GetString());
            token.Audiences.Should().Equal(Jwt.Audience + ":internal");
            token.Claims.Where(x => x.Type == "scope").Select(x => x.Value).Should().Equal(Scope);
            var lifetime = body.GetProperty("expiresIn").GetInt32();
            lifetime.Should().BeInRange(60, 600);
            token.ValidTo.Should().BeCloseTo(DateTime.UtcNow.AddSeconds(lifetime), TimeSpan.FromSeconds(10));
        }
    }

    [Fact(DisplayName = "Wrong credentials get 401 and incomplete ones 400")]
    public async Task Wrong_credentials_are_rejected()
    {
        using var client = Api.CreateClient();
        foreach (var (clientId, secret) in new[]
                 {
                     (Api.ClientId, IssuerApi.NewSecret()), ("other", Api.Secrets[0]), (Api.ClientId.ToUpperInvariant(), Api.Secrets[0]),
                     (Api.ClientId, IssuerApi.Hash(Api.Secrets[0])), (Api.ClientId, Api.Secrets[0] + " ")
                 })
        {
            (await client.PostAsJsonAsync(TokenPath, new { clientId, clientSecret = secret })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        (await client.PostAsJsonAsync(TokenPath, new { clientId = Api.ClientId })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(TokenPath, new { clientId = Api.ClientId, clientSecret = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory(DisplayName = "Without a configured credential every request is rejected")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unconfigured_credential_rejects_everything(bool blank)
    {
        // Compose passes an unset variable as an empty text.
        await using var host = Api.CreateHost(blank
            ? new() { ["IssuerApi:ClientId"] = "", ["IssuerApi:SecretHashes:0"] = "", ["IssuerApi:SecretHashes:1"] = "" }
            : []);
        using var client = host.CreateIssuerClient();

        foreach (var (clientId, clientSecret) in new[] { (Api.ClientId, Api.Secrets[0]), (" ", " "), ("switch", "secret") })
        {
            (await client.PostAsJsonAsync(TokenPath, new { clientId, clientSecret })).StatusCode
                .Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest);
        }
    }

    [Fact(DisplayName = "One secret alone works, and the retired one stops working")]
    public async Task Retired_secret_is_rejected()
    {
        await using var host = Api.CreateHost(new()
        {
            ["IssuerApi:ClientId"] = Api.ClientId, ["IssuerApi:SecretHashes:0"] = "", ["IssuerApi:SecretHashes:1"] = IssuerApi.Hash(Api.Secrets[1])
        });
        using var client = host.CreateIssuerClient();

        (await client.PostAsJsonAsync(TokenPath, new { clientId = Api.ClientId, clientSecret = Api.Secrets[1] })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(TokenPath, new { clientId = Api.ClientId, clientSecret = Api.Secrets[0] })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory(DisplayName = "An unusable credential stops the start and is not printed")]
    [InlineData("switch", "not-a-hash", null, null)]
    [InlineData("switch", null, null, null)]
    [InlineData("", "HASH", null, null)]
    [InlineData("switch", "HASH", "HASH", "HASH")]
    public void Unsafe_configuration_does_not_start(string clientId, string? first, string? second, string? third)
    {
        var settings = new Dictionary<string, string> { ["IssuerApi:ClientId"] = clientId };
        foreach (var (hash, index) in new[] { first, second, third }.Select((x, i) => (x, i)))
            if (hash is not null) settings[$"IssuerApi:SecretHashes:{index}"] = hash == "HASH" ? IssuerApi.Hash(IssuerApi.NewSecret()) : hash;
        using var host = Api.CreateHost(settings);

        var failure = Record.Exception(() => host.Services);

        failure.Should().BeOfType<OptionsValidationException>().Which.Message.Should().Contain("IssuerApi").And.NotContain("not-a-hash");
    }

    [Fact(DisplayName = "The token endpoint is limited to 10 requests per minute")]
    public async Task Token_requests_are_limited()
    {
        await using var host = Api.CreateHost([]);
        using var client = host.CreateIssuerClient();

        for (var i = 0; i < 10; i++)
            (await client.PostAsJsonAsync(TokenPath, new { clientId = "x", clientSecret = "y" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await client.PostAsJsonAsync(TokenPath, new { clientId = "x", clientSecret = "y" })).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory(DisplayName = "Any other token is rejected by the internal API and nothing is stored")]
    [InlineData("none", HttpStatusCode.Unauthorized)]
    [InlineData("administrator", HttpStatusCode.Unauthorized)]
    [InlineData("open banking", HttpStatusCode.Unauthorized)]
    [InlineData("MFA pending", HttpStatusCode.Unauthorized)]
    [InlineData("expired", HttpStatusCode.Unauthorized)]
    [InlineData("other key", HttpStatusCode.Unauthorized)]
    [InlineData("other scope", HttpStatusCode.Forbidden)]
    [InlineData("scope as part of another", HttpStatusCode.Forbidden)]
    public async Task Other_tokens_are_rejected(string kind, HttpStatusCode expected)
    {
        var card = await Api.SeedCardAsync();
        using var client = Api.CreateClient(await OtherTokenAsync(kind));
        var id = Guid.NewGuid();

        var responses = new[]
        {
            await client.PostAsJsonAsync($"{Base}/{id}", Purchase(card.Token, 10m)),
            await client.PostAsync($"{Base}/{id}/void", null),
            await client.PostAsJsonAsync($"{Base}/{id}/captures/{Guid.NewGuid()}", new { amount = 1m, stan = "000456" }),
            await client.PostAsync($"{Base}/{id}/reversals/{Guid.NewGuid()}", null)
        };

        responses.Select(x => x.StatusCode).Should().AllBeEquivalentTo(expected);
        (await StoredAsync(id)).Should().BeNull();
        (await HoldsAsync(card.AccountId)).Should().BeEmpty();
    }

    [Fact(DisplayName = "The service token is not accepted from the session cookie")]
    public async Task Session_cookie_does_not_carry_the_service_token()
    {
        using var client = Api.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie", $"cv_at={await TokenAsync(client, Api.ClientId, Api.Secrets[0])}");

        (await client.PostAsync($"{Base}/{Guid.NewGuid()}/void", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact(DisplayName = "The service token is rejected by every other protected endpoint")]
    public async Task Service_token_is_rejected_elsewhere()
    {
        using var client = await SwitchClientAsync();
        var endpoints = Api.Services.GetServices<EndpointDataSource>().SelectMany(x => x.Endpoints).OfType<RouteEndpoint>()
            .Where(x => x.Metadata.GetMetadata<IAuthorizeData>() is not null && x.Metadata.GetMetadata<IAllowAnonymous>() is null)
            .Where(x => !x.RoutePattern.RawText!.TrimStart('/').StartsWith("api/internal/", StringComparison.Ordinal))
            .ToList();
        endpoints.Should().HaveCountGreaterThan(50, "the list comes from the application");

        var accepted = new List<string>();
        foreach (var endpoint in endpoints)
        {
            var path = "/" + Regex.Replace(endpoint.RoutePattern.RawText!.TrimStart('/'), @"\{[^}]*\}", x => x.Value.Contains(":int") ? "1" : Guid.NewGuid().ToString());
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods)
            {
                var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
                if (response.StatusCode != HttpStatusCode.Unauthorized) accepted.Add($"{method} {path}: {(int)response.StatusCode}");
            }
        }

        accepted.Should().BeEmpty();
    }

    private JwtOptions Jwt => Api.Services.GetRequiredService<IOptions<JwtOptions>>().Value;

    private async Task<string?> OtherTokenAsync(string kind)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        var tokens = scope.ServiceProvider.GetRequiredService<TokenService>();
        var keys = scope.ServiceProvider.GetRequiredService<JwtSigningKeys>();
        var audience = Jwt.Audience + ":internal";
        switch (kind)
        {
            case "none": return null;
            case "administrator": return await tokens.CreateAccessTokenAsync(await CreateAdministratorAsync(scope.ServiceProvider));
            case "open banking": return tokens.CreateOpenBankingAccessToken("client", "Client", [Scope]);
            case "MFA pending": return tokens.CreateMfaPendingToken(new AppUser()).Token;
            case "expired": return Sign(keys, audience, Scope, DateTime.UtcNow.AddMinutes(-2));
            case "other scope": return Sign(keys, audience, "ob:balances", DateTime.UtcNow.AddMinutes(5));
            case "scope as part of another": return Sign(keys, audience, "issuer:authorize-all", DateTime.UtcNow.AddMinutes(5));
            case "other key":
                await using (var host = Api.CreateHost([]))
                    return Sign(host.Services.GetRequiredService<JwtSigningKeys>(), audience, Scope, DateTime.UtcNow.AddMinutes(5));
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private string Sign(JwtSigningKeys keys, string audience, string scope, DateTime expires) =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Jwt.Issuer, audience, [new Claim("scope", scope)],
            notBefore: expires.AddMinutes(-10), expires: expires, signingCredentials: keys.SigningCredentials));

    private static async Task<AppUser> CreateAdministratorAsync(IServiceProvider services)
    {
        var roles = services.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roles.RoleExistsAsync("Admin")) await roles.CreateAsync(new IdentityRole("Admin"));
        var users = services.GetRequiredService<UserManager<AppUser>>();
        var email = $"{Guid.NewGuid():N}@test.com";
        var user = new AppUser { UserName = email, Email = email };
        (await users.CreateAsync(user)).Succeeded.Should().BeTrue();
        (await users.AddToRoleAsync(user, "Admin")).Succeeded.Should().BeTrue();
        return user;
    }
}
