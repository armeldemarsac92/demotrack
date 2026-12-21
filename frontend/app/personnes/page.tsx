import Link from "next/link";
import { UsersRound } from "lucide-react";
import { CursorPagination, Empty, Pagination } from "@/components/directory";
import { PersonDirectoryRows } from "@/components/person-name-matches";
import { type Query } from "@/lib/api";
import { readDirectoryPagination, readDirectoryWithLegacy } from "@/lib/canonical-directory";

export const metadata = { title: "Personnes" };

export default async function PeoplePage({ searchParams }: { searchParams: Promise<Query> }) {
  const { after, page, cursorPage } = readDirectoryPagination(await searchParams, "person");
  const result = await readDirectoryWithLegacy("person", after, page).catch(() => null);
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><UsersRound size={18} aria-hidden="true" /> Identités professionnelles</div>
        <h1>Les personnes</h1>
        <p>Consultez les fonctions et expériences qui figurent dans les documents couverts.</p>
      </header>
      <nav className="filters" aria-label="Vue de l’annuaire">
        <Link className="filter" href="/annuaire">Organismes de tête</Link>
        <Link className="filter" href="/annuaire?vue=toutes">Toutes les organisations</Link>
        <Link className="filter" href="/personnes" aria-current="page">Les personnes</Link>
      </nav>
      {!result ? <Empty>L’annuaire est temporairement indisponible.</Empty> : (
        <>
          {result.items.length ? <PersonDirectoryRows entities={result.items} /> : <Empty>Aucune personne sur cette page.</Empty>}
          {result.numbered
            ? <Pagination result={result.numbered} path="/personnes" query={{}} />
            : <CursorPagination path="/personnes" after={after} next={result.next} page={cursorPage} />}
        </>
      )}
    </div>
  );
}
