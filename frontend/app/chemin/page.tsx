import Link from "next/link";
import { notFound } from "next/navigation";
import { Route } from "lucide-react";
import { Direct, LinkFilters, Name, PeriodNote } from "@/components/links";
import { Results } from "@/components/results";
import { isId, readCore, type Found, type Path } from "@/lib/core";
import { readLimits, textOf } from "@/lib/links";

type Props = { searchParams: Promise<Record<string, string | string[] | undefined>> };

const LIMIT = 10;

async function read({ searchParams }: Props) {
  const query = await searchParams;
  const text = (key: string) => textOf(query[key]);
  const [from, to, q] = [text("de"), text("a"), text("q").slice(0, 300)];
  if (!isId(from) || (to && !isId(to))) notFound();
  // Sans arrivée, la page connaît déjà le départ et demande l'autre fiche.
  // Les filtres suivent le visiteur quand il change de fiche.
  const { since, until, filters } = readLimits(query);
  const path = await readCore<Path>(`chemin?${new URLSearchParams([["de", from], ["a", to || from], ...filters])}`);
  if (!path) notFound();
  return { path, chosen: Boolean(to) && path.from.id !== path.to.id, q, since, until, filters };
}

export async function generateMetadata(props: Props) {
  const { path, chosen } = await read(props);
  return { title: chosen ? `Chemin de ${path.from.name} à ${path.to.name}` : `Chemin depuis ${path.from.name}`, robots: { index: false } };
}

export default async function PathPage(props: Props) {
  const { path, chosen, q, since, until, filters } = await read(props);
  const { from, to, steps } = path;
  const found = q && !chosen ? await readCore<Found[]>(`recherche?${new URLSearchParams({ q, limite: String(LIMIT) })}`) : null;
  const others = found?.filter((item) => item.id !== from.id);

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Route size={18} aria-hidden="true" /> Chemin entre deux fiches</div>
        <h1>{chosen ? `De ${from.name} à ${to.name}` : `Depuis ${from.name}`}</h1>
        <p>Le plus court chemin, en quatre liens au plus. Une fiche reliée à plus de 200 autres par un même type de lien, comme un ministère à ses agents, ne sert pas d’étape par ce type. Une activité qui réunit plus de 20 fiches, comme la plupart des scrutins, ne compte pas. Les participations financières ne comptent pas, sauf si vous les cochez. Un lien ne prouve pas que deux personnes se connaissent.</p>
      </header>
      <form className="search-form" action="/chemin" method="get" role="search">
        <input type="hidden" name="de" value={from.id} />
        {filters.map(([name, value]) => <input type="hidden" name={name} value={value} key={name + value} />)}
        <label className="visually-hidden" htmlFor="other">Chercher l’autre fiche</label>
        <div className="search-field"><input id="other" type="search" name="q" defaultValue={q} maxLength={300} required placeholder={chosen ? "Une autre personne, un autre organisme…" : "Une personne ou un organisme…"} /></div>
        <button className="button button-primary" type="submit">Chercher</button>
      </form>
      {others && (
        <section className="search-results" aria-label="Résultats">
          {others.length === 0 ? <p className="empty">Aucun résultat.</p> : <Results results={others} href={(item) => `/chemin?${new URLSearchParams([["de", from.id], ["a", item.id], ...filters])}`} />}
        </section>
      )}
      {chosen && (
        <LinkFilters action="/chemin" label="Filtrer le chemin" hidden={{ de: from.id, a: to.id }} since={since} until={until} kinds={path.kinds} />
      )}
      {chosen && <PeriodNote since={since} until={until} />}
      {chosen && [from, to].every((node) => node.kind !== "activité") && <p><Link className="text-link" href={`/liens/${from.id}/${to.id}?${new URLSearchParams(filters)}`} prefetch={false}>Voir ce que ces deux fiches ont en commun</Link></p>}
      {chosen && steps.length === 0 && <p className="empty">Aucun chemin en quatre liens au plus entre ces deux fiches{filters.length > 0 && ", avec ces filtres"}.</p>}
      {chosen && steps.length > 0 && (
        <ol className="path">
          {steps.map((step) => (
            <li key={step.to.id}>
              <h2><Name node={step.from} /> et <Name node={step.to} /></h2>
              <Direct step={step} />
            </li>
          ))}
        </ol>
      )}
    </div>
  );
}
