using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class SnapshotDocuments(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
    CancellationToken token)
{
    internal static string[] WithdrawalKeys(ObservationDocument document)
    {
        IEnumerable<string> documentKeys = document.WithdrawalAliases;
        if (document.PublicKey is { } publicKey)
            documentKeys = documentKeys.Append(publicKey);
        var aliases = documentKeys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (aliases.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Une clé de retrait ne peut pas être vide.");
        return aliases;
    }

    internal Task<long> SaveAsync(ObservationDocument document, string[] aliases) =>
        connection.QuerySingleAsync<long>(new CommandDefinition("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                                            published_on, sha256, provider_updated_at, withdrawal_aliases, public_key)
            VALUES (@Source, @ExternalId, @Version, @Producer, @Title, @Url, @License, @CollectedAt,
                    CAST(@PublishedOn AS date), @Sha256, @ProviderUpdatedAt, @aliases, @PublicKey)
            ON CONFLICT (source, external_id, version, sha256) DO UPDATE SET sha256 = EXCLUDED.sha256
            RETURNING id
            """, new
        {
            Source = source,
            document.ExternalId,
            document.Version,
            document.Producer,
            document.Title,
            document.Url,
            document.License,
            document.PublicKey,
            CollectedAt = document.CollectedAt.ToUniversalTime(),
            aliases,
            PublishedOn = document.PublishedOn?.ToDateTime(TimeOnly.MinValue),
            document.Sha256,
            ProviderUpdatedAt = document.ProviderUpdatedAt?.ToUniversalTime()
        }, transaction, cancellationToken: token));

    internal async Task<Dictionary<string, long>> SaveProofsAsync(IReadOnlyDictionary<string, ObservationDocument> documents)
    {
        var links = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (externalId, document) in documents)
            links.Add(externalId, await SaveAsync(document, WithdrawalKeys(document)));
        return links;
    }
}
