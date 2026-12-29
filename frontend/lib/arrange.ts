import { forceCollide, forceLink, forceManyBody, forceSimulation, forceX, forceY, type SimulationLinkDatum, type SimulationNodeDatum } from "d3-force";
import type { Graph } from "@/lib/graph";

export type Place = { x: number; y: number };
type Body = SimulationNodeDatum & { id: string };
type Tie = SimulationLinkDatum<Body> & { reach: number };
export type Simulated = { bodies: Map<string, Body>; stop: () => void; pull: (id: string, dx: number, dy: number) => void; release: (id: string) => void };

const PULL = 0.25;
// Les noms sont plus larges que hauts : le graphe s’étale en largeur.
const WIDE = 1.45;

// Place les fiches : les liens rapprochent, le reste s'écarte. before : la disposition précédente, dont les places sont gardées.
export function arrange({ nodes, edges }: Graph, before: Simulated | null, still: boolean, show: (places: Map<string, Place>) => void): Simulated {
  const anchor = new Map(edges.flatMap(({ from, to }) => [[to, from], [from, to]] as const).filter(([, near]) => before?.bodies.has(near)));
  const bodies = new Map(nodes.map(({ id }, i) => {
    const known = before?.bodies.get(id);
    // Une fiche nouvelle naît à côté de celle qui l'amène, à une place qui ne dépend que de son rang.
    const near = before?.bodies.get(anchor.get(id) ?? "");
    return [id, known ? { id, x: known.x, y: known.y } : { id, x: (near?.x ?? 0) + 110 * Math.cos(i * 2.4), y: (near?.y ?? 0) + 110 * Math.sin(i * 2.4) }] as [string, Body];
  }));
  // Une fiche très reliée a besoin d'un cercle plus large.
  const degrees = new Map<string, number>();
  for (const id of edges.flatMap(({ from, to }) => [from, to])) degrees.set(id, (degrees.get(id) ?? 0) + 1);
  const reach = ({ from, to }: Graph["edges"][number]) => Math.min(250, Math.max(110, 15 * Math.max(degrees.get(from)!, degrees.get(to)!)));
  const places = () => show(new Map([...bodies].map(([id, { x = 0, y = 0 }]) => [id, { x: x * WIDE, y }])));
  const simulation = forceSimulation([...bodies.values()])
    .force("links", forceLink<Body, Tie>(edges.map((edge) => ({ source: edge.from, target: edge.to, reach: reach(edge) }))).id(({ id }) => id).distance((tie) => tie.reach).strength(0.45))
    .force("apart", forceManyBody().strength(-520))
    .force("names", forceCollide(46).iterations(3))
    .force("x", forceX(0).strength(0.035))
    .force("y", forceY(0).strength(0.055))
    .stop();
  if (still || !before) simulation.tick(260);
  places();
  simulation.on("tick", places);
  if (!still && before) simulation.alpha(0.8).restart();
  return {
    bodies,
    stop: () => { simulation.stop(); },
    pull: (id, dx, dy) => {
      const body = bodies.get(id);
      if (!body) return;
      body.fx = (body.fx ?? body.x ?? 0) + dx / WIDE;
      body.fy = (body.fy ?? body.y ?? 0) + dy;
      if (simulation.alpha() < PULL) simulation.alpha(PULL);
      simulation.alphaTarget(PULL).restart();
    },
    release: (id) => {
      const body = bodies.get(id);
      if (body) [body.fx, body.fy] = [null, null];
      simulation.alphaTarget(0);
    },
  };
}
