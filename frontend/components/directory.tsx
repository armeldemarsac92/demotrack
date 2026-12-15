import Link from "next/link";
import { ArrowLeft, ArrowRight, Building2, UserRound } from "lucide-react";
import { MAX_PAGE, entityPath, type Entity, type Kind, type Paged, withQuery } from "@/lib/api";

export const kindLabels: Record<Kind, string> = { organization: "Organisation", person: "Personne" };

export function EntityIcon({ kind }: { kind: Kind }) {
  const Icon = kind === "person" ? UserRound : Building2;
  return <Icon size={20} strokeWidth={1.7} aria-hidden="true" />;
}

export function Empty({ children }: { children: React.ReactNode }) {
  return <p className="empty">{children}</p>;
}

export function EntityRows<T extends Entity>({ entities, details }: { entities: T[]; details?: (entity: T) => React.ReactNode }) {
  return (
    <ul className="entity-list">
      {entities.map((entity) => (
        <li key={`${entity.kind}:${entity.id}`}>
          <Link className="entity-row" href={entityPath(entity)}>
            <span className="entity-icon"><EntityIcon kind={entity.kind} /></span>
            <span className="entity-text">
              <strong>{entity.name}</strong>
              <span>{entity.subtitle || kindLabels[entity.kind]}</span>
            </span>
            <ArrowRight size={18} aria-hidden="true" />
          </Link>
          {details?.(entity)}
        </li>
      ))}
    </ul>
  );
}

export function Pagination({
  result, path, query,
}: {
  result: Pick<Paged<unknown>, "page" | "hasMore">;
  path: string;
  query: Record<string, string | undefined>;
}) {
  if (result.page <= 1 && !result.hasMore) return null;
  return (
    <nav className="pagination" aria-label="Pagination">
      {result.page > 1 ? <Link className="button button-outline" href={withQuery(path, { ...query, page: result.page - 1 })}>
        <ArrowLeft size={17} aria-hidden="true" /> Précédente
      </Link> : <span />}
      <span>Page {result.page}</span>
      {result.hasMore && result.page < MAX_PAGE ? <Link className="button button-outline" href={withQuery(path, { ...query, page: result.page + 1 })}>
        Suivante <ArrowRight size={17} aria-hidden="true" />
      </Link> : <span />}
    </nav>
  );
}

export function CursorPagination({ path, query = {}, after, next, page, edition }: {
  path: string;
  query?: Record<string, string | undefined>;
  after?: string;
  next: string | null;
  page?: number;
  edition?: string;
}) {
  if (!after && !next) return null;
  return (
    <nav className="pagination" aria-label="Pagination">
      {after ? <Link className="button button-outline" href={withQuery(path, { ...query, page: page && page > 2 ? page - 1 : undefined })}>
        <ArrowLeft size={17} aria-hidden="true" /> {page ? "Précédente" : "Première page"}
      </Link> : <span />}
      <span>{page && `Page ${page}`}</span>
      {next ? <Link className="button button-outline" href={withQuery(path, { ...query, after: next, edition, position: page && page < MAX_PAGE ? page + 1 : undefined })}>
        Suivante <ArrowRight size={17} aria-hidden="true" />
      </Link> : <span />}
    </nav>
  );
}
