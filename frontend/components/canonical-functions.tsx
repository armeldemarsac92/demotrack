import Link from "next/link";
import { Empty } from "@/components/directory";
import { entityPath, externalLink, readCanonicalPositions, sourcePath, withQuery, type Kind } from "@/lib/api";
import { displayStatus, formatDate } from "@/lib/format";

const temporalStatusLabels = {
  "observed-current": "Fonction observée en cours",
  ended: "Fonction terminée",
  planned: "Fonction envisagée",
  unknown: "Statut inconnu",
};

export async function CanonicalFunctions({ id, path, kind = "organization", after, query = {} }: {
  id: string;
  path: string;
  kind?: Kind;
  after?: string;
  query?: Record<string, string | number | undefined>;
}) {
  const page = await readCanonicalPositions(id, after).catch(() => null);

  if (!page) {
    return (
      <>
        <Empty>Fonctions indisponibles</Empty>
        <form action={path} method="get">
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
            const declared = position.assertionKind === "declaration";
            const hearing = position.hearing;
            const organizationPath = position.organizationId && entityPath({ kind: "organization", id: position.organizationId });
            return (
              <li key={position.evidenceId}>
                <div className="position-tags">
                  <span className="tag">{hearing ? "Affiliation citée en audition" : declared ? "Fonction déclarée" : displayStatus(position.temporalStatus, temporalStatusLabels)}</span>
                </div>
                <h3>{position.title}</h3>
                {kind === "organization" && <p>{position.personName}</p>}
                {kind === "person" && position.organizationName && (
                  <p>{organizationPath ? <Link className="text-link" href={organizationPath} prefetch={false}>{position.organizationName}</Link> : position.organizationName}</p>
                )}
                <dl className="position-dates">
                  {hearing ? (
                    <div><dt>Date de l’audition</dt><dd>{formatDate(hearing.on)}</dd></div>
                  ) : (
                    <>
                      <div><dt>{declared ? "Début déclaré" : "Début"}</dt><dd>{formatDate(position.effectiveFrom, position.effectiveFromPrecision)}</dd></div>
                      <div><dt>{declared ? "Fin déclarée" : "Fin"}</dt><dd>{formatDate(position.effectiveTo, position.effectiveToPrecision)}</dd></div>
                      <div><dt>Observation</dt><dd>{formatDate(position.observedOn)}</dd></div>
                    </>
                  )}
                </dl>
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
      {(after || page.next !== null) && (
        <nav className="filters" aria-label="Pages des fonctions">
          {after && <Link className="filter" href={withQuery(path, query)} prefetch={false}>Premières fonctions</Link>}
          {page.next !== null && <Link className="filter" href={withQuery(path, { ...query, after: page.next })} prefetch={false}>Fonctions suivantes</Link>}
        </nav>
      )}
    </>
  );
}
