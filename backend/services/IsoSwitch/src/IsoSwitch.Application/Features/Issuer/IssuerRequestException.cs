namespace IsoSwitch.Application.Features.Issuer;

public enum IssuerRefusal { Invalid, Conflict, Unavailable }

/// <summary>An issuer request that ends without a decision. The message is safe to return to the caller.</summary>
public sealed class IssuerRequestException(IssuerRefusal refusal, string message) : Exception(message)
{
    public IssuerRefusal Refusal { get; } = refusal;

    public static IssuerRequestException Invalid(string message) => new(IssuerRefusal.Invalid, message);
    public static IssuerRequestException Conflict(string message) => new(IssuerRefusal.Conflict, message);
    public static IssuerRequestException Unavailable() =>
        new(IssuerRefusal.Unavailable, "The result is not known yet. Repeat the request with the same Idempotency-Key.");
}
