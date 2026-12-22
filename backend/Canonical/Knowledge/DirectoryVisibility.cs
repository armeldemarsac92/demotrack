namespace Demotrack.Canonical.Knowledge;

internal static class DirectoryVisibility
{
    internal const string LinkedDocumentIsPublic = """
        NOT EXISTS (
            SELECT FROM ingestion.observation_document AS linked
            JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
            WHERE linked.observation_id = proof.id OFFSET 0
        )
        """;

    internal const string CurrentDirectoryRevisions = """
        WITH current_revision AS MATERIALIZED (
            SELECT source, revision FROM read_model.directory_current_revision
        )
        """;

    internal const string IsLegalUnit = """
        entry.kind = 'organization' AND EXISTS (
            SELECT FROM ingestion.organization_observation org
            WHERE org.observation_id = entry.observation_id AND org.organization_kind = 'legal_unit')
        """;

    internal const string PublicDirectoryEntry = $$"""
        CASE WHEN {{IsLegalUnit}} THEN EXISTS (
            SELECT FROM read_model.legal_unit_directory unit
            WHERE (unit.observation_id, unit.entity_id) = (entry.observation_id, entry.entity_id) OFFSET 0
        ) WHEN (entry.source, entry.revision) IN (SELECT source, revision FROM current_revision) THEN
            EXISTS (
                SELECT FROM ingestion.public_observation AS proof
                WHERE proof.id = entry.observation_id AND {{LinkedDocumentIsPublic}}
                OFFSET 0
            ) AND read_model.directory_source_proof_is_public(entry)
        ELSE false END
        """;

    // A proposed redirect never hides a visible organization when the
    // target or its supporting equivalence has ceased to be public.
    internal const string PublicOrganizationAnchor = """
        SELECT anchor.anchor_id
        FROM LATERAL (
            SELECT anchor_id FROM read_model.graph_organization_anchor
            WHERE requested_id = entry.entity_id OFFSET 0
        ) anchor
        WHERE anchor.anchor_id <> entry.entity_id AND EXISTS (
            SELECT FROM read_model.published_identity item WHERE item.entity_id = anchor.anchor_id OFFSET 0)
        """;

    internal const string CanonicalOrganizationEntry = $$"""
        CASE WHEN entry.entity_id IN (SELECT alias_id FROM read_model.search_alias)
             THEN NOT EXISTS ({{PublicOrganizationAnchor}})
             ELSE true END
        """;

    internal const string CanonicalPersonEntry = """
        NOT EXISTS (
            SELECT FROM read_model.directory_alias_candidate AS alias
            WHERE alias.alias_id = entry.entity_id AND read_model.directory_visible_anchor(alias.alias_id) <> alias.alias_id
            OFFSET 0
        )
        """;

    internal const string VisiblePeople = $$"""
        FROM read_model.projected_identity AS entry
        WHERE entry.kind = 'person' AND {{PublicDirectoryEntry}} AND {{CanonicalPersonEntry}}
        """;
}
