import Link from "next/link";
import { notFound } from "next/navigation";
import { CursorPagination, Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { VotePageRestart, VotePosition } from "@/components/parliament-votes";
import { entityPath, getApi, readEntitySegment, type Query } from "@/lib/api";
import { ballotEndpoint, ballotPath, canonicalVote, isVoteSource, parliamentEvidence, readParliamentVotes, voteChambers, type ParliamentBallot } from "@/lib/canonical-parliament";
import { displayStatus, formatDate } from "@/lib/format";

type Props = { params: Promise<{ source: string; id: string }>; searchParams: Promise<Query> };

const resultBases = {
  "published-result": "Résultat publié dans le scrutin",
  "calculated-from-published-tally": "Résultat calculé à partir du décompte publié",
};

export const metadata = { title: "Scrutin public" };

export default async function BallotPage({ params, searchParams }: Props) {
  const { source, id: segment } = await params;
  const id = readEntitySegment(segment);
  if (!isVoteSource(source) || !id) notFound();
  const path = ballotPath(source, id);
  const endpoint = ballotEndpoint(source, id);
  const query = await searchParams;
  const [ballot, votes] = await Promise.all([
    getApi<ParliamentBallot & { edition: string }>(endpoint),
    readParliamentVotes(`${endpoint}/votes`, query),
  ]);
  if (!ballot || !votes) notFound();
  if (votes.restart || votes.edition !== ballot.edition) return (
    <div className="frame standard-page narrow">
      <h1>Scrutin public</h1>
      <VotePageRestart message={votes.restart ?? "La publication a changé depuis l’ouverture de cette page."} path={path} />
    </div>
  );

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline">{voteChambers[source]} · Scrutin {ballot.ballotNumber}</div>
        <h1>{ballot.title}</h1>
        <p>Date de séance · {formatDate(ballot.heldOn)}</p>
      </header>
      <section className="reference-card" aria-label="Résultat du scrutin">
        <dl className="metadata">
          <div><dt>Résultat</dt><dd>{ballot.result}</dd></div>
          <div><dt>Fondement du résultat</dt><dd>{displayStatus(ballot.resultBasis, resultBases)}</dd></div>
        </dl>
        <EvidenceList sources={[parliamentEvidence(ballot)]} label="Voir la preuve du résultat" />
      </section>
      <section className="profile-section">
        <h2>Positions nominatives</h2>
        {votes.items.length === 0 ? <Empty>Aucune position publiée sur cette page.</Empty> : (
          <ol className="timeline">
            {votes.items.map((row) => (
              <li key={row.observationKey}>
                <VotePosition vote={canonicalVote(row)}>
                  <h3>{row.personId ? (
                    <Link className="text-link" href={entityPath({ id: row.personId, kind: "person" })} prefetch={false}>{row.personName ? `${row.personName} · ${row.actorKey}` : row.actorKey}</Link>
                  ) : <>Acteur non rapproché · {row.actorKey}</>}</h3>
                </VotePosition>
              </li>
            ))}
          </ol>
        )}
        <CursorPagination path={path} after={votes.after} next={votes.next} edition={votes.edition} />
      </section>
    </div>
  );
}
