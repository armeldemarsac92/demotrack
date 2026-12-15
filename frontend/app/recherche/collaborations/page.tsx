import Link from "next/link";
import { Download } from "lucide-react";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { SearchForm } from "@/components/search-form";
import { DECLARED_COLLABORATIONS_TIMEOUT_MS, MAX_SEARCH_LENGTH, entityPath, getApi, readApi, readPage, readParam, type Evidence, type Paged, type Position, type Query, withQuery } from "@/lib/api";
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
  const valid = q.length >= 2 && q.length <= MAX_SEARCH_LENGTH && !q.includes("\0");
  const filters = { q, mode };
  const page = { ...filters, page: readPage(query), pageSize: 24 };
  const canonical = valid && !mode
    ? await getApi<Paged<Collaboration>>(withQuery("/api/canonical/collaborations", page))
    : null;
  const result = canonical ?? (valid ? await readApi<Paged<Collaboration | Position>>(
    withQuery("/api/collaborations", page),
    mode ? DECLARED_COLLABORATIONS_TIMEOUT_MS : undefined,
  ) : null);

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href="/recherche">Recherche</Link>
      <header className="page-heading">
        <h1>Rechercher une collaboration parlementaire</h1>
        <p>{mode
          ? "Chaque résultat correspond à une collaboration figurant dans une déclaration d’intérêts publiée par la HATVP. Les données de l’Assemblée nationale permettent d’identifier le parlementaire cité comme employeur."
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
      {result && (
        <section className="search-results">
          <div className="section-lead">
            <h2>Résultats pour «&nbsp;{q}&nbsp;»</h2>
            {result.items.length > 0 && (
              <div className="actions">
                <a className="button button-outline" href={withQuery("/api/collaborations/export", { ...filters, format: "csv" })}>
                  <Download size={17} aria-hidden="true" /> Exporter en CSV
                </a>
                <a className="button button-outline" href={withQuery("/api/collaborations/export", { ...filters, format: "json" })}>
                  <Download size={17} aria-hidden="true" /> Exporter en JSON
                </a>
              </div>
            )}
          </div>
          {result.items.length === 0 ? (
            <Empty>{mode ? "Aucune collaboration déclarée retrouvée sur cette page." : "Aucune mention consultable sur cette page."}</Empty>
          ) : (
            <ol className="timeline">
              {result.items.map((row) => "givenName" in row ? (
                <li key={row.id}>
                  <h3>{row.givenName} {row.familyName}</h3>
                  <Link className="text-link" href={entityPath({ id: row.deputyId, kind: "person" })} prefetch={false}>{row.deputyName}</Link>
                  {row.observedAt && <p>{canonical ? "Mention dans l’édition du" : "Mention observée le"} {formatDate(row.observedAt)}.</p>}
                  <EvidenceList sources={row.sources} label="Voir la mention de l’Assemblée nationale" />
                </li>
              ) : (
                <li key={row.id}>
                  {row.person && <h3><Link className="text-link" href={entityPath(row.person)}>{row.person.name}</Link></h3>}
                  <p>{row.title}</p>
                  {row.employer && (
                    <p>Parlementaire employeur · <Link className="text-link" href={entityPath(row.employer)}>{row.employer.name}</Link></p>
                  )}
                  <dl className="position-dates">
                    <div><dt>Début déclaré</dt><dd>{formatDate(row.startDate)}</dd></div>
                    <div><dt>Fin déclarée</dt><dd>{formatDate(row.endDate)}</dd></div>
                  </dl>
                  {row.observedAt && <p>Déclaration observée le {formatDate(row.observedAt)}.</p>}
                  <EvidenceList sources={row.sources} />
                </li>
              ))}
            </ol>
          )}
          <Pagination result={result} path={path} query={filters} />
        </section>
      )}
    </div>
  );
}
