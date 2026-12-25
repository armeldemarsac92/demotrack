using System.Security.Cryptography;
using System.Text;

namespace Demotrack.Ingestion;

internal enum OrganizationExtent { Unspecified, Subdivision, Whole }

// Kept separate from registry evidence. A public contact is not an identifier.
internal sealed record OrganizationPresence(AttestationOrigin Origin, OrganizationExtent Extent,
    OrganizationSite[] Websites, OrganizationAddress? Address);

internal sealed record OrganizationSite(string Host, bool IsHomepage)
{
    // Common variants are candidates. A path or another host never proves the same homepage.
    internal string Key => "site:" + (Host.StartsWith("www.", StringComparison.Ordinal) ? Host[4..] : Host);

    internal static OrganizationSite? From(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsWhiteSpace) || value.Contains('\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.HostNameType != UriHostNameType.Dns)
            return null;

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (!host.Contains('.') || host.Contains("..", StringComparison.Ordinal) || uri.IsLoopback)
            return null;

        // Only the publicly declared host and the scope survive parsing.
        var homepage = uri.Scheme == "https" && uri.AbsolutePath == "/" &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            !value.Split('/').Any(segment => segment is "." or ".." || segment.Contains('%'));
        return new OrganizationSite(host, homepage);
    }
}

internal sealed record OrganizationAddress
{
    internal string Fingerprint { get; }

    private OrganizationAddress(string fingerprint) => Fingerprint = fingerprint;

    // The adapter must check permission and supply a physical address only.
    // Keep an equality key. The source document and locator remain the proof.
    internal static OrganizationAddress? From(string? street, string? postalCode, string? city, string? countryCode)
    {
        if (countryCode is not { Length: 2 } || !countryCode.All(char.IsAsciiLetter) ||
            string.IsNullOrWhiteSpace(street) || string.IsNullOrWhiteSpace(postalCode) || string.IsNullOrWhiteSpace(city))
            return null;

        var road = ObservationNames.Normalize(street);
        var code = ObservationNames.Normalize(postalCode);
        var locality = ObservationNames.Normalize(city);
        if (road.Length == 0 || !char.IsAsciiDigit(road[0]) || !road.Any(char.IsLetter) ||
            code.Length == 0 || !locality.Any(char.IsLetter))
            return null;

        var value = string.Join('\n', "physical-address-v1", countryCode.ToUpperInvariant(), code, locality, road);
        return new OrganizationAddress(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value))));
    }
}
