using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal sealed class IleDeFranceCouncillorObservations(IHttpClientFactory clients, TimeProvider clock) : ISnapshotReader
{
    public const string Source = "idf-regional-councillors";
    private const string Dataset = "liste-des-conseillers-regionaux";
    private const string DatasetUrl = "https://data.iledefrance.fr/explore/dataset/" + Dataset + "/";
    private const string ApiUrl = "https://data.iledefrance.fr/api/explore/v2.1/catalog/datasets/" + Dataset;
    private const string Fields = "id,mandature,prenom,nom,date_debut_mandat,fonction_executif";
    private const int MaximumRecords = 1_000;
    private const string CouncilKey = Source + ":org:conseil-regional";

    public const string MappingVersion = "json-export-v3";

    private static readonly AttestationOrigin CouncilOrigin = new("region:11", Dataset, IsOriginal: true);

    internal static RecoveredOrganizationIdentifier? RestoreCouncil(RecordedOrganizationIdentifier row) =>
        row.Url == DatasetUrl && row.DocumentKey == Dataset && row.Entity == CouncilKey && row.ExternalId == CouncilKey
        && row.Locator == "Notice du jeu de données" && row.OrganizationKind == "regional_council"
        && row.AssertionKind == "official_record" && !row.RegistryAuthority && row.Scope.Length == 0
        && row.RegistryIdentifiers is ["insee:region:11"] ? new(CouncilOrigin) : null;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        // Request the whole ordered export in one response and reject a result that reaches the request limit.
        var exportUrl = FormattableString.Invariant(
            $"{ApiUrl}/exports/json?select={Fields}&order_by=id&limit={MaximumRecords + 1}");
        var content = await client.GetByteArrayAsync(exportUrl, cancellationToken);
        var rows = JsonSerializer.Deserialize<CouncillorRow[]>(content);
        if (rows is null || rows.Length is 0 or > MaximumRecords)
        {
            throw new InvalidDataException("Le répertoire des conseillers régionaux est vide ou dépasse la limite de collecte.");
        }

        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var collectedAt = clock.GetUtcNow();
        var observedOn = DateOnly.FromDateTime(collectedAt.UtcDateTime);
        var observations = new List<Observation>(1 + rows.Length * 3)
        {
            new OrganizationObservation(
                new ObservationEvidence(CouncilKey, "Notice du jeu de données", "official_record", observedOn, [DatasetUrl]),
                CouncilKey, "Conseil régional d’Île-de-France", "regional_council", "public", null, [], ["insee:region:11"])
            {
                IdentifierOrigin = CouncilOrigin
            }
        };

        int? previousId = null;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row?.Id is not { } id || id <= previousId ||
                string.IsNullOrWhiteSpace(row.Term) || string.IsNullOrWhiteSpace(row.GivenName) ||
                string.IsNullOrWhiteSpace(row.FamilyName) ||
                !DateOnly.TryParseExact(row.MandateStart, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var mandateStart))
            {
                throw new InvalidDataException("Le répertoire des conseillers régionaux contient une ligne invalide ou dupliquée.");
            }

            previousId = id;
            var sourceRecordId = id.ToString(CultureInfo.InvariantCulture);
            var term = row.Term.Trim();
            // The directory's technical row ID is scoped to the published term.
            var personKey = $"{Source}:person:{Uri.EscapeDataString(term)}:{sourceRecordId}";
            var evidence = new ObservationEvidence(personKey, $"Mandature {term}, id={sourceRecordId}",
                "official_record", observedOn, [$"{ApiUrl}/records?where=id%3D{sourceRecordId}&select={Fields}&limit=1"],
                SourceRecordId: personKey);

            observations.Add(new PersonObservation(evidence, personKey, row.GivenName.Trim(), row.FamilyName.Trim()));
            observations.Add(new PositionObservation(evidence with { ExternalId = personKey + ":mandate", ObservedOn = observedOn },
                personKey, CouncilKey, "Conseiller régional", "elected_mandate", mandateStart > observedOn ? "planned" : "unknown", mandateStart,
                EffectiveFromPrecision: "day", EffectiveFromRaw: row.MandateStart,
                Mandate: mandateStart <= observedOn ? new(MandateBasis.Exercise, "regional_councillor", ["insee:region:11"]) : null));

            if (!string.IsNullOrWhiteSpace(row.ExecutiveRole))
            {
                observations.Add(new PositionObservation(evidence with { ExternalId = personKey + ":executive" },
                    personKey, CouncilKey, row.ExecutiveRole.Trim(), "documented_position", "unknown"));
            }
        }

        var digest = Convert.ToHexStringLower(SHA256.HashData(content));
        return new ObservationSnapshot(Source,
            new ObservationDocument(Dataset, MappingVersion, "Région Île-de-France",
                "Liste des conseillers régionaux", DatasetUrl, "Licence ouverte 2.0", collectedAt, null,
                digest)
            { PublicKey = $"{Source}:{digest}" },
            observations, rows.Length, 0,
            new Dictionary<string, int> { ["person"] = 1, ["organization"] = 1, ["elected_mandate"] = 1 })
        { TrackDocumentCorrections = true, RetainPositionHistory = true };
    }

    private sealed record CouncillorRow(
        [property: JsonPropertyName("id")] int? Id,
        [property: JsonPropertyName("mandature")] string? Term,
        [property: JsonPropertyName("prenom")] string? GivenName,
        [property: JsonPropertyName("nom")] string? FamilyName,
        [property: JsonPropertyName("date_debut_mandat")] string? MandateStart,
        [property: JsonPropertyName("fonction_executif")] string? ExecutiveRole);
}
