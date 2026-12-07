import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty } from "@/components/directory";
import { Decisions } from "@/components/profile";
import { entityPath, readParam, type Query, withQuery } from "@/lib/api";
import { canonicalCursor, canonicalDecision, isCanonicalEntityId, readCanonicalDecisions, readCanonicalEntity } from "@/lib/canonical-graph";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: "Décisions officielles" };

export default async function DecisionsPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  const after = canonicalCursor(readParam(await searchParams, "after"));
  const [person, page] = await Promise.all([readCanonicalEntity(id), readCanonicalDecisions(id, after)]);
  if (!person || person.kind !== "person" || !page) notFound();
  const url = entityPath(person);
  const path = `${url}/decisions`;

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={url}>{person.name}</Link>
      <header className="page-heading"><h1>Décisions officielles</h1></header>
      {page.items.length === 0
        ? <Empty>Aucune décision officielle documentée sur cette page.</Empty>
        : <Decisions decisions={page.items.map(canonicalDecision)} />}
      {(after || page.next !== null) && <nav className="filters" aria-label="Pages des décisions">
        {after && <Link className="filter" href={path}>Premières décisions</Link>}
        {page.next !== null && <Link className="filter" href={withQuery(path, { after: page.next })}>Décisions suivantes</Link>}
      </nav>}
    </div>
  );
}
