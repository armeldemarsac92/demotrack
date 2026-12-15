import Link from "next/link";
import { Download } from "lucide-react";
import { DeclaredCollaborations, declaredCollaborationsDescription, declaredCollaborationsTitle } from "@/components/declared-collaborations";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { SearchForm } from "@/components/search-form";
import { MAX_SEARCH_LENGTH, entityPath, getApi, readApi, readPage, readParam, type Evidence, type Paged, type Query, withQuery } from "@/lib/api";
import { declaredCollaborationCursor, isDeclaredCollaborationTerm, readNumberedDeclaredCollaborations, searchDeclaredCollaborations } from "@/lib/canonical-declared-collaborations";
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
  const valid = mode ? isDeclaredCollaborationTerm(q) : q.length >= 2 && q.length <= MAX_SEARCH_LENGTH && !q.includes("\0");
  const filters = { q, mode } as const;
  const page = readPage(query);
  const after = mode ? declaredCollaborationCursor(readParam(query, "after")) : undefined;
  const invalidCursor = mode && query.after !== undefined && after === undefined;
  const numbered = mode && query.after === undefined && query.page !== undefined;
  const declared = valid && mode && !invalidCursor
    ? await (numbered
      ? readNumberedDeclaredCollaborations("/api/collaborations", { ...filters, page })
      : searchDeclaredCollaborations(q, after)).catch(() => null)
    : null;
  const assemblyParams = { q, page, pageSize: 24 };
  const canonical = valid && !mode
    ? await getApi<Paged<Collaboration>>(withQuery("/api/canonical/collaborations", assemblyParams))
    : null;
  const assembly = canonical ?? (valid && !mode
    ? await readApi<Paged<Collaboration>>(withQuery("/api/collaborations", assemblyParams))
    : null);

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href="/recherche">Recherche</Link>
      <header className="page-heading">
        <h1>Rechercher une collaboration parlementaire</h1>
        <p>{mode
          ? declaredCollaborationsDescription
          : "Chaque résultat correspond à une mention publiée par l’Assemblée nationale."}</p>
      </header>
      <nav className="filters" aria-label="Type de recherche">
        <Link className="filter" href={withQuery(path, { q })} aria-current={!mode ? "page" : undefined}>
          Mentions de l’Assemblée
        </Link>
        <Link className="filter" href={withQuery(path, { q, mode: "declared" })} aria-current={mode ? "page" : undefined}>
          {declaredCollaborationsTitle}
        </Link>
      </nav>
      <SearchForm key={q} q={q} scope="collaborations" collaborationMode={mode} />
      {q && !valid && <p className="note" role="alert">{mode
        ? `Indiquez un nom de 2 à ${MAX_SEARCH_LENGTH} caractères contenant au moins deux lettres ou chiffres.`
        : `Indiquez un nom de 2 à ${MAX_SEARCH_LENGTH} caractères.`}</p>}
      {valid && invalidCursor && (
        <Empty>Le lien vers cette page est invalide. <Link className="text-link" href={withQuery(path, filters)} prefetch={false}>Revenir à la première page</Link>.</Empty>
      )}
      {valid && mode && !invalidCursor && !declared && (
        <Empty>Collaborations déclarées indisponibles. <a className="text-link" href={withQuery(path, { ...filters, after, page: numbered ? page : undefined })}>Réessayer</a>.</Empty>
      )}
      {(declared || assembly) && (
        <section className="search-results">
          <div className="section-lead">
            <h2>Résultats pour «&nbsp;{q}&nbsp;»</h2>
            {!!(declared?.items.length ?? assembly?.items.length) && (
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
          {declared && <DeclaredCollaborations page={declared} path={path} query={filters} after={after} />}
          {assembly && <>
            {assembly.items.length === 0 ? <Empty>Aucune mention consultable sur cette page.</Empty> : (
              <ol className="timeline">
                {assembly.items.map((row) => (
                  <li key={row.id}>
                    <h3>{row.givenName} {row.familyName}</h3>
                    <Link className="text-link" href={entityPath({ id: row.deputyId, kind: "person" })} prefetch={false}>{row.deputyName}</Link>
                    {row.observedAt && <p>{canonical ? "Mention dans l’édition du" : "Mention observée le"} {formatDate(row.observedAt)}.</p>}
                    <EvidenceList sources={row.sources} label="Voir la mention de l’Assemblée nationale" />
                  </li>
                ))}
              </ol>
            )}
            <Pagination result={assembly} path={path} query={{ q }} />
          </>}
        </section>
      )}
    </div>
  );
}
