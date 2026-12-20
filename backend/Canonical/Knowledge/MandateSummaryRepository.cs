using System.Text.Json;
using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.MandateSummaryProjection;

namespace Demotrack.Canonical.Knowledge;

internal sealed class MandateSummaryRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private static readonly JsonSerializerOptions Fields = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    internal async Task<string[]> LockAsync(ProjectionChange change)
    {
        // Ordinary unrelated batches have no typed inputs and no derived
        // withdrawal. Avoid visiting the historical register in that case.
        if (change.Batches.Length != 0 && !await db.ExecuteScalarAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM ingestion.mandate_summary_input WHERE batch_id = ANY(@Batches)) OR
                   EXISTS (SELECT FROM ingestion.withdrawal WHERE changed_in = pg_current_xact_id_if_assigned()) OR
                   EXISTS (SELECT FROM knowledge.document_analysis_binding WHERE changed_in = pg_current_xact_id_if_assigned())
            """, change)))
            return [];

        var names = (await db.QueryAsync<string>(Command(ChangedNames, change))).ToArray();
        if (names.Length != 0)
            await db.ExecuteAsync(Command("""
                SELECT pg_advisory_xact_lock(hashtextextended(name, 515))
                FROM unnest(@names::text[]) touched(name) ORDER BY name
                """, new { names }));
        return names;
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
        WITH inputs AS NOT MATERIALIZED (
            SELECT observation_id, batch_id FROM ingestion.mandate_summary_dependency
        ),
        """ + ProjectionChange.ChangedObservations + """
        SELECT DISTINCT dependency.name FROM changed c
        JOIN ingestion.mandate_summary_dependency dependency ON dependency.observation_id = c.id
        UNION
        SELECT input.name FROM withdrawals w
        JOIN ingestion.batch b ON b.source = w.source
        JOIN ingestion.mandate_summary_input input ON input.batch_id = b.id
        WHERE w.scope = 'observation' AND w.external_id = 'canonical:person:' || input.person_key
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
