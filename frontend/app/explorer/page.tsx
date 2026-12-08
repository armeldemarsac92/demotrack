import Link from "next/link";
import { notFound } from "next/navigation";
import { ArrowLeft, ArrowRight, Network } from "lucide-react";
import { Empty, EntityIcon, kindLabels } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { type Entity, type Evidence, type Kind, type Query, entityPath, graphPath, readKind, readParam, withQuery } from "@/lib/api";
import { bodaccEvidence, canonicalCursor, canonicalEvidence, isCanonicalEntityId, readCanonicalGraph } from "@/lib/canonical-graph";
import { formatDate, formatNumber } from "@/lib/format";

export const metadata = { title: "Explorer les liens" };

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

const assertionLabels: Record<string, string> = {
  official_record: "Document officiel",
  official_decision: "Acte officiel",
  declaration: "Déclaration publiée",
  assertion: "Mention dans la source",
};

type Neighbor = {
  key: string;
  entity: Entity;
  outgoing: boolean;
  label: string;
  sources: Evidence[];
  title?: string | null;
  proofLabel?: string;
  dates?: string;
  temporalConflict?: boolean;
};

type Neighborhood = { root: Entity; neighbors: Neighbor[]; next: number | null };

function readYear(query: Query, key: string) {
  const value = readParam(query, key);
  return /^[1-9]\d{3}$/.test(value) ? value : "";
}

function proofDate(value: string | null, precision?: string | null) {
  if (!value) return null;
  if (precision === "year") return formatDate(value.slice(0, 4));
  if (precision === "month") return formatDate(value.slice(0, 7));
  return formatDate(value);
}

async function canonicalNeighborhood(id: string, type?: Kind, from?: string, to?: string, after?: string): Promise<Neighborhood | null> {
  const graph = await readCanonicalGraph(id, {
    neighborKind: type,
    from: from ? `${from}-01-01` : undefined,
    to: to ? `${to}-12-31` : undefined,
    after,
  });
  if (!graph) return null;

  const neighbors = graph.items.map(({ edgeId, from, to, relationshipType, proof, corroboratingProofs, corporateMandateNotices }): Neighbor => {
    const outgoing = from.id === graph.root.id;
    const start = proofDate(proof.effectiveFrom, proof.effectiveFromPrecision);
    const end = proofDate(proof.effectiveTo, proof.effectiveToPrecision);
    const dates = [
      start && `Début ${start}`,
      end && `Fin ${end}`,
      proof.observedOn && `Observé le ${formatDate(proof.observedOn)}`,
    ].filter(Boolean).join(" · ");
    const assertion = assertionLabels[proof.assertionKind] ?? "Preuve";
    const sources = [
      canonicalEvidence(proof),
      ...(corroboratingProofs ?? []).map(({ proof }) => canonicalEvidence(proof)),
      ...(corporateMandateNotices ?? []).map((notice) => bodaccEvidence(notice, notice.evidenceId)),
    ];
    return {
      key: String(edgeId),
      entity: outgoing ? to : from,
      outgoing,
      label: canonicalRelationLabels[relationshipType] ?? "Lien documenté",
      title: proof.title,
      proofLabel: sources.length === 1 ? `${assertion} · ${proof.producer}` : undefined,
      dates,
      temporalConflict: proof.temporalConflict,
      sources,
    };
  });
  return { root: graph.root, neighbors, next: graph.next };
}

export default async function ExplorePage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const kind = readKind(readParam(query, "kind"));
  const id = readParam(query, "id");
  if (!isCanonicalEntityId(id)) notFound();

  const type = readKind(readParam(query, "type"));
  const from = readYear(query, "de");
  const to = readYear(query, "a");
  const invalidRange = !!(from && to && from > to);
  const after = canonicalCursor(readParam(query, "after"));
  const dateFrom = invalidRange ? undefined : from;
  const dateTo = invalidRange ? undefined : to;
  const graph = await canonicalNeighborhood(id, type, dateFrom, dateTo, invalidRange ? undefined : after);
  if (!graph || (kind && graph.root.kind !== kind)) notFound();
  const { root, neighbors, next } = graph;
  const nextPath = next == null ? null : withQuery("/explorer", { kind: root.kind, id: root.id, type, de: from, a: to, after: next });

  return (
    <div className="frame standard-page">
      <Link className="back-link" href={entityPath(root)}><ArrowLeft size={17} aria-hidden="true" /> Retour à la fiche</Link>
      <header className="page-heading">
        <div className="overline"><Network size={18} aria-hidden="true" /> Voisinage documentaire</div>
        <h1>Explorer les liens</h1>
        <p>Ouvrez une relation pour consulter ses sources, ou recentrez l’exploration sur une fiche voisine.</p>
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
          <legend>Années de la relation ou de son observation</legend>
          <label><span className="visually-hidden">De l’année</span><input name="de" inputMode="numeric" pattern="[0-9]{4}" maxLength={4} placeholder="Début" defaultValue={from} /></label>
          <label><span className="visually-hidden">À l’année</span><input name="a" inputMode="numeric" pattern="[0-9]{4}" maxLength={4} placeholder="Fin" defaultValue={to} /></label>
        </fieldset>
        <button className="button button-primary" type="submit">Appliquer</button>
        {(type || from || to) && <Link className="text-link" href={graphPath(root)}>Effacer les filtres</Link>}
      </form>
      {(from || to) && !invalidRange && (
        <p className="graph-note">La période retenue chevauche les dates documentées de la relation. Sans date d’effet, le filtre utilise la date d’observation.</p>
      )}
      <section className="graph-panel" aria-label="Relations du voisinage">
        <div className="graph-root">
          <span className="entity-icon"><EntityIcon kind={root.kind} /></span>
          <div><p className="overline">{kindLabels[root.kind]}</p><h2><Link href={entityPath(root)}>{root.name}</Link></h2></div>
        </div>
        {invalidRange && <Empty>L’année de début doit précéder ou égaler l’année de fin.</Empty>}
        {!invalidRange && neighbors.length === 0 && <Empty>Aucune relation disponible pour cette sélection.</Empty>}
        {!invalidRange && neighbors.length > 0 && <>
          <p className="graph-count">{formatNumber(neighbors.length)} {neighbors.length === 1 ? "relation affichée" : "relations affichées"}</p>
          <ul className="graph-neighbors">
            {neighbors.map(({ key, entity, outgoing, label, title, dates, sources, proofLabel, temporalConflict }) => (
              <li key={key}>
                <p className="relation-label">{label} <span>{outgoing ? "→" : "←"}</span><span className="visually-hidden">{outgoing ? " du centre vers cette fiche" : " de cette fiche vers le centre"}</span></p>
                <div className="graph-neighbor-title">
                  <span className="entity-icon"><EntityIcon kind={entity.kind} /></span>
                  <div><p className="overline">{kindLabels[entity.kind]}</p><h3><Link href={entityPath(entity)}>{entity.name}</Link></h3></div>
                </div>
                {title && <p className="graph-note">{title}</p>}
                {dates && <p className="graph-note">{dates}</p>}
                {temporalConflict && <p className="graph-note">Les dates déclarées sont contradictoires.</p>}
                <EvidenceList sources={sources} label={proofLabel} />
                <Link className="text-link" href={graphPath(entity)}>Explorer depuis cette fiche <ArrowRight size={16} aria-hidden="true" /></Link>
              </li>
            ))}
          </ul>
        </>}
        {!invalidRange && (after || nextPath) && (
          <nav className="filters" aria-label="Pagination des relations">
            {after && <Link className="filter" href={withQuery("/explorer", { kind: root.kind, id: root.id, type, de: from, a: to })}>Premières relations</Link>}
            {nextPath && <Link className="filter" href={nextPath}>Relations suivantes <ArrowRight size={16} aria-hidden="true" /></Link>}
          </nav>
        )}
      </section>
    </div>
  );
}
