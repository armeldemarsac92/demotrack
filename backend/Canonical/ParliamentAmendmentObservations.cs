using System.Globalization;
using System.Runtime.CompilerServices;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed record CollectedAmendment(
    ObservationDocument Document, string AmendmentKey, string ProviderId, IReadOnlyList<string> ProviderIds,
    string TextId, string Number, DateOnly? FiledOn,
    string? Status, string RecordUrl, string Locator, IReadOnlyList<CollectedAmendmentAuthor> Authors);

internal sealed record CollectedAmendmentAuthor(string ActorKey, string Role, string Locator, int? ProviderRank);

internal sealed class ParliamentAmendmentObservations(AmendmentsConnector connector)
{
    public async IAsyncEnumerable<CollectedAmendment> ReadAsync(string source, int year,
        [EnumeratorCancellation] CancellationToken token)
    {
        var start = new DateOnly(year, 1, 1);
        var end = new DateOnly(year, 12, 31);
        var (stream, chamber, url) = source switch
        {
            AmendmentsConnector.AssembleeSource => (connector.ReadAssembleeAsync(start, end, token),
                AssembleeConnector.Source, AmendmentsConnector.AssembleeUrl),
            AmendmentsConnector.SenatSource => (connector.ReadSenatAsync(start, end, token),
                SenatConnector.Source, AmendmentsConnector.SenatUrl),
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Source d’amendements inconnue.")
        };

        SourceDocument? rawDocument = null;
        ObservationDocument? document = null;
        await foreach (var amendment in stream.WithCancellation(token))
        {
            if (document is null)
            {
                rawDocument = amendment.Document;
                document = ReadDocument(source, year, url, rawDocument);
            }
            else if (amendment.Document != rawDocument)
            {
                throw new InvalidDataException("Le flux d’amendements mélange plusieurs archives.");
            }

            var amendmentKey = source == AmendmentsConnector.SenatSource
                ? $"{Uri.EscapeDataString(amendment.TextId)}:{Uri.EscapeDataString(amendment.Number)}"
                : amendment.ExternalId;
            var authors = amendment.Signatories.Select(signatory =>
                new CollectedAmendmentAuthor($"{chamber}:person:{signatory.ActorId}", signatory.Role, signatory.Locator,
                    signatory.ProviderRank))
                .ToArray();
            yield return new CollectedAmendment(document, amendmentKey, amendment.ExternalId,
                amendment.ProviderIds ?? [amendment.ExternalId], amendment.TextId, amendment.Number, amendment.Date,
                amendment.Status, amendment.Url, amendment.Locator, authors);
        }
    }

    private static ObservationDocument ReadDocument(string source, int year, string url, SourceDocument rawDocument)
    {
        if (rawDocument.Id != $"{source}:{rawDocument.Sha256}" || rawDocument.Url != url)
        {
            throw new InvalidDataException("L’archive d’amendements ne correspond pas à la source attendue.");
        }

        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (!DateTimeOffset.TryParse(rawDocument.PublishedAt, CultureInfo.InvariantCulture, styles, out var updatedAt))
        {
            throw new InvalidDataException("La date de dernière modification de l’archive d’amendements est absente ou invalide.");
        }

        var scope = year.ToString("D4", CultureInfo.InvariantCulture);
        var edition = updatedAt.ToString("O", CultureInfo.InvariantCulture);
        var version = $"{rawDocument.ExternalId}:{scope}:{edition}";
        if (source == AmendmentsConnector.SenatSource)
        {
            version += ":v2";
        }
        var collectedAt = DateTimeOffset.Parse(rawDocument.CollectedAt, CultureInfo.InvariantCulture, styles);
        return new ObservationDocument($"archive:{source}:{scope}", version,
            rawDocument.Producer, rawDocument.Title, rawDocument.Url, rawDocument.License, collectedAt,
            PublishedOn: null, rawDocument.Sha256, updatedAt);
    }
}
