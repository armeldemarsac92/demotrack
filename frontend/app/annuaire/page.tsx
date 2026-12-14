import Link from "next/link";
import { Building2 } from "lucide-react";
import { CursorPagination, Empty, EntityRows, Pagination } from "@/components/directory";
import { MAX_PAGE, readApi, readPage, readParam, type Entity, type Paged, type Query, withQuery } from "@/lib/api";
import { directoryCursor, readCanonicalDirectory, type DirectoryView } from "@/lib/canonical-directory";

export const metadata = { title: "Annuaire" };
const pageSize = 24;

async function readDirectory(view: DirectoryView, after?: string, page?: number) {
  const result = await readCanonicalDirectory("organization", view, pageSize, after ? { after } : { page });
  if (result !== null) {
    return { ...result, numbered: page === undefined ? null : { page, hasMore: result.next !== null } };
  }
  const legacy = await readApi<Paged<Entity>>(withQuery("/api/organizations", {
    page: page ?? 1, pageSize, roots: view === "roots" ? "true" : undefined, source: "dila",
  }));
  return { items: legacy.items, next: null, numbered: legacy };
}

export default async function DirectoryPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const all = readParam(query, "vue") === "toutes";
  const view = all ? "all" : "roots";
  const rawCursor = readParam(query, "after");
  const after = directoryCursor(rawCursor, view);
  const page = !rawCursor && readParam(query, "page") ? readPage(query) : undefined;
  const position = Number(readParam(query, "position"));
  const validPosition = Number.isSafeInteger(position) && position > 1 && position <= MAX_PAGE;
  const cursorPage = after ? (validPosition ? position : undefined) : 1;
  const result = await readDirectory(view, after, page).catch(() => null);
  const viewQuery = { vue: all ? "toutes" : undefined };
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
