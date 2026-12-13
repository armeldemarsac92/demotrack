using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class SenatObservations(SenatConnector connector) : ISourceConnector
{
    public string SourceKey => SenatConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var snapshot = await connector.ReadAsync(cancellationToken, includeProfessions: true);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var document = snapshot.Document;
        var updated = DateTimeOffset.Parse(document.PublishedAt!, CultureInfo.InvariantCulture);
        var edition = DateOnly.FromDateTime(updated.UtcDateTime);
        var collected = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);
        var observations = new List<Observation>(
            snapshot.Actors.Count + snapshot.Bodies.Count + snapshot.Mandates.Count + snapshot.RejectedTerms.Count);

        foreach (var actor in snapshot.Actors)
        {
            var id = $"senat:person:{actor.ExternalId}";
            observations.Add(new PersonObservation(Evidence(id, actor.Locator), id, actor.GivenName, actor.FamilyName));

            if (actor.DeclaredProfession is { } profession && actor.ProfessionLocator is { } locator)
            {
                var evidence = new ObservationEvidence($"{id}:profession", locator, "declaration", edition, [],
                    SourceRecordId: actor.ExternalId);
                observations.Add(new PositionObservation(evidence, id, OrganizationKey: null, profession,
                    "declared_profession", "unknown"));
            }
        }

        foreach (var body in snapshot.Bodies)
        {
            var id = $"senat:org:{body.ExternalId}";
            var kind = body.ExternalId switch
            {
                "senat" => "parliamentary_chamber",
                "bureau" => "parliamentary_bureau",
                _ => "parliamentary_committee"
            };
            observations.Add(new OrganizationObservation(Evidence(id, body.Locator), id, body.Name, kind,
                "public", body.Type, [], []));
        }

        foreach (var mandate in snapshot.Mandates)
            AddPosition(mandate, rejected: false);

        foreach (var term in snapshot.RejectedTerms)
            AddPosition(term, rejected: true);

        return new ObservationSnapshot(SourceKey,
            new ObservationDocument(document.ExternalId, $"{document.Filename}:mandates-v3", document.Producer, document.Title,
                document.Url, document.License, collected, edition, document.Sha256, updated),
            observations, snapshot.Received, snapshot.Rejected,
            new Dictionary<string, int> { ["position"] = 1_000 });

        ObservationEvidence Evidence(string id, string locator) => new(id, locator, "official_record", edition, []);

        void AddPosition(SenatMandate mandate, bool rejected)
        {
            var shortId = $"senat:position:{mandate.ExternalId}:{mandate.BodyId}";
            var id = $"{shortId}:{mandate.ActorId}";
            var status = rejected ? "unknown" :
                mandate.EndsAt < edition ? "ended" : mandate.StartsAt > edition ? "planned" : "unknown";
            var evidence = Evidence(id, mandate.Locator) with
            {
                IsPublic = !rejected,
                WithdrawalKeys = mandate.Type == "SENAT" ? [new("observation", shortId)] : null
            };
            observations.Add(new PositionObservation(evidence,
                $"senat:person:{mandate.ActorId}", $"senat:org:{mandate.BodyId}", mandate.Title,
                "parliamentary_mandate", status, mandate.StartsAt, mandate.EndsAt, TemporalConflict: rejected));
        }
    }
}
