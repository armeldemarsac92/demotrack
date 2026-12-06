import Link from "next/link";
import { notFound } from "next/navigation";
import { ArrowLeft, ArrowRight, Network } from "lucide-react";
import { Empty, EntityIcon, kindLabels } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { type Graph, type Query, entityPath, getApi, graphPath, isEntityId, readKind, readParam, withQuery } from "@/lib/api";
import { displayStatus, formatNumber } from "@/lib/format";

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

function readYear(query: Query, key: string) {
  const value = readParam(query, key);
  return /^[1-9]\d{3}$/.test(value) ? value : "";
}

export default async function ExplorePage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const kind = readKind(readParam(query, "kind"));
  const id = readParam(query, "id");
  if (!kind || !isEntityId(id)) notFound();

  const type = readKind(readParam(query, "type"));
  const from = readYear(query, "de");
  const to = readYear(query, "a");
  const invalidRange = !!(from && to && from > to);
  const graph = await getApi<Graph>(withQuery("/api/graph", {
    kind, id, type, from: invalidRange ? undefined : from, to: invalidRange ? undefined : to,
  }));
  const root = graph?.nodes.find((node) => node.id === id && node.kind === kind);
  if (!graph || !root) notFound();

  const nodes = new Map(graph.nodes.map((node) => [node.id, node]));
  const neighbors = graph.edges.flatMap((edge) => {
    if (edge.from !== id && edge.to !== id) return [];
    const neighbor = nodes.get(edge.from === id ? edge.to : edge.from);
    if (!neighbor || neighbor.id === id) return [];
    return [{ edge, neighbor }];
  });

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
          <legend>Année de publication d’une preuve</legend>
          <label><span className="visually-hidden">De l’année</span><input name="de" inputMode="numeric" pattern="[0-9]{4}" maxLength={4} placeholder="Début" defaultValue={from} /></label>
          <label><span className="visually-hidden">À l’année</span><input name="a" inputMode="numeric" pattern="[0-9]{4}" maxLength={4} placeholder="Fin" defaultValue={to} /></label>
        </fieldset>
        <button className="button button-primary" type="submit">Appliquer</button>
        {(type || from || to) && <Link className="text-link" href={graphPath(root)}>Effacer les filtres</Link>}
      </form>
      <section className="graph-panel" aria-label="Relations du voisinage">
        <div className="graph-root">
          <span className="entity-icon"><EntityIcon kind={root.kind} /></span>
          <div><p className="overline">{kindLabels[root.kind]}</p><h2><Link href={entityPath(root)}>{root.name}</Link></h2></div>
        </div>
        {graph.truncated && <p className="graph-note">Le voisinage dépasse 30 relations. Affinez les filtres pour réduire la sélection.</p>}
        {invalidRange && <Empty>L’année de début doit précéder ou égaler l’année de fin.</Empty>}
        {!invalidRange && neighbors.length === 0 && <Empty>Aucune relation disponible pour cette sélection.</Empty>}
        {!invalidRange && neighbors.length > 0 && <>
          <p className="graph-count">{formatNumber(neighbors.length)} {neighbors.length === 1 ? "relation affichée" : "relations affichées"}</p>
          <ul className="graph-neighbors">
            {neighbors.map(({ edge, neighbor }, index) => (
              <li key={`${edge.from}:${edge.to}:${edge.label}:${index}`}>
                <p className="relation-label">{displayStatus(edge.label, relationLabels)} <span>{edge.from === id ? "→" : "←"}</span><span className="visually-hidden">{edge.from === id ? " du centre vers cette fiche" : " de cette fiche vers le centre"}</span></p>
                <div className="graph-neighbor-title">
                  <span className="entity-icon"><EntityIcon kind={neighbor.kind} /></span>
                  <div><p className="overline">{kindLabels[neighbor.kind]}</p><h3><Link href={entityPath(neighbor)}>{neighbor.name}</Link></h3></div>
                </div>
                <EvidenceList sources={edge.sources} />
                <Link className="text-link" href={graphPath(neighbor)}>Explorer depuis cette fiche <ArrowRight size={16} aria-hidden="true" /></Link>
              </li>
            ))}
          </ul>
        </>}
      </section>
    </div>
  );
}
