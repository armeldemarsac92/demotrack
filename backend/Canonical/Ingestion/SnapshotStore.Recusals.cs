namespace Demotrack.Canonical.Ingestion;

internal sealed partial class SnapshotStore
{
    private static object RecusalFields(RecusalObservation item) => new
    {
        item.ActNumber,
        item.Role,
        item.SignedOn,
        item.ReferenceUrl,
        item.ReferenceKey,
        item.Scope,
        item.TransferTo,
        item.EffectiveOn,
        item.Excerpt,
        item.TextId,
        item.Nor,
        item.Article
    };

    private const string WriteRecusalObservations = WriteObservationRows + """
        , members AS (
            INSERT INTO ingestion.recusal_edition_member(batch_id, act_number, signed_on, reference_key, text_id, nor, article_id)
            SELECT @BatchId, recusal ->> 'ActNumber',
                CASE WHEN visibility = 'public' THEN (recusal ->> 'SignedOn')::date END,
                CASE WHEN visibility = 'public' THEN recusal ->> 'ReferenceKey' END,
                CASE WHEN visibility = 'public' THEN recusal ->> 'TextId' END,
                CASE WHEN visibility = 'public' THEN recusal ->> 'Nor' END,
                CASE WHEN visibility = 'public' THEN recusal #>> '{Article,ExternalId}' END
            FROM supplied WHERE kind = 'recusal'
        ), measures AS (
            SELECT observed.id, detail.*
            FROM observed JOIN retained USING (external_id)
            CROSS JOIN LATERAL jsonb_to_record(recusal) AS detail(
                "ActNumber" text, "Role" text, "SignedOn" date, "ReferenceUrl" text, "ReferenceKey" text,
                "Scope" text, "TransferTo" text, "EffectiveOn" date, "Excerpt" text, "TextId" text, "Nor" text,
                "Article" jsonb)
            WHERE kind = 'recusal'
        ), documents AS (
            INSERT INTO ingestion.document(source, external_id, version, producer, title, url, license, collected_at,
                                           published_on, sha256, provider_updated_at)
            SELECT @Source, article."ExternalId", article."Version", article."Producer", article."Title", article."Url",
                   article."License", article."CollectedAt", article."PublishedOn", article."Sha256", article."ProviderUpdatedAt"
            FROM measures
            CROSS JOIN LATERAL jsonb_to_record("Article") AS article(
                "ExternalId" text, "Version" text, "Producer" text, "Title" text, "Url" text, "License" text,
                "CollectedAt" timestamptz, "PublishedOn" date, "Sha256" text, "ProviderUpdatedAt" timestamptz)
            WHERE "Article" IS NOT NULL
            ON CONFLICT (source, external_id, version, sha256) DO UPDATE SET sha256 = EXCLUDED.sha256
            RETURNING id, external_id, version, sha256
        ), articles AS (
            INSERT INTO ingestion.observation_document(observation_id, document_id)
            SELECT measures.id, documents.id FROM measures JOIN documents
              ON (documents.external_id, documents.version, documents.sha256) =
                 ("Article" ->> 'ExternalId', "Article" ->> 'Version', "Article" ->> 'Sha256')
        ), recusals AS (
            INSERT INTO ingestion.recusal_observation(observation_id, batch_id, act_number, role, signed_on, reference_url,
                reference_key, scope, transfer_to, effective_on, excerpt, text_id, nor, article_id)
            SELECT measures.id, @BatchId, "ActNumber", "Role", "SignedOn", "ReferenceUrl", "ReferenceKey",
                   coalesce("Scope", prior.scope), coalesce("TransferTo", prior.transfer_to),
                   "EffectiveOn", "Excerpt", "TextId", "Nor", "Article" ->> 'ExternalId'
            FROM measures
            LEFT JOIN LATERAL (
                -- Preserve already documented fields on identical original article bytes.
                SELECT former.scope, former.transfer_to
                FROM ingestion.recusal_observation AS former
                JOIN knowledge.snapshot_publication AS published ON published.batch_id = former.batch_id
                JOIN ingestion.public_observation AS observed ON observed.id = former.observation_id
                JOIN ingestion.batch AS batch ON batch.id = observed.batch_id AND batch.source = @Source
                JOIN ingestion.observation_document AS linked ON linked.observation_id = observed.id
                JOIN ingestion.document AS document ON document.id = linked.document_id AND document.source = batch.source
                WHERE (former.act_number, former.signed_on) = ("ActNumber", "SignedOn")
                  AND (document.external_id, document.sha256) = ("Article" ->> 'ExternalId', "Article" ->> 'Sha256')
                  AND (former.scope IS NOT NULL OR former.transfer_to IS NOT NULL)
                  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document AS hidden WHERE hidden.id IN (batch.document_id, document.id))
                  AND NOT EXISTS (
                      SELECT FROM ingestion.withdrawal AS withdrawal
                      WHERE withdrawal.source = batch.source AND (
                          withdrawal.scope = 'observation' AND withdrawal.external_id IN (observed.external_id, observed.source_record_id)
                          OR EXISTS (SELECT FROM ingestion.observation_withdrawal_key AS alias WHERE alias.observation_id = observed.id
                              AND (alias.scope, alias.external_id) = (withdrawal.scope, withdrawal.external_id))))
                ORDER BY batch.revision DESC LIMIT 1
            ) AS prior ON true
        )
        """ + CountObserved;
}
