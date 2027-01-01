using System.Security.Cryptography;
using System.Text;
using CardVault.Application.Services;
using Microsoft.Extensions.Options;

namespace CardVault.Api.Security;

/// <summary>
/// Credential of the switch for the internal issuer API. Only hashes are configured. Two of them allow
/// a rotation without downtime. Without a credential the API accepts nobody.
/// See docs/runbooks/issuer-service-credential.md.
/// </summary>
public sealed class IssuerApiOptions
{
    public const string Section = "IssuerApi";
    public const string AuthenticationScheme = "InternalIssuer";
    public const string Policy = "CanAuthorizeAsSwitch";
    public const string TokenRateLimit = "internal_token";

    public string ClientId { get; set; } = string.Empty;

    /// <summary>SHA-256 of each accepted secret, in hexadecimal. Blank entries are ignored.</summary>
    public List<string> SecretHashes { get; set; } = [];

    public IReadOnlyList<string> ActiveHashes => SecretHashes.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();

    /// <summary>Compares everything in constant time, so the duration does not tell which part was wrong.</summary>
    public bool Accepts(string clientId, string clientSecret)
    {
        var valid = false;
        var provided = Convert.FromHexString(OpenBankingService.HashSecret(clientSecret));
        foreach (var hash in ActiveHashes)
            valid |= CryptographicOperations.FixedTimeEquals(provided, Convert.FromHexString(hash));

        return valid & CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(clientId)), SHA256.HashData(Encoding.UTF8.GetBytes(ClientId)));
    }
}

/// <summary>An incomplete or malformed credential stops the start. The values are never printed.</summary>
public sealed class IssuerApiOptionsValidator : IValidateOptions<IssuerApiOptions>
{
    private const int MaxSecrets = 2;

    public ValidateOptionsResult Validate(string? name, IssuerApiOptions options)
    {
        var hashes = options.ActiveHashes;
        if (string.IsNullOrWhiteSpace(options.ClientId) != (hashes.Count == 0))
            return ValidateOptionsResult.Fail("IssuerApi:ClientId and IssuerApi:SecretHashes must be configured together.");
        if (hashes.Count > MaxSecrets)
            return ValidateOptionsResult.Fail($"IssuerApi:SecretHashes accepts at most {MaxSecrets} values.");
        if (hashes.Any(x => x.Length != 64 || !x.All(char.IsAsciiHexDigit)))
            return ValidateOptionsResult.Fail("Each IssuerApi:SecretHashes value must be a SHA-256 hash of 64 hexadecimal digits.");

        return ValidateOptionsResult.Success;
    }
}
