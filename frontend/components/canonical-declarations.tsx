import Link from "next/link";
import { Empty } from "@/components/directory";
import { externalLink, getApi, sourcePath, withQuery } from "@/lib/api";
import { formatCivilDate } from "@/lib/format";

type Declaration = {
  evidenceId: number;
  producer: string;
  providerId: string;
  providerVersion: string;
  declarationKind: string;
  filedOn: string | null;
  filedPrecision: string | null;
  documentUrl: string;
  sourceReference: string | null;
};

const kinds: Record<string, string> = {
  DI: "Déclaration d’intérêts",
  DIA: "Déclaration d’intérêts et d’activités",
};

export async function CanonicalDeclarations({ id, path, after, positionsAfter }: {
  id: string;
  path: string;
  after?: string;
  positionsAfter?: string;
}) {
  const page = await getApi<{ items: Declaration[]; next: number | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/declarations`, { after },
  )).catch(() => null);
  if (page?.items.length === 0 && !after) return null;
  const pageLink = (declarationsAfter?: string | number) =>
    `${withQuery(path, { after: positionsAfter, declarationsAfter })}#declarations`;

  return (
    <section className="profile-section" id="declarations" aria-labelledby="declarations-title">
      <h2 id="declarations-title">Déclarations publiées</h2>
      {!page && <Empty>Déclarations indisponibles. <a className="text-link" href={pageLink(after)}>Réessayer</a></Empty>}
      {page?.items.length === 0 && <Empty>Aucune déclaration sur cette page.</Empty>}
      {page && page.items.length > 0 && (
        <ol className="timeline">
          {page.items.map((declaration) => {
            const documentUrl = externalLink(declaration.documentUrl);
            return (
              <li key={declaration.evidenceId}>
                <h3>{kinds[declaration.declarationKind] ?? declaration.declarationKind}</h3>
                <dl className="metadata">
                  <div><dt>Source</dt><dd>{declaration.producer}</dd></div>
                  <div><dt>Date de dépôt</dt><dd>{declaration.filedOn
                    ? formatCivilDate(declaration.filedOn, declaration.filedPrecision) : "Non renseignée"}</dd></div>
                  <div><dt>Version de la déclaration</dt><dd>{declaration.providerVersion}</dd></div>
                  <div className="metadata-full"><dt>Identifiant de la déclaration</dt><dd>{declaration.providerId}</dd></div>
                </dl>
                {declaration.sourceReference ? (
                  <p><Link className="text-link" href={sourcePath(declaration.sourceReference)} prefetch={false}>Voir la preuve du dépôt</Link></p>
                ) : documentUrl && (
                  <p><a className="text-link" href={documentUrl}>Consulter la déclaration</a></p>
                )}
              </li>
            );
          })}
        </ol>
      )}
      {page && (after || page.next !== null) && (
        <nav className="filters" aria-label="Pages des déclarations publiées">
          {after && <Link className="filter" href={pageLink()} prefetch={false}>Premières déclarations</Link>}
          {page.next !== null && <Link className="filter" href={pageLink(page.next)} prefetch={false}>Déclarations suivantes</Link>}
        </nav>
      )}
    </section>
  );
}
