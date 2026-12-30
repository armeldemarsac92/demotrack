import Link from "next/link";
import { FileText } from "lucide-react";
import { Doubts } from "@/components/doubts";
import { EpisodeRows } from "@/components/episodes";
import { capital, pathOf, showDate, showDay, type LinkBy, type Node, type Path } from "@/lib/core";

export const Name = ({ node }: { node: Node }) => <Link className="text-link" href={pathOf(node)} prefetch={false}>{node.name}</Link>;

// Une période et des types de lien.
export function LinkFilters({ action, label, hidden = {}, since, until, kinds }: { action: string; label: string; hidden?: Record<string, string>; since: string; until: string; kinds: Path["kinds"] }) {
  return (
    <form className="graph-filters list-filters" action={action} method="get" aria-label={label}>
      {Object.entries(hidden).map(([name, value]) => <input type="hidden" name={name} value={value} key={name} />)}
          <input type="hidden" name="filtre" value="1" />
      <label>De<input name="depuis" type="number" min={1950} max={2100} placeholder="2019" defaultValue={since} /></label>
      <label>À<input name="jusqua" type="number" min={1950} max={2100} placeholder="2026" defaultValue={until} /></label>
      <button className="button button-primary" type="submit">Filtrer</button>
      <details className="kinds">
        <summary>Types de lien</summary>
        <fieldset>
          <legend className="visually-hidden">Types de lien</legend>
          {kinds.map(({ kind, chosen }) => <label key={kind}><input type="checkbox" name="type" value={kind} defaultChecked={chosen} />{capital(kind)}</label>)}
        </fieldset>
      </details>
    </form>
  );
}

export const PeriodNote = ({ since, until }: { since: string; until: string }) => (since || until) && <p className="note">Seuls comptent les liens dont une date ou une pièce atteste qu’ils existaient pendant ces années. Un lien sans date est écarté.</p>;

// Le nombre, les années et la pièce d'un lien.
export function LinkLine({ link, names, kind = false, unit = "lien", why = true }: { link: LinkBy; names: string; kind?: boolean; unit?: string; why?: boolean }) {
  const years = link.first ? (link.first === link.last ? `${link.first}` : `${link.first} à ${link.last}`) : "sans date";
  return (
    <>
      <p className="link-line">
        {kind && `${capital(link.kind)} : `}{link.total.toLocaleString("fr-FR")} {unit}{link.total > 1 && "s"}, {years}{link.level === "probable" && <>, <strong>probable</strong></>}
        {" "}<Link className="text-link" href={`/preuves/${link.proof}`} prefetch={false}>Pièce<span className="visually-hidden"> : {names}, {link.kind}</span></Link>
      </p>
      {why && <Doubts doubts={link.doubts} />}
    </>
  );
}

function Tie({ step, tie }: { step: Path["steps"][number]; tie: Path["steps"][number]["ties"][number] }) {
  // Un service dépend du suivant. Un organisme remplacé précède celui qui le remplace.
  const replaced = tie.kind === "succession" || tie.kind === "remplacement";
  // Un texte d’organisation ne dit pas toujours quand il prend effet : sa date est alors celle de sa publication.
  const when = tie.kind === "remplacement" || tie.kind === "rattachement par texte" ? "Publication ou effet le" : "Le";
  const [first, second] = tie.upward !== replaced ? [step.from, step.to] : [step.to, step.from];
  return (
    <li>
      <strong>{first.name}</strong> {replaced ? "a été remplacé par" : "dépend de"} <strong>{second.name}</strong>
      <p className="note">{tie.on ? `${when} ${showDay(tie.on)}` : tie.seenOn ? `Attesté au ${showDay(tie.seenOn)}` : "Date non publiée"}{tie.doubts.length > 0 && <>, <strong>probable</strong></>}</p>
      <Doubts doubts={tie.doubts} />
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
      {shared.level === "probable" && <><p className="doubt"><strong>Lien probable.</strong></p><Doubts doubts={shared.doubts} /></>}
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

// Tout ce qui relie directement deux fiches.
export function Direct({ step }: { step: Path["steps"][number] }) {
  return (
    <>
      {step.episodes.length > 0 && <EpisodeRows episodes={step.episodes} people />}
      {step.total > step.episodes.length && <p className="note">Et {step.total - step.episodes.length} autre{step.total - step.episodes.length > 1 && "s"} sur la fiche.</p>}
      {step.ties.length > 0 && <ul className="hierarchy">{step.ties.map((tie) => <Tie step={step} tie={tie} key={tie.proof + tie.upward} />)}</ul>}
      {step.shared.map((shared) => <Shared step={step} shared={shared} key={shared.kind} />)}
    </>
  );
}
