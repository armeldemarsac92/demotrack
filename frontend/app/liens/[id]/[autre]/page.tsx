import Link from "next/link";
import { notFound } from "next/navigation";
import { Waypoints } from "lucide-react";
import { Direct, LinkFilters, LinkLine, Name, PeriodNote } from "@/components/links";
import { Pager } from "@/components/lists";
import { isId, readCore, type Common } from "@/lib/core";
import { readLimits } from "@/lib/links";

type Props = { params: Promise<{ id: string; autre: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

const SIZE = 50;

async function read({ params, searchParams }: Props) {
  const [{ id, autre }, query] = await Promise.all([params, searchParams]);
  const limits = readLimits(query);
  const common = isId(id) && isId(autre) ? await readCore<Common>(`liens/${id}/communs/${autre}?${new URLSearchParams([...limits.filters, ["page", String(limits.page)]])}`) : null;
  if (!common) notFound();
  return { common, limits };
}

export async function generateMetadata(props: Props) {
  const { from, to } = (await read(props)).common;
  return { title: `Ce que ${from.name} et ${to.name} ont en commun`, robots: { index: false } };
}

export default async function CommonPage(props: Props) {
  const { common: { from, to, direct, total, items, kinds }, limits: { since, until, filters, page } } = await read(props);
  const base = `/liens/${from.id}/${to.id}`;
  const linked = direct.total + direct.ties.length + direct.shared.length > 0;
  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Waypoints size={18} aria-hidden="true" /> En commun</div>
        <h1>{from.name} et {to.name}</h1>
        <p>Leurs liens directs, puis les fiches reliées aux deux. Un lien ne prouve pas que deux personnes se connaissent.</p>
        <p>Leurs fiches : <Name node={from} />, <Name node={to} />.</p>
      </header>
      <LinkFilters action={base} label="Filtrer les liens" since={since} until={until} kinds={kinds} />
      <PeriodNote since={since} until={until} />
      <section className="linked" aria-labelledby="direct">
        <h2 id="direct">Liens directs</h2>
        {linked ? <Direct step={direct} /> : <p className="empty">Aucun lien direct{filters.length > 0 && ", avec ces filtres"}.</p>}
        {!linked && <p><Link className="text-link" href={`/chemin?${new URLSearchParams([["de", from.id], ["a", to.id], ...filters])}`} prefetch={false}>Chercher un chemin</Link></p>}
      </section>
      <section className="linked" aria-labelledby="communes">
        <h2 id="communes">Fiches reliées aux deux <span className="count">{total.toLocaleString("fr-FR")}</span></h2>
        {items.length === 0 && <p className="empty">Aucune.</p>}
        <ul className="hierarchy">
          {items.map((item) => (
            <li key={item.card.id}>
              <Name node={item.card} />
              {([[from, item.from], [to, item.to]] as const).map(([side, links]) => (
                <div key={side.id}>
                  <p className="note">Avec {side.name}</p>
                  {links.map((link) => <LinkLine link={link} names={`${side.name} et ${item.card.name}`} kind key={link.kind} />)}
                </div>
              ))}
            </li>
          ))}
        </ul>
        <Pager page={page} pages={Math.ceil(total / SIZE)} href={(next) => `${base}?${new URLSearchParams([...filters, ["page", String(next)]])}`} />
      </section>
    </div>
  );
}
