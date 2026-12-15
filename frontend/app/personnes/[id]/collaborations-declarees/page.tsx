import Link from "next/link";
import { notFound } from "next/navigation";
import { DeclaredCollaborations, declaredCollaborationsDescription, declaredCollaborationsTitle } from "@/components/declared-collaborations";
import { Empty } from "@/components/directory";
import { entityPath, readEntitySegment, readPage, readParam, type Query, withQuery } from "@/lib/api";
import { declaredCollaborationCursor, readDeclaredCollaborations, readNumberedDeclaredCollaborations } from "@/lib/canonical-declared-collaborations";
import { legacyProfileEndpoint, readProfileEntity } from "@/lib/profile-reads";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: declaredCollaborationsTitle };

export default async function DeclaredCollaborationsPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const [query, profile] = await Promise.all([searchParams, readProfileEntity(id, "person", "canonical")]);
  if (!profile) notFound();

  const person = profile.canonical ?? profile.legacy;
  const profilePath = entityPath({ id, kind: "person" });
  const path = `${profilePath}/collaborations-declarees`;
  const after = declaredCollaborationCursor(readParam(query, "after"));
  const invalidCursor = query.after !== undefined && (!after || !profile.canonical);
  const page = readPage(query);
  const numbered = !profile.canonical || (query.after === undefined && query.page !== undefined);
  const collaborations = invalidCursor ? null : await (numbered
    ? readNumberedDeclaredCollaborations(`${legacyProfileEndpoint(id, "person")}/declared-collaborations`, { page })
    : readDeclaredCollaborations(person.id, after)).catch(() => null);

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profilePath} prefetch={false}>{person.name}</Link>
      <header className="page-heading">
        <h1>{declaredCollaborationsTitle}</h1>
        <p>{declaredCollaborationsDescription}</p>
      </header>
      {invalidCursor ? (
        <Empty>Le lien vers cette page est invalide. <Link className="text-link" href={path} prefetch={false}>Revenir à la première page</Link>.</Empty>
      ) : collaborations ? (
        <DeclaredCollaborations page={collaborations} path={path} after={after} profile />
      ) : (
        <Empty>Collaborations déclarées indisponibles. <a className="text-link" href={withQuery(path, { after, page: numbered ? page : undefined })}>Réessayer</a>.</Empty>
      )}
    </div>
  );
}
