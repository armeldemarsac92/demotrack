import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { ArrowLeft, ArrowRight, FileText, Network } from "lucide-react";
import { Empty, EntityIcon, kindLabels } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { type Entity, type Evidence, type Graph, type Kind, type Query, entityPath, getApi, graphPath, isCanonicalEntityId, isEntityId, readKind, readParam, withQuery } from "@/lib/api";
import { type CanonicalGraphSummary, canonicalCursor, canonicalEvidenceCursor, readCanonicalGraph, readCanonicalGraphEdgeEvidence } from "@/lib/canonical-graph";
import { displayStatus, formatDate, formatNumber } from "@/lib/format";

export const metadata = { title: "Explorer les liens" };

const relationLabels = {
  "part-of": "Fait partie de",
  "parent-of": "Organisme parent de",
  held: "A exercé la fonction",
  at: "Fonction au sein de",
  position: "Fonction documentée",
  "held-position": "Fonction documentée",
  "holds-position": "Fonction documentée",
  "works-at": "Fonction documentée",
  "subordinate-of": "Rattaché à",
};

const canonicalRelationLabels: Record<string, string> = {
  PART_OF: "Rattachement administratif",
  REGISTERED_UNDER: "Unité légale",
  DECLARES_LOBBYING_CLIENT: "Client déclaré",
  DIRECTORY_GROUPING: "Classement dans l’annuaire",
  HOLDS_OFFICE_AT: "Fonction officielle",
  MANAGES: "Fonction de direction",
  REPRESENTS: "Représentation d’intérêts",
  CONSULTS_FOR: "Conseil",
  HOLDS_POSITION_AT: "Fonction documentée",
  EMPLOYED_BY: "Employeur documenté",
  DECLARED_EMPLOYED_BY: "Emploi déclaré à la HATVP",
};

type Neighbor = { entity: Entity; label: string; outgoing: boolean } & (
  { edgeId: number; summary: CanonicalGraphSummary } | { key: string; sources: Evidence[] }
);

type Neighborhood = { root: Entity; neighbors: Neighbor[]; next: number | null; truncated?: boolean };

function readYear(query: Query, key: string) {
  const value = readParam(query, key);
  return /^[1-9]\d{3}$/.test(value) ? value : "";
}

async function canonicalNeighborhood(id: string, type?: Kind, from?: string, to?: string, after?: number): Promise<Neighborhood | null> {
  const graph = await readCanonicalGraph(id, {
    neighborKind: type,
    from: from ? `${from}-01-01` : undefined,
    to: to ? `${to}-12-31` : undefined,
    after,
  });
  if (!graph) return null;

  const neighbors = graph.items.map(({ edgeId, from, to, relationshipType, summary }): Neighbor => {
    const outgoing = from.id === graph.root.id;
    const declared = summary.assertionKind === "declaration" && (relationshipType === "HOLDS_OFFICE_AT" || relationshipType === "HOLDS_POSITION_AT");
    const label = summary.hearing
      ? "Affiliation citée en audition"
      : summary.affiliationRole === "reference" ? "Fonction indiquée dans l’annuaire officiel"
      : declared ? "Fonction déclarée" : canonicalRelationLabels[relationshipType] ?? "Lien documenté";
    return { edgeId, entity: outgoing ? to : from, outgoing, label, summary };
  });
  return { root: graph.root, neighbors, next: graph.next };
}

async function legacyNeighborhood(kind: Kind, id: string, type?: Kind, from?: string, to?: string): Promise<Neighborhood | null> {
  const graph = await getApi<Graph>(withQuery("/api/graph", {
    kind, id, type, from, to,
  }));
  const root = graph?.nodes.find((node) => node.id === id && node.kind === kind);
  if (!graph || !root) return null;

  const nodes = new Map(graph.nodes.map((node) => [node.id, node]));
  const neighbors = graph.edges.flatMap((edge, index): Neighbor[] => {
    if (edge.from !== id && edge.to !== id) return [];
    const entity = nodes.get(edge.from === id ? edge.to : edge.from);
    if (!entity || entity.id === id) return [];
    return [{
      key: `${edge.from}:${edge.to}:${edge.label}:${index}`,
      entity,
      outgoing: edge.from === id,
      label: displayStatus(edge.label, relationLabels),
      sources: edge.sources,
    }];
  });
  return { root, neighbors, next: null, truncated: graph.truncated };
}

function RelationSummary({ summary }: { summary: CanonicalGraphSummary }) {
  const hearing = summary.hearing;
  const dates = hearing ? `Date de l’audition · ${hearing.on ? formatDate(hearing.on) : "Non établie"}` : [
    summary.effectiveFrom && `Début ${formatDate(summary.effectiveFrom, summary.effectiveFromPrecision)}`,
    summary.effectiveTo && `Fin ${formatDate(summary.effectiveTo, summary.effectiveToPrecision)}`,
    summary.observedOn && `${summary.affiliationRole === "reference" ? "Mention dans l’annuaire observée le" : "Observé le"} ${formatDate(summary.observedOn)}`,
  ].filter(Boolean).join(" · ");

  return <>
    {summary.title && <p className="graph-note">{summary.title}</p>}
    {dates && <p className="graph-note">{dates}</p>}
    {hearing && <p className="graph-note">Période d’exercice indéterminée dans cette pièce.</p>}
    {!hearing && summary.temporalConflict && <p className="graph-note">Les dates déclarées sont contradictoires.</p>}
  </>;
}

export default async function ExplorePage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const kind = readKind(readParam(query, "kind"));
  const id = readParam(query, "id");
  if (!kind || !isEntityId(id)) notFound();

  const canonical = isCanonicalEntityId(id);
  const type = readKind(readParam(query, "type"));
  const from = readYear(query, "de");
  const to = readYear(query, "a");
  const invalidRange = !!(from && to && from > to);
  const after = canonical && !invalidRange ? canonicalCursor(readParam(query, "after")) : undefined;
  const dateFrom = invalidRange ? undefined : from;
  const dateTo = invalidRange ? undefined : to;
  const graph = canonical
    ? await canonicalNeighborhood(id, type, dateFrom, dateTo, after).catch(() => undefined)
    : await legacyNeighborhood(kind, id, type, dateFrom, dateTo);
  if (graph === null || (graph && graph.root.kind !== kind)) notFound();

  const root = graph?.root ?? { id, kind };
  const filters = { kind: root.kind, id: root.id, type, de: from, a: to };
  const pageQuery = { ...filters, after };
  const pagePath = withQuery("/explorer", pageQuery);
  const nextPath = graph?.next == null ? null : withQuery("/explorer", { ...filters, after: graph.next });
  const selectedEdge = canonical && !invalidRange ? canonicalCursor(readParam(query, "edge")) || undefined : undefined;
  const evidenceAfter = canonicalEvidenceCursor(readParam(query, "evidenceAfter"));
  const withdrawnEdge = canonical && !invalidRange ? canonicalCursor(readParam(query, "evidenceUnavailable")) || undefined : undefined;
  const relationPath = (edge: number, cursor?: string) =>
    `${withQuery("/explorer", { ...pageQuery, edge, evidenceAfter: cursor })}#relation-${edge}`;

  let evidence: Awaited<ReturnType<typeof readCanonicalGraphEdgeEvidence>> | undefined;
  if (graph && selectedEdge) {
    const visible = graph.neighbors.some((neighbor) => "edgeId" in neighbor && neighbor.edgeId === selectedEdge);
    evidence = visible
      ? await readCanonicalGraphEdgeEvidence(root.id, selectedEdge, evidenceAfter).catch(() => undefined)
      : null;
    if (evidence === null) redirect(withQuery("/explorer", { ...pageQuery, evidenceUnavailable: selectedEdge }));
  }
  const neighbors = graph?.neighbors ?? [];

  const retryPath = withQuery("/explorer", { ...pageQuery, edge: selectedEdge, evidenceAfter, evidenceUnavailable: withdrawnEdge });

  return (
    <div className="frame standard-page">
      <Link className="back-link" href={entityPath(root)}><ArrowLeft size={17} aria-hidden="true" /> Retour à la fiche</Link>
      <header className="page-heading">
        <div className="overline"><Network size={18} aria-hidden="true" /> Voisinage documentaire</div>
        <h1>Explorer les liens</h1>
        <p>Ouvrez une relation pour consulter sa preuve, ou recentrez l’exploration sur une fiche voisine.</p>
      </header>
      <form className="graph-filters" action="/explorer" method="get">
        <input type="hidden" name="kind" value={root.kind} />
        <input type="hidden" name="id" value={root.id} />
        <label>Type de voisin
          <select name="type" defaultValue={type || ""}>
            <option value="">Tous les types</option>
            <option value="organization">Organisations</option>
            <option value="person">Personnes</option>
          </select>
        </label>
        <fieldset>
          <legend>{canonical ? "Années de la relation ou de son observation" : "Année de publication d’une preuve"}</legend>
          <label><span className="visually-hidden">De l’année</span><input name="de" inputMode="numeric" pattern="[0-9]{4}" maxLength={4} placeholder="Début" defaultValue={from} /></label>
          <label><span className="visually-hidden">À l’année</span><input name="a" inputMode="numeric" pattern="[0-9]{4}" maxLength={4} placeholder="Fin" defaultValue={to} /></label>
        </fieldset>
        <button className="button button-primary" type="submit">Appliquer</button>
        {(type || from || to) && <Link className="text-link" href={graphPath(root)}>Effacer les filtres</Link>}
      </form>
      {canonical && (from || to) && !invalidRange && (
        <p className="graph-note">La période retenue chevauche les dates documentées de la relation. Sans date d’effet, le filtre utilise la date d’observation.</p>
      )}
      <section className="graph-panel" aria-label="Relations du voisinage">
        {graph && <div className="graph-root">
          <span className="entity-icon"><EntityIcon kind={graph.root.kind} /></span>
          <div><p className="overline">{kindLabels[graph.root.kind]}</p><h2><Link href={entityPath(graph.root)}>{graph.root.name}</Link></h2></div>
        </div>}
        {!graph && <p className="graph-note" role="alert">
          Le voisinage est temporairement indisponible. <a className="text-link" href={retryPath}>Réessayer</a>
        </p>}
        {graph?.truncated && <p className="graph-note">Le voisinage dépasse 30 relations. Affinez les filtres pour réduire la sélection.</p>}
        {invalidRange && <Empty>L’année de début doit précéder ou égaler l’année de fin.</Empty>}
        {withdrawnEdge && <p className="graph-note" role="status">La preuve demandée était indisponible. Le voisinage a été actualisé.</p>}
        {graph && !invalidRange && neighbors.length === 0 && <Empty>Aucune relation disponible pour cette sélection.</Empty>}
        {!invalidRange && neighbors.length > 0 && <>
          <p className="graph-count">{formatNumber(neighbors.length)} {neighbors.length === 1 ? "relation affichée" : "relations affichées"}</p>
          <ul className="graph-neighbors">
            {neighbors.map((neighbor) => (
              <li key={"edgeId" in neighbor ? neighbor.edgeId : neighbor.key} id={"edgeId" in neighbor ? `relation-${neighbor.edgeId}` : undefined}>
                <p className="relation-label">{neighbor.label} <span>{neighbor.outgoing ? "→" : "←"}</span><span className="visually-hidden">{neighbor.outgoing ? " du centre vers cette fiche" : " de cette fiche vers le centre"}</span></p>
                <div className="graph-neighbor-title">
                  <span className="entity-icon"><EntityIcon kind={neighbor.entity.kind} /></span>
                  <div><p className="overline">{kindLabels[neighbor.entity.kind]}</p><h3><Link href={entityPath(neighbor.entity)}>{neighbor.entity.name}</Link></h3></div>
                </div>
                {"edgeId" in neighbor ? (
                  <>
                    <RelationSummary summary={neighbor.summary} />
                    {selectedEdge === neighbor.edgeId ? (
                      evidence ? <>
                        <EvidenceList sources={[evidence.primary]} label="Preuve principale" open />
                        {evidence.corroborations.length > 0 && <EvidenceList sources={evidence.corroborations} label="Preuves corroborantes" open />}
                        {evidence.notices.length > 0 && <EvidenceList sources={evidence.notices} label="Notices BODACC" open />}
                        {(evidenceAfter || evidence.next) && <nav className="filters" aria-label="Pagination des sources">
                          {evidenceAfter && <Link className="filter" prefetch={false} href={relationPath(neighbor.edgeId)}>Premières sources</Link>}
                          {evidence.next && <Link className="filter" prefetch={false} href={relationPath(neighbor.edgeId, evidence.next)}>Sources suivantes <ArrowRight size={16} aria-hidden="true" /></Link>}
                        </nav>}
                      </> : <p className="graph-note" role="alert">
                        Les sources de cette relation sont temporairement indisponibles. <a className="text-link" href={relationPath(neighbor.edgeId, evidenceAfter)}>Réessayer</a>
                      </p>
                    ) : <p className="graph-note">
                      <Link className="text-link" prefetch={false} href={relationPath(neighbor.edgeId)}><FileText size={17} aria-hidden="true" /> {neighbor.summary.hearing ? "Voir la source de l’audition" : neighbor.summary.affiliationRole === "reference" ? "Voir la source de l’annuaire" : "Voir les sources"}</Link>
                    </p>}
                    {selectedEdge === neighbor.edgeId && <p className="graph-note">
                      <Link className="text-link" prefetch={false} href={`${pagePath}#relation-${neighbor.edgeId}`}>Fermer les sources</Link>
                    </p>}
                  </>
                ) : <EvidenceList sources={neighbor.sources} />}
                <Link className="text-link" href={graphPath(neighbor.entity)} prefetch={canonical ? false : undefined}>Explorer depuis cette fiche <ArrowRight size={16} aria-hidden="true" /></Link>
              </li>
            ))}
          </ul>
        </>}
        {graph && !invalidRange && (after !== undefined || nextPath) && <nav className="filters" aria-label="Pagination des relations">
          {after !== undefined && <Link className="filter" prefetch={false} href={withQuery("/explorer", filters)}>Premières relations</Link>}
          {nextPath && <Link className="filter" prefetch={false} href={nextPath}>Relations suivantes <ArrowRight size={16} aria-hidden="true" /></Link>}
        </nav>}
      </section>
    </div>
  );
}
