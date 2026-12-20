namespace Demotrack.Canonical;

internal static class DecisionQueries
{
    internal const string Coverage = """
        SELECT document_id AS DocumentId, coverage_start::text AS CoverageStart, coverage_end::text AS CoverageEnd, filename
        FROM read_model.jorf_coverage
        WHERE coverage_start IS NOT NULL AND coverage_end IS NOT NULL
        ORDER BY coverage_start, coverage_end, document_id;
        SELECT archive AS Filename, outcome
        FROM ingestion.pending_jorf_daily_issues(@MappingRevision)
        ORDER BY edition_order
        """;

    private const string VisibleDecisions = """
        , decisions AS MATERIALIZED (
            SELECT visible.*, row_number() OVER (
                PARTITION BY visible.external_id
                ORDER BY edition.edition_order DESC NULLS LAST, visible.revision DESC, visible.observation_id DESC
            ) AS proof_order
            FROM members AS member
            JOIN read_model.projected_nominal_decision AS candidate ON candidate.subject_id = member.subject_id
            JOIN ingestion.batch AS edition ON (edition.source, edition.revision) = (candidate.source, candidate.revision)
            CROSS JOIN LATERAL (
                SELECT visible.* FROM read_model.jorf_decision AS visible
                WHERE visible.observation_id = candidate.observation_id
                  AND (member.known_person OR visible.publication_scope <> '')
                LIMIT 1
            ) AS visible
        )
        """;

    private const string DecisionFields = """
        SELECT decision.observation_id AS EvidenceId, decision.subject_id AS SubjectId, decision.subject_name AS SubjectName,
               decision.decision_kind AS DecisionKind, decision.text_id AS TextId, decision.article_id AS ArticleId,
               decision.title, decision.excerpt, decision.published_on::text AS PublishedOn, decision.signed_on::text AS SignedOn,
               decision.effective_on::text AS EffectiveOn, decision.context_locator AS ContextLocator,
               decision.context_excerpt AS ContextExcerpt, decision.source, decision.revision, document.external_id AS DocumentKey,
               decision.external_id AS ObservationKey, decision.locator, document.producer,
               document.title AS Document, document.url AS DocumentUrl, document.version AS DocumentVersion,
               document.license, proof.assertion_kind AS AssertionKind, proof.document_references AS OtherReferences,
               decision.extracted_role_title AS ExtractedRoleTitle, decision.nor, decision.government_role AS GovernmentRole,
               CASE WHEN decision.decision_kind = 'nomination' AND decision.effective_on IS NULL
                    THEN ingestion.silent_act_articles(decision.observation_id) END AS SilentActArticles,
               CASE WHEN decision.article_id ~ '^JORFARTI[0-9]{12}$'
                    THEN 'https://www.legifrance.gouv.fr/jorf/article_jo/' || decision.article_id
                    WHEN decision.text_id ~ '^JORFTEXT[0-9]{12}$'
                    THEN 'https://www.legifrance.gouv.fr/jorf/id/' || decision.text_id END AS RecordUrl,
               document.collected_at AS CollectedAt, chosen.observation_id AS Head, decision.proof_order AS ProofOrder
        FROM chosen JOIN decisions AS decision ON decision.external_id = chosen.external_id
        JOIN ingestion.observation AS proof ON proof.id = decision.observation_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = decision.observation_id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (decision.source, coalesce(linked.document_id, decision.document_id))
        """;

    internal const string Profile = """
        WITH members AS (
            SELECT unnest(@members::uuid[]) AS subject_id, true AS known_person
        )
        """ + "\n" + VisibleDecisions + "\n" + """
        , chosen AS (
            SELECT observation_id, external_id, published_on FROM decisions WHERE proof_order = 1
            ORDER BY published_on DESC NULLS LAST, external_id LIMIT 100
        )
        """ + "\n" + DecisionFields + "\n" + """
        ORDER BY chosen.published_on DESC NULLS LAST, chosen.external_id, decision.proof_order
        """;

    internal const string Page = """
        WITH entity_scope AS MATERIALIZED (
            SELECT entity_id, kind FROM read_model.resolve_public_graph_node(@id)
        ), members AS (
            SELECT @id::uuid AS subject_id, EXISTS (SELECT FROM entity_scope WHERE kind = 'person') AS known_person
            UNION
            SELECT member.id, true
            FROM entity_scope AS root
            CROSS JOIN LATERAL read_model.graph_incidence(root.entity_id, root.kind, 0) AS incidence
            CROSS JOIN unnest(incidence.members) AS member(id)
            WHERE root.kind = 'person'
        )
        """ + "\n" + VisibleDecisions + "\n" + """
        , chosen AS (
            SELECT observation_id, external_id FROM decisions
            WHERE proof_order = 1 AND observation_id > @after
            ORDER BY observation_id LIMIT @limit
        ), page AS (
        """ + "\n" + DecisionFields + "\n" + """
        )
        SELECT page.*
        FROM (SELECT true WHERE EXISTS (SELECT FROM entity_scope) OR EXISTS (SELECT FROM decisions)) AS found
        LEFT JOIN page ON true
        ORDER BY page.Head, page.ProofOrder
        """;
}
