import Link from "next/link";
import { ArrowLeft, ArrowRight, Download } from "lucide-react";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { SearchForm } from "@/components/search-form";
import { entityPath, readParam, type Query, withQuery } from "@/lib/api";
import { canonicalEvidence, canonicalPosition } from "@/lib/canonical-graph";
import { formatCivilDate, formatDate, formatNumber } from "@/lib/format";
import { isSharedEmployerSearchTerm, readSharedEmployers, sharedEmployerPagination, sharedEmployerSearchError } from "@/lib/shared-employers";

const path = "/recherche/employeurs-communs";
const exportPath = "/api/shared-employers/export";

export const metadata = { title: "Employeurs communs" };

const relationLabels: Record<string, string> = {
  "declared-parliamentary-employment": "Collaboration parlementaire déclarée",
  "official-parliamentary-employment": "Collaboration parlementaire attestée par une source officielle",
  "documented-professional-employment": "Emploi professionnel documenté",
};

export default async function SharedEmployersPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const q = readParam(query, "q").trim();
  const pagination = sharedEmployerPagination(readParam(query, "after") || undefined, readParam(query, "employer") || undefined,
    readParam(query, "positionAfter") || undefined);
  const valid = isSharedEmployerSearchTerm(q);
  const result = valid && pagination ? await readSharedEmployers(q, pagination).catch(() => null) : null;

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href="/recherche">Recherche</Link>
      <header className="page-heading">
        <h1>Employeurs communs</h1>
        <p>Chaque résultat réunit au moins deux responsables publics dont les emplois auprès du même employeur sont documentés.</p>
      </header>
      <SearchForm key={q} q={q} scope="shared-employers" />
      {!valid && <p className="note" role="alert">{sharedEmployerSearchError}</p>}
      {valid && !pagination && (
        <p className="note" role="alert">
          Cette page de résultats est indisponible. <Link className="text-link" href={withQuery(path, { q })}>Premiers résultats</Link>
        </p>
      )}
      {valid && pagination && !result && (
        <p className="note" role="alert">
          La recherche est momentanément indisponible. <a className="text-link" href={withQuery(path, { q, ...pagination })}>Réessayer</a>
        </p>
      )}
      {result && pagination && (
        <section className="search-results">
          <div className="section-lead">
            <h2>{q ? <>Résultats pour «&nbsp;{q}&nbsp;»</> : "Employeurs recensés"}</h2>
            <div className="actions">
              <a className="button button-outline" href={withQuery(exportPath, { q, ...pagination, format: "csv" })}>
                <Download size={17} aria-hidden="true" /> Exporter en CSV
              </a>
              <a className="button button-outline" href={withQuery(exportPath, { q, ...pagination, format: "json" })}>
                <Download size={17} aria-hidden="true" /> Exporter en JSON
              </a>
            </div>
          </div>
          {result.items.length === 0 ? (
            <Empty>{pagination.employer ? "Aucun emploi sur cette page."
              : pagination.after ? "Aucun employeur commun sur cette page."
              : q ? "Aucun employeur commun ne correspond à cette recherche."
              : "Aucun employeur commun documenté pour le moment."}</Empty>
          ) : (
            <ul className="career-results">
              {result.items.map(({ id, employer, personCount, positions, positionsNext }) => (
                <li key={id}>
                  <h3><Link className="text-link" href={entityPath(employer)}>{employer.name}</Link></h3>
                  <p>{formatNumber(personCount)} responsables publics{employer.siren && <> · SIREN {employer.siren}</>}</p>
                  <ol className="timeline">
                    {positions.map(({ position, person, corroboration, relationType }) => {
                      const { id, title, startDate, endDate, observedAt, dateConflict, sources, status } = canonicalPosition(position);
                      const declared = status === "declared";
                      return (
                        <li key={id}>
                          <h4><Link className="text-link" href={entityPath(person)}>{person.name}</Link></h4>
                          <div className="position-tags">
                            <span className="tag">{relationLabels[relationType] ?? "Emploi documenté"}</span>
                          </div>
                          <p>{title}</p>
                          <dl className="position-dates">
                            <div><dt>{declared ? "Début déclaré" : "Début"}</dt><dd>{formatCivilDate(startDate)}</dd></div>
                            <div><dt>{declared ? "Fin déclarée" : "Fin"}</dt><dd>{formatCivilDate(endDate)}</dd></div>
                            {observedAt && <div><dt>Observation</dt><dd>{formatDate(observedAt)}</dd></div>}
                          </dl>
                          {dateConflict && <p className="note">Les dates déclarées sont contradictoires.</p>}
                          <EvidenceList sources={sources} label={declared ? "Voir la déclaration publiée" : "Voir la preuve de l’emploi"} />
                          {corroboration.length > 0 && (
                            <EvidenceList sources={corroboration.map((source) => canonicalEvidence(source))}
                              label="Voir les références complémentaires" />
                          )}
                        </li>
                      );
                    })}
                  </ol>
                  {positionsNext !== null && <Link className="text-link" href={withQuery(path, { q, employer: id, positionAfter: positionsNext })}>
                    Emplois suivants pour cet employeur
                  </Link>}
                </li>
              ))}
            </ul>
          )}
          {(pagination.after || pagination.employer || result.next) && <nav className="pagination" aria-label="Pagination">
            {pagination.after || pagination.employer ? <Link className="button button-outline" href={withQuery(path, { q })}>
              <ArrowLeft size={17} aria-hidden="true" /> Premiers résultats
            </Link> : <span />}
            <span />
            {result.next ? <Link className="button button-outline" href={withQuery(path, { q, after: result.next })}>
              Suivante <ArrowRight size={17} aria-hidden="true" />
            </Link> : <span />}
          </nav>}
        </section>
      )}
    </div>
  );
}
