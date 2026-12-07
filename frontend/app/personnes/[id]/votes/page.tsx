import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, withQuery, type Entity, type Query, type Vote } from "@/lib/api";
import { isCanonicalEntityId } from "@/lib/canonical-graph";
import { parliamentEvidence, readCanonicalParliament } from "@/lib/canonical-parliament";
import { displayStatus, formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

const labels = { pour: "Pour", contre: "Contre", abstention: "Abstention", "non-votant": "Non-votant" };

export const metadata = { title: "Votes nominatifs" };

export default async function VotesPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  const query = await searchParams;
  const result = await readCanonicalParliament(id, "votes", query);
  if (!result) notFound();
  const path = `${entityPath({ id, kind: "person" })}/votes`;
  const votes = result.items.map((row): Vote => ({
    id: row.observationKey,
    number: row.ballotNumber,
    title: row.title,
    date: row.heldOn,
    position: row.position,
    byDelegation: row.byDelegation,
    delegatorId: row.delegatorKey?.replace(/^senat:person:/, ""),
    sourceStatus: row.sourceStatus,
    positionReasonCode: row.reasonCode,
    sources: [parliamentEvidence(row, { additionalLocator: row.ballotLocator })],
  }));
  return (
    <VotesLayout person={result.person}>
      {result.restart ? <Empty>{result.restart} <Link href={path}>Revenir à la première page</Link>.</Empty> : <>
        <VoteRows items={votes} />
        {(result.after || result.next) && <nav className="filters" aria-label="Pagination">
          {result.after && <Link className="filter" href={path}>Première page</Link>}
          {result.next && <Link className="filter" href={withQuery(path, result.next)}>Page suivante</Link>}
        </nav>}
      </>}
    </VotesLayout>
  );
}

function VotesLayout({ person, children }: { person: Entity; children: React.ReactNode }) {
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(person)}>{person.name}</Link>
      <header className="page-heading">
        <h1>Votes nominatifs</h1>
        <p>Les positions affichées sont celles publiées pour cette personne dans les scrutins disponibles.</p>
      </header>
      {children}
    </div>
  );
}

function VoteRows({ items }: { items: Vote[] }) {
  return items.length === 0 ? <Empty>Aucune position publiée sur cette page.</Empty> : (
    <ol className="timeline">
      {items.map((vote) => (
        <li key={vote.id}>
          <div className="position-tags">
            <span className="tag">{displayStatus(vote.position, labels)}</span>
            {vote.byDelegation && vote.position !== "non-votant" && <span className="tag">Par délégation</span>}
          </div>
          <h2>{vote.title}</h2>
          <p>Scrutin {vote.number} · {formatDate(vote.date)}</p>
          {vote.sourceStatus && <p>Statut publié · {vote.sourceStatus}</p>}
          {vote.delegatorId && <p>Matricule de la personne délégante · {vote.delegatorId}</p>}
          {vote.positionReasonCode && <p>Code publié pour la position · {vote.positionReasonCode}</p>}
          <EvidenceList sources={vote.sources} />
        </li>
      ))}
    </ol>
  );
}
