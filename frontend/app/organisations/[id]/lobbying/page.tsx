import Link from "next/link";
import { notFound } from "next/navigation";
import type { ReactNode } from "react";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, readParam, type Query, withQuery } from "@/lib/api";
import { canonicalEvidence, isCanonicalEntityId } from "@/lib/canonical-graph";
import { type CanonicalLobbyingItem, lobbyingCursor, readCanonicalLobbying } from "@/lib/canonical-lobbying";
import { formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };
type LobbyingView = "exercices" | "clients" | undefined;

function LobbyingLayout({ organization, profilePath, view, children }: {
  organization: string;
  profilePath: string;
  view: LobbyingView;
  children: ReactNode;
}) {
  const path = `${profilePath}/lobbying`;
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profilePath}>{organization}</Link>
      <header className="page-heading">
        <h1>Représentation d’intérêts</h1>
        <p>{view === "clients"
          ? "L’organisation déclare ces clients dans le répertoire de la HATVP."
          : "Les activités et les périodes sont déclarées par l’organisation à la HATVP."}</p>
      </header>
      <nav className="filters" aria-label="Répertoire HATVP">
        <Link className="filter" href={path} aria-current={!view ? "page" : undefined}>Activités</Link>
        <Link className="filter" href={withQuery(path, { vue: "exercices" })} aria-current={view === "exercices" ? "page" : undefined}>Exercices</Link>
        <Link className="filter" href={withQuery(path, { vue: "clients" })} aria-current={view === "clients" ? "page" : undefined}>Clients déclarés</Link>
      </nav>
      {children}
    </div>
  );
}

function CanonicalLobbyingEntry({ item }: { item: CanonicalLobbyingItem }) {
  const actions = "subject" in item ? item.actions ?? [] : [];
  const proof = {
    ...canonicalEvidence(item.proof),
    collectedAt: item.proof.collectedAt,
    updatedAt: item.proof.updatedAt,
    locators: [item.proof.locator, ...actions.map((action) => action.locator)],
    publishedAt: "publishedAt" in item ? item.publishedAt : undefined,
  };

  return (
    <li>
      {"name" in item ? (
        <>
          <h2>{item.clientOrganizationId
            ? <Link href={entityPath({ kind: "organization", id: item.clientOrganizationId })}>{item.name}</Link>
            : item.name}</h2>
          {item.isFormer && <p>Ancien client déclaré</p>}
          {item.isFormer === null && <p>Statut du client non précisé</p>}
        </>
      ) : "subject" in item ? (
        <>
          <h2>{item.subject}</h2>
          {item.domains.length > 0 && <p>{item.domains.join(" · ")}</p>}
          {item.publishedAt && <p>Publication le {formatDate(item.publishedAt)}</p>}
          <p>Exercice du {formatDate(item.startsOn)} au {formatDate(item.endsOn)}</p>
          {actions.length > 0 && (
            <details>
              <summary>Actions déclarées</summary>
              <ul>
                {actions.map((action) => (
                  <li key={action.locator}>
                    <dl className="metadata">
                      {action.types.length > 0 && <div className="metadata-full">
                        <dt>Types d’action</dt><dd>{action.types.join(" · ")}</dd>
                      </div>}
                      {action.decisionTypes.length > 0 && <div className="metadata-full">
                        <dt>Types de décisions publiques visées</dt><dd>{action.decisionTypes.join(" · ")}</dd>
                      </div>}
                      {action.publicOfficialCategories.length > 0 && <div className="metadata-full">
                        <dt>Catégories de responsables publics visées</dt><dd>{action.publicOfficialCategories.join(" · ")}</dd>
                      </div>}
                    </dl>
                  </li>
                ))}
              </ul>
            </details>
          )}
        </>
      ) : (
        <>
          <h2>Exercice du {formatDate(item.startsOn)} au {formatDate(item.endsOn)}</h2>
          {item.publishedAt && <p>Publication le {formatDate(item.publishedAt)}</p>}
          {item.expenseBandEuro && <dl className="metadata">
            <div className="metadata-full">
              <dt>Fourchette de dépenses déclarée</dt><dd>{item.expenseBandEuro}</dd>
            </div>
          </dl>}
        </>
      )}
      <EvidenceList sources={[proof]} label={`Voir la source · ${proof.title}`} />
    </li>
  );
}

async function CanonicalLobbying({ id, view, after }: { id: string; view: LobbyingView; after?: string }) {
  const result = await readCanonicalLobbying(id, view === "exercices" ? "exercises" : view ?? "activities", after);
  if (!result) notFound();
  const profilePath = entityPath({ ...result.organization, kind: "organization" });
  const path = `${profilePath}/lobbying`;
  return (
    <LobbyingLayout organization={result.organization.name} profilePath={profilePath} view={view}>
      {!result.items.length ? <Empty>Aucun élément déclaré sur cette page.</Empty> : (
        <ol className="timeline">
          {result.items.map((item) => <CanonicalLobbyingEntry key={item.observationId} item={item} />)}
        </ol>
      )}
      {(after || result.next) && <nav className="filters" aria-label="Pages du répertoire HATVP">
        {after && <Link className="filter" href={withQuery(path, { vue: view })}>Première page</Link>}
        {result.next && <Link className="filter" href={withQuery(path, { vue: view, after: result.next })}>Page suivante</Link>}
      </nav>}
    </LobbyingLayout>
  );
}

export const metadata = { title: "Représentation d’intérêts" };

export default async function LobbyingPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  const query = await searchParams;
  const selected = readParam(query, "vue");
  const view = selected === "exercices" || selected === "clients" ? selected : undefined;
  return <CanonicalLobbying id={id} view={view} after={lobbyingCursor(readParam(query, "after"))} />;
}
