import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { ArrowUpRight } from "lucide-react";
import { FilesRead } from "@/components/files";
import { ListFilters, Pager } from "@/components/lists";
import { capital, isId, readCore, showDate, type Votes } from "@/lib/core";
import { query, readFilters } from "@/lib/person";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

const SIZE = 50;

async function read({ params, searchParams }: Props) {
  const { id } = await params;
  const filters = readFilters(await searchParams);
  const votes = isId(id) ? await readCore<Votes>(`personnes/${id}/votes?${query({ ...filters, limite: SIZE })}`) : null;
  if (!votes) notFound();
  if (votes.files.length === 0) redirect(`/personnes/${id}`);
  return { id, filters, votes };
}

export async function generateMetadata(props: Props) {
  return { title: `Votes de ${(await read(props)).votes.name}`, robots: { index: false } };
}

export default async function VotesPage(props: Props) {
  const { id, filters, votes } = await read(props);
  const base = `/personnes/${id}/votes`;

  return (
    <section className="narrow" aria-labelledby="votes">
      <h2 id="votes">Votes</h2>
      <p>Les scrutins publics où la source nomme cette personne. Une absence n’y est jamais écrite.</p>
      <ListFilters action={base} label="Sujet ou texte" {...filters} />
      <p className="note" role="status">{votes.total.toLocaleString("fr-FR")} vote{votes.total > 1 && "s"}</p>
      {votes.items.length > 0 ? (
        <ul className="hierarchy">
          {votes.items.map((item) => (
            <li key={item.key}>
              <p><span className="tag">{capital(item.position)}</span>{item.note && ` ${item.note}`}</p>
              <Link className="text-link" href={`/scrutins/${item.key}`} prefetch={false}>{capital(item.title)}</Link>
              <p className="note">{[item.date && showDate(item.date), item.outcome && capital(item.outcome)].filter(Boolean).join(" · ")}</p>
              {item.group && <p className="note">Groupe ce jour-là : <Link className="text-link" href={`/organisations/${item.group.id}`} prefetch={false}>{item.group.name}</Link> <Link className="text-link" href={`/preuves/${item.group.proof}`} prefetch={false}>Pièce<span className="visually-hidden"> : groupe {item.group.name}</span></Link></p>}
              <p><a className="text-link" href={item.url} rel="noreferrer">Scrutin officiel n° {item.number}<ArrowUpRight size={15} aria-hidden="true" /></a></p>
            </li>
          ))}
        </ul>
      ) : <p className="empty">Aucun vote ne correspond à cette recherche.</p>}
      <Pager page={filters.page} pages={Math.ceil(votes.total / SIZE)} href={(page) => `${base}?${query({ ...filters, page })}`} />
      <FilesRead files={votes.files} />
    </section>
  );
}
