import Link from "next/link";
import { notFound } from "next/navigation";
import { CanonicalFunctions } from "@/components/canonical-functions";
import { Pagination } from "@/components/directory";
import { Timeline } from "@/components/profile";
import { entityPath, getApi, readChronologyCursor, readEntitySegment, readPage, readPositionCursor, withQuery, type Kind, type Paged, type Position, type Query } from "@/lib/api";
import { legacyProfileEndpoint, readProfileEntity } from "@/lib/profile-reads";

export type FunctionsPageProps = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export async function FunctionsPage({ params, searchParams, kind }: FunctionsPageProps & { kind: Kind }) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const profile = await readProfileEntity(id, kind);
  if (!profile) notFound();

  const entity = profile.canonical ?? profile.legacy;
  const profilePath = entityPath(entity);
  const path = `${profilePath}/${kind === "person" ? "carriere" : "fonctions"}`;
  const title = kind === "person" ? "Chronologie des fonctions" : "Fonctions documentées";
  const query = await searchParams;
  const career = profile.legacy && await getApi<Paged<Position>>(withQuery(`${legacyProfileEndpoint(id, kind)}/career`, {
    page: readPage(query), pageSize: 24,
  }));
  if (career === null) notFound();

  // Previously shared organization URLs use the numerical overview cursor.
  const previousCursor = kind === "organization" ? readPositionCursor(query) : undefined;
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profilePath} prefetch={profile.canonical ? false : undefined}>{entity.name}</Link>
      <header className="page-heading"><h1>{title}</h1></header>
      {career ? (
        <>
          <Timeline positions={career.items} entity={entity} preserveOrder />
          <Pagination result={career} path={path} query={{}} />
        </>
      ) : <CanonicalFunctions entity={entity} path={path} chronology={previousCursor === undefined}
        after={previousCursor ?? readChronologyCursor(query)} numberedPage={query.page ? readPage(query) : undefined} />}
    </div>
  );
}
