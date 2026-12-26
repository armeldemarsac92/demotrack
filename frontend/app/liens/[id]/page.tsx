import Link from "next/link";
import { notFound } from "next/navigation";
import { Waypoints } from "lucide-react";
import { LinkFilters, LinkLine, Name, PeriodNote } from "@/components/links";
import { Pager } from "@/components/lists";
import { capital, isId, pathOf, readCore, type Links } from "@/lib/core";
import { readLimits } from "@/lib/links";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

const SIZE = 50;

async function read({ params, searchParams }: Props) {
  const [{ id }, query] = await Promise.all([params, searchParams]);
  const limits = readLimits(query);
  const links = isId(id) ? await readCore<Links>(`liens/${id}?${new URLSearchParams([...limits.filters, ["page", String(limits.page)]])}`) : null;
  if (!links) notFound();
  return { links, limits };
}

export async function generateMetadata(props: Props) {
  return { title: `Fiches reliées à ${(await read(props)).links.card.name}`, robots: { index: false } };
}

export default async function LinksPage(props: Props) {
  const { links: { card, groups, kinds }, limits: { since, until, kinds: asked, filters, page } } = await read(props);
  const base = `/liens/${card.id}`;
  const period = filters.filter(([name]) => name !== "type");
  const alone = asked.length === 1;
  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Waypoints size={18} aria-hidden="true" /> Fiches reliées</div>
        <h1>{card.name}</h1>
        <p>Les fiches reliées, par type de lien. Une activité qui réunit plus de 20 fiches, comme la plupart des scrutins, ne compte pas. Un lien ne prouve pas que deux personnes se connaissent.</p>
        <p><Link className="text-link" href={pathOf(card)} prefetch={false}>Revenir à la fiche</Link></p>
      </header>
      <LinkFilters action={base} label="Filtrer les liens" since={since} until={until} kinds={kinds} />
      <PeriodNote since={since} until={until} />
      {groups.length === 0 && <p className="empty">Aucune fiche reliée{filters.length > 0 && ", avec ces filtres"}.</p>}
      {groups.map(({ kind, total, items }) => (
        <section className="linked" aria-label={capital(kind)} key={kind}>
          <h2>{capital(kind)} <span className="count">{total.toLocaleString("fr-FR")} fiche{total > 1 && "s"}</span></h2>
          <ul className="hierarchy">
            {items.map(({ card: other, link }) => (
              <li key={other.id}>
                <Name node={other} />
                <LinkLine link={link} names={other.name} />
                <Link className="text-link note" href={`${base}/${other.id}?${new URLSearchParams(filters)}`} prefetch={false}>En commun<span className="visually-hidden"> avec {other.name}</span></Link>
              </li>
            ))}
          </ul>
          {!alone && total > items.length && <p><Link className="text-link" href={`${base}?${new URLSearchParams([...period, ["type", kind]])}`} prefetch={false}>Voir les {total.toLocaleString("fr-FR")} fiches<span className="visually-hidden"> : {kind}</span></Link></p>}
          {alone && <Pager page={page} pages={Math.ceil(total / SIZE)} href={(to) => `${base}?${new URLSearchParams([...filters, ["page", String(to)]])}`} />}
        </section>
      ))}
      {alone && <p><Link className="text-link" href={`${base}?${new URLSearchParams(period)}`} prefetch={false}>Tous les types de lien</Link></p>}
    </div>
  );
}
