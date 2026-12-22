using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static partial class CanonicalIdentityReads
{
    internal static void Map(WebApplication app, RouteGroupBuilder canonical)
    {
        canonical.MapGet("/entities/{id:guid}/identity", (Guid id, NpgsqlDataSource dataSource, CancellationToken token) =>
            ReadAsync(dataSource, id, legacy: false, token));

        app.MapGet("/api/persons/{id}/verified-identity", async (string id, CanonicalReads reads,
            NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            // A publication can carry a URL in its source key. Routing leaves encoded slashes intact.
            id = id.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
            if (id.Length is < 1 or > 2048 || id.Any(char.IsControl))
                return Results.BadRequest(new { message = "Identifiant invalide." });

            var key = Guid.TryParse(id, out var guid) ? guid : await reads.ResolveAsync("person", id, token);
            return key is { } person ? await ReadAsync(dataSource, person, legacy: true, token) : Results.NotFound();
        });
    }

    private static async Task<IResult> ReadAsync(NpgsqlDataSource dataSource, Guid id, bool legacy, CancellationToken token)
    {
        var rows = await CanonicalDirectoryReads.ReadRowsAsync<Piece>(dataSource, IdentityProofs, new { id }, token);
        if (legacy)
            return ToVerifiedProfile(rows) is { } profile ? Results.Ok(profile) : Results.NotFound();
        if (rows.Count == 0)
            return await ReadOrganizationAsync(dataSource, id, token);

        var head = rows[0];
        return Results.Ok(new
        {
            id,
            canonicalId = head.CanonicalId ?? id,
            state = head.CanonicalId.HasValue ? "corroborated" : head.Ambiguous ? "ambiguous"
                : head.State == "provisional" ? "provisional" : "source_identity",
            identities = Identities(rows, head.CanonicalId ?? id, legacy: false),
            links = Links(rows)
        });
    }

    internal static async Task<VerifiedProfile?> VerifiedProfileAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid id, CancellationToken token)
    {
        var rows = await connection.QueryAsync<Piece>(new CommandDefinition(IdentityProofs, new { id },
            transaction, commandTimeout: 2, cancellationToken: token));
        return ToVerifiedProfile(rows.AsList());
    }

    private static VerifiedProfile? ToVerifiedProfile(IReadOnlyList<Piece> rows)
    {
        if (rows.Count == 0 || rows[0].CanonicalId is not { } canonicalId)
            return null;

        var head = rows[0];
        var members = rows.Where(row => row.AliasId.HasValue).Select(row => row.AliasId!.Value)
            .Prepend(canonicalId).Distinct().ToArray();
        var sources = rows.Where(row => row.IsEvidenceSource).Select(row => (Row: row, Evidence: row.Evidence()))
            .DistinctBy(piece => (piece.Row.DocumentId, piece.Evidence.Id, piece.Row.IsDocumentary ? piece.Row.Role : null,
                piece.Row.IsDocumentary ? piece.Evidence.Locator : null, piece.Row.ContextLocator))
            .Select(piece => piece.Evidence);
        return new VerifiedProfile(canonicalId, members, "canonical:person:" + head.ActorKey, head.ActorName!,
            Identities(rows, canonicalId, legacy: true), Links(rows), sources);
    }

    internal sealed record VerifiedProfile(
        [property: JsonIgnore] Guid CanonicalId,
        [property: JsonIgnore] Guid[] Members,
        string Id,
        string Name,
        IEnumerable<object> Identities,
        IEnumerable<object> Links,
        IEnumerable<object> Sources)
    {
        public string Kind => "person";
    }

    private static IEnumerable<object> Identities(IReadOnlyList<Piece> rows, Guid canonicalId, bool legacy)
    {
        var head = rows[0];
        return rows.Where(row => row.AliasId.HasValue).Select(row => new
        {
            id = legacy ? row.AliasKey : row.AliasId.ToString(),
            name = row.AliasName!,
            source = row.AliasSource!,
            kind = "person"
        }).Prepend(new
        {
            id = legacy ? head.ActorKey : canonicalId.ToString(),
            name = head.ActorName ?? head.RequestedName,
            source = head.ActorSource ?? head.RequestedSource,
            kind = "person"
        }).DistinctBy(person => (person.source, person.id));
    }

    private static IEnumerable<object> Links(IReadOnlyList<Piece> rows) => rows.Where(p => p.AliasId.HasValue)
        .GroupBy(p => (p.AliasId, p.Method, p.RuleVersion, p.FilingIndexId, p.ReferenceId, p.ActorEvidenceId, p.AliasEvidenceId,
            p.AssignmentId, p.AppointmentId, p.MandateId, p.FilingId, p.AffiliationClaimId, p.AffiliationDecisionId))
        .Select(group => Link(group.ToArray()));

    internal sealed record MemberProof(long EvidenceId, string Source, long? Revision, string Key, string AssertionKind,
        string Producer, string Title, string Url, string DocumentKey, string Version, string Sha256, string License,
        string Locator, string[] References, string? PublishedOn, DateTime CollectedAt, string? SourceReference);

    // Reuse the same published links and citations as the profile. A job and
    // the public responsibility may each be attached to a different member.
    internal static async Task<ILookup<(Guid, Guid), MemberProof>> MemberProofsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, IEnumerable<(Guid Holder, Guid Member)> links, CancellationToken token)
    {
        var pairs = links.ToHashSet();
        if (pairs.Count == 0)
            return Enumerable.Empty<MemberProof>().ToLookup(_ => (Guid.Empty, Guid.Empty));

        const string sql = "SELECT entry.* FROM unnest(@holders::uuid[]) requested_subject(id) "
            + IdentityRows + "\n" + """
            WHERE entry.CanonicalId = requested_subject.id AND entry.AliasId = ANY(@members)
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = entry.DocumentId)
            """;
        var rows = await connection.QueryAsync<Piece>(new CommandDefinition(sql, new
        {
            holders = pairs.Select(pair => pair.Holder).Distinct().ToArray(),
            members = pairs.Select(pair => pair.Member).Distinct().ToArray()
        }, transaction, commandTimeout: 25, cancellationToken: token));

        var documents = new List<((Guid, Guid) Pair, MemberProof Proof)>();
        foreach (var piece in rows)
        {
            if (piece.CanonicalId is not { } holder || piece.AliasId is not { } member || !pairs.Contains((holder, member))
                || !piece.IsEvidenceSource || piece.DocumentId is not { } documentId || piece.Dataset is null
                || piece.Title is null || piece.Producer is null || piece.Url is null || piece.DocumentKey is null
                || piece.Version is null || piece.Sha256 is null || piece.License is null
                || piece.CollectedAt is not { } collected || piece.Locator is null)
                continue;

            var source = piece.Evidence();
            var id = piece.ObservationId ?? (piece.Role == "actor" ? piece.ActorEvidenceId
                : piece.Role == "filing" ? piece.AliasEvidenceId : null) ?? documentId;
            var kind = piece.AssertionKind ?? (piece.Role == "xml" ? "declaration" : "official_record");
            var locator = !source.PublicReference && source.Locators is { Length: > 1 } lines
                ? string.Join(" · ", lines) : piece.Locator;
            documents.Add(((holder, member), new MemberProof(id, piece.ObservationSource ?? piece.Dataset, piece.Revision,
                piece.ObservationKey ?? piece.ReferenceId ?? piece.DocumentKey, kind, piece.Producer, piece.Title, piece.Url,
                piece.DocumentKey, piece.Version, piece.Sha256, piece.License, locator, source.Locators ?? [],
                piece.PublishedOn, collected, source.PublicReference ? source.Id : null)));
        }
        return documents.ToLookup(item => item.Pair, item => item.Proof);
    }

    private const string IdentityProofs = "SELECT entry.* FROM (VALUES (@id::uuid)) requested_subject(id) " + IdentityRows;

    private const string IdentityRows = """
            CROSS JOIN LATERAL (
            WITH requested AS MATERIALIZED (
                SELECT person.entity_id, person.display_name, person.source_entity_id, person.source,
                       EXISTS (SELECT FROM knowledge.identity_candidate AS d WHERE d.state = 'ambiguous'
                               AND (person.entity_id = d.claimant_id OR person.entity_id = d.subject_id))
                       OR EXISTS (SELECT FROM read_model.current_government_resolution g WHERE g.state = 'ambiguous'
                                  AND person.entity_id IN (g.canonical_id, g.appointed_id, g.declarant_id))
                       OR EXISTS (SELECT FROM read_model.disputed_filing AS disputed
                                  WHERE disputed.entity_id = person.entity_id) AS ambiguous
                FROM read_model.detailed_identity(requested_subject.id) AS person WHERE person.kind = 'person'
            ), root AS MATERIALIZED (
                SELECT requested.*, coalesce(anchor.unique_id, requested.entity_id) AS canonical_id, anchor.conflict
                FROM requested CROSS JOIN LATERAL (
                    SELECT CASE WHEN count(DISTINCT canonical_id) = 1 THEN (array_agg(canonical_id))[1] END AS unique_id,
                           count(DISTINCT canonical_id) > 1 AS conflict
                    FROM read_model.person_representatives(requested.entity_id)
                ) AS anchor
            ), links AS MATERIALIZED (
                SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.method, d.rule_version, d.reference_id,
                       d.claim_observation_id AS canonical_observation_id, d.decision_observation_id AS alias_observation_id,
                       false AS is_documentary, NULL::bigint[] AS support_ids,
                       NULL::bigint AS assignment_id, NULL::bigint AS appointment_id,
                       NULL::bigint AS mandate_id, NULL::bigint AS filing_id,
                       NULL::text AS official_reference, NULL::date AS starts_on,
                       NULL::boolean AS uses_signature, NULL::text[] AS silent_act_articles
                FROM root
                JOIN knowledge.identity_candidate AS d ON d.claimant_id = root.canonical_id
                    AND d.method IN ('exact_provider_id', (SELECT method FROM read_model.filing_identity_method))
                    AND (d.state, d.rule_version) = ('confirmed', 1)
                WHERE NOT root.conflict
                UNION ALL
                SELECT d.canonical_id, d.alias_id, d.method, d.rule_version, d.reference_id,
                       d.canonical_observation_id, d.alias_observation_id, true, d.support_ids,
                       NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
                FROM root
                CROSS JOIN LATERAL (
                    SELECT *, NULL::bigint[] AS support_ids FROM read_model.career_identity WHERE canonical_id = root.canonical_id
                    UNION ALL
                    SELECT *, NULL::bigint[] FROM read_model.cited_identity WHERE canonical_id = root.canonical_id
                    UNION ALL
                    SELECT *, NULL::bigint[] FROM read_model.holder_identity WHERE canonical_id = root.canonical_id
                    UNION ALL
                    SELECT canonical_id, alias_id, method, rule_version, reference_id,
                           canonical_observation_id, alias_observation_id, NULL::bigint[]
                    FROM read_model.territorial_mandate_identity WHERE canonical_id = root.canonical_id
                    UNION ALL
                    SELECT canonical_id, alias_id, method, rule_version, reference_id,
                           canonical_observation_id, alias_observation_id, NULL::bigint[]
                    FROM read_model.person_record_evidence WHERE canonical_id = root.canonical_id
                    UNION ALL
                    SELECT * FROM read_model.mandate_summary_documents WHERE canonical_id = root.canonical_id
                    UNION ALL
                    SELECT DISTINCT canonical_id, alias_id, method, rule_version, reference_id,
                           canonical_observation_id, alias_observation_id, ARRAY[claim_observation_id, decision_observation_id]
                    FROM read_model.official_affiliation_identity WHERE canonical_id = root.canonical_id
                    UNION ALL
                    SELECT canonical_id, alias_id, method, rule_version, reference_id,
                           canonical_observation_id, alias_observation_id, ARRAY[claim_observation_id, decision_observation_id]
                    FROM read_model.reviewed_hearing_identity WHERE canonical_id = root.canonical_id
                    OFFSET 0
                ) d
                WHERE NOT root.conflict
                UNION ALL
                SELECT d.canonical_id, d.alias_id, d.method, d.rule_version, d.reference_id,
                       d.canonical_observation_id, d.alias_observation_id, true, NULL::bigint[],
                       d.assignment_id, d.appointment_id, d.mandate_id, d.filing_id,
                       d.official_reference, d.starts_on, d.uses_signature, d.silent_act_articles
                FROM root
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.government_identity WHERE canonical_id = root.canonical_id OFFSET 0
                ) d
                WHERE NOT root.conflict
            ), pairs AS MATERIALIZED (
                SELECT link.*, actor.source_entity_id AS actor_key, actor.source AS actor_source,
                       actor.display_name AS actor_name, author.source AS alias_source,
                       author.source_entity_id AS alias_key, author.display_name AS alias_name,
                       actor.document_id AS actor_document_id, coalesce(hearing_support.document_id, author.document_id) AS alias_document_id,
                       actor.revision AS actor_revision, author.revision AS alias_revision,
                       a.external_id AS actor_record, a.locator AS actor_locator, f.external_id AS alias_record,
                       CASE WHEN hearing_support.external_id IS NOT NULL THEN hearing_role.locator ELSE f.locator END AS alias_locator,
                       hearing_support.external_id IS NOT NULL AS supported_hearing,
                       p.reference_id AS checked_id, p.index_document_id, p.index_locator, p.xml_document_id, p.dossier_url,
                       p.xml_uuid_locator, p.xml_version_locator,
                       p.declaration_observation_id, p.declaration_locator, p.declaration_id, p.declaration_version, p.valid_until,
                       p.filing_authority,
                       CASE WHEN (registration.profile_authority, roster.profile_url) = (p.filing_authority, p.dossier_url)
                            THEN registration.profile_locator END AS dossier_locator
                FROM links AS link
                CROSS JOIN LATERAL (
                    SELECT source_entity_id, source, display_name, document_id, revision, observation_id
                    FROM read_model.projected_identity
                    WHERE entity_id = link.canonical_id AND link.method <> 'official_position_affiliation'
                      AND (link.method IN ('official_holder_attestation', 'named_document_citation', 'mandate_summary') OR observation_id = link.canonical_observation_id)
                    UNION ALL
                    SELECT source_entity_id, source, display_name, document_id, revision, observation_id
                    FROM read_model.directory_actor
                    WHERE link.method = 'official_position_affiliation'
                      AND (entity_id, observation_id) = (link.canonical_id, link.canonical_observation_id)
                    LIMIT 1
                ) AS actor
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.projected_identity
                    WHERE entity_id = link.alias_id
                      AND (link.method IN ('official_holder_attestation', 'named_document_citation', 'mandate_summary') OR observation_id = link.alias_observation_id) LIMIT 1
                ) AS author
                LEFT JOIN ingestion.person_observation AS roster ON roster.observation_id = actor.observation_id
                LEFT JOIN ingestion.person_registration AS registration ON registration.observation_id = actor.observation_id
                JOIN ingestion.observation AS a ON a.id = link.canonical_observation_id
                JOIN ingestion.observation AS f ON f.id = link.alias_observation_id
                LEFT JOIN ingestion.observation AS hearing_role ON link.method = 'official_position_affiliation'
                    AND hearing_role.id = link.support_ids[2]
                LEFT JOIN knowledge.document_support AS hearing_support ON hearing_support.external_id = hearing_role.external_id
                    AND (hearing_support.source, hearing_support.person_key) = (author.source, f.external_id)
                    AND hearing_support.hearing_review_id IS NOT NULL AND hearing_support.withdrawn_at IS NULL
                LEFT JOIN LATERAL (
                    SELECT proof.*, entry.filing_authority
                    FROM read_model.filing_proofs_for_pair(link.canonical_id, link.alias_id) proof
                    JOIN ingestion.filing_entry entry USING (index_document_id, reference_id)
                    WHERE link.method = (SELECT method FROM read_model.filing_identity_method) OFFSET 0
                ) AS p ON true
                WHERE CASE WHEN link.is_documentary THEN EXISTS (
                          SELECT FROM ingestion.public_observation WHERE id = actor.observation_id OFFSET 0)
                      AND EXISTS (
                          SELECT FROM ingestion.public_observation WHERE id = author.observation_id OFFSET 0)
                  ELSE roster.observation_id IS NOT NULL AND (p.reference_id IS NOT NULL OR link.method = 'exact_provider_id')
                  END
                  -- Documentary links above come directly from the published members of
                  -- current_person_link. Only raw identifier decisions need a positive check.
                  AND (link.is_documentary OR EXISTS (
                      SELECT FROM read_model.identified_person_link published
                      WHERE (published.alias_id, published.canonical_id) = (link.alias_id, link.canonical_id) OFFSET 0))
                  AND NOT EXISTS (
                      SELECT FROM read_model.person_representatives(link.alias_id, link.canonical_id))
            )
            SELECT root.source_entity_id AS RequestedKey, root.display_name AS RequestedName, root.source AS RequestedSource,
                   CASE WHEN p.canonical_id IS NULL THEN read_model.directory_identity_state(root.entity_id)
                        ELSE 'corroborated' END AS state, root.ambiguous OR root.conflict AS Ambiguous,
                   p.canonical_id AS CanonicalId, p.actor_key AS ActorKey, p.actor_name AS ActorName,
                   p.actor_source AS ActorSource, p.alias_id AS AliasId, p.alias_key AS AliasKey, p.alias_name AS AliasName,
                   p.alias_source AS AliasSource, p.method, p.rule_version AS RuleVersion,
                   p.index_document_id AS FilingIndexId, p.filing_authority AS FilingAuthority,
                   coalesce(p.checked_id, p.reference_id) AS ReferenceId,
                   p.canonical_observation_id AS ActorEvidenceId, p.alias_observation_id AS AliasEvidenceId,
                   p.actor_locator AS ActorLocator, p.alias_locator AS AliasLocator, p.valid_until AS ValidUntil,
                   p.declaration_id AS DeclarationId, p.declaration_version AS DeclarationVersion, p.dossier_url AS DossierUrl,
                   p.dossier_locator AS DossierLocator, p.xml_version_locator AS DeclarationVersionLocator,
                   piece.role, doc.id AS DocumentId, doc.external_id AS DocumentKey, doc.source AS Dataset, doc.producer,
                   doc.title, piece.title AS ActTitle,
                   doc.url, doc.version, doc.sha256, doc.license, doc.collected_at AS CollectedAt,
                   coalesce(piece.locator, observation.locator) AS Locator,
                   coalesce(piece.revision, origin.revision, batch.revision) AS Revision,
                   coalesce(piece.external_id, observation.external_id) AS ObservationKey,
                   coalesce(p.is_documentary, false) AS IsDocumentary, observation.id AS ObservationId,
                   observation.kind AS ObservationKind, observation.assertion_kind AS AssertionKind,
                   batch.source AS ObservationSource, piece.context_locator AS ContextLocator, piece.record_url AS RecordUrl,
                   piece.excerpt, piece.context_excerpt AS ContextExcerpt,
                   piece.signature_excerpt AS SignatureExcerpt, piece.citation_locator AS CitationLocator,
                   p.starts_on AS ComparisonDate, p.uses_signature AS UsesSignature,
                   p.silent_act_articles AS SilentActArticles,
                   p.assignment_id AS AssignmentId, p.appointment_id AS AppointmentId,
                   p.mandate_id AS MandateId, p.filing_id AS FilingId,
                   CASE WHEN p.method = 'official_position_affiliation' THEN p.support_ids[1] END AS AffiliationClaimId,
                   CASE WHEN p.method = 'official_position_affiliation' THEN p.support_ids[2] END AS AffiliationDecisionId,
                   CASE WHEN p.method = 'official_position_affiliation' AND p.supported_hearing AND piece.role = 'hearing_organization'
                        THEN p.support_ids[2] END AS SupportObservationId, doc.published_on::text AS PublishedOn
            FROM root LEFT JOIN pairs AS p ON true
            LEFT JOIN ingestion.observation AS filing ON filing.id = p.declaration_observation_id
            LEFT JOIN LATERAL (
                SELECT identified.*, NULL::bigint AS observation_id, NULL::integer AS ordinal,
                       NULL::text AS context_locator, NULL::text AS record_url,
                       NULL::text AS title, NULL::text AS excerpt, NULL::text AS context_excerpt,
                       NULL::text AS signature_excerpt, NULL::text AS citation_locator
                FROM (VALUES
                    ('actor', p.actor_document_id, p.actor_locator, p.actor_revision, p.actor_record),
                    ('index', p.index_document_id, p.index_locator, NULL, NULL),
                    ('xml', p.xml_document_id, p.xml_uuid_locator, NULL, NULL),
                    ('filing', p.alias_document_id, coalesce(p.declaration_locator, p.alias_locator),
                     p.alias_revision, coalesce(filing.external_id, p.alias_record))
                ) AS identified(role, document_id, locator, revision, external_id)
                WHERE NOT p.is_documentary AND identified.document_id IS NOT NULL
                UNION ALL
                SELECT endpoint.role,
                       CASE WHEN p.supported_hearing AND endpoint.role = 'filing' THEN p.alias_document_id END,
                       CASE WHEN p.supported_hearing AND endpoint.role = 'filing' THEN p.alias_locator END,
                       NULL, NULL, endpoint.observation_id, endpoint.ordinal,
                       NULL, NULL, NULL, NULL, NULL, NULL, NULL
                FROM (VALUES ('actor', p.canonical_observation_id, -2), ('filing', p.alias_observation_id, -1))
                    AS endpoint(role, observation_id, ordinal)
                WHERE p.is_documentary
                UNION ALL
                SELECT proof.kind, NULL, proof.locator, NULL, NULL, proof.observation_id, proof.ordinal,
                       proof.context_locator, proof.record_url, NULL, NULL, NULL, NULL, NULL
                FROM read_model.career_proof_pieces(p.canonical_id, p.alias_id) AS proof

                WHERE p.is_documentary AND p.method NOT IN ('nominal_document', 'official_holder_attestation', 'named_document_citation', 'dated_mandate', 'mandate_summary', 'government_appointment', 'official_position_affiliation', 'reviewed_assembly_hearing_split')

                UNION ALL
                SELECT proof.kind, NULL, proof.locator, NULL, NULL, proof.observation_id, proof.ordinal,
                       proof.context_locator, proof.record_url, NULL, NULL, NULL, NULL, NULL
                FROM read_model.cited_assignment_pieces(p.canonical_id, p.alias_id) AS proof
                WHERE p.method = 'nominal_document'
                UNION ALL
                SELECT proof.kind, NULL, proof.locator, NULL, NULL, proof.observation_id, proof.ordinal,
                       proof.context_locator, proof.record_url, proof.title, proof.excerpt, proof.context_excerpt,
                       proof.signature_excerpt, proof.citation_locator
                FROM read_model.holder_pieces(p.canonical_id, p.alias_id) AS proof
                WHERE p.method = 'official_holder_attestation'
                UNION ALL
                SELECT 'mandate', NULL, NULL, NULL, NULL, mandate.observation_id, mandate.ordinal,
                       NULL, NULL, NULL, NULL, NULL, NULL, NULL
                FROM read_model.territorial_mandate_identity AS proof
                CROSS JOIN LATERAL (VALUES (proof.claim_observation_id, 1), (proof.decision_observation_id, 2))
                    AS mandate(observation_id, ordinal)
                WHERE p.method = 'dated_mandate' AND (proof.canonical_id, proof.alias_id) = (p.canonical_id, p.alias_id)

                UNION ALL
                SELECT 'mandate', NULL, NULL, NULL, NULL, piece.observation_id, piece.ordinal::integer,
                       NULL, NULL, NULL, NULL, NULL, NULL, NULL
                FROM unnest(p.support_ids) WITH ORDINALITY piece(observation_id, ordinal)
                WHERE p.method = 'mandate_summary'
                UNION ALL
                SELECT proof.kind, NULL, proof.locator, NULL, NULL, proof.observation_id, proof.ordinal,
                       proof.context_locator, proof.record_url, proof.title, proof.excerpt, proof.context_excerpt, NULL, NULL
                FROM read_model.government_dossier_pieces(p.assignment_id, p.appointment_id, p.mandate_id,
                    p.filing_id, p.official_reference) AS proof
                WHERE p.method = 'government_appointment'

                UNION ALL
                SELECT piece.kind, piece.document_id, piece.locator, NULL, NULL, piece.observation_id, piece.ordinal::integer,
                       NULL, NULL, NULL, NULL, NULL, NULL, NULL
                FROM read_model.official_affiliation_pieces(p.canonical_id, p.alias_id) piece
                WHERE p.method = 'official_position_affiliation'
                  AND (piece.claim_observation_id, piece.decision_observation_id) = (p.support_ids[1], p.support_ids[2])
                UNION ALL
                SELECT 'hearing', NULL, NULL, NULL, NULL, piece.observation_id, piece.ordinal,
                       NULL, NULL, NULL, NULL, NULL, NULL, NULL
                FROM unnest(p.support_ids) WITH ORDINALITY piece(observation_id, ordinal)
                WHERE p.method = 'reviewed_assembly_hearing_split'
            ) AS piece ON true
            LEFT JOIN LATERAL (
                SELECT id, batch_id, kind, assertion_kind, external_id, locator
                FROM ingestion.public_observation WHERE id = piece.observation_id LIMIT 1
            ) AS observation ON true
            LEFT JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
            LEFT JOIN read_model.admitted_origin origin ON origin.observation_id = observation.id
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = observation.id
            LEFT JOIN ingestion.document AS doc ON doc.id = coalesce(piece.document_id, linked.document_id, batch.document_id)
                AND (NOT p.is_documentary OR NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = doc.id OFFSET 0))
            WHERE p.is_documentary IS NOT TRUE OR doc.id IS NOT NULL
            ORDER BY p.is_documentary, p.starts_on NULLS FIRST, p.alias_id, p.filing_authority, p.checked_id, p.reference_id,
                     p.assignment_id, p.appointment_id, p.mandate_id, p.filing_id, piece.ordinal, doc.id
            ) entry
            """;

    private static object Link(Piece[] rows)
    {
        var actor = rows.Single(p => p.Role == "actor");
        var filing = rows.Single(p => p.Role == "filing");
        var indexed = rows.SingleOrDefault(p => p.Role == "index");
        var xml = rows.SingleOrDefault(p => p.Role == "xml");
        var governmentClaim = actor.Method == "government_appointment" ? rows.FirstOrDefault(p => p.Role == "assignment") : null;
        var governmentDecision = actor.Method == "government_appointment" ? rows.FirstOrDefault(p => p.Role == "appointment") : null;
        return new
        {
            actor.CanonicalId,
            actor.AliasId,
            actor.Method,
            actor.RuleVersion,
            actor.ReferenceId,
            providerEntityId = actor.HolderLink || actor.Method is "government_appointment" or "corroborated_person_records" ? null : actor.ActorKey,
            actor.ComparisonDate,
            actor.UsesSignature,
            actor.SilentActArticles,
            governmentDossier = actor.AssignmentId.HasValue ? new
            {
                actor.AssignmentId,
                actor.AppointmentId,
                actor.MandateId,
                actor.FilingId
            } : null,
            claimEvidenceId = actor.HolderLink ? actor.ActorEvidenceId : governmentClaim?.ObservationId,
            decisionEvidenceId = actor.HolderLink ? actor.AliasEvidenceId : governmentDecision?.ObservationId,
            claimLocator = actor.HolderLink ? actor.ActorLocator : governmentClaim?.Locator,
            decisionLocator = actor.HolderLink ? actor.AliasLocator : governmentDecision?.Locator,
            canonicalEvidenceId = actor.ActorEvidenceId,
            canonicalLocator = actor.ActorLocator,
            canonicalDocumentId = actor.DocumentId,
            canonicalDocumentKey = actor.DocumentKey,
            canonicalSource = actor.ActorSource,
            actor.AliasEvidenceId,
            actor.AliasLocator,
            aliasDocumentId = filing.DocumentId,
            aliasDocumentKey = filing.DocumentKey,
            actor.AliasSource,
            // Both public identity contracts retain these historical property names.
            hatvpProof = indexed is null || xml is null ? null : new
            {
                index = new { indexed.Url, indexed.Sha256, key = indexed.DocumentKey, indexed.Locator },
                xml = new { xml.Url, xml.Sha256, key = xml.DocumentKey, uuidLocator = xml.Locator, versionLocator = xml.DeclarationVersionLocator },
                filing = new { authority = filing.FilingAuthority, filing.Url, filing.Sha256, filing.Locator, filing.DeclarationId, filing.DeclarationVersion },
                actor = new { actor.Url, actor.Sha256, actor.Locator, dossierLocator = actor.DossierLocator },
                actor.ValidUntil
            },
            documentaryProofs = actor.IsDocumentary
                ? rows.Where(p => !p.IsEndpoint).Select(p => p.DocumentaryProof())
                : null,
            sources = rows.Where(p => p.IsEvidenceSource).Select(p => p.Evidence())
        };
    }

    private sealed record Piece(string RequestedKey, string RequestedName, string RequestedSource,
        string State, bool Ambiguous, Guid? CanonicalId, string? ActorKey, string? ActorName, string? ActorSource,
        Guid? AliasId, string? AliasKey, string? AliasName, string? AliasSource, string? Method, int? RuleVersion,
        long? FilingIndexId, string? FilingAuthority, string? ReferenceId, long? ActorEvidenceId, long? AliasEvidenceId, string? ActorLocator, string? AliasLocator,
        DateTime? ValidUntil, string? DeclarationId, string? DeclarationVersion, string? DossierUrl,
        string? DossierLocator, string? DeclarationVersionLocator, string? Role,
        long? DocumentId, string? DocumentKey, string? Dataset, string? Producer, string? Title, string? ActTitle,
        string? Url, string? Version,
        string? Sha256, string? License, DateTime? CollectedAt, string? Locator, long? Revision, string? ObservationKey,
        bool IsDocumentary, long? ObservationId, string? ObservationKind, string? AssertionKind, string? ObservationSource,
        string? ContextLocator, string? RecordUrl, string? Excerpt, string? ContextExcerpt,
        string? SignatureExcerpt, string? CitationLocator, DateOnly? ComparisonDate, bool? UsesSignature, Array? SilentActArticles,
        long? AssignmentId, long? AppointmentId, long? MandateId, long? FilingId,
        long? AffiliationClaimId, long? AffiliationDecisionId, long? SupportObservationId, string? PublishedOn)
    {
        public bool IsEndpoint => Role is "actor" or "filing";
        public bool HolderLink => Method == "official_holder_attestation";
        public bool IsEvidenceSource => !IsEndpoint || (!HolderLink && Method is not
            ("nominal_document" or "government_appointment" or "official_position_affiliation" or "reviewed_assembly_hearing_split"));

        public object DocumentaryProof() => new
        {
            kind = Role,
            ObservationId,
            key = DocumentKey,
            Producer,
            document = Title,
            ActTitle,
            source = Dataset,
            License,
            Version,
            Sha256,
            CollectedAt,
            Locator,
            documentUrl = Url,
            ContextLocator,
            Excerpt,
            ContextExcerpt,
            SignatureExcerpt,
            CitationLocator,
            url = RecordUrl ?? Url
        };

        public Evidence Evidence()
        {
            var declaration = Role == "filing" && DeclarationId is not null;
            var kind = ObservationKind switch
            {
                "nominal_decision" => "decision",
                string observationKind => observationKind,
                _ => declaration ? "declaration" : "person"
            };
            var target = Revision is { } revision && ObservationKey is not null
                ? CanonicalReads.Reference(kind, ObservationSource ?? Dataset!, revision, ObservationKey, SupportObservationId) : null;
            if (IsDocumentary)
            {
                var title = Role switch
                {
                    "appointment" when HolderLink || Method == "government_appointment" => $"Acte de nomination · {ActTitle ?? Title}",
                    "assignment" when Method == "government_appointment" => $"Affectation officielle · {Title}",
                    "declared_mandate" => $"Mandat déclaré · {Title}",
                    "declaration" => $"Déclaration · {Title}",
                    "reference_affiliation" => $"Fonction dans l’annuaire · {Title}",
                    "reference_organization" => $"Organisme de l’annuaire · {Title}",
                    "hearing_affiliation" => $"Fonction citée en audition · {Title}",
                    "hearing_organization" => $"Organisme cité en audition · {Title}",
                    "hearing" => $"Rôle cité en audition · {Title}",
                    "official_holder_attestation" => $"Décret d’attributions · {ActTitle ?? Title}",
                    _ => Title
                };
                return new Evidence(target ?? $"{DocumentKey}:{ReferenceId}", target is not null, Dataset, Producer,
                    DocumentKey, title, Url, License, CollectedAt, Locator,
                    CitationLocator is not null ? [Locator!, CitationLocator, ContextLocator!] :
                    ContextLocator is { } context ? [Locator!, context] : null,
                    HolderLink ? "official-act" : CanonicalReads.EvidenceNature(AssertionKind!),
                    RecordUrl, Version, Sha256, Excerpt, ContextExcerpt, SignatureExcerpt);
            }

            return new Evidence(target ?? $"{DocumentKey}:{ReferenceId}", target is not null, Dataset, Producer,
                DocumentKey, Title, Url, License, CollectedAt, Locator,
                Role == "xml" ? [Locator!, DeclarationVersionLocator!]
                    : Role == "actor" && DossierLocator is { } path ? [Locator!, path] : null,
                Role switch
                {
                    "index" => "institutional-identifier",
                    "xml" => "declaration",
                    _ => declaration ? "declaration" : "parliamentary-record"
                },
                declaration ? DossierUrl : null, declaration || Role == "xml" ? DeclarationVersion : Version, Sha256);
        }
    }

    private sealed record Evidence(string Id, bool PublicReference, string? Dataset, string? Producer, string? ExternalId,
        string? Title, string? Url, string? License, DateTime? CollectedAt, string? Locator, string[]? Locators,
        string Nature, string? RecordUrl, string? Version, string? Sha256,
        string? Excerpt = null, string? ContextExcerpt = null, string? SignatureExcerpt = null);
}
