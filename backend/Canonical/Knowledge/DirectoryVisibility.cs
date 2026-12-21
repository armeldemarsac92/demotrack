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

    internal const string PublicDirectoryEntry = $$"""
        CASE WHEN (entry.source, entry.revision) IN (SELECT source, revision FROM current_revision) THEN
            EXISTS (
                SELECT FROM ingestion.public_observation AS proof
                WHERE proof.id = entry.observation_id AND {{LinkedDocumentIsPublic}}
                OFFSET 0
            ) AND read_model.directory_source_proof_is_public(entry)
        ELSE false END
        """;

    internal const string CanonicalDirectoryEntry = """
        NOT EXISTS (
            SELECT FROM read_model.directory_alias_candidate AS alias
            WHERE alias.alias_id = entry.entity_id AND read_model.directory_visible_anchor(alias.alias_id) <> alias.alias_id
            OFFSET 0
        )
        """;

    internal const string VisiblePeople = $$"""
        FROM read_model.projected_identity AS entry
        WHERE entry.kind = 'person' AND {{PublicDirectoryEntry}} AND {{CanonicalDirectoryEntry}}
        """;

    // Resolve only the requested ids. Both the audit and the reader must
    // count the same directly visible people before applying a size limit.
    internal const string VisiblePersonById = $$"""
        CROSS JOIN LATERAL (
            SELECT entry.entity_id, entry.observation_id, entry.display_name, entry.source
            {{VisiblePeople}} AND entry.entity_id = target.id LIMIT 1
        ) AS person
        """;
}
