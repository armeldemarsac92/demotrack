using System.Globalization;
using System.Runtime.CompilerServices;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed record CollectedBallot(
    ObservationDocument Document, ParliamentBallotObservation Ballot, int PositionsWithoutBallot);

internal sealed record ParliamentBallotObservation(
    ObservationEvidence Evidence, string Number, string Title, DateOnly? HeldOn, string Result,
    IReadOnlyList<ParliamentVoteObservation> Votes) : Observation(Evidence);

internal sealed record ParliamentVoteObservation(
    ObservationEvidence Evidence, string ActorKey, string Position, string? MandateId, bool? ByDelegation,
    string? DelegatorKey, string? SourceStatus, string? ReasonCode) : Observation(Evidence);

internal sealed class ParliamentVoteObservations(AssembleeVotes assemblee, SenatVotes senat)
{
    public async IAsyncEnumerable<CollectedBallot> ReadAsync(string source,
        [EnumeratorCancellation] CancellationToken token)
    {
        var (stream, chamber, url) = source switch
        {
            AssembleeVotes.Source => (assemblee.ReadAsync(token), AssembleeConnector.Source, AssembleeConnector.VotesUrl),
            SenatVotes.Source => (senat.ReadAsync(token), SenatConnector.Source, SenatConnector.VotesUrl),
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Source de scrutins inconnue.")
        };

        SourceDocument? rawDocument = null;
        ObservationDocument? document = null;
        string? versionUpdatedAt = null;
        var positionsWithoutBallot = 0;
        await foreach (var ballot in stream.WithCancellation(token))
        {
            token.ThrowIfCancellationRequested();
            if (document is null)
            {
                rawDocument = ballot.Document;
                versionUpdatedAt = ballot.VersionUpdatedAt;
                positionsWithoutBallot = ballot.PositionsWithoutBallot;
                if (rawDocument.Id != $"{chamber}:{rawDocument.Sha256}" || rawDocument.Url != url || positionsWithoutBallot < 0)
                {
                    throw new InvalidDataException("L’archive de scrutins ne correspond pas à la source attendue.");
                }

                var collectedAt = DateTimeOffset.Parse(rawDocument.CollectedAt, CultureInfo.InvariantCulture);
                if (!DateTimeOffset.TryParse(versionUpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.None,
                        out var updatedAt))
                    throw new InvalidDataException("La date de dernière modification de l’archive de scrutins est absente ou invalide.");

                updatedAt = updatedAt.ToUniversalTime();
                var edition = updatedAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                document = new ObservationDocument($"archive:{source}", $"{rawDocument.Filename}:{edition}", rawDocument.Producer,
                    rawDocument.Title, rawDocument.Url, rawDocument.License, collectedAt, PublishedOn: null,
                    rawDocument.Sha256, updatedAt);
            }
            else if (ballot.Document != rawDocument || ballot.VersionUpdatedAt != versionUpdatedAt ||
                ballot.PositionsWithoutBallot != positionsWithoutBallot)
            {
                throw new InvalidDataException("Le flux de scrutins mélange plusieurs archives.");
            }

            var votes = new ParliamentVoteObservation[ballot.Votes.Count];
            for (var index = 0; index < votes.Length; index++)
            {
                var vote = ballot.Votes[index];
                votes[index] = new ParliamentVoteObservation(
                    Evidence($"vote:{ballot.ExternalId}:{vote.ActorId}", vote.Locator, ballot.ExternalId),
                    $"{chamber}:person:{vote.ActorId}", vote.Position, vote.MandateId, vote.ByDelegation,
                    vote.DelegatorId is { } delegator ? $"{chamber}:person:{delegator}" : null,
                    vote.SourceStatus, vote.PositionReasonCode);
            }

            yield return new CollectedBallot(document, new ParliamentBallotObservation(
                Evidence(ballot.ExternalId, ballot.Locator, ballot.ExternalId), ballot.Number, ballot.Title,
                ballot.Date, ballot.Result, votes), positionsWithoutBallot);
        }
    }

    private static ObservationEvidence Evidence(string id, string locator, string ballotId) =>
        new(id, locator, "official_record", ObservedOn: null, [], SourceRecordId: ballotId);
}
