using System.Globalization;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class AssembleeObservations(AssembleeConnector connector, SnapshotStore store)
{
    internal const string MappingVersion = "mandates-only-v1:";

    private static readonly IReadOnlyDictionary<string, int> MinimumCoverage = new Dictionary<string, int>
    {
        ["person"] = 500,
        ["organization"] = 300,
        ["parliamentary_mandate"] = 15_000
    };

    internal async Task<SnapshotResult> ImportAsync(CancellationToken token) =>
        await store.AcceptAsync(Map(await connector.ReadAsync(token)), token);

    internal static ObservationSnapshot Map(AssembleeSnapshot snapshot)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var document = snapshot.Document;
        if (!DateTimeOffset.TryParse(snapshot.VersionUpdatedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var updated))
        {
            throw new InvalidDataException("La date de dernière modification de l’export de l’Assemblée est absente ou invalide.");
        }

        updated = updated.ToUniversalTime();
        var edition = DateOnly.FromDateTime(updated.UtcDateTime);
        var collected = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);
        var observations = new List<Observation>(snapshot.Actors.Count + snapshot.Bodies.Count + snapshot.Mandates.Count);

        foreach (var actor in snapshot.Actors)
        {
            var key = PersonKey(actor.ExternalId);
            observations.Add(new PersonObservation(
                new ObservationEvidence(key, actor.Locator, "official_record", edition, [], SourceRecordId: actor.ExternalId),
                key, actor.GivenName, actor.FamilyName));

            if (!string.IsNullOrWhiteSpace(actor.DeclaredProfession) && !string.IsNullOrWhiteSpace(actor.ProfessionLocator))
            {
                var evidence = new ObservationEvidence($"{key}:profession", actor.ProfessionLocator, "declaration", edition, [],
                    SourceRecordId: actor.ExternalId);
                observations.Add(new PositionObservation(evidence, key, OrganizationKey: null, actor.DeclaredProfession,
                    "declared_profession", "unknown"));
            }
        }

        foreach (var body in snapshot.Bodies)
        {
            var key = OrganizationKey(body.ExternalId);
            var kind = body.Type switch
            {
                "ASSEMBLEE" => "parliamentary_chamber",
                "BUREAU" => "parliamentary_bureau",
                "COMPER" or "COMNL" or "CMP" or "CNPE" or "CNPS" => "parliamentary_committee",
                "GP" => "parliamentary_group",
                _ => "parliamentary_body"
            };
            observations.Add(new OrganizationObservation(
                new ObservationEvidence(key, body.Locator, "official_record", edition, [], SourceRecordId: body.ExternalId),
                key, body.Name, kind, body.Type == "ORGEXTPARL" ? "unknown" : "public", body.Type, [], []));
        }

        foreach (var mandate in snapshot.Mandates)
        {
            var legacyKey = $"assemblee:position:{mandate.ExternalId}:{mandate.BodyId}";
            var status = mandate.EndsAt < edition ? "ended" : mandate.StartsAt > edition ? "planned" : "unknown";
            observations.Add(new PositionObservation(
                new ObservationEvidence($"{legacyKey}:{mandate.ActorId}", mandate.Locator, "official_record", edition, [],
                    SourceRecordId: mandate.ExternalId, WithdrawalAliases: [legacyKey]),
                PersonKey(mandate.ActorId), OrganizationKey(mandate.BodyId), mandate.Title, "parliamentary_mandate",
                status, mandate.StartsAt, mandate.EndsAt,
                EffectiveFromPrecision: mandate.StartsAt is null ? null : "day",
                EffectiveToPrecision: mandate.EndsAt is null ? null : "day",
                SourcePublishedOn: mandate.PublishedAt));
        }

        var editionTimestamp = updated.ToString("O", CultureInfo.InvariantCulture);
        return new ObservationSnapshot(AssembleeConnector.Source,
            new ObservationDocument(document.ExternalId, $"{MappingVersion}{document.Filename}:{editionTimestamp}",
                document.Producer, document.Title, document.Url, document.License, collected, edition, document.Sha256, updated),
            observations, snapshot.Received, snapshot.Rejected, MinimumCoverage);
    }

    private static string PersonKey(string externalId) => $"assemblee:person:{externalId}";

    private static string OrganizationKey(string externalId) => $"assemblee:org:{externalId}";
}
