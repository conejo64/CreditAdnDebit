using IsoSwitch.Application.Config;
using Microsoft.Extensions.Options;

namespace IsoSwitch.Api.Security;

/// <summary>
/// Stops startup when issuer authorization is unsafe or incomplete. The address and the times are
/// checked while the feature is off too, because pending voids and existing holds still use them.
/// </summary>
public sealed class IssuerAuthorizationOptionsValidator(IHostEnvironment env) : IValidateOptions<IssuerAuthorizationOptions>
{
    private const int MinimumSecretLength = 32;

    public ValidateOptionsResult Validate(string? name, IssuerAuthorizationOptions options)
    {
        var errors = new List<string>();
        void Check(bool valid, string error) { if (!valid) errors.Add($"{IssuerAuthorizationOptions.Section}:{error}"); }

        Check(options.RequestTimeoutMs > 0, "RequestTimeoutMs must be above zero.");
        Check(options.VoidDeadlineMs > options.RequestTimeoutMs, "VoidDeadlineMs must be longer than RequestTimeoutMs.");
        Check(options.OwnBins.All(bin => bin > 0), "OwnBins must hold positive BINs.");
        Check(string.IsNullOrWhiteSpace(options.ClientSecret) || string.IsNullOrWhiteSpace(options.ClientSecretPath),
            "ClientSecret and ClientSecretPath cannot both be set.");

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            Check(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var url) &&
                  (url.Scheme == Uri.UriSchemeHttps || (env.IsDevelopment() && url.Scheme == Uri.UriSchemeHttp)),
                "BaseUrl must be an absolute HTTPS address (HTTP is accepted only in Development).");

        if (options.Enabled)
        {
            Check(!string.IsNullOrWhiteSpace(options.BaseUrl), "BaseUrl is required when the feature is on.");
            Check(!string.IsNullOrWhiteSpace(options.ClientId), "ClientId is required when the feature is on.");
            Check(options.OwnBins.Length > 0, "OwnBins is required when the feature is on.");
            Check(HasSecret(options), $"ClientSecret or a readable ClientSecretPath with at least {MinimumSecretLength} characters is required when the feature is on.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static bool HasSecret(IssuerAuthorizationOptions options)
    {
        try
        {
            return options.ReadClientSecret().Length >= MinimumSecretLength;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
