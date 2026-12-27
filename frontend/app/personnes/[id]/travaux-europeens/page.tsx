import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { ArrowUpRight } from "lucide-react";
import { FilesRead } from "@/components/files";
import { ListFilters, Pager, Roles } from "@/components/lists";
import { capital, isId, readCore, showDate, type EuropeanWorks } from "@/lib/core";
import { query, readFilters } from "@/lib/person";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

const SIZE = 50;
const labels: Record<string, string> = {
  "rapporteur au Parlement européen": "Rapports", "rapporteur pour avis": "Avis", "auteur de la proposition de résolution": "Propositions de résolution", orateur: "Interventions",
};

async function read({ params, searchParams }: Props) {
  const [{ id }, asked] = await Promise.all([params, searchParams]);
  const filters = { ...readFilters(asked), role: Object.keys(labels).find((role) => role === asked.role) ?? "" };
  const works = isId(id) ? await readCore<EuropeanWorks>(`personnes/${id}/travaux-europeens?${query({ ...filters, limite: SIZE })}`) : null;
  if (!works) notFound();
  if (works.role === null) redirect(`/personnes/${id}`);
  return { id, filters, works, role: works.role };
}

export async function generateMetadata(props: Props) {
  return { title: `Travaux de ${(await read(props)).works.name} au Parlement européen`, robots: { index: false } };
}

export default async function EuropeanWorksPage(props: Props) {
  const { id, filters, works, role } = await read(props);
  const { page, q, de, a } = filters;
  const base = `/personnes/${id}/travaux-europeens`;
  const href = (to: number, as: string = role) => `${base}?${query({ q, de, a, role: as, page: to })}`;
  const count = works.roles.find((held) => held.role === role)?.count ?? 0;

  return (
    <section className="narrow" aria-labelledby="works">
      <h2 id="works">Travaux au Parlement européen</h2>
      <p>Les rapports et les propositions de résolution depuis 2019, les avis des commissions, et les interventions en séance depuis juillet 2021.</p>
      <ListFilters action={base} label="Sujet ou numéro" role={role} q={q} de={de} a={a} />
      <Roles roles={works.roles.map((held) => [held.role, labels[held.role], held.count] as const)} role={role} href={href} />
      {works.items.length > 0 ? (
        <ul className="hierarchy">
          {works.items.map((item) => (
            <li key={item.id}>
              {item.url ? <a className="text-link" href={item.url} rel="noreferrer">{capital(item.title)}<ArrowUpRight size={15} aria-hidden="true" /></a> : capital(item.title)}
              <p className="note">{[item.number, item.type && capital(item.type), item.on && showDate(item.on)].filter(Boolean).join(" · ")}</p>
              <p><Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.title}</span></Link></p>
            </li>
          ))}
        </ul>
      ) : <p className="empty">Aucun résultat dans cette liste.</p>}
      <Pager page={page} pages={Math.ceil(count / SIZE)} href={href} />
      <FilesRead files={works.files} />
    </section>
  );
}
