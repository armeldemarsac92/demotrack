import Link from "next/link";
import { notFound } from "next/navigation";
import { FileText, Route } from "lucide-react";
import { EpisodeRows } from "@/components/episodes";
import { Results } from "@/components/results";
import { isId, pathOf, readCore, showDay, type Found, type Node, type Path } from "@/lib/core";

type Props = { searchParams: Promise<Record<string, string | string[] | undefined>> };

const LIMIT = 10;

async function read({ searchParams }: Props) {
  const query = await searchParams;
  const text = (key: string) => (typeof query[key] === "string" ? query[key].trim() : "");
  const [from, to, q] = [text("de"), text("a"), text("q").slice(0, 300)];
  if (!isId(from) || (to && !isId(to))) notFound();
  // Sans arrivée, la page connaît déjà le départ et demande l'autre fiche.
  const path = await readCore<Path>(`chemin?de=${from}&a=${to || from}`);
  if (!path) notFound();
  return { path, chosen: Boolean(to) && path.from.id !== path.to.id, q };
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

export default async function PathPage(props: Props) {
  const { path, chosen, q } = await read(props);
  const { from, to, steps } = path;
  const found = q && !chosen ? await readCore<Found[]>(`recherche?${new URLSearchParams({ q, limite: String(LIMIT) })}`) : null;
  const others = found?.filter((item) => item.id !== from.id);

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Route size={18} aria-hidden="true" /> Chemin entre deux fiches</div>
        <h1>{chosen ? `De ${from.name} à ${to.name}` : `Depuis ${from.name}`}</h1>
        <p>Le plus court chemin, en quatre liens au plus. Les fiches reliées à plus de 200 autres, comme un ministère ou une grande commission, ne servent pas d’étape. Les participations financières ne comptent pas. Un lien ne prouve pas que deux personnes se connaissent.</p>
      </header>
      <form className="search-form" action="/chemin" method="get" role="search">
        <input type="hidden" name="de" value={from.id} />
        <label className="visually-hidden" htmlFor="other">Chercher l’autre fiche</label>
        <div className="search-field"><input id="other" type="search" name="q" defaultValue={q} maxLength={300} required placeholder={chosen ? "Une autre personne, un autre organisme…" : "Une personne ou un organisme…"} /></div>
        <button className="button button-primary" type="submit">Chercher</button>
      </form>
      {others && (
        <section className="search-results" aria-label="Résultats">
          {others.length === 0 ? <p className="empty">Aucun résultat.</p> : <Results results={others} href={(item) => `/chemin?de=${from.id}&a=${item.id}`} />}
        </section>
      )}
      {chosen && steps.length === 0 && <p className="empty">Aucun chemin en quatre liens au plus entre ces deux fiches.</p>}
      {chosen && steps.length > 0 && (
        <ol className="path">
          {steps.map((step) => (
            <li key={step.to.id}>
              <h2><Name node={step.from} /> et <Name node={step.to} /></h2>
              {step.episodes.length > 0 && <EpisodeRows episodes={step.episodes} people />}
              {step.total > step.episodes.length && <p className="note">Et {step.total - step.episodes.length} autre{step.total - step.episodes.length > 1 && "s"} sur la fiche.</p>}
              {step.ties.length > 0 && <ul className="hierarchy">{step.ties.map((tie) => <Tie step={step} tie={tie} key={tie.proof + tie.upward} />)}</ul>}
            </li>
          ))}
        </ol>
      )}
    </div>
  );
}
