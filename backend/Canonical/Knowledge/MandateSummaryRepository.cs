using System.Text.Json;
using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.MandateSummaryProjection;

namespace Demotrack.Canonical.Knowledge;

internal sealed class MandateSummaryRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private static readonly JsonSerializerOptions Fields = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    // The marker is consumed in the same transaction as the recheck.
    internal async Task<Guid[]> TakeRecoveryBatchesAsync() =>
        (await db.QueryAsync<Guid>(new CommandDefinition("""
            DELETE FROM operations.mandate_summary_recovery RETURNING batch_id
            """, transaction: tx, cancellationToken: token))).ToArray();

    internal async Task<string[]> LockAsync(ProjectionChange change)
    {
        // Ordinary unrelated batches have no typed inputs and no derived
        // withdrawal. Avoid visiting the historical register in that case.
        if (change.Batches.Length != 0 && !await db.ExecuteScalarAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM ingestion.mandate_summary_input WHERE batch_id = ANY(@Batches)) OR
                   EXISTS (SELECT FROM ingestion.withdrawal WHERE changed_in = pg_current_xact_id_if_assigned()) OR
                   EXISTS (SELECT FROM knowledge.document_analysis_binding WHERE changed_in = pg_current_xact_id_if_assigned()) OR
                   EXISTS (SELECT FROM knowledge.identity_candidate WHERE changed_in = pg_current_xact_id_if_assigned()
                           AND method NOT IN ('mandate_summary', 'named_document_citation'))
            """, change)))
            return [];

        async Task<(string Name, long Block)[]> ReadAsync() =>
            (await db.QueryAsync<(string, long)>(Command(ChangedNames, change))).ToArray();

        var affected = await ProjectionLocks.AcquireAsync(db, tx, ReadAsync, row => row.Block, token);
        return affected.Select(row => row.Name).ToArray();
    }

    internal async Task<long[]> PreviousObservationsAsync(string[] names) =>
        (await db.QueryAsync<long>(Command("""
            SELECT DISTINCT endpoint.id FROM knowledge.identity_candidate d
            CROSS JOIN LATERAL (VALUES (d.claim_observation_id), (d.decision_observation_id)) endpoint(id)
            WHERE (d.method, d.rule_version) = ('mandate_summary', 1) AND competition_scope = ANY(@names)
            """, new { names }))).ToArray();

    internal async Task<List<Witness>> WitnessesAsync(string[] names) =>
        (await db.QueryAsync<Witness>(Command(CurrentWitnesses, new { names }))).AsList();

    internal Task SaveSupportsAsync(IEnumerable<Support> supports) => db.ExecuteAsync(Command("""
        INSERT INTO knowledge.mandate_summary_support (claim_observation_id, decision_observation_id, canonical_observation_id,
            alias_observation_id, register_organization_id, summary_organization_id, support_ids)
        SELECT * FROM jsonb_to_recordset(@supports::jsonb) AS proof(claim_observation_id bigint, decision_observation_id bigint,
            canonical_observation_id bigint, alias_observation_id bigint, register_organization_id bigint,
            summary_organization_id bigint, support_ids bigint[])
        ON CONFLICT DO NOTHING
        """, new { supports = JsonSerializer.Serialize(supports, Fields) }));

    private const string ChangedNames = """
        WITH RECURSIVE inputs AS MATERIALIZED (
            SELECT observation_id, batch_id, name FROM ingestion.mandate_summary_dependency
        ),
        """ + ProjectionChange.ChangedObservations + """
        , owners AS (
            SELECT DISTINCT endpoint.id AS entity_id FROM knowledge.identity_candidate d
            CROSS JOIN LATERAL (VALUES (d.claimant_id), (d.subject_id)) endpoint(id)
            WHERE d.changed_in = pg_current_xact_id_if_assigned()
              AND d.method NOT IN ('mandate_summary', 'named_document_citation')
        ), seeds AS (
            SELECT dependency.name FROM inputs dependency WHERE dependency.observation_id IN (SELECT id FROM changed)
            UNION
            SELECT input.name FROM withdrawals w
            JOIN ingestion.batch b ON b.source = w.source
            JOIN ingestion.mandate_summary_input input ON input.batch_id = b.id
            WHERE w.scope = 'observation' AND w.external_id = 'canonical:person:' || input.person_key
            UNION
            SELECT input.name FROM owners
            JOIN knowledge.identity_evidence evidence ON evidence.entity_id = owners.entity_id
            JOIN ingestion.mandate_summary_input input ON input.holder_id = evidence.observation_id
        ), holders AS MATERIALIZED (
            SELECT DISTINCT input.name, e.entity_id
            FROM ingestion.mandate_summary_input input
            JOIN knowledge.identity_evidence e ON e.observation_id = input.holder_id
        ), spellings AS MATERIALIZED (
            SELECT name, entity_id FROM holders
            UNION ALL
            SELECT holder.name, pair.canonical_id
            FROM holders holder JOIN knowledge.confirmed_identity_pair pair ON pair.alias_id = holder.entity_id
            WHERE pair.method NOT IN ('mandate_summary', 'named_document_citation')
        ), affected(name) AS (
            SELECT name FROM seeds
            UNION
            -- Include all spellings held by independently connected witnesses.
            -- Only the live proof readers can then establish their identity.
            SELECT peer.name FROM affected a
            JOIN spellings holder ON holder.name = a.name
            JOIN spellings peer ON peer.entity_id = holder.entity_id AND peer.name <> a.name
        )
        SELECT name, hashtextextended(name, 515) FROM affected
        """;

    private const string CurrentWitnesses = """
        WITH summaries AS MATERIALIZED (
            SELECT DISTINCT input.name FROM ingestion.mandate_summary_input input
            JOIN ingestion.batch b ON b.id = input.batch_id
            JOIN knowledge.source_projection current ON (current.source, current.revision) = (b.source, b.revision)
            WHERE input.summary AND input.name = ANY(@names)
        )
        SELECT person.entity_id AS Entity, b.id AS Batch, input.observation_id AS Observation, input.holder_id AS Holder,
               input.employer_id AS Employer, input.name, input.given_name AS GivenName, input.family_name AS FamilyName, input.chamber,
               input.summary, input.effective_from::timestamp AS Starts, input.effective_to::timestamp AS Ends,
               input.effective_from_precision AS StartPrecision, input.effective_to_precision AS EndPrecision,
               input.temporal_status AS Status, input.temporal_conflict AS Conflict,
               proof.assertion_kind = 'official_record' AND holder_proof.assertion_kind = 'official_record'
                   AND employer_proof.assertion_kind = 'official_record' AND btrim(proof.locator) <> ''
                   AND btrim(holder_proof.locator) <> '' AND btrim(employer_proof.locator) <> ''
                   AND read_model.observation_is_published(input.observation_id)
                   AND read_model.observation_is_published(input.holder_id)
                   AND read_model.observation_is_published(input.employer_id)
                   AND (NOT input.summary OR linked.document_id IS NOT NULL)
                   AND coalesce(linked.document_id, b.document_id) = d.id
                   AND coalesce(person_doc.document_id, b.document_id) = d.id
                   AND coalesce(org_doc.document_id, b.document_id) = d.id AS PublicProof,
               ingestion.mandate_summary_withdrawn(input.holder_id, input.employer_id, NOT input.summary) AS Withdrawn,
               b.source, d.id AS Document, d.producer, d.sha256, d.url
        FROM summaries
        JOIN ingestion.mandate_summary_input input ON input.name = summaries.name
        JOIN ingestion.batch b ON b.id = input.batch_id AND b.publication_scope = ''
        JOIN knowledge.source_projection current ON (current.source, current.revision) = (b.source, b.revision)
        JOIN ingestion.observation proof ON proof.id = input.observation_id
        JOIN ingestion.observation holder_proof ON holder_proof.id = input.holder_id
        JOIN ingestion.observation employer_proof ON employer_proof.id = input.employer_id
        JOIN read_model.projected_identity person ON person.observation_id = input.holder_id
        LEFT JOIN ingestion.observation_document linked ON linked.observation_id = input.observation_id
        LEFT JOIN ingestion.observation_document person_doc ON person_doc.observation_id = input.holder_id
        LEFT JOIN ingestion.observation_document org_doc ON org_doc.observation_id = input.employer_id
        JOIN ingestion.document d ON d.id = CASE WHEN input.summary THEN coalesce(linked.document_id, b.document_id) ELSE b.document_id END
            AND d.source = b.source
        """;
}
