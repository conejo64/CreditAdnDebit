namespace IsoSwitch.Infrastructure.Persistence.Transactions;

public sealed class ReversalAttempt
{
    public required string TraceId { get; init; }
    public Guid ReversalId { get; init; }
    public required string Rrn { get; init; }
    public DateTimeOffset CreatedOn { get; init; } = DateTimeOffset.UtcNow;
    public string Outcome { get; set; } = "PENDING";
    public string ResponseCode { get; set; } = "";
}
