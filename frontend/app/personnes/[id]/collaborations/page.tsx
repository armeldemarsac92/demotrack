import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, withQuery, type Entity, type Evidence, type Query } from "@/lib/api";
import { isCanonicalEntityId } from "@/lib/canonical-graph";
import { parliamentEvidence, readCanonicalParliament } from "@/lib/canonical-parliament";
import { formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };
type CollaborationEntry = {
  id: string;
  startDate: string | null;
  endDate: string | null;
  observedAt: string | null;
  sources: Evidence[];
};

export const metadata = { title: "Collaborations parlementaires" };

export default async function CollaborationsPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  const query = await searchParams;
  const result = await readCanonicalParliament(id, "collaborations", query);
  if (!result) notFound();
  const path = `${entityPath({ id, kind: "person" })}/collaborations`;
  const observations = result.items.map((row) => ({
    id: row.observationKey,
    name: row.personName,
    startDate: row.effectiveFrom,
    endDate: row.effectiveTo,
    observedAt: row.observedOn,
    sources: [parliamentEvidence(row)],
  }));
  return (
    <CollaborationsLayout person={result.person}>
      {result.restart ? <Empty>{result.restart} <Link href={path}>Revenir à la première page</Link>.</Empty> : <>
        <CollaborationRows observations={observations} />
        {(result.after || result.next) && <nav className="filters" aria-label="Pagination">
          {result.after && <Link className="filter" href={path}>Première page</Link>}
          {result.next && <Link className="filter" href={withQuery(path, result.next)}>Page suivante</Link>}
        </nav>}
      </>}
    </CollaborationsLayout>
  );
}

function CollaborationsLayout({ person, children }: {
  person: Entity;
  children: React.ReactNode;
}) {
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(person)}>{person.name}</Link>
      <header className="page-heading">
        <h1>Collaborations parlementaires</h1>
        <p>Personnes mentionnées par l’Assemblée nationale dans les mandats de {person.name}.</p>
      </header>
      {children}
    </div>
  );
}

function CollaborationRows({ observations }: {
  observations: (CollaborationEntry & { name: string })[];
}) {
  return observations.length === 0 ? <Empty>Aucune collaboration consultable sur cette page.</Empty> : (
    <ol className="timeline">
      {observations.map((observation) => (
        <li key={observation.id}>
          <h2>{observation.name}</h2>
          {observation.observedAt && <p>Mention dans l’édition du {formatDate(observation.observedAt)}.</p>}
          {(observation.startDate || observation.endDate) && (
            <dl className="position-dates">
              {observation.startDate && <div><dt>Début indiqué</dt><dd>{formatDate(observation.startDate)}</dd></div>}
              {observation.endDate && <div><dt>Fin indiquée</dt><dd>{formatDate(observation.endDate)}</dd></div>}
            </dl>
          )}
          <EvidenceList sources={observation.sources} label="Voir la mention de l’Assemblée nationale" />
        </li>
      ))}
    </ol>
  );
}
