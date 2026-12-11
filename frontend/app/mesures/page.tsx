import Link from "next/link";
import { redirect } from "next/navigation";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { externalLink, fetchApi, readParam, type Query, withQuery } from "@/lib/api";
import { canonicalEvidence, type CanonicalSource } from "@/lib/canonical-graph";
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
  sources: (CanonicalSource & { collectedAt: string; publishedOn: string | null; providerUpdatedAt: string | null })[];
};

export const metadata = { title: "Déports et avis déontologiques" };

export default async function PreventionPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const type = readParam(query, "type") === "avis" ? "avis" : "deports";
  const cursor = readParam(query, "after");
  const after = /^[\w-]{1,512}$/.test(cursor) ? cursor : undefined;
  const response = await fetchApi(withQuery("/api/canonical/prevention", { type, after, limit: 24 }));
  if (after && response.status === 400) redirect(withQuery("/mesures", { type }));
  if (!response.ok) throw new Error(`Réponse API ${response.status}`);
  const result = await response.json() as { items: Measure[]; next: string | null };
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
            const referenceUrl = externalLink(measure.referenceUrl);
            return (
              <li key={measure.id}>
                <h2>{measure.title}</h2>
                <p>{measure.number} · {formatDate(measure.date)}</p>
                {measure.scope && <p>{measure.scope}</p>}
                {measure.transferTo && <p>Autorité qui exerce les attributions · {measure.transferTo}</p>}
                {measure.effectiveAt && <p>Prise d’effet le {formatDate(measure.effectiveAt)}</p>}
                {measure.outcome && <p>Sens publié de l’avis · {measure.outcome}</p>}
                {referenceUrl && <p><a className="text-link" href={referenceUrl}>
                  {type === "avis" ? "Consulter l’avis de la HATVP" : "Consulter la référence officielle"}
                </a></p>}
                <EvidenceList sources={measure.sources.map((source) => ({
                  ...canonicalEvidence(source),
                  collectedAt: source.collectedAt,
                  publishedAt: source.publishedOn,
                  updatedAt: source.providerUpdatedAt,
                  nature: type === "avis" ? "ethics-opinion" : "recusal",
                  excerpt: source.source === "recusals-stock" ? measure.excerpt : undefined,
                }))} />
              </li>
            );
          })}
        </ol>
      )}
      {(after || result.next) && <nav className="filters" aria-label="Pages des mesures">
        {after && <Link className="filter" href={withQuery("/mesures", { type })}>Premières références</Link>}
        {result.next && <Link className="filter" href={withQuery("/mesures", { type, after: result.next })}>
          Références suivantes
        </Link>}
      </nav>}
    </div>
  );
}
