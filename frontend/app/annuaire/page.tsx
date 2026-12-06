import Link from "next/link";
import { Building2 } from "lucide-react";
import { Empty, EntityRows, Pagination } from "@/components/directory";
import { readApi, readPage, readParam, type Entity, type Paged, type Query, withQuery } from "@/lib/api";

export const metadata = { title: "Annuaire" };

export default async function DirectoryPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const all = readParam(query, "vue") === "toutes";
  const result = await readApi<Paged<Entity>>(withQuery("/api/organizations", {
    page: readPage(query), pageSize: 24, roots: all ? undefined : "true", source: "dila",
  }));
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><Building2 size={18} aria-hidden="true" /> Organisations</div>
        <h1>Annuaire de l’État</h1>
        <p>Ouvrez une fiche pour consulter ses fonctions documentées et remonter ou descendre dans la hiérarchie.</p>
      </header>
      <nav className="filters" aria-label="Vue de l’annuaire">
        <Link className="filter" href="/annuaire" aria-current={!all ? "page" : undefined}>Premier niveau</Link>
        <Link className="filter" href="/annuaire?vue=toutes" aria-current={all ? "page" : undefined}>Toutes les entrées DILA</Link>
        <Link className="filter" href="/personnes">Les personnes</Link>
      </nav>
      {result.items.length ? <EntityRows entities={result.items} /> : <Empty>Aucune organisation sur cette page.</Empty>}
      <Pagination result={result} path="/annuaire" query={{ vue: all ? "toutes" : undefined }} />
    </div>
  );
}
