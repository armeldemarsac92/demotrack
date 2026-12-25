import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { FileText } from "lucide-react";
import { AmendmentRows, covered } from "@/components/amendments";
import { FilesRead } from "@/components/files";
import { Pager, Roles } from "@/components/lists";
import { isId, readCore, type Amendments } from "@/lib/core";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<{ page?: string | string[]; role?: string | string[] }> };

const SIZE = 50;

async function read({ params, searchParams }: Props) {
  const [{ id }, query] = await Promise.all([params, searchParams]);
  const page = /^[1-9]\d{0,3}$/.test(String(query.page)) ? Number(query.page) : 1;
  const role = query.role === "cosignataire" ? "cosignataire" : "auteur";
  const amendments = isId(id) ? await readCore<Amendments>(`personnes/${id}/amendements?role=${role}&page=${page}&limite=${SIZE}`) : null;
  if (!amendments) notFound();
  // Une ancienne adresse, ou une personne sans amendement.
  if (amendments.authored + amendments.cosigned === 0) redirect(`/personnes/${id}`);
  return { id, page, role, amendments };
}

export async function generateMetadata(props: Props) {
  return { title: `Amendements de ${(await read(props)).amendments.name}`, robots: { index: false } };
}

export default async function AmendmentsPage(props: Props) {
  const { id, page, role, amendments } = await read(props);
  const pages = Math.ceil((role === "auteur" ? amendments.authored : amendments.cosigned) / SIZE);
  const href = (to: number, as: string = role) => `/personnes/${id}/amendements?role=${as}&page=${to}`;

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><FileText size={18} aria-hidden="true" /> Amendements</div>
        <h1>{amendments.name}</h1>
        <p>{covered(amendments)} <Link className="text-link" href={`/personnes/${id}`} prefetch={false}>Voir la fiche</Link></p>
      </header>
      <Roles roles={[["auteur", "Déposés", amendments.authored], ["cosignataire", "Cosignés", amendments.cosigned]]} role={role} href={href} />
      {amendments.items.length > 0 ? <AmendmentRows items={amendments.items} /> : <p className="empty">Aucun amendement dans cette liste.</p>}
      <Pager page={page} pages={pages} href={href} />
      <FilesRead files={amendments.files} />
    </div>
  );
}
