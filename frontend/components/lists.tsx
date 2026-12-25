import Link from "next/link";
import { ArrowLeft, ArrowRight } from "lucide-react";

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
