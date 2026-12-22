using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.LegalUnitProjection;

namespace Demotrack.Canonical.Knowledge;

internal sealed class LegalUnitProjectionRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? args = null) => new(sql, args, tx, cancellationToken: token);

    internal Task LockAsync() => db.ExecuteAsync(Command(IdentityOperations.ResolutionLock));

    // Select dependencies from the receipts, including retired and conflicting
    // observations. The same canonical withdrawal handles a primary document,
    // a linked piece, an observation or its alias.
    internal async Task<Input[]> InputsAsync(Guid[] batches, string? scope, string? key, bool registry, Guid? admitted) =>
        (await db.QueryAsync<Input>(Command("""
            WITH editions AS MATERIALIZED (
                SELECT id, document_id FROM ingestion.batch WHERE id = ANY(@batches)
            ), matched_editions AS MATERIALIZED (
                SELECT edition.id FROM editions edition JOIN ingestion.document doc ON doc.id = edition.document_id
                WHERE @scope::text IS NULL OR (@scope = 'document' AND @key = ANY(doc.withdrawal_keys))
            ), matched AS MATERIALIZED (
                SELECT proof.id, proof.batch_id FROM ingestion.observation proof JOIN matched_editions edition ON edition.id = proof.batch_id
                WHERE @scope::text IS NOT NULL AND proof.kind IN ('organization', 'position', 'person', 'lobbying_client')
                UNION
                SELECT proof.id, proof.batch_id FROM ingestion.observation proof JOIN editions edition ON edition.id = proof.batch_id
                WHERE @scope = 'observation' AND @key IN (proof.external_id, proof.source_record_id)
                UNION
                SELECT proof.id, proof.batch_id FROM ingestion.observation_withdrawal_key alias
                JOIN ingestion.observation proof ON proof.id = alias.observation_id JOIN editions edition ON edition.id = proof.batch_id
                WHERE (alias.scope, alias.external_id) = (@scope, @key)
                UNION
                SELECT proof.id, proof.batch_id FROM ingestion.document doc
                JOIN ingestion.observation_document linked ON linked.document_id = doc.id
                JOIN ingestion.observation proof ON proof.id = linked.observation_id JOIN editions edition ON edition.id = proof.batch_id
                WHERE @scope = 'document' AND @key = ANY(doc.withdrawal_keys)
            )
            SELECT DISTINCT substr(reference, 7) AS "Siren", NULL::text AS "Outcome"
            FROM ingestion.organization_identifier_input org JOIN editions edition ON edition.id = org.batch_id
            CROSS JOIN LATERAL unnest(org.registry_identifiers) reference
            WHERE (org.batch_id IN (SELECT id FROM matched_editions) OR org.observation_id IN (SELECT id FROM matched))
                AND reference ~ '^siren:[0-9]{9}$'
            UNION
            SELECT unit.siren, unit.outcome FROM ingestion.legal_unit_observation unit
            WHERE unit.batch_id IN (SELECT id FROM matched_editions UNION SELECT batch_id FROM matched)
            UNION
            SELECT attestation.siren, NULL::text FROM ingestion.biography_organization_attestation attestation
            JOIN ingestion.position_observation role ON role.observation_id = attestation.role_observation_id
            JOIN editions edition ON edition.id = role.batch_id
            JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (role.batch_id, role.person_key)
            WHERE role.observation_id IN (SELECT id FROM matched) OR holder.observation_id IN (SELECT id FROM matched)
                OR EXISTS (SELECT FROM ingestion.withdrawn_biography_attachment hidden
                    WHERE hidden.role_observation_id = role.observation_id AND (hidden.scope, hidden.external_id) = (@scope, @key))
            UNION
            SELECT client.identifier, NULL::text FROM ingestion.lobbying_client_observation client
            JOIN editions edition ON edition.id = client.batch_id
            LEFT JOIN ingestion.organization_observation declaration ON (declaration.batch_id, declaration.source_entity_id) =
                (client.batch_id, client.organization_key)
            WHERE client.identifier_type = 'SIREN' AND ((@registry AND client.batch_id <> @admitted)
                OR (@scope::text IS NOT NULL AND (client.observation_id IN (SELECT id FROM matched)
                    OR declaration.observation_id IN (SELECT id FROM matched))))
            UNION
            SELECT prior.siren, NULL::text FROM knowledge.organization_registration prior
            WHERE prior.organization_observation_id IN (SELECT id FROM matched) OR prior.legal_unit_observation_id IN (SELECT id FROM matched)
            """, new { batches, scope, key, registry, admitted }))).ToArray();

    internal Task<bool> HasIndirectSponsorsAsync(Guid[] batches) => db.ExecuteScalarAsync<bool>(Command("""
        SELECT EXISTS (SELECT FROM ingestion.lobbying_client_observation WHERE batch_id = ANY(@batches))
            OR EXISTS (SELECT FROM ingestion.position_observation
                       WHERE batch_id = ANY(@batches) AND municipality_code IS NOT NULL)
        """, new { batches }));

    internal Task<bool> HasContractsAsync(Guid[] batches) => db.ExecuteScalarAsync<bool>(Command("""
        SELECT EXISTS (SELECT FROM ingestion.public_contract_observation WHERE batch_id = ANY(@batches))
        """, new { batches }));

    // Contract parties may have lost visibility through a contract, a buyer,
    // a modification, a party or a document. Recover the keys from affected
    // editions and from parties whose proof is no longer active. The contract
    // observation views already resolve the historical aliases of those proofs.
    internal async Task<string[]> ContractKeysAsync(Guid[] batches, Guid? admitted, bool withdrawal) =>
        (await db.QueryAsync<string>(Command("""
            SELECT DISTINCT party.siren FROM ingestion.public_contract_party party
            WHERE party.batch_id = ANY(@batches) AND party.identifier_valid AND party.siren IS NOT NULL
                AND ((NOT @withdrawal AND party.batch_id IS DISTINCT FROM @admitted)
                    OR (@withdrawal AND NOT EXISTS (
                        SELECT FROM ingestion.contract_party_status live
                        WHERE (live.observation_id, live.party_ordinal) = (party.observation_id, party.party_ordinal)
                            AND live.allowed)))
            """, new { batches, admitted, withdrawal }))).ToArray();

    internal async Task<string[]> HolderKeysAsync(string[] buyers) =>
        (await db.QueryAsync<string>(Command("""
            SELECT DISTINCT holder.siren FROM ingestion.public_contract_party buyer
            JOIN ingestion.public_contract_party holder ON holder.observation_id = buyer.observation_id
            WHERE buyer.siren = ANY(@buyers) AND buyer.role = 'buyer' AND holder.role = 'holder'
                AND holder.siren <> buyer.siren
            """, new { buyers }))).ToArray();

    internal async Task<Service[]> ServicesAsync(string[] keys) =>
        (await db.QueryAsync<Service, AttestationOrigin, Service>(Command("""
            SELECT service.entity_id AS "EntityId", service.observation_id AS "ObservationId", service.siren AS "Siren",
                doc.sha256 AS "Sha256", doc.url AS "Url",
                service.source AS "Source", service.source_entity_id AS "SourceEntityId",
                origin.original_authority AS "Authority", origin.original_reference AS "Reference", origin.is_original AS "IsOriginal"
            FROM unnest(@keys::text[]) requested(siren)
            CROSS JOIN LATERAL (
                SELECT * FROM knowledge.organization_siren
                WHERE siren = requested.siren AND registry_identifiers @> ARRAY['siren:' || requested.siren]
                    AND purpose = 'registration' OFFSET 0
            ) service
            LEFT JOIN ingestion.organization_identifier_origin origin ON origin.observation_id = service.observation_id
            LEFT JOIN ingestion.observation_document linked ON linked.observation_id = service.observation_id
            JOIN ingestion.document doc ON doc.id = coalesce(linked.document_id, service.document_id)
            WHERE read_model.organization_proof_is_addressable(service.observation_id)
            """, new { keys }), (service, origin) => service with { Origin = origin }, splitOn: nameof(AttestationOrigin.Authority))).ToArray();

    internal async Task<Unit[]> UnitsAsync(string[] keys) =>
        (await db.QueryAsync<Unit, AttestationOrigin, Unit>(Command("""
            SELECT unit.entity_id AS "EntityId", unit.observation_id AS "ObservationId", unit.siren AS "Siren",
                unit.document_sha256 AS "Sha256", unit.document_url AS "Url",
                origin.original_authority AS "Authority", origin.original_reference AS "Reference", origin.is_original AS "IsOriginal"
            FROM knowledge.verified_unit unit
            LEFT JOIN ingestion.organization_identifier_origin origin ON origin.observation_id = unit.observation_id
            WHERE unit.siren = ANY(@keys) AND read_model.organization_proof_is_addressable(unit.observation_id)
            """, new { keys }), (unit, origin) => unit with { Origin = origin }, splitOn: nameof(AttestationOrigin.Authority))).ToArray();

    internal async Task<Guid[]> PreviousAsync(string[] keys) =>
        (await db.QueryAsync<Guid>(Command("""
            SELECT organization_id FROM knowledge.organization_registration WHERE siren = ANY(@keys)
            """, new { keys }))).ToArray();

    internal async Task SaveAsync(Guid[] obsolete, Registration[] registrations)
    {
        if (obsolete.Length != 0)
            await db.ExecuteAsync(Command("DELETE FROM knowledge.organization_registration WHERE organization_id = ANY(@obsolete)", new { obsolete }));
        if (registrations.Length == 0)
            return;

        var rows = new
        {
            sources = registrations.Select(item => item.Service.Source).ToArray(),
            ids = registrations.Select(item => item.Service.EntityId).ToArray(),
            serviceKeys = registrations.Select(item => item.Service.SourceEntityId).ToArray(),
            legalIds = registrations.Select(item => item.Unit.EntityId).ToArray(),
            sirens = registrations.Select(item => item.Service.Siren).ToArray(),
            serviceProofs = registrations.Select(item => item.Service.ObservationId).ToArray(),
            unitProofs = registrations.Select(item => item.Unit.ObservationId).ToArray()
        };
        await db.ExecuteAsync(Command("""
            INSERT INTO knowledge.graph_edge_key(source, fact_kind, external_id, relationship_type, publication_scope)
            SELECT entry.source, 'organization_registration', entry.service_key, 'REGISTERED_UNDER', entry.siren
            FROM unnest(@sources::text[], @serviceKeys::text[], @sirens::text[]) entry(source, service_key, siren)
            WHERE NOT EXISTS (SELECT FROM knowledge.graph_edge_key stable WHERE
                (stable.source, stable.fact_kind, stable.external_id, stable.relationship_type, stable.publication_scope) =
                (entry.source, 'organization_registration', entry.service_key, 'REGISTERED_UNDER', entry.siren))
            ON CONFLICT (source, fact_kind, external_id, relationship_type, publication_scope) DO NOTHING;

            INSERT INTO knowledge.organization_registration AS stored
                (edge_id, organization_id, legal_unit_id, siren, organization_observation_id, legal_unit_observation_id)
            SELECT stable.edge_id, entry.organization_id, entry.legal_unit_id, entry.siren, entry.service_proof, entry.unit_proof
            FROM unnest(@sources::text[], @ids::uuid[], @serviceKeys::text[], @legalIds::uuid[], @sirens::text[],
                @serviceProofs::bigint[], @unitProofs::bigint[])
                entry(source, organization_id, service_key, legal_unit_id, siren, service_proof, unit_proof)
            JOIN knowledge.graph_edge_key stable ON
                (stable.source, stable.fact_kind, stable.external_id, stable.relationship_type, stable.publication_scope) =
                (entry.source, 'organization_registration', entry.service_key, 'REGISTERED_UNDER', entry.siren)
            ON CONFLICT (organization_id) DO UPDATE SET
                edge_id = EXCLUDED.edge_id, legal_unit_id = EXCLUDED.legal_unit_id, siren = EXCLUDED.siren,
                organization_observation_id = EXCLUDED.organization_observation_id,
                legal_unit_observation_id = EXCLUDED.legal_unit_observation_id
            WHERE (stored.edge_id, stored.legal_unit_id, stored.siren, stored.organization_observation_id, stored.legal_unit_observation_id)
                IS DISTINCT FROM (EXCLUDED.edge_id, EXCLUDED.legal_unit_id, EXCLUDED.siren,
                    EXCLUDED.organization_observation_id, EXCLUDED.legal_unit_observation_id);
            """, rows));
    }
}
