using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class BiographyObservations(BiographyConnector connector, TimeProvider clock) : ISourceConnector
{
    public string SourceKey => BiographyConnector.Source;

    public Task<ObservationSnapshot> ReadAsync(CancellationToken token) =>
        ReadAsync(Path.Combine(AppContext.BaseDirectory, BiographyConnector.DefaultManifestPath), token);

    public async Task<ObservationSnapshot> ReadAsync(string manifestPath, CancellationToken token)
    {
        var collectedAt = clock.GetUtcNow();
        var collection = await connector.ReadAsync(manifestPath, token, includeOrganizationAttestations: false);
        return CanonicalBiographyObservations.Build(SourceKey, collection, collectedAt, "Demotrack",
            "Collection des notices biographiques sélectionnées dans le manifeste", url: "", license: "", token);
    }
}

internal sealed class EcologieBiographyObservations(EcologieBiographyConnector connector, TimeProvider clock) : ISourceConnector
{
    public string SourceKey => EcologieBiographyConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken token)
    {
        var collectedAt = clock.GetUtcNow();
        var collection = await connector.ReadAsync(token, includeOrganizationAttestations: false);
        return CanonicalBiographyObservations.Build(SourceKey, collection, collectedAt, EcologieBiographyConnector.Producer,
            "Collection des notices vérifiées dans l’index des ministres", EcologieBiographyConnector.Index.AbsoluteUri,
            EcologieBiographyConnector.License, token);
    }
}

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
        source is BiographyConnector.Source or EcologieBiographyConnector.Source or BercyBiographyConnector.Source;

    public static ObservationSnapshot Build(string source, BiographyCollection collection, DateTimeOffset collectedAt,
        string producer, string title, string url, string license, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var profiles = collection.Profiles.OrderBy(profile => profile.Id, StringComparer.Ordinal).ToArray();
        var observations = new List<Observation>();
        foreach (var profile in profiles)
        {
            token.ThrowIfCancellationRequested();
            ReadProfile(source, profile, observations);
        }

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
        var document = new ObservationDocument($"{source}:collection", $"biography-snapshot-v2:{projectionDigest}",
            producer, title, url, license, collectedAt, PublishedOn: null, sourceDigest);

        // The readers check bounded, complete indices. Only Bercy guarantees continuity of the eligible cohort.
        var coverage = source == BercyBiographyConnector.Source
            ? new Dictionary<string, int> { ["person"] = 1 }
            : new Dictionary<string, int>();
        return new ObservationSnapshot(source, document, observations, collection.Received, Rejected: 0, coverage);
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
        var identityLocator = pressRelease ? $"RSS, item {sourceDocument.ExternalId}, title" : profile.IdentityLocator;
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
                if (!sector.All(position => position.OrganizationName == first.OrganizationName &&
                    position.OrganizationType == first.OrganizationType))
                {
                    throw new InvalidDataException("Une notice biographique attribue des descriptions contradictoires au même organisme.");
                }

                var isPlanned = profile.PlannedPosition is not null;
                ObservationEvidence Evidence(string id, BiographyPosition position) =>
                    new(id, pressRelease ? $"RSS, item {sourceDocument.ExternalId}, content:encoded, {position.Locator}" : position.Locator,
                        "official_record", editorialDate, references, IsPublic: !isPlanned,
                        WithdrawalKeys: [personWithdrawal], Document: document);

                var organizationEvidence = Evidence(organizationKey, first) with
                {
                    Locator = "Organisme cité dans une fonction vérifiée de la notice"
                };
                observations.Add(new OrganizationObservation(organizationEvidence, organizationKey,
                    first.OrganizationName, "documented_organization", sector.Key, first.OrganizationType, [], []));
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

    public static async Task<ObservationSnapshot> ReconcileEcologieAsync(ObservationSnapshot snapshot, Guid? previousBatchId,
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
        var withdrawals = (await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT external_id FROM ingestion.withdrawal
            WHERE source = @source AND scope = 'observation' AND starts_with(external_id, @prefix)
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
        var unattributed = withdrawals.Where(key => !recognized.Contains(key))
            .Order(StringComparer.Ordinal).ToLookup(key => key.Split(':')[2], StringComparer.Ordinal);
        var historyByGroup = history.ToLookup(period => period.GroupKey, StringComparer.Ordinal);
        var resolved = new Dictionary<string, PositionObservation>(StringComparer.Ordinal);
        var received = new List<EcologiePeriod>();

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
                    WithdrawalKeys = [.. position.Evidence.WithdrawalKeys!.Where(key => !key.Key.StartsWith(prefix, StringComparison.Ordinal)),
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
        .Where(key => key.Scope == "observation" && key.Key.StartsWith("biographies:position:", StringComparison.Ordinal))
        .Select(key => key.Key);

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
        var periods = JsonSerializer.Serialize(received.Select(period => new
        {
            group_key = period.GroupKey, term_key = period.TermKey, starts_at = period.StartsAt, ends_at = period.EndsAt,
            alias_keys = period.AliasKeys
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
                SELECT FROM ingestion.bercy_publication_permalink WHERE publication_key <> ALL (@publicationKeys)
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
