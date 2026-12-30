import type { Flows } from "@/lib/core";

type End = Flows["offices"][number];
type Side = { end: End; y: number; height: number };

const [WIDTH, LABEL, GAP, NODE] = [1000, 300, 12, 14];
const SCALE = 300;

function stack(ends: End[], sizes: Map<string, number>, unit: number): Side[] {
  let y = 0;
  return ends.flatMap((end) => {
    const height = Math.max(16, (sizes.get(end.key) ?? 0) * unit);
    y += height + GAP;
    return sizes.has(end.key) ? [{ end, y: y - height - GAP, height }] : [];
  });
}

// Des types de fonction vers les organismes, ou l'inverse. Chaque trait, chaque nom et chaque nombre mène à la liste filtrée, de même total.
export function FlowDiagram({ flows: { offices, organizations, links }, names, toPublic, href }: { flows: Flows; names: Record<string, string>; toPublic: boolean; href: (office: string, organization: string) => string }) {
  if (links.length === 0) return null;
  const sum = (key: "office" | "organization") => links.reduce((sizes, link) => sizes.set(link[key], (sizes.get(link[key]) ?? 0) + link.total), new Map<string, number>());
  const unit = SCALE / links.reduce((total, link) => total + link.total, 0);
  const [left, right] = [stack(offices, sum("office"), unit), stack(organizations, sum("organization"), unit)];
  const height = Math.max(...[...left, ...right].map((side) => side.y + side.height));
  const [x1, x2] = toPublic ? [WIDTH - LABEL, LABEL] : [LABEL, WIDTH - LABEL];
  const used = new Map<string, number>();
  const take = (sides: Side[], key: string, thick: number) => {
    const { y, height: room } = sides.find((side) => side.end.key === key)!;
    const before = used.get(key) ?? 0;
    used.set(key, before + thick);
    return y + before + (room - Math.max(room, thick)) / 2 + thick / 2;
  };
  const ordered = left.flatMap(({ end }) => right.flatMap(({ end: other }) => links.filter((link) => link.office === end.key && link.organization === other.key)));
  const nameOf = (end: End) => names[end.key] ?? end.name;
  const node = ({ end, y, height: size }: Side, x: number, link: string) => {
    const before = x < WIDTH / 2;
    const name = nameOf(end);
    return (
      <a href={link} aria-label={`${name} : ${end.total.toLocaleString("fr-FR")}`} key={end.key}>
        <title>{name}</title>
        <rect className="flow-hit" x={before ? 0 : x} y={y - GAP / 2} width={LABEL} height={size + GAP} />
        <rect className="flow-node" x={before ? x - NODE : x} y={y} width={NODE} height={size} rx={3} />
        <text x={before ? x - NODE - 10 : x + NODE + 10} y={y + size / 2 + 5} textAnchor={before ? "end" : "start"} aria-hidden="true">{name.length > 30 ? `${name.slice(0, 29).trimEnd()}…` : name} · {end.total.toLocaleString("fr-FR")}</text>
      </a>
    );
  };
  return (
    <section className="flows" aria-label="Diagramme des passages">
      <div className="flows-stage">
        <svg viewBox={`-4 -8 ${WIDTH + 8} ${height + 16}`} role="group" aria-label="Types de fonction publique et organismes">
          {ordered.map((link) => {
            const thick = Math.max(1.5, link.total * unit);
            const [a, b] = [take(left, link.office, thick), take(right, link.organization, thick)];
            const label = `${names[link.office]} et ${organizations.find(({ key }) => key === link.organization)!.name} : ${link.total.toLocaleString("fr-FR")}`;
            return (
              <a href={href(link.office, link.organization)} aria-label={label} key={link.office + link.organization}>
                <title>{label}</title>
                <path className="flow" d={`M${x1} ${a}C${WIDTH / 2} ${a} ${WIDTH / 2} ${b} ${x2} ${b}`} strokeWidth={thick} />
              </a>
            );
          })}
          {left.map((side) => node(side, x1, href(side.end.key, "")))}
          {right.map((side) => node(side, x2, href("", side.end.key)))}
        </svg>
      </div>
      {/* Sur un petit écran, des barres au lieu des traits. */}
      <div className="flows-list">
        {[offices, organizations].map((ends, side) => (
          <ol aria-label={side ? "Organismes" : "Types de fonction publique"} key={side}>
            {ends.map((end) => (
              <li key={end.key}>
                <a href={side ? href("", end.key) : href(end.key, "")}>
                  <span>{nameOf(end)}<span className="visually-hidden"> : </span></span><b>{end.total.toLocaleString("fr-FR")}</b><i style={{ width: `${(100 * end.total) / Math.max(...ends.map(({ total }) => total))}%` }} />
                </a>
              </li>
            ))}
          </ol>
        ))}
      </div>
      <p className="note">Les {organizations.length} organismes les plus fréquents. Un clic filtre la liste. À gauche, le nombre compte tous les passages, et la barre seulement ceux vers ces organismes. Qui a eu deux types de fonction compte dans chacun.</p>
    </section>
  );
}
