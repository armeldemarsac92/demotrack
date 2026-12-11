import Link from "next/link";
import { Download } from "lucide-react";
import { DeclaredCollaborationPages, DeclaredCollaborations } from "@/components/declared-collaborations";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { SearchForm } from "@/components/search-form";
import { MAX_SEARCH_LENGTH, readApi, readPage, readParam, type Evidence, type Paged, type Query, withQuery } from "@/lib/api";
import { isDeclaredCollaborationTerm, searchDeclaredCollaborations } from "@/lib/canonical-declared-collaborations";
import { canonicalCursor } from "@/lib/canonical-graph";
import { formatDate } from "@/lib/format";

type Collaboration = {
  id: string;
  givenName: string;
  familyName: string;
  deputyName: string;
  deputyId: string;
  observedAt: string | null;
  sources: Evidence[];
};

const path = "/recherche/collaborations";

export const metadata = { title: "Rechercher une collaboration parlementaire" };

export default async function CollaborationSearchPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const q = readParam(query, "q").trim();
  const mode = readParam(query, "mode") === "declared" ? "declared" : undefined;
  const valid = mode ? isDeclaredCollaborationTerm(q) : q.length >= 2 && q.length <= MAX_SEARCH_LENGTH;
  const filters = { q, mode };
  const after = mode ? canonicalCursor(readParam(query, "after")) : undefined;
  const declared = valid && mode ? await searchDeclaredCollaborations(q, after) : null;
  if (valid && mode && !declared) throw new Error("Recherche des collaborations déclarées indisponible.");
  const result = valid && !mode ? await readApi<Paged<Collaboration>>(
    withQuery("/api/canonical/collaborations", { q, page: readPage(query), pageSize: 24 }),
  ) : null;

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href="/recherche">Recherche</Link>
      <header className="page-heading">
        <h1>Rechercher une collaboration parlementaire</h1>
        <p>{mode
          ? "Chaque résultat correspond à un emploi déclaré à la HATVP. Les mandats de l’Assemblée nationale et du Sénat permettent de vérifier l’identité du parlementaire cité et la période."
          : "Chaque résultat correspond à une mention publiée par l’Assemblée nationale."}</p>
      </header>
      <nav className="filters" aria-label="Type de recherche">
        <Link className="filter" href={withQuery(path, { q })} aria-current={!mode ? "page" : undefined}>
          Mentions de l’Assemblée
        </Link>
        <Link className="filter" href={withQuery(path, { q, mode: "declared" })} aria-current={mode ? "page" : undefined}>
          Collaborations déclarées
        </Link>
      </nav>
      <SearchForm key={q} q={q} scope="collaborations" collaborationMode={mode} />
      {q && !valid && <p className="note" role="alert">Indiquez un nom de 2 à {MAX_SEARCH_LENGTH} caractères.</p>}
      {(declared || result) && (
        <section className="search-results">
          <div className="section-lead">
            <h2>Résultats pour «&nbsp;{q}&nbsp;»</h2>
            {!!(declared?.items.length ?? result?.items.length) && (
              <div className="actions">
                <a className="button button-outline" href={withQuery("/api/collaborations/export", { ...filters, after, format: "csv" })}>
                  <Download size={17} aria-hidden="true" /> Exporter en CSV
                </a>
                <a className="button button-outline" href={withQuery("/api/collaborations/export", { ...filters, after, format: "json" })}>
                  <Download size={17} aria-hidden="true" /> Exporter en JSON
                </a>
              </div>
            )}
          </div>
          {declared && <>
            <DeclaredCollaborations items={declared.items} />
            <DeclaredCollaborationPages path={path} filters={{ q, mode: "declared" }} after={after} next={declared.next} />
          </>}
          {result && (result.items.length === 0 ? <Empty>Aucune mention consultable sur cette page.</Empty> : (
            <ol className="timeline">
              {result.items.map((row) => (
                <li key={row.id}>
                  <h3>{row.givenName} {row.familyName}</h3>
                  <Link className="text-link" href={`/personnes/${encodeURIComponent(row.deputyId)}`}>{row.deputyName}</Link>
                  {row.observedAt && <p>Mention dans l’édition du {formatDate(row.observedAt)}.</p>}
                  <EvidenceList sources={row.sources} label="Voir la mention de l’Assemblée nationale" />
                </li>
              ))}
            </ol>
          ))}
          {result && <Pagination result={result} path={path} query={{ q }} />}
        </section>
      )}
    </div>
  );
}
