using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.RegisterIdentities;

namespace Demotrack.Canonical.Knowledge;

internal sealed class RegistrationRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    internal async Task<string[]> ChangedKeysAsync(ProjectionChange change)
    {
        const string query = """
            WITH inputs AS NOT MATERIALIZED (
                SELECT observation_id, batch_id FROM knowledge.registration_input
            ),
            """ + ProjectionChange.ChangedObservations + """
            SELECT registration.reference_id
            FROM changed JOIN knowledge.registration_input registration ON registration.observation_id = changed.id
            UNION
            SELECT prior.reference_id
            FROM knowledge.identity_candidate prior
            WHERE prior.method = ANY(@methods) AND prior.rule_version = 1 AND prior.state <> 'superseded'
              AND (prior.claim_observation_id IN (SELECT id FROM changed)
                OR prior.decision_observation_id IN (SELECT id FROM changed))
            """;
        var args = new DynamicParameters(change);
        args.Add("methods", Methods);
        return (await db.QueryAsync<string>(Command(query, args))).ToArray();
    }

    // Only recheck keys connected by an observed entity. This includes old
    // editions and superseded observations, but never confers publication rights.
    internal async Task<string[]> LockAndExpandAsync(string[] keys)
    {
        await db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));
        return (await db.QueryAsync<string>(Command("""
            WITH RECURSIVE memberships AS MATERIALIZED (
                SELECT DISTINCT input.reference_id, owner.entity_id
                FROM knowledge.organization_registration_input input
                JOIN knowledge.identity_evidence owner USING (observation_id)
            ), affected(reference_id) AS (
                SELECT unnest(@keys)
                UNION
                SELECT other.reference_id FROM affected
                JOIN memberships member USING (reference_id)
                JOIN memberships other ON other.entity_id = member.entity_id
            )
            SELECT reference_id FROM affected
            """, new { keys }))).ToArray();
    }

    internal Task<IEnumerable<(string Method, long Observation)>> PreviousAsync(string[] keys) =>
        db.QueryAsync<(string, long)>(Command("""
            SELECT method, claim_observation_id FROM knowledge.identity_candidate
            WHERE method = ANY(@methods) AND rule_version = 1 AND state <> 'superseded' AND reference_id = ANY(@keys)
            """, new { keys, Methods }));

    internal async Task<OrganizationPresenceResolution.Entry[]> ContactsAsync(string[] keys)
    {
        var sites = keys.Where(key => key.StartsWith("site:", StringComparison.Ordinal)).ToArray();
        if (sites.Length == 0)
            return [];

        var rows = await db.QueryAsync<OrganizationPresenceResolution.Entry, AttestationOrigin, OrganizationPresenceResolution.Entry>(
            Command("""
                WITH sites AS MATERIALIZED (
                    SELECT DISTINCT p.reference_id FROM ingestion.organization_presence p
                    JOIN ingestion.organization_observation o USING (observation_id)
                    WHERE p.reference_id = ANY(@sites) AND p.extent = @whole
                    GROUP BY p.reference_id, o.normalized_name HAVING count(*) > 1
                )
                SELECT record.entity_id AS "Id", record.observation_id AS "Observation", record.reference_id AS "Site",
                       record.normalized_name AS "Name", record.homepage AS "Homepage",
                       record.address_fingerprint AS "Fingerprint", record.extent AS "Extent",
                       record.registry_identifiers AS "Identifiers", record.invalid_siret AS "InvalidSiret",
                       record.source AS "Source", record.revision AS "Revision", record.external_id AS "ExternalId",
                       record.sha256 AS "DocumentSha256", record.url AS "Url",
                       record.original_authority AS "Authority", record.original_reference AS "Reference",
                       record.is_original AS "IsOriginal"
                FROM sites
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.current_organization_presence
                    WHERE reference_id = sites.reference_id OFFSET 0
                ) record
                """, new { sites, whole = nameof(OrganizationExtent.Whole) }), (record, origin) => record with { Origin = origin }, splitOn: nameof(AttestationOrigin.Authority));
        return rows.ToArray();
    }

    internal Task<IEnumerable<Witness>> WitnessesAsync(string[] keys) =>
        db.QueryAsync<Witness, AttestationOrigin, Witness>(Command("""
            SELECT entity_id AS "EntityId", observation_id AS "ObservationId", authority AS "Authority",
                   identifier AS "Identifier", is_primary AS "IsPrimary", reference_id AS "ReferenceId",
                   document_sha256 AS "DocumentSha256", NULL::text AS "OrganizationKind", @Person AS "Method",
                   NULL::text AS "Producer", NULL::text AS "Url",
                   NULL::text AS "Authority", NULL::text AS "Reference", NULL::boolean AS "IsOriginal"
            FROM knowledge.registered_person WHERE reference_id = ANY(@keys)
            UNION ALL
            SELECT entity_id, observation_id, authority, identifier, is_primary, reference_id, document_sha256,
                   organization_kind, @Organization, NULL, NULL, NULL, NULL, NULL
            FROM read_model.registered_organization_entry WHERE reference_id = ANY(@keys)
            UNION ALL
            SELECT proof.entity_id, proof.observation_id, 'insee:region', right(proof.reference_id, 2),
                   detail.registry_authority, proof.reference_id, d.sha256, detail.organization_kind,
                   @Council, d.producer, d.url, origin.original_authority, origin.original_reference, origin.is_original
            FROM knowledge.regional_council_identifier_proof proof
            JOIN ingestion.organization_observation detail USING (observation_id)
            LEFT JOIN ingestion.organization_identifier_origin origin USING (observation_id)
            JOIN ingestion.batch b ON b.id = detail.batch_id
            LEFT JOIN ingestion.observation_document linked ON linked.observation_id = detail.observation_id
            JOIN ingestion.document d ON d.id = coalesce(linked.document_id, b.document_id)
            WHERE proof.reference_id = ANY(@keys)
            """, new { keys, Person, Organization, Council }), (witness, origin) => witness with { Origin = origin },
            splitOn: nameof(AttestationOrigin.Authority));
}
