using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

// These anchors describe what an edition identifies. A career entry is a
// location on a person's notice, while an appointment publication identifies
// one decision and can be corrected even when its holder or assignment changes.
internal enum BiographyEpisodeAnchor { ManifestPosition, CareerEntry, AppointmentPublication }

internal sealed record BiographyPublicationMapping(string Source, string CollectionUrl, BiographyEpisodeAnchor Anchor)
{
    internal bool HolderMayChange => Anchor == BiographyEpisodeAnchor.AppointmentPublication;

    internal bool SamePublication(BiographyFact former, BiographyFact current) => former.PersonKey == current.PersonKey ||
        HolderMayChange && former.PersonKey.StartsWith(current.PersonKey + ":holder:", StringComparison.Ordinal);

    internal bool SameEpisode(BiographyFact former, BiographyFact current) => Anchor == BiographyEpisodeAnchor.AppointmentPublication ||
        former.Locator == current.Locator;

    internal bool Corrects(BiographyFact former, BiographyFact current) => Anchor switch
    {
        BiographyEpisodeAnchor.CareerEntry => former.Sha256 != current.Sha256 && SameEpisode(former, current) &&
            former.SameFunction(current),
        BiographyEpisodeAnchor.AppointmentPublication => current.Start is not null,
        _ => false
    };

    // The appointment adapter admits only explicitly cited effective days.
    internal DateOnly? ActivationDate(BiographyFact fact) => Anchor == BiographyEpisodeAnchor.AppointmentPublication &&
        fact.Start is { Length: 10 } ? Day(fact.Start) : null;
}

internal static class BiographyPublication
{
    internal static async Task<SnapshotResult> PublishAsync(NpgsqlConnection db, NpgsqlTransaction tx, BiographyPublicationMapping mapping, string fingerprint,
        int received, List<BiographyFact> facts, string[] gone, DateTimeOffset collectedAt, DateOnly currentDay, CancellationToken token)
    {
        var source = mapping.Source;
        var (batch, revision) = await BiographyPublicationRepository.ReadLatestBatchAsync(db, tx, source, token);
        var history = await BiographyPublicationRepository.PreviousFactsAsync(db, tx, source, batch, facts.Select(f => f.PersonKey).Distinct().ToArray(), token);
        var previous = history.Where(p => p.BatchId == batch && p.WasPublic).ToArray();
        // A short reading cannot erase a former function. Reuse an old key only when
        // the notice, the holder, and an attested episode identify it unambiguously.
        List<BiographyFact> merged = [.. facts];
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < merged.Count; i++)
        {
            var fact = merged[i];
            var samePublication = history.Where(p => mapping.SamePublication(p, fact) && !used.Contains(p.RoleKey))
                .DistinctBy(p => p.RoleKey).ToArray();
            var holder = ObservationNames.Normalize(fact.GivenName + " " + fact.FamilyName);
            var sameNotice = samePublication.Where(p => ObservationNames.Normalize(p.GivenName + " " + p.FamilyName) == holder).ToArray();
            if (mapping.HolderMayChange && samePublication.Length != 0)
            {
                // A single appointment supersedes all earlier holders of this publication,
                // even when a correction restores the very first one.
                used.UnionWith(samePublication.Select(p => p.RoleKey));
                if (sameNotice.Length == 0)
                {
                    if (samePublication.Any(p => p.Sha256 == fact.Sha256))
                        return new(null, revision, "preserved-current-edition", 0);
                    var holderSuffix = ":holder:" + Digest(fact.GivenName + " " + fact.FamilyName)[..24];
                    merged[i] = fact with { PersonKey = fact.PersonKey + holderSuffix, RoleKey = fact.RoleKey + holderSuffix };
                    continue;
                }
            }
            var matching = sameNotice.Where(p => p.SameFunction(fact) && p.Start == fact.Start && p.End == fact.End)
                .ToArray();
            if (matching.Length == 0 && !mapping.HolderMayChange &&
                sameNotice.Any(p => mapping.SameEpisode(p, fact) && p.SameFunction(fact) &&
                    (LessPrecise(fact.Start, p.Start) || LessPrecise(fact.End, p.End))))
            {
                // Keep the earlier proof alongside the precise date that it attests.
                merged.RemoveAt(i--);
                continue;
            }
            if (matching.Length == 0)
                matching = sameNotice.Where(p => mapping.Corrects(p, fact)).ToArray();
            if (matching is not [var former])
                continue;
            var sameEmployer = ObservationNames.Normalize(former.Organization) == ObservationNames.Normalize(fact.Organization);
            var sameAttestedEpisode = sameEmployer && fact.Sha256 == former.Sha256 && fact.SameFunction(former) &&
                fact.Start == former.Start && fact.End == former.End;
            merged[i] = fact with
            {
                PersonKey = former.PersonKey,
                RoleKey = former.RoleKey,
                OrganizationKey = sameEmployer ? former.OrganizationKey : fact.OrganizationKey,
                Kind = fact.Kind == "documented_position" && former.Kind != "parliamentary_mandate_summary" && sameEmployer && ObservationNames.Normalize(former.Title) == ObservationNames.Normalize(fact.Title)
                    ? former.Kind : fact.Kind,
                Sector = sameEmployer && fact.Sector == "unknown" ? former.Sector : fact.Sector,
                OrganizationType = sameEmployer ? former.OrganizationType ?? fact.OrganizationType : fact.OrganizationType,
                RoleAliases = former.RoleAliases.Append(fact.RoleKey).Distinct().ToArray(),
                PersonAliases = former.PersonAliases,
                OrganizationAliases = former.OrganizationAliases.Append(former.OrganizationKey).Distinct().ToArray(),
                DocumentAliases = former.DocumentAliases.Concat(fact.DocumentAliases).Distinct().ToArray(),
                PriorObservationId = sameAttestedEpisode ? former.PriorObservationId : null,
                PriorAttestationDigest = fact.Attestation is null && sameAttestedEpisode ? former.PriorAttestationDigest : null
            };
            used.Add(former.RoleKey);
        }
        merged.AddRange(previous.Where(p => !used.Contains(p.RoleKey) && !merged.Any(f => f.RoleKey == p.RoleKey) &&
            !gone.Contains(p.Url, StringComparer.Ordinal)));
        if (merged.Count == 0)
            return new(null, revision, "unchanged", 0);

        // If a notice with the same stable identity now names somebody else, keep the
        // edition pending. An identical display name elsewhere never supplies a key.
        if (merged.GroupBy(f => f.PersonKey).Any(g => g.Select(f => (f.GivenName, f.FamilyName)).Distinct().Count() > 1))
            return new(null, revision, "preserved-current-edition", 0);
        var rows = merged.DistinctBy(f => f.RoleKey).OrderBy(f => f.RoleKey, StringComparer.Ordinal).ToArray();
        var observations = new List<Observation>();
        var links = new Dictionary<string, long>(StringComparer.Ordinal);
        ObservationEvidence Evidence(BiographyFact f, string key, string locator, string[] aliases) =>
            new(key, locator, "official_record", Day(f.Observed), [],
                Capture: f.Capture, WithdrawalAliases: aliases.Distinct(StringComparer.Ordinal).ToArray(),
                DocumentAliases: f.DocumentAliases.Distinct(StringComparer.Ordinal).ToArray());
        foreach (var group in rows.GroupBy(f => f.PersonKey))
        {
            var person = group.OrderByDescending(f => f.DocumentId).First();
            observations.Add(new PersonObservation(Evidence(person, person.PersonKey, person.PersonLocator, person.PersonAliases),
                person.PersonKey, person.GivenName, person.FamilyName));
            links.Add(person.PersonKey, person.DocumentId);
        }
        foreach (var group in rows.GroupBy(f => f.OrganizationKey))
        {
            var employer = group.OrderByDescending(f => f.DocumentId).First();
            observations.Add(new OrganizationObservation(Evidence(employer, employer.OrganizationKey, employer.OrganizationLocator, employer.OrganizationAliases),
                employer.OrganizationKey, employer.Organization, "documented_organization", employer.Sector, employer.OrganizationType, [], []));
            links.Add(employer.OrganizationKey, employer.DocumentId);
        }
        foreach (var role in rows)
        {
            // Only a renewed, authorized reading can activate a previously planned appointment.
            var planned = role.PriorTemporalStatus == "planned" || mapping.ActivationDate(role) > currentDay;
            var lastDay = Day(role.End);
            lastDay = Precision(role.End) switch
            {
                "year" => lastDay!.Value.AddMonths(11).AddDays(30),
                "month" => lastDay!.Value.AddDays(DateTime.DaysInMonth(lastDay.Value.Year, lastDay.Value.Month) - 1),
                _ => lastDay
            };
            var status = planned ? "planned" : lastDay <= currentDay ? "ended" : "unknown";
            observations.Add(new PositionObservation(Evidence(role, role.RoleKey, role.Locator,
                [.. role.RoleAliases, role.PersonKey, role.OrganizationKey, .. role.PersonAliases, .. role.OrganizationAliases]), role.PersonKey,
                role.OrganizationKey, role.Title, role.Kind, status, Day(role.Start), Day(role.End),
                EffectiveFromPrecision: Precision(role.Start), EffectiveToPrecision: Precision(role.End), SourcePublishedOn: Day(role.Published),
                EffectiveFromRaw: role.Start, EffectiveToRaw: role.End));
            links.Add(role.RoleKey, role.DocumentId);
        }
        var version = BiographyNotices.CaptureVersion + ":" + Digest(new
        {
            Rows = rows.Select(r => new
            {
                r.RoleKey,
                r.DocumentId,
                r.Start,
                r.End,
                r.Title,
                r.Organization,
                r.OrganizationKey,
                r.Kind,
                r.Sector,
                Attestation = r.Attestation is null ? r.PriorAttestationDigest : AttestationDigest(r.Attestation)
            }),
            Status = observations.OfType<PositionObservation>().Select(p => p.TemporalStatus)
        });
        var manifest = new ObservationDocument(source + ":collection", version, "Demotrack", "Collection de notices biographiques",
            mapping.CollectionUrl,
            "Attribution selon chaque notice", collectedAt, null, fingerprint);
        var snapshot = new ObservationSnapshot(source, manifest, observations, received, 0, new Dictionary<string, int>())
        { TrackDocumentCorrections = true };
        var result = await SnapshotStore.AcceptAsync(db, tx, snapshot, "", batch is null ? null : revision, token);
        if (result is not { Outcome: "accepted", BatchId: { } accepted })
            return result;

        await BiographyPublicationRepository.SaveEvidenceAsync(db, tx, accepted, rows, links, token);
        return result;
    }

    private static bool LessPrecise(string? incoming, string? prior) =>
        prior is not null && (incoming is null || prior.StartsWith(incoming + "-", StringComparison.Ordinal));

    internal static string? AttestationDigest(BiographyOrganizationAttestation? attestation) => attestation?.IsEligible() != true ? null :
        Digest(new
        {
            attestation!.Siren,
            Supports = attestation.Sources.OrderBy(p => p.Document.Id, StringComparer.Ordinal).Select(p => new
            {
                Document = p.Document with { CollectedAt = "" },
                p.Locator,
                p.Nature,
                p.RecordUrl,
                p.ObservedOrganizationOn,
                p.VerifiedFactsJson,
                p.Support
            })
        });
}
