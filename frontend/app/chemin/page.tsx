import Link from "next/link";
import { notFound } from "next/navigation";
import { FileText, Route } from "lucide-react";
import { EpisodeRows } from "@/components/episodes";
import { Results } from "@/components/results";
import { capital, isId, pathOf, readCore, showDate, showDay, type Found, type Node, type Path } from "@/lib/core";

type Props = { searchParams: Promise<Record<string, string | string[] | undefined>> };

const LIMIT = 10;

async function read({ searchParams }: Props) {
  const query = await searchParams;
  const text = (key: string) => (typeof query[key] === "string" ? query[key].trim() : "");
  const [from, to, q] = [text("de"), text("a"), text("q").slice(0, 300)];
  if (!isId(from) || (to && !isId(to))) notFound();
  // Sans arrivée, la page connaît déjà le départ et demande l'autre fiche.
  const year = (key: string) => (/^\d{4}$/.test(text(key)) ? text(key) : "");
  const [since, until] = [year("depuis"), year("jusqua")];
  // Tout décocher n'envoie aucun type : le repère du formulaire le distingue d'une page sans filtre.
  const kinds = [query.type ?? (query.filtre ? "" : [])].flat();
  // Les filtres suivent le visiteur quand il change de fiche.
  const filters = [...(since ? [["depuis", since]] : []), ...(until ? [["jusqua", until]] : []), ...kinds.map((kind) => ["type", kind])];
  const path = await readCore<Path>(`chemin?${new URLSearchParams([["de", from], ["a", to || from], ...filters])}`);
  if (!path) notFound();
  return { path, chosen: Boolean(to) && path.from.id !== path.to.id, q, since, until, filters };
}

export async function generateMetadata(props: Props) {
  const { path, chosen } = await read(props);
  return { title: chosen ? `Chemin de ${path.from.name} à ${path.to.name}` : `Chemin depuis ${path.from.name}`, robots: { index: false } };
}

const Name = ({ node }: { node: Node }) => <Link className="text-link" href={pathOf(node)} prefetch={false}>{node.name}</Link>;

function Tie({ step, tie }: { step: Path["steps"][number]; tie: Path["steps"][number]["ties"][number] }) {
  // Un service dépend du suivant. Un organisme remplacé précède celui qui le remplace.
  const replaced = tie.kind === "succession";
  const [first, second] = tie.upward !== replaced ? [step.from, step.to] : [step.to, step.from];
  return (
    <li>
      <strong>{first.name}</strong> {replaced ? "a été remplacé par" : "dépend de"} <strong>{second.name}</strong>
      <p className="note">{tie.on ? `Le ${showDay(tie.on)}` : tie.seenOn ? `Attesté au ${showDay(tie.seenOn)}` : "Date non publiée"}</p>
      <p className="proof-links"><FileText size={15} aria-hidden="true" /><Link className="text-link" href={`/preuves/${tie.proof}`} prefetch={false}>Pièce<span className="visually-hidden"> : {first.name} et {second.name}</span></Link></p>
    </li>
  );
}

function Shared({ step, shared }: { step: Path["steps"][number]; shared: Path["steps"][number]["shared"][number] }) {
  const years = [...new Set([shared.first, shared.last].filter(Boolean))].join(" à ");
  const more = shared.total - shared.activities.length;
  return (
    <section>
      <h3>{capital(shared.kind)}{shared.total > 1 && ` : ${shared.total.toLocaleString("fr-FR")} en commun`}{years && shared.total > 1 && `, ${years}`}</h3>
      {shared.level === "probable" && <p className="doubt"><strong>Lien probable.</strong> Le rattachement d’une des deux fiches n’est pas certain.</p>}
      <ul className="hierarchy">
        {shared.activities.map((activity) => (
          <li key={activity.id}>
            <strong>{capital(activity.title)}</strong>
            <p className="note">{activity.date ? capital(showDate(activity.date)) : "Date non publiée"}</p>
            {activity.fromRoles.length > 0 && <p>{step.from.name} : {activity.fromRoles.join(", ")}</p>}
            {activity.toRoles.length > 0 && <p>{step.to.name} : {activity.toRoles.join(", ")}</p>}
            <p className="proof-links"><FileText size={15} aria-hidden="true" /><Link className="text-link" href={`/preuves/${activity.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {activity.title}</span></Link></p>
          </li>
        ))}
      </ul>
      {more > 0 && <p className="note">Et {more.toLocaleString("fr-FR")} autre{more > 1 && "s"}.</p>}
    </section>
  );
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
        <form className="graph-filters list-filters" action="/chemin" method="get" aria-label="Filtrer le chemin">
          <input type="hidden" name="de" value={from.id} />
          <input type="hidden" name="a" value={to.id} />
          <input type="hidden" name="filtre" value="1" />
          <label>De<input name="depuis" type="number" min={1950} max={2100} placeholder="2019" defaultValue={since} /></label>
          <label>À<input name="jusqua" type="number" min={1950} max={2100} placeholder="2026" defaultValue={until} /></label>
          <button className="button button-primary" type="submit">Filtrer</button>
          <details className="kinds">
            <summary>Types de lien</summary>
            <fieldset>
              <legend className="visually-hidden">Types de lien</legend>
              {path.kinds.map(({ kind, chosen }) => <label key={kind}><input type="checkbox" name="type" value={kind} defaultChecked={chosen} />{capital(kind)}</label>)}
            </fieldset>
          </details>
        </form>
      )}
      {chosen && (since || until) && <p className="note">Seuls comptent les liens dont une date ou une pièce atteste qu’ils existaient pendant ces années. Un lien sans date est écarté.</p>}
      {chosen && steps.length === 0 && <p className="empty">Aucun chemin en quatre liens au plus entre ces deux fiches{filters.length > 0 && ", avec ces filtres"}.</p>}
      {chosen && steps.length > 0 && (
        <ol className="path">
          {steps.map((step) => (
            <li key={step.to.id}>
              <h2><Name node={step.from} /> et <Name node={step.to} /></h2>
              {step.episodes.length > 0 && <EpisodeRows episodes={step.episodes} people />}
              {step.total > step.episodes.length && <p className="note">Et {step.total - step.episodes.length} autre{step.total - step.episodes.length > 1 && "s"} sur la fiche.</p>}
              {step.ties.length > 0 && <ul className="hierarchy">{step.ties.map((tie) => <Tie step={step} tie={tie} key={tie.proof + tie.upward} />)}</ul>}
              {step.shared.map((shared) => <Shared step={step} shared={shared} key={shared.kind} />)}
            </li>
          ))}
        </ol>
      )}
    </div>
  );
}
