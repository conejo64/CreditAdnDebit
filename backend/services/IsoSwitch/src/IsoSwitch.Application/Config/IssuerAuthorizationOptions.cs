using System.Globalization;

namespace IsoSwitch.Application.Config;

/// <summary>Authorization of the cards CardVault issues, on the <c>CARDVAULT</c> route.</summary>
public sealed class IssuerAuthorizationOptions
{
    public const string Section = "IssuerAuthorization";

    /// <summary>While off, new purchases are declined; pending work and existing holds are still served.</summary>
    public bool Enabled { get; set; }

    /// <summary>Root of CardVault, without <c>/api/internal</c>.</summary>
    public string? BaseUrl { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }

    /// <summary>File holding the client secret. It is read again for every token, so it can be rotated.</summary>
    public string? ClientSecretPath { get; set; }

    /// <summary>BINs CardVault issues. They are never sent to a connector, whatever the routing rules say.</summary>
    public int[] OwnBins { get; set; } = [];

    /// <summary>Covers the token, the connection and the answer of one call to CardVault.</summary>
    public int RequestTimeoutMs { get; set; } = 2000;

    /// <summary>When an unanswered authorization is voided, counted from the moment it is stored.</summary>
    public int VoidDeadlineMs { get; set; } = 10000;

    /// <summary>
    /// A longer BIN that starts with an own BIN is the same card. A shorter one may be, and an own card
    /// must never reach a connector, so it counts as own too.
    /// </summary>
    public bool IsOwnBin(int bin)
    {
        var value = bin.ToString(CultureInfo.InvariantCulture);
        return OwnBinTexts.Any(own => value.StartsWith(own, StringComparison.Ordinal) || own.StartsWith(value, StringComparison.Ordinal));
    }

    /// <summary>Whether a PAN or track 2, with or without separators, belongs to an own BIN.</summary>
    public bool IsOwnNumber(string? panOrTrack)
    {
        if (string.IsNullOrWhiteSpace(panOrTrack)) return false;
        var digits = string.Concat(panOrTrack.Where(char.IsAsciiDigit));
        return OwnBinTexts.Any(own => digits.StartsWith(own, StringComparison.Ordinal));
    }

    private IEnumerable<string> OwnBinTexts => OwnBins.Select(own => own.ToString(CultureInfo.InvariantCulture));

    public string ReadClientSecret() =>
        string.IsNullOrWhiteSpace(ClientSecretPath) ? ClientSecret ?? "" : File.ReadAllText(ClientSecretPath).Trim();
}
