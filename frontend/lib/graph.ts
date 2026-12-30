import type { Doubt, Episode, LinkBy, Links, Node, Path } from "@/lib/core";

// Ce que l'adresse de la page demande : la fiche de départ, celles qui sont ouvertes, celle à relier, et les filtres.
export type Asked = { from: string; opened: { id: string; step: number }[]; to: string; family: string; filters: string[][] };
export type GraphNode = Node & { step: number; more: boolean };
export type GraphEdge = { key: string; from: string; to: string; links: LinkBy[]; route: boolean };
export type Graph = { nodes: GraphNode[]; edges: GraphEdge[] };

export const MOST_OPENED = 8;
const PER_STEP = 14;

export const families: { key: string; name: string; kinds: string[] }[] = [
  { key: "carrieres", name: "Carrières", kinds: ["fonction", "fonction gouvernementale", "fonction parlementaire", "mandat", "mandat électif", "fonction exécutive", "direction", "activité professionnelle", "conseil", "travaille pour", "collaboration parlementaire", "suppléance"] },
  { key: "influence", name: "Influence", kinds: ["représentation d'intérêts", "action de lobbying", "rendez-vous", "rencontre à la Commission européenne", "inscription au registre européen", "audition"] },
  { key: "argent", name: "Marchés et groupes", kinds: ["marché", "participation financière", "groupe"] },
  { key: "structure", name: "Organisation de l’État", kinds: ["rattachement", "ministère", "autorité", "rattachement par texte", "succession", "remplacement"] },
  { key: "travaux", name: "Travail parlementaire", kinds: ["amendement", "dossier législatif", "question", "réunion", "scrutin", "étape", "texte européen"] },
];

const ranks = new Map(families.flatMap((family) => family.kinds).map((kind, rank) => [kind, rank]));

export function addressOf({ from, opened, to, family, filters }: Asked) {
  const others = opened.filter(({ id, step }) => id !== from || step !== 1).map(({ id, step }) => (step === 1 ? id : `${id}.${step}`));
  return `/explorer?${new URLSearchParams([["de", from], ...(others.length ? [["ouvert", others.join(",")]] : []), ...(to ? [["vers", to]] : []), ...(family ? [["famille", family]] : []), ...filters])}`;
}

// Quelques fiches de chaque type de lien, à tour de rôle : une assemblée de 300 membres ne cache pas le reste.
function pick({ groups }: Links, step: number) {
  const queues = [...groups].sort((a, b) => (ranks.get(a.kind) ?? 99) - (ranks.get(b.kind) ?? 99)).map((group) => group.items);
  const cards = new Set<string>();
  for (let rank = 0; rank < Math.max(0, ...queues.map((items) => items.length)); rank++)
    for (const items of queues) if (items[rank]) cards.add(items[rank].card.id);
  return { shown: new Set([...cards].slice(0, step * PER_STEP)), more: cards.size > step * PER_STEP };
}

const yearOf = (on?: string | null) => (on ? Number(on.slice(0, 4)) : null);

// Une fonction est probable par la personne, par l'organisme ou par l'élu servi. Chaque raison est gardée.
function held({ person, organization, employer, level, proofs, organizationReasons, employerReasons, start, end, seenOn }: Episode, total: number): LinkBy {
  const doubts: Doubt[] = [
    ...(level === "probable" ? [{ ...person, reasons: proofs.find((proof) => proof.reasons)?.reasons ?? [] }] : []),
    ...(organization && organizationReasons ? [{ ...organization, reasons: organizationReasons }] : []),
    ...(employer && employerReasons ? [{ ...employer, reasons: employerReasons }] : []),
  ].map(({ id, name, reasons }) => ({ id, name, reasons }));
  return { kind: "fonction", total, first: yearOf(start?.on), last: yearOf(end?.on ?? seenOn), level: doubts.length ? "probable" : "établi", proof: proofs[0].id, doubts };
}

// Les liens directs d'une étape du chemin, sous la forme des autres liens.
const along = (step: Path["steps"][number]): LinkBy[] => [
  ...(step.episodes[0]?.proofs[0] ? [held(step.episodes[0], step.total)] : []),
  ...step.ties.map(({ kind, on, proof, doubts }) => ({ kind, total: 1, first: yearOf(on), last: yearOf(on), level: doubts.length ? "probable" : "établi", proof, doubts })),
  ...step.shared.flatMap(({ activities, ...shared }) => (activities[0] ? [{ ...shared, proof: activities[0].id }] : [])),
];

export function buildGraph(opened: { links: Links; step: number }[], path: Path | null): Graph {
  const nodes = new Map<string, GraphNode>();
  const edges = new Map<string, GraphEdge>();
  const connect = (a: Node, b: Node, links: LinkBy[], route: boolean) => {
    for (const node of [a, b]) if (!nodes.has(node.id)) nodes.set(node.id, { ...node, step: 0, more: false });
    const key = [a.id, b.id].sort().join(" ");
    const edge = edges.get(key) ?? { key, from: a.id, to: b.id, links: [], route };
    edges.set(key, { ...edge, route: edge.route || route, links: [...edge.links.filter((link) => !links.some(({ kind }) => kind === link.kind)), ...links] });
  };
  const picks = opened.map(({ links, step }) => ({ links, step, ...pick(links, step) }));
  for (const { links: { card }, step, more } of picks) nodes.set(card.id, { ...card, step, more });
  // Les liens d'une fiche, plus complets, remplacent ensuite ceux du chemin.
  for (const step of path?.steps ?? []) connect(step.from, step.to, along(step), true);
  // Un lien entre deux fiches déjà là se montre toujours, même au-delà des premières.
  for (const { links: { card, groups }, shown } of picks)
    for (const { items } of groups)
      for (const item of items) if (shown.has(item.card.id) || nodes.has(item.card.id)) connect(card, item.card, [item.link], false);
  return { nodes: [...nodes.values()], edges: [...edges.values()] };
}

export const otherEnd = (edge: GraphEdge, id: string) => (edge.from === id ? edge.to : edge.to === id ? edge.from : null);

export const shorten = (name: string, most: number) => (name.length > most ? `${name.slice(0, most - 1).trimEnd()}…` : name);
