using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

// A manifest identifies positions, a career notice identifies the person,
// and an appointment publication identifies one decision.
internal enum BiographyEpisodeAnchor { ManifestPosition, CareerEntry, AppointmentPublication }

internal sealed record BiographyPublicationMapping(string Source, string CollectionUrl, BiographyEpisodeAnchor Anchor)
{
    internal bool HolderMayChange => Anchor == BiographyEpisodeAnchor.AppointmentPublication;

    internal bool SamePublication(BiographyFact former, BiographyFact current) => former.PersonKey == current.PersonKey ||
        HolderMayChange && former.PersonKey.StartsWith(current.PersonKey + ":holder:", StringComparison.Ordinal);

    internal bool IdentifiesPosition(BiographyFact former, BiographyFact current) =>
        HolderMayChange && current.Start is not null ||
        Anchor == BiographyEpisodeAnchor.ManifestPosition && former.RoleKey == current.RoleKey;

    // The appointment adapter admits only explicitly cited effective days.
    internal DateOnly? ActivationDate(BiographyFact fact) => Anchor == BiographyEpisodeAnchor.AppointmentPublication &&
        fact.Start is { Length: 10 } ? Day(fact.Start) : null;
}

internal sealed record BiographyCorrection(long DocumentId, string Sha256, PositionCorrection Correction, long? RelationId = null);

internal static class BiographyPublication
{
    internal static async Task<SnapshotResult> PublishAsync(NpgsqlConnection db, NpgsqlTransaction tx, BiographyPublicationMapping mapping, string fingerprint,
        int received, List<BiographyFact> facts, string[] gone, DateTimeOffset collectedAt, DateOnly currentDay, CancellationToken token,
        BiographyCorrection[]? corrections = null, string correctionFingerprint = "", long[]? suspended = null)
    {
        var source = mapping.Source;
        var (batch, revision) = await BiographyPublicationRepository.ReadLatestBatchAsync(db, tx, source, token);
        var history = await BiographyPublicationRepository.PreviousFactsAsync(db, tx, source, batch, facts.Select(f => f.PersonKey).Distinct().ToArray(), token);
        if (suspended is not null)
            history = history.Where(p => p.OriginId is not { } id || !suspended.Contains(id)).ToArray();
        var repository = new PositionHistoryRepository(db, tx, token);
        var recorded = await repository.ReadCorrectionsAsync(source);
        var changes = await ConfirmCorrectionsAsync(repository, source, facts, history, recorded, corrections ?? [], correctionFingerprint);
        var allChanges = changes.Concat(recorded).ToArray();
        var invalidated = allChanges.Select(c => c.ObsoleteKey).ToHashSet(StringComparer.Ordinal);
        var replacements = allChanges.Select(c => c.ReplacementKey).Except(invalidated).ToHashSet(StringComparer.Ordinal);
        if (invalidated.Count != 0)
        {
            // Apply the same decision to incoming and retained spellings. Only the
            // exact replacement may legitimately differ in typography alone.
            var obsolete = history.Where(p => invalidated.Contains(p.RoleKey)).ToArray();
            bool Superseded(BiographyFact f) => invalidated.Contains(f.RoleKey) || !replacements.Contains(f.RoleKey) &&
                obsolete.Any(p => p.PersonKey == f.PersonKey &&
                ObservationNames.Normalize(p.GivenName + " " + p.FamilyName) == ObservationNames.Normalize(f.GivenName + " " + f.FamilyName) &&
                p.SameFunction(f) && p.Start == f.Start && p.End == f.End);
            facts.RemoveAll(Superseded);
            history = history.Where(p => !Superseded(p)).ToArray();
        }
        // A short reading cannot erase a former function. Reuse an old key only when
        // the notice, the holder, and an attested episode identify it unambiguously.
        var previous = history.Where(p => p.BatchId == batch && p.WasPublic).ToArray();
        List<BiographyFact> merged = [.. facts];
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < merged.Count; i++)
        {
            var fact = merged[i];
            if (replacements.Contains(fact.RoleKey))
                continue;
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
            var matching = sameNotice.Where(p => p.SameFunction(fact) && p.Start == fact.Start && p.End == fact.End &&
                (mapping.Anchor != BiographyEpisodeAnchor.ManifestPosition || mapping.IdentifiesPosition(p, fact)))
                .ToArray();
            if (matching.Length == 0 && !mapping.HolderMayChange &&
                sameNotice.Any(p => p.SameFunction(fact) && mapping.IdentifiesPosition(p, fact) &&
                    PositionAdmission.Covers(p.Start, fact.Start) && PositionAdmission.Covers(p.End, fact.End)))
            {
                // Keep the earlier proof alongside the precise date that it attests.
                merged.RemoveAt(i--);
                continue;
            }
            if (matching.Length == 0)
                matching = sameNotice.Where(p => mapping.IdentifiesPosition(p, fact)).ToArray();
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
        // Retained exercises can restore their original participants through position_history.
        // A new exercise needs its own participant proofs in this batch, including when
        // an elliptical correction inherits the employer from an earlier edition.
        foreach (var group in rows.GroupBy(f => f.PersonKey))
        {
            var person = group.OrderBy(f => f.OriginId is not null).ThenByDescending(f => f.DocumentId).First();
            observations.Add(new PersonObservation(Evidence(person, person.PersonKey, person.PersonLocator, person.PersonAliases),
                person.PersonKey, person.GivenName, person.FamilyName));
            links.Add(person.PersonKey, person.DocumentId);
        }
        foreach (var group in rows.GroupBy(f => f.OrganizationKey))
        {
            var employer = group.OrderBy(f => f.OriginId is not null).ThenByDescending(f => f.OrganizationDocumentId ?? f.DocumentId).First();
            if (employer.OrganizationDocumentId is { } original && original != employer.DocumentId)
                employer = employer with { DocumentId = original, DocumentAliases = employer.OrganizationDocumentAliases, Capture = null };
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
        var active = allChanges.Distinct().Where(c => rows.Any(r => r.RoleKey == c.ReplacementKey && r.Sha256 == c.DocumentSha256))
            .OrderBy(c => c.ReplacementKey, StringComparer.Ordinal).ThenBy(c => c.Reference, StringComparer.Ordinal).ToArray();
        if (active.Length != 0)
            version += ":" + Digest(active);
        var manifest = new ObservationDocument(source + ":collection", version, "Demotrack", "Collection de notices biographiques",
            mapping.CollectionUrl,
            "Attribution selon chaque notice", collectedAt, null, fingerprint);
        var snapshot = new ObservationSnapshot(source, manifest, observations, received, 0, new Dictionary<string, int>())
        { TrackDocumentCorrections = true };
        snapshot = PositionCorrections.BindWithdrawals(snapshot, allChanges);
        var result = await SnapshotStore.AcceptAsync(db, tx, snapshot, "", batch is null ? null : revision, token);
        if (result is not { Outcome: "accepted", BatchId: { } accepted })
            return result;

        await BiographyPublicationRepository.SaveEvidenceAsync(db, tx, accepted, rows, links, token);
        await repository.SaveAsync(accepted, null, changes, rows.Select(r => r.OriginId).OfType<long>().ToArray());
        foreach (var correction in corrections ?? [])
            if (correction.RelationId is { } relation && changes.Contains(correction.Correction))
                await PositionRelationRepository.LinkAsync(db, tx, accepted, correction.Correction.ReplacementKey, relation, token);
        return result;
    }

    private static async Task<PositionCorrection[]> ConfirmCorrectionsAsync(PositionHistoryRepository repository, string source,
        List<BiographyFact> facts, BiographyFact[] history, PositionCorrection[] recorded, BiographyCorrection[] corrections,
        string configurationFingerprint)
    {
        var changes = new List<PositionCorrection>();
        var blocked = new HashSet<(long Document, string Key)>();
        foreach (var candidate in corrections)
        {
            var correction = candidate.Correction;
            var edition = facts.Where(f => f.DocumentId == candidate.DocumentId).ToArray();
            var received = edition.Select(f => f.RoleKey).ToHashSet(StringComparer.Ordinal);
            var ambiguous = corrections.Any(other => other != candidate &&
                (other.Correction.ObsoleteKey == correction.ObsoleteKey || other.Correction.ReplacementKey == correction.ReplacementKey));
            var reason = PositionCorrections.InvalidReason(source, candidate.Sha256, correction, received, ambiguous);
            // The target may have been withdrawn. Its key still restricts any replacement.
            var former = history.FirstOrDefault(p => p.RoleKey == correction.ObsoleteKey);
            var replacements = edition.Where(p => p.RoleKey == correction.ReplacementKey && p.Sha256 == correction.DocumentSha256).ToArray();
            if (reason is null)
            {
                if (former is null)
                    reason = "obsolete-not-found";
                else if (replacements is not [var current] || former.PersonKey != current.PersonKey ||
                    former.GivenName != current.GivenName || former.FamilyName != current.FamilyName ||
                    facts.Any(p => p.RoleKey == former.RoleKey))
                    reason = "incompatible-exercise";
                else if (recorded.Any(c => c.ObsoleteKey == correction.ReplacementKey ||
                    c.ObsoleteKey == correction.ObsoleteKey && c.ReplacementKey != correction.ReplacementKey))
                    reason = "superseded-correction";
                else if (candidate.RelationId is not null && former.Organization == current.Organization)
                {
                    // A correction limited to the exercise does not attest its employer again.
                    facts[facts.IndexOf(current)] = current with
                    {
                        OrganizationLocator = former.OrganizationLocator,
                        OrganizationDocumentId = former.OrganizationDocumentId ?? former.DocumentId,
                        OrganizationDocumentAliases = former.OrganizationDocumentAliases
                    };
                }
            }
            await repository.RecordReviewAsync(candidate.DocumentId, correction, configurationFingerprint,
                former?.OriginId ?? former?.PriorObservationId, reason, candidate.RelationId);
            if (reason is null)
                changes.Add(correction);
            else
                blocked.Add((candidate.DocumentId, correction.ReplacementKey));
        }
        facts.RemoveAll(f => blocked.Contains((f.DocumentId, f.RoleKey)));
        return changes.OrderBy(c => c.ReplacementKey, StringComparer.Ordinal).ToArray();
    }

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
