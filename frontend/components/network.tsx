import { Suspense } from "react";
import Link from "next/link";
import { ArrowRight, Building2, UserRound } from "lucide-react";
import { readCore, type Found, type Links, type Node } from "@/lib/core";
import { buildGraph, shorten } from "@/lib/graph";

type Shape = { width: number; height: number; most: number };

const small: Shape = { width: 330, height: 300, most: 6 };
const large: Shape = { width: 520, height: 440, most: 10 };

function Mark({ node, x, y, size, name }: { node: Node; x: number; y: number; size: number; name: string }) {
  const Icon = node.kind === "personne" ? UserRound : Building2;
  return (
    <g className={`node ${node.kind}`} transform={`translate(${x} ${y})`}>
      {node.kind === "personne" ? <circle className="mark" r={size} /> : <rect className="mark" x={-size} y={-size} width={2 * size} height={2 * size} rx={size / 3} />}
      <Icon x={-size * 0.55} y={-size * 0.55} width={size * 1.1} height={size * 1.1} />
      {name && <text y={size + 14}>{name}</text>}
    </g>
  );
}

// Une fiche et ses premiers liens, en cercle. Toute l'image mène au graphe.
function Star({ links, title, shape: { width, height, most } }: { links: Links; title: string; shape: Shape }) {
  const graph = buildGraph([{ links, step: 1 }], null);
  const others = graph.nodes.filter((node) => node.id !== links.card.id).slice(0, most);
  if (others.length === 0) return null;
  const unsure = new Set(graph.edges.filter((edge) => edge.links.every(({ level }) => level === "probable")).flatMap(({ from, to }) => [from, to]));
  const [cx, cy] = [width / 2, height / 2 - 8];
  const around = others.map((node, i) => {
    const angle = (2 * Math.PI * i) / others.length - Math.PI / 2;
    return { node, x: Math.round(cx + (width / 2 - 56) * Math.cos(angle)), y: Math.round(cy + (height / 2 - 40) * Math.sin(angle)) };
  });
  return (
    <Link className="network" href={`/explorer?de=${links.card.id}`} prefetch={false}>
      <svg viewBox={`0 0 ${width} ${height}`} aria-hidden="true">
        {around.map(({ node, x, y }) => <line className={`edge ${unsure.has(node.id) ? "unsure" : ""}`} x1={cx} y1={cy} x2={x} y2={y} key={node.id} />)}
        {around.map(({ node, x, y }) => <Mark node={node} x={x} y={y} size={15} name={shorten(node.name, 16)} key={node.id} />)}
        <g className="center"><Mark node={links.card} x={cx} y={cy} size={27} name="" /></g>
      </svg>
      <span className="network-title">{title} <ArrowRight size={17} aria-hidden="true" /></span>
    </Link>
  );
}

async function Preview({ id }: { id: string }) {
  const links = await readCore<Links>(`liens/${id}`);
  return links && <Star links={links} title="Explorer ses liens" shape={small} />;
}

// L'aperçu arrive après la fiche : il ne la retarde pas.
export const NetworkPreview = ({ id }: { id: string }) => <Suspense fallback={<div className="network network-waiting" />}><Preview id={id} /></Suspense>;

async function findLinks(name: string) {
  const [found] = await readCore<Found[]>(`recherche?${new URLSearchParams({ q: name, type: "organisme", limite: "1" })}`) ?? [];
  return found ? readCore<Links>(`liens/${found.id}`) : null;
}

// Le graphe de l'accueil part d'une institution. Sans réponse, l'accueil reste entier.
async function Featured({ name }: { name: string }) {
  const links = await findLinks(name).catch(() => null);
  return links && <Star links={links} title={`${links.card.name} : explorer ses liens`} shape={large} />;
}

export const FeaturedNetwork = ({ name }: { name: string }) => <Suspense fallback={<div className="network network-waiting" />}><Featured name={name} /></Suspense>;
