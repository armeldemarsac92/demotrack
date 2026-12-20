using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

internal static class BiographySenateProfiles
{
    internal static async Task CollectAsync(NpgsqlDataSource database, BiographyConnector connector,
        DateTimeOffset collectedAt, CancellationToken token)
    {
        const string source = BiographyConnector.Source;
        await using var db = await database.OpenConnectionAsync(token);
        var actors = (await db.QueryAsync<SenateBiographyActor>(new CommandDefinition("""
            SELECT substr(p.source_entity_id, length('senat:person:') + 1) AS ExternalId,
                   p.given_name || ' ' || p.family_name AS Name, p.observation_id::text AS DocumentId
            FROM knowledge.source_projection current
            JOIN ingestion.batch b ON (b.source, b.revision) = (current.source, current.revision)
            JOIN ingestion.person_observation p ON p.batch_id = b.id
            JOIN ingestion.public_observation o ON o.id = p.observation_id
            LEFT JOIN ingestion.biography_senate_check checked ON checked.actor_key = p.source_entity_id
            WHERE current.source = 'senat' AND p.source_entity_id ~ '^senat:person:[0-9]{5}[A-Z]$'
              AND read_model.observation_is_published(p.observation_id)
              AND (checked.actor_observation_id IS DISTINCT FROM p.observation_id OR checked.attempted_at <= @before)
            ORDER BY checked.attempted_at NULLS FIRST, p.source_entity_id
            """, new { before = collectedAt.AddDays(-30).ToUniversalTime() }, cancellationToken: token))).ToArray();
        if (actors.Length == 0 || !await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            INSERT INTO ingestion.biography_senate_index(singleton, attempted_at) VALUES (true, @collectedAt)
            ON CONFLICT (singleton) DO UPDATE SET attempted_at = EXCLUDED.attempted_at
            WHERE ingestion.biography_senate_index.attempted_at <= @collectedAt - interval '1 day'
            RETURNING true
            """, new { collectedAt = collectedAt.ToUniversalTime() }, cancellationToken: token)))
            return;

        try
        {
            await foreach (var observed in connector.ReadSenateTargetsAsync(actors, token))
            {
                var result = observed;
                await using var tx = await db.BeginTransactionAsync(token);
                await SnapshotStore.LockSourceAsync(db, tx, source, token);
                await db.ExecuteAsync(new CommandDefinition("SELECT key FROM ingestion.source WHERE key = 'senat' FOR SHARE",
                    transaction: tx, cancellationToken: token));
                // The matricule and the exact still-public export row must agree.
                var actorId = long.Parse(result.Actor.DocumentId, System.Globalization.CultureInfo.InvariantCulture);
                var actorKey = "senat:person:" + result.Actor.ExternalId;
                if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT EXISTS (
                        SELECT FROM knowledge.source_projection current
                        JOIN ingestion.batch b ON (b.source, b.revision) = (current.source, current.revision)
                        JOIN ingestion.person_observation person ON person.batch_id = b.id
                        JOIN ingestion.public_observation proof ON proof.id = person.observation_id
                        WHERE current.source = 'senat' AND person.observation_id = @actorId AND person.source_entity_id = @actorKey
                          AND read_model.observation_is_published(person.observation_id))
                    """, new { actorId, actorKey }, tx, cancellationToken: token)))
                    continue;
                long? documentId = null;
                if (result.Document is { } document)
                {
                    documentId = await BiographyCaptureRepository.InsertDocumentAsync(db, tx, source, NoticeDocumentKey(source, actorKey, document), document, "senate-profile:" + document.Sha256,
                        [document.Id, document.Url], null, token);
                    if (await db.ExecuteScalarAsync<bool>(new CommandDefinition(
                        "SELECT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = @documentId)",
                        new { documentId }, tx, cancellationToken: token)))
                    {
                        documentId = null;
                        result = result with { Status = "withdrawn", Profession = null };
                    }
                }
                await db.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ingestion.biography_senate_check (actor_key, actor_observation_id, index_sha256, url,
                        attempted_at, status, profile_document_id, profession)
                    VALUES (@actorKey, @actorId, @IndexSha256, @url, @collectedAt, @Status, @documentId, @Profession)
                    ON CONFLICT (actor_key) DO UPDATE SET actor_observation_id = EXCLUDED.actor_observation_id,
                        index_sha256 = EXCLUDED.index_sha256, url = EXCLUDED.url, attempted_at = EXCLUDED.attempted_at,
                        status = EXCLUDED.status, profile_document_id = EXCLUDED.profile_document_id, profession = EXCLUDED.profession
                    WHERE ingestion.biography_senate_check.attempted_at <= EXCLUDED.attempted_at
                    """, new
                {
                    actorKey,
                    actorId,
                    result.IndexSha256,
                    url = result.Url.AbsoluteUri,
                    collectedAt = collectedAt.ToUniversalTime(),
                    result.Status,
                    documentId,
                    result.Profession
                }, tx, cancellationToken: token));
                if (result.Status == "unpublished")
                    await BiographyCaptureRepository.WithdrawGoneAsync(db, tx, source, [result.Url.AbsoluteUri], token);
                await tx.CommitAsync(token);
            }
        }
        catch (Exception error) when (BiographyConnector.IsDiscoveryFailure(error, token))
        {
            // Failure to obtain the auxiliary Senate index does not invalidate the accepted memorial notices.
        }
    }
}
