import Link from "next/link";
import { notFound } from "next/navigation";
import { DeclaredInterests, declaredInterestsDescription, declaredInterestsTitle } from "@/components/canonical-entity-profile";
import { Empty } from "@/components/directory";
import { entityPath, readParam, type Query, withQuery } from "@/lib/api";
import { isCanonicalEntityId, readCanonicalEntity } from "@/lib/canonical-graph";
import { interestCursor, readCanonicalInterests } from "@/lib/canonical-interests";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: declaredInterestsTitle };

export default async function DeclaredInterestsPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  const after = interestCursor(readParam(await searchParams, "after"));
  const [person, interests] = await Promise.all([readCanonicalEntity(id), readCanonicalInterests(id, after)]);
  if (person?.kind !== "person" || !interests) notFound();
  const profile = entityPath(person);
  const path = `${profile}/interets`;

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profile}>{person.name}</Link>
      <header className="page-heading">
        <h1>{declaredInterestsTitle}</h1>
        <p>{declaredInterestsDescription}</p>
      </header>
      {interests.items.length ? <DeclaredInterests items={interests.items} /> : (
        <Empty>{after ? "Aucune participation sur cette page." : "Aucune participation financière directe retrouvée dans les déclarations publiées."}</Empty>
      )}
      {(after || interests.next != null) && <nav className="filters" aria-label="Pages des participations déclarées">
        {after && <Link className="filter" href={path}>Première page</Link>}
        {interests.next != null && <Link className="filter" href={withQuery(path, { after: interests.next })}>Page suivante</Link>}
      </nav>}
    </div>
  );
}
