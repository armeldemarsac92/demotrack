import Link from "next/link";
import { ArrowRight, ArrowUpRight } from "lucide-react";
import { Empty } from "@/components/directory";
import { entityPath, externalLink, readCanonicalRelationships, sourcePath, withQuery, type CanonicalRelationship } from "@/lib/api";
import { formatDate } from "@/lib/format";

export async function CanonicalHierarchy({ id, after, positionsAfter }: { id: string; after?: number; positionsAfter?: string }) {
  const page = await readCanonicalRelationships(id, after).catch(() => null);
  const path = entityPath({ id, kind: "organization" });
  const first = withQuery(path, { after: positionsAfter });
  const paged = after !== undefined || page?.next != null;

  return (
    <aside className="profile-sidebar" aria-labelledby="hierarchie">
      <h2 id="hierarchie">Place dans l’annuaire</h2>
      {page ? (
        <>
          <h3>Au niveau supérieur</h3>
          <RelationshipRows related={page.items.filter((item) => item.subjectId === id)} level="parent" paged={paged} />
          <h3>Au niveau inférieur</h3>
          <RelationshipRows related={page.items.filter((item) => item.objectId === id)} level="child" paged={paged} />
          {paged && <nav className="filters" aria-label="Pages des rattachements">
            {after !== undefined && <Link className="filter" href={first} prefetch={false}>Premiers rattachements</Link>}
            {page.next !== null && <Link className="filter" href={withQuery(path, { after: positionsAfter, hierarchyAfter: page.next })} prefetch={false}>Rattachements suivants</Link>}
          </nav>}
        </>
      ) : <Empty>Les rattachements sont temporairement indisponibles.</Empty>}
    </aside>
  );
}

function RelationshipRows({ related, level, paged }: { related: CanonicalRelationship[]; level: "parent" | "child"; paged: boolean }) {
  if (!related.length) {
    const direction = level === "parent" ? "supérieur" : "inférieur";
    return <Empty>Aucun niveau {direction} {paged ? "sur cette page." : "documenté."}</Empty>;
  }

  return (
    <ul className="hierarchy">
      {related.map((item) => {
        const id = level === "parent" ? item.objectId : item.subjectId;
        const name = level === "parent" ? item.objectName : item.subjectName;
        const original = externalLink(item.documentUrl);

        return (
          <li key={item.evidenceId}>
            <Link className="text-link" href={entityPath({ id, kind: "organization" })} prefetch={false}>{name} <ArrowRight size={16} aria-hidden="true" /></Link>
            <p className="note">{item.relationshipType === "DIRECTORY_GROUPING" ? "Classement dans l’annuaire" : "Rattachement hiérarchique"}</p>
            <p>
              {item.sourceReference ? <Link className="text-link" href={sourcePath(item.sourceReference)} prefetch={false}>{item.document}</Link> :
                original ? <a className="text-link" href={original}>{item.document} <ArrowUpRight size={16} aria-hidden="true" /></a> : item.document}
            </p>
            <p className="note">{[item.producer, item.observedOn && formatDate(item.observedOn), item.locator].filter(Boolean).join(" · ")}</p>
          </li>
        );
      })}
    </ul>
  );
}
