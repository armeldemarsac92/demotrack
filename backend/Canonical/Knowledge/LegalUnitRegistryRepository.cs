using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.LegalUnitRegistry;

namespace Demotrack.Canonical.Knowledge;

internal sealed class LegalUnitRegistryRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object parameters) => new(sql, parameters, tx, cancellationToken: token);

    internal Task<IEnumerable<Employer>> EmployerEvidenceAsync(string[] numbers) =>
        db.QueryAsync<Employer, AttestationOrigin, Employer>(Command("""
            SELECT employer.observation_id AS "ObservationId", evidence.siren AS "Siren",
                   employer.registry_identifiers AS "Identifiers", employer.invalid_siret AS "InvalidSiret",
                   evidence.observation_id AS "RoleId", piece.sha256 AS "Sha256", piece.url AS "Url",
                   origin.original_authority AS "Authority", origin.original_reference AS "Reference", origin.is_original AS "IsOriginal"
            FROM ingestion.verified_biography_organization evidence
            JOIN ingestion.current_biography_attachment piece ON piece.role_observation_id = evidence.observation_id
            LEFT JOIN ingestion.biography_identifier_origin origin ON
                (origin.role_observation_id, origin.document_id) = (piece.role_observation_id, piece.document_id)
            JOIN ingestion.organization_observation employer ON
                (employer.batch_id, employer.source_entity_id) = (evidence.batch_id, evidence.organization_key)
            WHERE employer.organization_kind = 'documented_organization'
              AND evidence.siren = ANY(@numbers)
            """, new { numbers }), (employer, origin) => employer with { Origin = origin }, splitOn: nameof(AttestationOrigin.Authority));

    internal Task SaveEmployersAsync(string[] numbers, List<Employer> selected) =>
        db.ExecuteAsync(Command("""
            DELETE FROM knowledge.biography_siren
            WHERE siren = ANY(@numbers) AND NOT (observation_id = ANY(@ids));
            INSERT INTO knowledge.biography_siren AS previous (observation_id, siren)
            SELECT * FROM unnest(@ids::bigint[], @sirens::text[])
            ON CONFLICT (observation_id) DO UPDATE SET siren = EXCLUDED.siren
            WHERE previous.siren <> EXCLUDED.siren
            """, new
        {
            numbers,
            ids = selected.Select(i => i.ObservationId).ToArray(),
            sirens = selected.Select(i => i.Siren).ToArray()
        }));

    internal Task<IEnumerable<Entry>> EntriesAsync(string[] numbers) => db.QueryAsync<Entry, AttestationOrigin, Entry>(Command("""
        SELECT s.entity_id AS "EntityId", s.observation_id AS "ObservationId", s.siren AS "Siren",
               s.purpose AS "Purpose", d.producer AS "Producer", d.sha256 AS "Sha256", d.url AS "Url",
               s.source AS "Source", s.revision AS "Revision", o.external_id AS "ObservationKey",
               origin.original_authority AS "Authority", origin.original_reference AS "Reference", origin.is_original AS "IsOriginal"
        FROM knowledge.organization_siren s
        LEFT JOIN ingestion.organization_identifier_origin origin ON origin.observation_id = s.observation_id
        JOIN ingestion.observation o ON o.id = s.observation_id
        JOIN ingestion.document d ON d.id = s.document_id
        WHERE s.siren = ANY(@numbers) AND s.purpose <> 'registration'
        """, new { numbers }), (entry, origin) => entry with { Origin = origin }, splitOn: nameof(AttestationOrigin.Authority));

    internal Task SelectAsync(string[] numbers, List<Entry> selected) =>
        db.ExecuteAsync(Command("""
            DELETE FROM knowledge.legal_unit_selection WHERE siren = ANY(@numbers) AND NOT (siren = ANY(@sirens));
            INSERT INTO knowledge.legal_unit_selection AS previous (observation_id, siren)
            SELECT * FROM unnest(@ids::bigint[], @sirens::text[])
            ON CONFLICT (siren) DO UPDATE SET observation_id = EXCLUDED.observation_id
            WHERE previous.observation_id <> EXCLUDED.observation_id
            """, new
        {
            numbers,
            ids = selected.Select(i => i.ObservationId).ToArray(),
            sirens = selected.Select(i => i.Siren).ToArray()
        }));
}
