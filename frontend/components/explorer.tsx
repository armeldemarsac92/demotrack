"use client";

import Link, { useLinkStatus } from "next/link";
import { useEffect, useMemo, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import { Building2, LoaderCircle, Maximize, Minus, Plus, UserRound } from "lucide-react";
import { Doubts } from "@/components/doubts";
import { LinkLine } from "@/components/links";
import { arrange, type Place, type Simulated } from "@/lib/arrange";
import { pathOf } from "@/lib/core";
import { addressOf, MOST_OPENED, otherEnd, type Asked, type Graph, type GraphNode } from "@/lib/graph";

type View = { x: number; y: number; k: number };

const [LONGEST, SHORTEST] = [24, 15];
const SMALL = 600;
// En dessous de cette échelle, seules les fiches ouvertes gardent leur nom.
const NAMED = 0.62;
const shorten = (name: string, most: number) => (name.length > most ? `${name.slice(0, most - 1).trimEnd()}…` : name);
const between = (low: number, value: number, high: number) => Math.min(high, Math.max(low, value));

// La vue qui montre tout le graphe, avec la place des noms.
function fit(places: Map<string, Place>, { width, height }: { width: number; height: number }): View {
  const all = [...places.values()];
  if (all.length === 0) return { x: 0, y: 0, k: 1 };
  const [left, right] = [Math.min(...all.map(({ x }) => x)), Math.max(...all.map(({ x }) => x))];
  const [top, bottom] = [Math.min(...all.map(({ y }) => y)), Math.max(...all.map(({ y }) => y))];
  return { x: (left + right) / 2, y: (top + bottom) / 2 + 8, k: between(0.2, Math.min((width - 210) / (right - left || 1), (height - 100) / (bottom - top || 1)), 1.25) };
}

// Le point visé reste sous le curseur ou entre les doigts.
function zoomed(from: View, { width, height }: { width: number; height: number }, by: number, at: Place = { x: width / 2, y: height / 2 }): View {
  const k = between(0.15, from.k * by, 3);
  const [x, y] = [at.x - width / 2, at.y - height / 2];
  return { k, x: from.x + x / from.k - x / k, y: from.y + y / from.k - y / k };
}

// Sur un petit écran, la première vue garde les noms lisibles autour de la fiche choisie, quitte à en laisser hors du cadre.
function first(places: Map<string, Place>, size: { width: number; height: number }, center: string): View {
  const whole = fit(places, size);
  const place = places.get(center);
  return place && whole.k < NAMED ? { ...place, k: NAMED } : whole;
}

function Opening({ children }: { children: React.ReactNode }) {
  const { pending } = useLinkStatus();
  return <>{pending && <LoaderCircle className="turning" size={17} aria-hidden="true" />}{children}</>;
}

function Detail({ graph, node, asked, choose }: { graph: Graph; node: GraphNode; asked: Asked; choose: (id: string) => void }) {
  const names = new Map(graph.nodes.map((other) => [other.id, other.name]));
  const others = asked.opened.filter(({ id }) => id !== node.id);
  const ties = graph.edges.flatMap((edge) => {
    const id = otherEnd(edge, node.id);
    if (!id) return [];
    // Une même raison vaut pour plusieurs liens : elle est dite une fois.
    const doubts = new Map(edge.links.flatMap((link) => link.doubts).map((doubt) => [doubt.id + doubt.reasons.join(), doubt]));
    return [{ edge, id, name: names.get(id)!, doubts: [...doubts.values()] }];
  }).sort((a, b) => Number(b.edge.route) - Number(a.edge.route));
  return (
    <aside className="explorer-detail" aria-label="Fiche choisie" aria-live="polite">
      <p className="overline">{node.kind === "personne" ? <UserRound size={16} aria-hidden="true" /> : <Building2 size={16} aria-hidden="true" />} {node.kind}</p>
      <h2>{node.name}</h2>
      <div className="explorer-actions">
        {(node.step === 0 || node.more) && (node.step > 0 || others.length < MOST_OPENED) && (
          <Link className="button button-primary" href={addressOf({ ...asked, opened: [...others, { id: node.id, step: node.step + 1 }] })} prefetch={false} scroll={false}>
            <Opening>{node.step === 0 ? "Ouvrir ses liens" : "Montrer plus de liens"}</Opening>
          </Link>
        )}
        {node.step > 0 && node.id !== asked.from && <Link className="button" href={addressOf({ ...asked, opened: others })} prefetch={false} scroll={false}><Opening>Replier</Opening></Link>}
        <Link className="text-link" href={pathOf(node)} prefetch={false}>Voir la fiche</Link>
        {node.id !== asked.from && <Link className="text-link" href={addressOf({ ...asked, from: node.id, opened: [{ id: node.id, step: 1 }], to: "" })} prefetch={false}>Repartir d’ici</Link>}
      </div>
      {node.step === 0 && others.length >= MOST_OPENED && <p className="note">{MOST_OPENED} fiches sont déjà ouvertes. Repliez-en une, ou repartez d’ici.</p>}
      <h3>{ties.length} fiche{ties.length > 1 && "s"} reliée{ties.length > 1 && "s"} dans ce graphe</h3>
      <ul className="hierarchy">
        {ties.map(({ edge, id, name, doubts }) => (
          <li key={edge.key}>
            <button className="text-link" type="button" onClick={() => choose(id)}>{name}</button>
            {edge.links.map((link) => <LinkLine link={link} names={`${node.name} et ${name}`} kind why={false} key={link.kind} />)}
            {doubts.length > 0 && <details className="why"><summary>Pourquoi probable ?</summary><Doubts doubts={doubts} /></details>}
          </li>
        ))}
      </ul>
    </aside>
  );
}

export function Explorer({ graph, asked }: { graph: Graph; asked: Asked }) {
  const canvas = useRef<SVGSVGElement>(null);
  const layout = useRef<Simulated>(null);
  const fingers = useRef(new Map<number, { x: number; y: number }>());
  const dragged = useRef<{ id: string; moved: boolean } | null>(null);
  const [size, setSize] = useState({ width: 0, height: 0 });
  const [places, setPlaces] = useState<Map<string, Place>>(new Map());
  const [moved, setMoved] = useState<View | null>(null);
  const [chosen, setChosen] = useState(asked.from);
  const [over, setOver] = useState<string | null>(null);

  const nodes = useMemo(() => new Map(graph.nodes.map((node) => [node.id, node])), [graph]);
  const selected = nodes.get(chosen) ?? nodes.get(asked.from)!;
  const near = useMemo(() => {
    const id = over ?? selected.id;
    return new Set([id, ...graph.edges.flatMap((edge) => otherEnd(edge, id) ?? [])]);
  }, [graph, over, selected]);
  const view = moved ?? first(places, size, selected.id);

  useEffect(() => {
    const observer = new ResizeObserver(([{ contentRect: { width, height } }]) => setSize({ width, height }));
    observer.observe(canvas.current!);
    return () => observer.disconnect();
  }, []);

  // Une fiche déjà là garde sa place quand le graphe grandit.
  useEffect(() => {
    const still = matchMedia("(prefers-reduced-motion: reduce)").matches;
    const running = arrange(graph, layout.current, still, setPlaces);
    layout.current = running;
    return () => { running.stop(); };
  }, [graph]);

  const zoom = (by: number, at?: Place) => setMoved((before) => zoomed(before ?? first(places, size, selected.id), size, by, at));

  // Un pincement, ou la molette avec Ctrl. La molette seule fait défiler la page.
  useEffect(() => {
    const element = canvas.current!;
    const wheel = (event: WheelEvent) => {
      if (!event.ctrlKey && !event.metaKey) return;
      event.preventDefault();
      const box = element.getBoundingClientRect();
      const at = { x: event.clientX - box.left, y: event.clientY - box.top };
      setMoved((before) => zoomed(before ?? first(places, size, selected.id), size, Math.exp(-event.deltaY / 300), at));
    };
    element.addEventListener("wheel", wheel, { passive: false });
    return () => element.removeEventListener("wheel", wheel);
  }, [places, size, selected.id]);

  const press = (event: PointerEvent, id?: string) => {
    canvas.current!.setPointerCapture(event.pointerId);
    fingers.current.set(event.pointerId, { x: event.clientX, y: event.clientY });
    // Un second doigt interrompt le déplacement d'une fiche : elle est rendue au graphe.
    if (dragged.current?.moved) layout.current?.release(dragged.current.id);
    dragged.current = id && fingers.current.size === 1 ? { id, moved: false } : null;
    if (id) event.stopPropagation();
  };
  const move = (event: PointerEvent) => {
    const before = fingers.current.get(event.pointerId);
    if (!before) return;
    const [dx, dy] = [event.clientX - before.x, event.clientY - before.y];
    const other = [...fingers.current].find(([key]) => key !== event.pointerId)?.[1];
    if (dragged.current) {
      if (!dragged.current.moved && Math.hypot(dx, dy) < 5) return;
      dragged.current.moved = true;
      layout.current?.pull(dragged.current.id, dx / view.k, dy / view.k);
    } else if (other) {
      const box = canvas.current!.getBoundingClientRect();
      zoom(Math.hypot(event.clientX - other.x, event.clientY - other.y) / (Math.hypot(before.x - other.x, before.y - other.y) || 1),
        { x: (event.clientX + other.x) / 2 - box.left, y: (event.clientY + other.y) / 2 - box.top });
    } else setMoved({ ...view, x: view.x - dx / view.k, y: view.y - dy / view.k });
    fingers.current.set(event.pointerId, { x: event.clientX, y: event.clientY });
  };
  const release = (event: PointerEvent) => {
    fingers.current.delete(event.pointerId);
    const held = dragged.current;
    dragged.current = null;
    if (!held) return;
    if (held.moved) layout.current?.release(held.id);
    else if (event.type === "pointerup") setChosen(held.id);
  };

  // Les flèches vont à la fiche la plus proche dans leur direction. Une seule fiche est dans l'ordre de la touche Tabulation.
  const steer = (event: KeyboardEvent, id: string) => {
    if (event.key === "Enter" || event.key === " ") {
      event.preventDefault();
      setChosen(id);
      return;
    }
    const [dx, dy] = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.key] ?? [0, 0];
    const here = places.get(id);
    if (!here || (dx === 0 && dy === 0)) return;
    event.preventDefault();
    const next = [...places].flatMap(([key, { x, y }]) => {
      const ahead = (x - here.x) * dx + (y - here.y) * dy;
      const aside = Math.abs((x - here.x) * dy) + Math.abs((y - here.y) * dx);
      return key !== id && ahead > 0 ? [{ key, cost: ahead + 2 * aside }] : [];
    }).sort((a, b) => a.cost - b.cost)[0];
    if (!next) return;
    setChosen(next.key);
    canvas.current!.querySelector<SVGGElement>(`[data-id="${next.key}"]`)?.focus();
  };

  const radiusOf = (node: GraphNode) => (node.id === asked.from ? 24 : node.step > 0 ? 20 : 14);
  const named = graph.nodes.filter((node) => view.k >= NAMED || node.step > 0 || node.id === selected.id || node.id === over);

  return (
    <div className="explorer">
      <div className="explorer-stage">
        <svg ref={canvas} role="group" aria-label={`Graphe de ${graph.nodes.length} fiches. Les flèches du clavier passent d’une fiche à l’autre.`}
          onPointerDown={(event) => press(event)} onPointerMove={move} onPointerUp={release} onPointerCancel={release}>
          <g transform={`translate(${size.width / 2} ${size.height / 2}) scale(${view.k}) translate(${-view.x} ${-view.y})`}>
            {graph.edges.map((edge) => {
              const [a, b] = [places.get(edge.from), places.get(edge.to)];
              const focus = over ?? selected.id;
              const kind = [edge.route && "route", edge.links.every(({ level }) => level === "probable") && "unsure", otherEnd(edge, focus) && "near"].filter(Boolean).join(" ");
              return a && b && <line className={`edge ${kind}`} x1={a.x} y1={a.y} x2={b.x} y2={b.y} key={edge.key} />;
            })}
            {graph.nodes.map((node) => {
              const place = places.get(node.id);
              if (!place) return null;
              const radius = radiusOf(node);
              const Icon = node.kind === "personne" ? UserRound : Building2;
              return (
                <g className={`node ${node.kind} ${node.step > 0 ? "open" : ""} ${node.id === selected.id ? "chosen" : ""} ${near.has(node.id) ? "" : "far"}`}
                  transform={`translate(${place.x} ${place.y})`} role="button" tabIndex={node.id === selected.id ? 0 : -1} data-id={node.id} aria-pressed={node.id === selected.id}
                  aria-label={`${node.name}, ${node.kind}${node.step > 0 ? ", liens ouverts" : ""}`} key={node.id}
                  onPointerDown={(event) => press(event, node.id)} onPointerEnter={() => setOver(node.id)} onPointerLeave={() => setOver(null)} onKeyDown={(event) => steer(event, node.id)}>
                  <title>{node.name}</title>
                  <circle className="target" r={Math.max(24, 18 / view.k)} />
                  {node.kind === "personne" ? <circle className="mark" r={radius} /> : <rect className="mark" x={-radius} y={-radius} width={2 * radius} height={2 * radius} rx={radius / 3} />}
                  <Icon x={-radius * 0.55} y={-radius * 0.55} width={radius * 1.1} height={radius * 1.1} aria-hidden="true" />
                </g>
              );
            })}
            {/* Les noms abrégés, au-dessus de tout. Le nom entier est déjà celui du bouton. */}
            <g className="names" aria-hidden="true">
              {named.map((node) => {
                const place = places.get(node.id);
                const scale = Math.min(1, view.k);
                return place && (
                  <text className={near.has(node.id) ? "" : "far"} x={place.x} y={place.y + radiusOf(node) + 14 / scale} style={{ fontSize: 12 / scale }} key={node.id}>
                    {shorten(node.name, size.width < SMALL ? SHORTEST : LONGEST)}
                  </text>
                );
              })}
            </g>
          </g>
        </svg>
        <div className="explorer-tools" role="group" aria-label="Vue du graphe">
          <button type="button" onClick={() => zoom(1.3)} aria-label="Agrandir"><Plus size={18} aria-hidden="true" /></button>
          <button type="button" onClick={() => zoom(1 / 1.3)} aria-label="Réduire"><Minus size={18} aria-hidden="true" /></button>
          <button type="button" onClick={() => setMoved(fit(places, size))} aria-label="Tout voir"><Maximize size={17} aria-hidden="true" /></button>
        </div>
        <ul className="explorer-legend" aria-label="Légende">
          <li><i className="personne" /> Personne</li><li><i className="organisme" /> Organisme</li><li><i className="sure" /> Lien établi</li><li><i className="unsure" /> Lien probable</li>
          {graph.edges.some(({ route }) => route) && <li><i className="route" /> Chemin</li>}
        </ul>
      </div>
      <Detail graph={graph} node={selected} asked={asked} choose={setChosen} />
    </div>
  );
}
