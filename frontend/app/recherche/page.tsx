import Link from "next/link";
import { Download, Search } from "lucide-react";
import { Empty, EntityRows, Pagination } from "@/components/directory";
import { SearchForm } from "@/components/search-form";
import { readApi, readPage, readSearch, type Entity, type Kind, type Paged, type Query, withQuery } from "@/lib/api";

export const metadata = { title: "Recherche" };

const filters: { title: string; kind?: Kind }[] = [
  { title: "Tous les résultats" },
  { title: "Organisations", kind: "organization" },
  { title: "Personnes", kind: "person" },
];

export default async function SearchPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const { q, kind } = readSearch(query);
  const result = q ? await readApi<Paged<Entity>>(withQuery("/api/search", { q, kind, page: readPage(query), pageSize: 24 })) : null;
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><Search size={18} aria-hidden="true" /> Recherche</div>
        <h1>Trouver une fiche</h1>
        <p>Recherchez une personne ou une organisation par nom ou par sigle.</p>
      </header>
      <SearchForm key={`${q}:${kind}`} q={q} kind={kind} />
      {result ? (
        <section className="search-results">
          <div className="section-lead">
            <h2>Résultats pour «&nbsp;{q}&nbsp;»</h2>
            {result.items.length > 0 && <a className="button button-outline" href={withQuery("/api/search/export", { q, kind })}>
              <Download size={17} aria-hidden="true" /> Exporter en JSON
            </a>}
          </div>
          <nav className="filters" aria-label="Filtrer par type de fiche">
            {filters.map((filter) => (
              <Link key={filter.title} className="filter" href={withQuery("/recherche", { q, kind: filter.kind })} aria-current={kind === filter.kind ? "page" : undefined}>
                {filter.title}
              </Link>
            ))}
          </nav>
          {result.items.length ? <EntityRows entities={result.items} /> : <Empty>Aucun résultat sur cette page pour cette recherche.</Empty>}
          <Pagination result={result} path="/recherche" query={{ q, kind }} />
        </section>
      ) : <p className="directory-shortcut">Vous pouvez aussi <Link className="text-link" href="/annuaire">parcourir l’annuaire</Link>.</p>}
    </div>
  );
}
