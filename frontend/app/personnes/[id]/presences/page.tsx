import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { FilesRead } from "@/components/files";
import { ListFilters, Pager } from "@/components/lists";
import { capital, isId, readCore, showDate, type Presences } from "@/lib/core";
import { query, readFilters } from "@/lib/person";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

const SIZE = 50;
const count = (n: number) => n.toLocaleString("fr-FR");

async function read({ params, searchParams }: Props) {
  const { id } = await params;
  const filters = readFilters(await searchParams);
  const presences = isId(id) ? await readCore<Presences>(`personnes/${id}/presences?${query({ ...filters, limite: SIZE })}`) : null;
  if (!presences) notFound();
  if (presences.files.length === 0) redirect(`/personnes/${id}`);
  return { id, filters, presences };
}

export async function generateMetadata(props: Props) {
  return { title: `Présences de ${(await read(props)).presences.name}`, robots: { index: false } };
}

export default async function PresencesPage(props: Props) {
  const { id, filters, presences } = await read(props);
  const base = `/personnes/${id}/presences`;

  return (
    <section className="narrow" aria-labelledby="presences">
      <h2 id="presences">Présences aux réunions</h2>
      <p>D’après les listes que l’Assemblée nationale et le Parlement européen publient. Un élu absent peut être retenu par une autre réunion ou par la séance.</p>
      <ListFilters action={base} label="Sujet de la réunion" {...filters} />
      <p role="status"><strong>{count(presences.present)} présent, {count(presences.excused)} excusé, {count(presences.absent)} absent</strong> sur {count(presences.total)} réunion{presences.total > 1 && "s"}</p>
      {presences.held > 0 && (
        <p className="note">Sur la même période, ces assemblées, commissions et groupes ont tenu {count(presences.held)} réunion{presences.held > 1 && "s"}. La liste est publiée pour {count(presences.listed)}, soit {Math.round((100 * presences.listed) / presences.held)} %.</p>
      )}
      {presences.items.length > 0 ? (
        <ul className="hierarchy">
          {presences.items.map((item) => (
            <li key={item.id}>
              <p><span className="tag">{capital(item.presence)}</span> {capital(item.title)}</p>
              <p className="note">{item.date && showDate(item.date)}{item.body && <>{item.date && " · "}<Link className="text-link" href={`/organisations/${item.body.id}`} prefetch={false}>{item.body.name}</Link></>}</p>
              <p><Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.title}</span></Link></p>
            </li>
          ))}
        </ul>
      ) : <p className="empty">Aucune réunion ne correspond à cette recherche.</p>}
      <Pager page={filters.page} pages={Math.ceil(presences.total / SIZE)} href={(page) => `${base}?${query({ ...filters, page })}`} />
      <FilesRead files={presences.files} />
    </section>
  );
}
