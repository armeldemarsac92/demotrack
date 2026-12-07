import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, getApi, readEntitySegment, readPage, type Paged, type Person, type Position, type Query, withQuery } from "@/lib/api";
import { formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: "Collaborations déclarées" };

export default async function DeclaredCollaborationsPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id || !/^assemblee:person:PA[0-9]+$/.test(id)) notFound();
  const page = readPage(await searchParams);
  const endpoint = `/api/persons/${encodeURIComponent(id)}`;
  const [person, collaborations] = await Promise.all([
    getApi<Person>(endpoint),
    getApi<Paged<Position>>(withQuery(`${endpoint}/declared-collaborations`, { page, pageSize: 24 }), 30_000),
  ]);
  if (!person || !collaborations) notFound();

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(person)}>{person.name}</Link>
      <header className="page-heading">
        <h1>Collaborations déclarées</h1>
        <p>Ces collaborations figurent dans les déclarations d’intérêts publiées par la HATVP. Les données de l’Assemblée nationale permettent d’identifier le parlementaire cité comme employeur.</p>
      </header>
      {collaborations.items.length === 0 ? <Empty>Aucune collaboration déclarée retrouvée sur cette page.</Empty> : (
        <ol className="timeline">
          {collaborations.items.map((position) => (
            <li key={position.id}>
              {position.person && (
                <h2><Link className="text-link" href={entityPath(position.person)}>{position.person.name}</Link></h2>
              )}
              <p>{position.title}</p>
              <dl className="position-dates">
                <div><dt>Début déclaré</dt><dd>{formatDate(position.startDate)}</dd></div>
                <div><dt>Fin déclarée</dt><dd>{formatDate(position.endDate)}</dd></div>
              </dl>
              <EvidenceList sources={position.sources} />
            </li>
          ))}
        </ol>
      )}
      <Pagination result={collaborations} path={`/personnes/${encodeURIComponent(id)}/collaborations-declarees`} query={{}} />
    </div>
  );
}
