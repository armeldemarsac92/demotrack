import Link from "next/link";
import { notFound } from "next/navigation";
import { ScrollText } from "lucide-react";
import { FilesRead } from "@/components/files";
import { ListFilters, Pager } from "@/components/lists";
import { capital, readCore, showDate, type Bills } from "@/lib/core";
import { query, readFilters } from "@/lib/person";

export const metadata = { title: "Textes de loi" };

const SIZE = 50;

export default async function BillsPage({ searchParams }: { searchParams: Promise<Record<string, string | string[] | undefined>> }) {
  const filters = readFilters(await searchParams);
  const bills = await readCore<Bills>(`textes?${query({ ...filters, limite: SIZE })}`);
  if (!bills) notFound();

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><ScrollText size={18} aria-hidden="true" /> Parlement</div>
        <h1>Textes de loi</h1>
        <p>Les projets et propositions de loi examinés depuis juin 2017, à l’Assemblée nationale et au Sénat. Les dernières lois promulguées viennent d’abord.</p>
        <p className="note">Le fichier lu est celui de l’Assemblée : environ 85 textes déposés au Sénat depuis 2017 n’y figurent pas.</p>
      </header>
      <ListFilters action="/textes" label="Sujet ou numéro de loi" {...filters} />
      <p className="note" role="status">{bills.total.toLocaleString("fr-FR")} texte{bills.total > 1 && "s"}</p>
      {bills.items.length > 0 ? (
        <ul className="hierarchy">
          {bills.items.map((item) => (
            <li key={item.key}>
              <Link className="text-link" href={`/textes/${item.key}`} prefetch={false}>{capital(item.title)}</Link>
              <p className="note">{[item.procedure, item.filed && `Déposé le ${showDate(item.filed)}`, item.law && item.enacted && `Loi n° ${item.law} du ${showDate(item.enacted)}`].filter(Boolean).join(" · ")}</p>
            </li>
          ))}
        </ul>
      ) : <p className="empty">Aucun texte ne correspond à cette recherche.</p>}
      <Pager page={filters.page} pages={Math.ceil(bills.total / SIZE)} href={(page) => `/textes?${query({ ...filters, page })}`} />
      <FilesRead files={bills.files} />
    </div>
  );
}
