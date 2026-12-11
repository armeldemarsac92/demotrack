using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalIdentityExclusions(NpgsqlDataSource dataSource)
{
    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public async Task<int> ApplyAsync(bool restore, TextReader input, CancellationToken token)
    {
        IdentityPair?[]? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<IdentityPair?[]>(await input.ReadToEndAsync(token), ManifestOptions);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Le manifeste doit être un tableau JSON de paires left/right avec source et sourceEntityId.");
        }

        if (manifest is not { Length: > 0 })
            throw new InvalidDataException("Le manifeste doit contenir au moins une paire d’identités sources.");

        var pairs = new List<IdentityPair>(manifest.Length);
        foreach (var pair in manifest)
        {
            if (pair is null || !Valid(pair.Left) || !Valid(pair.Right) || pair.Left == pair.Right)
                throw new InvalidDataException("Chaque paire doit contenir deux identités sources distinctes et leurs clés exactes.");
            pairs.Add(pair);
        }

        var parameters = new
        {
            LeftSources = pairs.Select(pair => pair.Left!.Source).ToArray(),
            LeftIds = pairs.Select(pair => pair.Left!.SourceEntityId).ToArray(),
            RightSources = pairs.Select(pair => pair.Right!.Source).ToArray(),
            RightIds = pairs.Select(pair => pair.Right!.SourceEntityId).ToArray()
        };
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_exclusion', 0))",
            transaction: transaction, cancellationToken: token));
        var changed = await connection.ExecuteAsync(new CommandDefinition(InputPairs + (restore ? Restore : Revoke),
            parameters, transaction, cancellationToken: token));
        if (changed > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT set_config('demotrack.fact_origin', 'identity_exclusion', true)",
                transaction: transaction, cancellationToken: token));
            var sources = parameters.LeftSources.Concat(parameters.RightSources).OfType<string>()
                .Distinct(StringComparer.Ordinal).ToArray();
            if (sources.Any(source => source is DilaConnector.Source or HatvpConnector.Source or JorfConnector.Source))
                await GovernmentIdentityProjection.ResolveAsync(connection, transaction, token);
            await LobbyingDocumentaryIdentityProjection.RefreshSourceChangesAsync(connection, transaction,
                sources, upstreamChanged: false, token);
            await OfficialPositionAffiliationRule.RefreshPendingAsync(connection, transaction, token);
            await DatedPositionFacts.RefreshPendingAsync(connection, transaction, token);
            if (sources.Any(CabinetPositionCorroboration.HandlesSource))
                await CabinetPositionCorroboration.RefreshAsync(connection, transaction, null, token);
            else
                await CabinetPositionCorroboration.RefreshPendingAsync(connection, transaction, token);
        }
        await transaction.CommitAsync(token);
        return changed;
    }

    private static bool Valid(SourceIdentity? identity) =>
        identity?.Source is { Length: > 0 and <= 80 } source
        && source[0] is >= 'a' and <= 'z'
        && source.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
        && identity.SourceEntityId is { Length: > 0 and <= 256 } key
        && !key.Any(character => char.IsControl(character) || char.IsWhiteSpace(character))
        && (source == LobbyingConnector.Source && LobbyingPeopleObservations.IsNamedPersonKey(key)
            || source == HatvpMobilityOpinionObservations.Source
                && key.StartsWith(HatvpMobilityOpinionObservations.Source + ":ethics:", StringComparison.Ordinal)
                && key.EndsWith(":subject", StringComparison.Ordinal)
            || key.Contains(":person:", StringComparison.Ordinal) && !key.EndsWith(":person:", StringComparison.Ordinal));

    private const string InputPairs = """
        WITH supplied AS (
            SELECT *, (left_source COLLATE "C", left_id COLLATE "C")
                    < (right_source COLLATE "C", right_id COLLATE "C") AS ordered
            FROM unnest(@LeftSources, @LeftIds, @RightSources, @RightIds)
                AS pair(left_source, left_id, right_source, right_id)
        ), pairs AS (
            SELECT DISTINCT CASE WHEN ordered THEN left_source ELSE right_source END AS left_source,
                   CASE WHEN ordered THEN left_id ELSE right_id END AS left_id,
                   CASE WHEN ordered THEN right_source ELSE left_source END AS right_source,
                   CASE WHEN ordered THEN right_id ELSE left_id END AS right_id
            FROM supplied
        )
        """;

    private const string Revoke = """

        INSERT INTO knowledge.identity_exclusion (left_source, left_id, right_source, right_id)
        SELECT left_source, left_id, right_source, right_id FROM pairs
        ON CONFLICT (left_source, left_id, right_source, right_id) WHERE restored_at IS NULL DO NOTHING
        """;

    private const string Restore = """

        UPDATE knowledge.identity_exclusion AS exclusion SET restored_at = clock_timestamp()
        FROM pairs
        WHERE (exclusion.left_source, exclusion.left_id, exclusion.right_source, exclusion.right_id) =
              (pairs.left_source, pairs.left_id, pairs.right_source, pairs.right_id) AND exclusion.restored_at IS NULL
        """;

    private sealed record SourceIdentity(string? Source, string? SourceEntityId);
    private sealed record IdentityPair(SourceIdentity? Left, SourceIdentity? Right);
}
