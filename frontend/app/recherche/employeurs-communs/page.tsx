import Link from "next/link";
import { Download } from "lucide-react";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { SearchForm } from "@/components/search-form";
import { entityPath, readApi, readPage, readParam, type Paged, type Query, withQuery } from "@/lib/api";
import { formatDate, formatNumber } from "@/lib/format";
import { SHARED_EMPLOYERS_TIMEOUT_MS, isSharedEmployerSearchTerm, sharedEmployerSearchError, type SharedEmployer } from "@/lib/shared-employers";

const path = "/recherche/employeurs-communs";
const exportPath = "/api/shared-employers/export";

export const metadata = { title: "Employeurs communs" };

export default async function SharedEmployersPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const q = readParam(query, "q").trim();
  const page = readPage(query);
  const valid = isSharedEmployerSearchTerm(q);
  const result = valid
    ? await readApi<Paged<SharedEmployer>>(withQuery("/api/shared-employers", { q, page, pageSize: 24 }),
      SHARED_EMPLOYERS_TIMEOUT_MS).catch(() => null)
    : null;

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href="/recherche">Recherche</Link>
      <header className="page-heading">
        <h1>Employeurs communs</h1>
        <p>Chaque résultat réunit au moins deux responsables publics dont les emplois auprès du même employeur sont documentés.</p>
      </header>
      <SearchForm key={q} q={q} scope="shared-employers" />
      {!valid && <p className="note" role="alert">{sharedEmployerSearchError}</p>}
      {valid && !result && (
        <p className="note" role="alert">
          La recherche est momentanément indisponible. <a className="text-link" href={withQuery(path, { q, page })}>Réessayer</a>
        </p>
      )}
      {result && (
        <section className="search-results">
          <div className="section-lead">
            <h2>{q ? <>Résultats pour «&nbsp;{q}&nbsp;»</> : "Employeurs recensés"}</h2>
            <div className="actions">
              <a className="button button-outline" href={withQuery(exportPath, { q, format: "csv" })}>
                <Download size={17} aria-hidden="true" /> Exporter en CSV
              </a>
              <a className="button button-outline" href={withQuery(exportPath, { q, format: "json" })}>
                <Download size={17} aria-hidden="true" /> Exporter en JSON
              </a>
            </div>
          </div>
          {result.items.length === 0 ? (
            <Empty>{page > 1 ? "Aucun employeur commun sur cette page."
              : q ? "Aucun employeur commun ne correspond à cette recherche."
              : "Aucun employeur commun documenté pour le moment."}</Empty>
          ) : (
            <ul className="career-results">
              {result.items.map(({ id, employer, personCount, positions }) => (
                <li key={id}>
                  <h3>{employer.id
                    ? <Link className="text-link" href={entityPath({ kind: employer.kind, id: employer.id })}>{employer.name}</Link>
                    : employer.name}</h3>
                  <p>{formatNumber(personCount)} responsables publics{employer.siren && <> · SIREN {employer.siren}</>}</p>
                  <ol className="timeline">
                    {positions.map(({ id, person, title, startDate, endDate, sources }) => (
                      <li key={id}>
                        {person && <h4>{person.id ? <Link className="text-link" href={entityPath(person)}>{person.name}</Link> : person.name}</h4>}
                        <p>{title}</p>
                        <dl className="position-dates">
                          <div><dt>Début</dt><dd>{formatDate(startDate)}</dd></div>
                          <div><dt>Fin</dt><dd>{formatDate(endDate)}</dd></div>
                        </dl>
                        <EvidenceList sources={sources} />
                      </li>
                    ))}
                  </ol>
                </li>
              ))}
            </ul>
          )}
          <Pagination result={result} path={path} query={{ q }} />
        </section>
      )}
    </div>
  );
}
