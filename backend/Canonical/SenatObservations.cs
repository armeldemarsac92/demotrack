using System.Globalization;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class SenatObservations(SenatConnector connector, SnapshotStore store)
{
    private static readonly IReadOnlyDictionary<string, int> MinimumCoverage = new Dictionary<string, int>
    {
        ["parliamentary_mandate"] = 1_000,
        ["ministerial_office"] = 0
    };

    internal const string MappingVersion = SenatConnector.SenatorsFile + ":mandates-v6";

    internal async Task<SnapshotResult> ImportAsync(CancellationToken token) =>
        await store.AcceptAsync(Map(await connector.ReadAsync(token, includeCanonicalDetails: true)), token);

    internal static ObservationSnapshot Map(SenatSnapshot snapshot)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var document = snapshot.Document;
        var updated = DateTimeOffset.Parse(document.PublishedAt!, CultureInfo.InvariantCulture).ToUniversalTime();
        var edition = DateOnly.FromDateTime(updated.UtcDateTime);
        var collected = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);
        var observations = new List<Observation>(
            snapshot.Actors.Count + snapshot.Bodies.Count + snapshot.Mandates.Count + snapshot.RejectedTerms.Count
            + snapshot.MinisterialOffices.Count);

        foreach (var actor in snapshot.Actors)
        {
            var key = PersonKey(actor.ExternalId);
            var registration = document.Url == SenatConnector.ExportUrl && IsRosterRecord(actor.ExternalId, actor.Locator)
                ? new PersonRegistration(SenatConnector.Source, actor.ExternalId, IsPrimary: true) : null;
            observations.Add(new PersonObservation(Evidence(key, actor.Locator) with { WithdrawalAliases = [actor.ExternalId] },
                key, actor.GivenName, actor.FamilyName, OfficialId: registration, BirthDate: actor.BirthDate)
            {
                BirthOrigin = registration is null ? null : BirthOrigin(actor.ExternalId, actor.Locator, actor.BirthDate?.Locator)
            });

            if (!string.IsNullOrWhiteSpace(actor.DeclaredProfession) && !string.IsNullOrWhiteSpace(actor.ProfessionLocator))
            {
                var evidence = new ObservationEvidence($"{key}:profession", actor.ProfessionLocator, "declaration", edition,
                    [], SourceRecordId: actor.ExternalId);
                observations.Add(new PositionObservation(evidence, key, OrganizationKey: null, actor.DeclaredProfession,
                    "declared_profession", "unknown"));
            }
        }

        foreach (var body in snapshot.Bodies)
        {
            var key = OrganizationKey(body.ExternalId);
            var kind = body.ExternalId switch
            {
                "senat" => "parliamentary_chamber",
                "bureau" => "parliamentary_bureau",
                _ => "parliamentary_committee"
            };
            observations.Add(new OrganizationObservation(Evidence(key, body.Locator),
                key, body.Name, kind, "public", body.Type, [], [], RegistryAuthority: kind == "parliamentary_chamber"));
        }

        foreach (var mandate in snapshot.Mandates)
            AddPosition(mandate, rejected: false);

        foreach (var term in snapshot.RejectedTerms)
            AddPosition(term, rejected: true);

        foreach (var office in snapshot.MinisterialOffices)
        {
            var key = $"senat:position:{office.ExternalId}:{office.ActorId}";
            var status = office.TemporalConflict ? "unknown" :
                office.EndsAt?.Latest < edition ? "ended" : office.StartsAt?.Value > edition ? "planned" :
                office.Status switch { "ANCIEN" => "ended", "ACTIF" => "observed_current", _ => "unknown" };
            var evidence = Evidence(key, office.Locator) with { SourceRecordId = office.ExternalId, IsPublic = !office.TemporalConflict };
            observations.Add(new PositionObservation(evidence, PersonKey(office.ActorId), OrganizationKey: null,
                office.Title, "ministerial_office", status, office.StartsAt?.Value, office.EndsAt?.Value,
                EffectiveFromPrecision: office.StartsAt?.Precision, EffectiveToPrecision: office.EndsAt?.Precision,
                TemporalConflict: office.TemporalConflict, SourceStatus: office.Status,
                EffectiveFromRaw: office.StartsAt?.Raw, EffectiveToRaw: office.EndsAt?.Raw));
        }

        return new ObservationSnapshot(SenatConnector.Source,
            new ObservationDocument(document.ExternalId, MappingVersion, document.Producer, document.Title,
                document.Url, document.License, collected, edition, document.Sha256, updated),
            observations, snapshot.Received + snapshot.MinisterialOffices.Count + snapshot.UnresolvedMinisterialOffices,
            snapshot.Rejected + snapshot.UnresolvedMinisterialOffices + snapshot.MinisterialOffices.Count(office => office.TemporalConflict),
            MinimumCoverage)
        {
            ReferenceFormat = document.Url == SenatConnector.ExportUrl ? "parliamentary-members-v1" : null
        };

        ObservationEvidence Evidence(string key, string locator) => new(key, locator, "official_record", edition, []);

        void AddPosition(SenatMandate mandate, bool rejected)
        {
            var legacyKey = $"senat:position:{mandate.ExternalId}:{mandate.BodyId}";
            var key = $"{legacyKey}:{mandate.ActorId}";
            var status = rejected ? "unknown" :
                mandate.EndsAt < edition ? "ended" : mandate.StartsAt > edition ? "planned" : "unknown";
            var evidence = Evidence(key, mandate.Locator) with
            {
                IsPublic = !rejected,
                WithdrawalAliases = mandate.Type == "SENAT" ? [legacyKey] : null
            };
            observations.Add(new PositionObservation(evidence, PersonKey(mandate.ActorId), OrganizationKey(mandate.BodyId),
                mandate.Title, "parliamentary_mandate", status, mandate.StartsAt, mandate.EndsAt,
                EffectiveFromPrecision: mandate.StartsAt is null ? null : "day",
                EffectiveToPrecision: mandate.EndsAt is null ? null : "day",
                TemporalConflict: rejected, ElectedAt: mandate.ElectedAt, SourceStatus: mandate.Status));
        }
    }

    private static AttestationOrigin? BirthOrigin(string id, string locator, string? birthLocator) =>
        birthLocator == locator[..^1] + ":sendatnai)" ? new(SenatConnector.Source, id, IsOriginal: true) : null;

    internal static AttestationOrigin? RestoreBirthOrigin(RecordedBirth record) =>
        record.Url == SenatConnector.ExportUrl && record.Authority == SenatConnector.Source
        && record.IsPrimary == true && record.Identifier is { } id && record.ExternalId == PersonKey(id)
        && IsRosterRecord(id, record.Locator) ? BirthOrigin(id, record.Locator, record.BirthLocator) : null;

    private static bool IsRosterRecord(string id, string locator)
    {
        const string prefix = SenatConnector.SenatorsFile + "#L";
        var suffix = $" (sen:{id})";
        return id.Length == 6 && id.All(char.IsAsciiLetterOrDigit)
            && locator.StartsWith(prefix, StringComparison.Ordinal) && locator.EndsWith(suffix, StringComparison.Ordinal)
            && locator.Length > prefix.Length + suffix.Length
            && int.TryParse(locator.AsSpan(prefix.Length, locator.Length - prefix.Length - suffix.Length),
                NumberStyles.None, CultureInfo.InvariantCulture, out var line) && line > 0;
    }

    private static string PersonKey(string externalId) => $"senat:person:{externalId}";

    private static string OrganizationKey(string externalId) => $"senat:org:{externalId}";
}
