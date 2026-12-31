using IsoSwitch.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Options;

namespace IsoSwitch.Tests.Security;

/// <summary>Unsafe or incomplete issuer authorization settings stop IsoSwitch.Api before it accepts traffic.</summary>
public class IssuerAuthorizationStartupTests
{
    private static readonly string Secret = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    private static void Start(string environment, params (string Key, string Value)[] changes)
    {
        var settings = new Dictionary<string, string>
        {
            ["Enabled"] = "true", ["BaseUrl"] = "https://cardvault.example", ["ClientId"] = "switch",
            ["ClientSecret"] = Secret, ["OwnBins:0"] = "453957"
        };
        foreach (var (key, value) in changes) settings[key] = value;

        using var factory = new IsoSwitchWebApplicationFactory().WithWebHostBuilder(b =>
        {
            b.UseEnvironment(environment);
            foreach (var (key, value) in settings) b.UseSetting($"IssuerAuthorization:{key}", value);
        });
        Assert.NotNull(factory.CreateClient());
    }

    [Theory]
    [InlineData("Production", "https://cardvault.example")]
    [InlineData("Development", "http://localhost:5101")]
    public void Complete_settings_start(string environment, string baseUrl) => Start(environment, ("BaseUrl", baseUrl));

    [Fact]
    public void Feature_off_starts_without_settings() => Start("Production",
        ("Enabled", "false"), ("BaseUrl", ""), ("ClientId", ""), ("ClientSecret", ""), ("OwnBins:0", ""));

    [Theory]
    [InlineData("BaseUrl", "", "BaseUrl")]
    [InlineData("BaseUrl", "http://cardvault.example", "HTTPS")]
    [InlineData("BaseUrl", "http://localhost:5101", "HTTPS")]
    [InlineData("BaseUrl", "cardvault", "HTTPS")]
    [InlineData("ClientId", " ", "ClientId")]
    [InlineData("ClientSecret", "", "ClientSecret")]
    [InlineData("ClientSecret", "short", "ClientSecret")]
    [InlineData("OwnBins:0", "-1", "OwnBins")]
    [InlineData("RequestTimeoutMs", "0", "RequestTimeoutMs")]
    [InlineData("VoidDeadlineMs", "2000", "VoidDeadlineMs")]
    [InlineData("ClientSecretPath", "/run/secrets/other", "ClientSecretPath")]
    public void Unsafe_settings_do_not_start(string key, string value, string expected)
    {
        var ex = Assert.Throws<OptionsValidationException>(() => Start("Production", (key, value)));
        Assert.Contains("IssuerAuthorization:", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData("BaseUrl", "http://cardvault.example")]
    [InlineData("VoidDeadlineMs", "1000")]
    public void Address_and_times_are_checked_while_off(string key, string value) =>
        Assert.Throws<OptionsValidationException>(() => Start("Production", ("Enabled", "false"), (key, value)));

    [Fact]
    public void Own_bins_are_mandatory_to_turn_it_on()
    {
        using var factory = new IsoSwitchWebApplicationFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("IssuerAuthorization:Enabled", "true");
            b.UseSetting("IssuerAuthorization:BaseUrl", "https://cardvault.example");
            b.UseSetting("IssuerAuthorization:ClientId", "switch");
            b.UseSetting("IssuerAuthorization:ClientSecret", Secret);
        });
        Assert.Contains("OwnBins", Assert.Throws<OptionsValidationException>(() => factory.CreateClient()).Message);
    }

    [Fact]
    public void Secret_can_come_from_a_mounted_file()
    {
        var path = Path.GetTempFileName();
        try
        {
            var file = ("ClientSecretPath", path);
            Assert.Throws<OptionsValidationException>(() => Start("Production", ("ClientSecret", ""), file));
            File.WriteAllText(path, Secret + "\n");
            Start("Production", ("ClientSecret", ""), file);
        }
        finally
        {
            File.Delete(path);
        }
        Assert.Throws<OptionsValidationException>(() => Start("Production", ("ClientSecret", ""), ("ClientSecretPath", path)));
    }
}
