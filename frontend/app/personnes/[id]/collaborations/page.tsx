import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, getApi, readEntitySegment, readPage, type Evidence, type Paged, type Person, type Query, withQuery } from "@/lib/api";
import { formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };
type Collaboration = {
  id: string;
  givenName: string;
  familyName: string;
  startDate: string | null;
  endDate: string | null;
  observedAt: string;
  sources: Evidence[];
};

export const metadata = { title: "Collaborations parlementaires" };

export default async function CollaborationsPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id?.startsWith("assemblee:person:")) notFound();

  const page = readPage(await searchParams);
  const endpoint = `/api/persons/${encodeURIComponent(id)}`;
  const [person, collaborations] = await Promise.all([
    getApi<Person>(endpoint),
    getApi<Paged<Collaboration>>(withQuery(`${endpoint}/collaborations`, { page, pageSize: 24 })),
  ]);
  if (!person || !collaborations) notFound();

  const observations = collaborations.items;
  const path = entityPath(person);
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={path}>{person.name}</Link>
      <header className="page-heading">
        <h1>Collaborations parlementaires</h1>
        <p>Personnes mentionnées par l’Assemblée nationale dans les mandats de {person.name}.</p>
        {observations.length > 0 && <p>Publication consultée le {formatDate(observations[0].observedAt)}.</p>}
      </header>
      {observations.length === 0 ? <Empty>Aucune collaboration consultable sur cette page.</Empty> : (
        <ol className="timeline">
          {observations.map((observation) => (
            <li key={observation.id}>
              <h2>{observation.givenName} {observation.familyName}</h2>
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
      )}
      <Pagination result={collaborations} path={`${path}/collaborations`} query={{}} />
    </div>
  );
}
