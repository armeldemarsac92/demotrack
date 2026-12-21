using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.DirectoryVisibility;

namespace Demotrack.Canonical.Knowledge;

internal sealed class PersonRecordRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? parameters = null) =>
        new(sql, parameters, tx, cancellationToken: token);

    internal Task LockAsync() => db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));

    internal Task<bool> AffectedAsync(Guid[] batches) => db.ExecuteScalarAsync<bool>(Command("""
        SELECT EXISTS (SELECT FROM ingestion.person_observation WHERE batch_id = ANY(@batches))
            OR EXISTS (SELECT FROM knowledge.identity_candidate WHERE changed_in = pg_current_xact_id_if_assigned())
        """, new { batches }));

    internal async Task<HashSet<IdentityDecision>> PreviousAsync() =>
        (await db.QueryAsync<IdentityDecision>(Command("""
            SELECT claimant_id AS ClaimantId, subject_id AS SubjectId, claim_observation_id AS ClaimObservationId,
                   decision_observation_id AS DecisionObservationId, reference_id AS ReferenceId,
                   state, competition_scope AS CompetitionScope
            FROM knowledge.identity_candidate WHERE method = @method AND rule_version = 1 AND state = 'confirmed'
            """, new { method = PersonRecordResolution.Method }))).ToHashSet();

    // Select repeated keys before looking up public rights and documents. The
    // date stays in the fact table and is never part of a persistent key.
    internal async Task<Guid[]> CandidatesAsync() =>
        (await db.QueryAsync<Guid>(Command("""
            WITH indexed AS MATERIALIZED (
                SELECT entry.entity_id, person.normalized_name_parts, birth.value
                FROM read_model.projected_identity entry
                JOIN ingestion.person_observation person USING (observation_id)
                LEFT JOIN read_model.admitted_origin origin ON origin.observation_id = entry.observation_id
                JOIN ingestion.person_birth_date birth ON birth.observation_id = coalesce(origin.origin_id, entry.observation_id)
                WHERE birth.precision = 'day' AND person.normalized_name_parts IS NOT NULL
            )
            SELECT entity_id FROM indexed JOIN (
                SELECT normalized_name_parts, value FROM indexed
                GROUP BY normalized_name_parts, value HAVING count(*) > 1
            ) AS repeated USING (normalized_name_parts, value)
            """))).ToArray();

    // The method under review must never become its own anchor, even when
    // it ran on an earlier delivery of the very same observations.
    internal async Task<HashSet<(Guid Root, Guid Alias)>> ConfirmedAsync(Guid[] ids)
    {
        async Task<IEnumerable<(Guid Root, Guid Alias)>> ReadAsync(Guid[] people) =>
            await db.QueryAsync<(Guid, Guid)>(Command("""
                SELECT canonical_id, alias_id FROM knowledge.confirmed_identity_pair
                WHERE method <> @method AND (canonical_id = ANY(@people) OR alias_id = ANY(@people))
                """, new { people, method = PersonRecordResolution.Method }));

        var links = (await ReadAsync(ids)).ToHashSet();
        var related = links.SelectMany(p => new[] { p.Root, p.Alias }).Except(ids).ToArray();
        if (related.Length > 0)
            links.UnionWith(await ReadAsync(related));
        return links;
    }

    internal async Task<PersonRecord[]> RecordsAsync(Guid[] ids) =>
        (await db.QueryAsync<PersonRecord, AttestationOrigin, PersonRecord>(Command($$"""
            {{CurrentDirectoryRevisions}}
            SELECT entry.entity_id AS Id, entry.observation_id AS ObservationId,
                   person.normalized_name_parts[1] AS Given, person.normalized_name_parts[2] AS Family,
                   birth.value::timestamp AS BirthValue, birth.precision AS BirthPrecision,
                   registration.authority, registration.identifier, coalesce(registration.is_primary, false) AS IsPrimary,
                   evidence.assertion_kind AS AssertionKind, document.producer, document.url, document.sha256,
                   entry.source, evidence.external_id AS ObservationKey,
                   birth.original_authority AS Authority, birth.original_reference AS Reference, birth.is_original AS IsOriginal
            FROM read_model.projected_identity entry
            JOIN ingestion.person_observation person USING (observation_id)
            JOIN ingestion.observation evidence ON evidence.id = entry.observation_id
            LEFT JOIN read_model.admitted_origin origin ON origin.observation_id = entry.observation_id
            LEFT JOIN ingestion.person_birth_date birth ON birth.observation_id = coalesce(origin.origin_id, entry.observation_id)
            LEFT JOIN ingestion.person_registration registration ON registration.observation_id = coalesce(origin.origin_id, entry.observation_id)
            LEFT JOIN ingestion.observation_document linked ON linked.observation_id = entry.observation_id
            JOIN ingestion.document document ON document.id = coalesce(linked.document_id, entry.document_id)
            WHERE entry.kind = 'person' AND entry.entity_id = ANY(@ids) AND {{PublicDirectoryEntry}}
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_person_profile WHERE id = entry.entity_id)
            """, new { ids }), (person, origin) => person with { BirthOrigin = origin },
            splitOn: nameof(AttestationOrigin.Authority))).ToArray();

    internal async Task<(Guid Left, Guid Right)[]> ExclusionsAsync() =>
        (await db.QueryAsync<(Guid, Guid)>(Command("""
            SELECT a.id, b.id FROM knowledge.identity_exclusion exclusion
            JOIN knowledge.identity a ON (a.kind, a.source, a.source_entity_id) =
                (exclusion.entity_kind, exclusion.left_source, exclusion.left_id)
            JOIN knowledge.identity b ON (b.kind, b.source, b.source_entity_id) =
                (exclusion.entity_kind, exclusion.right_source, exclusion.right_id)
            WHERE exclusion.entity_kind = 'person' AND exclusion.restored_at IS NULL
            """))).ToArray();
}
