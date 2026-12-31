using System.ComponentModel.DataAnnotations;

namespace CardVault.Infrastructure.Persistence.Issuer;

public enum IssuerAuthorizationStatus
{
    Approved = 1,
    Declined = 2,
    Voided = 3
}

/// <summary>
/// Stored result of an authorization requested by the switch, or of the void that arrived before it.
/// The id is chosen by the switch, so the primary key is what makes the operation happen once.
/// </summary>
public sealed class IssuerAuthorizationEntity
{
    [Key]
    public Guid Id { get; set; }

    /// <summary>Hash of the request, to detect an id reused with other content. Null when a void arrived first.</summary>
    [MaxLength(64)]
    public string? Fingerprint { get; set; }

    /// <summary>Null for an unknown card token and for a void that arrived first. Same for <see cref="CardId"/>.</summary>
    public Guid? AccountId { get; set; }

    public Guid? CardId { get; set; }

    /// <summary>Set only when the authorization was approved.</summary>
    public Guid? HoldId { get; set; }

    public decimal Amount { get; set; }

    public IssuerAuthorizationStatus Status { get; set; }

    [MaxLength(2)]
    public string ResponseCode { get; set; } = default!;

    public DateTimeOffset CreatedOn { get; set; }

    public DateTimeOffset? VoidedOn { get; set; }
}
