import Link from "next/link";
import { Building2 } from "lucide-react";
import { CursorPagination, Empty, EntityRows } from "@/components/directory";
import { readParam, type Query } from "@/lib/api";
import { directoryCursor, readCanonicalDirectory } from "@/lib/canonical-directory";

export const metadata = { title: "Annuaire" };

export default async function DirectoryPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const all = readParam(query, "vue") === "toutes";
  const view = all ? "all" : "roots";
  const after = directoryCursor(readParam(query, "after"), view);
  const result = await readCanonicalDirectory("organization", view, after);
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><Building2 size={18} aria-hidden="true" /> Organisations</div>
        <h1>Annuaire de l’État</h1>
        <p>Ouvrez une fiche pour consulter ses fonctions documentées et explorer ses rattachements.</p>
      </header>
      <nav className="filters" aria-label="Vue de l’annuaire">
        <Link className="filter" href="/annuaire" aria-current={!all ? "page" : undefined}>Premier niveau</Link>
        <Link className="filter" href="/annuaire?vue=toutes" aria-current={all ? "page" : undefined}>Toutes les entrées DILA</Link>
        <Link className="filter" href="/personnes">Les personnes</Link>
      </nav>
      {result.items.length ? <EntityRows entities={result.items} /> : <Empty>Aucune organisation sur cette page.</Empty>}
      <CursorPagination path="/annuaire" query={{ vue: all ? "toutes" : undefined }} after={after} next={result.next} />
    </div>
  );
}
