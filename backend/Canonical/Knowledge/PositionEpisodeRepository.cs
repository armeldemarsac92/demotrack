using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.PositionPublication;

namespace Demotrack.Canonical.Knowledge;

internal sealed class PositionEpisodeRepository(NpgsqlConnection connection, NpgsqlTransaction transaction,
    GraphIdentityReads? identities = null)
{
    public async Task<long[]> MemberPositionsAsync(Guid[] members, bool person, CancellationToken token)
    {
        var endpoint = person ? "person_id" : "organization_id";
        var corporate = person ? "" : $" OR observation_id IN ({PositionEmployers.CorporateBoundPositions})";
        var sql = $"""
            SELECT observation_id FROM read_model.projected_position
            WHERE {endpoint} = ANY(@members){corporate}
            ORDER BY source COLLATE "C", external_id COLLATE "C", document_key COLLATE "C", revision DESC, observation_id
            """;
        return (await connection.QueryAsync<long>(new CommandDefinition(sql, new { members }, transaction,
            commandTimeout: 2, cancellationToken: token))).ToArray();
    }

    public Task<HashSet<long>> VisibleAsync(long[] ids, CancellationToken token) =>
        ids.Length == 0 ? Task.FromResult(new HashSet<long>()) : VisibleObservationIdsAsync(connection, transaction, ids, token);

    public Task<Dictionary<long, PositionParticipants>> ParticipantsAsync(DeclaredActivity[] roles, CancellationToken token) =>
        PositionEmployers.ResolveAsync(connection, transaction, identities ?? new GraphIdentityReads(connection, transaction, token), roles, token);

    public async Task<List<MandatePair>> MandatesAsync(long[] positions, CancellationToken token) =>
        (await connection.QueryAsync<MandatePair>(new CommandDefinition("""
            WITH requested AS MATERIALIZED (
                SELECT observation_id FROM ingestion.position_observation
                WHERE observation_id = ANY(@positions) AND mandate_basis IS NOT NULL
            )
            SELECT link.claim_observation_id AS Claim, link.decision_observation_id AS Decision
            FROM knowledge.identity_candidate link
            WHERE (link.method, link.rule_version, link.state) = ('dated_mandate', 1, 'confirmed')
              AND (link.claim_observation_id IN (SELECT observation_id FROM requested)
                OR link.decision_observation_id IN (SELECT observation_id FROM requested))
            """, new { positions }, transaction, commandTimeout: 2, cancellationToken: token))).AsList();

    public Task<IEnumerable<EpisodePair>> MandateProofsAsync(List<MandatePair> mandates, CancellationToken token) =>
        connection.QueryAsync<EpisodePair>(new CommandDefinition("""
            SELECT CASE WHEN detail.mandate_basis = 'Appointment' THEN pair.decision_observation_id
                         ELSE pair.claim_observation_id END AS Primary,
                   CASE WHEN detail.mandate_basis = 'Appointment' THEN pair.claim_observation_id
                         ELSE pair.decision_observation_id END AS Support,
                   pair.same_episode AS SameEpisode
            FROM unnest(@claims::bigint[], @decisions::bigint[]) AS c(claim_observation_id, decision_observation_id)
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.mandate_identity visible
                WHERE (visible.claim_observation_id, visible.decision_observation_id) =
                      (c.claim_observation_id, c.decision_observation_id)
                LIMIT 1
            ) pair
            JOIN ingestion.position_observation detail ON detail.observation_id = pair.claim_observation_id
            """, new
        {
            claims = mandates.Select(m => m.Claim).ToArray(),
            decisions = mandates.Select(m => m.Decision).ToArray()
        }, transaction, commandTimeout: 2, cancellationToken: token));

    public async Task<List<EpisodePair>> OfficialEpisodesAsync(long[] positions, CancellationToken token)
    {
        // Even planning the publication views is expensive. Look up their
        // dependency keys first, in the same repeatable-read transaction.
        var affected = (await connection.QueryAsync<(Guid CanonicalId, long AssignmentId)>(new CommandDefinition("""
            SELECT canonical_id, assignment_id FROM knowledge.government_dossier_resolution
            WHERE assignment_id = ANY(@positions) OR mandate_id = ANY(@positions)
            UNION
            SELECT canonical_id, assignment_id FROM knowledge.archived_government_dependency
            WHERE assignment_id = ANY(@positions) OR mandate_id = ANY(@positions)
            """, new { positions }, transaction, commandTimeout: 2, cancellationToken: token))).ToArray();
        var pairs = affected.Length == 0 ? [] : (await connection.QueryAsync<EpisodePair>(new CommandDefinition("""
            SELECT dossier.assignment_id AS Primary, mandate.id AS Support, true AS SameEpisode
            FROM unnest(@canonicals::uuid[], @assignments::bigint[]) member(canonical_id, assignment_id)
            CROSS JOIN LATERAL (
                SELECT assignment_id, array_agg(DISTINCT mandate_id) AS mandates
                FROM read_model.government_dossier current
                WHERE (current.canonical_id, current.assignment_id) = (member.canonical_id, member.assignment_id)
                GROUP BY assignment_id
                HAVING count(DISTINCT appointment_id) = 1
            ) dossier
            CROSS JOIN LATERAL unnest(dossier.mandates) mandate(id)
            """, new
        {
            canonicals = affected.Select(member => member.CanonicalId).ToArray(),
            assignments = affected.Select(member => member.AssignmentId).ToArray()
        }, transaction, commandTimeout: 2, cancellationToken: token))).AsList();

        // The restored V register contains other explicitly adjudicated official episodes.
        // Its corroboration routine already rechecks publication and competition.
        var restored = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT to_regprocedure('read_model.current_position_corroboration(bigint,text)') IS NOT NULL",
            transaction: transaction, cancellationToken: token));
        if (restored)
        {
            (long Id, string Kind)[] roles;
            (long Primary, long Support)[] documentary;
            using (var candidates = await connection.QueryMultipleAsync(new CommandDefinition("""
                SELECT role.observation_id, detail.position_kind
                FROM read_model.projected_position role
                JOIN ingestion.position_observation detail USING (observation_id)
                WHERE role.observation_id = ANY(@positions)
                  AND (detail.position_kind = 'ministerial_cabinet'
                       OR (detail.position_kind = 'elected_mandate' AND EXISTS (
                          SELECT FROM knowledge.dated_official_position_fact old
                          WHERE role.observation_id IN (old.primary_observation_id, old.supporting_observation_id)
                            AND NOT knowledge.regional_affiliation_retyped(old.primary_observation_id, old.supporting_observation_id))));

                SELECT DISTINCT candidate.primary_edge_id, candidate.supporting_edge_id
                FROM knowledge.graph_documentary_position_pair candidate
                JOIN read_model.projected_position role ON role.person_id IN (candidate.canonical_id, candidate.alias_id)
                JOIN read_model.graph_edge lead ON lead.edge_id = candidate.primary_edge_id
                JOIN read_model.graph_edge witness ON witness.edge_id = candidate.supporting_edge_id
                WHERE role.observation_id = ANY(@positions)
                  AND (lead.observation_id = ANY(@positions) OR witness.observation_id = ANY(@positions))
                """, new { positions }, transaction, commandTimeout: 2, cancellationToken: token)))
            {
                roles = (await candidates.ReadAsync<(long, string)>()).ToArray();
                documentary = (await candidates.ReadAsync<(long, long)>()).ToArray();
            }
            if (roles.Length > 0)
                pairs.AddRange(await connection.QueryAsync<EpisodePair>(new CommandDefinition("""
                SELECT DISTINCT fact.representative_observation_id AS Primary, fact.evidence_observation_id AS Support,
                       true AS SameEpisode
                FROM unnest(@ids::bigint[], @kinds::text[]) role(observation_id, position_kind)
                CROSS JOIN LATERAL read_model.current_position_corroboration(role.observation_id, role.position_kind) fact
                WHERE fact.representative_observation_id <> fact.evidence_observation_id
                """, new
                {
                    ids = roles.Select(role => role.Id).ToArray(),
                    kinds = roles.Select(role => role.Kind).ToArray()
                }, transaction, commandTimeout: 2, cancellationToken: token)));
            if (documentary.Length > 0)
                pairs.AddRange(await connection.QueryAsync<EpisodePair>(new CommandDefinition("""
                SELECT lead.observation_id AS Primary, witness.observation_id AS Support, true AS SameEpisode
                FROM unnest(@primary::bigint[], @support::bigint[]) eligible(primary_edge_id, supporting_edge_id)
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.consolidated_graph_position pair
                    WHERE (pair.primary_edge_id, pair.supporting_edge_id) = (eligible.primary_edge_id, eligible.supporting_edge_id)
                      AND NOT pair.organization_position_only LIMIT 1
                ) pair
                JOIN read_model.graph_edge lead ON lead.edge_id = pair.primary_edge_id
                JOIN read_model.graph_edge witness ON witness.edge_id = pair.supporting_edge_id
                """, new
                {
                    primary = documentary.Select(pair => pair.Primary).ToArray(),
                    support = documentary.Select(pair => pair.Support).ToArray()
                }, transaction, commandTimeout: 2, cancellationToken: token)));
        }
        return pairs;
    }

    public Task<IEnumerable<DeclaredActivity>> DeclarationsAsync(long[] positions, CancellationToken token) =>
        connection.QueryAsync<DeclaredActivity>(new CommandDefinition("""
            WITH requested AS MATERIALIZED (
                SELECT DISTINCT role.person_id AS id
                FROM read_model.projected_position role
                JOIN ingestion.position_observation detail USING (observation_id)
                JOIN ingestion.observation observation ON observation.id = role.observation_id
                WHERE role.observation_id = ANY(@positions) AND observation.assertion_kind = 'declaration'
                  AND detail.position_kind IN ('professional', 'consulting', 'management')
                  AND detail.effective_from IS NOT NULL AND detail.effective_to IS NOT NULL
            ), anchors AS MATERIALIZED (
                SELECT link.canonical_id FROM knowledge.public_link_candidate link
                WHERE link.alias_id IN (SELECT id FROM requested) OR link.canonical_id IN (SELECT id FROM requested)
            ), holders AS MATERIALIZED (
                SELECT canonical_id FROM anchors
                UNION
                SELECT alias_id FROM knowledge.public_link_candidate WHERE canonical_id IN (SELECT canonical_id FROM anchors)
            )
            SELECT position.observation_id AS ObservationId, position.person_id AS PersonId,
                   position.organization_id AS OrganizationId, position.observation_id = ANY(@positions) AS Requested,
                   position.source, position.external_id AS ExternalId,
                   detail.title, detail.position_kind AS Kind, detail.temporal_status AS Status,
                   organization.display_name AS Employer, office.sector,
                   detail.effective_from AS Start, detail.effective_to AS "End",
                   detail.effective_from_precision AS StartPrecision, detail.effective_to_precision AS EndPrecision,
                   detail.declared_retained AS Retained, detail.title_is_placeholder AS Placeholder,
                   detail.temporal_conflict OR timing.temporal_conflict AS Conflict,
                   office.invalid_siret AS InvalidSiret, office.registry_identifiers AS Identifiers,
                   document.sha256 AS Digest, evidence.locator,
                   filing.provider_id AS Filing, filing.provider_version AS Version, filing.locator AS FilingLocator
            FROM holders h CROSS JOIN LATERAL (
                SELECT * FROM read_model.projected_position WHERE person_id = h.canonical_id OFFSET 0
            ) AS position
            JOIN ingestion.position_observation AS detail USING (observation_id)
            JOIN read_model.graph_position_time AS timing USING (observation_id)
            """ + "\n" + PositionEvidence + "\n" + """
            JOIN ingestion.organization_observation AS office ON office.observation_id = organization.observation_id
            LEFT JOIN ingestion.observation AS stored
              ON (stored.batch_id, stored.external_id) = (evidence.batch_id, evidence.source_record_id)
            LEFT JOIN LATERAL (
                SELECT d.provider_id, d.provider_version, d.locator
                FROM read_model.declaration d
                JOIN read_model.directory_current_revision current USING (source, revision)
                WHERE (d.observation_id, d.person_id, d.document_id) = (stored.id, position.person_id, document.id)
                LIMIT 1
            ) AS filing ON true
            WHERE evidence.assertion_kind = 'declaration'
              AND detail.position_kind IN ('professional', 'consulting', 'management')
              AND detail.effective_from IS NOT NULL AND detail.effective_to IS NOT NULL
              AND detail.mandate_basis IS NULL AND position.employer_person_id IS NULL
            """, new { positions }, transaction, commandTimeout: 2, cancellationToken: token));
}
