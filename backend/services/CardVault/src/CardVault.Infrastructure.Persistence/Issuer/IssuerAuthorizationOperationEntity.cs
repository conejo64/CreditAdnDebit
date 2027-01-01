using System.ComponentModel.DataAnnotations;

namespace CardVault.Infrastructure.Persistence.Issuer;

public enum IssuerOperationType
{
    Capture = 1,
    Reversal = 2
}

/// <summary>Stored result of a capture or reversal of an issuer authorization.</summary>
public sealed class IssuerAuthorizationOperationEntity
{
    [Key]
    public Guid OperationId { get; set; }

    /// <summary>Not a foreign key: an operation on an unknown authorization is declined and stored too.</summary>
    public Guid AuthorizationId { get; set; }

    public IssuerOperationType Type { get; set; }

    [MaxLength(64)]
    public string Fingerprint { get; set; } = default!;

    /// <summary>Requested amount of a capture, or amount released by a reversal.</summary>
    public decimal Amount { get; set; }

    [MaxLength(2)]
    public string ResponseCode { get; set; } = default!;

    public DateTimeOffset CreatedOn { get; set; }
}
