import { Fragment } from "react";
import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { ArrowLeft, ArrowRight, FileText } from "lucide-react";
import { AmendmentRows, covered } from "@/components/amendments";
import { isId, readCore, showDay, sourceNames, type Amendments } from "@/lib/core";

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
  const href = (to: number, as = role) => `/personnes/${id}/amendements?role=${as}&page=${to}`;

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><FileText size={18} aria-hidden="true" /> Amendements</div>
        <h1>{amendments.name}</h1>
        <p>{covered(amendments)} <Link className="text-link" href={`/personnes/${id}`} prefetch={false}>Voir la fiche</Link></p>
      </header>
      <nav className="pagination" aria-label="Rôle">
        {([["auteur", "Déposés", amendments.authored], ["cosignataire", "Cosignés", amendments.cosigned]] as const).map(([as, label, count]) => (
          <Link className={`button button-${as === role ? "primary" : "outline"}`} aria-current={as === role ? "page" : undefined} href={href(1, as)} prefetch={false} key={as}>{label} ({count.toLocaleString("fr-FR")})</Link>
        ))}
      </nav>
      {amendments.items.length > 0 ? <AmendmentRows items={amendments.items} /> : <p className="empty">Aucun amendement dans cette liste.</p>}
      {pages > 1 && (
        <nav className="pagination" aria-label="Pagination">
          {page > 1 ? <Link className="button button-outline" href={href(page - 1)}><ArrowLeft size={17} aria-hidden="true" /> Précédente</Link> : <span />}
          <span>Page {page} sur {pages}</span>
          {page < pages ? <Link className="button button-outline" href={href(page + 1)}>Suivante <ArrowRight size={17} aria-hidden="true" /></Link> : <span />}
        </nav>
      )}
      <dl className="metadata">
        {amendments.files.map((read) => (
          <Fragment key={read.source}>
            <div><dt>Source</dt><dd>{sourceNames[read.source] ?? read.source}</dd></div>
            <div><dt>Édition</dt><dd>{read.editionOn ? showDay(read.editionOn) : "Non datée"}</dd></div>
            <div className="metadata-full"><dt>Licence</dt><dd>{read.license}</dd></div>
            <div className="metadata-full"><dt>Fichier lu</dt><dd><a className="source-url" href={read.file} rel="noreferrer">{read.file}</a></dd></div>
            <div className="metadata-full"><dt>Empreinte SHA-256 du fichier</dt><dd><code>{read.sha256}</code></dd></div>
          </Fragment>
        ))}
      </dl>
    </div>
  );
}
