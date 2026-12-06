import Link from "next/link";
import { UsersRound } from "lucide-react";
import { Empty, EntityRows, Pagination } from "@/components/directory";
import { type Entity, type Paged, type Query, readPage, readApi, withQuery } from "@/lib/api";

export const metadata = { title: "Personnes" };

export default async function PeoplePage({ searchParams }: { searchParams: Promise<Query> }) {
  const result = await readApi<Paged<Entity>>(withQuery("/api/persons", { page: readPage(await searchParams), pageSize: 24 }));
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
      <Pagination result={result} path="/personnes" query={{}} />
    </div>
  );
}
