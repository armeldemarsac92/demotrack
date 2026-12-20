using System.Text.Json;
using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.GovernmentIdentityProjection;

namespace Demotrack.Canonical.Knowledge;

internal sealed class GovernmentIdentityRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private CommandDefinition Command(string sql, object? args = null) => new(sql, args, tx, cancellationToken: token);

    internal Task<IEnumerable<Appointment>> ReadAppointmentsAsync(string[] names) => db.QueryAsync<Appointment>(Command("""
        WITH candidates AS MATERIALIZED (
            SELECT decision.observation_id
            FROM ingestion.person_observation person
            CROSS JOIN LATERAL (
                SELECT observation_id FROM ingestion.nominal_decision_observation
                WHERE (batch_id, person_key) = (person.batch_id, person.source_entity_id)
                  AND (government_role IS NOT NULL OR government_capacity IS NOT NULL) AND decision_kind = 'nomination' OFFSET 0
            ) decision
            WHERE person.normalized_name = ANY(@names)
        )
        SELECT a.observation_id AS Id, a.subject_id AS PersonId, a.person_observation_id AS PersonProof,
               a.normalized_name AS NormalizedName, knowledge.official_holder_role_key(person.given_name || ' ' || person.family_name) AS Holder,
               a.role, a.text_id AS TextId, a.article_id AS ArticleId, a.signed_on AS SignedOn, a.published_on AS PublishedOn,
               n.effective_on AS EffectiveOn, n.government_capacity IS NOT DISTINCT FROM 'head' AS HeadsGovernment,
               CASE WHEN n.effective_on IS NULL THEN ingestion.silent_act_articles(a.observation_id) END AS SilentActArticles,
               batch.source, doc.producer, doc.sha256 AS Digest,
               ARRAY(SELECT reference FROM knowledge.government_appointment_reference(a.identifier_authority, a.text_id, a.article_id) reference) AS OfficialReferences
        FROM candidates candidate
        JOIN ingestion.nominal_decision_observation n USING (observation_id)
        JOIN LATERAL (
            SELECT * FROM knowledge.holder_appointment WHERE observation_id = candidate.observation_id OFFSET 0
        ) a USING (observation_id)
        JOIN ingestion.person_observation person ON person.observation_id = a.person_observation_id
        JOIN ingestion.batch batch ON batch.id = n.batch_id
        LEFT JOIN ingestion.observation_document linked ON linked.observation_id = a.observation_id
        JOIN ingestion.document doc ON doc.id = coalesce(linked.document_id, batch.document_id)
        WHERE (n.government_role IS NOT NULL OR n.government_capacity IS NOT NULL) AND n.decision_kind = 'nomination'
          AND a.text_id <> '' AND a.article_id <> ''
          AND EXISTS (SELECT FROM knowledge.government_appointment_reference(a.identifier_authority, a.text_id, a.article_id))
          AND knowledge.candidate_is_current('appointment', a.observation_id, 'attested-role', NULL, NULL, a.published_on)
        """, new { names }));

    internal async Task<ILookup<long, Position>> ReadPositionsAsync(IEnumerable<Appointment> appointments, string block)
    {
        var inputs = appointments.Select(a => new { a.Id, a.NormalizedName, a.StartsOn, Urls = a.References }).ToArray();
        if (inputs.Length == 0)
            return Array.Empty<Position>().ToLookup(p => p.AppointmentId);
        var rows = await db.QueryAsync<Position>(Command("""
            WITH hits AS MATERIALIZED (
                SELECT appointment.id AS appointment_id, hit.observation_id, hit.targets
                FROM jsonb_to_recordset(@inputs::jsonb) AS appointment(id bigint, normalized_name text, starts_on date, urls text[])
                CROSS JOIN LATERAL (
                    SELECT member.observation_id, count(*) OVER () AS targets
                    FROM knowledge.reconciliation_candidates('public', 'episode', CASE WHEN @block = 'holder-reference' THEN ARRAY(
                        SELECT ROW('holder-reference', jsonb_build_array(appointment.normalized_name, url)::text)::knowledge.reconciliation_block_key
                        FROM unnest(appointment.urls) url
                    ) ELSE ARRAY[
                        ROW('holder-day', jsonb_build_array(appointment.normalized_name, appointment.starts_on)::text)::knowledge.reconciliation_block_key
                    ] END, NULL) member
                ) hit
            )
            SELECT hit.appointment_id AS AppointmentId, hit.targets, position.observation_id AS Id, position.person_id AS PersonId,
                   holder.observation_id AS PersonProof, office.observation_id AS OfficeProof,
                   knowledge.official_holder_role_key(holder.given_name || ' ' || holder.family_name) AS Holder,
                   knowledge.official_holder_role_key(position.title) AS Role, knowledge.official_holder_role_key(office.display_name) AS Office,
                   position.source, detail.batch_id AS BatchId, document.producer, document.sha256 AS Digest,
                   position.assertion_kind AS Assertion, position.position_kind AS Kind, position.temporal_status AS Status,
                   position.observed_on AS ObservedOn, position.effective_from AS EffectiveFrom, position.effective_to AS EffectiveTo,
                   detail.effective_from_precision AS EffectiveFromPrecision, detail.temporal_conflict AS TemporalConflict,
                   position.document_references AS DocumentReferences, filing.observation_id AS FilingId,
                   filing.declaration_kind AS FilingKind, filing.locator AS FilingLocator,
                   filing_document.producer AS FilingProducer, filing_document.sha256 AS FilingDigest
            FROM hits hit
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.supported_position candidate
                WHERE candidate.observation_id = hit.observation_id OFFSET 0
            ) position
            JOIN ingestion.position_observation detail ON detail.observation_id = hit.observation_id
            JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (detail.batch_id, detail.person_key)
            JOIN ingestion.organization_observation office ON (office.batch_id, office.source_entity_id) = (detail.batch_id, detail.organization_key)
            LEFT JOIN ingestion.observation_document linked ON linked.observation_id = hit.observation_id
            JOIN ingestion.document document ON document.id = coalesce(linked.document_id, position.document_id)
            JOIN ingestion.observation proof ON proof.id = hit.observation_id
            LEFT JOIN LATERAL (
                SELECT * FROM read_model.declaration candidate
                WHERE @block = 'holder-day'
                  AND (candidate.person_id, candidate.document_id, candidate.external_id) = (position.person_id, position.document_id, proof.source_record_id)
                  AND read_model.observation_is_published(candidate.observation_id)
                OFFSET 0
            ) filing ON true
            LEFT JOIN ingestion.observation_document filing_link ON filing_link.observation_id = filing.observation_id
            LEFT JOIN ingestion.document filing_document ON filing_document.id = coalesce(filing_link.document_id, filing.document_id)
            WHERE read_model.observation_is_published(position.observation_id)
              AND (@block <> 'holder-reference' OR NOT EXISTS (
                  SELECT FROM ingestion.withdrawn_person_profile WHERE id = position.person_id))
              AND read_model.observation_is_published(holder.observation_id)
              AND read_model.observation_is_published(office.observation_id)
            """, new { inputs = JsonSerializer.Serialize(inputs, Wire), block }));
        return rows.ToLookup(p => p.AppointmentId);
    }

    internal async Task<bool> SaveAsync(IEnumerable<Decision> decisions, string[] names, string origin)
    {
        var rows = decisions.Select(d =>
        {
            var (appointment, assignment, mandate, reference) = d.Dossier;
            return new
            {
                HolderName = appointment.NormalizedName,
                CanonicalId = assignment.PersonId,
                AppointedId = appointment.PersonId,
                DeclarantId = mandate.PersonId,
                AssignmentId = assignment.Id,
                AppointmentId = appointment.Id,
                MandateId = mandate.Id,
                FilingId = mandate.FilingId!.Value,
                ReferenceId = $"{appointment.TextId}#{appointment.ArticleId}",
                OfficialReference = reference,
                appointment.StartsOn,
                appointment.UsesSignature,
                appointment.SilentActArticles,
                SupportIds = new[] { appointment.Id, appointment.PersonProof, assignment.Id, assignment.PersonProof, assignment.OfficeProof,
                    mandate.Id, mandate.PersonProof, mandate.OfficeProof, mandate.FilingId.Value }.Distinct().Order(),
                d.State
            };
        });
        var changed = await db.ExecuteAsync(Command($"""
            UPDATE knowledge.government_dossier_resolution current SET retired_at = clock_timestamp(), retired_origin = @origin
            WHERE retired_at IS NULL AND holder_name = ANY(@names) AND NOT EXISTS (
                SELECT FROM {Rows}
                WHERE (next.holder_name, next.canonical_id, next.appointed_id, next.declarant_id,
                       next.assignment_id, next.appointment_id, next.mandate_id, next.filing_id,
                       next.reference_id, next.official_reference, next.starts_on, next.uses_signature, next.silent_act_articles,
                       next.support_ids, next.state) IS NOT DISTINCT FROM
                      (current.holder_name, current.canonical_id, current.appointed_id, current.declarant_id,
                       current.assignment_id, current.appointment_id, current.mandate_id, current.filing_id,
                       current.reference_id, current.official_reference, current.starts_on, current.uses_signature, current.silent_act_articles,
                       current.support_ids, current.state)
            );
            INSERT INTO knowledge.government_dossier_resolution(holder_name, canonical_id, appointed_id, declarant_id,
                assignment_id, appointment_id, mandate_id, filing_id, reference_id, official_reference, starts_on,
                uses_signature, silent_act_articles, support_ids, state, rule_version, origin)
            SELECT next.*, 2, @origin FROM {Rows}
            ON CONFLICT (assignment_id, appointment_id, mandate_id, filing_id, rule_version) WHERE retired_at IS NULL DO NOTHING;
            """, new { decisions = JsonSerializer.Serialize(rows, Wire), names, origin }));
        return changed > 0;
    }

    private const string Rows = """
        jsonb_to_recordset(@decisions::jsonb) AS next(holder_name text, canonical_id uuid, appointed_id uuid, declarant_id uuid,
            assignment_id bigint, appointment_id bigint, mandate_id bigint, filing_id bigint,
            reference_id text, official_reference text, starts_on date, uses_signature boolean, silent_act_articles text[],
            support_ids bigint[], state text)
        """;
}
