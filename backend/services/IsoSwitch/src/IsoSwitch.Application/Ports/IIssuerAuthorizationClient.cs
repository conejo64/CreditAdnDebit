namespace IsoSwitch.Application.Ports;

public sealed record IssuerAuthorizationRequest(
    string CardToken,
    string Bin,
    decimal Amount,
    string Mcc,
    string CountryCode,
    string MerchantId,
    string TerminalId,
    string Stan);

public enum IssuerOutcome
{
    /// <summary>CardVault did it: approved, captured, reversed or voided.</summary>
    Accepted,
    Declined,
    /// <summary>CardVault refused the request itself (400 or 409); repeating it cannot help.</summary>
    Rejected,
    /// <summary>No definite answer; CardVault may or may not have done it.</summary>
    Unknown
}

public sealed record IssuerAnswer(IssuerOutcome Outcome, string? ResponseCode = null, string? Error = null);

/// <summary>
/// CardVault as the issuer of its own cards. Calls never throw for a failed or late answer: they
/// return <see cref="IssuerOutcome.Unknown"/> within the configured timeout. Every call can be repeated with the same id.
/// </summary>
public interface IIssuerAuthorizationClient
{
    Task<IssuerAnswer> AuthorizeAsync(Guid authorizationId, IssuerAuthorizationRequest request, CancellationToken ct);
    Task<IssuerAnswer> VoidAsync(Guid authorizationId, CancellationToken ct);
    Task<IssuerAnswer> CaptureAsync(Guid authorizationId, Guid operationId, decimal amount, string stan, CancellationToken ct);
    Task<IssuerAnswer> ReverseAsync(Guid authorizationId, Guid operationId, CancellationToken ct);
}
