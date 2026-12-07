using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class AssembleeObservations(AssembleeConnector connector) : ISourceConnector
{
    public string SourceKey => AssembleeConnector.Source;

    // The qualified AMO20 export contains 657 actors, 400 bodies, 19,396 mandates and 2,101 collaborations.
    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        Normalize(await connector.ReadAsync(cancellationToken), SourceKey, new Dictionary<string, int>
        {
            ["parliamentary_actor"] = 500,
            ["organization"] = 300,
            ["parliamentary_mandate"] = 15_000,
            ["parliamentary_collaboration"] = 1_600
        });

    internal static ObservationSnapshot Normalize(AssembleeSnapshot snapshot, string source,
        IReadOnlyDictionary<string, int> minimumCoverage)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var document = snapshot.Document;
        if (!DateTimeOffset.TryParse(snapshot.VersionUpdatedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var updated))
        {
            throw new InvalidDataException("La date de dernière modification de l’export de l’Assemblée est absente ou invalide.");
        }

        updated = updated.ToUniversalTime();
        var edition = DateOnly.FromDateTime(updated.UtcDateTime);
        var collected = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);
        var current = source == AssembleeConnector.Source;
        var observations = new List<Observation>(snapshot.Actors.Count + snapshot.Bodies.Count + snapshot.Mandates.Count +
            (current ? snapshot.Collaborations.Count * 2 : 0));

        foreach (var actor in snapshot.Actors)
        {
            var key = PersonKey(actor.ExternalId);
            observations.Add(new PersonObservation(
                new ObservationEvidence(key, actor.Locator, "official_record", edition, [], SourceRecordId: actor.ExternalId),
                key, actor.GivenName, actor.FamilyName));

            if (current &&
                actor.DeclaredProfession is { } profession && actor.ProfessionLocator is { } locator)
            {
                var evidence = new ObservationEvidence($"{key}:profession", locator, "declaration", edition, [],
                    SourceRecordId: actor.ExternalId);
                observations.Add(new PositionObservation(evidence, key, OrganizationKey: null, profession,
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
            var key = MandateKey(mandate.ExternalId, mandate.BodyId, mandate.ActorId);
            var status = mandate.EndsAt < edition ? "ended" : mandate.StartsAt > edition ? "planned" : "unknown";
            observations.Add(new PositionObservation(
                new ObservationEvidence(key, mandate.Locator, "official_record", edition, [],
                    SourceRecordId: mandate.ExternalId),
                PersonKey(mandate.ActorId), OrganizationKey(mandate.BodyId), mandate.Title, "parliamentary_mandate",
                status, mandate.StartsAt, mandate.EndsAt, SourcePublishedOn: mandate.PublishedAt));
        }

        var mappingVersion = "mandates-v2";
        if (current)
        {
            var editionTimestamp = updated.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            mappingVersion = $"mandates-v4:{editionTimestamp}";
            AppendCollaborations(snapshot, edition, editionTimestamp, observations);
        }

        return new ObservationSnapshot(source,
            new ObservationDocument(document.ExternalId, $"{document.Filename}:{mappingVersion}", document.Producer, document.Title,
                document.Url, document.License, collected, edition, document.Sha256, updated),
            observations, snapshot.Received, snapshot.Rejected, minimumCoverage);
    }

    private static void AppendCollaborations(AssembleeSnapshot snapshot, DateOnly edition, string editionTimestamp,
        List<Observation> observations)
    {
        var actors = snapshot.Actors.Select(actor => actor.ExternalId).ToHashSet(StringComparer.Ordinal);
        var chambers = snapshot.Bodies.Where(body => body.Type == "ASSEMBLEE")
            .Select(body => body.ExternalId).ToHashSet(StringComparer.Ordinal);
        var mandates = snapshot.Mandates.Where(mandate => mandate.Type == "ASSEMBLEE")
            .Select(mandate => (mandate.ActorId, mandate.ExternalId, mandate.BodyId)).ToHashSet();
        var locators = new HashSet<string>(StringComparer.Ordinal);
        var documentId = snapshot.Document.Id;
        var latestLegacyDocumentId = documentId + ":mandates-v5";
        string[] legacyDocumentIds = [latestLegacyDocumentId, documentId + ":mandates-v4", documentId];
        var legacyObservationKeys = legacyDocumentIds.Select(id => new ObservationWithdrawalKey("observation", id)).ToArray();

        foreach (var row in snapshot.Collaborations)
        {
            var (actorId, mandateId, bodyId) = (row.ActorId, row.MandateId, row.BodyId);
            if (!actors.Contains(actorId) || !chambers.Contains(bodyId) || !mandates.Contains((actorId, mandateId, bodyId)))
            {
                throw new InvalidDataException("Une collaboration de l’Assemblée référence un mandat de député absent de la photographie.");
            }

            if (!locators.Add(row.Locator))
            {
                throw new InvalidDataException("Deux collaborations de l’Assemblée partagent un même localisateur.");
            }

            var employerKey = PersonKey(actorId);
            var employerMandateKey = MandateKey(mandateId, bodyId, actorId);
            var chamberKey = OrganizationKey(bodyId);
            var mention = CollaborationHash(documentId, snapshot.Document.Sha256, editionTimestamp, row.Locator);
            var personKey = $"assemblee:collaboration-person:{mention}";
            var positionKey = $"assemblee:collaboration-position:{mention}";
            var withdrawalId = $"assemblee:collaboration-withdrawal:{CollaborationHash(actorId,
                row.GivenName.Normalize(NormalizationForm.FormC).ToUpperInvariant(),
                row.FamilyName.Normalize(NormalizationForm.FormC).ToUpperInvariant())}";
            ObservationWithdrawalKey[] rowKeys =
            [
                new("observation", actorId), new("observation", employerKey),
                new("observation", mandateId), new("observation", employerMandateKey),
                new("observation", $"assemblee:position:{mandateId}:{bodyId}"),
                new("observation", bodyId), new("observation", chamberKey),
                .. legacyObservationKeys,
                .. legacyDocumentIds.Select(id => new ObservationWithdrawalKey("observation", LegacyCollaborationId(id, row.Locator)))
            ];
            var evidence = new ObservationEvidence(personKey, row.Locator, "official_record", edition, [],
                SourceRecordId: LegacyCollaborationId(latestLegacyDocumentId, row.Locator),
                WithdrawalKeys: [.. rowKeys, new("observation", withdrawalId)],
                WithdrawalGroup: $"assemblee:collaborations:{actorId}", WithdrawalGroupMember: withdrawalId);
            observations.Add(new PersonObservation(evidence, personKey, row.GivenName, row.FamilyName));

            var positionEvidence = evidence with
            {
                ExternalId = positionKey,
                WithdrawalKeys = [.. rowKeys, new("observation", personKey),
                    new("observation", withdrawalId, CarryForward: true)]
            };
            var status = row.StartsAt is null || row.EndsAt is null ? "unknown"
                : row.EndsAt < edition ? "ended" : row.StartsAt > edition ? "planned" : "unknown";
            observations.Add(new PositionObservation(positionEvidence, personKey, chamberKey,
                "Collaboration parlementaire", "parliamentary_collaboration", status, row.StartsAt, row.EndsAt,
                EffectiveFromPrecision: row.StartsAt is null ? null : "day",
                EffectiveToPrecision: row.EndsAt is null ? null : "day",
                EffectiveFromRaw: row.StartsAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EffectiveToRaw: row.EndsAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EmployerPersonKey: employerKey, EmployerPositionKey: employerMandateKey));
        }
    }

    private static string LegacyCollaborationId(string documentId, string locator) =>
        $"assemblee:collaboration:{CollaborationHash(documentId, locator)}";

    private static string CollaborationHash(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

    private static string PersonKey(string externalId) => $"assemblee:person:{externalId}";

    private static string OrganizationKey(string externalId) => $"assemblee:org:{externalId}";

    private static string MandateKey(string mandateId, string bodyId, string actorId) =>
        $"assemblee:position:{mandateId}:{bodyId}:{actorId}";
}

internal sealed class AssembleeArchiveObservations(AssembleeConnector connector) : ISourceConnector
{
    public string SourceKey => AssembleeConnector.ArchiveSource;

    // The qualified AMO30 export contains 1,921 actors and 3,277 mandates across five chambers.
    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        AssembleeObservations.Normalize(await connector.ReadArchiveAsync(cancellationToken), SourceKey,
            new Dictionary<string, int> { ["person"] = 1_500, ["organization"] = 5, ["position"] = 2_500 });
}
