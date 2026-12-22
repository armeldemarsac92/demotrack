import Link from "next/link";
import { ArrowLeft, ArrowRight, Download } from "lucide-react";
import { Empty, Pagination } from "@/components/directory";
import { DeclaredDate, EvidenceList } from "@/components/evidence";
import { SearchForm } from "@/components/search-form";
import { entityPath, readParam, type Query, withQuery } from "@/lib/api";
import { formatDate, formatNumber } from "@/lib/format";
import { isSharedEmployerSearchTerm, readSharedEmployers, sharedEmployerEvidence, sharedEmployerPagination, sharedEmployerSearchError,
  type SharedEmployerEvidenceRole } from "@/lib/shared-employers";

const path = "/recherche/employeurs-communs";
const exportPath = "/api/shared-employers/export";

export const metadata = { title: "Employeurs communs" };

const relationLabels: Record<string, string> = {
  "declared-parliamentary-employment": "Collaboration parlementaire déclarée",
  "official-parliamentary-employment": "Collaboration parlementaire attestée par une source officielle",
  "documented-professional-employment": "Emploi professionnel documenté",
};

const evidenceRoleLabels: Record<SharedEmployerEvidenceRole, string> = {
  employment: "Voir les pièces complémentaires sur l’emploi",
  responsibility: "Voir les preuves de responsabilité publique",
  employer: "Voir les pièces d’identification de l’employeur",
  identity: "Voir les pièces d’identification du responsable public",
};

export default async function SharedEmployersPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const q = readParam(query, "q").trim();
  const pagination = sharedEmployerPagination(query);
  const valid = !Array.isArray(query.q) && isSharedEmployerSearchTerm(q);
  const result = valid && pagination ? await readSharedEmployers(q, pagination).catch(() => null) : null;

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href="/recherche">Recherche</Link>
      <header className="page-heading">
        <h1>Employeurs communs</h1>
        <p>Chaque résultat réunit au moins deux responsables publics dont les emplois auprès du même employeur sont documentés. Ces emplois peuvent avoir été exercés à des périodes différentes ou simultanées.</p>
      </header>
      <SearchForm key={q} q={q} scope="shared-employers" />
      {!valid && <p className="note" role="alert">{sharedEmployerSearchError}</p>}
      {valid && !pagination && (
        <p className="note" role="alert">
          Cette page de résultats est invalide. <Link className="text-link" href={withQuery(path, { q })}>Premiers résultats</Link>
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
                <Download size={17} aria-hidden="true" /> Page en CSV
              </a>
              <a className="button button-outline" href={withQuery(exportPath, { q, ...pagination, format: "json" })}>
                <Download size={17} aria-hidden="true" /> Page en JSON
              </a>
            </div>
          </div>
          <p className="note">
            Télécharger les 100 premiers employeurs de la recherche avec tous leurs emplois en{" "}
            <a className="text-link" href={withQuery(exportPath, { q, scope: "search", format: "csv" })}>CSV</a> ou en{" "}
            <a className="text-link" href={withQuery(exportPath, { q, scope: "search", format: "json" })}>JSON</a>.
          </p>
          {result.items.length === 0 ? (
            <Empty>{pagination.employer ? "Aucun emploi sur cette page."
              : pagination.after || (pagination.page ?? 1) > 1 ? "Aucun employeur commun sur cette page."
              : q ? "Aucun employeur commun ne correspond à cette recherche."
              : "Aucun employeur commun documenté pour le moment."}</Empty>
          ) : (
            <ul className="career-results">
              {result.items.map(({ id, employer, personCount, positions, positionsNext }) => (
                <li key={id}>
                  <h3>{employer.id ? <Link className="text-link" href={entityPath(employer)} prefetch={false}>{employer.name}</Link> : employer.name}</h3>
                  <p>{formatNumber(personCount)} responsables publics{employer.siren && <> · SIREN {employer.siren}</>}</p>
                  {!pagination.employer && <Link className="text-link" href={withQuery(path, { q, employer: id })} prefetch={false}>
                    Voir le détail de cet employeur
                  </Link>}
                  <ol className="timeline">
                    {positions.map(({ position, person, corroboration, relationType }) => {
                      const { evidenceId, title, effectiveFrom, effectiveFromPrecision, effectiveFromRaw,
                        effectiveTo, effectiveToPrecision, effectiveToRaw, observedOn, temporalConflict, declaredRetained } = position;
                      const declared = position.assertionKind === "declaration";
                      return (
                        <li key={evidenceId}>
                          <h4>{person.id ? <Link className="text-link" href={entityPath(person)} prefetch={false}>{person.name}</Link> : person.name}</h4>
                          <div className="position-tags">
                            <span className="tag">{relationLabels[relationType] ?? "Emploi documenté"}</span>
                          </div>
                          <p>{title}</p>
                          <dl className="position-dates">
                            <div><dt>{declared ? "Début déclaré" : "Début"}</dt><dd><DeclaredDate value={effectiveFrom} raw={effectiveFrom ? null : effectiveFromRaw} precision={effectiveFromPrecision} /></dd></div>
                            <div><dt>{declared ? "Fin déclarée" : "Fin"}</dt><dd><DeclaredDate value={effectiveTo} raw={effectiveTo ? null : effectiveToRaw} precision={effectiveToPrecision} /></dd></div>
                            {observedOn && <div><dt>Observation</dt><dd>{formatDate(observedOn)}</dd></div>}
                          </dl>
                          {temporalConflict && <p className="note">{declared ? "Les dates déclarées sont contradictoires." : "Les dates de cet emploi sont contradictoires."}</p>}
                          <EvidenceList sources={[{ ...sharedEmployerEvidence(position),
                            positionTitle: title, positionStartDate: effectiveFrom, positionStartRaw: effectiveFromRaw,
                            positionStartPrecision: effectiveFromPrecision, positionEndDate: effectiveTo,
                            positionEndRaw: effectiveToRaw, positionEndPrecision: effectiveToPrecision,
                            positionDateConflict: temporalConflict, declaredRetained,
                          }]} label={declared ? "Voir la déclaration publiée" : "Voir la preuve de l’emploi"} />
                          {Object.entries(evidenceRoleLabels).map(([role, label]) => {
                            const sources = corroboration.filter((source) => source.evidenceRole === role).map(sharedEmployerEvidence);
                            return sources.length > 0 && <EvidenceList key={role} sources={sources} label={label} />;
                          })}
                        </li>
                      );
                    })}
                  </ol>
                  {positionsNext !== null && <Link className="text-link" href={withQuery(path, { q, employer: id, positionAfter: positionsNext })} prefetch={false}>
                    Emplois suivants pour cet employeur
                  </Link>}
                </li>
              ))}
            </ul>
          )}
          {pagination.page !== undefined ? (
            <Pagination result={{ page: pagination.page, hasMore: !!result.next }} path={path} query={{ q }} />
          ) : (pagination.after || pagination.employer || result.next) && <nav className="pagination" aria-label="Pagination">
            {pagination.after || pagination.employer ? <Link className="button button-outline" href={withQuery(path, { q })}>
              <ArrowLeft size={17} aria-hidden="true" /> Premiers résultats
            </Link> : <span />}
            {pagination.employer && Number(pagination.positionAfter) > 0 ? <Link className="text-link" href={withQuery(path, { q, employer: pagination.employer })}>
              Premiers emplois pour cet employeur
            </Link> : <span />}
            {result.next ? <Link className="button button-outline" href={withQuery(path, { q, after: result.next })}>
              Suivante <ArrowRight size={17} aria-hidden="true" />
            </Link> : <span />}
          </nav>}
        </section>
      )}
    </div>
  );
}
