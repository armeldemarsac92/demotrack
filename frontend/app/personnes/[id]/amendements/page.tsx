import { notFound, redirect } from "next/navigation";
import { AmendmentRows, covered } from "@/components/amendments";
import { FilesRead } from "@/components/files";
import { ListFilters, Pager, Roles, outcomes } from "@/components/lists";
import { isId, readCore, type Amendments } from "@/lib/core";
import { query, readFilters } from "@/lib/person";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

const SIZE = 50;

async function read({ params, searchParams }: Props) {
  const [{ id }, asked] = await Promise.all([params, searchParams]);
  const filters = { ...readFilters(asked), role: asked.role === "cosignataire" ? "cosignataire" : "auteur", sort: outcomes.find((outcome) => outcome === asked.sort) ?? "" };
  const amendments = isId(id) ? await readCore<Amendments>(`personnes/${id}/amendements?${query({ ...filters, limite: SIZE })}`) : null;
  if (!amendments) notFound();
  if (amendments.files.length === 0) redirect(`/personnes/${id}`);
  return { id, filters, amendments };
}

export async function generateMetadata(props: Props) {
  return { title: `Amendements de ${(await read(props)).amendments.name}`, robots: { index: false } };
}

export default async function AmendmentsPage(props: Props) {
  const { id, filters, amendments } = await read(props);
  const { role, page, ...sought } = filters;
  const base = `/personnes/${id}/amendements`;
  const href = (to: number, as: string = role) => `${base}?${query({ ...sought, role: as, page: to })}`;

  return (
    <section className="narrow" aria-labelledby="amendements">
      <h2 id="amendements">Amendements</h2>
      <p>{covered(amendments)}</p>
      <ListFilters action={base} label="Sujet, article ou texte" role={role} {...sought} />
      <Roles roles={[["auteur", "Déposés", amendments.authored], ["cosignataire", "Cosignés", amendments.cosigned]]} role={role} href={href} />
      {amendments.items.length > 0 ? <AmendmentRows items={amendments.items} /> : <p className="empty">Aucun amendement dans cette liste.</p>}
      <Pager page={page} pages={Math.ceil((role === "auteur" ? amendments.authored : amendments.cosigned) / SIZE)} href={href} />
      <FilesRead files={amendments.files} />
    </section>
  );
}
