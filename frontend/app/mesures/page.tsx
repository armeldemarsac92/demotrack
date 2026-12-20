import Link from "next/link";
import { redirect } from "next/navigation";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { externalLink, fetchApi, readApi, readPage, readParam, type Evidence, type Paged, type Query, withQuery } from "@/lib/api";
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
  excerpt?: string | null;
  referenceUrl: string;
  sources: Evidence[];
};

type MeasurePage = { items: Measure[]; next: string | null };

async function measures(query: Query, type: string): Promise<MeasurePage | Paged<Measure>> {
  const after = readParam(query, "after");
  if (!after && query.page !== undefined) {
    return readApi(withQuery("/api/prevention", { type, page: readPage(query), pageSize: 24 }));
  }
  const first = withQuery("/mesures", { type });
  if (after && !/^[\w-]{1,512}$/.test(after)) redirect(first);
  const response = await fetchApi(withQuery("/api/canonical/prevention", { type, after, limit: 24 }));
  if (response.status === 404) {
    if (after) redirect(first);
    return readApi(withQuery("/api/prevention", { type, page: 1, pageSize: 24 }));
  }
  if (after && response.status === 400) redirect(first);
  if (!response.ok) throw new Error(`Réponse API ${response.status}`);
  return response.json();
}

export const metadata = { title: "Déports et avis déontologiques" };

export default async function PreventionPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const type = readParam(query, "type") === "avis" ? "avis" : "deports";
  const result = await measures(query, type);
  const after = readParam(query, "after");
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
          {result.items.map((measure) => {
            const reference = externalLink(measure.referenceUrl);
            return (
              <li key={measure.id}>
                <h2>{measure.title}</h2>
                <p>{measure.number} · {formatDate(measure.date)}</p>
                {measure.scope && <p>{measure.scope}</p>}
                {!measure.scope && measure.excerpt && <blockquote>{measure.excerpt}</blockquote>}
                {measure.transferTo && <p>Autorité qui exerce les attributions · {measure.transferTo}</p>}
                {measure.effectiveAt && <p>Prise d’effet le {formatDate(measure.effectiveAt)}</p>}
                {measure.outcome && <p>Sens publié de l’avis · {measure.outcome}</p>}
                {reference && <p><a className="text-link" href={reference}>
                  {type === "avis" ? "Consulter l’avis de la HATVP" : "Consulter la référence officielle"}
                </a></p>}
                <EvidenceList sources={measure.sources} />
              </li>
            );
          })}
        </ol>
      )}
      {"page" in result ? <Pagination result={result} path="/mesures" query={{ type }} /> :
        (after || result.next) && <nav className="filters" aria-label="Pages des mesures">
          {after && <Link className="filter" href={withQuery("/mesures", { type })}>Premières références</Link>}
          {result.next && <Link className="filter" href={withQuery("/mesures", { type, after: result.next })}>
            Références suivantes
          </Link>}
        </nav>}
    </div>
  );
}
