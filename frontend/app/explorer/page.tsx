import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { Compass } from "lucide-react";
import { Explorer } from "@/components/explorer";
import { LinkFilters, LinkLine, Name, PeriodNote } from "@/components/links";
import { Results } from "@/components/results";
import { isId, readCore, type Found, type Links, type Path } from "@/lib/core";
import { addressOf, buildGraph, families, MOST_OPENED, otherEnd, type Asked } from "@/lib/graph";
import { readLimits, textOf } from "@/lib/links";

type Props = { searchParams: Promise<Record<string, string | string[] | undefined>> };

const LIMIT = 8;
const EXAMPLES = ["Présidence de la République", "Sénat", "Cour des comptes", "Conseil d’État", "Caisse des dépôts"];

async function read({ searchParams }: Props) {
  const query = await searchParams;
  const { since, until, filters } = readLimits(query);
  const [from, to, q, wanted] = [textOf(query.de), textOf(query.vers), textOf(query.q).slice(0, 300), textOf(query.famille)];
  const family = families.find(({ key }) => key === wanted);
  if ((from && !isId(from)) || (to && !isId(to))) notFound();
  const others = textOf(query.ouvert).split(",").map((part) => part.split(".")).filter(([id]) => isId(id))
    .map(([id, step]) => ({ id, step: Math.min(9, Math.max(1, Number(step) || 1)) }));
  const opened = [...(others.some(({ id }) => id === from) ? [] : [{ id: from, step: 1 }]), ...others].slice(0, MOST_OPENED);
  const asked: Asked = { from, opened, to, family: family?.key ?? "", filters };
  return { asked, q, since, until, sent: [...filters, ...(filters.some(([name]) => name === "type") ? [] : family?.kinds.map((kind) => ["type", kind]) ?? [])] };
}

export const metadata = { title: "Explorer", description: "Un graphe des personnes et des organismes, à ouvrir de fiche en fiche.", robots: { index: false } };

export default async function ExplorerPage(props: Props) {
  const { asked, q, since, until, sent } = await read(props);
  const [found, path, ...cards] = await Promise.all([
    q ? readCore<Found[]>(`recherche?${new URLSearchParams({ q, limite: String(LIMIT) })}`) : null,
    asked.from && asked.to ? readCore<Path>(`chemin?${new URLSearchParams([["de", asked.from], ["a", asked.to], ...sent])}`) : null,
    ...(asked.from ? asked.opened : []).map(({ id }) => readCore<Links>(`liens/${id}?${new URLSearchParams(sent)}`)),
  ]);
  const start = cards[asked.opened.findIndex(({ id }) => id === asked.from)];
  if (asked.from && !start) notFound();
  const opened = asked.opened.flatMap(({ step }, i) => (cards[i] ? [{ links: cards[i], step }] : []));
  // Une ancienne adresse mène aux fiches actuelles, comme sur les autres pages.
  const current = { ...asked, from: start?.card.id ?? "", opened: opened.map(({ links, step }) => ({ id: links.card.id, step })), to: path?.to.id ?? "" };
  if (start && !q && addressOf(current) !== addressOf(asked)) redirect(addressOf(current));
  const graph = buildGraph(opened, path);
  const names = new Map(graph.nodes.map((node) => [node.id, node]));
  const ids = new Set(opened.map(({ links: { card } }) => card.id));
  const further = graph.edges.filter(({ from, to }) => !ids.has(from) && !ids.has(to));
  const others = found?.filter(({ id }) => id !== asked.from);

  return (
    <div className="frame explorer-page">
      <header className="explorer-heading">
        <div>
          <div className="overline"><Compass size={18} aria-hidden="true" /> Explorer</div>
          <h1>{start ? start.card.name : "Suivre les liens"}</h1>
          <p>{start ? "Ouvrez une fiche pour voir ses propres liens. Un lien ne prouve pas que deux personnes se connaissent." : "Choisissez une personne ou un organisme. Ses liens s’ouvrent dans un graphe, et chacun mène à sa pièce."}</p>
        </div>
        <form className="search-form" action="/explorer" method="get" role="search">
          {start && [...new URLSearchParams(addressOf({ ...asked, to: "" }).split("?")[1])].map(([name, value]) => <input type="hidden" name={name} value={value} key={name + value} />)}
          <label className="visually-hidden" htmlFor="explorer-query">{start ? "Relier à une autre fiche" : "Chercher une fiche de départ"}</label>
          <div className="search-field"><input id="explorer-query" type="search" name="q" defaultValue={q} maxLength={300} required placeholder={start ? "Relier à une autre fiche…" : "Une personne ou un organisme…"} /></div>
          <button className="button button-primary" type="submit">Chercher</button>
        </form>
      </header>
      {others && (
        <section className="search-results" aria-label="Résultats">
          {others.length === 0 ? <p className="empty">Aucun résultat.</p>
            : <Results results={others} href={(item) => addressOf(start ? { ...asked, to: item.id } : { ...asked, from: item.id, opened: [] })} />}
        </section>
      )}
      {!start && !q && (
        <section className="explorer-examples" aria-label="Exemples">
          <h2>Par exemple</h2>
          <ul>{EXAMPLES.map((name) => <li key={name}><Link href={`/explorer?${new URLSearchParams({ q: name })}`} prefetch={false}>{name}</Link></li>)}</ul>
        </section>
      )}
      {start && (
        <>
          <nav className="families" aria-label="Familles de liens">
            {[{ key: "", name: "Tous les liens" }, ...families].map(({ key, name }) => (
              <Link href={addressOf({ ...asked, family: key, filters: asked.filters.filter(([filter]) => filter !== "type") })} aria-current={asked.family === key && !asked.filters.some(([filter]) => filter === "type") ? "true" : undefined}
                prefetch={false} scroll={false} key={key}>{name}</Link>
            ))}
          </nav>
          {path && path.steps.length === 0 && path.from.id !== path.to.id && <p className="empty">Aucun chemin en quatre liens au plus vers {path.to.name}{sent.length > 0 && ", avec ces filtres"}.</p>}
          <Explorer graph={graph} asked={asked} />
          <details className="more">
            <summary>Choisir les années et les types de lien</summary>
            <LinkFilters action="/explorer" label="Filtrer le graphe" since={since} until={until} kinds={start.kinds}
              hidden={Object.fromEntries(new URLSearchParams(addressOf({ ...asked, family: "", filters: [] }).split("?")[1]))} />
          </details>
          <PeriodNote since={since} until={until} />
          <details className="more">
            <summary>Le même graphe, en liste</summary>
            {opened.map(({ links: { card } }) => (
              <section className="linked" aria-label={card.name} key={card.id}>
                <h2><Name node={card} /></h2>
                <ul className="hierarchy">
                  {graph.edges.flatMap((edge) => {
                    const other = names.get(otherEnd(edge, card.id) ?? "");
                    return other ? [<li key={edge.key}><Name node={other} />{edge.links.map((link) => <LinkLine link={link} names={other.name} kind key={link.kind} />)}</li>] : [];
                  })}
                </ul>
                <p><Link className="text-link" href={`/liens/${card.id}`} prefetch={false}>Toutes les fiches reliées à {card.name}</Link></p>
              </section>
            ))}
            {further.length > 0 && path && (
              <section className="linked" aria-label="Suite du chemin">
                <h2>Suite du chemin vers {path.to.name}</h2>
                <ul className="hierarchy">
                  {further.map(({ key, from, to, links }) => {
                    const [a, b] = [names.get(from)!, names.get(to)!];
                    return <li key={key}><Name node={a} /> et <Name node={b} />{links.map((link) => <LinkLine link={link} names={`${a.name} et ${b.name}`} kind key={link.kind} />)}</li>;
                  })}
                </ul>
              </section>
            )}
          </details>
        </>
      )}
    </div>
  );
}
