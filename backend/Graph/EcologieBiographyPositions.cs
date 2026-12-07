using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private async Task<Dictionary<string, BiographyPositionIdentity>> ResolveEcologiePositionsAsync(
        BiographyProfile profile, string personId, CancellationToken token)
    {
        var prefix = $"biographies:position:{profile.Id}:";
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: $source})
            MATCH (person:Person {id: $personId})-[:HELD]->(position:Position)
                -[proof:SUPPORTED_BY]->(document:SourceDocument {connector: $source})
            RETURN position.id AS id, coalesce(position.biographyGroupId, position.previousId, position.id) AS groupId,
                position.biographyGroupId IS NOT NULL AS stable, coalesce(position.biographyAliases, []) AS aliases,
                coalesce(position.biographyWithdrawalKeys, []) AS withdrawalKeys,
                position.legacyId AS legacyId, document.collectedAt AS observedAt,
                position.biographyPeriods AS scopedPeriods, false AS purged, false AS roleWide, document.id AS documentId,
                coalesce(document.id IN state.currentDocumentIds, false) AS active,
                coalesce(proof.startDate, '') + '|' + coalesce(proof.endDate, '') AS period
            UNION ALL
            MATCH (:Person {id: $personId})-[:WITHDRAWN_BIOGRAPHY_POSITION]->(withdrawal:Withdrawal)
            UNWIND withdrawal.biographyPeriods AS period
            RETURN withdrawal.id AS id, withdrawal.biographyGroupId AS groupId,
                withdrawal.biographyStable AS stable, coalesce(withdrawal.biographyAliases, []) AS aliases,
                coalesce(withdrawal.biographyWithdrawalKeys, []) AS withdrawalKeys,
                withdrawal.biographyLegacyId AS legacyId, withdrawal.biographyObservedAt AS observedAt,
                null AS scopedPeriods, true AS purged, coalesce(withdrawal.biographyRoleWide, false) AS roleWide,
                null AS documentId, false AS active, period
            UNION ALL
            MATCH (withdrawal:Withdrawal)
            WHERE withdrawal.id STARTS WITH $prefix AND withdrawal.biographyGroupId IS NULL AND withdrawal.purgedAt IS NOT NULL
            RETURN withdrawal.id AS id, null AS groupId, false AS stable, [] AS aliases, [] AS withdrawalKeys, null AS legacyId,
                null AS observedAt, null AS scopedPeriods, true AS purged, false AS roleWide, null AS documentId,
                false AS active, null AS period
            """,
            new { personId, source = EcologieBiographyConnector.Source, prefix }, write: false, token);

        var history = rows.Where(row => row["groupId"] is not null).GroupBy(row => (string)row["id"])
            .Select(entries =>
            {
                var observations = entries.OrderBy(row => row["observedAt"] as string, StringComparer.Ordinal).ToArray();
                var first = observations[0];
                var groupId = (string)first["groupId"];
                var stable = (bool)first["stable"];
                var periods = observations.Select(row => BiographyPeriod.Parse((string)row["period"])).Distinct().ToArray();
                var purged = (bool)first["purged"];
                var roleWide = (bool)first["roleWide"];
                // The old singleton key could have stood for unrelated periods in successive snapshots.
                if (first["scopedPeriods"] is IList<object> scoped)
                {
                    periods = scoped.Cast<string>().Select(BiographyPeriod.Parse).ToArray();
                }
                else if (!stable && entries.Key == groupId)
                {
                    var anchor = periods.FirstOrDefault(period => period.IsDated, periods[0]);
                    var attributed = periods.Where(period => anchor.Similarity(period) > 0).ToArray();
                    roleWide |= purged && attributed.Length < periods.Length;
                    periods = attributed;
                }
                var active = observations.Any(row => (bool)row["active"] && periods.Contains(BiographyPeriod.Parse((string)row["period"])));
                return new BiographyPositionHistory(entries.Key, groupId, stable, ((IList<object>)first["aliases"]).Cast<string>().ToArray(),
                    first["legacyId"] as string, first["observedAt"] as string, periods, purged, roleWide, active,
                    observations.SelectMany(row => ((IList<object>)row["withdrawalKeys"]).Cast<string>()).Distinct(StringComparer.Ordinal).ToArray());
            }).ToArray();
        var knownIds = history.SelectMany(entry => entry.Aliases.Append(entry.Id).Append(entry.LegacyId)).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var orphanWithdrawals = rows.Where(row => row["groupId"] is null).Select(row => (string)row["id"])
            .Where(id => !knownIds.Contains(id)).ToHashSet(StringComparer.Ordinal);
        var legacyKeys = profile.Positions.ToDictionary(position => position.Id, position =>
            GetLegacyKeys(position, [BiographyPeriod.From(position)]).ToArray());
        // A purged hash with no surviving dates cannot be assigned to a role. Preserve already active, individually scoped facts.
        var unattributedWithdrawals = orphanWithdrawals.Except(legacyKeys.Values.SelectMany(ids => ids)).ToArray();

        var resolved = new Dictionary<string, BiographyPositionIdentity>(StringComparer.Ordinal);
        foreach (var group in profile.Positions.GroupBy(position => position.GroupId!, StringComparer.Ordinal))
        {
            var groupId = prefix + group.Key;
            var recorded = history.Where(entry => entry.GroupId == groupId).ToArray();
            var oldSingleton = recorded.SingleOrDefault(entry => entry.Id == groupId && !entry.Purged);
            var reused = rows.Where(row => (string)row["id"] == groupId && row["documentId"] is string
                && oldSingleton is not null && !oldSingleton.Periods.Contains(BiographyPeriod.Parse((string)row["period"]))).ToArray();
            var broadLegacyKeys = group.SelectMany(position => legacyKeys[position.Id])
                .GroupBy(id => id).Where(keys => keys.Count() > 1).Select(keys => keys.Key).ToHashSet(StringComparer.Ordinal);
            // Before migration a withdrawal against a reused key cannot disambiguate its separate terms.
            if (oldSingleton is null || reused.Length > 0)
                broadLegacyKeys.Add(groupId);
            // Role-wide keys follow the group across imports. Aliases identify an individual period.
            var roleWideWithdrawals = recorded.Where(entry => entry.RoleWide).Select(entry => entry.Id)
                .Concat(recorded.SelectMany(entry => entry.WithdrawalKeys))
                .Concat(broadLegacyKeys.Where(orphanWithdrawals.Contains))
                .Concat(reused.Length > 0 ? [groupId] : []).Distinct(StringComparer.Ordinal).ToArray();
            var previous = recorded.Where(entry => !entry.RoleWide && !recorded.Any(owner => owner.Aliases.Contains(entry.Id, StringComparer.Ordinal)))
                .Select(entry => entry with
                {
                    Periods = entry.Periods.Concat(recorded.Where(alias => entry.Aliases.Contains(alias.Id, StringComparer.Ordinal))
                        .SelectMany(alias => alias.Periods)).Distinct().ToArray()
                }).ToList();
            var remaining = group.ToList();
            for (var similarity = BiographyPeriod.Exact; similarity > 0; similarity--)
            {
                var matches = remaining.ToDictionary(position => position, position => previous.Where(entry =>
                    entry.Similarity(position) == similarity).ToList());
                if ((similarity < BiographyPeriod.Exact && matches.Values.Any(entries => entries.Count > 1)) ||
                    matches.Values.SelectMany(entries => entries).GroupBy(entry => entry.Id).Any(entries => entries.Count() > 1))
                {
                    throw new InvalidDataException("Plusieurs périodes d’une notice biographique correspondent au même parcours historique.");
                }

                // A legacy split can have published a corrected version of the same original singleton.
                var singleton = similarity == BiographyPeriod.Exact ? previous.Find(entry => !entry.Stable && entry.Id == groupId) : null;
                if (singleton is not null && matches.Values.All(entries => !entries.Contains(singleton)))
                {
                    var contenders = remaining.Where(position => singleton.Similarity(position) > 0).ToArray();
                    if (contenders.Length == 1 && matches[contenders[0]].Count > 0)
                        matches[contenders[0]].Add(singleton);
                }

                foreach (var (position, entries) in matches.Where(match => match.Value.Count > 0))
                {
                    var primary = entries.OrderByDescending(entry => entry.Stable)
                        .ThenBy(entry => entry.ObservedAt, StringComparer.Ordinal).ThenBy(entry => entry.Id, StringComparer.Ordinal).First();
                    var aliases = entries.SelectMany(entry => entry.Aliases.Append(entry.Id).Append(entry.LegacyId))
                        .OfType<string>();
                    Store(position, primary.Id, aliases, entries.SelectMany(entry => entry.Periods),
                        entries.Any(entry => entry.Active && (entry.Stable || entry.Id != entry.GroupId)));
                    remaining.Remove(position);
                    previous.RemoveAll(entries.Contains);
                }
            }

            foreach (var position in remaining)
                Store(position, prefix + position.Id, [], [], false);

            void Store(BiographyPosition position, string id, IEnumerable<string> aliases, IEnumerable<BiographyPeriod> matched,
                bool alreadyActive)
            {
                var periods = matched.Append(BiographyPeriod.From(position)).Distinct().ToArray();
                var fallback = GetLegacyKeys(position, periods).Where(orphanWithdrawals.Contains).ToArray();
                var references = id == groupId ? [] : reused.Where(row => periods.Contains(BiographyPeriod.Parse((string)row["period"])))
                    .Select(row => (string)row["documentId"]).Distinct(StringComparer.Ordinal).ToArray();
                resolved.Add(position.Id, new BiographyPositionIdentity(id, groupId,
                    aliases.Where(alias => alias != id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                    periods.Select(period => $"{period.Start}|{period.End}").ToArray(), fallback, roleWideWithdrawals,
                    alreadyActive ? [] : unattributedWithdrawals, references));
            }
        }
        return resolved;

        IEnumerable<string> GetLegacyKeys(BiographyPosition position, IEnumerable<BiographyPeriod> periods) =>
            periods.SelectMany(period => EcologieBiographyConnector.LegacyPeriodIds(position, period.Start, period.End))
                .Select(id => prefix + id).Distinct(StringComparer.Ordinal);
    }

    private sealed record BiographyPositionIdentity(string Id, string GroupId, string[] Aliases, string[] Periods,
        string[] LegacyWithdrawals, string[] RoleWideWithdrawals, string[] UnattributedWithdrawals, string[] References);

    private sealed record BiographyPositionHistory(string Id, string GroupId, bool Stable, string[] Aliases, string? LegacyId,
        string? ObservedAt, BiographyPeriod[] Periods, bool Purged, bool RoleWide, bool Active, string[] WithdrawalKeys)
    {
        public int Similarity(BiographyPosition position)
        {
            var incoming = BiographyPeriod.From(position);
            var dated = Periods.Where(period => period.IsDated).ToArray();
            if (dated.Length == 0)
                return Periods.Max(period => period.Similarity(incoming));
            if (dated.Contains(incoming))
                return BiographyPeriod.Exact;
            // An ended observation limits earlier open dates for the same assignment.
            var ended = dated.Where(period => period.End.Length > 0).ToArray();
            return (ended.Length == 0 ? dated : ended).Max(period => period.Similarity(incoming));
        }
    }

    private readonly record struct BiographyPeriod(string Start, string End)
    {
        public const int Exact = 3;
        public bool IsDated => Start.Length > 0 || End.Length > 0;

        public static BiographyPeriod From(BiographyPosition position) => new(position.StartsAt ?? "", position.EndsAt ?? "");

        public static BiographyPeriod Parse(string value)
        {
            var bounds = value.Split('|', 2);
            return new BiographyPeriod(bounds[0], bounds[1]);
        }

        public int Similarity(BiographyPeriod other)
        {
            if (this == other)
                return Exact;
            if (LatestBeforeEarliest(End, other.Start) || LatestBeforeEarliest(other.End, Start))
                return 0;
            if (SameBoundary(Start, other.Start) || SameBoundary(End, other.End))
                return 2;
            // A shared interval must be established even at the coarsest published precision.
            if (LatestBeforeEarliest(Start, other.End) && LatestBeforeEarliest(other.Start, End))
                return 1;
            // Explicitly overlapping ongoing observations can identify a correction when the match is unique.
            if (!IsDated || !other.IsDated || (End.Length == 0 && other.End.Length == 0))
                return 1;
            return 0;
        }

        private static bool SameBoundary(string left, string right) => left.Length > 0 && right.Length > 0 &&
            (left.StartsWith(right, StringComparison.Ordinal) || right.StartsWith(left, StringComparison.Ordinal));

        private static bool LatestBeforeEarliest(string start, string end) => start.Length > 0 && end.Length > 0 &&
            Bound(start, latest: true) < Bound(end, latest: false);

        private static DateOnly Bound(string value, bool latest)
        {
            var day = DateOnly.ParseExact(value + (value.Length switch { 4 => "-01-01", 7 => "-01", _ => "" }),
                "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!latest || value.Length == 10)
                return day;
            return value.Length == 4 ? new DateOnly(day.Year, 12, 31) : new DateOnly(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month));
        }
    }
}
