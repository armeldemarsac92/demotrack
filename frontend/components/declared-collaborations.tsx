import Link from "next/link";
import { type DeclaredCollaboration } from "@/lib/canonical-declared-collaborations";
import { canonicalEvidence } from "@/lib/canonical-graph";
import { entityPath, withQuery } from "@/lib/api";
import { formatCivilDate } from "@/lib/format";
import { Empty } from "./directory";
import { EvidenceList } from "./evidence";

export function DeclaredCollaborations({ items, showEmployer = true }: { items: DeclaredCollaboration[]; showEmployer?: boolean }) {
  if (!items.length) return <Empty>Aucune collaboration déclarée retrouvée sur cette page.</Empty>;
  return (
    <ol className="timeline">
      {items.map((item) => (
        <li key={item.id}>
          <h3><Link className="text-link" href={entityPath(item.employee)}>{item.employee.name}</Link></h3>
          <p>{item.title}</p>
          {showEmployer && <p>Parlementaire employeur · <Link className="text-link" href={entityPath(item.employer)}>{item.employer.name}</Link></p>}
          <dl className="position-dates">
            <div><dt>Début déclaré</dt><dd>{formatCivilDate(item.startedOn)}</dd></div>
            <div><dt>Fin déclarée</dt><dd>{formatCivilDate(item.endedOn)}</dd></div>
          </dl>
          <EvidenceList sources={item.evidence.map(proof => canonicalEvidence(proof))} />
        </li>
      ))}
    </ol>
  );
}

export function DeclaredCollaborationPages({ path, filters, after, next }: {
  path: string; filters?: Record<string, string>; after?: string; next: number | null;
}) {
  if (!after && next === null) return null;
  return (
    <nav className="filters" aria-label="Pages des collaborations déclarées">
      {after && <Link className="filter" href={withQuery(path, { ...filters })}>Première page</Link>}
      {next !== null && <Link className="filter" href={withQuery(path, { ...filters, after: next })}>Page suivante</Link>}
    </nav>
  );
}
