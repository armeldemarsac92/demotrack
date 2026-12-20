using System.Data;
using System.Text.Json.Serialization;
using Npgsql;

namespace Demotrack.Canonical;

internal static class DecisionReads
{
    internal static async Task<object?> PageAsync(NpgsqlDataSource dataSource, Guid id, long after, int size,
        CancellationToken token)
    {
        var rows = await DecisionRepository.PageAsync(dataSource, id, after, size + 1, token);
        if (rows.Count == 0)
            return null;

        var items = MergeDecisions(rows).ToList();
        return new
        {
            items = items.Take(size),
            next = items.Count > size ? items[size - 1].EvidenceId : null
        };
    }

    internal static async Task<IEnumerable<object>?> PersonAsync(NpgsqlDataSource dataSource, string id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var members = await CanonicalReads.PersonMembersAsync(connection, transaction, id, token);
        if (members is null)
            return null;

        var decisions = await ProfileAsync(connection, transaction, members, token);
        await transaction.CommitAsync(token);
        return decisions;
    }

    internal static async Task<IEnumerable<object>> ProfileAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] members, CancellationToken token) =>
        MergeDecisions(await DecisionRepository.ProfileAsync(connection, transaction, members, token)).Select(ProfileDecision);

    // Each cursor denotes a fact. Keep its newest public proof and cite any
    // earlier proof that still supplies a field omitted from the latest reading.
    private static IEnumerable<DecisionItem> MergeDecisions(IEnumerable<DecisionItem> rows)
    {
        foreach (var group in rows.Where(row => row.EvidenceId.HasValue).GroupBy(row => row.ObservationKey))
        {
            var head = group.First();
            List<DecisionItem>? supplements = null;
            foreach (var proof in group.Skip(1))
            {
                var combined = head with
                {
                    Nor = head.Nor ?? proof.Nor,
                    SignedOn = head.SignedOn ?? proof.SignedOn,
                    EffectiveOn = head.EffectiveOn ?? proof.EffectiveOn,
                    // An earlier receipt cannot attest to the register of the current edition.
                    TimingEvidence = proof.EffectiveOn is null ? head.TimingEvidence : null,
                    ExtractedRoleTitle = head.ExtractedRoleTitle ?? proof.ExtractedRoleTitle,
                    GovernmentRole = head.GovernmentRole ?? proof.GovernmentRole
                };
                if (combined == head)
                    continue;
                (supplements ??= []).Add(proof);
                head = combined;
            }
            yield return head with { Supplements = supplements };
        }
    }

    private static object ProfileDecision(DecisionItem row) => new
    {
        id = row.ObservationKey,
        kind = row.DecisionKind,
        row.Title,
        row.Nor,
        row.GovernmentRole,
        row.ExtractedRoleTitle,
        row.Excerpt,
        row.ContextExcerpt,
        row.TextId,
        row.ArticleId,
        publishedAt = row.PublishedOn,
        signedAt = row.SignedOn,
        effectiveAt = row.EffectiveOn,
        row.SilentActArticles,
        row.TimingEvidence,
        sources = new[] { row }.Concat(row.Supplements ?? []).Select(DecisionSource)
    };

    private static object DecisionSource(DecisionItem row) => new
    {
        id = row.SourceReference,
        row.SourceReference,
        publicReference = true,
        row.Producer,
        dataset = row.Source,
        externalId = row.DocumentKey,
        row.ObservationKey,
        title = row.Document,
        url = row.DocumentUrl,
        version = row.DocumentVersion,
        row.License,
        row.CollectedAt,
        publishedAt = row.PublishedOn,
        row.RecordUrl,
        row.Locator,
        row.ContextLocator,
        row.ContextExcerpt,
        row.Excerpt,
        locators = row.ContextLocator is { } context && context != row.Locator ? [context, row.Locator] : (string[]?)null,
        references = row.OtherReferences,
        nature = CanonicalReads.EvidenceNature(row.AssertionKind)
    };
}

// The canonical API contract also serves as the Dapper projection. Extra SQL
// columns used only for ordering (Head and ProofOrder) are never materialized.
internal sealed record DecisionItem
{
    public long? EvidenceId { get; init; }
    public Guid SubjectId { get; init; }
    public required string SubjectName { get; init; }
    public required string DecisionKind { get; init; }
    public required string TextId { get; init; }
    public string? ArticleId { get; init; }
    public required string Title { get; init; }
    public string? Excerpt { get; init; }
    public string? PublishedOn { get; init; }
    public string? SignedOn { get; init; }
    public string? EffectiveOn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? SilentActArticles => TimingEvidence?.Sections.Select(part => part.Id).ToArray();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TimingEvidence? TimingEvidence { get; init; }
    public string? ContextLocator { get; init; }
    public string? ContextExcerpt { get; init; }
    public required string Source { get; init; }
    public long Revision { get; init; }
    public required string DocumentKey { get; init; }
    public required string ObservationKey { get; init; }
    public required string Locator { get; init; }
    public required string Producer { get; init; }
    public required string Document { get; init; }
    public required string DocumentUrl { get; init; }
    public required string DocumentVersion { get; init; }
    public required string License { get; init; }
    public required string AssertionKind { get; init; }
    public required Array OtherReferences { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExtractedRoleTitle { get; init; }
    public string? Nor { get; init; }
    public string? GovernmentRole { get; init; }
    public string? RecordUrl { get; init; }
    public DateTime CollectedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DecisionItem>? Supplements { get; init; }
    public string SourceReference => CanonicalReads.Reference("decision", Source, Revision, ObservationKey)!;
}
