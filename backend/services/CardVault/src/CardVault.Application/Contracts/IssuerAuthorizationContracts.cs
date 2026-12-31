using System.ComponentModel.DataAnnotations;

namespace CardVault.Application.Contracts;

/// <summary>
/// Authorization asked by the switch. A class, not a record: a record prints every property,
/// and this one carries the card token.
/// </summary>
public sealed class IssuerAuthorizationRequest
{
    [Required, RegularExpression("[!-~]{1,64}")]
    public string CardToken { get; init; } = default!;

    [Required, RegularExpression("[0-9]{6,8}")]
    public string Bin { get; init; } = default!;

    [MoneyAmount]
    public decimal Amount { get; init; }

    [Required, RegularExpression("[0-9]{4}")]
    public string Mcc { get; init; } = default!;

    [Required, RegularExpression("[A-Za-z0-9]{2,3}")]
    public string CountryCode { get; init; } = default!;

    [RegularExpression("[ -~]{0,32}")]
    public string? MerchantId { get; init; }

    [RegularExpression("[ -~]{0,32}")]
    public string? TerminalId { get; init; }

    [Required, RegularExpression("[0-9]{1,6}")]
    public string Stan { get; init; } = default!;
}

public sealed record IssuerCaptureRequest
{
    [MoneyAmount]
    public decimal Amount { get; init; }

    [Required, RegularExpression("[0-9]{1,6}")]
    public string Stan { get; init; } = default!;
}

public sealed record IssuerDecision(string Decision, string ResponseCode)
{
    public const string Approved = "APPROVED";
    public const string Declined = "DECLINED";
}

public sealed record IssuerReversalDecision(string Decision, string ResponseCode, decimal ReleasedAmount);

public sealed record IssuerVoidResult(string Status);

/// <summary>An operation id was already used for something else.</summary>
public sealed class IssuerOperationConflictException() : Exception("The operation id was already used with other content.");

/// <summary>Above zero and with at most two decimals.</summary>
public sealed class MoneyAmountAttribute() : ValidationAttribute("The field {0} must be above zero and have at most two decimals.")
{
    public override bool IsValid(object? value) => value is decimal amount && amount > 0m && decimal.Round(amount, 2) == amount;
}

/// <summary>A class, not a record, for the same reason as <see cref="IssuerAuthorizationRequest"/>.</summary>
public sealed class InternalTokenRequest
{
    [Required, StringLength(256)]
    public string ClientId { get; init; } = default!;

    [Required, StringLength(256)]
    public string ClientSecret { get; init; } = default!;
}

/// <summary>A class, not a record: it carries a token.</summary>
public sealed class InternalTokenResponse(string accessToken, int expiresIn)
{
    public string AccessToken { get; } = accessToken;

    /// <summary>Seconds.</summary>
    public int ExpiresIn { get; } = expiresIn;
}
