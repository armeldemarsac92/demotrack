namespace Demotrack.Ingestion;

internal sealed record ParliamentaryBallot(
    SourceDocument Document, string ExternalId, string Number, string Title, DateOnly? Date,
    string Result, string Locator, IReadOnlyList<RecordedVote> Votes, string? VersionUpdatedAt, int PositionsWithoutBallot = 0);

internal sealed record RecordedVote(
    string ActorId, string Position, string? MandateId, bool? ByDelegation, string? DelegatorId,
    string? SourceStatus, string? PositionReasonCode, string Locator);

internal sealed class AssembleeVotes(AssembleeConnector connector)
{
    public const string Source = "assemblee-votes";

    public async IAsyncEnumerable<ParliamentaryBallot> ReadAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var ballot in connector.ReadVotesAsync(token))
        {
            yield return new ParliamentaryBallot(ballot.Document, ballot.ExternalId, ballot.Number, ballot.Title, ballot.Date,
                ballot.Result, ballot.Locator, ballot.Votes.Select(vote =>
                    new RecordedVote(vote.ActorId, vote.Position, vote.MandateId, vote.ByDelegation, null, null,
                        vote.PositionReasonCode, vote.Locator)).ToArray(), ballot.VersionUpdatedAt);
        }
    }
}

internal sealed class SenatVotes(SenatConnector connector)
{
    public const string Source = "senat-votes";

    public async IAsyncEnumerable<ParliamentaryBallot> ReadAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var ballot in connector.ReadVotesAsync(token))
        {
            yield return new ParliamentaryBallot(ballot.Document, ballot.ExternalId, ballot.Number, ballot.Title, ballot.Date,
                ballot.Result, ballot.Locator, ballot.Votes.Select(vote =>
                    new RecordedVote(vote.ActorId, vote.Position, null, null, vote.DelegatorId,
                        vote.Status, null, vote.Locator)).ToArray(), ballot.Document.PublishedAt, ballot.PositionsWithoutBallot);
        }
    }
}
