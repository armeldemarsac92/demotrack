import Link from "next/link";
import { Empty } from "@/components/directory";
import { externalLink, readCanonicalPositions, sourcePath, withQuery } from "@/lib/api";
import { displayStatus, formatDate } from "@/lib/format";

const temporalStatusLabels = {
  "observed-current": "Fonction observée en cours",
  ended: "Fonction terminée",
  planned: "Fonction envisagée",
  unknown: "Statut inconnu",
};

export async function CanonicalOrganizationFunctions({ id, path, after }: { id: string; path: string; after?: string }) {
  const page = await readCanonicalPositions(id, after).catch(() => null);

  if (!page) {
    return (
      <>
        <Empty>Fonctions indisponibles</Empty>
        <form action={path} method="get">
          {after && <input type="hidden" name="after" value={after} />}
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
            return (
              <li key={position.evidenceId}>
                <div className="position-tags">
                  <span className="tag">{displayStatus(position.temporalStatus, temporalStatusLabels)}</span>
                </div>
                <h3>{position.title}</h3>
                <p>{position.personName}</p>
                <dl className="position-dates">
                  <div><dt>Début</dt><dd>{formatDate(position.effectiveFrom)}</dd></div>
                  <div><dt>Fin</dt><dd>{formatDate(position.effectiveTo)}</dd></div>
                  <div><dt>Observation</dt><dd>{formatDate(position.observedOn)}</dd></div>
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
          {after && <Link className="filter" href={path} prefetch={false}>Premières fonctions</Link>}
          {page.next !== null && <Link className="filter" href={withQuery(path, { after: page.next })} prefetch={false}>Fonctions suivantes</Link>}
        </nav>
      )}
    </>
  );
}
