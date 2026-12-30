import Link from "next/link";
import { EpisodeRows } from "@/components/episodes";
import { FlowDiagram } from "@/components/flows";
import { Pager } from "@/components/lists";
import { isId, readCore, type Passage, type Passages } from "@/lib/core";
import { query, readFilters } from "@/lib/person";

type Props = { searchParams: Promise<Record<string, string | string[] | undefined>> };

// Une liste de noms n'a pas à entrer dans un moteur de recherche.
export const metadata = { title: "Passages entre public et privé", robots: { index: false } };

const SIZE = 30;
const ways = [["public-prive", "Du public au privé"], ["prive-public", "Du privé au public"], ["cabinet-lobbying", "Cabinet ou Parlement, et lobbying"]] as const;
const offices = [["gouvernement", "Gouvernement"], ["cabinet", "Cabinet"], ["mandat", "Mandat électif"], ["parlement", "Collaboration parlementaire"], ["administration", "Administration"]] as const;
const levels = [["établi", "Établis"], ["probable", "Probables"]] as const;

const doubts: Record<string, string> = {
  "fin non écrite": "la fin de la première fonction n’est pas écrite, les deux ont pu se chevaucher",
  "même période": "la fin de la première et le début de la seconde tombent le même mois ou la même année, sans que le jour soit écrit",
  personne: "le rapprochement de la personne est probable",
  organisme: "un organisme n’est reconnu que par son nom",
  secteur: "un secteur est déduit du nom de l’organisme : c’est celui d’aujourd’hui, il a pu changer",
};

function Choice({ name, label, all, options, value }: { name: string; label: string; all: string; options: readonly (readonly [string, string])[]; value: string }) {
  return <label>{label}<select name={name} defaultValue={value}><option value="">{all}</option>{options.map(([key, text]) => <option value={key} key={key}>{text}</option>)}</select></label>;
}

function delay({ before, months }: Passage) {
  if (months === null) return "Ordre inconnu : le répertoire des représentants d’intérêts ne date pas les personnes.";
  const years = Math.floor(months / 12);
  const time = months < 1 ? "moins d’un mois" : months < 24 ? `${months} mois` : `${years} ans`;
  return before.end ? `Délai entre les deux : ${time}.` : `Délai entre les deux : au plus ${time}.`;
}

export default async function PassagesPage({ searchParams }: Props) {
  const asked = await searchParams;
  const known = (key: string, options: readonly (readonly [string, string])[]) => options.find(([value]) => value === asked[key])?.[0] ?? "";
  const way = known("sens", ways) || "public-prive";
  const lobbying = way === "cabinet-lobbying";
  const types = lobbying ? offices.filter(([key]) => key === "cabinet" || key === "parlement") : offices;
  const filters = { ...readFilters(asked), sens: way, type: known("type", types), niveau: known("niveau", levels), organisme: typeof asked.organisme === "string" && isId(asked.organisme) ? asked.organisme : "" };
  const found = (await readCore<Passages>(`passages?${query({ ...filters, limite: SIZE })}`))!;
  const href = (change: Partial<typeof filters>) => `/passages?${query({ ...filters, ...change })}`;

  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <h1>Passages entre public et privé</h1>
        <p>{lobbying ? "Les personnes qui ont exercé dans un cabinet ministériel ou auprès d’un député, et comme représentant d’intérêts, d’après les pièces." : "Les personnes qui ont exercé dans un secteur puis dans l’autre, d’après les pièces."} Ce n’est pas une faute en soi : la loi l’encadre.</p>
      </header>
      <nav className="tabs" aria-label="Sens du passage">
        {ways.map(([key, label]) => <Link aria-current={key === way ? "page" : undefined} href={href({ sens: key, type: "", page: 1 })} prefetch={false} key={key}>{label}</Link>)}
      </nav>
      <form className="graph-filters list-filters" action="/passages" method="get" key={way}>
        <input type="hidden" name="sens" value={way} />
        {filters.organisme && <input type="hidden" name="organisme" value={filters.organisme} />}
        <label className="list-query">Organisme ou fonction<input type="search" name="q" defaultValue={filters.q} maxLength={300} placeholder="santé, énergie, banque…" /></label>
        <Choice name="type" label="Fonction publique" all="Toutes" options={types} value={filters.type} />
        <Choice name="niveau" label="Certitude" all="Toutes" options={levels} value={filters.niveau} />
        <label>De<input name="de" type="number" min={1950} max={2100} placeholder="2019" defaultValue={filters.de} /></label>
        <label>À<input name="a" type="number" min={1950} max={2100} placeholder="2026" defaultValue={filters.a} /></label>
        <button className="button button-primary" type="submit">Filtrer</button>
      </form>
      <FlowDiagram flows={found.flows} names={Object.fromEntries(offices)} toPublic={way === "prive-public"} href={(type, organisme) => href({ type: type || filters.type, organisme: organisme || filters.organisme, page: 1 })} />
      {(filters.type || filters.organisme) && <p><Link className="text-link" href={href({ type: "", organisme: "", page: 1 })} prefetch={false}>Tous les types et tous les organismes</Link></p>}
      <section className="narrow" aria-label="Résultats">
        <p className="note" role="status">{found.established.toLocaleString("fr-FR")} établi{found.established > 1 && "s"}, {found.probable.toLocaleString("fr-FR")} probable{found.probable > 1 && "s"}</p>
        {found.items.length === 0 ? <p className="empty">Aucun passage ne correspond à cette recherche.</p> : found.items.map((passage) => (
          <article className="passage" key={passage.after.id}>
            <h2><Link className="text-link" href={`/personnes/${passage.after.person.id}`} prefetch={false}>{passage.after.person.name}</Link></h2>
            <p><span className="tag">{passage.level === "établi" ? "Établi" : "Probable"}</span> {delay(passage)}</p>
            {passage.doubts.length > 0 && <p className="note">Pourquoi probable : {passage.doubts.map((doubt) => doubts[doubt]).join(" ; ")}.</p>}
            <EpisodeRows episodes={[passage.before, passage.after]} />
          </article>
        ))}
        <Pager page={filters.page} pages={Math.ceil(found.total / SIZE)} href={(page) => href({ page })} />
      </section>
    </div>
  );
}
