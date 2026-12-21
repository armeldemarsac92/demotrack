using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class AssembleeObservations(AssembleeConnector connector, SnapshotStore store)
{
    internal const string MappingVersion = "mandates-v7:";

    private static readonly IReadOnlyDictionary<string, int> MinimumCoverage = new Dictionary<string, int>
    {
        ["parliamentary_actor"] = 500,
        ["organization"] = 300,
        ["parliamentary_mandate"] = 15_000,
        ["parliamentary_collaboration"] = 1_600
    };

    private static readonly IReadOnlyDictionary<string, int> ArchiveMinimumCoverage = new Dictionary<string, int>
    {
        ["person"] = 1_500,
        ["organization"] = 5,
        ["position"] = 2_500,
        ["parliamentary_mandate"] = 2_500
    };

    internal static string ArchiveVersion(string filename) => $"{filename}:mandates-v4";

    internal async Task<SnapshotResult> ImportAsync(string source, CancellationToken token)
    {
        var snapshot = source == AssembleeConnector.ArchiveSource
            ? await connector.ReadArchiveAsync(token, includeMinisterialOffices: true)
            : await connector.ReadAsync(token);
        return await store.AcceptAsync(Map(snapshot, source), token);
    }

    internal static ObservationSnapshot Map(AssembleeSnapshot snapshot, string source = AssembleeConnector.Source)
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
        var current = source == AssembleeConnector.Source;
        var official = current ? document.Url == AssembleeConnector.ExportUrl
            : source == AssembleeConnector.ArchiveSource && document.Url == AssembleeConnector.ArchiveUrl;
        var observations = new List<Observation>(snapshot.Actors.Count + snapshot.Bodies.Count + snapshot.Mandates.Count +
            (current ? snapshot.Collaborations.Count * 2 : 0));

        foreach (var actor in snapshot.Actors)
        {
            var key = PersonKey(actor.ExternalId);
            var profileUrl = HatvpDossier(actor.HatvpDossier);
            var registration = official && IsActorRecord(actor.ExternalId, actor.Locator)
                    ? new PersonRegistration(AssembleeConnector.Source, actor.ExternalId, current,
                        profileUrl is null ? null : new FilingReference(HatvpConnector.Source, profileUrl,
                            actor.Locator.Replace(".etatCivil.ident", ".uri_hatvp", StringComparison.Ordinal)))
                    : null;
            observations.Add(new PersonObservation(
                new ObservationEvidence(key, actor.Locator, "official_record", edition, [], SourceRecordId: actor.ExternalId),
                key, actor.GivenName, actor.FamilyName, CoverageKind: current ? "parliamentary_actor" : null,
                OfficialId: registration, BirthDate: actor.BirthDate)
            {
                BirthOrigin = registration is null ? null : BirthOrigin(registration.Identifier, actor.BirthDate?.Locator)
            });

            if (current && !string.IsNullOrWhiteSpace(actor.DeclaredProfession) && !string.IsNullOrWhiteSpace(actor.ProfessionLocator))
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
                "MINISTERE" => "ministry",
                _ => "parliamentary_body"
            };
            var registration = official && body.ExternalId.StartsWith("PO", StringComparison.Ordinal)
                && body.ExternalId.Length > 2 && body.ExternalId[2..].All(char.IsAsciiDigit)
                && body.Locator == $"json/organe/{body.ExternalId}.json#$.organe"
                ? new RegisterEntry(AssembleeConnector.Source, body.ExternalId, current)
                : null;
            observations.Add(new OrganizationObservation(
                new ObservationEvidence(key, body.Locator, "official_record", edition, [], SourceRecordId: body.ExternalId),
                key, body.Name, kind, body.Type == "ORGEXTPARL" ? "unknown" : "public", body.Type, [], [], OfficialId: registration));
        }

        foreach (var mandate in snapshot.Mandates)
        {
            var legacyKey = LegacyMandateKey(mandate.ExternalId, mandate.BodyId);
            var status = mandate.EndsAt < edition ? "ended" : mandate.StartsAt > edition ? "planned" : "unknown";
            observations.Add(new PositionObservation(
                new ObservationEvidence($"{legacyKey}:{mandate.ActorId}", mandate.Locator, "official_record", edition, [],
                    SourceRecordId: mandate.ExternalId, WithdrawalAliases: [legacyKey]),
                PersonKey(mandate.ActorId), OrganizationKey(mandate.BodyId), mandate.Title,
                mandate.Type == "MINISTERE" ? "ministerial_office" : "parliamentary_mandate",
                status, mandate.StartsAt, mandate.EndsAt,
                EffectiveFromPrecision: mandate.StartsAt is null ? null : "day",
                EffectiveToPrecision: mandate.EndsAt is null ? null : "day",
                SourcePublishedOn: mandate.PublishedAt));
        }

        string version;
        if (current)
        {
            var editionTimestamp = updated.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            AppendCollaborations(snapshot, edition, editionTimestamp, observations);
            version = $"{MappingVersion}{document.Filename}:{editionTimestamp}";
        }
        else
        {
            version = ArchiveVersion(document.Filename);
        }

        return new ObservationSnapshot(source,
            new ObservationDocument(document.ExternalId, version,
                document.Producer, document.Title, document.Url, document.License, collected, edition, document.Sha256, updated),
            observations, snapshot.Received, snapshot.Rejected, current ? MinimumCoverage : ArchiveMinimumCoverage);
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
        var document = snapshot.Document;
        var legacyDocumentV5 = document.Id + ":mandates-v5";
        var legacyDocumentV4 = document.Id + ":mandates-v4";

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
            var legacyMandateKey = LegacyMandateKey(mandateId, bodyId);
            var employerMandateKey = $"{legacyMandateKey}:{actorId}";
            var chamberKey = OrganizationKey(bodyId);
            var mention = CollaborationHash(document.Id, document.Sha256, editionTimestamp, row.Locator);
            var personKey = $"assemblee:collaboration-person:{mention}";
            var positionKey = $"assemblee:collaboration-position:{mention}";
            var member = $"assemblee:collaboration-withdrawal:{CollaborationHash(actorId,
                row.GivenName.Normalize(NormalizationForm.FormC).ToUpperInvariant(),
                row.FamilyName.Normalize(NormalizationForm.FormC).ToUpperInvariant())}";
            string[] legacyMemberAliases = [LegacyCollaborationId(legacyDocumentV4, row.Locator), LegacyCollaborationId(document.Id, row.Locator)];
            var evidence = new ObservationEvidence(personKey, row.Locator, "official_record", edition, [],
                SourceRecordId: LegacyCollaborationId(legacyDocumentV5, row.Locator),
                WithdrawalAliases: [actorId, employerKey, mandateId, employerMandateKey, legacyMandateKey, bodyId, chamberKey,
                    legacyDocumentV5, legacyDocumentV4, document.Id],
                WithdrawalGroup: $"assemblee:collaborations:{actorId}", WithdrawalMember: member,
                MemberAliases: [positionKey, .. legacyMemberAliases]);
            observations.Add(new PersonObservation(evidence, personKey, row.GivenName, row.FamilyName,
                MentionPositionKey: positionKey));

            var positionEvidence = evidence with { ExternalId = positionKey, MemberAliases = [personKey, .. legacyMemberAliases] };
            var status = row.StartsAt is null || row.EndsAt is null ? "unknown"
                : row.EndsAt < edition ? "ended" : row.StartsAt > edition ? "planned" : "unknown";
            observations.Add(new PositionObservation(positionEvidence, personKey, chamberKey,
                "Collaboration parlementaire", "parliamentary_collaboration", status, row.StartsAt, row.EndsAt,
                EffectiveFromPrecision: row.StartsAt is null ? null : "day",
                EffectiveToPrecision: row.EndsAt is null ? null : "day",
                EmployerPersonKey: employerKey, EmployerPositionKey: employerMandateKey));
        }
    }

    private static string LegacyCollaborationId(string documentId, string locator) =>
        $"assemblee:collaboration:{CollaborationHash(documentId, locator)}";

    private static string CollaborationHash(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

    private static string? HatvpDossier(string? url)
    {
        const string prefix = "https://www.hatvp.fr/pages_nominatives/";
        if (url is null || !url.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        var slug = Uri.UnescapeDataString(url[prefix.Length..].TrimEnd('/'));
        return slug.Length == 0 ? null : prefix + Uri.EscapeDataString(slug);
    }

    private static bool IsActorRecord(string id, string locator) =>
        locator == $"json/acteur/{id}.json#$.acteur.etatCivil.ident"
        && id.Length > 2 && id.StartsWith("PA", StringComparison.Ordinal) && id[2..].All(char.IsAsciiDigit);

    // Both editions cite the same actor register. Historical actors without a
    // current mandate still have their own original civil status record.
    private static AttestationOrigin? BirthOrigin(string id, string? locator) =>
        locator == $"json/acteur/{id}.json#$.acteur.etatCivil.infoNaissance.dateNais"
            ? new(AssembleeConnector.Source, id, IsOriginal: true) : null;

    internal static AttestationOrigin? RestoreBirthOrigin(RecordedBirth record)
    {
        var current = record.Source == AssembleeConnector.Source;
        if (record.Authority != AssembleeConnector.Source || record.Identifier is not { } id
            || record.IsPrimary != current || record.ExternalId != PersonKey(id) || !IsActorRecord(id, record.Locator)
            || record.Url != (current ? AssembleeConnector.ExportUrl : AssembleeConnector.ArchiveUrl))
            return null;
        return BirthOrigin(id, record.BirthLocator);
    }

    private static string PersonKey(string externalId) => $"assemblee:person:{externalId}";

    private static string OrganizationKey(string externalId) => $"assemblee:org:{externalId}";

    private static string LegacyMandateKey(string mandateId, string bodyId) => $"assemblee:position:{mandateId}:{bodyId}";
}
