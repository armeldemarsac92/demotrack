import { ArrowRight, FileText } from "lucide-react";
import Link from "next/link";
import { Empty, Pagination } from "@/components/directory";
import { readApi, readPage, type Evidence, type Paged, type Query, withQuery } from "@/lib/api";
import { sourcePermalink } from "@/lib/source-evidence";

export const metadata = { title: "Catalogue des sources" };

export default async function SourcesPage({ searchParams }: { searchParams: Promise<Query> }) {
  const page = readPage(await searchParams);
  const result = await readApi<Paged<Evidence>>(withQuery("/api/sources", { page, pageSize: 24 }));

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <h1>Catalogue des sources</h1>
      </header>
      {result.items.length ? (
        <ul className="entity-list">
          {result.items.map((evidence) => {
            const href = sourcePermalink(evidence);
            const label = (
              <>
                <span className="entity-icon"><FileText size={20} aria-hidden="true" /></span>
                <span className="entity-text">
                  <strong>{evidence.title}</strong>
                  <span>{[evidence.producer, evidence.externalId].filter(Boolean).join(" · ")}</span>
                </span>
              </>
            );
            return (
              <li key={evidence.id}>
                {href ? <Link className="entity-row" href={href} prefetch={false}>{label}<ArrowRight size={18} aria-hidden="true" /></Link>
                  : <div className="entity-row">{label}</div>}
              </li>
            );
          })}
        </ul>
      ) : <Empty>Aucune référence publiée sur cette page.</Empty>}
      <Pagination result={result} path="/sources" query={{}} />
    </div>
  );
}
