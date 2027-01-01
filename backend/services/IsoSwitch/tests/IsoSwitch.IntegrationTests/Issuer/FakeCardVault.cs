using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IsoSwitch.IntegrationTests.Issuer;

public sealed record VaultCall(string Kind, Guid AuthorizationId, Guid? OperationId, JsonElement? Body);

/// <summary>
/// CardVault's side of the pinned contract (design D12) on a real local HTTP listener.
/// Effects are idempotent by id, as the contract promises, so a repeated call never posts twice.
/// </summary>
public sealed class FakeCardVault : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _tokens = new();
    private int _tokenCalls;

    private FakeCardVault(WebApplication app) => _app = app;

    public string BaseUrl => _app.Urls.Single();
    public string ClientId { get; } = "switch-" + Guid.NewGuid().ToString("N");
    public string ClientSecret { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public ConcurrentQueue<VaultCall> Calls { get; } = new();
    /// <summary>Authorization id to APPROVED, DECLINED, VOIDED or REVERSED.</summary>
    public ConcurrentDictionary<Guid, string> Authorizations { get; } = new();
    /// <summary>Posted captures: one ledger entry per operation id.</summary>
    public ConcurrentDictionary<Guid, decimal> Ledger { get; } = new();

    public int TokenCalls => _tokenCalls;
    public int TokenLifetimeSeconds { get; set; } = 300;
    public Func<Task<IResult?>> OnToken { get; set; } = () => Task.FromResult<IResult?>(null);

    /// <summary>Decides how a call is answered; the second argument applies its effect and builds the normal answer.</summary>
    public Func<VaultCall, Func<IResult>, Task<IResult>> OnCall { get; set; } = (_, apply) => Task.FromResult(apply());

    public int Count(string kind) => Calls.Count(c => c.Kind == kind);
    public void RevokeTokens() => _tokens.Clear();

    public static IResult Decision(string decision, string code) => Results.Json(new { decision, responseCode = code });

    public static async Task<FakeCardVault> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var vault = new FakeCardVault(builder.Build());
        vault.Map();
        await vault._app.StartAsync();
        return vault;
    }

    private void Map()
    {
        _app.MapPost("/api/internal/token", async (JsonElement body) =>
        {
            Interlocked.Increment(ref _tokenCalls);
            if (await OnToken() is { } forced) return forced;
            if (body.GetProperty("clientId").GetString() != ClientId ||
                body.GetProperty("clientSecret").GetString() != ClientSecret)
                return Results.StatusCode(401);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            _tokens[token] = DateTimeOffset.UtcNow.AddSeconds(TokenLifetimeSeconds);
            return Results.Json(new { accessToken = token, expiresIn = TokenLifetimeSeconds });
        });

        const string root = "/api/internal/issuer-authorizations/{id:guid}";
        _app.MapPost(root, (HttpRequest http, Guid id, JsonElement body) =>
            AnswerAsync(http, new VaultCall("authorize", id, null, body), () =>
            {
                var status = Authorizations.GetOrAdd(id, "APPROVED");
                return status == "APPROVED" ? Decision("APPROVED", "00") : Decision("DECLINED", "25");
            }));
        _app.MapPost(root + "/void", (HttpRequest http, Guid id) =>
            AnswerAsync(http, new VaultCall("void", id, null, null), () =>
            {
                Authorizations[id] = "VOIDED";
                return Results.Json(new { status = "VOIDED" });
            }));
        _app.MapPost(root + "/captures/{operationId:guid}", (HttpRequest http, Guid id, Guid operationId, JsonElement body) =>
            AnswerAsync(http, new VaultCall("capture", id, operationId, body), () =>
            {
                Ledger.TryAdd(operationId, body.GetProperty("amount").GetDecimal());
                return Decision("APPROVED", "00");
            }));
        _app.MapPost(root + "/reversals/{operationId:guid}", (HttpRequest http, Guid id, Guid operationId) =>
            AnswerAsync(http, new VaultCall("reversal", id, operationId, null), () =>
            {
                Authorizations[id] = "REVERSED";
                return Results.Json(new { decision = "APPROVED", responseCode = "00", releasedAmount = 0m });
            }));
    }

    private async Task<IResult> AnswerAsync(HttpRequest http, VaultCall call, Func<IResult> apply)
    {
        var token = http.Headers.Authorization.ToString().Replace("Bearer ", "");
        if (!_tokens.TryGetValue(token, out var expires) || expires <= DateTimeOffset.UtcNow)
            return Results.StatusCode(401);
        Calls.Enqueue(call);
        return await OnCall(call, apply);
    }

    public async ValueTask DisposeAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await _app.StopAsync(stop.Token); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
    }
}
