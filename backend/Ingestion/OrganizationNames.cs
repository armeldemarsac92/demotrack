using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal static partial class OrganizationNames
{
    internal static string WithoutAcronym(string name) => OrganizationAcronym().Replace(name.Trim(), "");

    [GeneratedRegex(@"(?: \([A-Z0-9][A-Z0-9/-]{1,14}\)| - [A-Z0-9][A-Z0-9/-]{1,14})\z", RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationAcronym();
}
