using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class BercyBiographyObservations(BercyBiographyConnector connector, TimeProvider clock) : ISourceConnector
{
    public string SourceKey => BercyBiographyConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken token)
    {
        var collectedAt = clock.GetUtcNow();
        var collection = await connector.ReadAsync(token);
        return CanonicalBiographyObservations.Build(SourceKey, collection, collectedAt, BercyBiographyConnector.Producer,
            "Collection des communiqués vérifiables dans le flux RSS de nominations", BercyBiographyConnector.Index.AbsoluteUri,
            license: "", token);
    }
}

internal static class CanonicalBiographyObservations
{
    public static bool IsSource(string source) =>
        source is EcologieBiographyConnector.Source or BercyBiographyConnector.Source;

    public static ObservationSnapshot Build(string source, BiographyCollection collection, DateTimeOffset collectedAt,
        string producer, string title, string url, string license, CancellationToken token,
        ObservationDocument? collectionDocument = null)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var profiles = collection.Profiles.OrderBy(profile => profile.Id, StringComparer.Ordinal).ToArray();
        var observations = new List<Observation>();
        foreach (var profile in profiles)
        {
            token.ThrowIfCancellationRequested();
            ReadProfile(source, profile, observations);
        }

        if (collectionDocument is null)
        {
            var sourceDigest = Digest(new
            {
                collection.IndexSha256, collection.Received,
                Notices = profiles.Select(profile => new
                {
                    profile.Document.ExternalId, profile.Document.Url, Sha256 = EvidenceSha256(profile)
                })
            });
            var projectionDigest = Digest(observations.OrderBy(observation => observation.Evidence.ExternalId, StringComparer.Ordinal)
                .Select(observation => (object)(observation with
                {
                    Evidence = observation.Evidence with { Document = observation.Evidence.Document! with { CollectedAt = default } }
                })));
            collectionDocument = new ObservationDocument($"{source}:collection", $"biography-snapshot-v2:{projectionDigest}",
                producer, title, url, license, collectedAt, PublishedOn: null, sourceDigest);
        }

        // The readers check bounded, complete indices. Only Bercy guarantees continuity of the eligible cohort.
        var coverage = source == BercyBiographyConnector.Source
            ? new Dictionary<string, int> { ["person"] = 1 }
            : new Dictionary<string, int>();
        return new ObservationSnapshot(source, collectionDocument, observations, collection.Received, Rejected: 0, coverage);
    }

    private static void ReadProfile(string source, BiographyProfile profile, List<Observation> observations)
    {
        var sourceDocument = profile.Document;
        var collectedAt = DateTimeOffset.Parse(sourceDocument.CollectedAt, CultureInfo.InvariantCulture);
        var publication = ReadDate(sourceDocument.PublishedAt);
        var editorialDate = ReadDate(profile.UpdatedAt) ?? publication;
        var hash = EvidenceSha256(profile);
        var version = "biography-document-v1:" + Digest(new
        {
            hash, profile.UpdatedAt, sourceDocument.PublishedAt, sourceDocument.Title, sourceDocument.Producer,
            sourceDocument.Url, sourceDocument.License
        });
        var document = new ObservationDocument(sourceDocument.ExternalId, version, sourceDocument.Producer,
            sourceDocument.Title, sourceDocument.Url, sourceDocument.License, collectedAt, publication, hash);
        var personKey = $"biographies:person:{profile.Id}";
        var pressRelease = source == BercyBiographyConnector.Source;
        var identityLocator = pressRelease && profile.IdentityLocator == "Titre de la notice"
            ? $"RSS, item {sourceDocument.ExternalId}, title" : profile.IdentityLocator;
        string[] references = pressRelease ? [BercyBiographyConnector.Index.AbsoluteUri] : [];
        observations.Add(new PersonObservation(new ObservationEvidence(personKey, identityLocator, "official_record",
            editorialDate, references, Document: document), personKey, profile.GivenName, profile.FamilyName));

        var positions = profile.PlannedPosition is { } upcoming ? [upcoming] : profile.Positions;
        var rolePrefix = $"biographies:position:{profile.Id}:";
        var personWithdrawal = new ObservationWithdrawalKey("observation", personKey);

        // A notice can describe the same organization in roles whose documented sectors differ.
        foreach (var organization in positions.GroupBy(position => position.OrganizationId, StringComparer.Ordinal))
        {
            var sectors = organization.GroupBy(position => position.Sector, StringComparer.Ordinal).ToArray();
            foreach (var sector in sectors)
            {
                var organizationKey = $"biographies:org:{profile.Id}:{organization.Key}";
                if (sectors.Length > 1)
                    organizationKey += $":sector:{sector.Key}";

                var first = sector.First();
                if (!sector.All(position => string.Equals(position.OrganizationName, first.OrganizationName, StringComparison.OrdinalIgnoreCase) &&
                    position.OrganizationType == first.OrganizationType))
                {
                    throw new InvalidDataException("Une notice biographique attribue des descriptions contradictoires au même organisme.");
                }

                var isPlanned = profile.PlannedPosition is not null;
                ObservationEvidence Evidence(string id, BiographyPosition position) =>
                    new(id, pressRelease ? $"RSS, item {sourceDocument.ExternalId}, content:encoded, {position.Locator}" : position.Locator,
                        "official_record", editorialDate, references, IsPublic: !isPlanned,
                        WithdrawalKeys: [personWithdrawal], Document: document);

                var acronyms = sector.Where(position => position.OrganizationAcronym is not null)
                    .DistinctBy(position => position.OrganizationAcronym).Take(2).ToArray();
                var definition = acronyms.Length == 1 ? acronyms[0] : null;
                var organizationEvidence = Evidence(organizationKey, definition ?? first) with
                {
                    Locator = definition?.OrganizationAcronymLocator is { } definitionLocator
                        ? string.Join('\n', definition.Locator.Split('\n').Append(definitionLocator).Distinct(StringComparer.Ordinal))
                        : definition?.Locator ?? first.OrganizationLocator ?? "Organisme cité dans une fonction vérifiée de la notice"
                };
                observations.Add(new OrganizationObservation(organizationEvidence, organizationKey,
                    first.OrganizationName, "documented_organization", sector.Key, first.OrganizationType, [], [],
                    Acronym: definition?.OrganizationAcronym));
                foreach (var position in sector)
                {
                    var positionId = rolePrefix + position.Id;
                    var evidence = Evidence(positionId, position);
                    if (position.GroupId is { } group)
                    {
                        var groupKey = rolePrefix + group;
                        evidence = evidence with
                        {
                            WithdrawalGroup = groupKey, WithdrawalGroupMember = positionId,
                            WithdrawalKeys = [personWithdrawal,
                                .. EcologieBiographyConnector.LegacyPeriodIds(position, position.StartsAt, position.EndsAt)
                                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                                    .Select(id => new ObservationWithdrawalKey("observation", rolePrefix + id))]
                        };
                    }

                    var start = ReadDate(position.StartsAt);
                    var end = ReadDate(position.EndsAt);
                    var asOf = editorialDate ?? DateOnly.FromDateTime(collectedAt.UtcDateTime);
                    var status = isPlanned ? "planned" : LatestDate(end, position.EndPrecision) <= asOf ? "ended" : "unknown";
                    var kind = position.Kind switch
                    {
                        "mandate" => "elected_mandate",
                        "management" => "management",
                        "professional" => "professional",
                        _ => "documented_position"
                    };
                    observations.Add(new PositionObservation(evidence, personKey, organizationKey, position.Title, kind, status,
                        start, end, position.StartPrecision, position.EndPrecision, position.StartsAt, position.EndsAt,
                        SourcePublishedOn: publication));
                }
            }
        }
    }

    public static async Task ValidateAsync(ObservationSnapshot snapshot, Guid? previousBatchId, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken token)
    {
        if (snapshot.Source == BercyBiographyConnector.Source)
        {
            await ValidateBercyAsync(snapshot.Observations.OfType<PersonObservation>().ToArray(), previousBatchId,
                connection, transaction, token);
        }
        else if (snapshot.Source == EcologieBiographyConnector.Source && previousBatchId is { } previous)
        {
            var positioned = snapshot.Observations.OfType<PositionObservation>().Select(position => position.PersonKey)
                .ToHashSet(StringComparer.Ordinal);
            var emptyNotices = snapshot.Observations.OfType<PersonObservation>().Select(person => person.SourceEntityId)
                .Where(key => !positioned.Contains(key)).ToArray();
            if (emptyNotices.Length == 0)
                return;

            var wouldLosePositions = await connection.QuerySingleAsync<bool>(new CommandDefinition(
                """
                SELECT EXISTS (
                    SELECT FROM ingestion.position_observation AS position
                    JOIN ingestion.public_observation AS proof ON proof.id = position.observation_id
                    WHERE position.batch_id = @previous AND position.person_key = ANY (@emptyNotices)
                )
                """, new { previous, emptyNotices }, transaction, cancellationToken: token));
            if (wouldLosePositions)
                throw new InvalidDataException("Une notice toujours en ligne n’a plus de fonction lisible.");
        }
    }

    public static async Task<ObservationSnapshot> ReconcileAsync(ObservationSnapshot snapshot, Guid? previousBatchId,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        if (snapshot.Source == BercyBiographyConnector.Source)
            return previousBatchId is null ? snapshot : await CarryBercyWithdrawalKeysAsync(snapshot, connection, transaction, token);

        var (withPriorKeys, priorTerms) = previousBatchId is null ? (snapshot, [])
            : await RestoreEcologieProofKeysAsync(snapshot, connection, transaction, token);
        return await ReconcileEcologieAsync(withPriorKeys, previousBatchId, priorTerms, connection, transaction, token);
    }

    private static async Task<ObservationSnapshot> CarryBercyWithdrawalKeysAsync(ObservationSnapshot snapshot,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var positions = snapshot.Observations.OfType<PositionObservation>()
            .Where(position => position.OrganizationKey is not null).ToArray();
        var positionKeys = positions.Select(position => position.Evidence.ExternalId).ToArray();
        var keys = (await connection.QueryAsync<PriorBercyOrganization>(new CommandDefinition(
            """
            SELECT DISTINCT proof.external_id AS PositionKey, position.organization_key AS OrganizationKey
            FROM ingestion.batch AS batch
            JOIN ingestion.observation AS proof ON proof.batch_id = batch.id
            JOIN ingestion.position_observation AS position ON position.observation_id = proof.id
            WHERE batch.source = @Source AND proof.external_id = ANY (@positionKeys) AND position.organization_key IS NOT NULL
            """, new { snapshot.Source, positionKeys }, transaction, cancellationToken: token)))
            .ToLookup(key => key.PositionKey, StringComparer.Ordinal);
        var aliasesByPosition = positions.ToDictionary(position => position.Evidence.ExternalId,
            position => keys[position.Evidence.ExternalId].Where(key => key.OrganizationKey != position.OrganizationKey)
                .OrderBy(key => key.OrganizationKey, StringComparer.Ordinal)
                .Select(key => new ObservationWithdrawalKey("observation", key.OrganizationKey)).ToArray(), StringComparer.Ordinal);

        // A shared organization remains visible while any of its positions still attests it.
        // An employer withdrawal alias can suppress the organization itself only if it applies to all of those positions.
        var aliasesByOrganization = positions.ToLookup(position => position.OrganizationKey!,
            position => aliasesByPosition[position.Evidence.ExternalId], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First()
                .Where(alias => group.All(aliases => aliases.Contains(alias))).ToArray(), StringComparer.Ordinal);
        var observations = snapshot.Observations.Select(observation =>
        {
            var aliases = observation switch
            {
                PositionObservation position => aliasesByPosition.GetValueOrDefault(position.Evidence.ExternalId),
                OrganizationObservation organization => aliasesByOrganization.GetValueOrDefault(organization.SourceEntityId),
                _ => null
            };
            return aliases is { Length: > 0 }
                ? observation with { Evidence = observation.Evidence with { WithdrawalKeys = [.. observation.Evidence.WithdrawalKeys ?? [], .. aliases] } }
                : observation;
        }).ToArray();
        return snapshot with { Observations = observations };
    }

    private static async Task<(ObservationSnapshot Snapshot, EcologiePeriod[] PriorTerms)> RestoreEcologieProofKeysAsync(
        ObservationSnapshot snapshot, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var urls = snapshot.Observations.Select(observation => observation.Evidence.Document!.Url).Distinct().ToArray();
        if (urls.Length == 0)
            return (snapshot, []);

        var historicalPositions = (await connection.QueryAsync<EcologieProof>(new CommandDefinition(
            """
            SELECT document.url AS Url, proof.locator AS Locator,
                   position.person_key AS PersonKey, position.title AS Title,
                   position.effective_from_raw AS StartsAt, position.effective_to_raw AS EndsAt,
                   proof.external_id AS TermKey, position.organization_key AS OrganizationKey, organization.display_name AS OrganizationName,
                   organization.original_type AS OrganizationType, batch.revision AS Revision, organization.acronym AS Acronym
            FROM ingestion.document AS document
            JOIN ingestion.observation_document AS linked ON linked.document_id = document.id
            JOIN ingestion.observation AS proof ON proof.id = linked.observation_id AND proof.kind = 'position'
            JOIN ingestion.position_observation AS position ON position.observation_id = proof.id
            JOIN ingestion.organization_observation AS organization
              ON (organization.batch_id, organization.source_entity_id) = (position.batch_id, position.organization_key)
            JOIN ingestion.batch AS batch ON batch.id = proof.batch_id AND batch.source = @Source
            WHERE document.source = @Source AND document.url = ANY (@urls)
            """, new { snapshot.Source, urls }, transaction, cancellationToken: token))).AsList();

        // A template change may alter the full-page digest. The locator, role, period and observed employer
        // must agree before the old term is associated with a group produced by the new parser.
        var organizations = snapshot.Observations.OfType<OrganizationObservation>()
            .ToDictionary(organization => organization.SourceEntityId, StringComparer.Ordinal);
        var positions = snapshot.Observations.OfType<PositionObservation>()
            .ToDictionary(position => position.Evidence.ExternalId, StringComparer.Ordinal);
        var candidates = positions.Values.Select(position =>
        {
            var employer = organizations[position.OrganizationKey!];
            return new EcologieProof(position.Evidence.Document!.Url, position.Evidence.Locator, position.PersonKey, position.Title,
                position.EffectiveFromRaw, position.EffectiveToRaw, position.Evidence.ExternalId, employer.SourceEntityId,
                employer.DisplayName, employer.OriginalType, Revision: 0, employer.Acronym);
        }).ToArray();
        var uniqueMatches = MatchEcologieProofHistory(candidates, historicalPositions);
        var qualifiedRoleWithdrawals = QualifiedEcologieRoleWithdrawals(candidates, historicalPositions);

        var competingOrganizations = uniqueMatches.SelectMany(match => match.Value.Select(prior =>
                (Former: prior.OrganizationKey, Current: positions[match.Key].OrganizationKey)))
            .Distinct().GroupBy(pair => pair.Former).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var aliasesByOrganization = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var priorTerms = new List<EcologiePeriod>();
        foreach (var (positionKey, matches) in uniqueMatches)
        {
            if (matches.Any(match => competingOrganizations.Contains(match.OrganizationKey)))
                continue;

            var position = positions[positionKey];
            var organizationKey = position.OrganizationKey!;
            if (!aliasesByOrganization.TryGetValue(organizationKey, out var organizationAliases))
                aliasesByOrganization.Add(organizationKey, organizationAliases = new(StringComparer.Ordinal));
            organizationAliases.UnionWith(matches.Select(match => match.OrganizationKey).Where(key => key != organizationKey));
            if (position.Evidence.WithdrawalGroup is { } groupKey)
            {
                var previous = matches.OrderBy(match => match.Revision).ThenBy(match => match.TermKey, StringComparer.Ordinal).First();
                var aliases = matches.SelectMany(match => new[] { match.TermKey, match.OrganizationKey })
                    .Where(key => key != organizationKey).Distinct(StringComparer.Ordinal).ToArray();
                priorTerms.Add(new(groupKey, previous.TermKey, previous.StartsAt ?? "", previous.EndsAt ?? "", aliases));
            }
        }

        var observations = snapshot.Observations.Select(observation =>
        {
            if (observation is PositionObservation && qualifiedRoleWithdrawals.TryGetValue(observation.Evidence.ExternalId, out var roleKeys))
                return observation with { Evidence = observation.Evidence with { WithdrawalKeys = [.. observation.Evidence.WithdrawalKeys!, .. roleKeys] } };

            if (observation is not OrganizationObservation organization ||
                !aliasesByOrganization.TryGetValue(organization.SourceEntityId, out var keys))
                return observation;

            var aliases = keys.Order(StringComparer.Ordinal).Select(key => new ObservationWithdrawalKey("observation", key));
            return observation with { Evidence = observation.Evidence with { WithdrawalKeys = [.. observation.Evidence.WithdrawalKeys!, .. aliases] } };
        }).ToArray();
        return (snapshot with { Observations = observations }, priorTerms.ToArray());
    }

    internal static Dictionary<string, ObservationWithdrawalKey[]> QualifiedEcologieRoleWithdrawals(
        IEnumerable<EcologieProof> current, IEnumerable<EcologieProof> previous)
    {
        var history = EcologieProofLocations(previous).ToLookup(RoleCoordinates);
        var withdrawals = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var group in EcologieProofLocations(current).GroupBy(RoleCoordinates).Where(group => group.Count() == 1))
        {
            var role = group.Single();
            if (role.StartsAt is null && role.EndsAt is null || QualifiedParent(role.OrganizationName) is not { } parent)
                continue;

            var former = history[group.Key];
            if (former.Any(proof => QualifiedParent(proof.OrganizationName) == parent &&
                LabelKey(proof.OrganizationName) != LabelKey(role.OrganizationName)))
                continue;

            var legacy = former.Where(proof => LabelKey(proof.OrganizationName) == parent).ToArray();
            if (legacy.Length == 0 || legacy.GroupBy(proof => proof.Revision).Any(edition => edition.Count() != 1))
                continue;

            // The archive treated this exact role as an appointment at the parent. Retain its withdrawal
            // scope on the role while keeping the parent and the qualified workplace observations distinct.
            if (!withdrawals.TryGetValue(role.TermKey, out var keys))
                withdrawals.Add(role.TermKey, keys = new(StringComparer.Ordinal));
            keys.UnionWith(legacy.SelectMany(proof => new[] { proof.TermKey, proof.OrganizationKey }));
        }
        return withdrawals.ToDictionary(entry => entry.Key, entry => entry.Value.Order(StringComparer.Ordinal)
            .Select(key => new ObservationWithdrawalKey("observation", key)).ToArray(), StringComparer.Ordinal);

        static (string, string, string, string, string?, string?) RoleCoordinates(EcologieProof role) =>
            (role.Url, role.PersonKey, role.Locator, LabelKey(role.Title), role.StartsAt, role.EndsAt);

        static string? QualifiedParent(string label) =>
            !label.EndsWith(')') && BiographyOrganizationLabels.ReadExplicitAcronym(label) is { } definition
                ? LabelKey(definition.Name) : null;
    }

    internal static Dictionary<string, EcologieProof[]> MatchEcologieProofHistory(IEnumerable<EcologieProof> current,
        IEnumerable<EcologieProof> previous)
    {
        var history = EcologieProofLocations(EcologieDocumentaryLabels(previous)).ToArray();
        var candidates = EcologieProofLocations(EcologieDocumentaryLabels(current)).ToArray();
        var repeatedRoles = candidates.Where(candidate => candidate.DocumentaryLocators is not null)
            .Select(candidate => candidate.TermKey).ToHashSet(StringComparer.Ordinal);
        var byAnchor = history.ToLookup(proof => proof.Anchor);
        var byTerm = history.ToLookup(proof => proof.TermKey, StringComparer.Ordinal);
        var byOrganization = history.ToLookup(proof => proof.OrganizationKey, StringComparer.Ordinal);
        var proposals = new List<(string Current, EcologieProof Prior, bool Exact)>();
        foreach (var candidate in candidates)
        {
            if (candidate.AmbiguousAcronym)
                continue;

            var anchor = candidate.Anchor;
            var hasPeriod = candidate.StartsAt is not null || candidate.EndsAt is not null;
            var eligible = byAnchor[anchor].Where(prior => ComparableEcologieLocation(candidate.Locator, prior.Locator, hasPeriod) &&
                (candidate.Qualifier is null || prior.Qualifier is null || candidate.Qualifier == prior.Qualifier)).ToArray();
            if (candidate.Qualifier is null && eligible.SelectMany(prior => byTerm[prior.TermKey].Concat(byOrganization[prior.OrganizationKey]))
                .Select(prior => prior.Qualifier).OfType<string>().Distinct(StringComparer.Ordinal).Skip(1).Any())
                continue;
            if (candidate.Locator == anchor.Element && eligible.Select(prior => prior.Locator)
                .Where(locator => locator != anchor.Element).Distinct(StringComparer.Ordinal).Skip(1).Any())
                continue;

            foreach (var prior in eligible)
            {
                var termHistory = byTerm[prior.TermKey];
                var employerHistory = termHistory.Concat(byOrganization[prior.OrganizationKey]).ToArray();
                if (employerHistory.Any(item => item.AmbiguousAcronym ||
                    item.ExpandedEmployer is not null && item.ExpandedEmployer != anchor.Employer))
                    continue;

                var qualifiers = employerHistory.Select(item => item.Qualifier)
                    .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
                if (qualifiers.Length > 1 || candidate.Qualifier is not null && qualifiers.Length == 1 && qualifiers[0] != candidate.Qualifier)
                    continue;

                var clauses = termHistory.Where(item => item.Anchor == anchor && item.Locator != anchor.Element)
                    .Select(item => item.Locator).Distinct(StringComparer.Ordinal).ToArray();
                if (clauses.Length > 1 && !termHistory.Any(item => item.DocumentaryLocators is { } locations && clauses.All(locations.Contains)) ||
                    clauses.Length > 0 && !clauses.Any(locator => ComparableEcologieLocation(candidate.Locator, locator, hasPeriod)))
                    continue;

                proposals.Add((candidate.TermKey, prior, candidate.Locator == prior.Locator && candidate.Qualifier == prior.Qualifier));
            }
        }

        var attributed = new List<(string Current, EcologieProof Prior, bool Exact)>();
        foreach (var term in proposals.GroupBy(proposal => proposal.Prior.TermKey, StringComparer.Ordinal))
        {
            // An exact locator and designation take precedence over a legacy match with fewer details.
            var owners = (term.Any(proposal => proposal.Exact) ? term.Where(proposal => proposal.Exact) : term)
                .Select(proposal => proposal.Current).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (owners.Length == 1)
                attributed.AddRange(term.Where(proposal => proposal.Current == owners[0]));
        }

        var matches = new Dictionary<string, EcologieProof[]>(StringComparer.Ordinal);
        foreach (var group in attributed.GroupBy(proposal => proposal.Current, StringComparer.Ordinal))
        {
            var clips = (repeatedRoles.Contains(group.Key)
                ? group.GroupBy(proposal => (proposal.Prior.Revision, proposal.Prior.Locator))
                : group.GroupBy(proposal => (proposal.Prior.Revision, Locator: "")))
                .Select(clip => (clip.Any(proposal => proposal.Exact) ? clip.Where(proposal => proposal.Exact) : clip)
                    .Select(proposal => proposal.Prior).DistinctBy(proof => proof.TermKey).ToArray()).ToArray();
            if (clips.All(clip => clip.Length == 1))
                matches.Add(group.Key, clips.Select(clip => clip[0]).ToArray());
        }
        return matches;
    }

    private static IEnumerable<EcologieProof> EcologieDocumentaryLabels(IEnumerable<EcologieProof> proofs)
    {
        foreach (var notice in proofs.GroupBy(proof => (proof.Url, proof.PersonKey, proof.Revision)))
        {
            var definitions = EcologieBiographyConnector.DocumentedAcronyms(notice.Select(proof =>
                (proof.Acronym is null ? proof.OrganizationName : $"{proof.OrganizationName} ({proof.Acronym})", proof.Locator)));
            foreach (var proof in notice)
            {
                var name = proof.OrganizationName;
                var inline = name.EndsWith(')') ? BiographyOrganizationLabels.ReadExplicitAcronym(name) : null;
                if ((inline?.Name ?? (proof.Acronym is not null ? name : null)) is { } printedName)
                {
                    yield return proof with { ExpandedEmployer = LabelKey(printedName) };
                    continue;
                }

                var matches = definitions[name].Take(2).ToArray();
                yield return matches.Length switch
                {
                    1 => proof with { ExpandedEmployer = LabelKey(matches[0].Name) },
                    2 => proof with { AmbiguousAcronym = true },
                    _ => proof
                };
            }
        }
    }

    private static IEnumerable<EcologieProof> EcologieProofLocations(IEnumerable<EcologieProof> proofs)
    {
        foreach (var proof in proofs)
        {
            var locators = proof.Locator.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var locator in locators)
                yield return proof with { Locator = locator, DocumentaryLocators = locators.Length > 1 ? locators : null };
        }
    }

    private static string LabelKey(string label) => label.Replace('’', '\'').ToUpperInvariant();

    private static string EcologieElement(string locator)
    {
        const string separator = ", proposition ";
        var end = locator.LastIndexOf(separator, StringComparison.Ordinal);
        return end >= 0 && int.TryParse(locator.AsSpan(end + separator.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? locator[..end] : locator;
    }

    internal static bool ComparableEcologieLocation(string current, string prior, bool isDated) =>
        current == prior || isDated && (EcologieElement(current) == prior || EcologieElement(prior) == current);

    internal static (string Name, string? Qualifier) EcologieEmployerLabel(string title, string name, string? type)
    {
        var role = ObservationNames.Normalize(title);
        if (type is not ("Commune" or "Région" or "Collectivité territoriale"))
            return (LabelKey(name), null);

        switch (role)
        {
            case "maire" or "conseiller municipal" or "conseillere municipale":
                var separator = name.LastIndexOf(" (", StringComparison.Ordinal);
                return separator > 0 && name.EndsWith(')')
                    ? (ObservationNames.Normalize(name[..separator]), ObservationNames.Normalize(name[(separator + 2)..^1]))
                    : (ObservationNames.Normalize(name), null);
            case "conseiller regional" or "conseillere regionale":
                return (ObservationNames.Normalize(name), null);
            case "conseiller departemental" or "conseillere departementale":
                var canton = name.IndexOf(", canton ", StringComparison.OrdinalIgnoreCase);
                var territory = ObservationNames.Normalize(canton < 0 ? name : name[..canton]);
                foreach (var prefix in new[] { "departement de l ", "departement de la ", "departement du ",
                    "departement des ", "departement d ", "departement de " })
                {
                    if (territory.StartsWith(prefix, StringComparison.Ordinal))
                        return (territory[prefix.Length..], null);
                }
                return (territory, null);
            default:
                return (LabelKey(name), null);
        }
    }

    private static async Task<ObservationSnapshot> ReconcileEcologieAsync(ObservationSnapshot snapshot, Guid? previousBatchId,
        EcologiePeriod[] priorTerms,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var candidates = snapshot.Observations.OfType<PositionObservation>()
            .Where(position => position.Evidence.WithdrawalGroup is not null).ToArray();
        if (candidates.Length == 0)
            return snapshot;

        const string prefix = "biographies:position:";
        var profileIds = candidates.Select(position => position.PersonKey["biographies:person:".Length..])
            .Distinct(StringComparer.Ordinal).ToArray();
        var history = (await connection.QueryAsync<EcologiePeriod>(new CommandDefinition(
            """
            SELECT group_key AS GroupKey, term_key AS TermKey, starts_at AS StartsAt, ends_at AS EndsAt, alias_keys AS AliasKeys
            FROM ingestion.ecologie_biography_period WHERE split_part(group_key, ':', 3) = ANY (@profileIds)
            """, new { profileIds }, transaction, cancellationToken: token))).AsList();
        var restored = priorTerms.GroupBy(period => (period.GroupKey, period.StartsAt, period.EndsAt))
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single());
        var historyByTerm = history.ToLookup(period => period.TermKey, StringComparer.Ordinal);
        var inherited = restored.Values.SelectMany(prior => historyByTerm[prior.TermKey].Append(prior)
            .Select(period => period with { GroupKey = prior.GroupKey, AliasKeys = [.. period.AliasKeys, .. prior.AliasKeys] })).ToArray();
        history.RemoveAll(known => restored.TryGetValue((known.GroupKey, known.StartsAt, known.EndsAt), out var prior) &&
            known.TermKey != prior.TermKey && prior.AliasKeys.Contains(known.TermKey, StringComparer.Ordinal));
        history.AddRange(inherited);
        var withdrawals = (await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT external_id FROM ingestion.withdrawal
            WHERE source = @source AND scope = 'observation'
              AND (starts_with(external_id, @prefix) OR starts_with(external_id, 'biographies:org:'))
              AND split_part(external_id, ':', 3) = ANY (@profileIds)
            """, new { source = snapshot.Source, prefix, profileIds }, transaction, cancellationToken: token)))
            .ToHashSet(StringComparer.Ordinal);
        var active = previousBatchId is { } previous
            ? (await connection.QueryAsync<string>(new CommandDefinition(
                """
                SELECT external_id FROM ingestion.public_observation WHERE batch_id = @previous AND kind = 'position'
                """, new { previous }, transaction, cancellationToken: token))).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        var recognized = history.SelectMany(period => period.AliasKeys.Append(period.TermKey))
            .Concat(candidates.SelectMany(position => PeriodAliases(position).Append(position.Evidence.ExternalId)))
            .ToHashSet(StringComparer.Ordinal);
        var unattributed = withdrawals.Where(key => key.StartsWith(prefix, StringComparison.Ordinal) && !recognized.Contains(key))
            .Order(StringComparer.Ordinal).ToLookup(key => key.Split(':')[2], StringComparer.Ordinal);
        var historyByGroup = history.ToLookup(period => period.GroupKey, StringComparer.Ordinal);
        var resolved = new Dictionary<string, PositionObservation>(StringComparer.Ordinal);
        var received = new List<EcologiePeriod>(inherited);

        foreach (var group in candidates.GroupBy(position => position.Evidence.WithdrawalGroup!, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var terms = historyByGroup[group.Key].GroupBy(period => period.TermKey, StringComparer.Ordinal)
                .Select(periods => new EcologieTerm(periods.Key, periods.Select(period => new BiographyPeriod(period.StartsAt, period.EndsAt))
                    .Distinct().ToArray(), periods.SelectMany(period => period.AliasKeys).Distinct(StringComparer.Ordinal).ToArray()))
                .ToArray();
            var matches = MatchEcologieTerms(group.ToArray(), terms, withdrawals);
            var profileId = group.Key.Split(':')[2];
            foreach (var position in group)
            {
                var rawKey = position.Evidence.ExternalId;
                var term = matches.GetValueOrDefault(rawKey);
                var stableKey = term?.Key ?? rawKey;
                var aliases = PeriodAliases(position).Append(rawKey).Concat(term?.Aliases ?? [])
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var orphanKeys = active.Contains(stableKey) ? [] : unattributed[profileId].ToArray();
                if (orphanKeys.Length == 0)
                    received.Add(new EcologiePeriod(group.Key, stableKey, position.EffectiveFromRaw ?? "",
                        position.EffectiveToRaw ?? "", aliases));

                var evidence = position.Evidence with
                {
                    ExternalId = stableKey, WithdrawalGroupMember = stableKey,
                    WithdrawalKeys = [.. position.Evidence.WithdrawalKeys!.Where(key => !IsEcologiePeriodAlias(key)),
                        .. aliases.Concat(orphanKeys).Where(key => key != stableKey).Distinct(StringComparer.Ordinal)
                            .Select(key => new ObservationWithdrawalKey("observation", key))]
                };
                resolved.Add(rawKey, position with { Evidence = evidence });
            }
        }

        await PersistEcologiePeriodsAsync(received, snapshot.Source, connection, transaction, token);
        return snapshot with
        {
            Observations = snapshot.Observations.Select(observation => observation is PositionObservation &&
                resolved.TryGetValue(observation.Evidence.ExternalId, out var position) ? position : observation).ToArray()
        };
    }

    private static IEnumerable<string> PeriodAliases(PositionObservation position) => position.Evidence.WithdrawalKeys!
        .Where(IsEcologiePeriodAlias)
        .Select(key => key.Key);

    private static bool IsEcologiePeriodAlias(ObservationWithdrawalKey key) => key.Scope == "observation" &&
        (key.Key.StartsWith("biographies:position:", StringComparison.Ordinal) ||
         key.Key.StartsWith("biographies:org:", StringComparison.Ordinal));

    private sealed record PriorBercyOrganization(string PositionKey, string OrganizationKey);

    internal sealed record EcologieProof(string Url, string Locator, string PersonKey, string Title,
        string? StartsAt, string? EndsAt, string TermKey, string OrganizationKey, string OrganizationName, string? OrganizationType,
        long Revision, string? Acronym = null)
    {
        public string? ExpandedEmployer { get; init; }
        public bool AmbiguousAcronym { get; init; }
        public string[]? DocumentaryLocators { get; init; }

        public (string Url, string Element, string PersonKey, string Title, string? StartsAt, string? EndsAt, string Employer) Anchor =>
            (Url, EcologieElement(Locator), PersonKey, LabelKey(Title), StartsAt, EndsAt,
                ExpandedEmployer ?? EcologieEmployerLabel(Title, OrganizationName, OrganizationType).Name);

        public string? Qualifier => EcologieEmployerLabel(Title, OrganizationName, OrganizationType).Qualifier;
    }

    private static Dictionary<string, EcologieTerm> MatchEcologieTerms(PositionObservation[] candidates, EcologieTerm[] history,
        HashSet<string> withdrawals)
    {
        var remaining = candidates.ToList();
        var available = history.ToList();
        var resolved = new Dictionary<string, EcologieTerm>(StringComparer.Ordinal);
        for (var similarity = BiographyPeriod.Exact; similarity > 0; similarity--)
        {
            var matches = remaining.Select(position => (Position: position, Terms: available.Where(term =>
                term.Similarity(new BiographyPeriod(position.EffectiveFromRaw ?? "", position.EffectiveToRaw ?? "")) == similarity)
                .ToList())).ToArray();
            var conflicts = matches.SelectMany(match => match.Terms).GroupBy(term => term.Key, StringComparer.Ordinal)
                .Where(group => group.Count() > 1).Select(group => group.First()).ToArray();
            foreach (var conflict in conflicts)
            {
                // An undated mention cannot bind two separately attested terms to the same key.
                if (conflict.Periods.Any(period => period.IsDated) || withdrawals.Contains(conflict.Key) ||
                    conflict.Aliases.Any(withdrawals.Contains))
                {
                    throw new InvalidDataException("Plusieurs périodes d’une notice biographique correspondent au même parcours historique.");
                }

                available.Remove(conflict);
                foreach (var match in matches)
                    match.Terms.Remove(conflict);
            }

            foreach (var (position, terms) in matches.Where(match => match.Terms.Count > 0))
            {
                if (terms.Count != 1)
                    throw new InvalidDataException("Plusieurs parcours historiques correspondent à une période de la notice biographique.");

                resolved.Add(position.Evidence.ExternalId, terms[0]);
                remaining.Remove(position);
                available.Remove(terms[0]);
            }
        }

        return resolved;
    }

    private static Task PersistEcologiePeriodsAsync(IReadOnlyCollection<EcologiePeriod> received, string source,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var periods = JsonSerializer.Serialize(received.GroupBy(period => (period.GroupKey, period.TermKey, period.StartsAt, period.EndsAt))
            .Select(group => new
        {
            group_key = group.Key.GroupKey, term_key = group.Key.TermKey, starts_at = group.Key.StartsAt, ends_at = group.Key.EndsAt,
            alias_keys = group.SelectMany(period => period.AliasKeys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
        }));
        return connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ingestion.ecologie_biography_period AS known (group_key, term_key, starts_at, ends_at, alias_keys)
            SELECT group_key, term_key, starts_at, ends_at, alias_keys
            FROM jsonb_to_recordset(@periods::jsonb) AS period(group_key text, term_key text, starts_at text, ends_at text, alias_keys text[])
            ON CONFLICT (group_key, term_key, starts_at, ends_at) DO UPDATE
            SET alias_keys = ARRAY(SELECT DISTINCT unnest(known.alias_keys || EXCLUDED.alias_keys));

            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT DISTINCT @source, 'observation', period.term_key
            FROM jsonb_to_recordset(@periods::jsonb) AS period(term_key text, alias_keys text[])
            JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = @source AND withdrawal.scope = 'observation'
                AND withdrawal.external_id = ANY (period.alias_keys)
            ON CONFLICT DO NOTHING;
            """, new { source, periods }, transaction, cancellationToken: token));
    }

    private static async Task ValidateBercyAsync(PersonObservation[] people, Guid? previousBatchId, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken token)
    {
        var publicationKeys = people.Select(person => BercyBiographyConnector.PublicationKey(person.Evidence.Document!.ExternalId)).ToArray();
        var permalinkKeys = people.Select(person => BercyBiographyConnector.PermalinkKey(person.Evidence.Document!.Url)).ToArray();
        var keys = new { publicationKeys, permalinkKeys };
        var invalid = await connection.QuerySingleAsync<BercyGuard>(new CommandDefinition(
            """
            SELECT EXISTS (
                SELECT FROM ingestion.bercy_publication_permalink AS registered
                WHERE registered.publication_key <> ALL (@publicationKeys)
                  AND NOT EXISTS (
                      SELECT FROM ingestion.withdrawal AS withdrawal
                      WHERE withdrawal.source = 'bercy-biographies' AND withdrawal.scope = 'document'
                        AND withdrawal.external_id = 'publication:' || registered.publication_key
                  )
            ) AS MissingPublication,
            EXISTS (
                SELECT FROM ingestion.bercy_publication_permalink AS registered
                JOIN unnest(@publicationKeys, @permalinkKeys) AS received(publication_key, permalink_key)
                    USING (permalink_key)
                WHERE registered.publication_key <> received.publication_key
            ) AS ReassignedPermalink
            """, keys, transaction, cancellationToken: token));
        if (invalid.MissingPublication)
            throw new InvalidDataException("Le flux de Bercy ne permet plus de vérifier une nomination de la photographie acceptée.");
        if (invalid.ReassignedPermalink)
            throw new InvalidDataException("Un lien de nomination de Bercy a changé d’identifiant de publication.");

        if (previousBatchId is { } previous)
        {
            var formerNames = await connection.QueryAsync<BercyIdentity>(new CommandDefinition(
                """
                SELECT person.source_entity_id AS PersonKey, concat_ws(' ', person.given_name, person.family_name) AS Name
                FROM ingestion.person_observation AS person
                JOIN ingestion.public_observation AS proof ON proof.id = person.observation_id
                WHERE person.batch_id = @previous
                """, new { previous }, transaction, cancellationToken: token));
            var names = people.ToDictionary(person => person.SourceEntityId, person => $"{person.GivenName} {person.FamilyName}",
                StringComparer.Ordinal);
            if (formerNames.Any(person => !names.TryGetValue(person.PersonKey, out var name) ||
                !JorfAppointmentEvidence.SameName(person.Name, name)))
            {
                throw new InvalidDataException("Le sujet d’un communiqué de nomination a changé sous le même identifiant.");
            }
        }

        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ingestion.bercy_publication_permalink (publication_key, permalink_key)
            SELECT * FROM unnest(@publicationKeys, @permalinkKeys)
            ON CONFLICT (permalink_key) DO NOTHING
            """, keys, transaction, cancellationToken: token));
    }

    private static DateOnly? ReadDate(string? value) => value is null ? null : DateOnly.ParseExact(value.Length switch
    {
        4 => value + "-01-01",
        7 => value + "-01",
        _ => value
    }, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? LatestDate(DateOnly? date, string? precision) => (date, precision) switch
    {
        ({ } value, "year") => new DateOnly(value.Year, 12, 31),
        ({ } value, "month") => new DateOnly(value.Year, value.Month, DateTime.DaysInMonth(value.Year, value.Month)),
        _ => date
    };

    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static string EvidenceSha256(BiographyProfile profile) => profile.EvidenceSha256 ?? profile.Document.Sha256;

    private sealed record EcologiePeriod(string GroupKey, string TermKey, string StartsAt, string EndsAt, string[] AliasKeys)
    {
        public EcologiePeriod() : this("", "", "", "", [])
        {
        }
    }

    private sealed record EcologieTerm(string Key, BiographyPeriod[] Periods, string[] Aliases)
    {
        public int Similarity(BiographyPeriod incoming)
        {
            if (Periods.Contains(incoming))
                return BiographyPeriod.Exact;

            var dated = Periods.Where(period => period.IsDated).ToArray();
            var ended = dated.Where(period => period.End.Length > 0).ToArray();
            var relevant = ended.Length > 0 ? ended : dated.Length > 0 ? dated : Periods;
            return relevant.Max(period => period.Similarity(incoming));
        }
    }

    private readonly record struct BiographyPeriod(string Start, string End)
    {
        public const int Exact = 3;
        public bool IsDated => Start.Length > 0 || End.Length > 0;

        public int Similarity(BiographyPeriod other)
        {
            if (this == other)
                return Exact;
            if (Precedes(End, other.Start) || Precedes(other.End, Start))
                return 0;
            if (SameBoundary(Start, other.Start) || SameBoundary(End, other.End))
                return 2;
            if (Precedes(Start, other.End) && Precedes(other.Start, End))
                return 1;
            return !IsDated || !other.IsDated || (End.Length == 0 && other.End.Length == 0) ? 1 : 0;
        }

        private static bool SameBoundary(string left, string right) => left.Length > 0 && right.Length > 0 &&
            (left.StartsWith(right, StringComparison.Ordinal) || right.StartsWith(left, StringComparison.Ordinal));

        private static bool Precedes(string earlier, string later) => earlier.Length > 0 && later.Length > 0 &&
            LatestDate(ReadDate(earlier), earlier.Length == 4 ? "year" : earlier.Length == 7 ? "month" : "day") < ReadDate(later);
    }

    private sealed record BercyGuard(bool MissingPublication, bool ReassignedPermalink);
    private sealed record BercyIdentity(string PersonKey, string Name);
}
