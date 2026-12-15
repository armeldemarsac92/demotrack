import Link from "next/link";
import { notFound } from "next/navigation";
import { CursorPagination, Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, externalLink, getApi, isCanonicalEntityId, readEntitySegment, readPage, type Evidence, type Paged, type Query, withQuery } from "@/lib/api";
import { amendmentEvidence, assemblyAmendmentActor, hasParliamentCursor, incompleteParliamentLink, readAmendmentFilters, readParliamentAmendments } from "@/lib/canonical-parliament";
import { displayStatus, formatDate } from "@/lib/format";
import { legacyProfileEndpoint, readProfileEntity } from "@/lib/profile-reads";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };
type Amendment = {
  id: string;
  number: string;
  textId: string;
  year?: string;
  date?: string | null;
  status?: string | null;
  role: string | null;
  rank?: number | null;
  recordUrl?: string;
  sources: Evidence[];
};

export const metadata = { title: "Amendements signés" };
const roleLabels = { auteur: "Signature principale", cosignataire: "Cosignature" };

export default async function AmendmentsPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const profile = await readProfileEntity(id, "person", "canonical");
  if (!profile) notFound();
  const person = profile.canonical ?? profile.legacy;
  const profilePath = entityPath({ id, kind: "person" });
  const path = `${profilePath}/amendements`;
  const query = await searchParams;
  const filters = readAmendmentFilters(query);
  const hasCursor = hasParliamentCursor(query);
  const isUuid = isCanonicalEntityId(id);
  const assemblyId = profile.canonical && assemblyAmendmentActor(profile.canonical);
  const canonicalQuery = isUuid || hasCursor ? query : { ...query, page: query.page ?? "1" };
  const canonical = assemblyId ? await readParliamentAmendments(person.id, canonicalQuery) : null;
  const historicalId = isUuid ? assemblyId || profile.canonical?.sourceId || id : id;
  const historical = canonical ? null : await getApi<Paged<Amendment>>(withQuery(
    `${legacyProfileEndpoint(historicalId, "person")}/amendments`, { page: readPage(query), pageSize: 24 },
  ));
  if (!canonical && !historical) notFound();
  const restart = canonical ? canonical.restart : hasCursor ? incompleteParliamentLink : undefined;
  const items = canonical ? canonical.items.map((row): Amendment => ({
    id: row.observationKey,
    number: row.amendmentNumber,
    textId: row.textKey,
    year: row.publicationScope,
    date: row.filedOn,
    status: row.result,
    role: row.role,
    rank: row.providerRank,
    recordUrl: row.recordUrl,
    sources: [amendmentEvidence(row)],
  })) : historical?.items ?? [];

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profilePath}>{person.name}</Link>
      <header className="page-heading">
        <h1>Amendements signés</h1>
        <p>Les signatures nominatives proviennent des publications parlementaires comprises dans la période importée.</p>
      </header>
      {canonical && (
        <form className="search-form search-with-career-filters" action={path} method="get">
          <fieldset className="career-filters">
            <legend>Filtrer les amendements</legend>
            <label>Identifiant du texte <input name="text" defaultValue={filters.text} maxLength={512} /></label>
            <label>Année <input name="year" type="number" min="1" max="9999" defaultValue={filters.year} /></label>
          </fieldset>
          <button className="button button-outline" type="submit">Filtrer</button>
        </form>
      )}
      {restart ? (
        <Empty>{restart} <Link href={withQuery(path, filters)}>Revenir à la première page</Link>.</Empty>
      ) : (
        <>
          <AmendmentRows items={items} />
          {historical && <Pagination result={historical} path={path} query={filters} />}
          {canonical && (canonical.numberedPage ?
            <Pagination result={{ page: canonical.numberedPage, hasMore: canonical.next !== null }} path={path} query={filters} /> :
            <CursorPagination path={path} query={filters} after={canonical.after} next={canonical.next} edition={canonical.edition} />)}
        </>
      )}
    </div>
  );
}

function AmendmentRows({ items }: { items: Amendment[] }) {
  if (items.length === 0) return <Empty>Aucun amendement publié sur cette page.</Empty>;
  return (
    <ol className="timeline">
      {items.map((amendment) => {
        const notice = externalLink(amendment.recordUrl);
        return (
          <li key={amendment.id}>
            {amendment.role && <div className="position-tags"><span className="tag">{displayStatus(amendment.role, roleLabels)}</span></div>}
            <h2>Amendement {amendment.number}</h2>
            <p>Texte {amendment.textId} · {amendment.year && `${amendment.year} · `}{formatDate(amendment.date)}</p>
            {amendment.status && <p>{amendment.status}</p>}
            {amendment.rank != null && <p>Rang publié · {amendment.rank}</p>}
            {notice && <p><a className="text-link" href={notice}>Notice officielle de l’amendement</a></p>}
            <EvidenceList sources={amendment.sources} />
          </li>
        );
      })}
    </ol>
  );
}
