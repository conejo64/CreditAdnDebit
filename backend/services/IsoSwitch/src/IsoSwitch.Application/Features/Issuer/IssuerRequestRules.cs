using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using IsoSwitch.Application.Features.Transactions.Commands.AuthorizeTransaction;
using IsoSwitch.Application.Features.Transactions.Commands.CaptureTransaction;
using IsoSwitch.Application.Features.Transactions.Commands.ReversalTransaction;
using IsoSwitch.Infrastructure.Persistence.Transactions;

namespace IsoSwitch.Application.Features.Issuer;

/// <summary>Input rules of the issuer route (design D11) and the fingerprint that tells repeated requests apart.</summary>
internal static class IssuerRequestRules
{
    private const decimal MaxAmount = 9_999_999_999.99m; // ISO 8583 field 4 holds 12 digits.

    public static Guid? TryParseKey(string? key) =>
        Guid.TryParseExact(key?.Trim(), "D", out var id) && id != Guid.Empty ? id : null;

    public static Guid ParseKey(string? key) =>
        TryParseKey(key) ?? throw IssuerRequestException.Invalid("Idempotency-Key must be a non-empty UUID.");

    public static void Validate(AuthorizeTransactionCommand request)
    {
        ValidateMoney(request.TraceId, request.Amount, request.Currency, request.Stan);
        RejectSecrets(request.Pan, request.Track2, request.PinBlock, request.EmvTlv);

        // Digits only would be a PAN sent in the wrong field.
        Require(HasValue(request.CardToken) && !request.CardToken!.Trim().All(char.IsAsciiDigit), "cardToken must be a vault token.");
        Require(IsDigits(request.Mcc, 4), "mcc must have four digits.");
        Require(IsCountry(request.CountryCode), "countryCode must be an ISO 3166-1 two-letter code.");
        Require(HasValue(request.MerchantId) && HasValue(request.TerminalId), "merchantId and terminalId are required.");
    }

    public static void Validate(CaptureTransactionCommand request)
    {
        ValidateMoney(request.TraceId, request.Amount, request.Currency, request.Stan);
        RejectSecrets(request.Pan, request.Track2, request.PinBlock, request.EmvTlv);
    }

    public static void Validate(ReversalTransactionCommand request)
    {
        RejectSecrets(request.PinBlock, request.EmvTlv);
        Require(!HasValue(request.Currency) || Currency(request.Currency) == "840", "currency must be US dollars (840 or USD).");
    }

    public static string Fingerprint(AuthorizeTransactionCommand request) => Hash(
        IssuerOperationTypes.Authorize, request.TraceId, request.Bin, Canonical(request.Amount), Currency(request.Currency),
        Trim(request.MerchantId), Trim(request.TerminalId), Trim(request.Stan), Trim(request.Mcc), Country(request.CountryCode));

    public static string Fingerprint(CaptureTransactionCommand request) => Hash(
        IssuerOperationTypes.Capture, request.TraceId, request.OriginalTraceId, request.Bin, Canonical(request.Amount),
        Currency(request.Currency), Trim(request.MerchantId), Trim(request.TerminalId), Trim(request.Stan));

    public static string Fingerprint(ReversalTransactionCommand request) => Hash(
        IssuerOperationTypes.Reversal, request.OriginalTraceId);

    public static string? Trim(string? value) => value?.Trim();
    public static string? Country(string? value) => value?.Trim().ToUpperInvariant();

    /// <summary>Field 4 as the other routes store it: minor units without padding.</summary>
    public static string MinorUnits(decimal amount) => ((long)(amount * 100)).ToString(CultureInfo.InvariantCulture);

    private static void ValidateMoney(string? traceId, decimal amount, string? currency, string? stan)
    {
        Require(HasValue(traceId), "traceId is required.");
        Require(amount is > 0 and <= MaxAmount && decimal.Round(amount, 2) == amount, "amount must be above zero with at most two decimals.");
        Require(Currency(currency) == "840", "currency must be US dollars (840 or USD).");
        Require(IsDigits(stan, 6), "stan must have six digits.");
    }

    private static void RejectSecrets(params string?[] values) =>
        Require(!values.Any(HasValue), "PAN, track data, PIN block and EMV data are not accepted for own cards.");

    private static bool IsDigits(string? value, int length) =>
        value?.Trim() is { } digits && digits.Length == length && digits.All(char.IsAsciiDigit);

    // CardVault compares the country as text: any other format would slip past a country block.
    private static bool IsCountry(string? value) => value?.Trim() is { Length: 2 } country && country.All(char.IsAsciiLetter);
    private static bool HasValue(string? value) => !string.IsNullOrWhiteSpace(value);

    private static string? Currency(string? value) =>
        value?.Trim().ToUpperInvariant() is "840" or "USD" ? "840" : value;

    // 25.5 and 25.50 are the same amount.
    private static string Canonical(decimal amount) => amount.ToString("0.############################", CultureInfo.InvariantCulture);

    private static string Hash(params object?[] content) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(content)));

    private static void Require(bool valid, string message)
    {
        if (!valid) throw IssuerRequestException.Invalid(message);
    }
}
