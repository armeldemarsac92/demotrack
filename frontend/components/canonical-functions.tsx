import Link from "next/link";
import { Empty, Pagination } from "@/components/directory";
import { entityPath, externalLink, readCanonicalChronology, readCanonicalPositions, sourcePath, withQuery, type Entity } from "@/lib/api";
import { displayStatus, formatCivilDate } from "@/lib/format";

const temporalStatusLabels = {
  "observed-current": "Fonction observée en cours",
  ended: "Fonction terminée",
  planned: "Fonction envisagée",
  unknown: "Statut inconnu",
};
const sectorLabels = { public: "Secteur public", private: "Secteur privé" };

export async function CanonicalFunctions({ entity, path, chronology = false, after, numberedPage, query = {} }: {
  entity: Entity;
  path: string;
  chronology?: boolean;
  after?: string;
  numberedPage?: number;
  query?: Record<string, string | number | undefined>;
}) {
  const number = chronology && !after ? numberedPage : undefined;
  const page = await (chronology
    ? readCanonicalChronology(entity.id, after, number)
    : readCanonicalPositions(entity.id, after)).catch(() => null);

  if (!page) {
    return (
      <>
        <Empty>Fonctions indisponibles</Empty>
        <form action={path} method="get">
          {number && <input type="hidden" name="page" value={number} />}
          {after && <input type="hidden" name="after" value={after} />}
          {Object.entries(query).map(([name, value]) => value === undefined ? null : <input key={name} type="hidden" name={name} value={value} />)}
          <button type="submit" className="button button-outline">Réessayer</button>
        </form>
      </>
    );
  }

  return (
    <>
      {page.items.length === 0 ? (
        <Empty>{after ? "Aucune fonction sur cette page." : "Aucune fonction documentée sur cette fiche."}</Empty>
      ) : (
        <ol className="timeline">
          {page.items.map((position) => {
            const documentUrl = externalLink(position.documentUrl);
            const profession = position.positionKind === "declared_profession";
            const declared = position.assertionKind === "declaration";
            const hearingOn = position.hearing?.on ?? position.affiliationHearingOn;
            const hearing = position.hearing != null || hearingOn != null;
            const kind = entity.kind === "person" ? "organization" : "person";
            const counterpartId = kind === "person" ? position.personId : position.organizationId;
            const counterpartName = kind === "person" ? position.personName : position.organizationName;
            return (
              <li key={position.evidenceId}>
                <div className="position-tags">
                  <span className="tag">{hearing ? "Affiliation citée en audition" : profession ? "Profession déclarée" : declared ? "Fonction déclarée" : displayStatus(position.temporalStatus, temporalStatusLabels)}</span>
                  {position.sector && <span className="tag">{displayStatus(position.sector, sectorLabels)}</span>}
                </div>
                <h3>{position.title}</h3>
                {counterpartName && (
                  <p>{counterpartId ? <Link className="text-link" href={entityPath({ kind, id: counterpartId })} prefetch={false}>{counterpartName}</Link> : counterpartName}</p>
                )}
                <dl className="position-dates">
                  {hearing && <div><dt>Date de l’audition</dt><dd>{formatCivilDate(hearingOn)}</dd></div>}
                  {!profession && (!hearing || position.effectiveFrom) && <div><dt>{declared ? "Début déclaré" : "Début"}</dt><dd>{formatCivilDate(position.effectiveFrom, position.effectiveFromPrecision)}</dd></div>}
                  {!profession && (!hearing || position.effectiveTo) && <div><dt>{declared ? "Fin déclarée" : "Fin"}</dt><dd>{formatCivilDate(position.effectiveTo, position.effectiveToPrecision)}</dd></div>}
                  <div><dt>Observation</dt><dd>{formatCivilDate(position.observedOn)}</dd></div>
                  {position.publishedOn && <div><dt>Publication</dt><dd>{formatCivilDate(position.publishedOn)}</dd></div>}
                </dl>
                {position.temporalConflict && <p className="note">Les dates documentées sont contradictoires.</p>}
                {position.sourceReference ? (
                  <p><Link className="text-link" href={sourcePath(position.sourceReference)} prefetch={false}>{position.document}</Link></p>
                ) : documentUrl && (
                  <p><a className="text-link" href={documentUrl}>{position.document}</a></p>
                )}
                {position.supportingSourceReference && (
                  <p><Link className="text-link" href={sourcePath(position.supportingSourceReference)} prefetch={false}>Pièce complémentaire</Link></p>
                )}
              </li>
            );
          })}
        </ol>
      )}
      {number ? <Pagination result={{ page: number, hasMore: page.next !== null }} path={path} query={{}} /> : (after || page.next !== null) && (
        <nav className="filters" aria-label="Pages des fonctions">
          {after && <Link className="filter" href={withQuery(path, query)} prefetch={false}>Premières fonctions</Link>}
          {page.next !== null && <Link className="filter" href={withQuery(path, { ...query, after: page.next })} prefetch={false}>Fonctions suivantes</Link>}
        </nav>
      )}
    </>
  );
}
