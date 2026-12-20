namespace Demotrack.Canonical.Knowledge;

// Batches include both sides of an edition replacement. A recheck can also
// move an independent anchor without importing a new document.
internal sealed record ProjectionChange(Guid[] Batches, string? Source = null, string? Scope = null, string? Key = null)
{
    // Older proof families can gain or lose visibility without writing
    // a new identity decision. Recheck their dependent witnesses as well.
    public Guid[] AffectedHolders { get; init; } = [];

    internal static ProjectionChange Anchors { get; } = new([]);

    internal static ProjectionChange Publication(Guid batch, Guid? previous = null) =>
        new(previous is { } old && old != batch ? [batch, old] : [batch]);

    internal static ProjectionChange Withdrawal(string source, string scope, string key) =>
        new([], source, scope, key);

    internal static ProjectionChange Rebuild(string source) => new([], source);

    // The calling repository supplies typed inputs with observation_id and
    // batch_id. This selection identifies dependencies and grants no rights.
    internal const string ChangedObservations = """
        withdrawals AS MATERIALIZED (
            SELECT @Source::text AS source, @Scope::text AS scope, @Key::text AS external_id
            WHERE @Scope::text IS NOT NULL
            UNION
            SELECT source, scope, external_id FROM ingestion.withdrawal
            WHERE changed_in = pg_current_xact_id_if_assigned()
        ), changed AS MATERIALIZED (
            SELECT i.observation_id AS id FROM inputs i JOIN ingestion.batch b ON b.id = i.batch_id
            WHERE @Scope::text IS NULL AND (b.id = ANY(@Batches) OR b.source = @Source)
            UNION ALL
            SELECT o.id FROM withdrawals w JOIN ingestion.batch b ON b.source = w.source
            JOIN ingestion.observation o ON o.batch_id = b.id AND o.external_id = w.external_id
            WHERE w.scope = 'observation'
            UNION ALL
            SELECT o.id FROM withdrawals w JOIN ingestion.batch b ON b.source = w.source
            JOIN ingestion.observation o ON o.batch_id = b.id AND o.source_record_id = w.external_id
            WHERE w.scope = 'observation' AND o.source_record_id <> o.external_id
            UNION ALL
            SELECT k.observation_id FROM withdrawals w
            JOIN ingestion.observation_withdrawal_key k ON (k.scope, k.external_id) = (w.scope, w.external_id)
            JOIN ingestion.observation o ON o.id = k.observation_id
            JOIN ingestion.batch b ON b.id = o.batch_id AND b.source = w.source
            UNION ALL
            SELECT i.observation_id FROM withdrawals w
            JOIN ingestion.document d ON d.source = w.source AND w.external_id = ANY(d.withdrawal_keys)
            JOIN ingestion.batch b ON b.document_id = d.id
            JOIN inputs i ON i.batch_id = b.id
            WHERE w.scope = 'document'
            UNION ALL
            SELECT i.observation_id FROM withdrawals w
            JOIN ingestion.document d ON d.source = w.source AND w.external_id = ANY(d.withdrawal_keys)
            JOIN ingestion.observation_document linked ON linked.document_id = d.id
            JOIN inputs i ON i.observation_id = linked.observation_id
            WHERE w.scope = 'document'
            UNION ALL
            SELECT i.observation_id FROM knowledge.document_analysis_binding binding
            JOIN ingestion.batch admitted ON admitted.id = binding.admitted_batch_id
            JOIN ingestion.batch edition ON edition.source = admitted.source
                AND edition.publication_scope = admitted.publication_scope
                AND (edition.id = admitted.id OR (admitted.publication_scope <> '' AND edition.revision > admitted.revision))
            JOIN inputs i ON i.batch_id = edition.id
            WHERE binding.changed_in = pg_current_xact_id_if_assigned()
        )
        """;
}
