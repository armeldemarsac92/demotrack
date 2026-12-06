import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, getApi, readEntitySegment, readPage, type Evidence, type Paged, type Person, type Query, withQuery } from "@/lib/api";
import { formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };
type Amendment = {
  id: string;
  number: string;
  textId: string;
  date?: string | null;
  status?: string | null;
  role: string;
  sources: Evidence[];
};

export const metadata = { title: "Amendements signés" };

export default async function AmendmentsPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const page = readPage(await searchParams);
  const endpoint = `/api/persons/${encodeURIComponent(id)}`;
  const [person, amendments] = await Promise.all([
    getApi<Person>(endpoint),
    getApi<Paged<Amendment>>(withQuery(`${endpoint}/amendments`, { page, pageSize: 24 })),
  ]);
  if (!person || !amendments) notFound();
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(person)}>{person.name}</Link>
      <header className="page-heading">
        <h1>Amendements signés</h1>
        <p>Les signatures nominatives proviennent des publications parlementaires comprises dans la période importée.</p>
      </header>
      {!amendments.items.length ? <Empty>Aucun amendement publié sur cette page.</Empty> : (
        <ol className="timeline">
          {amendments.items.map((amendment) => (
            <li key={amendment.id}>
              <div className="position-tags"><span className="tag">{amendment.role === "auteur" ? "Signature principale" : "Cosignature"}</span></div>
              <h2>Amendement {amendment.number}</h2>
              <p>Texte {amendment.textId} · {formatDate(amendment.date)}</p>
              {amendment.status && <p>{amendment.status}</p>}
              <EvidenceList sources={amendment.sources} />
            </li>
          ))}
        </ol>
      )}
      <Pagination result={amendments} path={`${entityPath(person)}/amendements`} query={{}} />
    </div>
  );
}
