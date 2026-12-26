import Link from "next/link";
import { ArrowLeft, ArrowRight } from "lucide-react";

// Le début de ce qu'écrivent les deux assemblées : « Adopté » couvre « Adopté avec modification ».
export const outcomes = ["Adopté", "Rejeté", "Retiré", "Tombé", "Non soutenu", "Irrecevable"];

type Target = (page: number, role?: string) => string;

// Deux listes d'une même page, avec leurs totaux.
export function Roles({ roles, role, href }: { roles: readonly (readonly [string, string, number])[]; role: string; href: Target }) {
  return (
    <nav className="pagination" aria-label="Rôle">
      {roles.map(([as, label, count]) => (
        <Link className={`button button-${as === role ? "primary" : "outline"}`} aria-current={as === role ? "page" : undefined} href={href(1, as)} prefetch={false} key={as}>{label} ({count.toLocaleString("fr-FR")})</Link>
      ))}
    </nav>
  );
}

export function Pager({ page, pages, href }: { page: number; pages: number; href: Target }) {
  return pages > 1 && (
    <nav className="pagination" aria-label="Pagination">
      {page > 1 ? <Link className="button button-outline" href={href(page - 1)}><ArrowLeft size={17} aria-hidden="true" /> Précédente</Link> : <span />}
      <span>Page {page} sur {pages}</span>
      {page < pages ? <Link className="button button-outline" href={href(page + 1)}>Suivante <ArrowRight size={17} aria-hidden="true" /></Link> : <span />}
    </nav>
  );
}

// Filtre une liste par les mots d'un titre et par années. sort : le sort d'un amendement.
export function ListFilters({ action, q, de, a, label, role, sort }: { action: string; q: string; de: string; a: string; label: string; role?: string; sort?: string }) {
  return (
    <form className="graph-filters list-filters" action={action} method="get">
      {role && <input type="hidden" name="role" value={role} />}
      <label className="list-query">{label}<input type="search" name="q" defaultValue={q} maxLength={300} placeholder="retraites, budget, énergie…" /></label>
      <label>De<input name="de" type="number" min={1950} max={2100} placeholder="2019" defaultValue={de} /></label>
      <label>À<input name="a" type="number" min={1950} max={2100} placeholder="2026" defaultValue={a} /></label>
      {sort !== undefined && <label>Sort<select name="sort" defaultValue={sort}><option value="">Tous</option>{outcomes.map((outcome) => <option key={outcome}>{outcome}</option>)}</select></label>}
      <button className="button button-primary" type="submit">Filtrer</button>
      {(q || de || a || sort) && <Link className="text-link" href={role ? `${action}?role=${role}` : action} prefetch={false}>Tout afficher</Link>}
    </form>
  );
}
