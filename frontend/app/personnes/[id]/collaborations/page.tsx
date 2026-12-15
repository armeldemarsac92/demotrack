import Link from "next/link";
import { notFound } from "next/navigation";
import { CursorPagination, Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, getApi, isCanonicalEntityId, readEntitySegment, readPage, type Evidence, type Paged, type Query, withQuery } from "@/lib/api";
import { hasParliamentCursor, incompleteParliamentLink, parliamentEvidence, readParliamentCollaborations } from "@/lib/canonical-parliament";
import { formatDate } from "@/lib/format";
import { legacyProfileEndpoint, readProfileEntity } from "@/lib/profile-reads";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };
type CollaborationEntry = {
  id: string;
  startDate: string | null;
  endDate: string | null;
  sources: Evidence[];
};
type LegacyCollaboration = CollaborationEntry & {
  givenName: string;
  familyName: string;
  observedAt: string | null;
};

export const metadata = { title: "Collaborations parlementaires" };

export default async function CollaborationsPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const isUuid = isCanonicalEntityId(id);
  if (!isUuid && !id.startsWith("assemblee:person:")) notFound();
  const profile = await readProfileEntity(id, "person", "canonical");
  if (!profile) notFound();

  const person = profile.canonical ?? profile.legacy;
  const path = `${entityPath({ id, kind: "person" })}/collaborations`;
  const query = await searchParams;
  const hasCursor = hasParliamentCursor(query);
  const numbered = !isUuid && !hasCursor;
  const canonical = profile.canonical && !numbered
    ? await readParliamentCollaborations(person.id, query)
    : undefined;
  const incomplete = profile.legacy && hasCursor;
  const historical = numbered ? await getApi<Paged<LegacyCollaboration>>(withQuery(
    `${legacyProfileEndpoint(id, "person")}/collaborations`, { page: readPage(query), pageSize: 24 },
  )) : undefined;
  if (canonical === null || historical === null) notFound();

  const restart = canonical?.restart ?? (incomplete ? incompleteParliamentLink : undefined);
  const observedAt = historical?.items[0]?.observedAt;
  const observations = canonical?.items.map((row) => ({
    id: row.observationKey,
    name: row.personName,
    startDate: row.effectiveFrom,
    endDate: row.effectiveTo,
    editionDate: row.observedOn,
    sources: [parliamentEvidence(row)],
  })) ?? historical?.items.map((row) => ({ ...row, name: `${row.givenName} ${row.familyName}` })) ?? [];
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(person)}>{person.name}</Link>
      <header className="page-heading">
        <h1>Collaborations parlementaires</h1>
        <p>Personnes mentionnées par l’Assemblée nationale dans les mandats de {person.name}.</p>
        {observedAt && <p>Publication consultée le {formatDate(observedAt)}.</p>}
      </header>
      {restart ? <Empty>{restart} <Link href={path}>Revenir à la première page</Link>.</Empty> : <>
        <CollaborationRows observations={observations} />
        {historical && <Pagination result={historical} path={path} query={{}} />}
        {canonical && (canonical.numberedPage
          ? <Pagination result={{ page: canonical.numberedPage, hasMore: canonical.next !== null }} path={path} query={{}} />
          : <CursorPagination path={path} after={canonical.after} next={canonical.next} />)}
      </>}
    </div>
  );
}

function CollaborationRows({ observations }: {
  observations: (CollaborationEntry & { name: string; editionDate?: string | null })[];
}) {
  if (observations.length === 0) return <Empty>Aucune collaboration consultable sur cette page.</Empty>;
  return (
    <ol className="timeline">
      {observations.map((observation) => (
        <li key={observation.id}>
          <h2>{observation.name}</h2>
          {observation.editionDate && <p>Mention dans l’édition du {formatDate(observation.editionDate)}.</p>}
          {(observation.startDate || observation.endDate) && (
            <dl className="position-dates">
              {observation.startDate && <div><dt>Début indiqué</dt><dd>{formatDate(observation.startDate)}</dd></div>}
              {observation.endDate && <div><dt>Fin indiquée</dt><dd>{formatDate(observation.endDate)}</dd></div>}
            </dl>
          )}
          <EvidenceList sources={observation.sources} label="Voir la mention de l’Assemblée nationale" />
        </li>
      ))}
    </ol>
  );
}
