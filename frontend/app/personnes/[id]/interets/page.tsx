import Link from "next/link";
import { notFound } from "next/navigation";
import { DeclaredInterests, declaredInterestsDescription, declaredInterestsTitle } from "@/components/canonical-interests";
import { Empty } from "@/components/directory";
import { entityPath, isCanonicalEntityId, readCanonicalEntity, readEntitySegment, readParam, type Query, withQuery } from "@/lib/api";
import { interestCursor, readCanonicalInterests } from "@/lib/canonical-interests";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: declaredInterestsTitle };

export default async function DeclaredInterestsPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id || !isCanonicalEntityId(id)) notFound();
  const query = await searchParams;
  const after = interestCursor(readParam(query, "after"));
  const invalidCursor = query.after !== undefined && after === undefined;
  const [person, page] = await Promise.all([
    readCanonicalEntity(id),
    invalidCursor ? null : readCanonicalInterests(id, after).catch(() => null),
  ]);
  if (person?.kind !== "person") notFound();
  const profile = entityPath(person);
  const path = `${profile}/interets`;

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profile} prefetch={false}>{person.name}</Link>
      <header className="page-heading">
        <h1>{declaredInterestsTitle}</h1>
        <p>{declaredInterestsDescription}</p>
      </header>
      {invalidCursor ? (
        <Empty>Le lien vers cette page est invalide. <Link className="text-link" href={path} prefetch={false}>Revenir à la première page</Link>.</Empty>
      ) : page ? (
        <>
          {page.items.length ? <DeclaredInterests items={page.items} heading="h2" /> : (
            <Empty>{after ? "Aucune participation sur cette page." : "Aucune participation financière directe retrouvée dans les déclarations publiées."}</Empty>
          )}
          {(after || page.next !== null) && (
            <nav className="filters" aria-label="Pages des participations déclarées">
              {after && <Link className="filter" href={path} prefetch={false}>Première page</Link>}
              {page.next !== null && <Link className="filter" href={withQuery(path, { after: page.next })} prefetch={false}>Page suivante</Link>}
            </nav>
          )}
        </>
      ) : (
        <Empty>Participations indisponibles. <a className="text-link" href={withQuery(path, { after })}>Réessayer</a></Empty>
      )}
    </div>
  );
}
