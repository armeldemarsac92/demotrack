using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityExclusions(NpgsqlDataSource dataSource)
{
    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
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
            throw new InvalidDataException("Le manifeste doit contenir un tableau de paires left/right avec source et sourceEntityId.");
        }
        if (manifest is not { Length: > 0 } || manifest.Any(pair => pair is null || pair.Kind is not ("person" or "organization") ||
                !Valid(pair.Left) || !Valid(pair.Right) || pair.Left == pair.Right || !ValidReason(pair.Reason)))
            throw new InvalidDataException("Chaque paire doit contenir deux références sources distinctes et un motif valide s’il est renseigné.");

        var pairs = manifest.OfType<IdentityPair>().ToArray();
        var defaultReason = restore ? "Levée explicite par l’opérateur" : "Exclusion explicite par l’opérateur";
        return await ApplyAsync(repository => repository.ApplyPairsAsync(restore, pairs, defaultReason), token);
    }

    public Task<int> ApplyAsync(bool restore, string identifier, CancellationToken token)
    {
        const string person = "canonical:person:", organization = "canonical:organization:";
        (string? kind, string key) = identifier.StartsWith(organization, StringComparison.Ordinal)
            ? ("organization", identifier[organization.Length..])
            : identifier.StartsWith(person, StringComparison.Ordinal) ? ("person", identifier[person.Length..]) : (null, identifier);
        if (string.IsNullOrWhiteSpace(key) || key.Length > 2048 || key.Any(char.IsControl))
            throw new InvalidDataException("Identifiant de rapprochement invalide.");
        var id = Guid.TryParse(key, out var guid) ? (Guid?)guid : null;
        var reviewId = Guid.NewGuid();
        return ApplyAsync(repository => repository.ApplyGroupAsync(restore, id, key, kind, reviewId), token);
    }

    private async Task<int> ApplyAsync(Func<IdentityExclusionRepository, Task<(int Changed, bool Conflict)>> apply, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var repository = new IdentityExclusionRepository(connection, transaction, token);
        await repository.LockAsync();
        var (changed, conflict) = await apply(repository);
        if (conflict)
            throw new InvalidDataException("Une paire appartient déjà à une exclusion d’une autre portée. Aucune exclusion n’a été modifiée.");
        if (changed > 0)
            await IdentityOperations.RecheckExclusionsAsync(connection, transaction, token);
        await transaction.CommitAsync(token);
        return changed;
    }

    private static bool Valid(SourceIdentity? identity) => identity is not null &&
        identity.Source is { Length: > 0 and <= 80 } && identity.SourceEntityId is { Length: > 0 and <= 2048 } &&
        !identity.Source.Any(char.IsControl) && !identity.SourceEntityId.Any(char.IsControl) &&
        !string.IsNullOrWhiteSpace(identity.Source) && !string.IsNullOrWhiteSpace(identity.SourceEntityId);

    private static bool ValidReason(string? reason) => reason is null ||
        (reason.Length is > 0 and <= 2048 && !string.IsNullOrWhiteSpace(reason) && !reason.Any(char.IsControl));

    internal sealed record SourceIdentity(string? Source, string? SourceEntityId);
    internal sealed record IdentityPair(SourceIdentity? Left, SourceIdentity? Right, string? Reason, string Kind = "person");
}
