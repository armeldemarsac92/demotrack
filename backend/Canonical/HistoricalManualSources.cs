namespace Demotrack.Canonical;

internal static class HistoricalManualSources
{
    public const string Biographies = "biographies";
    public const string DocumentedTransitions = "documented-transitions";
    public const string Wikidata = "wikidata";

    public static bool Contains(string source) => source is Biographies or DocumentedTransitions or Wikidata;
}
