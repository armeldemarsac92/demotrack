import Link from "next/link";
import { UsersRound } from "lucide-react";
import { CursorPagination, Empty, EntityRows } from "@/components/directory";
import { readParam, type Query } from "@/lib/api";
import { directoryCursor, readCanonicalDirectory } from "@/lib/canonical-directory";

export const metadata = { title: "Personnes" };

export default async function PeoplePage({ searchParams }: { searchParams: Promise<Query> }) {
  const after = directoryCursor(readParam(await searchParams, "after"), "person");
  const result = await readCanonicalDirectory("person", undefined, after);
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
      {result.items.length ? <EntityRows entities={result.items} /> : <Empty>Aucune personne sur cette page.</Empty>}
      <CursorPagination path="/personnes" after={after} next={result.next} />
    </div>
  );
}
