using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class JorfObservations(JorfConnector connector)
{
    private static readonly IReadOnlyDictionary<string, int> StockCoverage = new Dictionary<string, int>
    {
        ["nominal_decision"] = 1,
    };
    private static readonly IReadOnlyDictionary<string, int> DailyCoverage = new Dictionary<string, int>();

    public string SourceKey => JorfConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(string selector, CancellationToken token,
        JorfStockEdition? stockEdition = null)
    {
        var snapshot = await ReadArchiveAsync(selector, token, stockEdition);
        return BuildSnapshot(snapshot, token);
    }

    internal Task<JorfSnapshot> ReadArchiveAsync(string selector, CancellationToken token,
        JorfStockEdition? stockEdition, bool captureMeasureArticles = false) => selector == "stock"
        ? connector.ReadFullStockAsync(token, stockEdition, captureMeasureArticles)
        : connector.ReadAsync(selector, token, captureMeasureArticles, stockEdition);

    internal static ObservationSnapshot BuildSnapshot(JorfSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.Stock is not null && (snapshot.Texts == 0 || snapshot.Articles == 0))
        {
            throw new InvalidDataException("Le flux JORF n’a fourni aucun document exploitable.");
        }

        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var document = snapshot.Document;
        var archiveDate = ReadDate(document.PublishedAt!);
        var collectedAt = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);
        var version = DocumentVersion(snapshot);
        var observations = new List<Observation>();
        var occurrences = new Dictionary<string, (JorfAct Act, JorfFact Fact)>(StringComparer.Ordinal);
        var received = 0;

        foreach (var act in snapshot.Acts)
        {
            var publishedOn = ReadDate(act.PublishedAt);
            var signedOn = ReadOptionalDate(act.SignedAt);
            foreach (var fact in act.Facts)
            {
                token.ThrowIfCancellationRequested();
                received++;
                if (!occurrences.TryAdd(fact.Id, (act, fact)))
                {
                    if (occurrences[fact.Id] != (act, fact))
                    {
                        throw new InvalidDataException("Deux occurrences JORF portent le même identifiant et des preuves différentes.");
                    }

                    continue;
                }

                var personId = $"jorf:person:{fact.Id}";
                var decisionId = $"jorf:decision:{fact.Id}";
                var evidence = new ObservationEvidence(decisionId, fact.Locator, "official_decision", publishedOn,
                    [act.Url, $"https://www.legifrance.gouv.fr/jorf/article_jo/{fact.ArticleId}"], SourceRecordId: decisionId);
                // The parsed clause supplies the complete name as a single string.
                observations.Add(new PersonObservation(evidence with { ExternalId = personId }, personId, "", fact.PersonName));
                observations.Add(new NominalDecisionObservation(evidence, personId, fact.Kind, act.JorfText,
                    fact.ArticleId, act.Title, fact.Excerpt, publishedOn, signedOn, ReadOptionalDate(fact.EffectiveAt),
                    fact.ContextLocator, fact.ContextExcerpt, fact.GovernmentActSilent,
                    fact.GovernmentActSilent ? act.GovernmentActArticleIds : null, fact.CabinetIssuer));
            }
        }

        return new ObservationSnapshot(JorfConnector.Source,
            new ObservationDocument(document.ExternalId, version, document.Producer, document.Title,
                document.Url, document.License, collectedAt, archiveDate, document.Sha256, snapshot.ProviderUpdatedAt),
            observations, received, Rejected: 0, MinimumCoverage: snapshot.Stock is null ? DailyCoverage : StockCoverage,
            CoverageStart: snapshot.Stock?.Start, CoverageEnd: snapshot.Stock?.End, EditionOrder: snapshot.EditionOrder,
            ReplacedArticles: snapshot.ReplacedArticles?.Select(scope =>
                new NominalArticleScope(scope.TextId, scope.ArticleId, scope.PublishedOn)).ToArray(),
            ReplacedNominalTexts: snapshot.ReplacedTexts?.Select(scope =>
                new NominalTextScope(scope.TextId, scope.PublishedOn)).ToArray(),
            RemovedNominalObjects: snapshot.RemovedNominalObjects);
    }

    internal static string DocumentVersion(JorfSnapshot snapshot)
    {
        var extraction = snapshot.AnalysisVersion ?? (snapshot.MeasureArticles is null ? JorfConnector.ExtractionVersion : 27);
        return FormattableString.Invariant($"rules:{extraction}:{snapshot.Stock?.Selector ?? "daily"}");
    }

    private static DateOnly ReadDate(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? ReadOptionalDate(string? value) => value is null ? null : ReadDate(value);
}
