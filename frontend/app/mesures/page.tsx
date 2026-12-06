import Link from "next/link";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { readApi, readPage, readParam, type Evidence, type Paged, type Query, withQuery } from "@/lib/api";
import { formatDate } from "@/lib/format";

type Measure = {
  id: string;
  number: string;
  title: string;
  date?: string | null;
  outcome?: string | null;
  scope?: string | null;
  transferTo?: string | null;
  effectiveAt?: string | null;
  sources: Evidence[];
};

export const metadata = { title: "Déports et avis déontologiques" };

export default async function PreventionPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const type = readParam(query, "type") === "avis" ? "avis" : "deports";
  const result = await readApi<Paged<Measure>>(withQuery("/api/prevention", { type, page: readPage(query), pageSize: 24 }));
  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <h1>Déports et avis déontologiques</h1>
        <p>Le registre gouvernemental recense les déports. Les décrets archivés au Journal officiel précisent leur périmètre et leur date d’effet quand ces éléments sont disponibles. Les avis de mobilité examinent des projets.</p>
      </header>
      <nav className="filters" aria-label="Type de mesure">
        <Link className="filter" href="/mesures" aria-current={type === "deports" ? "page" : undefined}>Déports</Link>
        <Link className="filter" href="/mesures?type=avis" aria-current={type === "avis" ? "page" : undefined}>Avis déontologiques</Link>
      </nav>
      {!result.items.length ? <Empty>Aucune référence publiée sur cette page.</Empty> : (
        <ol className="timeline">
          {result.items.map((measure) => (
            <li key={measure.id}>
              <h2>{measure.title}</h2>
              <p>{measure.number} · {formatDate(measure.date)}</p>
              {measure.scope && <p>{measure.scope}</p>}
              {measure.transferTo && <p>Autorité qui exerce les attributions · {measure.transferTo}</p>}
              {measure.effectiveAt && <p>Prise d’effet le {formatDate(measure.effectiveAt)}</p>}
              {measure.outcome && <p>Sens publié de l’avis · {measure.outcome}</p>}
              <EvidenceList sources={measure.sources} />
            </li>
          ))}
        </ol>
      )}
      <Pagination result={result} path="/mesures" query={{ type }} />
    </div>
  );
}
