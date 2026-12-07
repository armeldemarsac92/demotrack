import Link from "next/link";
import { Download } from "lucide-react";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { SearchForm } from "@/components/search-form";
import { MAX_SEARCH_LENGTH, readApi, readPage, readParam, type Evidence, type Paged, type Query, withQuery } from "@/lib/api";
import { formatDate } from "@/lib/format";

type Collaboration = {
  id: string;
  givenName: string;
  familyName: string;
  deputyName: string;
  deputyId: string;
  observedAt: string;
  sources: Evidence[];
};

const path = "/recherche/collaborations";

export const metadata = { title: "Rechercher une collaboration parlementaire" };

export default async function CollaborationSearchPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const q = readParam(query, "q").trim();
  const valid = q.length >= 2 && q.length <= MAX_SEARCH_LENGTH;
  const result = valid ? await readApi<Paged<Collaboration>>(withQuery("/api/collaborations", {
    q, page: readPage(query), pageSize: 24,
  })) : null;

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href="/recherche">Recherche</Link>
      <header className="page-heading">
        <h1>Rechercher une collaboration parlementaire</h1>
        <p>Chaque résultat correspond à une mention publiée par l’Assemblée nationale.</p>
      </header>
      <SearchForm q={q} collaborations />
      {q && !valid && <p className="note" role="alert">Indiquez un nom de 2 à {MAX_SEARCH_LENGTH} caractères.</p>}
      {result && (
        <section className="search-results">
          <div className="section-lead">
            <h2>Résultats pour «&nbsp;{q}&nbsp;»</h2>
            {result.items.length > 0 && (
              <div className="actions">
                <a className="button button-outline" href={withQuery("/api/collaborations/export", { q, format: "csv" })}>
                  <Download size={17} aria-hidden="true" /> Exporter en CSV
                </a>
                <a className="button button-outline" href={withQuery("/api/collaborations/export", { q, format: "json" })}>
                  <Download size={17} aria-hidden="true" /> Exporter en JSON
                </a>
              </div>
            )}
          </div>
          {result.items.length === 0 ? <Empty>Aucune mention consultable sur cette page.</Empty> : (
            <ol className="timeline">
              {result.items.map((row) => (
                <li key={row.id}>
                  <h3>{row.givenName} {row.familyName}</h3>
                  <Link className="text-link" href={`/personnes/${encodeURIComponent(row.deputyId)}`}>{row.deputyName}</Link>
                  <p>Mention observée le {formatDate(row.observedAt)}.</p>
                  <EvidenceList sources={row.sources} label="Voir la mention de l’Assemblée nationale" />
                </li>
              ))}
            </ol>
          )}
          <Pagination result={result} path={path} query={{ q }} />
        </section>
      )}
    </div>
  );
}
