using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal static partial class CanonicalIdentityReads
{
    private static async Task<IResult> ReadOrganizationAsync(NpgsqlDataSource dataSource, Guid id, CancellationToken token)
    {
        var rows = await CanonicalDirectoryReads.ReadRowsAsync<OrganizationPiece>(dataSource, OrganizationProofs,
            new { id, methods = RegisterIdentities.RegistryMethods }, token);
        if (rows.Count == 0)
            return Results.NotFound();

        var head = rows[0];
        var pairs = rows.Where(p => p.AliasId.HasValue)
            .GroupBy(p => (p.Pending, p.AliasId, p.Method, p.RuleVersion, p.ReferenceId, p.Authority, p.Identifier,
                p.CanonicalObservationId, p.AliasObservationId))
            .Select(group => group.OrderBy(p => p.Side).ToArray())
            .Where(pair => pair.Length == 2 && pair[0].Side == 1 && pair[1].Side == 2
                && pair.All(p => p.SourceReference is not null))
            .OrderBy(pair => pair[0].AliasId)
            .ThenBy(pair => pair[0].ReferenceId, StringComparer.Ordinal)
            .ThenBy(pair => pair[0].ExternalId, StringComparer.Ordinal)
            .ThenBy(pair => pair[1].ExternalId, StringComparer.Ordinal)
            .ToArray();
        var links = pairs.Where(pair => pair[0].Pending == false).ToArray();
        var candidates = pairs.Where(pair => pair[0].Pending == true).Select(pair => new
        {
            id = pair[0].AliasId!.Value,
            name = pair[0].AliasName,
            source = pair[0].AliasSource,
            pair[0].Method,
            sources = pair.Select(p => p.Evidence())
        }).ToArray();
        if (links.Length == 0 || (head.CanonicalId != id && !links.Any(pair => pair[0].AliasId == id)))
            return Results.Ok(new
            {
                id,
                canonicalId = id,
                state = head.Ambiguous || candidates.Length != 0 ? "ambiguous" : "source_identity",
                candidates,
                identities = new[] { new { id, name = head.RequestedName, source = head.RequestedSource, kind = "organization" } },
                links = Array.Empty<object>()
            });

        var canonical = links[0][0];
        return Results.Ok(new
        {
            id,
            canonicalId = canonical.CanonicalId,
            state = "corroborated",
            candidates,
            identities = links.Select(pair => new
            {
                id = pair[0].AliasId!.Value,
                name = pair[0].AliasName,
                source = pair[0].AliasSource,
                kind = "organization"
            }).Prepend(new
            {
                id = canonical.CanonicalId,
                name = canonical.CanonicalName,
                source = canonical.CanonicalSource,
                kind = "organization"
            }).DistinctBy(organization => organization.id),
            links = links.Select(pair => new
            {
                pair[0].Method,
                pair[0].CanonicalId,
                pair[0].AliasId,
                pair[0].RuleVersion,
                pair[0].ReferenceId,
                pair[0].Authority,
                pair[0].Identifier,
                sources = pair.Select(p => p.Evidence())
            })
        });
    }

    // Keep each proof lookup attached to its selected observation. Flattening
    // both sides into the directory plan can exhaust the cold-read deadline.
    private const string OrganizationProofs = """
        SET LOCAL join_collapse_limit = 2;
        SET LOCAL from_collapse_limit = 2;
        WITH requested AS MATERIALIZED (
            SELECT entry.entity_id, entry.display_name, entry.source,
                   EXISTS (
                       SELECT FROM knowledge.identity_candidate candidate
                       WHERE candidate.method = ANY(@methods)
                         AND candidate.state = 'ambiguous'
                         AND ((candidate.claimant_id, candidate.claim_observation_id) = (entry.entity_id, entry.observation_id)
                           OR (candidate.subject_id, candidate.decision_observation_id) = (entry.entity_id, entry.observation_id))
                         AND EXISTS (
                             SELECT FROM read_model.published_identity other
                             WHERE other.entity_id <> entry.entity_id
                               AND ((other.entity_id, other.observation_id) = (candidate.subject_id, candidate.decision_observation_id)
                                 OR (other.entity_id, other.observation_id) = (candidate.claimant_id, candidate.claim_observation_id))
                         )
                   ) AS ambiguous
            FROM read_model.published_identity entry
            WHERE entry.entity_id = @id AND entry.kind = 'organization'
        ), root AS MATERIALIZED (
            SELECT requested.*, coalesce(read_model.equivalent_organization_anchor(requested.entity_id), requested.entity_id) AS canonical_id
            FROM requested
        ), links AS MATERIALIZED (
            SELECT link.*, false AS pending FROM root
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.organization_registration_links
                WHERE canonical_id = root.canonical_id OFFSET 0
            ) link
            UNION ALL
            SELECT side.requested, side.candidate, p.method, p.rule_version, p.reference_id,
                   side.requested_proof, side.candidate_proof, NULL, NULL, true
            FROM root
            JOIN read_model.organization_presence_pair p ON root.canonical_id IN (p.canonical_id, p.alias_id)
            CROSS JOIN LATERAL (VALUES
                (p.canonical_id, p.alias_id, p.canonical_observation_id, p.alias_observation_id),
                (p.alias_id, p.canonical_id, p.alias_observation_id, p.canonical_observation_id)
            ) side(requested, candidate, requested_proof, candidate_proof)
            WHERE p.state = 'ambiguous' AND side.requested = root.canonical_id
              AND NOT read_model.identity_link_excluded(p.canonical_id, p.alias_id)
        )
        SELECT root.display_name AS RequestedName, root.source AS RequestedSource, root.ambiguous,
               root.canonical_id AS CanonicalId, piece.CanonicalName, piece.CanonicalSource,
               piece.AliasId, piece.AliasName, piece.AliasSource,
               piece.Pending, piece.Method, piece.RuleVersion, piece.ReferenceId, piece.Authority, piece.Identifier,
               piece.CanonicalObservationId, piece.AliasObservationId, piece.Side,
               piece.Dataset, piece.Producer, piece.ExternalId, piece.Title, piece.Url, piece.License,
               piece.CollectedAt, piece.PublishedAt, piece.ObservedAt, piece.Locator, piece.Version,
               piece.Sha256, piece.Revision, piece.ObservationKey, piece.AssertionKind
        FROM root
        LEFT JOIN LATERAL (
            SELECT anchor.display_name AS CanonicalName, anchor.source AS CanonicalSource,
                   link.alias_id AS AliasId, alias.display_name AS AliasName, alias.source AS AliasSource,
                   link.pending, link.method, link.rule_version AS RuleVersion, link.reference_id AS ReferenceId, link.authority, link.identifier,
                   link.canonical_observation_id AS CanonicalObservationId, link.alias_observation_id AS AliasObservationId,
                   side.ordinal AS Side, batch.source AS Dataset, doc.producer, doc.external_id AS ExternalId,
                   doc.title, doc.url, doc.license, doc.collected_at AS CollectedAt, doc.published_on::text AS PublishedAt,
                   observation.observed_on::text AS ObservedAt, observation.locator, doc.version, doc.sha256,
                   batch.revision, observation.external_id AS ObservationKey, observation.assertion_kind AS AssertionKind
            FROM links link
            -- The link checks its exact observations. A different filing can supply the public name.
            CROSS JOIN LATERAL (
                SELECT display_name, source FROM read_model.published_identity
                WHERE entity_id = link.canonical_id AND (observation_id = link.canonical_observation_id OR EXISTS (
                    SELECT FROM knowledge.current_filing proof
                    WHERE (proof.entity_id, proof.observation_id) = (link.canonical_id, link.canonical_observation_id)
                )) LIMIT 1
            ) anchor
            CROSS JOIN LATERAL (
                SELECT display_name, source FROM read_model.published_identity
                WHERE entity_id = link.alias_id AND (observation_id = link.alias_observation_id OR EXISTS (
                    SELECT FROM knowledge.current_filing proof
                    WHERE (proof.entity_id, proof.observation_id) = (link.alias_id, link.alias_observation_id)
                )) LIMIT 1
            ) alias
            CROSS JOIN LATERAL (VALUES (1, link.canonical_observation_id), (2, link.alias_observation_id)) side(ordinal, observation_id)
            CROSS JOIN LATERAL (
                SELECT id, batch_id, observed_on, locator, external_id, assertion_kind
                FROM ingestion.public_observation WHERE id = side.observation_id LIMIT 1
            ) observation
            JOIN ingestion.batch batch ON batch.id = observation.batch_id
            LEFT JOIN ingestion.observation_document linked ON linked.observation_id = observation.id
            JOIN ingestion.document doc ON doc.id = coalesce(linked.document_id, batch.document_id)
            WHERE link.canonical_id = root.canonical_id
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document withdrawn WHERE withdrawn.id = doc.id)
        ) piece ON true
        """;

    private sealed record OrganizationPiece(string RequestedName, string RequestedSource, bool Ambiguous,
        Guid CanonicalId, string? CanonicalName, string? CanonicalSource, Guid? AliasId, string? AliasName, string? AliasSource,
        bool? Pending, string? Method, int? RuleVersion, string? ReferenceId, string? Authority, string? Identifier,
        long? CanonicalObservationId, long? AliasObservationId, int? Side, string? Dataset, string? Producer,
        string? ExternalId, string? Title, string? Url, string? License, DateTime? CollectedAt, string? PublishedAt,
        string? ObservedAt, string? Locator, string? Version, string? Sha256, long? Revision, string? ObservationKey,
        string? AssertionKind)
    {
        public string? SourceReference => Revision is { } revision && Dataset is not null && ObservationKey is not null
            ? CanonicalReads.Reference("organization", Dataset, revision, ObservationKey) : null;

        public object Evidence() => new
        {
            id = SourceReference,
            SourceReference,
            publicReference = true,
            Dataset,
            Producer,
            ExternalId,
            Title,
            Url,
            License,
            CollectedAt,
            PublishedAt,
            ObservedAt,
            Locator,
            Version,
            Sha256,
            Revision,
            ObservationKey,
            nature = CanonicalReads.EvidenceNature(AssertionKind!)
        };
    }
}
