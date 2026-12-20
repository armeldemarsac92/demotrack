using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class PositionHistoryRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    internal async Task<PositionCorrection[]> ReadCorrectionsAsync(string source)
    {
        var recorded = await db.QueryAsync<string>(Command("""
            SELECT DISTINCT item.value::text
            FROM ingestion.position_snapshot s JOIN ingestion.batch b ON b.id = s.batch_id
            CROSS JOIN LATERAL jsonb_array_elements(s.corrections) item
            WHERE b.source = @source AND s.corrections <> '[]'::jsonb
              AND NOT coalesce((
                  SELECT bool_and(v.suspended_at IS NOT NULL)
                  FROM knowledge.position_correction_review review
                  JOIN ingestion.position_revision v ON v.relation_id = review.position_relation_id
                  WHERE review.correction = item.value AND review.state = 'confirmed'
              ), false)
            """, new { source }));
        return recorded.Select(row => JsonSerializer.Deserialize<PositionCorrection>(row)!).ToArray();
    }

    internal Task<bool> HasChangedCorrectionEvidenceAsync(long[] members, string configurationFingerprint) =>
        db.ExecuteScalarAsync<bool>(Command("""
            WITH latest AS (
                SELECT DISTINCT ON (document_id, correction) document_id, state, evidence_fingerprint
                FROM knowledge.position_correction_review
                WHERE document_id = ANY(@members) AND configuration_fingerprint = @configurationFingerprint
                ORDER BY document_id, correction, id DESC
            )
            SELECT EXISTS (SELECT FROM latest
                JOIN ingestion.available_document_reading d ON d.id = latest.document_id
                CROSS JOIN LATERAL knowledge.position_correction_evidence(d.id) evidence
                WHERE latest.state = 'pending' AND latest.evidence_fingerprint <> evidence.fingerprint)
            """, new { members, configurationFingerprint }));

    // The source lock protects the read and append. Keep the earlier judgment
    // when an authorization, a correction or its supporting answers change.
    internal Task RecordReviewAsync(long documentId, PositionCorrection correction, string configurationFingerprint,
        long? obsolete, string? reason, long? relationId) =>
        db.ExecuteAsync(Command("""
            INSERT INTO knowledge.position_correction_review(document_id, correction, configuration_fingerprint,
                obsolete_observation_id, reason, attempts, evidence_fingerprint, position_relation_id)
            SELECT @documentId, @correction::jsonb, @configurationFingerprint, @obsolete, @reason, evidence.attempts, evidence.fingerprint, @relationId
            FROM knowledge.position_correction_evidence(@documentId) evidence
            LEFT JOIN LATERAL (
                SELECT * FROM knowledge.position_correction_review
                WHERE document_id = @documentId AND correction = @correction::jsonb
                ORDER BY id DESC LIMIT 1
            ) prior ON true
            WHERE (prior.configuration_fingerprint, prior.obsolete_observation_id, prior.reason, prior.evidence_fingerprint, prior.position_relation_id)
                IS DISTINCT FROM (@configurationFingerprint, @obsolete::bigint, @reason::text, evidence.fingerprint, @relationId::bigint)
            """, new { documentId, correction = JsonSerializer.Serialize(correction), configurationFingerprint, obsolete, reason, relationId }));

    internal async Task<ObservationSnapshot> BindWithdrawalsAsync(ObservationSnapshot input, PositionCorrection[] changes) =>
        PositionCorrections.BindWithdrawals(input, changes.Concat(await ReadCorrectionsAsync(input.Source)));

    internal async Task<Dictionary<long, string?>> ReadAsync(ObservationSnapshot input, Guid previous, HashSet<string> incoming)
    {
        incoming.UnionWith(input.Corrections.Select(c => c.ObsoleteKey));
        await RegisterPreviousRosterAsync(previous, input.Source);

        // The last accepted complete roster already incorporates the corrections
        // and omissions of its predecessors, independently of event delivery.
        var missing = await db.QueryAsync<PositionHistory.Episode>(Command("""
            WITH missing AS MATERIALIZED (
                SELECT coalesce(prior.origin_id, o.id) AS id
                FROM ingestion.batch b
                JOIN ingestion.position_snapshot roster ON roster.batch_id = b.id
                JOIN ingestion.observation o ON o.batch_id = b.id AND o.kind = 'position'
                LEFT JOIN ingestion.position_history prior ON prior.observation_id = o.id
                WHERE b.id = @previous AND b.source = @Source AND b.publication_scope = ''
                  AND b.publication_mode = 'snapshot' AND b.rejected = 0
                  AND NOT (o.external_id = ANY(@keys))
            )
            SELECT role.observation_id AS "Id", role.temporal_status AS "Status",
                   role.person_key AS "Person", person.given_name AS "Given", person.family_name AS "Family",
                   person.observation_id AS "Holder", role.organization_key AS "Office", org.observation_id AS "Organization",
                   org.organization_kind AS "OrganizationKind", org.registry_identifiers AS "Identifiers"
            FROM missing m
            JOIN ingestion.position_observation role ON role.observation_id = m.id
            JOIN ingestion.batch origin ON origin.id = role.batch_id AND origin.source = @Source
            JOIN ingestion.person_observation person
              ON (person.batch_id, person.source_entity_id) = (role.batch_id, role.person_key)
            JOIN ingestion.organization_observation org
              ON (org.batch_id, org.source_entity_id) = (role.batch_id, role.organization_key)
            WHERE origin.publication_scope = '' AND origin.publication_mode = 'snapshot'
              AND role.temporal_status <> 'planned' AND NOT role.temporal_conflict AND role.employer_person_key IS NULL
              AND 3 = (
                  SELECT count(*) FROM unnest(ARRAY[role.observation_id, person.observation_id, org.observation_id]) ref(id)
                  JOIN LATERAL (
                      SELECT FROM ingestion.public_observation o
                      WHERE o.id = ref.id AND o.assertion_kind = 'official_record'
                        AND btrim(o.locator) <> '' AND cardinality(o.document_references) > 0
                        AND NOT EXISTS (SELECT FROM ingestion.observation_document l
                            JOIN ingestion.withdrawn_document w ON w.id = l.document_id WHERE l.observation_id = o.id)
                      LIMIT 1
                  ) visible ON true)
            ORDER BY origin.revision DESC, role.observation_id
            """, new { input.Source, previous, keys = incoming.ToArray() }));
        return PositionHistory.Admit(input, missing);
    }

    // The first opt-in can follow a complete roster ingested by an older
    // adapter. Verify that one accepted input, regardless of worker receipts.
    // Individual facts and their participants still need live public proofs.
    private Task RegisterPreviousRosterAsync(Guid previous, string source) =>
        db.ExecuteAsync(Command("""
            INSERT INTO ingestion.position_snapshot(batch_id, input_document_id, corrections)
            SELECT b.id, b.document_id, '[]'::jsonb
            FROM ingestion.batch b
            WHERE b.id = @previous AND b.source = @source AND b.contract_version = @contract
              AND b.publication_scope = '' AND b.publication_mode = 'snapshot' AND b.received > 0 AND b.rejected = 0
              AND NOT EXISTS (SELECT FROM ingestion.position_snapshot WHERE batch_id = @previous)
              AND EXISTS (SELECT FROM events.event_journal j
                  WHERE (j.import_id, j.source, j.revision) = (b.id, b.source, b.revision))
              AND NOT EXISTS (
                  SELECT FROM ingestion.observation o
                  LEFT JOIN ingestion.position_observation p ON p.observation_id = o.id
                  WHERE o.batch_id = b.id AND (
                      o.kind NOT IN ('person', 'organization', 'position') OR o.assertion_kind <> 'official_record'
                      OR (o.visibility <> 'public' AND p.temporal_status IS DISTINCT FROM 'planned')
                      OR (o.kind = 'position' AND (p.organization_key IS NULL OR p.employer_person_key IS NOT NULL
                          -- A typed mandate can supersede an earlier affiliation marker.
                          -- The marker itself is never carried as a current affiliation.
                          OR (p.affiliation_identity_role IS NOT NULL AND p.mandate_basis IS NULL)))
                      OR EXISTS (SELECT FROM ingestion.named_act WHERE observation_id = o.id)
                      OR EXISTS (SELECT FROM ingestion.act_registration WHERE observation_id = o.id)
                      OR EXISTS (SELECT FROM ingestion.observation_document WHERE observation_id = o.id)))
            """, new { previous, source, contract = ObservationSnapshot.ContractVersion }));

    private static readonly JsonSerializerOptions Stored = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter() }
    };

    // The common writer checks the combined roster, including restrictions on
    // a participant supplied by the incoming edition.
    internal async Task<Observation[]> RestoreAsync(Dictionary<long, string?> admitted)
    {
        var rows = await db.QueryAsync<(string Kind, string Payload)>(Command("""
            SELECT o.kind, (coalesce(to_jsonb(p), to_jsonb(org), to_jsonb(role))
                || jsonb_build_object(
                    'evidence', to_jsonb(o) || jsonb_build_object('references', o.document_references),
                    'acronym', org.published_acronym,
                    'temporal_status', selected.status,
                    'mandate', CASE WHEN role.mandate_basis IS NOT NULL THEN jsonb_build_object(
                        'basis', role.mandate_basis, 'role', role.mandate_role, 'authorities', role.mandate_authorities) END,
                    'mandate_period', to_jsonb(period),
                    'function_start_locator', period.function_start_locator,
                    'function_end_locator', period.function_end_locator))::text
            FROM unnest(@ids, @statuses::text[]) selected(id, status)
            JOIN ingestion.observation o ON o.id = selected.id
            LEFT JOIN ingestion.person_observation p ON p.observation_id = o.id
            LEFT JOIN ingestion.organization_observation org ON org.observation_id = o.id
            LEFT JOIN ingestion.position_observation role ON role.observation_id = o.id
            LEFT JOIN ingestion.mandate_period period ON period.observation_id = o.id
            ORDER BY o.id
            """, new { ids = admitted.Keys.ToArray(), statuses = admitted.Values.ToArray() }));
        var observations = rows.Select(row => row.Kind switch
        {
            "person" => (Observation)JsonSerializer.Deserialize<PersonObservation>(row.Payload, Stored)!,
            "organization" => JsonSerializer.Deserialize<OrganizationObservation>(row.Payload, Stored)!,
            "position" => JsonSerializer.Deserialize<PositionObservation>(row.Payload, Stored)!,
            _ => throw new InvalidDataException("Type d’observation incompatible avec un annuaire.")
        }).ToArray();
        if (observations.Length != admitted.Count)
            throw new InvalidDataException("L’origine d’une fonction admise est introuvable.");
        return observations;
    }

    // The receipt describes a collection of distinct original documents.
    // Its internal URN cannot be used as evidence. Withdrawal keys follow
    // each document, so withdrawing the new roster does not retire the old one.
    internal Task<long> ManifestAsync(long input, long revision, IEnumerable<long> admitted) =>
        db.QuerySingleAsync<long>(Command("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
            SELECT source, 'position-history', 'collection:' || @revision, producer, title,
                   'urn:demotrack:position-history:' || source || ':' || @revision, license, collected_at,
                   encode(sha256(convert_to(jsonb_build_array(sha256, @origins)::text, 'UTF8')), 'hex')
            FROM ingestion.document WHERE id = @input RETURNING id
            """, new { input, revision, origins = admitted.Order().ToArray() }));

    internal async Task SaveAsync(Guid batchId, long? documentId, PositionCorrection[] changes, long[] ids)
    {
        await db.ExecuteAsync(Command("""
            INSERT INTO ingestion.position_snapshot(batch_id, input_document_id, corrections)
            SELECT id, coalesce(@documentId, document_id), @corrections::jsonb FROM ingestion.batch WHERE id = @batchId
            """, new { batchId, documentId, corrections = JsonSerializer.Serialize(changes) }));
        if (ids.Length == 0)
            return;

        await db.ExecuteAsync(Command(AttachOrigins, new { batchId, documentId, ids }));
    }

    private const string AttachOrigins = """
        -- An already approved individual document can predate the history index.
        INSERT INTO ingestion.position_snapshot(batch_id, input_document_id, corrections)
        SELECT DISTINCT b.id, b.document_id, '[]'::jsonb
        FROM ingestion.observation o JOIN ingestion.batch b ON b.id = o.batch_id
        JOIN ingestion.observation_document l ON l.observation_id = o.id
        WHERE o.id = ANY(@ids)
        ON CONFLICT DO NOTHING;

        WITH history AS (
            INSERT INTO ingestion.position_history(observation_id, batch_id, origin_id, origin_batch)
            SELECT admitted.id, @batchId, origin.id, origin.batch_id
            FROM ingestion.observation origin
            JOIN ingestion.observation admitted ON admitted.batch_id = @batchId AND admitted.external_id = origin.external_id
            WHERE origin.id = ANY(@ids)
            RETURNING observation_id, origin_id, origin_batch
        ), aliases AS (
            INSERT INTO ingestion.observation_withdrawal_key(observation_id, scope, external_id, carry_forward)
            SELECT h.observation_id, alias.scope, alias.external_id, alias.carry_forward
            FROM history h JOIN ingestion.observation_withdrawal_key alias ON alias.observation_id = h.origin_id
            ON CONFLICT (observation_id, scope, external_id) DO UPDATE SET carry_forward = EXCLUDED.carry_forward
        ), exclusions AS (
            INSERT INTO ingestion.observation_exclusion_group(observation_id, group_key, member_key, member_aliases)
            SELECT h.observation_id, g.group_key, g.member_key, g.member_aliases
            FROM history h JOIN ingestion.observation_exclusion_group g ON g.observation_id = h.origin_id
        )
        INSERT INTO ingestion.observation_document(observation_id, document_id)
        SELECT o.id, coalesce(linked.document_id, origin.document_id, @documentId)
        FROM ingestion.observation o
        LEFT JOIN history h ON h.observation_id = o.id
        LEFT JOIN ingestion.batch origin ON origin.id = h.origin_batch
        LEFT JOIN ingestion.observation_document linked ON linked.observation_id = h.origin_id
        WHERE o.batch_id = @batchId AND @documentId::bigint IS NOT NULL;

        -- The original source visibility contract also checks linked files
        -- on restored installations whose snapshot checks predate attachments.
        INSERT INTO ingestion.observation_withdrawal_key(observation_id, scope, external_id, carry_forward)
        SELECT proof.id, 'document', key, false
        FROM ingestion.observation proof
        JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
        JOIN ingestion.document doc ON doc.id = linked.document_id
        CROSS JOIN LATERAL unnest(doc.withdrawal_keys) keys(key)
        WHERE proof.batch_id = @batchId AND key IS NOT NULL AND key <> ''
        ON CONFLICT DO NOTHING
        """;
}
