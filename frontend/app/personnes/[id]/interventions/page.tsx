import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { ArrowUpRight } from "lucide-react";
import { FilesRead } from "@/components/files";
import { ListFilters, Pager } from "@/components/lists";
import { capital, isId, readCore, showDate, type EuropeanWorks } from "@/lib/core";
import { query, readFilters } from "@/lib/person";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

const SIZE = 50;

async function read({ params, searchParams }: Props) {
  const [{ id }, asked] = await Promise.all([params, searchParams]);
  const filters = readFilters(asked);
  const speeches = isId(id) ? await readCore<EuropeanWorks>(`personnes/${id}/interventions?${query({ ...filters, limite: SIZE })}`) : null;
  if (!speeches) notFound();
  if (speeches.role === null) redirect(`/personnes/${id}`);
  return { id, filters, speeches };
}

export async function generateMetadata(props: Props) {
  return { title: `Interventions de ${(await read(props)).speeches.name}`, robots: { index: false } };
}

export default async function SpeechesPage(props: Props) {
  const { id, filters, speeches } = await read(props);
  const { page, q, de, a } = filters;
  const base = `/personnes/${id}/interventions`;
  const count = speeches.roles[0]?.count ?? 0;

  return (
    <section className="narrow" aria-labelledby="speeches">
      <h2 id="speeches">Interventions en séance ({count.toLocaleString("fr-FR")})</h2>
      <p>Ce qui a été dit en séance publique, à l’Assemblée depuis octobre 2011 et au Sénat depuis mai 2004. Avant juin 2022, le fichier de l’Assemblée ne donne pas le numéro officiel des ministres, ni parfois celui d’un député : leurs propos n’y sont pas repris. Une ligne par sujet et par séance, avec la plus longue prise de parole. Les interruptions et la présidence de séance ne sont pas reprises. Les comptes rendus des commissions ne sont pas publiés en données ouvertes.</p>
      <ListFilters action={base} label="Sujet" q={q} de={de} a={a} />
      {speeches.items.length > 0 ? (
        <ul className="hierarchy">
          {speeches.items.map((item) => (
            <li key={item.id}>
              {item.url ? <a className="text-link" href={item.url} rel="noreferrer">{capital(item.title)}<ArrowUpRight size={15} aria-hidden="true" /></a> : capital(item.title)}
              <p className="note">{[item.on && showDate(item.on), item.type].filter(Boolean).join(" · ")}</p>
              <blockquote>{item.excerpt}</blockquote>
              <p><Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.title}</span></Link></p>
            </li>
          ))}
        </ul>
      ) : <p className="empty">Aucune intervention pour cette recherche.</p>}
      <Pager page={page} pages={Math.ceil(count / SIZE)} href={(to) => `${base}?${query({ q, de, a, page: to })}`} />
      <FilesRead files={speeches.files} />
    </section>
  );
}
