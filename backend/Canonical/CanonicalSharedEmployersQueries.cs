using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static partial class CanonicalSharedEmployers
{
    private sealed class EmploymentRepository(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        private CommandDefinition Command(string sql, object parameters, CancellationToken token) =>
            new(sql, parameters, transaction, commandTimeout: 25, cancellationToken: token);

        internal async Task<List<EmploymentRow>> CandidatesAsync(Selection selection, CancellationToken token)
        {
            var jobs = await new ProfessionalEmploymentRepository(connection, transaction).ReadAsync(token);
            var digits = selection.Term.Replace(" ", "", StringComparison.Ordinal);
            var siren = digits.Length == 9 && digits.All(char.IsAsciiDigit) ? digits : null;
            return (await connection.QueryAsync<EmploymentRow>(Command(Browse, new
            {
                selection.Term,
                selection.After,
                selection.Employer,
                siren,
                kinds = CareerRole.InstitutionalKinds,
                jobIds = jobs.Select(job => job.ObservationId).ToArray(),
                employerIds = jobs.Select(job => job.EmployerId).ToArray(),
                numbers = jobs.Select(job => job.Siren).ToArray(),
                names = jobs.Select(job => job.EmployerName).ToArray(),
                identifierIds = jobs.Select(job => job.IdentifierId).ToArray(),
                registryIds = jobs.Select(job => job.RegistryId).ToArray()
            }, token))).AsList();
        }

        internal async Task<ILookup<long, Proof>> ProofsAsync(long[] evidenceIds, CancellationToken token) =>
            (await connection.QueryAsync<Proof>(Command(ReadProofs, new { evidenceIds }, token))).ToLookup(proof => proof.EvidenceId);
    }

    // The initial index only rules out people with neither a public office nor a possible link.
    // The worker, employer, proof of office and publication rights are rechecked in this snapshot.
    private const string Browse = """
        WITH declared AS MATERIALIZED (
            SELECT * FROM read_model.declared_parliamentary_employment
        ), public_candidates AS MATERIALIZED (
            SELECT candidate.person_id
            FROM (
                SELECT person_id FROM declared
                UNION
                SELECT role.person_id
                FROM ingestion.position_observation AS detail
                JOIN read_model.projected_position AS role ON role.observation_id = detail.observation_id
                WHERE detail.position_kind = 'parliamentary_collaboration' OR detail.observation_id = ANY(@jobIds)
            ) candidate
            WHERE EXISTS (
        """ + "\n" + CareerSearchRepository.InstitutionalCandidates + "\n" + """
                  AND person_id = candidate.person_id OFFSET 0)
            UNION
            SELECT alias_id FROM knowledge.public_link_candidate
            UNION
            SELECT canonical_id FROM knowledge.public_link_candidate
        ), candidates AS MATERIALIZED (
            SELECT employment.observation_id, employment.person_id, employment.employer_person_id AS employer_id,
                   NULL::text AS siren, NULL::text AS employer_source_name,
                   'declared-parliamentary-employment'::text AS relation_type,
                   employment.started_on, employment.started_precision, employment.ended_on, employment.ended_precision,
                   employment.person_observation_id AS declarant_id, employment.declaration_observation_id AS filing_id,
                   ARRAY[employment.employer_observation_id, employment.employer_position_observation_id] AS employer_proofs,
                   ARRAY[employment.person_observation_id, employment.declaration_observation_id,
                         employment.employer_organization_observation_id, employment.employer_observation_id,
                         employment.employer_position_observation_id, employment.chamber_observation_id,
                         employment.canonical_employer_observation_id] AS corroboration_ids
            FROM declared AS employment
            JOIN public_candidates USING (person_id)
            UNION ALL
            SELECT collaboration.observation_id, collaboration.person_id, collaboration.employer_person_id,
                   NULL, NULL, 'official-parliamentary-employment',
                   detail.effective_from, detail.effective_from_precision, detail.effective_to, detail.effective_to_precision,
                   NULL, NULL, ARRAY[employer.observation_id, collaboration.employer_position_observation_id],
                   ARRAY[employer.observation_id, collaboration.employer_position_observation_id]
            FROM ingestion.public_parliamentary_collaboration AS collaboration
            JOIN public_candidates USING (person_id)
            JOIN ingestion.position_observation AS detail ON detail.observation_id = collaboration.observation_id
            JOIN read_model.projected_identity AS employer ON employer.entity_id = collaboration.employer_person_id
            UNION ALL
            SELECT role.observation_id, role.person_id, job.employer_id,
                   job.siren, job.employer_name, 'documented-professional-employment',
                   detail.effective_from, detail.effective_from_precision, detail.effective_to, detail.effective_to_precision,
                   NULL, NULL, ARRAY[job.identifier_id, job.registry_id], ARRAY[job.identifier_id, job.registry_id]
            FROM unnest(@jobIds::bigint[], @employerIds::uuid[], @numbers::text[], @names::text[],
                        @identifierIds::bigint[], @registryIds::bigint[])
                 AS job(observation_id, employer_id, siren, employer_name, identifier_id, registry_id)
            JOIN read_model.projected_position role ON role.observation_id = job.observation_id
            JOIN public_candidates possible ON possible.person_id = role.person_id
            JOIN ingestion.position_observation detail ON detail.observation_id = job.observation_id
        ), possible AS MATERIALIZED (
            SELECT candidate.* FROM candidates AS candidate
            WHERE read_model.observation_is_published(candidate.observation_id)
              AND NOT EXISTS (
                  SELECT FROM unnest(candidate.corroboration_ids || ARRAY[candidate.observation_id]) AS support(id)
                  WHERE NOT EXISTS (SELECT FROM ingestion.public_observation WHERE id = support.id OFFSET 0)
                     OR EXISTS (SELECT FROM ingestion.observation_document AS linked
                         JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                         WHERE linked.observation_id = support.id)
              )
        ), representative AS MATERIALIZED (
            SELECT role.* FROM possible AS role
            WHERE NOT EXISTS (
                SELECT FROM read_model.secondary_document_position AS secondary JOIN possible AS primary_role
                    ON primary_role.observation_id = secondary.primary_observation_id
                WHERE secondary.observation_id = role.observation_id
                  AND (primary_role.person_id, primary_role.employer_id) = (role.person_id, role.employer_id)
            )
        ), employer_keys AS MATERIALIZED (
            SELECT DISTINCT employer_id, (siren IS NULL) AS parliamentary FROM representative
        ), employers AS MATERIALIZED (
            SELECT keys.employer_id, visible.entity_id, visible.display_name, visible.kind, entry.normalized_name
            FROM employer_keys AS keys
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.resolve_public_graph_node(keys.employer_id) WHERE keys.parliamentary
                UNION ALL
                SELECT entity_id, 'organization', display_name FROM read_model.published_identity
                WHERE entity_id = keys.employer_id AND kind = 'organization' AND NOT keys.parliamentary
            ) AS visible
            JOIN read_model.projected_identity AS entry ON entry.entity_id = visible.entity_id
            WHERE (@After::uuid IS NULL OR visible.entity_id > @After)
              AND (@Employer::uuid IS NULL OR visible.entity_id = @Employer)
        ), worker_keys AS MATERIALIZED (
            SELECT DISTINCT person_id FROM representative
        ), workers AS MATERIALIZED (
            SELECT keys.person_id, visible.entity_id, visible.display_name, entry.normalized_name,
                   source.normalized_name AS source_name, source.observation_id AS source_identity, entry.observation_id AS worker_identity
            FROM worker_keys AS keys
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(keys.person_id) AS visible
            JOIN read_model.projected_identity AS entry ON entry.entity_id = visible.entity_id
            JOIN read_model.projected_identity AS source ON source.entity_id = keys.person_id
            WHERE visible.kind = 'person'
              AND EXISTS (SELECT FROM read_model.published_identity WHERE entity_id = keys.person_id LIMIT 1)
        ), resolved AS MATERIALIZED (
            SELECT role.*, employer.entity_id AS group_id, employer.display_name AS employer_name, employer.kind AS employer_kind,
                   worker.entity_id AS worker_id, worker.display_name AS worker_name, worker.source_identity, worker.worker_identity,
                   (@Term = '' OR strpos(worker.normalized_name, @Term) > 0 OR strpos(worker.source_name, @Term) > 0) AS worker_matches,
                   (@Term = '' OR strpos(employer.normalized_name, @Term) > 0
                     OR strpos(role.employer_source_name, @Term) > 0 OR role.siren = @siren) AS employer_matches
            FROM representative role
            JOIN employers AS employer USING (employer_id)
            JOIN workers AS worker USING (person_id)
            WHERE employer.entity_id <> worker.entity_id
              AND employer.kind = CASE WHEN role.siren IS NULL THEN 'person' ELSE 'organization' END
        )
        SELECT role.observation_id AS EvidenceId, role.group_id AS GroupId, role.employer_name AS EmployerName,
               role.employer_kind AS EmployerKind, role.siren, coalesce(role.employer_matches, false) AS EmployerMatches, role.worker_matches AS WorkerMatches,
               role.person_id AS PersonId, role.worker_id AS WorkerId, role.worker_name AS WorkerName, role.employer_id AS SourceEmployerId,
               organization.entity_id AS OrganizationId, organization.display_name AS OrganizationName,
               detail.title, detail.position_kind AS PositionKind, detail.temporal_status AS TemporalStatus,
               CASE role.started_precision WHEN 'year' THEN to_char(role.started_on, 'YYYY')
                    WHEN 'month' THEN to_char(role.started_on, 'YYYY-MM')
                    WHEN 'second' THEN role.started_on::text || 'T' || right(detail.effective_from_raw, 8) ELSE role.started_on::text END AS EffectiveFrom,
               CASE role.ended_precision WHEN 'year' THEN to_char(role.ended_on, 'YYYY')
                    WHEN 'month' THEN to_char(role.ended_on, 'YYYY-MM')
                    WHEN 'second' THEN role.ended_on::text || 'T' || right(detail.effective_to_raw, 8) ELSE role.ended_on::text END AS EffectiveTo,
               coalesce(role.started_precision, CASE WHEN role.started_on IS NOT NULL THEN 'day' END) AS EffectiveFromPrecision,
               coalesce(role.ended_precision, CASE WHEN role.ended_on IS NOT NULL THEN 'day' END) AS EffectiveToPrecision,
               detail.temporal_conflict AS TemporalConflict, detail.effective_from_raw AS EffectiveFromRaw,
               detail.effective_to_raw AS EffectiveToRaw, detail.declared_retained AS DeclaredRetained,
               role.relation_type AS RelationType, role.employer_proofs AS EmployerProofs,
               role.corroboration_ids AS CorroborationIds,
               role.source_identity AS SourceIdentity, role.worker_identity AS WorkerIdentity, role.declarant_id AS DeclarantId,
               role.filing_id AS FilingId, projected.source, projected.external_id AS ObservationKey
        FROM resolved AS role
        JOIN read_model.projected_position AS projected ON projected.observation_id = role.observation_id
        JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
        LEFT JOIN LATERAL (
            SELECT entity_id, display_name FROM read_model.published_identity
            WHERE entity_id = projected.organization_id LIMIT 1
        ) AS organization ON true
        """;

    private const string ReadProofs = """
        SELECT proof.id AS EvidenceId, batch.source, batch.revision, proof.kind AS ReferenceKind,
               proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey, proof.locator,
               document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion, document.sha256 AS DocumentSha256,
               document.license, proof.document_references AS OtherReferences, proof.observed_on::text AS ObservedOn,
               document.published_on::text AS PublishedOn, document.collected_at AS CollectedAt,
               dossier.dossier_url AS RecordUrl, filing.filed_value AS FiledAt,
               filing.provider_id AS DeclarationKey, filing.provider_version AS DeclarationVersion
        FROM unnest(@evidenceIds::bigint[]) AS selected(id)
        CROSS JOIN LATERAL (SELECT * FROM ingestion.public_observation WHERE id = selected.id LIMIT 1) AS proof
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON document.id = coalesce(linked.document_id, batch.document_id)
        LEFT JOIN ingestion.declaration_observation AS filing ON filing.observation_id = proof.id
        LEFT JOIN knowledge.filing_author AS author ON author.declaration_observation_id = filing.observation_id
        LEFT JOIN knowledge.filing_dossier AS dossier ON (dossier.filing_authority, dossier.filing_id, dossier.version) =
            (author.filing_authority, author.filing_id, author.version)
        WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id)
        UNION ALL
        SELECT piece.role_observation_id, document.source, NULL::bigint, NULL::text,
               'official_record', document.external_id, piece.locator, document.producer,
               document.title, document.url, document.external_id, document.version, document.sha256,
               document.license, array_remove(ARRAY[piece.record_url], NULL), NULL::text,
               document.published_on::text, document.collected_at, piece.record_url, NULL, NULL, NULL
        FROM read_model.biography_attachment piece
        JOIN ingestion.document document ON document.id = piece.document_id
        WHERE piece.role_observation_id = ANY(@evidenceIds)
        ORDER BY EvidenceId, revision DESC NULLS LAST, DocumentKey
        """;

}
