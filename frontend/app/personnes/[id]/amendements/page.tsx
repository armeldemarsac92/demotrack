import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, withQuery, type Entity, type Evidence, type Query } from "@/lib/api";
import { isCanonicalEntityId } from "@/lib/canonical-graph";
import { parliamentEvidence, readCanonicalParliament } from "@/lib/canonical-parliament";
import { displayStatus, formatDate } from "@/lib/format";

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
const roles = { auteur: "Signature principale", cosignataire: "Cosignature" };

export default async function AmendmentsPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  const query = await searchParams;
  const result = await readCanonicalParliament(id, "amendments", query);
  if (!result) notFound();
  const path = `${entityPath({ id, kind: "person" })}/amendements`;
  const amendments = result.items.map((row): Amendment => ({
    id: row.observationKey,
    number: row.amendmentNumber,
    textId: row.textKey,
    date: row.filedOn,
    status: row.result,
    role: row.role ? displayStatus(row.role, roles) : "",
    sources: [parliamentEvidence(row, {
      observationKey: row.authorEvidenceKey,
      additionalLocator: row.authorLocator,
      recordUrl: row.recordUrl,
    })],
  }));
  return (
    <AmendmentsLayout person={result.person}>
      {result.restart ? <Empty>{result.restart} <Link href={path}>Revenir à la première page</Link>.</Empty> : <>
        <AmendmentRows items={amendments} />
        {(result.after || result.next) && <nav className="filters" aria-label="Pagination">
          {result.after && <Link className="filter" href={path}>Première page</Link>}
          {result.next && <Link className="filter" href={withQuery(path, result.next)}>Page suivante</Link>}
        </nav>}
      </>}
    </AmendmentsLayout>
  );
}

function AmendmentsLayout({ person, children }: { person: Entity; children: React.ReactNode }) {
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(person)}>{person.name}</Link>
      <header className="page-heading">
        <h1>Amendements signés</h1>
        <p>Les signatures nominatives proviennent des publications parlementaires comprises dans la période importée.</p>
      </header>
      {children}
    </div>
  );
}

function AmendmentRows({ items }: { items: Amendment[] }) {
  return items.length === 0 ? <Empty>Aucun amendement publié sur cette page.</Empty> : (
    <ol className="timeline">
      {items.map((amendment) => (
        <li key={amendment.id}>
          {amendment.role && <div className="position-tags"><span className="tag">{amendment.role}</span></div>}
          <h2>Amendement {amendment.number}</h2>
          <p>Texte {amendment.textId} · {formatDate(amendment.date)}</p>
          {amendment.status && <p>{amendment.status}</p>}
          <EvidenceList sources={amendment.sources} />
        </li>
      ))}
    </ol>
  );
}
