namespace IsoSwitch.Infrastructure.Persistence.Transactions;

/// <summary>
/// The next step owed to CardVault for one issuer request, stored before CardVault is called.
/// It holds no card data. <see cref="NextAttemptOn"/> is null once nothing is owed.
/// </summary>
public sealed class IssuerOperation
{
    /// <summary>The caller's idempotency key.</summary>
    public Guid OperationId { get; init; }
    public Guid AuthorizationId { get; init; }

    /// <summary>Trace of the authorization or capture; for a reversal, of the original authorization.</summary>
    public required string TraceId { get; init; }
    public required string Type { get; init; }
    public required string Fingerprint { get; init; }
    public required string State { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptOn { get; set; }
    public string? LastErrorCode { get; set; }
}

public static class IssuerOperationTypes
{
    public const string Authorize = "AUTHORIZE";
    public const string Capture = "CAPTURE";
    public const string Reversal = "REVERSAL";
}

public static class IssuerOperationStates
{
    // Authorization: uncertain means void.
    public const string Armed = "ARMED";
    public const string Voiding = "VOIDING";
    public const string Voided = "VOIDED";

    // Capture and reversal: uncertain means retry.
    public const string Sending = "SENDING";
    public const string Failed = "FAILED";

    public const string Settled = "SETTLED";
}
