using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class HatvpMobilityOpinionObservations
{
    public const string Source = HatvpMobilityOpinionConnector.Source;
    internal const int MappingVersion = 42;
    private static readonly IReadOnlyDictionary<string, int> NoMinimumCoverage = new Dictionary<string, int>();

    public static bool IsCandidate(EthicsOpinionObservation opinion)
    {
        var evidence = opinion.Evidence;
        return (opinion.Category is "Reconversion professionnelle (agent)" or "Reconversion professionnelle (resp.)" or
                "Création / reprise d'entreprise") &&
            evidence.IsPublic && evidence.Document?.Url == EthicsConnector.CatalogueUrl &&
            evidence.References.Contains(opinion.ReferenceUrl, StringComparer.Ordinal) &&
            Uri.TryCreate(opinion.ReferenceUrl, UriKind.Absolute, out var url) &&
            HatvpMobilityOpinionConnector.IsOfficialPdf(url) &&
            evidence.ExternalId == $"{EthicsConnector.Source}:{opinion.Number}:{Hash(url.AbsoluteUri)}";
    }

    internal static ObservationSnapshot BuildSnapshot(EthicsOpinionObservation opinion, HatvpMobilityOpinion unavailable)
    {
        var scope = opinion.Evidence.ExternalId;
        var documentKey = $"{Source}:{scope}";
        var catalogue = opinion.Evidence.Document!;
        var document = new ObservationDocument(documentKey, "unavailable", catalogue.Producer,
            $"Avis de mobilité HATVP n° {opinion.Number}", opinion.ReferenceUrl, catalogue.License,
            unavailable.CollectedAt, PublishedOn: null, unavailable.Sha256);

        return new ObservationSnapshot(Source, document, [], 0, 0, NoMinimumCoverage, PublicationScope: scope);
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
