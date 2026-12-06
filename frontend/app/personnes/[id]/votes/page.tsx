import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, getApi, readEntitySegment, readPage, type Paged, type Person, type Query, type Vote, withQuery } from "@/lib/api";
import { displayStatus, formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

const labels = { pour: "Pour", contre: "Contre", abstention: "Abstention", "non-votant": "Non-votant" };

export const metadata = { title: "Votes nominatifs" };

export default async function VotesPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const page = readPage(await searchParams);
  const endpoint = `/api/persons/${encodeURIComponent(id)}`;
  const [person, votes] = await Promise.all([
    getApi<Person>(endpoint),
    getApi<Paged<Vote>>(withQuery(`${endpoint}/votes`, { page, pageSize: 24 })),
  ]);
  if (!person || !votes) notFound();
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(person)}>{person.name}</Link>
      <header className="page-heading">
        <h1>Votes nominatifs</h1>
        <p>Les positions affichées sont celles publiées pour cette personne dans les scrutins disponibles.</p>
      </header>
      {votes.items.length === 0 ? <Empty>Aucune position publiée sur cette page.</Empty> : (
        <ol className="timeline">
          {votes.items.map((vote) => (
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
      )}
      <Pagination result={votes} path={`${entityPath(person)}/votes`} query={{}} />
    </div>
  );
}
