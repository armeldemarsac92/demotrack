import Link from "next/link";
import { Building2 } from "lucide-react";
import { CursorPagination, Empty, EntityRows, Pagination } from "@/components/directory";
import { readParam, type Query } from "@/lib/api";
import { readDirectoryPagination, readDirectoryWithLegacy } from "@/lib/canonical-directory";

export const metadata = { title: "Annuaire" };
export default async function DirectoryPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const selected = readParam(query, "vue");
  const canonical = selected === "organisations";
  const all = selected === "toutes";
  const view = canonical ? "canonical" : all ? "all" : "roots";
  const { after, page, cursorPage } = readDirectoryPagination(query, view);
  const result = await readDirectoryWithLegacy(view, after, page).catch(() => null);
  const viewQuery = { vue: canonical || all ? selected : undefined };
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><Building2 size={18} aria-hidden="true" /> Organisations</div>
        <h1>{canonical ? "Annuaire des organisations" : "Annuaire de l’État"}</h1>
        <p>{canonical
          ? "Consultez les activités et les preuves réunies sur une même fiche. Les services rattachés à une organisation ont leur propre fiche."
          : "Ouvrez une fiche pour consulter ses fonctions documentées et remonter ou descendre dans la hiérarchie."}</p>
      </header>
      <nav className="filters" aria-label="Vue de l’annuaire">
        <Link className="filter" href="/annuaire" aria-current={view === "roots" ? "page" : undefined}>Premier niveau</Link>
        <Link className="filter" href="/annuaire?vue=toutes" aria-current={all ? "page" : undefined}>Toutes les entrées DILA</Link>
        <Link className="filter" href="/annuaire?vue=organisations" aria-current={canonical ? "page" : undefined}>Toutes les organisations</Link>
        <Link className="filter" href="/personnes">Les personnes</Link>
      </nav>
      {!result ? <Empty>L’annuaire est temporairement indisponible.</Empty> : (
        <>
          {result.items.length ? <EntityRows entities={result.items} /> : <Empty>Aucune organisation sur cette page.</Empty>}
          {result.numbered
            ? <Pagination result={result.numbered} path="/annuaire" query={viewQuery} />
            : <CursorPagination path="/annuaire" query={viewQuery} after={after} next={result.next} page={cursorPage} />}
        </>
      )}
    </div>
  );
}
