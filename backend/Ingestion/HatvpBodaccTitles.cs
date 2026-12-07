namespace Demotrack.Ingestion;

internal static class HatvpBodaccTitles
{
    private static readonly Dictionary<string, string> Titles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["président du ca"] = "Président du conseil d’administration",
        ["président du conseil d'administration"] = "Président du conseil d’administration",
        ["président du conseil d’administration"] = "Président du conseil d’administration",
        ["présidente du ca"] = "Présidente du conseil d’administration",
        ["présidente du conseil d'administration"] = "Présidente du conseil d’administration",
        ["présidente du conseil d’administration"] = "Présidente du conseil d’administration",
        ["président du directoire"] = "Président du directoire",
        ["présidente du directoire"] = "Présidente du directoire",
        ["directeur général"] = "Directeur général",
        ["directrice générale"] = "Directrice générale",
        ["président"] = "Président",
        ["présidente"] = "Présidente"
    };

    public static string[] Eligible => Titles.Keys.ToArray();

    public static string Normalize(string title) => Titles[title.Trim()];
}
