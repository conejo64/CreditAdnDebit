using System.Net;
using System.Net.Http.Headers;
using IsoSwitch.Application.Config;
using Microsoft.Extensions.Options;

namespace IsoSwitch.Api.Issuer;

/// <summary>
/// CardVault's internal issuer API (design D12). One deadline covers the token, the connection and
/// the answer. Only an exact 200 is a decision, and only 400 or 409 from the operation itself is a rejection.
/// </summary>
public sealed class CardVaultIssuerClient(IHttpClientFactory http, IOptions<IssuerAuthorizationOptions> options)
    : IIssuerAuthorizationClient, IDisposable
{
    public const string HttpClientName = "CardVaultIssuer";

    private readonly IssuerAuthorizationOptions _options = options.Value;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private volatile ServiceToken? _token;

    public Task<IssuerAnswer> AuthorizeAsync(Guid authorizationId, IssuerAuthorizationRequest request, CancellationToken ct) =>
        SendAsync($"{authorizationId}", request, ReadDecision, ct);

    public Task<IssuerAnswer> VoidAsync(Guid authorizationId, CancellationToken ct) =>
        SendAsync($"{authorizationId}/void", null, answer => answer.Status == "VOIDED" ? new(IssuerOutcome.Accepted) : Unknown("INVALID_ANSWER"), ct);

    public Task<IssuerAnswer> CaptureAsync(Guid authorizationId, Guid operationId, decimal amount, string stan, CancellationToken ct) =>
        SendAsync($"{authorizationId}/captures/{operationId}", new { amount, stan }, ReadDecision, ct);

    public Task<IssuerAnswer> ReverseAsync(Guid authorizationId, Guid operationId, CancellationToken ct) =>
        SendAsync($"{authorizationId}/reversals/{operationId}", null, ReadDecision, ct);

    public void Dispose() => _tokenLock.Dispose();

    private static IssuerAnswer ReadDecision(AnswerBody answer) => (answer.Decision, answer.ResponseCode) switch
    {
        ("APPROVED", "00") => new(IssuerOutcome.Accepted, "00"),
        ("DECLINED", not (null or "" or "00")) => new(IssuerOutcome.Declined, answer.ResponseCode),
        _ => Unknown("INVALID_ANSWER")
    };

    private async Task<IssuerAnswer> SendAsync(string path, object? body, Func<AnswerBody, IssuerAnswer> read, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.BaseUrl)) return Unknown("NOT_CONFIGURED");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_options.RequestTimeoutMs);
        try
        {
            path = "issuer-authorizations/" + path;
            var token = await GetTokenAsync(null, deadline.Token);
            var response = await PostAsync(path, body, token, deadline.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                token = await GetTokenAsync(token, deadline.Token);
                response = await PostAsync(path, body, token, deadline.Token);
            }

            using (response)
            {
                var error = $"HTTP_{(int)response.StatusCode}";
                return response.StatusCode switch
                {
                    HttpStatusCode.OK when await response.Content.ReadFromJsonAsync<AnswerBody>(deadline.Token) is { } answer => read(answer),
                    HttpStatusCode.OK => Unknown("INVALID_ANSWER"),
                    HttpStatusCode.BadRequest or HttpStatusCode.Conflict => new(IssuerOutcome.Rejected, Error: error),
                    _ => Unknown(error)
                };
            }
        }
        catch (Exception ex)
        {
            // Whatever failed, CardVault may have acted: the caller voids or retries.
            return Unknown(ex switch
            {
                OperationCanceledException => "TIMEOUT",
                TokenException => ex.Message,
                HttpRequestException => "CONNECTION",
                System.Text.Json.JsonException => "INVALID_ANSWER",
                _ => ex.GetType().Name
            });
        }
    }

    private async Task<ServiceToken> GetTokenAsync(ServiceToken? rejected, CancellationToken ct)
    {
        if (Usable(_token, rejected) is { } cached) return cached;
        await _tokenLock.WaitAsync(ct);
        try
        {
            // Another request may have renewed it while this one waited.
            if (Usable(_token, rejected) is { } renewed) return renewed;

            string secret;
            try { secret = _options.ReadClientSecret(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new TokenException("SECRET_UNREADABLE"); }

            using var response = await PostAsync("token", new { clientId = _options.ClientId, clientSecret = secret }, null, ct);
            if (response.StatusCode != HttpStatusCode.OK) throw new TokenException($"TOKEN_HTTP_{(int)response.StatusCode}");
            var body = await response.Content.ReadFromJsonAsync<TokenBody>(ct);
            if (body is not { AccessToken.Length: > 0, ExpiresIn: > 0 }) throw new TokenException("TOKEN_INVALID");

            var margin = Math.Min(30, body.ExpiresIn / 2.0);
            return _token = new ServiceToken(body.AccessToken, DateTimeOffset.UtcNow.AddSeconds(body.ExpiresIn - margin));
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static ServiceToken? Usable(ServiceToken? token, ServiceToken? rejected) =>
        token is not null && token != rejected && token.RenewOn > DateTimeOffset.UtcNow ? token : null;

    private async Task<HttpResponseMessage> PostAsync(string path, object? body, ServiceToken? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.BaseUrl!.TrimEnd('/')}/api/internal/{path}");
        if (body is not null) request.Content = JsonContent.Create(body);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        return await http.CreateClient(HttpClientName).SendAsync(request, ct);
    }

    private static IssuerAnswer Unknown(string error) => new(IssuerOutcome.Unknown, Error: error);

    private sealed class TokenException(string code) : Exception(code);
    private sealed record ServiceToken(string Value, DateTimeOffset RenewOn);
    private sealed record TokenBody(string? AccessToken, int ExpiresIn);
    private sealed record AnswerBody(string? Decision, string? ResponseCode, string? Status);
}
